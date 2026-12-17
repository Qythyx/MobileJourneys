using AwesomeAssertions;
using MobileJourneys.Framework;
using NUnit.Framework;

namespace MobileJourneys.Tests;

[TestFixture]
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public sealed class JourneyDurationHistoryTests : IDisposable
{
	private readonly string folder = Path.Combine(
		Path.GetTempPath(),
		"JourneyDurationHistoryTests",
		Path.GetRandomFileName()
	);

	private readonly FrameworkConfig config = CreateSuite("Suite", "About", "Login");

	private string FilePath => Path.Combine(folder, "history", "journey-durations.json");

	public void Dispose()
	{
		if (Directory.Exists(folder))
		{
			Directory.Delete(folder, true);
		}
	}

	private static FrameworkConfig CreateSuite(string displayName, params string[] journeys) =>
		new(
			displayName,
			[TestDeviceConfigs.Ios],
			[
				.. journeys.Select(name => new JourneyDefinition(
					new TestJourneyEnvironment(),
					[new TestExpectation()],
					[],
					[],
					[],
					name
				)),
			],
			1
		);

	private static TestCase CreateTestCase(FrameworkConfig suite, string journey) =>
		new(TestDeviceConfigs.Ios, suite.Journeys.Single(candidate => candidate.Name == journey));

	private JourneyDurationHistory LoadMissingHistory() => JourneyDurationHistory.Load(FilePath, config);

	[Test]
	public void ExpectsNoDurationOfAJourneyThatHasNotPassed() =>
		_ = LoadMissingHistory().GetExpectedDuration(CreateTestCase(config, "About")).Should().BeNull();

	[Test]
	public void ExpectsTheDurationOfTheOnlyPass()
	{
		var history = LoadMissingHistory();
		history.RecordPass(CreateTestCase(config, "About"), TimeSpan.FromSeconds(15));

		_ = history.GetExpectedDuration(CreateTestCase(config, "About")).Should().Be(TimeSpan.FromSeconds(15));
	}

	[Test]
	public void ExpectsTheAverageDurationOfTwoPasses()
	{
		var history = LoadMissingHistory();
		history.RecordPass(CreateTestCase(config, "About"), TimeSpan.FromSeconds(10));
		history.RecordPass(CreateTestCase(config, "About"), TimeSpan.FromSeconds(15));

		_ = history.GetExpectedDuration(CreateTestCase(config, "About")).Should().Be(TimeSpan.FromSeconds(12.5));
	}

	[Test]
	public void ExpectsTheMedianDurationOfThreePasses()
	{
		var history = LoadMissingHistory();
		history.RecordPass(CreateTestCase(config, "About"), TimeSpan.FromSeconds(15.7));
		history.RecordPass(CreateTestCase(config, "About"), TimeSpan.FromSeconds(47.7));
		history.RecordPass(CreateTestCase(config, "About"), TimeSpan.FromSeconds(13.1));

		_ = history.GetExpectedDuration(CreateTestCase(config, "About")).Should().Be(TimeSpan.FromSeconds(15.7));
	}

	[Test]
	public void KeepsTheDurationsOfTheLastThreePasses()
	{
		var history = LoadMissingHistory();
		history.RecordPass(CreateTestCase(config, "About"), TimeSpan.FromSeconds(10));
		history.RecordPass(CreateTestCase(config, "About"), TimeSpan.FromSeconds(20));
		history.RecordPass(CreateTestCase(config, "About"), TimeSpan.FromSeconds(30));
		history.RecordPass(CreateTestCase(config, "About"), TimeSpan.FromSeconds(40));

		_ = history.GetExpectedDuration(CreateTestCase(config, "About")).Should().Be(TimeSpan.FromSeconds(30));
	}

	[Test]
	public void ReadsBackWhatItSaved()
	{
		var history = LoadMissingHistory();
		history.RecordPass(CreateTestCase(config, "About"), TimeSpan.FromSeconds(10));
		history.RecordPass(CreateTestCase(config, "About"), TimeSpan.FromSeconds(20));

		history.Save();

		_ = JourneyDurationHistory
			.Load(FilePath, config)
			.GetExpectedDuration(CreateTestCase(config, "About"))
			.Should()
			.Be(TimeSpan.FromSeconds(15));
	}

	[Test]
	public void ReadsAFileThatCannotBeParsedAsNoDurations()
	{
		_ = Directory.CreateDirectory(Path.GetDirectoryName(FilePath) ?? "");
		File.WriteAllText(FilePath, "{\"iPhone\": {\"About\": [\"00:00:1");

		_ = LoadMissingHistory().GetExpectedDuration(CreateTestCase(config, "About")).Should().BeNull();
	}

	[Test]
	public void DropsTheDurationsOfAJourneyTheSuiteNoLongerHas()
	{
		var history = LoadMissingHistory();
		history.RecordPass(CreateTestCase(config, "About"), TimeSpan.FromSeconds(10));
		history.RecordPass(CreateTestCase(config, "Login"), TimeSpan.FromSeconds(20));
		history.Save();
		var renamed = CreateSuite("Suite", "About", "SignIn");
		JourneyDurationHistory.Load(FilePath, renamed).Save();

		var reloaded = JourneyDurationHistory.Load(FilePath, config);

		_ = new[]
		{
			reloaded.GetExpectedDuration(CreateTestCase(config, "About")),
			reloaded.GetExpectedDuration(CreateTestCase(config, "Login")),
		}
			.Should()
			.Equal(TimeSpan.FromSeconds(10), null);
	}

	[Test]
	public void KeepsTheFileInAFolderNamedAfterTheSuiteWithItsInvalidCharactersReplaced() =>
		_ = JourneyDurationHistory
			.GetFilePath(CreateSuite("Beerbox/UI\0Tests", "About"))
			.Should()
			.EndWith(Path.Combine("MobileJourneys", "Beerbox_UI_Tests", "journey-durations.json"));
}
