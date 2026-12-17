using AwesomeAssertions;
using MobileJourneys.Framework;
using NUnit.Framework;

namespace MobileJourneys.Tests;

[TestFixture]
[NonParallelizable]
public sealed class RunReporterTests
{
	[SetUp]
	public void Reset() => FailureSummary.ResetForTest();

	[Test]
	public void InterruptedRunExitsWithTheInterruptedCode()
	{
		using var log = new TestRunLog();
		var reporter = new ConsoleReporter(log.Log);

		reporter.ReportInterruption();

		_ = reporter.Summarize().Should().Be(RunReporter.InterruptedExitCode);
	}

	[Test]
	public void RunCutShortByAFaultFailsWithNoJourneyFailed()
	{
		using var log = new TestRunLog();
		var reporter = new ConsoleReporter(log.Log);

		reporter.ReportFault(new InvalidOperationException("the server went away"));

		_ = reporter.Summarize().Should().Be(1);
	}

	[Test]
	public void RunInterruptedAfterAFaultExitsWithTheInterruptedCode()
	{
		using var log = new TestRunLog();
		var reporter = new ConsoleReporter(log.Log);
		reporter.ReportFault(new InvalidOperationException("the server went away"));

		reporter.ReportInterruption();

		_ = reporter.Summarize().Should().Be(RunReporter.InterruptedExitCode);
	}

	[Test]
	public void AnEventIsWrittenToTheRunLog()
	{
		using var log = new TestRunLog();
		var reporter = new ConsoleReporter(log.Log);

		reporter.ReportWorkerRetrying(TestDeviceConfigs.Android, 1, "its device stopped responding");

		_ = log.Text.Should().Contain("retrying: its device stopped responding");
	}

	[Test]
	public void AFinishedJourneyIsWrittenToTheRunLogWithItsExpectedDuration()
	{
		using var log = new TestRunLog();
		var reporter = new ConsoleReporter(log.Log);
		var testCase = new TestCase(TestDeviceConfigs.Ios, TestJourneys.Single("About"));

		reporter.ReportJourneyCompleted(
			new JourneyResult(testCase, true, TimeSpan.FromSeconds(47.7), "", null),
			TimeSpan.FromSeconds(14.4)
		);

		_ = log.Text.Should().Contain("About passed in 47.7s, expected 14.4s");
	}

	[Test]
	public void AFinishedJourneyWithNoExpectedDurationIsWrittenToTheRunLogWithItsDurationAlone()
	{
		using var log = new TestRunLog();
		var reporter = new ConsoleReporter(log.Log);
		var testCase = new TestCase(TestDeviceConfigs.Ios, TestJourneys.Single("About"));

		reporter.ReportJourneyCompleted(new JourneyResult(testCase, true, TimeSpan.FromSeconds(47.7), "", null), null);

		_ = log.Text.Should().EndWith("About passed in 47.7s" + Environment.NewLine);
	}

	[Test]
	public void DurationUnderAMinuteReadsInTenthsOfASecond() =>
		_ = RunReporter.Duration(TimeSpan.FromMilliseconds(12_340)).Should().Be("12.3s");

	[Test]
	public void DurationFromAMinuteReadsInMinutesAndSeconds() =>
		_ = RunReporter.Duration(TimeSpan.FromSeconds(1023)).Should().Be("17m 3s");
}
