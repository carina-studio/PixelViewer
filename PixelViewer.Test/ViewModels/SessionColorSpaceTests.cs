using Avalonia.Media.Imaging;
using Carina.PixelViewer.Media;
using Carina.PixelViewer.Media.ImageEncoders;
using Carina.PixelViewer.ViewModels;
using CarinaStudio;
using CarinaStudio.Configuration;
using NUnit.Framework;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Carina.PixelViewer.Test.ViewModels;

/// <summary>
/// Tests of handling color space of image by <see cref="Session"/>.
/// </summary>
[TestFixture]
class SessionColorSpaceTests : BaseTests
{
	// Constants.
	const int ConditionTimeout = 10000;
	const int ImageHeight = 24;
	const int ImageWidth = 32;


	// Fields.
	string? directoryPath;
	Session? session;
	IDisposable? sessionActivationToken;


	/// <summary>
	/// Test for showing the image with the new color space of screen after changing it.
	/// </summary>
	[Test]
	public void ChangingScreenColorSpaceTest([Values] ColorSpaceConversionTiming timing) => this.TestOnApplicationThread(async () =>
	{
		// open image
		var session = this.session.AsNonNull();
		this.SetColorSpaceSettings(true, timing, ColorSpace.AdobeRGB_1998);
		await this.OpenImageAsync(session, 200, 100, 50);
		var (r, g, b) = ColorSpace.Srgb.CreateConverter(ColorSpace.AdobeRGB_1998, false, false).Convert((byte)200, (byte)100, (byte)50);
		Assert.That(await WaitForDisplayedColorAsync(session, r, g, b), Is.True, () => $"Image should be converted to the color space of screen, color: {GetDisplayedColor(session)}.");

		// change color space of screen and render again without releasing the image which has been converted
		this.SetColorSpaceSettings(true, timing, ColorSpace.Display_P3);
		session.UseLinearColorSpace = true;
		(r, g, b) = ColorSpace.Srgb.CreateConverter(ColorSpace.Display_P3, true, false).Convert((byte)200, (byte)100, (byte)50);
		Assert.That(await WaitForDisplayedColorAsync(session, r, g, b), Is.True, () => $"Image should be converted to the new color space of screen, color: {GetDisplayedColor(session)}, expected: {(r, g, b)}.");
	});


	/// <summary>
	/// Create session and directory for testing.
	/// </summary>
	[SetUp]
	public void CreateSession() => this.TestOnApplicationThread(async () =>
	{
		await this.InitializeSubSystemsAsync();
		this.directoryPath = Directory.CreateTempSubdirectory("PixelViewer-ColorSpace-").FullName;
		this.session = new Session(this.Application, null);
		this.sessionActivationToken = this.session.Activate();
	});


	/// <summary>
	/// Test for showing the image whose pixels are linear when its color space is the one of screen.
	/// </summary>
	[Test]
	public void DisplayingLinearImageTest([Values] ColorSpaceConversionTiming timing) => this.TestOnApplicationThread(async () =>
	{
		// open image
		var session = this.session.AsNonNull();
		this.SetColorSpaceSettings(true, timing, ColorSpace.Srgb);
		await this.OpenImageAsync(session, 128, 128, 128);
		Assert.That(session.ColorSpace, Is.EqualTo(ColorSpace.Srgb));
		Assert.That(await WaitForDisplayedColorAsync(session, 128, 128, 128), Is.True, () => $"Image should be shown without conversion, color: {GetDisplayedColor(session)}.");

		// treat the pixels as linear
		session.UseLinearColorSpace = true;
		Assert.That(await WaitForDisplayedColorAsync(session, 188, 188, 188), Is.True, () => $"Linear pixels should be converted, color: {GetDisplayedColor(session)}.");
	});


	/// <summary>
	/// Test for showing the image which needs no conversion of color space.
	/// </summary>
	[Test]
	public void DisplayingWithoutConversionTest([Values] ColorSpaceConversionTiming timing, [Values] bool isColorSpaceManagementEnabled) => this.TestOnApplicationThread(async () =>
	{
		var session = this.session.AsNonNull();
		this.SetColorSpaceSettings(isColorSpaceManagementEnabled, timing, isColorSpaceManagementEnabled ? ColorSpace.Srgb : ColorSpace.Display_P3);
		await this.OpenImageAsync(session, 200, 100, 50);
		Assert.That(await WaitForDisplayedColorAsync(session, 200, 100, 50), Is.True, () => $"Image should be shown without conversion, color: {GetDisplayedColor(session)}.");
	});


	/// <summary>
	/// Dispose session, delete directory and restore settings.
	/// </summary>
	[TearDown]
	public void DisposeSession() => this.TestOnApplicationThread(async () =>
	{
		// dispose session
		this.sessionActivationToken?.Dispose();
		this.session?.Dispose();

		// restore settings
		this.Application.Settings.ResetValue(SettingKeys.ColorSpaceConversionTiming);
		this.Application.Settings.ResetValue(SettingKeys.EnableColorSpaceManagement);
		this.Application.Settings.ResetValue(SettingKeys.ScreenColorSpaceName);

		// delete files
		foreach (var filePath in Directory.EnumerateFiles(this.directoryPath.AsNonNull()).ToArray())
			await DeleteFileAsync(filePath);
		Directory.Delete(this.directoryPath.AsNonNull());
	});


	// Get the 8-bit color of the center of the image being shown, or null if there is no image.
	static unsafe (int R, int G, int B)? GetDisplayedColor(Session session)
	{
		if (session.RenderedImage is not WriteableBitmap bitmap)
			return null;
		using var bitmapBuffer = bitmap.Lock();
		var row = (byte*)bitmapBuffer.Address + (bitmapBuffer.RowBytes * (bitmapBuffer.Size.Height >> 1));
		var x = bitmapBuffer.Size.Width >> 1;
		if (bitmapBuffer.Format.BitsPerPixel == 64)
		{
			var pixel = (ushort*)row + (x * 4);
			return (pixel[0] >> 8, pixel[1] >> 8, pixel[2] >> 8);
		}
		var pixel32 = row + (x * 4);
		return (pixel32[2], pixel32[1], pixel32[0]);
	}


	// Open an image in sRGB which is filled with the given color.
	async Task OpenImageAsync(Session session, byte r, byte g, byte b)
	{
		// generate file
		var filePath = Path.Combine(this.directoryPath.AsNonNull(), "image.png");
		using (var bitmapBuffer = new BitmapBuffer(BitmapFormat.Bgra32, ColorSpace.Srgb, ImageWidth, ImageHeight))
		{
			var pixels = bitmapBuffer.Memory.Span;
			for (var i = 0; i + 3 < pixels.Length; i += 4)
			{
				pixels[i] = b;
				pixels[i + 1] = g;
				pixels[i + 2] = r;
				pixels[i + 3] = 255;
			}
			await new PngImageEncoder().EncodeAsync(bitmapBuffer, new CarinaStudio.IO.FileStreamProvider(filePath), new() { ColorSpace = ColorSpace.Srgb }, CancellationToken.None);
		}

		// open file
		session.OpenSourceFileCommand.Execute(new Session.SourceFileParam { FileName = filePath });
		Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), true, ConditionTimeout), Is.True, "Cannot open source file.");
	}


	// Change the settings of color space.
	void SetColorSpaceSettings(bool isColorSpaceManagementEnabled, ColorSpaceConversionTiming timing, ColorSpace screenColorSpace)
	{
		this.Application.Settings.SetValue(SettingKeys.EnableColorSpaceManagement, isColorSpaceManagementEnabled);
		this.Application.Settings.SetValue(SettingKeys.ColorSpaceConversionTiming, timing);
		this.Application.Settings.SetValue(SettingKeys.ScreenColorSpaceName, screenColorSpace.Name);
	}


	// Wait for the image to be shown with the given color, which may differ by the rounding of conversion.
	static Task<bool> WaitForDisplayedColorAsync(Session session, int r, int g, int b) => WaitForConditionAsync(() =>
		!session.IsRenderingImage
		&& GetDisplayedColor(session) is { } color
		&& Math.Abs(color.R - r) <= 1
		&& Math.Abs(color.G - g) <= 1
		&& Math.Abs(color.B - b) <= 1, ConditionTimeout);
}
