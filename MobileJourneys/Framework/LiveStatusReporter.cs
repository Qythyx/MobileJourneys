namespace MobileJourneys.Framework;

/// <summary>
/// Reports a run into a <see cref="DeviceConfigStatusTable"/> that redraws in place. Used when the
/// command is run interactively.
/// </summary>
/// <param name="selected">Every journey this run intends to execute, which sets each device config's totals.</param>
/// <param name="log">The run's log.</param>
internal sealed class LiveStatusReporter(IReadOnlyList<TestCase> selected, RunLog log) : RunReporter(log)
{
	private readonly DeviceConfigStatusTable table = new(
		selected.GroupBy(static testCase => testCase.Config).Select(static group => (group.Key, group.Count()))
	);

	/// <inheritdoc/>
	public override Task RunAsync(Func<Task> body) => table.RunAsync(body);

	/// <inheritdoc/>
	protected override void RenderStepCompleted(
		TestStep step,
		int worker,
		int stepNumber,
		int totalSteps,
		string stepName,
		bool passed,
		string? detail
	) => table.Step(step.Config, worker, step.JourneyName, stepNumber, totalSteps, stepName);

	/// <inheritdoc/>
	protected override void RenderJourneyCompleted(JourneyResult result) =>
		table.JourneyDone(result.TestCase.Config, result.Passed);

	/// <inheritdoc/>
	protected override void RenderWorkerReady(DeviceConfig config, int worker) => table.Ready(config, worker);

	/// <inheritdoc/>
	protected override void RenderWorkerRetrying(DeviceConfig config, int worker, string reason) =>
		table.Retrying(config, worker, reason);

	/// <inheritdoc/>
	protected override void RenderDeviceStarting(DeviceConfig config, int worker) =>
		table.DeviceStarting(config, worker);

	/// <inheritdoc/>
	protected override void RenderWorkerFinished(DeviceConfig config, int worker) =>
		table.WorkerFinished(config, worker);

	/// <inheritdoc/>
	protected override void RenderJourneyStarting(DeviceConfig config, int worker, string journeyName) =>
		table.Preparing(config, worker, journeyName);

	/// <inheritdoc/>
	protected override void RenderWorkerLost(DeviceConfig config, int worker, string reason) =>
		table.Lost(config, worker, reason);

	/// <inheritdoc/>
	/// <remarks>Shown under the table, since writing under a live display corrupts it.</remarks>
	protected override void RenderInterruption() => table.Stopping();

	/// <inheritdoc/>
	/// <remarks>
	/// The row carries the reason, and nothing is written to the console: a device config's journeys are abandoned
	/// while the table is live now, and writing under a live display corrupts it.
	/// </remarks>
	protected override void RenderDeviceConfigSkipped(DeviceConfig config, int journeyCount, string reason) =>
		table.Abandoned(config, reason);

	/// <inheritdoc/>
	protected override void RenderFailureDetails(IReadOnlyList<JourneyResult> failed)
	{
		// Nothing here: FailureBrowser shows a failure in full when asked for it.
	}
}
