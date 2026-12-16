using AwesomeAssertions;
using NUnit.Framework;
using static MobileJourneys.Tests.TestJourneys;

namespace MobileJourneys.Tests;

/// <summary>
/// Tests <see cref="JourneyDefinition.Flatten"/>: journey construction from childless nodes, step
/// concatenation along the root→leaf path, per-step container assignment, depth-based numbering,
/// and construction-time validation of the tree shape.
/// </summary>
[TestFixture]
public sealed class JourneyDefinitionTests
{
	private static readonly TestJourneyEnvironment Env = new();

	[Test]
	public void ChildlessTreeFlattensToSingleJourneyNamedAfterRoot()
	{
		var tree = new JourneyDefinition(Env, [new TestExpectation("Initial")], [Step("Only")], [], [], "Solo");

		var journeys = tree.Flatten().ToList();

		var journey = journeys.Should().ContainSingle().Which;
		_ = journey.Name.Should().Be("Solo");
		_ = journey.Steps.Should().ContainSingle();
		_ = journey
			.ExpectedStepLocations(false)
			.Should()
			.Equal(("Solo", "01 TestExpectation Initial"), ("Solo", "02 TestAction Only"));
	}

	[Test]
	public void ARootWithNeitherStepsNorChildrenIsOneJourney()
	{
		var root = new JourneyDefinition(Env, [new TestExpectation("Initial")], [], [], [], "Root");

		var journey = root.Flatten().Should().ContainSingle().Which;
		_ = journey.Name.Should().Be("Root");
		_ = journey.ExpectedStepLocations(false).Should().Equal(("Root", "01 TestExpectation Initial"));
	}

	[Test]
	public void ChildlessNodesFlattenToJourneysWithConcatenatedSteps()
	{
		var tree = new JourneyDefinition(
			Env,
			[new TestExpectation("Initial")],
			[Step("RootStep")],
			[
				new Branch(
					"Menu",
					[Step("OpenMenu")],
					[new Branch("About", [Step("TapAbout")], []), new Branch("Settings", [Step("TapSettings")], [])]
				),
				new Branch("PullToRefresh", [Step("Refresh")], []),
			],
			[],
			"Home"
		);

		var journeys = tree.Flatten().ToList();

		_ = journeys.Select(j => j.Name).Should().Equal("About", "Settings", "PullToRefresh");
		var about = journeys[0];
		_ = about.Root.Scenario.Should().BeSameAs(Env);
		_ = about.Root.InitialExpect.Should().Equal(tree.InitialExpect);
		_ = about
			.ExpectedStepLocations(false)
			.Should()
			.Equal(
				("Home", "01 TestExpectation Initial"),
				("Home", "02 TestAction RootStep"),
				("Home/Menu", "03 TestAction OpenMenu"),
				("Home/Menu/About", "04 TestAction TapAbout")
			);
	}

	[Test]
	public void SharedStepsGetTheSameLocationInEveryJourney()
	{
		var tree = new JourneyDefinition(
			Env,
			[new TestExpectation("Initial")],
			[],
			[
				new Branch(
					"Menu",
					[Step("OpenMenu")],
					[new Branch("About", [Step("TapAbout")], []), new Branch("ContactUs", [Step("TapContact")], [])]
				),
			],
			[],
			"Home"
		);

		var locations = tree.Flatten().Select(j => j.ExpectedStepLocations(false).ToList()).ToList();

		_ = locations[0][1].Should().Be(locations[1][1]);
		_ = locations[0][2].Should().NotBe(locations[1][2]);
	}

	[Test]
	public void InitialMaskElementsPropagateToEveryJourney()
	{
		string[] masks = ["Spinner"];
		var tree = new JourneyDefinition(
			Env,
			[new TestExpectation("Initial")],
			[],
			[new Branch("A", [Step("A")], []), new Branch("B", [Step("B")], [])],
			masks,
			"Root"
		);

		_ = tree.Flatten().Select(j => j.Root.InitialMaskElements).Should().AllSatisfy(m => m.Should().BeSameAs(masks));
	}

	[Test]
	public void TreeChildrenWithDuplicateNamesThrow()
	{
		var ctor = () =>
			_ = new JourneyDefinition(
				Env,
				[new TestExpectation("Initial")],
				[],
				[new Branch("Dup", [Step("X")], []), new Branch("Dup", [Step("Y")], [])],
				[],
				"Root"
			);
		_ = ctor.Should().Throw<ArgumentException>().WithMessage("*Root*duplicate*Dup*");
	}

	[Test]
	public void JourneyDefinitionThrowsWhenInitialExpectIsEmpty()
	{
		var ctor = () => _ = new JourneyDefinition(Env, [], [], [], [], "j");
		_ = ctor.Should().Throw<ArgumentException>().WithParameterName("initialExpect");
	}

	[Test]
	public void JourneyDefinitionInitialNameDerivesFromFirstExpectationLabel()
	{
		var definition = new JourneyDefinition(Env, [new TestExpectation("MyTarget")], [], [], [], "j");
		_ = definition.Flatten().Single().InitialName.Should().Be("TestExpectation MyTarget");
	}

	[Test]
	public void JourneyDefinitionPreservesInitialMaskElements()
	{
		string[] masks = ["Spinner", "Clock"];
		var definition = new JourneyDefinition(Env, [new TestExpectation()], [], [], masks, "j");
		_ = definition.InitialMaskElements.Should().BeSameAs(masks);
	}
}
