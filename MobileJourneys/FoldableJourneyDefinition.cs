namespace MobileJourneys;

/// <summary>
/// The root of a tree of journeys that run on phones that fold, each starting with the app launched on
/// <see cref="StartingScreen"/>.
/// </summary>
/// <param name="startingScreen">The screen the app is launched on at the start of each journey.</param>
/// <param name="scenario">The mock backend configuration for every journey in the tree.</param>
/// <param name="initialExpect">Expectations for the initial screen before any steps execute.</param>
/// <param name="steps">Steps common to every journey in the tree, executed after the initial screen.</param>
/// <param name="children">The branches that diverge after the root's steps; empty for a definition that is itself
/// one journey.</param>
/// <param name="initialMaskElements">AutomationIds of elements whose bounds are excluded from the initial
/// screenshot's stabilization check and diff.</param>
/// <param name="name">Names the root screenshot folder, and the journey of a definition without children.</param>
public sealed class FoldableJourneyDefinition(
	FoldableScreen startingScreen,
	IJourneyEnvironment scenario,
	Expectation[] initialExpect,
	JourneyStep[] steps,
	Branch[] children,
	string[] initialMaskElements,
	string name
) : JourneyDefinition(scenario, initialExpect, steps, children, initialMaskElements, name)
{
	/// <summary>The screen the app is launched on at the start of each journey.</summary>
	public FoldableScreen StartingScreen { get; } = startingScreen;
}
