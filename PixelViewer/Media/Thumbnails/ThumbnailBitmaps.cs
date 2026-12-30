using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;
using System;

namespace Carina.PixelViewer.Media.Thumbnails;

/// <summary>
/// Utility functions for bitmaps of thumbnails.
/// </summary>
static class ThumbnailBitmaps
{
	// Constants.
	const double Dpi = 96;


	/// <summary>
	/// Create a copy of given bitmap in BGRA32 with premultiplied alpha.
	/// </summary>
	/// <param name="bitmap">Bitmap.</param>
	/// <returns>Copy of bitmap.</returns>
	public static WriteableBitmap CopyToBgra32(Bitmap bitmap)
	{
		var copy = CreateBgra32(bitmap.PixelSize);
		try
		{
			using var framebuffer = copy.Lock();
			bitmap.CopyPixels(framebuffer);
			return copy;
		}
		catch
		{
			copy.Dispose();
			throw;
		}
	}


	/// <summary>
	/// Create an empty bitmap in BGRA32 with premultiplied alpha.
	/// </summary>
	/// <param name="size">Size of bitmap.</param>
	/// <returns>Bitmap.</returns>
	public static WriteableBitmap CreateBgra32(PixelSize size) =>
		new(size, new Vector(Dpi, Dpi), PixelFormats.Bgra8888, AlphaFormat.Premul);


	/// <summary>
	/// Resize given bitmap of SkiaSharp, by halving it repeatedly before the final resizing so that a large reduction keeps the detail averaged.
	/// </summary>
	/// <param name="bitmap">Bitmap.</param>
	/// <param name="width">Width of resized bitmap.</param>
	/// <param name="height">Height of resized bitmap.</param>
	/// <returns>Resized bitmap.</returns>
	public static SKBitmap Resize(SKBitmap bitmap, int width, int height)
	{
		var srcBitmap = bitmap;
		var samplingOptions = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None);
		try
		{
			// halve repeatedly
			while (srcBitmap.Width >= width * 4 && srcBitmap.Height >= height * 4)
			{
				var halvedBitmap = srcBitmap.Resize(srcBitmap.Info.WithSize(srcBitmap.Width / 2, srcBitmap.Height / 2), samplingOptions)
					?? throw new InvalidOperationException("Unable to resize bitmap.");
				if (!ReferenceEquals(srcBitmap, bitmap))
					srcBitmap.Dispose();
				srcBitmap = halvedBitmap;
			}

			// resize to the final size
			return srcBitmap.Resize(srcBitmap.Info.WithSize(width, height), samplingOptions)
				?? throw new InvalidOperationException("Unable to resize bitmap.");
		}
		finally
		{
			if (!ReferenceEquals(srcBitmap, bitmap))
				srcBitmap.Dispose();
		}
	}


	/// <summary>
	/// Scale down given bitmap so that both of its width and height are at most the given size.
	/// </summary>
	/// <param name="bitmap">Bitmap.</param>
	/// <param name="maxPixelSize">Maximum width and height in pixels.</param>
	/// <returns>Scaled bitmap, or the given bitmap if it is small enough.</returns>
	public static Bitmap ScaleDown(Bitmap bitmap, int maxPixelSize)
	{
		// check size
		var size = bitmap.PixelSize;
		if (Math.Max(size.Width, size.Height) <= maxPixelSize)
			return bitmap;
		var scaledSize = SelectScaledSize(size.Width, size.Height, maxPixelSize);

		// scale by SkiaSharp
		using var srcBitmap = CopyToBgra32(bitmap);
		using var srcFramebuffer = srcBitmap.Lock();
		using var srcSkBitmap = new SKBitmap();
		if (!srcSkBitmap.InstallPixels(new SKImageInfo(size.Width, size.Height, SKColorType.Bgra8888, SKAlphaType.Premul), srcFramebuffer.Address, srcFramebuffer.RowBytes))
			throw new InvalidOperationException("Unable to access pixels of bitmap.");
		using var scaledSkBitmap = Resize(srcSkBitmap, scaledSize.Width, scaledSize.Height);
		return new Bitmap(PixelFormats.Bgra8888, AlphaFormat.Premul, scaledSkBitmap.GetPixels(), scaledSize, new Vector(Dpi, Dpi), scaledSkBitmap.RowBytes);
	}


	/// <summary>
	/// Select size of thumbnail of an image, which keeps the aspect ratio.
	/// </summary>
	/// <param name="width">Width of image.</param>
	/// <param name="height">Height of image.</param>
	/// <param name="maxPixelSize">Maximum width and height in pixels.</param>
	/// <returns>Size of thumbnail.</returns>
	public static PixelSize SelectScaledSize(int width, int height, int maxPixelSize)
	{
		var longerSide = Math.Max(width, height);
		if (longerSide <= maxPixelSize)
			return new PixelSize(width, height);
		var scale = (double)maxPixelSize / longerSide;
		return new PixelSize(Math.Max(1, (int)(width * scale + 0.5)), Math.Max(1, (int)(height * scale + 0.5)));
	}


	/// <summary>
	/// Flip and then rotate given bitmap clockwise, in the same way as the image is shown.
	/// </summary>
	/// <param name="bitmap">Bitmap.</param>
	/// <param name="rotation">Rotation in degrees, which is rounded to a multiple of 90.</param>
	/// <param name="flipX">Whether to flip horizontally or not.</param>
	/// <param name="flipY">Whether to flip vertically or not.</param>
	/// <returns>Transformed bitmap, or the given bitmap if no transformation is needed.</returns>
	public static unsafe Bitmap Transform(Bitmap bitmap, int rotation, bool flipX, bool flipY)
	{
		// check transformation
		rotation = NormalizeRotation(rotation);
		if (rotation == 0 && !flipX && !flipY)
			return bitmap;

		// copy pixels
		using var srcBitmap = CopyToBgra32(bitmap);
		var width = srcBitmap.PixelSize.Width;
		var height = srcBitmap.PixelSize.Height;
		var destBitmap = CreateBgra32(rotation % 180 == 0 ? new PixelSize(width, height) : new PixelSize(height, width));

		// transform
		try
		{
			using var srcFramebuffer = srcBitmap.Lock();
			using var destFramebuffer = destBitmap.Lock();
			var srcRowStride = srcFramebuffer.RowBytes;
			var destRowStride = destFramebuffer.RowBytes;
			var srcBaseAddress = (byte*)srcFramebuffer.Address;
			var destBaseAddress = (byte*)destFramebuffer.Address;
			for (var y = 0; y < height; ++y)
			{
				var srcPixelPtr = (uint*)(srcBaseAddress + y * srcRowStride);
				var flippedY = flipY ? height - 1 - y : y;
				for (var x = 0; x < width; ++x)
				{
					var flippedX = flipX ? width - 1 - x : x;
					var (destX, destY) = rotation switch
					{
						90 => (height - 1 - flippedY, flippedX),
						180 => (width - 1 - flippedX, height - 1 - flippedY),
						270 => (flippedY, width - 1 - flippedX),
						_ => (flippedX, flippedY),
					};
					((uint*)(destBaseAddress + destY * destRowStride))[destX] = srcPixelPtr[x];
				}
			}
			return destBitmap;
		}
		catch
		{
			destBitmap.Dispose();
			throw;
		}
	}


	/// <summary>
	/// Undo the transformation of <see cref="Transform"/>, which turns a bitmap shown in the orientation of the image back to the orientation it is stored in.
	/// </summary>
	/// <param name="bitmap">Bitmap in the orientation of the image.</param>
	/// <param name="rotation">Rotation in degrees which <see cref="Transform"/> was called with.</param>
	/// <param name="flipX">Whether <see cref="Transform"/> was called to flip horizontally or not.</param>
	/// <param name="flipY">Whether <see cref="Transform"/> was called to flip vertically or not.</param>
	/// <returns>Transformed bitmap, or the given bitmap if no transformation is needed.</returns>
	/// <remarks>Flipping once and rotating is its own inverse, flipping both ways is rotating by 180 degrees, and rotating alone is undone by rotating the other way.</remarks>
	public static Bitmap InvertTransform(Bitmap bitmap, int rotation, bool flipX, bool flipY)
	{
		rotation = NormalizeRotation(rotation);
		if (flipX != flipY)
			return Transform(bitmap, rotation, flipX, flipY);
		if (flipX)
			return Transform(bitmap, NormalizeRotation(180 - rotation), false, false);
		return Transform(bitmap, NormalizeRotation(-rotation), false, false);
	}


	/// <summary>
	/// Normalize given rotation to one of 0, 90, 180 and 270 degrees.
	/// </summary>
	/// <param name="rotation">Rotation in degrees.</param>
	/// <returns>Normalized rotation.</returns>
	public static int NormalizeRotation(int rotation)
	{
		rotation %= 360;
		if (rotation < 0)
			rotation += 360;
		return (int)(rotation / 90.0 + 0.5) * 90 % 360;
	}
}
