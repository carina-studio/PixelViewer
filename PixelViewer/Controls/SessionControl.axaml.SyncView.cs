using ASControls = CarinaStudio.AppSuite.Controls;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.VisualTree;
using Carina.PixelViewer.ViewModels;
using CarinaStudio;
using CarinaStudio.AppSuite;
using CarinaStudio.Configuration;
using CarinaStudio.Threading;
using CarinaStudio.Windows.Input;
using Microsoft.Extensions.Logging;
using System;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading.Tasks;

namespace Carina.PixelViewer.Controls;

partial class SessionControl
{
	// Constants.
	const double MinSyncedScaleDifference = 0.0001;
	const int SyncedCenterFallbackDelay = 100;
	const int SyncViewClosingPanelsNoticeDelay = 500;


	// Static fields.
	static readonly StyledProperty<SessionControl?> BlinkComparisonSourceProperty = AvaloniaProperty.Register<SessionControl, SessionControl?>(nameof(BlinkComparisonSource));
	static readonly StyledProperty<SyncViewZoomMode> CurrentSyncViewZoomModeProperty = AvaloniaProperty.Register<SessionControl, SyncViewZoomMode>(nameof(CurrentSyncViewZoomMode));
	static readonly StyledProperty<bool> HasMultipleOtherSyncedWindowsProperty = AvaloniaProperty.Register<SessionControl, bool>(nameof(HasMultipleOtherSyncedWindows));
	static readonly StyledProperty<bool> IsBlinkComparisonSourceProperty = AvaloniaProperty.Register<SessionControl, bool>(nameof(IsBlinkComparisonSource));
	static readonly StyledProperty<bool> IsSelectedPixelSyncedProperty = AvaloniaProperty.Register<SessionControl, bool>(nameof(IsSelectedPixelSynced));
	static readonly StyledProperty<bool> IsStatusBarHiddenBySyncViewProperty = AvaloniaProperty.Register<SessionControl, bool>(nameof(IsStatusBarHiddenBySyncView));
	static readonly SettingKey<bool> IsSyncViewClosingPanelsNoticeShownKey = new("SessionControl.IsSyncViewClosingPanelsNoticeShown", false);
	static readonly StyledProperty<bool> IsSyncViewAvailableProperty = AvaloniaProperty.Register<SessionControl, bool>(nameof(IsSyncViewAvailable));
	static readonly StyledProperty<bool> IsSyncViewEnabledProperty = AvaloniaProperty.Register<SessionControl, bool>(nameof(IsSyncViewEnabled));


	// Fields.
	ScheduledAction? applySyncedStateAction;
	SyncViewManager? attachedSyncViewManager;
	readonly ToggleButton blinkComparisonButton;
	readonly Image blinkComparisonImage;
	readonly Control blinkComparisonImageContainer;
	IDisposable? blinkComparisonInterpolationModeObserverToken;
	Session? blinkComparisonSession;
	bool isApplyingSyncedState;
	bool isBlinkComparingByButton;
	bool isBlinkComparingByKey;
	bool isSyncedCenterPending;
	bool isUsingSmallToolbarsForSyncView;
	ScheduledAction? publishSyncedStateAction;
	readonly ToggleButton syncViewButton;
	readonly ContextMenu syncViewMenu;
	Border[] syncViewToolbars = [];
	MainWindow? syncViewWindow;
	ScheduledAction? syncWithNewLeaderAction;
	ScheduledAction? updateSyncedPixelAction;


	// Apply the state published by the leader of Sync View if the session follows it.
	void ApplySyncedState()
	{
		// check state
		if (!this.IsFollowingSyncedState(out var session, out var state))
		{
			this.isSyncedCenterPending = false;
			return;
		}
		var displayedImageSize = this.imageContainerBorder.Bounds.Size;

		// the leader takes over the view, so the centre kept by the session from before duplicating or restoring it is no longer applied
		this.pendingImageViewportCenter = null;

		// zoom to the visual size or the pixel size of the leader, the centre is applied once the layout has been updated, the size of layout is rounded so the scale is selected from the exact sizes
		var scale = SyncViewMath.SelectScale(session.ImageDisplayScale, this.GetSyncedScaleRatio(session, state));
		if (double.IsFinite(scale)
		    && (session.FitImageToViewport || Math.Abs(scale - session.ImageDisplayScale) > MinSyncedScaleDifference))
		{
			// zoom without animation
			this.isApplyingSyncedState = true;
			try
			{
				session.FitImageToViewport = false;
				session.RequestedImageDisplayScale = scale;
				session.ZoomTo(scale, false);
			}
			finally
			{
				this.isApplyingSyncedState = false;
			}

			// use small image while the leader keeps zooming as zooming by gesture does, which is skipped at the new scale of 1x or above
			this.StartUsingSmallRenderedImage();
			this.stopUsingSmallRenderedImageAction.Reschedule(StopUsingSmallRenderedImageDelayFast);

			// apply the centre once the layout has been updated
			this.targetImageViewportCenter = null;
			this.targetImageViewportPivot = null;
			this.targetImageViewportPivotAnchor = null;
			this.isSyncedCenterPending = true;
			this.applySyncedStateAction?.Schedule(SyncedCenterFallbackDelay);
			return;
		}

		// scroll to the relative centre of the leader
		this.isSyncedCenterPending = false;
		if (this.imageScrollViewer.Content is not Control content
		    || this.imageContainerBorder.TranslatePoint(new Point(0, 0), content) is not { } imagePositionInContent)
		{
			return;
		}

		// the margin is scrolled together with the content
		var margin = content.Margin;
		var imagePosition = new Point(imagePositionInContent.X + margin.Left, imagePositionInContent.Y + margin.Top);
		var offset = SyncViewMath.SelectScrollOffset(state.RelativeCenter, imagePosition, displayedImageSize, this.imageScrollViewer.Viewport, this.imageScrollViewer.Extent);
		this.isApplyingSyncedState = true;
		try
		{
			this.imageScrollViewer.Offset = offset;
		}
		finally
		{
			this.isApplyingSyncedState = false;
		}
		this.Logger.LogTrace("Sync View: apply state, scale: {scale}, center: {center}", session.ImageDisplayScale, state.RelativeCenter);
	}


	// Attach to given session for Sync View.
	void AttachToSessionForSyncView(Session session)
	{
		session.PropertyChanged += this.OnSessionPropertyChangedForSyncView;
		this.applySyncedStateAction?.Schedule();
		this.updateSyncedPixelAction?.Schedule();
	}


	// Attach to the coordinator of Sync View.
	void AttachToSyncViewManager()
	{
		if (this.attachedSyncViewManager is not null)
			return;
		this.attachedSyncViewManager = SyncViewManager.Default.Also(it =>
		{
			it.PropertyChanged += this.OnSyncViewManagerPropertyChanged;
			it.SyncedStateChanged += this.OnSyncedStateChanged;
			it.SyncRequested += this.OnSyncRequested;
		});
		this.syncViewWindow = (this.attachedWindow as MainWindow)?.Also(it =>
			it.PropertyChanged += this.OnWindowPropertyChangedForSyncView);
		this.SetValue(IsSyncViewEnabledProperty, this.attachedSyncViewManager.IsSynced(this.syncViewWindow));
		this.UpdateHasMultipleOtherSyncedWindows();
		this.UpdateSyncViewAvailability();
		this.SetValue(CurrentSyncViewZoomModeProperty, this.attachedSyncViewManager.ZoomMode);
		this.updateSyncedPixelAction?.Schedule();
	}


	/// <summary>
	/// Get the control in another window whose image is being shown in place of the image of this control, or Null if the image of this control is shown.
	/// </summary>
	public SessionControl? BlinkComparisonSource => this.GetValue(BlinkComparisonSourceProperty);


	/// <summary>
	/// Change the mode of matching the zoom of images in Sync View until it is turned off.
	/// </summary>
	/// <param name="zoomMode">Mode of matching the zoom.</param>
	public void ChangeSyncViewZoomMode(SyncViewZoomMode zoomMode) =>
		this.attachedSyncViewManager?.ChangeZoomMode(zoomMode);


	// Clear the pixel published by given session, and the pixel of it which is selected by another window.
	void ClearSyncedPixel(Session session)
	{
		this.updateSyncedPixelAction?.Cancel();
		this.attachedSyncViewManager?.PublishPixel(session, null);
		if (!this.IsSelectedPixelSynced)
			return;
		this.SetValue(IsSelectedPixelSyncedProperty, false);
		session.SelectRenderedImagePixel(-1, -1);
	}


	/// <summary>
	/// Get the mode of matching the zoom of images in Sync View, which is the default one while it is off.
	/// </summary>
	public SyncViewZoomMode CurrentSyncViewZoomMode => this.GetValue(CurrentSyncViewZoomModeProperty);


	// Detach from given session for Sync View.
	void DetachFromSessionForSyncView(Session session)
	{
		this.EndHoldingBlinkComparison();
		this.ClearSyncedPixel(session);
		session.PropertyChanged -= this.OnSessionPropertyChangedForSyncView;
		this.applySyncedStateAction?.Cancel();
		this.publishSyncedStateAction?.Cancel();
		this.syncWithNewLeaderAction?.Cancel();
		this.isSyncedCenterPending = false;
	}


	// Detach from the coordinator of Sync View.
	void DetachFromSyncViewManager()
	{
		this.EndHoldingBlinkComparison();
		if (this.DataContext is Session session)
			this.ClearSyncedPixel(session);
		this.attachedSyncViewManager = this.attachedSyncViewManager?.Let(it =>
		{
			it.PropertyChanged -= this.OnSyncViewManagerPropertyChanged;
			it.SyncedStateChanged -= this.OnSyncedStateChanged;
			it.SyncRequested -= this.OnSyncRequested;
			return (SyncViewManager?)null;
		});
		this.syncViewWindow = this.syncViewWindow?.Let(it =>
		{
			it.PropertyChanged -= this.OnWindowPropertyChangedForSyncView;
			return (MainWindow?)null;
		});
		this.SetValue(HasMultipleOtherSyncedWindowsProperty, false);
		this.SetValue(IsBlinkComparisonSourceProperty, false);
		this.SetValue(IsSyncViewAvailableProperty, false);
		this.SetValue(IsSyncViewEnabledProperty, false);
		this.applySyncedStateAction?.Cancel();
		this.publishSyncedStateAction?.Cancel();
		this.syncWithNewLeaderAction?.Cancel();
		this.isSyncedCenterPending = false;
	}


	/// <summary>
	/// Turn Sync View off.
	/// </summary>
	public void DisableSyncView() =>
		this.attachedSyncViewManager?.Disable();


	// End blink comparison no matter whether the button or the key is still being held or not.
	void EndHoldingBlinkComparison()
	{
		this.isBlinkComparingByButton = false;
		this.isBlinkComparingByKey = false;
		this.UpdateBlinkComparison();
	}


	// Get how the image of given session is displayed.
	static SyncViewMath.DisplayedImageOrientation GetDisplayedImageOrientation(Session session) =>
		new(session.ImageDisplaySize, Matrix.Identity, session.ImageDisplaySize, session.IsImageFlippedX, session.IsImageFlippedY, session.ImageDisplayRotation);


	// Get the size of the image of given session as it is displayed, which is exact rather than rounded by layout.
	static Size GetDisplayedImageSize(Session session)
	{
		var size = session.ImageDisplaySize;
		return ((int)(session.ImageDisplayRotation + 0.5) % 180) != 0
			? new Size(size.Height, size.Width)
			: size;
	}


	// Get the size of a pixel of the image of given session as it is displayed.
	static double GetDisplayedPixelSize(Session session) =>
		session.ImageDisplayScale / session.ScreenPixelDensity;


	// Get the point of the image at the centre of the viewport, as fractions of the displayed image.
	Vector? GetRelativeViewportCenter()
	{
		// check state
		if (this.imageScrollViewer.Content is not Control content)
			return null;

		// get the centre of viewport in the content, whose margin is scrolled together with it
		var viewportSize = this.imageScrollViewer.Viewport;
		var offset = this.imageScrollViewer.Offset;
		var margin = content.Margin;
		var viewportCenter = new Point(offset.X + viewportSize.Width / 2 - margin.Left, offset.Y + viewportSize.Height / 2 - margin.Top);

		// convert to the displayed image
		return content.TranslatePoint(viewportCenter, this.imageContainerBorder) is { } viewportCenterInImage
			? SyncViewMath.GetRelativeCenter(viewportCenterInImage, this.imageContainerBorder.Bounds.Size)
			: null;
	}


	// Get the ratio to scale the image of given session by to match the zoom of given state published by the leader of Sync View.
	double GetSyncedScaleRatio(Session session, SyncViewManager.SyncedState state) =>
		SyncViewMath.GetScaleRatio(this.attachedSyncViewManager?.ZoomMode ?? SyncViewZoomMode.VisualSize, GetDisplayedImageSize(session), GetDisplayedPixelSize(session), state.DisplayedImageSize, state.DisplayedPixelSize);


	/// <summary>
	/// Check whether there are at least 2 other windows synced with the window of this control or not, so that the one to compare with has to be told apart.
	/// </summary>
	public bool HasMultipleOtherSyncedWindows => this.GetValue(HasMultipleOtherSyncedWindowsProperty);


	/// <summary>
	/// Check whether the image of this control is being shown in another window and has to be marked or not, which is only while there are other windows it could be taken for.
	/// </summary>
	public bool IsBlinkComparisonSource => this.GetValue(IsBlinkComparisonSourceProperty);


	// Check whether the session follows the state published by the leader of Sync View or not.
	bool IsFollowingSyncedState([NotNullWhen(true)] out Session? session, out SyncViewManager.SyncedState state)
	{
		if (this.DataContext is Session currentSession
		    && this.IsSyncViewEnabled
		    && this.attachedSyncViewManager is { LatestState: { } latestState } manager
		    && currentSession.IsActivated
		    && currentSession.IsSourceOpened
		    && !manager.IsLeader(currentSession))
		{
			session = currentSession;
			state = latestState;
			return true;
		}
		session = null;
		state = new();
		return false;
	}


	// Check whether the session leads Sync View or not.
	bool IsLeadingSyncView([NotNullWhen(true)] out Session? session, [NotNullWhen(true)] out SyncViewManager? manager)
	{
		if (this.DataContext is Session currentSession
		    && this.IsSyncViewEnabled
		    && this.attachedSyncViewManager is { } currentManager
		    && currentSession.IsActivated
		    && currentSession.IsSourceOpened
		    && currentManager.IsLeader(currentSession))
		{
			session = currentSession;
			manager = currentManager;
			return true;
		}
		session = null;
		manager = null;
		return false;
	}


	// Check whether given window is in full screen on macOS, where it is alone in a space of its own so Sync View cannot be turned on from it.
	static bool IsFullScreenOnMacOS(Window window) =>
		Platform.IsMacOS && window.WindowState == WindowState.FullScreen;


	/// <summary>
	/// Check whether the selected pixel of the image is the one at the same position as the pixel under the pointer in another window synced with the window of this control or not.
	/// </summary>
	public bool IsSelectedPixelSynced => this.GetValue(IsSelectedPixelSyncedProperty);


	/// <summary>
	/// Check whether the status bar is hidden because Sync View is on for the window of this control or not.
	/// </summary>
	public bool IsStatusBarHiddenBySyncView => this.GetValue(IsStatusBarHiddenBySyncViewProperty);


	/// <summary>
	/// Check whether Sync View can be turned on from the window of this control or not, which is when the window is not in full screen on macOS and has another main window in its desktop or at least 2 tabs.
	/// </summary>
	public bool IsSyncViewAvailable => this.GetValue(IsSyncViewAvailableProperty);


	/// <summary>
	/// Check whether Sync View is on for the window of this control or not.
	/// </summary>
	public bool IsSyncViewEnabled => this.GetValue(IsSyncViewEnabledProperty);


	/// <summary>
	/// Turn Sync View on for the main windows in the same desktop, then lay them out.
	/// </summary>
	/// <param name="layout">Layout of main windows.</param>
	/// <remarks>Nothing is laid out if Sync View cannot be turned on. If no other main window is in the same desktop, the active tab is moved to a new main window first.</remarks>
	public void LayoutMainWindowsWithSyncView(ASControls.MultiWindowLayout layout) =>
		_ = this.LayoutMainWindowsWithSyncViewAsync(layout);


	// Turn Sync View on for the main windows in the same desktop, then lay them out, after moving the active tab to a new main window if no other main window is in the same desktop.
	async Task LayoutMainWindowsWithSyncViewAsync(ASControls.MultiWindowLayout layout)
	{
		// check state, the window is kept because this control is detached from it if its session is moved
		if (this.attachedWindow is not MainWindow window || this.attachedSyncViewManager is not { } manager)
			return;
		if (IsFullScreenOnMacOS(window))
		{
			this.Logger.LogWarning("Sync View: unable to turn on from window in full screen");
			return;
		}

		// move the active tab to a new main window if there is no other main window in the same desktop
		if (!window.HasMultipleMainWindowsInSameDesktop)
		{
			if (!window.HasMultipleSessions || window.DataContext is not Workspace { ActivatedSession: { } activeSession } workspace)
				return;
			var newWindow = await this.CreateMainWindowAsync();
			if (newWindow?.DataContext is not Workspace newWorkspace || window.IsClosed || activeSession.Owner != workspace)
				return;
			MainWindow.MoveSessionToNewWorkspace(activeSession, newWorkspace);
		}

		// turn on
		var wasEnabled = manager.IsSynced(window);
		if (!manager.Enable(window))
		{
			this.Logger.LogWarning("Sync View: unable to turn on");
			return;
		}

		// lay out
		window.LayoutMainWindowsCommand.TryExecute(layout);

		// let user know that the panels have been closed after laying out, which activates every main window
		if (!wasEnabled)
			this.SynchronizationContext.PostDelayed(() => _ = this.ShowSyncViewClosingPanelsNoticeAsync(), SyncViewClosingPanelsNoticeDelay);
	}


	// Called when property of the session whose image is being shown by blink comparison changed.
	void OnBlinkComparisonSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
	{
		switch (e.PropertyName)
		{
			case nameof(Session.ImageDisplayRotation):
			case nameof(Session.ImageDisplaySize):
				this.UpdateBlinkComparisonImagePosition();
				break;
		}
	}


	// Called when property of session changed for Sync View.
	void OnSessionPropertyChangedForSyncView(object? sender, PropertyChangedEventArgs e)
	{
		// end blink comparison when switching to another tab, where the key is released
		if (e.PropertyName == nameof(Session.IsActivated) && sender is Session { IsActivated: false })
			this.EndHoldingBlinkComparison();

		// sync
		switch (e.PropertyName)
		{
			case nameof(Session.ImageDisplayRotation):
			case nameof(Session.IsImageFlippedX):
			case nameof(Session.IsImageFlippedY):
			case nameof(Session.RenderedImage):
				// another pixel or another value is at the synced position
				this.updateSyncedPixelAction?.Schedule();
				break;
			case nameof(Session.ImageDisplaySize):
			case nameof(Session.IsActivated):
			case nameof(Session.IsSourceOpened):
				this.updateSyncedPixelAction?.Schedule();

				// a follower applies the latest state once its tab is activated or its image changes in size, and the leader publishes the new size
				if (!this.isApplyingSyncedState)
				{
					this.applySyncedStateAction?.Schedule();
					this.publishSyncedStateAction?.Schedule();
				}
				break;
		}
	}


	// Called when the coordinator of Sync View asks the leader to publish its state.
	void OnSyncRequested(object? sender, EventArgs e) =>
		this.publishSyncedStateAction?.Execute();


	// Called when extent of the image viewer changed for Sync View.
	void OnSyncViewExtentChanged()
	{
		// keep the image of blink comparison at the same relative centre
		this.UpdateBlinkComparisonImagePosition();

		// apply the pending centre in the same layout pass, after the image viewer has applied its own, so that no frame is drawn at the centre before zooming
		if (!this.isApplyingSyncedState && this.isSyncedCenterPending)
		{
			this.applySyncedStateAction?.Execute();
			return;
		}

		// handle as other changes of layout
		this.OnSyncViewLayoutChanged();
	}


	// Called when layout of the image viewer changed for Sync View.
	void OnSyncViewLayoutChanged()
	{
		// keep the image of blink comparison at the same relative centre
		this.UpdateBlinkComparisonImagePosition();

		// sync
		if (this.isApplyingSyncedState)
			return;
		if (this.isSyncedCenterPending)
			this.applySyncedStateAction?.Reschedule();
		else
			this.publishSyncedStateAction?.Schedule();
	}


	// Called when property of the coordinator of Sync View changed.
	void OnSyncViewManagerPropertyChanged(object? sender, PropertyChangedEventArgs e)
	{
		switch (e.PropertyName)
		{
			case nameof(SyncViewManager.BlinkComparisonSource):
				this.UpdateBlinkComparisonSourceState();
				break;
			case nameof(SyncViewManager.IsEnabled):
			case nameof(SyncViewManager.SyncedWindows):
				this.UpdateSyncViewState();
				this.updateSyncedPixelAction?.Schedule();
				break;
			case nameof(SyncViewManager.LatestPixel):
				this.updateSyncedPixelAction?.Schedule();
				break;
			case nameof(SyncViewManager.LeaderWindow):
				// the session which leads is updated after the window
				this.syncWithNewLeaderAction?.Schedule();
				break;
			case nameof(SyncViewManager.ZoomMode):
				// the leader keeps its zoom and the followers apply its latest state again
				if (this.attachedSyncViewManager is not null)
					this.SetValue(CurrentSyncViewZoomModeProperty, this.attachedSyncViewManager.ZoomMode);
				this.applySyncedStateAction?.Schedule();
				break;
		}
	}


	// Called when the state of the leader of Sync View has been published.
	void OnSyncedStateChanged(object? sender, EventArgs e) =>
		this.applySyncedStateAction?.Schedule();


	// Called when property of the window changed for Sync View.
	void OnWindowPropertyChangedForSyncView(object? sender, AvaloniaPropertyChangedEventArgs e)
	{
		// end blink comparison when the window becomes inactive, releasing the key is not reported to it
		if (e.Property == WindowBase.IsActiveProperty && this.syncViewWindow?.IsActive != true)
			this.EndHoldingBlinkComparison();

		// update availability
		if (e.Property == ASControls.MainWindow.HasMultipleMainWindowsInSameDesktopProperty
		    || e.Property == Window.WindowStateProperty
		    || e.Property.Name == nameof(MainWindow.HasMultipleSessions))
		{
			this.UpdateSyncViewAvailability();
		}
	}


	// Publish the state of the session if it leads Sync View.
	void PublishSyncedState()
	{
		// check state
		if (this.isApplyingSyncedState || !this.IsLeadingSyncView(out var session, out var manager))
			return;

		// get the centre of viewport relative to the displayed image
		if (this.GetRelativeViewportCenter() is not { } relativeCenter)
			return;

		// publish
		manager.Publish(session, new(GetDisplayedImageSize(session), GetDisplayedPixelSize(session), relativeCenter));
	}


	// Setup Sync View, which is called by the constructor after setting up the image viewer.
	void SetupSyncView()
	{
		// create actions
		this.applySyncedStateAction = new(this.ApplySyncedState);
		this.publishSyncedStateAction = new(this.PublishSyncedState);
		this.syncWithNewLeaderAction = new(this.SyncWithNewLeader);
		this.updateSyncedPixelAction = new(this.UpdateSyncedPixel);

		// get toolbars which use small style in Sync View
		this.syncViewToolbars =
		[
			this.Get<Border>("mainToolbar"),
			this.Get<Border>("otherActionsToolbar"),
			this.Get<Border>("leftPanelToolbar"),
			this.Get<Border>("sidePanelToolbar"),
		];

		// update layout when entering or leaving Sync View
		this.GetObservable(IsSyncViewEnabledProperty).Subscribe(_ => this.UpdateLayoutForSyncView(), skipOnNextDuringSubscription: true);

		// observe layout of image viewer, after the handlers of the image viewer itself
		this.imageContainerBorder.GetObservable(BoundsProperty).Subscribe(_ => this.OnSyncViewLayoutChanged(), skipOnNextDuringSubscription: true);
		this.imageScrollViewer.GetObservable(ScrollViewer.ExtentProperty).Subscribe(_ => this.OnSyncViewExtentChanged(), skipOnNextDuringSubscription: true);
		this.imageScrollViewer.GetObservable(ScrollViewer.OffsetProperty).Subscribe(_ => this.OnSyncViewLayoutChanged(), skipOnNextDuringSubscription: true);
		this.imageScrollViewer.GetObservable(ScrollViewer.ViewportProperty).Subscribe(_ => this.OnSyncViewLayoutChanged(), skipOnNextDuringSubscription: true);
	}


	// Show the notice which tells user that all panels are closed when entering Sync View, only once.
	async Task ShowSyncViewClosingPanelsNoticeAsync()
	{
		// check state
		if (!this.Settings.GetValueOrDefault(SettingKeys.CloseAllPanelsWhenEnteringSyncView)
		    || this.PersistentState.GetValueOrDefault(IsSyncViewClosingPanelsNoticeShownKey))
		{
			return;
		}

		// update state before showing to make sure the notice is shown only once
		this.PersistentState.SetValue(IsSyncViewClosingPanelsNoticeShownKey, true);

		// show notice without owner window
		await new ASControls.MessageDialog
		{
			CustomIcon = this.Application.FindResourceOrDefault<IImage>("Image/Icon.Lightbulb.Colored.Gradient"),
			Icon = ASControls.MessageDialogIcon.Custom,
			Message = this.Application.GetObservableString("SessionControl.SyncView.ClosingPanelsNotice"),
		}.ShowDialog(null);
	}


	/// <summary>
	/// Open the menu of Sync View.
	/// </summary>
	public void ShowSyncViewMenu()
	{
		this.syncViewMenu.PlacementTarget ??= this.syncViewButton;
		this.syncViewMenu.Open(this.syncViewButton);
	}


	/// <summary>
	/// Show the settings of Sync View in application options.
	/// </summary>
	public void ShowSyncViewOptions() =>
		_ = this.Application.ShowApplicationOptionsDialogAsync(nameof(ApplicationOptionsDialogSection.SyncView));


	// Switch given toolbar and its elements between the normal and the small styles.
	static void SwitchToolbarSize(Border toolbar, bool useSmallStyle)
	{
		// switch toolbar
		toolbar.Classes.Set("Toolbar", !useSmallStyle);
		toolbar.Classes.Set("Toolbar_Small", useSmallStyle);

		// switch elements, the roles which have no small variant are kept
		foreach (var element in toolbar.GetLogicalDescendants())
		{
			if (element is not Control control)
				continue;
			var role = ASControls.ToolbarElement.GetRole(control);
			var newRole = useSmallStyle
				? role switch
				{
					ASControls.ToolbarElementRole.Button => ASControls.ToolbarElementRole.SmallButton,
					ASControls.ToolbarElementRole.HorizontalSeparator => ASControls.ToolbarElementRole.SmallHorizontalSeparator,
					ASControls.ToolbarElementRole.Icon => ASControls.ToolbarElementRole.SmallIcon,
					ASControls.ToolbarElementRole.Label => ASControls.ToolbarElementRole.SmallLabel,
					ASControls.ToolbarElementRole.Separator => ASControls.ToolbarElementRole.SmallSeparator,
					_ => role,
				}
				: role switch
				{
					ASControls.ToolbarElementRole.SmallButton => ASControls.ToolbarElementRole.Button,
					ASControls.ToolbarElementRole.SmallHorizontalSeparator => ASControls.ToolbarElementRole.HorizontalSeparator,
					ASControls.ToolbarElementRole.SmallIcon => ASControls.ToolbarElementRole.Icon,
					ASControls.ToolbarElementRole.SmallLabel => ASControls.ToolbarElementRole.Label,
					ASControls.ToolbarElementRole.SmallSeparator => ASControls.ToolbarElementRole.Separator,
					_ => role,
				};
			if (newRole != role)
				ASControls.ToolbarElement.SetRole(control, newRole);
		}
	}


	// Publish the state of the session if it has just become the leader but is not in step with the latest state, such as when it could not be scrolled or zoomed as far as the previous leader. The followers would jump on its first change otherwise.
	void SyncWithNewLeader()
	{
		// check state
		if (!this.IsLeadingSyncView(out var session, out var manager) || this.GetRelativeViewportCenter() is not { } relativeCenter)
			return;
		if (manager.LatestState is { } latestState
		    && SyncViewMath.IsInStep(this.GetSyncedScaleRatio(session, latestState), GetDisplayedImageSize(session), relativeCenter, latestState.RelativeCenter))
		{
			return;
		}

		// publish
		this.Logger.LogTrace("Sync View: new leader is not in step, center: {center}", relativeCenter);
		this.PublishSyncedState();
	}


	// Update blink comparison, which shows the image of another window while the button or the key is being held.
	void UpdateBlinkComparison()
	{
		// find the control showing the active session of the source window
		SessionControl? source = null;
		if ((this.isBlinkComparingByButton || this.isBlinkComparingByKey)
		    && this.syncViewWindow is not null
		    && this.attachedSyncViewManager?.BeginBlinkComparison(this.syncViewWindow) == true
		    && this.attachedSyncViewManager.BlinkComparisonSource is { DataContext: Workspace { ActivatedSession: { } session } } sourceWindow)
		{
			source = sourceWindow.GetVisualDescendants().OfType<SessionControl>().FirstOrDefault(it => it.DataContext == session);
		}
		if (source is null && this.syncViewWindow is not null)
			this.attachedSyncViewManager?.EndBlinkComparison(this.syncViewWindow);

		// check state
		if (this.BlinkComparisonSource == source)
			return;

		// detach from previous source
		this.blinkComparisonInterpolationModeObserverToken = this.blinkComparisonInterpolationModeObserverToken.DisposeAndReturnNull();
		if (this.blinkComparisonSession is not null)
		{
			this.blinkComparisonSession.PropertyChanged -= this.OnBlinkComparisonSessionPropertyChanged;
			this.blinkComparisonSession = null;
		}

		// attach to source, whose image is shown as it is by the source itself
		if (source?.DataContext is Session sourceSession)
		{
			sourceSession.PropertyChanged += this.OnBlinkComparisonSessionPropertyChanged;
			this.blinkComparisonSession = sourceSession;
			this.blinkComparisonInterpolationModeObserverToken = source.GetObservable(EffectiveRenderedImageInterpolationModeProperty).Subscribe(mode =>
				RenderOptions.SetBitmapInterpolationMode(this.blinkComparisonImage, mode));
		}

		// show or hide the image of source
		this.SetValue(BlinkComparisonSourceProperty, source);
		this.UpdateBlinkComparisonImagePosition();
	}


	// Update the position of the image shown by blink comparison, to show the same relative point at the centre of the viewport as the image of this control.
	void UpdateBlinkComparisonImagePosition()
	{
		if (this.blinkComparisonSession is null || this.GetRelativeViewportCenter() is not { } relativeCenter)
			return;
		var position = SyncViewMath.SelectImagePosition(relativeCenter, GetDisplayedImageSize(this.blinkComparisonSession), this.imageScrollViewer.Viewport);
		Canvas.SetLeft(this.blinkComparisonImageContainer, position.X);
		Canvas.SetTop(this.blinkComparisonImageContainer, position.Y);
	}


	// Update state after the source of blink comparison has been changed.
	void UpdateBlinkComparisonSourceState()
	{
		// mark the source only if there are at least 2 other windows it could be
		var manager = this.attachedSyncViewManager;
		this.SetValue(IsBlinkComparisonSourceProperty, manager?.BlinkComparisonSource is { } source
		                                               && source == this.syncViewWindow
		                                               && manager.SyncedWindows.Count > 2);

		// stop showing the image of source if Sync View has been turned off
		if (manager?.BlinkComparisonSource is null && this.BlinkComparisonSource is not null)
			this.EndHoldingBlinkComparison();
	}


	// Update whether there are at least 2 other windows synced with the window of this control or not.
	void UpdateHasMultipleOtherSyncedWindows() =>
		this.SetValue(HasMultipleOtherSyncedWindowsProperty, this.IsSyncViewEnabled && this.attachedSyncViewManager?.SyncedWindows.Count > 2);


	// Update the layout of this control to leave more room for the image viewer while Sync View is on for the window of this control.
	void UpdateLayoutForSyncView()
	{
		// hide status bar
		var isSyncViewEnabled = this.IsSyncViewEnabled;
		this.SetValue(IsStatusBarHiddenBySyncViewProperty, isSyncViewEnabled && this.Settings.GetValueOrDefault(SettingKeys.HideStatusBarInSyncView));

		// use small toolbars
		var useSmallToolbars = isSyncViewEnabled && this.Settings.GetValueOrDefault(SettingKeys.UseSmallToolbarsInSyncView);
		if (this.isUsingSmallToolbarsForSyncView == useSmallToolbars)
			return;
		this.isUsingSmallToolbarsForSyncView = useSmallToolbars;
		foreach (var toolbar in this.syncViewToolbars)
			SwitchToolbarSize(toolbar, useSmallToolbars);
	}


	// Publish the selected pixel if the pointer is over the image, or select the pixel at the position published by another window.
	void UpdateSyncedPixel()
	{
		// check state
		if (this.DataContext is not Session session || this.attachedSyncViewManager is not { } manager)
			return;
		var isSynced = this.IsSyncViewEnabled && session.IsActivated;
		var image = session.RenderedImage;

		// publish the pixel under the pointer, or clear the one published before
		if (this.IsPointerOverImage)
		{
			this.SetValue(IsSelectedPixelSyncedProperty, false);
			manager.PublishPixel(session, isSynced && image is not null && session.HasSelectedRenderedImagePixel
				? SyncViewMath.GetRelativePixelPosition(session.SelectedRenderedImagePixelPositionX, session.SelectedRenderedImagePixelPositionY, image.Size, GetDisplayedImageOrientation(session))
				: null);
			return;
		}
		manager.PublishPixel(session, null);

		// select the pixel at the same position, or clear the one selected before
		if (isSynced
		    && image is not null
		    && manager.LatestPixel is { } syncedPixel
		    && SyncViewMath.SelectPixel(syncedPixel.RelativePosition, image.Size, GetDisplayedImageOrientation(session)) is { } pixel)
		{
			session.SelectRenderedImagePixel(pixel.X, pixel.Y);
			this.SetValue(IsSelectedPixelSyncedProperty, session.HasSelectedRenderedImagePixel);
		}
		else if (this.IsSelectedPixelSynced)
		{
			session.SelectRenderedImagePixel(-1, -1);
			this.SetValue(IsSelectedPixelSyncedProperty, false);
		}
		this.updateSelectedImageDisplayPixelBoundsAction.Schedule();
	}


	// Update whether Sync View can be turned on from the window of this control or not.
	void UpdateSyncViewAvailability()
	{
		var window = this.syncViewWindow;
		this.SetValue(IsSyncViewAvailableProperty, window is not null
		                                           && !IsFullScreenOnMacOS(window)
		                                           && (window.HasMultipleMainWindowsInSameDesktop || window.HasMultipleSessions));
	}


	// Update whether Sync View is on for the window of this control or not.
	void UpdateSyncViewState()
	{
		// check state
		var isEnabled = this.attachedSyncViewManager?.IsSynced(this.syncViewWindow) == true;
		if (this.IsSyncViewEnabled == isEnabled)
		{
			// the set of windows may be replaced while the mode is on
			this.UpdateHasMultipleOtherSyncedWindows();
			return;
		}
		this.SetValue(IsSyncViewEnabledProperty, isEnabled);
		this.UpdateHasMultipleOtherSyncedWindows();

		// close all panels of the active session when entering
		if (isEnabled)
		{
			if (this.DataContext is Session { IsActivated: true } session && this.Settings.GetValueOrDefault(SettingKeys.CloseAllPanelsWhenEnteringSyncView))
				session.CloseAllPanels();
			return;
		}

		// stop syncing when leaving
		this.applySyncedStateAction?.Cancel();
		this.publishSyncedStateAction?.Cancel();
		this.syncWithNewLeaderAction?.Cancel();
		this.isSyncedCenterPending = false;
	}
}
