using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Carina.PixelViewer.Media;
using Carina.PixelViewer.Media.Profiles;
using CarinaStudio;
using CarinaStudio.AppSuite.ViewModels;
using CarinaStudio.Collections;
using CarinaStudio.Configuration;
using CarinaStudio.Threading;
using CarinaStudio.ViewModels;
using CarinaStudio.Windows.Input;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Carina.PixelViewer.ViewModels
{
	/// <summary>
	/// Workspace.
	/// </summary>
	class Workspace : MainWindowViewModel
	{
		/// <summary>
		/// Property of <see cref="ActivatedSession"/>.
		/// </summary>
		public static readonly ObservableProperty<Session?> ActivatedSessionProp = ObservableProperty.Register<Workspace, Session?>(nameof(ActivatedSession));
		/// <summary>
		/// Property of <see cref="EffectiveScreenColorSpace"/>.
		/// </summary>
		public static readonly ObservableProperty<ColorSpace> EffectiveScreenColorSpaceProp = ObservableProperty.Register<Workspace, ColorSpace>(nameof(EffectiveScreenColorSpace), ColorSpace.Default);
		/// <summary>
		/// Property of <see cref="Window"/>.
		/// </summary>
		public static readonly ObservableProperty<Window?> WindowProp = ObservableProperty.Register<Workspace, Window?>(nameof(Window), null);


		// Constants.
		const int UpdateEffectiveScreenColorSpaceInterval = 1000;


		// Static fields.
		static readonly Regex CustomTitleWithCounterRegex = new("^(?<BaseTitle>.*\\S)\\s\\((?<Counter>[1-9][0-9]{0,8})\\)$");


		// Fields.
		Screen? currentScreen;
		IDisposable? sessionActivationToken;
		readonly ObservableList<Session> sessions = new ObservableList<Session>();
		readonly ScheduledAction updateEffectiveScreenColorSpaceAction;
		readonly Observer<Rect> windowBoundsObserver;
		IDisposable? windowBoundsObserverToken;
		readonly Observer<bool> windowIsActiveObserver;
		IDisposable? windowIsActiveObserverToken;


		/// <summary>
		/// Initialize new <see cref="Workspace"/> instance.
		/// </summary>
		/// <param name="savedState">Saved state in JSON format.</param>
		public Workspace(JsonElement? savedState)
		{
			// setup properties
			this.Sessions = ListExtensions.AsReadOnly(this.sessions);

			// setup actions
			this.updateEffectiveScreenColorSpaceAction = new(async () =>
			{
				// check state
				if (this.IsDisposed)
					return;
				var window = this.GetValue(WindowProp);
				if (window is null || !window.IsVisible)
					return;

				// skip inactive window unless its color space is not resolved yet, the window may be deactivated before getting here, such as by laying out windows right after opening it
				if (!window.IsActive && this.currentScreen is not null)
					return;

				// check whether the screen is changed or not
				var screen = window.Screens.ScreenFromVisual(window);
				if (screen == null || screen.Bounds == this.currentScreen?.Bounds)
					return;
				
				// get screen color space
				this.currentScreen = screen;
				ColorSpace screenColorSpace;
				if (!ColorSpace.IsSystemScreenColorSpaceSupported || !this.Settings.GetValueOrDefault(SettingKeys.UseSystemScreenColorSpace))
					ColorSpace.TryGetColorSpace(this.Settings.GetValueOrDefault(SettingKeys.ScreenColorSpaceName), out screenColorSpace);
				else
				{
					try
					{
						screenColorSpace = await ColorSpace.GetSystemScreenColorSpaceAsync(window);
					}
					catch (Exception ex)
					{
						this.Logger.LogError(ex, "Unable to get system screen color space, fall-back to color space in settings");
						ColorSpace.TryGetColorSpace(this.Settings.GetValueOrDefault(SettingKeys.ScreenColorSpaceName), out screenColorSpace);
					}
				}
				this.Logger.LogDebug("Screen color space is '{screenColorSpace}'", screenColorSpace);

				// update state
				if (!this.IsDisposed)
					this.SetValue(EffectiveScreenColorSpaceProp, screenColorSpace);
			});
			this.windowBoundsObserver = new(_ => 
				this.updateEffectiveScreenColorSpaceAction.Schedule(UpdateEffectiveScreenColorSpaceInterval));
			this.windowIsActiveObserver = new(isActive => 
			{
				if (isActive)
				{
					this.currentScreen = null;
					this.updateEffectiveScreenColorSpaceAction.Reschedule();
				}
			});
			
			// attach to settings
			this.Settings.SettingChanged += this.OnSettingChanged;

			// restore state
			savedState?.Let(savedState =>
			{
				// check saved state
				if (savedState.ValueKind != JsonValueKind.Object)
					return;

				this.Logger.LogWarning("Start restoring state");

				// restore sessions
				if (savedState.TryGetProperty(nameof(Sessions), out var jsonProperty) && jsonProperty.ValueKind == JsonValueKind.Array)
				{
					foreach (var jsonValue in jsonProperty.EnumerateArray())
						this.sessions.Add(new Session(this.Application, jsonValue) { Owner = this });
				}

				// restore activated session
				if (savedState.TryGetProperty(nameof(ActivatedSession), out jsonProperty)
					&& jsonProperty.TryGetInt32(out var intValue)
					&& intValue >= 0
					&& intValue < this.sessions.Count)
				{
					this.SetValue(ActivatedSessionProp, this.sessions[intValue]);
				}

				this.Logger.LogWarning("State restored, session count: {count}", this.sessions.Count);
			});
		}


		/// <summary>
		/// Get or set activated session.
		/// </summary>
		public Session? ActivatedSession
		{
			get => this.GetValue(ActivatedSessionProp);
			set => this.SetValue(ActivatedSessionProp, value);
		}


		/// <summary>
		/// Attach given <see cref="Session"/> to this instance.
		/// </summary>
		/// <param name="index">Index of session to be placed in <see cref="Sessions"/>.</param>
		/// <param name="session"><see cref="Session"/> to attach.</param>
		public void AttachSession(int index, Session session)
        {
			// check state
			this.VerifyAccess();
			this.VerifyDisposed();
			if (session.Owner == this)
				return;

			// check parameter
			if (index < 0 || index > this.sessions.Count)
				throw new ArgumentOutOfRangeException();

			// detach from current workspace
			(session.Owner as Workspace)?.DetachSession(session);

			// attach
			session.Owner = this;
			session.PropertyChanged += this.OnSessionPropertyChanged;
			this.sessions.Insert(index, session);
			this.Logger.LogDebug("Attach session {session} at {index}, count: {count}", session, index, this.sessions.Count);
		}


		/// <summary>
		/// Create new session.
		/// </summary>
		/// <param name="index">Index of created session to be put in <see cref="Sessions"/>.</param>
		/// <returns>Created <see cref="Session"/>.</returns>
		public Session CreateAndAttachSession(int index)
		{
			// check state
			this.VerifyAccess();
			this.VerifyDisposed();

			// create session
			var session = new Session(this.Application, null);
			this.Logger.LogDebug("Create session {session}", session);

			// close all panels as entering Sync View does if the window is synced
			if (this.Window is MainWindow window
			    && SyncViewManager.Default.IsSynced(window)
			    && this.Settings.GetValueOrDefault(SettingKeys.CloseAllPanelsWhenEnteringSyncView))
			{
				session.CloseAllPanels();
			}

			// attach
			this.AttachSession(index, session);

			// complete
			return session;
		}


		/// <summary>
		/// Create new session.
		/// </summary>
		/// <param name="param">Parameters of opening source image file, or null to create an empty session.</param>
		/// <returns>Created <see cref="Session"/>.</returns>
		public Session CreateAndAttachSession(Session.SourceFileParam? param = null) =>
			this.CreateAndAttachSession(this.Sessions.Count, param);


		/// <summary>
		/// Create new session.
		/// </summary>
		/// <param name="index">Index of created session to be put in <see cref="Sessions"/>.</param>
		/// <param name="param">Parameters of opening source image file, or null to create an empty session.</param>
		/// <returns>Created <see cref="Session"/>.</returns>
		public Session CreateAndAttachSession(int index, Session.SourceFileParam? param)
		{
			// check state
			this.VerifyAccess();
			this.VerifyDisposed();

			// create session
			var session = this.CreateAndAttachSession(index);

			// open file
			if (param is not null)
			{
				this.Logger.LogDebug("Open '{fileName}' after creating {session}", param.FileName, session);
				if (!session.OpenSourceFileCommand.TryExecute(param))
					this.Logger.LogError("Unable to open '{fileName}' after creating {session}", param.FileName, session);
			}

			// complete
			return session;
		}


		/// <summary>
		/// Create new session.
		/// </summary>
		/// <param name="index">Index of created session to be put in <see cref="Sessions"/>.</param>
		/// <param name="param">Parameters of opening source image file.</param>
		/// <param name="profile">Initial profile.</param>
		/// <returns>Created <see cref="Session"/>.</returns>
		public Session CreateAndAttachSession(int index, Session.SourceFileParam param, ImageRenderingProfile profile) => this.CreateAndAttachSession(index, param).Also(it =>
		{
			it.Profile = profile;
		});


		/// <summary>
		/// Detach given <see cref="Session"/> and close it.
		/// </summary>
		/// <param name="session">Session to close.</param>
		public async Task DetachAndCloseSession(Session session)
		{
			// check state
			this.VerifyAccess();
			this.VerifyDisposed();
			if (session.Owner != this)
				return;

			// detach
			this.DetachSession(session);

			// wait for completion
			await this.WaitForNecessaryTaskAsync(session.WaitForNecessaryTasksAsync());

			// dispose session
			session.Dispose();
		}


		/// <summary>
		/// Detach given <see cref="Session"/> from this instance.
		/// </summary>
		/// <param name="session"><see cref="Session"/> to detach.</param>
		public void DetachSession(Session session)
        {
			// check state
			this.VerifyAccess();
			if (session.Owner != this)
				return;

			// deactivate
			if (this.ActivatedSession == session && !this.IsDisposed)
				this.ActivatedSession = null;

			// detach
			session.PropertyChanged -= this.OnSessionPropertyChanged;
			session.Owner = null;
			this.sessions.Remove(session);
			this.Logger.LogDebug("Detach session {session}, count: {count}", session, this.sessions.Count);
		}


		// Dispose.
		protected override void Dispose(bool disposing)
		{
			// close all sessions
			foreach (var session in this.sessions)
			{
				this.Logger.LogWarning("Close session {session} when disposing workspace", session);
				session.PropertyChanged -= this.OnSessionPropertyChanged;
				session.Dispose();
			}
			this.sessions.Clear();

			// detach from settings
			this.Settings.SettingChanged -= this.OnSettingChanged;

			// call base
			base.Dispose(disposing);
		}


		/// <summary>
		/// Create a duplicate of given <see cref="Session"/>, which can be owned by another workspace, and attach it to this instance.
		/// </summary>
		/// <param name="session"><see cref="Session"/> to duplicate.</param>
		/// <param name="index">Index of the duplicate to be placed in <see cref="Sessions"/>.</param>
		/// <param name="customTitle">Custom title of the duplicate, or Null to keep the custom title of <paramref name="session"/>.</param>
		/// <returns>Task of duplicating. The result is the duplicate, or Null if this instance has been disposed before completion.</returns>
		public async Task<Session?> DuplicateSessionAsync(Session session, int index, string? customTitle)
		{
			// check state
			this.VerifyAccess();
			this.VerifyDisposed();

			// save state of session
			var savedState = await session.SaveStateForDuplicationAsync();
			if (this.IsDisposed)
				return null;

			// create duplicate
			var duplicate = new Session(this.Application, savedState);
			if (customTitle is not null)
				duplicate.CustomTitle = customTitle;
			this.Logger.LogDebug("Duplicate session {session} as {duplicate}", session, duplicate);

			// attach and activate
			this.AttachSession(Math.Clamp(index, 0, this.sessions.Count), duplicate);
			this.ActivatedSession = duplicate;
			return duplicate;
		}


		/// <summary>
		/// Get effective screen color space.
		/// </summary>
		public ColorSpace EffectiveScreenColorSpace => this.GetValue(EffectiveScreenColorSpaceProp);


		/// <summary>
		/// Move given session in <see cref="Sessions"/>.
		/// </summary>
		/// <param name="index">Index of session to be moved.</param>
		/// <param name="newIndex">Index of new position in <see cref="Sessions"/> before moving.</param>
		public void MoveSession(int index, int newIndex)
		{
			this.VerifyAccess();
			if (index < 0 || index >= this.sessions.Count)
				throw new ArgumentOutOfRangeException();
			if (newIndex < 0 || newIndex >= this.sessions.Count)
				throw new ArgumentOutOfRangeException();
			if (index == newIndex)
				return;
			this.sessions.Move(index, newIndex);
		}


		// Property changed.
        protected override void OnPropertyChanged(ObservableProperty property, object? oldValue, object? newValue)
        {
            base.OnPropertyChanged(property, oldValue, newValue);
			if (property == ActivatedSessionProp)
			{
				// deactivate
				this.sessionActivationToken = this.sessionActivationToken.DisposeAndReturnNull();

				// check value
				var newSession = (newValue as Session);
				if (newSession != null && !this.sessions.Contains(newSession))
				{
					this.Logger.LogError("Invalid session: {newSession}", newSession);
					this.SynchronizationContext.Post(() =>
					{
						if (!this.IsDisposed)
							this.ActivatedSession = null;
					});
					return;
				}

				// activate
				if (newSession != null)
				{
					this.Logger.LogDebug("Activate session {newSession}", newSession);
					this.sessionActivationToken = newSession.Activate();
				}
				this.InvalidateTitle();
			}
			else if (property == WindowProp)
			{
				this.windowBoundsObserverToken = this.windowBoundsObserverToken.DisposeAndReturnNull();
				this.windowIsActiveObserverToken = this.windowIsActiveObserverToken.DisposeAndReturnNull();
				(oldValue as Window)?.Let(it =>
					it.PositionChanged -= this.OnWindowPositionChanged);
				(newValue as Window)?.Let(it =>
				{
					this.windowBoundsObserverToken = it.GetObservable(Visual.BoundsProperty).Subscribe(this.windowBoundsObserver);
					this.windowIsActiveObserverToken = it.GetObservable(WindowBase.IsActiveProperty).Subscribe(this.windowIsActiveObserver);
					it.PositionChanged += this.OnWindowPositionChanged;
				});
				this.updateEffectiveScreenColorSpaceAction.Reschedule();
			}
        }


        // Called when property of session changed.
        void OnSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
		{
			if (sender is not Session session)
				return;
			switch (e.PropertyName)
			{
				case nameof(Session.Title):
					if (session == this.ActivatedSession)
						this.InvalidateTitle();
					break;
			}
		}


		// Called when application setting changed.
		void OnSettingChanged(object? sender, SettingChangedEventArgs e)
		{
			if (e.Key == SettingKeys.ScreenColorSpaceName)
			{
				if (!ColorSpace.IsSystemScreenColorSpaceSupported || !this.Settings.GetValueOrDefault(SettingKeys.UseSystemScreenColorSpace))
					this.updateEffectiveScreenColorSpaceAction.Reschedule();
			}
			else if (e.Key == SettingKeys.UseSystemScreenColorSpace)
			{
				if ((bool)e.Value && ColorSpace.IsSystemScreenColorSpaceSupported)
					this.updateEffectiveScreenColorSpaceAction.Reschedule();
			}
		}


		// Update title.
        protected override string OnUpdateTitle() => this.ActivatedSession?.Let(it => 
	        $"PixelViewer - {it.Title}") ?? "PixelViewer";


		// Called when window position changed.
		void OnWindowPositionChanged(object? sender, EventArgs e) =>
			this.updateEffectiveScreenColorSpaceAction.Schedule(UpdateEffectiveScreenColorSpaceInterval);


		// Split given custom title into its base title and counter, a title without counter is taken as counter 1.
		static string ParseCustomTitle(string customTitle, out int counter)
		{
			var match = CustomTitleWithCounterRegex.Match(customTitle);
			if (match.Success)
			{
				counter = int.Parse(match.Groups["Counter"].Value, CultureInfo.InvariantCulture);
				return match.Groups["BaseTitle"].Value;
			}
			counter = 1;
			return customTitle;
		}


		/// <inheritdoc/>
        public override bool SaveState(Utf8JsonWriter writer)
        {
			// start object
			writer.WriteStartObject();

			// save sessions
			writer.WritePropertyName(nameof(Sessions));
			writer.WriteStartArray();
			foreach (var session in this.sessions)
				session.SaveState(writer);
			writer.WriteEndArray();

			// save activated session
			var index = this.ActivatedSession != null ? this.sessions.IndexOf(this.ActivatedSession) : -1;
			if (index >= 0)
				writer.WriteNumber(nameof(ActivatedSession), index);

			// complete
			writer.WriteEndObject();
			return true;
		}


		/// <summary>
		/// Select custom title of the duplicate of a session.
		/// </summary>
		/// <param name="customTitle">Custom title of the session to be duplicated.</param>
		/// <param name="existingCustomTitles">Custom titles of all existing sessions.</param>
		/// <returns>Custom title of the duplicate, which is the base title followed by a counter larger than all counters used with the same base title.</returns>
		/// <remarks>A title ending with a counter in parentheses, such as 'Title (2)', is taken as its base title 'Title' with counter 2, and a title without a counter is taken as counter 1.</remarks>
		internal static string SelectDuplicateCustomTitle(string customTitle, IEnumerable<string?> existingCustomTitles)
		{
			// find the largest counter used with the same base title
			var baseTitle = ParseCustomTitle(customTitle, out var maxCounter);
			foreach (var existingCustomTitle in existingCustomTitles)
			{
				if (existingCustomTitle is null || ParseCustomTitle(existingCustomTitle, out var counter) != baseTitle)
					continue;
				if (counter > maxCounter)
					maxCounter = counter;
			}

			// append the next counter
			return $"{baseTitle} ({(maxCounter + 1).ToString(CultureInfo.InvariantCulture)})";
		}


        /// <summary>
        /// Get all <see cref="Session"/>s.
        /// </summary>
        public IList<Session> Sessions { get; }


		/// <summary>
		/// Get or set window which contains the workspace.
		/// </summary>
		public Window? Window
		{
			get => this.GetValue(WindowProp);
			set => this.SetValue(WindowProp, value);
		}
	}
}
