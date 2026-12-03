using System.Text.Json;
using AwesomeAssertions;
using MobileJourneys.Viewer;
using NUnit.Framework;

namespace MobileJourneys.Tests;

/// <summary>Tests <see cref="ViewerManifest.BuildJs"/> against an <see cref="InMemoryScreenshotStorage"/>.</summary>
[TestFixture]
public sealed class ViewerManifestTests
{
	[Test]
	public void BuildJsListsFilesInTheSameOrderWhateverOrderTheyWereStoredIn()
	{
		var storage = new InMemoryScreenshotStorage();
		storage.WriteBaseline(new(TestFixtures.Ios, "Beta", "01 Step", "Beta"), [0]);
		storage.WriteBaseline(new(TestFixtures.Ios, "Alpha", "02 Step", "Alpha"), [0]);
		storage.WriteBaseline(new(TestFixtures.Ios, "Alpha", "01 Step", "Alpha"), [0]);
		var journey = new JourneyDefinition(new TestJourneyEnvironment(), [new TestExpectation()], [], [], "Journey");
		var config = new FrameworkConfig("Tests", [TestFixtures.Ios], [journey]) { Storage = storage };

		var js = ViewerManifest.BuildJs(config);

		const string Prefix = "window.MANIFEST = ";
		using var manifest = JsonDocument.Parse(js[Prefix.Length..^1]);
		var files = manifest.RootElement.GetProperty("files").GetProperty(TestFixtures.Ios.DeviceName);
		_ = files
			.GetProperty("extraneous")
			.EnumerateArray()
			.Select(e => e.GetString())
			.Should()
			.Equal("Alpha/01 Step.png", "Alpha/02 Step.png", "Beta/01 Step.png");
		_ = files
			.GetProperty("versions")
			.EnumerateObject()
			.Select(p => p.Name)
			.Should()
			.Equal("Alpha/01 Step.png", "Alpha/02 Step.png", "Beta/01 Step.png");
	}
}
