namespace MobileJourneys;

/// <summary>
/// Configuration the consumer test executable passes into the framework. The framework
/// reads journeys, device configs, and IDE-display strings from this record — no globals
/// or static lookups.
/// </summary>
/// <param name="DisplayName">Shown in the runner header (e.g., "Beerbox UI Tests").</param>
/// <param name="DeviceConfigs">The device configs the suite runs against.</param>
/// <param name="JourneyDefinitions">The roots of the suite's journeys, flattened into <see cref="Journeys"/>.</param>
/// <param name="DeviceLimit">
/// How many simulators and emulators a run may have running at once, shared between the device configs it uses.
/// </param>
public sealed record FrameworkConfig(
	string DisplayName,
	IReadOnlyList<DeviceConfig> DeviceConfigs,
	IReadOnlyList<JourneyDefinition> JourneyDefinitions,
	int DeviceLimit
)
{
	/// <summary>
	/// How many simulators and emulators a run may have running at once. Validated at construction to be at
	/// least 1.
	/// </summary>
	public int DeviceLimit { get; } =
		DeviceLimit >= 1
			? DeviceLimit
			: throw new ArgumentOutOfRangeException(nameof(DeviceLimit), DeviceLimit, "Must be at least 1.");

	/// <summary>
	/// The journeys flattened from <see cref="JourneyDefinitions"/>, in the order they run: longest first, so
	/// that a long one is never picked up last and left running alone while the device config's other
	/// devices sit idle. Journeys with the same number of steps keep the order they were given in.
	/// Validated at construction to have distinct names — journey names key test identity,
	/// artifact attribution, and the screenshot folder layout — and, when one of the device configs describes a
	/// phone that folds, to include a journey of a <see cref="FoldableJourneyDefinition"/>, and, when one of the
	/// journeys comes from a <see cref="FoldableJourneyDefinition"/>, to include a device config whose phone folds.
	/// </summary>
	public IReadOnlyList<Journey> Journeys { get; } =
	[
		.. EnsureFoldablesHaveJourneys(
				EnsureDistinct(
					[.. JourneyDefinitions.SelectMany(static definition => definition.Flatten())],
					static journey => journey.Name,
					"Journey names must be unique",
					nameof(JourneyDefinitions)
				),
				nameof(JourneyDefinitions),
				DeviceConfigs,
				nameof(DeviceConfigs)
			)
			.OrderByDescending(static journey => journey.Steps.Length),
	];

	/// <summary>
	/// The device configs the suite runs against. Validated at construction so that no two device configs share
	/// a <see cref="DeviceConfig.Name"/> or a device.
	/// </summary>
	public IReadOnlyList<DeviceConfig> DeviceConfigs { get; } =
		EnsureDistinct(
			EnsureDistinct(
				DeviceConfigs,
				static config => config.Name,
				"Each device config needs a name of its own",
				nameof(DeviceConfigs)
			),
			static config => config.DeviceKey,
			"Each device config needs devices of its own, because device configs' devices can run at the same time",
			nameof(DeviceConfigs)
		);

	/// <summary>
	/// Optional storage backend for screenshots and journey artifacts. Defaults to a
	/// <see cref="FilesystemScreenshotStorage"/> rooted at the consumer test project's
	/// <c>Screenshots/</c> directory when <c>null</c>.
	/// </summary>
	public ScreenshotStorage Storage { get; init; } = FilesystemScreenshotStorage.Default();

	/// <summary>
	/// The stand-in backend this suite's app talks to, or <c>null</c> for an app that needs none.
	/// </summary>
	public BackendSetup? Backend { get; init; }

	/// <summary>
	/// Prepares a device for the suite's journeys through a session on it, or <c>null</c> when the suite needs
	/// nothing prepared. Called once for each session, including one that replaces a session that died, after the
	/// session's backend is attached and before its first journey. Like the framework's own preparation of the
	/// device, an exception it throws ends the worker and is reported as a fault of the run.
	/// </summary>
	public Action<TestDriver>? PrepareDevice { get; init; }

	/// <summary>
	/// How to create the backend, and the name the app reads its address under. One value rather than
	/// two, so a suite cannot declare a backend and then launch the app under a name it does not read
	/// — which leaves the app waiting on a backend it never finds, with nothing to say so.
	/// </summary>
	/// <param name="Create">
	/// Builds the backend for one Appium session, given the device config and the id of the device the session
	/// runs on. Called once for each session, including one that replaces a session that died on the
	/// same device, after the dead session's backend has been disposed.
	/// </param>
	/// <param name="UrlVariable">
	/// The name <see cref="IJourneyEnvironment.BackendUrl"/> arrives under. Named by the consumer,
	/// because the app reading it cannot reference this assembly.
	/// </param>
	public sealed record BackendSetup(Func<DeviceConfig, string, IJourneyBackend> Create, string UrlVariable);

	/// <summary>
	/// Finds the device config named by its <see cref="DeviceConfig.Name"/>, which is how a
	/// device config is named by anything outside this process — a page's request, a runner's event.
	/// </summary>
	/// <param name="name">The name to look for.</param>
	/// <returns>The device config, or <c>null</c> when the suite has none of that name.</returns>
	public DeviceConfig? FindDeviceConfig(string? name) => DeviceConfigs.FirstOrDefault(config => config.Name == name);

	/// <summary>
	/// Finds screenshot files no journey references — see <see cref="ScreenshotStorage.FindExtraneous"/>.
	/// </summary>
	/// <param name="deleteExtraneous">When <c>true</c>, deletes the extraneous files after collecting them.</param>
	public List<string> FindExtraneous(bool deleteExtraneous) => Storage.FindExtraneous(this, deleteExtraneous);

	private static IReadOnlyList<T> EnsureDistinct<T>(
		IReadOnlyList<T> items,
		Func<T, string> keyOf,
		string rule,
		string paramName
	)
	{
		List<string> duplicates =
		[
			.. items.GroupBy(keyOf).Where(static group => group.Count() > 1).Select(static group => group.Key),
		];
		return duplicates.Count == 0
			? items
			: throw new ArgumentException($"{rule}; duplicates: {string.Join(", ", duplicates)}.", paramName);
	}

	private static IReadOnlyList<Journey> EnsureFoldablesHaveJourneys(
		IReadOnlyList<Journey> journeys,
		string journeysParamName,
		IReadOnlyList<DeviceConfig> deviceConfigs,
		string deviceConfigsParamName
	)
	{
		var foldableConfig = deviceConfigs.FirstOrDefault(static config => config.IsFoldable);
		var foldableJourney = journeys.FirstOrDefault(static journey => journey.RunsOn(true));
		return foldableConfig is not null && foldableJourney is null
				? throw new ArgumentException(
					$"Device config '{foldableConfig.Name}' describes a phone that folds, but no journey comes from a FoldableJourneyDefinition, so its devices would run nothing. Add a FoldableDefinition, or clear IsFoldable.",
					deviceConfigsParamName
				)
			: foldableJourney is not null && foldableConfig is null
				? throw new ArgumentException(
					$"Journey '{foldableJourney.Name}' comes from a FoldableJourneyDefinition, but no device config sets IsFoldable, so it would never run. Add a device config that folds, or build it with Definition.",
					journeysParamName
				)
			: journeys;
	}
}
