//#define DEMO

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Carina.PixelViewer.Controls;
using Carina.PixelViewer.ViewModels;
using CarinaStudio;
using CarinaStudio.AppSuite.Controls;
using CarinaStudio.AppSuite.Input;
using CarinaStudio.AppSuite.Media;
using CarinaStudio.Collections;
using CarinaStudio.Input;
using CarinaStudio.Threading;
using CarinaStudio.Windows.Input;
using Image = Avalonia.Controls.Image;
using Key = Avalonia.Input.Key;
using KeyEventArgs = Avalonia.Input.KeyEventArgs;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using AsTabControl = CarinaStudio.AppSuite.Controls.TabControl;
using TabItem = CarinaStudio.AppSuite.Controls.TabItem;

namespace Carina.PixelViewer
{
	/// <summary>
	/// Main window of PixelViewer.
	/// </summary>
	class MainWindow : MainWindow<Workspace>, INotificationPresenter
	{
		// Constants.
		const int RefreshNativeMenuItemHeadersDelay = 500;
		const int ShowTaskbarIconProgressDelay = 100;


		// Static fields.
		static readonly StyledProperty<bool> CanCloseMainTabItemsRightOfCurrentProperty = AvaloniaProperty.Register<MainWindow, bool>(nameof(CanCloseMainTabItemsRightOfCurrent));
		static readonly StyledProperty<bool> CanDuplicateCurrentSessionProperty = AvaloniaProperty.Register<MainWindow, bool>(nameof(CanDuplicateCurrentSession));
		static readonly DataFormat<byte[]> DraggingSessionFormat = DataFormat.CreateBytesApplicationFormat("DraggingSession");
		static readonly StyledProperty<bool> HasMultipleSessionsProperty = AvaloniaProperty.Register<MainWindow, bool>(nameof(HasMultipleSessions));
		static bool IsRefreshingAppIconOnMacOSHintDialogShown;
		static readonly string[] NativeMenuItemIconResourceNames =
		[
			"Icon.Layout.Horizontal",
			"Icon.Layout.Tile",
			"Icon.Layout.Vertical",
		];


		// Fields.
		bool areNativeMenuItemHeadersRefreshNeeded;
		Session? attachedActivatedSession;
		bool canShowTaskbarIconProgress;
		readonly NativeMenu duplicateToWindowNativeMenu;
		bool isPerformingContentRelayout;
		readonly AsTabControl mainTabControl;
		readonly ObservableList<TabItem> mainTabItems = new();
		readonly NativeMenu moveToWindowNativeMenu;
		readonly NotificationPresenter notificationPresenter;
		readonly List<string> pendingFilesToOpen = [];
		readonly ScheduledAction relayoutContentAction;
		readonly ScheduledAction showTaskbarIconProgressAction;
		readonly ScheduledAction updateTargetWindowNativeMenusAction;
		readonly ScheduledAction updateTitleBarAction;


		/// <summary>
		/// Initialize new <see cref="MainWindow"/> instance.
		/// </summary>
		public MainWindow()
		{
			// create commands
			this.CloseMainTabItemCommand = new Command<TabItem>(this.CloseMainTabItem);
			this.CloseMainTabItemsOtherThanCommand = new Command<TabItem>(this.CloseMainTabItemsOtherThan);
			this.CloseMainTabItemsRightOfCommand = new Command<TabItem>(this.CloseMainTabItemsRightOf);
			this.DuplicateSessionCommand = new Command<TabItem>(this.DuplicateSession);
			this.ResetSessionTitleCommand = new Command<TabItem>(this.ResetSessionTitle);
			this.SetCustomSessionTitleCommand = new Command<TabItem>(this.SetCustomSessionTitle);

			// create icons for native menu items
			if (Platform.IsMacOS)
			{
				var app = this.Application;
				var resources = this.Resources;
				foreach (var resourceName in NativeMenuItemIconResourceNames)
				{
					if (app.FindResourceOrDefault<IImage>($"Image/{resourceName}") is not { } image)
						continue;
					resources[$"Bitmap/{resourceName}"] = image.ToNativeMenuItemIcon();
				}
			}

			// initialize Avalonia resources
			AvaloniaXamlLoader.Load(this);
			if (Platform.IsMacOS)
				NativeMenu.SetMenu(this, (NativeMenu)this.Resources["nativeMenu"].AsNonNull());
			this.duplicateToWindowNativeMenu = ((NativeMenu)this.Resources["duplicateToWindowNativeMenu"].AsNonNull()).Also(it =>
			{
				it.NeedsUpdate += (_, _) => this.UpdateTargetWindowNativeMenus();
			});
			this.moveToWindowNativeMenu = ((NativeMenu)this.Resources["moveToWindowNativeMenu"].AsNonNull()).Also(it =>
			{
				it.NeedsUpdate += (_, _) => this.UpdateTargetWindowNativeMenus();
			});
#if !DEBUG
			// Edit Configurations is a development tool, remove it from the Tools menu in release builds
			if (Platform.IsMacOS)
			{
				NativeMenu.GetMenu(this)?.Let(menu =>
				{
					for (var i = menu.Items.Count - 1; i >= 0; --i)
					{
						if (menu.Items[i] is not NativeMenuItem { Menu: { } subMenu })
							continue;
						var isEditConfigurationRemoved = false;
						for (var j = subMenu.Items.Count - 1; j >= 0; --j)
						{
							if (subMenu.Items[j] is NativeMenuItem { CommandParameter: "EditConfiguration" })
							{
								subMenu.Items.RemoveAt(j);
								isEditConfigurationRemoved = true;
							}
						}
						if (isEditConfigurationRemoved && subMenu.Items.Count == 0)
							menu.Items.RemoveAt(i);
					}
				});
			}
#endif

			// setup controls
			var baseBorder = this.Get<Border>("baseBorder").Also(it =>
			{
				it.LayoutUpdated += (_, _) =>
				{
					if (this.isPerformingContentRelayout)
					{
						// [Workaround] Trigger layout to make sure that content will be placed correctly after changing size of window by code
						this.isPerformingContentRelayout = false;
						it.Padding = new Thickness();
					}
				};
			});
			this.notificationPresenter = this.Get<NotificationPresenter>(nameof(notificationPresenter));

			// setup main tab control
			this.mainTabControl = this.Get<AsTabControl>("tabControl").Also(it =>
			{
				it.SelectionChanged += (_, _) => this.OnMainTabControlSelectionChanged();
			});
			this.mainTabItems.AddRange(this.mainTabControl.Items.Cast<TabItem>());
			this.mainTabControl.Items.Clear();
			this.mainTabControl.ItemsSource = this.mainTabItems;

			// create scheduled actions
			this.relayoutContentAction = new(() =>
			{
				// [Workaround] Trigger layout to make sure that content will be placed correctly after changing size of window by code
				this.isPerformingContentRelayout = true;
				baseBorder.Padding = new Thickness(0, 0, 0, -1);
			});
			this.showTaskbarIconProgressAction = new(() =>
			{
				this.canShowTaskbarIconProgress = true;
				this.updateTitleBarAction!.Execute();
			});
			this.updateTargetWindowNativeMenusAction = new(this.UpdateTargetWindowNativeMenus);
			this.updateTitleBarAction = new(() =>
			{
				if (this.IsClosed)
					return;
				var session = this.attachedActivatedSession;
				if (session is null)
					this.TaskbarIconProgressState = TaskbarIconProgressState.None;
				else if (session.InsufficientMemoryForRenderedImage
					|| session.HasRenderingError)
				{
					this.TaskbarIconProgressState = TaskbarIconProgressState.Error;
				}
				else if (session.IsProcessingImage && this.canShowTaskbarIconProgress)
					this.TaskbarIconProgressState = TaskbarIconProgressState.Indeterminate;
				else
					this.TaskbarIconProgressState = TaskbarIconProgressState.None;
			});
			
			// intercept key events
			this.AddHandler(KeyDownEvent, this.OnPreviewKeyDown, RoutingStrategies.Tunnel);
			this.AddHandler(KeyUpEvent, this.OnPreviewKeyUp, RoutingStrategies.Tunnel);

			// attach to application
			if (Platform.IsMacOS)
				(this.Application.RecentlyActiveMainWindows as INotifyCollectionChanged)?.Let(it => it.CollectionChanged += this.OnRecentlyActiveMainWindowsChanged);
			this.Application.StringsUpdated += this.OnApplicationStringsUpdated;
		}
		
		
		/// <inheritdoc/>
		public void AddNotification(Notification notification)
		{
			if (notification.Icon is null)
				notification.BindToResource(Notification.IconProperty, this, "Image/Icon.Information.Colored");
			this.notificationPresenter.AddNotification(notification);
		}


		// Attach given session of another window at given position, then activate it and the window.
		void AttachSessionFromOtherWindow(Session session, int index)
		{
			// check state
			if (this.DataContext is not Workspace workspace
			    || session.Owner is not Workspace srcWorkspace
			    || srcWorkspace == workspace)
			{
				return;
			}
			var srcIndex = srcWorkspace.Sessions.IndexOf(session);
			if (srcIndex < 0)
				return;

			// attach to workspace and activate
			using (this.mainTabControl.EnterMovingItemScope(srcIndex, index))
			{
				// [Workaround] prevent unexpected content flickering in tab, but selecting the tab item for creating new tab creates a session, the tab item of the session is selected once it is added instead
				if (index < this.mainTabItems.Count - 1)
					this.mainTabControl.SelectedIndex = index;
				workspace.AttachSession(index, session);
				workspace.ActivatedSession = session;
				this.ActivateAndBringToFront();
			}

			// [Workaround] Sometimes the content of tab item will gone after moving tab item
			this.RefreshMainTabItemContent();
		}


		// Create tab item for given workspace item.
		TabItem AttachTabItemToWorkspaceItem(IWorkspaceItem item)
		{
			// create content control
			Control content = item switch
			{
				ComparisonSession comparison => new SessionControl { Comparison = comparison },
				_ => new SessionControl { DataContext = item },
			};

			// create tab item header
			var headerTemplate = this.DataTemplates.FirstOrDefault(it => it.Match(item)) ?? this.DataTemplates[0];
			var header = headerTemplate.Build(item);
			header?.ContextMenu?.Let(contextMenu =>
			{
				contextMenu.Opening += (_, _) =>
				{
					this.UpdateCloseMainTabItemsRightOfMenuItem(contextMenu, item);
					this.UpdateTargetWindowMenuItems(contextMenu, item);
				};
			});

			// create tab item
			var tabItem = new TabItem
			{
				Content = content,
				DataContext = item,
				Header = header,
			};
			return tabItem;
		}


		// Attach to activated session.
		void AttachToActivatedSession(Session session)
		{
			if (this.attachedActivatedSession == session)
				return;
			this.DetachFromActivatedSession();
			this.attachedActivatedSession = session;
			session.PropertyChanged += this.OnActivatedSessionPropertyChanged;
			this.UpdateCanShowTaskbarIconProgress();
		}


		// Build menu items for selecting the window to move or copy a session to.
		IList<Control> BuildTargetWindowMenuItems(Action<MainWindow?> selectWindow, bool canSelectNewWindow)
		{
			// add other windows
			var menuItems = new List<Control>();
			foreach (var window in this.SelectTargetWindows())
			{
				menuItems.Add(new MenuItem().Also(it =>
				{
					// select window when clicked
					it.Click += (_, _) => selectWindow(window);

					// prevent underscores in the header from being treated as access keys
					it.Header = this.GetTargetWindowMenuItemHeader(window).Replace("_", "__");
				}));
			}

			// add new window
			if (menuItems.IsNotEmpty())
				menuItems.Add(new Separator());
			menuItems.Add(new MenuItem().Also(it =>
			{
				it.BindToResource(HeaderedSelectingItemsControl.HeaderProperty, this, "String/MainWindow.NewWindow");
				it.Click += (_, _) => selectWindow(null);
				it.Icon = new Image().Also(icon =>
				{
					icon.Classes.Add("MenuItem_Icon");
					icon.BindToResource(Image.SourceProperty, this, "Image/Icon.AddWindow");
				});
				it.IsEnabled = canSelectNewWindow;
			}));
			return menuItems;
		}


		// Build native menu items for selecting the window to move or copy a session to.
		IList<NativeMenuItemBase> BuildTargetWindowNativeMenuItems(Action<MainWindow?> selectWindow, bool canSelectNewWindow)
		{
			// add other windows
			var menuItems = new List<NativeMenuItemBase>();
			foreach (var window in this.SelectTargetWindows())
			{
				menuItems.Add(new NativeMenuItem(this.GetTargetWindowMenuItemHeader(window)).Also(it =>
				{
					it.Click += (_, _) => selectWindow(window);
				}));
			}

			// add new window
			if (menuItems.IsNotEmpty())
				menuItems.Add(new NativeMenuItemSeparator());
			menuItems.Add(new NativeMenuItem(this.Application.GetStringNonNull("MainWindow.NewWindow")).Also(it =>
			{
				it.Click += (_, _) => selectWindow(null);
				it.IsEnabled = canSelectNewWindow;
			}));
			return menuItems;
		}


		/// <summary>
		/// Check whether at least one tab item is at the right of current tab item or not.
		/// </summary>
		public bool CanCloseMainTabItemsRightOfCurrent => this.GetValue(CanCloseMainTabItemsRightOfCurrentProperty);


		/// <summary>
		/// Check whether the current session can be duplicated or not.
		/// </summary>
		public bool CanDuplicateCurrentSession => this.GetValue(CanDuplicateCurrentSessionProperty);


		/// <summary>
		/// Close all tab items.
		/// </summary>
		public void CloseAllMainTabItems()
		{
			foreach (var tabItem in this.mainTabItems.Where(it => it.DataContext is IWorkspaceItem).ToArray())
				this.CloseMainTabItem(tabItem);
		}


		/// <summary>
		/// Close current tab item.
		/// </summary>
		public void CloseCurrentMainTabItem() =>
			(this.mainTabControl.SelectedItem as TabItem)?.Let(this.CloseMainTabItem);


		// Close given tab item.
		void CloseMainTabItem(TabItem tabItem)
		{
			// close comparison tab
			if (tabItem.DataContext is ComparisonSession comparison)
			{
				(this.DataContext as Workspace)?.Let(workspace => _ = workspace.DetachAndCloseSession(comparison));
				return;
			}

			// check session
			if (tabItem.DataContext is not Session session)
				return;

			// close file or session
			(this.DataContext as Workspace)?.Let(workspace =>
			{
				if (workspace.Sessions.Count == 1
				    && workspace.Sessions[0] == session
				    && !this.HasMultipleMainWindows)
				{
					if (!session.IsSourceOpened || session.ClearSourceCommand.TryExecute())
						return;
				}
				_ = workspace.DetachAndCloseSession(session);
			});
		}


		// Close all tab items except for given one.
		void CloseMainTabItemsOtherThan(TabItem tabItem)
		{
			foreach (var otherTabItem in this.mainTabItems.Where(it => it != tabItem && it.DataContext is IWorkspaceItem).ToArray())
				this.CloseMainTabItem(otherTabItem);
		}


		/// <summary>
		/// Command to close all tab items except for given one.
		/// </summary>
		public ICommand CloseMainTabItemsOtherThanCommand { get; }


		/// <summary>
		/// Close all tab items except for current one.
		/// </summary>
		public void CloseMainTabItemsOtherThanCurrent() =>
			(this.mainTabControl.SelectedItem as TabItem)?.Let(this.CloseMainTabItemsOtherThan);


		// Close all tab items at the right of given one.
		void CloseMainTabItemsRightOf(TabItem tabItem)
		{
			var index = this.mainTabItems.IndexOf(tabItem);
			if (index < 0)
				return;
			foreach (var rightTabItem in this.mainTabItems.Skip(index + 1).Where(it => it.DataContext is IWorkspaceItem).ToArray())
				this.CloseMainTabItem(rightTabItem);
		}


		/// <summary>
		/// Command to close all tab items at the right of given one.
		/// </summary>
		public ICommand CloseMainTabItemsRightOfCommand { get; }


		/// <summary>
		/// Close all tab items at the right of current one.
		/// </summary>
		public void CloseMainTabItemsRightOfCurrent() =>
			(this.mainTabControl.SelectedItem as TabItem)?.Let(this.CloseMainTabItemsRightOf);


		// Show the initial dialogs of PixelViewer, then open the files requested before closing the initial dialogs and the file given when launching.
		async Task CompleteInitialDialogsAsync()
		{
			// show dialogs
			await this.ShowPixelViewerInitialDialogs();
			if (this.IsClosed || this.Application.IsShutdownStarted)
				return;

			// collect files to open
			var fileNames = new List<string>(this.pendingFilesToOpen);
			this.pendingFilesToOpen.Clear();
			(this.Application as App)?.TakeLaunchFilePath()?.Let(fileNames.Add);

			// open files
			if (fileNames.IsNotEmpty())
				await this.OpenFilesAsync(fileNames);
		}


		/// <summary>
		/// Create tab item and its session.
		/// </summary>
		public void CreateMainTabItem() =>
			(this.DataContext as Workspace)?.Let(it => it.CreateAndAttachSession(it.Sessions.Count));
		

		/// <summary>
		/// Command to close given tab item.
		/// </summary>
		public ICommand CloseMainTabItemCommand { get; }


		/// <summary>
		/// Create new main window.
		/// </summary>
		public void CreateMainWindow() =>
			this.Application.ShowMainWindowAsync();


		// Detach from activated session.
		void DetachFromActivatedSession()
        {
			if (this.attachedActivatedSession is null)
				return;
			this.attachedActivatedSession.PropertyChanged -= this.OnActivatedSessionPropertyChanged;
			this.attachedActivatedSession = null;
			this.UpdateCanShowTaskbarIconProgress();
        }


		// Detach tab item from session.
		static void DetachTabItemFromSession(TabItem tabItem)
		{
			(tabItem.Content as SessionControl)?.Let(it => it.Comparison = null);
			(tabItem.Header as Control)?.Let((it) => it.DataContext = null);
			(tabItem.Content as Control)?.Let((it) => it.DataContext = null);
			tabItem.DataContext = null;
		}
		
		
		// Dispose native menu item properly.
		void DisposeNativeMenuItem(NativeMenuItem menuItem)
		{
			menuItem.Menu?.Let(menu =>
			{
				foreach (var item in menu.Items)
				{
					if (item is NativeMenuItem menuItem)
						this.DisposeNativeMenuItem(menuItem);
				}
				menu.Items.Clear();
			});
		}


		/// <summary>
		/// Duplicate current session right after it.
		/// </summary>
		public void DuplicateCurrentSession()
		{
			if ((this.DataContext as Workspace)?.ActivatedSession is Session session)
				this.DuplicateSessionToWindow(session, this);
		}


		// Duplicate session of given tab item right after it.
		void DuplicateSession(TabItem tabItem)
		{
			if (tabItem.DataContext is Session session)
				this.DuplicateSessionToWindow(session, this);
		}


		/// <summary>
		/// Command to duplicate session of given tab item right after it.
		/// </summary>
		public ICommand DuplicateSessionCommand { get; }


		// Duplicate given session to a new window.
		async Task DuplicateSessionToNewWindowAsync(Session session, string? customTitle)
		{
			// the view-model of the new window is available only when the window-created action is called, which happens after the window has been created
			if (!await this.Application.ShowMainWindowAsync(newWindow =>
			{
				if (newWindow.DataContext is Workspace newWorkspace)
					_ = this.DuplicateSessionToNewWorkspaceAsync(session, newWorkspace, customTitle);
			}))
			{
				this.Logger.LogError("Unable to create new main window for session to be duplicated");
			}
		}


		// Duplicate given session to the workspace of a new window, in place of its empty session.
		async Task DuplicateSessionToNewWorkspaceAsync(Session session, Workspace newWorkspace, string? customTitle)
		{
			// duplicate session
			var emptySession = newWorkspace.Sessions.OfType<Session>().FirstOrDefault();
			try
			{
				if (await newWorkspace.DuplicateSessionAsync(session, 0, customTitle) is null)
					return;
			}
			catch (Exception ex)
			{
				this.Logger.LogError(ex, "Unable to duplicate session {session} to new window", session);
				return;
			}

			// close empty session
			if (emptySession is not null && emptySession.Owner == newWorkspace)
				_ = newWorkspace.DetachAndCloseSession(emptySession);
		}


		// Duplicate given session to given window, right after the session if the window is this one, or to a new window if the window is null.
		void DuplicateSessionToWindow(Session session, MainWindow? window)
		{
			// check state
			if (session.Owner != this.DataContext || !session.IsSourceOpened)
				return;
			var customTitle = session.CustomTitle?.Let(it => Workspace.SelectDuplicateCustomTitle(it, this.GetCustomSessionTitles()));

			// duplicate to new window
			if (window is null)
			{
				_ = this.DuplicateSessionToNewWindowAsync(session, customTitle);
				return;
			}

			// duplicate to window
			if (window.IsClosed || window.DataContext is not Workspace workspace)
				return;
			var index = window == this
				? workspace.Sessions.IndexOf(session) + 1
				: workspace.Sessions.Count;
			_ = this.DuplicateSessionToWindowAsync(session, window, workspace, index, customTitle);
		}


		// Duplicate given session to given window at given position, then activate the window.
		async Task DuplicateSessionToWindowAsync(Session session, MainWindow window, Workspace workspace, int index, string? customTitle)
		{
			// duplicate
			try
			{
				if (await workspace.DuplicateSessionAsync(session, index, customTitle) is null)
					return;
			}
			catch (Exception ex)
			{
				this.Logger.LogError(ex, "Unable to duplicate session {session}", session);
				return;
			}

			// activate window
			if (window != this && !window.IsClosed)
				window.ActivateAndBringToFront();
		}


		// Find index of main tab item attached to given workspace item.
		int FindMainTabItemIndex(IWorkspaceItem item)
		{
			for (var i = this.mainTabItems.Count - 1; i >= 0; --i)
			{
				if (this.mainTabItems[i].DataContext == item)
					return i;
			}
			return -1;
		}


		// Get custom titles of sessions in all windows.
		string?[] GetCustomSessionTitles() =>
			this.Application.MainWindows
				.Select(it => it.DataContext)
				.OfType<Workspace>()
				.SelectMany(it => it.Sessions)
				.Select(it => it.CustomTitle)
				.ToArray();


		// Get header of menu item which represents given window.
		string GetTargetWindowMenuItemHeader(MainWindow window)
		{
			var workspace = window.DataContext as Workspace;
			var title = workspace?.ActivatedSession?.Title ?? this.Application.GetStringNonNull("Session.EmptyTitle");
			var sessionCount = workspace?.Sessions.Count ?? 0;
			return sessionCount > 1
				? this.Application.GetFormattedString("MainWindow.WindowMenuItem", title, sessionCount)
				: title;
		}


		/// <summary>
		/// Check whether at least 2 sessions are hosted by the window or not.
		/// </summary>
		public bool HasMultipleSessions => this.GetValue(HasMultipleSessionsProperty);


		// Move given session to a new window.
		async Task MoveSessionToNewWindowAsync(Session session)
		{
			if (!await this.Application.ShowMainWindowAsync(newWindow =>
			{
				if (newWindow.DataContext is Workspace newWorkspace)
					MoveSessionToNewWorkspace(session, newWorkspace);
			}))
			{
				this.Logger.LogError("Unable to create new main window for session to be moved");
			}
		}


		// Move given session to the workspace of a new window.
		internal static void MoveSessionToNewWorkspace(Session session, Workspace newWorkspace)
		{
			// find empty session
			var emptySession = newWorkspace.Sessions.OfType<Session>().FirstOrDefault();

			// transfer session
			newWorkspace.AttachSession(0, session);
			newWorkspace.ActivatedSession = session;

			// close empty session
			if (emptySession is not null)
				_ = newWorkspace.DetachAndCloseSession(emptySession);
		}


		// Move given session to given window, or to a new window if the window is null.
		void MoveSessionToWindow(Session session, MainWindow? window)
		{
			// check state
			if (session.Owner != this.DataContext)
				return;

			// move to new window
			if (window is null)
			{
				if (this.HasMultipleSessions)
					_ = this.MoveSessionToNewWindowAsync(session);
				return;
			}

			// move to window
			if (window.IsClosed || window.DataContext is not Workspace workspace)
				return;
			window.AttachSessionFromOtherWindow(session, workspace.Sessions.Count);
		}


		// Called when property of activated session changed.
		void OnActivatedSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
		{
			switch(e.PropertyName)
            {
				case nameof(Session.HasRenderingError):
				case nameof(Session.InsufficientMemoryForRenderedImage):
					this.updateTitleBarAction.Schedule();
					break;
				case nameof(Session.IsProcessingImage):
					this.UpdateCanShowTaskbarIconProgress();
					break;
				case nameof(Session.IsSourceOpened):
					this.UpdateCanDuplicateCurrentSession();
					if (Platform.IsMacOS)
						this.updateTargetWindowNativeMenusAction.Schedule();
					break;
            }
		}


		// Called when strings of application updated.
		void OnApplicationStringsUpdated(object? sender, EventArgs e)
		{
			if (Platform.IsMacOS)
				this.areNativeMenuItemHeadersRefreshNeeded = !this.IsActive;
		}


		// Attach to view-model.
		protected override void OnAttachToViewModel(Workspace workspace)
		{
			// call base
			base.OnAttachToViewModel(workspace);

			// create tab items
			foreach (var item in workspace.Sessions)
			{
				var tabItem = this.AttachTabItemToWorkspaceItem(item);
				this.mainTabItems.Insert(this.mainTabItems.Count - 1, tabItem);
			}

			// attach to workspace
			workspace.Window = this;
			(workspace.Sessions as INotifyCollectionChanged)?.Let((it) => it.CollectionChanged += this.OnSessionsChanged);
			this.SetValue(HasMultipleSessionsProperty, workspace.Sessions.Count > 1);

			// select tab item according to activated session
			if (workspace.Sessions.IsNotEmpty())
			{
				var tabIndex = workspace.ActivatedSession is not null ? this.FindMainTabItemIndex(workspace.ActivatedSession) : -1;
				this.mainTabControl.SelectedIndex = tabIndex > 0 ? tabIndex : 0;
			}
			else
				workspace.CreateAndAttachSession();

			// attach to activated session
			if (workspace.ActivatedSession is Session activatedSession)
				this.AttachToActivatedSession(activatedSession);
		}


		/// <inheritdoc/>
		protected override void OnClosed(EventArgs e)
		{
			// [Workaround] Remove bindings to window to prevent window leakage
			if (Platform.IsMacOS) 
			{
				NativeMenu.GetMenu(this)?.Let(menu =>
				{
					foreach (var item in menu.Items)
					{
						if (item is NativeMenuItem menuItem)
							this.DisposeNativeMenuItem(menuItem);
					}
					menu.Items.Clear();
				});
			}
			
			// detach from application
			if (Platform.IsMacOS)
				(this.Application.RecentlyActiveMainWindows as INotifyCollectionChanged)?.Let(it => it.CollectionChanged -= this.OnRecentlyActiveMainWindowsChanged);
			this.Application.StringsUpdated -= this.OnApplicationStringsUpdated;

			// cancel updating native menus
			this.updateTargetWindowNativeMenusAction.Cancel();

			// call base
			base.OnClosed(e);
		}


		// Detach from view-model.
        protected override void OnDetachFromViewModel(Workspace workspace)
        {
			// detach from activated session
			this.DetachFromActivatedSession();

			// clear tab items
			this.mainTabControl.SelectedIndex = 0;
			for (var i = this.mainTabItems.Count - 1; i > 0; --i)
			{
				DetachTabItemFromSession(this.mainTabItems[i]);
				this.mainTabItems.RemoveAt(i);
			}

			// detach from workspace
			workspace.Window = null;
			this.SetValue(HasMultipleSessionsProperty, false);
			(workspace.Sessions as INotifyCollectionChanged)?.Let(it => it.CollectionChanged -= this.OnSessionsChanged);

			// call base
			base.OnDetachFromViewModel(workspace);
        }


		// Called when drag leave tab item.
		void OnDragLeaveTabItem(object? sender, TabItemEventArgs e)
		{
			if (e.Item is not TabItem tabItem)
				return;
			ItemInsertionIndicator.SetInsertingItemAfter(tabItem, false);
			ItemInsertionIndicator.SetInsertingItemBefore(tabItem, false);
		}


		// Called when drag over.
		void OnDragOverTabItem(object? sender, DragOnTabItemEventArgs e)
		{
			// check state
			if (e.Handled || e.Item is not TabItem tabItem)
				return;
			
			// setup
			e.DragEffects = DragDropEffects.None;
			e.Handled = true;

			// handle file dragging
			if (e.DataTransfer.HasFiles)
			{
				if (e.ItemIndex < this.mainTabItems.Count - 1)
					this.mainTabControl.SelectedIndex = e.ItemIndex;
				e.DragEffects = DragDropEffects.Copy;
				return;
			}
			
			// handle workspace item dragging
			if (e.DataTransfer.TryGetGCHandle(DraggingSessionFormat, out var itemHandle) 
			    && itemHandle.Target is IWorkspaceItem item
			    && e.ItemIndex < this.mainTabItems.Count - 1)
			{
				// find source position
				if ((item as CarinaStudio.ViewModels.ViewModel)?.Owner is not Workspace workspace)
					return;
				var srcIndex = workspace.Sessions.IndexOf(item);
				if (srcIndex < 0)
					return;
				
				// select target position
				var targetIndex = e.PointerPosition.X <= e.HeaderVisual.Bounds.Width / 2
					? e.ItemIndex
					: e.ItemIndex + 1;
				
				// update insertion indicator
				if (workspace != this.DataContext
					|| (srcIndex != targetIndex && srcIndex + 1 != targetIndex))
				{
					var insertAfter = (targetIndex != e.ItemIndex);
					ItemInsertionIndicator.SetInsertingItemAfter(tabItem, insertAfter);
					ItemInsertionIndicator.SetInsertingItemBefore(tabItem, !insertAfter);
				}
				else
				{
					ItemInsertionIndicator.SetInsertingItemAfter(tabItem, false);
					ItemInsertionIndicator.SetInsertingItemBefore(tabItem, false);
				}
				
				// complete
				this.mainTabControl.ScrollHeaderIntoView(e.ItemIndex);
				e.DragEffects = DragDropEffects.Move;
			}
		}


		// Called when drop.
		void OnDropOnTabItem(object? sender, DragOnTabItemEventArgs e)
		{
			// drag and drop is not supported properly on Linux
			if (Platform.IsLinux)
				return;
			
			// check state
			if (e.Handled || e.Item is not TabItem tabItem)
				return;
			
			// clear insertion indicators
			ItemInsertionIndicator.SetInsertingItemAfter(tabItem, false);
			ItemInsertionIndicator.SetInsertingItemBefore(tabItem, false);
			
			// drop files
			if (e.DataTransfer.HasFiles)
			{
				// find tab
				if (e.ItemIndex >= this.mainTabItems.Count - 1)
				{
					if ((this.DataContext as Workspace)?.CreateAndAttachSession() is null)
						return;
				}

				// drop data
				(this.mainTabItems[e.ItemIndex].Content as SessionControl)?.Let(it =>
				{
					_ = it.DropDataAsync(e.DataTransfer, e.KeyModifiers);
				});

				// complete
				e.Handled = true;
				return;
			}

			// drop workspace item
			if (e.DataTransfer.TryGetGCHandle(DraggingSessionFormat, out var itemHandle)
			    && itemHandle.Target is IWorkspaceItem item
			    && e.ItemIndex < this.mainTabItems.Count - 1)
			{
				// find source position
				if ((item as CarinaStudio.ViewModels.ViewModel)?.Owner is not Workspace srcWorkspace)
					return;
				var srcIndex = srcWorkspace.Sessions.IndexOf(item);
				if (srcIndex < 0)
					return;
				
				// select target position
				var targetIndex = e.PointerPosition.X <= e.HeaderVisual.Bounds.Width / 2
					? e.ItemIndex
					: e.ItemIndex + 1;
				
				// move workspace item
				if (srcWorkspace == this.DataContext)
				{
					// move in the window
					if (srcIndex != targetIndex && srcIndex + 1 != targetIndex)
					{
						if (srcIndex < targetIndex)
						{
							using var _ = this.mainTabControl.EnterMovingItemScope(srcIndex, targetIndex - 1);
							// [Workaround] prevent unexpected content flickering in tab
							this.mainTabControl.SelectedIndex = targetIndex - 1;
							srcWorkspace.MoveSession(srcIndex, targetIndex - 1);
						}
						else
						{
							using var _ = this.mainTabControl.EnterMovingItemScope(srcIndex, targetIndex);
							// [Workaround] prevent unexpected content flickering in tab
							this.mainTabControl.SelectedIndex = targetIndex;
							srcWorkspace.MoveSession(srcIndex, targetIndex);
						}
					}

					// [Workaround] Sometimes the content of tab item will gone after moving tab item
					this.RefreshMainTabItemContent();
				}
				else if (this.DataContext is Workspace targetWorkspace)
				{
					// attach to target workspace
					targetWorkspace.AttachWorkspaceItem(targetIndex, item);
					targetWorkspace.ActivatedSession = item;

					// [Workaround] Sometimes the content of tab item will gone after moving tab item
					this.RefreshMainTabItemContent();

					// activate
					this.ActivateAndBringToFront();
				}

				// complete
				e.Handled = true;
			}
		}


		/// <inheritdoc/>
		protected override void OnInitialDialogsClosed()
		{
			base.OnInitialDialogsClosed();
			_ = this.CompleteInitialDialogsAsync();
		}


		// Called when selection of main tab control changed.
        void OnMainTabControlSelectionChanged()
		{
			if (this.mainTabControl.SelectedIndex >= this.mainTabItems.Count - 1 && !this.IsClosed)
			{
				if (this.mainTabItems.Count > 1)
					this.CreateMainTabItem();
			}
			else
			{
				// update activated session, a tab item whose session has been detached from the workspace activates nothing
				var sessionControl = this.mainTabControl.SelectedItem as Control;
				var item = sessionControl?.DataContext as IWorkspaceItem;
				(this.DataContext as Workspace)?.Let(workspace =>
				{
					workspace.ActivatedSession = item switch
					{
						Session session => session.Owner == workspace ? session : null,
						ComparisonSession comparison => comparison.Owner == workspace ? comparison : null,
						_ => null,
					};
				});

				// update state of closing tab items
				this.UpdateCanCloseMainTabItemsRightOfCurrent();

				// focus on content later to make sure that view has been attached to visual tree
				this.SynchronizationContext.Post(() =>
				{
					((this.mainTabControl.SelectedItem as TabItem)?.Content as IInputElement)?.Focus();
				});
			}
		}


		/// <inheritdoc/>
		protected override void OnOpened(EventArgs e)
		{
			base.OnOpened(e);
#if DEMO
			this.SynchronizationContext.Post(() =>
			{
				this.WindowState = WindowState.Normal;
				(this.Screens.ScreenFromWindow(this.PlatformImpl) ?? this.Screens.Primary)?.Let(screen =>
				{
					var workingArea = screen.WorkingArea;
					var w = (workingArea.Width * 0.95) / 4;
					var h = (workingArea.Height * 0.95) / 3;
					var u = Math.Min(w, h);
					var sysDecorSizes = this.GetSystemDecorationSizes();
					if (Platform.IsNotMacOS)
						u /= screen.PixelDensity;
					this.Width = u * 4;
					this.Height = this.ExtendClientAreaToDecorationsHint
						? u * 3
						: u * 3 - sysDecorSizes.Top - sysDecorSizes.Bottom;
				});
			});
#endif
		}
		
		
		// Called when previewing key down.
		void OnPreviewKeyDown(object?  sender, KeyEventArgs e)
		{
			var isCtrlPressed = Platform.IsMacOS
				? (e.KeyModifiers & KeyModifiers.Meta) != 0
				: (e.KeyModifiers & KeyModifiers.Control) != 0;
			if (isCtrlPressed)
			{
				switch (e.Key)
				{
					case Key.D:
						// triggered through native menu on macOS
						if (Platform.IsNotMacOS && (e.KeyModifiers & KeyModifiers.Shift) != 0)
						{
							this.DuplicateCurrentSession();
							e.Handled = true;
						}
						break;
					case Key.Left:
						if (this.mainTabControl.SelectedIndex > 0)
							--this.mainTabControl.SelectedIndex;
						else if (this.mainTabItems.Count > 1)
							this.mainTabControl.SelectedIndex = this.mainTabItems.Count - 2;
						e.Handled = true;
						break;
					case Key.N:
						if (Platform.IsNotMacOS) // Will be triggered through NativeMenu on macOS
							this.CreateMainWindow();
						e.Handled = true;
						break;
					case Key.Right:
						if (this.mainTabControl.SelectedIndex < this.mainTabItems.Count - 2)
							++this.mainTabControl.SelectedIndex;
						else if (this.mainTabItems.Count > 1)
							this.mainTabControl.SelectedIndex = 0;
						e.Handled = true;
						break;
					case Key.T:
						if (Platform.IsNotMacOS) // Will be triggered through NativeMenu on macOS
							this.CreateMainTabItem();
						e.Handled = true;
						break;
					case Key.W:
						if (Platform.IsNotMacOS) // Will be triggered through NativeMenu on macOS
							this.CloseCurrentMainTabItem();
						e.Handled = true;
						break;
				}
			}
			((this.mainTabControl.SelectedItem as TabItem)?.Content as SessionControl)?.OnPreviewKeyDown(e);
		}
		
		
		// Called when previewing key up.
		void OnPreviewKeyUp(object?  sender, KeyEventArgs e)
		{
			((this.mainTabControl.SelectedItem as TabItem)?.Content as SessionControl)?.OnPreviewKeyUp(e);
		}


		// Called when property changed.
		protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
		{
			base.OnPropertyChanged(change);
			var property = change.Property;
			if (property == HeightProperty 
				|| property == WidthProperty
				|| property == WindowStateProperty)
			{
				// ReSharper disable ConditionalAccessQualifierIsNonNullableAccordingToAPIContract
				if (this.WindowState == WindowState.Normal)
					this.relayoutContentAction?.Reschedule();
				else
					this.relayoutContentAction?.Cancel();
				// ReSharper restore ConditionalAccessQualifierIsNonNullableAccordingToAPIContract
			}
			else if (property == IsActiveProperty)
			{
				// refresh headers of native menu items which were not refreshed while the window was inactive
				if (this.IsActive && this.areNativeMenuItemHeadersRefreshNeeded)
				{
					this.areNativeMenuItemHeadersRefreshNeeded = false;
					this.RefreshNativeMenuItemHeaders();
				}

				// update native menus of other windows to move or copy session to before they open
				if (this.IsActive && Platform.IsMacOS)
					this.updateTargetWindowNativeMenusAction.Execute();
			}
		}


		// Called when list of recently active main windows changed.
		void OnRecentlyActiveMainWindowsChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
			this.updateTargetWindowNativeMenusAction.Schedule();


		// Called when collection of sessions has been changed.
		void OnSessionsChanged(object? sender, NotifyCollectionChangedEventArgs e)
		{
			switch (e.Action)
			{
				case NotifyCollectionChangedAction.Add:
				{
					var tabIndex = e.NewStartingIndex;
					foreach (IWorkspaceItem? item in e.NewItems.AsNonNull())
					{
						if (item is null)
							continue;
						var tabItem = this.AttachTabItemToWorkspaceItem(item);
						this.mainTabItems.Insert(tabIndex, tabItem);
						this.mainTabControl.SelectedIndex = tabIndex++;
					}
					break;
				}
				case NotifyCollectionChangedAction.Move:
				{
					var selectedIndex = this.mainTabControl.SelectedIndex;
					this.mainTabItems.Move(e.OldStartingIndex, e.NewStartingIndex);
					if (selectedIndex == e.OldStartingIndex)
						this.mainTabControl.SelectedIndex = e.NewStartingIndex;
					break;
				}
				case NotifyCollectionChangedAction.Remove:
				{
					foreach (IWorkspaceItem? item in e.OldItems.AsNonNull())
					{
						if (item is null)
							continue;
						var tabIndex = this.FindMainTabItemIndex(item);
						if (tabIndex < 0)
							continue;
						if (this.mainTabControl.SelectedIndex == tabIndex)
						{
							if (tabIndex > 0)
								this.mainTabControl.SelectedIndex = (tabIndex - 1);
							else if (tabIndex < this.mainTabItems.Count - 2)
								this.mainTabControl.SelectedIndex = (tabIndex + 1);
							else
								this.mainTabControl.SelectedIndex = -1;
						}
						DetachTabItemFromSession(this.mainTabItems[tabIndex]);
						this.mainTabItems.RemoveAt(tabIndex);
					}
					(this.DataContext as Workspace)?.Let((it) =>
					{
						if (it.Sessions.IsEmpty() && !this.IsClosed)
						{
							if (this.HasMultipleMainWindows)
							{
								this.Logger.LogWarning("Close window because all sessions were closed");
								this.Close();
							}
							else
								it.CreateAndAttachSession();
						}
					});
					break;
				} 
			}
			this.SetValue(HasMultipleSessionsProperty, (this.DataContext as Workspace)?.Sessions.Count > 1);
			this.UpdateCanCloseMainTabItemsRightOfCurrent();
			if (Platform.IsMacOS)
				this.updateTargetWindowNativeMenusAction.Schedule();
		}


		// Called when tab item dragged.
		void OnTabItemDragged(object? sender, TabItemDraggedEventArgs e)
		{
			// prevent dragging tab on Linux because drag-and-drop is not supported properly
			if (Platform.IsLinux)
				return;

			// get workspace item
			if((e.Item as TabItem)?.DataContext is not IWorkspaceItem item)
				return;
			
			// prepare dragging data
			var data = new DataTransfer();
			var itemHandle = GCHandle.Alloc(item, GCHandleType.Weak);
			data.Add(DraggingSessionFormat, itemHandle);

			// start dragging workspace item
			DragDrop.DoDragDropAsync(e.PointerPressedEventArgs, data, DragDropEffects.Move).GetAwaiter().UnsafeOnCompleted(() => itemHandle.Free());
		}


		// Property of view-model changed.
        protected override void OnViewModelPropertyChanged(PropertyChangedEventArgs e)
        {
            base.OnViewModelPropertyChanged(e);
			if (this.DataContext is not Workspace workspace)
				return;
			if (e.PropertyName == nameof(Workspace.ActivatedSession))
			{
				var activatedSession = workspace.ActivatedSession;
				var tabIndex = activatedSession is not null ? this.FindMainTabItemIndex(activatedSession) : -1;
				if (tabIndex < 0)
				{
					if (activatedSession is not null)
						this.mainTabControl.SelectedIndex = 0;
				}
				else if (this.mainTabControl.SelectedIndex != tabIndex)
					this.mainTabControl.SelectedIndex = tabIndex;
				if (activatedSession is Session session)
					this.AttachToActivatedSession(session);
				else
					this.DetachFromActivatedSession();
				this.UpdateCanDuplicateCurrentSession();
				if (Platform.IsMacOS)
					this.updateTargetWindowNativeMenusAction.Schedule();
			}
        }


		/// <summary>
		/// Open files in an empty tab through the same flow as opening files by user. The files are opened after closing the initial dialogs.
		/// </summary>
		/// <param name="fileNames">Names of files to open.</param>
		/// <returns>Task of opening files.</returns>
		public async Task OpenFilesAsync(IList<string> fileNames)
		{
			// check state
			if (fileNames.IsEmpty() || this.IsClosed || this.DataContext is not Workspace workspace)
				return;

			// open files after closing the initial dialogs
			if (!this.AreInitialDialogsClosed)
			{
				this.pendingFilesToOpen.AddRange(fileNames);
				return;
			}

			// select an empty session, or create one
			var session = workspace.Sessions.OfType<Session>().FirstOrDefault(it => string.IsNullOrEmpty(it.SourceFileName)) ?? workspace.CreateAndAttachSession();
			workspace.ActivatedSession = session;

			// find the control of the session
			var tabIndex = this.FindMainTabItemIndex(session);
			if (tabIndex < 0 || this.mainTabItems[tabIndex].Content is not SessionControl sessionControl)
			{
				this.Logger.LogError("No control of session to open {count} file(s)", fileNames.Count);
				return;
			}

			// wait for attaching the control to the window, which is needed to show dialogs
			if (!((ILogical)sessionControl).IsAttachedToLogicalTree)
			{
				var attachingCompletionSource = new TaskCompletionSource();
				void OnAttachedToLogicalTree(object? sender, LogicalTreeAttachmentEventArgs e) => attachingCompletionSource.TrySetResult();
				sessionControl.AttachedToLogicalTree += OnAttachedToLogicalTree;
				try
				{
					await attachingCompletionSource.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
				}
				catch (TimeoutException)
				{
					this.Logger.LogError("Timeout waiting for attaching control of session to open {count} file(s)", fileNames.Count);
					return;
				}
				finally
				{
					sessionControl.AttachedToLogicalTree -= OnAttachedToLogicalTree;
				}
			}

			// open files
			await sessionControl.OpenFilesAsync(fileNames, preferNewSession: false);
		}


		// Refresh content of tab items.
		// [Workaround] Sometimes the content of tab item will gone after moving tab item
		void RefreshMainTabItemContent() =>
			(this.Content as Control)?.Let(it =>
			{
				var margin = it.Margin;
				it.Margin = new(0, 0, 0, -1);
				this.SynchronizationContext.Post(() => it.Margin = margin);
			});


		// Refresh headers of native menu items.
		// [Workaround] Headers of first level menu items won't be refreshed while window is inactive
		void RefreshNativeMenuItemHeaders()
		{
			if (NativeMenu.GetMenu(this) is not { } nativeMenu)
				return;
			var menuItems = nativeMenu.Items.ToArray();
			if (menuItems.IsEmpty())
				return;
			nativeMenu.Items.Clear();
			this.SynchronizationContext.PostDelayed(() => nativeMenu.Items.AddAll(menuItems), RefreshNativeMenuItemHeadersDelay);
		}


		/// <summary>
		/// Reset title of current session.
		/// </summary>
		public void ResetCurrentSessionTitle() =>
			(this.mainTabControl.SelectedItem as TabItem)?.Let(this.ResetSessionTitle);


		// Reset title of session.
		void ResetSessionTitle(TabItem tabItem)
        {
			if (tabItem.DataContext is IWorkspaceItem item)
				item.CustomTitle = null;
		}


		/// <summary>
		/// Command to reset title of session.
		/// </summary>
		public ICommand ResetSessionTitleCommand { get; }


		// Select other windows which a session can be moved or copied to, from the most recently active one.
		IList<MainWindow> SelectTargetWindows() =>
			this.Application.RecentlyActiveMainWindows.ToArray()
				.OfType<MainWindow>()
				.Where(it => it != this && !it.IsClosed)
				.ToArray();


		/// <summary>
		/// Set custom title of current session.
		/// </summary>
		public async Task SetCurrentCustomSessionTitle()
		{
			if (this.mainTabControl.SelectedItem is TabItem tabItem)
				await this.SetCustomSessionTitle(tabItem);
		}


		// Set custom title of session.
		async Task SetCustomSessionTitle(TabItem tabItem)
		{
			// check item
			if (tabItem.DataContext is not IWorkspaceItem item)
				return;

			// input custom title
			var customTitle = await new TextInputDialog()
			{
				InitialText = item.CustomTitle,
				Message = this.GetResourceObservable("String/MainWindow.SetCustomSessionTitle.Message"),
			}.ShowDialog(this);
			if (string.IsNullOrWhiteSpace(customTitle))
				return;

			// set title
			item.CustomTitle = customTitle;
		}


		/// <summary>
		/// Command to set custom title of session.
		/// </summary>
		public ICommand SetCustomSessionTitleCommand { get; }


		// Show PixelViewer specific initial dialogs.
		async Task ShowPixelViewerInitialDialogs()
		{
			// check state
			if (this.IsClosed || this.Application.IsShutdownStarted)
				return;
			
			// hint for refreshing application icon on macOS
			var appVersion = this.Application.Assembly.GetName().Version;
			var prevVersion = this.Application.PreviousVersion;
			if (Platform.IsMacOS 
			    && appVersion?.Major == 3
			    && (prevVersion?.Major).GetValueOrDefault() < 3
			    && !this.Application.IsFirstLaunch
			    && !IsRefreshingAppIconOnMacOSHintDialogShown)
			{
				IsRefreshingAppIconOnMacOSHintDialogShown = true;
				var result = await new MessageDialog
				{
					Buttons = MessageDialogButtons.YesNo,
					Icon = MessageDialogIcon.Information,
					Message = this.Application.GetObservableString("MainWindow.RefreshingAppIconOnMacOSHint"),
				}.ShowDialog(this);
				if (result == MessageDialogResult.Yes)
					Platform.OpenLink("https://carinastudio.net/PixelViewer/InstallAndUpgrade#Upgrade");
			}
		}
		
		
		// Update whether at least one tab item is at the right of current tab item or not, the last tab item is the one for creating tab item.
		void UpdateCanCloseMainTabItemsRightOfCurrent()
		{
			var index = this.mainTabControl.SelectedIndex;
			this.SetValue(CanCloseMainTabItemsRightOfCurrentProperty, index >= 0 && index < this.mainTabItems.Count - 2);
		}


		// Update whether the current session can be duplicated or not.
		void UpdateCanDuplicateCurrentSession() =>
			this.SetValue(CanDuplicateCurrentSessionProperty, (this.DataContext as Workspace)?.ActivatedSession is Session { IsSourceOpened: true });


		// Update whether the progress of taskbar icon can be shown or not.
		void UpdateCanShowTaskbarIconProgress()
		{
			// showing is delayed so that short processing, such as rendering each frame when playing frames, doesn't make the progress flash, hiding is performed immediately
			if (this.attachedActivatedSession?.IsProcessingImage == true)
			{
				if (!this.canShowTaskbarIconProgress)
					this.showTaskbarIconProgressAction.Schedule(ShowTaskbarIconProgressDelay);
			}
			else
			{
				this.showTaskbarIconProgressAction.Cancel();
				this.canShowTaskbarIconProgress = false;
			}

			// update state of taskbar icon
			this.updateTitleBarAction.Schedule();
		}


		// Update menu items of the context menu of a tab item for moving or copying its session to other windows.
		void UpdateTargetWindowMenuItems(ContextMenu contextMenu, IWorkspaceItem item)
		{
			foreach (var menuItem in contextMenu.Items.OfType<MenuItem>())
			{
				// select action
				Action<MainWindow?>? selectWindow = (item, menuItem.Name) switch
				{
					(Session session, "duplicateToWindowMenuItem") => window => this.DuplicateSessionToWindow(session, window),
					(Session session, "moveToWindowMenuItem") => window => this.MoveSessionToWindow(session, window),
					_ => null,
				};
				if (selectWindow is null)
				{
					// moving or duplicating a comparison is not supported
					if (menuItem.Name is "duplicateToWindowMenuItem" or "moveToWindowMenuItem")
					{
						menuItem.Items.Clear();
						menuItem.IsEnabled = false;
					}
					continue;
				}

				// update menu items
				menuItem.Items.Clear();
				var canSelectNewWindow = menuItem.Name == "duplicateToWindowMenuItem" || this.HasMultipleSessions;
				foreach (var targetWindowMenuItem in this.BuildTargetWindowMenuItems(selectWindow, canSelectNewWindow))
					menuItem.Items.Add(targetWindowMenuItem);
			}
		}


		// Update whether the menu item of closing tab items at the right of the tab item of given session is enabled or not.
		void UpdateCloseMainTabItemsRightOfMenuItem(ContextMenu contextMenu, IWorkspaceItem item)
		{
			var index = this.FindMainTabItemIndex(item);
			foreach (var menuItem in contextMenu.Items.OfType<MenuItem>())
			{
				if (menuItem.Name == "closeTabsRightMenuItem")
					menuItem.IsEnabled = index >= 0 && index < this.mainTabItems.Count - 2;
			}
		}


		// Update menu items of native menus for moving or copying the current session to other windows.
		void UpdateTargetWindowNativeMenus()
		{
			// update menu for copying session, its items are disabled when nothing can be copied because macOS keeps a menu item with submenu enabled
			var menuItems = this.BuildTargetWindowNativeMenuItems(window =>
			{
				if ((this.DataContext as Workspace)?.ActivatedSession is Session session)
					this.DuplicateSessionToWindow(session, window);
			}, true);
			if ((this.DataContext as Workspace)?.ActivatedSession is not Session activatedSession || !activatedSession.IsSourceOpened)
			{
				foreach (var menuItem in menuItems.OfType<NativeMenuItem>())
					menuItem.IsEnabled = false;
			}
			this.duplicateToWindowNativeMenu.Items.Clear();
			this.duplicateToWindowNativeMenu.Items.AddAll(menuItems);

			// update menu for moving session
			menuItems = this.BuildTargetWindowNativeMenuItems(window =>
			{
				if ((this.DataContext as Workspace)?.ActivatedSession is Session session)
					this.MoveSessionToWindow(session, window);
			}, this.HasMultipleSessions);
			this.moveToWindowNativeMenu.Items.Clear();
			this.moveToWindowNativeMenu.Items.AddAll(menuItems);
		}
	}
}
