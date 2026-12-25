using System.Text.Json;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Png.Chunks;
using SixLabors.ImageSharp.Metadata;
using SixLabors.ImageSharp.PixelFormats;
using Image = SixLabors.ImageSharp.Image;
using Rectangle = System.Drawing.Rectangle;

namespace MobileJourneys;

/// <summary>
/// Pure image-processing utilities used by <see cref="ScreenshotManager"/> and
/// <see cref="TestDriver"/>: mask-region transforms, mask metadata, masked pixel
/// comparison, diff-image recoloring, and exclusion-mask generation. Lives in a static
/// class so the extension method <see cref="AsImage"/> works.
/// </summary>
internal static class ImageHelpers
{
	/// <summary>PNG text-chunk keyword under which a baseline's mask regions are stored.</summary>
	private const string MaskMetadataKeyword = "MobileJourneys.Masks";

	private const string FailureDetailsKeyword = "MobileJourneys.Failure";

	/// <summary>JSON shape for a persisted mask region (avoids serializing the redundant members of <see cref="Rectangle"/>).</summary>
	private sealed record MaskRegion(int X, int Y, int Width, int Height);

	/// <summary>Decodes a PNG screenshot into an Image.</summary>
	/// <param name="screenshot">The screenshot.</param>
	internal static Image<Rgb24> AsImage(this OpenQA.Selenium.Screenshot screenshot) =>
		Image.Load<Rgb24>(screenshot.AsByteArray);

	/// <summary>
	/// Maps mask regions from the window's coordinates into the pixels of an image that shows part of it, keeping
	/// only the part of each region inside the image.
	/// </summary>
	/// <param name="regions">Mask regions in the window's coordinates.</param>
	/// <param name="shownArea">The part of the window the image shows, in the window's coordinates.</param>
	/// <param name="imageSize">The size of the image.</param>
	internal static Rectangle[] MapMaskRegions(Rectangle[] regions, Rectangle shownArea, System.Drawing.Size imageSize)
	{
		if (regions.Length == 0 || shownArea.Width <= 0)
		{
			return regions;
		}

		var scaleX = (double)imageSize.Width / shownArea.Width;
		var scaleY = (double)imageSize.Height / shownArea.Height;
		var imageBounds = new Rectangle(System.Drawing.Point.Empty, imageSize);
		return
		[
			.. regions
				.Select(r =>
				{
					// Round outward so the scaled rectangle always fully contains the source region.
					// Flooring the origin and ceiling the size independently does not guarantee that —
					// the far edge can land up to a pixel short.
					var left = (int)Math.Floor((r.X - shownArea.X) * scaleX);
					var top = (int)Math.Floor((r.Y - shownArea.Y) * scaleY);
					var right = (int)Math.Ceiling((r.Right - shownArea.X) * scaleX);
					var bottom = (int)Math.Ceiling((r.Bottom - shownArea.Y) * scaleY);
					return Rectangle.Intersect(new Rectangle(left, top, right - left, bottom - top), imageBounds);
				})
				.Where(r => !r.IsEmpty),
		];
	}

	/// <summary>Lists the regions that together cover everything in an image outside one region.</summary>
	/// <param name="region">The region left uncovered, inside the image.</param>
	/// <param name="imageSize">The size of the image.</param>
	/// <returns>The regions, none of them empty.</returns>
	internal static Rectangle[] GetRegionsOutside(Rectangle region, System.Drawing.Size imageSize) =>
		[
			.. new[]
			{
				Rectangle.FromLTRB(0, 0, imageSize.Width, region.Top),
				Rectangle.FromLTRB(0, region.Bottom, imageSize.Width, imageSize.Height),
				Rectangle.FromLTRB(0, region.Top, region.Left, region.Bottom),
				Rectangle.FromLTRB(region.Right, region.Top, imageSize.Width, region.Bottom),
			}.Where(static r => r.Width > 0 && r.Height > 0),
		];

	/// <summary>
	/// Stores mask regions in an image's PNG text metadata so they travel inside the baseline
	/// PNG. No-op when <paramref name="regions"/> is empty. Regions are in pixel coordinates.
	/// </summary>
	/// <param name="image">The image whose metadata to write (before encoding to PNG).</param>
	/// <param name="regions">Mask regions to store.</param>
	internal static void SetMaskMetadata(Image image, Rectangle[] regions)
	{
		if (regions.Length == 0)
		{
			return;
		}

		var value = JsonSerializer.Serialize(regions.Select(static r => new MaskRegion(r.X, r.Y, r.Width, r.Height)));
		image
			.Metadata.GetPngMetadata()
			.TextData.Add(new PngTextData(MaskMetadataKeyword, value, string.Empty, string.Empty));
	}

	/// <summary>
	/// Reads mask regions previously stored by <see cref="SetMaskMetadata"/> from an image's PNG
	/// text metadata. Returns an empty array when the chunk is absent (e.g. older baselines).
	/// </summary>
	/// <param name="metadata">The metadata of the image to read, from a loaded or only identified image.</param>
	internal static Rectangle[] GetMaskMetadata(ImageMetadata metadata)
	{
		// PngTextData is a struct, so a missing keyword yields default(PngTextData) with a null Value.
		var entry = metadata.GetPngMetadata().TextData.FirstOrDefault(static t => t.Keyword == MaskMetadataKeyword);
		if (string.IsNullOrEmpty(entry.Value))
		{
			return [];
		}

		var regions = JsonSerializer.Deserialize<MaskRegion[]>(entry.Value) ?? [];
		return [.. regions.Select(static r => new Rectangle(r.X, r.Y, r.Width, r.Height))];
	}

	/// <summary>
	/// Stores the full text of the failure that produced a FAIL screenshot in the image's PNG
	/// metadata. The filename carries a sanitized, truncated version for directory listings; this
	/// keeps the untruncated original for the viewer.
	/// </summary>
	/// <param name="image">The FAIL screenshot to annotate.</param>
	/// <param name="details">The failure text (exception type, message, and stack trace).</param>
	internal static void SetFailureDetails(Image image, string details)
	{
		if (string.IsNullOrEmpty(details))
		{
			return;
		}

		image
			.Metadata.GetPngMetadata()
			.TextData.Add(new PngTextData(FailureDetailsKeyword, details, string.Empty, string.Empty));
	}

	/// <summary>Reads failure text previously stored by <see cref="SetFailureDetails"/>; empty when absent.</summary>
	/// <param name="image">The FAIL screenshot to read from.</param>
	internal static string GetFailureDetails(Image image) =>
		image.Metadata.GetPngMetadata().TextData.FirstOrDefault(static t => t.Keyword == FailureDetailsKeyword).Value
		?? string.Empty;

	/// <summary>
	/// Compares two images pixel-by-pixel, skipping pixels that fall within mask regions.
	/// Uses fast row-span comparison for unmasked rows and per-pixel checks for masked rows.
	/// Mask regions must be in pixel coordinates.
	/// </summary>
	/// <param name="a">The first image.</param>
	/// <param name="b">The second image.</param>
	/// <param name="maskRegions">Regions to skip during comparison, in pixel coordinates.</param>
	internal static bool AreImagesEqual(Image<Rgb24> a, Image<Rgb24> b, Rectangle[] maskRegions)
	{
		static bool RowIntersectsMask(int y, Rectangle[] regions)
		{
			foreach (var r in regions)
			{
				if (y >= r.Y && y < r.Y + r.Height)
				{
					return true;
				}
			}

			return false;
		}

		if (a.Width != b.Width || a.Height != b.Height)
		{
			throw new ArgumentException("Images must be the same size");
		}

		var bytesPerPixel = a.PixelType.BitsPerPixel / 8;
		var stable = true;
		a.ProcessPixelRows(
			b,
			(accessorA, accessorB) =>
			{
				for (var y = 0; y < accessorA.Height; y++)
				{
					var rowA = System.Runtime.InteropServices.MemoryMarshal.AsBytes(accessorA.GetRowSpan(y));
					var rowB = System.Runtime.InteropServices.MemoryMarshal.AsBytes(accessorB.GetRowSpan(y));

					if (!RowIntersectsMask(y, maskRegions))
					{
						if (!rowA.SequenceEqual(rowB))
						{
							stable = false;
							return;
						}

						continue;
					}

					// Row intersects at least one mask region — compare pixel-by-pixel, skipping masked pixels.
					for (var x = 0; x < accessorA.Width; x++)
					{
						if (IsInMaskRegion(x, y, maskRegions))
						{
							continue;
						}

						var offset = x * bytesPerPixel;
						if (!rowA.Slice(offset, bytesPerPixel).SequenceEqual(rowB.Slice(offset, bytesPerPixel)))
						{
							stable = false;
							return;
						}
					}
				}
			}
		);
		return stable;
	}

	internal static void RecolorDiff(Image diffImage, Rectangle[]? maskRegions)
	{
		var black = new Rgb24(0, 0, 0);
		var background = new Rgb24(0xBB, 0xBB, 0x88);
		const float tintStrength = 0.25f;
		((Image<Rgb24>)diffImage).ProcessPixelRows(accessor =>
		{
			for (var y = 0; y < accessor.Height; y++)
			{
				var row = accessor.GetRowSpan(y);
				for (var x = 0; x < row.Length; x++)
				{
					if (maskRegions is { Length: > 0 } && IsInMaskRegion(x, y, maskRegions))
					{
						var pixel = row[x];
						row[x] = new Rgb24(
							(byte)Math.Min(255, pixel.R + ((255 - pixel.R) * tintStrength)),
							(byte)(pixel.G * (1 - tintStrength)),
							(byte)(pixel.B * (1 - tintStrength))
						);
					}
					else if (row[x] == black)
					{
						row[x] = background;
					}
				}
			}
		});
	}

	private static bool IsInMaskRegion(int x, int y, Rectangle[] regions)
	{
		foreach (var region in regions)
		{
			if (x >= region.X && x < region.X + region.Width && y >= region.Y && y < region.Y + region.Height)
			{
				return true;
			}
		}

		return false;
	}

	internal static Image<Rgb24> CreateExclusionMask(int width, int height, Rectangle[] regions)
	{
		var mask = new Image<Rgb24>(width, height, new Rgb24(0, 0, 0));

		mask.ProcessPixelRows(accessor =>
		{
			foreach (var region in regions)
			{
				var top = Math.Max(0, region.Y);
				var bottom = Math.Min(height, region.Y + region.Height);
				var left = Math.Max(0, region.X);
				var right = Math.Min(width, region.X + region.Width);

				for (var y = top; y < bottom; y++)
				{
					var row = accessor.GetRowSpan(y);
					row[left..right].Fill(new Rgb24(255, 255, 255));
				}
			}
		});

		return mask;
	}
}
