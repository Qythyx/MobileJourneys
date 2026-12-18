using Codeuctivity.ImageSharpCompare;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Image = SixLabors.ImageSharp.Image;
using Rectangle = System.Drawing.Rectangle;

namespace MobileJourneys;

/// <summary>
/// Image capture and pixel-diff comparison for screenshot baselines. Routes I/O through
/// <see cref="ScreenshotStorage"/>. Pure image-processing utilities (scaling, masking,
/// stability checks) live in <see cref="ImageHelpers"/>.
/// </summary>
/// <param name="storage">Where baselines and failure artifacts are read/written.</param>
/// <param name="refreshesMatchedBaselines">
/// Whether a screenshot that matches a baseline stored with other masks, and has stopped changing, replaces it,
/// leaving the baseline with only the masks used now.
/// </param>
public sealed class ScreenshotManager(ScreenshotStorage storage, bool refreshesMatchedBaselines)
{
	/// <summary>
	/// Suffix for the zero-byte FAIL marker written when the actual screenshot's dimensions differ
	/// from the baseline's. A pixel diff is impossible across mismatched sizes, so the marker just
	/// names the reason in the filename.
	/// </summary>
	private const string SizeMismatchFailSuffix = "different size";

	/// <summary>
	/// Decides whether a screenshot that matches a baseline, and has stopped changing, replaces it.
	/// </summary>
	/// <param name="storedMasks">The masks stored with the baseline.</param>
	/// <param name="maskRegions">The masks used now, in the screenshot's pixel coordinates.</param>
	internal bool ReplacesMatchedBaseline(Rectangle[] storedMasks, Rectangle[] maskRegions) =>
		refreshesMatchedBaselines && !storedMasks.SequenceEqual(maskRegions);

	/// <summary>
	/// Persists an already-captured FAIL screenshot via <see cref="ScreenshotStorage.WriteFailScreenshot"/>.
	/// The caller captures the image itself so it can do so the instant the step fails, before any
	/// slower diagnostics run — otherwise a timing failure's evidence shows a screen that finished
	/// rendering in the meantime, contradicting the failure it is supposed to document.
	/// </summary>
	/// <param name="testStep">Identifies the step the FAIL screenshot belongs to.</param>
	/// <param name="suffix">Suffix appended after <c>_FAIL_</c> (e.g., <c>"CRASH"</c> or a sanitized exception message). The caller is responsible for sanitizing the suffix for filename use.</param>
	/// <param name="pngBytes">The screenshot captured at the moment of failure; empty when the app was unreachable.</param>
	/// <param name="details">Full failure text, so the viewer can show the whole message rather than
	/// the truncated, sanitized version the filename can hold. Stored in the image where there is
	/// one, and beside it where there is not.</param>
	/// <returns>Display path to the saved file (suitable for log messages).</returns>
	public string WriteFailScreenshot(TestStep testStep, string suffix, byte[] pngBytes, string details)
	{
		if (pngBytes.Length == 0)
		{
			storage.WriteFailScreenshot(testStep, suffix, pngBytes);
			storage.WriteErrorText(testStep, details);
			return storage.GetReportPath(testStep);
		}

		using var image = Image.Load<Rgb24>(pngBytes);
		ImageHelpers.SetFailureDetails(image, details);
		storage.WriteFailScreenshot(testStep, suffix, ToPngBytes(image));
		return storage.GetReportPath(testStep);
	}

	/// <summary>
	/// Loads the step's baseline for repeated comparison, or returns <c>null</c> when the step has
	/// none yet. Lets a caller keep capturing while a screen is still arriving: a screen missing
	/// content it has not finished loading holds every bit as still as a finished one, so stability
	/// alone cannot say when to stop, while the baseline says exactly what finished looks like.
	/// </summary>
	/// <param name="testStep">Identifies the step whose baseline to load.</param>
	public BaselineMatcher? TryLoadBaseline(TestStep testStep) =>
		storage.BaselineExists(testStep) ? new(Image.Load(storage.ReadBaseline(testStep)), testStep) : null;

	/// <summary>
	/// Compares an image against a baseline at full resolution and disposes it, replacing whatever
	/// failure artifacts the step's last run left. A step with no baseline gets none written: its
	/// capture is kept as a <c>.new</c> artifact for someone to accept, like any other mismatch.
	/// Mask regions are in the image's pixel coordinates. The <c>.new</c> artifact carries them in
	/// its metadata, so a capture the viewer promotes to baseline keeps them; on later comparisons
	/// they are unioned with the live regions so content that shifts size between runs stays
	/// masked in both images. A matching image that has stopped changing replaces the baseline when
	/// <see cref="ReplacesMatchedBaseline"/> says so, which is how a mask that has shrunk reaches the
	/// baseline.
	/// </summary>
	/// <param name="actual">The screenshot image at full device resolution.</param>
	/// <param name="testStep">Identifies the step whose baseline the image is compared against.</param>
	/// <param name="maskRegions">Regions to exclude from comparison, in the image's pixel coordinates.</param>
	/// <param name="isStill">
	/// Whether the image equals the capture taken before it. Only a still image may replace a baseline, because the
	/// baseline's stored masks can hide a part of the screen that is still changing.
	/// </param>
	public ScreenshotComparisonResult CompareWithBaselineAndDispose(
		Image<Rgb24> actual,
		TestStep testStep,
		Rectangle[] maskRegions,
		bool isStill
	)
	{
		using (actual)
		{
			storage.DeleteFailureArtifactsForStep(testStep);
			ImageHelpers.SetMaskMetadata(actual, maskRegions);

			if (!storage.BaselineExists(testStep))
			{
				storage.WriteNewScreenshot(testStep, ToPngBytes(actual));
				return new(ScreenshotOutcome.NoBaseline, 0, storage.GetReportPath(testStep));
			}

			using var baseline = Image.Load(storage.ReadBaseline(testStep));

			if (actual.Width != baseline.Width || actual.Height != baseline.Height)
			{
				storage.WriteNewScreenshot(testStep, ToPngBytes(actual));
				storage.WriteFailScreenshot(testStep, SizeMismatchFailSuffix, []);
				return new(ScreenshotOutcome.Differed, 100, storage.GetReportPath(testStep));
			}

			var storedMasks = ImageHelpers.GetMaskMetadata(baseline.Metadata);
			var effectiveMasks = EffectiveMasks(storedMasks, maskRegions);
			var diff = CalcDiff(actual, baseline, testStep, effectiveMasks);

			var passed = diff.PixelErrorPercentage <= testStep.Config.MaxDiffPixelPercentage;
			if (!passed)
			{
				storage.WriteNewScreenshot(testStep, ToPngBytes(actual));

				using var diffImage = ImageSharpCompare.CalcDiffMaskImage(
					actual,
					baseline,
					pixelColorShiftTolerance: testStep.Config.ColorTolerance
				);
				ImageHelpers.RecolorDiff(diffImage, effectiveMasks);
				storage.WriteDiffImage(
					testStep,
					diff.PixelErrorPercentage,
					diff.PixelErrorCount,
					ToPngBytes((Image<Rgb24>)diffImage)
				);
			}
			else if (isStill && ReplacesMatchedBaseline(storedMasks, maskRegions))
			{
				storage.WriteBaseline(testStep, ToPngBytes(actual));
			}

			return passed
				? new(ScreenshotOutcome.Matched, diff.PixelErrorPercentage, null)
				: new(ScreenshotOutcome.Differed, diff.PixelErrorPercentage, storage.GetReportPath(testStep));
		}
	}

	public void DeleteFailureArtifactsForStep(TestStep testStep) => storage.DeleteFailureArtifactsForStep(testStep);

	public void DeleteAllFailureArtifacts(DeviceConfig config, Journey journey) =>
		storage.DeleteAllFailureArtifacts(config, journey);

	public bool HasFailureArtifacts(DeviceConfig config, Journey journey) =>
		storage.HasFailureArtifacts(config, journey);

	public void WriteCrashLog(TestStep testStep, string content) => storage.WriteCrashLog(testStep, content);

	/// <summary>
	/// The live mask regions unioned with the baseline's own (stored when it was written), so content
	/// that differs in size between the two images stays masked in both.
	/// </summary>
	/// <param name="storedMasks">The masks stored with the baseline.</param>
	/// <param name="maskRegions">The regions measured from the actual image.</param>
	internal static Rectangle[] EffectiveMasks(Rectangle[] storedMasks, Rectangle[] maskRegions) =>
		storedMasks.Length > 0 ? [.. maskRegions, .. storedMasks] : maskRegions;

	/// <summary>Pixel-diffs an image against a baseline, excluding the given regions.</summary>
	/// <param name="actual">The screenshot image at full device resolution.</param>
	/// <param name="baseline">The baseline to compare against, of identical dimensions.</param>
	/// <param name="testStep">Supplies the device config's colour tolerance.</param>
	/// <param name="effectiveMasks">Regions to exclude, in the images' pixel coordinates.</param>
	internal static ICompareResult CalcDiff(
		Image<Rgb24> actual,
		Image baseline,
		TestStep testStep,
		Rectangle[] effectiveMasks
	)
	{
		if (effectiveMasks is not { Length: > 0 })
		{
			return ImageSharpCompare.CalcDiff(
				actual,
				baseline,
				pixelColorShiftTolerance: testStep.Config.ColorTolerance
			);
		}

		using var mask = ImageHelpers.CreateExclusionMask(actual.Width, actual.Height, effectiveMasks);
		return ImageSharpCompare.CalcDiff(
			actual,
			baseline,
			mask,
			pixelColorShiftTolerance: testStep.Config.ColorTolerance
		);
	}

	private static byte[] ToPngBytes(Image<Rgb24> image)
	{
		using var stream = new MemoryStream();
		image.SaveAsPng(stream);
		return stream.ToArray();
	}
}
