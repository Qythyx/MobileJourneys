namespace MobileJourneys.Actions;

/// <summary>
/// Moves the app to a screen of a phone that folds, and waits until it has settled there. On a phone that
/// doesn't fold, the step holding it doesn't run.
/// </summary>
/// <param name="Screen">The screen to move the app to.</param>
public sealed record SwitchScreen(FoldableScreen Screen) : JourneyAction(Screen.ToString())
{
	/// <inheritdoc/>
	public override void Execute(TestDriver driver) => driver.SwitchScreen(Screen);
}
