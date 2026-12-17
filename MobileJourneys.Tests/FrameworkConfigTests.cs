using AwesomeAssertions;
using NUnit.Framework;

namespace MobileJourneys.Tests;

[TestFixture]
public sealed class FrameworkConfigTests
{
	private static JourneyDefinition Definition(string name, params JourneyStep[] steps) =>
		new(new TestJourneyEnvironment(), [new TestExpectation()], steps, [], [], name);

	private static FoldableJourneyDefinition FoldableDefinition(string name) =>
		new(FoldableScreen.Inner, new TestJourneyEnvironment(), [new TestExpectation()], [], [], [], name);

	[Test]
	public void FrameworkConfigPreservesAllConstructorArguments()
	{
		var deviceConfig = TestDeviceConfigs.Ios;
		var definition = Definition("TestJourney");
		var config = new FrameworkConfig("Display", [deviceConfig], [definition], 1);

		_ = config.DisplayName.Should().Be("Display");
		_ = config.DeviceConfigs.Should().ContainSingle().Which.Should().BeSameAs(deviceConfig);
		_ = config.JourneyDefinitions.Should().ContainSingle().Which.Should().BeSameAs(definition);
		_ = config.DeviceLimit.Should().Be(1);
	}

	[Test]
	public void FrameworkConfigThrowsOnDuplicateJourneyNames()
	{
		var ctor = () =>
			_ = new FrameworkConfig("D", [TestDeviceConfigs.Ios], [Definition("Dup"), Definition("Dup")], 1);

		_ = ctor.Should().Throw<ArgumentException>().WithMessage("*unique*Dup*");
	}

	[Test]
	public void FrameworkConfigThrowsOnDeviceConfigsSharingAName()
	{
		var otherAvd = TestDeviceConfigs.Android with { AvdName = "Another_AVD" };

		var ctor = () => _ = new FrameworkConfig("D", [TestDeviceConfigs.Android, otherAvd], [Definition("J")], 1);

		_ = ctor.Should().Throw<ArgumentException>().WithMessage($"*name of its own*{otherAvd.Name}*");
	}

	[Test]
	public void FrameworkConfigThrowsOnAndroidDeviceConfigsSharingAnAvd()
	{
		var renamed = TestDeviceConfigs.Android with { Name = "Another label", IsLightTheme = false };

		var ctor = () => _ = new FrameworkConfig("D", [TestDeviceConfigs.Android, renamed], [Definition("J")], 1);

		_ = ctor.Should().Throw<ArgumentException>().WithMessage($"*devices of its own*{renamed.DeviceKey}*");
	}

	[Test]
	public void FrameworkConfigOrdersJourneysLongestFirst()
	{
		static JourneyDefinition DefinitionWithSteps(string name, int steps) =>
			Definition(
				name,
				[.. Enumerable.Range(1, steps).Select(_ => new JourneyStep(Dsl.None(), [new TestExpectation()]))]
			);

		var config = new FrameworkConfig(
			"D",
			[TestDeviceConfigs.Ios],
			[
				DefinitionWithSteps("short", 1),
				DefinitionWithSteps("long", 5),
				DefinitionWithSteps("mid", 3),
				DefinitionWithSteps("alsoMid", 3),
			],
			1
		);

		_ = config.Journeys.Select(journey => journey.Name).Should().Equal("long", "mid", "alsoMid", "short");
	}

	[Test]
	public void AFoldableDeviceConfigWithoutAFoldableJourneyIsRejected()
	{
		var foldable = TestDeviceConfigs.Ios with { IsFoldable = true };

		var ctor = () => _ = new FrameworkConfig("D", [foldable], [Definition("J")], 1);

		_ = ctor.Should()
			.Throw<ArgumentException>()
			.WithMessage($"*{foldable.Name}*describes a phone that folds*FoldableJourneyDefinition*");
	}

	[Test]
	public void AFoldableJourneyWithoutAFoldableDeviceConfigIsRejected()
	{
		var ctor = () => _ = new FrameworkConfig("D", [TestDeviceConfigs.Ios], [FoldableDefinition("F")], 1);

		_ = ctor.Should().Throw<ArgumentException>().WithMessage("*'F'*FoldableJourneyDefinition*IsFoldable*");
	}

	[Test]
	public void FoldableDeviceConfigsAndJourneysTogetherAreAccepted()
	{
		var foldable = TestDeviceConfigs.Ios with { IsFoldable = true };

		var config = new FrameworkConfig("D", [foldable], [FoldableDefinition("F"), Definition("J")], 1);

		_ = config.Journeys.Should().HaveCount(2);
	}

	[Test]
	public void ASuiteWithNeitherIsAccepted()
	{
		var config = new FrameworkConfig("D", [TestDeviceConfigs.Ios], [Definition("J")], 1);

		_ = config.Journeys.Should().ContainSingle();
	}
}
