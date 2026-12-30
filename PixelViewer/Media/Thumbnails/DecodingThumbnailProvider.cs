using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using CarinaStudio;
using ImageMagick;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Carina.PixelViewer.Media.Thumbnails;

/// <summary>
/// <see cref="IThumbnailProvider"/> which decodes a file of known compressed format at a reduced scale.
/// </summary>
/// <remarks>The format is recognized from the data by SkiaSharp. Magick.NET is used only for the file extensions it is selected for, so that it never guesses the format of raw data.</remarks>
class DecodingThumbnailProvider : IThumbnailProvider
{
	// Constants.
	const long MaxPixelCount = 200_000_000;


	// Static fields.
	static readonly HashSet<string> MagickFileExtensions = new(StringComparer.OrdinalIgnoreCase) { ".avif", ".heic", ".heif", ".tif", ".tiff" };


	// Decode thumbnail by Magick.NET.
	static Bitmap? DecodeByMagick(string filePath, int maxPixelSize, CancellationToken cancellationToken)
	{
		// decode
		using var image = new MagickImage(filePath);
		cancellationToken.ThrowIfCancellationRequested();
		if ((long)image.Width * image.Height > MaxPixelCount)
			return null;

		// create thumbnail in orientation of image
		image.AutoOrient();
		image.Thumbnail((uint)maxPixelSize, (uint)maxPixelSize);
		cancellationToken.ThrowIfCancellationRequested();
		using var stream = new MemoryStream(image.ToByteArray(MagickFormat.Png));
		return new Bitmap(stream);
	}


	// Decode thumbnail by SkiaSharp.
	static Bitmap? DecodeBySkia(SKCodec codec, int maxPixelSize, CancellationToken cancellationToken)
	{
		// check size
		var info = codec.Info;
		if (info.Width <= 0 || info.Height <= 0 || (long)info.Width * info.Height > MaxPixelCount)
			return null;

		// select scale, JPEG can be decoded at a scale of N/8 directly
		var longerSide = Math.Max(info.Width, info.Height);
		var scale = 1f;
		if (codec.EncodedFormat == SKEncodedImageFormat.Jpeg)
		{
			for (var numerator = 1; numerator < 8; ++numerator)
			{
				if (longerSide * numerator >= maxPixelSize * 8)
				{
					scale = numerator / 8f;
					break;
				}
			}
		}
		var size = codec.GetScaledDimensions(scale);

		// decode
		var imageInfo = new SKImageInfo(size.Width, size.Height, SKColorType.Bgra8888, SKAlphaType.Premul, SKColorSpace.CreateSrgb());
		using var decodedBitmap = new SKBitmap(imageInfo);
		var result = codec.GetPixels(imageInfo, decodedBitmap.GetPixels());
		if (result != SKCodecResult.Success && result != SKCodecResult.IncompleteInput)
			return null;
		cancellationToken.ThrowIfCancellationRequested();

		// scale down
		var bitmap = decodedBitmap;
		SKBitmap? scaledBitmap = null;
		var decodedLongerSide = Math.Max(size.Width, size.Height);
		if (decodedLongerSide > maxPixelSize)
		{
			var scaledSize = ThumbnailBitmaps.SelectScaledSize(size.Width, size.Height, maxPixelSize);
			scaledBitmap = ThumbnailBitmaps.Resize(decodedBitmap, scaledSize.Width, scaledSize.Height);
			bitmap = scaledBitmap;
		}

		// create thumbnail in orientation of image
		try
		{
			var thumbnail = new Bitmap(PixelFormats.Bgra8888, AlphaFormat.Premul, bitmap.GetPixels(), new PixelSize(bitmap.Width, bitmap.Height), new Vector(96, 96), bitmap.RowBytes);
			Tiff.FromTiffOrientation((int)codec.EncodedOrigin, out var rotation, out var flipX, out var flipY);
			var transformedThumbnail = ThumbnailBitmaps.Transform(thumbnail, rotation, flipX, flipY);
			if (!ReferenceEquals(transformedThumbnail, thumbnail))
				thumbnail.Dispose();
			return transformedThumbnail;
		}
		finally
		{
			scaledBitmap?.Dispose();
		}
	}


	/// <inheritdoc/>
	public Task<ThumbnailResult?> GetThumbnailAsync(string filePath, int maxPixelSize, bool isImageSizeNeeded, CancellationToken cancellationToken) => Task.Run(() =>
	{
		// decode by SkiaSharp
		using (var data = SKData.Create(filePath))
		{
			if (data is null)
				return null;
			using var codec = SKCodec.Create(data);
			if (codec is not null)
				return DecodeBySkia(codec, maxPixelSize, cancellationToken)?.Let(it => new ThumbnailResult(it, null, false));
		}

		// decode by Magick.NET
		if (MagickFileExtensions.Contains(Path.GetExtension(filePath)))
			return DecodeByMagick(filePath, maxPixelSize, cancellationToken)?.Let(it => new ThumbnailResult(it, null, false));
		return (ThumbnailResult?)null;
	}, cancellationToken);


	/// <inheritdoc/>
	public bool IsFileParsed => false;


	/// <inheritdoc/>
	public bool IsImageSizeProvided => false;


	/// <inheritdoc/>
	public string Name => "Decoding";
}
