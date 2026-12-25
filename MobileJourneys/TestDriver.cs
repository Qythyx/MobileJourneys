using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using OpenQA.Selenium;
using OpenQA.Selenium.Appium;
using OpenQA.Selenium.Interactions;
using OpenQA.Selenium.Support.UI;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using Image = SixLabors.ImageSharp.Image;
using Rectangle = System.Drawing.Rectangle;

namespace MobileJourneys;

/// <summary>
/// High-level wrapper around <see cref="AppiumDriver"/> that powers journey actions and
/// expectations: element finding (with retry), gestures (taps, swipes), keyboard,
/// alerts, deep links, screenshot stability polling, and crash detection.
/// </summary>
/// <param name="app">The underlying Appium driver.</param>
/// <param name="config">The device config (drives platform-specific branches).</param>
/// <param name="screenshotManager">Instance used for baseline capture and comparison.</param>
/// <param name="backendUrlVariable">
/// The name the app reads the backend's address under, or <c>null</c> when the suite has no backend
/// and the app is launched without one.
/// </param>
/// <param name="timings">
/// Where this driver records how long its lookups and waits take, and the wait budget it holds
/// every wait to.
/// </param>
/// <param name="cancellationToken">
/// Cancelled when the reader interrupts the run; every wait this driver makes then throws
/// <see cref="OperationCanceledException"/>.
/// </param>
public sealed class TestDriver(
	AppiumDriver app,
	DeviceConfig config,
	ScreenshotManager screenshotManager,
	string? backendUrlVariable,
	DeviceConfigTimings timings,
	CancellationToken cancellationToken
)
{
	/// <summary>The underlying Appium driver.</summary>
	public AppiumDriver App { get; } = app;

	/// <summary>
	/// How long any one wait for the app may take before its step fails. A wait returns the moment
	/// its condition holds, so the budget is paid only by a step that fails.
	/// </summary>
	public TimeSpan WaitBudget => timings.WaitBudget;

	/// <summary>The device config this driver is bound to.</summary>
	public DeviceConfig Config { get; } = config;

	/// <summary>
	/// The environment the app is running in for the current journey: the one last passed to
	/// <see cref="RelaunchApp"/> or <see cref="AdoptEnvironment"/>.
	/// </summary>
	public IJourneyEnvironment CurrentJourneyEnv { get; private set; } = null!;

	/// <summary>
	/// The stand-in backend the app talks to during this session, or <c>null</c> when the suite
	/// declares none. Set by <see cref="Framework.SuiteRunner"/> once the session is open, and disposed
	/// when it closes the session; consumer-side actions reach through it to drive backend state
	/// part-way through a journey.
	/// </summary>
	public IJourneyBackend? Backend { get; set; }

	/// <summary>
	/// The process id of the adb server the session was opened through, as
	/// <see cref="DeviceConfig.FindAdbServerPid"/> identified it once the session had opened;
	/// <c>null</c> when it was not identified, and on a platform without adb.
	/// </summary>
	internal int? AdbServerPid { get; init; }

	/// <summary>
	/// Writes a line to the run's log under the worker this session runs on; <c>null</c> for a driver the run
	/// didn't open.
	/// </summary>
	internal Action<string>? WriteToLog { get; init; }

	[AllowNull]
	private Rectangle[] SystemMasks
	{
		get =>
			field ??= [
				.. new Rectangle[] { GetStatusBarMask(), GetHomeIndicatorMask() }.Where(static rect =>
					rect.Width > 0 && rect.Height > 0
				),
			];
		set;
	}

	/// <summary>
	/// When set, <see cref="DoActionAndCompareWithBaseline"/> compares the banner in this capture instead of
	/// taking an Appium screenshot, and takes ownership of the capture. Set by
	/// <see cref="WaitForNotificationBanner"/>, so the step is compared on the very frame that
	/// showed the banner rather than on a later one it may have left. The banner is in the window's coordinates.
	/// </summary>
	private (Image<Rgb24> Screen, Rectangle Banner)? _bannerCapture;

	/// <summary>
	/// The notification banner <see cref="WaitForNotificationBanner"/> last found, in the window's coordinates, until
	/// it is tapped, the app is relaunched or the app moves to another screen.
	/// </summary>
	private Rectangle? _notificationBanner;

	/// <summary>
	/// The screen the app is on: read from the device when first needed on a phone that folds, and kept up to
	/// date by <see cref="SwitchScreen"/> and <see cref="RelaunchAppOnScreen"/>; <see cref="FoldableScreen.Inner"/>
	/// on a phone that doesn't fold.
	/// </summary>
	private FoldableScreen Screen =>
		Config.IsFoldable ? _screen ??= Config.ReadScreen(App, GetDeviceId()) : FoldableScreen.Inner;

	private FoldableScreen? _screen;

	/// <summary>
	/// Moves the app to a screen of a phone that folds unless it is already there, then waits until the app has
	/// settled. Measures again what this session measured on the screen it left: the status bar and the home
	/// indicator, and forgets the notification banner found there.
	/// </summary>
	/// <param name="screen">The screen to move the app to.</param>
	/// <exception cref="InvalidOperationException">The device config's phone doesn't fold.</exception>
	public void SwitchScreen(FoldableScreen screen)
	{
		ThrowUnlessFoldable();
		if (screen == Screen)
		{
			WaitUntilAppIsSettled();
		}
		else
		{
			Config.SwitchScreen(App, GetDeviceId(), Screen, screen);
			_screen = screen;
			WaitUntilAppIsSettled();
			RemeasureScreen();
		}
	}

	private void ThrowUnlessFoldable()
	{
		if (!Config.IsFoldable)
		{
			throw new InvalidOperationException($"{Config.Name} doesn't fold, so it has no screen to switch to.");
		}
	}

	private void RemeasureScreen()
	{
		SystemMasks = null;
		_notificationBanner = null;
	}

	/// <summary>Returns the device UDID/transport-ID this driver is connected to.</summary>
	public string GetDeviceId()
	{
		var capabilityName = Config.DeviceIdCapabilityName;
		return App.Capabilities.GetCapability(capabilityName)?.ToString()
			?? throw new InvalidOperationException(
				$"Could not get device ID from driver capability '{capabilityName}'"
			);
	}

	/// <summary>
	/// Terminates the app, records <paramref name="environment"/> as the journey's (see <see cref="AdoptEnvironment"/>),
	/// and launches the app with it in the device config's <see cref="DeviceConfig.AppLocale"/>.
	/// </summary>
	/// <param name="environment">The environment to launch the app with.</param>
	/// <remarks>On a phone that folds, the app comes back on the screen it was on.</remarks>
	public void RelaunchApp(IJourneyEnvironment environment)
	{
		if (Config.IsFoldable)
		{
			RelaunchAppOnScreen(environment, Screen, static () => { });
		}
		else
		{
			Config.TerminateApp(App);
			LaunchApp(environment);
		}
	}

	private void LaunchApp(IJourneyEnvironment environment)
	{
		_notificationBanner = null;
		AdoptEnvironment(environment);
		Config.LaunchApp(App, environment, backendUrlVariable);
		WaitUntilAppIsSettled();
	}

	/// <summary>
	/// Terminates the app and launches it on a screen of a phone that folds, as <see cref="RelaunchApp"/> does:
	/// takes the app off the split screen before terminating it, and folds or unfolds the phone before the launch, so
	/// the app starts on that screen. To put the app on the split screen, launches it on the inner screen, and splits
	/// that once the app has shown its first screen and holds still.
	/// </summary>
	/// <param name="environment">The environment to launch the app with.</param>
	/// <param name="screen">The screen to launch the app on.</param>
	/// <param name="waitForFirstScreen">Waits until the app shows its first screen; called only before a split.</param>
	/// <exception cref="InvalidOperationException">The device config's phone doesn't fold.</exception>
	internal void RelaunchAppOnScreen(IJourneyEnvironment environment, FoldableScreen screen, Action waitForFirstScreen)
	{
		ThrowUnlessFoldable();
		var measuredScreen = _screen;
		var deviceId = GetDeviceId();
		var deviceScreen = Config.ReadScreen(App, deviceId);
		// Split View on iOS outlasts the app, and only a running app shows it, so the split is left before the
		// app is stopped.
		if (deviceScreen is FoldableScreen.Split)
		{
			Config.SwitchScreen(App, deviceId, FoldableScreen.Split, FoldableScreen.Inner);
			deviceScreen = FoldableScreen.Inner;
		}

		Config.TerminateApp(App);
		// An app may lay itself out for the screen it starts on, so the phone is folded or opened before the launch.
		var launchScreen = screen is FoldableScreen.Outer ? FoldableScreen.Outer : FoldableScreen.Inner;
		if (deviceScreen != launchScreen)
		{
			Config.SwitchScreen(App, deviceId, deviceScreen, launchScreen);
		}

		LaunchApp(environment);
		_screen = launchScreen;
		if (measuredScreen != launchScreen)
		{
			RemeasureScreen();
		}

		if (screen is FoldableScreen.Split)
		{
			// An app can keep what it loaded at the size it had then, such as a scaled photo. Splitting it while it is
			// still loading would make its screenshots depend on which came first.
			waitForFirstScreen();
			WaitUntilScreenIsStill();
			SwitchScreen(screen);
		}
	}

	/// <summary>
	/// Waits until two captures in a row are alike, leaving out the status bar and the home indicator.
	/// </summary>
	/// <exception cref="TimeoutException">The screen was still changing when the wait budget ran out.</exception>
	private void WaitUntilScreenIsStill()
	{
		var capturedArea = Config.GetCapturedArea(App, Screen);
		Image<Rgb24>? previous = null;
		try
		{
			WaitUntil(
				WaitKind.Screen,
				() =>
				{
					var current = Config.CaptureScreen(App, GetDeviceId(), Screen, false);
					var isStill =
						previous is not null
						&& ImageHelpers.AreImagesEqual(
							current,
							previous,
							ImageHelpers.MapMaskRegions(SystemMasks, capturedArea, new(current.Width, current.Height))
						);
					previous?.Dispose();
					previous = current;
					return isStill;
				},
				"The screen did not hold still"
			);
		}
		finally
		{
			previous?.Dispose();
		}
	}

	/// <summary>
	/// Records <paramref name="environment"/> as the state the app is now in, without relaunching it:
	/// <see cref="CurrentJourneyEnv"/> returns it, and the backend serves it to the app's next launch.
	/// </summary>
	/// <param name="environment">The state the app is now in.</param>
	public void AdoptEnvironment(IJourneyEnvironment environment)
	{
		CurrentJourneyEnv = environment;
		Backend?.ServeEnvironment(environment);
	}

	/// <summary>
	/// Starts the app with nothing handed to it, as the device's own launcher would, and waits for it
	/// to come up.
	/// </summary>
	/// <returns>Whether the app is running afterwards.</returns>
	public bool TryStartApp()
	{
		try
		{
			App.ActivateApp(Config.AppIdentifier);
		}
		catch (WebDriverException)
		{
			return false;
		}

		WaitUntilAppIsSettled();
		return !IsAppCrashed();
	}

	/// <summary>
	/// Blocks until the freshly launched app is in the foreground and its accessibility tree has
	/// stopped changing, or until the wait budget runs out. Without this, a slow cold start spends
	/// the first expectation's budget rather than the launch's, so a launch that is merely slow
	/// reads as an element that is missing.
	/// </summary>
	private void WaitUntilAppIsSettled()
	{
		const int PollIntervalMs = 250;

		var stopwatch = Stopwatch.StartNew();
		string? previousTree = null;
		while (stopwatch.Elapsed < WaitBudget)
		{
			try
			{
				if (Config.QueryAppState(App) == DeviceConfig.ForegroundAppState)
				{
					// Two identical reads mean the UI has stopped rebuilding (splash → content).
					var tree = App.PageSource;
					if (tree == previousTree)
					{
						timings.RecordWait(WaitKind.Launch, stopwatch.Elapsed, true);
						return;
					}

					previousTree = tree;
				}
			}
			catch (WebDriverException)
			{
				// The app or its accessibility tree is not queryable yet; keep waiting.
				previousTree = null;
			}

			WaitForAppToSettle(PollIntervalMs);
		}

		timings.RecordWait(WaitKind.Launch, stopwatch.Elapsed, false);
	}

	/// <summary>
	/// Runs a wait against the budget, recording how long it took or that it ran out. A wait cut
	/// short by the run being interrupted is neither.
	/// </summary>
	/// <param name="kind">What the wait is for, as the timing report names it.</param>
	/// <param name="wait">The wait, which throws <see cref="TimeoutException"/> when the budget runs out.</param>
	/// <returns>What the wait returned.</returns>
	private T Measured<T>(WaitKind kind, Func<T> wait)
	{
		var stopwatch = Stopwatch.StartNew();
		try
		{
			var result = wait();
			timings.RecordWait(kind, stopwatch.Elapsed, true);
			return result;
		}
		catch (TimeoutException) when (!cancellationToken.IsCancellationRequested)
		{
			timings.RecordWait(kind, stopwatch.Elapsed, false);
			throw;
		}
	}

	/// <summary>Polls until the condition holds, within the wait budget.</summary>
	/// <param name="kind">What the wait is for, as the timing report names it.</param>
	/// <param name="condition">What has to become true.</param>
	/// <param name="whatNeverHappened">
	/// The failure's wording, such as <c>No alert appeared</c>, which the budget is appended to.
	/// </param>
	/// <exception cref="TimeoutException">Thrown when the condition still does not hold when the budget runs out.</exception>
	public void WaitUntil(WaitKind kind, Func<bool> condition, string whatNeverHappened) =>
		_ = Measured(
			kind,
			() =>
				Holds(condition, WaitBudget)
					? true
					: throw new TimeoutException($"{whatNeverHappened} within {WaitBudget.TotalSeconds}s.")
		);

	/// <summary>Polls until the condition holds or the timeout elapses.</summary>
	/// <param name="condition">What has to become true.</param>
	/// <param name="timeout">How long to keep polling.</param>
	/// <returns>Whether the condition came to hold in time.</returns>
	private bool Holds(Func<bool> condition, TimeSpan timeout)
	{
		try
		{
			_ = new WebDriverWait(App, timeout).Until(_ => condition(), cancellationToken);
			return true;
		}
		catch (WebDriverTimeoutException)
		{
			return false;
		}
	}

	/// <summary>
	/// Captures a screenshot for failure diagnostics, returning an empty array when the app is
	/// unreachable (a crash, or a session that has already gone away).
	/// </summary>
	public byte[] TryCaptureScreenshot()
	{
		try
		{
			using var screenshot = Config.CaptureScreen(App, GetDeviceId(), Screen, false);
			using var png = new MemoryStream();
			screenshot.SaveAsPng(png);
			return png.ToArray();
		}
		catch (Exception ex) when (ex is WebDriverException or InvalidOperationException)
		{
			return [];
		}
	}

	/// <summary>Polls until the element with the given AutomationId is no longer present, within the wait budget.</summary>
	/// <param name="automationId">The AutomationId of the element.</param>
	/// <exception cref="TimeoutException">Thrown when the element is still present when the budget runs out.</exception>
	public void WaitForElementNotFound(string automationId) =>
		WaitUntil(WaitKind.Element, () => !IsElementPresent(automationId), $"Element '{automationId}' still present");

	private bool IsElementPresent(string automationId)
	{
		try
		{
			_ = FindElementNow(automationId);
			return true;
		}
		catch (NoSuchElementException)
		{
			return false;
		}
	}

	/// <summary>Waits for an element with the given AutomationId to be visible, within the wait budget.</summary>
	/// <param name="automationId">The AutomationId of the element.</param>
	/// <returns>The found element.</returns>
	/// <exception cref="TimeoutException">Thrown when the element is not found before the budget runs out.</exception>
	public AppiumElement FindElement(string automationId) => FindElement(automationId, null);

	/// <summary>
	/// Waits for an element with the given AutomationId to be visible, optionally verifying an
	/// additional condition.
	/// </summary>
	/// <param name="automationId">The AutomationId of the element.</param>
	/// <param name="condition">
	/// Optional tuple of (predicate, messageFactory). The predicate is evaluated once the element is
	/// found; if it returns false, polling continues. On timeout, messageFactory receives the last
	/// element seen (or null if never found) and should return a description of what failed.
	/// </param>
	/// <returns>The found element.</returns>
	/// <exception cref="TimeoutException">
	/// Thrown when the element is not found before the budget runs out, or when a
	/// <paramref name="condition"/> is supplied and its predicate never returns true.
	/// </exception>
	private AppiumElement FindElement(
		string automationId,
		(Func<AppiumElement, bool> check, Func<AppiumElement?, string> message)? condition
	)
	{
		var wait = new WebDriverWait(App, WaitBudget);
		wait.IgnoreExceptionTypes(typeof(NoSuchElementException), typeof(StaleElementReferenceException));
		AppiumElement? lastElement = null;

		return Measured(
			WaitKind.Element,
			() =>
			{
				try
				{
					return wait.Until(
						_ =>
						{
							var element = FindElementNow(automationId);

							if (condition is not { } c || c.check(element))
							{
								return element;
							}

							lastElement = element;
							return null;
						},
						cancellationToken
					);
				}
				catch (WebDriverTimeoutException) when (condition is { } c && lastElement is not null)
				{
					throw new TimeoutException(
						$"Element '{automationId}' {c.message(lastElement)} after {WaitBudget.TotalSeconds}s"
					);
				}
				catch (WebDriverTimeoutException)
				{
					throw new TimeoutException($"Element '{automationId}' not found after {WaitBudget.TotalSeconds}s.");
				}
			}
		);
	}

	/// <summary>
	/// Locates an element by AutomationId once, without waiting. Tries resource-id first, then falls
	/// back to content-desc (accessibility ID): on Android, MAUI maps AutomationId to resource-id for
	/// most elements, but Shell.ItemTemplate bindings map to content-desc instead. Every lookup goes
	/// through here so none of them sees only half the elements, and each is one round trip in the
	/// timing report whether or not the element was there.
	/// </summary>
	/// <param name="automationId">The AutomationId of the element.</param>
	/// <returns>The found element.</returns>
	/// <exception cref="NoSuchElementException">Thrown when neither locator matches.</exception>
	private AppiumElement FindElementNow(string automationId)
	{
		var stopwatch = Stopwatch.StartNew();
		try
		{
			try
			{
				return (AppiumElement)App.FindElement(MobileBy.Id(automationId));
			}
			catch (NoSuchElementException)
			{
				return (AppiumElement)App.FindElement(MobileBy.AccessibilityId(automationId));
			}
		}
		finally
		{
			timings.RecordLookup(stopwatch.Elapsed);
		}
	}

	/// <summary>
	/// Waits for an element with the given AutomationId to be visible and contain one of the
	/// expected text values (case-insensitive), within the wait budget.
	/// </summary>
	/// <param name="automationId">The AutomationId of the element.</param>
	/// <param name="expectedTexts">One or more text values the element may contain (any match succeeds).</param>
	/// <returns>The found element.</returns>
	/// <exception cref="TimeoutException">
	/// Thrown when the element is not found before the budget runs out, or is found but does not
	/// contain any of the expected texts.
	/// </exception>
	public AppiumElement FindElementWithText(string automationId, string[] expectedTexts) =>
		FindElement(
			automationId,
			(
				element => expectedTexts.Any(t => element.Text.Contains(t, StringComparison.OrdinalIgnoreCase)),
				element =>
					$"did not contain any of [{string.Join(", ", expectedTexts)}]. Actual text: '{element?.Text}'"
			)
		);

	/// <summary>Sleeps for the given duration to let UI animations / async work settle.</summary>
	/// <param name="milliseconds">How long to sleep.</param>
	/// <exception cref="OperationCanceledException">The run was interrupted.</exception>
	public void WaitForAppToSettle(int milliseconds) =>
		cancellationToken.Sleep(TimeSpan.FromMilliseconds(milliseconds));

	/// <summary>
	/// Polls screenshots until one matches the step's baseline (skipping masked regions), then
	/// compares it. A screen that is still arriving — an image that has not finished decoding, a
	/// page still transitioning — holds as still as a finished one, so stability alone stops the
	/// polling too early; the baseline is what finished looks like. Falls back to comparing the
	/// last capture once the budget runs out, so a step that really does differ still fails on its
	/// screenshot, showing what it caught. When the action ran <see cref="WaitForNotificationBanner"/>,
	/// compares only the banner, on the capture that left.
	/// </summary>
	/// <param name="action">The test action to run.</param>
	/// <param name="testStep">Identifies the step whose baseline the stable screenshot is compared against.</param>
	/// <param name="maskElementIds">AutomationIds of elements to exclude from stability polling and baseline comparison.</param>
	/// <param name="prefetchMasks"><c>true</c> to query the mask element IDs before running the
	/// test action. This is useful if the action will cause the elements to become unavailable
	/// such as showing a alert above them.</param>
	public ScreenshotComparisonResult DoActionAndCompareWithBaseline(
		Action action,
		TestStep testStep,
		string[] maskElementIds,
		bool prefetchMasks
	)
	{
		if (!prefetchMasks)
		{
			action();
		}

		var capturedArea = Config.GetCapturedArea(App, Screen);
		// Measured before the capture, not after it. A step that masks an element is usually masking
		// one that only exists while the action's work is in flight, and a screenshot is a slow round
		// trip — taking it first spends the element's whole lifetime before anyone looks for it.
		var maskElements = maskElementIds.Select(GetElementRectangle).ToArray();

		Rectangle[] MapToPixels(Rectangle[] regions, Image image) =>
			ImageHelpers.MapMaskRegions(regions, capturedArea, new(image.Width, image.Height));

		if (prefetchMasks)
		{
			action();
		}

		if (_bannerCapture is var (screen, banner))
		{
			_bannerCapture = null;
			// The screen behind the banner shows in the gaps its rounded corners leave inside its bounds.
			var inset = Config.GetNotificationBannerCornerInset(App);
			Rectangle[] bannerMasks =
			[
				.. MapToPixels(maskElements, screen),
				.. ImageHelpers.GetRegionsOutside(
					MapToPixels([Rectangle.Inflate(banner, -inset, -inset)], screen).Single(),
					new(screen.Width, screen.Height)
				),
				.. Config.GetNotificationBannerMasks(
					MapToPixels([banner], screen).Single(),
					(double)screen.Height / capturedArea.Height
				),
			];
			return screenshotManager.CompareWithBaselineAndDispose(screen, testStep, bannerMasks, true);
		}

		// A capture costs a second or two on a loaded device, so the budget buys a handful of samples,
		// not many. Only a step that never matches spends all of it.
		const int MinMsBetweenScreenshots = 300;

		// With nothing to match against, two identical captures are the only signal there is, and
		// whichever one settles is what gets offered for acceptance as the baseline.
		using var baseline = screenshotManager.TryLoadBaseline(testStep);
		var stopwatch = Stopwatch.StartNew();

		Image<Rgb24>? previousImage = null;
		var maskRegions = Array.Empty<Rectangle>();
		var elapsed = stopwatch.Elapsed;
		while (stopwatch.Elapsed < WaitBudget)
		{
			cancellationToken.ThrowIfCancellationRequested();
			var screenshot = Config.CaptureScreen(App, GetDeviceId(), Screen, false);
			if (previousImage is not null && (stopwatch.Elapsed - elapsed).TotalMilliseconds < MinMsBetweenScreenshots)
			{
				screenshot.Dispose();
				WaitForAppToSettle(100);
				continue;
			}
			elapsed = stopwatch.Elapsed;
			maskRegions = previousImage is null
				? MapToPixels([.. maskElements, .. SystemMasks], screenshot)
				: maskRegions;

			var isStill =
				previousImage is not null && ImageHelpers.AreImagesEqual(screenshot, previousImage, maskRegions);
			// A capture that would replace its baseline has to be still: the baseline's stored masks can hide part
			// of the screen that is still changing, such as a status bar fading back in.
			var done = baseline is not null
				? baseline.Matches(screenshot, maskRegions)
					&& (isStill || !screenshotManager.ReplacesMatchedBaseline(baseline.StoredMasks, maskRegions))
				: isStill;

			if (done)
			{
				timings.RecordWait(WaitKind.Screen, stopwatch.Elapsed, true);
				previousImage?.Dispose();
				return screenshotManager.CompareWithBaselineAndDispose(screenshot, testStep, maskRegions, isStill);
			}

			previousImage?.Dispose();
			previousImage = screenshot;
		}

		timings.RecordWait(WaitKind.Screen, stopwatch.Elapsed, false);
		return screenshotManager.CompareWithBaselineAndDispose(
			previousImage ?? throw new UnreachableException($"{nameof(previousImage)} is null."),
			testStep,
			maskRegions,
			false
		);
	}

	private Rectangle GetElementRectangle(string automationId)
	{
		var element = FindElement(automationId);
		return new(element.Location.X, element.Location.Y, element.Size.Width, element.Size.Height);
	}

	/// <summary>Swipes a single finger across an element, between two points given relative to its top-left corner.</summary>
	/// <param name="element">The element swiped across.</param>
	/// <param name="fromX">Where the finger goes down, from the element's left edge.</param>
	/// <param name="fromY">Where the finger goes down, from the element's top edge.</param>
	/// <param name="toX">Where the finger lifts, from the element's left edge.</param>
	/// <param name="toY">Where the finger lifts, from the element's top edge.</param>
	public void SwipeAcross(AppiumElement element, int fromX, int fromY, int toX, int toY) =>
		Config.SwipeAcross(App, element, fromX, fromY, toX, toY);

	/// <summary>Swipes left on the given scrollable element.</summary>
	public void SwipeLeft(string onElementId) => SwipeAcross(onElementId, true);

	/// <summary>Swipes right on the given scrollable element.</summary>
	public void SwipeRight(string onElementId) => SwipeAcross(onElementId, false);

	/// <summary>
	/// Finishes typing: the keyboard goes and the input is left, by the keyboard's own key where the
	/// platform has one and otherwise by the backend asking the app.
	/// </summary>
	public void DismissKeyboard()
	{
		if (!Config.DismissKeyboard(App))
		{
			Backend?.ReleaseInputFocus();
		}
	}

	/// <summary>Opens an in-app deep link via mobile: deepLink (Android) or App.OpenUrl (iOS).</summary>
	public void OpenDeepLink(string url) => Config.OpenDeepLink(App, url);

	private void SwipeAcross(string automationId, bool toLeft)
	{
		// Across the upper third of the element, to hit its scrollable area (e.g., the image of a carousel item
		// rather than the text details below).
		var element = FindElement(automationId);
		var size = element.Size;
		var y = (int)(size.Height * 0.35);
		var near = (int)(size.Width * 0.2);
		var far = (int)(size.Width * 0.8);
		SwipeAcross(element, toLeft ? far : near, y, toLeft ? near : far, y);
	}

	/// <summary>Dismisses any visible alert; no-op when none is shown.</summary>
	/// <param name="timeout">
	/// How long to give an alert to appear. Paid in full whenever none does, so this is a probe's
	/// own short timeout rather than the wait budget.
	/// </param>
	public void DismissAlertIfPresent(TimeSpan timeout)
	{
		if (Holds(IsAlertPresent, timeout))
		{
			// The system's not-responding dialog reads as an alert, but has neither button a dismissal looks for.
			if (!ClearNotRespondingDialog())
			{
				Config.DismissDefaultAlert(App.SwitchTo().Alert());
			}

			// Allow the alert dismissal animation to complete before the next action.
			WaitForAppToSettle(300);
		}
	}

	/// <summary>
	/// Clears the "not responding" dialog the system raises over the app when the app, or a part of
	/// the system such as its System UI, stops responding, so that the next journey starts on the
	/// app's own screen, and records in <see cref="HasClearedNotRespondingDialog"/> that one was cleared.
	/// </summary>
	/// <returns>Whether one was showing.</returns>
	public bool ClearNotRespondingDialog()
	{
		var cleared = Config.ClearNotRespondingDialog(App);
		HasClearedNotRespondingDialog |= cleared;
		return cleared;
	}

	/// <summary>
	/// Whether <see cref="ClearNotRespondingDialog"/> has cleared a dialog since this was last set to <c>false</c>.
	/// A journey that cleared one ran on a device that stopped responding, so whatever it reports describes the
	/// device rather than the app.
	/// </summary>
	internal bool HasClearedNotRespondingDialog { get; set; }

	/// <summary>
	/// Finds and taps a specific button within a visible alert/dialog by its label text.
	/// This is more reliable than Selenium's <c>alert.Accept()</c>/<c>alert.Dismiss()</c>,
	/// which have inconsistent platform mappings for two-button MAUI alerts.
	/// </summary>
	/// <param name="buttonLabel">The exact text of the button to tap.</param>
	public void TapAlertButton(string buttonLabel)
	{
		try
		{
			App.FindElement(Config.GetAlertButtonLocator(buttonLabel)).Click();
		}
		catch (NoSuchElementException)
		{
			throw new InvalidOperationException($"Alert button with label '{buttonLabel}' not found.");
		}

		WaitForAppToSettle(300);
	}

	/// <summary>Waits for a system alert to appear, within the wait budget.</summary>
	/// <exception cref="TimeoutException">Thrown when no alert appears before the budget runs out.</exception>
	public void WaitForAlert() => WaitUntil(WaitKind.Alert, IsAlertPresent, "No alert appeared");

	private bool IsAlertPresent()
	{
		try
		{
			_ = App.SwitchTo().Alert();
			return true;
		}
		catch (NoAlertPresentException)
		{
			return false;
		}
	}

	/// <summary>
	/// Waits until the system reports a notification banner, and then until two captures of the top of the screen
	/// taken after that are alike, so the banner has finished sliding in. Leaves the later capture for the step's
	/// baseline comparison, which then compares only the banner, and the banner's bounds for
	/// <see cref="TapNotificationBanner"/>.
	/// </summary>
	/// <exception cref="TimeoutException">
	/// Thrown when the wait budget runs out before a banner appears, or before one that appeared holds still for two
	/// captures, as when it leaves first.
	/// </exception>
	public void WaitForNotificationBanner() =>
		_ = Measured(
			WaitKind.Notification,
			() =>
			{
				PollForNotificationBanner();
				return true;
			}
		);

	private void PollForNotificationBanner()
	{
		var stopwatch = Stopwatch.StartNew();
		// The top of the screen as last captured while the system reported a banner.
		Image<Rgb24>? previous = null;
		var wasReported = false;
		try
		{
			while (stopwatch.Elapsed < WaitBudget)
			{
				cancellationToken.ThrowIfCancellationRequested();
				if (Config.FindNotificationBanner(App) is not { } banner)
				{
					previous?.Dispose();
					previous = null;
					continue;
				}

				wasReported = true;

				var screen = CaptureScreenWithSystemUi();
				var current = CropToBannerRegion(screen);
				if (previous is not null && ImageHelpers.AreImagesEqual(current, previous, []))
				{
					current.Dispose();
					_bannerCapture?.Screen.Dispose();
					_bannerCapture = (screen, banner);
					_notificationBanner = banner;
					return;
				}

				screen.Dispose();
				previous?.Dispose();
				previous = current;
			}
		}
		finally
		{
			previous?.Dispose();
		}

		throw new TimeoutException(
			wasReported
				? $"A notification banner appeared but never held still for two captures within {WaitBudget.TotalSeconds}s"
				: $"No notification banner appeared within {WaitBudget.TotalSeconds}s"
		);
	}

	/// <summary>Captures the screen with system UI drawn over the app, and logs how long the capture took.</summary>
	/// <returns>The screen.</returns>
	private Image<Rgb24> CaptureScreenWithSystemUi()
	{
		var stopwatch = Stopwatch.StartNew();
		var screen = Config.CaptureScreen(App, GetDeviceId(), Screen, true);
		WriteToLog?.Invoke($"captured the screen with system UI in {stopwatch.ElapsedMilliseconds} ms");
		return screen;
	}

	/// <summary>Copies out the rows a notification banner appears in: the top third of the screen.</summary>
	/// <param name="screen">A full-screen capture, left as it was.</param>
	/// <returns>Those rows of that capture.</returns>
	private static Image<Rgb24> CropToBannerRegion(Image<Rgb24> screen) =>
		screen.Clone(x => x.Crop(new SixLabors.ImageSharp.Rectangle(0, 0, screen.Width, screen.Height / 3)));

	/// <summary>
	/// Checks whether the app process has exited (actual crash) using Appium's queryAppState.
	/// Returns true if the app is not running; false if it's still alive.
	/// </summary>
	public bool IsAppCrashed()
	{
		try
		{
			// queryAppState returns: 0 = not installed, 1 = not running, 3 = background, 4 = foreground
			return Config.QueryAppState(App) <= 1;
		}
		catch
		{
			// If we can't query the app state, assume it crashed
			return true;
		}
	}

	/// <summary>
	/// Whether the session can still reach the device. The automation process on the device can die
	/// while the Appium server and the app are both still up, so the question has to be put to a
	/// command the device itself answers — one the server can serve alone says nothing.
	/// </summary>
	/// <returns><c>true</c> while the device still answers.</returns>
	public bool IsSessionAlive()
	{
		try
		{
			return App.PageSource.Length > 0;
		}
		catch (Exception ex) when (ex is WebDriverException or InvalidOperationException)
		{
			return false;
		}
	}

	/// <summary>
	/// Retrieves the crash log written by the app's unhandled exception handler.
	/// The app writes full exception details (including stack traces) to a crash.log
	/// file in its cache directory. On Android, falls back to logcat if the crash log
	/// file is unavailable. Returns null if no crash log exists.
	/// </summary>
	public string? CaptureDeviceCrashLog() => Config.ReadCrashLog(GetDeviceId());

	/// <summary>
	/// Clears the device's app log buffer so subsequent captures only contain entries from
	/// the current app launch. Maps to <c>adb logcat -c</c> on Android; no-op on iOS.
	/// </summary>
	public void ClearAppLogs() => Config.ClearAppLogs(GetDeviceId());

	/// <summary>Measures the band across the top of the window left out of comparisons for the status bar.</summary>
	private Rectangle GetStatusBarMask() =>
		new(0, 0, App.Manage().Window.Size.Width, Config.GetStatusBarMaskHeight(App));

	/// <summary>
	/// Measures the band across the bottom of the window left out of comparisons for the home indicator or navigation
	/// bar.
	/// </summary>
	private Rectangle GetHomeIndicatorMask()
	{
		var windowSize = App.Manage().Window.Size;
		var height = Config.GetHomeIndicatorMaskHeight(GetDeviceId());
		return new(0, windowSize.Height - height, windowSize.Width, height);
	}

	/// <summary>
	/// Sends a simulated push notification to an iOS simulator via <c>xcrun simctl push</c>.
	/// </summary>
	/// <param name="payloadFilePath">Absolute path to the APNS JSON payload file.</param>
	public void SendIosSimulatorPush(string payloadFilePath)
	{
		var result = ProcessRunner.RunWithResult(
			"xcrun",
			["simctl", "push", GetDeviceId(), Config.AppIdentifier, payloadFilePath]
		);
		if (result is null || result.ExitCode != 0)
		{
			var detail = result?.Error.Trim() ?? "no result";
			throw new InvalidOperationException(
				$"`xcrun simctl push` failed for '{payloadFilePath}' (exit {result?.ExitCode ?? -1}): {detail}"
			);
		}
	}

	/// <summary>
	/// Taps the middle of the notification banner. The banner must be visible (e.g., on the home screen
	/// after a push notification); its bounds are those <see cref="WaitForNotificationBanner"/> found, unless the app
	/// has since been relaunched, moved to another screen or tapped a banner, and otherwise those the system reports now.
	/// </summary>
	/// <exception cref="InvalidOperationException">Thrown when the system shows no banner.</exception>
	public void TapNotificationBanner()
	{
		var banner =
			_notificationBanner
			?? Config.FindNotificationBanner(App)
			?? throw new InvalidOperationException("No notification banner is showing to tap.");
		var finger = new PointerInputDevice(PointerKind.Touch, "finger");
		var sequence = new ActionSequence(finger, 0)
			.AddAction(
				finger.CreatePointerMove(
					CoordinateOrigin.Viewport,
					banner.X + (banner.Width / 2),
					banner.Y + (banner.Height / 2),
					TimeSpan.Zero
				)
			)
			.AddAction(finger.CreatePointerDown(MouseButton.Left))
			.AddAction(finger.CreatePointerUp(MouseButton.Left));
		App.PerformActions([sequence]);
		_notificationBanner = null;
	}

	/// <summary>
	/// Presses the home button on the device, backgrounding the app.
	/// </summary>
	public void PressHomeButton()
	{
		Config.PressHomeButton(App);
		WaitForAppToSettle(500);
	}
}
