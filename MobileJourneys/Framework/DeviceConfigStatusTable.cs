using System.Globalization;
using Spectre.Console;

namespace MobileJourneys.Framework;

/// <summary>
/// A table that redraws in place: one row per device config, showing how many of its journeys are
/// done, still to come, and failed, plus the step each of its workers is on right now. Owns the
/// wording and colouring of a row's current-activity cell as well as the layout, so both of its
/// drivers — <see cref="LiveStatusReporter"/> for a run in this process, and the review server for
/// the events a rerun posts back — render the same table.
/// </summary>
/// <param name="configs">Each device config the run will use, and how many journeys will run on its devices.</param>
internal sealed class DeviceConfigStatusTable(IEnumerable<(DeviceConfig Config, int Total)> configs)
{
	private const int RefreshIntervalMs = 150;

	/// <summary>Narrowest the current-step column is allowed to get on a cramped terminal.</summary>
	private const int MinCurrentWidth = 20;

	/// <summary>What a device config's row shows once it has no journeys left to run, as markup.</summary>
	private const string Finished = "[green]all journeys completed[/]";

	/// <summary>The count columns, which are never wider than their headers.</summary>
	private static readonly string[] CountHeaders = ["Total", "Done", "Left", "Fail"];

	/// <summary>Guards the rows against the workers' threads, and the server's request threads.</summary>
	private readonly Lock gate = new();

	private readonly Dictionary<DeviceConfig, DeviceConfigProgress> rows = configs.ToDictionary(
		static entry => entry.Config,
		static entry => new DeviceConfigProgress(entry.Config.Name, entry.Total)
	);

	private bool stopping;

	/// <summary>One row of the table: a device config's totals and what each of its workers is doing.</summary>
	/// <param name="name">The device config's label.</param>
	/// <param name="total">How many journeys it will run.</param>
	private sealed class DeviceConfigProgress(string name, int total)
	{
		public string Name { get; } = name;

		public int Total { get; } = total;

		public int Done { get; set; }

		public int Failed { get; set; }

		/// <summary>
		/// What each worker is doing, by index, as markup: every worker whose device is running, and every lost worker
		/// whose index no later worker has taken.
		/// </summary>
		public Dictionary<int, string> Current { get; } = [];

		/// <summary>
		/// Markup that stands in for every worker's line once the device config's part of the run as a whole has an
		/// outcome.
		/// </summary>
		public string? Outcome { get; set; }

		public bool Abandoned { get; set; }

		public string Cell =>
			Outcome
			?? (
				Current.Count == 0 ? AsPhase("waiting for a device…")
				: Current.Count == 1 ? Current.Values.Single()
				: string.Join(
					'\n',
					Current.OrderBy(static line => line.Key).Select(static line => $"[dim]{line.Key}:[/] {line.Value}")
				)
			);
	}

	/// <summary>Keeps the table on screen, redrawing it, for as long as <paramref name="body"/> runs.</summary>
	/// <param name="body">The work whose progress the table is showing.</param>
	/// <returns>A task completing when the body has finished and the display has been torn down.</returns>
	public async Task RunAsync(Func<Task> body) =>
		await AnsiConsole
			.Live(BuildTable())
			.AutoClear(false)
			.StartAsync(async context =>
			{
				using var refreshing = new CancellationTokenSource();
				var pump = PumpAsync(context, refreshing.Token);
				try
				{
					await body().ConfigureAwait(false);
				}
				finally
				{
					await refreshing.CancelAsync().ConfigureAwait(false);
					await pump.ConfigureAwait(false);
					// The last render stays on screen after the run, when a second Ctrl+C no longer applies.
					lock (gate)
					{
						stopping = false;
					}

					context.UpdateTarget(BuildTable());
				}
			})
			.ConfigureAwait(false);

	/// <summary>Shows a worker's device as up, with the app being made ready on it.</summary>
	/// <param name="config">The device config the worker belongs to.</param>
	/// <param name="worker">The worker's 1-based index.</param>
	public void Ready(DeviceConfig config, int worker) =>
		SetCurrent(config, worker, AsPhase("device up — preparing it…"));

	/// <summary>
	/// Shows a worker as setting a journey up: its device's theme and font size, its backend's data,
	/// and the app relaunched onto the journey's first screen. That is part of the first step, which
	/// reports nothing until it finishes, so without this the row would hold the step it last
	/// finished — or nothing at all, on the first journey — for as long as the preparation takes.
	/// </summary>
	/// <param name="config">The device config the worker belongs to.</param>
	/// <param name="worker">The worker's 1-based index.</param>
	/// <param name="journeyName">The journey being prepared.</param>
	public void Preparing(DeviceConfig config, int worker, string journeyName) =>
		SetCurrent(config, worker, $"{AsName(journeyName)} {AsPhase("— launching the app…")}");

	/// <summary>Adds a line for a new worker of a device config, showing its device starting.</summary>
	/// <param name="config">The device config the worker belongs to.</param>
	/// <param name="worker">The worker's 1-based index.</param>
	public void DeviceStarting(DeviceConfig config, int worker) =>
		SetCurrent(config, worker, AsPhase("starting the device…"));

	/// <summary>
	/// Removes the line of a worker that found no journeys left. A row left with no lines while its journeys are still
	/// to run shows as waiting for a device.
	/// </summary>
	/// <param name="config">The device config the worker belonged to.</param>
	/// <param name="worker">The worker's 1-based index.</param>
	public void WorkerFinished(DeviceConfig config, int worker)
	{
		lock (gate)
		{
			if (rows.TryGetValue(config, out var row))
			{
				_ = row.Current.Remove(worker);
			}
		}
	}

	/// <summary>Shows a worker as trying its session again.</summary>
	/// <param name="config">The device config the worker belongs to.</param>
	/// <param name="worker">The worker's 1-based index.</param>
	/// <param name="reason">Why the previous attempt failed.</param>
	public void Retrying(DeviceConfig config, int worker, string reason) =>
		SetCurrent(config, worker, AsProblem($"retrying — {reason}"));

	/// <summary>Shows the step a worker has just finished.</summary>
	/// <param name="config">The device config of the device the step ran on.</param>
	/// <param name="worker">The worker that ran it, 1-based.</param>
	/// <param name="journeyName">The journey the step belongs to.</param>
	/// <param name="stepNumber">The step's 1-based position.</param>
	/// <param name="totalSteps">How many steps the journey has.</param>
	/// <param name="stepName">The step's bare name.</param>
	public void Step(
		DeviceConfig config,
		int worker,
		string journeyName,
		int stepNumber,
		int totalSteps,
		string stepName
	) => SetCurrent(config, worker, $"{AsName(journeyName)} [dim]{stepNumber}/{totalSteps}[/] {AsName(stepName)}");

	/// <summary>
	/// Shows a worker as gone for the rest of the run, its line kept until a fresh device takes its index, so the
	/// others do not move.
	/// </summary>
	/// <param name="config">The device config the worker belonged to.</param>
	/// <param name="worker">The worker's 1-based index.</param>
	/// <param name="reason">Why it is gone.</param>
	public void Lost(DeviceConfig config, int worker, string reason) =>
		SetCurrent(config, worker, AsProblem($"lost — {reason}"));

	/// <summary>The current-activity cell's markup as the table renders it, one line per worker.</summary>
	/// <param name="config">The device config whose cell to read.</param>
	internal string CurrentCell(DeviceConfig config)
	{
		lock (gate)
		{
			return rows[config].Cell;
		}
	}

	/// <summary>Counts a finished journey against its device config's totals.</summary>
	/// <param name="config">The device config of the device the journey ran on.</param>
	/// <param name="passed">Whether it passed.</param>
	public void JourneyDone(DeviceConfig config, bool passed)
	{
		lock (gate)
		{
			if (rows.TryGetValue(config, out var row))
			{
				row.Done++;
				if (!passed)
				{
					row.Failed++;
				}

				// Left alone between journeys, where the step it last finished is the truest answer to
				// what its devices are doing.
				if (row.Done == row.Total)
				{
					row.Outcome = Finished;
				}
			}
		}
	}

	/// <summary>Shows a device config's remaining journeys as abandoned, never to run.</summary>
	/// <param name="config">The device config whose journeys were abandoned.</param>
	/// <param name="reason">Why it could not run.</param>
	public void Abandoned(DeviceConfig config, string reason)
	{
		lock (gate)
		{
			if (rows.TryGetValue(config, out var row))
			{
				row.Abandoned = true;
				row.Outcome = AsProblem(reason);
			}
		}
	}

	/// <summary>Shows under the table that the run is stopping, and how to quit it at once.</summary>
	public void Stopping()
	{
		lock (gate)
		{
			stopping = true;
		}
	}

	private void SetCurrent(DeviceConfig config, int worker, string text)
	{
		lock (gate)
		{
			if (rows.TryGetValue(config, out var row))
			{
				row.Current[worker] = text;
			}
		}
	}

	private async Task PumpAsync(LiveDisplayContext context, CancellationToken cancellationToken)
	{
		while (true)
		{
			try
			{
				await Task.Delay(RefreshIntervalMs, cancellationToken).ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				return;
			}

			context.UpdateTarget(BuildTable());
		}
	}

	private Table BuildTable()
	{
		var table = new Table().Border(TableBorder.Rounded).BorderColor(Color.Grey);
		_ = table.AddColumn(new TableColumn("Device config").NoWrap());
		foreach (var header in CountHeaders)
		{
			_ = table.AddColumn(new TableColumn(header).RightAligned().NoWrap());
		}
		_ = table.AddColumn(new TableColumn("Current").Width(CurrentWidth()));

		lock (gate)
		{
			if (stopping)
			{
				_ = table.Caption("[yellow]Stopping… press Ctrl+C again to quit now.[/]");
			}

			foreach (var row in rows.Values.OrderBy(static r => r.Name, StringComparer.Ordinal))
			{
				var left = row.Abandoned ? 0 : row.Total - row.Done;
				_ = table.AddRow(
					new Markup(Markup.Escape(row.Name)),
					Count(row.Total, "grey"),
					Count(row.Done, "green"),
					Count(left, left == 0 ? "grey" : "default"),
					Count(row.Failed, row.Failed == 0 ? "grey" : "red"),
					new Markup(row.Cell).Ellipsis()
				);
			}
		}

		return table;
	}

	private static Markup Count(int value, string colour) =>
		new($"[{colour}]{value.ToString(CultureInfo.InvariantCulture)}[/]");

	private static string AsName(string name) => $"[blue]{Markup.Escape(name)}[/]";

	private static string AsPhase(string text) => $"[grey]{Markup.Escape(text)}[/]";

	private static string AsProblem(string text) => $"[yellow]{Markup.Escape(text)}[/]";

	/// <summary>
	/// How much of the console the current-step column gets: everything the other columns do not need.
	/// </summary>
	/// <remarks>
	/// Worked out here because a <see cref="Table"/> has no notion of a column that absorbs the slack
	/// — its only levers are <c>Expand</c>, a table width, and per-column width, wrap and alignment.
	/// <c>Expand</c> shares the spare space across every column in proportion to what each is holding,
	/// so a column whose text keeps changing length keeps changing everyone else's width with it, and
	/// the table visibly shifts on each of the several redraws a second. Pinning this one column is
	/// what holds the rest still.
	/// </remarks>
	/// <returns>The width to give the column.</returns>
	private int CurrentWidth()
	{
		// A border between each pair of columns plus the two outer edges, and a space either side of
		// all six columns.
		const int Furniture = 7 + (2 * 6);
		var widest = Math.Max("Device config".Length, rows.Values.Max(static row => row.Name.Length));
		var counts = CountHeaders.Sum(static header => header.Length);
		return Math.Max(MinCurrentWidth, AnsiConsole.Profile.Width - Furniture - widest - counts);
	}
}
