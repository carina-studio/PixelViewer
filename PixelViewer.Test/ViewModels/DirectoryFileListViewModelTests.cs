using Avalonia;
using Carina.PixelViewer.Media.Thumbnails;
using Carina.PixelViewer.Test.Media.Thumbnails;
using Carina.PixelViewer.ViewModels;
using CarinaStudio.AppSuite;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Carina.PixelViewer.Test.ViewModels;

/// <summary>
/// Tests of <see cref="DirectoryFileListViewModel"/>.
/// </summary>
[TestFixture]
class DirectoryFileListViewModelTests : BaseTests
{
	// Provider of thumbnails which waits until it is cancelled.
	class BlockingThumbnailProvider : IThumbnailProvider
	{
		public async Task<ThumbnailResult?> GetThumbnailAsync(string filePath, int maxPixelSize, bool isImageSizeNeeded, CancellationToken cancellationToken)
		{
			this.LatestCancellationToken = cancellationToken;
			this.IsStarted = true;
			await Task.Delay(System.Threading.Timeout.Infinite, cancellationToken);
			return null;
		}

		public bool IsFileParsed => false;

		public bool IsImageSizeProvided => true;

		public bool IsStarted { get; private set; }

		public CancellationToken LatestCancellationToken { get; private set; }

		public string Name => "Blocking";
	}


	// Constants.
	const int Timeout = 10000;


	// Fields.
	readonly List<string> directoryPaths = [];
	FileSortKey restoredFileSortKey;
	FileSortOrder restoredFileSortOrder;
	Session? session;


	// Create a new empty directory for testing.
	string CreateDirectory()
	{
		var directoryPath = Path.Combine(Path.GetTempPath(), $"PixelViewer-{nameof(DirectoryFileListViewModelTests)}-{Guid.NewGuid():N}");
		Directory.CreateDirectory(directoryPath);
		this.directoryPaths.Add(directoryPath);
		return directoryPath;
	}


	// Create a file of given size, and set its time of last modification if given.
	static string CreateFile(string directoryPath, string fileName, int size, DateTime? lastModifiedTime = null)
	{
		var filePath = Path.Combine(directoryPath, fileName);
		File.WriteAllBytes(filePath, new byte[size]);
		if (lastModifiedTime.HasValue)
			File.SetLastWriteTime(filePath, lastModifiedTime.Value);
		return filePath;
	}


	/// <summary>
	/// Create the <see cref="Session"/> for the test to run.
	/// </summary>
	[SetUp]
	public void CreateSession()
	{
		this.TestOnApplicationThread(async () =>
		{
			// start without the directory and the panel used latest by other tests
			await this.InitializeSubSystemsAsync();
			ResetLatestState(this.Application);

			// create session
			this.session = new Session(this.Application, null);
			this.restoredFileSortKey = this.session.DirectoryFileList.FileSortKey;
			this.restoredFileSortOrder = this.session.DirectoryFileList.FileSortOrder;
			this.session.DirectoryFileList.FileSortKey = FileSortKey.Name;
			this.session.DirectoryFileList.FileSortOrder = FileSortOrder.Ascending;
		});
	}


	/// <summary>
	/// Dispose the <see cref="Session"/> and delete the directories created by the test.
	/// </summary>
	[TearDown]
	public void DisposeSession()
	{
		this.TestOnApplicationThread(async () =>
		{
			// dispose session and restore sorting
			if (this.session is not null)
			{
				this.session.DirectoryFileList.FileSortKey = this.restoredFileSortKey;
				this.session.DirectoryFileList.FileSortOrder = this.restoredFileSortOrder;
				this.session.Dispose();
				this.session = null;
			}
			ResetLatestState(this.Application);

			// delete directories
			foreach (var directoryPath in this.directoryPaths)
				await DeleteDirectoryAsync(directoryPath);
			this.directoryPaths.Clear();
		});
	}


	// Get names of listed files.
	static string[] GetFileNames(DirectoryFileListViewModel list) =>
		list.Files.Select(it => it.Name).ToArray();


	/// <summary>
	/// Test for showing the directory opened latest in a new session.
	/// </summary>
	[Test]
	public void LatestDirectoryTest()
	{
		this.TestOnApplicationThread(async () =>
		{
			// open file
			var session = this.session ?? throw new AssertionException("No session for testing.");
			var directoryPath1 = this.CreateDirectory();
			var directoryPath2 = this.CreateDirectory();
			var filePathA = CreateFile(directoryPath1, "a.raw", 1);
			CreateFile(directoryPath1, "b.raw", 1);
			var filePathC = CreateFile(directoryPath2, "c.raw", 1);
			session.DirectoryFileList.SetSourceFiles([ filePathA ]);

			// files in different directories do not change the directory opened latest
			session.DirectoryFileList.SetSourceFiles([ filePathA, filePathC ]);

			// new session lists files in the directory opened latest
			using (var newSession = new Session(this.Application, null))
			{
				var list = newSession.DirectoryFileList;
				Assert.That(list.DirectoryPath, Is.EqualTo(directoryPath1), "Directory opened latest should be shown in new session.");
				Assert.That(await WaitForConditionAsync(() => list.Files.Count == 2, Timeout), Is.True, "Files should be listed.");
				Assert.That(list.Files.Select(it => it.IsOpened).ToArray(), Is.EqualTo(new[] { false, false }), "No file should be opened.");
			}

			// new session shows nothing for the directory which no longer exists
			await DeleteDirectoryAsync(directoryPath1);
			this.directoryPaths.Remove(directoryPath1);
			using (var newSession = new Session(this.Application, null))
			{
				var list = newSession.DirectoryFileList;
				Assert.That(await WaitForConditionAsync(() => list.DirectoryPath is null, Timeout), Is.True, "Directory which no longer exists should be cleared.");
				Assert.That(list.Files, Is.Empty, "No file should be listed.");
			}
		});
	}


	/// <summary>
	/// Test for listing files of the directory and skipping hidden ones.
	/// </summary>
	[Test]
	public void ListingTest()
	{
		this.TestOnApplicationThread(async () =>
		{
			// create files
			var session = this.session ?? throw new AssertionException("No session for testing.");
			var list = session.DirectoryFileList;
			var directoryPath = this.CreateDirectory();
			var filePathA = CreateFile(directoryPath, "a.raw", 1);
			CreateFile(directoryPath, "b.raw", 1);
			var hiddenFilePath = CreateFile(directoryPath, ".hidden", 1);
			CreateFile(directoryPath, "Thumbs.db", 1);
			CreateFile(directoryPath, "desktop.ini", 1);
			var subDirectoryPath = Path.Combine(directoryPath, "sub");
			Directory.CreateDirectory(subDirectoryPath);
			CreateFile(subDirectoryPath, "c.raw", 1);

			// list files in directory of source file
			list.SetSourceFiles([ filePathA ]);
			Assert.That(list.DirectoryPath, Is.EqualTo(directoryPath), "Directory of source file should be reported.");
			Assert.That(list.DirectoryName, Is.EqualTo(Path.GetFileName(directoryPath)), "Name of directory should be reported.");
			Assert.That(await WaitForConditionAsync(() => list.Files.Count == 2, Timeout), Is.True, "Files should be listed.");
			Assert.That(GetFileNames(list), Is.EqualTo(new[] { "a.raw", "b.raw" }), "Hidden files, OS files and sub directories should be skipped.");
			Assert.That(list.Files.Select(it => it.IsOpened).ToArray(), Is.EqualTo(new[] { true, false }), "Only source file should be opened.");
			Assert.That(list.Files[0].Size, Is.EqualTo(1), "Size of file should be reported.");

			// list hidden file which is opened
			list.SetSourceFiles([ hiddenFilePath ]);
			Assert.That(await WaitForConditionAsync(() => list.Files.Count == 3, Timeout), Is.True, "Opened hidden file should be listed.");
			Assert.That(GetFileNames(list), Is.EqualTo(new[] { ".hidden", "a.raw", "b.raw" }), "Opened hidden file should be listed.");
			Assert.That(list.Files.Select(it => it.IsOpened).ToArray(), Is.EqualTo(new[] { true, false, false }), "Only hidden file should be opened.");

			// unlist hidden file which is no longer opened
			list.SetSourceFiles([ filePathA ]);
			Assert.That(await WaitForConditionAsync(() => list.Files.Count == 2, Timeout), Is.True, "Hidden file should be unlisted.");
			Assert.That(GetFileNames(list), Is.EqualTo(new[] { "a.raw", "b.raw" }), "Hidden file should be unlisted.");

			// keep files after closing the source
			list.SetSourceFiles([]);
			Assert.That(list.DirectoryPath, Is.EqualTo(directoryPath), "Directory should be kept after closing the source.");
			Assert.That(GetFileNames(list), Is.EqualTo(new[] { "a.raw", "b.raw" }), "Files should be kept after closing the source.");
			Assert.That(list.Files.Select(it => it.IsOpened).ToArray(), Is.EqualTo(new[] { false, false }), "No file should be opened after closing the source.");
		});
	}


	/// <summary>
	/// Test for reflecting changes of files in the directory.
	/// </summary>
	[Test]
	public void MonitoringTest()
	{
		this.TestOnApplicationThread(async () =>
		{
			// list files
			var session = this.session ?? throw new AssertionException("No session for testing.");
			var list = session.DirectoryFileList;
			var directoryPath = this.CreateDirectory();
			var filePathA = CreateFile(directoryPath, "a.raw", 1);
			list.SetSourceFiles([ filePathA ]);
			Assert.That(await WaitForConditionAsync(() => list.Files.Count == 1, Timeout), Is.True, "Files should be listed.");

			// create file
			var filePathB = CreateFile(directoryPath, "b.raw", 1);
			Assert.That(await WaitForConditionAsync(() => GetFileNames(list).SequenceEqual([ "a.raw", "b.raw" ]), Timeout), Is.True, "Created file should be listed.");

			// rename file
			var filePathC = Path.Combine(directoryPath, "c.raw");
			File.Move(filePathB, filePathC);
			Assert.That(await WaitForConditionAsync(() => GetFileNames(list).SequenceEqual([ "a.raw", "c.raw" ]), Timeout), Is.True, "Renamed file should be listed.");

			// rewrite file
			var fileC = list.Files[1];
			File.WriteAllBytes(filePathC, new byte[50]);
			Assert.That(await WaitForConditionAsync(() => fileC.Size == 50, Timeout), Is.True, "Size of rewritten file should be updated.");
			Assert.That(list.Files[1], Is.SameAs(fileC), "Rewritten file should be updated in place.");

			// rewrite opened file so that it is moved
			list.FileSortKey = FileSortKey.Size;
			Assert.That(GetFileNames(list), Is.EqualTo(new[] { "a.raw", "c.raw" }), "Files should be sorted by size.");
			File.WriteAllBytes(filePathA, new byte[100]);
			Assert.That(await WaitForConditionAsync(() => GetFileNames(list).SequenceEqual([ "c.raw", "a.raw" ]), Timeout), Is.True, "Rewritten file should be moved to its sorted position.");
			Assert.That(list.Files[1].IsOpened, Is.True, "Rewritten file should be kept opened.");
			list.FileSortKey = FileSortKey.Name;

			// delete file
			File.Delete(filePathC);
			Assert.That(await WaitForConditionAsync(() => GetFileNames(list).SequenceEqual([ "a.raw" ]), Timeout), Is.True, "Deleted file should be unlisted.");

			// create files in a burst
			var expectedFileNames = new List<string> { "a.raw" };
			for (var i = 0; i < 100; ++i)
			{
				CreateFile(directoryPath, $"f_{i}", 1);
				expectedFileNames.Add($"f_{i}");
			}
			CreateFile(directoryPath, ".tmp", 1);
			Assert.That(await WaitForConditionAsync(() => list.Files.Count >= expectedFileNames.Count, Timeout), Is.True, "All created files should be listed.");
			await Task.Delay(1000, CancellationToken.None);
			Assert.That(GetFileNames(list), Is.EqualTo(expectedFileNames), "Created files should be listed in natural order without hidden file.");
		});
	}


	/// <summary>
	/// Test for showing the panel in a new session as it was shown latest.
	/// </summary>
	[Test]
	public void PanelVisibilityTest()
	{
		this.TestOnApplicationThread(() =>
		{
			// show panel
			var session = this.session ?? throw new AssertionException("No session for testing.");
			Assert.That(session.DirectoryFileList.IsPanelVisible, Is.False, "Panel should be hidden by default.");
			session.DirectoryFileList.IsPanelVisible = true;
			using (var newSession = new Session(this.Application, null))
				Assert.That(newSession.DirectoryFileList.IsPanelVisible, Is.True, "Panel should be shown in new session.");

			// hide panel
			session.DirectoryFileList.IsPanelVisible = false;
			using (var newSession = new Session(this.Application, null))
				Assert.That(newSession.DirectoryFileList.IsPanelVisible, Is.False, "Panel should be hidden in new session.");
		});
	}


	// Reset the directory opened latest and the visibility of the panel used latest.
	static void ResetLatestState(IAppSuiteApplication app)
	{
		app.PersistentState.ResetValue(DirectoryFileListViewModel.LatestDirectoryPathKey);
		app.PersistentState.ResetValue(DirectoryFileListViewModel.IsInitPanelVisibleKey);
	}


	/// <summary>
	/// Test for listing files of a sequence of files.
	/// </summary>
	[Test]
	public void SequenceTest()
	{
		this.TestOnApplicationThread(async () =>
		{
			// create files
			var session = this.session ?? throw new AssertionException("No session for testing.");
			var list = session.DirectoryFileList;
			var directoryPath1 = this.CreateDirectory();
			var directoryPath2 = this.CreateDirectory();
			var filePathA = CreateFile(directoryPath1, "a.raw", 1);
			var filePathB = CreateFile(directoryPath1, "b.raw", 1);
			CreateFile(directoryPath1, "c.raw", 1);
			var filePathD = CreateFile(directoryPath2, "d.raw", 1);

			// sequence in different directories
			list.SetSourceFiles([ filePathA, filePathD ]);
			Assert.That(list.DirectoryPath, Is.Null, "No directory should be reported for files in different directories.");
			Assert.That(list.DirectoryName, Is.Null, "No directory should be reported for files in different directories.");
			await Task.Delay(500, CancellationToken.None);
			Assert.That(list.Files, Is.Empty, "No file should be listed for files in different directories.");

			// sequence in the same directory
			list.SetSourceFiles([ filePathB, filePathA ]);
			Assert.That(list.DirectoryPath, Is.EqualTo(directoryPath1), "Directory of files should be reported.");
			Assert.That(await WaitForConditionAsync(() => list.Files.Count == 3, Timeout), Is.True, "Files should be listed.");
			Assert.That(list.Files.Select(it => it.IsOpened).ToArray(), Is.EqualTo(new[] { true, true, false }), "All files of the sequence should be opened.");

			// switch to a single file in the same directory
			list.SetSourceFiles([ filePathB ]);
			Assert.That(list.Files.Select(it => it.IsOpened).ToArray(), Is.EqualTo(new[] { false, true, false }), "Only the file should be opened.");
		});
	}


	/// <summary>
	/// Test for loading thumbnail and size of image when they are read.
	/// </summary>
	[Test]
	public void ThumbnailTest()
	{
		this.TestOnApplicationThread(async () =>
		{
			// use thumbnails from the file and from decoding
			var session = this.session ?? throw new AssertionException("No session for testing.");
			var list = session.DirectoryFileList;
			var logger = this.Application.LoggerFactory.CreateLogger(nameof(DirectoryFileListViewModelTests));
			var cache = new ThumbnailCache(this.CreateDirectory(), ThumbnailCache.DefaultMaxDiskSize, ThumbnailCache.DefaultMaxMemoryCount, logger);
			list.ThumbnailManager = new ThumbnailManager([ new EmbeddedThumbnailProvider(this.Application), new DecodingThumbnailProvider() ], cache, logger);

			// list rotated JPEG
			var directoryPath = this.CreateDirectory();
			var filePath = Path.Combine(directoryPath, "rotated.jpg");
			ThumbnailTestImages.WriteJpeg(filePath, 800, 400, 6);
			list.SetSourceFiles([ filePath ]);
			Assert.That(await WaitForConditionAsync(() => list.Files.Count == 1, Timeout), Is.True, "File should be listed.");
			var file = list.Files[0];

			// read thumbnail and size of image
			var changedPropertyNames = new HashSet<string?>();
			void OnFilePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => changedPropertyNames.Add(e.PropertyName);
			file.PropertyChanged += OnFilePropertyChanged;
			try
			{
				Assert.That(file.Thumbnail, Is.Null, "Thumbnail should not be ready before loading.");
				Assert.That(await WaitForConditionAsync(() => changedPropertyNames.Contains(nameof(IFileInfo.Thumbnail)), Timeout), Is.True, "Change of thumbnail should be notified.");
				Assert.That(file.Thumbnail?.PixelSize, Is.EqualTo(new PixelSize(32, 64)), "Thumbnail should be rotated as the image is shown.");
				Assert.That(changedPropertyNames.Contains(nameof(IFileInfo.Dimension)), Is.True, "Change of size of image should be notified.");
				Assert.That(file.Dimension, Is.EqualTo(new PixelSize(400, 800)), "Size of image should be rotated as the image is shown.");
			}
			finally
			{
				file.PropertyChanged -= OnFilePropertyChanged;
			}
		});
	}


	/// <summary>
	/// Test for cancelling loading thumbnail after the last handler of property change has been removed.
	/// </summary>
	[Test]
	public void ThumbnailCancellationTest()
	{
		this.TestOnApplicationThread(async () =>
		{
			// use provider which waits until it is cancelled
			var session = this.session ?? throw new AssertionException("No session for testing.");
			var list = session.DirectoryFileList;
			var logger = this.Application.LoggerFactory.CreateLogger(nameof(DirectoryFileListViewModelTests));
			var provider = new BlockingThumbnailProvider();
			var cache = new ThumbnailCache(this.CreateDirectory(), ThumbnailCache.DefaultMaxDiskSize, ThumbnailCache.DefaultMaxMemoryCount, logger);
			list.ThumbnailManager = new ThumbnailManager([ provider ], cache, logger);

			// list file
			var directoryPath = this.CreateDirectory();
			var filePath = CreateFile(directoryPath, "a.raw", 1);
			list.SetSourceFiles([ filePath ]);
			Assert.That(await WaitForConditionAsync(() => list.Files.Count == 1, Timeout), Is.True, "File should be listed.");
			var file = list.Files[0];

			// no loading without handler
			Assert.That(file.Thumbnail, Is.Null, "No thumbnail should be ready.");
			await Task.Delay(200, CancellationToken.None);
			Assert.That(provider.IsStarted, Is.False, "Loading should not start without handler.");

			// start loading with handler
			void OnFilePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
			{ }
			file.PropertyChanged += OnFilePropertyChanged;
			Assert.That(file.Thumbnail, Is.Null, "No thumbnail should be ready.");
			Assert.That(await WaitForConditionAsync(() => provider.IsStarted, Timeout), Is.True, "Loading should start.");

			// cancel loading by removing handler
			file.PropertyChanged -= OnFilePropertyChanged;
			Assert.That(await WaitForConditionAsync(() => provider.LatestCancellationToken.IsCancellationRequested, Timeout), Is.True, "Loading should be cancelled.");
		});
	}


	/// <summary>
	/// Test for sorting files.
	/// </summary>
	[Test]
	public void SortingTest()
	{
		this.TestOnApplicationThread(async () =>
		{
			// create files
			var session = this.session ?? throw new AssertionException("No session for testing.");
			var list = session.DirectoryFileList;
			var directoryPath = this.CreateDirectory();
			var time = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Local);
			var filePath = CreateFile(directoryPath, "a", 30, time.AddHours(2));
			CreateFile(directoryPath, "Frame_1", 10, time.AddHours(1));
			CreateFile(directoryPath, "frame_2", 20, time);
			CreateFile(directoryPath, "frame_10", 10, time);
			list.SetSourceFiles([ filePath ]);
			Assert.That(await WaitForConditionAsync(() => list.Files.Count == 4, Timeout), Is.True, "Files should be listed.");

			// sort by name
			Assert.That(GetFileNames(list), Is.EqualTo(new[] { "a", "Frame_1", "frame_2", "frame_10" }), "Files should be sorted by name in natural order.");
			list.FileSortOrder = FileSortOrder.Descending;
			Assert.That(GetFileNames(list), Is.EqualTo(new[] { "frame_10", "frame_2", "Frame_1", "a" }), "Files should be sorted by name descending.");

			// sort by size
			list.FileSortKey = FileSortKey.Size;
			Assert.That(GetFileNames(list), Is.EqualTo(new[] { "a", "frame_2", "frame_10", "Frame_1" }), "Files should be sorted by size descending.");
			list.FileSortOrder = FileSortOrder.Ascending;
			Assert.That(GetFileNames(list), Is.EqualTo(new[] { "Frame_1", "frame_10", "frame_2", "a" }), "Files should be sorted by size with ties sorted by name.");

			// sort by time of last modification
			list.FileSortKey = FileSortKey.LastModifiedTime;
			Assert.That(GetFileNames(list), Is.EqualTo(new[] { "frame_2", "frame_10", "Frame_1", "a" }), "Files should be sorted by time with ties sorted by name.");
			list.FileSortOrder = FileSortOrder.Descending;
			Assert.That(GetFileNames(list), Is.EqualTo(new[] { "a", "Frame_1", "frame_10", "frame_2" }), "Files should be sorted by time descending.");

			// new session starts with the sorting used latest, and keeps its own sorting after that
			using var anotherSession = new Session(this.Application, null);
			Assert.That(anotherSession.DirectoryFileList.FileSortKey, Is.EqualTo(FileSortKey.LastModifiedTime), "Sort key used latest should be taken by new session.");
			Assert.That(anotherSession.DirectoryFileList.FileSortOrder, Is.EqualTo(FileSortOrder.Descending), "Sort order used latest should be taken by new session.");
			list.FileSortKey = FileSortKey.Size;
			Assert.That(anotherSession.DirectoryFileList.FileSortKey, Is.EqualTo(FileSortKey.LastModifiedTime), "Sort key of another session should not be changed.");

			// sorting is kept in the state of session, restoring it does not change the sorting used latest
			using var stream = new MemoryStream();
			using (var writer = new Utf8JsonWriter(stream))
			{
				writer.WriteStartObject();
				list.SaveState(writer);
				writer.WriteEndObject();
			}
			list.FileSortKey = FileSortKey.Name;
			list.FileSortOrder = FileSortOrder.Ascending;
			using var savedState = JsonDocument.Parse(stream.ToArray());
			anotherSession.DirectoryFileList.RestoreState(savedState.RootElement);
			Assert.That(anotherSession.DirectoryFileList.FileSortKey, Is.EqualTo(FileSortKey.Size), "Sort key should be restored from state.");
			Assert.That(anotherSession.DirectoryFileList.FileSortOrder, Is.EqualTo(FileSortOrder.Descending), "Sort order should be restored from state.");
			using var newSession = new Session(this.Application, null);
			Assert.That(newSession.DirectoryFileList.FileSortKey, Is.EqualTo(FileSortKey.Name), "Restoring state should not change the sort key used latest.");
			Assert.That(newSession.DirectoryFileList.FileSortOrder, Is.EqualTo(FileSortOrder.Ascending), "Restoring state should not change the sort order used latest.");

			// names are sorted as Finder and File Explorer sort them, punctuation before digits before letters
			var anotherDirectoryPath = this.CreateDirectory();
			var anotherFilePath = CreateFile(anotherDirectoryPath, "b", 10);
			foreach (var fileName in new[] { "a10", "A3", "a2", "1", "-d", "_c" })
				CreateFile(anotherDirectoryPath, fileName, 10);
			list.SetSourceFiles([ anotherFilePath ]);
			Assert.That(await WaitForConditionAsync(() => list.Files.Count == 7, Timeout), Is.True, "Files in another directory should be listed.");
			Assert.That(GetFileNames(list), Is.EqualTo(new[] { "_c", "-d", "1", "a2", "A3", "a10", "b" }), "Punctuation should be sorted before digits, and digits before letters.");
		});
	}


	/// <summary>
	/// Test for saving and restoring the directory kept after closing the source.
	/// </summary>
	[Test]
	public void StateTest()
	{
		this.TestOnApplicationThread(async () =>
		{
			// close source and save state
			var session = this.session ?? throw new AssertionException("No session for testing.");
			var directoryPath1 = this.CreateDirectory();
			var directoryPath2 = this.CreateDirectory();
			var filePathA = CreateFile(directoryPath1, "a.raw", 1);
			var filePathB = CreateFile(directoryPath2, "b.raw", 1);
			session.DirectoryFileList.SetSourceFiles([ filePathA ]);
			session.DirectoryFileList.SetSourceFiles([]);
			var savedState = SaveState(session.DirectoryFileList);

			// make another directory the latest one
			using (var otherSession = new Session(this.Application, null))
				otherSession.DirectoryFileList.SetSourceFiles([ filePathB ]);

			// restore the kept directory into a session without source
			using (var newSession = new Session(this.Application, null))
			{
				var list = newSession.DirectoryFileList;
				Assert.That(list.DirectoryPath, Is.EqualTo(directoryPath2), "Directory opened latest should be shown before restoring.");
				list.RestoreState(savedState);
				Assert.That(list.DirectoryPath, Is.EqualTo(directoryPath1), "Kept directory should be restored.");
				Assert.That(await WaitForConditionAsync(() => GetFileNames(list).SequenceEqual([ "a.raw" ]), Timeout), Is.True, "Files of restored directory should be listed.");
			}

			// directory of the opened source takes precedence
			using (var newSession = new Session(this.Application, null))
			{
				var list = newSession.DirectoryFileList;
				list.SetSourceFiles([ filePathB ]);
				list.RestoreState(savedState);
				Assert.That(list.DirectoryPath, Is.EqualTo(directoryPath2), "Directory of opened source should be kept.");
			}
		});
	}


	// Save state of the list into a JSON object.
	static JsonElement SaveState(DirectoryFileListViewModel list)
	{
		// write state
		using var stream = new MemoryStream();
		using (var writer = new Utf8JsonWriter(stream))
		{
			writer.WriteStartObject();
			list.SaveState(writer);
			writer.WriteEndObject();
		}

		// parse state
		using var document = JsonDocument.Parse(stream.ToArray());
		return document.RootElement.Clone();
	}
}
