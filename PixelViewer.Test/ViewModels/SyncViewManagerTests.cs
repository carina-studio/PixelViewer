using Avalonia;
using Carina.PixelViewer.ViewModels;
using CarinaStudio.Configuration;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.ComponentModel;

namespace Carina.PixelViewer.Test.ViewModels;

/// <summary>
/// Tests of <see cref="SyncViewManager"/>, limited to what can be tested without main windows.
/// </summary>
[TestFixture]
class SyncViewManagerTests : BaseTests
{
	// Fields.
	readonly List<Session> sessions = [];


	/// <summary>
	/// Test for showing the image of another main window while the mode is off, without main windows.
	/// </summary>
	[Test]
	public void BlinkComparisonTest()
	{
		this.TestOnApplicationThread(() =>
		{
			var manager = SyncViewManager.Default;
			Assert.That(manager.BlinkComparisonSource, Is.Null, "There should be no source while the mode is off.");
			manager.Disable();
			Assert.That(manager.BlinkComparisonSource, Is.Null);
		});
	}


	// Create a session which is disposed after the test.
	Session CreateSession()
	{
		var session = new Session(this.Application, null);
		this.sessions.Add(session);
		return session;
	}


	/// <summary>
	/// Dispose the sessions created by the completed test.
	/// </summary>
	[TearDown]
	public void DisposeSessions()
	{
		this.TestOnApplicationThread(() =>
		{
			foreach (var session in this.sessions)
				session.Dispose();
			this.sessions.Clear();
		});
	}


	/// <summary>
	/// Test for turning the mode off while it is off, without main windows.
	/// </summary>
	[Test]
	public void DisablingTest()
	{
		this.TestOnApplicationThread(() =>
		{
			var manager = SyncViewManager.Default;
			var changedPropertyNames = new List<string?>();
			PropertyChangedEventHandler handler = (_, e) => changedPropertyNames.Add(e.PropertyName);
			manager.PropertyChanged += handler;
			try
			{
				manager.Disable();
				Assert.That(manager.IsEnabled, Is.False, "The mode should be off without main windows.");
				Assert.That(manager.SyncedWindows, Is.Empty, "There should be no synced main windows while the mode is off.");
				Assert.That(manager.IsSynced(null), Is.False);
				Assert.That(changedPropertyNames, Is.Empty, "Nothing should change by turning off the mode which is off.");
			}
			finally
			{
				manager.PropertyChanged -= handler;
			}
		});
	}


	/// <summary>
	/// Initialize the sub-systems required to construct a session, and Sync View.
	/// </summary>
	[SetUp]
	public void InitializeSubSystems() =>
		this.TestOnApplicationThread(async () =>
		{
			await this.InitializeSubSystemsAsync();
			SyncViewManager.Initialize(this.Application);
		});


	/// <summary>
	/// Test for the leader without main windows.
	/// </summary>
	[Test]
	public void LeaderTest()
	{
		this.TestOnApplicationThread(() =>
		{
			var manager = SyncViewManager.Default;
			Assert.That(manager.LeaderWindow, Is.Null, "There should be no leading window without main windows.");
			Assert.That(manager.LeaderSession, Is.Null, "There should be no leader without main windows.");
			Assert.That(manager.IsLeader(this.CreateSession()), Is.False);
		});
	}


	/// <summary>
	/// Test for publishing pixel while the mode is off.
	/// </summary>
	[Test]
	public void PublishingPixelTest()
	{
		this.TestOnApplicationThread(() =>
		{
			var manager = SyncViewManager.Default;
			var session = this.CreateSession();
			Assert.That(manager.PublishPixel(session, new Vector(0.3, 0.7)), Is.False, "Nothing should be published while the mode is off.");
			Assert.That(manager.LatestPixel, Is.Null);
			Assert.That(manager.PublishPixel(session, null), Is.False, "There should be nothing to clear while the mode is off.");
		});
	}


	/// <summary>
	/// Test for publishing state while the mode is off.
	/// </summary>
	[Test]
	public void PublishingTest()
	{
		this.TestOnApplicationThread(() =>
		{
			var manager = SyncViewManager.Default;
			var publishCount = 0;
			EventHandler handler = (_, _) => ++publishCount;
			manager.SyncedStateChanged += handler;
			try
			{
				var state = new SyncViewManager.SyncedState(new Size(400, 300), 0.5, new Vector(0.3, 0.7));
				Assert.That(manager.Publish(this.CreateSession(), state), Is.False, "Nothing should be published while the mode is off.");
				Assert.That(manager.LatestState, Is.Null);
				Assert.That(publishCount, Is.Zero);
			}
			finally
			{
				manager.SyncedStateChanged -= handler;
			}
		});
	}


	/// <summary>
	/// Test for the zoom mode while the mode is off, which cannot be changed directly and follows the default one.
	/// </summary>
	[Test]
	public void ZoomModeTest()
	{
		this.TestOnApplicationThread(() =>
		{
			Assert.That(SettingKeys.DefaultSyncViewZoomMode.DefaultValue, Is.EqualTo(SyncViewZoomMode.VisualSize));
			var manager = SyncViewManager.Default;
			var settings = this.Application.Settings;
			var defaultZoomMode = settings.GetValueOrDefault(SettingKeys.DefaultSyncViewZoomMode);
			Assert.That(manager.ZoomMode, Is.EqualTo(defaultZoomMode), "The zoom mode should be the default one while the mode is off.");
			try
			{
				foreach (var newDefaultZoomMode in new[] { SyncViewZoomMode.PixelSize, SyncViewZoomMode.VisualSize })
				{
					// follow the default zoom mode
					settings.SetValue(SettingKeys.DefaultSyncViewZoomMode, newDefaultZoomMode);
					Assert.That(manager.ZoomMode, Is.EqualTo(newDefaultZoomMode), "The zoom mode should follow the default one while the mode is off.");

					// unable to change directly
					foreach (var zoomMode in Enum.GetValues<SyncViewZoomMode>())
					{
						Assert.That(manager.ChangeZoomMode(zoomMode), Is.False, "The zoom mode should not be changed while the mode is off.");
						Assert.That(manager.ZoomMode, Is.EqualTo(newDefaultZoomMode));
					}
				}
			}
			finally
			{
				settings.SetValue(SettingKeys.DefaultSyncViewZoomMode, defaultZoomMode);
			}
		});
	}
}
