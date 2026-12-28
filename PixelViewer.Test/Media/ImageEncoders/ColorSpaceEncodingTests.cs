using Avalonia;
using Carina.PixelViewer.Media;
using Carina.PixelViewer.Media.ImageEncoders;
using CarinaStudio.IO;
using NUnit.Framework;
using SkiaSharp;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Carina.PixelViewer.Test.Media.ImageEncoders;

/// <summary>
/// Tests of converting color space of image by <see cref="IImageEncoder"/>.
/// </summary>
[TestFixture]
class ColorSpaceEncodingTests : BaseTests
{
	// Implementation of IStreamProvider which counts the streams being opened.
	class CountingStreamProvider : IStreamProvider
	{
		/// <inheritdoc/>
		public bool CheckStreamAccess(StreamAccess access) => true;

		// Number of streams which have been opened.
		public int OpenedStreamCount { get; private set; }

		/// <inheritdoc/>
		public Task<Stream> OpenStreamAsync(StreamAccess access, CancellationToken token)
		{
			this.OpenedStreamCount += 1;
			return Task.FromResult<Stream>(new MemoryStream());
		}
	}


	// Constants.
	const int ImageHeight = 31;
	const int ImageWidth = 45;


	// Static fields.
	static readonly ColorSpace cameraColorSpace = ColorSpace.FromMatrixToXyz(
		ColorSpaceSource.Embedded,
		"Camera",
		new SKColorSpaceXyz(
			0.9f, 0.2f, 0.1f,
			0.4f, 0.7f, 0.05f,
			0.02f, 0.05f, 0.5f),
		SKColorSpaceTransferFn.Linear,
		null);


	/// <summary>
	/// Test for cancelling before converting color space, the stream should not be opened to prevent clearing the existing file.
	/// </summary>
	[Test]
	public void CancellationTest() => this.TestOnApplicationThread(async () =>
	{
		// encode with cancelled token
		using var bitmapBuffer = CreateBitmapBuffer(BitmapFormat.Bgra32, cameraColorSpace);
		var streamProvider = new CountingStreamProvider();
		var isCancelled = false;
		try
		{
			await new PngImageEncoder().EncodeAsync(bitmapBuffer, streamProvider, new() { ColorSpace = ColorSpace.Display_P3 }, new CancellationToken(true));
		}
		catch (OperationCanceledException)
		{
			isCancelled = true;
		}

		// verify
		Assert.That(isCancelled, Is.True);
		Assert.That(streamProvider.OpenedStreamCount, Is.EqualTo(0));
	});


	/// <summary>
	/// Test for converting color space of image, the saved image should be same as saving the image which is converted beforehand.
	/// </summary>
	[Test]
	public void ConversionTest([Values("JPEG", "PNG", "TIFF")] string format, [Values] BitmapFormat bitmapFormat, [Values(0, 90)] int orientation, [Values] bool isClipped) => this.TestOnApplicationThread(async () =>
	{
		// prepare
		using var fullBitmapBuffer = CreateBitmapBuffer(bitmapFormat, cameraColorSpace);
		using var bitmapBuffer = isClipped ? fullBitmapBuffer.Clip(new PixelRect(3, 5, ImageWidth - 10, ImageHeight - 8)) : fullBitmapBuffer.Share();
		using var convertedBitmapBuffer = new BitmapBuffer(bitmapFormat, ColorSpace.Display_P3, bitmapBuffer.Width, bitmapBuffer.Height);
		await bitmapBuffer.ConvertToColorSpaceAsync(convertedBitmapBuffer, false, false, CancellationToken.None);

		// encode
		var options = new ImageEncodingOptions { ColorSpace = ColorSpace.Display_P3, Orientation = orientation, QualityLevel = 90 };
		var data = await EncodeAsync(CreateEncoder(format), bitmapBuffer, options);
		var expectedData = await EncodeAsync(CreateEncoder(format), convertedBitmapBuffer, options);
		Assert.That(data, Is.EqualTo(expectedData));

		// the source should be kept
		Assert.That(bitmapBuffer.ColorSpace, Is.SameAs(cameraColorSpace));
		using var originalBitmapBuffer = CreateBitmapBuffer(bitmapFormat, cameraColorSpace);
		Assert.That(fullBitmapBuffer.Memory.Span.SequenceEqual(originalBitmapBuffer.Memory.Span), Is.True);
	});


	// Create a buffer of image whose pixels are different from each other, with white pixel at top-left.
	static BitmapBuffer CreateBitmapBuffer(BitmapFormat format, ColorSpace colorSpace)
	{
		var bitmapBuffer = new BitmapBuffer(format, colorSpace, ImageWidth, ImageHeight);
		var pixels = bitmapBuffer.Memory.Span;
		new Random(1).NextBytes(pixels);
		var pixelStride = format.GetByteSize();
		pixels[..pixelStride].Fill(255);
		for (var offset = 0; offset < pixels.Length; offset += pixelStride)
			pixels.Slice(offset + (pixelStride / 4 * 3), pixelStride / 4).Fill(255);
		return bitmapBuffer;
	}


	// Create an encoder.
	static IImageEncoder CreateEncoder(string format) => format switch
	{
		"JPEG" => new JpegImageEncoder(),
		"PNG" => new PngImageEncoder(),
		"RAW" => new RawBgraImageEncoder(),
		_ => new TiffImageEncoder(),
	};


	// Encode an image.
	static async Task<byte[]> EncodeAsync(IImageEncoder encoder, IBitmapBuffer bitmapBuffer, ImageEncodingOptions options)
	{
		var streamProvider = new MemoryStreamProvider();
		await encoder.EncodeAsync(bitmapBuffer, streamProvider, options, CancellationToken.None);
		return streamProvider.ToByteArray();
	}


	/// <summary>
	/// Initialize for testing.
	/// </summary>
	[OneTimeSetUp]
	public void Initialize() => this.TestOnApplicationThread(this.InitializeSubSystemsAsync);


	/// <summary>
	/// Test for saving image whose colors are linear no matter what its color space is.
	/// </summary>
	[Test]
	public void LinearColorTest([Values("JPEG", "PNG", "TIFF")] string format) => this.TestOnApplicationThread(async () =>
	{
		using var bitmapBuffer = CreateBitmapBuffer(BitmapFormat.Bgra64, ColorSpace.Srgb);
		using var convertedBitmapBuffer = new BitmapBuffer(BitmapFormat.Bgra64, ColorSpace.Srgb, ImageWidth, ImageHeight);
		await bitmapBuffer.ConvertToColorSpaceAsync(convertedBitmapBuffer, true, false, CancellationToken.None);
		var options = new ImageEncodingOptions { ColorSpace = ColorSpace.Srgb, QualityLevel = 90 };
		var data = await EncodeAsync(CreateEncoder(format), bitmapBuffer, options with { IsSourceColorLinear = true });
		Assert.That(data, Is.EqualTo(await EncodeAsync(CreateEncoder(format), convertedBitmapBuffer, options)));
		Assert.That(data, Is.Not.EqualTo(await EncodeAsync(CreateEncoder(format), bitmapBuffer, options)));
	});


	/// <summary>
	/// Test for saving image without conversion.
	/// </summary>
	[Test]
	public void NoConversionTest() => this.TestOnApplicationThread(async () =>
	{
		// save without color space, or with the color space of image
		using var bitmapBuffer = CreateBitmapBuffer(BitmapFormat.Bgra32, ColorSpace.AdobeRGB_1998);
		foreach (var colorSpace in new[] { null, ColorSpace.AdobeRGB_1998 })
		{
			var data = await EncodeAsync(CreateEncoder("PNG"), bitmapBuffer, new() { ColorSpace = colorSpace });
			VerifyPixels(data);
		}

		// save by the format which doesn't support color space
		var rawData = await EncodeAsync(CreateEncoder("RAW"), bitmapBuffer, new() { ColorSpace = ColorSpace.Display_P3, IsSourceColorLinear = true });
		Assert.That(rawData, Is.EqualTo(bitmapBuffer.Memory.ToArray()));

		// check whether pixels of PNG are same as the ones of image
		void VerifyPixels(byte[] data)
		{
			using var codec = SKCodec.Create(new MemoryStream(data));
			var pixels = new byte[ImageWidth * ImageHeight * 4];
			unsafe
			{
				fixed (byte* pixelsPtr = pixels)
					Assert.That(codec.GetPixels(new SKImageInfo(ImageWidth, ImageHeight, SKColorType.Bgra8888, SKAlphaType.Unpremul), (IntPtr)pixelsPtr), Is.EqualTo(SKCodecResult.Success));
			}
			Assert.That(pixels, Is.EqualTo(bitmapBuffer.Memory.ToArray()));
		}
	});
}
