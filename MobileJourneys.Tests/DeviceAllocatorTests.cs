using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using MobileJourneys.Framework;
using NUnit.Framework;

namespace MobileJourneys.Tests;

[TestFixture]
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public sealed class DeviceAllocatorTests : IDisposable
{
	private readonly FakeTimeProvider clock = new();
	private readonly JourneyDurationHistory history = new("/unused/journey-durations.json", []);
	private readonly TestRunLog log = new();

	public void Dispose() => log.Dispose();

	private DeviceConfigRun CreateRun(DeviceConfig config, int journeys) =>
		new(
			config,
			[.. Enumerable.Range(1, journeys).Select(i => new TestCase(config, TestJourneys.Single("J" + i)))],
			clock
		);

	/// <summary>Creates a run whose journeys have each passed once, taking the same duration.</summary>
	/// <param name="config">The device config the journeys run on.</param>
	/// <param name="journeys">How many journeys the run has.</param>
	/// <param name="seconds">The duration of each journey's pass, in seconds.</param>
	private DeviceConfigRun CreateRunWithPasses(DeviceConfig config, int journeys, double seconds)
	{
		var run = CreateRun(config, journeys);
		foreach (var testCase in run.Journeys)
		{
			history.RecordPass(testCase, TimeSpan.FromSeconds(seconds));
		}

		return run;
	}

	private DeviceAllocator CreateAllocator(int deviceLimit, params DeviceConfigRun[] runs) =>
		new(deviceLimit, runs, history, log.Log, clock);

	private static List<DeviceConfigRun> Allocate(DeviceAllocator allocator, int devices)
	{
		List<DeviceConfigRun> allocated = [];
		for (var i = 0; i < devices; i++)
		{
			_ = allocator.TryAllocate(out var run, out _).Should().BeTrue();
			allocated.Add(run);
		}

		return allocated;
	}

	private static void TakeJourney(DeviceAllocator allocator, DeviceConfigRun run, int worker) =>
		_ = allocator.TryTakeJourney(run, worker, out _).Should().BeTrue();

	[Test]
	public void RejectsADeviceLimitBelowOne()
	{
		var ios = CreateRun(TestDeviceConfigs.Ios, 1);

		_ = FluentActions.Invoking(() => CreateAllocator(0, ios)).Should().Throw<ArgumentOutOfRangeException>();
	}

	[Test]
	public void RejectsARunWithNoDeviceConfig() =>
		_ = FluentActions.Invoking(() => CreateAllocator(1)).Should().Throw<ArgumentException>();

	[Test]
	public void AllocatesNothingOnceTheLimitIsReached()
	{
		var ios = CreateRun(TestDeviceConfigs.Ios, 5);
		var allocator = CreateAllocator(1, ios);

		_ = allocator.TryAllocate(out _, out _).Should().BeTrue();
		_ = allocator.TryAllocate(out _, out _).Should().BeFalse();
	}

	[Test]
	public void GivesAConfigWithNoDeviceItsFirstBeforeAnotherConfigItsSecond()
	{
		var ios = CreateRunWithPasses(TestDeviceConfigs.Ios, 10, 60);
		var android = CreateRunWithPasses(TestDeviceConfigs.Android, 3, 1);
		var allocator = CreateAllocator(3, ios, android);

		_ = Allocate(allocator, 3).Should().Equal(ios, android, ios);
	}

	[Test]
	public void WritesWhyAConfigWithNoDeviceGotOne()
	{
		var ios = CreateRun(TestDeviceConfigs.Ios, 3);
		var allocator = CreateAllocator(2, ios);

		_ = Allocate(allocator, 1);

		_ = log.Text.Should().Contain("3 journeys waiting on no device: starting worker 1");
	}

	[Test]
	public void GivesAWorkerTheLowestIndexNoCountedDeviceOfItsConfigHolds()
	{
		var ios = CreateRun(TestDeviceConfigs.Ios, 9);
		var allocator = CreateAllocator(3, ios);
		_ = Allocate(allocator, 3);
		_ = allocator.Release(ios, 2, "frozen");

		_ = allocator.TryAllocate(out _, out var worker).Should().BeTrue();

		_ = worker.Should().Be(2);
	}

	[Test]
	public void ReplacesAConfigsFirstLostWorker()
	{
		var ios = CreateRun(TestDeviceConfigs.Ios, 3);
		var allocator = CreateAllocator(1, ios);
		_ = Allocate(allocator, 1);
		_ = allocator.Release(ios, 1, "frozen").Should().BeFalse();

		_ = allocator.TryAllocate(out _, out var worker).Should().BeTrue();

		_ = worker.Should().Be(1);
	}

	[Test]
	public void GivesNoDeviceToAConfigThatHasLostTwoWorkers()
	{
		var ios = CreateRun(TestDeviceConfigs.Ios, 3);
		var allocator = CreateAllocator(1, ios);
		_ = Allocate(allocator, 1);
		_ = allocator.Release(ios, 1, "frozen");
		_ = Allocate(allocator, 1);
		_ = allocator.Release(ios, 1, "frozen");

		_ = allocator.TryAllocate(out _, out _).Should().BeFalse();
	}

	[Test]
	public void StartsAConfigsClockWithItsFirstDevice()
	{
		var ios = CreateRun(TestDeviceConfigs.Ios, 1);
		var allocator = CreateAllocator(1, ios);
		clock.Advance(TimeSpan.FromSeconds(5));
		_ = ios.Timings.Summarize().Elapsed.Should().Be(TimeSpan.Zero);

		_ = Allocate(allocator, 1);
		clock.Advance(TimeSpan.FromSeconds(3));

		_ = ios.Timings.Summarize().Elapsed.Should().Be(TimeSpan.FromSeconds(3));
	}

	[Test]
	public void CountingGivesTheNextDeviceToTheConfigWithTheMostWaitingJourneysForEachDevice()
	{
		var ios = CreateRun(TestDeviceConfigs.Ios, 9);
		var android = CreateRun(TestDeviceConfigs.Android, 4);
		var allocator = CreateAllocator(5, ios, android);

		_ = Allocate(allocator, 5).Should().Equal(ios, android, ios, ios, android);
	}

	[Test]
	public void CountingBreaksATieInTheOrderTheConfigsWereGiven()
	{
		var ios = CreateRun(TestDeviceConfigs.Ios, 4);
		var android = CreateRun(TestDeviceConfigs.Android, 4);
		var allocator = CreateAllocator(3, android, ios);

		_ = Allocate(allocator, 3).Should().Equal(android, ios, android);
	}

	[Test]
	public void CountingGivesNoDeviceToAConfigWithNoMoreJourneysWaitingThanDevices()
	{
		var ios = CreateRun(TestDeviceConfigs.Ios, 2);
		var allocator = CreateAllocator(3, ios);
		_ = Allocate(allocator, 2);

		_ = allocator.TryAllocate(out _, out _).Should().BeFalse();
	}

	[Test]
	public void CountingWritesWhyItCounted()
	{
		var ios = CreateRun(TestDeviceConfigs.Ios, 3);
		var allocator = CreateAllocator(2, ios);

		_ = Allocate(allocator, 2);

		_ = log
			.Text.Should()
			.Contain(
				"3 journeys waiting on 1 device, and no journey of the run has a passing time to estimate from: "
					+ "starting worker 2"
			);
	}

	[Test]
	public void EstimatingCountsAFurtherDeviceAsReadyNowBeforeAnyStartIsMeasured()
	{
		var ios = CreateRunWithPasses(TestDeviceConfigs.Ios, 3, 10);
		var allocator = CreateAllocator(5, ios);

		_ = Allocate(allocator, 3);

		_ = allocator.TryAllocate(out _, out _).Should().BeFalse();
	}

	[Test]
	public void EstimatingGivesTheDeviceToTheConfigExpectedToFinishLast()
	{
		var ios = CreateRunWithPasses(TestDeviceConfigs.Ios, 4, 10);
		var android = CreateRunWithPasses(TestDeviceConfigs.Android, 3, 100);
		var allocator = CreateAllocator(3, ios, android);

		_ = Allocate(allocator, 3).Should().Equal(ios, android, android);
	}

	[Test]
	public void EstimatingStartsADeviceThatLetsTheConfigFinishSooner()
	{
		var ios = CreateRunWithPasses(TestDeviceConfigs.Ios, 6, 60);
		var allocator = CreateAllocator(2, ios);
		_ = Allocate(allocator, 1);
		clock.Advance(TimeSpan.FromSeconds(30));
		TakeJourney(allocator, ios, 1);

		_ = allocator.TryAllocate(out _, out _).Should().BeTrue();

		_ = log
			.Text.Should()
			.Contain(
				"5 journeys waiting on 1 device: finishes in 6m 0s, or in 3m 30s with another device ready in 30.0s: "
					+ "starting worker 2"
			);
	}

	[Test]
	public void EstimatingStartsNoDeviceThatWouldNotLetTheConfigFinishSooner()
	{
		var ios = CreateRunWithPasses(TestDeviceConfigs.Ios, 2, 10);
		var allocator = CreateAllocator(2, ios);
		_ = Allocate(allocator, 1);
		clock.Advance(TimeSpan.FromSeconds(100));
		TakeJourney(allocator, ios, 1);

		_ = allocator.TryAllocate(out _, out _).Should().BeFalse();

		_ = log
			.Text.Should()
			.Contain(
				"1 journey waiting on 1 device: finishes in 20.0s, or in 20.0s with another device ready in 1m 40s: "
					+ "not starting one"
			);
	}

	[Test]
	public void EstimatingStartsNoDeviceWhenTheConfigExpectedToFinishLastHasNothingWaiting()
	{
		var ios = CreateRunWithPasses(TestDeviceConfigs.Ios, 1, 100);
		var android = CreateRunWithPasses(TestDeviceConfigs.Android, 5, 1);
		var allocator = CreateAllocator(3, ios, android);
		_ = Allocate(allocator, 2);
		TakeJourney(allocator, ios, 1);
		TakeJourney(allocator, android, 1);

		_ = allocator.TryAllocate(out _, out _).Should().BeFalse();

		_ = log.Text.Should().Contain("0 journeys waiting on 1 device: finishes in 1m 40s: not starting one");
	}

	[Test]
	public void EstimatingExpectsAJourneyThatHasNotPassedToTakeItsConfigsAverage()
	{
		var ios = CreateRun(TestDeviceConfigs.Ios, 3);
		history.RecordPass(ios.Journeys[0], TimeSpan.FromSeconds(30));
		var android = CreateRunWithPasses(TestDeviceConfigs.Android, 1, 2);
		var allocator = CreateAllocator(3, ios, android);
		_ = Allocate(allocator, 2);
		TakeJourney(allocator, ios, 1);

		_ = allocator.TryAllocate(out _, out _);

		_ = log.Text.Should().Contain("2 journeys waiting on 1 device: finishes in 1m 30s");
	}

	[Test]
	public void EstimatingExpectsAJourneyOfAConfigWithNoPassToTakeTheRunsAverage()
	{
		var ios = CreateRun(TestDeviceConfigs.Ios, 3);
		var android = CreateRunWithPasses(TestDeviceConfigs.Android, 1, 20);
		var allocator = CreateAllocator(3, ios, android);
		_ = Allocate(allocator, 2);
		TakeJourney(allocator, ios, 1);

		_ = allocator.TryAllocate(out _, out _);

		_ = log
			.Text.Should()
			.Contain("2 journeys waiting on 1 device: finishes in 1m 0s, or in 40.0s with another device ready now");
	}

	[Test]
	public void EstimatingExpectsTheNextDeviceToStartAsSlowlyAsTheSlowestSoFar()
	{
		var ios = CreateRunWithPasses(TestDeviceConfigs.Ios, 10, 60);
		var allocator = CreateAllocator(3, ios);
		_ = Allocate(allocator, 2);
		clock.Advance(TimeSpan.FromSeconds(50));
		TakeJourney(allocator, ios, 2);
		clock.Advance(TimeSpan.FromSeconds(30));
		TakeJourney(allocator, ios, 1);

		_ = allocator.TryAllocate(out _, out _).Should().BeTrue();

		_ = log.Text.Should().Contain("with another device ready in 1m 20s: starting worker 3");
	}

	[Test]
	public void EstimatingExpectsADeviceRunningAJourneyToBeFreeWhenTheRestOfTheJourneyHasRun()
	{
		var ios = CreateRunWithPasses(TestDeviceConfigs.Ios, 6, 60);
		var allocator = CreateAllocator(2, ios);
		_ = Allocate(allocator, 1);
		clock.Advance(TimeSpan.FromSeconds(30));
		TakeJourney(allocator, ios, 1);
		clock.Advance(TimeSpan.FromSeconds(20));

		_ = allocator.TryAllocate(out _, out _);

		_ = log
			.Text.Should()
			.Contain(
				"5 journeys waiting on 1 device: finishes in 5m 40s, or in 3m 30s with another device ready in 30.0s"
			);
	}

	[Test]
	public void EstimatingExpectsADeviceWhoseJourneyHasRunLongerThanExpectedToBeFreeNow()
	{
		var ios = CreateRunWithPasses(TestDeviceConfigs.Ios, 6, 60);
		var allocator = CreateAllocator(2, ios);
		_ = Allocate(allocator, 1);
		clock.Advance(TimeSpan.FromSeconds(30));
		TakeJourney(allocator, ios, 1);
		clock.Advance(TimeSpan.FromSeconds(90));

		_ = allocator.TryAllocate(out _, out _);

		_ = log
			.Text.Should()
			.Contain(
				"5 journeys waiting on 1 device: finishes in 5m 0s, or in 3m 0s with another device ready in 30.0s"
			);
	}

	[Test]
	public void EstimatingExpectsAStartingDeviceToBeReadyWhenTheRestOfTheSlowestStartHasPassed()
	{
		var ios = CreateRunWithPasses(TestDeviceConfigs.Ios, 10, 60);
		var allocator = CreateAllocator(3, ios);
		_ = Allocate(allocator, 1);
		clock.Advance(TimeSpan.FromSeconds(50));
		TakeJourney(allocator, ios, 1);
		_ = Allocate(allocator, 1);
		clock.Advance(TimeSpan.FromSeconds(20));

		_ = allocator.TryAllocate(out _, out _);

		_ = log
			.Text.Should()
			.Contain(
				"9 journeys waiting on 2 devices: finishes in 5m 30s, or in 3m 50s with another device ready in 50.0s"
			);
	}

	[Test]
	public void EstimatingExpectsAStartingDeviceThatHasTakenLongerThanTheSlowestStartToBeReadyNow()
	{
		var ios = CreateRunWithPasses(TestDeviceConfigs.Ios, 10, 200);
		var allocator = CreateAllocator(3, ios);
		_ = Allocate(allocator, 1);
		clock.Advance(TimeSpan.FromSeconds(50));
		TakeJourney(allocator, ios, 1);
		_ = Allocate(allocator, 1);
		clock.Advance(TimeSpan.FromSeconds(80));

		_ = allocator.TryAllocate(out _, out _);

		_ = log
			.Text.Should()
			.Contain(
				"9 journeys waiting on 2 devices: finishes in 16m 40s, or in 12m 0s with another device ready in 50.0s"
			);
	}

	[Test]
	public void EstimatingExpectsTheConfigToFinishWithARunningJourneyThatEndsAfterTheWaitingOnes()
	{
		var ios = CreateRun(TestDeviceConfigs.Ios, 3);
		history.RecordPass(ios.Journeys[0], TimeSpan.FromSeconds(300));
		history.RecordPass(ios.Journeys[1], TimeSpan.FromSeconds(10));
		history.RecordPass(ios.Journeys[2], TimeSpan.FromSeconds(10));
		var allocator = CreateAllocator(3, ios);
		_ = Allocate(allocator, 2);
		clock.Advance(TimeSpan.FromSeconds(5));
		TakeJourney(allocator, ios, 1);

		_ = allocator.TryAllocate(out _, out _).Should().BeFalse();

		_ = log
			.Text.Should()
			.Contain(
				"2 journeys waiting on 2 devices: finishes in 5m 0s, or in 5m 0s with another device ready in 5.0s: "
					+ "not starting one"
			);
	}

	[Test]
	public void EstimatingStartsNoDeviceWhenTheConfigExpectedToFinishLastHasLostTwoWorkers()
	{
		var ios = CreateRunWithPasses(TestDeviceConfigs.Ios, 10, 100);
		var android = CreateRunWithPasses(TestDeviceConfigs.Android, 2, 1);
		var allocator = CreateAllocator(3, ios, android);
		_ = Allocate(allocator, 3).Should().Equal(ios, android, ios);
		_ = allocator.Release(ios, 1, "frozen");
		_ = Allocate(allocator, 1);
		_ = allocator.Release(ios, 1, "frozen");

		_ = allocator.TryAllocate(out _, out _).Should().BeFalse();

		_ = log
			.Text.Should()
			.Contain(
				"10 journeys waiting on 1 device: finishes in 16m 40s, and it has lost two workers: not starting one"
			);
	}

	[Test]
	public void EstimateFinishHandsEachJourneyToTheDeviceFreeSoonest() =>
		_ = DeviceAllocator
			.EstimateFinish(
				[TimeSpan.Zero, TimeSpan.FromSeconds(10)],
				[TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(20)]
			)
			.Should()
			.Be(TimeSpan.FromSeconds(40));

	[Test]
	public void EstimateFinishLeavesOutADeviceThatTakesNoJourney() =>
		_ = DeviceAllocator
			.EstimateFinish([TimeSpan.Zero, TimeSpan.FromSeconds(100)], [TimeSpan.FromSeconds(10)])
			.Should()
			.Be(TimeSpan.FromSeconds(10));

	[Test]
	public void EstimateFinishRejectsNoDevice() =>
		_ = FluentActions
			.Invoking(() => DeviceAllocator.EstimateFinish([], [TimeSpan.FromSeconds(5)]))
			.Should()
			.Throw<ArgumentException>();

	[Test]
	public void TryTakeJourneyHandsOutTheWaitingJourneysInOrder()
	{
		var ios = CreateRun(TestDeviceConfigs.Ios, 2);
		var allocator = CreateAllocator(1, ios);
		_ = Allocate(allocator, 1);

		_ = allocator.TryTakeJourney(ios, 1, out var first).Should().BeTrue();
		_ = allocator.TryTakeJourney(ios, 1, out var second).Should().BeTrue();
		_ = allocator.TryTakeJourney(ios, 1, out var none).Should().BeFalse();

		_ = new[] { first, second, none }.Should().Equal(ios.Journeys[0], ios.Journeys[1], null);
	}

	[Test]
	public void ReleaseWritesHowManyJourneysTheWorkerRanAndHowLongItsStartTook()
	{
		var ios = CreateRun(TestDeviceConfigs.Ios, 2);
		var allocator = CreateAllocator(1, ios);
		_ = Allocate(allocator, 1);
		clock.Advance(TimeSpan.FromSeconds(5));
		TakeJourney(allocator, ios, 1);
		TakeJourney(allocator, ios, 1);
		_ = allocator.TryTakeJourney(ios, 1, out _);

		_ = allocator.Release(ios, 1, null);

		_ = log.Text.Should().Contain("#1  ran 2 journeys; started in 5.0s" + Environment.NewLine);
	}

	[Test]
	public void ReleaseDoesNotCountAJourneyTheWorkerPutBack()
	{
		var ios = CreateRun(TestDeviceConfigs.Ios, 2);
		var allocator = CreateAllocator(1, ios);
		_ = Allocate(allocator, 1);
		TakeJourney(allocator, ios, 1);

		_ = allocator.Release(ios, 1, "frozen");

		_ = log.Text.Should().Contain("#1  ran 0 journeys; started in 0.0s");
	}

	[Test]
	public void ReleaseWritesTheStartExpectedOfTheWorker()
	{
		var ios = CreateRunWithPasses(TestDeviceConfigs.Ios, 10, 60);
		var allocator = CreateAllocator(2, ios);
		_ = Allocate(allocator, 1);
		clock.Advance(TimeSpan.FromSeconds(80));
		TakeJourney(allocator, ios, 1);
		_ = Allocate(allocator, 1);
		clock.Advance(TimeSpan.FromSeconds(100));
		TakeJourney(allocator, ios, 2);

		_ = allocator.Release(ios, 2, null);

		_ = log.Text.Should().Contain("#2  ran 0 journeys; started in 1m 40s, expected 1m 20s");
	}

	[Test]
	public void ReleaseWritesThatTheDeviceNeverBecameReady()
	{
		var ios = CreateRun(TestDeviceConfigs.Ios, 2);
		var allocator = CreateAllocator(1, ios);
		_ = Allocate(allocator, 1);

		_ = allocator.Release(ios, 1, "its device could not be started");

		_ = log.Text.Should().Contain("#1  ran 0 journeys; its device never became ready");
	}

	[Test]
	public void ReleaseRecordsTheLoss()
	{
		var ios = CreateRun(TestDeviceConfigs.Ios, 3);
		var allocator = CreateAllocator(1, ios);
		_ = Allocate(allocator, 1);

		_ = allocator.Release(ios, 1, "frozen");

		_ = ios.Losses.Should().Equal(new WorkerLoss(1, "frozen"));
	}

	[Test]
	public void ReleaseDoesNotRecordAWorkerThatRanOutOfJourneys()
	{
		var ios = CreateRun(TestDeviceConfigs.Ios, 1);
		var allocator = CreateAllocator(1, ios);
		_ = Allocate(allocator, 1);
		_ = ios.WaitingJourneys.TryDequeue(out _);

		_ = allocator.Release(ios, 1, null);

		_ = ios.Losses.Should().BeEmpty();
	}

	[Test]
	public void ReleaseRejectsAWorkerThatIsNotRunning()
	{
		var ios = CreateRun(TestDeviceConfigs.Ios, 3);
		var allocator = CreateAllocator(1, ios);
		_ = Allocate(allocator, 1);

		_ = allocator.Invoking(a => a.Release(ios, 2, null)).Should().Throw<ArgumentException>();
	}

	[Test]
	public void ReleaseReportsTheRunFinishedWhenItsLastDeviceEndsWithNoJourneysWaiting()
	{
		var ios = CreateRun(TestDeviceConfigs.Ios, 1);
		var allocator = CreateAllocator(1, ios);
		_ = Allocate(allocator, 1);
		_ = ios.WaitingJourneys.TryDequeue(out _);

		_ = allocator.Release(ios, 1, null).Should().BeTrue();
	}

	[Test]
	public void ReleaseReportsTheRunUnfinishedWhileAnotherOfItsDevicesRuns()
	{
		var ios = CreateRun(TestDeviceConfigs.Ios, 2);
		var allocator = CreateAllocator(2, ios);
		_ = Allocate(allocator, 2);
		_ = ios.WaitingJourneys.TryDequeue(out _);
		_ = ios.WaitingJourneys.TryDequeue(out _);

		_ = allocator.Release(ios, 1, null).Should().BeFalse();
	}

	[Test]
	public void ReleaseReportsTheRunUnfinishedWhenAFreshDeviceCanReplaceALostWorker()
	{
		var ios = CreateRun(TestDeviceConfigs.Ios, 3);
		var allocator = CreateAllocator(1, ios);
		_ = Allocate(allocator, 1);

		_ = allocator.Release(ios, 1, "frozen").Should().BeFalse();
	}

	[Test]
	public void ReleaseReportsTheRunFinishedWhenJourneysAreLeftButNoDeviceCanCome()
	{
		var ios = CreateRun(TestDeviceConfigs.Ios, 3);
		var allocator = CreateAllocator(1, ios);
		_ = Allocate(allocator, 1);
		_ = allocator.Release(ios, 1, "frozen");
		_ = Allocate(allocator, 1);

		_ = allocator.Release(ios, 1, "frozen").Should().BeTrue();
	}

	[Test]
	public void ReleaseAfterCancellationFinishesTheRunWithoutAReplacement()
	{
		var ios = CreateRun(TestDeviceConfigs.Ios, 3);
		var allocator = CreateAllocator(1, ios);
		_ = Allocate(allocator, 1);
		allocator.StopAllocating();

		_ = allocator.Release(ios, 1, null).Should().BeTrue();
		_ = allocator.TryAllocate(out _, out _).Should().BeFalse();
	}
}
