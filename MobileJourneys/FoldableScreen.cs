namespace MobileJourneys;

/// <summary>Where a phone that folds shows the app.</summary>
public enum FoldableScreen
{
	/// <summary>The small outer screen of the closed phone.</summary>
	Outer,

	/// <summary>
	/// The large inner screen of the open phone, which the app fills; also the one screen of a phone that
	/// doesn't fold.
	/// </summary>
	Inner,

	/// <summary>
	/// The left half of the open phone's inner screen, with the Settings app on the right half. On the iPhone
	/// Duo, until Split View can be entered without a person at the simulator, the whole inner screen.
	/// </summary>
	Split,
}
