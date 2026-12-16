namespace MobileJourneys.Framework;

internal sealed record TestCase(DeviceConfig Config, Journey Journey)
{
	public string Uid { get; } = $"{Config}.{Journey.Name}";

	public string DisplayName { get; } = $"{Config.Name} · {Journey.Name}";
}
