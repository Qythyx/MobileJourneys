using System.Collections.Concurrent;
using System.Text.Json;

namespace MobileJourneys.Viewer;

/// <summary>
/// Builds the screenshot viewer's data manifest: the expected node tree (containers and
/// their steps), each journey's path through it, and — per device config — the baselines
/// present on disk, parsed failure artifacts, extraneous files, and each stored file's
/// version and pixel size. Emitted as a
/// JavaScript assignment so the viewer page can load it with a plain script tag from
/// both the review server and the static filesystem.
/// </summary>
internal static class ViewerManifest
{
	private static readonly JsonSerializerOptions SerializerOptions = new() { WriteIndented = true };

	/// <summary>
	/// What each file read so far holds as an image, by its <see cref="ScreenshotStorage.FileVersion"/>:
	/// null for a file that isn't a readable image.
	/// </summary>
	private static readonly ConcurrentDictionary<string, StoredImage?> StoredImages = new();

	/// <summary>Builds the manifest as a <c>window.MANIFEST = …;</c> JavaScript statement.</summary>
	/// <param name="config">Framework configuration providing the journeys, device configs, and storage.</param>
	internal static string BuildJs(FrameworkConfig config)
	{
		// Nodes in the order the journeys run in reach them, materializing ancestors that contribute no
		// steps of their own so every node's parent chain is present.
		var nodeOrder = new List<string>();
		var nodeSteps = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);

		void EnsureNode(string container)
		{
			if (nodeSteps.ContainsKey(container))
			{
				return;
			}

			var slash = container.LastIndexOf('/');
			if (slash > 0)
			{
				EnsureNode(container[..slash]);
			}

			nodeSteps[container] = new(StringComparer.Ordinal);
			nodeOrder.Add(container);
		}

		foreach (var journey in config.Journeys)
		{
			foreach (
				var (container, stepName) in journey.ExpectedStepLocations(journey.Root is FoldableJourneyDefinition)
			)
			{
				EnsureNode(container);
				_ = nodeSteps[container].Add(stepName);
			}
		}

		var nodes = nodeOrder
			.Select(path =>
			{
				var slash = path.LastIndexOf('/');
				return new
				{
					path,
					name = slash > 0 ? path[(slash + 1)..] : path,
					parent = slash > 0 ? path[..slash] : null,
					steps = nodeSteps[path].ToList(),
				};
			})
			.ToList();

		var journeys = config.Journeys.ToDictionary(
			j => j.Name,
			j => new
			{
				containers = j.Containers.ToList(),
				configs = config.DeviceConfigs.Where(c => j.RunsOn(c.IsFoldable)).Select(c => c.Name).ToList(),
			}
		);

		var files = new Dictionary<string, object>();
		foreach (var deviceConfig in config.DeviceConfigs)
		{
			var expected = new ExpectedScreenshots(config.Journeys, deviceConfig.IsFoldable);
			var baselines = new List<string>();
			var failures = new List<object>();
			var extraneous = new List<string>();
			// Maps "container/file" to the file's pixel size, which the page sizes its thumbnail box by
			// before the image loads, and to a token that changes only when the file changes, so the page
			// can build cache-busting image URLs: unchanged files keep their URL (served from the
			// browser cache with no request), a changed file gets a new URL and is refetched.
			var stored = new Dictionary<string, object>(StringComparer.Ordinal);
			// The repository commits manifest.js, so a fixed order keeps it from churning between writes.
			var storedFiles = config
				.Storage.ListStoredFiles(deviceConfig)
				.OrderBy(f => f.Container, StringComparer.Ordinal)
				.ThenBy(f => f.FileName, StringComparer.Ordinal);
			foreach (var (container, fileName) in storedFiles)
			{
				var image = ReadStoredImage(config.Storage, deviceConfig, container, fileName);
				stored[$"{container}/{fileName}"] = new
				{
					version = config.Storage.FileVersion(deviceConfig, container, fileName),
					width = image?.Width,
					height = image?.Height,
				};

				if (!expected.IsExpected(container, fileName))
				{
					extraneous.Add($"{container}/{fileName}");
					continue;
				}

				if (ArtifactNaming.IsBaseline(fileName))
				{
					baselines.Add($"{container}/{fileName}");
					continue;
				}

				if (ArtifactNaming.ParseFailureArtifact(fileName) is { } parsed)
				{
					failures.Add(
						new
						{
							container,
							file = fileName,
							step = parsed.StepName,
							journey = parsed.JourneyName,
							kind = parsed.Kind,
							percent = parsed.DiffPercent,
							pixels = parsed.DiffPixelCount,
							details = parsed.Kind switch
							{
								"fail" => ReadFailureDetails(config.Storage, deviceConfig, container, fileName),
								"error" => ReadErrorText(config.Storage, deviceConfig, container, fileName),
								_ => string.Empty,
							},
							masks = parsed.Kind == "diff"
								? ReadComparedMasks(
									config.Storage,
									new TestStep(deviceConfig, container, parsed.StepName, parsed.JourneyName)
								)
								: null,
						}
					);
				}
			}

			files[deviceConfig.Name] = new
			{
				baselines,
				failures,
				extraneous,
				stored,
			};
		}

		var manifest = new
		{
			title = config.DisplayName,
			configs = config.DeviceConfigs.Select(p => p.Name).ToList(),
			nodes,
			journeys,
			files,
		};
		return $"window.MANIFEST = {JsonSerializer.Serialize(manifest, SerializerOptions)};";
	}

	/// <summary>
	/// The regions the comparison behind a step's diff left out, which its diff image tints rather
	/// than blanks: those stored in the new capture when it was taken, with the baseline's own, as
	/// <see cref="ScreenshotManager.EffectiveMasks"/> unions them.
	/// </summary>
	/// <param name="storage">Storage to read the screenshots from.</param>
	/// <param name="testStep">The step and journey the diff belongs to.</param>
	private static object[] ReadComparedMasks(ScreenshotStorage storage, TestStep testStep) =>
		[
			.. new[] { ArtifactNaming.NewFileName(testStep), ArtifactNaming.BaselineFileName(testStep) }
				.SelectMany(file => ReadStoredImage(storage, testStep.Config, testStep.Container, file)?.Masks ?? [])
				.Select(r => new
				{
					x = r.X,
					y = r.Y,
					w = r.Width,
					h = r.Height,
				}),
		];

	/// <summary>
	/// Reads a stored file's pixel size and the mask regions stored in its PNG metadata, without
	/// decoding its pixels. Returns null if the file is missing, empty, or not a readable image.
	/// </summary>
	/// <param name="storage">Storage to read the file from.</param>
	/// <param name="config">The device config the file belongs to.</param>
	/// <param name="container">Container path holding the file.</param>
	/// <param name="fileName">The file's name.</param>
	private static StoredImage? ReadStoredImage(
		ScreenshotStorage storage,
		DeviceConfig config,
		string container,
		string fileName
	) =>
		StoredImages.GetOrAdd(
			storage.FileVersion(config, container, fileName),
			_ =>
			{
				var bytes = storage.ReadFile(config, container, fileName);
				if (bytes is null or { Length: 0 })
				{
					return null;
				}

				try
				{
					var info = SixLabors.ImageSharp.Image.Identify(bytes);
					return new(info.Width, info.Height, ImageHelpers.GetMaskMetadata(info.Metadata));
				}
				catch (SixLabors.ImageSharp.ImageFormatException)
				{
					return null;
				}
			}
		);

	/// <summary>
	/// Reads the failure text written beside a step that failed without producing a screenshot.
	/// </summary>
	/// <param name="storage">Storage to read the artifact from.</param>
	/// <param name="config">The device config the artifact belongs to.</param>
	/// <param name="container">Container path holding the artifact.</param>
	/// <param name="fileName">The error text's filename.</param>
	private static string ReadErrorText(
		ScreenshotStorage storage,
		DeviceConfig config,
		string container,
		string fileName
	) =>
		storage.ReadFile(config, container, fileName) is { } bytes
			? System.Text.Encoding.UTF8.GetString(bytes)
			: string.Empty;

	/// <summary>
	/// Reads the full failure text embedded in a FAIL screenshot's PNG metadata. Returns empty for
	/// artifacts written before the details were stored (the filename still carries a short reason)
	/// and for the zero-byte marker written on a size mismatch.
	/// </summary>
	/// <param name="storage">Storage to read the artifact from.</param>
	/// <param name="config">The device config the artifact belongs to.</param>
	/// <param name="container">Container path holding the artifact.</param>
	/// <param name="fileName">The FAIL screenshot's filename.</param>
	private static string ReadFailureDetails(
		ScreenshotStorage storage,
		DeviceConfig config,
		string container,
		string fileName
	)
	{
		var bytes = storage.ReadFile(config, container, fileName);
		if (bytes is null or { Length: 0 })
		{
			return string.Empty;
		}

		try
		{
			using var image = SixLabors.ImageSharp.Image.Load(bytes);
			return ImageHelpers.GetFailureDetails(image);
		}
		catch (SixLabors.ImageSharp.ImageFormatException)
		{
			return string.Empty;
		}
	}

	/// <summary>A stored image's pixel size and the mask regions stored in it.</summary>
	/// <param name="Width">The image's width in pixels.</param>
	/// <param name="Height">The image's height in pixels.</param>
	/// <param name="Masks">The mask regions stored in the image's PNG metadata.</param>
	private sealed record StoredImage(int Width, int Height, System.Drawing.Rectangle[] Masks);
}
