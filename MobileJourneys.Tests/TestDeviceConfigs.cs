using System.Globalization;

namespace MobileJourneys.Tests;

/// <summary>Device configs for tests whose subject does not depend on the device config's details.</summary>
internal static class TestDeviceConfigs
{
	/// <summary>An Android device config, light theme.</summary>
	public static readonly AndroidDeviceConfig Android = new(
		"15",
		"Pixel",
		"avd",
		IsLightTheme: true,
		CultureInfo.GetCultureInfo("en-US"),
		"com.example.app",
		"/path/app.apk",
		null,
		200,
		550,
		3 * 10,
		0.005
	);

	/// <summary>An iOS device config, light theme.</summary>
	public static readonly IosDeviceConfig Ios = new(
		"26.2",
		"iPhone",
		IsLightTheme: true,
		CultureInfo.GetCultureInfo("en-US"),
		"com.example.app",
		"/path/app.app",
		100,
		210,
		3 * 2,
		0.005
	);
}

/// <summary>A journey environment for tests that never launch the app.</summary>
internal sealed record TestJourneyEnvironment : IJourneyEnvironment
{
	public string Name => "Test";

	public string BackendUrl => "";
}

/// <summary>An expectation that verifies nothing.</summary>
/// <param name="Target">The element the expectation names, which becomes part of its step's name.</param>
internal sealed record TestExpectation(string? Target = null) : Expectation(Target)
{
	public override void Verify(TestDriver driver) { }
}

/// <summary>Journeys for tests whose subject does not depend on how a journey is defined.</summary>
internal static class TestJourneys
{
	/// <summary>Creates the one journey of a definition without children.</summary>
	/// <param name="name">The journey's name.</param>
	/// <param name="steps">The steps after the journey's initial screen.</param>
	internal static Journey Single(string name, params JourneyStep[] steps) =>
		new JourneyDefinition(new TestJourneyEnvironment(), [new TestExpectation("Initial")], steps, [], [], name)
			.Flatten()
			.Single();

	/// <summary>Creates the one journey of a foldable definition without children.</summary>
	/// <param name="name">The journey's name.</param>
	/// <param name="startingScreen">The screen the app is launched on.</param>
	/// <param name="steps">The steps after the journey's initial screen.</param>
	internal static Journey SingleFoldable(string name, FoldableScreen startingScreen, params JourneyStep[] steps) =>
		new FoldableJourneyDefinition(
			startingScreen,
			new TestJourneyEnvironment(),
			[new TestExpectation("Initial")],
			steps,
			[],
			[],
			name
		)
			.Flatten()
			.Single();

	/// <summary>Creates a step whose action does nothing and whose expectation verifies nothing.</summary>
	/// <param name="target">The element the step's action and expectation name.</param>
	internal static JourneyStep Step(string target) => new(new TestAction(target), [new TestExpectation(target)]);

	private sealed record TestAction(string? Target = null) : JourneyAction(Target)
	{
		public override void Execute(TestDriver driver) { }
	}
}
