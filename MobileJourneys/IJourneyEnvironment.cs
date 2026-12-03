namespace MobileJourneys;

/// <summary>
/// Per-journey app state. Implementations hold whatever one journey needs arranged.
/// </summary>
public interface IJourneyEnvironment
{
	/// <summary>
	/// A short identifier shown in failure messages and step names.
	/// </summary>
	string Name { get; }

	/// <summary>
	/// The address of the backend this journey's app should talk to, handed over at launch as a
	/// process environment variable on iOS and as an intent string extra on Android, under the name
	/// <see cref="FrameworkConfig.BackendSetup.UrlVariable"/> gives. Never read when the suite has no
	/// <see cref="FrameworkConfig.Backend"/>, so it can then return an empty string.
	/// </summary>
	string BackendUrl { get; }
}
