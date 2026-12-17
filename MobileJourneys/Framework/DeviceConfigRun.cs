using System.Collections.Concurrent;

namespace MobileJourneys.Framework;

/// <summary>
/// The part of a run that uses one device config: its journeys still to run, its timings and its workers that were
/// lost.
/// </summary>
/// <param name="config">The device config.</param>
/// <param name="cases">The journeys selected for it.</param>
/// <param name="clock">The clock its timings measure wall time on.</param>
internal sealed class DeviceConfigRun(DeviceConfig config, IReadOnlyList<TestCase> cases, TimeProvider clock)
{
	private readonly ConcurrentQueue<WorkerLoss> losses = new();

	/// <summary>The device config.</summary>
	public DeviceConfig Config { get; } = config;

	/// <summary>The journeys selected for it.</summary>
	public IReadOnlyList<TestCase> Journeys { get; } = cases;

	/// <summary>Its journeys that no worker has taken yet, shared by its workers.</summary>
	public ConcurrentQueue<TestCase> WaitingJourneys { get; } = new(cases);

	/// <summary>Its timing record, whose clock starts with its first device.</summary>
	public DeviceConfigTimings Timings { get; } = new(config.WaitBudget, clock);

	/// <summary>Its workers that were lost, in the order they were.</summary>
	public IReadOnlyCollection<WorkerLoss> Losses => losses;

	/// <summary>Records that one of its workers was lost for the rest of the run. May be called from any thread.</summary>
	/// <param name="worker">The worker's 1-based index.</param>
	/// <param name="reason">What happened, ready to print.</param>
	public void RecordLoss(int worker, string reason) => losses.Enqueue(new WorkerLoss(worker, reason));
}

/// <summary>Why a worker was lost for the rest of the run.</summary>
/// <param name="Worker">The worker's 1-based index.</param>
/// <param name="Reason">What happened, ready to print.</param>
internal sealed record WorkerLoss(int Worker, string Reason);
