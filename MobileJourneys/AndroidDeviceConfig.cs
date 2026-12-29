using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using MobileJourneys.Framework;
using OpenQA.Selenium;
using OpenQA.Selenium.Appium;
using OpenQA.Selenium.Appium.Android;
using OpenQA.Selenium.Interactions;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using Rectangle = System.Drawing.Rectangle;

namespace MobileJourneys;

/// <summary>
/// A device config for an Android emulator (UiAutomator2).
/// </summary>
/// <param name="PlatformVersion">The Android version, e.g., "15".</param>
/// <param name="Name">
/// Names the device config: unique within the suite, and the name of its screenshot folder.
/// </param>
/// <param name="AvdName">The Android Virtual Device name (e.g., "Pixel_8_API35").</param>
/// <param name="IsLightTheme">When <c>true</c>, the system theme is forced to light before each journey.</param>
/// <param name="AppLocale">
/// The locale the framework launches the app in on this device config's devices, such as ja-JP.
/// </param>
/// <param name="AppIdentifier">Package name (e.g., "jp.beercats.beerbox").</param>
/// <param name="AppBinaryPath">Absolute path to the signed .apk.</param>
/// <param name="MainActivity">
/// The activity the Appium session opens on. Optional. Defaults to <c>$"{AppIdentifier}.MainActivity"</c>. A journey
/// starts the app through its launcher entry instead, as a tap on its home-screen icon does.
/// </param>
/// <param name="ColorTolerance">Permitted per-pixel color delta (sum of R, G, B deltas) when comparing against baselines.</param>
/// <param name="MaxDiffPixelPercentage">Percentage of pixels permitted to exceed <paramref name="ColorTolerance"/> before the step fails.</param>
public sealed partial record AndroidDeviceConfig(
	string PlatformVersion,
	string Name,
	string AvdName,
	bool IsLightTheme,
	CultureInfo AppLocale,
	string AppIdentifier,
	string AppBinaryPath,
	string? MainActivity,
	int ColorTolerance,
	double MaxDiffPixelPercentage
) : DeviceConfig(PlatformVersion, Name, IsLightTheme, AppLocale, AppIdentifier, AppBinaryPath)
{
	/// <inheritdoc/>
	public override TestPlatform Platform => TestPlatform.Android;

	/// <inheritdoc/>
	public override string AutomationName => "UiAutomator2";

	/// <inheritdoc/>
	internal override string DeviceKey => $"Android AVD {AvdName}";

	/// <summary>
	/// Whether the devices are switched to three-button navigation, whose bar is compared; otherwise they are switched
	/// to gesture navigation, whose bar is left out of comparisons.
	/// </summary>
	public bool HasThreeButtonNavigation { get; init; }

	/// <summary>The activity the Appium session opens on, falling back to <c>$"{AppIdentifier}.MainActivity"</c>.</summary>
	public string ResolvedMainActivity => MainActivity ?? $"{AppIdentifier}.MainActivity";

	private static string AndroidHome =>
		Environment.GetEnvironmentVariable("ANDROID_HOME")
		?? throw new InvalidOperationException(MissingAndroidHomeMessage);

	private static string AdbPath => Path.Combine(AndroidHome, "platform-tools", "adb");

	private static string EmulatorPath => Path.Combine(AndroidHome, "emulator", "emulator");

	/// <summary>
	/// The system dialog's buttons, in the order they are preferred: closing the app clears the
	/// dialog for good, while waiting only asks the system for more patience with an app that has
	/// already run out of it. A given Android version may offer either.
	/// </summary>
	private static readonly string[] NotRespondingButtons = ["android:id/aerr_close", "android:id/aerr_wait"];

	/// <summary>The launch intent a home-screen icon sends, as <c>am</c> and <c>cmd package</c> take it.</summary>
	private static readonly string[] LauncherIntent =
	[
		"-a",
		"android.intent.action.MAIN",
		"-c",
		"android.intent.category.LAUNCHER",
	];

	/// <summary>
	/// <c>FLAG_ACTIVITY_NEW_TASK | FLAG_ACTIVITY_RESET_TASK_IF_NEEDED</c>, the flags a launcher starts an app with.
	/// </summary>
	private const string LauncherFlags = "0x10200000";

	private const string MissingAndroidHomeMessage =
		"ANDROID_HOME environment variable is not set. Install the Android SDK "
		+ "(e.g., via Android Studio) and export ANDROID_HOME to the SDK directory "
		+ "(typically `$HOME/Library/Android/sdk` on macOS).";

	/// <summary>
	/// Selects the Nth item in the MAUI Picker with the given AutomationId on Android.
	/// </summary>
	/// <param name="driver">The test driver bound to one of this Android device config's devices.</param>
	/// <param name="automationId">The AutomationId of the Picker element.</param>
	/// <param name="itemIndex">Zero-based index of the item to select.</param>
	public static void SelectPickerItem(TestDriver driver, string automationId, int itemIndex)
	{
		driver.FindElement(automationId).Click();
		driver.WaitForAppToSettle(500);

		// Android MAUI Picker: opens an AlertDialog with CheckedTextView radio button items.
		driver.WaitUntil(
			WaitKind.Element,
			() => driver.App.FindElements(MobileBy.ClassName("android.widget.CheckedTextView")).Count > 0,
			"The picker's items did not appear"
		);

		var items = driver.App.FindElements(MobileBy.ClassName("android.widget.CheckedTextView"));
		if (itemIndex >= items.Count)
		{
			throw new ArgumentOutOfRangeException(
				nameof(itemIndex),
				itemIndex,
				$"Picker item index out of range (found {items.Count} items)"
			);
		}

		items[itemIndex].Click();
	}

	/// <summary>
	/// Reads the enabled launcher entries out of <c>cmd package query-activities --brief</c> output, which lists only
	/// enabled ones: each line naming a component of the app, as its class name.
	/// </summary>
	/// <param name="output">Standard output of <c>cmd package query-activities --brief</c>.</param>
	/// <param name="appIdentifier">The app's package name.</param>
	/// <returns>Each entry's class name, with a class name the output shortens to <c>.Name</c> given in full.</returns>
	internal static IReadOnlyList<string> ParseEnabledLauncherEntries(string output, string appIdentifier) =>
		[
			.. output
				.Split('\n')
				.Select(line => line.Trim())
				.Where(line => line.StartsWith($"{appIdentifier}/", StringComparison.Ordinal))
				.Select(line => line[(appIdentifier.Length + 1)..])
				.Select(className => className.StartsWith('.') ? appIdentifier + className : className),
		];

	/// <summary>Lists the app's enabled launcher entries, as class names, in the order the system lists them.</summary>
	/// <param name="app">The Appium session on the device.</param>
	/// <returns>Each enabled entry's class name, such as <c>com.example.LauncherDog</c>.</returns>
	public IReadOnlyList<string> ListEnabledLauncherEntries(AppiumDriver app) =>
		ParseEnabledLauncherEntries(
			Shell(app, "cmd", ["package", "query-activities", "--brief", .. LauncherIntent, AppIdentifier]),
			AppIdentifier
		);

	/// <summary>Runs a command in the device's shell through Appium.</summary>
	/// <param name="app">The Appium session on the device.</param>
	/// <param name="command">The command.</param>
	/// <param name="args">The command's arguments.</param>
	/// <returns>The command's output, empty when it printed nothing.</returns>
	private static string Shell(AppiumDriver app, string command, IEnumerable<string> args) =>
		app.ExecuteScript(
			"mobile: shell",
			new Dictionary<string, object> { ["command"] = command, ["args"] = args.ToList() }
		) as string
		?? string.Empty;

	internal override void ConfigureAppiumOptions(AppiumOptions options)
	{
		options.AddAdditionalAppiumOption("appPackage", AppIdentifier);
		options.AddAdditionalAppiumOption("appActivity", ResolvedMainActivity);
		options.AddAdditionalAppiumOption("appWaitDuration", AppWaitDurationMs);
		options.AddAdditionalAppiumOption("autoGrantPermissions", true);
		options.AddAdditionalAppiumOption("enforceAppInstall", true);
		options.AddAdditionalAppiumOption($"settings[{WaitForIdleSetting}]", WaitForIdleTimeoutMs);
		// The keyboard is its own window, and typing ends by tapping its confirm key.
		options.AddAdditionalAppiumOption("settings[enableMultiWindows]", true);
		// Appium otherwise restarts the adb server when it cannot reconnect a device, which ends every
		// other Android session on the Mac.
		options.AddAdditionalAppiumOption("suppressKillServer", true);
	}

	internal override AppiumDriver CreateDriver(Uri appiumServerUrl, AppiumOptions options) =>
		new AndroidDriver(appiumServerUrl, options);

	internal override void LaunchApp(AppiumDriver driver, IJourneyEnvironment environment, string? backendUrlVariable)
	{
		// Per-app locales persist on the device, so without this the app would start in whatever locale an earlier
		// run left set.
		_ = Shell(driver, "cmd", ["locale", "set-app-locales", AppIdentifier, "--locales", AppLocale.Name]);

		List<string> amArgs =
		[
			"start-activity",
			// Stops the app first, so every journey starts it afresh.
			"-S",
			.. BuildLauncherStartArguments(driver),
		];

		// Android has no way to hand an app environment variables, so it travels as an intent extra.
		if (backendUrlVariable is not null)
		{
			amArgs.AddRange(["--es", backendUrlVariable, $"'{environment.BackendUrl}'"]);
		}

		_ = Shell(driver, "am", amArgs);
	}

	/// <summary>
	/// Builds the <c>am start</c> arguments that start the app as a tap on its home-screen icon does, so that a journey
	/// goes through whatever the app puts behind its launcher entry.
	/// </summary>
	/// <param name="driver">The Appium session on the device.</param>
	/// <returns>The arguments naming the app's launcher entry, intent and flags.</returns>
	/// <exception cref="InvalidOperationException">Thrown when the app has no launcher entry enabled.</exception>
	private string[] BuildLauncherStartArguments(AppiumDriver driver) =>
		[
			// The entry is named because Android refuses a start that gives only the package and the launcher intent.
			"-n",
			$"{AppIdentifier}/{ChooseLauncherEntry(driver)}",
			.. LauncherIntent,
			"-f",
			LauncherFlags,
		];

	/// <summary>Chooses the launcher entry a tap on the app's home-screen icon starts.</summary>
	/// <param name="driver">The Appium session on the device.</param>
	/// <returns>The entry's class name.</returns>
	/// <exception cref="InvalidOperationException">Thrown when the app has no launcher entry enabled.</exception>
	private string ChooseLauncherEntry(AppiumDriver driver) =>
		// Several are enabled when an app switching its launcher entry stopped between enabling one and disabling the
		// other; a tap on either icon starts the app then, so the first will do.
		ListEnabledLauncherEntries(driver) switch
		{
			[var first, ..] => first,
			[] => throw new InvalidOperationException(
				$"{AppIdentifier} has no launcher entry enabled, so a tap on its home-screen icon could not start it."
			),
		};

	internal override void TerminateApp(AppiumDriver driver) =>
		_ = driver.ExecuteScript("mobile: terminateApp", new Dictionary<string, object> { ["appId"] = AppIdentifier });

	internal override long QueryAppState(AppiumDriver driver)
	{
		var result = driver.ExecuteScript(
			"mobile: queryAppState",
			new Dictionary<string, object> { ["appId"] = AppIdentifier }
		);
		return result is long state ? state : 0;
	}

	internal override string DeviceIdCapabilityName => "deviceUDID";

	internal override void OpenDeepLink(AppiumDriver driver, string url) =>
		_ = driver.ExecuteScript(
			"mobile: deepLink",
			new Dictionary<string, object> { ["url"] = url, ["package"] = AppIdentifier }
		);

	internal override void PressHomeButton(AppiumDriver driver) =>
		_ = driver.ExecuteScript("mobile: pressKey", new Dictionary<string, object> { ["keycode"] = 3 });

	internal override void SwipeAcross(
		AppiumDriver driver,
		AppiumElement element,
		int fromX,
		int fromY,
		int toX,
		int toY
	)
	{
		var at = element.Location;
		var finger = new PointerInputDevice(PointerKind.Touch, "finger");
		var sequence = new ActionSequence(finger, 0)
			.AddAction(finger.CreatePointerMove(CoordinateOrigin.Viewport, at.X + fromX, at.Y + fromY, TimeSpan.Zero))
			.AddAction(finger.CreatePointerDown(MouseButton.Left))
			.AddAction(
				finger.CreatePointerMove(
					CoordinateOrigin.Viewport,
					at.X + toX,
					at.Y + toY,
					TimeSpan.FromMilliseconds(300)
				)
			)
			.AddAction(finger.CreatePointerUp(MouseButton.Left));
		driver.PerformActions([sequence]);
	}

	internal override bool DismissKeyboard(AppiumDriver driver)
	{
		if (!driver.IsKeyboardShown())
		{
			return true;
		}

		// The keyboard's own confirm key, as on iOS, so the app sees the entry completed. Hiding the
		// keyboard from outside leaves the entry focused and its caret blinking through screenshots,
		// and the driver's editor-action command switches input methods to deliver it, which has
		// cost the window its navigation-bar inset. A multi-line editor's key only inserts a newline.
		var confirmKeys = driver.FindElements(
			By.XPath($"//*[@package!={XPathLiteral(AppIdentifier)} and (@content-desc='Done' or @content-desc='Go')]")
		);
		if (confirmKeys.Count == 0)
		{
			driver.HideKeyboard();
			return false;
		}

		confirmKeys[0].Click();
		return true;
	}

	internal override void DismissDefaultAlert(IAlert alert) => alert.Dismiss();

	/// <inheritdoc/>
	/// <remarks>
	/// The dialog is recognised by the platform's own ids for its buttons, which hold whatever
	/// language the device is set to and whichever of the buttons this Android version offers.
	/// Closing the app is the answer rather than waiting: a journey that fails after the dialog is run
	/// again on a fresh launch, one that carries on to pass showed what it was meant to despite it, and
	/// an app left frozen raises the dialog again over the run that follows.
	/// </remarks>
	internal override bool ClearNotRespondingDialog(AppiumDriver driver)
	{
		foreach (var button in NotRespondingButtons)
		{
			if (driver.FindElements(MobileBy.Id(button)) is [var found, ..])
			{
				found.Click();
				return true;
			}
		}

		return false;
	}

	internal override By GetAlertButtonLocator(string buttonLabel)
	{
		// Android AlertDialog buttons don't have AccessibilityId. Find by text content.
		// MaterialAlertDialog renders button text in uppercase via textAllCaps, so the
		// @text attribute contains the uppercased form. Use translate() for a
		// case-insensitive match so journey definitions can use the natural-case label.
		var lower = buttonLabel.ToLowerInvariant();
		return By.XPath(
			$"//android.widget.Button[translate(@text,'ABCDEFGHIJKLMNOPQRSTUVWXYZ','abcdefghijklmnopqrstuvwxyz')={XPathLiteral(lower)}]"
		);
	}

	// XPath 1.0 has no escape mechanism inside string literals, so values containing both
	// kinds of quotes (e.g., "Don't") must be assembled via concat(). For values with only
	// one kind, the other kind of quote suffices.
	private static string XPathLiteral(string value)
	{
		if (!value.Contains('\''))
		{
			return $"'{value}'";
		}
		if (!value.Contains('"'))
		{
			return $"\"{value}\"";
		}
		var parts = value.Split('\'');
		return "concat(" + string.Join(", \"'\", ", parts.Select(static p => $"'{p}'")) + ")";
	}

	internal override string? ReadCrashLog(string deviceId)
	{
		// The app's private data dir (/data/data/<package>/) is only accessible via run-as.
		// Must specify -s <device> because multiple emulators may be running.
		const string CrashLog = "crash.log";

		// When the app crashed, it may still be writing the log file. Retry a few times.
		const int maxAttempts = 3;
		for (var attempt = 0; attempt < maxAttempts; attempt++)
		{
			if (attempt > 0)
			{
				Thread.Sleep(500);
			}

			var result = RunAdb(deviceId, "shell", "run-as", AppIdentifier, "cat", $"cache/{CrashLog}");
			if (result is null)
			{
				continue;
			}

			if (
				!string.IsNullOrWhiteSpace(result.Output)
				&& !result.Output.Contains("No such file", StringComparison.Ordinal)
			)
			{
				_ = RunAdb(deviceId, "shell", "run-as", AppIdentifier, "rm", $"cache/{CrashLog}");
				return result.Output.Trim();
			}
		}

		// crash.log not available — fall back to logcat for the crash stack trace.
		var logcat = CaptureLogcat(deviceId);
		return logcat is not null ? $"[from logcat — crash.log was not available]\n{logcat}" : null;
	}

	internal override void ClearAppLogs(string deviceId) => _ = RunAdb(deviceId, "logcat", "-c");

	/// <inheritdoc/>
	internal override Image<Rgb24> CaptureScreen(
		AppiumDriver driver,
		string deviceId,
		FoldableScreen screen,
		bool includesSystemUi
	)
	{
		// The session's capture leaves system UI out; everything else goes through the session.
		var capture = includesSystemUi ? CaptureThroughAdb(deviceId, screen) : driver.GetScreenshot().AsImage();
		if (screen is FoldableScreen.Split)
		{
			try
			{
				var appBounds = GetCapturedArea(driver, screen);
				capture.Mutate(x =>
					x.Crop(
						new SixLabors.ImageSharp.Rectangle(appBounds.X, appBounds.Y, appBounds.Width, appBounds.Height)
					)
				);
			}
			catch
			{
				capture.Dispose();
				throw;
			}
		}

		return capture;
	}

	/// <inheritdoc/>
	/// <remarks>On the split screen it is the app's window, since the window Appium reports is the whole display.</remarks>
	internal override Rectangle GetCapturedArea(AppiumDriver driver, FoldableScreen screen) =>
		screen is FoldableScreen.Split
			? ParseAppBounds(driver.PageSource, AppIdentifier)
			: base.GetCapturedArea(driver, screen);

	/// <summary>Captures the screen in use through <c>adb</c>, with any system UI drawn over the app.</summary>
	/// <param name="deviceId">The emulator.</param>
	/// <param name="screen">The screen the app is on.</param>
	/// <returns>The screen.</returns>
	private Image<Rgb24> CaptureThroughAdb(string deviceId, FoldableScreen screen)
	{
		// Raw pixels rather than a PNG. Compressing the PNG runs on the emulated device and is most of what a
		// capture costs, only for the host to decode it straight back into these same pixels. On a device that
		// folds, the display in use is named, since a capture of both displays at once is corrupt.
		string[] display = [];
		if (IsFoldable)
		{
			var (inner, outer) = DisplayIdsByAvd.GetOrAdd(
				AvdName,
				_ => ParseDisplayIds(RunAdb(deviceId, "shell", "dumpsys", "display")?.Output ?? string.Empty)
			);
			display = ["-d", screen is FoldableScreen.Outer ? outer : inner];
		}

		var result = ProcessRunner.RunForBytes(
			AdbPath,
			["-s", deviceId, "exec-out", "screencap", .. display],
			ScreenCaptureTimeoutSeconds
		);
		return result is { Status: ProcessRunner.ShellResultStatus.Completed, ExitCode: 0 }
			? DecodeRawScreencap(result.Output)
			: throw new InvalidOperationException(
				$"`adb exec-out screencap` failed on {deviceId}: {result.Error.Trim()}"
			);
	}

	/// <summary>
	/// The ids <c>screencap -d</c> takes for the inner and outer displays of each AVD of a phone that folds.
	/// </summary>
	private static readonly ConcurrentDictionary<string, (string Inner, string Outer)> DisplayIdsByAvd = new();

	/// <summary>
	/// Reads the ids <c>screencap -d</c> takes for the two displays of a phone that folds out of
	/// <c>dumpsys display</c>: the larger display is the inner screen, the smaller the outer.
	/// </summary>
	/// <param name="displayDump">The output of <c>dumpsys display</c>.</param>
	/// <returns>The ids of the inner and outer displays.</returns>
	/// <exception cref="InvalidOperationException">Thrown when the output doesn't list exactly two displays.</exception>
	internal static (string Inner, string Outer) ParseDisplayIds(string displayDump)
	{
		var (inner, outer) = FindFoldDisplays(displayDump);
		return (inner.Groups[1].Value, outer.Groups[1].Value);
	}

	/// <summary>
	/// Reads the camera cutout of the display in use on a phone that folds out of <c>dumpsys display</c>: the
	/// outer display's when folded, otherwise the inner display's.
	/// </summary>
	/// <param name="displayDump">The output of <c>dumpsys display</c>.</param>
	/// <param name="isFolded">Whether the phone is folded.</param>
	/// <returns>
	/// The display's <c>DisplayCutout{insets=…</c> text, as <see cref="FindStatusBarFault"/> takes it, or empty when
	/// the display has no cutout.
	/// </returns>
	/// <exception cref="InvalidOperationException">Thrown when the output doesn't list exactly two displays.</exception>
	internal static string ParseCutoutOfDisplayInUse(string displayDump, bool isFolded)
	{
		var (inner, outer) = FindFoldDisplays(displayDump);
		return CutoutTop().Match((isFolded ? outer : inner).Groups[4].Value).Value;
	}

	/// <summary>
	/// Finds the descriptions of the two displays of a phone that folds in <c>dumpsys display</c>: the larger
	/// display is the inner screen, the smaller the outer.
	/// </summary>
	/// <param name="displayDump">The output of <c>dumpsys display</c>.</param>
	/// <returns>The matches of <see cref="DisplayDevice"/> for the inner and outer displays.</returns>
	/// <exception cref="InvalidOperationException">Thrown when the output doesn't list exactly two displays.</exception>
	private static (Match Inner, Match Outer) FindFoldDisplays(string displayDump)
	{
		var displays = DisplayDevice()
			.Matches(displayDump)
			.OrderByDescending(static match =>
				int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture)
				* int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture)
			)
			.ToArray();
		return displays is [var inner, var outer]
			? (inner, outer)
			: throw new InvalidOperationException(
				$"`dumpsys display` lists a display count of {displays.Length}, where a phone that folds has two."
			);
	}

	/// <summary>
	/// A display's description in <c>dumpsys display</c>: its id, width, height and the rest of its line.
	/// </summary>
	[GeneratedRegex(@"DisplayDeviceInfo\{""[^""]*"": uniqueId=""local:(\d+)"", (\d+) x (\d+)(.*)")]
	private static partial Regex DisplayDevice();

	/// <summary>
	/// Reads the bounds of the app's window out of a page source: those of the first node under its root that
	/// belongs to the app, since a session that sees every window lists the system's windows beside it.
	/// </summary>
	/// <param name="pageSource">The session's page source.</param>
	/// <param name="appId">The app's package name.</param>
	/// <returns>The app's window, in screen pixels.</returns>
	/// <exception cref="InvalidOperationException">Thrown when the root has no node of the app's with bounds.</exception>
	internal static Rectangle ParseAppBounds(string pageSource, string appId)
	{
		var bounds = XDocument
			.Parse(pageSource)
			.Root?.Elements()
			.FirstOrDefault(node => node.Attribute("package")?.Value == appId)
			?.Attribute("bounds")
			?.Value;
		return ParseNodeBounds(bounds)
			?? throw new InvalidOperationException(
				$"The page source has no window of {appId} with bounds to read the app's window from: '{bounds}'."
			);
	}

	/// <inheritdoc/>
	internal override Rectangle? FindNotificationBanner(AppiumDriver driver) =>
		ParseNotificationBanner(driver.PageSource);

	/// <summary>
	/// Reads the bounds of the notification System UI shows at the top of the screen out of a page source.
	/// </summary>
	/// <param name="pageSource">The session's page source, which lists System UI's windows beside the app's.</param>
	/// <returns>The notification, in screen pixels, or <c>null</c> when none is showing.</returns>
	internal static Rectangle? ParseNotificationBanner(string pageSource) =>
		ParseNodeBounds(
			XDocument
				.Parse(pageSource)
				.Descendants()
				.FirstOrDefault(static node =>
					node.Attribute("resource-id")?.Value == "com.android.systemui:id/expandableNotificationRow"
				)
				?.Attribute("bounds")
				?.Value
		);

	/// <inheritdoc/>
	/// <remarks>
	/// A corner of radius r is clear of a rectangle moved in by r × (1 - 1/√2). Android rounds the notification by
	/// 28dp, which needs 8.2dp, and starts its content 16dp in.
	/// </remarks>
	internal override int GetNotificationBannerCornerInset(AppiumDriver driver)
	{
		const int InsetDp = 9;
		const double DensityOfOnePixelPerDp = 160;
		return (int)
			Math.Ceiling(
				InsetDp * driver.GetDict("mobile: deviceInfo").GetInt("displayDensity") / DensityOfOnePixelPerDp
			);
	}

	/// <summary>Reads a page-source node's <c>bounds</c> attribute, such as <c>[0,0][1026,2152]</c>.</summary>
	/// <param name="bounds">The attribute's value, or <c>null</c> when the node or the attribute is missing.</param>
	/// <returns>The bounds, or <c>null</c> when there are none to read.</returns>
	private static Rectangle? ParseNodeBounds(string? bounds)
	{
		var match = NodeBounds().Match(bounds ?? string.Empty);
		if (!match.Success)
		{
			return null;
		}

		var left = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
		var top = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
		var right = int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
		var bottom = int.Parse(match.Groups[4].Value, CultureInfo.InvariantCulture);
		return new Rectangle(left, top, right - left, bottom - top);
	}

	[GeneratedRegex(@"^\[(\d+),(\d+)\]\[(\d+),(\d+)\]$")]
	private static partial Regex NodeBounds();

	/// <summary>
	/// Reads the raw form of <c>screencap</c>: its width, height and pixel format as little-endian
	/// 32-bit words, then the pixels, row after row with no padding. Newer Android versions put a
	/// colour-space word after the format, so the header's length is told by what the pixels leave
	/// over, and has to be one of the two lengths Android writes.
	/// </summary>
	/// <param name="raw">Everything <c>screencap</c> wrote.</param>
	/// <returns>The screen.</returns>
	/// <exception cref="InvalidOperationException">
	/// Thrown when the pixels are in a format other than 8-bit RGBA, or do not fit what the header says.
	/// </exception>
	internal static Image<Rgb24> DecodeRawScreencap(byte[] raw)
	{
		const int MinHeaderLength = 12;
		const int MaxHeaderLength = 16;
		const int BytesPerPixel = 4;
		if (raw.Length < MinHeaderLength)
		{
			throw new InvalidOperationException($"screencap wrote {raw.Length} bytes, too few for its header.");
		}

		var width = BinaryPrimitives.ReadInt32LittleEndian(raw);
		var height = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(4));
		var format = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(8));
		if (format is not (RgbaPixelFormat or RgbxPixelFormat))
		{
			throw new InvalidOperationException($"screencap wrote pixel format {format}, which is not 8-bit RGBA.");
		}

		var pixelLength = width * height * BytesPerPixel;
		var headerLength = raw.Length - pixelLength;
		if (headerLength is not (MinHeaderLength or MaxHeaderLength))
		{
			throw new InvalidOperationException(
				$"screencap wrote {raw.Length} bytes, which is not a {width}x{height} screen behind either header it writes."
			);
		}

		using var screen = Image.LoadPixelData<Rgba32>(raw.AsSpan(headerLength, pixelLength), width, height);
		return screen.CloneAs<Rgb24>();
	}

	/// <summary>Android's <c>PIXEL_FORMAT_RGBA_8888</c>.</summary>
	private const int RgbaPixelFormat = 1;

	/// <summary>Android's <c>PIXEL_FORMAT_RGBX_8888</c>: the same layout, its fourth byte unused.</summary>
	private const int RgbxPixelFormat = 2;

	/// <summary>
	/// How long one capture may take. It is a few hundred milliseconds on an idle host, and several
	/// seconds on one driving too many devices.
	/// </summary>
	private const int ScreenCaptureTimeoutSeconds = 15;

	internal override Rectangle GetStatusBarMask(AppiumDriver driver, FoldableScreen screen)
	{
		var statusBar = driver.GetDict("mobile: getSystemBars").GetDict("statusBar");
		return new(statusBar.GetInt("x"), statusBar.GetInt("y"), statusBar.GetInt("width"), statusBar.GetInt("height"));
	}

	// Appium reports the navigation bar as the window that draws it, which on a large screen is the taskbar's
	// window, far taller than the band the bar takes from the app. The band is the bar's inset.
	internal override int GetHomeIndicatorMaskHeight(string deviceId) =>
		HasThreeButtonNavigation
			? 0
			: ParseNavigationBarHeight(RunAdb(deviceId, "shell", "dumpsys", "window")?.Output ?? string.Empty);

	/// <summary>
	/// Reads how tall a band the navigation bar takes from the bottom of the screen in use, out of <c>dumpsys window</c>
	/// output.
	/// </summary>
	/// <param name="windowDump">Standard output of <c>dumpsys window</c>.</param>
	/// <returns>The band's height in pixels.</returns>
	internal static int ParseNavigationBarHeight(string windowDump) =>
		NavigationBarFrame().Match(windowDump) is { Success: true } frame
			? int.Parse(frame.Groups[2].Value, CultureInfo.InvariantCulture)
				- int.Parse(frame.Groups[1].Value, CultureInfo.InvariantCulture)
			: throw new InvalidOperationException("The navigation bar's inset could not be read from dumpsys window.");

	internal override void SetSystemTheme(string deviceId, bool isLightTheme) =>
		ProcessRunner.Run(AdbPath, ["-s", deviceId, "shell", "cmd", "uimode", "night", isLightTheme ? "no" : "yes"]);

	internal override void SetSystemFontSize(string deviceId, SystemFontSize size)
	{
		var scale = ToAndroidFontScale(size).ToString(CultureInfo.InvariantCulture);
		ProcessRunner.Run(AdbPath, ["-s", deviceId, "shell", "settings", "put", "system", "font_scale", scale]);
	}

	internal override void OnBeforeTests(TestDriver driver, string deviceId)
	{
		// On a fresh emulator, Chrome answers its first VIEW intent with the first-run
		// experience instead of loading the requested URL, which strands any journey that
		// leaves the app through the system browser. The command-line file (honored on
		// userdebug system images) skips the first run, and pre-granting the notification
		// permission suppresses the one-time notifications promo dialog that would otherwise
		// cover the page. Both are idempotent and persist in the AVD.
		_ = RunAdb(
			deviceId,
			"shell",
			"echo 'chrome --no-first-run --disable-fre --no-default-browser-check' > /data/local/tmp/chrome-command-line"
		);
		_ = RunAdb(deviceId, "shell", "pm", "grant", "com.android.chrome", "android.permission.POST_NOTIFICATIONS");

		// The spell checker underlines a typed test value it does not know, some time after the
		// keyboard has gone, so whether a screenshot carries the underline is a race.
		_ = RunAdb(deviceId, "shell", "settings", "put", "secure", "spell_checker_enabled", "0");

		_ = RunAdbOrThrow(
			deviceId,
			"shell",
			"cmd",
			"overlay",
			"enable-exclusive",
			"--category",
			$"com.android.internal.systemui.navbar.{(HasThreeButtonNavigation ? "threebutton" : "gestural")}"
		);
	}

	internal override void VerifyDependencies()
	{
		VerifyPlatformVersion();

		var androidHome = Environment.GetEnvironmentVariable("ANDROID_HOME");
		if (string.IsNullOrEmpty(androidHome))
		{
			throw new InvalidOperationException(MissingAndroidHomeMessage);
		}

		var adbPath = Path.Combine(androidHome, "platform-tools", "adb");
		if (!File.Exists(adbPath))
		{
			throw new InvalidOperationException(
				$"adb not found at '{adbPath}'. Install platform-tools via Android Studio's "
					+ "SDK Manager, or download standalone from "
					+ "https://developer.android.com/tools/releases/platform-tools."
			);
		}

		DependencyChecker.RequireBinary(
			adbPath,
			"--version",
			$"adb at '{adbPath}' is present but failed to run. Reinstall Android platform-tools."
		);
	}

	/// <summary>The first Android version with per-app locales, which <see cref="LaunchApp"/> sets.</summary>
	private const int MinimumVersionForAppLocales = 13;

	/// <summary>Checks that <see cref="DeviceConfig.PlatformVersion"/> is one the framework can launch the app on.</summary>
	/// <exception cref="InvalidOperationException">The version is not a number, or is older than Android 13.</exception>
	internal void VerifyPlatformVersion()
	{
		if (
			!int.TryParse(PlatformVersion.Split('.')[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major)
			|| major < MinimumVersionForAppLocales
		)
		{
			throw new InvalidOperationException(
				$"Android '{PlatformVersion}' can't launch an app in a locale of its own; give a version of "
					+ $"{MinimumVersionForAppLocales} or later, such as \"15\"."
			);
		}
	}

	private static string? CaptureLogcat(string deviceId)
	{
		// AndroidRuntime:E  — fatal Java/Kotlin exception stack traces
		// MonoUnhandled:E   — .NET unhandled exception output
		// DOTNET:E          — .NET runtime error output
		// monodroid:F       — native startup failures (e.g. Fast Deployment missing assemblies)
		// DEBUG:F           — native crash abort messages with stack traces
		// Logcat is cleared before each app launch, so -t is not needed — all entries
		// in the buffer are from the current launch attempt.
		var result = RunAdb(
			deviceId,
			"logcat",
			"-d",
			"AndroidRuntime:E",
			"MonoUnhandled:E",
			"DOTNET:E",
			"monodroid:F",
			"DEBUG:F",
			"*:S"
		);
		return string.IsNullOrWhiteSpace(result?.Output) ? null : result.Output.Trim();
	}

	/// <inheritdoc/>
	public override void StartForwardingPort(string deviceId, int port) =>
		_ = RunAdbOrThrow(deviceId, "reverse", $"tcp:{port}", $"tcp:{port}");

	/// <inheritdoc/>
	/// <remarks>
	/// adb treats an already-absent listener as a failure; here it is the intended end state.
	/// </remarks>
	public override void StopForwardingPort(string deviceId, int port) =>
		_ = RunAdb(deviceId, "reverse", "--remove", $"tcp:{port}");

	/// <inheritdoc/>
	internal override void StopRunningDevices(TimeSpan timeout, RunLog log, CancellationToken cancellationToken)
	{
		// Killed rather than stopped gracefully, and found in the process table, which cannot block on an instance
		// that is wedged.
		var deadline = DateTime.UtcNow + timeout;
		var running = RunningInstances();
		if (running.Count > 0)
		{
			log.Write(this, $"stopping all {running.Count} running instances of {AvdName}");
			foreach (var instance in running)
			{
				Kill(PidOf(instance));
			}

			while (RunningInstances().Count > 0)
			{
				if (DateTime.UtcNow >= deadline)
				{
					throw new InvalidOperationException(
						$"the running instances of {AvdName} did not stop within {timeout.TotalSeconds}s."
					);
				}

				cancellationToken.Sleep(BootPollInterval);
			}
		}
	}

	/// <inheritdoc/>
	/// <remarks>
	/// An instance that exits before it has attached is replaced once by another, and the retry is reported; if
	/// the replacement exits too, starting fails.
	/// </remarks>
	internal override string StartDevice(
		int worker,
		TimeSpan timeout,
		Action<string> reportRetry,
		RunLog log,
		CancellationToken cancellationToken
	)
	{
		var deadline = DateTime.UtcNow + timeout;
		var port = ConsolePorts.Reserve();
		StartedInstance? started = null;
		try
		{
			StartedInstance StartAnother() => StartInstance(EmulatorArguments(port), log);
			started = StartAnother();
			var serial = EmulatorSerialPrefix + port;
			while (!AttachedDevices().Contains(serial))
			{
				if (DateTime.UtcNow >= deadline)
				{
					throw new InvalidOperationException(
						$"{AvdName} on port {port} did not appear within {timeout.TotalSeconds}s."
					);
				}

				started = ReplaceIfExited(started, pid => !IsRunning(pid), StartAnother, reportRetry, log);
				KickOfflineDevices();
				cancellationToken.Sleep(BootPollInterval);
			}

			return serial;
		}
		catch
		{
			// A still-booting instance may not listen on its port yet, so the port is released only once it has gone.
			if (started is not null && !KillAndWaitUntilGone(started.Pid))
			{
				log.Write(
					this,
					$"pid {started.Pid} did not stop within {DeviceStopTimeout.TotalSeconds}s, so port {port} stays reserved"
				);
			}
			else
			{
				ConsolePorts.Release(port);
			}

			throw;
		}

		static bool KillAndWaitUntilGone(int pid)
		{
			var stopDeadline = DateTime.UtcNow + DeviceStopTimeout;
			Kill(pid);
			while (IsRunning(pid))
			{
				if (DateTime.UtcNow >= stopDeadline)
				{
					return false;
				}

				// Not cancellable, so that an interrupted run still waits for the emulator to go.
				Thread.Sleep(BootPollInterval);
			}

			return true;
		}
	}

	/// <inheritdoc/>
	internal override void StopDevice(string deviceId, RunLog log)
	{
		var consolePort = deviceId[EmulatorSerialPrefix.Length..];
		if (!KillInstanceOn(deviceId, consolePort, DateTime.UtcNow + DeviceStopTimeout, log))
		{
			log.Write(this, $"{deviceId} was left running");
		}

		ConsolePorts.Release(consolePort);
	}

	private static readonly TimeSpan DeviceStopTimeout = TimeSpan.FromSeconds(30);

	/// <inheritdoc/>
	internal override FoldableScreen ReadScreen(AppiumDriver driver, string deviceId) =>
		IsFolded(deviceId) ? FoldableScreen.Outer
		: IsSplit(deviceId) ? FoldableScreen.Split
		: FoldableScreen.Inner;

	/// <inheritdoc/>
	/// <remarks>Clears a lock screen the system can put up after a fold.</remarks>
	internal override void SwitchScreen(AppiumDriver driver, string deviceId, FoldableScreen from, FoldableScreen to)
	{
		if (from is FoldableScreen.Split)
		{
			// An app that has stopped on its own, such as by crashing, has no task left, and its stop ended the split.
			if (AppTaskId() is { } taskId)
			{
				_ = RunAdbOrThrow(deviceId, [.. SplitScreenCommand, "exitSplitScreen", taskId]);
			}

			WaitUntilSplitHasEnded();
		}

		if ((from is FoldableScreen.Outer) != (to is FoldableScreen.Outer))
		{
			var fold = to is FoldableScreen.Outer;
			_ = RunAdbOrThrow(deviceId, "emu", fold ? "fold" : "unfold");
			WaitUntil(() => IsFolded(deviceId) == fold, $"{deviceId} did not {(fold ? "fold" : "unfold")}");
			_ = RunAdbOrThrow(deviceId, "shell", "wm", "dismiss-keyguard");
		}

		if (to is FoldableScreen.Split)
		{
			// A split forms only once the one before it has ended.
			WaitUntilSplitHasEnded();
			var taskId =
				AppTaskId()
				?? throw new InvalidOperationException(
					$"{AppIdentifier} has no task on {deviceId} to put on the split screen."
				);
			// The split takes the task on top for its other half, so Settings goes on top last. Held to the wait budget
			// rather than adb's usual limit, since a cold start on a busy emulator takes longer.
			string[] startSettings = ["shell", "am", "start", "-W", "-a", "android.settings.SETTINGS"];
			var started = ProcessRunner.RunWithResult(
				AdbPath,
				["-s", deviceId, .. startSettings],
				(int)Math.Ceiling(WaitBudget.TotalSeconds)
			);
			if (started is not { ExitCode: 0 })
			{
				throw new InvalidOperationException(
					$"adb {string.Join(' ', startSettings)} failed: {started?.Error.Trim() ?? "adb could not be started."}"
				);
			}

			// The trailing 0 puts the app on the left half of the screen.
			_ = RunAdbOrThrow(deviceId, [.. SplitScreenCommand, "moveToSideStage", taskId, "0"]);
			WaitUntil(
				() => ListSplitScreenPackages(deviceId).Contains(AppIdentifier),
				$"{AppIdentifier} did not move to the split screen on {deviceId}"
			);
		}

		string? AppTaskId() =>
			ParseTaskId(RunAdbOrThrow(deviceId, "shell", "am", "stack", "list"), AppIdentifier)
				?.ToString(CultureInfo.InvariantCulture);

		void WaitUntilSplitHasEnded() =>
			WaitUntil(() => !IsSplit(deviceId), $"The split screen on {deviceId} did not end");
	}

	/// <summary>
	/// The <c>adb</c> arguments that reach the system's split-screen service; a command name and its arguments follow.
	/// </summary>
	private static readonly string[] SplitScreenCommand =
	[
		"shell",
		"dumpsys",
		"activity",
		"service",
		"SystemUIService",
		"WMShell",
		"splitscreen",
	];

	/// <summary>The package of the Settings app, which shares the split screen with the app.</summary>
	private const string SettingsPackage = "com.android.settings";

	private static bool IsFolded(string deviceId) =>
		ParseIsFolded(RunAdbOrThrow(deviceId, "shell", "cmd", "device_state", "state"));

	/// <summary>Checks whether the app or the Settings app is on the split screen, or still leaving it.</summary>
	/// <param name="deviceId">The emulator.</param>
	/// <returns>Whether either app has a window in multi-window mode.</returns>
	private bool IsSplit(string deviceId) =>
		ListSplitScreenPackages(deviceId).Overlaps([AppIdentifier, SettingsPackage]);

	private static IReadOnlySet<string> ListSplitScreenPackages(string deviceId) =>
		ParseMultiWindowPackages(RunAdbOrThrow(deviceId, "shell", "dumpsys", "window", "windows"));

	/// <summary>
	/// Reads whether a phone that folds is folded out of <c>cmd device_state state</c> output, from its committed
	/// state. A half-open phone shows the inner screen, as an open one does.
	/// </summary>
	/// <param name="deviceStateOutput">Standard output of <c>cmd device_state state</c>.</param>
	/// <returns>Whether the phone is folded.</returns>
	/// <exception cref="InvalidOperationException">Thrown when the output has no committed state this reads.</exception>
	internal static bool ParseIsFolded(string deviceStateOutput) =>
		CommittedDeviceState().Match(deviceStateOutput).Groups[1].Value switch
		{
			"CLOSED" => true,
			"OPENED" or "HALF_OPENED" => false,
			_ => throw new InvalidOperationException(
				$"`cmd device_state state` gives no committed state of a phone that folds: \"{deviceStateOutput.Trim()}\""
			),
		};

	[GeneratedRegex(@"Committed state: DeviceState\{identifier=\d+, name='([^']*)'")]
	private static partial Regex CommittedDeviceState();

	/// <summary>Reads the id of the app's task out of <c>am stack list</c> output.</summary>
	/// <param name="activityOutput">Standard output of <c>am stack list</c>.</param>
	/// <param name="appId">The app's package name.</param>
	/// <returns>
	/// The id of the first task whose base activity is the app's and that holds an activity, or <c>null</c> when the
	/// app has none. A task its launcher entry left behind, with no activity, doesn't count.
	/// </returns>
	internal static int? ParseTaskId(string activityOutput, string appId) =>
		StackTask()
			.Matches(activityOutput)
			.Where(match => match.Groups[2].Value == appId)
			.Select(static match => (int?)int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture))
			.FirstOrDefault();

	[GeneratedRegex(@"taskId=(\d+): ([^/\s]+)/.*?topActivity=")]
	private static partial Regex StackTask();

	/// <summary>
	/// Reads the packages with an activity window in multi-window mode, as the split screen puts them, out of
	/// <c>dumpsys window windows</c> output.
	/// </summary>
	/// <param name="windowDump">Standard output of <c>dumpsys window windows</c>.</param>
	/// <returns>The packages.</returns>
	internal static IReadOnlySet<string> ParseMultiWindowPackages(string windowDump)
	{
		var packages = new HashSet<string>(StringComparer.Ordinal);
		string? package = null;
		foreach (var line in windowDump.Split('\n'))
		{
			if (WindowHeader().Match(line) is { Success: true } header)
			{
				package = header.Groups[1].Success ? header.Groups[1].Value : null;
			}
			else if (package is not null && FullConfigurationWindowingMode().Match(line) is { Success: true } mode)
			{
				if (mode.Groups[1].Value == "multi-window")
				{
					_ = packages.Add(package);
				}

				package = null;
			}
		}

		return packages;
	}

	/// <summary>A window's first line in <c>dumpsys window windows</c>, with the package of an activity's window.</summary>
	[GeneratedRegex(@"^\s*Window #\d+ Window\{\S+ u\d+ (?:([^/\s}]+)/)?")]
	private static partial Regex WindowHeader();

	[GeneratedRegex(@"^\s*mFullConfiguration=.*?\bmWindowingMode=([\w-]+)")]
	private static partial Regex FullConfigurationWindowingMode();

	private static bool IsRunning(int pid)
	{
		try
		{
			Process.GetProcessById(pid).Dispose();
			return true;
		}
		catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
		{
			return false;
		}
	}

	/// <summary>
	/// Kills a process outright, giving it no chance to save anything on the way down. A process that
	/// has already exited, or cannot be killed, is left to the caller's wait for it to be gone.
	/// </summary>
	/// <param name="pid">The process.</param>
	internal static void Kill(int pid)
	{
		try
		{
			using var process = Process.GetProcessById(pid);
			process.Kill();
		}
		catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception) { }
	}

	private static int PidOf(string instance) => int.Parse(instance.Split(' ')[0], CultureInfo.InvariantCulture);

	private const string ReadOnlyFlag = "-read-only";

	private const string NoWindowFlag = "-no-window";

	private const string NoSnapshotLoadFlag = "-no-snapshot-load";

	/// <summary>Builds the arguments that cold-boot a read-only instance of this AVD without a window.</summary>
	/// <param name="consolePort">The console port the instance listens on, which names its serial.</param>
	/// <returns>The emulator's arguments.</returns>
	private string[] EmulatorArguments(string consolePort) =>
		// Read-only, since the emulator lets several instances share an AVD only when every one of them is. No
		// window, since macOS drops an emulator whose window is covered to background priority, where its virtual
		// CPUs share the few efficiency cores, and the app then takes longer to start than a journey waits. No
		// snapshot load, since journeys would otherwise start from whatever state the AVD was last closed in.
		["-avd", AvdName, NoWindowFlag, ReadOnlyFlag, NoSnapshotLoadFlag, "-port", consolePort];

	private static readonly ConsolePortPool ConsolePorts = new(ListListeningConsolePorts);

	/// <summary>
	/// Hands out emulator console ports that no process on this machine listens on and no other instance this
	/// process is starting holds, so that workers starting emulators at once on different threads get different
	/// ports, and a restart keeps its port.
	/// </summary>
	/// <param name="listListeningPorts">Lists the ports from <see cref="FirstPort"/> to <see cref="LastPort"/> that a process listens on.</param>
	internal sealed class ConsolePortPool(Func<IReadOnlySet<int>> listListeningPorts)
	{
		/// <summary>The first of the console ports adb looks for emulators on: the even ports from this one to <see cref="LastPort"/>.</summary>
		internal const int FirstPort = 5554;

		internal const int LastPort = 5584;

		private readonly HashSet<int> reserved = [];

		private readonly Lock gate = new();

		/// <summary>Picks a free console port, and keeps it from being picked again until <see cref="Release"/>.</summary>
		/// <returns>The console port, which names the instance's serial.</returns>
		/// <exception cref="InvalidOperationException">Every console port is in use, or the listening ports could not be listed.</exception>
		internal string Reserve()
		{
			lock (gate)
			{
				var listening = listListeningPorts();
				for (var port = FirstPort; port <= LastPort; port += 2)
				{
					if (!reserved.Contains(port) && !listening.Contains(port))
					{
						_ = reserved.Add(port);
						return port.ToString(CultureInfo.InvariantCulture);
					}
				}
			}

			throw new InvalidOperationException(
				$"every emulator console port from {FirstPort} to {LastPort} is in use"
			);
		}

		/// <summary>Lets a console port be picked again once its device has stopped or failed to start.</summary>
		/// <param name="consolePort">The console port <see cref="Reserve"/> returned.</param>
		internal void Release(string consolePort)
		{
			lock (gate)
			{
				_ = reserved.Remove(int.Parse(consolePort, CultureInfo.InvariantCulture));
			}
		}
	}

	/// <summary>An emulator instance that was started, known by its process and its output file.</summary>
	/// <param name="Pid">
	/// The instance's process id. The program at <see cref="EmulatorPath"/> replaces itself with the
	/// instance rather than starting it as a child, so the process started is the instance.
	/// </param>
	/// <param name="OutputPath">The file the instance writes its output to.</param>
	/// <param name="IsReplacement">Whether it was started in place of an instance that exited.</param>
	internal sealed record StartedInstance(int Pid, string OutputPath, bool IsReplacement);

	/// <summary>
	/// Starts an emulator instance whose output goes to a new file under the system's temporary
	/// directory, and logs its process id, arguments and output file.
	/// </summary>
	/// <param name="arguments">The arguments the emulator is started with.</param>
	/// <param name="log">The run's log.</param>
	/// <returns>The instance started.</returns>
	/// <exception cref="InvalidOperationException">
	/// The instance could not be started in the background, as when its output file's directory
	/// cannot be created.
	/// </exception>
	private StartedInstance StartInstance(IReadOnlyList<string> arguments, RunLog log)
	{
		var outputPath = Path.Combine(
			TempFolders.Emulators,
			$"{AvdName}-{TempFolders.Stamp(DateTime.Now)}-{Guid.NewGuid():N}.log"
		);
		var pid = ProcessRunner.Start(EmulatorPath, arguments, outputPath);
		log.Write(this, $"started pid {pid}: emulator {string.Join(' ', arguments)}\noutput: {outputPath}");
		return new StartedInstance(pid, outputPath, false);
	}

	/// <summary>
	/// Starts an instance in place of a started one that has exited, and fails when the one that exited was itself
	/// started in place of another.
	/// </summary>
	/// <param name="started">The instance started.</param>
	/// <param name="hasExited">Whether the process with a given id has exited.</param>
	/// <param name="startInstance">Starts one more instance.</param>
	/// <param name="reportRetry">Told, ready to print, why a replacement is started.</param>
	/// <param name="log">The run's log, told when the instance exited and where its output is.</param>
	/// <returns>The replacement, or <paramref name="started"/> while it is still running.</returns>
	/// <exception cref="InvalidOperationException">An instance started in place of another has exited too.</exception>
	internal StartedInstance ReplaceIfExited(
		StartedInstance started,
		Func<int, bool> hasExited,
		Func<StartedInstance> startInstance,
		Action<string> reportRetry,
		RunLog log
	)
	{
		if (!hasExited(started.Pid))
		{
			return started;
		}

		log.Write(this, $"pid {started.Pid} exited while booting\noutput: {started.OutputPath}");
		if (started.IsReplacement)
		{
			throw new InvalidOperationException(
				$"an instance of {AvdName} exited while booting, and so did the one started in its place."
			);
		}

		reportRetry($"an instance of {AvdName} exited while booting, so another is started in its place");
		return startInstance() with { IsReplacement = true };
	}

	internal override bool CanRestartDevice => true;

	/// <inheritdoc/>
	/// <remarks>
	/// The instance is killed outright, since stopping it gracefully could block on one that is wedged.
	/// Its process is found from the console port its serial names, without asking the device, and it
	/// comes back on that same port so the serial holds.
	/// </remarks>
	internal override bool RestartDevice(string deviceId, TimeSpan timeout, RunLog log)
	{
		var consolePort = deviceId[EmulatorSerialPrefix.Length..];
		if (!KillInstanceOn(deviceId, consolePort, DateTime.UtcNow + timeout, log))
		{
			log.Write(this, $"not restarting {deviceId}");
			return false;
		}

		try
		{
			_ = StartInstance(EmulatorArguments(consolePort), log);
			return true;
		}
		catch (InvalidOperationException ex)
		{
			log.Write(this, $"could not start {deviceId} again: {ex.Message}");
			return false;
		}
	}

	/// <summary>
	/// Kills the instance of this AVD listening on a console port, found from the port without asking the device,
	/// and waits until it has stopped. Nothing is killed when the port is held by anything but one instance.
	/// </summary>
	/// <param name="deviceId">The device's serial.</param>
	/// <param name="consolePort">The console port its serial names.</param>
	/// <param name="deadline">When to stop waiting for the instance to stop.</param>
	/// <param name="log">The run's log, told what was killed and why nothing was.</param>
	/// <returns>Whether the instance on the port has stopped, or none was there.</returns>
	private bool KillInstanceOn(string deviceId, string consolePort, DateTime deadline, RunLog log)
	{
		if (ListPortListeners(consolePort) is not { } listenerPids)
		{
			log.Write(this, $"{deviceId}: lsof could not say which process listens on its port");
			return false;
		}

		if (listenerPids.Count == 0)
		{
			log.Write(this, $"{deviceId}: nothing listens on its port");
			return true;
		}

		if (InstanceListeningOn(listenerPids, RunningInstances()) is not { } instance)
		{
			log.Write(
				this,
				$"{deviceId}: its port is held by {(listenerPids.Count > 1 ? "pids" : "pid")} {string.Join(", ", listenerPids)}, which is not one instance of {AvdName}"
			);
			return false;
		}

		log.Write(this, $"{deviceId}: killing pid {PidOf(instance)}");
		Kill(PidOf(instance));
		while (InstanceListeningOn(listenerPids, RunningInstances()) is not null)
		{
			if (DateTime.UtcNow >= deadline)
			{
				log.Write(this, $"killed {deviceId} (pid {PidOf(instance)}), but it had not stopped by the deadline");
				return false;
			}

			Thread.Sleep(BootPollInterval);
		}

		return true;
	}

	/// <summary>
	/// Picks the running instance a console port's listener belongs to, so that a port some other
	/// process has taken since is never what gets killed.
	/// </summary>
	/// <param name="listenerPids">The ids of the processes listening on the port.</param>
	/// <param name="runningInstances">This AVD's instances, as <c>pgrep -fl</c> prints them.</param>
	/// <returns>The instance's command line, or <c>null</c> unless the listener is exactly one of them.</returns>
	internal static string? InstanceListeningOn(
		IReadOnlyList<int> listenerPids,
		IEnumerable<string> runningInstances
	) => listenerPids is [var pid] ? runningInstances.FirstOrDefault(instance => PidOf(instance) == pid) : null;

	/// <summary>The port the adb server listens on: adb's default, which Appium names in every adb command it runs.</summary>
	private const string AdbServerPort = "5037";

	/// <inheritdoc/>
	internal override void StartAdbServer() => _ = ProcessRunner.RunWithResult(AdbPath, ["start-server"]);

	/// <inheritdoc/>
	internal override int? FindAdbServerPid(RunLog log)
	{
		var listenerPids = ListPortListeners(AdbServerPort);
		if (listenerPids is [var pid])
		{
			return pid;
		}
		else
		{
			log.Write(
				this,
				listenerPids switch
				{
					null =>
						$"the adb server cannot be identified: lsof could not say which process listens on port {AdbServerPort}",
					[] => $"the adb server cannot be identified: nothing listens on port {AdbServerPort}",
					_ =>
						$"the adb server cannot be identified: pids {string.Join(", ", listenerPids)} all listen on port {AdbServerPort}",
				}
			);
			return null;
		}
	}

	/// <inheritdoc/>
	internal override bool HasAdbServerStoppedSince(int? pid, RunLog log)
	{
		var listenerPids = ListPortListeners(AdbServerPort);
		if (pid is not null && listenerPids is null)
		{
			log.Write(
				this,
				$"whether the adb server was stopped cannot be told: lsof could not say which process listens on port {AdbServerPort}"
			);
		}

		return HasStoppedSince(pid, listenerPids);
	}

	/// <summary>Decides from lsof's answer whether the process that listened on a port no longer does.</summary>
	/// <param name="pid">The process that listened, or <c>null</c> when it was not identified.</param>
	/// <param name="portListeners">What <see cref="ListPortListeners"/> returned for the port now.</param>
	/// <returns>Whether it no longer listens; <c>false</c> when either value is <c>null</c>.</returns>
	internal static bool HasStoppedSince(int? pid, IReadOnlyList<int>? portListeners) =>
		pid is { } knownPid && portListeners is not null && !portListeners.Contains(knownPid);

	/// <summary>Lists the processes listening on a TCP port on this machine.</summary>
	/// <returns>
	/// Their process ids (empty when none listens), or <c>null</c> when lsof could not tell: it did not
	/// complete, or it exited non-zero with something on standard error.
	/// </returns>
	private static IReadOnlyList<int>? ListPortListeners(string port) =>
		ListListeningSockets(port, "-t") is { } pids
			?
			[
				.. pids.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
					.Select(static pid => int.Parse(pid, NumberStyles.None, CultureInfo.InvariantCulture)),
			]
			: null;

	/// <summary>Lists the console ports a process on this machine listens on.</summary>
	/// <returns>The ports from <see cref="ConsolePortPool.FirstPort"/> to <see cref="ConsolePortPool.LastPort"/> that a process listens on.</returns>
	/// <exception cref="InvalidOperationException">lsof could not tell.</exception>
	private static IReadOnlySet<int> ListListeningConsolePorts() =>
		ParseListeningPorts(
			ListListeningSockets($"{ConsolePortPool.FirstPort}-{ConsolePortPool.LastPort}", "-Fn")
				?? throw new InvalidOperationException(
					$"lsof could not list the processes listening on the emulator console ports from {ConsolePortPool.FirstPort} to {ConsolePortPool.LastPort}"
				)
		);

	/// <summary>Reads the ports from what <c>lsof -Fn</c> prints for listening sockets.</summary>
	/// <param name="lsofOutput">lsof's output: a <c>p</c> line for each process, an <c>f</c> line for each of its sockets, and after each an <c>n</c> line naming its address, such as <c>n*:5554</c>.</param>
	/// <returns>The ports the sockets listen on.</returns>
	internal static IReadOnlySet<int> ParseListeningPorts(string lsofOutput) =>
		lsofOutput
			.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
			.Where(static line => line.StartsWith('n'))
			.Select(static address =>
				int.Parse(address[(address.LastIndexOf(':') + 1)..], NumberStyles.None, CultureInfo.InvariantCulture)
			)
			.ToHashSet();

	/// <summary>Runs lsof over the TCP sockets on this machine that listen on some ports.</summary>
	/// <param name="ports">The port, or the range of ports such as <c>5554-5584</c>.</param>
	/// <param name="outputFlag">The lsof flag choosing what it prints for each socket.</param>
	/// <returns>
	/// lsof's output (empty when nothing listens), or <c>null</c> when lsof could not tell: it did not complete, or it
	/// exited non-zero with something on standard error.
	/// </returns>
	private static string? ListListeningSockets(string ports, string outputFlag)
	{
		// -w turns off lsof's warnings, so standard error stays empty unless lsof fails; lsof exits 1 with nothing on
		// standard error when nothing listens on the ports.
		var lsof = ProcessRunner.RunWithResult(LsofPath, ["-nPw", $"-iTCP:{ports}", "-sTCP:LISTEN", outputFlag]);
		return
			lsof is { Status: ProcessRunner.ShellResultStatus.Completed }
			&& (lsof.ExitCode == 0 || string.IsNullOrWhiteSpace(lsof.Error))
			? lsof.Output
			: null;
	}

	private const string EmulatorSerialPrefix = "emulator-";

	private const string LsofPath = "/usr/sbin/lsof";

	/// <summary>The process ids and command lines of this AVD's running emulator instances.</summary>
	private List<string> RunningInstances() =>
		// Anchored on a separator so one AVD is not matched by another that extends its name.
		ProcessRunner.RunWithResult(PgrepPath, ["-fl", $"qemu-system.*-avd {AvdName}( |$)"])
			is { ExitCode: 0 } found
			? [.. found.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)]
			: [];

	private const string PgrepPath = "/usr/bin/pgrep";

	/// <inheritdoc/>
	/// <remarks>
	/// An emulator answers <c>adb devices</c> well before Android is usable: the package manager is
	/// still settling, and a session started in that window fails installing or launching a helper
	/// app — most visibly as <c>Activity class {io.appium.settings/…} does not exist</c>. Waiting for
	/// the boot to actually complete closes that window. A device starved off its transport by a
	/// loaded host reports <c>device offline</c> and is waited out here too.
	/// <para/>
	/// A device long past its boot can pass every one of those checks and still not start an
	/// activity, so the first stage of the wait ends with starting the home screen — the kind of call
	/// a session opens with, given the time a session gives it. One that times out has stopped
	/// answering, and waiting longer does not bring it back.
	/// <para/>
	/// The second stage gives a device that started its home screen <paramref name="timeout"/> again
	/// for its status bar to pass <see cref="FindStatusBarFault"/>, since Android is still laying the
	/// status bar out when the home screen starts. It is faulty when the status bar has not passed by
	/// then, or its camera cutout could still not be read. On a phone that folds, the cutout is that of
	/// the display in use, since the inner display's is listed first even when folded.
	/// </remarks>
	internal override DeviceReadiness WaitUntilDeviceIsReady(
		string deviceId,
		TimeSpan timeout,
		RunLog log,
		CancellationToken cancellationToken,
		out string? fault
	)
	{
		fault = null;
		var deadline = DateTime.UtcNow + timeout;
		var homeScreenStarted = false;
		while (!homeScreenStarted)
		{
			if (DateTime.UtcNow >= deadline)
			{
				return DeviceReadiness.Booting;
			}

			var home = IsBootComplete(deviceId)
				? ProcessRunner.RunWithResult(
					AdbPath,
					[
						"-s",
						deviceId,
						"shell",
						"am",
						"start",
						"-W",
						"-a",
						"android.intent.action.MAIN",
						"-c",
						"android.intent.category.HOME",
					],
					AppWaitDurationMs / 1000
				)
				: null;
			if (home is { ExitCode: 0 })
			{
				homeScreenStarted = true;
			}
			else if (home is { Status: ProcessRunner.ShellResultStatus.TimedOut })
			{
				return DeviceReadiness.Unresponsive;
			}
			else
			{
				KickOfflineDevices();
				cancellationToken.Sleep(BootPollInterval);
			}
		}

		var statusBarDeadline = DateTime.UtcNow + timeout;
		string? cutout = null;
		string? lastLoggedFault = null;
		while (true)
		{
			string? found = null;
			if (cutout is null)
			{
				var display = RunAdb(deviceId, "shell", "dumpsys", "display");
				if (
					display is { Status: ProcessRunner.ShellResultStatus.Completed }
					&& !string.IsNullOrWhiteSpace(display.Output)
				)
				{
					try
					{
						cutout = IsFoldable
							? ParseCutoutOfDisplayInUse(display.Output, IsFolded(deviceId))
							: CutoutTop().Match(display.Output).Value;
					}
					catch (InvalidOperationException exception)
					{
						found = $"the camera cutout of its display in use could not be read: {exception.Message}";
					}
				}
				else
				{
					found = $"its camera cutout could not be read from \"{display?.Error.Trim()}\"";
				}
			}

			if (cutout is not null)
			{
				found = FindStatusBarFault(
					RunAdb(
						deviceId,
						"shell",
						"dumpsys window | grep -m1 -E 'type=(statusBars|ITYPE_STATUS_BAR) frame'"
					)?.Output
						?? string.Empty,
					cutout
				);
			}

			if (found != lastLoggedFault)
			{
				log.Write(this, $"{deviceId}: {found ?? "its status bar check now passes"}");
				lastLoggedFault = found;
			}

			if (found is null)
			{
				return DeviceReadiness.Ready;
			}

			if (DateTime.UtcNow >= statusBarDeadline)
			{
				fault = found;
				return DeviceReadiness.Faulty;
			}

			cancellationToken.Sleep(BootPollInterval);
		}
	}

	/// <summary>
	/// Checks that the status bar is at least as tall as the camera cutout, as Android sizes it on a
	/// screen with one. While the status bar is shorter, windows inset by it sit higher than windows
	/// inset by the cutout, so a screenshot shifts by the difference.
	/// </summary>
	/// <param name="statusBarSource">The status bar's <c>InsetsSource</c> line from <c>dumpsys window</c>.</param>
	/// <param name="cutout">
	/// The <c>DisplayCutout{insets=…</c> text from <c>dumpsys display</c>, which is empty on a screen
	/// without a cutout, since Android prints none for it.
	/// </param>
	/// <returns>
	/// What is wrong, ready to print, or <c>null</c> when the status bar covers the cutout or the
	/// screen has none.
	/// </returns>
	internal static string? FindStatusBarFault(string statusBarSource, string cutout)
	{
		string? fault = null;
		if (CutoutTop().Match(cutout) is { Success: true } cutoutTop)
		{
			var statusBar = StatusBarBottom().Match(statusBarSource);
			if (!statusBar.Success)
			{
				fault = $"its status bar could not be read from \"{statusBarSource.Trim()}\"";
			}
			else
			{
				var statusBarHeight = int.Parse(statusBar.Groups[1].Value, CultureInfo.InvariantCulture);
				var cutoutHeight = int.Parse(cutoutTop.Groups[1].Value, CultureInfo.InvariantCulture);
				if (statusBarHeight < cutoutHeight)
				{
					fault =
						$"its status bar is {statusBarHeight} px tall, shorter than its {cutoutHeight} px camera cutout";
				}
			}
		}

		return fault;
	}

	// Android 13 names the bars ITYPE_STATUS_BAR and ITYPE_NAVIGATION_BAR, and gives their sources no id.
	[GeneratedRegex(@"type=(?:statusBars|ITYPE_STATUS_BAR) frame=\[\d+,\d+\]\[\d+,(\d+)\]")]
	private static partial Regex StatusBarBottom();

	[GeneratedRegex(@"DisplayCutout\{insets=Rect\(\d+, (\d+) - ")]
	private static partial Regex CutoutTop();

	[GeneratedRegex(
		@"InsetsSource (?:id=\w+ )?type=(?:navigationBars|ITYPE_NAVIGATION_BAR) frame=\[\d+,(\d+)\]\[\d+,(\d+)\]"
	)]
	private static partial Regex NavigationBarFrame();

	/// <summary>
	/// adb keeps a device it dropped to "offline" there until the host kicks the transport, so
	/// polling alone never gets it back. A no-op when nothing is offline.
	/// </summary>
	private static void KickOfflineDevices() => _ = ProcessRunner.RunWithResult(AdbPath, ["reconnect", "offline"]);

	private static readonly TimeSpan BootPollInterval = TimeSpan.FromSeconds(2);

	private static bool IsBootComplete(string deviceId) =>
		GetProperty(deviceId, "sys.boot_completed") == "1"
		&& GetProperty(deviceId, "init.svc.bootanim") == "stopped"
		// The package manager is the part that is not ready yet when the boot flags already say it is.
		&& RunAdb(deviceId, "shell", "pm", "path", "android") is { ExitCode: 0 };

	private static string GetProperty(string deviceId, string name) =>
		RunAdb(deviceId, "shell", "getprop", name) is { ExitCode: 0 } result ? result.Output.Trim() : string.Empty;

	private static IEnumerable<string> AttachedDevices() =>
		ProcessRunner.RunWithResult(AdbPath, ["devices"]) is { ExitCode: 0 } result
			? ParseAttachedDevices(result.Output)
			: [];

	/// <summary>
	/// Reads the device serials out of <c>adb devices</c> output, skipping its header and any device
	/// in a state that will never become usable on its own (<c>unauthorized</c>, <c>no permissions</c>).
	/// </summary>
	/// <param name="adbDevicesOutput">Standard output of <c>adb devices</c>.</param>
	internal static IEnumerable<string> ParseAttachedDevices(string adbDevicesOutput) =>
		adbDevicesOutput
			.Split('\n', StringSplitOptions.RemoveEmptyEntries)
			.Select(static line => line.Split('\t', StringSplitOptions.RemoveEmptyEntries))
			// A device still coming up reports "offline", which is exactly what this waits out.
			.Where(static parts => parts is [_, "device" or "offline"])
			.Select(static parts => parts[0].Trim());

	/// <summary>Runs <c>adb</c> on a device.</summary>
	/// <param name="deviceId">The device.</param>
	/// <param name="arguments">The arguments after the device.</param>
	/// <returns>The command's standard output.</returns>
	/// <exception cref="InvalidOperationException">Thrown when the command fails.</exception>
	private static string RunAdbOrThrow(string deviceId, params string[] arguments)
	{
		var result = RunAdb(deviceId, arguments);
		return result is { ExitCode: 0 }
			? result.Output
			: throw new InvalidOperationException(
				$"adb {string.Join(' ', arguments)} failed: {result?.Error.Trim() ?? "adb could not be started."}"
			);
	}

	private static ProcessRunner.ShellResult<string>? RunAdb(string deviceId, params string[] arguments)
	{
		var args = new List<string>(arguments.Length + 2) { "-s", deviceId };
		args.AddRange(arguments);
		return ProcessRunner.RunWithResult(AdbPath, args);
	}

	internal static double ToAndroidFontScale(SystemFontSize size) =>
		size switch
		{
			SystemFontSize.ExtraSmall => 0.85,
			SystemFontSize.Small => 0.85,
			SystemFontSize.Medium => 1.0,
			SystemFontSize.Large => 1.0,
			SystemFontSize.ExtraLarge => 1.15,
			SystemFontSize.ExtraExtraLarge => 1.30,
			SystemFontSize.ExtraExtraExtraLarge => 1.50,
			SystemFontSize.AccessibilityMedium => 1.50,
			SystemFontSize.AccessibilityLarge => 1.8,
			SystemFontSize.AccessibilityExtraLarge => 2.0,
			SystemFontSize.AccessibilityExtraExtraLarge => 2.0,
			SystemFontSize.AccessibilityExtraExtraExtraLarge => 2.0,
			_ => throw new ArgumentOutOfRangeException(nameof(size), size, null),
		};
}
