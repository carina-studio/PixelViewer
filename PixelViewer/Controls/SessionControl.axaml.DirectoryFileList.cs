using ASControls = CarinaStudio.AppSuite.Controls;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Carina.PixelViewer.IO;
using Carina.PixelViewer.ViewModels;
using CarinaStudio;
using CarinaStudio.Collections;
using CarinaStudio.Threading;
using CarinaStudio.Windows.Input;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;

namespace Carina.PixelViewer.Controls;

partial class SessionControl
{
	// Constants.
	const double DirectoryFileDraggingThreshold = 4;


	// Fields.
	DirectoryFileListViewModel? attachedDirectoryFileList;
	readonly ContextMenu directoryFileActionsMenu;
	IList<IFileInfo> directoryFileActionsMenuTargets = [];
	readonly ListBox directoryFileListBox;
	readonly Control directoryFileListPanel;
	PointerPressedEventArgs? directoryFilePressedEventArgs;
	Point directoryFilePressedPosition;
	readonly ToggleButton directoryFileSortingButton;
	readonly ContextMenu directoryFileSortingMenu;
	bool isDeferringDirectoryFileSelection;
	bool isDraggingDirectoryFiles;
	IFileInfo? pressedDirectoryFile;


	// Attach to view-model of files in directory of source.
	void AttachToDirectoryFileList(DirectoryFileListViewModel viewModel)
	{
		// attach
		this.attachedDirectoryFileList = viewModel;
		viewModel.PropertyChanged += this.OnDirectoryFileListViewModelPropertyChanged;
		(viewModel.Files as INotifyCollectionChanged)?.CollectionChanged += this.OnDirectoryFilesChanged;

		// show the opened file, the list is shown for the first time in this control
		if (viewModel.IsPanelVisible)
			this.ScheduleScrollingToOpenedDirectoryFile();
	}


	// Detach from view-model of files in directory of source.
	void DetachFromDirectoryFileList(DirectoryFileListViewModel viewModel)
	{
		viewModel.PropertyChanged -= this.OnDirectoryFileListViewModelPropertyChanged;
		(viewModel.Files as INotifyCollectionChanged)?.CollectionChanged -= this.OnDirectoryFilesChanged;
		if (this.attachedDirectoryFileList == viewModel)
			this.attachedDirectoryFileList = null;
		this.directoryFileActionsMenuTargets = [];
		this.ResetDirectoryFilePressing();
	}


	// Find the file shown by the item which contains given element of the list.
	static IFileInfo? FindDirectoryFile(object? source) =>
		(source as Visual)?.FindAncestorOfType<ListBoxItem>(true)?.DataContext as IFileInfo;


	// Get paths of given files.
	static IList<string> GetDirectoryFilePaths(IList<IFileInfo> files)
	{
		var filePaths = new string[files.Count];
		for (var i = files.Count - 1; i >= 0; --i)
			filePaths[i] = files[i].Path;
		return filePaths;
	}


	// Get the selected files in the order they are listed.
	IList<IFileInfo> GetSelectedDirectoryFiles()
	{
		// get selected items
		var selectedItems = this.directoryFileListBox.SelectedItems;
		if (selectedItems is null || selectedItems.Count == 0 || this.attachedDirectoryFileList is not { } fileList)
			return [];
		var selectedItemSet = new HashSet<object>(ReferenceEqualityComparer.Instance);
		foreach (var item in selectedItems)
		{
			if (item is not null)
				selectedItemSet.Add(item);
		}

		// collect files in listed order
		var files = new List<IFileInfo>(selectedItemSet.Count);
		foreach (var file in fileList.Files)
		{
			if (selectedItemSet.Contains(file))
				files.Add(file);
		}
		return files;
	}


	// Check whether files dragged from the list of this control are being dragged over the list itself.
	bool IsDraggingDirectoryFilesOverList(DragEventArgs e) =>
		this.isDraggingDirectoryFiles
		&& e.Source is Visual source
		&& (source == this.directoryFileListPanel || this.directoryFileListPanel.IsVisualAncestorOf(source));


	// Check whether the focus is in the list of files in directory or not.
	bool IsFocusedOnDirectoryFileList => this.attachedWindow?.FocusManager.GetFocusedElement() is Visual focusedVisual
		&& (focusedVisual == this.directoryFileListPanel || this.directoryFileListPanel.IsVisualAncestorOf(focusedVisual));


	// Move given files in directory to the trash after confirmation, then ask whether to close the tab if any of the files is opened.
	async Task MoveDirectoryFilesToTrashAsync(IList<IFileInfo> files)
	{
		// check state
		if (this.attachedWindow is null || this.DataContext is not Session session || files.IsEmpty())
			return;

		// report the first restriction which prevents a file from being moved, no file is moved then
		var app = this.Application;
		foreach (var file in files)
		{
			FileTrash.Restriction restriction;
			try
			{
				restriction = await FileTrash.CheckRestrictionAsync(file.Path, CancellationToken.None);
			}
			catch (Exception ex)
			{
				this.Logger.LogWarning(ex, "Move to trash: '{filePath}' [unable_to_check_restriction]", file.Path);
				restriction = FileTrash.Restriction.None;
			}
			if (restriction == FileTrash.Restriction.None)
				continue;
			if (this.attachedWindow is null)
				return;
			await new ASControls.MessageDialog
			{
				Icon = ASControls.MessageDialogIcon.Warning,
				Message = new FormattedString().Also(it =>
				{
					it.Arg1 = file.Name;
					it.Bind(FormattedString.FormatProperty, app.GetObservableString(restriction == FileTrash.Restriction.Locked
						? "SessionControl.DirectoryFileList.CannotMoveLockedFileToTrash"
						: "SessionControl.DirectoryFileList.NoPermissionToMoveFileToTrash"));
				}),
			}.ShowDialog(this.attachedWindow);
			return;
		}

		// confirm moving to trash
		if (this.attachedWindow is null)
			return;
		var confirmationResult = await new ASControls.MessageDialog
		{
			Buttons = ASControls.MessageDialogButtons.YesNo,
			Icon = ASControls.MessageDialogIcon.Question,
			Message = new FormattedString().Also(it =>
			{
				it.Arg1 = files.Count == 1 ? files[0].Name : files.Count;
				it.Bind(FormattedString.FormatProperty, app.GetObservableString(files.Count == 1
					? "SessionControl.DirectoryFileList.ConfirmMovingToTrash"
					: "SessionControl.DirectoryFileList.ConfirmMovingToTrash.Multiple"));
			}),
		}.ShowDialog(this.attachedWindow);
		if (confirmationResult != ASControls.MessageDialogResult.Yes)
			return;

		// move to trash
		var failedFiles = new List<IFileInfo>();
		IFileInfo? movedOpenedFile = null;
		foreach (var file in files)
		{
			var isOpened = file.IsOpened;
			try
			{
				await FileTrash.MoveToTrashAsync(file.Path, CancellationToken.None);
				this.Logger.LogDebug("Move to trash: '{filePath}' [ok]", file.Path);
			}
			catch (Exception ex)
			{
				this.Logger.LogWarning(ex, "Move to trash: '{filePath}' [failed]", file.Path);
				failedFiles.Add(file);
				continue;
			}
			if (isOpened)
				movedOpenedFile ??= file;
		}

		// report files which cannot be moved
		// ReSharper disable once SuspiciousTypeConversion.Global
		if (failedFiles.IsNotEmpty() && this.attachedWindow is ASControls.INotificationPresenter notificationPresenter)
		{
			notificationPresenter.AddNotification(new ASControls.Notification().Also(notification =>
			{
				notification.BindToResource(ASControls.Notification.IconProperty, this, "Image/Icon.Error.Colored.Gradient");
				notification.Bind(ASControls.Notification.MessageProperty, new FormattedString().Also(it =>
				{
					it.BindToResource(FormattedString.FormatProperty, this, failedFiles.Count == 1
						? "String/SessionControl.DirectoryFileList.MovingToTrashFailed"
						: "String/SessionControl.DirectoryFileList.MovingToTrashFailed.Multiple");
					it.Arg1 = failedFiles.Count == 1 ? failedFiles[0].Name : failedFiles.Count;
				}));
			}));
		}

		// ask whether to close the tab which has opened any of the files
		if (movedOpenedFile is null || this.attachedWindow is null || this.DataContext != session)
			return;
		var closingResult = await new ASControls.MessageDialog
		{
			Buttons = ASControls.MessageDialogButtons.YesNo,
			CustomNoText = app.GetObservableString("SessionControl.DirectoryFileList.KeepTab"),
			CustomYesText = app.GetObservableString("Common.CloseTab"),
			Icon = ASControls.MessageDialogIcon.Question,
			Message = new FormattedString().Also(it =>
			{
				it.Arg1 = movedOpenedFile.Name;
				it.Bind(FormattedString.FormatProperty, app.GetObservableString("SessionControl.DirectoryFileList.CloseTabAfterMovingToTrash"));
			}),
		}.ShowDialog(this.attachedWindow);
		if (closingResult != ASControls.MessageDialogResult.Yes || this.DataContext != session)
			return;

		// close the tab
		var tabItem = this.FindLogicalAncestorOfType<TabItem>();
		if (tabItem is not null)
			(this.attachedWindow as MainWindow)?.CloseMainTabItemCommand.TryExecute(tabItem);
	}


	// Called when clicking the menu item to copy path of file.
	void OnCopyDirectoryFilePathMenuItemClick(object? sender, RoutedEventArgs e)
	{
		var files = this.directoryFileActionsMenuTargets;
		if (files.IsNotEmpty())
			_ = TopLevel.GetTopLevel(this)?.Clipboard?.SetTextAsync(string.Join(Environment.NewLine, GetDirectoryFilePaths(files)));
	}


	// Called when the menu of actions of file closed.
	void OnDirectoryFileActionsMenuClosed(object? sender, RoutedEventArgs e) => this.SynchronizationContext.Post(() =>
		this.OnDirectoryFileListBoxFocusWithinChanged(this.directoryFileListBox.IsKeyboardFocusWithin));


	// Called when context menu is requested on the list of files.
	void OnDirectoryFileListBoxContextRequested(object? sender, ContextRequestedEventArgs e)
	{
		// find file
		e.Handled = true;
		var file = FindDirectoryFile(e.Source);
		if (file is null)
			return;

		// act on the selected files if the file is one of them, otherwise select the file only
		if (this.directoryFileListBox.SelectedItems?.Contains(file) != true)
		{
			this.directoryFileListBox.UnselectAll();
			this.directoryFileListBox.SelectedItem = file;
		}
		this.directoryFileActionsMenuTargets = this.GetSelectedDirectoryFiles();

		// show menu
		this.directoryFileActionsMenu.PlacementTarget = this.directoryFileListBox;
		this.directoryFileActionsMenu.Open(this.directoryFileListBox);
	}


	// Called when double-tapped on the list of files.
	void OnDirectoryFileListBoxDoubleTapped(object? sender, TappedEventArgs e)
	{
		// find file
		var file = FindDirectoryFile(e.Source);
		if (file is null)
			return;

		// open file in current session
		e.Handled = true;
		_ = this.OpenFilesAsync([ file.Path ], false);
	}


	// Called when the focus enters or leaves the list of files.
	void OnDirectoryFileListBoxFocusWithinChanged(bool isFocusWithin)
	{
		// clear selection after the focus has left the list, but not when it moves into the menu of a file
		if (isFocusWithin || this.directoryFileActionsMenu.IsOpen)
			return;
		this.directoryFileListBox.UnselectAll();
	}


	// Called when key down on the list of files, before the list box handles the key itself.
	void OnDirectoryFileListBoxKeyDown(object? sender, KeyEventArgs e)
	{
		// select all files
		if (e.Key == Key.A && e.KeyModifiers == (OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control))
		{
			e.Handled = true;
			this.directoryFileListBox.SelectAll();
			return;
		}

		// check key of moving to trash
		var isMovingToTrashKey = OperatingSystem.IsMacOS()
			? e.Key == Key.Back && e.KeyModifiers == KeyModifiers.Meta
			: e.Key == Key.Delete && e.KeyModifiers == KeyModifiers.None;
		if (!isMovingToTrashKey)
			return;

		// move selected files to trash
		var files = this.GetSelectedDirectoryFiles();
		if (files.IsEmpty())
			return;
		e.Handled = true;
		_ = this.MoveDirectoryFilesToTrashAsync(files);
	}


	// Called when key up on the list of files, before the list box handles the key itself.
	void OnDirectoryFileListBoxKeyUp(object? sender, KeyEventArgs e)
	{
		// check key
		if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None)
			return;

		// open selected files in current session
		var files = this.GetSelectedDirectoryFiles();
		if (files.IsEmpty())
			return;
		e.Handled = true;
		_ = this.OpenFilesAsync(GetDirectoryFilePaths(files), false);
	}


	// Called when pointer moved on the list of files, before the list box handles the event itself.
	void OnDirectoryFileListBoxPointerMoved(object? sender, PointerEventArgs e)
	{
		// check state, dragging files is not supported properly on Linux
		if (Platform.IsLinux
		    || this.isDraggingDirectoryFiles
		    || this.directoryFilePressedEventArgs is not { } pressedEventArgs
		    || this.pressedDirectoryFile is not { } pressedFile)
		{
			return;
		}
		if (!e.GetCurrentPoint(this.directoryFileListBox).Properties.IsLeftButtonPressed)
		{
			this.ResetDirectoryFilePressing();
			return;
		}

		// check distance of dragging
		var offset = e.GetPosition(this.directoryFileListBox) - this.directoryFilePressedPosition;
		if (Math.Abs(offset.X) < DirectoryFileDraggingThreshold && Math.Abs(offset.Y) < DirectoryFileDraggingThreshold)
			return;

		// drag the selected files, or the pressed file only if it is not selected
		e.Handled = true;
		var selectedFiles = this.GetSelectedDirectoryFiles();
		_ = this.StartDraggingDirectoryFilesAsync(pressedEventArgs, selectedFiles.Contains(pressedFile) ? selectedFiles : [ pressedFile ]);
	}


	// Called when pointer pressed on the list of files, before the list box handles the event itself.
	void OnDirectoryFileListBoxPointerPressed(object? sender, PointerPressedEventArgs e)
	{
		// find file pressed by the left button
		this.ResetDirectoryFilePressing();
		var point = e.GetCurrentPoint(this.directoryFileListBox);
		if (!point.Properties.IsLeftButtonPressed)
			return;
		var file = FindDirectoryFile(e.Source);
		if (file is null)
			return;
		this.directoryFilePressedEventArgs = e;
		this.directoryFilePressedPosition = point.Position;
		this.pressedDirectoryFile = file;

		// keep the selected files so that they can be dragged together, the file is selected only when released without dragging
		var selectedItems = this.directoryFileListBox.SelectedItems;
		if (e.KeyModifiers == KeyModifiers.None && selectedItems is not null && selectedItems.Count > 1 && selectedItems.Contains(file))
		{
			this.isDeferringDirectoryFileSelection = true;
			(e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(true)?.Focus(NavigationMethod.Pointer);
			e.Handled = true;
		}
	}


	// Called when pointer released on the list of files, before the list box handles the event itself.
	void OnDirectoryFileListBoxPointerReleased(object? sender, PointerReleasedEventArgs e)
	{
		// select the pressed file only if it has not been dragged
		if (this.isDeferringDirectoryFileSelection && !this.isDraggingDirectoryFiles && this.pressedDirectoryFile is { } file)
		{
			this.directoryFileListBox.UnselectAll();
			this.directoryFileListBox.SelectedItem = file;
		}

		// reset state
		if (!this.isDraggingDirectoryFiles)
			this.ResetDirectoryFilePressing();
	}


	// Called when property of view-model of files in directory changed.
	void OnDirectoryFileListViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
	{
		if (this.DataContext is not Session session)
			return;
		switch (e.PropertyName)
		{
			case nameof(DirectoryFileListViewModel.FileSortKey):
			case nameof(DirectoryFileListViewModel.FileSortOrder):
				this.SynchronizationContext.Post(this.ScrollToNearestOpenedDirectoryFile);
				break;
			case nameof(DirectoryFileListViewModel.IsPanelVisible):
				if (session.DirectoryFileList.IsPanelVisible)
				{
					this.keepHistogramsVisible = true;
					session.IsHistogramsVisible = false;
					this.ScheduleScrollingToOpenedDirectoryFile();
				}
				this.UpdateLeftPanelState(session);
				break;
		}
	}


	// Called when clicking the button to sort files in directory.
	void OnDirectoryFileSortingButtonClick(object? sender, RoutedEventArgs e)
	{
		// check state
		if (this.DataContext is not Session session)
			return;

		// update state of menu items
		var list = session.DirectoryFileList;
		foreach (var item in this.directoryFileSortingMenu.Items)
		{
			if (item is not MenuItem menuItem)
				continue;
			var isChecked = menuItem.Tag switch
			{
				FileSortKey sortKey => sortKey == list.FileSortKey,
				FileSortOrder sortOrder => sortOrder == list.FileSortOrder,
				_ => false,
			};
			if (menuItem.Icon is Control icon)
				icon.IsVisible = isChecked;
		}

		// show menu
		this.directoryFileSortingMenu.PlacementTarget = this.directoryFileSortingButton;
		this.directoryFileSortingMenu.Open(this.directoryFileSortingButton);
	}


	// Called when clicking the menu item to sort files in directory.
	void OnDirectoryFileSortingMenuItemClick(object? sender, RoutedEventArgs e)
	{
		if (this.DataContext is not Session session || sender is not MenuItem menuItem)
			return;
		switch (menuItem.Tag)
		{
			case FileSortKey sortKey:
				session.DirectoryFileList.FileSortKey = sortKey;
				break;
			case FileSortOrder sortOrder:
				session.DirectoryFileList.FileSortOrder = sortOrder;
				break;
		}
	}


	// Called when the list of files in directory changed.
	void OnDirectoryFilesChanged(object? sender, NotifyCollectionChangedEventArgs e)
	{
		// show the opened file when the files of a directory have been listed for the first time, which fills the empty list at once
		if (e.Action != NotifyCollectionChangedAction.Add || this.attachedDirectoryFileList is not { IsPanelVisible: true } fileList)
			return;
		if (fileList.Files.Count == e.NewItems?.Count)
			this.ScheduleScrollingToOpenedDirectoryFile();
	}


	// Called when clicking the menu item to move file to the trash.
	void OnMoveDirectoryFileToTrashMenuItemClick(object? sender, RoutedEventArgs e)
	{
		var files = this.directoryFileActionsMenuTargets;
		if (files.IsNotEmpty())
			_ = this.MoveDirectoryFilesToTrashAsync(files);
	}


	// Called when clicking the menu item to open files in new sessions.
	void OnOpenDirectoryFileInNewTabMenuItemClick(object? sender, RoutedEventArgs e)
	{
		// check state
		var files = this.directoryFileActionsMenuTargets;
		if (files.IsEmpty() || this.DataContext is not Session session || session.Owner is not Workspace workspace)
			return;

		// open each file in a new session after the current one, in the order they are listed
		var filePaths = GetDirectoryFilePaths(files);
		var index = workspace.Sessions.IndexOf(session);
		var insertionIndex = index >= 0 ? index + 1 : workspace.Sessions.Count;
		foreach (var filePath in filePaths)
		{
			workspace.CreateAndAttachSession(Math.Min(insertionIndex, workspace.Sessions.Count), new Session.SourceFileParam
			{
				FileName = filePath,
			});
			++insertionIndex;
		}
	}


	// Called when clicking the menu item to open files in current session.
	void OnOpenDirectoryFileMenuItemClick(object? sender, RoutedEventArgs e)
	{
		var files = this.directoryFileActionsMenuTargets;
		if (files.IsNotEmpty())
			_ = this.OpenFilesAsync(GetDirectoryFilePaths(files), false);
	}


	// Called when clicking the menu item to show files in file manager.
	void OnShowDirectoryFileInFileManagerMenuItemClick(object? sender, RoutedEventArgs e)
	{
		// check state
		var files = this.directoryFileActionsMenuTargets;
		if (files.IsEmpty() || !Platform.IsOpeningFileManagerSupported)
			return;

		// show files and select all of them
		Platform.OpenFileManager(GetDirectoryFilePaths(files));
	}


	// Reset the state of pressing a file in the list.
	void ResetDirectoryFilePressing()
	{
		this.directoryFilePressedEventArgs = null;
		this.isDeferringDirectoryFileSelection = false;
		this.pressedDirectoryFile = null;
	}


	// Scroll the list to the opened file after the layout of the list has been updated, which is not ready yet right after the list is shown.
	void ScheduleScrollingToOpenedDirectoryFile() =>
		Dispatcher.UIThread.Post(this.ScrollToNearestOpenedDirectoryFile, DispatcherPriority.Loaded);


	// Scroll the list to the opened file which is nearest to the files shown.
	void ScrollToNearestOpenedDirectoryFile()
	{
		// get the position shown
		if (this.DataContext is not Session session || !this.directoryFileListBox.IsVisible)
			return;
		var files = session.DirectoryFileList.Files;
		var shownIndex = (this.directoryFileListBox.ItemsPanelRoot as VirtualizingStackPanel)?.Let(it =>
			it.FirstRealizedIndex >= 0 ? (it.FirstRealizedIndex + it.LastRealizedIndex) / 2 : 0) ?? 0;

		// find the nearest opened file
		var nearestIndex = -1;
		for (int i = 0, count = files.Count; i < count; ++i)
		{
			if (files[i].IsOpened && (nearestIndex < 0 || Math.Abs(i - shownIndex) < Math.Abs(nearestIndex - shownIndex)))
				nearestIndex = i;
		}

		// scroll
		if (nearestIndex >= 0)
			this.directoryFileListBox.ScrollIntoView(nearestIndex);
	}


	// Start dragging given files out of the list.
	async Task StartDraggingDirectoryFilesAsync(PointerPressedEventArgs pressedEventArgs, IList<IFileInfo> files)
	{
		// check state
		var storageProvider = TopLevel.GetTopLevel(this)?.StorageProvider;
		if (storageProvider is null)
		{
			this.ResetDirectoryFilePressing();
			return;
		}

		// drag files
		var storageFiles = new List<IStorageFile>(files.Count);
		this.isDraggingDirectoryFiles = true;
		try
		{
			// get files from storage provider
			var data = new DataTransfer();
			foreach (var file in files)
			{
				var storageFile = await storageProvider.TryGetFileFromPathAsync(file.Path);
				if (storageFile is null)
					continue;
				storageFiles.Add(storageFile);
				data.Add(DataTransferItem.CreateFile(storageFile));
			}

			// start dragging, files are copied rather than moved so that none is moved out of the directory by accident
			if (storageFiles.IsNotEmpty())
				await DragDrop.DoDragDropAsync(pressedEventArgs, data, DragDropEffects.Copy);
		}
		catch (Exception ex)
		{
			this.Logger.LogWarning(ex, "Drag files: '{directoryPath}' [failed]", this.attachedDirectoryFileList?.DirectoryPath);
		}
		finally
		{
			// release files and reset state
			foreach (var storageFile in storageFiles)
				storageFile.Dispose();
			this.isDraggingDirectoryFiles = false;
			this.ResetDirectoryFilePressing();
		}
	}


	// Update the column of the panels at the left, which shows the histograms or the files in directory.
	void UpdateLeftPanelState(Session session)
	{
		if (session.IsHistogramsVisible || session.DirectoryFileList.IsPanelVisible)
		{
			this.histogramsPanelColumn.MinWidth = Session.MinHistogramsPanelSize;
			this.histogramsPanelColumn.Width = new GridLength(session.HistogramsPanelSize, GridUnitType.Pixel);
		}
		else
		{
			this.histogramsPanelColumn.MinWidth = 0;
			this.histogramsPanelColumn.Width = new GridLength(0, GridUnitType.Pixel);
		}
	}
}
