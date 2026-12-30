using Avalonia;
using Avalonia.Media.Imaging;
using Carina.PixelViewer.Media.Thumbnails;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Carina.PixelViewer.Test.Media.Thumbnails;

/// <summary>
/// Tests of <see cref="ThumbnailCache"/>.
/// </summary>
[TestFixture]
class ThumbnailCacheTests : BaseTests
{
	// Fields.
	string? directoryPath;


	// Create cache in the directory for testing.
	ThumbnailCache CreateCache(long maxDiskSize = ThumbnailCache.DefaultMaxDiskSize, int maxMemoryCount = ThumbnailCache.DefaultMaxMemoryCount) =>
		new(this.directoryPath ?? throw new AssertionException("No directory for testing."), maxDiskSize, maxMemoryCount, this.Application.LoggerFactory.CreateLogger(nameof(ThumbnailCacheTests)));


	/// <summary>
	/// Create the directory for testing.
	/// </summary>
	[SetUp]
	public void CreateDirectory()
	{
		this.directoryPath = Path.Combine(Path.GetTempPath(), $"PixelViewer-{nameof(ThumbnailCacheTests)}-{Guid.NewGuid():N}");
		Directory.CreateDirectory(this.directoryPath);
	}


	// Create a key of thumbnail of a file.
	static ThumbnailKey CreateKey(int index, ThumbnailSize size = ThumbnailSize.Micro) =>
		new($"/test/file-{index}.raw", 100 + index, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks + index, size);


	// Create a thumbnail of given size.
	static Bitmap CreateThumbnail(int width, int height) =>
		ThumbnailBitmaps.CreateBgra32(new PixelSize(width, height));


	/// <summary>
	/// Delete the directory for testing.
	/// </summary>
	[TearDown]
	public async Task DeleteTestDirectoryAsync()
	{
		if (this.directoryPath is not null)
		{
			await DeleteDirectoryAsync(this.directoryPath);
			this.directoryPath = null;
		}
	}


	/// <summary>
	/// Test for keeping thumbnails on disk.
	/// </summary>
	[Test]
	public void DiskTest()
	{
		this.TestOnApplicationThread(() =>
		{
			// store thumbnail
			var key = CreateKey(0);
			this.CreateCache().Store(key, new(CreateThumbnail(8, 6), new PixelSize(100, 80), true));

			// load thumbnail by another instance
			var cache = this.CreateCache();
			var result = cache.LoadFromDisk(key);
			Assert.That(result, Is.Not.Null, "Thumbnail should be loaded from disk.");
			Assert.That(result!.Thumbnail?.PixelSize, Is.EqualTo(new PixelSize(8, 6)), "Size of thumbnail should be kept.");
			Assert.That(result.ImageSize, Is.EqualTo(new PixelSize(100, 80)), "Size of image should be kept.");
			Assert.That(result.IsImageSizeLoaded, Is.True, "State of loading size of image should be kept.");
			Assert.That(cache.TryGetFromMemory(key, out _), Is.True, "Thumbnail loaded from disk should be kept in memory.");

			// file in other states
			Assert.That(cache.LoadFromDisk(key with { FileSize = key.FileSize + 1 }), Is.Null, "Thumbnail of file in other size should not be found.");
			Assert.That(cache.LoadFromDisk(key with { LastModifiedTimeTicks = key.LastModifiedTimeTicks + 1 }), Is.Null, "Thumbnail of file modified at other time should not be found.");
			Assert.That(cache.LoadFromDisk(key with { Size = ThumbnailSize.Default }), Is.Null, "Thumbnail in other size should not be found.");

			// result without thumbnail and size of image is kept in memory only
			var emptyKey = CreateKey(1);
			cache.Store(emptyKey, new(null, null, true));
			Assert.That(cache.TryGetFromMemory(emptyKey, out var emptyResult) && emptyResult?.Thumbnail is null, Is.True, "Empty result should be kept in memory.");
			Assert.That(this.CreateCache().LoadFromDisk(emptyKey), Is.Null, "Empty result should not be kept on disk.");
		});
	}


	/// <summary>
	/// Test for treating an invalid file on disk as a miss.
	/// </summary>
	[Test]
	public void InvalidFileTest()
	{
		this.TestOnApplicationThread(() =>
		{
			// store thumbnail and corrupt its file
			var key = CreateKey(0);
			this.CreateCache().Store(key, new(CreateThumbnail(8, 6), null, false));
			var filePath = Path.Combine(this.directoryPath!, $"v{ThumbnailCache.FormatVersion}", ThumbnailCache.GetFileName(key));
			Assert.That(File.Exists(filePath), Is.True, "File of thumbnail should be created.");
			File.WriteAllBytes(filePath, [ 1, 2, 3, 4, 5, 6, 7, 8 ]);

			// load thumbnail
			Assert.That(this.CreateCache().LoadFromDisk(key), Is.Null, "Invalid file should be treated as a miss.");
			Assert.That(File.Exists(filePath), Is.False, "Invalid file should be deleted.");
		});
	}


	/// <summary>
	/// Test for evicting thumbnails on disk by least recent use.
	/// </summary>
	[Test]
	public void DiskEvictionTest()
	{
		this.TestOnApplicationThread(async () =>
		{
			// measure size of a thumbnail on disk
			var measuringCache = this.CreateCache();
			measuringCache.Store(CreateKey(100), new(CreateThumbnail(8, 6), null, false));
			var fileSize = measuringCache.DiskSize;
			Assert.That(fileSize, Is.GreaterThan(0), "Thumbnail should be kept on disk.");
			Directory.Delete(this.directoryPath!, true);

			// store 3 thumbnails, and use the first one again
			var cache = this.CreateCache(fileSize * 7 / 2);
			for (var i = 0; i < 3; ++i)
			{
				cache.Store(CreateKey(i), new(CreateThumbnail(8, 6), null, false));
				await Task.Delay(20, CancellationToken.None);
			}
			Assert.That(cache.LoadFromDisk(CreateKey(0)), Is.Not.Null, "First thumbnail should be found.");
			await Task.Delay(20, CancellationToken.None);

			// store 2 more thumbnails, which evict the least recently used ones
			cache.Store(CreateKey(3), new(CreateThumbnail(8, 6), null, false));
			await Task.Delay(20, CancellationToken.None);
			cache.Store(CreateKey(4), new(CreateThumbnail(8, 6), null, false));
			Assert.That(cache.DiskSize, Is.LessThanOrEqualTo(cache.MaxDiskSize), "Total size should be under the limit.");
			var anotherCache = this.CreateCache(fileSize * 7 / 2);
			Assert.That(anotherCache.LoadFromDisk(CreateKey(0)), Is.Not.Null, "Recently used thumbnail should be kept.");
			Assert.That(anotherCache.LoadFromDisk(CreateKey(1)), Is.Null, "Least recently used thumbnail should be evicted.");
			Assert.That(anotherCache.LoadFromDisk(CreateKey(2)), Is.Null, "Least recently used thumbnail should be evicted.");
			Assert.That(anotherCache.LoadFromDisk(CreateKey(3)), Is.Not.Null, "New thumbnail should be kept.");
			Assert.That(anotherCache.LoadFromDisk(CreateKey(4)), Is.Not.Null, "New thumbnail should be kept.");
		});
	}


	/// <summary>
	/// Test for keeping thumbnails in memory by strong and weak references.
	/// </summary>
	[Test]
	public void MemoryTest()
	{
		this.TestOnApplicationThread(() =>
		{
			// store thumbnails over the limit of strong references, the referenced one is still found
			var cache = this.CreateCache(ThumbnailCache.DefaultMaxDiskSize, 2);
			var keyA = CreateKey(0);
			var thumbnailA = CreateThumbnail(8, 6);
			cache.StoreToMemory(keyA, new(thumbnailA, null, false));
			cache.StoreToMemory(CreateKey(1), new(CreateThumbnail(8, 6), null, false));
			cache.StoreToMemory(CreateKey(2), new(CreateThumbnail(8, 6), null, false));
			Assert.That(cache.TryGetFromMemory(keyA, out var result), Is.True, "Referenced thumbnail should be found.");
			Assert.That(result?.Thumbnail, Is.SameAs(thumbnailA), "Same thumbnail should be found.");
			GC.KeepAlive(thumbnailA);

			// store thumbnail which is not referenced, it is not found after being collected
			var keyB = CreateKey(3);
			StoreUnreferencedThumbnail(cache, keyB);
			cache.StoreToMemory(CreateKey(4), new(CreateThumbnail(8, 6), null, false));
			cache.StoreToMemory(CreateKey(5), new(CreateThumbnail(8, 6), null, false));
			for (var i = 0; i < 3; ++i)
			{
				GC.Collect();
				GC.WaitForPendingFinalizers();
			}
			Assert.That(cache.TryGetFromMemory(keyB, out _), Is.False, "Collected thumbnail should not be found.");
		});
	}


	// Store a thumbnail which is referenced by nobody else.
	[MethodImpl(MethodImplOptions.NoInlining)]
	static void StoreUnreferencedThumbnail(ThumbnailCache cache, ThumbnailKey key) =>
		cache.StoreToMemory(key, new(CreateThumbnail(8, 6), null, false));


	/// <summary>
	/// Test for dropping thumbnails of other format versions.
	/// </summary>
	[Test]
	public void VersionTest()
	{
		this.TestOnApplicationThread(() =>
		{
			// create thumbnail of an older format version
			var oldDirectoryPath = Path.Combine(this.directoryPath!, $"v{ThumbnailCache.FormatVersion - 1}");
			Directory.CreateDirectory(oldDirectoryPath);
			File.WriteAllBytes(Path.Combine(oldDirectoryPath, "0000000000000000.thumb"), [ 1, 2, 3 ]);

			// open cache
			Assert.That(this.CreateCache().DiskSize, Is.Zero, "No thumbnail of current format version should be found.");
			Assert.That(Directory.Exists(oldDirectoryPath), Is.False, "Thumbnails of other format versions should be deleted.");
		});
	}
}
