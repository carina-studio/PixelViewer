using Avalonia.Media.Imaging;
using Carina.PixelViewer.Media;
using Carina.PixelViewer.Media.ImageEncoders;
using Carina.PixelViewer.ViewModels;
using CarinaStudio;
using CarinaStudio.Configuration;
using NUnit.Framework;
using SkiaSharp;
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
		this.Application.Settings.ResetValue(SettingKeys.MaxRenderedImagesMemoryUsageMB);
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


	// Save the image by the given command and get the 8-bit color of its center with its color space, which is null if there is no color space in the file.
	async Task<(int R, int G, int B, ColorSpace? ColorSpace)> SaveImageAsync(Session session, bool isFilteredImage)
	{
		// save
		bool? isSucceeded = null;
		void OnImageSavingCompleted(object? sender, Session.ImageSavingCompletedEventArgs e) => isSucceeded = e.IsSucceeded;
		var parameters = new Session.ImageSavingParams { Encoder = new PngImageEncoder(), FileName = Path.Combine(this.directoryPath.AsNonNull(), $"{Guid.NewGuid()}.png") };
		var command = isFilteredImage ? session.SaveFilteredImageCommand : session.SaveRenderedImageCommand;
		Assert.That(await WaitForConditionAsync(() => command.CanExecute(parameters), ConditionTimeout), Is.True, "Image should be able to be saved.");
		session.ImageSavingCompleted += OnImageSavingCompleted;
		command.Execute(parameters);
		Assert.That(await WaitForConditionAsync(() => isSucceeded is not null, ConditionTimeout), Is.True, "Saving should be completed.");
		session.ImageSavingCompleted -= OnImageSavingCompleted;
		Assert.That(isSucceeded, Is.True, "Image should be saved.");

		// load
		var data = await File.ReadAllBytesAsync(parameters.FileName, CancellationToken.None);
		using var codec = SKCodec.Create(new MemoryStream(data));
		using var bitmap = new SKBitmap(new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul));
		Assert.That(codec.GetPixels(bitmap.Info, bitmap.GetPixels()), Is.EqualTo(SKCodecResult.Success));
		var color = bitmap.GetPixel(bitmap.Width >> 1, bitmap.Height >> 1);
		var colorSpace = data.AsSpan().IndexOf("iCCP"u8) >= 0
			? ColorSpace.FromSkiaColorSpace(ColorSpaceSource.Embedded, null, codec.Info.ColorSpace, null)
			: null;
		return (color.Red, color.Green, color.Blue, colorSpace);
	}


	/// <summary>
	/// Test for saving the filtered image right after enabling color space management, which needs to wait for rendering and filtering the image again.
	/// </summary>
	[Test]
	public void SavingAfterEnablingColorSpaceManagementTest([Values] ColorSpaceConversionTiming timing) => this.TestOnApplicationThread(async () =>
	{
		// open image and apply filter
		var session = this.session.AsNonNull();
		this.SetColorSpaceSettings(false, timing, ColorSpace.Display_P3);
		await this.OpenImageAsync(session, 120, 100, 50);
		session.ColorSpace = cameraColorSpace;
		session.RedColorAdjustment = 0.2;
		Assert.That(await WaitForConditionAsync(() => session.IsFilteringRenderedImageNeeded && session.SaveFilteredImageCommand.CanExecute(new Session.ImageSavingParams()), ConditionTimeout), Is.True, "Image should be filtered.");
		Assert.That(session.GetColorSpaceOfImageToSave(false), Is.SameAs(cameraColorSpace));
		Assert.That(session.GetColorSpaceOfImageToSave(true), Is.SameAs(timing == ColorSpaceConversionTiming.BeforeApplyingFilters ? ColorSpace.Display_P3 : cameraColorSpace));

		// enable color space management
		this.Application.Settings.SetValue(SettingKeys.EnableColorSpaceManagement, true);
		await session.WaitForImageReadyAsync(CancellationToken.None);
		Assert.That(session.SaveFilteredImageCommand.CanExecute(new Session.ImageSavingParams()), Is.True, "Image should be able to be saved after waiting.");

		// save
		var (r, g, b, colorSpace) = await this.SaveImageAsync(session, true);
		VerifyColorSpace(colorSpace, ColorSpace.Display_P3);
		VerifyColor((r, g, b), GetDisplayedColor(session).GetValueOrDefault());
	});


	/// <summary>
	/// Test for saving the filtered image, whose colors should be same as the ones shown on the screen.
	/// </summary>
	[Test]
	public void SavingFilteredImageTest([Values] ColorSpaceConversionTiming timing, [Values] bool useLinearColorSpace) => this.TestOnApplicationThread(async () =>
	{
		// open image and apply filter
		var session = this.session.AsNonNull();
		this.SetColorSpaceSettings(true, timing, ColorSpace.Display_P3);
		await this.OpenImageAsync(session, 120, 100, 50);
		session.UseLinearColorSpace = useLinearColorSpace;
		session.RedColorAdjustment = 0.2;

		// save the image in the color space known by other applications, colors are converted only if they are linear or converted before filtering
		var isConvertedBeforeFiltering = timing == ColorSpaceConversionTiming.BeforeApplyingFilters;
		await VerifyAsync(isConvertedBeforeFiltering ? ColorSpace.Display_P3 : ColorSpace.Srgb);

		// save the image in the color space of camera
		session.ColorSpace = cameraColorSpace;
		await VerifyAsync(ColorSpace.Display_P3);

		// save the image in another color space, the frame of the first filtered image is used again
		session.ColorSpace = ColorSpace.AdobeRGB_1998;
		await VerifyAsync(isConvertedBeforeFiltering ? ColorSpace.Display_P3 : ColorSpace.AdobeRGB_1998);

		// save and compare with the image being shown
		async Task VerifyAsync(ColorSpace colorSpace)
		{
			// wait for the image
			await Task.Delay(1000);
			Assert.That(await WaitForConditionAsync(() => !session.IsProcessingImage && session.RenderedImage is not null, ConditionTimeout), Is.True, "Image should be shown.");
			var displayedColor = GetDisplayedColor(session).GetValueOrDefault();

			// save
			var (r, g, b, savedColorSpace) = await this.SaveImageAsync(session, true);
			VerifyColorSpace(savedColorSpace, colorSpace);
			(r, g, b) = colorSpace.CreateConverter(ColorSpace.Display_P3, false, false).Convert((byte)r, (byte)g, (byte)b);
			VerifyColor((r, g, b), displayedColor);
		}
	});


	/// <summary>
	/// Test for saving the image which needs conversion of color space without enough memory.
	/// </summary>
	[Test]
	public void SavingWithInsufficientMemoryTest() => this.TestOnApplicationThread(async () =>
	{
		// open image
		var session = this.session.AsNonNull();
		this.SetColorSpaceSettings(true, ColorSpaceConversionTiming.BeforeRenderingToDisplay, ColorSpace.Display_P3);
		await this.OpenImageAsync(session, 60, 100, 50);
		session.ColorSpace = cameraColorSpace;
		var (r, g, b) = cameraColorSpace.CreateConverter(ColorSpace.Display_P3, false, false).Convert((byte)60, (byte)100, (byte)50);
		Assert.That(await WaitForDisplayedColorAsync(session, r, g, b), Is.True);

		// save
		this.Application.Settings.SetValue(SettingKeys.MaxRenderedImagesMemoryUsageMB, 0);
		var (savedR, savedG, savedB, colorSpace) = await this.SaveImageAsync(session, false);
		VerifyColorSpace(colorSpace, ColorSpace.Display_P3);
		VerifyColor((savedR, savedG, savedB), (r, g, b));
	});


	/// <summary>
	/// Test for saving the rendered image in each color space.
	/// </summary>
	[Test]
	public void SavingRenderedImageTest([Values] ColorSpaceConversionTiming timing) => this.TestOnApplicationThread(async () =>
	{
		// open image
		var session = this.session.AsNonNull();
		this.SetColorSpaceSettings(true, timing, ColorSpace.Srgb);
		await this.OpenImageAsync(session, 60, 100, 50);

		// built-in color spaces should be kept, others should be converted to Display P3
		foreach (var (colorSpace, useLinearColorSpace, expectedColorSpace) in new[]
		{
			(ColorSpace.Srgb, false, ColorSpace.Srgb),
			(ColorSpace.Srgb, true, ColorSpace.Srgb),
			(ColorSpace.AdobeRGB_1998, false, ColorSpace.AdobeRGB_1998),
			(ColorSpace.AdobeRGB_1998, true, ColorSpace.AdobeRGB_1998),
			(cameraColorSpace, false, ColorSpace.Display_P3),
			(cameraColorSpace, true, ColorSpace.Display_P3),
		})
		{
			// change color space
			session.ColorSpace = colorSpace;
			session.UseLinearColorSpace = useLinearColorSpace;
			var (r, g, b) = colorSpace.CreateConverter(ColorSpace.Srgb, useLinearColorSpace, false).Convert((byte)60, (byte)100, (byte)50);
			Assert.That(await WaitForDisplayedColorAsync(session, r, g, b), Is.True, () => $"Color space of image should be changed, color: {GetDisplayedColor(session)}, expected: {(r, g, b)}.");

			// save
			var (savedR, savedG, savedB, savedColorSpace) = await this.SaveImageAsync(session, false);
			VerifyColorSpace(savedColorSpace, expectedColorSpace);
			(r, g, b) = colorSpace.CreateConverter(expectedColorSpace, useLinearColorSpace, false).Convert((byte)60, (byte)100, (byte)50);
			VerifyColor((savedR, savedG, savedB), (r, g, b));
		}
	});


	/// <summary>
	/// Test for saving the image with color space management disabled.
	/// </summary>
	[Test]
	public void SavingWithoutColorSpaceManagementTest() => this.TestOnApplicationThread(async () =>
	{
		var session = this.session.AsNonNull();
		this.SetColorSpaceSettings(false, ColorSpaceConversionTiming.BeforeRenderingToDisplay, ColorSpace.Display_P3);
		await this.OpenImageAsync(session, 60, 100, 50);
		session.ColorSpace = cameraColorSpace;
		session.UseLinearColorSpace = true;
		Assert.That(await WaitForDisplayedColorAsync(session, 60, 100, 50), Is.True);
		var (r, g, b, colorSpace) = await this.SaveImageAsync(session, false);
		Assert.That(colorSpace, Is.Null, "There should be no color space in the file.");
		Assert.That((r, g, b), Is.EqualTo((60, 100, 50)), "Pixels should be saved without conversion.");
	});


	// Change the settings of color space.
	void SetColorSpaceSettings(bool isColorSpaceManagementEnabled, ColorSpaceConversionTiming timing, ColorSpace screenColorSpace)
	{
		this.Application.Settings.SetValue(SettingKeys.EnableColorSpaceManagement, isColorSpaceManagementEnabled);
		this.Application.Settings.SetValue(SettingKeys.ColorSpaceConversionTiming, timing);
		this.Application.Settings.SetValue(SettingKeys.ScreenColorSpaceName, screenColorSpace.Name);
	}


	// Check whether the colors are same, which may differ by the rounding of conversion.
	static void VerifyColor((int R, int G, int B) color, (int R, int G, int B) expectedColor)
	{
		var maxDifference = Math.Max(Math.Abs(color.R - expectedColor.R), Math.Max(Math.Abs(color.G - expectedColor.G), Math.Abs(color.B - expectedColor.B)));
		Assert.That(maxDifference, Is.LessThanOrEqualTo(2), $"Incorrect color: {color}, expected: {expectedColor}.");
	}


	// Check whether the color space loaded from file is almost same as the given built-in one.
	static void VerifyColorSpace(ColorSpace? colorSpace, ColorSpace expectedColorSpace)
	{
		Assert.That(colorSpace, Is.Not.Null, "There should be a color space in the file.");
		Assert.That(ColorSpace.TryGetBuiltInColorSpace(colorSpace.AsNonNull(), out var builtInColorSpace), Is.True, "Color space should be a built-in one.");
		Assert.That(builtInColorSpace, Is.EqualTo(expectedColorSpace));
	}


	// Wait for the image to be shown with the given color, which may differ by the rounding of conversion.
	static Task<bool> WaitForDisplayedColorAsync(Session session, int r, int g, int b) => WaitForConditionAsync(() =>
		!session.IsRenderingImage
		&& GetDisplayedColor(session) is { } color
		&& Math.Abs(color.R - r) <= 1
		&& Math.Abs(color.G - g) <= 1
		&& Math.Abs(color.B - b) <= 1, ConditionTimeout);
}
