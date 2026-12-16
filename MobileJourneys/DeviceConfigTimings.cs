namespace MobileJourneys;

/// <summary>What a wait is for, as the end-of-run timing report names it.</summary>
public enum WaitKind
{
	/// <summary>An element to appear, or to go.</summary>
	Element,

	/// <summary>An alert to appear.</summary>
	Alert,

	/// <summary>A freshly launched app to reach the foreground and hold still.</summary>
	Launch,

	/// <summary>The screen to match its baseline, or to hold still.</summary>
	Screen,

	/// <summary>A notification banner to appear.</summary>
	Notification,
}

/// <summary>
/// Measures how long the run spends waiting on one device config's devices: every lookup's round trip, and
/// every wait for the app to reach a state, against the budget each wait had. A wait that runs out
/// its budget is counted apart from the rest, so the longest wait that succeeded shows how close
/// the waits came to the budget rather than the budget itself.
/// </summary>
/// <remarks>Shared by the device config's workers, so every member may be called from several threads at
/// once.</remarks>
/// <param name="waitBudget">How long any one wait may take.</param>
/// <param name="clock">The clock the wall time of the device config's part of the run is measured on.</param>
public sealed class DeviceConfigTimings(TimeSpan waitBudget, TimeProvider clock)
{
	private readonly Lock gate = new();

	private readonly List<TimeSpan> lookups = [];

	private readonly List<TimeSpan> waits = [];

	private long? clockStartedAt;

	private TimeSpan elapsedBeforeLastStart;

	private TimeSpan longestWait;

	private WaitKind longestWaitKind;

	private int waitsTimedOut;

	/// <summary>How long any one wait may take.</summary>
	public TimeSpan WaitBudget { get; } = waitBudget;

	/// <summary>Records one round trip to the device asking for an element, whether or not it was there.</summary>
	/// <param name="elapsed">How long the device took to answer.</param>
	public void RecordLookup(TimeSpan elapsed)
	{
		lock (gate)
		{
			lookups.Add(elapsed);
		}
	}

	/// <summary>Records one wait for the app to reach a state.</summary>
	/// <param name="kind">What the wait was for.</param>
	/// <param name="elapsed">How long it waited.</param>
	/// <param name="succeeded"><c>false</c> when the wait ran out its budget instead.</param>
	public void RecordWait(WaitKind kind, TimeSpan elapsed, bool succeeded)
	{
		lock (gate)
		{
			if (!succeeded)
			{
				waitsTimedOut++;
			}
			else
			{
				waits.Add(elapsed);
				if (elapsed > longestWait)
				{
					longestWait = elapsed;
					longestWaitKind = kind;
				}
			}
		}
	}

	/// <summary>
	/// Starts the clock on the wall time of the device config's part of the run, as its first device starts. Does
	/// nothing while the clock is running.
	/// </summary>
	public void Start()
	{
		lock (gate)
		{
			clockStartedAt ??= clock.GetTimestamp();
		}
	}

	/// <summary>
	/// Stops the clock on the wall time of the device config's part of the run, once its last worker has finished.
	/// </summary>
	public void Finish()
	{
		lock (gate)
		{
			elapsedBeforeLastStart = Elapsed();
			clockStartedAt = null;
		}
	}

	/// <summary>Takes stock of what has been recorded so far.</summary>
	/// <returns>The figures for the device config.</returns>
	public Summary Summarize()
	{
		lock (gate)
		{
			return new Summary(
				lookups.Count,
				Median(lookups),
				lookups.Count == 0 ? TimeSpan.Zero : lookups.Max(),
				waits.Count,
				waits.Count == 0 ? TimeSpan.Zero : TimeSpan.FromTicks((long)waits.Average(static wait => wait.Ticks)),
				longestWait,
				longestWaitKind,
				waitsTimedOut,
				Elapsed()
			);
		}
	}

	/// <summary>Measures the wall time so far. Call it with <see cref="gate"/> held.</summary>
	/// <returns>The time the clock has run, including since it last started if it is running.</returns>
	private TimeSpan Elapsed() =>
		clockStartedAt is { } startedAt
			? elapsedBeforeLastStart + clock.GetElapsedTime(startedAt)
			: elapsedBeforeLastStart;

	private static TimeSpan Median(List<TimeSpan> values)
	{
		if (values.Count == 0)
		{
			return TimeSpan.Zero;
		}

		var sorted = values.Order().ToList();
		return sorted[(sorted.Count - 1) / 2];
	}

	/// <summary>The figures for a device config at one moment.</summary>
	/// <param name="Lookups">How many round trips were made.</param>
	/// <param name="LookupMedian">The typical round trip.</param>
	/// <param name="LookupMax">The slowest round trip.</param>
	/// <param name="Waits">How many waits succeeded.</param>
	/// <param name="WaitAverage">The average wait that succeeded.</param>
	/// <param name="WaitMax">The longest wait that succeeded.</param>
	/// <param name="LongestWaitKind">What the longest wait was for.</param>
	/// <param name="WaitsTimedOut">How many waits ran out their budget.</param>
	/// <param name="Elapsed">
	/// The wall time of the device config's part of the run, from its first device starting to its last worker
	/// finishing; zero when no device started.
	/// </param>
	public sealed record Summary(
		int Lookups,
		TimeSpan LookupMedian,
		TimeSpan LookupMax,
		int Waits,
		TimeSpan WaitAverage,
		TimeSpan WaitMax,
		WaitKind LongestWaitKind,
		int WaitsTimedOut,
		TimeSpan Elapsed
	);
}
