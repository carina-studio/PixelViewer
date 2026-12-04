using Carina.PixelViewer.ViewModels;
using NUnit.Framework;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Carina.PixelViewer.Test.ViewModels;

/// <summary>
/// Tests of <see cref="Workspace"/>.
/// </summary>
[TestFixture]
class WorkspaceTests : BaseTests
{
	// Fields.
	readonly List<string> sourceFilePaths = [];
	readonly List<Workspace> workspaces = [];


	// Create a workspace which is disposed after the test.
	Workspace CreateWorkspace()
	{
		var workspace = new Workspace(null);
		this.workspaces.Add(workspace);
		return workspace;
	}


	/// <summary>
	/// Close the sources and dispose the workspaces created by the completed test.
	/// </summary>
	[TearDown]
	public void DisposeWorkspaces()
	{
		this.TestOnApplicationThread(async () =>
		{
			// close sources
			foreach (var workspace in this.workspaces)
			{
				foreach (var session in workspace.Sessions)
				{
					if (!session.IsSourceOpened)
						continue;
					session.ClearSourceCommand.Execute(null);
					await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), false, 5000);
				}
			}

			// dispose workspaces
			foreach (var workspace in this.workspaces)
				workspace.Dispose();
			this.workspaces.Clear();

			// delete source files
			foreach (var filePath in this.sourceFilePaths)
				await DeleteFileAsync(filePath);
			this.sourceFilePaths.Clear();
		});
	}


	/// <summary>
	/// Initialize the sub-systems required to construct a session.
	/// </summary>
	[SetUp]
	public void InitializeSubSystems() =>
		this.TestOnApplicationThread(this.InitializeSubSystemsAsync);


	/// <summary>
	/// Test for moving the last session of a workspace to another workspace.
	/// </summary>
	[Test]
	public void MovingLastSessionTest()
	{
		this.TestOnApplicationThread(() =>
		{
			// prepare workspaces
			var srcWorkspace = this.CreateWorkspace();
			var session = srcWorkspace.CreateAndAttachSession();
			srcWorkspace.ActivatedSession = session;
			var targetWorkspace = this.CreateWorkspace();
			targetWorkspace.CreateAndAttachSession();

			// move session
			targetWorkspace.AttachSession(targetWorkspace.Sessions.Count, session);
			targetWorkspace.ActivatedSession = session;

			// check workspaces
			Assert.That(srcWorkspace.Sessions, Is.Empty, "The source workspace should be left without sessions.");
			Assert.That(srcWorkspace.ActivatedSession, Is.Null, "The moved session should not stay activated in the source workspace.");
			Assert.That(targetWorkspace.Sessions, Has.Count.EqualTo(2));
			Assert.That(targetWorkspace.ActivatedSession, Is.SameAs(session));
		});
	}


	/// <summary>
	/// Test for moving a session to the end of another workspace.
	/// </summary>
	[Test]
	public void MovingSessionTest()
	{
		this.TestOnApplicationThread(async () =>
		{
			// prepare workspaces
			var srcWorkspace = this.CreateWorkspace();
			var session = srcWorkspace.CreateAndAttachSession();
			var remainingSession = srcWorkspace.CreateAndAttachSession();
			srcWorkspace.ActivatedSession = session;
			var targetWorkspace = this.CreateWorkspace();
			var targetSession = targetWorkspace.CreateAndAttachSession();
			targetWorkspace.ActivatedSession = targetSession;

			// prepare state of session
			await this.OpenSourceFileAsync(session);
			var sourceFileName = session.SourceFileName;
			session.BrightnessAdjustment = 0.5;

			// move session
			targetWorkspace.AttachSession(targetWorkspace.Sessions.Count, session);
			targetWorkspace.ActivatedSession = session;

			// check source workspace
			Assert.That(srcWorkspace.Sessions, Is.EqualTo(new[] { remainingSession }), "The moved session should leave the source workspace.");
			Assert.That(srcWorkspace.ActivatedSession, Is.Not.SameAs(session), "The moved session should not stay activated in the source workspace.");

			// check target workspace
			Assert.That(targetWorkspace.Sessions, Is.EqualTo(new[] { targetSession, session }), "The moved session should be placed at the end of the target workspace.");
			Assert.That(targetWorkspace.ActivatedSession, Is.SameAs(session));
			Assert.That(session.Owner, Is.SameAs(targetWorkspace));

			// check state of session
			Assert.That(session.IsSourceOpened, Is.True, "The source should stay opened after moving.");
			Assert.That(session.SourceFileName, Is.EqualTo(sourceFileName));
			Assert.That(session.BrightnessAdjustment, Is.EqualTo(0.5).Within(0.0001));
		});
	}


	// Generate a source file and open it by the given session.
	async Task OpenSourceFileAsync(Session session)
	{
		// generate source file
		string filePath;
		using (var stream = this.CreateCacheFile())
		{
			var data = new byte[1 << 12];
			this.Random.NextBytes(data);
			stream.Write(data);
			filePath = stream.Name;
		}
		this.sourceFilePaths.Add(filePath);

		// open source file
		session.OpenSourceFileCommand.Execute(new Session.SourceFileParam { FileName = filePath });
		Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), true, 5000), Is.True, "Cannot open source file.");
	}
}
