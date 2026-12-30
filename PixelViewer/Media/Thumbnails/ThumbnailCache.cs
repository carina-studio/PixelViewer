using Avalonia;
using Avalonia.Media.Imaging;
using CarinaStudio;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Hashing;
using System.Linq;
using System.Text;
using System.Threading;

namespace Carina.PixelViewer.Media.Thumbnails;

/// <summary>
/// Cache of thumbnails in memory and on disk.
/// </summary>
/// <remarks>
/// Thumbnails in memory are kept by a least-recently-used list of strong references, and by weak references once they leave the list, so that a
/// thumbnail which is still referenced by someone is found again until it is collected. Bitmaps are never disposed by the cache. Thumbnails on disk
/// are kept in a sub directory of the format version, so that bumping <see cref="FormatVersion"/> drops all of them.
/// </remarks>
class ThumbnailCache
{
	/// <summary>
	/// Default maximum total size of thumbnails on disk in bytes.
	/// </summary>
	public const long DefaultMaxDiskSize = 256L << 20;
	/// <summary>
	/// Default maximum number of thumbnails kept by strong references in memory.
	/// </summary>
	public const int DefaultMaxMemoryCount = 2000;
	/// <summary>
	/// Version of format of thumbnails on disk. Bump it to drop all thumbnails on disk.
	/// </summary>
	public const int FormatVersion = 1;


	// Entry of disk cache.
	class DiskEntry(string filePath, long size, DateTime lastAccessTime)
	{
		public string FilePath { get; } = filePath;
		public DateTime LastAccessTime { get; set; } = lastAccessTime;
		public long Size { get; set; } = size;
	}


	// Entry of memory cache.
	class MemoryEntry(ThumbnailKey key)
	{
		public bool HasThumbnail { get; set; }
		public PixelSize? ImageSize { get; set; }
		public bool IsImageSizeLoaded { get; set; }
		public ThumbnailKey Key { get; } = key;
		public LinkedListNode<MemoryEntry>? Node { get; set; }
		public Bitmap? StrongThumbnail { get; set; }
		public WeakReference<Bitmap>? WeakThumbnail { get; set; }
	}


	// Constants.
	const string FileExtension = ".thumb";
	const byte FlagHasImageSize = 0x2;
	const byte FlagHasThumbnail = 0x4;
	const byte FlagIsImageSizeLoaded = 0x1;
	const uint Magic = 0x43545650;
	const int MaxThumbnailDataSize = 16 << 20;


	// Fields.
	readonly Dictionary<string, DiskEntry> diskEntries = new(StringComparer.Ordinal);
	readonly Lock diskLock = new();
	long diskSize;
	bool isDiskIndexLoaded;
	readonly ILogger logger;
	readonly Dictionary<ThumbnailKey, MemoryEntry> memoryEntries = new();
	readonly Lock memoryLock = new();
	readonly LinkedList<MemoryEntry> memoryList = new();


	/// <summary>
	/// Initialize new <see cref="ThumbnailCache"/> instance.
	/// </summary>
	/// <param name="directoryPath">Directory to keep thumbnails on disk.</param>
	/// <param name="maxDiskSize">Maximum total size of thumbnails on disk in bytes.</param>
	/// <param name="maxMemoryCount">Maximum number of thumbnails kept by strong references in memory.</param>
	/// <param name="logger">Logger.</param>
	public ThumbnailCache(string directoryPath, long maxDiskSize, int maxMemoryCount, ILogger logger)
	{
		if (maxDiskSize <= 0)
			throw new ArgumentOutOfRangeException(nameof(maxDiskSize));
		if (maxMemoryCount <= 0)
			throw new ArgumentOutOfRangeException(nameof(maxMemoryCount));
		this.DirectoryPath = directoryPath;
		this.logger = logger;
		this.MaxDiskSize = maxDiskSize;
		this.MaxMemoryCount = maxMemoryCount;
		this.VersionDirectoryPath = Path.Combine(directoryPath, $"v{FormatVersion}");
	}


	// Add given entry to the end of the least-recently-used list.
	void AddToMemoryList(MemoryEntry entry, Bitmap? thumbnail)
	{
		// move to the end
		if (entry.Node is not null)
			this.memoryList.Remove(entry.Node);
		entry.Node = this.memoryList.AddLast(entry);
		entry.StrongThumbnail = thumbnail;

		// release entries over the limit
		while (this.memoryList.Count > this.MaxMemoryCount)
		{
			var releasedEntry = this.memoryList.First.AsNonNull().Value;
			this.memoryList.RemoveFirst();
			releasedEntry.Node = null;
			releasedEntry.StrongThumbnail = null;
			if (!releasedEntry.HasThumbnail)
				this.memoryEntries.Remove(releasedEntry.Key);
		}

		// remove entries whose thumbnails have been collected
		if (this.memoryEntries.Count > this.MaxMemoryCount * 2)
		{
			foreach (var releasedEntry in this.memoryEntries.Values.ToArray())
			{
				if (releasedEntry.Node is null && (releasedEntry.WeakThumbnail is null || !releasedEntry.WeakThumbnail.TryGetTarget(out _)))
					this.memoryEntries.Remove(releasedEntry.Key);
			}
		}
	}


	// Delete given file of disk cache.
	void DeleteDiskFile(string fileName)
	{
		// remove from index
		if (this.diskEntries.Remove(fileName, out var entry))
			this.diskSize -= entry.Size;

		// delete file
		try
		{
			File.Delete(Path.Combine(this.VersionDirectoryPath, fileName));
		}
		catch (Exception ex)
		{
			this.logger.LogWarning(ex, "Delete thumbnail: '{fileName}' [io_error]", fileName);
		}
	}


	/// <summary>
	/// Get path of directory to keep thumbnails on disk.
	/// </summary>
	public string DirectoryPath { get; }


	/// <summary>
	/// Get total size of thumbnails on disk in bytes.
	/// </summary>
	public long DiskSize
	{
		get
		{
			lock (this.diskLock)
			{
				this.LoadDiskIndex();
				return this.diskSize;
			}
		}
	}


	// Evict least recently used thumbnails on disk until the total size is under the limit.
	void EvictDiskFiles()
	{
		if (this.diskSize <= this.MaxDiskSize)
			return;
		var targetSize = this.MaxDiskSize / 10 * 9;
		var count = 0;
		foreach (var entry in this.diskEntries.Values.OrderBy(it => it.LastAccessTime).ToArray())
		{
			if (this.diskSize <= targetSize)
				break;
			this.DeleteDiskFile(Path.GetFileName(entry.FilePath));
			++count;
		}
		this.logger.LogDebug("Evict thumbnails [ok], count: {count}, disk size: {diskSize}", count, this.diskSize);
	}


	/// <summary>
	/// Get name of file which keeps the thumbnail of given key on disk.
	/// </summary>
	/// <param name="key">Key of thumbnail.</param>
	/// <returns>Name of file.</returns>
	public static string GetFileName(ThumbnailKey key)
	{
		var hash = new XxHash64();
		hash.Append(Encoding.UTF8.GetBytes(key.FilePath));
		hash.Append(BitConverter.GetBytes(key.FileSize));
		hash.Append(BitConverter.GetBytes(key.LastModifiedTimeTicks));
		hash.Append([ (byte)key.Size ]);
		return $"{hash.GetCurrentHashAsUInt64():x16}{FileExtension}";
	}


	/// <summary>
	/// Load thumbnail of given key from disk, and keep it in memory if found.
	/// </summary>
	/// <param name="key">Key of thumbnail.</param>
	/// <returns>Thumbnail, or null if it is not found on disk.</returns>
	public ThumbnailResult? LoadFromDisk(ThumbnailKey key)
	{
		// find file
		var fileName = GetFileName(key);
		var filePath = Path.Combine(this.VersionDirectoryPath, fileName);
		lock (this.diskLock)
		{
			this.LoadDiskIndex();
			if (!this.diskEntries.ContainsKey(fileName))
				return null;
		}

		// read file
		ThumbnailResult? result;
		try
		{
			using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
			result = ReadDiskFile(stream, key);
		}
		catch (Exception ex)
		{
			this.logger.LogWarning(ex, "Load thumbnail: '{filePath}' [io_error]", key.FilePath);
			result = null;
		}

		// update index
		lock (this.diskLock)
		{
			if (result is null)
			{
				this.logger.LogWarning("Load thumbnail: '{filePath}' [invalid_cache]", key.FilePath);
				this.DeleteDiskFile(fileName);
				return null;
			}
			if (this.diskEntries.TryGetValue(fileName, out var entry))
			{
				entry.LastAccessTime = DateTime.UtcNow;
				try
				{
					File.SetLastAccessTimeUtc(filePath, entry.LastAccessTime);
				}
				catch (Exception ex)
				{
					this.logger.LogWarning(ex, "Load thumbnail: '{filePath}' [unable_to_update_access_time]", key.FilePath);
				}
			}
		}

		// keep in memory
		this.StoreToMemory(key, result);
		return result;
	}


	// Load index of thumbnails on disk if it is not loaded yet.
	void LoadDiskIndex()
	{
		// check state
		if (this.isDiskIndexLoaded)
			return;
		this.isDiskIndexLoaded = true;

		// delete thumbnails of other format versions
		try
		{
			if (Directory.Exists(this.DirectoryPath))
			{
				foreach (var directoryPath in Directory.EnumerateDirectories(this.DirectoryPath))
				{
					if (string.Equals(directoryPath, this.VersionDirectoryPath, StringComparison.Ordinal))
						continue;
					this.logger.LogInformation("Delete thumbnails of other format version: '{directoryPath}'", directoryPath);
					Directory.Delete(directoryPath, true);
				}
			}
		}
		catch (Exception ex)
		{
			this.logger.LogWarning(ex, "Delete thumbnails of other format version [io_error]");
		}

		// list thumbnails
		try
		{
			Directory.CreateDirectory(this.VersionDirectoryPath);
			foreach (var fileInfo in new DirectoryInfo(this.VersionDirectoryPath).EnumerateFiles())
			{
				if (!fileInfo.Name.EndsWith(FileExtension, StringComparison.Ordinal))
				{
					try
					{
						fileInfo.Delete();
					}
					catch (Exception ex)
					{
						this.logger.LogWarning(ex, "Delete unknown file: '{fileName}' [io_error]", fileInfo.Name);
					}
					continue;
				}
				this.diskEntries[fileInfo.Name] = new(fileInfo.FullName, fileInfo.Length, fileInfo.LastAccessTimeUtc);
				this.diskSize += fileInfo.Length;
			}
		}
		catch (Exception ex)
		{
			this.logger.LogWarning(ex, "List thumbnails: '{directoryPath}' [io_error]", this.VersionDirectoryPath);
		}
		this.logger.LogDebug("List thumbnails [ok], count: {count}, disk size: {diskSize}", this.diskEntries.Count, this.diskSize);

		// evict thumbnails over the limit
		this.EvictDiskFiles();
	}


	/// <summary>
	/// Get maximum total size of thumbnails on disk in bytes.
	/// </summary>
	public long MaxDiskSize { get; }


	/// <summary>
	/// Get maximum number of thumbnails kept by strong references in memory.
	/// </summary>
	public int MaxMemoryCount { get; }


	// Read thumbnail from file of disk cache, or null if the file is invalid or describes another file.
	static ThumbnailResult? ReadDiskFile(Stream stream, ThumbnailKey key)
	{
		// check header
		using var reader = new BinaryReader(stream, Encoding.UTF8, true);
		if (reader.ReadUInt32() != Magic || reader.ReadInt32() != FormatVersion)
			return null;
		if (reader.ReadString() != key.FilePath
		    || reader.ReadInt64() != key.FileSize
		    || reader.ReadInt64() != key.LastModifiedTimeTicks
		    || reader.ReadByte() != (byte)key.Size)
		{
			return null;
		}

		// read size of image
		var flags = reader.ReadByte();
		var imageWidth = reader.ReadInt32();
		var imageHeight = reader.ReadInt32();
		PixelSize? imageSize = null;
		if ((flags & FlagHasImageSize) != 0)
		{
			if (imageWidth <= 0 || imageHeight <= 0)
				return null;
			imageSize = new PixelSize(imageWidth, imageHeight);
		}

		// read thumbnail
		Bitmap? thumbnail = null;
		if ((flags & FlagHasThumbnail) != 0)
		{
			var dataSize = reader.ReadInt32();
			if (dataSize <= 0 || dataSize > MaxThumbnailDataSize)
				return null;
			var data = reader.ReadBytes(dataSize);
			if (data.Length != dataSize)
				return null;
			using var dataStream = new MemoryStream(data);
			thumbnail = new Bitmap(dataStream);
		}
		return new(thumbnail, imageSize, (flags & FlagIsImageSizeLoaded) != 0);
	}


	/// <summary>
	/// Keep thumbnail of given key in memory and on disk.
	/// </summary>
	/// <param name="key">Key of thumbnail.</param>
	/// <param name="result">Thumbnail.</param>
	/// <remarks>A result without thumbnail and size of image is kept in memory only.</remarks>
	public void Store(ThumbnailKey key, ThumbnailResult result)
	{
		// keep in memory
		this.StoreToMemory(key, result);
		if (result.Thumbnail is null && result.ImageSize is null)
			return;

		// write to temporary file
		var fileName = GetFileName(key);
		var filePath = Path.Combine(this.VersionDirectoryPath, fileName);
		var tempFilePath = $"{filePath}.{Guid.NewGuid():N}.tmp";
		long fileSize;
		try
		{
			lock (this.diskLock)
				this.LoadDiskIndex();
			using (var stream = new FileStream(tempFilePath, FileMode.Create, FileAccess.Write, FileShare.None))
			{
				WriteDiskFile(stream, key, result);
				fileSize = stream.Length;
			}
			File.Move(tempFilePath, filePath, true);
		}
		catch (Exception ex)
		{
			this.logger.LogWarning(ex, "Store thumbnail: '{filePath}' [io_error]", key.FilePath);
			try
			{
				File.Delete(tempFilePath);
			}
			catch (Exception deletionEx)
			{
				this.logger.LogWarning(deletionEx, "Delete temporary file: '{tempFilePath}' [io_error]", tempFilePath);
			}
			return;
		}

		// update index
		lock (this.diskLock)
		{
			if (this.diskEntries.Remove(fileName, out var prevEntry))
				this.diskSize -= prevEntry.Size;
			this.diskEntries[fileName] = new(filePath, fileSize, DateTime.UtcNow);
			this.diskSize += fileSize;
			this.EvictDiskFiles();
		}
	}


	/// <summary>
	/// Keep thumbnail of given key in memory.
	/// </summary>
	/// <param name="key">Key of thumbnail.</param>
	/// <param name="result">Thumbnail.</param>
	public void StoreToMemory(ThumbnailKey key, ThumbnailResult result)
	{
		lock (this.memoryLock)
		{
			// update entry
			if (!this.memoryEntries.TryGetValue(key, out var entry))
			{
				entry = new(key);
				this.memoryEntries[key] = entry;
			}
			entry.HasThumbnail = result.Thumbnail is not null;
			entry.WeakThumbnail = result.Thumbnail?.Let(it => new WeakReference<Bitmap>(it));
			if (result.IsImageSizeLoaded || !entry.IsImageSizeLoaded)
			{
				entry.ImageSize = result.ImageSize;
				entry.IsImageSizeLoaded = result.IsImageSizeLoaded;
			}

			// move to the end of list
			this.AddToMemoryList(entry, result.Thumbnail);
		}
	}


	/// <summary>
	/// Try getting thumbnail of given key from memory.
	/// </summary>
	/// <param name="key">Key of thumbnail.</param>
	/// <param name="result">Thumbnail.</param>
	/// <returns>True if the thumbnail is found in memory.</returns>
	public bool TryGetFromMemory(ThumbnailKey key, out ThumbnailResult? result)
	{
		lock (this.memoryLock)
		{
			// find entry
			if (!this.memoryEntries.TryGetValue(key, out var entry))
			{
				result = null;
				return false;
			}

			// get thumbnail
			Bitmap? thumbnail = null;
			if (entry.HasThumbnail)
			{
				thumbnail = entry.StrongThumbnail;
				if (thumbnail is null && (entry.WeakThumbnail is null || !entry.WeakThumbnail.TryGetTarget(out thumbnail)))
				{
					this.memoryEntries.Remove(key);
					result = null;
					return false;
				}
			}

			// move to the end of list
			this.AddToMemoryList(entry, thumbnail);
			result = new(thumbnail, entry.ImageSize, entry.IsImageSizeLoaded);
			return true;
		}
	}


	// Path of directory to keep thumbnails of current format version.
	string VersionDirectoryPath { get; }


	// Write thumbnail into file of disk cache.
	static void WriteDiskFile(Stream stream, ThumbnailKey key, ThumbnailResult result)
	{
		// write header
		using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
		writer.Write(Magic);
		writer.Write(FormatVersion);
		writer.Write(key.FilePath);
		writer.Write(key.FileSize);
		writer.Write(key.LastModifiedTimeTicks);
		writer.Write((byte)key.Size);

		// write size of image
		byte flags = 0;
		if (result.IsImageSizeLoaded)
			flags |= FlagIsImageSizeLoaded;
		if (result.ImageSize.HasValue)
			flags |= FlagHasImageSize;
		if (result.Thumbnail is not null)
			flags |= FlagHasThumbnail;
		writer.Write(flags);
		writer.Write(result.ImageSize?.Width ?? 0);
		writer.Write(result.ImageSize?.Height ?? 0);

		// write thumbnail
		if (result.Thumbnail is not null)
		{
			using var dataStream = new MemoryStream();
			result.Thumbnail.Save(dataStream, new PngBitmapEncoderOptions());
			writer.Write((int)dataStream.Length);
			writer.Write(dataStream.GetBuffer(), 0, (int)dataStream.Length);
		}
	}
}
