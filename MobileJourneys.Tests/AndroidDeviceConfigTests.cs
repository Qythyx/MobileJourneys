using System.Buffers.Binary;
using System.Diagnostics;
using System.Xml.XPath;
using AwesomeAssertions;
using NUnit.Framework;
using SixLabors.ImageSharp.PixelFormats;
using Rectangle = System.Drawing.Rectangle;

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
	public void FindStatusBarFaultReadsAndroid13sStatusBar() =>
		_ = AndroidDeviceConfig
			.FindStatusBarFault(
				"        InsetsSource type=ITYPE_STATUS_BAR frame=[0,0][1080,74] visible=true insetsRoundedCornerFrame=false",
				PixelCutout
			)
			.Should()
			.Be("its status bar is 74 px tall, shorter than its 132 px camera cutout");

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
	public void AppBoundsAreThoseOfTheAppsFirstWindow() =>
		_ = AndroidDeviceConfig
			.ParseAppBounds(
				"""
				<hierarchy rotation="0">
				  <android.widget.FrameLayout package="com.android.systemui" bounds="[0,0][2076,136]" />
				  <android.widget.FrameLayout package="beer.beerbox" bounds="[0,0][1026,2152]">
				    <android.widget.LinearLayout package="beer.beerbox" bounds="[0,0][1026,2000]" />
				  </android.widget.FrameLayout>
				  <android.widget.FrameLayout package="com.android.settings" bounds="[1050,0][2076,2152]" />
				</hierarchy>
				""",
				"beer.beerbox"
			)
			.Should()
			.Be(new Rectangle(0, 0, 1026, 2152));

	[Test]
	public void AppBoundsOfAPageSourceWithoutTheAppsWindowThrow() =>
		_ = FluentActions
			.Invoking(() =>
				AndroidDeviceConfig.ParseAppBounds(
					"""<hierarchy rotation="0"><android.widget.FrameLayout package="com.android.systemui" bounds="[0,0][2076,136]" /></hierarchy>""",
					"beer.beerbox"
				)
			)
			.Should()
			.Throw<InvalidOperationException>();

	[Test]
	public void NotificationBannerIsTheNotificationRowSystemUiShows() =>
		_ = AndroidDeviceConfig
			.ParseNotificationBanner(
				"""
				<hierarchy rotation="0">
				  <android.widget.FrameLayout package="com.android.systemui" resource-id="com.android.systemui:id/notification_panel" bounds="[42,0][1038,385]">
				    <android.widget.FrameLayout package="com.android.systemui" resource-id="com.android.systemui:id/expandableNotificationRow" bounds="[42,153][1038,385]" />
				  </android.widget.FrameLayout>
				  <android.widget.FrameLayout package="beer.beerbox" bounds="[0,0][1080,2400]" />
				</hierarchy>
				"""
			)
			.Should()
			.Be(new Rectangle(42, 153, 996, 232));

	[Test]
	public void NotificationBannerIsNullWhenSystemUiShowsNone() =>
		_ = AndroidDeviceConfig
			.ParseNotificationBanner(
				"""<hierarchy rotation="0"><android.widget.FrameLayout package="beer.beerbox" bounds="[0,0][1080,2400]" /></hierarchy>"""
			)
			.Should()
			.BeNull();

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

	/// <summary>
	/// The two displays of a phone that folds as <c>dumpsys display</c> describes them, each with its cutout, the
	/// inner display first.
	/// </summary>
	private const string FoldDisplaysWithCutouts = """
		  DisplayDeviceInfo{"Built-in Screen": uniqueId="local:4619827259835644672", 2076 x 2152, modeId 1, renderFrameRate 60.000004, density 390, cutout DisplayCutout{insets=Rect(0, 132 - 0, 0) waterfall=Insets{left=0, top=0, right=0, bottom=0}}, touch INTERNAL, rotation 0
		  DisplayDeviceInfo{"Built-in Screen": uniqueId="local:4619827551948147201", 1080 x 2424, modeId 2, renderFrameRate 53.333332, density 390, cutout DisplayCutout{insets=Rect(0, 118 - 0, 0) waterfall=Insets{left=0, top=0, right=0, bottom=0}}, touch INTERNAL, rotation 0
		""";

	[Test]
	public void ParseCutoutOfDisplayInUseReadsTheOuterDisplaysWhenFolded() =>
		_ = AndroidDeviceConfig
			.ParseCutoutOfDisplayInUse(FoldDisplaysWithCutouts, true)
			.Should()
			.Be("DisplayCutout{insets=Rect(0, 118 - ");

	[Test]
	public void ParseCutoutOfDisplayInUseReadsTheInnerDisplaysWhenOpen() =>
		_ = AndroidDeviceConfig
			.ParseCutoutOfDisplayInUse(FoldDisplaysWithCutouts, false)
			.Should()
			.Be("DisplayCutout{insets=Rect(0, 132 - ");

	[Test]
	public void ParseCutoutOfDisplayInUseIsEmptyForADisplayWithoutACutout() =>
		_ = AndroidDeviceConfig.ParseCutoutOfDisplayInUse(FoldDisplays, false).Should().BeEmpty();

	[TestCase("CLOSED", true)]
	[TestCase("OPENED", false)]
	[TestCase("HALF_OPENED", false)]
	public void ParseIsFoldedReadsTheCommittedState(string state, bool isFolded) =>
		_ = AndroidDeviceConfig
			.ParseIsFolded(
				$"Committed state: DeviceState{{identifier=0, name='{state}', app_accessible=true, cancel_when_requester_not_on_top=false}}\n"
			)
			.Should()
			.Be(isFolded);

	[Test]
	public void ParseIsFoldedRefusesOutputWithoutACommittedState() =>
		_ = FluentActions
			.Invoking(() => AndroidDeviceConfig.ParseIsFolded("cmd: Can't find service: device_state\n"))
			.Should()
			.Throw<InvalidOperationException>()
			.WithMessage("*Can't find service: device_state*");

	/// <summary>
	/// <c>am stack list</c> on a phone with the app beside Settings on the split screen, and a decoy package whose
	/// name starts with the app's.
	/// </summary>
	private const string SplitStackList = """
		RootTask id=1 bounds=[0,0][2076,2152] displayId=0 userId=0
		 configuration={1.0 ?mcc?mnc [en_US] ldltr sw852dp w852dp h883dp 390dpi lrg port finger -keyb/v/h -nav/h winConfig={ mBounds=Rect(0, 0 - 2076, 2152) mWindowingMode=fullscreen mActivityType=home} s.12 fontWeightAdjustment=0}
		  taskId=1: com.google.android.apps.nexuslauncher/com.google.android.apps.nexuslauncher.NexusLauncherActivity bounds=[0,0][2076,2152] userId=0 visible=false topActivity=ComponentInfo{com.google.android.apps.nexuslauncher/com.google.android.apps.nexuslauncher.NexusLauncherActivity}
		RootTask id=21 bounds=[0,0][2076,2152] displayId=0 userId=0
		 configuration={1.0 ?mcc?mnc [en_US] ldltr sw852dp w852dp h883dp 390dpi lrg port finger -keyb/v/h -nav/h winConfig={ mBounds=Rect(0, 0 - 2076, 2152) mWindowingMode=fullscreen mActivityType=standard} s.12 fontWeightAdjustment=0}
		  taskId=30: beer.beerbox.extra/beer.beerbox.extra.MainActivity bounds=[0,0][2076,2152] userId=0 visible=false
		  taskId=31: com.android.settings/com.android.settings.Settings bounds=[1050,0][2076,2152] userId=0 visible=true topActivity=ComponentInfo{com.android.settings/com.android.settings.Settings}
		  taskId=32: beer.beerbox/crc64e1fb321c08285b90.MainActivity bounds=[0,0][1026,2152] userId=0 visible=true topActivity=ComponentInfo{beer.beerbox/crc64e1fb321c08285b90.MainActivity}
		""";

	[Test]
	public void ParseTaskIdFindsTheAppsTask() =>
		_ = AndroidDeviceConfig.ParseTaskId(SplitStackList, "beer.beerbox").Should().Be(32);

	/// <summary>
	/// <c>am stack list</c> with the empty task a start through the app's launcher entry can leave behind listed before
	/// the app's own task.
	/// </summary>
	private const string LauncherTaskLeftBehindStackList = """
		RootTask id=14 bounds=[0,0][2076,2152] displayId=0 userId=0
		  taskId=15: beer.beerbox/beer.beerbox.LauncherCat bounds=[0,0][2076,2152] userId=0 visible=false
		  taskId=10: com.android.settings/com.android.settings.homepage.SettingsHomepageActivity bounds=[0,0][2076,2152] userId=0 visible=false topActivity=ComponentInfo{beer.beerbox/beer.beerbox.MainActivity}
		  taskId=14: beer.beerbox/beer.beerbox.MainActivity bounds=[0,0][2076,2152] userId=0 visible=true topActivity=ComponentInfo{beer.beerbox/beer.beerbox.MainActivity}
		""";

	[Test]
	public void ParseTaskIdSkipsTasksThatAreNotTheAppsOwn() =>
		_ = AndroidDeviceConfig.ParseTaskId(LauncherTaskLeftBehindStackList, "beer.beerbox").Should().Be(14);

	[Test]
	public void ParseTaskIdIsNullWhenTheAppHasNoTask() =>
		_ = AndroidDeviceConfig.ParseTaskId(SplitStackList, "com.example.other").Should().BeNull();

	/// <summary>
	/// <c>dumpsys window windows</c> with the app beside Settings on the split screen, over the home screen and
	/// after the status bar's window, which belongs to no activity.
	/// </summary>
	private const string SplitWindows = """
		WINDOW MANAGER WINDOWS (dumpsys window windows)
		  Window #0 Window{1a2b3c u0 StatusBar}:
		    mDisplayId=0 rootTaskId=1 mSession=Session{4d5e6f 1234:u0a10123} mClient=android.os.BinderProxy@7a8b9c
		    mFullConfiguration={1.0 ?mcc?mnc [en_US] ldltr sw852dp w852dp h883dp 390dpi lrg port finger -keyb/v/h -nav/h winConfig={ mBounds=Rect(0, 0 - 2076, 2152) mAppBounds=Rect(0, 0 - 2076, 2152) mWindowingMode=multi-window mActivityType=undefined} s.12 fontWeightAdjustment=0}
		  Window #1 Window{2b3c4d u0 com.android.settings/com.android.settings.Settings}:
		    mDisplayId=0 rootTaskId=21 mSession=Session{5e6f7a 2345:u0a10045} mClient=android.os.BinderProxy@8b9c0d
		    mFullConfiguration={1.0 ?mcc?mnc [en_US] ldltr sw420dp w420dp h883dp 390dpi lrg port finger -keyb/v/h -nav/h winConfig={ mBounds=Rect(1050, 0 - 2076, 2152) mAppBounds=Rect(1050, 0 - 2076, 2152) mWindowingMode=multi-window mActivityType=standard} s.12 fontWeightAdjustment=0}
		    mLastReportedConfiguration={1.0 ?mcc?mnc [en_US] ldltr sw420dp w420dp h883dp 390dpi lrg port finger -keyb/v/h -nav/h winConfig={ mBounds=Rect(1050, 0 - 2076, 2152) mWindowingMode=multi-window mActivityType=standard} s.12 fontWeightAdjustment=0}
		  Window #2 Window{3c4d5e u0 beer.beerbox/crc64e1fb321c08285b90.MainActivity}:
		    mDisplayId=0 rootTaskId=21 mSession=Session{6f7a8b 3456:u0a10200} mClient=android.os.BinderProxy@9c0d1e
		    mFullConfiguration={1.0 ?mcc?mnc [en_US] ldltr sw420dp w420dp h883dp 390dpi lrg port finger -keyb/v/h -nav/h winConfig={ mBounds=Rect(0, 0 - 1026, 2152) mAppBounds=Rect(0, 0 - 1026, 2152) mWindowingMode=multi-window mActivityType=standard} s.12 fontWeightAdjustment=0}
		  Window #3 Window{4d5e6f u0 com.google.android.apps.nexuslauncher/com.google.android.apps.nexuslauncher.NexusLauncherActivity}:
		    mDisplayId=0 rootTaskId=1 mSession=Session{7a8b9c 4567:u0a10150} mClient=android.os.BinderProxy@0d1e2f
		    mFullConfiguration={1.0 ?mcc?mnc [en_US] ldltr sw852dp w852dp h883dp 390dpi lrg port finger -keyb/v/h -nav/h winConfig={ mBounds=Rect(0, 0 - 2076, 2152) mAppBounds=Rect(0, 0 - 2076, 2152) mWindowingMode=fullscreen mActivityType=home} s.12 fontWeightAdjustment=0}
		""";

	[Test]
	public void ParseMultiWindowPackagesListsTheActivityWindowsOnTheSplitScreen() =>
		_ = AndroidDeviceConfig
			.ParseMultiWindowPackages(SplitWindows)
			.Should()
			.BeEquivalentTo("com.android.settings", "beer.beerbox");

	// The taskbar's window on an unfolded Pixel 9 Pro Fold starts 405 px above the bottom; the bar's inset is 78 px.
	private const string UnfoldedWindowInsets = """
		    InsetsSourceControl: {2ac10001 mType=navigationBars initiallyVisible mSurfacePosition=Point(0, 1747) mInsetsHint=Insets{left=0, top=0, right=0, bottom=78}}
		        InsetsSource id=760b0000 type=statusBars frame=[0,0][2076,136] visible=true flags= sideHint=TOP boundingRects=null
		        InsetsSource id=2ac10001 type=navigationBars frame=[0,2074][2076,2152] visible=true flags=SUPPRESS_SCRIM|ANIMATE_RESIZING sideHint=BOTTOM boundingRects=null
		""";

	[Test]
	public void ParseNavigationBarHeightReadsTheBandTheBarTakesFromTheScreen() =>
		_ = AndroidDeviceConfig.ParseNavigationBarHeight(UnfoldedWindowInsets).Should().Be(78);

	[Test]
	public void ParseNavigationBarHeightReadsAndroid13sBar() =>
		_ = AndroidDeviceConfig
			.ParseNavigationBarHeight(
				"        InsetsSource type=ITYPE_NAVIGATION_BAR frame=[0,1232][720,1280] visible=true insetsRoundedCornerFrame=false"
			)
			.Should()
			.Be(48);

	[Test]
	public void ThreeButtonNavigationLeavesTheNavigationBarInComparisons() =>
		_ = (TestDeviceConfigs.Android with { HasThreeButtonNavigation = true })
			.GetHomeIndicatorMaskHeight("emulator-5554")
			.Should()
			.Be(0);

	[Test]
	public void ParseNavigationBarHeightFailsWithoutTheBarsInset() =>
		_ = FluentActions
			.Invoking(() => AndroidDeviceConfig.ParseNavigationBarHeight(SplitWindows))
			.Should()
			.Throw<InvalidOperationException>();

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
	public void ReservedConsolePortIsNotReservedAgainUntilReleased()
	{
		var pool = new AndroidDeviceConfig.ConsolePortPool(static () => new HashSet<int>());

		var first = pool.Reserve();
		var second = pool.Reserve();
		pool.Release(first);
		var third = pool.Reserve();

		_ = (first, second, third).Should().Be(("5554", "5556", "5554"));
	}

	[Test]
	public void ConsolePortSomethingListensOnIsSkipped()
	{
		var pool = new AndroidDeviceConfig.ConsolePortPool(static () => new HashSet<int> { 5554, 5555, 5558 });

		_ = (pool.Reserve(), pool.Reserve()).Should().Be(("5556", "5560"));
	}

	[Test]
	public void ReservingFailsWhenEveryConsolePortIsInUse()
	{
		var pool = new AndroidDeviceConfig.ConsolePortPool(static () => new HashSet<int> { 5554, 5556 });
		for (var port = 5558; port <= 5584; port += 2)
		{
			_ = pool.Reserve();
		}

		_ = pool.Invoking(static p => p.Reserve())
			.Should()
			.Throw<InvalidOperationException>()
			.WithMessage("every emulator console port from 5554 to 5584 is in use");
	}

	[Test]
	public void ListeningPortsAreReadFromLsofAddresses()
	{
		const string lsofOutput = """
			p16291
			f3
			n*:5560
			p16395
			f3
			n127.0.0.1:5554
			f4
			n[::1]:5555

			""";

		_ = AndroidDeviceConfig.ParseListeningPorts(lsofOutput).Should().BeEquivalentTo([5560, 5554, 5555]);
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
