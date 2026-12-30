using Avalonia;
using Avalonia.Media.Imaging;
using Carina.PixelViewer.Media.Thumbnails;
using NUnit.Framework;

namespace Carina.PixelViewer.Test.Media.Thumbnails;

/// <summary>
/// Tests of <see cref="ThumbnailBitmaps"/>.
/// </summary>
[TestFixture]
class ThumbnailBitmapsTests : BaseTests
{
	// Constants.
	const int Height = 2;
	const int Width = 3;


	// Create a bitmap whose pixels are all different.
	static unsafe Bitmap CreateBitmap()
	{
		var bitmap = ThumbnailBitmaps.CreateBgra32(new PixelSize(Width, Height));
		using var framebuffer = bitmap.Lock();
		for (var y = 0; y < Height; ++y)
		{
			var pixelPtr = (uint*)((byte*)framebuffer.Address + y * framebuffer.RowBytes);
			for (var x = 0; x < Width; ++x)
				pixelPtr[x] = 0xff000000u | (uint)(y * Width + x + 1);
		}
		return bitmap;
	}


	// Read pixels of given bitmap.
	static unsafe uint[] ReadPixels(Bitmap bitmap)
	{
		using var copy = ThumbnailBitmaps.CopyToBgra32(bitmap);
		using var framebuffer = copy.Lock();
		var size = copy.PixelSize;
		var pixels = new uint[size.Width * size.Height];
		for (var y = 0; y < size.Height; ++y)
		{
			var pixelPtr = (uint*)((byte*)framebuffer.Address + y * framebuffer.RowBytes);
			for (var x = 0; x < size.Width; ++x)
				pixels[y * size.Width + x] = pixelPtr[x];
		}
		return pixels;
	}


	/// <summary>
	/// Test for undoing the transformation of every orientation.
	/// </summary>
	[Test]
	public void InvertTransformTest()
	{
		this.TestOnApplicationThread(() =>
		{
			using var bitmap = CreateBitmap();
			var pixels = ReadPixels(bitmap);
			foreach (var rotation in new[] { 0, 90, 180, 270 })
			{
				foreach (var (flipX, flipY) in new[] { (false, false), (true, false), (false, true), (true, true) })
				{
					// transform and undo
					var transformed = ThumbnailBitmaps.Transform(bitmap, rotation, flipX, flipY);
					var restored = ThumbnailBitmaps.InvertTransform(transformed, rotation, flipX, flipY);

					// check pixels
					var description = $"rotation: {rotation}, flip X: {flipX}, flip Y: {flipY}";
					Assert.That(transformed.PixelSize, Is.EqualTo(rotation % 180 == 0 ? new PixelSize(Width, Height) : new PixelSize(Height, Width)), $"Size of transformed bitmap is incorrect, {description}.");
					Assert.That(restored.PixelSize, Is.EqualTo(new PixelSize(Width, Height)), $"Size of restored bitmap is incorrect, {description}.");
					Assert.That(ReadPixels(restored), Is.EqualTo(pixels), $"Pixels should be restored, {description}.");
					if (!ReferenceEquals(restored, transformed) && !ReferenceEquals(restored, bitmap))
						restored.Dispose();
					if (!ReferenceEquals(transformed, bitmap))
						transformed.Dispose();
				}
			}
		});
	}
}
