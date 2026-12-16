using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using MobileJourneys.Framework;
using NUnit.Framework;

namespace MobileJourneys.Tests;

[TestFixture]
public sealed class DeviceConfigRunTests
{
	[Test]
	public void WaitingJourneysHoldTheSelectedJourneysInOrder()
	{
		List<TestCase> cases =
		[
			new(TestDeviceConfigs.Ios, TestJourneys.Single("Login")),
			new(TestDeviceConfigs.Ios, TestJourneys.Single("Checkout")),
			new(TestDeviceConfigs.Ios, TestJourneys.Single("Settings")),
		];

		var run = new DeviceConfigRun(TestDeviceConfigs.Ios, cases, new FakeTimeProvider());

		_ = run.WaitingJourneys.Should().Equal(cases);
	}

	[Test]
	public void RecordLossKeepsLossesInTheOrderTheyHappened()
	{
		var run = new DeviceConfigRun(TestDeviceConfigs.Ios, [], new FakeTimeProvider());

		run.RecordLoss(2, "frozen");
		run.RecordLoss(1, "crashed");

		_ = run.Losses.Should().Equal(new WorkerLoss(2, "frozen"), new WorkerLoss(1, "crashed"));
	}

	[Test]
	public void TimingsUseTheConfigsWaitBudget()
	{
		var config = TestDeviceConfigs.Ios with { WaitBudget = TimeSpan.FromSeconds(17) };

		var run = new DeviceConfigRun(config, [], new FakeTimeProvider());

		_ = run.Timings.WaitBudget.Should().Be(TimeSpan.FromSeconds(17));
	}
}
