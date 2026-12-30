using Avalonia;
using Carina.PixelViewer.Media.Thumbnails;
using NUnit.Framework;
using System;
using System.IO;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;

namespace Carina.PixelViewer.Test.Media.Thumbnails;

/// <summary>
/// Tests of <see cref="DecodingThumbnailProvider"/>, <see cref="EmbeddedThumbnailProvider"/> and <see cref="MacOSImageIOThumbnailProvider"/>.
/// </summary>
[TestFixture]
class ThumbnailProviderTests : BaseTests
{
	// Constants.
	const int MaxPixelSize = 64;


	// Fields.
	string? directoryPath;


	/// <summary>
	/// Create the directory for testing.
	/// </summary>
	[SetUp]
	public void CreateDirectory()
	{
		this.directoryPath = Path.Combine(Path.GetTempPath(), $"PixelViewer-{nameof(ThumbnailProviderTests)}-{Guid.NewGuid():N}");
		Directory.CreateDirectory(this.directoryPath);
	}


	// Create the test images, and return their paths.
	(string Jpeg, string RotatedJpeg, string Png, string Raw) CreateImages()
	{
		var directoryPath = this.directoryPath ?? throw new AssertionException("No directory for testing.");
		var jpegFilePath = Path.Combine(directoryPath, "landscape.jpg");
		var rotatedJpegFilePath = Path.Combine(directoryPath, "rotated.jpg");
		var pngFilePath = Path.Combine(directoryPath, "portrait.png");
		var rawFilePath = Path.Combine(directoryPath, "dump.raw");
		ThumbnailTestImages.WriteJpeg(jpegFilePath, 800, 400);
		ThumbnailTestImages.WriteJpeg(rotatedJpegFilePath, 800, 400, 6);
		ThumbnailTestImages.WritePng(pngFilePath, 300, 600);
		var rawData = new byte[4096];
		this.Random.NextBytes(rawData);
		File.WriteAllBytes(rawFilePath, rawData);
		return (jpegFilePath, rotatedJpegFilePath, pngFilePath, rawFilePath);
	}


	/// <summary>
	/// Test for <see cref="DecodingThumbnailProvider"/>.
	/// </summary>
	[Test]
	public void DecodingTest()
	{
		this.TestOnApplicationThread(async () =>
		{
			var (jpeg, rotatedJpeg, png, raw) = this.CreateImages();
			var provider = new DecodingThumbnailProvider();
			Assert.That((await provider.GetThumbnailAsync(jpeg, MaxPixelSize, false, CancellationToken.None))?.Thumbnail?.PixelSize, Is.EqualTo(new PixelSize(64, 32)), "Thumbnail of JPEG should be scaled down.");
			Assert.That((await provider.GetThumbnailAsync(rotatedJpeg, MaxPixelSize, false, CancellationToken.None))?.Thumbnail?.PixelSize, Is.EqualTo(new PixelSize(32, 64)), "Thumbnail of JPEG should be rotated.");
			Assert.That((await provider.GetThumbnailAsync(png, MaxPixelSize, false, CancellationToken.None))?.Thumbnail?.PixelSize, Is.EqualTo(new PixelSize(32, 64)), "Thumbnail of PNG should be scaled down.");
			Assert.That(await provider.GetThumbnailAsync(raw, MaxPixelSize, false, CancellationToken.None), Is.Null, "Raw data should not be decoded.");
		});
	}


	/// <summary>
	/// Delete the directory for testing.
	/// </summary>
	[TearDown]
	public async Task DeleteTestDirectoryAsync()
	{
		if (this.directoryPath is not null)
		{
			await DeleteDirectoryAsync(this.directoryPath);
			this.directoryPath = null;
		}
	}


	/// <summary>
	/// Test for <see cref="EmbeddedThumbnailProvider"/>.
	/// </summary>
	[Test]
	public void EmbeddedTest()
	{
		this.TestOnApplicationThread(async () =>
		{
			await this.InitializeSubSystemsAsync();
			var (jpeg, rotatedJpeg, _, raw) = this.CreateImages();
			var provider = new EmbeddedThumbnailProvider(this.Application);
			var result = await provider.GetThumbnailAsync(jpeg, MaxPixelSize, true, CancellationToken.None);
			Assert.That(result?.ImageSize, Is.EqualTo(new PixelSize(800, 400)), "Size of JPEG should be reported.");
			result = await provider.GetThumbnailAsync(rotatedJpeg, MaxPixelSize, true, CancellationToken.None);
			Assert.That(result?.ImageSize, Is.EqualTo(new PixelSize(400, 800)), "Size of rotated JPEG should be reported as it is shown.");
			result = await provider.GetThumbnailAsync(raw, MaxPixelSize, true, CancellationToken.None);
			Assert.That(result?.ImageSize, Is.Null, "No size should be reported for raw data.");
		});
	}


	/// <summary>
	/// Test for <see cref="MacOSImageIOThumbnailProvider"/>.
	/// </summary>
	[Test]
	[SupportedOSPlatform("macos")]
	public void MacOSImageIOTest()
	{
		if (!OperatingSystem.IsMacOS())
		{
			Assert.Ignore("ImageIO is available on macOS only.");
			return;
		}
		this.TestOnApplicationThread(async () =>
		{
			var (jpeg, rotatedJpeg, png, raw) = this.CreateImages();
			var provider = new MacOSImageIOThumbnailProvider();
			Assert.That((await provider.GetThumbnailAsync(jpeg, MaxPixelSize, false, CancellationToken.None))?.Thumbnail?.PixelSize, Is.EqualTo(new PixelSize(64, 32)), "Thumbnail of JPEG should be created.");
			Assert.That((await provider.GetThumbnailAsync(rotatedJpeg, MaxPixelSize, false, CancellationToken.None))?.Thumbnail?.PixelSize, Is.EqualTo(new PixelSize(32, 64)), "Thumbnail of JPEG should be rotated.");
			Assert.That((await provider.GetThumbnailAsync(png, MaxPixelSize, false, CancellationToken.None))?.Thumbnail?.PixelSize, Is.EqualTo(new PixelSize(32, 64)), "Thumbnail of PNG should be created.");
			Assert.That(await provider.GetThumbnailAsync(raw, MaxPixelSize, false, CancellationToken.None), Is.Null, "Raw data should not be decoded.");
		});
	}
}
