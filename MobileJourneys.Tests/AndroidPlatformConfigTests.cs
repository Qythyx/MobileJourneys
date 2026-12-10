using System.Buffers.Binary;
using System.Diagnostics;
using System.Xml.XPath;
using AwesomeAssertions;
using NUnit.Framework;
using SixLabors.ImageSharp.PixelFormats;

namespace MobileJourneys.Tests;

[TestFixture]
public sealed class AndroidPlatformConfigTests
{
	private static readonly AndroidPlatformConfig.StartedInstance FirstInstance = new(101, "/logs/first.log", false);

	private static readonly AndroidPlatformConfig.StartedInstance SecondInstance = new(102, "/logs/second.log", false);

	private static readonly AndroidPlatformConfig.StartedInstance ThirdInstance = new(104, "/logs/third.log", false);

	private static readonly AndroidPlatformConfig.StartedInstance Replacement = new(103, "/logs/replacement.log", true);

	[TestCase(SystemFontSize.ExtraSmall, 0.85)]
	[TestCase(SystemFontSize.Small, 0.85)]
	[TestCase(SystemFontSize.Medium, 1.0)]
	[TestCase(SystemFontSize.Large, 1.0)]
	[TestCase(SystemFontSize.ExtraLarge, 1.15)]
	[TestCase(SystemFontSize.ExtraExtraLarge, 1.30)]
	[TestCase(SystemFontSize.ExtraExtraExtraLarge, 1.50)]
	[TestCase(SystemFontSize.AccessibilityMedium, 1.50)]
	[TestCase(SystemFontSize.AccessibilityLarge, 1.8)]
	[TestCase(SystemFontSize.AccessibilityExtraLarge, 2.0)]
	[TestCase(SystemFontSize.AccessibilityExtraExtraLarge, 2.0)]
	[TestCase(SystemFontSize.AccessibilityExtraExtraExtraLarge, 2.0)]
	public void ToAndroidFontScaleMapsEveryEnumValue(SystemFontSize size, double expected) =>
		AndroidPlatformConfig.ToAndroidFontScale(size).Should().Be(expected);

	[Test]
	public void ToAndroidFontScaleThrowsForUndefinedEnumValue() =>
		_ = FluentActions
			.Invoking(() => AndroidPlatformConfig.ToAndroidFontScale((SystemFontSize)999))
			.Should()
			.Throw<ArgumentOutOfRangeException>();

	[Test]
	public void VerifyPlatformVersionRejectsAVersionWithoutPerAppLocales() =>
		_ = FluentActions
			.Invoking((TestFixtures.Android with { PlatformVersion = "12" }).VerifyPlatformVersion)
			.Should()
			.Throw<InvalidOperationException>()
			.WithMessage("*'12'*13 or later*");

	[Test]
	public void VerifyPlatformVersionAcceptsTheFirstVersionWithPerAppLocales() =>
		_ = FluentActions
			.Invoking((TestFixtures.Android with { PlatformVersion = "13" }).VerifyPlatformVersion)
			.Should()
			.NotThrow();

	[Test]
	public void VerifyPlatformVersionRejectsAVersionThatIsNotANumber() =>
		_ = FluentActions
			.Invoking((TestFixtures.Android with { PlatformVersion = "Baklava" }).VerifyPlatformVersion)
			.Should()
			.Throw<InvalidOperationException>()
			.WithMessage("*'Baklava'*");

	[Test]
	public void VerifyDependenciesFailsWithHelpfulMessageWhenAdbMissingFromAndroidHome()
	{
		// Point ANDROID_HOME at a temp dir without platform-tools/adb so the missing-binary
		// branch is exercised regardless of whether the host actually has the SDK installed.
		var saved = Environment.GetEnvironmentVariable("ANDROID_HOME");
		var tempHome = Directory.CreateTempSubdirectory("android_home_").FullName;
		Environment.SetEnvironmentVariable("ANDROID_HOME", tempHome);
		try
		{
			Action act = TestFixtures.Android.VerifyDependencies;

			var ex = act.Should().Throw<InvalidOperationException>().Which;
			_ = ex.Message.Should().Contain("adb not found at");
			_ = ex.Message.Should().Contain(tempHome);
		}
		finally
		{
			Environment.SetEnvironmentVariable("ANDROID_HOME", saved);
			Directory.Delete(tempHome, recursive: true);
		}
	}

	[Test]
	public void ParseAttachedDevicesReadsSerialsAndSkipsTheHeader() =>
		_ = AndroidPlatformConfig
			.ParseAttachedDevices("List of devices attached\nemulator-5554\tdevice\nemulator-5556\tdevice\n")
			.Should()
			.Equal("emulator-5554", "emulator-5556");

	[Test]
	public void ParseAttachedDevicesIncludesAnOfflineDeviceBecauseItMayStillBeBooting() =>
		_ = AndroidPlatformConfig
			.ParseAttachedDevices("List of devices attached\nemulator-5554\toffline\n")
			.Should()
			.Equal("emulator-5554");

	[TestCase("List of devices attached\n")]
	[TestCase("List of devices attached\n0123456789ABCDEF\tunauthorized\n")]
	[TestCase("List of devices attached\n0123456789ABCDEF\tno permissions; see [https://developer.android.com]\n")]
	public void ParseAttachedDevicesIgnoresDevicesThatWillNotBecomeUsable(string output) =>
		_ = AndroidPlatformConfig.ParseAttachedDevices(output).Should().BeEmpty();

	[Test]
	public void ParseEnabledLauncherEntriesReadsEachEntry() =>
		_ = AndroidPlatformConfig
			.ParseEnabledLauncherEntries(
				"1 activities found:\n  Activity #0:\n    priority=0 preferredOrder=0 match=0x108000 specificIndex=-1 isDefault=false\n    com.example/.LauncherDog\n",
				"com.example"
			)
			.Should()
			.Equal("com.example.LauncherDog");

	[Test]
	public void ParseEnabledLauncherEntriesKeepsAClassNameOutsideThePackage() =>
		_ = AndroidPlatformConfig
			.ParseEnabledLauncherEntries("    com.example/org.other.Main\n", "com.example")
			.Should()
			.Equal("org.other.Main");

	[Test]
	public void ParseEnabledLauncherEntriesFindsNoneWhenNothingAnswers() =>
		_ = AndroidPlatformConfig
			.ParseEnabledLauncherEntries("No activities found\n", "com.example")
			.Should()
			.BeEmpty();

	[Test]
	public void HasStoppedSinceCannotTellWhenTheListenerWasNotIdentified() =>
		_ = AndroidPlatformConfig.HasStoppedSince(null, [5151]).Should().BeFalse();

	[Test]
	public void HasStoppedSinceCannotTellWhenLsofCouldNot() =>
		_ = AndroidPlatformConfig.HasStoppedSince(4242, null).Should().BeFalse();

	[Test]
	public void HasStoppedSinceFindsTheListenerStoppedWhenNothingListens() =>
		_ = AndroidPlatformConfig.HasStoppedSince(4242, []).Should().BeTrue();

	[Test]
	public void HasStoppedSinceFindsTheSameListenerRunning() =>
		_ = AndroidPlatformConfig.HasStoppedSince(4242, [4242]).Should().BeFalse();

	[Test]
	public void HasStoppedSinceFindsTheListenerStoppedWhenAnotherProcessListens() =>
		_ = AndroidPlatformConfig.HasStoppedSince(4242, [5151]).Should().BeTrue();

	private const string PixelCutout =
		"DisplayCutout{insets=Rect(0, 132 - 0, 0) waterfall=Insets{left=0, top=0, right=0, bottom=0";

	private static string StatusBarSource(int bottom) =>
		$"        InsetsSource id=725f0000 type=statusBars frame=[0,0][1080,{bottom}] visible=true flags= sideHint=TOP boundingRects=null";

	[Test]
	public void FindStatusBarFaultReportsAStatusBarShorterThanTheCutout() =>
		_ = AndroidPlatformConfig
			.FindStatusBarFault(StatusBarSource(74), PixelCutout)
			.Should()
			.Be("its status bar is 74 px tall, shorter than its 132 px camera cutout");

	[Test]
	public void FindStatusBarFaultAcceptsAStatusBarAsTallAsTheCutout() =>
		_ = AndroidPlatformConfig.FindStatusBarFault(StatusBarSource(132), PixelCutout).Should().BeNull();

	[Test]
	public void FindStatusBarFaultAcceptsAScreenWithoutACutout() =>
		_ = AndroidPlatformConfig.FindStatusBarFault(StatusBarSource(48), string.Empty).Should().BeNull();

	[Test]
	public void FindStatusBarFaultAcceptsAStatusBarItCannotReadOnAScreenWithoutACutout() =>
		_ = AndroidPlatformConfig.FindStatusBarFault(string.Empty, string.Empty).Should().BeNull();

	[Test]
	public void FindStatusBarFaultReportsAStatusBarItCannotRead() =>
		_ = AndroidPlatformConfig.FindStatusBarFault(string.Empty, PixelCutout).Should().NotBeNull();

	[Test]
	public void GetAlertButtonLocatorSimpleLabelProducesValidXPath() =>
		_ = Compile(TestFixtures.Android.GetAlertButtonLocator("OK"));

	[Test]
	public void GetAlertButtonLocatorApostropheLabelProducesValidXPath() =>
		// "Don't" hits the double-quoted-literal branch.
		_ = Compile(TestFixtures.Android.GetAlertButtonLocator("Don't"));

	[Test]
	public void GetAlertButtonLocatorBothQuoteLabelProducesValidXPath() =>
		// Pathological label with both ' and " forces the concat() branch.
		_ = Compile(TestFixtures.Android.GetAlertButtonLocator("a'b\"c"));

	[TestCase(3, TestName = "Before Android added a colour-space word")]
	[TestCase(4, TestName = "With the colour-space word")]
	public void DecodeRawScreencapReadsThePixelsWhateverTheHeaderLength(int headerWords)
	{
		using var screen = AndroidPlatformConfig.DecodeRawScreencap(
			RawScreencap(headerWords, 1, [10, 20, 30, 255, 40, 50, 60, 255])
		);

		_ = screen.Width.Should().Be(2);
		_ = screen[0, 0].Should().Be(new Rgb24(10, 20, 30));
		_ = screen[1, 0].Should().Be(new Rgb24(40, 50, 60));
	}

	[Test]
	public void DecodeRawScreencapRefusesAFormatThatIsNotRgba() =>
		// 4 is PIXEL_FORMAT_RGB_565, two bytes a pixel, which read as RGBA would be garbage.
		_ = FluentActions
			.Invoking(() => AndroidPlatformConfig.DecodeRawScreencap(RawScreencap(4, 4, [0, 0, 0, 0])))
			.Should()
			.Throw<InvalidOperationException>()
			.WithMessage("*pixel format 4*");

	[Test]
	public void DecodeRawScreencapRefusesACaptureCutShort() =>
		_ = FluentActions
			.Invoking(() => AndroidPlatformConfig.DecodeRawScreencap(RawScreencap(4, 1, [10, 20, 30, 255, 40])))
			.Should()
			.Throw<InvalidOperationException>()
			.WithMessage("*not a 2x1 screen*");

	[Test]
	public void UptimeOfAProcessIsHowLongAgoItStarted()
	{
		using var started = Process.Start("sleep", "30");
		try
		{
			_ = AndroidPlatformConfig.UptimeOf(started.Id).Should().BeCloseTo(TimeSpan.Zero, TimeSpan.FromSeconds(10));
		}
		finally
		{
			started.Kill();
		}
	}

	[Test]
	public void UptimeOfAProcessThatIsGoneCannotBeTold()
	{
		using var started = Process.Start("true");
		started.WaitForExit();

		_ = AndroidPlatformConfig.UptimeOf(started.Id).Should().BeNull();
	}

	[Test]
	public void KillEndsAProcess()
	{
		using var started = Process.Start("sleep", "30");

		AndroidPlatformConfig.Kill(started.Id);

		_ = started.WaitForExit(TimeSpan.FromSeconds(5)).Should().BeTrue();
	}

	[Test]
	public void KillOfAProcessThatIsGoneDoesNothing()
	{
		using var started = Process.Start("true");
		started.WaitForExit();

		_ = FluentActions.Invoking(() => AndroidPlatformConfig.Kill(started.Id)).Should().NotThrow();
	}

	[Test]
	public void ReplaceExitedInstancesLeavesARunningReplacementAlone()
	{
		using var log = new TestRunLog();
		List<AndroidPlatformConfig.StartedInstance> started = [Replacement];

		TestFixtures.Android.ReplaceExitedInstances(started, _ => false, () => SecondInstance, _ => { }, log.Log);

		_ = started.Should().Equal(Replacement);
	}

	[Test]
	public void ReplaceExitedInstancesStartsAnotherInPlaceOfOneThatExited()
	{
		using var log = new TestRunLog();
		List<AndroidPlatformConfig.StartedInstance> started = [FirstInstance];

		TestFixtures.Android.ReplaceExitedInstances(
			started,
			pid => pid == FirstInstance.Pid,
			() => SecondInstance,
			_ => { },
			log.Log
		);

		_ = started.Should().Equal(SecondInstance with { IsReplacement = true });
	}

	[Test]
	public void ReplaceExitedInstancesReportsEachReplacement()
	{
		using var log = new TestRunLog();
		List<AndroidPlatformConfig.StartedInstance> started = [SecondInstance, FirstInstance];
		var reported = new List<string>();

		TestFixtures.Android.ReplaceExitedInstances(started, _ => true, () => ThirdInstance, reported.Add, log.Log);

		_ = reported.Should().HaveCount(2);
	}

	[Test]
	public void ReplaceExitedInstancesLogsTheOutputOfTheInstanceThatExited()
	{
		using var log = new TestRunLog();
		List<AndroidPlatformConfig.StartedInstance> started = [FirstInstance];

		TestFixtures.Android.ReplaceExitedInstances(
			started,
			pid => pid == FirstInstance.Pid,
			() => SecondInstance,
			_ => { },
			log.Log
		);

		_ = log.Text.Should().Contain(FirstInstance.OutputPath);
	}

	[Test]
	public void ReplaceExitedInstancesStartsAnotherOnlyInPlaceOfTheOneThatExited()
	{
		using var log = new TestRunLog();
		List<AndroidPlatformConfig.StartedInstance> started = [FirstInstance, SecondInstance];

		TestFixtures.Android.ReplaceExitedInstances(
			started,
			pid => pid == FirstInstance.Pid,
			() => ThirdInstance,
			_ => { },
			log.Log
		);

		_ = started[1].Should().Be(SecondInstance);
	}

	[Test]
	public void ReplaceExitedInstancesFailsWhenAReplacementExitsToo()
	{
		using var log = new TestRunLog();
		List<AndroidPlatformConfig.StartedInstance> started = [Replacement];

		_ = FluentActions
			.Invoking(() =>
				TestFixtures.Android.ReplaceExitedInstances(started, _ => true, () => SecondInstance, _ => { }, log.Log)
			)
			.Should()
			.Throw<InvalidOperationException>()
			.WithMessage("*exited while booting, and so did the one started in its place*");
	}

	/// <summary>Builds what <c>screencap</c> writes for a 2x1 screen.</summary>
	/// <param name="headerWords">How many 32-bit words lead the pixels.</param>
	/// <param name="format">The pixel format the header declares.</param>
	/// <param name="pixels">The pixel bytes that follow.</param>
	/// <returns>The raw capture.</returns>
	private static byte[] RawScreencap(int headerWords, int format, byte[] pixels)
	{
		var raw = new byte[(headerWords * 4) + pixels.Length];
		BinaryPrimitives.WriteInt32LittleEndian(raw, 2);
		BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(4), 1);
		BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(8), format);
		pixels.CopyTo(raw, headerWords * 4);
		return raw;
	}

	private static XPathExpression Compile(OpenQA.Selenium.By by)
	{
		// By.XPath(...).ToString() returns "By.XPath: <expr>". Strip the prefix so the
		// raw expression can be validated by the XPath parser.
		const string Prefix = "By.XPath: ";
		var raw = by.ToString() ?? string.Empty;
		var expr = raw.StartsWith(Prefix, StringComparison.Ordinal) ? raw[Prefix.Length..] : raw;
		return XPathExpression.Compile(expr);
	}
}
