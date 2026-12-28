using Avalonia.Controls;
using Carina.PixelViewer.Controls;
using Carina.PixelViewer.Media;
using CarinaStudio.Configuration;
using NUnit.Framework;
using SkiaSharp;

namespace Carina.PixelViewer.Test.Controls;

/// <summary>
/// Tests of <see cref="ImageEncodingOptionsDialog"/>.
/// </summary>
[TestFixture]
class ImageEncodingOptionsDialogTests : BaseTests
{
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
	/// Test for choosing color space of the image whose color space is a built-in one, the choice should not be remembered.
	/// </summary>
	[Test]
	public void BuiltInColorSpaceTest() => this.TestOnApplicationThread(() =>
	{
		// check default color space, which should not be affected by the one chosen for another image
		this.Application.PersistentState.SetValue(ImageEncodingOptionsDialog.LatestColorSpaceNameKey, ColorSpace.BT_2020.Name);
		var dialog = this.CreateDialog(FileFormats.Png, ColorSpace.AdobeRGB_1998);
		var comboBox = GetColorSpaceComboBox(dialog);
		Assert.That(comboBox.ItemsSource, Is.EqualTo(ColorSpace.BuiltInColorSpaces));
		Assert.That(comboBox.SelectedItem, Is.SameAs(ColorSpace.AdobeRGB_1998));
		Assert.That(dialog.GenerateOptions().ColorSpace, Is.Null, "Color space of the image should be kept.");

		// choose another one
		comboBox.SelectedItem = ColorSpace.Srgb;
		Assert.That(dialog.GenerateOptions().ColorSpace, Is.SameAs(ColorSpace.Srgb));
		Assert.That(this.Application.PersistentState.GetValueOrDefault(ImageEncodingOptionsDialog.LatestColorSpaceNameKey), Is.EqualTo(ColorSpace.BT_2020.Name));
		dialog = this.CreateDialog(FileFormats.Png, ColorSpace.AdobeRGB_1998);
		Assert.That(GetColorSpaceComboBox(dialog).SelectedItem, Is.SameAs(ColorSpace.AdobeRGB_1998));
	});


	/// <summary>
	/// Test for choosing color space of the image whose color space is not a built-in one, the choice should be remembered.
	/// </summary>
	[Test]
	public void CameraColorSpaceTest() => this.TestOnApplicationThread(() =>
	{
		// check default color space
		var dialog = this.CreateDialog(FileFormats.Jpeg, cameraColorSpace);
		Assert.That(GetColorSpaceComboBox(dialog).SelectedItem, Is.SameAs(ColorSpace.Display_P3));
		Assert.That(dialog.GenerateOptions().ColorSpace, Is.SameAs(ColorSpace.Display_P3));

		// choose another one, which is used by other formats next time
		GetColorSpaceComboBox(dialog).SelectedItem = ColorSpace.ProPhoto_RGB;
		Assert.That(dialog.GenerateOptions().ColorSpace, Is.SameAs(ColorSpace.ProPhoto_RGB));
		dialog = this.CreateDialog(FileFormats.Tiff, cameraColorSpace);
		Assert.That(GetColorSpaceComboBox(dialog).SelectedItem, Is.SameAs(ColorSpace.ProPhoto_RGB));

		// check the unknown color space
		this.Application.PersistentState.SetValue(ImageEncodingOptionsDialog.LatestColorSpaceNameKey, "Unknown");
		dialog = this.CreateDialog(FileFormats.Tiff, cameraColorSpace);
		Assert.That(GetColorSpaceComboBox(dialog).SelectedItem, Is.SameAs(ColorSpace.Display_P3));
	});


	/// <summary>
	/// Test for changing color space management while showing the dialog.
	/// </summary>
	[Test]
	public void ColorSpaceManagementTest() => this.TestOnApplicationThread(() =>
	{
		// disable
		this.Application.Settings.SetValue(SettingKeys.EnableColorSpaceManagement, false);
		var dialog = this.CreateDialog(FileFormats.Png, cameraColorSpace);
		Assert.That(dialog.IsColorSpaceManagementEnabled, Is.False);
		Assert.That(dialog.GenerateOptions().ColorSpace, Is.Null);
		Assert.That(this.Application.PersistentState.GetValueOrDefault(ImageEncodingOptionsDialog.LatestColorSpaceNameKey), Is.Empty, "The choice which user is unable to make should not be saved.");

		// enable
		this.Application.Settings.SetValue(SettingKeys.EnableColorSpaceManagement, true);
		Assert.That(dialog.IsColorSpaceManagementEnabled, Is.True);
		Assert.That(dialog.GenerateOptions().ColorSpace, Is.SameAs(ColorSpace.Display_P3));
	});


	// Create a dialog.
	ImageEncodingOptionsDialog CreateDialog(FileFormat fileFormat, ColorSpace imageColorSpace) =>
		new() { FileFormat = fileFormat, ImageColorSpace = imageColorSpace };


	// Get the combo box of color space.
	static ComboBox GetColorSpaceComboBox(ImageEncodingOptionsDialog dialog) =>
		dialog.Get<ComboBox>("colorSpaceComboBox");


	/// <summary>
	/// Test for quality level, which is supported and remembered by JPEG only.
	/// </summary>
	[Test]
	public void QualityLevelTest() => this.TestOnApplicationThread(() =>
	{
		// check other formats
		foreach (var fileFormat in new[] { FileFormats.Png, FileFormats.Tiff })
		{
			var dialog = this.CreateDialog(fileFormat, ColorSpace.Srgb);
			Assert.That(dialog.IsQualityLevelSupported, Is.False);
			dialog.Get<Slider>("qualityLevelSlider").Value = 50;
			dialog.GenerateOptions();
			Assert.That(this.Application.PersistentState.GetValueOrDefault(ImageEncodingOptionsDialog.LatestQualityLevelKey), Is.EqualTo(90));
		}

		// check JPEG
		var jpegDialog = this.CreateDialog(FileFormats.Jpeg, ColorSpace.Srgb);
		Assert.That(jpegDialog.IsQualityLevelSupported, Is.True);
		Assert.That(jpegDialog.GenerateOptions().QualityLevel, Is.EqualTo(90));
		jpegDialog.Get<Slider>("qualityLevelSlider").Value = 75;
		Assert.That(jpegDialog.GenerateOptions().QualityLevel, Is.EqualTo(75));
		Assert.That(this.CreateDialog(FileFormats.Jpeg, ColorSpace.Srgb).GenerateOptions().QualityLevel, Is.EqualTo(75));
	});


	/// <summary>
	/// Reset the settings and choices.
	/// </summary>
	[SetUp, TearDown]
	public void Reset() => this.TestOnApplicationThread(async () =>
	{
		await this.InitializeSubSystemsAsync();
		this.Application.PersistentState.ResetValue(ImageEncodingOptionsDialog.LatestColorSpaceNameKey);
		this.Application.PersistentState.ResetValue(ImageEncodingOptionsDialog.LatestQualityLevelKey);
		this.Application.Settings.ResetValue(SettingKeys.EnableColorSpaceManagement);
	});
}
