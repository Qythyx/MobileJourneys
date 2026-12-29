using System.Globalization;
using System.Net;
using System.Net.Sockets;
using MobileJourneys.Framework;
using OpenQA.Selenium;
using OpenQA.Selenium.Appium;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Rectangle = System.Drawing.Rectangle;

namespace MobileJourneys;

/// <summary>
/// A kind of simulator or emulator the test suite runs against, and how to start and set it up. Concrete subclasses are
/// <see cref="IosDeviceConfig"/> and <see cref="AndroidDeviceConfig"/>; consumers
/// build the instances they need, each with the system theme and app locale its devices run in.
/// </summary>
/// <param name="PlatformVersion">The OS version, e.g., "26.2" for iOS, "15" for Android.</param>
/// <param name="Name">
/// Names the device config: unique within the suite, and the name of its screenshot folder. On iOS it is also the
/// simulator's name.
/// </param>
/// <param name="IsLightTheme">When <c>true</c>, the system theme is forced to light before each journey.</param>
/// <param name="AppLocale">
/// The locale the framework launches the app in on this device config's devices: its language and region, such as
/// ja-JP. The device's own locale is left alone. A culture with no region is rejected, because the date and number
/// formats would then be left to each platform's defaults rather than fixed by the device config.
/// </param>
/// <param name="AppIdentifier">Bundle ID (iOS) or package name (Android), e.g., "jp.beercats.beerbox".</param>
/// <param name="AppBinaryPath">Absolute path to the .app bundle (iOS) or signed .apk (Android).</param>
public abstract record DeviceConfig(
	string PlatformVersion,
	string Name,
	bool IsLightTheme,
	CultureInfo AppLocale,
	string AppIdentifier,
	string AppBinaryPath
)
{
	internal const int SimulatorStartupTimeoutMs = 180_000;
	internal const int AppWaitDurationMs = 30_000;

	/// <summary>The uiautomator2 setting that bounds how long a lookup waits for the UI to go quiet.</summary>
	internal const string WaitForIdleSetting = "waitForIdleTimeout";

	/// <summary>
	/// How long a lookup may wait for the device to become idle. The driver's own default is 10s,
	/// which a screen holding a progress spinner never reaches — the animation is exactly what "not
	/// idle" means — so every lookup taken while one is up costs the full 10s, and a step that means
	/// to inspect an overlay outlives the overlay. Journeys wait through their own polling
	/// expectations and screenshot-stability checks, so nothing here depends on the driver's.
	/// <para/>
	/// The trade-off is staleness: a lookup that returns mid-transition hands back an element the
	/// screen is about to replace, which a step then fails on. Raising this to soften that made
	/// things worse when measured, so it stays low and the staleness is worth handling where an
	/// element is used rather than by waiting longer everywhere.
	/// </summary>
	internal const int WaitForIdleTimeoutMs = 100;

	/// <summary>The mobile platform of this device config.</summary>
	public abstract TestPlatform Platform { get; }

	/// <summary>The Appium automationName capability ("XCUITest" or "UiAutomator2").</summary>
	public abstract string AutomationName { get; }

	/// <summary>The locale the framework launches the app in on this device config's devices, such as ja-JP.</summary>
	public CultureInfo AppLocale
	{
		get;
		init => field = RequireRegion(value, nameof(AppLocale));
	} = RequireRegion(AppLocale, nameof(AppLocale));

	/// <summary>
	/// Names the devices this device config describes; two device configs with the same key would describe the same
	/// devices.
	/// </summary>
	internal virtual string DeviceKey => Name;

	/// <summary>
	/// Whether the phone this device config describes folds.
	/// </summary>
	public bool IsFoldable { get; init; }

	/// <summary>
	/// How long any one wait for the app may take on this device config's devices before its step fails: an element
	/// or alert to appear, a launch to settle, the screen to match its baseline. A wait ends as soon
	/// as it is satisfied, so only a failing step pays it.
	/// </summary>
	public TimeSpan WaitBudget
	{
		get;
		init
		{
			ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, TimeSpan.Zero, nameof(WaitBudget));
			field = value;
		}
	} = TimeSpan.FromSeconds(60);

	/// <summary>
	/// Allow small per-pixel color differences (e.g., JPEG decoding non-determinism).
	/// The number is the sum of the delta for each component, R, G, and B.
	/// </summary>
	public abstract int ColorTolerance { get; init; }

	/// <summary>
	/// Percentage of pixels permitted to exceed <see cref="ColorTolerance"/> before a step fails.
	/// A handful of pixels along a high-contrast edge can flip between near-black and near-white
	/// when the device decodes a photo at a different scale, which no colour threshold can separate
	/// from a real change; this budget absorbs them. It is a percentage rather than a count so that
	/// a regression of a given size in device-independent pixels stays equally detectable on every
	/// device — a real change scales with area, while this noise only scales with edge length.
	/// </summary>
	public abstract double MaxDiffPixelPercentage { get; init; }

	/// <inheritdoc/>
	public sealed override string ToString() => Name;

	/// <summary>
	/// Builds and starts an Appium driver bound to one of this device config's devices. The framework
	/// wraps the returned driver in a <see cref="TestDriver"/>; consumers do not call this directly.
	/// </summary>
	/// <param name="deviceId">The simulator UDID or emulator serial to open the session on.</param>
	/// <param name="appiumServerUrl">The address of the Appium server to open the session on.</param>
	internal AppiumDriver CreateAppiumDriver(string deviceId, Uri appiumServerUrl)
	{
		var options = new AppiumOptions
		{
			AutomationName = AutomationName,
			PlatformName = Platform.ToString(),
			PlatformVersion = PlatformVersion,
			DeviceName = Name,
			App = ResolveAppBinaryPath(),
		};

		options.AddAdditionalAppiumOption("udid", deviceId);
		ConfigureAppiumOptions(options);
		// 0 turns off Appium's idle timeout. When a device vanishes, UiAutomator2 4.2.9 can leave the
		// timer armed after a failed session delete. It then fires, repeats the failing clean-up
		// outside any request, and crashes the whole server. The runner ends every session itself.
		options.AddAdditionalAppiumOption("newCommandTimeout", 0);
		return CreateDriver(appiumServerUrl, options);
	}

	internal string ResolveAppBinaryPath() =>
		Path.Exists(AppBinaryPath)
			? AppBinaryPath
			: throw new FileNotFoundException(
				$"App binary not found at '{AppBinaryPath}'. "
					+ $"Build the app for the {Platform} target before running UI tests."
			);

	internal abstract void ConfigureAppiumOptions(AppiumOptions options);

	/// <summary>
	/// Builds this platform's driver, connected to the given Appium server.
	/// </summary>
	/// <param name="appiumServerUrl">The address of the Appium server to open the session on.</param>
	/// <param name="options">The session's capabilities.</param>
	internal abstract AppiumDriver CreateDriver(Uri appiumServerUrl, AppiumOptions options);

	#region App lifecycle

	/// <summary>
	/// Launches the app in <see cref="AppLocale"/>, handing it <see cref="IJourneyEnvironment.BackendUrl"/> under
	/// <paramref name="backendUrlVariable"/>.
	/// </summary>
	/// <param name="driver">The session to launch the app through.</param>
	/// <param name="environment">The environment to launch the app with.</param>
	/// <param name="backendUrlVariable">
	/// The name the app reads the backend's address under, or <c>null</c> when the suite has no backend, in which
	/// case the app is launched without an address.
	/// </param>
	internal abstract void LaunchApp(AppiumDriver driver, IJourneyEnvironment environment, string? backendUrlVariable);

	internal abstract void TerminateApp(AppiumDriver driver);

	internal abstract long QueryAppState(AppiumDriver driver);

	/// <summary>What <see cref="QueryAppState"/> returns while the app runs in the foreground.</summary>
	internal const long ForegroundAppState = 4;

	#endregion App lifecycle

	#region Driver capabilities / Appium scripting

	internal abstract string DeviceIdCapabilityName { get; }

	internal abstract void OpenDeepLink(AppiumDriver driver, string url);

	internal abstract void PressHomeButton(AppiumDriver driver);

	/// <summary>Swipes a single finger across an element, between two points given relative to its top-left corner.</summary>
	/// <param name="driver">The driver.</param>
	/// <param name="element">The element swiped across.</param>
	/// <param name="fromX">Where the finger goes down, from the element's left edge.</param>
	/// <param name="fromY">Where the finger goes down, from the element's top edge.</param>
	/// <param name="toX">Where the finger lifts, from the element's left edge.</param>
	/// <param name="toY">Where the finger lifts, from the element's top edge.</param>
	internal abstract void SwipeAcross(
		AppiumDriver driver,
		AppiumElement element,
		int fromX,
		int fromY,
		int toX,
		int toY
	);

	#endregion Driver capabilities / Appium scripting

	#region Host reachability

	/// <summary>
	/// Makes a port on this machine reachable from the device at the same port number. Does nothing
	/// where the device already shares the host's loopback; an Android emulator has one of its own,
	/// so the port has to be forwarded onto it.
	/// </summary>
	/// <param name="deviceId">The device to forward on.</param>
	/// <param name="port">The port number, the same on both sides.</param>
	public virtual void StartForwardingPort(string deviceId, int port) { }

	/// <summary>Undoes <see cref="StartForwardingPort"/>.</summary>
	/// <param name="deviceId">The device to stop forwarding on.</param>
	/// <param name="port">The port number that was forwarded.</param>
	public virtual void StopForwardingPort(string deviceId, int port) { }

	#endregion Host reachability

	#region Device readiness

	/// <summary>
	/// Shuts down every device of this device config that is running, whoever started it, and waits until they have
	/// gone.
	/// </summary>
	/// <param name="timeout">How long to wait for them to go.</param>
	/// <param name="log">The run's log, told which devices were shut down.</param>
	/// <param name="cancellationToken">Cancelled when the reader interrupts the run.</param>
	/// <exception cref="InvalidOperationException">A device did not go within <paramref name="timeout"/>.</exception>
	/// <exception cref="OperationCanceledException">The run was interrupted.</exception>
	internal abstract void StopRunningDevices(TimeSpan timeout, RunLog log, CancellationToken cancellationToken);

	/// <summary>
	/// Starts the device a worker of this device config runs on, creating it first if it does not exist, so that the
	/// automation server is handed a device that is already up and never starts one of its own.
	/// </summary>
	/// <param name="worker">
	/// The worker's 1-based index, which no other running worker of the device config holds.
	/// </param>
	/// <param name="timeout">How long to wait for the started device to become addressable.</param>
	/// <param name="reportRetry">Told why the device is being started again, ready to print.</param>
	/// <param name="log">The run's log, told how the device was brought up.</param>
	/// <param name="cancellationToken">Cancelled when the reader interrupts the run.</param>
	/// <returns>The device's id.</returns>
	/// <exception cref="InvalidOperationException">The device could not be found, created, or started.</exception>
	/// <exception cref="OperationCanceledException">The run was interrupted.</exception>
	internal abstract string StartDevice(
		int worker,
		TimeSpan timeout,
		Action<string> reportRetry,
		RunLog log,
		CancellationToken cancellationToken
	);

	/// <summary>Shuts down a device <see cref="StartDevice"/> started, once nothing drives it any more.</summary>
	/// <param name="deviceId">The device to shut down.</param>
	/// <param name="log">The run's log, told when the device could not be shut down.</param>
	internal abstract void StopDevice(string deviceId, RunLog log);

	/// <summary>
	/// Blocks until a device is far enough through boot that a session can be started against it,
	/// or until a stage of its coming up has taken longer than <paramref name="timeout"/>. Returns at
	/// once where a device reports itself attached only once it is genuinely usable.
	/// </summary>
	/// <param name="deviceId">The device to wait for.</param>
	/// <param name="timeout">
	/// How long each stage of the wait is given; a platform that waits in more than one says so on its
	/// override.
	/// </param>
	/// <param name="log">The run's log, told what is wrong with the device each time that changes during the wait.</param>
	/// <param name="cancellationToken">Cancelled when the reader interrupts the run.</param>
	/// <param name="fault">
	/// What is wrong with a device found <see cref="DeviceReadiness.Faulty"/>, ready to print;
	/// <c>null</c> for any other result.
	/// </param>
	/// <returns>How far the device got by the time the wait ended.</returns>
	/// <exception cref="OperationCanceledException">The run was interrupted.</exception>
	internal virtual DeviceReadiness WaitUntilDeviceIsReady(
		string deviceId,
		TimeSpan timeout,
		RunLog log,
		CancellationToken cancellationToken,
		out string? fault
	)
	{
		fault = null;
		return DeviceReadiness.Ready;
	}

	/// <summary>What <see cref="WaitUntilDeviceIsReady"/> found the device doing.</summary>
	internal enum DeviceReadiness
	{
		/// <summary>A session can be started against it.</summary>
		Ready = 0,

		/// <summary>It was still booting when the wait ran out.</summary>
		Booting = 1,

		/// <summary>It has booted, but no longer answers, and only <see cref="RestartDevice"/> brings it back.</summary>
		Unresponsive = 2,

		/// <summary>
		/// It answers, but when the wait ended it was still in a state that changes what screens show.
		/// <see cref="RestartDevice"/> may clear it.
		/// </summary>
		Faulty = 3,
	}

	/// <summary>
	/// Replaces a running device with a fresh boot of the same one, under the same device id. The
	/// device may be mid-boot on return; <see cref="WaitUntilDeviceIsReady"/> waits it out.
	/// </summary>
	/// <param name="deviceId">The device to restart.</param>
	/// <param name="timeout">How long to wait for the old device to go.</param>
	/// <param name="log">The run's log, told what the restart did, or why it was not done.</param>
	/// <returns>
	/// Whether a fresh boot was started: <c>false</c> when the platform cannot restart a device, when
	/// it could not tell which running device to stop, when the old device did not go within
	/// <paramref name="timeout"/>, or when the fresh boot could not be launched, in which case the old
	/// device is already gone.
	/// </returns>
	internal virtual bool RestartDevice(string deviceId, TimeSpan timeout, RunLog log) => false;

	/// <summary>
	/// Whether <see cref="RestartDevice"/> does anything on this platform. Announcing a restart that
	/// cannot happen would leave a worker reading as busy with something it is not doing.
	/// </summary>
	internal virtual bool CanRestartDevice => false;

	#endregion Device readiness

	#region Keyboard / alerts

	/// <summary>
	/// Finishes typing the way a customer does, with the keyboard's confirm key, so the app sees the
	/// input completed and the keyboard goes.
	/// </summary>
	/// <param name="driver">The session whose keyboard is up.</param>
	/// <returns>
	/// Whether the input was left as well. <c>false</c> means the keyboard is down but the input still
	/// holds focus, because the platform offers no key that leaves it.
	/// </returns>
	internal abstract bool DismissKeyboard(AppiumDriver driver);

	internal abstract void DismissDefaultAlert(IAlert alert);

	internal abstract By GetAlertButtonLocator(string buttonLabel);

	/// <summary>
	/// Clears the system's "not responding" dialog, if one is showing. The dialog is the system's
	/// verdict on a process that stopped responding, whether the app's or the system's own, rather
	/// than a screen the app drew, and it answers to the alert endpoint like any other, so a journey
	/// that meets one reports the state of the device it ran on. Does nothing on a platform whose
	/// system raises no such dialog.
	/// </summary>
	/// <param name="driver">The session to look for the dialog in.</param>
	/// <returns>Whether one was showing.</returns>
	internal virtual bool ClearNotRespondingDialog(AppiumDriver driver) => false;

	#endregion Keyboard / alerts

	#region Crash logs / device logs

	internal abstract string? ReadCrashLog(string deviceId);

	internal virtual void ClearAppLogs(string deviceId) { }

	#endregion Crash logs / device logs

	#region Screenshots / system UI

	/// <summary>Captures the screen in use.</summary>
	/// <param name="driver">The session on the device.</param>
	/// <param name="deviceId">The device to capture.</param>
	/// <param name="screen">
	/// The screen the app is on, which picks the display to capture on a phone that folds and the half of it to
	/// crop to on the split screen.
	/// </param>
	/// <param name="includesSystemUi">
	/// Whether the capture has to show system UI drawn over the app, such as a notification banner.
	/// </param>
	/// <returns>The screen, in the device's own pixels.</returns>
	internal abstract Image<Rgb24> CaptureScreen(
		AppiumDriver driver,
		string deviceId,
		FoldableScreen screen,
		bool includesSystemUi
	);

	/// <summary>Finds the part of the window that <see cref="CaptureScreen"/> captures.</summary>
	/// <param name="driver">The session on the device.</param>
	/// <param name="screen">The screen the app is on.</param>
	/// <returns>The captured area, in the window's coordinates.</returns>
	internal virtual Rectangle GetCapturedArea(AppiumDriver driver, FoldableScreen screen) =>
		new(System.Drawing.Point.Empty, driver.Manage().Window.Size);

	/// <summary>Finds the area left out of comparisons for the status bar.</summary>
	/// <param name="driver">The session on the device.</param>
	/// <param name="screen">The screen the app is on.</param>
	/// <returns>The area, in the window's coordinates; empty to leave nothing out.</returns>
	internal abstract Rectangle GetStatusBarMask(AppiumDriver driver, FoldableScreen screen);

	/// <summary>
	/// Measures the height of the band left out of comparisons at the bottom for the home indicator or navigation bar.
	/// </summary>
	/// <param name="deviceId">The device's ID.</param>
	internal abstract int GetHomeIndicatorMaskHeight(string deviceId);

	/// <summary>Finds the notification banner the system is showing, as the system itself reports it.</summary>
	/// <param name="driver">The session on the device.</param>
	/// <returns>The banner, in the window's coordinates, or <c>null</c> when none is showing.</returns>
	internal abstract Rectangle? FindNotificationBanner(AppiumDriver driver);

	/// <summary>
	/// Measures how far in from its bounds a notification banner's rounded corners no longer leave a gap, so that a
	/// rectangle moved in by this much on every side lies wholly on the banner.
	/// </summary>
	/// <param name="driver">The session on the device.</param>
	/// <returns>The distance, in the window's coordinates.</returns>
	internal abstract int GetNotificationBannerCornerInset(AppiumDriver driver);

	/// <summary>Lists the parts of a notification banner left out when a capture showing it is compared.</summary>
	/// <param name="banner">The banner, in screenshot pixels.</param>
	/// <param name="screenScale">Screenshot pixels per viewport unit.</param>
	/// <returns>The regions, in screenshot pixels.</returns>
	internal virtual Rectangle[] GetNotificationBannerMasks(Rectangle banner, double screenScale) => [];

	#endregion Screenshots / system UI

	#region System state setup

	internal abstract void SetSystemTheme(string deviceId, bool isLightTheme);

	internal abstract void SetSystemFontSize(string deviceId, SystemFontSize size);

	/// <summary>Reads which screen of a phone that folds the app is on.</summary>
	/// <param name="driver">The session on the device.</param>
	/// <param name="deviceId">The device.</param>
	internal abstract FoldableScreen ReadScreen(AppiumDriver driver, string deviceId);

	/// <summary>
	/// Moves the app on a phone that folds from one screen to another, and returns once the system has moved
	/// it: folds or unfolds the phone, and puts the app on the left half of the inner screen beside the Settings
	/// app or takes it off.
	/// </summary>
	/// <param name="driver">The session on the device.</param>
	/// <param name="deviceId">The device.</param>
	/// <param name="from">The screen the app is on.</param>
	/// <param name="to">The screen to move the app to.</param>
	internal abstract void SwitchScreen(AppiumDriver driver, string deviceId, FoldableScreen from, FoldableScreen to);

	/// <summary>Polls until a condition on one of this device config's devices holds, within the wait budget.</summary>
	/// <param name="condition">What has to become true.</param>
	/// <param name="whatNeverHappened">The failure's wording, which the budget is appended to.</param>
	/// <exception cref="TimeoutException">
	/// Thrown when the condition still does not hold when the budget runs out.
	/// </exception>
	private protected void WaitUntil(Func<bool> condition, string whatNeverHappened)
	{
		var deadline = DateTime.UtcNow + WaitBudget;
		while (!condition())
		{
			if (DateTime.UtcNow >= deadline)
			{
				throw new TimeoutException($"{whatNeverHappened} within {WaitBudget.TotalSeconds}s.");
			}

			Thread.Sleep(DevicePollInterval);
		}
	}

	private static readonly TimeSpan DevicePollInterval = TimeSpan.FromMilliseconds(100);

	internal virtual void OnBeforeTests(TestDriver driver, string deviceId) { }

	#endregion System state setup

	#region Host tools

	internal abstract void VerifyDependencies();

	/// <summary>
	/// Builds the tools this device config's devices need on the Mac. Does nothing for a device config whose devices
	/// need none.
	/// </summary>
	/// <param name="log">The run's log, told what was built.</param>
	/// <exception cref="InvalidOperationException">A tool could not be built.</exception>
	internal virtual void BuildHostTools(RunLog log) { }

	#endregion Host tools

	#region Stale process cleanup

	/// <summary>
	/// Kills helper processes an earlier run left behind, so this one starts against a clean machine.
	/// Does nothing on a platform whose helpers do not outlive the run that started them.
	/// </summary>
	internal virtual void KillStaleHelperProcesses() { }

	#endregion Stale process cleanup

	#region adb server

	/// <summary>Starts the adb server if none is running. Does nothing on a platform without adb.</summary>
	internal virtual void StartAdbServer() { }

	/// <summary>Identifies the running adb server, without starting one.</summary>
	/// <param name="log">The run's log, told why the server could not be identified.</param>
	/// <returns>The adb server's process id, or <c>null</c> on a platform without adb, or when it cannot be identified.</returns>
	internal virtual int? FindAdbServerPid(RunLog log) => null;

	/// <summary>Checks whether the adb server <see cref="FindAdbServerPid"/> identified has been stopped since.</summary>
	/// <param name="pid">What <see cref="FindAdbServerPid"/> returned.</param>
	/// <param name="log">The run's log, told when whether it was stopped cannot be told.</param>
	/// <returns>Whether it was stopped; <c>false</c> when it was not identified, or when that cannot be told.</returns>
	internal virtual bool HasAdbServerStoppedSince(int? pid, RunLog log) => false;

	#endregion adb server

	private static CultureInfo RequireRegion(CultureInfo locale, string paramName) =>
		locale.IsNeutralCulture || locale.Name.Length == 0
			? throw new ArgumentException(
				$"'{locale.Name}' names no region; pass a culture with one, such as ja-JP.",
				paramName
			)
			: locale;

	internal static int FindFreePort()
	{
		var listener = new TcpListener(IPAddress.Loopback, 0);
		listener.Start();
		var port = ((IPEndPoint)listener.LocalEndpoint).Port;
		listener.Stop();
		return port;
	}
}
