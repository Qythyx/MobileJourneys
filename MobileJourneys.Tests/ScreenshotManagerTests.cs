using AwesomeAssertions;
using NUnit.Framework;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Rectangle = System.Drawing.Rectangle;
using Size = System.Drawing.Size;

namespace MobileJourneys.Tests;

[TestFixture]
public sealed class ScreenshotManagerTests
{
	[Test]
	public void MapMaskRegionsExpandsToFullyContainRegionWhenScalingRoundsFractionally()
	{
		// Scaling 10→6 (×0.6): source pixel [1, 2) maps to target range [0.6, 1.2), touching
		// target pixel index 1. Flooring the origin and ceiling the size independently would yield
		// X=0, W=1 — covering only pixel 0 and leaving pixel 1 outside the mask.
		var regions = new[] { new Rectangle(1, 1, 1, 1) };

		var scaled = ImageHelpers.MapMaskRegions(regions, new Rectangle(0, 0, 10, 10), new Size(6, 6));

		var r = scaled[0];
		_ = r.X.Should().BeLessThanOrEqualTo(0);
		_ = r.Y.Should().BeLessThanOrEqualTo(0);
		_ = (r.X + r.Width).Should().BeGreaterThanOrEqualTo(2);
		_ = (r.Y + r.Height).Should().BeGreaterThanOrEqualTo(2);
	}

	[Test]
	public void SetAndGetMaskMetadataRoundTripsThroughPng()
	{
		var regions = new[] { new Rectangle(10, 20, 30, 40), new Rectangle(5, 6, 7, 8) };

		using var image = new Image<Rgb24>(50, 50);
		ImageHelpers.SetMaskMetadata(image, regions);

		using var stream = new MemoryStream();
		image.SaveAsPng(stream);
		using var reloaded = Image.Load(stream.ToArray());

		_ = ImageHelpers.GetMaskMetadata(reloaded.Metadata).Should().Equal(regions);
	}

	[Test]
	public void GetMaskMetadataReturnsEmptyWhenChunkAbsent()
	{
		using var image = new Image<Rgb24>(10, 10);
		using var stream = new MemoryStream();
		image.SaveAsPng(stream);
		using var reloaded = Image.Load(stream.ToArray());

		_ = ImageHelpers.GetMaskMetadata(reloaded.Metadata).Should().BeEmpty();
	}

	[Test]
	public void MapMaskRegionsScalesAllFourBoundsProportionally()
	{
		var regions = new[] { new Rectangle(100, 200, 300, 400) };

		var scaled = ImageHelpers.MapMaskRegions(regions, new Rectangle(0, 0, 1000, 2000), new Size(500, 1000));

		_ = scaled.Should().ContainSingle();
		var r = scaled[0];
		_ = r.X.Should().Be(50);
		_ = r.Y.Should().Be(100);
		_ = r.Width.Should().Be(150);
		_ = r.Height.Should().Be(200);
	}

	[Test]
	public void MapMaskRegionsPlacesRegionsRelativeToTheShownArea()
	{
		var regions = new[] { new Rectangle(1200, 300, 200, 50) };

		var mapped = ImageHelpers.MapMaskRegions(regions, new Rectangle(1000, 0, 1000, 2000), new Size(1000, 2000));

		_ = mapped.Should().Equal(new Rectangle(200, 300, 200, 50));
	}

	[Test]
	public void MapMaskRegionsKeepsOnlyThePartOfEachRegionInsideTheImage()
	{
		var regions = new[] { new Rectangle(0, 0, 2400, 100), new Rectangle(2100, 300, 200, 50) };

		var mapped = ImageHelpers.MapMaskRegions(regions, new Rectangle(0, 0, 2000, 2000), new Size(1000, 2000));

		_ = mapped.Should().Equal(new Rectangle(0, 0, 1000, 100));
	}

	[Test]
	public void GetRegionsOutsideCoversEveryPixelButTheRegions()
	{
		var region = new Rectangle(2, 3, 4, 5);

		var outside = ImageHelpers.GetRegionsOutside(region, new Size(10, 12));

		var uncovered =
			from y in Enumerable.Range(0, 12)
			from x in Enumerable.Range(0, 10)
			where !outside.Any(r => r.Contains(x, y))
			select new Point(x, y);
		_ = uncovered
			.Should()
			.Equal(from y in Enumerable.Range(3, 5) from x in Enumerable.Range(2, 4) select new Point(x, y));
	}

	[Test]
	public void GetRegionsOutsideLeavesOutTheSidesTheRegionReaches() =>
		_ = ImageHelpers
			.GetRegionsOutside(new Rectangle(0, 0, 10, 5), new Size(10, 12))
			.Should()
			.Equal(new Rectangle(0, 5, 10, 7));

	[Test]
	public void MapMaskRegionsReturnsInputUnchangedWhenNoRegions()
	{
		var regions = Array.Empty<Rectangle>();

		var scaled = ImageHelpers.MapMaskRegions(regions, new Rectangle(0, 0, 100, 100), new Size(50, 50));

		_ = scaled.Should().BeSameAs(regions);
	}

	[Test]
	public void MapMaskRegionsReturnsInputUnchangedWhenShownAreaWidthIsZero()
	{
		// An area of width 0 would divide by zero, so the method bails out.
		var regions = new[] { new Rectangle(10, 10, 20, 20) };

		var scaled = ImageHelpers.MapMaskRegions(regions, new Rectangle(0, 0, 0, 100), new Size(50, 50));

		_ = scaled.Should().BeSameAs(regions);
	}

	[Test]
	public void AreImagesStableReturnsTrueForIdenticalImages()
	{
		using var a = new Image<Rgb24>(100, 100, new Rgb24(255, 0, 0));
		using var b = new Image<Rgb24>(100, 100, new Rgb24(255, 0, 0));

		_ = ImageHelpers.AreImagesEqual(a, b, []).Should().BeTrue();
	}

	[Test]
	public void AreImagesStableReturnsFalseForDifferentImagesWithoutMask()
	{
		using var a = new Image<Rgb24>(100, 100, new Rgb24(255, 0, 0));
		using var b = new Image<Rgb24>(100, 100, new Rgb24(0, 255, 0));

		_ = ImageHelpers.AreImagesEqual(a, b, []).Should().BeFalse();
	}

	[Test]
	public void AreImagesStableReturnsTrueWhenDifferenceIsEntirelyInsideMask()
	{
		using var a = new Image<Rgb24>(100, 100, new Rgb24(255, 0, 0));
		using var b = new Image<Rgb24>(100, 100, new Rgb24(255, 0, 0));

		// Differ in a single 10×10 region; mask covers exactly that region.
		b.ProcessPixelRows(accessor =>
		{
			for (var y = 10; y < 20; y++)
			{
				var row = accessor.GetRowSpan(y);
				for (var x = 10; x < 20; x++)
				{
					row[x] = new Rgb24(0, 255, 0);
				}
			}
		});

		var mask = new[] { new Rectangle(10, 10, 10, 10) };

		_ = ImageHelpers.AreImagesEqual(a, b, mask).Should().BeTrue();
	}

	[Test]
	public void AreImagesStableReturnsFalseWhenDifferenceIsOutsideMask()
	{
		using var a = new Image<Rgb24>(100, 100, new Rgb24(255, 0, 0));
		using var b = new Image<Rgb24>(100, 100, new Rgb24(255, 0, 0));

		// Differ at (50,50); mask covers (10,10,10×10) elsewhere.
		b.ProcessPixelRows(accessor => accessor.GetRowSpan(50)[50] = new Rgb24(0, 255, 0));

		var mask = new[] { new Rectangle(10, 10, 10, 10) };

		_ = ImageHelpers.AreImagesEqual(a, b, mask).Should().BeFalse();
	}

	[Test]
	public void AreImagesStableThrowsArgumentExceptionWhenDimensionsDiffer()
	{
		using var a = new Image<Rgb24>(100, 100, new Rgb24(255, 0, 0));
		using var b = new Image<Rgb24>(101, 100, new Rgb24(255, 0, 0));

		Action act = () => ImageHelpers.AreImagesEqual(a, b, []);
		_ = act.Should().Throw<ArgumentException>().WithMessage("*same size*");
	}

	#region CompareWithBaselineAndDispose, instance API

	/// <summary>Stores an image as the step's baseline, carrying the mask regions a run stores in its captures.</summary>
	private static void SeedBaseline(
		InMemoryScreenshotStorage storage,
		TestStep key,
		Image<Rgb24> image,
		Rectangle[] maskRegions
	)
	{
		using (image)
		{
			ImageHelpers.SetMaskMetadata(image, maskRegions);
			using var stream = new MemoryStream();
			image.SaveAsPng(stream);
			storage.WriteBaseline(key, stream.ToArray());
		}
	}

	[Test]
	public void CompareWithBaselineAndDisposeReportsNoBaselineWhenAbsent()
	{
		var storage = new InMemoryScreenshotStorage();
		var manager = new ScreenshotManager(storage, false);
		var key = new TestStep(TestDeviceConfigs.Ios, "Journey", "01 Step", "Journey");

		var result = manager.CompareWithBaselineAndDispose(
			new Image<Rgb24>(100, 100, new Rgb24(0, 128, 0)),
			key,
			[],
			true
		);

		_ = result.Outcome.Should().Be(ScreenshotOutcome.NoBaseline);
	}

	[Test]
	public void CompareWithBaselineAndDisposeKeepsANewCaptureInsteadOfABaselineWhenAbsent()
	{
		var storage = new InMemoryScreenshotStorage();
		var manager = new ScreenshotManager(storage, false);
		var key = new TestStep(TestDeviceConfigs.Ios, "Journey", "01 Step", "Journey");

		_ = manager.CompareWithBaselineAndDispose(new Image<Rgb24>(100, 100, new Rgb24(0, 128, 0)), key, [], true);

		_ = storage.ListAllFiles(TestDeviceConfigs.Ios, "Journey").Should().Equal("01 Step [Journey].new.png");
	}

	[Test]
	public void CompareWithBaselineAndDisposeReturnsPassedWithoutWritingArtifactsWhenMatch()
	{
		var storage = new InMemoryScreenshotStorage();
		var manager = new ScreenshotManager(storage, false);
		var key = new TestStep(TestDeviceConfigs.Ios, "Journey", "01 Step", "Journey");
		SeedBaseline(storage, key, new Image<Rgb24>(100, 100, new Rgb24(0, 128, 0)), []);

		var result = manager.CompareWithBaselineAndDispose(
			new Image<Rgb24>(100, 100, new Rgb24(0, 128, 0)),
			key,
			[],
			true
		);

		_ = result.Outcome.Should().Be(ScreenshotOutcome.Matched);
		_ = result.ReportPath.Should().BeNull();
		_ = storage
			.ListAllFiles(TestDeviceConfigs.Ios, "Journey")
			.Should()
			.ContainSingle()
			.Which.Should()
			.Be("01 Step.png");
	}

	[Test]
	public void CompareWithBaselineAndDisposeWritesNewAndDiffWhenMismatch()
	{
		var storage = new InMemoryScreenshotStorage();
		var manager = new ScreenshotManager(storage, false);
		var key = new TestStep(TestDeviceConfigs.Ios, "Journey", "01 Step", "Journey");

		SeedBaseline(storage, key, new Image<Rgb24>(100, 100, new Rgb24(0, 128, 0)), []);

		// Compare a red image against the green baseline.
		var result = manager.CompareWithBaselineAndDispose(
			new Image<Rgb24>(100, 100, new Rgb24(255, 0, 0)),
			key,
			[],
			true
		);

		_ = result.Outcome.Should().Be(ScreenshotOutcome.Differed);
		_ = result.ReportPath.Should().NotBeNull();
		_ = storage.BaselineExists(key).Should().BeTrue();
		_ = storage.NewScreenshotExists(key).Should().BeTrue();
		_ = storage.DiffImageExists(key).Should().BeTrue();
	}

	[Test]
	public void CompareWithBaselineAndDisposeWritesNewAndZeroByteFailMarkerWhenDimensionsDiffer()
	{
		var storage = new InMemoryScreenshotStorage();
		var manager = new ScreenshotManager(storage, false);
		var key = new TestStep(TestDeviceConfigs.Ios, "Journey", "01 Step", "Journey");

		SeedBaseline(storage, key, new Image<Rgb24>(100, 100, new Rgb24(0, 128, 0)), []);

		var result = manager.CompareWithBaselineAndDispose(
			new Image<Rgb24>(80, 100, new Rgb24(0, 128, 0)),
			key,
			[],
			true
		);

		_ = result.Outcome.Should().Be(ScreenshotOutcome.Differed);
		_ = result.PixelDiffPercentage.Should().Be(100);
		_ = storage.NewScreenshotExists(key).Should().BeTrue();
		_ = storage.FailScreenshotExists(key).Should().BeTrue();
		_ = storage
			.ListAllFiles(TestDeviceConfigs.Ios, "Journey")
			.Should()
			.BeEquivalentTo("01 Step.png", "01 Step [Journey].new.png", "01 Step [Journey]_FAIL_different size.png");
		_ = storage
			.ReadRaw(TestDeviceConfigs.Ios, "Journey", "01 Step [Journey]_FAIL_different size.png")
			.Should()
			.BeEmpty();
	}

	[Test]
	public void CompareWithBaselineAndDisposeMasksBaselineContentWiderThanTheLiveMask()
	{
		var storage = new InMemoryScreenshotStorage();
		var manager = new ScreenshotManager(storage, false);
		var key = new TestStep(TestDeviceConfigs.Ios, "Journey", "01 Step", "Journey");

		// Seed a baseline (green with a red stripe at x∈[20,40)) whose stored mask is a wide
		// band x∈[10,40) — simulating a run where the dynamic element's content was wide.
		var baseline = new Image<Rgb24>(100, 100, new Rgb24(0, 128, 0));
		PaintColumns(baseline, fromX: 20, toX: 40, new Rgb24(255, 0, 0));
		SeedBaseline(storage, key, baseline, [new Rectangle(10, 0, 30, 100)]);

		// A later run: plain green, so it differs from the baseline only at x∈[20,40) — outside
		// the narrower live mask x∈[10,20) but inside the baseline's stored mask. The union keeps
		// it masked, so the comparison passes.
		var actual = new Image<Rgb24>(100, 100, new Rgb24(0, 128, 0));
		var result = manager.CompareWithBaselineAndDispose(actual, key, [new Rectangle(10, 0, 10, 100)], true);

		_ = result.Outcome.Should().Be(ScreenshotOutcome.Matched);
	}

	[Test]
	public void CompareWithBaselineAndDisposeReplacesAMatchedBaselineWithTheCaptureAndItsLiveMasksWhenRefreshing()
	{
		var storage = new InMemoryScreenshotStorage();
		var manager = new ScreenshotManager(storage, true);
		var key = new TestStep(TestDeviceConfigs.Ios, "Journey", "01 Step", "Journey");
		Rectangle[] staleMasks = [new Rectangle(0, 0, 100, 20)];
		Rectangle[] liveMasks = [new Rectangle(10, 50, 30, 10)];
		using var capture = new Image<Rgb24>(100, 100, new Rgb24(0, 128, 0));
		for (var y = 0; y < 20; y++)
		{
			for (var x = 0; x < 100; x++)
			{
				capture[x, y] = new Rgb24(255, 0, 0);
			}
		}

		SeedBaseline(storage, key, new Image<Rgb24>(100, 100, new Rgb24(0, 128, 0)), staleMasks);
		var result = manager.CompareWithBaselineAndDispose(capture.Clone(), key, liveMasks, true);

		_ = result.Outcome.Should().Be(ScreenshotOutcome.Matched);
		using var baseline = Image.Load<Rgb24>(storage.ReadBaseline(key));
		_ = ImageHelpers.GetMaskMetadata(baseline.Metadata).Should().Equal(liveMasks);
		_ = baseline[50, 10].Should().Be(new Rgb24(255, 0, 0));
	}

	[Test]
	public void CompareWithBaselineAndDisposeKeepsAMatchedBaselineWhenRefreshingWithACaptureThatIsNotStill()
	{
		var storage = new InMemoryScreenshotStorage();
		var manager = new ScreenshotManager(storage, true);
		var key = new TestStep(TestDeviceConfigs.Ios, "Journey", "01 Step", "Journey");
		SeedBaseline(storage, key, new Image<Rgb24>(100, 100, new Rgb24(0, 128, 0)), [new Rectangle(0, 0, 100, 20)]);
		var seeded = storage.ReadBaseline(key);
		var capture = new Image<Rgb24>(100, 100, new Rgb24(0, 128, 0));
		capture[50, 10] = new Rgb24(255, 0, 0);

		var result = manager.CompareWithBaselineAndDispose(capture, key, [], false);

		_ = result.Outcome.Should().Be(ScreenshotOutcome.Matched);
		_ = storage.ReadBaseline(key).Should().Equal(seeded);
	}

	[Test]
	public void CompareWithBaselineAndDisposeKeepsAMatchedBaselineStoredWithTheSameMasksWhenRefreshing()
	{
		var storage = new InMemoryScreenshotStorage();
		var manager = new ScreenshotManager(storage, true);
		var key = new TestStep(TestDeviceConfigs.Ios, "Journey", "01 Step", "Journey");
		Rectangle[] masks = [new Rectangle(0, 0, 100, 20)];
		SeedBaseline(storage, key, new Image<Rgb24>(100, 100, new Rgb24(0, 128, 0)), masks);
		var seeded = storage.ReadBaseline(key);
		var capture = new Image<Rgb24>(100, 100, new Rgb24(0, 128, 0));
		capture[50, 50] = new Rgb24(0, 129, 0);

		var result = manager.CompareWithBaselineAndDispose(capture, key, masks, true);

		_ = result.Outcome.Should().Be(ScreenshotOutcome.Matched);
		_ = storage.ReadBaseline(key).Should().Equal(seeded);
	}

	[Test]
	public void CompareWithBaselineAndDisposeKeepsAMatchedBaselineStoredWithOtherMasksWhenNotRefreshing()
	{
		var storage = new InMemoryScreenshotStorage();
		var manager = new ScreenshotManager(storage, false);
		var key = new TestStep(TestDeviceConfigs.Ios, "Journey", "01 Step", "Journey");
		SeedBaseline(storage, key, new Image<Rgb24>(100, 100, new Rgb24(0, 128, 0)), [new Rectangle(0, 0, 100, 20)]);
		var seeded = storage.ReadBaseline(key);

		var result = manager.CompareWithBaselineAndDispose(
			new Image<Rgb24>(100, 100, new Rgb24(0, 128, 0)),
			key,
			[new Rectangle(10, 50, 30, 10)],
			true
		);

		_ = result.Outcome.Should().Be(ScreenshotOutcome.Matched);
		_ = storage.ReadBaseline(key).Should().Equal(seeded);
	}

	[Test]
	public void CompareWithBaselineAndDisposeKeepsADifferingBaselineWhenRefreshing()
	{
		var storage = new InMemoryScreenshotStorage();
		var manager = new ScreenshotManager(storage, true);
		var key = new TestStep(TestDeviceConfigs.Ios, "Journey", "01 Step", "Journey");

		SeedBaseline(storage, key, new Image<Rgb24>(100, 100, new Rgb24(0, 128, 0)), []);
		_ = manager.CompareWithBaselineAndDispose(new Image<Rgb24>(100, 100, new Rgb24(255, 0, 0)), key, [], true);

		using var baseline = Image.Load<Rgb24>(storage.ReadBaseline(key));
		_ = baseline[50, 50].Should().Be(new Rgb24(0, 128, 0));
	}

	[Test]
	public void CompareWithBaselineAndDisposeStoresTheLiveMasksInTheNewCapture()
	{
		var storage = new InMemoryScreenshotStorage();
		var manager = new ScreenshotManager(storage, false);
		var key = new TestStep(TestDeviceConfigs.Ios, "Journey", "01 Step", "Journey");
		Rectangle[] liveMasks = [new Rectangle(10, 0, 30, 100)];

		SeedBaseline(storage, key, new Image<Rgb24>(100, 100, new Rgb24(0, 128, 0)), []);
		_ = manager.CompareWithBaselineAndDispose(
			new Image<Rgb24>(100, 100, new Rgb24(255, 0, 0)),
			key,
			liveMasks,
			true
		);

		using var newCapture = Image.Load(storage.ReadNewScreenshot(key));
		_ = ImageHelpers.GetMaskMetadata(newCapture.Metadata).Should().Equal(liveMasks);
	}

	[Test]
	public void CompareWithBaselineAndDisposeFailsWhenLiveMaskTooNarrowAndBaselineStoredNoMask()
	{
		var storage = new InMemoryScreenshotStorage();
		var manager = new ScreenshotManager(storage, false);
		var key = new TestStep(TestDeviceConfigs.Ios, "Journey", "01 Step", "Journey");

		// Same scenario, but the baseline carries no stored mask (older baseline / no masking on
		// the seeding run). Without a baseline mask to union, the narrow live mask can't cover the
		// baseline's wider content, so the difference is detected — documents the fallback.
		var baseline = new Image<Rgb24>(100, 100, new Rgb24(0, 128, 0));
		PaintColumns(baseline, fromX: 20, toX: 40, new Rgb24(255, 0, 0));
		SeedBaseline(storage, key, baseline, []);

		var actual = new Image<Rgb24>(100, 100, new Rgb24(0, 128, 0));
		var result = manager.CompareWithBaselineAndDispose(actual, key, [new Rectangle(10, 0, 10, 100)], true);

		_ = result.Outcome.Should().Be(ScreenshotOutcome.Differed);
	}

	[Test]
	public void WriteFailScreenshotStoresTheDetailsInTheImageItWrote()
	{
		var storage = new InMemoryScreenshotStorage();
		var manager = new ScreenshotManager(storage, false);
		var key = new TestStep(TestDeviceConfigs.Ios, "Journey", "01 Step", "Journey");

		using var stream = new MemoryStream();
		new Image<Rgb24>(10, 10).SaveAsPng(stream);
		_ = manager.WriteFailScreenshot(key, "boom", stream.ToArray(), "System.Exception: boom");

		using var written = Image.Load(
			storage.ReadRaw(TestDeviceConfigs.Ios, "Journey", "01 Step [Journey]_FAIL_boom.png")
		);
		_ = ImageHelpers.GetFailureDetails(written).Should().Be("System.Exception: boom");
	}

	[Test]
	public void WriteFailScreenshotKeepsTheDetailsWhenTheCaptureFailedToo()
	{
		var storage = new InMemoryScreenshotStorage();
		var manager = new ScreenshotManager(storage, false);
		var key = new TestStep(TestDeviceConfigs.Ios, "Journey", "01 Step", "Journey");

		// A dead session answers a screenshot request the same way it answers everything else, so the
		// failure that most needs explaining is the one arriving with no image to explain it in.
		const string Details =
			"OpenQA.Selenium.WebDriverException: the instrumentation process is not running\nline two";
		_ = manager.WriteFailScreenshot(key, "sanitized and truncated", [], Details);

		_ = storage
			.ListAllFiles(TestDeviceConfigs.Ios, "Journey")
			.Should()
			.BeEquivalentTo("01 Step [Journey]_FAIL_sanitized and truncated.png", "01 Step [Journey].ERROR.txt");
		_ = System
			.Text.Encoding.UTF8.GetString(
				storage.ReadRaw(TestDeviceConfigs.Ios, "Journey", "01 Step [Journey].ERROR.txt")
			)
			.Should()
			.Be(Details);
	}

	private static void PaintColumns(Image<Rgb24> image, int fromX, int toX, Rgb24 color) =>
		image.ProcessPixelRows(accessor =>
		{
			for (var y = 0; y < accessor.Height; y++)
			{
				var row = accessor.GetRowSpan(y);
				for (var x = fromX; x < toX; x++)
				{
					row[x] = color;
				}
			}
		});

	#endregion CompareWithBaselineAndDispose, instance API
}
