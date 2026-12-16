namespace MobileJourneys.Framework;

/// <summary>
/// Shares a run's device limit between its device configs: decides which config each device is started for, and
/// counts the devices running. Its members may be called from any worker's thread.
/// </summary>
/// <param name="deviceLimit">How many devices may be running at once.</param>
/// <param name="configRuns">The parts of the run that use each device config.</param>
internal sealed class DeviceAllocator(int deviceLimit, IReadOnlyList<DeviceConfigRun> configRuns)
{
	private readonly Lock gate = new();

	private readonly Dictionary<DeviceConfigRun, SortedSet<int>> runningWorkers =
		deviceLimit < 1
			? throw new ArgumentOutOfRangeException(
				nameof(deviceLimit),
				deviceLimit,
				"A run needs a device limit of at least 1."
			)
		: configRuns.Count == 0
			? throw new ArgumentException("A run needs at least one device config.", nameof(configRuns))
		: configRuns.ToDictionary(static configRun => configRun, static _ => new SortedSet<int>());

	private bool stopped;

	/// <summary>
	/// Counts a device as running for the device config that needs one most, if fewer than the limit are running: a
	/// config with no device yet before one that has some, and otherwise the one with the most journeys waiting
	/// for each device it has running. A config needs a device while it has more journeys waiting than devices
	/// running and has lost fewer than two workers, so that its first lost worker can be replaced by a fresh device.
	/// Starts the clock of the config's <see cref="DeviceConfigRun.Timings"/> with its first device.
	/// </summary>
	/// <param name="configRun">The part of the run that uses the device config the device is for.</param>
	/// <param name="worker">
	/// The new worker's 1-based index: the lowest that none of the config's running devices holds, so a fresh device
	/// takes the index of a worker that was lost.
	/// </param>
	/// <returns>Whether a device was counted; <c>false</c> when the limit is reached or no config needs one.</returns>
	public bool TryAllocate(out DeviceConfigRun configRun, out int worker)
	{
		lock (gate)
		{
			DeviceConfigRun? chosen = null;
			if (!stopped && runningWorkers.Values.Sum(static running => running.Count) < deviceLimit)
			{
				// Cross-multiplying compares the waiting-per-device ratios in integers, and makes a config with no
				// device running beat every config with one.
				foreach (var candidate in configRuns.Where(NeedsDevice))
				{
					if (
						chosen is null
						|| candidate.WaitingJourneys.Count * runningWorkers[chosen].Count
							> chosen.WaitingJourneys.Count * runningWorkers[candidate].Count
					)
					{
						chosen = candidate;
					}
				}
			}

			if (chosen is null)
			{
				configRun = configRuns[0];
				worker = 0;
				return false;
			}

			var running = runningWorkers[chosen];
			worker = 1;
			while (running.Contains(worker))
			{
				worker++;
			}

			_ = running.Add(worker);
			chosen.Timings.Start();

			configRun = chosen;
			return true;
		}
	}

	/// <summary>
	/// Counts a worker's device as no longer running, freeing its index, and records the loss on the config's part of
	/// the run when the worker was lost.
	/// </summary>
	/// <param name="configRun">The part of the run that uses the worker's device config.</param>
	/// <param name="worker">The worker's 1-based index.</param>
	/// <param name="lossReason">Why the worker was lost, ready to print, or <c>null</c> when it ran out of
	/// journeys.</param>
	/// <returns>
	/// Whether the config's part of the run has finished: it has no device running, and either no journey waiting
	/// or no further device coming.
	/// </returns>
	public bool Release(DeviceConfigRun configRun, int worker, string? lossReason)
	{
		lock (gate)
		{
			var running = runningWorkers[configRun];
			if (!running.Remove(worker))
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

			return running.Count == 0 && !NeedsDevice(configRun);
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
	/// Checks whether a config's part of the run needs another device. Call it with <see cref="gate"/> held.
	/// </summary>
	/// <param name="configRun">The part of the run that uses the device config.</param>
	private bool NeedsDevice(DeviceConfigRun configRun) =>
		!stopped && configRun.WaitingJourneys.Count > runningWorkers[configRun].Count && configRun.Losses.Count < 2;
}
