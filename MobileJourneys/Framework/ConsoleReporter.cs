using System.Globalization;
using Spectre.Console;

namespace MobileJourneys.Framework;

/// <summary>
/// Renders a run as sequential lines — one per finished step, one per finished journey. Used
/// when the command is not run interactively.
/// </summary>
/// <param name="log">The run's log.</param>
internal sealed class ConsoleReporter(RunLog log) : RunReporter(log)
{
	/// <summary>Width the device config's tag is padded to, so journey names line up across device configs.</summary>
	private const int TagWidth = 20;

	/// <inheritdoc/>
	protected override void RenderStepCompleted(
		TestStep step,
		int worker,
		int stepNumber,
		int totalSteps,
		string stepName,
		bool passed,
		string? detail
	)
	{
		var mark = passed ? "[green]✓[/]" : "[red]✗[/]";
		var tag = Markup.Escape(Tag($"{step.Config.Name} #{worker}"));
		var name = Markup.Escape(step.JourneyName).PadRight(18);
		var line = $"  {mark} [dim]{tag}[/] {name} [dim]{stepNumber}/{totalSteps}[/]  {Markup.Escape(stepName)}";
		lock (Gate)
		{
			AnsiConsole.MarkupLine(passed || detail is null ? line : $"{line} — [red]{Markup.Escape(detail)}[/]");
		}
	}

	/// <inheritdoc/>
	protected override void RenderJourneyCompleted(JourneyResult result)
	{
		var mark = result.Passed ? "[green]PASS[/]" : "[red]FAIL[/]";
		var seconds = result.Duration.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture);
		var name = Markup.Escape(result.TestCase.Journey.Name).PadRight(18);
		lock (Gate)
		{
			AnsiConsole.MarkupLine(
				$"{mark} {Markup.Escape(Tag(result.TestCase.Config.Name))} {name} [dim]{seconds}s[/]"
			);
		}
	}

	/// <inheritdoc/>
	protected override void RenderWorkerRetrying(DeviceConfig config, int worker, string reason)
	{
		lock (Gate)
		{
			AnsiConsole.MarkupLine($"[yellow]RETRY[/] {Markup.Escape($"{WorkerLabel(config, worker)} — {reason}")}");
		}
	}

	/// <inheritdoc/>
	protected override void RenderWorkerLost(DeviceConfig config, int worker, string reason)
	{
		lock (Gate)
		{
			AnsiConsole.MarkupLine($"[yellow]LOST[/] {Markup.Escape($"{WorkerLabel(config, worker)} — {reason}")}");
		}
	}

	/// <inheritdoc/>
	protected override void RenderDeviceConfigSkipped(DeviceConfig config, int journeyCount, string reason)
	{
		lock (Gate)
		{
			AnsiConsole.MarkupLine(
				$"[yellow]SKIP[/] {Markup.Escape($"{config} — skipped {journeyCount} journeys because {reason}")}"
			);
		}
	}

	private static string Tag(string label) => label.PadRight(TagWidth);

	/// <summary>Names a worker, for lines that stand on their own.</summary>
	private static string WorkerLabel(DeviceConfig config, int worker) => $"{config} worker {worker}";
}
