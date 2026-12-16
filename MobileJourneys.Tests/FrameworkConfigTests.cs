using AwesomeAssertions;
using NUnit.Framework;

namespace MobileJourneys.Tests;

[TestFixture]
public sealed class FrameworkConfigTests
{
	[Test]
	public void FrameworkConfigPreservesAllConstructorArguments()
	{
		var deviceConfig = TestDeviceConfigs.Ios;
		var journey = new Journey(new TestJourneyEnvironment(), [new TestExpectation()], [], [], "TestJourney");
		var config = new FrameworkConfig("Display", [deviceConfig], [journey]);

		_ = config.DisplayName.Should().Be("Display");
		_ = config.DeviceConfigs.Should().ContainSingle().Which.Should().BeSameAs(deviceConfig);
		_ = config.Journeys.Should().ContainSingle().Which.Should().BeSameAs(journey);
	}

	[Test]
	public void FrameworkConfigThrowsOnDuplicateJourneyNames()
	{
		var journeyA = new Journey(new TestJourneyEnvironment(), [new TestExpectation()], [], [], "Dup");
		var journeyB = new Journey(new TestJourneyEnvironment(), [new TestExpectation()], [], [], "Dup");

		var ctor = () => _ = new FrameworkConfig("D", [TestDeviceConfigs.Ios], [journeyA, journeyB]);

		_ = ctor.Should().Throw<ArgumentException>().WithMessage("*unique*Dup*");
	}

	[Test]
	public void FrameworkConfigThrowsOnDeviceConfigsSharingAName()
	{
		var journey = new Journey(new TestJourneyEnvironment(), [new TestExpectation()], [], [], "J");
		var otherAvd = TestDeviceConfigs.Android with { AvdName = "Another_AVD" };

		var ctor = () => _ = new FrameworkConfig("D", [TestDeviceConfigs.Android, otherAvd], [journey]);

		_ = ctor.Should().Throw<ArgumentException>().WithMessage($"*name of its own*{otherAvd.Name}*");
	}

	[Test]
	public void FrameworkConfigThrowsOnAndroidDeviceConfigsSharingAnAvd()
	{
		var journey = new Journey(new TestJourneyEnvironment(), [new TestExpectation()], [], [], "J");
		var renamed = TestDeviceConfigs.Android with { Name = "Another label", IsLightTheme = false };

		var ctor = () => _ = new FrameworkConfig("D", [TestDeviceConfigs.Android, renamed], [journey]);

		_ = ctor.Should().Throw<ArgumentException>().WithMessage($"*devices of its own*{renamed.DeviceKey}*");
	}

	[Test]
	public void FrameworkConfigOrdersJourneysLongestFirst()
	{
		static Journey MakeJourney(string name, int steps) =>
			new(
				new TestJourneyEnvironment(),
				[new TestExpectation()],
				[.. Enumerable.Range(1, steps).Select(_ => new JourneyStep(Dsl.None(), [new TestExpectation()]))],
				[],
				name
			);

		var config = new FrameworkConfig(
			"D",
			[TestDeviceConfigs.Ios],
			[MakeJourney("short", 1), MakeJourney("long", 5), MakeJourney("mid", 3), MakeJourney("alsoMid", 3)]
		);

		_ = config.Journeys.Select(journey => journey.Name).Should().Equal("long", "mid", "alsoMid", "short");
	}

	[Test]
	public void JourneyDefinitionThrowsWhenInitialExpectIsEmpty()
	{
		var ctor = () => _ = new Journey(new TestJourneyEnvironment(), [], [], [], "j");
		_ = ctor.Should().Throw<ArgumentException>().WithParameterName("InitialExpect");
	}

	[Test]
	public void JourneyDefinitionInitialNameDerivesFromFirstExpectationLabel()
	{
		var journey = new Journey(new TestJourneyEnvironment(), [new TestExpectation("MyTarget")], [], [], "j");
		_ = journey.InitialName.Should().Be("TestExpectation MyTarget");
	}

	[Test]
	public void JourneyDefinitionDefaultsInitialMaskElementsToNullWhenOmitted()
	{
		var journey = new Journey(new TestJourneyEnvironment(), [new TestExpectation()], []);
		_ = journey.InitialMaskElements.Should().BeNull();
	}

	[Test]
	public void JourneyDefinitionPreservesInitialMaskElements()
	{
		string[] masks = ["Spinner", "Clock"];
		var journey = new Journey(new TestJourneyEnvironment(), [new TestExpectation()], [], masks, "j");
		_ = journey.InitialMaskElements.Should().BeSameAs(masks);
	}
}
