using System.Diagnostics;
using System.Globalization;
using MobileJourneys.Viewer;
using OpenQA.Selenium;
using OpenQA.Selenium.Appium.Service;
using OpenQA.Selenium.Appium.Service.Options;
using Spectre.Console;

namespace MobileJourneys.Framework;

/// <summary>
/// Runs a suite from a plain console entry point. The consumer's <c>Program.Main</c> builds a
/// <see cref="FrameworkConfig"/> and hands it here; everything else — argument parsing, journey
/// selection, the Appium server, the fan-out across device configs, and the exit code — is owned by this class.
/// </summary>
public static class SuiteRunner
{
	private const string AppiumHostAddress = "127.0.0.1";

	private const int AppiumHostPort = 4723;

	/// <summary>What an Android crash log says when the APK was built without embedded assemblies.</summary>
	private const string MissingAssembliesMarker = "No assemblies found";

	/// <summary>
	/// How many times to try opening an Appium session on a device config's device before abandoning its journeys. A
	/// further attempt costs a wait for the device, and at most one of them a device restart besides;
	/// abandoning them costs every journey selected for the device config.
	/// </summary>
	private const int SessionStartAttempts = 3;

	/// <summary>
	/// The end of a reason that puts a failure down to the adb server being stopped: that the device is
	/// not at fault, and what stops the server.
	/// </summary>
	private const string AdbServerStopExplanation =
		"which is no fault of the device. Something on this Mac stops the adb server, such as the VS Code "
		+ ".NET MAUI extension or a tool that runs an adb of a different version from the one in ANDROID_HOME.";

	/// <summary>
	/// How many sessions a device config's devices may lose mid-run before its journeys are abandoned. Sessions die
	/// independently of each other, so devices needing several are unwell, and
	/// carrying on there reports the device's condition as failing journeys.
	/// </summary>
	private const int SessionRecoveryAttempts = 3;

	/// <summary>
	/// How many journeys a worker may run again because the system froze the app under them. One is
	/// the device having a bad moment; a device that keeps doing it is telling us about the machine
	/// it runs on, and every journey it takes after that says the same thing.
	/// </summary>
	private const int NotRespondingRetries = 3;

	/// <summary>
	/// How long to give a device for each stage of <see cref="DeviceConfig.WaitUntilDeviceIsReady"/>
	/// before retrying its session. The wait returns as soon as the device is ready, so only a
	/// device already in trouble pays for a generous one.
	/// </summary>
	private static readonly TimeSpan DeviceReadyTimeout = TimeSpan.FromMinutes(3);

	/// <summary>Runs whatever the command line asked for.</summary>
	/// <param name="config">The suite's journeys, device configs, and storage.</param>
	/// <param name="args">The arguments as passed to <c>Main</c>.</param>
	/// <returns>The process exit code.</returns>
	public static async Task<int> RunAsync(FrameworkConfig config, string[] args)
	{
		var options = RunOptions.Parse(args);
		if (options.Mode == RunMode.Interactive)
		{
			if (!IsInteractive)
			{
				Console.Error.WriteLine("Nothing to do, and no terminal to offer the menu in.");
				Console.Error.WriteLine();
				Console.Error.WriteLine(RunOptions.Usage(config.DisplayName));
				return 2;
			}

			options = InteractiveMenu.Choose(config);
		}

		switch (options.Mode)
		{
			case RunMode.Help:
				if (options.Error is { } error)
				{
					Console.Error.WriteLine(error);
					Console.Error.WriteLine();
					Console.Error.WriteLine(RunOptions.Usage(config.DisplayName));
					return 2;
				}
				Console.WriteLine(RunOptions.Usage(config.DisplayName));
				return 0;

			case RunMode.Quit:
				return 0;

			case RunMode.ListExtraneous:
				return ReportExtraneous(config, delete: false);

			case RunMode.DeleteExtraneous:
				return ReportExtraneous(config, delete: true);

			case RunMode.Review:
				return ScreenshotViewer.RunReviewServer(config);

			default:
				var exitCode = await RunJourneysAsync(config, options).ConfigureAwait(false);
				// Refresh the static viewer page so it reflects this run's baselines and artifacts.
				ScreenshotViewer.WriteStaticAssets(config);
				return exitCode;
		}
	}

	/// <summary>
	/// Lists — or deletes — screenshots no current journey references.
	/// </summary>
	/// <param name="config">The suite's journeys and storage.</param>
	/// <param name="delete">Whether to delete what is found rather than only listing it.</param>
	/// <returns>0 when nothing is extraneous or the extras were deleted; 1 when listing found some,
	/// so CI can gate on the check.</returns>
	private static int ReportExtraneous(FrameworkConfig config, bool delete)
	{
		var extraneous = config.FindExtraneous(delete);
		if (extraneous.Count == 0)
		{
			Console.WriteLine(delete ? "No extraneous screenshots to delete." : "No extraneous screenshots found.");
			return 0;
		}

		Console.WriteLine(
			delete
				? $"Deleted {extraneous.Count} extraneous screenshot file(s)/folder(s):"
				: $"Found {extraneous.Count} extraneous screenshot file(s)/folder(s):"
		);
		foreach (var path in extraneous)
		{
			Console.WriteLine($"  {path}");
		}

		if (delete)
		{
			ScreenshotViewer.WriteStaticAssets(config);
		}

		return delete ? 0 : 1;
	}

	private static async Task<int> RunJourneysAsync(FrameworkConfig config, RunOptions options)
	{
		// Fail fast on missing external deps (Appium, xcrun, adb) with an install hint instead of
		// producing cryptic Appium errors mid-session.
		DependencyChecker.Verify(config);

		var manager = new ScreenshotManager(config.Storage, options.RefreshBaselines);
		var all =
			(IReadOnlyList<TestCase>)
				[
					.. config.DeviceConfigs.SelectMany(c =>
						config.Journeys.Where(j => j.RunsOn(c.IsFoldable)).Select(j => new TestCase(c, j))
					),
				];
		var selected = all.Where(tc =>
				(
					options.JourneyNames.Count == 0
					|| options.JourneyNames.Any(name =>
						string.Equals(name, tc.Journey.Name, StringComparison.OrdinalIgnoreCase)
					)
				)
				&& (
					options.Filters.Count == 0
					|| options.Filters.All(f => tc.Uid.Contains(f, StringComparison.OrdinalIgnoreCase))
				)
				&& (!options.Rerun || manager.HasFailureArtifacts(tc.Config, tc.Journey))
			)
			.ToList();

		var runDirectory = Directory
			.CreateDirectory(
				Path.Combine(TempFolders.Runs, $"{TempFolders.Stamp(DateTime.Now)}-{Environment.ProcessId}")
			)
			.FullName;
		using var log = RunLog.Open(Path.Combine(runDirectory, "run.log"));
		var appiumLogPath = Path.Combine(runDirectory, "appium.log");
		RunReporter.PrintHeader(config.DisplayName, selected.Count, all.Count, log.FilePath);
		LogRunStart(
			log,
			config,
			options,
			selected.Count,
			all.Count,
			selected.Select(testCase => testCase.Config).Distinct(),
			appiumLogPath
		);
		if (selected.Count == 0)
		{
			RunReporter.PrintNote("No journeys matched the filters.");
			return 0;
		}

		// An exception left uncaught on another thread ends the process without running the catch or
		// finally below, so this handler is the only place it can be logged.
		void OnUnhandledException(object sender, UnhandledExceptionEventArgs e) =>
			log.Write($"the process is ending on an unhandled exception:\n{e.ExceptionObject}");
		AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
		try
		{
			return await RunSelectedAsync(config, options, selected, manager, log, appiumLogPath).ConfigureAwait(false);
		}
		catch (Exception ex)
		{
			log.Write($"the run ended on an exception:\n{ex}");
			throw;
		}
		finally
		{
			AppDomain.CurrentDomain.UnhandledException -= OnUnhandledException;
		}
	}

	/// <summary>
	/// Builds the tools the selected device configs need on this machine, starts the Appium server, starts devices
	/// for every selected device config and runs their journeys, then summarises the run and, when the console is
	/// interactive and the run was not interrupted, opens the failure browser. Stops before starting any device when
	/// a tool can't be built.
	/// </summary>
	/// <param name="config">The suite.</param>
	/// <param name="options">What the command line or menu asked for.</param>
	/// <param name="selected">The journeys to run; there is at least one.</param>
	/// <param name="manager">Screenshot storage the drivers write through.</param>
	/// <param name="log">The run's log.</param>
	/// <param name="appiumLogPath">Where the Appium server writes its log.</param>
	/// <returns>The process exit code.</returns>
	private static async Task<int> RunSelectedAsync(
		FrameworkConfig config,
		RunOptions options,
		List<TestCase> selected,
		ScreenshotManager manager,
		RunLog log,
		string appiumLogPath
	)
	{
		RunReporter reporter =
			options.ReportTo is { } reportUrl ? new WebReporter(reportUrl, selected, log)
			: IsInteractive ? new LiveStatusReporter(selected, log)
			: new ConsoleReporter(log);

		// Before the server starts, so the sweep cannot reach the helpers this run is about to spawn.
		foreach (var deviceConfig in config.DeviceConfigs.DistinctBy(p => p.Platform))
		{
			deviceConfig.KillStaleHelperProcesses();
		}

		foreach (var deviceConfig in selected.Select(testCase => testCase.Config).Distinct())
		{
			try
			{
				deviceConfig.BuildHostTools(log);
			}
			catch (InvalidOperationException ex)
			{
				var reason = $"The run stops: {deviceConfig.Name} cannot run: {ex.Message}";
				RunReporter.PrintNote(reason);
				log.Write(reason);
				return 1;
			}
		}

		using var appiumService = new AppiumServiceBuilder()
			.WithIPAddress(AppiumHostAddress)
			.UsingPort(AppiumHostPort)
			.WithLogFile(new FileInfo(appiumLogPath))
			.WithArguments(
				new OptionCollector()
					.AddArguments(new("--allow-insecure", "*:adb_shell"))
					.AddArguments(GeneralOptionList.LogTimeStamp())
					.AddArguments(GeneralOptionList.LocalTimezone())
			)
			.Build();

		// The runtime's own kill would orphan the Appium server, so Ctrl+C is handled here: the first
		// stops the run and still closes every session, and a second quits at once.
		using var cancellation = new CancellationTokenSource();
		var interruptions = 0;
		void OnCancelKeyPress(object? sender, ConsoleCancelEventArgs e)
		{
			e.Cancel = true;
			if (Interlocked.Increment(ref interruptions) == 1)
			{
				reporter.ReportInterruption();
				cancellation.Cancel();
				return;
			}

			log.Write("interrupted again by the reader, so quitting at once");
			appiumService.Dispose();
			AnsiConsole.Cursor.Show();
			Environment.Exit(RunReporter.InterruptedExitCode);
		}

		Console.CancelKeyPress += OnCancelKeyPress;
		try
		{
			appiumService.Start();
			await RunDeviceConfigsAsync(
					config,
					selected,
					appiumService.ServiceUrl,
					reporter,
					manager,
					cancellation.Token
				)
				.ConfigureAwait(false);
		}
		finally
		{
			// Nothing after the fan-out drives a device, so a Ctrl+C from here on can take its usual
			// effect without orphaning the server.
			Console.CancelKeyPress -= OnCancelKeyPress;
			appiumService.Dispose();
		}

		var exitCode = reporter.Summarize();
		if (!cancellation.IsCancellationRequested && IsInteractive)
		{
			FailureBrowser.Browse(config, reporter.Failures);
		}

		return exitCode;
	}

	/// <summary>
	/// Shuts down the selected device configs' running devices, then runs their journeys, starting devices as
	/// <see cref="DeviceAllocator.TryAllocate"/> decides, at most <see cref="FrameworkConfig.DeviceLimit"/> at once,
	/// and reports a fault that cuts the run short rather than throwing it. Reads the suite's
	/// <see cref="JourneyDurationHistory"/> first and writes it back at the end, however the run ends.
	/// </summary>
	/// <param name="config">The suite.</param>
	/// <param name="selected">The journeys to run.</param>
	/// <param name="appiumServerUrl">The address of the run's Appium server.</param>
	/// <param name="reporter">Told everything that happens.</param>
	/// <param name="manager">Screenshot storage the drivers write through.</param>
	/// <param name="cancellationToken">Cancelled when the reader interrupts the run.</param>
	/// <returns>A task completing when every device config's part of the run has finished.</returns>
	private static async Task RunDeviceConfigsAsync(
		FrameworkConfig config,
		List<TestCase> selected,
		Uri appiumServerUrl,
		RunReporter reporter,
		ScreenshotManager manager,
		CancellationToken cancellationToken
	)
	{
		DeviceConfigRun[] configRuns =
		[
			.. config
				.DeviceConfigs.Select(deviceConfig => new DeviceConfigRun(
					deviceConfig,
					[.. selected.Where(testCase => testCase.Config == deviceConfig)],
					TimeProvider.System
				))
				.Where(configRun => !configRun.WaitingJourneys.IsEmpty),
		];
		var unfinishedRuns = new HashSet<DeviceConfigRun>(configRuns);
		var durationHistory = JourneyDurationHistory.Load(JourneyDurationHistory.GetFilePath(config), config);
		Exception? faultBeforeInterruption = null;
		try
		{
			await reporter
				.RunAsync(async () =>
				{
					List<DeviceConfigRun> startableRuns = [];
					foreach (var configRun in configRuns)
					{
						try
						{
							configRun.Config.StopRunningDevices(DeviceReadyTimeout, reporter.Log, cancellationToken);
							startableRuns.Add(configRun);
						}
						catch (InvalidOperationException ex)
						{
							reporter.ReportDeviceConfigSkipped(
								configRun.Config,
								configRun.WaitingJourneys.Count,
								ex.Message
							);
						}
					}

					if (startableRuns.Count == 0)
					{
						return;
					}

					var allocator = new DeviceAllocator(
						config.DeviceLimit,
						startableRuns,
						durationHistory,
						reporter.Log,
						TimeProvider.System
					);
					using var stopOnInterruption = cancellationToken.Register(allocator.StopAllocating);
					var workers = new Dictionary<Task<string?>, (DeviceConfigRun ConfigRun, int Worker)>();

					// The first worker that faulted, rethrown once every other worker has ended, so that none is left
					// mid-cleanup.
					Task<string?>? faultedWorker = null;
					while (true)
					{
						while (allocator.TryAllocate(out var configRun, out var worker))
						{
							reporter.ReportDeviceStarting(configRun.Config, worker);
							workers.Add(
								Task.Run(() =>
								{
									try
									{
										return RunWorkerOnNewDevice(
											configRun,
											worker,
											allocator,
											durationHistory,
											config.Backend,
											config.PrepareDevice,
											appiumServerUrl,
											reporter,
											manager,
											cancellationToken
										);
									}
									catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
									{
										_ = Interlocked.CompareExchange(ref faultBeforeInterruption, ex, null);
										throw;
									}
								}),
								(configRun, worker)
							);
						}

						if (workers.Count == 0)
						{
							break;
						}

						var done = await Task.WhenAny(workers.Keys).ConfigureAwait(false);
						_ = workers.Remove(done, out var ended);
						if (!done.IsCompletedSuccessfully)
						{
							allocator.StopAllocating();
							faultedWorker ??= done;
						}
						else
						{
							var lossReason = await done.ConfigureAwait(false);
							if (faultedWorker is null && allocator.Release(ended.ConfigRun, ended.Worker, lossReason))
							{
								FinishRun(ended.ConfigRun);
							}
						}
					}

					if (faultedWorker is not null)
					{
						_ = await faultedWorker.ConfigureAwait(false);
					}
				})
				.ConfigureAwait(false);
		}
		// Once the run is interrupted, what stops by throwing says nothing to report. A fault from before the
		// interruption is still reported: the rest of the run is what hid it.
		catch (Exception) when (cancellationToken.IsCancellationRequested && faultBeforeInterruption is null) { }
		catch (Exception ex)
		{
			reporter.ReportFault(faultBeforeInterruption ?? ex);
		}
		finally
		{
			// The parts of the run that were skipped before any device started, that the interruption or a fault cut
			// short, or that never got a device because of either.
			foreach (var configRun in unfinishedRuns)
			{
				reporter.ReportDeviceConfigFinished(configRun.Config, configRun.Timings);
			}

			try
			{
				durationHistory.Save();
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				reporter.Log.Write($"the journeys' times could not be saved: {ex.Message}");
			}
		}

		void FinishRun(DeviceConfigRun configRun)
		{
			_ = unfinishedRuns.Remove(configRun);
			if (!configRun.WaitingJourneys.IsEmpty && !cancellationToken.IsCancellationRequested)
			{
				reporter.ReportDeviceConfigSkipped(
					configRun.Config,
					configRun.WaitingJourneys.Count,
					"its workers were lost:\n"
						+ string.Join(
							'\n',
							configRun.Losses.Select(static loss => $"worker {loss.Worker}: {loss.Reason}")
						)
				);
			}

			reporter.ReportDeviceConfigFinished(configRun.Config, configRun.Timings);
		}
	}

	/// <summary>
	/// Writes what the run is about to do to its log: the suite and framework version, what was
	/// selected and how, where the Appium server's own log is, and each device config's app binary with when
	/// it was last written.
	/// </summary>
	/// <param name="log">The run's log.</param>
	/// <param name="config">The suite.</param>
	/// <param name="options">What the command line or menu asked for.</param>
	/// <param name="selected">How many journeys were selected.</param>
	/// <param name="total">How many journeys exist across all device configs.</param>
	/// <param name="deviceConfigs">The device configs the selected journeys run on.</param>
	/// <param name="appiumLogPath">Where the Appium server writes its log.</param>
	private static void LogRunStart(
		RunLog log,
		FrameworkConfig config,
		RunOptions options,
		int selected,
		int total,
		IEnumerable<DeviceConfig> deviceConfigs,
		string appiumLogPath
	)
	{
		log.Write(
			$"{config.DisplayName}, MobileJourneys {TestAssembly.FrameworkVersion}, started "
				+ DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture)
		);
		log.Write(
			$"selected {selected} of {total} journeys"
				+ (options.Filters.Count > 0 ? $", filtered by {string.Join(", ", options.Filters)}" : string.Empty)
				+ (options.JourneyNames.Count > 0 ? $", named {string.Join(", ", options.JourneyNames)}" : string.Empty)
				+ (options.Rerun ? ", only those that failed last time" : string.Empty)
				+ (
					options.RefreshBaselines
						? ", replacing each matched baseline stored with other masks"
						: string.Empty
				)
		);
		log.Write($"the Appium server's log: {appiumLogPath}");
		foreach (var deviceConfig in deviceConfigs)
		{
			log.Write(
				deviceConfig,
				LastWriteTimeOf(deviceConfig.AppBinaryPath) is { } written
					? $"app {deviceConfig.AppBinaryPath}, last written {written.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}"
					: $"app {deviceConfig.AppBinaryPath}, which does not exist"
			);
		}
	}

	/// <summary>One of a device config's devices and the worker index it reports under.</summary>
	/// <param name="Config">The device config.</param>
	/// <param name="Index">The worker's 1-based index within the device config.</param>
	/// <param name="DeviceId">The simulator UDID or emulator serial it runs on.</param>
	/// <param name="BackendSetup">
	/// How the suite builds a backend for each of the worker's sessions, and the name the app reads its
	/// address under, or <c>null</c> for an app that needs none.
	/// </param>
	/// <param name="PrepareDevice">
	/// The suite's own preparation of the device for each of the worker's sessions, or <c>null</c> for none.
	/// </param>
	/// <param name="Timings">The device config's timing record, which every session on the worker writes to.</param>
	/// <param name="AppiumServerUrl">The address of the Appium server the worker's sessions open on.</param>
	private sealed record Worker(
		DeviceConfig Config,
		int Index,
		string DeviceId,
		FrameworkConfig.BackendSetup? BackendSetup,
		Action<TestDriver>? PrepareDevice,
		DeviceConfigTimings Timings,
		Uri AppiumServerUrl
	);

	/// <summary>
	/// Starts a device for a new worker of a device config, runs the device config's waiting journeys on it until none
	/// are left or the worker is lost, and shuts the device down, however the worker ends. A device that cannot be
	/// started loses the worker.
	/// </summary>
	/// <param name="configRun">The part of the run that uses the worker's device config.</param>
	/// <param name="worker">The worker's 1-based index, from <see cref="DeviceAllocator.TryAllocate"/>.</param>
	/// <param name="allocator">Hands the worker its journeys.</param>
	/// <param name="durationHistory">The suite's recorded journey durations.</param>
	/// <param name="backendSetup">The suite's backend, or <c>null</c> for an app that needs none.</param>
	/// <param name="prepareDevice">The suite's own preparation of each session's device, or <c>null</c> for none.</param>
	/// <param name="appiumServerUrl">The address of the run's Appium server.</param>
	/// <param name="reporter">Told what the worker is doing, and when it is lost.</param>
	/// <param name="manager">Screenshot storage the drivers write through.</param>
	/// <param name="cancellationToken">Cancelled when the reader interrupts the run.</param>
	/// <returns>
	/// Why the worker was lost, ready to print, or <c>null</c> when it ran out of journeys or the run was interrupted.
	/// </returns>
	private static string? RunWorkerOnNewDevice(
		DeviceConfigRun configRun,
		int worker,
		DeviceAllocator allocator,
		JourneyDurationHistory durationHistory,
		FrameworkConfig.BackendSetup? backendSetup,
		Action<TestDriver>? prepareDevice,
		Uri appiumServerUrl,
		RunReporter reporter,
		ScreenshotManager manager,
		CancellationToken cancellationToken
	)
	{
		var deviceConfig = configRun.Config;
		string deviceId;
		try
		{
			deviceId = deviceConfig.StartDevice(
				worker,
				DeviceReadyTimeout,
				reason => reporter.ReportWorkerRetrying(deviceConfig, worker, reason),
				reporter.Log,
				cancellationToken
			);
		}
		catch (InvalidOperationException ex)
		{
			var reason = $"its device could not be started: {ex.Message}";
			reporter.ReportWorkerLost(deviceConfig, worker, reason);
			return reason;
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			return null;
		}

		string? lossReason;
		try
		{
			reporter.Log.Write(deviceConfig, worker, $"device {deviceId}");
			var deviceWorker = new Worker(
				deviceConfig,
				worker,
				deviceId,
				backendSetup,
				prepareDevice,
				configRun.Timings,
				appiumServerUrl
			);
			if (OpenSession(deviceWorker, reporter, manager, cancellationToken, out lossReason) is { } driver)
			{
				lossReason = RunWorker(
					deviceWorker,
					driver,
					configRun,
					allocator,
					durationHistory,
					reporter,
					manager,
					cancellationToken
				);
			}
			else if (cancellationToken.IsCancellationRequested)
			{
				// A worker that did not come up once the run was interrupted was stopped by it, and reporting that as
				// a lost device would blame the device.
				lossReason = null;
			}
			else
			{
				reporter.ReportWorkerLost(
					deviceConfig,
					worker,
					lossReason ?? throw new UnreachableException(nameof(lossReason))
				);
			}
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			lossReason = null;
		}
		finally
		{
			deviceConfig.StopDevice(deviceId, reporter.Log);
		}

		if (lossReason is null && !cancellationToken.IsCancellationRequested)
		{
			reporter.ReportWorkerFinished(deviceConfig, worker);
		}

		return lossReason;
	}

	/// <summary>
	/// Opens a session on a worker's device with a backend of its own attached.
	/// </summary>
	/// <param name="worker">The worker to open the session for.</param>
	/// <param name="reporter">Told when the session is ready to run journeys, or being retried.</param>
	/// <param name="manager">Screenshot storage the driver writes through.</param>
	/// <param name="cancellationToken">Cancelled when the reader interrupts the run.</param>
	/// <param name="lossReason">Why the session could not be opened with its backend, ready to print; <c>null</c> on
	/// success.</param>
	/// <returns>The live session, or <c>null</c> when it could not be opened with its backend.</returns>
	private static TestDriver? OpenSession(
		Worker worker,
		RunReporter reporter,
		ScreenshotManager manager,
		CancellationToken cancellationToken,
		out string? lossReason
	)
	{
		var driver = TryStartSession(worker, manager, reporter, cancellationToken, out lossReason);
		if (driver is null)
		{
			return null;
		}

		if (driver.IsAppCrashed() && StartCrashedApp() is { } appFailure)
		{
			CloseSession(driver, worker, reporter.Log, cancellationToken);
			lossReason = appFailure;
			return null;
		}

		// The backend is built after the session, not before it, because it may have to bind itself to
		// the device it serves and only a live session names that device.
		try
		{
			driver.Backend = worker.BackendSetup?.Create(worker.Config, driver.GetDeviceId());
		}
		catch (Exception ex)
		{
			reporter.Log.Write(worker.Config, worker.Index, $"its backend failed to start:\n{ex}");
			lossReason = worker.Config.HasAdbServerStoppedSince(driver.AdbServerPid, reporter.Log)
				? $"its backend failed to start because the adb server on this Mac was stopped while it was starting, {AdbServerStopExplanation}"
				: $"its backend failed to start: {ex.Message}";
			CloseSession(driver, worker, reporter.Log, cancellationToken);
			return null;
		}

		reporter.ReportWorkerReady(worker.Config, worker.Index);
		return driver;

		// Starts the app again after it looked crashed on startup. Returns why it would not run, ready
		// to print, or null once it runs.
		string? StartCrashedApp()
		{
			// The app's state is asked through the adb server, so a stopped server makes the app look
			// crashed.
			if (!worker.Config.HasAdbServerStoppedSince(driver.AdbServerPid, reporter.Log))
			{
				// One crash is not yet the build's: an app can die once on a device that has only just
				// booted and then run. A build that cannot start dies again.
				reporter.ReportWorkerRetrying(
					worker.Config,
					worker.Index,
					"the app crashed on startup, so it is started again"
				);
				if (driver.TryStartApp())
				{
					return null;
				}

				if (!worker.Config.HasAdbServerStoppedSince(driver.AdbServerPid, reporter.Log))
				{
					var crashLog = driver.CaptureDeviceCrashLog() ?? "No crash log available.";
					reporter.Log.Write(
						worker.Config,
						worker.Index,
						$"the app crashed on startup twice; its crash log:\n{crashLog}"
					);
					return "the app crashed on startup, and again when started a second time. "
						+ (
							crashLog.Contains(MissingAssembliesMarker, StringComparison.Ordinal)
								? "Rebuild with -p:EmbedAssemblies=true to embed assemblies into the APK."
								: "Its crash log is in the run log."
						);
				}
			}

			return $"the app could not be checked on startup because the adb server on this Mac was stopped, {AdbServerStopExplanation}";
		}
	}

	/// <summary>
	/// Opens a worker's Appium session, retrying. A session started against a device that has only
	/// just come up races the tail of its boot, and the failure that produces is transient — waiting
	/// for the device to finish and asking again costs one attempt and saves the whole worker. A
	/// device that has stopped answering, or is still faulty after being waited on, does not recover by
	/// being waited on longer, so it is restarted instead, at most once — see
	/// <see cref="ShouldRestartDevice"/>. One still faulty then gets no session. An attempt during
	/// which the adb server was stopped says nothing about the device, so it neither restarts the
	/// device nor finds it faulty.
	/// </summary>
	/// <param name="worker">The worker to open a session for.</param>
	/// <param name="manager">Screenshot storage the driver writes through.</param>
	/// <param name="reporter">Told when an attempt failed and another is coming.</param>
	/// <param name="cancellationToken">Cancelled when the reader interrupts the run.</param>
	/// <param name="lossReason">Why every attempt failed, ready to print; <c>null</c> on success.</param>
	/// <returns>The live session, or <c>null</c> when it could not be opened.</returns>
	/// <exception cref="OperationCanceledException">The run was interrupted.</exception>
	private static TestDriver? TryStartSession(
		Worker worker,
		ScreenshotManager manager,
		RunReporter reporter,
		CancellationToken cancellationToken,
		out string? lossReason
	)
	{
		lossReason = null;
		Exception? lastDeviceFailure = null;
		var restartTried = false;
		var restarted = false;
		for (var attempt = 1; attempt <= SessionStartAttempts; attempt++)
		{
			worker.Config.StartAdbServer();
			var adbServerPid = worker.Config.FindAdbServerPid(reporter.Log);

			// Before the first attempt, not only between them: the retries exist to survive a session
			// that fails, not to stand in for bringing the device up.
			var readiness = worker.Config.WaitUntilDeviceIsReady(
				worker.DeviceId,
				DeviceReadyTimeout,
				reporter.Log,
				cancellationToken,
				out var fault
			);

			if (readiness != DeviceConfig.DeviceReadiness.Ready)
			{
				reporter.Log.Write(
					worker.Config,
					worker.Index,
					$"before attempt {attempt}, its device was {readiness.ToString().ToLowerInvariant()}"
				);
			}

			// The wait returns without looking at the token once the device is ready, and a restart
			// the reader has already stopped the run for would take the device down for nothing.
			cancellationToken.ThrowIfCancellationRequested();
			var notReadyBecauseAdbServerStopped = IsNotReadyBecauseAdbServerStopped(readiness, adbServerPid);
			if (
				!restartTried
				&& ShouldRestartDevice(readiness, attempt == SessionStartAttempts, lastDeviceFailure)
				&& !notReadyBecauseAdbServerStopped
			)
			{
				restartTried = true;

				// Said before the restart, not after it: the restart takes the device down and waits
				// out its whole boot, minutes in which the worker would otherwise say nothing.
				if (worker.Config.CanRestartDevice)
				{
					reporter.ReportWorkerRetrying(
						worker.Config,
						worker.Index,
						readiness switch
						{
							DeviceConfig.DeviceReadiness.Unresponsive =>
								"its device stopped responding — restarting it and waiting for it to boot",
							DeviceConfig.DeviceReadiness.Faulty =>
								$"its device is faulty ({fault}) — restarting it and waiting for it to boot",
							_ => "restarting its device for the last attempt, and waiting for it to boot",
						}
					);
				}

				restarted = worker.Config.RestartDevice(worker.DeviceId, DeviceReadyTimeout, reporter.Log);
				if (restarted)
				{
					readiness = worker.Config.WaitUntilDeviceIsReady(
						worker.DeviceId,
						DeviceReadyTimeout,
						reporter.Log,
						cancellationToken,
						out fault
					);
					reporter.Log.Write(
						worker.Config,
						worker.Index,
						$"after its restart, its device was {readiness.ToString().ToLowerInvariant()}"
					);
					notReadyBecauseAdbServerStopped = IsNotReadyBecauseAdbServerStopped(readiness, adbServerPid);
				}
			}

			string failure;
			if (notReadyBecauseAdbServerStopped)
			{
				lastDeviceFailure = null;
				failure =
					$"the adb server on this Mac was stopped while the run waited for the device, {AdbServerStopExplanation}";
			}
			else if (readiness == DeviceConfig.DeviceReadiness.Faulty)
			{
				// A session would open on it, and every journey would then fail on what it shows.
				lossReason =
					$"its device is faulty ({fault}), and {(restarted ? "restarting it did not fix that" : "it could not be restarted")}, so it is not fit to run on";
				return null;
			}
			else
			{
				try
				{
					var driver = new TestDriver(
						worker.Config.CreateAppiumDriver(worker.DeviceId, worker.AppiumServerUrl),
						worker.Config,
						manager,
						worker.BackendSetup?.UrlVariable,
						worker.Timings,
						cancellationToken
					)
					{
						// Not adbServerPid: the server may have been stopped and started again while the
						// run waited for the device, and the session opened through the one running now.
						AdbServerPid = worker.Config.FindAdbServerPid(reporter.Log),
						WriteToLog = text => reporter.Log.Write(worker.Config, worker.Index, text),
					};
					reporter.Log.Write(worker.Config, worker.Index, $"Appium session {driver.App.SessionId} open");
					lossReason = null;
					return driver;
				}
				catch (Exception ex)
					when (ex is WebDriverException or FileNotFoundException or TimeoutException
						&& !cancellationToken.IsCancellationRequested
					)
				{
					reporter.Log.Write(worker.Config, worker.Index, $"session attempt {attempt} failed:\n{ex}");
					if (
						ex is not FileNotFoundException
						&& worker.Config.HasAdbServerStoppedSince(adbServerPid, reporter.Log)
					)
					{
						lastDeviceFailure = null;
						failure =
							$"the adb server on this Mac was stopped while the session was starting, {AdbServerStopExplanation}";
					}
					else
					{
						lastDeviceFailure = ex;
						failure = ex.Message;
					}
				}
			}

			lossReason =
				restarted && lastDeviceFailure is not null
					? $"no Appium session opened in {SessionStartAttempts} attempts, even on a freshly restarted device, so the device is not fit to run on: {failure}"
					: $"no Appium session opened in {SessionStartAttempts} attempts: {failure}";
			if (attempt < SessionStartAttempts)
			{
				reporter.ReportWorkerRetrying(worker.Config, worker.Index, $"attempt {attempt} failed: {failure}");
			}
		}

		return null;

		bool IsNotReadyBecauseAdbServerStopped(DeviceConfig.DeviceReadiness readiness, int? adbServerPid) =>
			readiness != DeviceConfig.DeviceReadiness.Ready
			&& worker.Config.HasAdbServerStoppedSince(adbServerPid, reporter.Log);
	}

	/// <summary>
	/// Decides whether a session attempt should be made on a freshly restarted device. A device that
	/// has stopped answering, or is faulty, gets one straight away. One that looks ready, or is
	/// merely slow to boot, gets one only for the last attempt, and only when the previous attempt
	/// failed in a way the device can be behind — a missing app binary fails the same on any device.
	/// </summary>
	/// <param name="readiness">What the readiness wait before this attempt found.</param>
	/// <param name="isLastAttempt">Whether this is the last attempt before the worker is lost.</param>
	/// <param name="lastDeviceFailure">
	/// Why the previous attempt failed, unless the adb server being stopped explains it; <c>null</c>
	/// before the first attempt, and after one that the adb server being stopped explains.
	/// </param>
	/// <returns>Whether to restart the device before this attempt.</returns>
	internal static bool ShouldRestartDevice(
		DeviceConfig.DeviceReadiness readiness,
		bool isLastAttempt,
		Exception? lastDeviceFailure
	) =>
		readiness is DeviceConfig.DeviceReadiness.Unresponsive or DeviceConfig.DeviceReadiness.Faulty
		|| (isLastAttempt && lastDeviceFailure is WebDriverException or TimeoutException);

	/// <summary>
	/// Runs journeys from the device config's queue on one worker until the queue is empty, replacing the
	/// session when the device stops answering it. The device's automation process can die under a
	/// journey while the app and the Appium server both stay up, and every command after that fails
	/// the same way, so a session outliving its device turns every journey the worker takes into a
	/// failure that describes nothing. A worker that cannot replace its session, or has replaced it
	/// too often, puts the journey it holds back on the queue and drops out. A session that died when
	/// the adb server was stopped, which takes every open session with it, is replaced without counting
	/// against the device. When the journey's second run dies because the adb server was stopped,
	/// whatever caused the rerun, the worker puts that journey back on the queue and drops out.
	/// </summary>
	/// <param name="worker">The worker to run on.</param>
	/// <param name="driver">Its live session, with the backend attached.</param>
	/// <param name="configRun">
	/// The part of the run that uses the worker's device config, whose queue the worker puts a journey back on when it
	/// drops out.
	/// </param>
	/// <param name="allocator">Hands the worker its journeys.</param>
	/// <param name="durationHistory">The suite's recorded journey durations.</param>
	/// <param name="reporter">Told each journey's outcome, and when the worker is lost.</param>
	/// <param name="manager">Screenshot storage the driver writes through.</param>
	/// <param name="cancellationToken">Cancelled when the reader interrupts the run.</param>
	/// <returns>Why the worker was lost, ready to print, or <c>null</c> when it drained the queue.</returns>
	private static string? RunWorker(
		Worker worker,
		TestDriver driver,
		DeviceConfigRun configRun,
		DeviceAllocator allocator,
		JourneyDurationHistory durationHistory,
		RunReporter reporter,
		ScreenshotManager manager,
		CancellationToken cancellationToken
	)
	{
		var recoveriesLeft = SessionRecoveryAttempts;
		var freezesLeft = NotRespondingRetries;
		var live = driver;
		try
		{
			PrepareDevice(driver);

			while (
				!cancellationToken.IsCancellationRequested
				&& allocator.TryTakeJourney(configRun, worker.Index, out var testCase)
			)
			{
				var expectedDuration = durationHistory.GetExpectedDuration(testCase);
				if (RunJourney(live, testCase) is not { } result)
				{
					return null;
				}

				var (sessionDied, diedWithAdbServer) = CheckSessionDeath(live, result);

				// Asked of a live session only, and only about a journey that failed: the dialog is
				// the system's, it sits over whatever the app was showing, and an expectation waiting
				// for an alert accepts it — so the journey reports a frozen device as a broken app.
				// One the journey cleared itself, while dismissing an alert, counts the same.
				var frozen =
					!result.Passed
					&& !sessionDied
					&& (live.ClearNotRespondingDialog() || live.HasClearedNotRespondingDialog);
				if (!sessionDied && !frozen)
				{
					ReportAndRecord(result, expectedDuration);
					continue;
				}

				if (sessionDied && !diedWithAdbServer && recoveriesLeft == 0)
				{
					configRun.WaitingJourneys.Enqueue(testCase);
					return Lose(
						$"its session died {SessionRecoveryAttempts} times, so its device is not fit to run on."
					);
				}

				if (frozen && freezesLeft == 0)
				{
					// Put back rather than failed, like a worker that has lost its session: the
					// journey has still not been run against a device in a state to run it, and a
					// healthy worker of the same device config may yet take it.
					configRun.WaitingJourneys.Enqueue(testCase);
					return Lose(
						$"the app or the system stopped responding on it during {NotRespondingRetries + 1} journeys, so its device "
							+ "is not fit to run on — the machine is most likely driving more devices than it can."
					);
				}

				if (sessionDied)
				{
					if (!diedWithAdbServer)
					{
						recoveriesLeft--;
					}

					if (ReplaceSession(out var lossReason) is not { } replacement)
					{
						configRun.WaitingJourneys.Enqueue(testCase);
						return Lose($"its session died and would not reopen: {lossReason}");
					}

					live = replacement;
				}
				else
				{
					freezesLeft--;
				}

				reporter.ReportWorkerRetrying(
					worker.Config,
					worker.Index,
					frozen ? $"the app or the system stopped responding under {testCase.Journey.Name}, so it runs again"
						: diedWithAdbServer
							? $"its session died under {testCase.Journey.Name} when the adb server was stopped, so it runs again on a new one"
						: $"its session died under {testCase.Journey.Name}, so it runs again on a new one"
				);

				// The journey ran against a device that was not in a state to run it, so its result
				// describes the device rather than the app.
				if (RunJourney(live, testCase) is not { } rerun)
				{
					return null;
				}

				if (CheckSessionDeath(live, rerun).DiedWithAdbServer)
				{
					configRun.WaitingJourneys.Enqueue(testCase);
					return Lose(
						$"its session died under {testCase.Journey.Name} while the journey ran a second time, when the adb server on this Mac was stopped, {AdbServerStopExplanation}"
					);
				}

				ReportAndRecord(rerun, expectedDuration);
			}

			return null;
		}
		finally
		{
			if (live is not null)
			{
				CloseSession(live, worker, reporter.Log, cancellationToken);
			}
		}

		void ReportAndRecord(JourneyResult result, TimeSpan? expectedDuration)
		{
			reporter.ReportJourneyCompleted(result, expectedDuration);
			if (result.Passed)
			{
				durationHistory.RecordPass(result.TestCase, result.Duration);
			}
		}

		string Lose(string reason)
		{
			reporter.ReportWorkerLost(worker.Config, worker.Index, reason);
			return reason;
		}

		// The platform's settings first, then the suite's own preparation, which may launch the app.
		void PrepareDevice(TestDriver session)
		{
			worker.Config.OnBeforeTests(session, session.GetDeviceId());
			worker.PrepareDevice?.Invoke(session);
		}

		(bool Died, bool DiedWithAdbServer) CheckSessionDeath(TestDriver on, JourneyResult result)
		{
			var died = !result.Passed && !on.IsSessionAlive();
			return (died, died && worker.Config.HasAdbServerStoppedSince(on.AdbServerPid, reporter.Log));
		}

		// Returns the journey's outcome, or null once the reader has interrupted the run.
		JourneyResult? RunJourney(TestDriver on, TestCase testCase)
		{
			on.HasClearedNotRespondingDialog = false;
			try
			{
				return JourneyRunner.Run(on, worker.Index, testCase, manager, reporter, cancellationToken);
			}
			catch when (cancellationToken.IsCancellationRequested)
			{
				return null;
			}
			catch (Exception ex)
			{
				// Infrastructure failures (Appium server unreachable, driver crash, etc.) must fail
				// the journey rather than escape to the runtime — an unhandled exception here would
				// SIGABRT the process and skip the finally block that disposes the Appium server,
				// orphaning its child process.
				reporter.Log.Write(
					worker.Config,
					worker.Index,
					$"{testCase.Journey.Name} failed outside its steps:\n{ex}"
				);
				return new JourneyResult(testCase, false, TimeSpan.Zero, ex.Message, ex);
			}
		}

		// Closes the dead session and opens another on the same device, with a new backend, since a
		// backend bound to the device, such as through an adb port forward, does not outlive the adb
		// server being stopped or the device restarting. Returns null, with the reason in lossReason, when the
		// new session would not open or come up.
		TestDriver? ReplaceSession(out string? lossReason)
		{
			CloseSession(live, worker, reporter.Log, cancellationToken);
			live = null;
			if (OpenSession(worker, reporter, manager, cancellationToken, out lossReason) is not { } replacement)
			{
				return null;
			}

			try
			{
				PrepareDevice(replacement);
			}
			catch
			{
				// Not yet the worker's live session, so the worker's own cleanup would not close it.
				CloseSession(replacement, worker, reporter.Log, cancellationToken);
				throw;
			}

			return replacement;
		}
	}

	/// <summary>
	/// Closes a worker's Appium session and disposes its backend. A <see cref="WebDriverException"/>
	/// from closing the session, and any exception from disposing the backend, are logged rather than
	/// thrown, and any failure to close the session once the run is interrupted is ignored.
	/// </summary>
	/// <param name="driver">The session to close.</param>
	/// <param name="worker">The worker the session belongs to.</param>
	/// <param name="log">The run's log.</param>
	/// <param name="cancellationToken">Cancelled when the reader interrupts the run.</param>
	private static void CloseSession(TestDriver driver, Worker worker, RunLog log, CancellationToken cancellationToken)
	{
		// Closing the session forgets its id.
		var sessionId = driver.App.SessionId;
		try
		{
			driver.App.Quit();
			driver.App.Dispose();
		}
		catch when (cancellationToken.IsCancellationRequested)
		{
			// Appium HTTP calls may fail when interrupted.
		}
		catch (WebDriverException ex)
		{
			log.Write(worker.Config, worker.Index, $"Appium session {sessionId} did not close cleanly:\n{ex}");
		}

		try
		{
			driver.Backend?.Dispose();
		}
		catch (Exception ex)
		{
			log.Write(worker.Config, worker.Index, $"the backend did not shut down cleanly:\n{ex}");
		}
	}

	/// <summary>
	/// Says when an app binary was last written: a file's own time, or for an app bundle, which is a
	/// folder, the newest time of the files in it, since rebuilding a bundle can leave the folder's
	/// own time alone.
	/// </summary>
	/// <param name="path">The app binary.</param>
	/// <returns>The local time, or <c>null</c> when nothing is at <paramref name="path"/>.</returns>
	private static DateTime? LastWriteTimeOf(string path) =>
		File.Exists(path) ? File.GetLastWriteTime(path)
		: Directory.Exists(path)
			? Directory
				.EnumerateFiles(path, "*", SearchOption.AllDirectories)
				.Select(File.GetLastWriteTime)
				.DefaultIfEmpty(Directory.GetLastWriteTime(path))
				.Max()
		: null;

	/// <summary>
	/// Whether the console is a terminal a reader is watching, and so can host a display that
	/// redraws in place. Redirected output has no cursor to move, and a display that redraws into it
	/// writes the whole thing again several times a second.
	/// </summary>
	internal static bool IsInteractive { get; } =
		!Console.IsOutputRedirected
		&& !Console.IsInputRedirected
		&& Environment.GetEnvironmentVariable("NO_COLOR") is null
		&& AnsiConsole.Profile.Capabilities.Interactive;
}
