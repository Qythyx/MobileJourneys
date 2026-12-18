using AwesomeAssertions;
using MobileJourneys.Actions;
using NUnit.Framework;
using static MobileJourneys.Tests.TestJourneys;

namespace MobileJourneys.Tests;

[TestFixture]
public sealed class JourneyTests
{
	[Test]
	public void StepsAfterASkippedSwitchAreNumberedOnFromTheStepBeforeIt()
	{
		var journey = Single(
			"Shared",
			Step("A"),
			new JourneyStep(new SwitchScreen(FoldableScreen.Outer), []),
			Step("B")
		);

		_ = journey
			.ExpectedStepLocations(false)
			.Select(static location => location.StepName)
			.Should()
			.Equal("01 TestExpectation Initial", "02 TestAction A", "03 TestAction B");
	}

	[Test]
	public void SwitchStepsAreNumberedOnAPhoneThatFolds()
	{
		var journey = SingleFoldable(
			"Shared",
			FoldableScreen.Inner,
			Step("A"),
			new JourneyStep(new SwitchScreen(FoldableScreen.Outer), []),
			Step("B")
		);

		_ = journey
			.ExpectedStepLocations(true)
			.Select(static location => location.StepName)
			.Should()
			.Equal("01 TestExpectation Initial", "02 TestAction A", "03 SwitchScreen Outer", "04 TestAction B");
	}

	[Test]
	public void ASkippedSwitchStepsContainerIsSkippedToo()
	{
		var switchStep = new JourneyStep(new SwitchScreen(FoldableScreen.Outer), []);
		var journey = new JourneyDefinition(
			new TestJourneyEnvironment(),
			[new TestExpectation("Initial")],
			[Step("A")],
			[new Branch("Fold", [switchStep], [new Branch("After", [Step("B")], [])])],
			[],
			"Root"
		)
			.Flatten()
			.Single();

		var containers = journey.ExpectedStepLocations(false).Select(static location => location.Container);

		_ = containers.Should().Equal("Root", "Root", "Root/Fold/After");
	}

	[Test]
	public void AnOrdinaryJourneyRunsOnlyOnPhonesThatDontFold()
	{
		var journey = Single("Ordinary", Step("A"));

		_ = journey.RunsOn(false).Should().BeTrue();
		_ = journey.RunsOn(true).Should().BeFalse();
	}

	[Test]
	public void AFoldableJourneyRunsOnlyOnPhonesThatFold()
	{
		var journey = SingleFoldable("Foldable", FoldableScreen.Inner, Step("A"));

		_ = journey.RunsOn(true).Should().BeTrue();
		_ = journey.RunsOn(false).Should().BeFalse();
	}

	[Test]
	public void TheInitialStepIsNamedForTheFirstExpectation()
	{
		var journey = new JourneyDefinition(
			new TestJourneyEnvironment(),
			[new TestExpectation("MyTarget")],
			[],
			[],
			[],
			"j"
		)
			.Flatten()
			.Single();

		_ = journey.InitialName.Should().Be("TestExpectation MyTarget");
	}
}
