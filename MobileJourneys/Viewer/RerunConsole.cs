using System.Text.Json;
using MobileJourneys.Framework;
using Spectre.Console;

namespace MobileJourneys.Viewer;

/// <summary>
/// Shows a rerun's progress on the review server's own console. A rerun runs in a child process
/// whose output is a pipe and which therefore reports over HTTP, having no terminal to draw a table
/// on; the table is built here instead, from the same events the page is driven by.
/// </summary>
/// <remarks>
/// There is no table until the run declares its device config totals, which is a build away from the
/// child starting. The child's output shows until then, and goes on showing for a rerun that never
/// reported at all — one that failed to build. What the child writes while the table is up — its
/// end-of-run summary: failure details, timings, verdict — is held and written once the table is
/// down.
/// </remarks>
/// <param name="config">The suite, used to resolve the device config an event names.</param>
internal sealed class RerunConsole(FrameworkConfig config)
{
	/// <summary>How long to let the live display finish its last redraw before writing under it.</summary>
	private static readonly TimeSpan TeardownTimeout = TimeSpan.FromSeconds(5);

	/// <summary>Completed when the child exits, which is what brings the table down.</summary>
	private readonly TaskCompletionSource finished = new(TaskCreationOptions.RunContinuationsAsynchronously);

	/// <summary>Guards the two fields the display is started and awaited through.</summary>
	private readonly Lock gate = new();

	private DeviceConfigStatusTable? table;

	private Task? display;

	/// <summary>The child's lines written while the table was up, to be shown once it is down.</summary>
	private readonly List<string> heldLines = [];

	/// <summary>Announces the rerun that is starting.</summary>
	/// <param name="description">What is being rerun, as the page describes it.</param>
	internal static void Announce(string description)
	{
		AnsiConsole.WriteLine();
		AnsiConsole.MarkupLine($"[cyan]Rerunning[/] {Markup.Escape(description)}");
	}

	/// <summary>
	/// Writes one line of the child's output, or holds it for <see cref="Finish"/> while the table is up.
	/// </summary>
	/// <param name="text">The line, as the child wrote it.</param>
	internal void Line(string text)
	{
		lock (gate)
		{
			if (table is null)
			{
				WriteRaw(text);
			}
			else
			{
				heldLines.Add(text);
			}
		}
	}

	/// <summary>
	/// Applies one reported event to the table, ignoring the ones it does not draw. Called on the
	/// thread that received the event, in the order the run produced them.
	/// </summary>
	/// <param name="json">The event as the run serialized it.</param>
	internal void Consume(string json)
	{
		using var document = JsonDocument.Parse(json);
		var root = document.RootElement;
		var type = Text(root, "type");
		if (type == "run-started")
		{
			Start(root);
			return;
		}

		DeviceConfigStatusTable? current;
		lock (gate)
		{
			current = table;
		}

		if (current is null || FindDeviceConfig(root) is not { } deviceConfig)
		{
			return;
		}

		switch (type)
		{
			case "worker-ready":
				current.Ready(deviceConfig, Number(root, "worker"));
				return;
			case "device-starting":
				current.DeviceStarting(deviceConfig, Number(root, "worker"));
				return;
			case "worker-finished":
				current.WorkerFinished(deviceConfig, Number(root, "worker"));
				return;
			case "worker-retrying":
				current.Retrying(deviceConfig, Number(root, "worker"), Text(root, "reason") ?? string.Empty);
				return;
			case "journey-starting":
				current.Preparing(deviceConfig, Number(root, "worker"), Text(root, "journey") ?? string.Empty);
				return;
			case "worker-lost":
				current.Lost(deviceConfig, Number(root, "worker"), Text(root, "reason") ?? string.Empty);
				return;
			case "device-config-skipped":
				current.Abandoned(deviceConfig, Text(root, "reason") ?? string.Empty);
				return;
			case "step-completed":
				current.Step(
					deviceConfig,
					Number(root, "worker"),
					Text(root, "journey") ?? string.Empty,
					Number(root, "number"),
					Number(root, "totalSteps"),
					Text(root, "name") ?? string.Empty
				);
				return;
			case "journey-completed":
				current.JourneyDone(deviceConfig, root.TryGetProperty("passed", out var passed) && passed.GetBoolean());
				return;
			default:
				return;
		}
	}

	/// <summary>
	/// Brings the table down, writes the child's end-of-run summary under it, and states how the rerun ended. Blocks briefly while the display
	/// finishes, so the verdict is not written into a table still redrawing itself.
	/// </summary>
	/// <param name="exitCode">The exit code <c>dotnet run</c> returned.</param>
	internal void Finish(int exitCode)
	{
		_ = finished.TrySetResult();
		Task? pending;
		lock (gate)
		{
			pending = display;
		}

		_ = pending?.Wait(TeardownTimeout);
		string[] held;
		lock (gate)
		{
			held = [.. heldLines];
		}

		foreach (var line in held)
		{
			WriteRaw(line);
		}

		AnsiConsole.MarkupLine(
			exitCode == 0 ? "[green]Rerun finished.[/]" : $"[red]Rerun finished with exit code {exitCode}.[/]"
		);
		AnsiConsole.WriteLine();
	}

	/// <summary>
	/// Puts the table up, sized by the totals the run declares as it starts. Every later event needs
	/// it, so a run whose device configs all resolve to nothing leaves the child's output showing instead.
	/// </summary>
	/// <param name="root">The <c>run-started</c> event.</param>
	private void Start(JsonElement root)
	{
		// Without a terminal there is nothing to redraw into, and the child's own output — which keeps
		// flowing while no table is up — is the better record anyway.
		if (!SuiteRunner.IsInteractive || !root.TryGetProperty("deviceConfigs", out var declared))
		{
			return;
		}

		var seeded = declared
			.EnumerateArray()
			.Select(entry => (Config: config.FindDeviceConfig(Text(entry, "config")), Total: Number(entry, "journeys")))
			.Where(entry => entry.Config is not null)
			.Select(entry => (entry.Config!, entry.Total))
			.ToList();
		if (seeded.Count == 0)
		{
			return;
		}

		var started = new DeviceConfigStatusTable(seeded);
		lock (gate)
		{
			table = started;
			display = Task.Run(async () =>
			{
				try
				{
					await started.RunAsync(() => finished.Task).ConfigureAwait(false);
				}
				catch (Exception ex)
				{
					RunReporter.PrintNote($"the rerun's console display stopped: {ex.Message}");
				}
			});
		}
	}

	/// <summary>Writes a line the child has already rendered.</summary>
	/// <param name="text">The line.</param>
	/// <remarks>
	/// Not through Spectre: a second pass would read the line's brackets as markup and re-wrap its
	/// paths at the profile width.
	/// </remarks>
	private static void WriteRaw(string text) => Console.WriteLine(text);

	private DeviceConfig? FindDeviceConfig(JsonElement root) => config.FindDeviceConfig(Text(root, "config"));

	private static string? Text(JsonElement root, string name) =>
		root.TryGetProperty(name, out var value) ? value.GetString() : null;

	private static int Number(JsonElement root, string name) =>
		root.TryGetProperty(name, out var value) ? value.GetInt32() : 0;
}
