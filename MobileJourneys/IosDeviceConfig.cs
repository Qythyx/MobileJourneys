using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using MobileJourneys.Framework;
using OpenQA.Selenium;
using OpenQA.Selenium.Appium;
using OpenQA.Selenium.Appium.iOS;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using Rectangle = System.Drawing.Rectangle;

namespace MobileJourneys;

/// <summary>
/// A device config for an iOS simulator (XCUITest).
/// </summary>
/// <param name="PlatformVersion">The iOS version, e.g., "26.2".</param>
/// <param name="Name">The simulator's name as xcrun lists it (e.g., "iPhone 16 Pro"); unique within the suite.</param>
/// <param name="IsLightTheme">When <c>true</c>, the system theme is forced to light before each journey.</param>
/// <param name="AppLocale">
/// The locale the framework launches the app in on this device config's devices, such as ja-JP.
/// </param>
/// <param name="AppIdentifier">Bundle ID (e.g., "jp.beercats.beerbox").</param>
/// <param name="AppBinaryPath">Absolute path to the .app bundle.</param>
/// <param name="ColorTolerance">Permitted per-pixel color delta (sum of R, G, B deltas) when comparing against baselines.</param>
/// <param name="MaxDiffPixelPercentage">Percentage of pixels permitted to exceed <paramref name="ColorTolerance"/> before the step fails.</param>
public sealed record IosDeviceConfig(
	string PlatformVersion,
	string Name,
	bool IsLightTheme,
	CultureInfo AppLocale,
	string AppIdentifier,
	string AppBinaryPath,
	int ColorTolerance,
	double MaxDiffPixelPercentage
) : DeviceConfig(PlatformVersion, Name, IsLightTheme, AppLocale, AppIdentifier, AppBinaryPath)
{
	/// <inheritdoc/>
	public override TestPlatform Platform => TestPlatform.iOS;

	/// <inheritdoc/>
	public override string AutomationName => "XCUITest";

	/// <summary>
	/// Whether a comparison of a capture showing a notification banner leaves out the app icon in the banner.
	/// Set it for an app that switches its icon: after a switch, iOS can go on drawing the previous icon in
	/// banners for an unknown time. Assumes a left-to-right layout, where the icon is at the banner's left.
	/// </summary>
	public bool MasksNotificationBannerAppIcon { get; init; }

	/// <inheritdoc/>
	/// <remarks>
	/// A corner of radius r is clear of a rectangle moved in by r × (1 - 1/√2). iOS rounds the banner by about 25pt,
	/// which needs 8pt, and starts its text 14pt in.
	/// </remarks>
	internal override int GetNotificationBannerCornerInset(AppiumDriver driver) => 9;

	/// <inheritdoc/>
	/// <remarks>
	/// With <see cref="MasksNotificationBannerAppIcon"/> set, leaves out the column holding the app icon, from
	/// a little left of the icon to a little right of it, over the banner's full height.
	/// </remarks>
	internal override Rectangle[] GetNotificationBannerMasks(Rectangle banner, double screenScale)
	{
		// iOS draws the icon 38pt square, 14pt in from the banner's left edge, with the banner's text starting
		// about 12pt to its right. The margin absorbs the icon's antialiased edge.
		const double IconInset = 14;
		const double IconWidth = 38;
		const double Margin = 3;
		var left = (int)Math.Floor(banner.X + ((IconInset - Margin) * screenScale));
		var right = (int)Math.Ceiling(banner.X + ((IconInset + IconWidth + Margin) * screenScale));
		return MasksNotificationBannerAppIcon ? [new(left, banner.Y, right - left, banner.Height)] : [];
	}

	/// <inheritdoc/>
	internal override Rectangle? FindNotificationBanner(AppiumDriver driver) =>
		FindInSpringBoard(driver, MobileBy.AccessibilityId("NotificationShortLookView")) is [var banner, ..]
			? banner
			: null;

	/// <summary>
	/// Finds elements that belong to SpringBoard, the process that draws the system's UI, rather than to the app.
	/// </summary>
	/// <remarks>
	/// The session's queries go to SpringBoard meanwhile, and afterwards to whichever app is active again, as the
	/// session starts with.
	/// </remarks>
	/// <param name="driver">The session on the device.</param>
	/// <param name="by">The elements to find.</param>
	/// <returns>The elements' frames, in the window's coordinates.</returns>
	private static Rectangle[] FindInSpringBoard(AppiumDriver driver, By by)
	{
		var ios = (IOSDriver)driver;
		ios.SetSetting(DefaultActiveApplicationSetting, SpringBoardBundleId);
		try
		{
			return [.. driver.FindElements(by).Select(static element => new Rectangle(element.Location, element.Size))];
		}
		finally
		{
			ios.SetSetting(DefaultActiveApplicationSetting, ActiveApplicationChosenByDriver);
		}
	}

	/// <summary>The driver setting naming the app the session's queries go to.</summary>
	private const string DefaultActiveApplicationSetting = "defaultActiveApplication";

	private const string SpringBoardBundleId = "com.apple.springboard";

	/// <summary>
	/// The <see cref="DefaultActiveApplicationSetting"/> value under which the driver sends queries to the app that is
	/// active, or to SpringBoard while a system alert shows and <c>respectSystemAlerts</c> is on.
	/// </summary>
	private const string ActiveApplicationChosenByDriver = "auto";

	internal override void ConfigureAppiumOptions(AppiumOptions options)
	{
		options.AddAdditionalAppiumOption("simulatorStartupTimeout", SimulatorStartupTimeoutMs);
		// Xcode 27 removed Simulator.app, and this driver resolves the UI client from a hardcoded
		// path to it, so any attempt to launch one fails outright. Headless boots through simctl
		// and never touches the UI client. Removable once the driver can open Device Hub instead
		// (appium-xcuitest-driver 12+, which requires Appium 3).
		options.AddAdditionalAppiumOption("isHeadless", true);
		options.AddAdditionalAppiumOption("wdaLocalPort", FindFreePort());
		options.AddAdditionalAppiumOption("mjpegServerPort", FindFreePort());
		// Letters per second cap for XCUITest typing. Default is 60 (~17ms/key), which can drop
		// or duplicate characters; lowering to 10 (~100ms/key) gives the iOS keyboard time to
		// register each tap. (Appium's docs say "per minute" but the underlying WDA API
		// fb_typeText:frequency: is per second.)
		options.AddAdditionalAppiumOption("appium:maxTypingFrequency", 10);
		// Grants notifications before the app first launches. Otherwise iOS shows its permission prompt on
		// whichever launch follows the simulator's notification service starting, which on iOS 27 can be
		// minutes after boot, in the middle of a journey. Appium writes the grant with applesimutils and
		// restarts SpringBoard before it starts its agent on the simulator.
		options.AddAdditionalAppiumOption(
			"permissions",
			JsonSerializer.Serialize(
				new Dictionary<string, Dictionary<string, string>>
				{
					[AppIdentifier] = new() { ["notifications"] = "YES" },
				}
			)
		);
	}

	/// <summary>The launch arguments that start the app in <see cref="DeviceConfig.AppLocale"/>; they last for one process.</summary>
	internal string[] LaunchArguments =>
		["-AppleLanguages", $"({AppLocale.Name})", "-AppleLocale", AppLocale.Name.Replace('-', '_')];

	internal override AppiumDriver CreateDriver(Uri appiumServerUrl, AppiumOptions options) =>
		new IOSDriver(appiumServerUrl, options);

	internal override void LaunchApp(AppiumDriver driver, IJourneyEnvironment environment, string? backendUrlVariable)
	{
		Dictionary<string, object> launch = new() { ["bundleId"] = AppIdentifier, ["arguments"] = LaunchArguments };
		if (backendUrlVariable is not null)
		{
			launch["environment"] = new Dictionary<string, string> { [backendUrlVariable] = environment.BackendUrl };
		}

		_ = driver.ExecuteScript("mobile: launchApp", launch);
	}

	internal override void TerminateApp(AppiumDriver driver) =>
		_ = driver.ExecuteScript(
			"mobile: terminateApp",
			new Dictionary<string, object> { ["bundleId"] = AppIdentifier }
		);

	internal override long QueryAppState(AppiumDriver driver)
	{
		var result = driver.ExecuteScript(
			"mobile: queryAppState",
			new Dictionary<string, object> { ["bundleId"] = AppIdentifier }
		);
		return result is long state ? state : 0;
	}

	internal override string DeviceIdCapabilityName => "udid";

	internal override void OpenDeepLink(AppiumDriver driver, string url) =>
		// iOS has no mobile: deepLink command. Navigate to the URL directly — XCUITest
		// delivers custom URL schemes to the foreground app without a system confirmation dialog.
		driver.Navigate().GoToUrl(url);

	internal override void PressHomeButton(AppiumDriver driver) =>
		_ = driver.ExecuteScript("mobile: pressButton", new Dictionary<string, object> { ["name"] = "home" });

	/// <inheritdoc/>
	/// <remarks>
	/// Drags from the element rather than through W3C actions: on the inner screen of a simulator that folds,
	/// touches placed by screen coordinates never reach the app, while gestures relative to an element do.
	/// </remarks>
	internal override void SwipeAcross(
		AppiumDriver driver,
		AppiumElement element,
		int fromX,
		int fromY,
		int toX,
		int toY
	) =>
		_ = driver.ExecuteScript(
			"mobile: dragFromToForDuration",
			new Dictionary<string, object>
			{
				["element"] = element.Id,
				["fromX"] = fromX,
				["fromY"] = fromY,
				["toX"] = toX,
				["toY"] = toY,
				["duration"] = 0.3,
			}
		);

	internal override bool DismissKeyboard(AppiumDriver driver)
	{
		// HideKeyboard() is unreliable on iOS 26+ — it may silently fail
		// or throw. Try the MAUI Done button (the input accessory MauiDoneAccessoryView adds
		// for Editor/Picker controls and keyboards without a Return key) first, then fall
		// back to the keyboard Return key for Entry controls. Either resigns the input.
		// MAUI 10.0.110+ draws it as a floating close button on iOS 26+ and names the accessory
		// DoneAccessory; earlier versions draw an unnamed toolbar.
		try
		{
			driver
				.FindElement(
					By.XPath(
						"//*[@name='DoneAccessory']//XCUIElementTypeButton | //XCUIElementTypeToolbar//XCUIElementTypeButton"
					)
				)
				.Click();
			return true;
		}
		catch
		{
			/* no Done button — not an Editor/Picker, or keyboard not visible */
		}

		try
		{
			driver.FindElement(By.XPath("//XCUIElementTypeKeyboard//XCUIElementTypeButton[@name='Return']")).Click();
		}
		catch
		{
			/* keyboard may not be visible */
		}

		return true;
	}

	internal override void DismissDefaultAlert(IAlert alert) =>
		// On iOS XCUITest with MAUI, Accept() maps to the cancel button
		// of a two-button DisplayAlert (the one that does nothing).
		alert.Accept();

	internal override By GetAlertButtonLocator(string buttonLabel) => By.Name(buttonLabel);

	internal override string? ReadCrashLog(string deviceId)
	{
		var containerPath = ProcessRunner
			.RunWithResult("xcrun", ["simctl", "get_app_container", deviceId, AppIdentifier, "data"])
			?.Output?.Trim();

		return string.IsNullOrWhiteSpace(containerPath) ? null : ReadCrashLogAt(containerPath);
	}

	internal static string? ReadCrashLogAt(string containerPath)
	{
		// The app writes crash logs to Path.GetTempPath() which maps to tmp/ on iOS.
		var crashLogPath = Path.Combine(containerPath, "tmp", "crash.log");
		if (!File.Exists(crashLogPath))
		{
			return null;
		}

		var content = File.ReadAllText(crashLogPath);
		File.Delete(crashLogPath);
		return string.IsNullOrWhiteSpace(content) ? null : content.Trim();
	}

	/// <inheritdoc/>
	internal override Image<Rgb24> CaptureScreen(
		AppiumDriver driver,
		string deviceId,
		FoldableScreen screen,
		bool includesSystemUi
	)
	{
		// The session's capture leaves system UI out, and on a simulator that folds it shows only the outer
		// display, which is dark while the inner one is in use; everything else goes through the session, which
		// is several times faster.
		var capture =
			includesSystemUi || (IsFoldable && screen is not FoldableScreen.Outer)
				? CaptureThroughSimctl(deviceId, screen)
				: driver.GetScreenshot().AsImage();
		if (screen is FoldableScreen.Split)
		{
			try
			{
				var window = driver.Manage().Window.Size;
				capture.Mutate(x =>
					x.Crop(
						new SixLabors.ImageSharp.Rectangle(
							0,
							0,
							window.Width * InnerDisplayPixelsPerPoint,
							window.Height * InnerDisplayPixelsPerPoint
						)
					)
				);
			}
			catch
			{
				capture.Dispose();
				throw;
			}
		}

		return capture;
	}

	/// <summary>Screenshot pixels per point on the inner display of the simulator that folds.</summary>
	private const int InnerDisplayPixelsPerPoint = 3;

	/// <summary>The <c>simctl io</c> option that names the outer display of the simulator that folds.</summary>
	private const string OuterDisplayOption = "--display=1";

	/// <summary>The <c>simctl io</c> option that names the inner display of the simulator that folds.</summary>
	private const string InnerDisplayOption = "--display=3";

	/// <summary>Captures the screen in use through <c>simctl</c>, with any system UI drawn over the app.</summary>
	/// <param name="deviceId">The simulator.</param>
	/// <param name="screen">The screen the app is on.</param>
	/// <returns>The screen.</returns>
	/// <exception cref="InvalidOperationException">Thrown when <c>simctl</c> fails to capture the screen.</exception>
	private Image<Rgb24> CaptureThroughSimctl(string deviceId, FoldableScreen screen)
	{
		// On a simulator that folds, the display in use is named, since simctl refuses to capture a simulator with
		// two displays without being told which.
		string[] display = IsFoldable ? [screen is FoldableScreen.Outer ? OuterDisplayOption : InnerDisplayOption] : [];
		var path = Path.Combine(Path.GetTempPath(), $"device_screenshot_{Guid.NewGuid():N}.png");
		try
		{
			var result = ProcessRunner.RunWithResult(
				"xcrun",
				["simctl", "io", deviceId, "screenshot", .. display, path],
				(int)Math.Ceiling(WaitBudget.TotalSeconds)
			);
			return result is { ExitCode: 0 }
				? Image.Load<Rgb24>(path)
				: throw new InvalidOperationException(
					$"`xcrun simctl io screenshot` failed on {deviceId}: {result?.Error.Trim()}"
				);
		}
		finally
		{
			File.Delete(path);
		}
	}

	/// <inheritdoc/>
	internal override FoldableScreen ReadScreen(AppiumDriver driver, string deviceId) =>
		IsFolded(deviceId) ? FoldableScreen.Outer
		: QueryAppState(driver) == ForegroundAppState && driver.Manage().Window.Size.Width < InnerScreenWidth
			? FoldableScreen.Split
		: FoldableScreen.Inner;

	/// <summary>
	/// The width of the iPhone Duo's inner screen, in points, which the app's window is compared with to tell the app
	/// on half the inner screen from the app on all of it.
	/// </summary>
	private const int InnerScreenWidth = 951;

	/// <inheritdoc/>
	/// <remarks>
	/// Leaves the app on the whole inner screen when asked for the split screen, because nothing yet found
	/// enters Split View without a person at the simulator. Leaves Split View, when the app is in it, by
	/// folding and unfolding the phone, since Split View offers no other way out.
	/// </remarks>
	internal override void SwitchScreen(AppiumDriver driver, string deviceId, FoldableScreen from, FoldableScreen to)
	{
		if (from is FoldableScreen.Split && to is FoldableScreen.Inner)
		{
			if (ReadScreen(driver, deviceId) is FoldableScreen.Split)
			{
				MoveHinge(true);
				MoveHinge(false);
			}
		}
		else if ((from is FoldableScreen.Outer) != (to is FoldableScreen.Outer))
		{
			MoveHinge(to is FoldableScreen.Outer);
		}

		void MoveHinge(bool fold)
		{
			var verb = fold ? "fold" : "unfold";
			var sweep = ProcessRunner.RunWithResult(
				"xcrun",
				[
					"simctl",
					"spawn",
					deviceId,
					HingeHelperPath,
					"sweep",
					$"{(fold ? ClosedHingeDegrees : OpenHingeDegrees)}:{HingeSweepSeconds}:0:",
				],
				(int)Math.Ceiling(WaitBudget.TotalSeconds)
			);
			if (sweep is not { ExitCode: 0 })
			{
				throw new InvalidOperationException(
					$"The fold helper could not {verb} {deviceId}: {sweep?.Error.Trim()}"
				);
			}

			WaitUntil(() => IsFolded(deviceId) == fold, $"{deviceId} did not {verb}");
		}
	}

	private const int ClosedHingeDegrees = 0;

	private const int OpenHingeDegrees = 180;

	/// <summary>How long the fold helper takes to move the hinge from one end to the other.</summary>
	private const int HingeSweepSeconds = 2;

	/// <summary>Reads whether a simulator that folds is closed, from whether its outer display shows anything.</summary>
	/// <param name="deviceId">The simulator.</param>
	/// <returns>Whether the simulator is closed.</returns>
	/// <exception cref="InvalidOperationException">
	/// Thrown when <c>simctl</c> fails to capture the outer display.
	/// </exception>
	private bool IsFolded(string deviceId)
	{
		using var outerDisplay = CaptureThroughSimctl(deviceId, FoldableScreen.Outer);
		var isBlack = true;
		outerDisplay.ProcessPixelRows(accessor =>
		{
			for (var y = 0; isBlack && y < accessor.Height; y++)
			{
				isBlack = !accessor.GetRowSpan(y).ContainsAnyExcept(default(Rgb24));
			}
		});
		return !isBlack;
	}

	/// <inheritdoc/>
	/// <remarks>Builds the fold helper when the device config's simulator folds.</remarks>
	internal override void BuildHostTools(RunLog log)
	{
		if (IsFoldable)
		{
			_ = Directory.CreateDirectory(TempFolders.Tools);
			var sourcePath = WriteSimulatorTool("HingeHelper.m");
			var entitlementsPath = WriteSimulatorTool("HingeHelper.entitlements");
			// The time of a file that doesn't exist is in 1601, so a missing helper is older than its source.
			var builtAt = File.GetLastWriteTimeUtc(HingeHelperPath);
			if (builtAt > File.GetLastWriteTimeUtc(sourcePath) && builtAt > File.GetLastWriteTimeUtc(entitlementsPath))
			{
				log.Write(this, $"the fold helper is up to date: {HingeHelperPath}");
			}
			else
			{
				// Built under a name of its own and moved into place, so a run starting meanwhile never finds half a binary.
				var building = $"{HingeHelperPath}.{Environment.ProcessId}";
				try
				{
					var compiled = ProcessRunner.RunWithResult(
						"xcrun",
						[
							"--sdk",
							"iphonesimulator",
							"clang",
							"-fobjc-arc",
							"-arch",
							"arm64",
							$"-mios-simulator-version-min={PlatformVersion}",
							"-framework",
							"Foundation",
							$"-Wl,-sectcreate,__TEXT,__entitlements,{entitlementsPath}",
							"-o",
							building,
							sourcePath,
						],
						HostToolBuildTimeoutSeconds
					);
					if (compiled is not { ExitCode: 0 })
					{
						throw new InvalidOperationException(
							$"The fold helper could not be compiled: {compiled?.Error.Trim()}"
						);
					}

					var signed = ProcessRunner.RunWithResult(
						"codesign",
						["-s", "-", "-f", building],
						HostToolBuildTimeoutSeconds
					);
					if (signed is not { ExitCode: 0 })
					{
						throw new InvalidOperationException(
							$"The fold helper could not be signed: {signed?.Error.Trim()}"
						);
					}

					File.Move(building, HingeHelperPath, true);
				}
				finally
				{
					File.Delete(building);
				}

				log.Write(this, $"built the fold helper: {HingeHelperPath}");
			}
		}

		// Written only when changed, so the file's time says when its contents last changed.
		static string WriteSimulatorTool(string fileName)
		{
			var resource = $"MobileJourneys.SimulatorTools.{fileName}";
			string contents;
			using (
				var stream =
					typeof(IosDeviceConfig).Assembly.GetManifestResourceStream(resource)
					?? throw new UnreachableException(resource)
			)
			using (var reader = new StreamReader(stream))
			{
				contents = reader.ReadToEnd();
			}

			var path = Path.Combine(TempFolders.Tools, fileName);
			if (!File.Exists(path) || File.ReadAllText(path) != contents)
			{
				File.WriteAllText(path, contents);
			}

			return path;
		}
	}

	/// <summary>The fold helper, which moves the hinge of a simulator that folds from inside the simulator.</summary>
	private static string HingeHelperPath { get; } = Path.Combine(TempFolders.Tools, "hinge-helper");

	private const int HostToolBuildTimeoutSeconds = 60;

	/// <inheritdoc/>
	/// <remarks>
	/// Leaves out the status bar only on the outer screen of a simulator that folds, where it lies over the app's
	/// content. iOS draws it in black or white to suit that content, and can keep the color it chose for content that
	/// has since moved, so the same screen shows it in either. Elsewhere nothing is left out, because
	/// <see cref="OnBeforeTests"/> fixes what the status bar shows.
	/// </remarks>
	internal override Rectangle GetStatusBarMask(AppiumDriver driver, FoldableScreen screen)
	{
		if (!IsFoldable || screen is not FoldableScreen.Outer)
		{
			return Rectangle.Empty;
		}

		// SpringBoard has a status bar element for each of the phone's displays, each as large as its display. The part
		// of the display that the status bar takes up is the element two levels inside.
		var window = driver.Manage().Window.Size;
		var statusBars = FindInSpringBoard(
			driver,
			MobileBy.IosClassChain(
				$"**/XCUIElementTypeStatusBar[`rect.width == {window.Width} AND rect.height == {window.Height}`]/XCUIElementTypeOther/XCUIElementTypeOther"
			)
		);
		return statusBars is [var statusBar]
			? statusBar
			: throw new InvalidOperationException(
				$"SpringBoard reported {statusBars.Length} status bar areas on the outer screen of {Name}, not one."
			);
	}

	// Can't probe the home indicator height from Appium — hardcode the standard 34pt.
	internal override int GetHomeIndicatorMaskHeight(string deviceId) => 34;

	internal override void SetSystemTheme(string deviceId, bool isLightTheme) =>
		ProcessRunner.Run("xcrun", ["simctl", "ui", deviceId, "appearance", isLightTheme ? "light" : "dark"]);

	internal override void SetSystemFontSize(string deviceId, SystemFontSize size) =>
		ProcessRunner.Run("xcrun", ["simctl", "ui", deviceId, "content_size", ToIosContentSize(size)]);

	internal override void VerifyDependencies()
	{
		DependencyChecker.RequireBinary(
			"xcrun",
			"--version",
			"Install Xcode from the App Store, with the iOS simulator runtime your device configs use (Xcode → Settings → Components)."
		);
		DependencyChecker.RequireBinary(
			"applesimutils",
			"--version",
			"Install applesimutils: `brew tap wix/brew && brew trust --formula wix/brew/applesimutils && brew install applesimutils`."
		);
	}

	/// <summary>One runtime's simulators as <c>simctl list devices -j</c> reports them.</summary>
	/// <param name="Id">The runtime identifier, e.g. <c>com.apple.CoreSimulator.SimRuntime.iOS-26-2</c>.</param>
	/// <param name="ByName">The available simulators on it, keyed by name.</param>
	internal sealed record SimulatorRuntime(string Id, IReadOnlyDictionary<string, Simulator> ByName);

	/// <summary>A simulator as <c>simctl list devices -j</c> reports it.</summary>
	/// <param name="Udid">Its unique id.</param>
	/// <param name="DeviceTypeId">Its device type identifier, e.g. <c>com.apple.CoreSimulator.SimDeviceType.iPhone-17-Pro</c>.</param>
	internal sealed record Simulator(string Udid, string DeviceTypeId);

	/// <summary>Names the simulator a device config's extra worker runs on.</summary>
	/// <param name="simulatorName">The device config's base simulator name.</param>
	/// <param name="worker">The worker's 1-based index; 2 or more.</param>
	internal static string WorkerSimulatorName(string simulatorName, int worker) =>
		$"{WorkerSimulatorPrefix(simulatorName)}{worker}";

	/// <summary>Builds what the name of every worker copy of a device config's simulator starts with.</summary>
	/// <param name="simulatorName">The device config's base simulator name.</param>
	private static string WorkerSimulatorPrefix(string simulatorName) => $"{simulatorName} · worker ";

	/// <summary>Reads a string property that <c>simctl list devices -j</c> gives every simulator.</summary>
	/// <param name="device">The simulator's entry in the listing.</param>
	/// <param name="property">The property's name.</param>
	private static string ReadSimulatorProperty(JsonElement device, string property) =>
		device.GetProperty(property).GetString() ?? throw new UnreachableException(property);

	/// <summary>
	/// Reads the runtime of <paramref name="platformVersion"/> that holds a simulator named
	/// <paramref name="simulatorName"/> out of <c>simctl list devices -j</c>. One version can have several runtimes,
	/// such as one for a single device model beside the general one, named like <c>iOS-27-2-iPhone19-4</c>.
	/// </summary>
	/// <param name="simctlJson">The command's output.</param>
	/// <param name="platformVersion">The iOS version, e.g. <c>26.2</c>.</param>
	/// <param name="simulatorName">The device config's simulator name.</param>
	/// <returns>
	/// The runtime and its available simulators: the one holding a simulator named <paramref name="simulatorName"/>,
	/// or else any runtime of the version, or <c>null</c> when no runtime has the version.
	/// </returns>
	internal static SimulatorRuntime? ParseSimulatorRuntime(
		string simctlJson,
		string platformVersion,
		string simulatorName
	)
	{
		using var document = JsonDocument.Parse(simctlJson);
		var version = $".iOS-{platformVersion.Replace('.', '-')}";
		SimulatorRuntime[] runtimes =
		[
			.. document
				.RootElement.GetProperty("devices")
				.EnumerateObject()
				.Where(runtime => IsOfVersion(runtime.Name))
				.Select(static runtime => new SimulatorRuntime(
					runtime.Name,
					runtime
						.Value.EnumerateArray()
						.Where(static device => device.GetProperty("isAvailable").GetBoolean())
						.ToDictionary(
							static device => ReadSimulatorProperty(device, "name"),
							static device => new Simulator(
								ReadSimulatorProperty(device, "udid"),
								ReadSimulatorProperty(device, "deviceTypeIdentifier")
							)
						)
				)),
		];
		return runtimes.FirstOrDefault(runtime => runtime.ByName.ContainsKey(simulatorName))
			?? runtimes.FirstOrDefault();

		// A device model's runtime adds its model after the version; a point release adds a number.
		bool IsOfVersion(string runtimeName)
		{
			var at = runtimeName.IndexOf(version, StringComparison.Ordinal);
			var rest = at < 0 ? null : runtimeName[(at + version.Length)..];
			return rest is "" || (rest is ['-', var next, ..] && char.IsLetter(next));
		}
	}

	/// <inheritdoc/>
	internal override void StopRunningDevices(TimeSpan timeout, RunLog log, CancellationToken cancellationToken)
	{
		var deadline = DateTime.UtcNow + timeout;
		foreach (var udid in ListBootedSimulators())
		{
			log.Write(this, $"shutting down simulator {udid}");
			StopDevice(udid, log);
		}

		var booted = ListBootedSimulators();
		while (booted.Count > 0)
		{
			if (DateTime.UtcNow >= deadline)
			{
				throw new InvalidOperationException(
					$"{Name}: simulators still booted after {timeout.TotalSeconds}s: {string.Join(", ", booted)}"
				);
			}

			cancellationToken.Sleep(PollInterval);
			booted = ListBootedSimulators();
		}

		IReadOnlyList<string> ListBootedSimulators()
		{
			var listing = ProcessRunner.RunWithResult("xcrun", ["simctl", "list", "devices", "-j"]);
			return listing is { ExitCode: 0 }
				? BootedSimulatorsOf(listing.Output, Name)
				: throw new InvalidOperationException($"simctl could not list simulators: {listing?.Error.Trim()}");
		}
	}

	/// <summary>How often a wait for a simulator or its WebDriverAgent to go checks again.</summary>
	private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

	/// <summary>Lists the UDIDs of the booted simulators named after a device config or one of its worker copies.</summary>
	/// <param name="listingJson">The output of <c>simctl list devices -j</c>.</param>
	/// <param name="simulatorName">The device config's simulator name.</param>
	/// <returns>The UDIDs, in the order the listing gives them.</returns>
	internal static IReadOnlyList<string> BootedSimulatorsOf(string listingJson, string simulatorName)
	{
		var workerPrefix = WorkerSimulatorPrefix(simulatorName);
		using var document = JsonDocument.Parse(listingJson);
		return
		[
			.. document
				.RootElement.GetProperty("devices")
				.EnumerateObject()
				.SelectMany(static runtime => runtime.Value.EnumerateArray())
				.Where(device =>
					device.GetProperty("state").GetString() == "Booted"
					&& ReadSimulatorProperty(device, "name") is var name
					&& (name == simulatorName || name.StartsWith(workerPrefix, StringComparison.Ordinal))
				)
				.Select(static device => ReadSimulatorProperty(device, "udid")),
		];
	}

	/// <inheritdoc/>
	/// <remarks>
	/// Worker 1 runs on the device config's simulator, and each other worker on a copy named by
	/// <see cref="WorkerSimulatorName"/>, kept between runs. Booting is left to the automation server, which boots
	/// a shutdown simulator it is given the UDID of.
	/// </remarks>
	internal override string StartDevice(
		int worker,
		TimeSpan timeout,
		Action<string> reportRetry,
		RunLog log,
		CancellationToken cancellationToken
	)
	{
		var listing = ProcessRunner.RunWithResult("xcrun", ["simctl", "list", "devices", "available", "-j"]);
		if (listing is not { ExitCode: 0 })
		{
			throw new InvalidOperationException($"simctl could not list simulators: {listing?.Error.Trim()}");
		}

		var runtime =
			ParseSimulatorRuntime(listing.Output, PlatformVersion, Name)
			?? throw new InvalidOperationException($"No iOS {PlatformVersion} runtime is installed.");
		if (!runtime.ByName.TryGetValue(Name, out var baseDevice))
		{
			throw new InvalidOperationException($"No simulator named '{Name}' exists on iOS {PlatformVersion}.");
		}

		var name = worker == 1 ? Name : WorkerSimulatorName(Name, worker);
		if (runtime.ByName.TryGetValue(name, out var simulator))
		{
			return simulator.Udid;
		}
		else
		{
			var created = CreateSimulator(name, baseDevice.DeviceTypeId, runtime.Id);
			log.Write(this, $"created simulator '{name}': {created}");
			return created;
		}
	}

	/// <inheritdoc/>
	/// <remarks>
	/// Ends the WebDriverAgent process driving the simulator first, since it boots the simulator again while it
	/// runs.
	/// </remarks>
	internal override void StopDevice(string deviceId, RunLog log)
	{
		var webDriverAgent = $"xcodebuild.*{deviceId}";
		ProcessRunner.Run("pkill", ["-9", "-f", webDriverAgent]);
		var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(WebDriverAgentStopTimeoutSeconds);
		while (ProcessRunner.RunWithResult("pgrep", ["-f", webDriverAgent]) is { ExitCode: 0 })
		{
			if (DateTime.UtcNow >= deadline)
			{
				log.Write(
					this,
					$"{deviceId}: its WebDriverAgent was still running {WebDriverAgentStopTimeoutSeconds}s after it was killed"
				);
				break;
			}

			Thread.Sleep(PollInterval);
		}

		var shutdown = ProcessRunner.RunWithResult(
			"xcrun",
			["simctl", "shutdown", deviceId],
			SimulatorShutdownTimeoutSeconds
		);
		if (
			shutdown is not { ExitCode: 0 }
			&& shutdown?.Error.Contains(AlreadyShutDownError, StringComparison.Ordinal) != true
		)
		{
			log.Write(this, $"{deviceId} could not be shut down: {shutdown?.Error.Trim()}");
		}
	}

	private const int WebDriverAgentStopTimeoutSeconds = 10;

	private const int SimulatorShutdownTimeoutSeconds = 30;

	/// <summary>What <c>simctl shutdown</c> prints when the simulator was not booted, as when its session never started.</summary>
	private const string AlreadyShutDownError = "Unable to shutdown device in current state: Shutdown";

	private static string CreateSimulator(string name, string deviceTypeId, string runtimeId)
	{
		var created = ProcessRunner.RunWithResult("xcrun", ["simctl", "create", name, deviceTypeId, runtimeId], 60);
		return created is { ExitCode: 0 } && !string.IsNullOrWhiteSpace(created.Output)
			? created.Output.Trim()
			: throw new InvalidOperationException($"simctl could not create '{name}': {created?.Error.Trim()}");
	}

	internal override void KillStaleHelperProcesses() =>
		// The XCUITest driver's WebDriverAgent runner outlives an Appium server that goes away without
		// tearing it down. The path is unique to it, so no other xcodebuild matches. It ignores the
		// default SIGTERM, so this has to be SIGKILL to land.
		ProcessRunner.Run("pkill", ["-9", "-f", "appium-webdriveragent"]);

	internal override void OnBeforeTests(TestDriver driver, string deviceId)
	{
		// Enables hardware keyboard on an iOS simulator so the software keyboard doesn't appear.
		// The Appium connectHardwareKeyboard capability only works when Appium launches the
		// simulator; for pre-booted simulators the preference must be set directly.
		WritePreference("com.apple.Preferences", "ConnectHardwareKeyboard", true);

		// The spell checker underlines a typed test value it does not know, some time after the
		// input is left, so whether a screenshot carries the underline is a race.
		WritePreference("com.apple.keyboard.preferences", "KeyboardCheckSpelling", false);

		// The status bar shows the time, the battery and the signal, which differ from one run to the next.
		var statusBar = ProcessRunner.RunWithResult(
			"xcrun",
			[
				"simctl",
				"status_bar",
				deviceId,
				"override",
				"--time",
				"9:41",
				"--dataNetwork",
				"wifi",
				"--wifiMode",
				"active",
				"--wifiBars",
				"3",
				"--cellularMode",
				"notSupported",
				"--batteryState",
				"charged",
				"--batteryLevel",
				"100",
			]
		);
		if (statusBar is not { ExitCode: 0 })
		{
			throw new InvalidOperationException(
				$"`xcrun simctl status_bar override` failed on {deviceId}: {statusBar?.Error.Trim()}"
			);
		}

		driver.DismissAlertIfPresent(TimeSpan.FromSeconds(5));

		void WritePreference(string domain, string key, bool value) =>
			ProcessRunner.Run(
				"xcrun",
				["simctl", "spawn", deviceId, "defaults", "write", domain, key, "-bool", value ? "true" : "false"]
			);
	}

	internal static string ToIosContentSize(SystemFontSize size) =>
		size switch
		{
			SystemFontSize.ExtraSmall => "extra-small",
			SystemFontSize.Small => "small",
			SystemFontSize.Medium => "medium",
			SystemFontSize.Large => "large",
			SystemFontSize.ExtraLarge => "extra-large",
			SystemFontSize.ExtraExtraLarge => "extra-extra-large",
			SystemFontSize.ExtraExtraExtraLarge => "extra-extra-extra-large",
			SystemFontSize.AccessibilityMedium => "accessibility-medium",
			SystemFontSize.AccessibilityLarge => "accessibility-large",
			SystemFontSize.AccessibilityExtraLarge => "accessibility-extra-large",
			SystemFontSize.AccessibilityExtraExtraLarge => "accessibility-extra-extra-large",
			SystemFontSize.AccessibilityExtraExtraExtraLarge => "accessibility-extra-extra-extra-large",
			_ => throw new ArgumentOutOfRangeException(nameof(size), size, null),
		};
}
