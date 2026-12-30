using SkiaSharp;
using System;
using System.IO;

namespace Carina.PixelViewer.Test.Media.Thumbnails;

/// <summary>
/// Images generated for testing thumbnails.
/// </summary>
static class ThumbnailTestImages
{
	// Create a bitmap which is red at the left half and blue at the right half.
	static SKBitmap CreateBitmap(int width, int height)
	{
		var bitmap = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
		using var canvas = new SKCanvas(bitmap);
		canvas.Clear(SKColors.Red);
		using var paint = new SKPaint { Color = SKColors.Blue };
		canvas.DrawRect(width / 2f, 0, width / 2f, height, paint);
		return bitmap;
	}


	/// <summary>
	/// Write a JPEG image.
	/// </summary>
	/// <param name="filePath">Path of file to write.</param>
	/// <param name="width">Width of image.</param>
	/// <param name="height">Height of image.</param>
	/// <param name="orientation">EXIF orientation, or 0 to write no EXIF.</param>
	public static void WriteJpeg(string filePath, int width, int height, ushort orientation = 0)
	{
		// encode
		using var bitmap = CreateBitmap(width, height);
		using var data = bitmap.Encode(SKEncodedImageFormat.Jpeg, 90);
		var jpeg = data.ToArray();
		if (orientation == 0)
		{
			File.WriteAllBytes(filePath, jpeg);
			return;
		}

		// insert APP1 segment of EXIF with orientation after the start of image
		byte[] exif =
		[
			0xff, 0xe1, 0x00, 0x22,
			(byte)'E', (byte)'x', (byte)'i', (byte)'f', 0x00, 0x00,
			(byte)'I', (byte)'I', 0x2a, 0x00, 0x08, 0x00, 0x00, 0x00,
			0x01, 0x00,
			0x12, 0x01, 0x03, 0x00, 0x01, 0x00, 0x00, 0x00, (byte)orientation, (byte)(orientation >> 8), 0x00, 0x00,
			0x00, 0x00, 0x00, 0x00,
		];
		using var stream = File.Create(filePath);
		stream.Write(jpeg, 0, 2);
		stream.Write(exif);
		stream.Write(jpeg.AsSpan(2));
	}


	/// <summary>
	/// Write a PNG image.
	/// </summary>
	/// <param name="filePath">Path of file to write.</param>
	/// <param name="width">Width of image.</param>
	/// <param name="height">Height of image.</param>
	public static void WritePng(string filePath, int width, int height)
	{
		using var bitmap = CreateBitmap(width, height);
		using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
		File.WriteAllBytes(filePath, data.ToArray());
	}
}
