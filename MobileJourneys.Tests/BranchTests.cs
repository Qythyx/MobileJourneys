using AwesomeAssertions;
using NUnit.Framework;
using static MobileJourneys.Tests.TestJourneys;

namespace MobileJourneys.Tests;

/// <summary>Tests the rules <see cref="Branch"/> enforces on the shape of a tree of journeys.</summary>
[TestFixture]
public sealed class BranchTests
{
	[Test]
	public void ABranchWithNeitherStepsNorChildrenIsRejected()
	{
		var ctor = () => _ = new Branch("Empty", [], []);

		_ = ctor.Should().Throw<ArgumentException>().WithMessage("*Node 'Empty' has neither steps nor children*");
	}

	[Test]
	public void SiblingsWithTheSameNameAreRejected()
	{
		var ctor = () =>
			_ = new Branch(
				"Menu",
				[Step("Menu")],
				[new Branch("Twin", [Step("X")], []), new Branch("Twin", [Step("Y")], [])]
			);

		_ = ctor.Should().Throw<ArgumentException>().WithMessage("*duplicate names: Twin*");
	}

	[Test]
	public void ADefinitionAmongChildrenIsRejected()
	{
		var definition = new JourneyDefinition(
			new TestJourneyEnvironment(),
			[new TestExpectation("Initial")],
			[],
			[],
			[],
			"Nested"
		);

		var ctor = () => _ = new Branch("Menu", [Step("Menu")], [definition]);

		_ = ctor.Should().Throw<ArgumentException>().WithMessage("*children that are journey definitions*");
	}

	[Test]
	public void ARootWithAnEmptyNameIsRejected()
	{
		var ctor = () =>
			_ = new JourneyDefinition(new TestJourneyEnvironment(), [new TestExpectation("Initial")], [], [], [], "");

		_ = ctor.Should().Throw<ArgumentException>().WithParameterName("name");
	}
}
