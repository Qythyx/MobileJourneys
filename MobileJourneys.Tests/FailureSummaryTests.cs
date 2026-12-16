using AwesomeAssertions;
using MobileJourneys.Framework;
using NUnit.Framework;

namespace MobileJourneys.Tests;

/// <summary>
/// Covers <see cref="FailureSummary"/>. <see cref="FailureSummary.RecordFailure"/> is the
/// load-bearing entry point that <see cref="RunReporter.JourneyCompleted"/> calls;
/// <see cref="FailureSummary.Print"/> emits the end-of-run banner that groups failures by device config.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class FailureSummaryTests
{
	[SetUp]
	public void Reset() => FailureSummary.ResetForTest();

	private static TestCase MakeCase(DeviceConfig config, string journeyName) =>
		new(config, new Journey(new TestJourneyEnvironment(), [new TestExpectation()], [], [], journeyName));

	[Test]
	public void RecordFailureFirstCallAddsConfigEntry()
	{
		FailureSummary.RecordFailure(MakeCase(TestDeviceConfigs.Ios, "Login"));

		var snapshot = FailureSummary.SnapshotForTest();
		_ = snapshot.Should().HaveCount(1);
		_ = snapshot[TestDeviceConfigs.Ios.ToString()].Should().BeEquivalentTo(["Login"]);
	}

	[Test]
	public void RecordFailureMultipleJourneysSameConfigAggregateUnderOneKey()
	{
		FailureSummary.RecordFailure(MakeCase(TestDeviceConfigs.Ios, "Login"));
		FailureSummary.RecordFailure(MakeCase(TestDeviceConfigs.Ios, "Logout"));
		FailureSummary.RecordFailure(MakeCase(TestDeviceConfigs.Ios, "Settings"));

		var snapshot = FailureSummary.SnapshotForTest();
		_ = snapshot.Should().HaveCount(1);
		_ = snapshot[TestDeviceConfigs.Ios.ToString()].Should().BeEquivalentTo(["Login", "Logout", "Settings"]);
	}

	[Test]
	public void RecordFailureDifferentConfigsStayInSeparateEntries()
	{
		FailureSummary.RecordFailure(MakeCase(TestDeviceConfigs.Ios, "Login"));
		FailureSummary.RecordFailure(MakeCase(TestDeviceConfigs.Android, "Login"));

		var snapshot = FailureSummary.SnapshotForTest();
		_ = snapshot.Should().HaveCount(2);
		_ = snapshot[TestDeviceConfigs.Ios.ToString()].Should().BeEquivalentTo(["Login"]);
		_ = snapshot[TestDeviceConfigs.Android.ToString()].Should().BeEquivalentTo(["Login"]);
	}

	[Test]
	public void PrintWritesNothingWhenNoFailuresRecorded()
	{
		using var sw = new StringWriter();

		FailureSummary.Print(sw);

		_ = sw.ToString().Should().BeEmpty();
	}

	[Test]
	public void PrintBannerIncludesTotalFailureCount()
	{
		FailureSummary.RecordFailure(MakeCase(TestDeviceConfigs.Ios, "Login"));
		FailureSummary.RecordFailure(MakeCase(TestDeviceConfigs.Ios, "Logout"));
		FailureSummary.RecordFailure(MakeCase(TestDeviceConfigs.Android, "Login"));
		using var sw = new StringWriter();

		FailureSummary.Print(sw);

		_ = sw.ToString().Should().Contain("FAILED JOURNEYS (3)");
	}

	[Test]
	public void PrintGroupsJourneysUnderTheirConfigName()
	{
		FailureSummary.RecordFailure(MakeCase(TestDeviceConfigs.Ios, "Login"));
		FailureSummary.RecordFailure(MakeCase(TestDeviceConfigs.Ios, "Logout"));
		using var sw = new StringWriter();

		FailureSummary.Print(sw);

		var output = sw.ToString();
		_ = output.Should().Contain(TestDeviceConfigs.Ios.ToString());
		_ = output.Should().Contain("    - Login");
		_ = output.Should().Contain("    - Logout");
	}

	[Test]
	public void PrintSortsConfigsAlphabetically()
	{
		// Insertion order is iOS first, but Android sorts before iOS — verify the banner
		// reflects sort order, not insertion order, so reports are stable across runs.
		FailureSummary.RecordFailure(MakeCase(TestDeviceConfigs.Ios, "Login"));
		FailureSummary.RecordFailure(MakeCase(TestDeviceConfigs.Android, "Login"));
		using var sw = new StringWriter();

		FailureSummary.Print(sw);

		var output = sw.ToString();
		var androidIdx = output.IndexOf(TestDeviceConfigs.Android.ToString(), StringComparison.Ordinal);
		var iosIdx = output.IndexOf(TestDeviceConfigs.Ios.ToString(), StringComparison.Ordinal);
		_ = androidIdx.Should().BeGreaterThanOrEqualTo(0);
		_ = iosIdx.Should().BeGreaterThanOrEqualTo(0);
		_ = androidIdx.Should().BeLessThan(iosIdx);
	}

	[Test]
	public void PrintSortsJourneysAlphabeticallyWithinAConfig()
	{
		FailureSummary.RecordFailure(MakeCase(TestDeviceConfigs.Ios, "Zeta"));
		FailureSummary.RecordFailure(MakeCase(TestDeviceConfigs.Ios, "Alpha"));
		FailureSummary.RecordFailure(MakeCase(TestDeviceConfigs.Ios, "Mu"));
		using var sw = new StringWriter();

		FailureSummary.Print(sw);

		var output = sw.ToString();
		var alphaIdx = output.IndexOf("- Alpha", StringComparison.Ordinal);
		var muIdx = output.IndexOf("- Mu", StringComparison.Ordinal);
		var zetaIdx = output.IndexOf("- Zeta", StringComparison.Ordinal);
		_ = alphaIdx.Should().BeLessThan(muIdx);
		_ = muIdx.Should().BeLessThan(zetaIdx);
	}
}
