using System.Text.Json;
using AwesomeAssertions;
using MobileJourneys.Viewer;
using NUnit.Framework;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace MobileJourneys.Tests;

/// <summary>Tests <see cref="ViewerManifest.BuildJs"/> against an <see cref="InMemoryScreenshotStorage"/>.</summary>
[TestFixture]
public sealed class ViewerManifestTests
{
	[Test]
	public void BuildJsListsFilesInTheSameOrderWhateverOrderTheyWereStoredIn()
	{
		var storage = new InMemoryScreenshotStorage();
		storage.WriteBaseline(new(TestDeviceConfigs.Ios, "Beta", "01 Step", "Beta"), [0]);
		storage.WriteBaseline(new(TestDeviceConfigs.Ios, "Alpha", "02 Step", "Alpha"), [0]);
		storage.WriteBaseline(new(TestDeviceConfigs.Ios, "Alpha", "01 Step", "Alpha"), [0]);
		var definition = new JourneyDefinition(
			new TestJourneyEnvironment(),
			[new TestExpectation()],
			[],
			[],
			[],
			"Journey"
		);
		var config = new FrameworkConfig("Tests", [TestDeviceConfigs.Ios], [definition], 1) { Storage = storage };

		var js = ViewerManifest.BuildJs(config);

		const string Prefix = "window.MANIFEST = ";
		using var manifest = JsonDocument.Parse(js[Prefix.Length..^1]);
		var files = manifest.RootElement.GetProperty("files").GetProperty(TestDeviceConfigs.Ios.Name);
		_ = files
			.GetProperty("extraneous")
			.EnumerateArray()
			.Select(e => e.GetString())
			.Should()
			.Equal("Alpha/01 Step.png", "Alpha/02 Step.png", "Beta/01 Step.png");
		_ = files
			.GetProperty("stored")
			.EnumerateObject()
			.Select(p => p.Name)
			.Should()
			.Equal("Alpha/01 Step.png", "Alpha/02 Step.png", "Beta/01 Step.png");
	}

	[Test]
	public void BuildJsRecordsTheSizeOfEachStoredImage()
	{
		var storage = new InMemoryScreenshotStorage();
		storage.WriteBaseline(new(TestDeviceConfigs.Ios, "Journey", "01 Step", "Journey"), PngBytes(30, 20));
		storage.WriteBaseline(new(TestDeviceConfigs.Ios, "Journey", "02 Step", "Journey"), PngBytes(10, 40));
		var definition = new JourneyDefinition(
			new TestJourneyEnvironment(),
			[new TestExpectation()],
			[],
			[],
			[],
			"Journey"
		);
		var config = new FrameworkConfig("Tests", [TestDeviceConfigs.Ios], [definition], 1) { Storage = storage };

		var js = ViewerManifest.BuildJs(config);

		const string Prefix = "window.MANIFEST = ";
		using var manifest = JsonDocument.Parse(js[Prefix.Length..^1]);
		var stored = manifest
			.RootElement.GetProperty("files")
			.GetProperty(TestDeviceConfigs.Ios.Name)
			.GetProperty("stored");
		_ = stored
			.EnumerateObject()
			.Select(p => (p.Name, p.Value.GetProperty("width").GetInt32(), p.Value.GetProperty("height").GetInt32()))
			.Should()
			.Equal(("Journey/01 Step.png", 30, 20), ("Journey/02 Step.png", 10, 40));
	}

	private static byte[] PngBytes(int width, int height)
	{
		using var image = new Image<Rgba32>(width, height);
		using var stream = new MemoryStream();
		image.SaveAsPng(stream);
		return stream.ToArray();
	}

	[Test]
	public void EachJourneyListsTheDeviceConfigsItRunsOn()
	{
		var foldableConfig = TestDeviceConfigs.Android with { IsFoldable = true };
		var ordinary = new JourneyDefinition(
			new TestJourneyEnvironment(),
			[new TestExpectation()],
			[],
			[],
			[],
			"Ordinary"
		);
		var foldable = new FoldableJourneyDefinition(
			FoldableScreen.Inner,
			new TestJourneyEnvironment(),
			[new TestExpectation()],
			[],
			[],
			[],
			"Foldable"
		);
		var config = new FrameworkConfig("Tests", [TestDeviceConfigs.Ios, foldableConfig], [ordinary, foldable], 1)
		{
			Storage = new InMemoryScreenshotStorage(),
		};

		var js = ViewerManifest.BuildJs(config);

		const string Prefix = "window.MANIFEST = ";
		using var manifest = JsonDocument.Parse(js[Prefix.Length..^1]);
		var journeys = manifest.RootElement.GetProperty("journeys");
		_ = journeys
			.GetProperty("Foldable")
			.GetProperty("configs")
			.EnumerateArray()
			.Select(e => e.GetString())
			.Should()
			.Equal(foldableConfig.Name);
		_ = journeys
			.GetProperty("Ordinary")
			.GetProperty("configs")
			.EnumerateArray()
			.Select(e => e.GetString())
			.Should()
			.Equal(TestDeviceConfigs.Ios.Name);
	}
}
