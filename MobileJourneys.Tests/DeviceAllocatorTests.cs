using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using MobileJourneys.Framework;
using NUnit.Framework;

namespace MobileJourneys.Tests;

[TestFixture]
public sealed class DeviceAllocatorTests
{
	private static DeviceConfigRun Run(DeviceConfig config, int journeys, TimeProvider clock) =>
		new(
			config,
			[.. Enumerable.Range(1, journeys).Select(i => new TestCase(config, TestJourneys.Single("J" + i)))],
			clock
		);

	private static DeviceConfigRun Run(DeviceConfig config, int journeys) =>
		Run(config, journeys, new FakeTimeProvider());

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

	[Test]
	public void RejectsADeviceLimitBelowOne()
	{
		var ios = Run(TestDeviceConfigs.Ios, 1);

		_ = FluentActions.Invoking(() => new DeviceAllocator(0, [ios])).Should().Throw<ArgumentOutOfRangeException>();
	}

	[Test]
	public void RejectsARunWithNoDeviceConfig() =>
		_ = FluentActions.Invoking(() => new DeviceAllocator(1, [])).Should().Throw<ArgumentException>();

	[Test]
	public void AllocatesNothingOnceTheLimitIsReached()
	{
		var ios = Run(TestDeviceConfigs.Ios, 5);
		var allocator = new DeviceAllocator(1, [ios]);

		_ = allocator.TryAllocate(out _, out _).Should().BeTrue();
		_ = allocator.TryAllocate(out _, out _).Should().BeFalse();
	}

	[Test]
	public void GivesAConfigWithNoDeviceItsFirstBeforeAnotherConfigItsSecond()
	{
		var ios = Run(TestDeviceConfigs.Ios, 10);
		var android = Run(TestDeviceConfigs.Android, 3);
		var allocator = new DeviceAllocator(3, [ios, android]);

		_ = Allocate(allocator, 3).Should().Equal(ios, android, ios);
	}

	[Test]
	public void GivesTheNextDeviceToTheConfigWithTheMostWaitingJourneysForEachDevice()
	{
		var ios = Run(TestDeviceConfigs.Ios, 9);
		var android = Run(TestDeviceConfigs.Android, 4);
		var allocator = new DeviceAllocator(5, [ios, android]);

		_ = Allocate(allocator, 5).Should().Equal(ios, android, ios, ios, android);
	}

	[Test]
	public void BreaksATieInTheOrderTheConfigsWereGiven()
	{
		var ios = Run(TestDeviceConfigs.Ios, 4);
		var android = Run(TestDeviceConfigs.Android, 4);
		var allocator = new DeviceAllocator(3, [android, ios]);

		_ = Allocate(allocator, 3).Should().Equal(android, ios, android);
	}

	[Test]
	public void GivesNoDeviceToAConfigWithNoMoreJourneysWaitingThanDevicesRunning()
	{
		var ios = Run(TestDeviceConfigs.Ios, 2);
		var allocator = new DeviceAllocator(3, [ios]);
		_ = Allocate(allocator, 2);

		_ = allocator.TryAllocate(out _, out _).Should().BeFalse();
	}

	[Test]
	public void GivesAWorkerTheLowestIndexNoRunningDeviceOfItsConfigHolds()
	{
		var ios = Run(TestDeviceConfigs.Ios, 9);
		var allocator = new DeviceAllocator(3, [ios]);
		_ = Allocate(allocator, 3);
		_ = allocator.Release(ios, 2, "frozen");

		_ = allocator.TryAllocate(out _, out var worker).Should().BeTrue();

		_ = worker.Should().Be(2);
	}

	[Test]
	public void ReplacesAConfigsFirstLostWorker()
	{
		var ios = Run(TestDeviceConfigs.Ios, 3);
		var allocator = new DeviceAllocator(1, [ios]);
		_ = Allocate(allocator, 1);
		_ = allocator.Release(ios, 1, "frozen").Should().BeFalse();

		_ = allocator.TryAllocate(out _, out var worker).Should().BeTrue();

		_ = worker.Should().Be(1);
	}

	[Test]
	public void GivesNoDeviceToAConfigThatHasLostTwoWorkers()
	{
		var ios = Run(TestDeviceConfigs.Ios, 3);
		var allocator = new DeviceAllocator(1, [ios]);
		_ = Allocate(allocator, 1);
		_ = allocator.Release(ios, 1, "frozen");
		_ = Allocate(allocator, 1);
		_ = allocator.Release(ios, 1, "frozen");

		_ = allocator.TryAllocate(out _, out _).Should().BeFalse();
	}

	[Test]
	public void ReleaseRecordsTheLoss()
	{
		var ios = Run(TestDeviceConfigs.Ios, 3);
		var allocator = new DeviceAllocator(1, [ios]);
		_ = Allocate(allocator, 1);

		_ = allocator.Release(ios, 1, "frozen");

		_ = ios.Losses.Should().Equal(new WorkerLoss(1, "frozen"));
	}

	[Test]
	public void ReleaseDoesNotRecordAWorkerThatRanOutOfJourneys()
	{
		var ios = Run(TestDeviceConfigs.Ios, 1);
		var allocator = new DeviceAllocator(1, [ios]);
		_ = Allocate(allocator, 1);
		_ = ios.WaitingJourneys.TryDequeue(out _);

		_ = allocator.Release(ios, 1, null);

		_ = ios.Losses.Should().BeEmpty();
	}

	[Test]
	public void ReleaseRejectsAWorkerThatIsNotRunning()
	{
		var ios = Run(TestDeviceConfigs.Ios, 3);
		var allocator = new DeviceAllocator(1, [ios]);
		_ = Allocate(allocator, 1);

		_ = allocator.Invoking(a => a.Release(ios, 2, null)).Should().Throw<ArgumentException>();
	}

	[Test]
	public void ReleaseReportsTheRunFinishedWhenItsLastDeviceEndsWithNoJourneysWaiting()
	{
		var ios = Run(TestDeviceConfigs.Ios, 1);
		var allocator = new DeviceAllocator(1, [ios]);
		_ = Allocate(allocator, 1);
		_ = ios.WaitingJourneys.TryDequeue(out _);

		_ = allocator.Release(ios, 1, null).Should().BeTrue();
	}

	[Test]
	public void ReleaseReportsTheRunUnfinishedWhileAnotherOfItsDevicesRuns()
	{
		var ios = Run(TestDeviceConfigs.Ios, 2);
		var allocator = new DeviceAllocator(2, [ios]);
		_ = Allocate(allocator, 2);
		_ = ios.WaitingJourneys.TryDequeue(out _);
		_ = ios.WaitingJourneys.TryDequeue(out _);

		_ = allocator.Release(ios, 1, null).Should().BeFalse();
	}

	[Test]
	public void ReleaseReportsTheRunUnfinishedWhenAFreshDeviceCanReplaceALostWorker()
	{
		var ios = Run(TestDeviceConfigs.Ios, 3);
		var allocator = new DeviceAllocator(1, [ios]);
		_ = Allocate(allocator, 1);

		_ = allocator.Release(ios, 1, "frozen").Should().BeFalse();
	}

	[Test]
	public void ReleaseReportsTheRunFinishedWhenJourneysAreLeftButNoDeviceCanCome()
	{
		var ios = Run(TestDeviceConfigs.Ios, 3);
		var allocator = new DeviceAllocator(1, [ios]);
		_ = Allocate(allocator, 1);
		_ = allocator.Release(ios, 1, "frozen");
		_ = Allocate(allocator, 1);

		_ = allocator.Release(ios, 1, "frozen").Should().BeTrue();
	}

	[Test]
	public void ReleaseAfterCancellationFinishesTheRunWithoutAReplacement()
	{
		var ios = Run(TestDeviceConfigs.Ios, 3);
		var allocator = new DeviceAllocator(1, [ios]);
		_ = Allocate(allocator, 1);
		allocator.StopAllocating();

		_ = allocator.Release(ios, 1, null).Should().BeTrue();
		_ = allocator.TryAllocate(out _, out _).Should().BeFalse();
	}

	[Test]
	public void StartsAConfigsClockWithItsFirstDevice()
	{
		var clock = new FakeTimeProvider();
		var ios = Run(TestDeviceConfigs.Ios, 1, clock);
		var allocator = new DeviceAllocator(1, [ios]);
		clock.Advance(TimeSpan.FromSeconds(5));
		_ = ios.Timings.Summarize().Elapsed.Should().Be(TimeSpan.Zero);

		_ = Allocate(allocator, 1);
		clock.Advance(TimeSpan.FromSeconds(3));

		_ = ios.Timings.Summarize().Elapsed.Should().Be(TimeSpan.FromSeconds(3));
	}
}
