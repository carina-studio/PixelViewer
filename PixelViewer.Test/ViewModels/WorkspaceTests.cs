using Carina.PixelViewer.ViewModels;
using CarinaStudio;
using NUnit.Framework;
using System.Collections.Generic;
using System.Linq;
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
				foreach (var session in workspace.Sessions.OfType<Session>())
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
	/// Test for duplicating a session which shows a frame sequence.
	/// </summary>
	[Test]
	public void DuplicatingFrameSequenceTest()
	{
		this.TestOnApplicationThread(async () =>
		{
			// open frame sequence
			var workspace = this.CreateWorkspace();
			var session = workspace.CreateAndAttachSession();
			workspace.ActivatedSession = session;
			var frameFilePaths = new[] { this.GenerateSourceFile(), this.GenerateSourceFile(), this.GenerateSourceFile() };
			session.OpenSourceFilesCommand.Execute(new Session.SourceFilesParam { FileNames = frameFilePaths });
			Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), true, 5000), Is.True, "Cannot open files as frame sequence.");
			Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.FrameCount), 3L, 5000), Is.True, "Number of frames should be number of files.");
			session.FrameNumber = 2;

			// duplicate
			var duplicate = await workspace.DuplicateSessionAsync(session, 1, null);
			Assert.That(duplicate, Is.Not.Null);

			// check duplicate
			Assert.That(await this.WaitForPropertyAsync(duplicate.AsNonNull(), nameof(Session.FrameCount), 3L, 5000), Is.True, "The duplicate should keep all files of the frame sequence.");
			Assert.That(await this.WaitForPropertyAsync(duplicate.AsNonNull(), nameof(Session.FrameNumber), 2L, 5000), Is.True, "The duplicate should show the same frame.");
			Assert.That(duplicate.AsNonNull().IsSourceOpened, Is.True, "The duplicate should open the frame sequence.");
			Assert.That(duplicate.SourceFileName, Is.Null, "The duplicate should open the files as frame sequence rather than a single file.");
		});
	}


	/// <summary>
	/// Test for duplicating a session right after it.
	/// </summary>
	[Test]
	public void DuplicatingSessionTest()
	{
		this.TestOnApplicationThread(async () =>
		{
			// prepare session
			var workspace = this.CreateWorkspace();
			var session = workspace.CreateAndAttachSession();
			var nextSession = workspace.CreateAndAttachSession();
			workspace.ActivatedSession = session;
			await this.OpenSourceFileAsync(session);
			session.BrightnessAdjustment = 0.5;
			session.CustomTitle = "Title";

			// duplicate
			var duplicate = await workspace.DuplicateSessionAsync(session, 1, "Title (2)");
			Assert.That(duplicate, Is.Not.Null.And.Not.SameAs(session));

			// check workspace
			Assert.That(workspace.Sessions, Is.EqualTo(new[] { session, duplicate, nextSession }), "The duplicate should be placed right after the session.");
			Assert.That(workspace.ActivatedSession, Is.SameAs(duplicate));
			Assert.That(duplicate.AsNonNull().Owner, Is.SameAs(workspace));

			// check titles
			Assert.That(duplicate.CustomTitle, Is.EqualTo("Title (2)"));
			Assert.That(session.CustomTitle, Is.EqualTo("Title"), "Title of the session should be kept.");

			// check state of duplicate
			Assert.That(await this.WaitForPropertyAsync(duplicate, nameof(Session.BrightnessAdjustment), 0.5, 5000), Is.True, "The duplicate should keep the filters.");
			Assert.That(duplicate.IsSourceOpened, Is.True, "The duplicate should open the source.");
			Assert.That(duplicate.SourceFileName, Is.EqualTo(session.SourceFileName));
			Assert.That(duplicate.ImageRenderer, Is.SameAs(session.ImageRenderer));
			Assert.That(duplicate.ImageWidth, Is.EqualTo(session.ImageWidth));
			Assert.That(duplicate.ImageHeight, Is.EqualTo(session.ImageHeight));
		});
	}


	// Generate a source file which is deleted after the test.
	string GenerateSourceFile()
	{
		using var stream = this.CreateCacheFile();
		var data = new byte[1 << 12];
		this.Random.NextBytes(data);
		stream.Write(data);
		this.sourceFilePaths.Add(stream.Name);
		return stream.Name;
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
		var filePath = this.GenerateSourceFile();

		// open source file
		session.OpenSourceFileCommand.Execute(new Session.SourceFileParam { FileName = filePath });
		Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), true, 5000), Is.True, "Cannot open source file.");
	}


	/// <summary>
	/// Test for selecting custom title of the duplicate of a session which is itself a duplicate.
	/// </summary>
	[Test]
	public void SelectingDuplicateCustomTitleOfDuplicateTest()
	{
		Assert.That(Workspace.SelectDuplicateCustomTitle("Title (2)", [ "Title", "Title (2)" ]), Is.EqualTo("Title (3)"), "A duplicate should continue the counter of its base title instead of appending another one.");
		Assert.That(Workspace.SelectDuplicateCustomTitle("Title (2)", [ "Title (2)" ]), Is.EqualTo("Title (3)"));
	}


	/// <summary>
	/// Test for selecting custom title of a duplicate with the counter after the largest existing one.
	/// </summary>
	[Test]
	public void SelectingDuplicateCustomTitleWithLargestCounterTest()
	{
		Assert.That(Workspace.SelectDuplicateCustomTitle("Title", [ "Title", "Title (2)", "Title (5)" ]), Is.EqualTo("Title (6)"), "Gaps between counters should not be refilled.");
		Assert.That(Workspace.SelectDuplicateCustomTitle("Title (5)", [ "Title (2)" ]), Is.EqualTo("Title (6)"), "Counter of the title to duplicate should be taken into account.");
	}


	/// <summary>
	/// Test for selecting custom title of the duplicate of a session whose title does not end with a counter.
	/// </summary>
	[Test]
	public void SelectingDuplicateCustomTitleWithoutCounterTest()
	{
		Assert.That(Workspace.SelectDuplicateCustomTitle("(2)", [ "(2)" ]), Is.EqualTo("(2) (2)"), "A counter without base title should be taken as part of the title.");
		Assert.That(Workspace.SelectDuplicateCustomTitle("Title (0)", [ "Title (0)" ]), Is.EqualTo("Title (0) (2)"), "Zero should not be taken as a counter.");
		Assert.That(Workspace.SelectDuplicateCustomTitle("Title(2)", [ "Title(2)" ]), Is.EqualTo("Title(2) (2)"), "A counter should be separated from its base title.");
	}


	/// <summary>
	/// Test for selecting custom title of the first duplicate of a session.
	/// </summary>
	[Test]
	public void SelectingFirstDuplicateCustomTitleTest()
	{
		Assert.That(Workspace.SelectDuplicateCustomTitle("Title", [ "Title" ]), Is.EqualTo("Title (2)"), "The original should be counted as 1.");
		Assert.That(Workspace.SelectDuplicateCustomTitle("Title", []), Is.EqualTo("Title (2)"));
		Assert.That(Workspace.SelectDuplicateCustomTitle("Title", [ "Title", null, "Other (7)" ]), Is.EqualTo("Title (2)"), "Counters of other base titles should be ignored.");
	}
}
