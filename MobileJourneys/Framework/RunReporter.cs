using System.Diagnostics;
using System.Globalization;
using Spectre.Console;

namespace MobileJourneys.Framework;

/// <summary>
/// Collects what a run produced and renders it. Subclasses differ only in where progress goes —
/// <see cref="ConsoleReporter"/> writes a line per step, <see cref="LiveStatusReporter"/> redraws a
/// table with a row per device config in place, and <see cref="WebReporter"/> POSTs it to the process that launched
/// the run. The tally, the failure recording, the end-of-run verdict and the writing of each event
/// to the <see cref="RunLog"/> are the same either way and live here.
/// </summary>
/// <remarks>
/// The workers run concurrently and report from different threads, so every write takes
/// <see cref="Gate"/> — a line assembled from several coloured parts would otherwise interleave
/// with another worker's.
/// </remarks>
/// <param name="log">The run's log, which each reported event is also written to.</param>
internal abstract class RunReporter(RunLog log)
{
	/// <summary>Serializes console writes and the shared tally across the workers' threads.</summary>
	protected static readonly Lock Gate = new();

	/// <summary>The exit code of a run the reader interrupted — the shell's own for a SIGINT.</summary>
	internal const int InterruptedExitCode = 130;

	/// <summary>
	/// Room to write into when nothing is there to measure. A redirected console has no width of its
	/// own, so Spectre assumes a narrow one and hard-wraps to it — which would fold these lines in
	/// the middle of a word. The review server streams them into its page and CI files them into a
	/// log, and both want them whole.
	/// </summary>
	private const int RedirectedWidth = 4096;

	static RunReporter()
	{
		if (Console.IsOutputRedirected)
		{
			AnsiConsole.Profile.Width = RedirectedWidth;
		}
	}

	private readonly List<JourneyResult> results = [];

	/// <summary>Each device config's timing record, once its part of the run has finished with it.</summary>
	private readonly Dictionary<DeviceConfig, DeviceConfigTimings> timings = [];

	/// <summary>Runs from the reporter's creation, before any device starts, to the summary.</summary>
	private readonly Stopwatch runStopwatch = Stopwatch.StartNew();

	private int skippedDeviceConfigs;

	private bool interrupted;

	/// <summary>Whether a fault no journey produced cut the run short.</summary>
	private bool faulted;

	/// <summary>The run's log, for the details no event carries.</summary>
	public RunLog Log { get; } = log;

	/// <summary>
	/// Prints the header naming the suite, how much of it is about to run, and where the run log is.
	/// </summary>
	/// <param name="displayName">The suite's display name.</param>
	/// <param name="selected">How many journeys were selected.</param>
	/// <param name="total">How many journeys exist across all device configs.</param>
	/// <param name="runLogPath">The run log's file.</param>
	public static void PrintHeader(string displayName, int selected, int total, string runLogPath)
	{
		var scope = selected == total ? $"{total} journeys" : $"{selected} of {total} journeys";
		AnsiConsole.WriteLine();
		AnsiConsole.MarkupLine(
			$"{Markup.Escape(displayName)} — {scope} [dim](MobileJourneys {Markup.Escape(TestAssembly.FrameworkVersion)})[/]"
		);
		AnsiConsole.MarkupLine($"[dim]Run log: {Markup.Escape(runLogPath)}[/]");
		AnsiConsole.WriteLine();
	}

	/// <summary>Prints a note that does not bear on the run's outcome.</summary>
	/// <param name="text">The note.</param>
	public static void PrintNote(string text)
	{
		lock (Gate)
		{
			AnsiConsole.MarkupLine($"[yellow]NOTE[/] {Markup.Escape(text)}");
		}
	}

	/// <summary>
	/// Reports an exception no journey produced, which cut the run short: <see cref="Summarize"/> then
	/// fails the run whatever the finished journeys found, unless the reader interrupted it.
	/// </summary>
	/// <param name="fault">The exception.</param>
	public void ReportFault(Exception fault)
	{
		Log.Write($"the run was cut short:\n{fault}");
		lock (Gate)
		{
			faulted = true;
			AnsiConsole.MarkupLine(
				$"[red]FAULT[/] {Markup.Escape($"The run was cut short by {fault.GetType().Name}: {fault.Message}")}"
			);
		}
	}

	/// <summary>The journeys that failed, in the order they finished.</summary>
	public IReadOnlyList<JourneyResult> Failures
	{
		get
		{
			lock (Gate)
			{
				return [.. results.Where(static r => !r.Passed)];
			}
		}
	}

	/// <summary>Reports a step that has finished.</summary>
	/// <param name="step">
	/// Which screenshot the step produced — its device config, container, numbered name, and journey.
	/// </param>
	/// <param name="worker">Which of the device config's workers ran it, 1-based.</param>
	/// <param name="stepNumber">The step's 1-based position.</param>
	/// <param name="totalSteps">How many steps the journey has.</param>
	/// <param name="stepName">The step's bare name, without the number <see cref="TestStep.StepName"/> carries.</param>
	/// <param name="passed">Whether the step's screenshot matched its baseline.</param>
	/// <param name="detail">What went wrong, or <c>null</c> when the step passed.</param>
	/// <param name="error">What the step threw, or <c>null</c> when it threw nothing.</param>
	public void ReportStepCompleted(
		TestStep step,
		int worker,
		int stepNumber,
		int totalSteps,
		string stepName,
		bool passed,
		string? detail,
		Exception? error
	)
	{
		Log.Write(
			step.Config,
			worker,
			$"{step.JourneyName} step {stepNumber}/{totalSteps} {stepName}: {(passed ? "passed" : $"failed — {detail}")}"
				+ (error is null ? string.Empty : $"\n{error}")
		);
		RenderStepCompleted(step, worker, stepNumber, totalSteps, stepName, passed, detail);
	}

	/// <summary>Renders a step that has finished.</summary>
	/// <param name="step">Which screenshot the step produced.</param>
	/// <param name="worker">Which of the device config's workers ran it, 1-based.</param>
	/// <param name="stepNumber">The step's 1-based position.</param>
	/// <param name="totalSteps">How many steps the journey has.</param>
	/// <param name="stepName">The step's bare name.</param>
	/// <param name="passed">Whether the step's screenshot matched its baseline.</param>
	/// <param name="detail">What went wrong, or <c>null</c> when the step passed.</param>
	protected abstract void RenderStepCompleted(
		TestStep step,
		int worker,
		int stepNumber,
		int totalSteps,
		string stepName,
		bool passed,
		string? detail
	);

	/// <summary>
	/// Records a finished journey, writing to the run's log how long it took against how long it was expected to,
	/// and hands it to the subclass to render.
	/// </summary>
	/// <param name="result">The journey's outcome.</param>
	/// <param name="expectedDuration">
	/// How long it was expected to take, from the durations of its passes, or <c>null</c> when it had none.
	/// </param>
	public void ReportJourneyCompleted(JourneyResult result, TimeSpan? expectedDuration)
	{
		var seconds = result.Duration.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture);
		Log.Write(
			result.TestCase.Config,
			$"{result.TestCase.Journey.Name} {(result.Passed ? "passed" : "failed")} in {seconds}s"
				+ (
					expectedDuration is { } expected
						? $", expected {expected.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture)}s"
						: string.Empty
				)
		);
		if (!result.Passed)
		{
			FailureSummary.RecordFailure(result.TestCase);
		}

		lock (Gate)
		{
			results.Add(result);
		}

		RenderJourneyCompleted(result);
	}

	/// <summary>Renders a finished journey.</summary>
	/// <param name="result">The journey's outcome, already added to the tally.</param>
	protected abstract void RenderJourneyCompleted(JourneyResult result);

	/// <summary>
	/// Reports that none of a device config's remaining journeys could be run — the app failed to start on its
	/// devices, say. This fails the run: its journeys produce no results, so without this the summary would see
	/// nothing wrong and report success for a run that tested nothing.
	/// </summary>
	/// <param name="config">The device config whose journeys were abandoned.</param>
	/// <param name="journeyCount">How many journeys it would have run.</param>
	/// <param name="reason">Why it could not run, ready to print.</param>
	public void ReportDeviceConfigSkipped(DeviceConfig config, int journeyCount, string reason)
	{
		Log.Write(config, $"skipped {journeyCount} journeys: {reason}");
		lock (Gate)
		{
			skippedDeviceConfigs++;
		}

		RenderDeviceConfigSkipped(config, journeyCount, reason);
	}

	/// <summary>Renders a device config's abandoned journeys.</summary>
	/// <param name="config">The device config whose journeys were abandoned.</param>
	/// <param name="journeyCount">How many journeys it would have run.</param>
	/// <param name="reason">Why it could not run, ready to print.</param>
	protected abstract void RenderDeviceConfigSkipped(DeviceConfig config, int journeyCount, string reason);

	/// <summary>
	/// Notes that a worker's device is up and its journeys are about to start, and again each time that worker's
	/// session is replaced. Devices start inside the display rather than before it,
	/// so without this a row would still read as starting until its first step finished — most of a
	/// minute later.
	/// </summary>
	/// <param name="config">The device config the worker belongs to.</param>
	/// <param name="worker">The worker whose device came up, or whose session was replaced, 1-based.</param>
	public void ReportWorkerReady(DeviceConfig config, int worker)
	{
		Log.Write(config, worker, "ready to run journeys");
		RenderWorkerReady(config, worker);
	}

	/// <summary>Renders a worker whose device is up, or whose session was replaced.</summary>
	/// <param name="config">The device config the worker belongs to.</param>
	/// <param name="worker">The worker whose device came up, or whose session was replaced, 1-based.</param>
	protected virtual void RenderWorkerReady(DeviceConfig config, int worker) { }

	/// <summary>Notes that a device is being started for a new worker of a device config.</summary>
	/// <param name="config">The device config the worker belongs to.</param>
	/// <param name="worker">The new worker, 1-based.</param>
	public void ReportDeviceStarting(DeviceConfig config, int worker)
	{
		Log.Write(config, worker, "starting the device");
		RenderDeviceStarting(config, worker);
	}

	/// <summary>Renders a device starting for a new worker.</summary>
	/// <param name="config">The device config the worker belongs to.</param>
	/// <param name="worker">The new worker, 1-based.</param>
	protected virtual void RenderDeviceStarting(DeviceConfig config, int worker) { }

	/// <summary>Notes that a worker found no journeys left, and its device has been shut down.</summary>
	/// <param name="config">The device config the worker belonged to.</param>
	/// <param name="worker">The worker, 1-based.</param>
	public void ReportWorkerFinished(DeviceConfig config, int worker)
	{
		Log.Write(config, worker, "no journeys left, device shut down");
		RenderWorkerFinished(config, worker);
	}

	/// <summary>Renders a worker that found no journeys left.</summary>
	/// <param name="config">The device config the worker belonged to.</param>
	/// <param name="worker">The worker, 1-based.</param>
	protected virtual void RenderWorkerFinished(DeviceConfig config, int worker) { }

	/// <summary>
	/// Notes that a worker's session start failed and is being tried again. A retry waits out the
	/// device's boot, so without this the worker reads as merely slow to start for a minute or more.
	/// </summary>
	/// <param name="config">The device config the worker belongs to.</param>
	/// <param name="worker">The worker being retried, 1-based.</param>
	/// <param name="reason">Why the attempt failed, ready to print.</param>
	public void ReportWorkerRetrying(DeviceConfig config, int worker, string reason)
	{
		Log.Write(config, worker, $"retrying: {reason}");
		RenderWorkerRetrying(config, worker, reason);
	}

	/// <summary>Renders a worker being retried.</summary>
	/// <param name="config">The device config the worker belongs to.</param>
	/// <param name="worker">The worker being retried, 1-based.</param>
	/// <param name="reason">Why the attempt failed, ready to print.</param>
	protected virtual void RenderWorkerRetrying(DeviceConfig config, int worker, string reason) { }

	/// <summary>
	/// Notes that a worker has taken a journey and is setting its device and the app up for it.
	/// Nothing is reported between here and the journey's first finished step — a minute or more of
	/// theme, backend and app launch — so without this a worker reads as stuck on whatever it said
	/// last.
	/// </summary>
	/// <param name="config">The device config the worker belongs to.</param>
	/// <param name="worker">The worker that took the journey, 1-based.</param>
	/// <param name="journeyName">The journey being prepared.</param>
	public void ReportJourneyStarting(DeviceConfig config, int worker, string journeyName)
	{
		Log.Write(config, worker, $"{journeyName} starting");
		RenderJourneyStarting(config, worker, journeyName);
	}

	/// <summary>Renders a worker setting a journey up.</summary>
	/// <param name="config">The device config the worker belongs to.</param>
	/// <param name="worker">The worker that took the journey, 1-based.</param>
	/// <param name="journeyName">The journey being prepared.</param>
	protected virtual void RenderJourneyStarting(DeviceConfig config, int worker, string journeyName) { }

	/// <summary>
	/// Notes that one of a device config's workers is gone for the rest of the run — its device would not
	/// come up, or its session died more times than it may recover from. The device config's other
	/// workers take the journeys it would have run, so this does not fail the run by itself.
	/// </summary>
	/// <param name="config">The device config the worker belonged to.</param>
	/// <param name="worker">The worker's 1-based index.</param>
	/// <param name="reason">Why it is gone, ready to print.</param>
	public void ReportWorkerLost(DeviceConfig config, int worker, string reason)
	{
		Log.Write(config, worker, $"lost: {reason}");
		RenderWorkerLost(config, worker, reason);
	}

	/// <summary>Renders a worker that is gone for the rest of the run.</summary>
	/// <param name="config">The device config the worker belonged to.</param>
	/// <param name="worker">The worker's 1-based index.</param>
	/// <param name="reason">Why it is gone, ready to print.</param>
	protected virtual void RenderWorkerLost(DeviceConfig config, int worker, string reason) { }

	/// <summary>
	/// Takes a device config's timing record once its last worker has finished, for the end-of-run report.
	/// </summary>
	/// <param name="config">The device config whose part of the run finished.</param>
	/// <param name="deviceConfigTimings">What its sessions recorded.</param>
	public void ReportDeviceConfigFinished(DeviceConfig config, DeviceConfigTimings deviceConfigTimings)
	{
		deviceConfigTimings.Finish();
		lock (Gate)
		{
			timings[config] = deviceConfigTimings;
		}
	}

	/// <summary>
	/// Records that the reader interrupted the run, which from here on reports only the journeys
	/// that finished and exits with <see cref="InterruptedExitCode"/>.
	/// </summary>
	public void ReportInterruption()
	{
		Log.Write("interrupted by the reader");
		lock (Gate)
		{
			interrupted = true;
		}

		RenderInterruption();
	}

	/// <summary>Tells the reader the run is stopping, and that a second Ctrl+C quits at once.</summary>
	protected virtual void RenderInterruption() =>
		PrintNote("Stopping each journey at its next wait and closing its session. Press Ctrl+C again to quit now.");

	/// <summary>
	/// Runs the fan-out across device configs inside whatever display this reporter keeps on screen for its
	/// duration.
	/// </summary>
	/// <param name="body">The fan-out to run.</param>
	/// <returns>A task completing when the fan-out has finished and the display has been torn down.</returns>
	public virtual Task RunAsync(Func<Task> body) => body();

	/// <summary>
	/// Prints the end-of-run summary: each failure's explanation, then the banner indexing the
	/// failed journeys by device config, then how long the run spent waiting on each device config's devices, then
	/// where the run log is, then the verdict as the last line.
	/// </summary>
	/// <returns>
	/// The process exit code — <see cref="InterruptedExitCode"/> when the reader interrupted the run,
	/// else 0 when everything passed, and 1 when a journey failed, a device config's journeys were abandoned or a fault
	/// cut the run short.
	/// </returns>
	public int Summarize()
	{
		var failed = Failures;
		RenderFailureDetails(failed);
		FailureSummary.Print(Console.Out);
		ReportTimings();
		var journeys = results.Count == 1 ? "journey" : "journeys";
		var abandoned =
			skippedDeviceConfigs == 0 ? ""
			: skippedDeviceConfigs == 1 ? " The journeys of 1 device config were abandoned."
			: $" The journeys of {skippedDeviceConfigs} device configs were abandoned.";
		AnsiConsole.MarkupLine(
			$"[dim]Run log: {Markup.Escape(Log.FilePath)}[/]"
				+ (Log.Failure is { } failure ? $" [yellow]({Markup.Escape(failure)})[/]" : string.Empty)
		);
		AnsiConsole.MarkupLine(
			interrupted ? $"[yellow]Interrupted after {results.Count} {journeys}, {failed.Count} of them failed.[/]"
			: faulted
				? $"[red]The run was cut short after {results.Count} {journeys}, {failed.Count} of them failed.[/]"
			: failed.Count == 0 && skippedDeviceConfigs == 0 ? $"[green]All {results.Count} {journeys} passed.[/]"
			: $"[red]{failed.Count} of {results.Count} {journeys} failed.{abandoned}[/]"
		);
		var exitCode =
			interrupted ? InterruptedExitCode
			: !faulted && failed.Count == 0 && skippedDeviceConfigs == 0 ? 0
			: 1;
		Log.Write($"finished with exit code {exitCode}");
		RenderRunFinished(exitCode);
		return exitCode;
	}

	/// <summary>Renders the verdict the run is about to exit with.</summary>
	/// <param name="exitCode">The process exit code — 0 when everything passed.</param>
	protected virtual void RenderRunFinished(int exitCode) { }

	/// <summary>
	/// Prints every failure's explanation in full. Overridden to print nothing where the failures
	/// are browsable on demand instead.
	/// </summary>
	/// <param name="failed">The failed journeys.</param>
	protected virtual void RenderFailureDetails(IReadOnlyList<JourneyResult> failed)
	{
		AnsiConsole.WriteLine();
		foreach (var result in failed.OrderBy(static r => r.TestCase.Uid, StringComparer.Ordinal))
		{
			AnsiConsole.MarkupLine($"[red]FAIL[/] {Markup.Escape(result.TestCase.Uid)}");
			AnsiConsole.WriteLine(Indent(result.Explanation));
		}
	}

	/// <summary>
	/// Prints how long the run spent waiting on each device config's devices. The lookup columns are the device's
	/// own speed, whatever the app was doing, so a device that has slowed shows there before it shows
	/// as timeouts; the wait columns say how close the run came to the budget; and the times of each device config's
	/// part of the run and of the whole run are what the run's device limit is weighed against.
	/// </summary>
	private void ReportTimings()
	{
		List<(string Name, int Journeys, DeviceConfigTimings.Summary Figures, TimeSpan Budget)> rows;
		lock (Gate)
		{
			rows =
			[
				.. timings
					.Select(entry =>
						(
							entry.Key.Name,
							results.Count(result => result.TestCase.Config == entry.Key),
							entry.Value.Summarize(),
							entry.Value.WaitBudget
						)
					)
					.OrderBy(row => row.Name, StringComparer.Ordinal),
			];
		}

		if (rows.Count == 0)
		{
			return;
		}

		var table = new Table().Border(TableBorder.Rounded).BorderColor(Color.Grey);
		_ = table.AddColumn(new TableColumn("Device config").NoWrap());
		foreach (
			var header in new[]
			{
				"Journeys",
				"Time",
				"Lookup p50",
				"Lookup max",
				"Wait avg",
				"Wait max",
				"Timed out",
				"Budget",
			}
		)
		{
			_ = table.AddColumn(new TableColumn(header).RightAligned().NoWrap());
		}

		foreach (var (name, journeys, figures, budget) in rows)
		{
			var longestWait =
				figures.Waits == 0
					? "–"
					: $"{Duration(figures.WaitMax)} {figures.LongestWaitKind.ToString().ToLowerInvariant()}"
						+ $" ({Math.Round(figures.WaitMax / budget * 100)}% of budget)";
			_ = table.AddRow(
				Markup.Escape(name),
				journeys.ToString(CultureInfo.InvariantCulture),
				Duration(figures.Elapsed),
				Duration(figures.LookupMedian),
				Duration(figures.LookupMax),
				Duration(figures.WaitAverage),
				Markup.Escape(longestWait),
				figures.WaitsTimedOut.ToString(CultureInfo.InvariantCulture),
				Duration(budget)
			);
		}

		AnsiConsole.WriteLine();
		AnsiConsole.Write(table);
		AnsiConsole.MarkupLine($"[dim]Run time {Duration(runStopwatch.Elapsed)}.[/]");
		AnsiConsole.WriteLine();
	}

	/// <summary>Words a duration the way the timing report reads: <c>0.4s</c>, <c>12.3s</c>, <c>17m 3s</c>.</summary>
	/// <param name="duration">The duration to word.</param>
	/// <returns>The duration, in seconds to one decimal under a minute and in minutes and seconds from there.</returns>
	internal static string Duration(TimeSpan duration) =>
		duration.TotalMinutes < 1
			? duration.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture) + "s"
			: $"{(int)duration.TotalMinutes}m {duration.Seconds}s";

	/// <summary>Indents every line of a block of text by four spaces, trimming trailing space.</summary>
	/// <param name="text">The text to indent.</param>
	/// <returns>The indented text.</returns>
	protected static string Indent(string text) =>
		string.Join('\n', text.Split('\n').Select(static line => "    " + line.TrimEnd()));
}
