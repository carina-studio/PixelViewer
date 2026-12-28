using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Carina.PixelViewer.Media;
using Carina.PixelViewer.Media.ImageEncoders;
using CarinaStudio;
using CarinaStudio.AppSuite;
using CarinaStudio.AppSuite.Controls;
using CarinaStudio.Configuration;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Carina.PixelViewer.Controls;

/// <summary>
/// Dialog for options of encoding image.
/// </summary>
class ImageEncodingOptionsDialog : InputDialog
{
	/// <summary>
	/// Property of <see cref="IsColorSpaceManagementEnabled"/>.
	/// </summary>
	public static readonly DirectProperty<ImageEncodingOptionsDialog, bool> IsColorSpaceManagementEnabledProperty = AvaloniaProperty.RegisterDirect<ImageEncodingOptionsDialog, bool>(nameof(IsColorSpaceManagementEnabled), it => it.isColorSpaceManagementEnabled);
	/// <summary>
	/// Property of <see cref="IsQualityLevelSupported"/>.
	/// </summary>
	public static readonly DirectProperty<ImageEncodingOptionsDialog, bool> IsQualityLevelSupportedProperty = AvaloniaProperty.RegisterDirect<ImageEncodingOptionsDialog, bool>(nameof(IsQualityLevelSupported), it => it.isQualityLevelSupported);


	/// <summary>
	/// Key of the state which keeps the name of color space chosen for the last image whose color space is not a built-in one.
	/// </summary>
	internal static readonly SettingKey<string> LatestColorSpaceNameKey = new("ImageEncodingOptionsDialog.LatestColorSpaceName", "");
	/// <summary>
	/// Key of the state which keeps the last quality level.
	/// </summary>
	/// <remarks>The name is the one used before sharing the dialog by all formats, so that the last quality level is kept after upgrading.</remarks>
	internal static readonly SettingKey<int> LatestQualityLevelKey = new("JpegImageEncodingOptionsDialog.LatestQualityLevel", 90);


	// Fields.
	readonly ComboBox colorSpaceComboBox;
	bool isColorSpaceManagementEnabled;
	bool isQualityLevelSupported;
	readonly Slider qualityLevelSlider;
	IDisposable? titleBindingToken;


	/// <summary>
	/// Initialize new <see cref="ImageEncodingOptionsDialog"/> instance.
	/// </summary>
	public ImageEncodingOptionsDialog()
	{
		// setup controls
		this.isColorSpaceManagementEnabled = this.Settings.GetValueOrDefault(SettingKeys.EnableColorSpaceManagement);
		AvaloniaXamlLoader.Load(this);
		this.colorSpaceComboBox = this.Get<ComboBox>(nameof(colorSpaceComboBox));
		this.qualityLevelSlider = this.Get<Slider>(nameof(qualityLevelSlider)).Also(it =>
		{
			it.Value = this.PersistentState.GetValueOrDefault(LatestQualityLevelKey);
		});
		this.SelectDefaultColorSpace();

		// attach to settings, which may be changed by the application options shown from this dialog
		this.Settings.SettingChanged += this.OnSettingChanged;
	}


	/// <summary>
	/// Get or set format of the file to be saved, which decides the title of dialog and the options to be shown.
	/// </summary>
	public FileFormat? FileFormat
	{
		get;
		set
		{
			// check state
			if (field == value)
				return;
			field = value;

			// update options
			this.SetAndRaise(IsQualityLevelSupportedProperty, ref this.isQualityLevelSupported, value == FileFormats.Jpeg);

			// update title
			this.titleBindingToken?.Dispose();
			this.titleBindingToken = value is not null
				? this.Bind(TitleProperty, this.Application.GetObservableString($"ImageEncodingOptionsDialog.Title.{value.Id}"))
				: null;
		}
	}


	/// <summary>
	/// Generate the options according to current choices of user, and save the choices to be restored next time.
	/// </summary>
	/// <returns>Options to encode image.</returns>
	internal ImageEncodingOptions GenerateOptions()
	{
		// select color space, the one of the image is kept without conversion if user doesn't choose another one
		ColorSpace? colorSpace = null;
		if (this.isColorSpaceManagementEnabled && this.colorSpaceComboBox.SelectedItem is ColorSpace selectedColorSpace)
		{
			if (!ColorSpace.TryGetBuiltInColorSpace(this.ImageColorSpace, out var builtInColorSpace))
			{
				this.PersistentState.SetValue(LatestColorSpaceNameKey, selectedColorSpace.Name);
				colorSpace = selectedColorSpace;
			}
			else if (!selectedColorSpace.Equals(builtInColorSpace))
				colorSpace = selectedColorSpace;
		}

		// select quality level
		var qualityLevel = (int)(this.qualityLevelSlider.Value + 0.5);
		if (this.isQualityLevelSupported)
			this.PersistentState.SetValue(LatestQualityLevelKey, qualityLevel);

		// create options
		return new()
		{
			ColorSpace = colorSpace,
			QualityLevel = qualityLevel,
		};
	}


	/// <inheritdoc/>
	protected override Task<object?> GenerateResultAsync(CancellationToken cancellationToken) =>
		Task.FromResult((object?)this.GenerateOptions());


	/// <summary>
	/// Get or set color space of the image to be saved, which decides the color space selected by default.
	/// </summary>
	public ColorSpace ImageColorSpace
	{
		get;
		set
		{
			if (field.Equals(value))
				return;
			field = value;
			this.SelectDefaultColorSpace();
		}
	} = ColorSpace.Default;


	/// <summary>
	/// Check whether color space management is enabled or not. The image is saved without color space if it is disabled.
	/// </summary>
	public bool IsColorSpaceManagementEnabled => this.isColorSpaceManagementEnabled;


	/// <summary>
	/// Check whether quality level is supported by the format of the file to be saved or not.
	/// </summary>
	public bool IsQualityLevelSupported => this.isQualityLevelSupported;


	/// <inheritdoc/>
	protected override void OnClosed(EventArgs e)
	{
		this.Settings.SettingChanged -= this.OnSettingChanged;
		this.titleBindingToken?.Dispose();
		base.OnClosed(e);
	}


	// Called when setting changed.
	void OnSettingChanged(object? sender, SettingChangedEventArgs e)
	{
		if (e.Key == SettingKeys.EnableColorSpaceManagement)
			this.SetAndRaise(IsColorSpaceManagementEnabledProperty, ref this.isColorSpaceManagementEnabled, (bool)e.Value.AsNonNull());
	}


	// Select the color space of the image if it is a built-in one, otherwise the one chosen for the last image which is not in a built-in color space.
	void SelectDefaultColorSpace()
	{
		if (!ColorSpace.TryGetBuiltInColorSpace(this.ImageColorSpace, out var colorSpace))
		{
			var latestColorSpaceName = this.PersistentState.GetValueOrDefault(LatestColorSpaceNameKey);
			colorSpace = ColorSpace.BuiltInColorSpaces.FirstOrDefault(it => it.Name == latestColorSpaceName) ?? this.ImageColorSpace.SelectOutputColorSpace();
		}
		this.colorSpaceComboBox.SelectedItem = colorSpace;
	}


	/// <summary>
	/// Show color space management settings in application options.
	/// </summary>
	public void ShowColorSpaceManagementOptions() =>
		_ = this.Application.ShowApplicationOptionsDialogAsync(ApplicationOptionsDialog.ColorSpaceManagementSection);
}
