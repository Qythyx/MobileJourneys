using System.Globalization;

namespace MobileJourneys.Tests;

/// <summary>Device configs for tests whose subject does not depend on the device config's details.</summary>
internal static class TestDeviceConfigs
{
	/// <summary>An Android device config on one device, light theme.</summary>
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

	/// <summary>An iOS device config on one device, light theme.</summary>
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
