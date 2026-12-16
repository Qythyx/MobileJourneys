namespace MobileJourneys;

/// <summary>
/// A node in a tree of journeys: a named chain of steps, optionally followed by the child nodes that diverge
/// after them. The tree's root is a <see cref="JourneyDefinition"/>. A node <em>with</em> children is an interior node — a prefix
/// shared by every journey beneath it. A <em>childless</em> node is terminal: it becomes a
/// <see cref="Journey"/> named after it, whose full step sequence is the concatenation of
/// every node's steps along the path from the tree root down to it. The name is the folder its
/// screenshots live in, nested under its parent's folder.
/// </summary>
public class Branch
{
	/// <summary>Creates a node below the root of a tree.</summary>
	/// <param name="name">Folder name for this node's screenshots; for a terminal node, also the journey's name.</param>
	/// <param name="steps">The steps this node contributes to every journey passing through it.</param>
	/// <param name="children">The nodes that diverge after this node's steps; leave empty for a terminal (leaf) node.</param>
	/// <exception cref="ArgumentException">The node has neither steps nor children, or <paramref name="children"/>
	/// is not valid as <see cref="Children"/>.</exception>
	public Branch(string name, JourneyStep[] steps, Branch[] children)
		: this(steps, children, name)
	{
		if (steps.Length == 0 && children.Length == 0)
		{
			throw new ArgumentException(
				$"Node '{name}' has neither steps nor children, so it runs nothing and owns no screenshot. "
					+ "Give it steps to make it a journey, or children to make it a shared prefix.",
				nameof(steps)
			);
		}
	}

	/// <summary>
	/// Creates the root of a tree, which may have neither steps nor children since its initial screenshot is a
	/// journey of its own.
	/// </summary>
	/// <param name="steps">The steps every journey of the tree starts with.</param>
	/// <param name="children">The nodes that diverge after the root's steps; empty for a root that is itself one
	/// journey.</param>
	/// <param name="name">Folder name for the tree's screenshots; for a root without children, also the journey's
	/// name.</param>
	/// <exception cref="ArgumentException"><paramref name="name"/> is empty, or <paramref name="children"/> is not
	/// valid as <see cref="Children"/>.</exception>
	protected Branch(JourneyStep[] steps, Branch[] children, string name)
	{
		Name = name.Length > 0 ? name : throw new ArgumentException("Must not be empty.", nameof(name));
		Steps = steps;
		Children = EnsureValidChildren(children, name);
	}

	/// <summary>Folder name for this node's screenshots, nested under the parent node's folder.</summary>
	public string Name { get; }

	/// <summary>The steps this node contributes to every journey passing through it.</summary>
	public JourneyStep[] Steps { get; }

	/// <summary>
	/// The nodes that diverge after this node's steps, with distinct names and none of them a
	/// <see cref="JourneyDefinition"/>; empty for a terminal (leaf) node.
	/// </summary>
	public Branch[] Children { get; }

	/// <summary>Checks that sibling nodes have distinct names and that none is a definition, and returns them.</summary>
	/// <param name="children">The sibling nodes to check.</param>
	/// <param name="ownerName">Name of the owning node, used in the error message.</param>
	/// <exception cref="ArgumentException">Two siblings share a name, or one is a <see cref="JourneyDefinition"/>.</exception>
	private static Branch[] EnsureValidChildren(Branch[] children, string ownerName)
	{
		var definitions = children.OfType<JourneyDefinition>().Select(static d => d.Name).ToList();
		if (definitions.Count > 0)
		{
			throw new ArgumentException(
				$"Node '{ownerName}' has children that are journey definitions: {string.Join(", ", definitions)}. "
					+ "A definition is the root of its own tree and can't be a child; make each one a Branch, or pass "
					+ "it to the suite as a definition of its own.",
				nameof(children)
			);
		}

		var duplicates = children
			.GroupBy(static c => c.Name)
			.Where(static g => g.Count() > 1)
			.Select(static g => g.Key)
			.ToList();
		return duplicates.Count == 0
			? children
			: throw new ArgumentException(
				$"Node '{ownerName}' has children with duplicate names: {string.Join(", ", duplicates)}.",
				nameof(children)
			);
	}
}
