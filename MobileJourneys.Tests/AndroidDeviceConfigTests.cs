using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Xml.XPath;
using AwesomeAssertions;
using NUnit.Framework;
using SixLabors.ImageSharp.PixelFormats;
using Rectangle = SixLabors.ImageSharp.Rectangle;

namespace MobileJourneys.Tests;

[TestFixture]
public sealed class AndroidDeviceConfigTests
{
	private static readonly AndroidDeviceConfig.StartedInstance FirstInstance = new(101, "/logs/first.log", false);

	private static readonly AndroidDeviceConfig.StartedInstance SecondInstance = new(102, "/logs/second.log", false);

	private static readonly AndroidDeviceConfig.StartedInstance Replacement = new(103, "/logs/replacement.log", true);

	/// <summary>The two displays of a Pixel 9 Pro Fold emulator, as <c>dumpsys display</c> lists them.</summary>
	private const string FoldDisplays = """
		  DisplayDeviceInfo{"Built-in Screen": uniqueId="local:4619827551948147201", 1080 x 2424, modeId 2, renderFrameRate 53.333332, hasArrSupport false
		  DisplayDeviceInfo{"Built-in Screen": uniqueId="local:4619827259835644672", 2076 x 2152, modeId 1, renderFrameRate 60.000004, hasArrSupport false
		""";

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
		AndroidDeviceConfig.ToAndroidFontScale(size).Should().Be(expected);

	[Test]
	public void ToAndroidFontScaleThrowsForUndefinedEnumValue() =>
		_ = FluentActions
			.Invoking(() => AndroidDeviceConfig.ToAndroidFontScale((SystemFontSize)999))
			.Should()
			.Throw<ArgumentOutOfRangeException>();

	[Test]
	public void VerifyPlatformVersionRejectsAVersionWithoutPerAppLocales() =>
		_ = FluentActions
			.Invoking((TestDeviceConfigs.Android with { PlatformVersion = "12" }).VerifyPlatformVersion)
			.Should()
			.Throw<InvalidOperationException>()
			.WithMessage("*'12'*13 or later*");

	[Test]
	public void VerifyPlatformVersionAcceptsTheFirstVersionWithPerAppLocales() =>
		_ = FluentActions
			.Invoking((TestDeviceConfigs.Android with { PlatformVersion = "13" }).VerifyPlatformVersion)
			.Should()
			.NotThrow();

	[Test]
	public void VerifyPlatformVersionRejectsAVersionThatIsNotANumber() =>
		_ = FluentActions
			.Invoking((TestDeviceConfigs.Android with { PlatformVersion = "Baklava" }).VerifyPlatformVersion)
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
			Action act = TestDeviceConfigs.Android.VerifyDependencies;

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
		_ = AndroidDeviceConfig
			.ParseAttachedDevices("List of devices attached\nemulator-5554\tdevice\nemulator-5556\tdevice\n")
			.Should()
			.Equal("emulator-5554", "emulator-5556");

	[Test]
	public void ParseAttachedDevicesIncludesAnOfflineDeviceBecauseItMayStillBeBooting() =>
		_ = AndroidDeviceConfig
			.ParseAttachedDevices("List of devices attached\nemulator-5554\toffline\n")
			.Should()
			.Equal("emulator-5554");

	[TestCase("List of devices attached\n")]
	[TestCase("List of devices attached\n0123456789ABCDEF\tunauthorized\n")]
	[TestCase("List of devices attached\n0123456789ABCDEF\tno permissions; see [https://developer.android.com]\n")]
	public void ParseAttachedDevicesIgnoresDevicesThatWillNotBecomeUsable(string output) =>
		_ = AndroidDeviceConfig.ParseAttachedDevices(output).Should().BeEmpty();

	[Test]
	public void ParseEnabledLauncherEntriesReadsEachEntry() =>
		_ = AndroidDeviceConfig
			.ParseEnabledLauncherEntries(
				"1 activities found:\n  Activity #0:\n    priority=0 preferredOrder=0 match=0x108000 specificIndex=-1 isDefault=false\n    com.example/.LauncherDog\n",
				"com.example"
			)
			.Should()
			.Equal("com.example.LauncherDog");

	[Test]
	public void ParseEnabledLauncherEntriesKeepsAClassNameOutsideThePackage() =>
		_ = AndroidDeviceConfig
			.ParseEnabledLauncherEntries("    com.example/org.other.Main\n", "com.example")
			.Should()
			.Equal("org.other.Main");

	[Test]
	public void ParseEnabledLauncherEntriesFindsNoneWhenNothingAnswers() =>
		_ = AndroidDeviceConfig.ParseEnabledLauncherEntries("No activities found\n", "com.example").Should().BeEmpty();

	[Test]
	public void HasStoppedSinceCannotTellWhenTheListenerWasNotIdentified() =>
		_ = AndroidDeviceConfig.HasStoppedSince(null, [5151]).Should().BeFalse();

	[Test]
	public void HasStoppedSinceCannotTellWhenLsofCouldNot() =>
		_ = AndroidDeviceConfig.HasStoppedSince(4242, null).Should().BeFalse();

	[Test]
	public void HasStoppedSinceFindsTheListenerStoppedWhenNothingListens() =>
		_ = AndroidDeviceConfig.HasStoppedSince(4242, []).Should().BeTrue();

	[Test]
	public void HasStoppedSinceFindsTheSameListenerRunning() =>
		_ = AndroidDeviceConfig.HasStoppedSince(4242, [4242]).Should().BeFalse();

	[Test]
	public void HasStoppedSinceFindsTheListenerStoppedWhenAnotherProcessListens() =>
		_ = AndroidDeviceConfig.HasStoppedSince(4242, [5151]).Should().BeTrue();

	private const string PixelCutout =
		"DisplayCutout{insets=Rect(0, 132 - 0, 0) waterfall=Insets{left=0, top=0, right=0, bottom=0";

	private static string StatusBarSource(int bottom) =>
		$"        InsetsSource id=725f0000 type=statusBars frame=[0,0][1080,{bottom}] visible=true flags= sideHint=TOP boundingRects=null";

	[Test]
	public void FindStatusBarFaultReportsAStatusBarShorterThanTheCutout() =>
		_ = AndroidDeviceConfig
			.FindStatusBarFault(StatusBarSource(74), PixelCutout)
			.Should()
			.Be("its status bar is 74 px tall, shorter than its 132 px camera cutout");

	[Test]
	public void FindStatusBarFaultAcceptsAStatusBarAsTallAsTheCutout() =>
		_ = AndroidDeviceConfig.FindStatusBarFault(StatusBarSource(132), PixelCutout).Should().BeNull();

	[Test]
	public void FindStatusBarFaultAcceptsAScreenWithoutACutout() =>
		_ = AndroidDeviceConfig.FindStatusBarFault(StatusBarSource(48), string.Empty).Should().BeNull();

	[Test]
	public void FindStatusBarFaultAcceptsAStatusBarItCannotReadOnAScreenWithoutACutout() =>
		_ = AndroidDeviceConfig.FindStatusBarFault(string.Empty, string.Empty).Should().BeNull();

	[Test]
	public void FindStatusBarFaultReportsAStatusBarItCannotRead() =>
		_ = AndroidDeviceConfig.FindStatusBarFault(string.Empty, PixelCutout).Should().NotBeNull();

	[Test]
	public void GetAlertButtonLocatorSimpleLabelProducesValidXPath() =>
		_ = Compile(TestDeviceConfigs.Android.GetAlertButtonLocator("OK"));

	[Test]
	public void GetAlertButtonLocatorApostropheLabelProducesValidXPath() =>
		// "Don't" hits the double-quoted-literal branch.
		_ = Compile(TestDeviceConfigs.Android.GetAlertButtonLocator("Don't"));

	[Test]
	public void GetAlertButtonLocatorBothQuoteLabelProducesValidXPath() =>
		// Pathological label with both ' and " forces the concat() branch.
		_ = Compile(TestDeviceConfigs.Android.GetAlertButtonLocator("a'b\"c"));

	[TestCase(3, TestName = "Before Android added a colour-space word")]
	[TestCase(4, TestName = "With the colour-space word")]
	public void DecodeRawScreencapReadsThePixelsWhateverTheHeaderLength(int headerWords)
	{
		using var screen = AndroidDeviceConfig.DecodeRawScreencap(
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
			.Invoking(() => AndroidDeviceConfig.DecodeRawScreencap(RawScreencap(4, 4, [0, 0, 0, 0])))
			.Should()
			.Throw<InvalidOperationException>()
			.WithMessage("*pixel format 4*");

	[Test]
	public void DecodeRawScreencapRefusesACaptureCutShort() =>
		_ = FluentActions
			.Invoking(() => AndroidDeviceConfig.DecodeRawScreencap(RawScreencap(4, 1, [10, 20, 30, 255, 40])))
			.Should()
			.Throw<InvalidOperationException>()
			.WithMessage("*not a 2x1 screen*");

	[Test]
	public void AppBoundsAreTheFirstChildOfTheHierarchy() =>
		_ = AndroidDeviceConfig
			.AppBounds(
				"""
				<hierarchy rotation="0">
				  <android.widget.FrameLayout bounds="[0,0][1026,2152]">
				    <android.widget.LinearLayout bounds="[0,0][1026,2000]" />
				  </android.widget.FrameLayout>
				  <android.widget.FrameLayout bounds="[1050,0][2076,2152]" />
				</hierarchy>
				"""
			)
			.Should()
			.Be(new Rectangle(0, 0, 1026, 2152));

	[Test]
	public void AppBoundsOfAPageSourceWithoutChildrenThrow() =>
		_ = FluentActions
			.Invoking(() => AndroidDeviceConfig.AppBounds("<hierarchy rotation=\"0\" />"))
			.Should()
			.Throw<InvalidOperationException>();

	[Test]
	public void ParseDisplayIdsTakesTheLargerDisplayForTheInnerScreen() =>
		_ = AndroidDeviceConfig
			.ParseDisplayIds(FoldDisplays)
			.Should()
			.Be(("4619827259835644672", "4619827551948147201"));

	[Test]
	public void ParseDisplayIdsRefusesAPhoneWithOneDisplay() =>
		_ = FluentActions
			.Invoking(() => AndroidDeviceConfig.ParseDisplayIds(FoldDisplays.Split('\n')[0]))
			.Should()
			.Throw<InvalidOperationException>()
			.WithMessage("*display count of 1*");

	[Test]
	public void KillEndsAProcess()
	{
		using var started = Process.Start("sleep", "30");

		AndroidDeviceConfig.Kill(started.Id);

		_ = started.WaitForExit(TimeSpan.FromSeconds(5)).Should().BeTrue();
	}

	[Test]
	public void KillOfAProcessThatIsGoneDoesNothing()
	{
		using var started = Process.Start("true");
		started.WaitForExit();

		_ = FluentActions.Invoking(() => AndroidDeviceConfig.Kill(started.Id)).Should().NotThrow();
	}

	[Test]
	public void ReplaceIfExitedReturnsAnInstanceThatIsStillRunning()
	{
		using var log = new TestRunLog();

		var current = TestDeviceConfigs.Android.ReplaceIfExited(
			Replacement,
			_ => false,
			() => SecondInstance,
			_ => { },
			log.Log
		);

		_ = current.Should().Be(Replacement);
	}

	[Test]
	public void ReplaceIfExitedStartsAnotherInPlaceOfOneThatExited()
	{
		using var log = new TestRunLog();

		var current = TestDeviceConfigs.Android.ReplaceIfExited(
			FirstInstance,
			pid => pid == FirstInstance.Pid,
			() => SecondInstance,
			_ => { },
			log.Log
		);

		_ = current.Should().Be(SecondInstance with { IsReplacement = true });
	}

	[Test]
	public void ReplaceIfExitedReportsWhyItStartsAnother()
	{
		using var log = new TestRunLog();
		var reported = new List<string>();

		_ = TestDeviceConfigs.Android.ReplaceIfExited(
			FirstInstance,
			_ => true,
			() => SecondInstance,
			reported.Add,
			log.Log
		);

		_ = reported.Should().ContainSingle().Which.Should().Contain("exited while booting");
	}

	[Test]
	public void ReplaceIfExitedLogsTheOutputOfTheInstanceThatExited()
	{
		using var log = new TestRunLog();

		_ = TestDeviceConfigs.Android.ReplaceIfExited(
			FirstInstance,
			pid => pid == FirstInstance.Pid,
			() => SecondInstance,
			_ => { },
			log.Log
		);

		_ = log.Text.Should().Contain(FirstInstance.OutputPath);
	}

	[Test]
	public void ReplaceIfExitedFailsWhenAReplacementExitsToo()
	{
		using var log = new TestRunLog();

		_ = FluentActions
			.Invoking(() =>
				TestDeviceConfigs.Android.ReplaceIfExited(
					Replacement,
					_ => true,
					() => SecondInstance,
					_ => { },
					log.Log
				)
			)
			.Should()
			.Throw<InvalidOperationException>()
			.WithMessage("*exited while booting, and so did the one started in its place*");
	}

	[Test]
	public void ReservedPortsAreNotReservedAgainUntilReleased()
	{
		List<string> reserved = [];
		try
		{
			var first = AndroidDeviceConfig.ReserveConsolePort();
			reserved.Add(first);
			var second = AndroidDeviceConfig.ReserveConsolePort();
			reserved.Add(second);
			AndroidDeviceConfig.ReleaseConsolePort(first);
			_ = reserved.Remove(first);
			var third = AndroidDeviceConfig.ReserveConsolePort();
			reserved.Add(third);

			var consolePorts = Enumerable
				.Range(0, 16)
				.Select(index => (5554 + (2 * index)).ToString(CultureInfo.InvariantCulture));
			_ = new[] { first, second }.Should().BeSubsetOf(consolePorts);
			_ = second.Should().NotBe(first);
			_ = third.Should().Be(first);
		}
		finally
		{
			reserved.ForEach(AndroidDeviceConfig.ReleaseConsolePort);
		}
	}

	[Test]
	public void StopDeviceReleasesItsConsolePort()
	{
		using var log = new TestRunLog();
		var consolePort = AndroidDeviceConfig.ReserveConsolePort();
		string? next = null;
		try
		{
			TestDeviceConfigs.Android.StopDevice($"emulator-{consolePort}", log.Log);
			next = AndroidDeviceConfig.ReserveConsolePort();

			_ = next.Should().Be(consolePort);
		}
		finally
		{
			AndroidDeviceConfig.ReleaseConsolePort(consolePort);
			if (next is not null)
			{
				AndroidDeviceConfig.ReleaseConsolePort(next);
			}
		}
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
