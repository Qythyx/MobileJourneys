namespace MobileJourneys;

/// <summary>
/// A journey as it runs: the steps along the path from a <see cref="JourneyDefinition"/> to one of its leaves,
/// each producing a screenshot baseline.
/// </summary>
public sealed class Journey
{
	/// <summary>Creates a journey flattened from a definition.</summary>
	/// <param name="root">The definition the journey is flattened from.</param>
	/// <param name="name">The journey's name: its leaf's, or the root's for a root without children.</param>
	/// <param name="steps">The steps along the path from the root to the leaf.</param>
	/// <param name="stepContainers">The screenshot folder of each step, the initial screenshot first.</param>
	internal Journey(JourneyDefinition root, string name, JourneyStep[] steps, string[] stepContainers)
	{
		Root = root;
		Name = name;
		Steps = steps;
		StepContainers = stepContainers;
	}

	/// <summary>The definition this journey is flattened from, which holds its scenario and initial screen.</summary>
	public JourneyDefinition Root { get; }

	/// <summary>The journey's name, unique within the suite.</summary>
	public string Name { get; }

	/// <summary>The steps along the path from the root to the leaf.</summary>
	public JourneyStep[] Steps { get; }

	/// <summary>
	/// Per-step screenshot container paths ('/'-separated, relative to the device config's folder), one entry per step
	/// including the initial screenshot.
	/// </summary>
	internal string[] StepContainers { get; }

	/// <summary>
	/// Step name for the initial screenshot, derived from the first expectation.
	/// </summary>
	public string InitialName => Root.InitialExpect[0].Label;

	/// <summary>Returns the screenshot container path for a step.</summary>
	/// <param name="stepNumber">
	/// 1-based position of the step in the path; 1 is the initial screenshot. Not the screenshot's number, which skips
	/// the steps that don't run on the device.
	/// </param>
	internal string ContainerForStep(int stepNumber) => StepContainers[stepNumber - 1];

	/// <summary>The distinct screenshot container paths this journey's steps are stored under.</summary>
	internal IEnumerable<string> Containers => StepContainers.Distinct();

	/// <summary>
	/// Checks whether the journey runs on a device: one from a <see cref="FoldableJourneyDefinition"/> runs only on a phone
	/// that folds, and any other only on one that doesn't.
	/// </summary>
	/// <param name="deviceFolds">Whether the device folds.</param>
	internal bool RunsOn(bool deviceFolds) => (Root is FoldableJourneyDefinition) == deviceFolds;

	/// <summary>Formats a baseline filename stem from a 1-based step number and a name.</summary>
	public static string FormatStepName(int number, string name) => $"{number:D2} {name}";

	/// <summary>
	/// Yields the container path and baseline filename stem (without extension) for every step that runs on a
	/// device, in order. A step that doesn't run there has no number, so the steps after it are numbered on from
	/// the step before it.
	/// </summary>
	/// <param name="deviceFolds">Whether the device folds.</param>
	public IEnumerable<(string Container, string StepName)> ExpectedStepLocations(bool deviceFolds) =>
		NumberStepsRunningOn(deviceFolds)
			.Select(static numbered => (numbered.Container, FormatStepName(numbered.Number, numbered.Step.Name)))
			.Prepend((ContainerForStep(1), FormatStepName(1, InitialName)));

	/// <summary>
	/// Numbers the steps after the initial screenshot that run on a device, as <see cref="ExpectedStepLocations"/>
	/// describes, with the container each is stored under.
	/// </summary>
	/// <param name="deviceFolds">Whether the device folds.</param>
	/// <returns>Each step that runs, with its screenshot number, starting at 2, and its container.</returns>
	internal IEnumerable<(int Number, string Container, JourneyStep Step)> NumberStepsRunningOn(bool deviceFolds)
	{
		var number = 2;
		for (var i = 0; i < Steps.Length; i++)
		{
			if (Steps[i].RunsOn(deviceFolds))
			{
				yield return (number, ContainerForStep(i + 2), Steps[i]);
				number++;
			}
		}
	}

	/// <inheritdoc/>
	public override string ToString() => Name;
}
