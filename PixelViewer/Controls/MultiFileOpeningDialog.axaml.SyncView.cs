using ASControls = CarinaStudio.AppSuite.Controls;
using Avalonia;
using Avalonia.Controls;
using CarinaStudio;
using System;

namespace Carina.PixelViewer.Controls;

partial class MultiFileOpeningDialog
{
	// Static fields.
	static readonly StyledProperty<bool> CanOpenWithSyncViewProperty = AvaloniaProperty.Register<MultiFileOpeningDialog, bool>(nameof(CanOpenWithSyncView));
	static readonly StyledProperty<bool> IsOwnerFullScreenProperty = AvaloniaProperty.Register<MultiFileOpeningDialog, bool>(nameof(IsOwnerFullScreen));


	/// <summary>
	/// Check whether the files can be opened with Sync View or not.
	/// </summary>
	public bool CanOpenWithSyncView => this.GetValue(CanOpenWithSyncViewProperty);


	/// <summary>
	/// Check whether the owner window is in full screen on macOS or not, where it is alone in a space of its own so the files cannot be opened with Sync View.
	/// </summary>
	public bool IsOwnerFullScreen => this.GetValue(IsOwnerFullScreenProperty);


	// Called when number of files changed, to update the state of Sync View.
	partial void OnFileCountChangedForSyncView() =>
		this.UpdateCanOpenWithSyncView();


	// Called when the dialog has been opened, to update the state of Sync View by the owner window and select its layout.
	partial void OnOpenedForSyncView()
	{
		// check whether the owner window is in full screen on macOS
		this.SetValue(IsOwnerFullScreenProperty, Platform.IsMacOS && this.Owner is Window { WindowState: WindowState.FullScreen });
		this.UpdateCanOpenWithSyncView();

		// get the number of windows after opening, the other windows are laid out too
		var windowCount = Math.Max(this.Application.MainWindows.Count, this.FileCount);

		// select layout, windows are put side by side along the longer side of screen unless there are too many of them
		var screen = (this.Owner as WindowBase)?.Let(it => this.Screens.ScreenFromWindow(it)) ?? this.Screens.ScreenFromWindow(this);
		var isPortrait = screen is not null && screen.WorkingArea.Height > screen.WorkingArea.Width;
		var layout = windowCount >= 4
			? ASControls.MultiWindowLayout.Tile
			: isPortrait ? ASControls.MultiWindowLayout.Vertical : ASControls.MultiWindowLayout.Horizontal;
		var radioButtonName = layout switch
		{
			ASControls.MultiWindowLayout.Tile => "tileSyncViewLayoutRadioButton",
			ASControls.MultiWindowLayout.Vertical => "verticalSyncViewLayoutRadioButton",
			_ => "horizontalSyncViewLayoutRadioButton",
		};
		this.Get<RadioButton>(radioButtonName).IsChecked = true;
	}


	// Select the mode of Sync View if it is checked.
	partial void SelectSyncViewMode(ref MultiFileOpeningMode? mode)
	{
		// check state
		if (this.Get<RadioButton>("syncViewRadioButton").IsChecked != true || !this.CanOpenWithSyncView)
			return;

		// select layout
		if (this.Get<RadioButton>("verticalSyncViewLayoutRadioButton").IsChecked == true)
			this.SyncViewLayout = ASControls.MultiWindowLayout.Vertical;
		else if (this.Get<RadioButton>("tileSyncViewLayoutRadioButton").IsChecked == true)
			this.SyncViewLayout = ASControls.MultiWindowLayout.Tile;
		else
			this.SyncViewLayout = ASControls.MultiWindowLayout.Horizontal;
		mode = MultiFileOpeningMode.SyncView;
	}


	/// <summary>
	/// Get the layout of windows selected for Sync View.
	/// </summary>
	public ASControls.MultiWindowLayout SyncViewLayout { get; private set; } = ASControls.MultiWindowLayout.Horizontal;


	// Update whether the files can be opened with Sync View or not.
	void UpdateCanOpenWithSyncView() =>
		this.SetValue(CanOpenWithSyncViewProperty, this.FileCount <= MaxFileCountInSeparateWindows && !this.IsOwnerFullScreen);
}
