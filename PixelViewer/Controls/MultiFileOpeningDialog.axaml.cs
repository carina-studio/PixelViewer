using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Carina.PixelViewer.ViewModels;
using InputDialog = CarinaStudio.AppSuite.Controls.InputDialog;
using System.Threading;
using System.Threading.Tasks;

namespace Carina.PixelViewer.Controls;

/// <summary>
/// Dialog to select how to open multiple files.
/// </summary>
class MultiFileOpeningDialog : InputDialog
{
	/// <summary>
	/// Maximum number of files which can be opened in separate windows.
	/// </summary>
	public const int MaxFileCountInSeparateWindows = 4;


	// Static fields.
	static readonly StyledProperty<bool> CanCompareImagesProperty = AvaloniaProperty.Register<MultiFileOpeningDialog, bool>(nameof(CanCompareImages), true);
	static readonly StyledProperty<bool> CanOpenInSeparateWindowsProperty = AvaloniaProperty.Register<MultiFileOpeningDialog, bool>(nameof(CanOpenInSeparateWindows), true);
	static readonly StyledProperty<int> FileCountProperty = AvaloniaProperty.Register<MultiFileOpeningDialog, int>(nameof(FileCount));


	// Fields.
	readonly RadioButton compareImagesRadioButton;
	readonly RadioButton frameSequenceRadioButton;
	readonly RadioButton inSeparateWindowsRadioButton;
	readonly RadioButton openSeparatelyRadioButton;


	// Constructor.
	public MultiFileOpeningDialog()
	{
		AvaloniaXamlLoader.Load(this);
		this.compareImagesRadioButton = this.Get<RadioButton>(nameof(compareImagesRadioButton));
		this.frameSequenceRadioButton = this.Get<RadioButton>(nameof(frameSequenceRadioButton));
		this.inSeparateWindowsRadioButton = this.Get<RadioButton>(nameof(inSeparateWindowsRadioButton));
		this.openSeparatelyRadioButton = this.Get<RadioButton>(nameof(openSeparatelyRadioButton));
	}


	/// <summary>
	/// Check whether the files can be compared side by side or not.
	/// </summary>
	public bool CanCompareImages => this.GetValue(CanCompareImagesProperty);


	/// <summary>
	/// Check whether the files can be opened in separate windows or not.
	/// </summary>
	public bool CanOpenInSeparateWindows => this.GetValue(CanOpenInSeparateWindowsProperty);


	/// <summary>
	/// Get or set number of files to open.
	/// </summary>
	public int FileCount
	{
		get => this.GetValue(FileCountProperty);
		set => this.SetValue(FileCountProperty, value);
	}


	/// <inheritdoc/>
	protected override Task<object?> GenerateResultAsync(CancellationToken cancellationToken)
	{
		// select mode by the checked radio button
		MultiFileOpeningMode? mode = null;
		if (this.openSeparatelyRadioButton.IsChecked == true)
		{
			mode = this.CanOpenInSeparateWindows && this.inSeparateWindowsRadioButton.IsChecked == true
				? MultiFileOpeningMode.InSeparateWindows
				: MultiFileOpeningMode.InCurrentWindow;
		}
		else if (this.frameSequenceRadioButton.IsChecked == true)
			mode = MultiFileOpeningMode.FrameSequence;
		else if (this.CanCompareImages && this.compareImagesRadioButton.IsChecked == true)
			mode = MultiFileOpeningMode.CompareImages;

		// complete
		return Task.FromResult((object?)mode);
	}


	/// <inheritdoc/>
	protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
	{
		base.OnPropertyChanged(change);
		if (change.Property == FileCountProperty)
		{
			this.SetValue(CanCompareImagesProperty, this.FileCount is >= 2 and <= ComparisonSession.MaxImageCount);
			this.SetValue(CanOpenInSeparateWindowsProperty, this.FileCount <= MaxFileCountInSeparateWindows);
		}
	}
}
