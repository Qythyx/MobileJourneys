# MobileJourneys

A .NET 10 UI-test framework for iOS and Android apps, built on [Appium](https://appium.io/). You
write tests as **journeys**: sequences of steps, each an action followed by what the screen should
then show. Every step's screenshot is compared with a stored baseline for each kind of device the
suite runs on. The tests are a plain console application that you run with `dotnet run`.

[![CI](https://github.com/Qythyx/MobileJourneys/actions/workflows/ci.yml/badge.svg)](https://github.com/Qythyx/MobileJourneys/actions/workflows/ci.yml)

## What you get

- A small model for app flows, with branches for journeys that share their first steps, written in a
  compact DSL: `Branch("Menu", Step(Tap(id), Found(a)))`.
- Built-in actions (`Tap`, `TypeText`, `SwipeLeft`/`SwipeRight`, `DismissAlert`, `DismissKeyboard`,
  `TapAlertButton`, `TapNotification`, `InvertSystemTheme`, `SetSystemFontSize`, `SwitchScreen`,
  `None`) and expectations (`Found`, `NotFound`, `FoundWithText`, `AlertFound`,
  `WaitForNotification`).
- Journeys of their own for phones that fold, which start on and switch between the outer, inner and
  split screens.
- Screenshot comparison with a per-device tolerance, and masks for elements that animate.
- A runner that starts the simulators and emulators, runs the journeys on several devices at once,
  retries what a misbehaving device broke, and shows live progress.
- A screenshot viewer in the browser for browsing every baseline, reviewing failures, accepting new
  screenshots and rerunning journeys.

## Requirements

The runner runs on macOS and needs the .NET SDK and these tools. At start-up it checks for the ones
your platforms need (for iOS, that `xcrun` and `applesimutils` run) and says how to install one that
is missing.

| Tool                                                          | Needed for      | Install                                                                                                                                            |
| ------------------------------------------------------------- | --------------- | -------------------------------------------------------------------------------------------------------------------------------------------------- |
| [Appium 2.x](https://appium.io/)                              | Every run       | `npm install -g appium@2` (with `node` and `npm` on the `PATH`)                                                                                    |
| Xcode, with the iOS simulator runtime your device configs use | iOS devices     | Install Xcode from the App Store, and add runtimes in Xcode's Settings → Components                                                                |
| [applesimutils](https://github.com/wix/AppleSimulatorUtils)   | iOS devices     | `brew tap wix/brew && brew trust --formula wix/brew/applesimutils && brew install applesimutils`                                                   |
| Android SDK platform-tools (`adb`)                            | Android devices | Android Studio → SDK Manager → "Android SDK Platform-Tools", or [standalone download](https://developer.android.com/tools/releases/platform-tools) |
| `ANDROID_HOME` set to the SDK                                 | Android devices | `export ANDROID_HOME=$HOME/Library/Android/sdk` (the usual macOS path)                                                                             |

Appium also needs its drivers, which the runner doesn't check: `appium driver install xcuitest@9`
and `appium driver install uiautomator2@4`.

The framework uses ImageSharp 4, which needs a [Six Labors licence](https://sixlabors.com/pricing/)
to build: set `SixLaborsLicenseKey` to its key, or `SixLaborsLicenseFile` to a `sixlabors.lic`, as
an environment variable or an MSBuild property passed on as step 1 shows.

The simulators and Android virtual devices (AVDs) a suite names must exist; the runner starts them.

## Quick start

The tests are a console project of your own that supplies the journeys, the devices, and, if the app
needs one, a stand-in backend.

### 1. Reference the project

The framework ships as source, for example as a git submodule
(`git submodule add https://github.com/Qythyx/MobileJourneys external/MobileJourneys`):

```xml
<!-- Passes the licence on to the framework's build. -->
<ProjectReference
    Include="../../external/MobileJourneys/MobileJourneys/MobileJourneys.csproj"
    AdditionalProperties="SixLaborsLicenseFile=$(SixLaborsLicenseFile)" />
```

### 2. Describe the app's state with `IJourneyEnvironment`

Each journey starts the app in a state its environment describes, a record holding whatever your
backend needs to set that state up. `BackendUrl` is the one value handed to the app at launch, under
the name you give in step 5: on iOS as an environment variable, on Android as a launch-intent extra.

```csharp
public record MyAppEnvironment : IJourneyEnvironment
{
    public bool LoggedIn { get; init; } = true;
    public string Name { get; init; } = "Default";

    /// Filled in by your IJourneyBackend.PrepareFor once it knows the address it is serving on.
    public string ServiceUrl { get; init; } = "";

    public string BackendUrl => ServiceUrl;
}
```

The backend implements `IJourneyBackend`, whose `PrepareFor` sets up a journey's environment and
returns it with the address filled in. A new backend is created for each device connection, so keep
no state in it that outlives one. To serve HTTP, subclass `JourneyBackendHost` and use its `BaseUrl`
as the address; your backend calls `config.StartForwardingPort(deviceId, host.Port)` once the host
starts and `StopForwardingPort` when disposed (on iOS they do nothing), which is why its factory in
step 5 gets `config` and `deviceId`. An app with no backend leaves out `IJourneyBackend` and
`Backend`, and its `BackendUrl` returns `""`.

### 3. Define the device configs

Each `DeviceConfig` is a **device config**: one kind of device (its model, theme and language) that
the journeys run on.

```csharp
public static class MyAppDeviceConfigs
{
    private const string AppId = "com.example.myapp";

    public static readonly IReadOnlyList<DeviceConfig> All =
    [
        new IosDeviceConfig(
            PlatformVersion: "26.2",
            Name: "iPhone 17 Pro",
            IsLightTheme: true,
            AppLocale: CultureInfo.GetCultureInfo("en-US"),
            AppIdentifier: AppId,
            AppBinaryPath: Path.Combine(TestAssembly.RepoRoot, "src/MyApp.app"),
            ColorTolerance: 9,
            MaxDiffPixelPercentage: 0),
        new AndroidDeviceConfig(
            PlatformVersion: "15",
            Name: "Pixel 8",
            AvdName: "Pixel_8_API35",
            IsLightTheme: true,
            AppLocale: CultureInfo.GetCultureInfo("en-US"),
            AppIdentifier: AppId,
            AppBinaryPath: Path.Combine(TestAssembly.RepoRoot, "src/MyApp-Signed.apk"),
            MainActivity: null,
            ColorTolerance: 180,
            MaxDiffPixelPercentage: 0.005),
    ];
}
```

- `Name` names the device config and its screenshot folder. On iOS it is also the simulator's name,
  and when the device limit, below, gives a device config more than one device, the others run on
  new simulators of the same model and iOS version, named `<Name> · worker <N>`, which the runner
  creates and keeps; on Android, `AvdName` names the AVD.
- `AppBinaryPath` points at the app, built before a run. A MAUI APK must embed its assemblies
  (`-p:EmbedAssembliesIntoApk=true`).
- `MainActivity` is the activity the Appium session opens on; `null` means
  `<AppIdentifier>.MainActivity`, so give a MAUI app's `[Activity]` that `Name`. Each journey starts
  the app through its enabled launcher entry instead, as a tap on its home-screen icon does, and
  needs at least one enabled; with several, it starts the first the system lists.
- `AppLocale` must name a region (`en-US`, not `en`). An Android device config must describe Android
  13 or later.
- A step passes when no more than `MaxDiffPixelPercentage` percent of its pixels differ from the
  baseline by more than `ColorTolerance`, the sum of the red, green and blue differences. Android
  renders less consistently, so it usually needs a larger tolerance.
- A notification banner needs no configuration: `WaitForNotification` asks the system where the
  banner is and then waits for it to finish sliding in. Its step compares only the banner, without
  its outer edge, where the screen behind shows past the rounded corners.
- `MasksNotificationBannerAppIcon` on an iOS device config leaves the app icon out of every
  comparison of a banner capture, while its text and layout are still compared:
  `new IosDeviceConfig(...) { MasksNotificationBannerAppIcon = true }`. Set it for an app that
  switches its icon, since iOS can go on drawing the previous icon in banners for some time after a
  switch. It assumes a left-to-right layout. Android needs no such option: its notification shows
  the small icon the app picks.
- Each iOS session fixes what the simulator's status bar shows (its time, battery and signal) with
  `xcrun simctl status_bar override`, so the status bar is compared rather than masked. The outer
  screen of a phone that folds is the exception: its status bar is masked, because iOS picks black or
  white for the clock and symbols and can show either on the same screen. The override stays on the
  simulator after the run.
- `HasThreeButtonNavigation` on an Android device config switches its emulators to the Back, Home and
  Recents buttons: `new AndroidDeviceConfig(...) { HasThreeButtonNavigation = true }`. Their bar is
  then compared rather than masked, so a screenshot shows whether the app draws correctly behind it.
  Without it, the emulators are switched to gesture navigation.
- `WaitBudget` is how long each wait for the app may take.
- `IsFoldable` marks a phone that folds, whose devices run journeys of their own; see
  [Foldables](#foldables).

The number of devices comes from `FrameworkConfig`'s `DeviceLimit`, set in step 5: how many
simulators and emulators may run at once, shared between the device configs a run selects.
[When devices are started](#when-devices-are-started) says how the runner shares them. Measure the
limit on the machine that runs the journeys: time a full run at a few values and pick the fastest at
which no device is lost to a frozen app. The runner loses a device when it gives up on it, because
the device won't start or can't host the app, or its session or the app keeps failing after the
retries the runner makes. Its device config can then get one fresh device in its place; after a
second loss it gets no more, and its remaining journeys go to its other devices, or are reported
skipped if it has none. Each device is driven by a worker, numbered within its device config; the
run shows a lost device as lost with its worker's number, and the fresh device that replaces it
takes that number.

### 4. Write journeys

A journey has an environment, the expectations for the first screen, and its steps. Each is declared
with `Definition`:

```csharp
using static MobileJourneys.Dsl;

public static class Journeys
{
    private static readonly JourneyDefinition Login = Definition(
        new MyAppEnvironment { LoggedIn = false },
        [Found("LoginButton")],
        [
            Step(Tap("LoginButton"), Found("EmailField")),
            Step(TypeText("EmailField", "test@example.com")),
            Step(Tap("SubmitButton"), Found("HomeScreen")),
        ],
        []); // no branches: one journey

    public static IReadOnlyList<JourneyDefinition> All => [Login /*, …*/];
}
```

An element ID such as `"LoginButton"` is the iOS accessibility identifier or Android resource id,
which MAUI's `AutomationId` sets. To mask elements that change between runs, list their IDs after
the expectations: `Step(action, [expect], [maskIds])`. The doc comments in `Dsl` describe the other
forms.

Journeys that share their first steps are written as one definition with branches. Each childless
`Branch` is one journey, and a shared step has one baseline, in its branch's folder.

```csharp
private static readonly JourneyDefinition Home = Definition(
    new MyAppEnvironment { LoggedIn = true },
    [Found("HomeScreen")],
    [], // steps every journey in the definition runs before its branches
    [
        Branch(
            "Menu",
            [Step(Tap("MenuButton"), Found("AboutItem"))],
            [
                Branch("About", Step(Tap("AboutItem"), Found("AboutPage"))),
                Branch("Settings", Step(Tap("SettingsItem"), Found("SettingsPage"))),
            ]),
    ]);

public static IReadOnlyList<JourneyDefinition> All => [Login, Home]; // replaces All above
```

A journey is named after its field, or, in a definition with branches, after its childless `Branch`;
names must be unique.

`Definition` declares journeys for phones that don't fold. Journeys for a phone that folds are
declared with `FoldableDefinition`, which [Foldables](#foldables) describes.

### 5. Write `Program.Main`

```csharp
internal static class Program
{
    public static Task<int> Main(string[] args) =>
        SuiteRunner.RunAsync(
            new FrameworkConfig(
                "MyApp UI Tests",
                MyAppDeviceConfigs.All,
                Journeys.All,
                4 // the device limit
            )
            {
                // Leave Backend out if the app needs no stand-in backend.
                Backend = new(
                    (config, deviceId) => new MyAppBackend(config, deviceId), // your IJourneyBackend
                    "BackendUrl"), // the name the app reads BackendUrl under
            },
            args
        );
}
```

Each device config's journeys run on its devices, one Appium session per device at a time. To put a
device into a state the app keeps across launches before any journey runs on it, set
`PrepareDevice = driver => …` beside `Backend`: it runs once for each session, after the backend is
attached and before the session's first journey, and again on a session that replaces one that died.

The exit code is 0 when all journeys passed, 1 when any failed and 2 for a bad command line.

### 6. Set up the project file

```xml
<PropertyGroup>
    <OutputType>Exe</OutputType>
    <!-- Keeps the slow journeys out of `dotnet test`; run them with `dotnet run`. -->
    <IsTestProject>false</IsTestProject>
    <IsTestingPlatformApplication>false</IsTestingPlatformApplication>
</PropertyGroup>
<ItemGroup>
    <!-- Required: lets TestAssembly find ProjectDir and RepoRoot. -->
    <AssemblyMetadata Include="ProjectDir" Value="$(MSBuildProjectDirectory)" />
    <AssemblyMetadata Include="RepoRoot" Value="$(RepoRoot)" />
</ItemGroup>
```

Define `RepoRoot` in your repository's root `Directory.Build.props`:
`<PropertyGroup><RepoRoot>$(MSBuildThisFileDirectory)</RepoRoot></PropertyGroup>`.

## Running

```bash
# No arguments: choose what to do from a menu
dotnet run --project test/MyApp.UITests

# Every journey for every device config
dotnet run --project test/MyApp.UITests -- --run

# Named journeys, for every device config
dotnet run --project test/MyApp.UITests -- --run --journey Login --journey Logout

# One journey for one device config: --filter matches part of "{device config}.{journey}"
dotnet run --project test/MyApp.UITests -- --run --journey Login --filter "iPhone 17 Pro"

# Only the journeys that failed last time
dotnet run --project test/MyApp.UITests -- --run --rerun

# Replace each baseline stored with other masks than the step uses now with the screenshot that
# matches it, once the screen has stopped changing, so a mask that has shrunk reaches the baseline;
# the new baseline shows in git as a changed file, and a screenshot that differs is left for review
dotnet run --project test/MyApp.UITests -- --run --refresh-baselines

# List or delete screenshots no journey uses any more (listing exits with 1 if it finds any)
dotnet run --project test/MyApp.UITests -- --list-extraneous
dotnet run --project test/MyApp.UITests -- --delete-extraneous

# Review the screenshots in the browser
dotnet run --project test/MyApp.UITests -- --review

# Every flag
dotnet run --project test/MyApp.UITests -- --help
```

Only `--run` starts a run; the other selection flags narrow it. At a terminal the runner shows live
progress per device config; with its output redirected, as in CI, it prints one line per step.

### When devices are started

The runner decides whether to start a device at the start of a run and each time a device is shut
down or lost. A device config with journeys waiting and no device gets one first. Otherwise a
further device goes to the device config expected to finish last, and only when the runner expects
that device to let the device config finish sooner. It judges this from each journey's recent
passing times, meaning how long the journey took when it passed, not counting its device's start,
and from the slowest start a device of that device config has had so far in this run. A journey with
no recorded passing time counts as the average of its device config's recorded ones, or of the run's
when its device config has none.

Start times are measured afresh in each run, so until a device config's first device is ready, a
further device is assumed to take no time to start, and the first decisions of a run weigh only how
the journeys' times divide between the devices. Another device doesn't help a device config whose
finish is set by one long journey, and when the device config expected to finish last isn't helped,
no other device config gets a further device either. One of the devices the limit allows can
therefore go unused, even while journeys wait, until the next device is shut down, when the runner
decides again: a device that can't bring the finish sooner only costs its start and loads the
machine. A device is shut down once no journey is left for it, which lets another start. When none
of the run's journeys has a recorded passing time, from an earlier run or this one, a device config
gets further devices while it has more journeys waiting than devices.

The recent passing times of each journey on each device config are kept between runs in
`~/Library/Application Support/MobileJourneys/<display name>/journey-durations.json`, where
`<display name>` is the first argument to `FrameworkConfig` in step 5, such as `MyApp UI Tests`,
with any character a folder name can't hold replaced by an underscore. Delete the file to start
again from no times.

### The run log

Every run writes `run.log`, which holds every step's outcome and every failure with its full error,
to `MobileJourneys/runs/<date>-<time>-<process id>/` under the system's temporary directory, and
prints that path. Appium's `appium.log` is beside it.

The log also shows how the runner used its devices: why it started each device or decided against
one, with the estimates or the rule behind the decision; how many journeys each worker ran and how
long its device took to start, against the start the runner expected, where it had one; and, for
each journey, its expected length, where it had one, beside the time it took.

## Screenshots

Baselines are stored under
`<test project>/Screenshots/<device config name>/<journey or branch path>/<NN> <step>.png`.

A step with no baseline fails and keeps its screenshot as `.new` until you accept it in the viewer.
A baseline keeps the masks it was captured with, and every comparison leaves those out as well as
the step's current ones, so an area no longer masked stays left out until the baseline is replaced,
as `--refresh-baselines` does. A failing step leaves these files beside its baseline, and the next
passing run deletes them:

| File                                           | What it is                                           |
| ---------------------------------------------- | ---------------------------------------------------- |
| `<step> [<journey>].new.png`                   | The screenshot taken, when it differed or was new    |
| `<step> [<journey>]_diff_<pct>%_<count>px.png` | The differing pixels highlighted                     |
| `<step> [<journey>]_FAIL_<why>.png`            | The screen when the step threw, with the error in it |
| `<step> [<journey>].ERROR.txt`                 | The error, when no screenshot could be taken         |
| `<step> [<journey>].CRASH.txt`                 | The device's crash log, when the app crashed         |

Commit the baselines and `viewer/`, and ignore the failure files in `Screenshots/.gitignore`:
`*.new.png`, `*_diff_*.png`, `*_FAIL_*.png`, `*.ERROR.txt` and `*.CRASH.txt`.

## Screenshot viewer

Every run writes a viewer to `Screenshots/viewer/`. Opened from disk, `index.html` shows every
journey's screenshots, marking failures, new screenshots and files no journey uses.

Run with `--review` to serve the viewer locally, where you can also act on what it shows:

- Accept a new screenshot as the baseline, or discard it, or accept every one for a device config at
  once.
- Delete the files no journey uses.
- Rerun a journey, or every journey a search matches by name or by step, for one device config, for
  every device config or for those where it failed.

Press `?` in the page for its keyboard shortcuts.

## Foldables

A device config describes a phone that folds when it sets `IsFoldable`:
`new AndroidDeviceConfig(...) { IsFoldable = true }`. On Android that is an emulator of a phone that
folds, such as a Pixel Fold; on iOS it is the iPhone Duo simulator, the only one the framework
supports, because it reads the Duo's inner screen width to tell which screen the app is on. The app
can be on any of the phone's three screens, which `FoldableScreen` names: `Outer`, the small screen
of the closed phone; `Inner`, the large screen of the open phone, which the app fills; and `Split`,
the left half of the inner screen, with the Settings app on the right half.

Journeys for a phone that folds are declared with `FoldableDefinition`, which takes the screen each
of its journeys starts on, then the environment, the expectations for the first screen, the steps
and the branches. Unlike `Definition`, it has no form that masks elements in the first screenshot. A
`SwitchScreen` step moves the app to another screen and returns once it has settled there, so the
step's expectations and screenshot see the new screen. Foldable definitions go in the same list as
the other journey definitions:

```csharp
private static readonly FoldableJourneyDefinition HomeFromOuter = FoldableDefinition(
    FoldableScreen.Outer,
    new MyAppEnvironment { LoggedIn = true },
    [Found("HomeScreen")],
    [
        Step(SwitchScreen(FoldableScreen.Inner), Found("HomeScreen")),
        Step(SwitchScreen(FoldableScreen.Split), Found("HomeScreen")),
    ],
    []);

public static IReadOnlyList<JourneyDefinition> All => [Login, Home, HomeFromOuter];
```

Before each journey, the runner takes the app off the split screen if it is there, then folds or
opens the phone if that doesn't match the journey's starting screen, and only then launches the app,
since an app may lay itself out for the screen it starts on. For a journey that starts on the split
screen, the app is launched on the inner screen, which is split once the expectations for the first
screen hold and the screen has stopped changing. Those expectations are checked again after the
split, so they must hold on both screens.

Each journey runs only on its kind of phone: one from `FoldableDefinition` only on the device
configs that set `IsFoldable`, and one from `Definition` only on the others. The screenshot viewer
likewise shows each device config only its own journeys. On a phone that doesn't fold, a
`SwitchScreen` step is skipped, its expectations included: it has no number and no screenshot, and
the steps after it are numbered on from the step before it.

A branch with switch steps can therefore be shared between a foldable journey and an ordinary one.
Journey names must be unique, so one `Branch` can't end two journeys; build the branch in a method
that takes its name, and call it once for each definition:

```csharp
private static Branch Settings(string name) => Branch(
    name,
    Step(Tap("SettingsItem"), Found("SettingsPage")),
    Step(SwitchScreen(FoldableScreen.Outer), Found("SettingsPage")));

private static readonly JourneyDefinition Account = Definition(
    new MyAppEnvironment { LoggedIn = true },
    [Found("HomeScreen")],
    [],
    [Settings("AccountSettings")]);

private static readonly FoldableJourneyDefinition FoldedAccount = FoldableDefinition(
    FoldableScreen.Inner,
    new MyAppEnvironment { LoggedIn = true },
    [Found("HomeScreen")],
    [],
    [Settings("FoldedAccountSettings")]);
```

A suite whose device configs include one that folds but whose journeys include none from
`FoldableDefinition`, or the other way round, stops before any device starts, because that device
config or those journeys would run nothing.

On the split screen, an Android phone such as the Pixel Fold shows the app on the left half beside
Settings, and screenshots and element positions come from the app's half alone. The iPhone Duo can't
do that yet: nothing found so far enters Split View without a person at the simulator, so a switch
to the split screen only opens the phone and leaves the app filling the inner screen, and the Duo's
split-screen baselines show the whole inner screen. Once Split View can be entered, only that switch
changes, and those baselines are recorded again.

Apple provides no command to fold a simulator, so when a run selects an iOS device config that
folds, the runner first builds a small fold helper, adapted from
[devicehubctl](https://github.com/ChrisThoma/devicehubctl) under its MIT licence (see
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)). It is built for Apple silicon Macs with the iOS
simulator SDK of the Xcode that runs the simulators, and kept in `MobileJourneys/tools/` under the
system's temporary directory. It is rebuilt when the framework's copy of its source or entitlements
changes or the binary is missing, but not when Xcode changes; delete it from that folder to force a
rebuild, such as after changing Xcode. If it can't be built, the run stops before any device starts
and says why.

## Custom actions and expectations

Subclass `JourneyAction` and override `Execute(TestDriver)`, or `Expectation` and override
`Verify(TestDriver)`. The `TestDriver` finds elements, taps, types, handles alerts and takes
screenshots. On Android, `AndroidDeviceConfig.ListEnabledLauncherEntries` lists the app's enabled
launcher entries, for an expectation that checks which icon the launcher shows. Overriding `Name`
gives a wrapper the baseline filename of the action it wraps:

```csharp
public sealed record TapLocalizedAlert(string English, string Japanese) : JourneyAction(English)
{
    public override string Name => nameof(TapAlertButton); // baseline says "TapAlertButton …"
    public override void Execute(TestDriver driver) =>
        new TapAlertButton(driver.Config.AppLocale.TwoLetterISOLanguageName == "ja" ? Japanese : English)
            .Execute(driver);
}
```

Give them factory methods in a static class of your own, imported with a second `using static`, so
your journeys read the same whether a step uses a built-in type or one of yours:

```csharp
public static class AppDsl
{
    public static TapLocalizedAlert TapLocalizedAlert(string english, string japanese) =>
        new(english, japanese);
}

// In the journeys file:
using static MobileJourneys.Dsl;
using static MyApp.UITests.AppDsl;
```

## Troubleshooting

- **Android sessions keep dying.** Something is stopping the adb server, such as the VS Code .NET
  MAUI extension whenever an emulator starts or stops, or a tool with a different adb version from
  `ANDROID_HOME`'s. Disable the extension or quit VS Code during a run.
- **A simulator or emulator you started closes.** A run shuts down every running device of the
  device configs it selects when it starts, and its own devices as it ends, so don't use one of them
  by hand during a run. If one won't shut down in time, the run skips that device config and says
  why; shut it down by hand and run again.

## Development

The unit tests (`MobileJourneys.Tests`) need no simulators:

```bash
dotnet test
./scripts/coverage.sh   # the tests with an HTML coverage report, opened on macOS
```

Versions come from git tags, which CI creates from
[Conventional Commits](https://www.conventionalcommits.org/) on each push to `main`; see
[CLAUDE.md](CLAUDE.md).
