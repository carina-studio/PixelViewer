//#define SIMULATE_LOAD_THUMB_ALWAYS

using Avalonia;
using Avalonia.Media.Imaging;
using Carina.PixelViewer.Media.Thumbnails;
using CarinaStudio;
using CarinaStudio.AppSuite;
using CarinaStudio.Collections;
using CarinaStudio.Configuration;
using CarinaStudio.IO;
using CarinaStudio.Threading;
using CarinaStudio.ViewModels;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Carina.PixelViewer.ViewModels;

/// <summary>
/// View-model of the list of files in the directory of the source of <see cref="ViewModels.Session"/>.
/// </summary>
class DirectoryFileListViewModel : ViewModel<IAppSuiteApplication>
{
	/// <summary>
	/// Property of <see cref="DirectoryName"/>.
	/// </summary>
	public static readonly ObservableProperty<string?> DirectoryNameProp = ObservableProperty.Register<DirectoryFileListViewModel, string?>(nameof(DirectoryName));
	/// <summary>
	/// Property of <see cref="DirectoryPath"/>.
	/// </summary>
	public static readonly ObservableProperty<string?> DirectoryPathProp = ObservableProperty.Register<DirectoryFileListViewModel, string?>(nameof(DirectoryPath));
	/// <summary>
	/// Property of <see cref="FileSortKey"/>.
	/// </summary>
	public static readonly ObservableProperty<FileSortKey> FileSortKeyProp = ObservableProperty.Register<DirectoryFileListViewModel, FileSortKey>(nameof(FileSortKey), FileSortKey.Name);
	/// <summary>
	/// Property of <see cref="FileSortOrder"/>.
	/// </summary>
	public static readonly ObservableProperty<FileSortOrder> FileSortOrderProp = ObservableProperty.Register<DirectoryFileListViewModel, FileSortOrder>(nameof(FileSortOrder), FileSortOrder.Ascending);
	/// <summary>
	/// Property of <see cref="IsPanelVisible"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsPanelVisibleProp = ObservableProperty.Register<DirectoryFileListViewModel, bool>(nameof(IsPanelVisible), false);


	// Implementation of IFileInfo.
	class FileInfoImpl(DirectoryFileListViewModel owner, string path, long size, DateTime lastModifiedTime) : IFileInfo
	{
		// Fields.
		PixelSize? dimension;
		bool isDimensionLoaded;
		CancellationTokenSource? loadingCancellationTokenSource;
		PropertyChangedEventHandler? propertyChangedHandlers;

		// Cancel loading thumbnail and size of image.
		public void CancelLoading()
		{
			if (this.loadingCancellationTokenSource is null)
				return;
			this.loadingCancellationTokenSource.Cancel();
			this.loadingCancellationTokenSource = null;
		}

		/// <inheritdoc/>
		public PixelSize? Dimension
		{
			get
			{
				if (!this.isDimensionLoaded)
					this.StartLoading();
				return this.dimension;
			}
		}

		/// <inheritdoc/>
		public bool IsOpened
		{
			get;
			set
			{
				if (field == value)
					return;
				field = value;
				this.OnPropertyChanged(nameof(IsOpened));
			}
		}

		// Key of thumbnail of the file in its current state.
		ThumbnailKey Key => new(this.Path, this.Size, this.LastModifiedTime.ToUniversalTime().Ticks, ThumbnailSize.Micro);

		/// <inheritdoc/>
		public DateTime LastModifiedTime
		{
			get;
			set
			{
				if (field == value)
					return;
				field = value;
				this.OnPropertyChanged(nameof(LastModifiedTime));
			}
		} = lastModifiedTime;

		// Load thumbnail and size of image, and notify the change.
		async Task LoadAsync(ThumbnailKey key, CancellationTokenSource cancellationTokenSource)
		{
			// load
			ThumbnailResult result;
			try
			{
				result = await owner.ThumbnailManager.GetThumbnailAsync(key, true, cancellationTokenSource.Token);
			}
			finally
			{
				if (this.loadingCancellationTokenSource == cancellationTokenSource)
					this.loadingCancellationTokenSource = null;
				cancellationTokenSource.Dispose();
			}

			// notify change, the thumbnail is kept by the cache and taken from there when it is read
			if (key != this.Key)
				return;
			this.isDimensionLoaded = true;
			if (this.dimension != result.ImageSize)
			{
				this.dimension = result.ImageSize;
				this.OnPropertyChanged(nameof(Dimension));
			}
			if (result.Thumbnail is not null)
				this.OnPropertyChanged(nameof(Thumbnail));
		}

		/// <inheritdoc/>
		public string Name { get; } = System.IO.Path.GetFileName(path);

		// Called when the file has been rewritten.
		public void OnFileChanged()
		{
			this.CancelLoading();
			this.isDimensionLoaded = false;
			if (this.dimension.HasValue)
			{
				this.dimension = null;
				this.OnPropertyChanged(nameof(Dimension));
			}
			this.OnPropertyChanged(nameof(Thumbnail));
		}

		// Raise PropertyChanged event.
		void OnPropertyChanged(string propertyName) =>
			this.propertyChangedHandlers?.Invoke(this, new PropertyChangedEventArgs(propertyName));

		/// <inheritdoc/>
		public string Path { get; } = path;

		/// <inheritdoc/>
		/// <remarks>Loading is cancelled when the last handler is removed, because nobody is waiting for the thumbnail any more.</remarks>
		public event PropertyChangedEventHandler? PropertyChanged
		{
			add => this.propertyChangedHandlers += value;
			remove
			{
				this.propertyChangedHandlers -= value;
				if (this.propertyChangedHandlers is null)
					this.CancelLoading();
			}
		}

		/// <inheritdoc/>
		public long Size
		{
			get;
			set
			{
				if (field == value)
					return;
				field = value;
				this.OnPropertyChanged(nameof(Size));
			}
		} = size;

		// Start loading thumbnail and size of image if someone is listening to the change.
		void StartLoading()
		{
			if (this.loadingCancellationTokenSource is not null || this.propertyChangedHandlers is null || owner.IsDisposed)
				return;
			this.loadingCancellationTokenSource = new();
			_ = this.LoadAsync(this.Key, this.loadingCancellationTokenSource);
		}

		/// <inheritdoc/>
		public Bitmap? Thumbnail
		{
			get
			{
				if (owner.ThumbnailManager.TryGetCachedThumbnail(this.Key, false, out var result))
				{
#if SIMULATE_LOAD_THUMB_ALWAYS
					owner.SynchronizationContext.Post(this.StartLoading);
#endif
					return result?.Thumbnail;
				}
				this.StartLoading();
				return null;
			}
		}

		/// <inheritdoc/>
		public override string ToString() => this.Path;
	}


	// State of a file read from the file system.
	readonly record struct FileState(string Path, long Size, DateTime LastModifiedTime);


	// Constants.
	const int ApplyFileChangesDelay = 300;
	const string DirectoryPathStateKey = $"{nameof(DirectoryFileListViewModel)}.{nameof(DirectoryPath)}";
	const string FileSortKeyStateKey = $"{nameof(DirectoryFileListViewModel)}.{nameof(FileSortKey)}";
	const string FileSortOrderStateKey = $"{nameof(DirectoryFileListViewModel)}.{nameof(FileSortOrder)}";
	const string IsPanelVisibleStateKey = $"{nameof(DirectoryFileListViewModel)}.{nameof(IsPanelVisible)}";


	// Static fields.
	internal static readonly SettingKey<bool> IsInitPanelVisibleKey = new($"{nameof(DirectoryFileListViewModel)}.IsInit{nameof(IsPanelVisible)}", false);
	internal static readonly SettingKey<string> LatestDirectoryPathKey = new($"{nameof(DirectoryFileListViewModel)}.Latest{nameof(DirectoryPath)}", "");
	static readonly SettingKey<FileSortKey> LatestFileSortKeyKey = new($"{nameof(DirectoryFileListViewModel)}.Latest{nameof(FileSortKey)}", FileSortKey.Name);
	static readonly SettingKey<FileSortOrder> LatestFileSortOrderKey = new($"{nameof(DirectoryFileListViewModel)}.Latest{nameof(FileSortOrder)}", FileSortOrder.Ascending);
	static readonly HashSet<string> IgnoredFileNames = [ with(StringComparer.OrdinalIgnoreCase), ".DS_Store", "desktop.ini", "Thumbs.db" ];


	// Fields.
	readonly ScheduledAction applyFileChangesAction;
	readonly Comparison<IFileInfo> fileComparison;
	readonly ObservableList<IFileInfo> files = [];
	readonly Dictionary<string, FileInfoImpl> filesByPath = new(PathEqualityComparer.Default);
	FileSystemWatcher? fileSystemWatcher;
	bool isApplyingFileChanges;
	bool isFullListingNeeded;
	bool isListingFiles;
	bool isRestoringState;
	CancellationTokenSource? listingCancellationTokenSource;
	HashSet<string> openedFilePaths = new(PathEqualityComparer.Default);
	readonly HashSet<string> pendingChangedFilePaths = new(PathEqualityComparer.Default);


	/// <summary>
	/// Initialize new <see cref="DirectoryFileListViewModel"/> instance.
	/// </summary>
	/// <param name="session">Session which owns the list.</param>
	public DirectoryFileListViewModel(Session session) : base(session.Application)
	{
		// setup properties
		this.Session = session;
		this.Files = this.files.AsReadOnly();
		this.fileComparison = this.CompareFiles;

		// setup actions
		this.applyFileChangesAction = new(this.ApplyFileChanges);

		// start with the sorting used latest, each session keeps its own sorting after that
		this.SetValue(FileSortKeyProp, this.PersistentState.GetValueOrDefault(LatestFileSortKeyKey));
		this.SetValue(FileSortOrderProp, this.PersistentState.GetValueOrDefault(LatestFileSortOrderKey));

		// start with the panel shown or hidden as it was latest
		this.SetValue(IsPanelVisibleProp, this.PersistentState.GetValueOrDefault(IsInitPanelVisibleKey));

		// start with the directory opened latest, it will be cleared when listing files if it no longer exists
		var latestDirectoryPath = this.PersistentState.GetValueOrDefault(LatestDirectoryPathKey);
		if (!string.IsNullOrEmpty(latestDirectoryPath))
			this.SetDirectoryPath(latestDirectoryPath);
	}


	// Apply pending changes of files.
	void ApplyFileChanges()
	{
		// check state
		if (this.IsDisposed || this.isListingFiles || this.isApplyingFileChanges)
			return;
		var cancellationTokenSource = this.listingCancellationTokenSource;
		if (cancellationTokenSource is null)
			return;

		// list all files again
		if (this.isFullListingNeeded)
		{
			this.isFullListingNeeded = false;
			this.pendingChangedFilePaths.Clear();
			_ = this.ListFilesAsync(cancellationTokenSource.Token);
			return;
		}

		// check changed files
		if (this.pendingChangedFilePaths.IsEmpty())
			return;
		var filePaths = new List<string>(this.pendingChangedFilePaths);
		this.pendingChangedFilePaths.Clear();
		_ = this.ApplyFileChangesAsync(filePaths, cancellationTokenSource.Token);
	}


	// Read state of given changed files and apply them to the list.
	async Task ApplyFileChangesAsync(IList<string> filePaths, CancellationToken cancellationToken)
	{
		// read state of files
		this.isApplyingFileChanges = true;
		var directoryPath = this.GetValue(DirectoryPathProp).AsNonNull();
		var openedFilePaths = new HashSet<string>(this.openedFilePaths, PathEqualityComparer.Default);
		var (isDirectoryAvailable, fileStates) = await Task.Run(() =>
		{
			var fileStates = new Dictionary<string, FileState?>(PathEqualityComparer.Default);
			foreach (var filePath in filePaths)
			{
				cancellationToken.ThrowIfCancellationRequested();
				fileStates[filePath] = ReadFileState(directoryPath, filePath, openedFilePaths);
			}
			return (System.IO.Directory.Exists(directoryPath), fileStates);
		}, cancellationToken);
		cancellationToken.ThrowIfCancellationRequested();
		this.isApplyingFileChanges = false;

		// handle unavailable directory
		if (!isDirectoryAvailable)
		{
			this.OnDirectoryUnavailable(directoryPath);
			return;
		}

		// update list
		foreach (var (filePath, fileState) in fileStates)
		{
			if (fileState.HasValue)
				this.UpdateFile(fileState.Value);
			else if (this.filesByPath.TryGetValue(filePath, out var file))
				this.RemoveFile(file);
		}
		this.Logger.LogTrace("Apply file changes [ok], count: {count}", fileStates.Count);

		// apply changes which occurred while applying
		if (this.pendingChangedFilePaths.IsNotEmpty() || this.isFullListingNeeded)
			this.applyFileChangesAction.Schedule(ApplyFileChangesDelay);
	}


	// Compare names of files in natural order, which is how Finder and File Explorer sort them: punctuation before digits before letters, runs of digits by their values and letters case-insensitively. The invariant culture keeps the order the same whatever the language of the application is.
	static int CompareFileNames(string x, string y)
	{
		// compare in natural order
		var result = CultureInfo.InvariantCulture.CompareInfo.Compare(x, y, CompareOptions.IgnoreCase | CompareOptions.NumericOrdering);
		if (result != 0)
			return result;

		// make the order total
		return string.CompareOrdinal(x, y);
	}


	// Compare files by current sort key and order.
	int CompareFiles(IFileInfo x, IFileInfo y)
	{
		// compare by sort key
		var sortKey = this.GetValue(FileSortKeyProp);
		var result = sortKey switch
		{
			FileSortKey.LastModifiedTime => x.LastModifiedTime.CompareTo(y.LastModifiedTime),
			FileSortKey.Size => x.Size.CompareTo(y.Size),
			_ => CompareFileNames(x.Name, y.Name),
		};

		// make the order total
		if (result == 0 && sortKey != FileSortKey.Name)
			result = CompareFileNames(x.Name, y.Name);
		if (result == 0)
			result = string.CompareOrdinal(x.Path, y.Path);
		return this.GetValue(FileSortOrderProp) == FileSortOrder.Descending ? -result : result;
	}


	/// <summary>
	/// Get name of directory of the source, or null if no directory is available.
	/// </summary>
	public string? DirectoryName => this.GetValue(DirectoryNameProp);


	/// <summary>
	/// Get full path of directory of the source, or null if no directory is available.
	/// </summary>
	/// <remarks>A directory is available when the source is a file, or a sequence of files which are all in the same directory.</remarks>
	public string? DirectoryPath => this.GetValue(DirectoryPathProp);


	/// <inheritdoc/>
	protected override void Dispose(bool disposing)
	{
		// stop listing files
		if (disposing)
			this.StopListingFiles();

		// call base
		base.Dispose(disposing);
	}


	/// <summary>
	/// Get or set key of sorting <see cref="Files"/>.
	/// </summary>
	public FileSortKey FileSortKey
	{
		get => this.GetValue(FileSortKeyProp);
		set => this.SetValue(FileSortKeyProp, value);
	}


	/// <summary>
	/// Get or set order of sorting <see cref="Files"/>.
	/// </summary>
	public FileSortOrder FileSortOrder
	{
		get => this.GetValue(FileSortOrderProp);
		set => this.SetValue(FileSortOrderProp, value);
	}


	/// <summary>
	/// Get sorted list of files in the directory.
	/// </summary>
	public IList<IFileInfo> Files { get; }


	// Find the position of given file in the sorted list, as if the file at given index were not in the list.
	int FindSortedIndex(IFileInfo file, int excludedIndex)
	{
		var start = 0;
		var end = excludedIndex >= 0 ? this.files.Count - 1 : this.files.Count;
		while (start < end)
		{
			var middle = (start + end) >> 1;
			var listIndex = excludedIndex >= 0 && middle >= excludedIndex ? middle + 1 : middle;
			if (this.fileComparison(this.files[listIndex], file) < 0)
				start = middle + 1;
			else
				end = middle;
		}
		return start;
	}


	// Check whether a file should be listed or not.
	static bool IsFileListed(string filePath, string fileName, FileAttributes attributes, ISet<string> openedFilePaths)
	{
		if (openedFilePaths.Contains(filePath))
			return true;
		if (fileName.StartsWith('.') || IgnoredFileNames.Contains(fileName))
			return false;
		return (attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0;
	}


	/// <summary>
	/// Get or set whether the panel of the list is visible or not.
	/// </summary>
	public bool IsPanelVisible
	{
		get => this.GetValue(IsPanelVisibleProp);
		set => this.SetValue(IsPanelVisibleProp, value);
	}


	// List all files in the directory.
	async Task ListFilesAsync(CancellationToken cancellationToken)
	{
		// read files
		this.isListingFiles = true;
		var directoryPath = this.GetValue(DirectoryPathProp).AsNonNull();
		var openedFilePaths = new HashSet<string>(this.openedFilePaths, PathEqualityComparer.Default);
		var fileStates = await Task.Run(() =>
		{
			// check directory
			if (!System.IO.Directory.Exists(directoryPath))
				return null;

			// enumerate files
			var fileStates = new List<FileState>();
			try
			{
				var options = new EnumerationOptions
				{
					AttributesToSkip = 0,
					IgnoreInaccessible = true,
					RecurseSubdirectories = false,
				};
				foreach (var fileInfo in new DirectoryInfo(directoryPath).EnumerateFiles("*", options))
				{
					cancellationToken.ThrowIfCancellationRequested();
					if (IsFileListed(fileInfo.FullName, fileInfo.Name, fileInfo.Attributes, openedFilePaths))
						fileStates.Add(new(fileInfo.FullName, fileInfo.Length, fileInfo.LastWriteTime));
				}
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				this.Logger.LogWarning(ex, "List files: '{directoryPath}' [io_error]", directoryPath);
				return null;
			}

			// add opened files which are not enumerated
			var enumeratedFilePaths = new HashSet<string>(PathEqualityComparer.Default);
			foreach (var fileState in fileStates)
				enumeratedFilePaths.Add(fileState.Path);
			foreach (var filePath in openedFilePaths)
			{
				if (enumeratedFilePaths.Contains(filePath))
					continue;
				if (ReadFileState(directoryPath, filePath, openedFilePaths) is { } fileState)
					fileStates.Add(fileState);
			}
			return fileStates;
		}, cancellationToken);
		cancellationToken.ThrowIfCancellationRequested();
		this.isListingFiles = false;

		// handle unavailable directory
		if (fileStates is null)
		{
			this.OnDirectoryUnavailable(directoryPath);
			return;
		}

		// remove files which no longer exist
		var existingFilePaths = new HashSet<string>(PathEqualityComparer.Default);
		foreach (var fileState in fileStates)
			existingFilePaths.Add(fileState.Path);
		for (var i = this.files.Count - 1; i >= 0; --i)
		{
			var file = this.files[i];
			if (!existingFilePaths.Contains(file.Path))
				this.RemoveFile(file);
		}

		// add or update files
		if (this.files.IsEmpty())
		{
			var newFiles = new List<IFileInfo>(fileStates.Count);
			foreach (var fileState in fileStates)
			{
				var file = new FileInfoImpl(this, fileState.Path, fileState.Size, fileState.LastModifiedTime)
				{
					IsOpened = this.openedFilePaths.Contains(fileState.Path),
				};
				newFiles.Add(file);
				this.filesByPath[file.Path] = file;
			}
			newFiles.Sort(this.fileComparison);
			this.files.AddRange(newFiles);
		}
		else
		{
			foreach (var fileState in fileStates)
				this.UpdateFile(fileState);
		}
		this.Logger.LogDebug("List files: '{directoryPath}' [ok], count: {count}", directoryPath, this.files.Count);

		// apply changes which occurred while listing
		if (this.pendingChangedFilePaths.IsNotEmpty() || this.isFullListingNeeded)
			this.applyFileChangesAction.Schedule(ApplyFileChangesDelay);
	}


	// Called when directory became unavailable.
	void OnDirectoryUnavailable(string directoryPath)
	{
		this.Logger.LogWarning("List files: '{directoryPath}' [directory_not_found]", directoryPath);
		this.StopListingFiles();
		this.SetValue(DirectoryPathProp, null);
		this.SetValue(DirectoryNameProp, null);
	}


	// Called when a file in the directory changed.
	void OnFileChanged(FileSystemWatcher watcher, string filePath)
	{
		if (watcher != this.fileSystemWatcher)
			return;
		this.pendingChangedFilePaths.Add(filePath);
		this.applyFileChangesAction.Schedule(ApplyFileChangesDelay);
	}


	// Called when error occurred in watching the directory.
	void OnFileSystemWatcherError(FileSystemWatcher watcher, Exception? ex)
	{
		if (watcher != this.fileSystemWatcher)
			return;
		this.Logger.LogWarning(ex, "Watch files: '{directoryPath}' [watcher_error]", this.GetValue(DirectoryPathProp));
		this.isFullListingNeeded = true;
		this.applyFileChangesAction.Schedule(ApplyFileChangesDelay);
	}


	/// <inheritdoc/>
	protected override void OnPropertyChanged(ObservableProperty property, object? oldValue, object? newValue)
	{
		base.OnPropertyChanged(property, oldValue, newValue);
		if (property == FileSortKeyProp)
		{
			if (!this.isRestoringState)
				this.PersistentState.SetValue(LatestFileSortKeyKey, (FileSortKey)newValue.AsNonNull());
			this.SortFiles();
		}
		else if (property == FileSortOrderProp)
		{
			if (!this.isRestoringState)
				this.PersistentState.SetValue(LatestFileSortOrderKey, (FileSortOrder)newValue.AsNonNull());
			this.SortFiles();
		}
		else if (property == IsPanelVisibleProp)
			this.PersistentState.SetValue(IsInitPanelVisibleKey, (bool)newValue.AsNonNull());
	}


	// Read state of given file, or null if the file does not exist or should not be listed.
	static FileState? ReadFileState(string directoryPath, string filePath, ISet<string> openedFilePaths)
	{
		try
		{
			var fileInfo = new FileInfo(filePath);
			if (!fileInfo.Exists)
				return null;
			if (!PathEqualityComparer.Default.Equals(fileInfo.DirectoryName, directoryPath))
				return null;
			if (!IsFileListed(fileInfo.FullName, fileInfo.Name, fileInfo.Attributes, openedFilePaths))
				return null;
			return new FileState(fileInfo.FullName, fileInfo.Length, fileInfo.LastWriteTime);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			return null;
		}
	}


	// Remove given file from the list.
	void RemoveFile(IFileInfo file)
	{
		if (this.filesByPath.Remove(file.Path, out var fileImpl))
			fileImpl.CancelLoading();
		this.files.Remove(file);
	}


	/// <summary>
	/// Restore state of the list from the state saved by <see cref="ViewModels.Session"/>.
	/// </summary>
	/// <param name="savedState">State saved by <see cref="ViewModels.Session"/>.</param>
	public void RestoreState(JsonElement savedState)
	{
		// check parameter
		this.VerifyAccess();
		if (savedState.ValueKind != JsonValueKind.Object)
			return;

		// restore state, the sorting of a session does not change the sorting used latest
		this.isRestoringState = true;
		try
		{
			if (savedState.TryGetProperty(FileSortKeyStateKey, out var jsonValue)
			    && jsonValue.ValueKind == JsonValueKind.String
			    && Enum.TryParse<FileSortKey>(jsonValue.GetString(), out var sortKey))
			{
				this.SetValue(FileSortKeyProp, sortKey);
			}
			if (savedState.TryGetProperty(FileSortOrderStateKey, out jsonValue)
			    && jsonValue.ValueKind == JsonValueKind.String
			    && Enum.TryParse<FileSortOrder>(jsonValue.GetString(), out var sortOrder))
			{
				this.SetValue(FileSortOrderProp, sortOrder);
			}
			if (savedState.TryGetProperty(IsPanelVisibleStateKey, out jsonValue))
				this.SetValue(IsPanelVisibleProp, jsonValue.ValueKind == JsonValueKind.True);
		}
		finally
		{
			this.isRestoringState = false;
		}

		// restore directory kept after closing the source, the directory of an opened source takes precedence
		if (this.openedFilePaths.IsEmpty()
		    && savedState.TryGetProperty(DirectoryPathStateKey, out var directoryPathValue)
		    && directoryPathValue.ValueKind == JsonValueKind.String
		    && directoryPathValue.GetString() is { } directoryPath
		    && !string.IsNullOrEmpty(directoryPath)
		    && !PathEqualityComparer.Default.Equals(directoryPath, this.GetValue(DirectoryPathProp)))
		{
			this.SetDirectoryPath(directoryPath);
		}
	}


	/// <summary>
	/// Write state of the list into the JSON object of state being saved by <see cref="ViewModels.Session"/>.
	/// </summary>
	/// <param name="writer">Writer of the JSON object of state.</param>
	public void SaveState(Utf8JsonWriter writer)
	{
		this.GetValue(DirectoryPathProp)?.Let(it => writer.WriteString(DirectoryPathStateKey, it));
		writer.WriteString(FileSortKeyStateKey, this.GetValue(FileSortKeyProp).ToString());
		writer.WriteString(FileSortOrderStateKey, this.GetValue(FileSortOrderProp).ToString());
		writer.WriteBoolean(IsPanelVisibleStateKey, this.GetValue(IsPanelVisibleProp));
	}


	// Select the directory which contains all of given files, or null if they are not in the same directory.
	static string? SelectDirectoryPath(IList<string> fileNames)
	{
		string? directoryPath = null;
		foreach (var fileName in fileNames)
		{
			var fileDirectoryPath = Path.GetDirectoryName(fileName);
			if (string.IsNullOrEmpty(fileDirectoryPath))
				return null;
			if (directoryPath is null)
				directoryPath = fileDirectoryPath;
			else if (!PathEqualityComparer.Default.Equals(directoryPath, fileDirectoryPath))
				return null;
		}
		return directoryPath;
	}


	/// <summary>
	/// Get session which owns the list.
	/// </summary>
	public Session Session { get; }


	// Change the directory to list files in, or null to list no file.
	void SetDirectoryPath(string? directoryPath)
	{
		// stop listing files in the current directory
		this.StopListingFiles();

		// update directory
		this.SetValue(DirectoryPathProp, directoryPath);
		this.SetValue(DirectoryNameProp, directoryPath?.Let(it =>
		{
			var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(it));
			return string.IsNullOrEmpty(name) ? it : name;
		}));

		// start listing files in the new directory
		this.StartListingFiles();
	}


	/// <summary>
	/// Set files of the source of the session.
	/// </summary>
	/// <param name="fileNames">Full paths of files of the source, or empty if the source is not backed by files.</param>
	internal void SetSourceFiles(IList<string> fileNames)
	{
		// check state
		this.VerifyAccess();
		this.VerifyDisposed();

		// update opened files
		var prevOpenedFilePaths = this.openedFilePaths;
		this.openedFilePaths = [ with(PathEqualityComparer.Default), .. fileNames ];

		// select directory, keep the current one when no file is opened so that the list stays after closing the source
		var directoryPath = fileNames.IsEmpty() ? this.GetValue(DirectoryPathProp) : SelectDirectoryPath(fileNames);
		if (fileNames.IsNotEmpty() && directoryPath is not null)
			this.PersistentState.SetValue(LatestDirectoryPathKey, directoryPath);

		// update directory
		if (!PathEqualityComparer.Default.Equals(directoryPath, this.GetValue(DirectoryPathProp)))
		{
			this.SetDirectoryPath(directoryPath);
			return;
		}

		// update state of files
		foreach (var file in this.filesByPath.Values)
			file.IsOpened = this.openedFilePaths.Contains(file.Path);

		// check files which may be listed or unlisted because of opening
		if (this.listingCancellationTokenSource is not null)
		{
			foreach (var filePath in prevOpenedFilePaths)
			{
				if (!this.openedFilePaths.Contains(filePath))
					this.pendingChangedFilePaths.Add(filePath);
			}
			foreach (var filePath in this.openedFilePaths)
			{
				if (!this.filesByPath.ContainsKey(filePath))
					this.pendingChangedFilePaths.Add(filePath);
			}
			if (this.pendingChangedFilePaths.IsNotEmpty())
				this.applyFileChangesAction.Schedule();
		}
	}


	// Sort files by current sort key and order.
	void SortFiles()
	{
		if (this.files.IsEmpty())
			return;
		var sortedFiles = new List<IFileInfo>(this.files);
		sortedFiles.Sort(this.fileComparison);
		this.files.Clear();
		this.files.AddRange(sortedFiles);
	}


	// Start listing and watching files in the directory if available.
	void StartListingFiles()
	{
		// check state
		if (this.IsDisposed || this.listingCancellationTokenSource is not null)
			return;
		var directoryPath = this.GetValue(DirectoryPathProp);
		if (directoryPath is null)
			return;
		this.listingCancellationTokenSource = new();

		// start watching files before listing so that no change is missed
		try
		{
			var watcher = new FileSystemWatcher(directoryPath);
			watcher.IncludeSubdirectories = false;
			watcher.NotifyFilter = NotifyFilters.Attributes | NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size;
			watcher.Changed += (_, e) => this.SynchronizationContext.Post(() => this.OnFileChanged(watcher, e.FullPath));
			watcher.Created += (_, e) => this.SynchronizationContext.Post(() => this.OnFileChanged(watcher, e.FullPath));
			watcher.Deleted += (_, e) => this.SynchronizationContext.Post(() => this.OnFileChanged(watcher, e.FullPath));
			watcher.Error += (_, e) => this.SynchronizationContext.Post(() => this.OnFileSystemWatcherError(watcher, e.GetException()));
			watcher.Renamed += (_, e) => this.SynchronizationContext.Post(() =>
			{
				this.OnFileChanged(watcher, e.OldFullPath);
				this.OnFileChanged(watcher, e.FullPath);
			});
			this.fileSystemWatcher = watcher;
			watcher.EnableRaisingEvents = true;
		}
		catch (Exception ex)
		{
			this.Logger.LogWarning(ex, "Watch files: '{directoryPath}' [internal_error]", directoryPath);
			this.fileSystemWatcher = this.fileSystemWatcher.DisposeAndReturnNull();
		}

		// list files
		_ = this.ListFilesAsync(this.listingCancellationTokenSource.Token);
	}


	// Stop listing and watching files, and clear the list.
	void StopListingFiles()
	{
		// cancel listing
		if (this.listingCancellationTokenSource is null)
			return;
		this.listingCancellationTokenSource.Cancel();
		this.listingCancellationTokenSource.Dispose();
		this.listingCancellationTokenSource = null;
		this.isApplyingFileChanges = false;
		this.isFullListingNeeded = false;
		this.isListingFiles = false;
		this.pendingChangedFilePaths.Clear();
		this.applyFileChangesAction.Cancel();

		// stop watching files
		this.fileSystemWatcher = this.fileSystemWatcher.DisposeAndReturnNull();

		// clear list
		foreach (var file in this.filesByPath.Values)
			file.CancelLoading();
		this.filesByPath.Clear();
		if (!this.IsDisposed)
			this.files.Clear();
	}


	/// <summary>
	/// Get or set manager of thumbnails of files.
	/// </summary>
	internal ThumbnailManager ThumbnailManager
	{
		get
		{
			field ??= ThumbnailManager.Default;
			return field;
		}
		set => field = value;
	}


	// Add given file to the list, or update the listed one.
	void UpdateFile(FileState fileState)
	{
		// add file
		if (!this.filesByPath.TryGetValue(fileState.Path, out var file))
		{
			file = new FileInfoImpl(this, fileState.Path, fileState.Size, fileState.LastModifiedTime)
			{
				IsOpened = this.openedFilePaths.Contains(fileState.Path),
			};
			this.filesByPath[file.Path] = file;
			this.files.Insert(this.FindSortedIndex(file, -1), file);
			return;
		}

		// check state
		if (file.Size == fileState.Size && file.LastModifiedTime == fileState.LastModifiedTime)
			return;

		// update file
		file.Size = fileState.Size;
		file.LastModifiedTime = fileState.LastModifiedTime;
		file.OnFileChanged();

		// move file to its sorted position
		var index = this.files.IndexOf(file);
		var newIndex = this.FindSortedIndex(file, index);
		if (newIndex != index)
			this.files.Move(index, newIndex);
	}
}
