using System.Diagnostics.CodeAnalysis;

namespace MobileJourneys.Framework;

/// <summary>
/// Shares a run's device limit between its device configs: decides which device config each device is started for,
/// and starts a further device for a device config only when that is expected to let the run finish sooner. Writes
/// each decision, and how each worker's start went, to the run's log. Its members may be called from any worker's
/// thread.
/// </summary>
/// <param name="deviceLimit">How many devices may be running at once.</param>
/// <param name="configRuns">The parts of the run that use each device config.</param>
/// <param name="durationHistory">The journeys' recorded durations, which the expected durations come from.</param>
/// <param name="log">The run's log.</param>
/// <param name="clock">The clock starts and journeys are timed on.</param>
internal sealed class DeviceAllocator(
	int deviceLimit,
	IReadOnlyList<DeviceConfigRun> configRuns,
	JourneyDurationHistory durationHistory,
	RunLog log,
	TimeProvider clock
)
{
	private readonly Lock gate = new();

	private readonly Dictionary<DeviceConfigRun, SortedDictionary<int, WorkerState>> workers =
		deviceLimit < 1
			? throw new ArgumentOutOfRangeException(
				nameof(deviceLimit),
				deviceLimit,
				"A run needs a device limit of at least 1."
			)
		: configRuns.Count == 0
			? throw new ArgumentException("A run needs at least one device config.", nameof(configRuns))
		: configRuns.ToDictionary(static configRun => configRun, static _ => new SortedDictionary<int, WorkerState>());

	private readonly Dictionary<DeviceConfigRun, TimeSpan> slowestStarts = [];

	private bool stopped;

	/// <summary>
	/// Counts a device as starting for the device config that needs one most, if fewer than the limit are starting or
	/// ready. A device config with journeys waiting and no device goes first, in the order of the device configs.
	/// Otherwise the one expected to finish last gets a device if the estimate says one more lets it finish sooner;
	/// while no journey of the run has an expected duration, the one with the most journeys waiting for each device it
	/// has gets one if it has more journeys waiting than devices. A device config that has lost two workers gets none.
	/// Writes each decision to the run's log, with the estimates behind it or the rule that made it, and starts the
	/// clock of the device config's <see cref="DeviceConfigRun.Timings"/> with its first device.
	/// </summary>
	/// <param name="configRun">The part of the run that uses the device config the device is for.</param>
	/// <param name="worker">
	/// The new worker's 1-based index: the lowest that none of the config's counted devices holds, so a fresh device
	/// takes the index of a worker that was lost.
	/// </param>
	/// <returns>Whether a device was counted; <c>false</c> when the limit is reached or no config needs one.</returns>
	public bool TryAllocate(out DeviceConfigRun configRun, out int worker)
	{
		lock (gate)
		{
			configRun = configRuns[0];
			worker = 0;
			if (stopped || workers.Values.Sum(static counted => counted.Count) >= deviceLimit)
			{
				return false;
			}

			var now = clock.GetTimestamp();
			if (Decide() is not { } decision)
			{
				return false;
			}

			if (!decision.Start)
			{
				log.Write(decision.ConfigRun.Config, $"{decision.Reason}: not starting one");
				return false;
			}

			configRun = decision.ConfigRun;
			var counted = workers[configRun];
			worker = 1;
			while (counted.ContainsKey(worker))
			{
				worker++;
			}

			counted.Add(
				worker,
				new WorkerState
				{
					StartedAt = now,
					ExpectedStart = slowestStarts.TryGetValue(configRun, out var slowest) ? slowest : null,
				}
			);
			configRun.Timings.Start();
			log.Write(configRun.Config, $"{decision.Reason}: starting worker {worker}");
			return true;

			Decision? Decide()
			{
				foreach (var candidate in configRuns)
				{
					if (workers[candidate].Count == 0 && MayGetDevice(candidate))
					{
						return new Decision(
							candidate,
							true,
							$"{Pluralize(candidate.WaitingJourneys.Count, "journey")} waiting on no device"
						);
					}
				}

				List<TimeSpan> runDurations =
				[
					.. configRuns
						.SelectMany(static candidate => candidate.Journeys)
						.Select(durationHistory.GetExpectedDuration)
						.OfType<TimeSpan>(),
				];
				return runDurations.Count == 0 ? DecideByCounting() : DecideByEstimate(Average(runDurations));
			}

			Decision? DecideByCounting()
			{
				// Cross-multiplying compares the waiting-per-device ratios in integers.
				DeviceConfigRun? chosen = null;
				foreach (
					var candidate in configRuns.Where(candidate =>
						MayGetDevice(candidate) && candidate.WaitingJourneys.Count > workers[candidate].Count
					)
				)
				{
					if (
						chosen is null
						|| candidate.WaitingJourneys.Count * workers[chosen].Count
							> chosen.WaitingJourneys.Count * workers[candidate].Count
					)
					{
						chosen = candidate;
					}
				}

				return chosen is null
					? null
					: new Decision(
						chosen,
						true,
						$"{Pluralize(chosen.WaitingJourneys.Count, "journey")} waiting on {Pluralize(workers[chosen].Count, "device")}, "
							+ "and no journey of the run has a passing time to estimate from"
					);
			}

			Decision? DecideByEstimate(TimeSpan runAverage)
			{
				(
					DeviceConfigRun ConfigRun,
					List<TimeSpan> FreeIn,
					List<TimeSpan> Waiting,
					TimeSpan RunningEnd,
					TimeSpan Finish
				)? last = null;
				foreach (var candidate in configRuns.Where(candidate => workers[candidate].Count > 0))
				{
					List<TimeSpan> configDurations =
					[
						.. candidate.Journeys.Select(durationHistory.GetExpectedDuration).OfType<TimeSpan>(),
					];
					var fallback = configDurations.Count > 0 ? Average(configDurations) : runAverage;
					var slowestStart = slowestStarts.GetValueOrDefault(candidate);
					List<TimeSpan> freeIn = [.. workers[candidate].Values.Select(FreeIn)];
					List<TimeSpan> waiting = [.. candidate.WaitingJourneys.Select(DurationOf)];
					var runningEnd = workers[candidate]
						.Values.Where(static state => state.Journey is not null)
						.Select(FreeIn)
						.DefaultIfEmpty()
						.Max();
					var finish = Later(runningEnd, EstimateFinish(freeIn, waiting));
					if (last is null || finish > last.Value.Finish)
					{
						last = (candidate, freeIn, waiting, runningEnd, finish);
					}

					TimeSpan DurationOf(TestCase testCase) => durationHistory.GetExpectedDuration(testCase) ?? fallback;

					// While no start of the device config has been measured, a starting device is assumed free at once.
					TimeSpan FreeIn(WorkerState state) =>
						state.ReadyAt is null ? Remaining(slowestStart, state.StartedAt)
						: state.Journey is { } held ? Remaining(DurationOf(held.TestCase), held.TakenAt)
						: TimeSpan.Zero;
				}

				if (last is not { } chosen)
				{
					return null;
				}

				var estimate =
					$"{Pluralize(chosen.Waiting.Count, "journey")} waiting on {Pluralize(chosen.FreeIn.Count, "device")}: "
					+ $"finishes in {RunReporter.Duration(chosen.Finish)}";
				if (!MayGetDevice(chosen.ConfigRun))
				{
					return new Decision(
						chosen.ConfigRun,
						false,
						chosen.Waiting.Count == 0 ? estimate : $"{estimate}, and it has lost two workers"
					);
				}

				var nextStart = slowestStarts.GetValueOrDefault(chosen.ConfigRun);
				var withAnother = Later(
					chosen.RunningEnd,
					EstimateFinish([.. chosen.FreeIn, nextStart], chosen.Waiting)
				);
				return new Decision(
					chosen.ConfigRun,
					withAnother < chosen.Finish,
					$"{estimate}, or in {RunReporter.Duration(withAnother)} with another device ready "
						+ (nextStart == TimeSpan.Zero ? "now" : $"in {RunReporter.Duration(nextStart)}")
				);
			}

			TimeSpan Remaining(TimeSpan expected, long since) =>
				clock.GetElapsedTime(since, now) is var spent && spent < expected ? expected - spent : TimeSpan.Zero;

			static TimeSpan Later(TimeSpan first, TimeSpan second) => first > second ? first : second;

			static TimeSpan Average(List<TimeSpan> durations) =>
				durations.Aggregate(TimeSpan.Zero, static (sum, duration) => sum + duration) / durations.Count;
		}
	}

	/// <summary>
	/// Stops counting a worker's device, freeing its index, records the loss on the device config's part of the run
	/// when the worker was lost, and writes to the run's log how many journeys the worker ran and how long its start
	/// took against the start expected for it, or that its device never became ready.
	/// </summary>
	/// <param name="configRun">The part of the run that uses the worker's device config.</param>
	/// <param name="worker">The worker's 1-based index.</param>
	/// <param name="lossReason">Why the worker was lost, ready to print, or <c>null</c> when it ran out of
	/// journeys.</param>
	/// <returns>
	/// Whether the config's part of the run has finished: it has no device starting or ready, and either no journey
	/// waiting or no further device coming.
	/// </returns>
	public bool Release(DeviceConfigRun configRun, int worker, string? lossReason)
	{
		lock (gate)
		{
			var counted = workers[configRun];
			if (!counted.Remove(worker, out var state))
			{
				throw new ArgumentException(
					$"Worker {worker} of {configRun.Config.Name} is not running.",
					nameof(worker)
				);
			}

			if (lossReason is not null)
			{
				configRun.RecordLoss(worker, lossReason);
			}

			log.Write(
				configRun.Config,
				worker,
				$"ran {Pluralize(state.JourneysRun, "journey")}; "
					+ (
						state.ReadyAt is not { } readyAt
							? "its device never became ready"
							: $"started in {RunReporter.Duration(clock.GetElapsedTime(state.StartedAt, readyAt))}"
								+ (
									state.ExpectedStart is { } expected
										? $", expected {RunReporter.Duration(expected)}"
										: string.Empty
								)
					)
			);
			return counted.Count == 0 && !MayGetDevice(configRun);
		}
	}

	/// <summary>
	/// Hands a worker the next journey waiting for its device config, as the journey it holds until its next call. The
	/// worker's first call marks its device ready: the time since the device was counted is its start, and the
	/// slowest of its device config's starts is the start expected of the next device. Each later call counts the
	/// journey the worker held as run.
	/// </summary>
	/// <param name="configRun">The part of the run that uses the worker's device config.</param>
	/// <param name="worker">The worker's 1-based index.</param>
	/// <param name="testCase">The journey, or <c>null</c> when none is waiting.</param>
	/// <returns>Whether a journey was handed out.</returns>
	public bool TryTakeJourney(DeviceConfigRun configRun, int worker, [NotNullWhen(true)] out TestCase? testCase)
	{
		lock (gate)
		{
			if (!workers[configRun].TryGetValue(worker, out var state))
			{
				throw new ArgumentException(
					$"Worker {worker} of {configRun.Config.Name} is not running.",
					nameof(worker)
				);
			}

			var now = clock.GetTimestamp();
			if (state.ReadyAt is null)
			{
				state.ReadyAt = now;
				var start = clock.GetElapsedTime(state.StartedAt, now);
				if (!slowestStarts.TryGetValue(configRun, out var slowest) || start > slowest)
				{
					slowestStarts[configRun] = start;
				}
			}
			else if (state.Journey is not null)
			{
				state.JourneysRun++;
			}

			state.Journey = configRun.WaitingJourneys.TryDequeue(out testCase) ? (testCase, now) : null;
			return testCase is not null;
		}
	}

	/// <summary>Stops counting new devices, as when the run is interrupted.</summary>
	public void StopAllocating()
	{
		lock (gate)
		{
			stopped = true;
		}
	}

	/// <summary>
	/// Checks whether a device config could still be given a device: the allocator hasn't stopped, it has journeys
	/// waiting, and it has lost fewer than two workers. Call it with <see cref="gate"/> held.
	/// </summary>
	/// <param name="configRun">The part of the run that uses the device config.</param>
	private bool MayGetDevice(DeviceConfigRun configRun) =>
		!stopped && !configRun.WaitingJourneys.IsEmpty && configRun.Losses.Count < 2;

	/// <summary>
	/// Works out when a device config's waiting journeys will all have ended: each, in queue order, goes to the device
	/// free soonest, and the finish is when the last of them ends. With none waiting, it is now.
	/// </summary>
	/// <param name="freeIn">How long from now each device will be free to take a journey; at least one.</param>
	/// <param name="waitingDurations">
	/// The expected durations of the waiting journeys, in the order they will be taken.
	/// </param>
	/// <returns>How long from now the last of the waiting journeys ends.</returns>
	internal static TimeSpan EstimateFinish(IEnumerable<TimeSpan> freeIn, IEnumerable<TimeSpan> waitingDurations)
	{
		var devices = new PriorityQueue<TimeSpan, TimeSpan>(freeIn.Select(static free => (free, free)));
		if (devices.Count == 0)
		{
			throw new ArgumentException("A device config needs at least one device to finish.", nameof(freeIn));
		}

		var finish = TimeSpan.Zero;
		foreach (var duration in waitingDurations)
		{
			var ends = devices.Dequeue() + duration;
			devices.Enqueue(ends, ends);
			finish = ends > finish ? ends : finish;
		}

		return finish;
	}

	/// <summary>Pluralizes a noun to follow a count: <c>1 journey</c>, <c>3 journeys</c>.</summary>
	/// <param name="count">How many there are.</param>
	/// <param name="noun">The thing, in the singular.</param>
	/// <returns>The count and the noun, in the plural unless the count is one.</returns>
	private static string Pluralize(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";

	/// <summary>
	/// The device config <see cref="TryAllocate"/> decided on, whether to start a device for it, and why. There is none
	/// when no device config is worth considering.
	/// </summary>
	/// <param name="ConfigRun">The part of the run that uses the device config.</param>
	/// <param name="Start">Whether to start a device for it.</param>
	/// <param name="Reason">Why, ready to print.</param>
	private readonly record struct Decision(DeviceConfigRun ConfigRun, bool Start, string Reason);

	/// <summary>One counted worker: when its device was counted, when it was ready, and the journey it holds.</summary>
	private sealed class WorkerState
	{
		/// <summary>When its device was counted as starting, by the allocator's clock.</summary>
		public required long StartedAt { get; init; }

		/// <summary>The start expected of it when it was counted, or <c>null</c> when none had been measured.</summary>
		public required TimeSpan? ExpectedStart { get; init; }

		/// <summary>When it became ready, or <c>null</c> while it is starting.</summary>
		public long? ReadyAt { get; set; }

		/// <summary>The journey it holds and when it took it, or <c>null</c> before its first and after its last.</summary>
		public (TestCase TestCase, long TakenAt)? Journey { get; set; }

		/// <summary>How many journeys it has run to the end, not counting one it put back when it was lost.</summary>
		public int JourneysRun { get; set; }
	}
}
