using Avalonia;
using Carina.PixelViewer.Media.Thumbnails;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Carina.PixelViewer.Test.Media.Thumbnails;

/// <summary>
/// Tests of <see cref="ThumbnailManager"/>.
/// </summary>
[TestFixture]
class ThumbnailManagerTests : BaseTests
{
	// Provider of thumbnails for testing.
	class FakeProvider(string name, bool isImageSizeProvided, Func<string, ThumbnailResult?> getThumbnail) : IThumbnailProvider
	{
		// Fields.
		int callCount;
		int concurrency;
		int maxConcurrency;
		readonly Lock syncLock = new();

		public int CallCount => this.callCount;

		public TaskCompletionSource? Gate { get; set; }

		public async Task<ThumbnailResult?> GetThumbnailAsync(string filePath, int maxPixelSize, bool isImageSizeNeeded, CancellationToken cancellationToken)
		{
			// update state
			Interlocked.Increment(ref this.callCount);
			var concurrency = Interlocked.Increment(ref this.concurrency);
			lock (this.syncLock)
				this.maxConcurrency = Math.Max(this.maxConcurrency, concurrency);

			// wait for the gate
			try
			{
				this.LatestCancellationToken = cancellationToken;
				if (this.Gate is not null)
					await this.Gate.Task.WaitAsync(cancellationToken);
				return getThumbnail(filePath);
			}
			finally
			{
				Interlocked.Decrement(ref this.concurrency);
			}
		}

		public bool IsFileParsed { get; init; }

		public bool IsImageSizeProvided => isImageSizeProvided;

		public CancellationToken LatestCancellationToken { get; private set; }

		public int MaxConcurrency => this.maxConcurrency;

		public string Name => name;

		public int RunningCount => this.concurrency;
	}


	// Fields.
	string? directoryPath;


	// Create manager with given providers and the cache in the directory for testing.
	ThumbnailManager CreateManager(params IThumbnailProvider[] providers)
	{
		var logger = this.Application.LoggerFactory.CreateLogger(nameof(ThumbnailManagerTests));
		var cache = new ThumbnailCache(this.directoryPath ?? throw new AssertionException("No directory for testing."), ThumbnailCache.DefaultMaxDiskSize, ThumbnailCache.DefaultMaxMemoryCount, logger);
		return new ThumbnailManager(providers, cache, logger);
	}


	/// <summary>
	/// Create the directory for testing.
	/// </summary>
	[SetUp]
	public void CreateDirectory()
	{
		this.directoryPath = Path.Combine(Path.GetTempPath(), $"PixelViewer-{nameof(ThumbnailManagerTests)}-{Guid.NewGuid():N}");
		Directory.CreateDirectory(this.directoryPath);
	}


	// Create a key of thumbnail of a file.
	static ThumbnailKey CreateKey(int index) =>
		new($"/test/file-{index}.raw", 100 + index, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks, ThumbnailSize.Micro);


	// Create a result with thumbnail of given size.
	static ThumbnailResult CreateResult(int width, int height, PixelSize? imageSize = null) =>
		new(ThumbnailBitmaps.CreateBgra32(new PixelSize(width, height)), imageSize, imageSize.HasValue);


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
	/// Test for taking thumbnails from the cache instead of the providers.
	/// </summary>
	[Test]
	public void CacheTest()
	{
		this.TestOnApplicationThread(async () =>
		{
			// get thumbnail
			var provider = new FakeProvider("Provider", true, _ => CreateResult(8, 6, new PixelSize(80, 60)));
			var key = CreateKey(0);
			var result = await this.CreateManager(provider).GetThumbnailAsync(key, true, CancellationToken.None);
			Assert.That(result.Thumbnail, Is.Not.Null, "Thumbnail should be got.");
			Assert.That(provider.CallCount, Is.EqualTo(1), "Provider should be called.");

			// get thumbnail from disk by another manager
			var anotherProvider = new FakeProvider("Provider", true, _ => CreateResult(8, 6, new PixelSize(80, 60)));
			var anotherManager = this.CreateManager(anotherProvider);
			result = await anotherManager.GetThumbnailAsync(key, true, CancellationToken.None);
			Assert.That(result.Thumbnail?.PixelSize, Is.EqualTo(new PixelSize(8, 6)), "Thumbnail should be got from disk.");
			Assert.That(result.ImageSize, Is.EqualTo(new PixelSize(80, 60)), "Size of image should be got from disk.");
			Assert.That(anotherProvider.CallCount, Is.Zero, "Provider should not be called.");
			Assert.That(anotherManager.TryGetCachedThumbnail(key, true, out var cachedResult) && cachedResult?.Thumbnail is not null, Is.True, "Thumbnail should be kept in memory.");
		});
	}


	/// <summary>
	/// Test for cancelling the job when all callers have cancelled.
	/// </summary>
	[Test]
	public void CancellationTest()
	{
		this.TestOnApplicationThread(async () =>
		{
			// start getting thumbnail by 2 callers
			var provider = new FakeProvider("Provider", false, _ => CreateResult(8, 6)) { Gate = new() };
			var manager = this.CreateManager(provider);
			var key = CreateKey(0);
			using var cancellationTokenSource1 = new CancellationTokenSource();
			using var cancellationTokenSource2 = new CancellationTokenSource();
			var task1 = manager.GetThumbnailAsync(key, false, cancellationTokenSource1.Token);
			var task2 = manager.GetThumbnailAsync(key, false, cancellationTokenSource2.Token);
			Assert.That(await WaitForConditionAsync(() => provider.RunningCount == 1, 5000), Is.True, "Job should be started.");

			// cancel by one of callers, the job continues
			cancellationTokenSource1.Cancel();
			try
			{
				await task1;
				Assert.Fail("Cancelled caller should get cancellation.");
			}
			catch (OperationCanceledException)
			{ }
			Assert.That(provider.LatestCancellationToken.IsCancellationRequested, Is.False, "Job should not be cancelled while another caller is waiting.");

			// cancel by the last caller, the job is cancelled
			cancellationTokenSource2.Cancel();
			try
			{
				await task2;
				Assert.Fail("Cancelled caller should get cancellation.");
			}
			catch (OperationCanceledException)
			{ }
			Assert.That(provider.LatestCancellationToken.IsCancellationRequested, Is.True, "Job should be cancelled after all callers have cancelled.");
			Assert.That(await WaitForConditionAsync(() => provider.RunningCount == 0, 5000), Is.True, "Job should be stopped.");
		});
	}


	/// <summary>
	/// Test for running at most <see cref="ThumbnailManager.MaxConcurrency"/> jobs at a time.
	/// </summary>
	[Test]
	public void ConcurrencyTest()
	{
		this.TestOnApplicationThread(async () =>
		{
			// start getting thumbnails of 5 files
			var provider = new FakeProvider("Provider", false, _ => CreateResult(8, 6)) { Gate = new() };
			var manager = this.CreateManager(provider);
			var tasks = Enumerable.Range(0, 5).Select(i => manager.GetThumbnailAsync(CreateKey(i), false, CancellationToken.None)).ToArray();
			Assert.That(await WaitForConditionAsync(() => provider.RunningCount == ThumbnailManager.MaxConcurrency, 5000), Is.True, "Jobs should be started.");
			await Task.Delay(200, CancellationToken.None);
			Assert.That(provider.RunningCount, Is.EqualTo(ThumbnailManager.MaxConcurrency), "Jobs should not run over the limit.");

			// complete all jobs
			provider.Gate.SetResult();
			Assert.That(await WaitForTaskAsync(Task.WhenAll(tasks), 5000), Is.True, "All jobs should be completed.");
			Assert.That(provider.MaxConcurrency, Is.LessThanOrEqualTo(ThumbnailManager.MaxConcurrency), "Jobs should not run over the limit.");
			Assert.That(provider.CallCount, Is.EqualTo(5), "Provider should be called for each file.");
		});
	}


	/// <summary>
	/// Test for asking the providers in order.
	/// </summary>
	[Test]
	public void ProviderOrderTest()
	{
		this.TestOnApplicationThread(async () =>
		{
			// get thumbnail and size of image from different providers
			var failingProvider = new FakeProvider("Failing", false, _ => null);
			var thumbnailProvider = new FakeProvider("Thumbnail", false, _ => CreateResult(200, 100));
			var imageSizeProvider = new FakeProvider("ImageSize", true, _ => CreateResult(8, 6, new PixelSize(800, 600)));
			var manager = this.CreateManager(failingProvider, thumbnailProvider, imageSizeProvider);
			var result = await manager.GetThumbnailAsync(CreateKey(0), true, CancellationToken.None);
			Assert.That(result.Thumbnail?.PixelSize, Is.EqualTo(new PixelSize(64, 32)), "Thumbnail should be taken from the first provider which gives one and scaled down.");
			Assert.That(result.ImageSize, Is.EqualTo(new PixelSize(800, 600)), "Size of image should be taken from the provider which gives it.");
			Assert.That(result.IsImageSizeLoaded, Is.True, "Size of image should be loaded.");
			Assert.That((failingProvider.CallCount, thumbnailProvider.CallCount, imageSizeProvider.CallCount), Is.EqualTo((1, 1, 1)), "Each provider should be called once.");

			// provider of size of image is skipped when the size is not needed
			result = await manager.GetThumbnailAsync(CreateKey(1), false, CancellationToken.None);
			Assert.That(result.Thumbnail, Is.Not.Null, "Thumbnail should be got.");
			Assert.That(result.IsImageSizeLoaded, Is.False, "Size of image should not be loaded.");
			Assert.That(imageSizeProvider.CallCount, Is.EqualTo(1), "Provider of size of image should not be called.");

			// size of image is loaded later when it is needed
			result = await manager.GetThumbnailAsync(CreateKey(1), true, CancellationToken.None);
			Assert.That(result.ImageSize, Is.EqualTo(new PixelSize(800, 600)), "Size of image should be loaded later.");
			Assert.That(thumbnailProvider.CallCount, Is.EqualTo(2), "Thumbnail should not be got again.");
		});
	}


	/// <summary>
	/// Test for skipping the providers which parse the file.
	/// </summary>
	[Test]
	public void SkippingFileParsingTest()
	{
		this.TestOnApplicationThread(async () =>
		{
			// get thumbnail without parsing file
			var parsingProvider = new FakeProvider("Parsing", true, _ => CreateResult(8, 6, new PixelSize(80, 60))) { IsFileParsed = true };
			var failingProvider = new FakeProvider("Failing", false, _ => null);
			var manager = this.CreateManager(parsingProvider, failingProvider);
			var key = CreateKey(0);
			var result = await manager.GetThumbnailAsync(key, false, true, CancellationToken.None);
			Assert.That(result.Thumbnail, Is.Null, "No thumbnail should be got without the provider which parses file.");
			Assert.That(parsingProvider.CallCount, Is.Zero, "Provider which parses file should be skipped.");
			Assert.That(failingProvider.CallCount, Is.EqualTo(1), "Other provider should be called.");
			Assert.That(manager.TryGetCachedThumbnail(key, false, out _), Is.False, "Result without thumbnail should not be kept when providers are skipped.");

			// get thumbnail with parsing file
			result = await manager.GetThumbnailAsync(key, false, CancellationToken.None);
			Assert.That(result.Thumbnail, Is.Not.Null, "Thumbnail should be got by the provider which parses file.");
			Assert.That(parsingProvider.CallCount, Is.EqualTo(1), "Provider which parses file should be called.");
		});
	}


	/// <summary>
	/// Test for sharing the job between callers of the same thumbnail.
	/// </summary>
	[Test]
	public void SharedJobTest()
	{
		this.TestOnApplicationThread(async () =>
		{
			// start getting the same thumbnail by 2 callers
			var provider = new FakeProvider("Provider", false, _ => CreateResult(8, 6)) { Gate = new() };
			var manager = this.CreateManager(provider);
			var key = CreateKey(0);
			var task1 = manager.GetThumbnailAsync(key, false, CancellationToken.None);
			var task2 = manager.GetThumbnailAsync(key, false, CancellationToken.None);

			// complete job
			provider.Gate.SetResult();
			Assert.That(await WaitForTaskAsync(Task.WhenAll(task1, task2), 5000), Is.True, "Job should be completed.");
			Assert.That(provider.CallCount, Is.EqualTo(1), "Provider should be called once.");
			Assert.That((await task1).Thumbnail, Is.SameAs((await task2).Thumbnail), "Callers should get the same thumbnail.");
		});
	}
}
