using AwesomeAssertions;
using MobileJourneys.Framework;
using NUnit.Framework;
using Spectre.Console;

namespace MobileJourneys.Tests;

[TestFixture]
public sealed class DeviceConfigStatusTableTests
{
	[Test]
	public void ADeviceConfigWithNoDeviceShowsWaitingForADevice()
	{
		var table = new DeviceConfigStatusTable([(TestDeviceConfigs.Ios, 3)]);

		_ = Markup.Remove(table.CurrentCell(TestDeviceConfigs.Ios)).Should().Contain("waiting for a device…");
	}

	[Test]
	public void DeviceStartingShowsStartingTheDevice()
	{
		var table = new DeviceConfigStatusTable([(TestDeviceConfigs.Ios, 3)]);

		table.DeviceStarting(TestDeviceConfigs.Ios, 1);

		_ = Markup.Remove(table.CurrentCell(TestDeviceConfigs.Ios)).Should().Be("starting the device…");
	}

	[Test]
	public void DeviceStartingReplacesTheLostLineOfTheSameWorker()
	{
		var table = new DeviceConfigStatusTable([(TestDeviceConfigs.Ios, 3)]);
		table.DeviceStarting(TestDeviceConfigs.Ios, 1);
		table.DeviceStarting(TestDeviceConfigs.Ios, 2);
		table.Lost(TestDeviceConfigs.Ios, 2, "its session died and would not reopen.");

		table.DeviceStarting(TestDeviceConfigs.Ios, 2);

		_ = Markup
			.Remove(table.CurrentCell(TestDeviceConfigs.Ios))
			.Should()
			.Be("1: starting the device…\n2: starting the device…");
	}

	[Test]
	public void WorkerFinishedRemovesItsLine()
	{
		var table = new DeviceConfigStatusTable([(TestDeviceConfigs.Ios, 3)]);
		table.DeviceStarting(TestDeviceConfigs.Ios, 1);
		table.Step(TestDeviceConfigs.Ios, 2, "Checkout", 1, 4, "open cart");

		table.WorkerFinished(TestDeviceConfigs.Ios, 1);

		_ = Markup.Remove(table.CurrentCell(TestDeviceConfigs.Ios)).Should().Be("Checkout 1/4 open cart");
	}

	[Test]
	public void RetryingMarksOnlyTheNamedWorker()
	{
		var table = new DeviceConfigStatusTable([(TestDeviceConfigs.Ios, 3)]);
		table.DeviceStarting(TestDeviceConfigs.Ios, 1);
		table.DeviceStarting(TestDeviceConfigs.Ios, 2);

		table.Retrying(TestDeviceConfigs.Ios, 2, "an instance exited while booting");

		_ = Markup
			.Remove(table.CurrentCell(TestDeviceConfigs.Ios))
			.Should()
			.Be("1: starting the device…\n2: retrying — an instance exited while booting");
	}

	[Test]
	public void OneWorkersCellIsTheBareText()
	{
		var table = new DeviceConfigStatusTable([(TestDeviceConfigs.Ios, 3)]);

		table.Step(TestDeviceConfigs.Ios, 1, "Login", 2, 5, "tap sign in");

		_ = Markup.Remove(table.CurrentCell(TestDeviceConfigs.Ios)).Should().Be("Login 2/5 tap sign in");
	}

	[Test]
	public void AReadyWorkerSaysWhatItIsDoingRatherThanNothing()
	{
		var table = new DeviceConfigStatusTable([(TestDeviceConfigs.Ios, 3)]);

		table.Ready(TestDeviceConfigs.Ios, 1);

		_ = Markup.Remove(table.CurrentCell(TestDeviceConfigs.Ios)).Should().Be("device up — preparing it…");
	}

	[Test]
	public void APreparingWorkerNamesTheJourneyItIsSettingUp()
	{
		var table = new DeviceConfigStatusTable([(TestDeviceConfigs.Ios, 3)]);

		table.Step(TestDeviceConfigs.Ios, 1, "Login", 5, 5, "tap sign in");
		table.Preparing(TestDeviceConfigs.Ios, 1, "Checkout");

		_ = Markup.Remove(table.CurrentCell(TestDeviceConfigs.Ios)).Should().Be("Checkout — launching the app…");
	}

	[Test]
	public void SeveralWorkersCellHasOneNumberedLinePerWorker()
	{
		var table = new DeviceConfigStatusTable([(TestDeviceConfigs.Ios, 3)]);
		table.DeviceStarting(TestDeviceConfigs.Ios, 1);

		table.Step(TestDeviceConfigs.Ios, 2, "Checkout", 1, 4, "open cart");

		_ = Markup
			.Remove(table.CurrentCell(TestDeviceConfigs.Ios))
			.Should()
			.Be("1: starting the device…\n2: Checkout 1/4 open cart");
	}

	[Test]
	public void LostWorkerLineStaysWhileOthersAdvance()
	{
		var table = new DeviceConfigStatusTable([(TestDeviceConfigs.Ios, 3)]);

		table.Lost(TestDeviceConfigs.Ios, 2, "its session died and would not reopen.");
		table.Step(TestDeviceConfigs.Ios, 1, "Login", 3, 5, "enter password");

		_ = Markup
			.Remove(table.CurrentCell(TestDeviceConfigs.Ios))
			.Should()
			.Be("1: Login 3/5 enter password\n2: lost — its session died and would not reopen.");
	}

	[Test]
	public void FinishedDeviceConfigCollapsesToOneLine()
	{
		var table = new DeviceConfigStatusTable([(TestDeviceConfigs.Ios, 1)]);
		table.DeviceStarting(TestDeviceConfigs.Ios, 2);

		table.Step(TestDeviceConfigs.Ios, 1, "Login", 1, 1, "done");
		table.JourneyDone(TestDeviceConfigs.Ios, true);

		_ = Markup.Remove(table.CurrentCell(TestDeviceConfigs.Ios)).Should().Be("all journeys completed");
	}

	[Test]
	public void AStepShowsItsJourneyAndStepNamesInBlueAndItsPositionDim()
	{
		var table = new DeviceConfigStatusTable([(TestDeviceConfigs.Ios, 3)]);

		table.Step(TestDeviceConfigs.Ios, 1, "Login", 2, 5, "tap sign in");

		_ = table.CurrentCell(TestDeviceConfigs.Ios).Should().Be("[blue]Login[/] [dim]2/5[/] [blue]tap sign in[/]");
	}

	[Test]
	public void AWorkerNumberIsDim()
	{
		var table = new DeviceConfigStatusTable([(TestDeviceConfigs.Ios, 3)]);
		table.DeviceStarting(TestDeviceConfigs.Ios, 1);

		table.DeviceStarting(TestDeviceConfigs.Ios, 2);

		_ = table.CurrentCell(TestDeviceConfigs.Ios).Should().StartWith("[dim]1:[/] ");
	}

	[Test]
	public void ARetryingWorkerIsYellow()
	{
		var table = new DeviceConfigStatusTable([(TestDeviceConfigs.Ios, 3)]);

		table.Retrying(TestDeviceConfigs.Ios, 1, "the session died");

		_ = table.CurrentCell(TestDeviceConfigs.Ios).Should().Be("[yellow]retrying — the session died[/]");
	}

	[Test]
	public void AFinishedDeviceConfigIsGreen()
	{
		var table = new DeviceConfigStatusTable([(TestDeviceConfigs.Ios, 1)]);

		table.JourneyDone(TestDeviceConfigs.Ios, true);

		_ = table.CurrentCell(TestDeviceConfigs.Ios).Should().Be("[green]all journeys completed[/]");
	}

	[Test]
	public void AReasonWithBracketsIsShownAsWritten()
	{
		var table = new DeviceConfigStatusTable([(TestDeviceConfigs.Ios, 3)]);

		table.Abandoned(TestDeviceConfigs.Ios, "adb exited [code 1]");

		_ = Markup.Remove(table.CurrentCell(TestDeviceConfigs.Ios)).Should().Be("adb exited [code 1]");
	}
}
