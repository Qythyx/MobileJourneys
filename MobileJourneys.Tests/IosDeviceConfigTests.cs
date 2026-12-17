using System.Drawing;
using AwesomeAssertions;
using NUnit.Framework;

namespace MobileJourneys.Tests;

[TestFixture]
public sealed class IosDeviceConfigTests
{
	[TestCase(SystemFontSize.ExtraSmall, "extra-small")]
	[TestCase(SystemFontSize.Small, "small")]
	[TestCase(SystemFontSize.Medium, "medium")]
	[TestCase(SystemFontSize.Large, "large")]
	[TestCase(SystemFontSize.ExtraLarge, "extra-large")]
	[TestCase(SystemFontSize.ExtraExtraLarge, "extra-extra-large")]
	[TestCase(SystemFontSize.ExtraExtraExtraLarge, "extra-extra-extra-large")]
	[TestCase(SystemFontSize.AccessibilityMedium, "accessibility-medium")]
	[TestCase(SystemFontSize.AccessibilityLarge, "accessibility-large")]
	[TestCase(SystemFontSize.AccessibilityExtraLarge, "accessibility-extra-large")]
	[TestCase(SystemFontSize.AccessibilityExtraExtraLarge, "accessibility-extra-extra-large")]
	[TestCase(SystemFontSize.AccessibilityExtraExtraExtraLarge, "accessibility-extra-extra-extra-large")]
	public void ToIosContentSizeMapsEveryEnumValue(SystemFontSize size, string expected) =>
		IosDeviceConfig.ToIosContentSize(size).Should().Be(expected);

	[Test]
	public void ToIosContentSizeThrowsForUndefinedEnumValue() =>
		_ = FluentActions
			.Invoking(() => IosDeviceConfig.ToIosContentSize((SystemFontSize)999))
			.Should()
			.Throw<ArgumentOutOfRangeException>();

	[Test]
	public void ReadCrashLogAtReturnsNullWhenLogFileMissing()
	{
		using var temp = new TempContainer();

		_ = IosDeviceConfig.ReadCrashLogAt(temp.Path).Should().BeNull();
	}

	[Test]
	public void ReadCrashLogAtReturnsNullWhenLogFileEmpty()
	{
		using var temp = new TempContainer();
		var logPath = temp.WriteCrashLog(string.Empty);

		_ = IosDeviceConfig.ReadCrashLogAt(temp.Path).Should().BeNull();
		_ = File.Exists(logPath).Should().BeFalse("the log file is consumed even when empty");
	}

	[Test]
	public void ReadCrashLogAtReturnsNullWhenLogFileWhitespace()
	{
		using var temp = new TempContainer();
		var logPath = temp.WriteCrashLog("   \n\t  \n");

		_ = IosDeviceConfig.ReadCrashLogAt(temp.Path).Should().BeNull();
		_ = File.Exists(logPath).Should().BeFalse();
	}

	[Test]
	public void ReadCrashLogAtReturnsTrimmedContentAndDeletesFile()
	{
		using var temp = new TempContainer();
		var logPath = temp.WriteCrashLog("\n  fatal: NRE at Foo.Bar  \n");

		var result = IosDeviceConfig.ReadCrashLogAt(temp.Path);

		_ = result.Should().Be("fatal: NRE at Foo.Bar");
		_ = File.Exists(logPath).Should().BeFalse("the log is removed after being read");
	}

	private const string SimctlList = """
		{
		  "devices" : {
		    "com.apple.CoreSimulator.SimRuntime.iOS-26-0" : [
		      { "udid" : "AAAA", "name" : "iPhone 17 Pro", "state" : "Shutdown", "isAvailable" : true,
		        "deviceTypeIdentifier" : "com.apple.CoreSimulator.SimDeviceType.iPhone-17-Pro" }
		    ],
		    "com.apple.CoreSimulator.SimRuntime.iOS-26-2" : [
		      { "udid" : "BBBB", "name" : "iPhone 17 Pro", "state" : "Booted", "isAvailable" : true,
		        "deviceTypeIdentifier" : "com.apple.CoreSimulator.SimDeviceType.iPhone-17-Pro" },
		      { "udid" : "CCCC", "name" : "iPhone 17 Pro · worker 2", "state" : "Shutdown", "isAvailable" : true,
		        "deviceTypeIdentifier" : "com.apple.CoreSimulator.SimDeviceType.iPhone-17-Pro" },
		      { "udid" : "DDDD", "name" : "Broken", "state" : "Shutdown", "isAvailable" : false,
		        "deviceTypeIdentifier" : "com.apple.CoreSimulator.SimDeviceType.iPhone-17-Pro" }
		    ]
		  }
		}
		""";

	[Test]
	public void ParseSimulatorRuntimePicksTheRuntimeMatchingThePlatformVersion()
	{
		var runtime = IosDeviceConfig.ParseSimulatorRuntime(SimctlList, "26.2", "iPhone 17 Pro");

		_ = runtime.Should().NotBeNull();
		_ = runtime.Id.Should().Be("com.apple.CoreSimulator.SimRuntime.iOS-26-2");
		_ = runtime
			.ByName["iPhone 17 Pro"]
			.Should()
			.Be(new IosDeviceConfig.Simulator("BBBB", "com.apple.CoreSimulator.SimDeviceType.iPhone-17-Pro"));
		_ = runtime.ByName["iPhone 17 Pro · worker 2"].Udid.Should().Be("CCCC");
	}

	[Test]
	public void ParseSimulatorRuntimeSkipsUnavailableDevices() =>
		_ = IosDeviceConfig
			.ParseSimulatorRuntime(SimctlList, "26.2", "iPhone 17 Pro")!
			.ByName.Should()
			.NotContainKey("Broken");

	[Test]
	public void ParseSimulatorRuntimeReturnsNullForAnAbsentRuntime() =>
		_ = IosDeviceConfig.ParseSimulatorRuntime(SimctlList, "18.0", "iPhone 17 Pro").Should().BeNull();

	private const string DuoRuntimesList = """
		{
		  "devices" : {
		    "com.apple.CoreSimulator.SimRuntime.iOS-27-2" : [
		      { "udid" : "AAAA", "name" : "iPhone 18 Pro", "state" : "Shutdown", "isAvailable" : true,
		        "deviceTypeIdentifier" : "com.apple.CoreSimulator.SimDeviceType.iPhone-18-Pro" }
		    ],
		    "com.apple.CoreSimulator.SimRuntime.iOS-27-2-1" : [
		      { "udid" : "CCCC", "name" : "iPhone Duo", "state" : "Shutdown", "isAvailable" : true,
		        "deviceTypeIdentifier" : "com.apple.CoreSimulator.SimDeviceType.iPhone-Duo" }
		    ],
		    "com.apple.CoreSimulator.SimRuntime.iOS-27-2-iPhone19-4" : [
		      { "udid" : "BBBB", "name" : "iPhone Duo", "state" : "Shutdown", "isAvailable" : true,
		        "deviceTypeIdentifier" : "com.apple.CoreSimulator.SimDeviceType.iPhone-Duo" }
		    ]
		  }
		}
		""";

	[Test]
	public void ParseSimulatorRuntimePrefersTheRuntimeHoldingTheNamedSimulator() =>
		_ = IosDeviceConfig
			.ParseSimulatorRuntime(DuoRuntimesList, "27.2", "iPhone Duo")!
			.Id.Should()
			.Be("com.apple.CoreSimulator.SimRuntime.iOS-27-2-iPhone19-4");

	[Test]
	public void ParseSimulatorRuntimeFallsBackToTheFirstRuntimeOfTheVersionWhenNoneHoldsTheName() =>
		_ = IosDeviceConfig
			.ParseSimulatorRuntime(DuoRuntimesList, "27.2", "iPhone 18 Pro · worker 2")!
			.Id.Should()
			.Be("com.apple.CoreSimulator.SimRuntime.iOS-27-2");

	[Test]
	public void WorkerSimulatorNameDerivesFromTheBaseDevice() =>
		_ = IosDeviceConfig.WorkerSimulatorName("iPhone 17 Pro", 2).Should().Be("iPhone 17 Pro · worker 2");

	[Test]
	public void BootedSimulatorsOfListsTheConfigsSimulatorAndItsWorkerCopies() =>
		_ = IosDeviceConfig
			.BootedSimulatorsOf(
				"""
				{
				  "devices" : {
				    "com.apple.CoreSimulator.SimRuntime.iOS-26-2" : [
				      { "udid" : "AAAA", "name" : "iPhone 17 Pro", "state" : "Booted", "isAvailable" : true },
				      { "udid" : "BBBB", "name" : "iPhone 17 Pro · worker 2", "state" : "Booted", "isAvailable" : true },
				      { "udid" : "CCCC", "name" : "iPhone 17 Pro · worker 3", "state" : "Shutdown", "isAvailable" : true },
				      { "udid" : "DDDD", "name" : "iPhone 17", "state" : "Booted", "isAvailable" : true }
				    ]
				  }
				}
				""",
				"iPhone 17 Pro"
			)
			.Should()
			.Equal("AAAA", "BBBB");

	// The banner's rows and scale are an iPhone 18 Pro's, whose captures show the icon at x 66-180 and the text from x 218.
	[TestCase(3.0, 57, 132)]
	// A fractional scale rounds both edges outward: 19pt and 63pt land on 47.5 and 157.5.
	[TestCase(2.5, 47, 111)]
	public void GetNotificationBannerMasksCoversTheAppIconColumnOverTheBannersRows(
		double screenScale,
		int left,
		int width
	) =>
		_ = (
			TestDeviceConfigs.Ios with
			{
				NotificationBannerTop = 176,
				NotificationBannerBottom = 412,
				MasksNotificationBannerAppIcon = true,
			}
		)
			.GetNotificationBannerMasks(screenScale)
			.Should()
			.Equal(new Rectangle(left, 176, width, 236));

	[Test]
	public void GetNotificationBannerMasksLeavesTheAppIconInUnlessAsked() =>
		_ = TestDeviceConfigs.Ios.GetNotificationBannerMasks(3).Should().BeEmpty();

	private sealed class TempContainer : IDisposable
	{
		public string Path { get; } = Directory.CreateTempSubdirectory("ios_container_").FullName;

		public string WriteCrashLog(string content)
		{
			var tmp = System.IO.Path.Combine(Path, "tmp");
			_ = Directory.CreateDirectory(tmp);
			var logPath = System.IO.Path.Combine(tmp, "crash.log");
			File.WriteAllText(logPath, content);
			return logPath;
		}

		public void Dispose()
		{
			if (Directory.Exists(Path))
			{
				Directory.Delete(Path, recursive: true);
			}
		}
	}
}
