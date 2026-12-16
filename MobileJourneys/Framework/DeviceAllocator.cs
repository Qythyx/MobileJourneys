namespace MobileJourneys.Framework;

/// <summary>
/// Shares a run's device limit between its device configs: decides which config each device is started for, and
/// counts the devices running. Its members may be called from any worker's thread.
/// </summary>
/// <param name="deviceLimit">How many devices may be running at once.</param>
/// <param name="configRuns">The parts of the run that use each device config.</param>
internal sealed class DeviceAllocator(int deviceLimit, IReadOnlyList<DeviceConfigRun> configRuns)
{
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
	public bool TryAllocate(out DeviceConfigRun configRun, out int worker) => throw new NotImplementedException();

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
	public bool Release(DeviceConfigRun configRun, int worker, string? lossReason) =>
		throw new NotImplementedException();
}
