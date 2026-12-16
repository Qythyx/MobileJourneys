namespace MobileJourneys;

/// <summary>Whether a device that folds is open, with the app on its large inner screen, or closed.</summary>
public enum FoldState
{
	/// <summary>Open, with the app on the inner screen; also the state of a device that does not fold.</summary>
	Unfolded = 0,

	/// <summary>Closed, with the app on the outer screen.</summary>
	Folded = 1,
}
