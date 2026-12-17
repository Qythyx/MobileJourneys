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
	/// <summary>
	/// A mask ID that leaves out everything below <see cref="DeviceConfig.NotificationBannerBottom"/>,
	/// so a step compares only the notification banner. It names no element; the app need not carry it.
	/// </summary>
	public const string AutomationIdBelowNotification = "ScreenBelowNotification";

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
	/// Screenshot pixels per viewport unit, measured once per screen the app is on. Positions taken off a
	/// screenshot and positions handed to a tap are in different spaces on a device that renders
	/// above 1x, so one has to be converted into the other. Measured rather than assumed per
	/// platform, since the two spaces coincide on some devices and not on others.
	/// <para/>
	/// Any comparison already made on the screen fills this in; measuring it here instead costs a
	/// capture, which a caller racing a banner that dismisses itself cannot spare.
	/// </summary>
	private double _screenScale;

	private void RecordScreenScale(int imageHeight, int windowHeight) =>
		_screenScale = (double)imageHeight / windowHeight;

	/// <summary>
	/// When set, <see cref="DoActionAndCompareWithBaseline"/> compares this capture instead of
	/// taking an Appium screenshot, and takes ownership of it. Set by
	/// <see cref="WaitForNotificationBanner"/>, so the step is compared on the very frame that
	/// showed the banner rather than on a later one it may have left.
	/// </summary>
	private Image<Rgb24>? _bannerScreenshot;

	private Image<Rgb24>? _emptyBannerRegion;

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
	/// settled. Measures again what this session measured on the screen it left: the status bar, the home
	/// indicator, the screen scale and an empty notification banner region.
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
		_screenScale = 0;
		if (_emptyBannerRegion is not null)
		{
			CaptureEmptyBannerRegion();
		}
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
			RelaunchAppOnScreen(environment, Screen);
		}
		else
		{
			Config.TerminateApp(App);
			LaunchApp(environment);
		}
	}

	private void LaunchApp(IJourneyEnvironment environment)
	{
		AdoptEnvironment(environment);
		Config.LaunchApp(App, environment, backendUrlVariable);
		WaitUntilAppIsSettled();
	}

	/// <summary>
	/// Terminates the app and launches it on a screen of a phone that folds, as <see cref="RelaunchApp"/> does:
	/// takes the app off the split screen before terminating it, folds or unfolds the phone before the launch, so
	/// the app starts on that screen, and once the app is up puts it on the split screen when that is the one
	/// asked for.
	/// </summary>
	/// <param name="environment">The environment to launch the app with.</param>
	/// <param name="screen">The screen to launch the app on.</param>
	/// <exception cref="InvalidOperationException">The device config's phone doesn't fold.</exception>
	internal void RelaunchAppOnScreen(IJourneyEnvironment environment, FoldableScreen screen)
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
		if (screen is FoldableScreen.Split)
		{
			Config.SwitchScreen(App, deviceId, launchScreen, screen);
			WaitUntilAppIsSettled();
		}

		_screen = screen;
		if (measuredScreen != screen)
		{
			RemeasureScreen();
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
	/// screenshot, showing what it caught.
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

		var windowSize = App.Manage().Window.Size;
		// Measured before the capture, not after it. A step that masks an element is usually masking
		// one that only exists while the action's work is in flight, and a screenshot is a slow round
		// trip — taking it first spends the element's whole lifetime before anyone looks for it.
		var maskElements = maskElementIds
			.Where(id => id != AutomationIdBelowNotification)
			.Select(GetElementRectangle)
			.ToArray();
		var masksBelowNotification = maskElementIds.Contains(AutomationIdBelowNotification);

		Rectangle[] MaskRegionsFor(Image image, bool showsBanner)
		{
			RecordScreenScale(image.Height, windowSize.Height);
			var scaled = ImageHelpers.ScaleMaskRegions(
				[.. maskElements.Concat(SystemMasks)],
				windowSize,
				new System.Drawing.Size(image.Width, image.Height)
			);

			// The banner's bounds are configured in the captured image's own pixels, so these regions
			// join the others only once they have been scaled into that same space.
			return
			[
				.. scaled,
				.. masksBelowNotification ? [BelowNotificationMask(image)] : Array.Empty<Rectangle>(),
				.. showsBanner ? Config.GetNotificationBannerMasks(_screenScale) : [],
			];
		}

		if (prefetchMasks)
		{
			action();
		}

		if (_bannerScreenshot is { } captured)
		{
			_bannerScreenshot = null;
			return screenshotManager.CompareWithBaselineAndDispose(captured, testStep, MaskRegionsFor(captured, true));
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
			maskRegions = previousImage is null ? MaskRegionsFor(screenshot, false) : maskRegions;

			var done = baseline is not null
				? baseline.Matches(screenshot, maskRegions)
				: previousImage is not null && ImageHelpers.AreImagesEqual(screenshot, previousImage, maskRegions);
			if (done)
			{
				timings.RecordWait(WaitKind.Screen, stopwatch.Elapsed, true);
				previousImage?.Dispose();
				return screenshotManager.CompareWithBaselineAndDispose(screenshot, testStep, maskRegions);
			}

			previousImage?.Dispose();
			previousImage = screenshot;
		}

		timings.RecordWait(WaitKind.Screen, stopwatch.Elapsed, false);
		return screenshotManager.CompareWithBaselineAndDispose(previousImage!, testStep, maskRegions);
	}

	private Rectangle GetElementRectangle(string automationId)
	{
		var element = FindElement(automationId);
		return new(element.Location.X, element.Location.Y, element.Size.Width, element.Size.Height);
	}

	/// <summary>Everything under a notification banner, in the captured image's pixels.</summary>
	/// <param name="image">The capture the region is being masked out of.</param>
	/// <returns>The region spanning the full width from the banner's bottom edge down.</returns>
	private Rectangle BelowNotificationMask(Image image) =>
		new(0, Config.NotificationBannerBottom, image.Width, image.Height - Config.NotificationBannerBottom);

	/// <summary>Performs a single-finger swipe from (startX, startY) to (endX, endY) in viewport coordinates.</summary>
	public void SwipeScreen(int startX, int startY, int endX, int endY)
	{
		var finger = new PointerInputDevice(PointerKind.Touch, "finger");
		var sequence = new ActionSequence(finger, 0);

		_ = sequence.AddAction(finger.CreatePointerMove(CoordinateOrigin.Viewport, startX, startY, TimeSpan.Zero));
		_ = sequence.AddAction(finger.CreatePointerDown(MouseButton.Left));
		_ = sequence.AddAction(
			finger.CreatePointerMove(CoordinateOrigin.Viewport, endX, endY, TimeSpan.FromMilliseconds(300))
		);
		_ = sequence.AddAction(finger.CreatePointerUp(MouseButton.Left));

		App.PerformActions([sequence]);
	}

	/// <summary>Swipes left on the given scrollable element.</summary>
	public void SwipeLeft(string onElementId) => SwipeOnElement(onElementId, "left");

	/// <summary>Swipes right on the given scrollable element.</summary>
	public void SwipeRight(string onElementId) => SwipeOnElement(onElementId, "right");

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

	private void SwipeOnElement(string automationId, string direction)
	{
		// Use a gesture-based swipe constrained to the element's bounds. This is more reliable
		// than mobile: swipeGesture/swipe which can behave inconsistently with MAUI views.
		// Target the upper third of the element to reliably hit the scrollable area (e.g., the
		// image portion of a carousel item rather than the text details below).
		var element = FindElement(automationId);
		var location = element.Location;
		var size = element.Size;
		var centerY = location.Y + (int)(size.Height * 0.35);

		int startX;
		int endX;
		if (direction == "left")
		{
			startX = location.X + (int)(size.Width * 0.8);
			endX = location.X + (int)(size.Width * 0.2);
		}
		else
		{
			startX = location.X + (int)(size.Width * 0.2);
			endX = location.X + (int)(size.Width * 0.8);
		}

		SwipeScreen(startX, centerY, endX, centerY);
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
			Config.DismissDefaultAlert(App.SwitchTo().Alert());

			// Allow the alert dismissal animation to complete before the next action.
			WaitForAppToSettle(300);
		}
	}

	/// <summary>
	/// Clears the system's "the app is not responding" dialog if the device has raised one over the
	/// app, so that the next journey starts on the app's own screen.
	/// </summary>
	/// <returns>
	/// Whether one was showing, which makes whatever the journey just reported a description of the
	/// device rather than of the app.
	/// </returns>
	public bool ClearNotRespondingDialog() => Config.ClearNotRespondingDialog(App);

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
	/// Polls until the banner's region stops changing, and keeps that as what
	/// <see cref="WaitForNotificationBanner"/> compares against.
	/// <para/>
	/// Must run before the notification is scheduled. Captured with the banner already up, it
	/// describes the banner as the background, and the wait can no longer see it.
	/// </summary>
	public void CaptureEmptyBannerRegion()
	{
		_emptyBannerRegion?.Dispose();
		_emptyBannerRegion = null;

		var stopwatch = Stopwatch.StartNew();
		var previous = CaptureBannerRegion();
		while (stopwatch.Elapsed < WaitBudget)
		{
			cancellationToken.ThrowIfCancellationRequested();
			var current = CaptureBannerRegion();
			if (ImageHelpers.AreImagesEqual(current, previous, []))
			{
				timings.RecordWait(WaitKind.Screen, stopwatch.Elapsed, true);
				previous.Dispose();
				_emptyBannerRegion = current;
				return;
			}

			previous.Dispose();
			previous = current;
		}

		// Never settled — the wait's own stability check still has to agree with whatever this is.
		timings.RecordWait(WaitKind.Screen, stopwatch.Elapsed, false);
		_emptyBannerRegion = previous;
	}

	/// <summary>
	/// Waits for a notification banner by polling the banner's region until it both differs from
	/// <see cref="CaptureEmptyBannerRegion"/>'s capture and has stopped changing — so a banner already
	/// on screen when the wait starts counts, rather than being taken for the background. Leaves the
	/// winning screenshot for the step's baseline comparison.
	/// </summary>
	/// <exception cref="InvalidOperationException">Thrown when no empty region was captured.</exception>
	/// <exception cref="TimeoutException">Thrown when no banner appears before the wait budget runs out.</exception>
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
		// Consumed here, so a second wait cannot quietly measure against an earlier step's screen.
		using var emptyRegion =
			_emptyBannerRegion
			?? throw new InvalidOperationException(
				$"{nameof(CaptureEmptyBannerRegion)} has to run before the notification is "
					+ "scheduled, so this wait has a banner-free view of the region to compare against."
			);
		_emptyBannerRegion = null;

		var stopwatch = Stopwatch.StartNew();
		var previous = CaptureBannerRegion();

		while (stopwatch.Elapsed < WaitBudget)
		{
			cancellationToken.ThrowIfCancellationRequested();
			var screen = CaptureScreenWithSystemUi();
			var current = CropToBannerRegion(screen);
			var showsBanner = !ImageHelpers.AreImagesEqual(current, emptyRegion, []);
			if (showsBanner && ImageHelpers.AreImagesEqual(current, previous, []))
			{
				previous.Dispose();
				current.Dispose();
				_bannerScreenshot?.Dispose();
				_bannerScreenshot = screen;
				return;
			}

			screen.Dispose();
			previous.Dispose();
			previous = current;
		}

		previous.Dispose();
		throw new TimeoutException(
			$"No notification banner appeared over rows {Config.NotificationBannerTop}-"
				+ $"{Config.NotificationBannerBottom} within {WaitBudget.TotalSeconds}s"
		);
	}

	/// <summary>Captures the device's screen and keeps only the rows its notification banner occupies.</summary>
	/// <returns>The banner's rows of a fresh capture.</returns>
	private Image<Rgb24> CaptureBannerRegion()
	{
		using var screen = CaptureScreenWithSystemUi();
		return CropToBannerRegion(screen);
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

	/// <summary>Copies out the rows this device config's notification banner occupies.</summary>
	/// <param name="screen">A full-screen capture, left as it was.</param>
	/// <returns>The banner's rows of that capture.</returns>
	private Image<Rgb24> CropToBannerRegion(Image<Rgb24> screen)
	{
		var top = Math.Clamp(Config.NotificationBannerTop, 0, screen.Height);
		var bottom = Math.Clamp(Config.NotificationBannerBottom, top, screen.Height);
		return screen.Clone(x => x.Crop(new SixLabors.ImageSharp.Rectangle(0, top, screen.Width, bottom - top)));
	}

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

	/// <summary>
	/// Queries the device's status bar height via the Appium driver.
	/// </summary>
	private Rectangle GetStatusBarMask() => new(0, 0, App.Manage().Window.Size.Width, Config.GetStatusBarHeight(App));

	/// <summary>
	/// Queries the device's home indicator / navigation bar height via the Appium driver.
	/// </summary>
	private Rectangle GetHomeIndicatorMask()
	{
		var windowSize = App.Manage().Window.Size;
		var height = Config.GetHomeIndicatorHeight(App);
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
	/// Taps the notification banner at the top of the screen. The banner must be visible
	/// (e.g., on the home screen after a push notification). Uses W3C Actions to tap the
	/// middle of where notification banners appear on this device.
	/// </summary>
	public void TapNotificationBanner()
	{
		var size = App.Manage().Window.Size;
		var finger = new PointerInputDevice(PointerKind.Touch, "finger");
		var bannerCenter = (Config.NotificationBannerTop + Config.NotificationBannerBottom) / 2.0;
		if (_screenScale == 0)
		{
			using var screenshot = Config.CaptureScreen(App, GetDeviceId(), Screen, false);
			RecordScreenScale(screenshot.Height, App.Manage().Window.Size.Height);
		}

		var sequence = new ActionSequence(finger, 0)
			.AddAction(
				finger.CreatePointerMove(
					CoordinateOrigin.Viewport,
					size.Width / 2,
					(int)Math.Round(bannerCenter / _screenScale),
					TimeSpan.Zero
				)
			)
			.AddAction(finger.CreatePointerDown(MouseButton.Left))
			.AddAction(finger.CreatePointerUp(MouseButton.Left));
		App.PerformActions([sequence]);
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
