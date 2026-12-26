using ASControls = CarinaStudio.AppSuite.Controls;
using Avalonia;
using Avalonia.Controls;
using CarinaStudio;
using CarinaStudio.AppSuite;
using CarinaStudio.Collections;
using CarinaStudio.Configuration;
using CarinaStudio.Threading;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Collections.Specialized;
using System.ComponentModel;

namespace Carina.PixelViewer.ViewModels;

/// <summary>
/// Coordinator of Sync View, which keeps the images of the active sessions of a set of main windows in the same desktop at the same visual size and with the same relative point at the centre of the viewport.
/// </summary>
/// <remarks>The activated session of the latest active main window in the set leads, and the activated sessions of other main windows in the set follow the state it publishes.</remarks>
class SyncViewManager : BaseApplicationObject<IAppSuiteApplication>, INotifyPropertyChanged
{
	/// <summary>
	/// Pixel published by the session whose image the pointer is over.
	/// </summary>
	/// <param name="Source">Session which published the pixel.</param>
	/// <param name="RelativePosition">Position of the pixel, as fractions of the displayed image.</param>
	public readonly record struct SyncedPixel(Session Source, Vector RelativePosition);

	/// <summary>
	/// State published by the leader.
	/// </summary>
	/// <param name="DisplayedImageSize">Size of the image of the leader as it is displayed on screen.</param>
	/// <param name="DisplayedPixelSize">Size of a pixel of the image of the leader as it is displayed on screen.</param>
	/// <param name="RelativeCenter">Point of the image of the leader at the centre of the viewport, as fractions of the displayed image.</param>
	public readonly record struct SyncedState(Size DisplayedImageSize, double DisplayedPixelSize, Vector RelativeCenter);


	// Static fields.
	static SyncViewManager? defaultInstance;


	// Fields.
	readonly List<ASControls.MainWindow> attachedMainWindows = [];
	MainWindow? blinkComparisonWindow;
	Workspace? leaderWorkspace;


	// Constructor.
	SyncViewManager(IAppSuiteApplication app) : base(app)
	{
		// attach to application
		app.PropertyChanged += this.OnApplicationPropertyChanged;
		(app.MainWindows as INotifyCollectionChanged)?.Let(it => it.CollectionChanged += this.OnMainWindowsChanged);

		// follow the default zoom mode
		app.Settings.SettingChanged += this.OnSettingChanged;
		this.ZoomMode = this.DefaultZoomMode;

		// get initial state
		this.AttachToMainWindows();
		this.UpdateLeaderWindow();
	}


	// Attach to the main windows which are not attached yet, and detach from the closed ones.
	void AttachToMainWindows()
	{
		// detach from closed main windows
		var mainWindows = this.Application.MainWindows;
		for (var i = this.attachedMainWindows.Count - 1; i >= 0; --i)
		{
			var mainWindow = this.attachedMainWindows[i];
			if (mainWindows.Contains(mainWindow))
				continue;
			mainWindow.DesktopChanged -= this.OnMainWindowDesktopChanged;
			mainWindow.PropertyChanged -= this.OnMainWindowPropertyChanged;
			this.attachedMainWindows.RemoveAt(i);
		}

		// attach to new main windows
		foreach (var mainWindow in mainWindows)
		{
			if (this.attachedMainWindows.Contains(mainWindow))
				continue;
			mainWindow.DesktopChanged += this.OnMainWindowDesktopChanged;
			mainWindow.PropertyChanged += this.OnMainWindowPropertyChanged;
			this.attachedMainWindows.Add(mainWindow);
		}
	}


	/// <summary>
	/// Start showing the image of the most recently active other main window in <see cref="SyncedWindows"/> in place of the image of given main window.
	/// </summary>
	/// <param name="window">Main window to show the image of another main window in.</param>
	/// <returns>True if <see cref="BlinkComparisonSource"/> has been selected, False if the mode is off for the main window or the other main window shows no rendered image.</returns>
	/// <remarks>Calling the method again before <see cref="EndBlinkComparison"/> keeps the source which has been selected.</remarks>
	public bool BeginBlinkComparison(MainWindow window)
	{
		// check state
		this.VerifyAccess();
		if (!this.IsSynced(window))
			return false;
		if (this.blinkComparisonWindow == window && this.BlinkComparisonSource is not null)
			return true;

		// find the most recently active other main window, given main window may not be the latest active one yet if it is being activated by pressing on it
		MainWindow? source = null;
		foreach (var mainWindow in this.Application.RecentlyActiveMainWindows)
		{
			if (mainWindow is MainWindow candidate && candidate != window && this.SyncedWindows.Contains(candidate))
			{
				source = candidate;
				break;
			}
		}
		if (source?.DataContext is not Workspace { ActivatedSession.HasRenderedImage: true })
			return false;

		// start
		this.blinkComparisonWindow = window;
		this.BlinkComparisonSource = source;
		return true;
	}


	/// <summary>
	/// Get the main window whose image is being shown in another main window of <see cref="SyncedWindows"/>, or Null if there is none.
	/// </summary>
	public MainWindow? BlinkComparisonSource
	{
		get;
		private set
		{
			if (field == value)
				return;
			field = value;
			this.PropertyChanged?.Invoke(this, new(nameof(BlinkComparisonSource)));
		}
	}


	/// <summary>
	/// Change the mode of matching the zoom of images until Sync View is turned off.
	/// </summary>
	/// <param name="zoomMode">Mode of matching the zoom.</param>
	/// <returns>True if <see cref="ZoomMode"/> is up to date with the call, False if Sync View is off.</returns>
	public bool ChangeZoomMode(SyncViewZoomMode zoomMode)
	{
		// check state
		this.VerifyAccess();
		if (!this.IsEnabled)
			return false;

		// change mode
		this.Logger.LogDebug("Change zoom mode to {zoomMode}", zoomMode);
		this.ZoomMode = zoomMode;
		return true;
	}


	/// <summary>
	/// Get the default instance.
	/// </summary>
	public static SyncViewManager Default => defaultInstance ?? throw new InvalidOperationException("Sync View has not been initialized.");


	// Get the default zoom mode from the settings.
	SyncViewZoomMode DefaultZoomMode => this.Application.Settings.GetValueOrDefault(SettingKeys.DefaultSyncViewZoomMode);


	/// <summary>
	/// Turn the mode off.
	/// </summary>
	public void Disable()
	{
		// check state
		this.VerifyAccess();
		if (!this.IsEnabled)
			return;

		// turn off and clear the set of main windows
		this.Logger.LogDebug("Turn off");
		this.blinkComparisonWindow = null;
		this.BlinkComparisonSource = null;
		this.IsEnabled = false;
		this.SyncedWindows = [];

		// return to the default zoom mode, which is used when turning on next time
		this.ZoomMode = this.DefaultZoomMode;

		// let the latest active main window lead again
		this.UpdateLeaderWindow();
	}


	/// <summary>
	/// Turn the mode on for the main windows in the same desktop as given main window, which replaces the set of main windows if the mode is already on.
	/// </summary>
	/// <param name="window">Main window which turns the mode on, which becomes the main window of the leader.</param>
	/// <returns>True if the mode has been turned on, False if there are fewer than 2 main windows in the desktop.</returns>
	public bool Enable(MainWindow window)
	{
		// check state
		this.VerifyAccess();
		if (window.IsClosed)
			return false;

		// select main windows in the same desktop
		var windowsBuilder = ImmutableList.CreateBuilder<MainWindow>();
		foreach (var mainWindow in this.Application.MainWindows)
		{
			if (mainWindow is MainWindow candidate
			    && !candidate.IsClosed
			    && ASControls.WindowExtensions.IsInSameDesktop(window, candidate))
			{
				windowsBuilder.Add(candidate);
			}
		}
		if (windowsBuilder.Count < 2)
			return false;

		// update the set of main windows and the leader, the state of the previous use no longer applies
		this.blinkComparisonWindow = null;
		this.BlinkComparisonSource = null;
		this.SyncedWindows = windowsBuilder.ToImmutable();
		this.SetLeaderWindow(window);
		this.LatestPixel = null;
		this.LatestState = null;
		this.IsEnabled = true;
		this.Logger.LogDebug("Turn on, windows: {count}, leader: {leader}, zoom mode: {zoomMode}", this.SyncedWindows.Count, this.LeaderSession, this.ZoomMode);

		// ask the leader for its state
		this.SyncRequested?.Invoke(this, EventArgs.Empty);
		return true;
	}


	/// <summary>
	/// Stop showing the image of another main window which has been started by <see cref="BeginBlinkComparison"/>.
	/// </summary>
	/// <param name="window">Main window which the image of another main window is shown in.</param>
	/// <remarks>The method does nothing if the image is shown in another main window than given one.</remarks>
	public void EndBlinkComparison(MainWindow window)
	{
		this.VerifyAccess();
		if (this.blinkComparisonWindow != window)
			return;
		this.blinkComparisonWindow = null;
		this.BlinkComparisonSource = null;
	}


	/// <summary>
	/// Initialize.
	/// </summary>
	/// <param name="app">Application.</param>
	/// <remarks>The method must be called on UI thread before <see cref="Default"/> is accessed. Calling it again with the same application does nothing.</remarks>
	internal static void Initialize(IAppSuiteApplication app)
	{
		app.VerifyAccess();
		if (defaultInstance is not null)
		{
			if (defaultInstance.Application != app)
				throw new InvalidOperationException("Sync View has been initialized by another application.");
			return;
		}
		defaultInstance = new(app);
	}


	/// <summary>
	/// Check whether the mode is on or not. The mode is turned on by <see cref="Enable"/>, and it is turned off once a main window is added to or removed from the desktop of <see cref="SyncedWindows"/> by opening, closing or moving it to another desktop, or one of <see cref="SyncedWindows"/> is minimized.
	/// </summary>
	public bool IsEnabled
	{
		get;
		private set
		{
			if (field == value)
				return;
			field = value;
			if (!value)
			{
				this.LatestPixel = null;
				this.LatestState = null;
			}
			this.PropertyChanged?.Invoke(this, new(nameof(IsEnabled)));
		}
	}


	// Check whether given main window is in the desktop of the synced main windows or not.
	bool IsInDesktopOfSyncedWindows(ASControls.MainWindow window) =>
		this.SyncedWindows.IsNotEmpty() && ASControls.WindowExtensions.IsInSameDesktop(window, this.SyncedWindows[0]);


	/// <summary>
	/// Check whether given session is the leader or not.
	/// </summary>
	/// <param name="session">Session.</param>
	/// <returns>True if the session is the leader.</returns>
	public bool IsLeader(Session session) =>
		this.LeaderSession == session;


	/// <summary>
	/// Check whether the mode is on for given main window or not.
	/// </summary>
	/// <param name="window">Main window.</param>
	/// <returns>True if the mode is on and the main window is in <see cref="SyncedWindows"/>.</returns>
	public bool IsSynced(MainWindow? window) =>
		window is not null && this.IsEnabled && this.SyncedWindows.Contains(window);


	/// <summary>
	/// Get the pixel latest published while the mode is on, or Null if the pointer is not over the image of any synced session.
	/// </summary>
	public SyncedPixel? LatestPixel
	{
		get;
		private set
		{
			if (field == value)
				return;
			field = value;
			this.PropertyChanged?.Invoke(this, new(nameof(LatestPixel)));
		}
	}


	/// <summary>
	/// Get the state latest published by the leader while the mode is on.
	/// </summary>
	public SyncedState? LatestState { get; private set; }


	/// <summary>
	/// Get the leader, which is the activated session of <see cref="LeaderWindow"/>.
	/// </summary>
	/// <remarks>Changing the leader does not change <see cref="LatestState"/>, the new leader publishes its state by itself if it differs after <see cref="LeaderWindow"/> has been changed.</remarks>
	public Session? LeaderSession
	{
		get;
		private set
		{
			if (field == value)
				return;
			field = value;
			this.PropertyChanged?.Invoke(this, new(nameof(LeaderSession)));
		}
	}


	/// <summary>
	/// Get the main window of the leader, which is the latest active main window, limited to <see cref="SyncedWindows"/> while the mode is on.
	/// </summary>
	public MainWindow? LeaderWindow
	{
		get;
		private set
		{
			if (field == value)
				return;
			field = value;
			this.PropertyChanged?.Invoke(this, new(nameof(LeaderWindow)));
		}
	}


	// Called when property of application changed.
	void OnApplicationPropertyChanged(object? sender, PropertyChangedEventArgs e)
	{
		switch (e.PropertyName)
		{
			case nameof(IAppSuiteApplication.LatestActiveMainWindow):
				this.UpdateLeaderWindow();
				break;
		}
	}


	// Called when data context of the main window of the leader changed.
	void OnLeaderWindowDataContextChanged(object? sender, EventArgs e) =>
		this.UpdateLeaderSession();


	// Called when property of the workspace of the leader changed.
	void OnLeaderWorkspacePropertyChanged(object? sender, PropertyChangedEventArgs e)
	{
		if (e.PropertyName == nameof(Workspace.ActivatedSession))
			this.UpdateLeaderSession();
	}


	// Called when a main window has been moved to another desktop.
	void OnMainWindowDesktopChanged(object? sender, EventArgs e)
	{
		// check state
		if (!this.IsEnabled || sender is not ASControls.MainWindow window)
			return;

		// turn off if the main window leaves or enters the desktop of the synced main windows
		if (window is MainWindow appWindow && this.SyncedWindows.Contains(appWindow))
			this.Logger.LogDebug("Synced main window moved to another desktop");
		else if (this.IsInDesktopOfSyncedWindows(window))
			this.Logger.LogDebug("Main window moved to desktop of synced main windows");
		else
			return;
		this.Disable();
	}


	// Called when property of a main window changed.
	void OnMainWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
	{
		// check state
		if (!this.IsEnabled || e.Property != Window.WindowStateProperty || sender is not MainWindow window)
			return;

		// turn off if one of the synced main windows has been minimized
		if (window.WindowState != WindowState.Minimized || !this.SyncedWindows.Contains(window))
			return;
		this.Logger.LogDebug("Synced main window minimized");
		this.Disable();
	}


	// Called when list of main windows changed.
	void OnMainWindowsChanged(object? sender, NotifyCollectionChangedEventArgs e)
	{
		// check whether a main window has been removed from or added to the desktop of the synced main windows, the desktop of a new main window is usually unknown yet, which is treated as the same desktop
		var isDesktopChanged = false;
		if (this.IsEnabled)
		{
			var mainWindows = this.Application.MainWindows;
			foreach (var syncedWindow in this.SyncedWindows)
			{
				if (!mainWindows.Contains(syncedWindow))
				{
					this.Logger.LogDebug("Synced main window closed");
					isDesktopChanged = true;
					break;
				}
			}
			if (!isDesktopChanged)
			{
				foreach (var mainWindow in mainWindows)
				{
					if (!this.attachedMainWindows.Contains(mainWindow) && this.IsInDesktopOfSyncedWindows(mainWindow))
					{
						this.Logger.LogDebug("Main window opened in desktop of synced main windows");
						isDesktopChanged = true;
						break;
					}
				}
			}
		}

		// follow desktops of main windows
		this.AttachToMainWindows();

		// turn off
		if (isDesktopChanged)
			this.Disable();
	}


	// Called when setting changed.
	void OnSettingChanged(object? sender, SettingChangedEventArgs e)
	{
		// follow the default zoom mode only while the mode is off, the one being used is kept until the mode is turned off
		if (e.Key == SettingKeys.DefaultSyncViewZoomMode && !this.IsEnabled)
			this.ZoomMode = this.DefaultZoomMode;
	}


	/// <inheritdoc/>
	public event PropertyChangedEventHandler? PropertyChanged;


	/// <summary>
	/// Publish the state of the leader to the followers.
	/// </summary>
	/// <param name="session">Session which publishes the state.</param>
	/// <param name="state">State to publish.</param>
	/// <returns>True if the state has been published, False if the mode is off or the session is not the leader.</returns>
	public bool Publish(Session session, SyncedState state)
	{
		// check state
		this.VerifyAccess();
		if (!this.IsEnabled || !this.IsLeader(session))
			return false;
		if (this.LatestState == state)
			return true;

		// publish
		this.LatestState = state;
		this.SyncedStateChanged?.Invoke(this, EventArgs.Empty);
		return true;
	}


	/// <summary>
	/// Publish the pixel under the pointer to other synced sessions.
	/// </summary>
	/// <param name="session">Session which publishes the pixel.</param>
	/// <param name="relativePosition">Position of the pixel as fractions of the displayed image, or Null to clear the pixel if it was published by the session.</param>
	/// <returns>True if <see cref="LatestPixel"/> is up to date with the call, False if the mode is off or the pixel to clear was published by another session.</returns>
	/// <remarks>Unlike <see cref="Publish"/>, the session does not have to be the leader, because the pointer is over at most one image.</remarks>
	public bool PublishPixel(Session session, Vector? relativePosition)
	{
		// check state
		this.VerifyAccess();
		if (!this.IsEnabled)
			return false;

		// clear
		if (relativePosition is not { } position)
		{
			if (this.LatestPixel?.Source != session)
				return false;
			this.LatestPixel = null;
			return true;
		}

		// publish
		this.LatestPixel = new(session, position);
		return true;
	}


	// Set the main window of the leader.
	void SetLeaderWindow(MainWindow? window)
	{
		// attach to main window
		if (this.LeaderWindow != window)
		{
			if (this.LeaderWindow is not null)
				this.LeaderWindow.DataContextChanged -= this.OnLeaderWindowDataContextChanged;
			this.LeaderWindow = window;
			if (window is not null)
				window.DataContextChanged += this.OnLeaderWindowDataContextChanged;
		}

		// update leader
		this.UpdateLeaderSession();
	}


	/// <summary>
	/// Raised when the mode has been turned on, to ask the leader to publish its state.
	/// </summary>
	public event EventHandler? SyncRequested;


	/// <summary>
	/// Raised when the state of the leader has been published.
	/// </summary>
	public event EventHandler? SyncedStateChanged;


	/// <summary>
	/// Get the main windows which the mode is on for, which are all the main windows in one desktop when the mode is turned on. Empty while the mode is off.
	/// </summary>
	public ImmutableList<MainWindow> SyncedWindows
	{
		get;
		private set
		{
			if (ReferenceEquals(field, value))
				return;
			field = value;
			this.PropertyChanged?.Invoke(this, new(nameof(SyncedWindows)));
		}
	} = [];


	// Update the leader to the activated session of the workspace of the main window of the leader.
	void UpdateLeaderSession()
	{
		// attach to workspace of the main window
		var workspace = this.LeaderWindow?.DataContext as Workspace;
		if (this.leaderWorkspace != workspace)
		{
			if (this.leaderWorkspace is not null)
				this.leaderWorkspace.PropertyChanged -= this.OnLeaderWorkspacePropertyChanged;
			this.leaderWorkspace = workspace;
			if (workspace is not null)
				workspace.PropertyChanged += this.OnLeaderWorkspacePropertyChanged;
		}

		// update leader
		this.LeaderSession = workspace?.ActivatedSession;
	}


	// Update the main window of the leader to the latest active one, which has to be in the set of main windows while the mode is on.
	void UpdateLeaderWindow()
	{
		var window = this.Application.LatestActiveMainWindow as MainWindow;
		if (this.IsEnabled && (window is null || !this.SyncedWindows.Contains(window)))
			return;
		this.SetLeaderWindow(window);
	}


	/// <summary>
	/// Get the mode of matching the zoom of images, which follows the default one while Sync View is off.
	/// </summary>
	public SyncViewZoomMode ZoomMode
	{
		get;
		private set
		{
			if (field == value)
				return;
			field = value;
			this.PropertyChanged?.Invoke(this, new(nameof(ZoomMode)));
		}
	}
}
