using System.Diagnostics;
using System.Text.Json;

namespace MobileJourneys.Framework;

/// <summary>
/// How long each of a suite's journeys took on each of its device configs in its recent runs, kept between runs in a
/// file on the machine: the durations of its last <see cref="KeptDurations"/> passes. Its members may be called from
/// any worker's thread.
/// </summary>
/// <param name="filePath">The suite's history file.</param>
/// <param name="durations">
/// The durations of the journeys' passes, oldest first, by device config name and then journey name.
/// </param>
internal sealed class JourneyDurationHistory(
	string filePath,
	Dictionary<string, Dictionary<string, List<TimeSpan>>> durations
)
{
	private const int KeptDurations = 3;

	private readonly Lock gate = new();

	/// <summary>
	/// Reads a suite's history from its file, keeping only the durations of the suite's current journeys and device
	/// configs. A missing file or one that can't be read gives no durations.
	/// </summary>
	/// <param name="filePath">The suite's history file.</param>
	/// <param name="config">The suite.</param>
	/// <returns>The history, to be added to through the run and written back with <see cref="Save"/>.</returns>
	public static JourneyDurationHistory Load(string filePath, FrameworkConfig config)
	{
		Dictionary<string, Dictionary<string, List<TimeSpan>>>? stored;
		try
		{
			using var file = File.OpenRead(filePath);
			stored = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, List<TimeSpan>>>>(file);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
		{
			stored = null;
		}

		var deviceConfigNames = config.DeviceConfigs.Select(static deviceConfig => deviceConfig.Name).ToHashSet();
		var journeyNames = config.Journeys.Select(static journey => journey.Name).ToHashSet();
		return new JourneyDurationHistory(
			filePath,
			(stored ?? [])
				.Where(byConfig => deviceConfigNames.Contains(byConfig.Key))
				.ToDictionary(
					static byConfig => byConfig.Key,
					byConfig => byConfig.Value.Where(byJourney => journeyNames.Contains(byJourney.Key)).ToDictionary()
				)
		);
	}

	/// <summary>
	/// Works out where a suite's history is kept: a folder named after the suite in the user's local application
	/// data, with any character a folder name can't hold replaced by an underscore.
	/// </summary>
	/// <param name="config">The suite.</param>
	/// <returns>The path of the suite's history file.</returns>
	public static string GetFilePath(FrameworkConfig config)
	{
		var invalid = Path.GetInvalidFileNameChars();
		return Path.Combine(
			Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
			"MobileJourneys",
			string.Concat(config.DisplayName.Select(c => invalid.Contains(c) ? '_' : c)),
			"journey-durations.json"
		);
	}

	/// <summary>
	/// Adds the duration of a journey's pass, dropping its oldest on the same device config when it would otherwise
	/// have more than <see cref="KeptDurations"/>.
	/// </summary>
	/// <param name="testCase">The journey and the device config it passed on.</param>
	/// <param name="duration">How long it took.</param>
	public void RecordPass(TestCase testCase, TimeSpan duration)
	{
		lock (gate)
		{
			if (!durations.TryGetValue(testCase.Config.Name, out var byJourney))
			{
				byJourney = [];
				durations.Add(testCase.Config.Name, byJourney);
			}

			if (!byJourney.TryGetValue(testCase.Journey.Name, out var passes))
			{
				passes = [];
				byJourney.Add(testCase.Journey.Name, passes);
			}

			passes.Add(duration);
			if (passes.Count > KeptDurations)
			{
				passes.RemoveAt(0);
			}
		}
	}

	/// <summary>
	/// Works out how long a journey is expected to take on a device config: the median of the durations of its passes.
	/// </summary>
	/// <param name="testCase">The journey and its device config.</param>
	/// <returns>The expected duration, or <c>null</c> when it has not passed on that device config.</returns>
	public TimeSpan? GetExpectedDuration(TestCase testCase)
	{
		lock (gate)
		{
			if (
				!durations.TryGetValue(testCase.Config.Name, out var byJourney)
				|| !byJourney.TryGetValue(testCase.Journey.Name, out var passes)
				|| passes.Count == 0
			)
			{
				return null;
			}

			List<TimeSpan> sorted = [.. passes.Order()];
			var middle = sorted.Count / 2;
			return sorted.Count % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
		}
	}

	/// <summary>Writes the durations to the file they were loaded from, replacing it whole.</summary>
	/// <exception cref="IOException">The file could not be written.</exception>
	/// <exception cref="UnauthorizedAccessException">The file or its folder may not be written.</exception>
	public void Save()
	{
		lock (gate)
		{
			var folder = Path.GetDirectoryName(filePath) ?? throw new UnreachableException("the history file's folder");
			_ = Directory.CreateDirectory(folder);
			var partial = filePath + ".partial";
			File.WriteAllText(partial, JsonSerializer.Serialize(durations));
			File.Move(partial, filePath, true);
		}
	}
}
