namespace MobileJourneys.Expectations;

/// <summary>
/// Waits for a notification banner to appear and finish sliding in, as
/// <see cref="TestDriver.WaitForNotificationBanner"/> does.
/// </summary>
public sealed record WaitForNotification() : Expectation
{
	/// <inheritdoc/>
	public override void Verify(TestDriver driver) => driver.WaitForNotificationBanner();
}
