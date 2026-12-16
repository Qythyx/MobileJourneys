using System.Collections.Concurrent;

namespace MobileJourneys.Framework;

/// <summary>
/// The part of a run that uses one device config: its journeys still to run, its timings and its workers that were
/// lost.
/// </summary>
/// <param name="config">The device config.</param>
/// <param name="cases">The journeys selected for it.</param>
internal sealed class DeviceConfigRun(DeviceConfig config, IReadOnlyList<TestCase> cases)
{
	/// <summary>The device config.</summary>
	public DeviceConfig Config { get; } = config;

	/// <summary>Its journeys that no worker has taken yet, shared by its workers.</summary>
	public ConcurrentQueue<TestCase> WaitingJourneys { get; } = new(cases);

	/// <summary>
	/// Its timing record, which <see cref="DeviceAllocator"/> starts when its first device starts;
	/// <c>null</c> until then.
	/// </summary>
	public DeviceConfigTimings? Timings { get; set; }

	/// <summary>Its workers that were lost, in the order they were, as <see cref="DeviceAllocator"/> records them.</summary>
	public List<WorkerLoss> Losses { get; } = [];
}

/// <summary>Why a worker was lost for the rest of the run.</summary>
/// <param name="Worker">The worker's 1-based index.</param>
/// <param name="Reason">What happened, ready to print.</param>
internal sealed record WorkerLoss(int Worker, string Reason);
