using AwesomeAssertions;
using NUnit.Framework;
using static MobileJourneys.Tests.TestJourneys;

namespace MobileJourneys.Tests;

[TestFixture]
public sealed class ExpectedScreenshotsTests
{
	private readonly Journey _ordinary = Single("Ordinary", Step("A"));
	private readonly Journey _foldable = SingleFoldable("Foldable", FoldableScreen.Inner, Step("B"));

	[Test]
	public void AFoldableJourneysScreenshotsAreNotExpectedOnAPhoneThatDoesntFold()
	{
		var expected = new ExpectedScreenshots([_ordinary, _foldable], false);

		_ = expected.BaselineLocations.Should().BeEquivalentTo(_ordinary.ExpectedStepLocations(false));
	}

	[Test]
	public void AnOrdinaryJourneysScreenshotsAreNotExpectedOnAFoldable()
	{
		var expected = new ExpectedScreenshots([_ordinary, _foldable], true);

		_ = expected.BaselineLocations.Should().BeEquivalentTo(_foldable.ExpectedStepLocations(true));
	}

	[Test]
	public void AFailureArtifactOfAJourneyThatDoesntRunHereIsNotExpected()
	{
		var expected = new ExpectedScreenshots([_ordinary, _foldable], false);

		_ = expected.IsExpected("Foldable", "01 TestExpectation Initial [Foldable].new.png").Should().BeFalse();
	}
}
