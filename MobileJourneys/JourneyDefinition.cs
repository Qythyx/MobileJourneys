namespace MobileJourneys;

/// <summary>
/// The root of a tree of journeys sharing one mock scenario and initial screen. It holds the scenario, the
/// initial-screen expectations and the steps every journey of the tree shares; its <see cref="Branch"/>
/// children hold steps shared by several journeys, and a childless branch the steps of one journey. A
/// definition with no children is itself one journey. Runs on phones that don't fold; a
/// <see cref="FoldableJourneyDefinition"/> runs on phones that fold.
/// </summary>
/// <param name="scenario">The mock backend configuration for every journey in the tree.</param>
/// <param name="initialExpect">Expectations for the initial screen before any steps execute.</param>
/// <param name="steps">Steps common to every journey in the tree, executed after the initial screen.</param>
/// <param name="children">The branches that diverge after the root's steps; empty for a definition that is itself
/// one journey.</param>
/// <param name="initialMaskElements">AutomationIds of elements whose bounds are excluded from the initial
/// screenshot's stabilization check and diff.</param>
/// <param name="name">Names the root screenshot folder, and the journey of a definition without children.</param>
public class JourneyDefinition(
	IJourneyEnvironment scenario,
	Expectation[] initialExpect,
	JourneyStep[] steps,
	Branch[] children,
	string[] initialMaskElements,
	string name
) : Branch(name, steps, children)
{
	/// <summary>The mock backend configuration for every journey in the tree.</summary>
	public IJourneyEnvironment Scenario { get; } = scenario;

	/// <summary>The initial-screen expectations. Validated to be non-empty at construction.</summary>
	public Expectation[] InitialExpect { get; } =
		initialExpect.Length > 0
			? initialExpect
			: throw new ArgumentException("Must contain at least one element.", nameof(initialExpect));

	/// <summary>
	/// AutomationIds of elements whose bounds are excluded from the initial screenshot's stabilization check
	/// and diff (e.g., an animated spinner on a scenario that opens directly onto a loading screen). Equivalent
	/// to <see cref="JourneyStep.MaskElements"/> but for the initial screen.
	/// </summary>
	public string[] InitialMaskElements { get; } = initialMaskElements;

	/// <summary>
	/// Yields one <see cref="Journey"/> per childless branch, or a single journey named after the root when it
	/// has no children. Each journey's steps are the concatenation of every node's steps along the root→leaf
	/// path, and each step's screenshot container is the folder path of the node that owns it.
	/// </summary>
	/// <exception cref="ArgumentException">A branch below the root has neither steps nor children.</exception>
	internal IEnumerable<Journey> Flatten()
	{
		if (Children.Length == 0)
		{
			yield return new(this, Name, Steps, [.. Enumerable.Repeat(Name, Steps.Length + 1)]);
			yield break;
		}

		// The prefix containers cover the initial screenshot plus the root's own steps.
		var rootContainers = new List<string>(Enumerable.Repeat(Name, Steps.Length + 1));
		foreach (var journey in FlattenChildren(Children, Name, [.. Steps], rootContainers))
		{
			yield return journey;
		}
	}

	private IEnumerable<Journey> FlattenChildren(
		Branch[] children,
		string parentPath,
		List<JourneyStep> prefixSteps,
		List<string> prefixContainers
	)
	{
		foreach (var child in children)
		{
			var path = $"{parentPath}/{child.Name}";
			var steps = new List<JourneyStep>(prefixSteps);
			steps.AddRange(child.Steps);
			var containers = new List<string>(prefixContainers);
			containers.AddRange(Enumerable.Repeat(path, child.Steps.Length));

			// A childless node is terminal — emit its journey; otherwise recurse into its children.
			if (child.Children.Length > 0)
			{
				foreach (var journey in FlattenChildren(child.Children, path, steps, containers))
				{
					yield return journey;
				}
			}
			else
			{
				yield return new(this, child.Name, [.. steps], [.. containers]);
			}
		}
	}
}
