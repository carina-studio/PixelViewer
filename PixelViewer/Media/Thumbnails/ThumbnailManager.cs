//#define SIMULATE_THUMBNAIL_DISK_CACHE_MISS
//#define SIMULATE_THUMBNAIL_MEMORY_CACHE_MISS

using Avalonia.Media.Imaging;
using CarinaStudio;
using CarinaStudio.Collections;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Carina.PixelViewer.Media.Thumbnails;

/// <summary>
/// Manager of getting and caching thumbnails of files, which is shared by all callers.
/// </summary>
/// <remarks>
/// Thumbnails are taken from the cache first, then from the providers in order until one of them gives a thumbnail. Jobs of getting thumbnails
/// run at most <see cref="MaxConcurrency"/> at a time, the newest first, and callers which ask for the same thumbnail share the same job. A job
/// is cancelled when all of its callers have cancelled.
/// </remarks>
class ThumbnailManager
{
	/// <summary>
	/// Maximum number of jobs running at the same time.
	/// </summary>
	public const int MaxConcurrency = 2;


	// Job of getting thumbnail.
	class Job(ThumbnailKey key, bool isImageSizeNeeded, bool isFileParsingSkipped)
	{
		public CancellationTokenSource CancellationTokenSource { get; } = new();
		public TaskCompletionSource<ThumbnailResult> CompletionSource { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
		public bool IsFileParsingSkipped { get; set; } = isFileParsingSkipped;
		public bool IsImageSizeNeeded { get; set; } = isImageSizeNeeded;
		public bool IsStarted { get; set; }
		public ThumbnailKey Key { get; } = key;
		public int WaiterCount { get; set; }
	}


	// Static fields.
	static volatile ThumbnailManager? defaultInstance;
	static readonly Lock defaultInstanceLock = new();


	// Fields.
	readonly Dictionary<ThumbnailKey, Job> jobs = new();
	readonly Lock jobsLock = new();
	readonly ILogger logger;
	readonly List<Job> pendingJobs = [];
	readonly IList<IThumbnailProvider> providers;
	int runningJobCount;


	/// <summary>
	/// Initialize new <see cref="ThumbnailManager"/> instance.
	/// </summary>
	/// <param name="providers">Providers of thumbnails, in the order to be asked.</param>
	/// <param name="cache">Cache of thumbnails.</param>
	/// <param name="logger">Logger.</param>
	/// <remarks>The constructor is for testing with given providers and cache, the application uses <see cref="Default"/>.</remarks>
	internal ThumbnailManager(IList<IThumbnailProvider> providers, ThumbnailCache cache, ILogger logger)
	{
		this.Cache = cache;
		this.logger = logger;
		this.providers = [ ..providers ];
	}


	/// <summary>
	/// Get cache of thumbnails.
	/// </summary>
	public ThumbnailCache Cache { get; }


	// Cancel given job, the lock of jobs must be held.
	void CancelJob(Job job)
	{
		if (job.IsStarted)
		{
			job.CancellationTokenSource.Cancel();
			return;
		}
		this.pendingJobs.Remove(job);
		this.jobs.Remove(job.Key);
		job.CancellationTokenSource.Dispose();
		job.CompletionSource.TrySetCanceled();
	}


	// Create the default instance for the application.
	static ThumbnailManager CreateDefault()
	{
		// select providers
		var app = Application.Current;
		var providers = new List<IThumbnailProvider>();
		
		if (OperatingSystem.IsMacOS())
			providers.Add(new MacOSImageIOThumbnailProvider());
		else if (OperatingSystem.IsWindows())
			providers.Add(new WindowsShellThumbnailProvider());
		else if (OperatingSystem.IsLinux())
			providers.Add(new LinuxFreedesktopThumbnailProvider());
		providers.Add(new EmbeddedThumbnailProvider(app));
		providers.Add(new DecodingThumbnailProvider());

		// create instance
		var logger = app.LoggerFactory.CreateLogger(nameof(ThumbnailManager));
		var cache = new ThumbnailCache(Path.Combine(app.RootPrivateDirectoryPath, "Thumbnails"), ThumbnailCache.DefaultMaxDiskSize, ThumbnailCache.DefaultMaxMemoryCount, logger);
		return new ThumbnailManager(providers, cache, logger);
	}


	/// <summary>
	/// Get default instance for the application.
	/// </summary>
	public static ThumbnailManager Default
	{
		get
		{
			if (defaultInstance is not null)
				return defaultInstance;
			lock (defaultInstanceLock)
			{
				// ReSharper disable once NonAtomicCompoundOperator
				defaultInstance ??= CreateDefault();
				return defaultInstance;
			}
		}
	}


	/// <summary>
	/// Get thumbnail of a file.
	/// </summary>
	/// <param name="key">Key of thumbnail.</param>
	/// <param name="isImageSizeNeeded">Whether the size of image is needed or not.</param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>Task of getting thumbnail.</returns>
	public Task<ThumbnailResult> GetThumbnailAsync(ThumbnailKey key, bool isImageSizeNeeded, CancellationToken cancellationToken) =>
		this.GetThumbnailAsync(key, isImageSizeNeeded, false, cancellationToken);


	/// <summary>
	/// Get thumbnail of a file.
	/// </summary>
	/// <param name="key">Key of thumbnail.</param>
	/// <param name="isImageSizeNeeded">Whether the size of image is needed or not.</param>
	/// <param name="isFileParsingSkipped">Whether to skip the providers which parse the file in the same way as opening it, because the file has just been parsed.</param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>Task of getting thumbnail.</returns>
	/// <remarks>A result without thumbnail is not kept in the cache when the providers which parse the file are skipped, because one of them may still give a thumbnail.</remarks>
	public async Task<ThumbnailResult> GetThumbnailAsync(ThumbnailKey key, bool isImageSizeNeeded, bool isFileParsingSkipped, CancellationToken cancellationToken)
	{
		// use thumbnail in memory
#if !SIMULATE_THUMBNAIL_MEMORY_CACHE_MISS
		if (this.TryGetCachedThumbnail(key, isImageSizeNeeded, out var cachedResult))
			return cachedResult.AsNonNull();
#endif
		cancellationToken.ThrowIfCancellationRequested();

		// join or create job
		Job? job;
		lock (this.jobsLock)
		{
			if (this.jobs.TryGetValue(key, out job))
			{
				if (!job.IsStarted)
				{
					job.IsImageSizeNeeded |= isImageSizeNeeded;
					job.IsFileParsingSkipped &= isFileParsingSkipped;
				}
			}
			else
			{
				job = new(key, isImageSizeNeeded, isFileParsingSkipped);
				this.jobs[key] = job;
				this.pendingJobs.Add(job);
			}
			++job.WaiterCount;
			this.StartJobs();
		}

		// wait for job
		ThumbnailResult result;
		try
		{
			result = await job.CompletionSource.Task.WaitAsync(cancellationToken);
		}
		finally
		{
			lock (this.jobsLock)
			{
				--job.WaiterCount;
				if (job.WaiterCount == 0 && !job.CompletionSource.Task.IsCompleted)
					this.CancelJob(job);
			}
		}

		// load size of image which was not needed by the job when it started, or the thumbnail which the skipped providers may give
		if ((isImageSizeNeeded && !result.IsImageSizeLoaded)
		    || (!isFileParsingSkipped && job.IsFileParsingSkipped && result.Thumbnail is null))
		{
			return await this.GetThumbnailAsync(key, isImageSizeNeeded, isFileParsingSkipped, cancellationToken);
		}
		return result;
	}


	// Get thumbnail from the cache or the providers.
	async Task<ThumbnailResult> GetThumbnailCoreAsync(ThumbnailKey key, bool isImageSizeNeeded, bool isFileParsingSkipped, CancellationToken cancellationToken)
	{
		// use thumbnail in memory or on disk
		ThumbnailResult? cachedResult = null;
#if !SIMULATE_THUMBNAIL_MEMORY_CACHE_MISS
		this.Cache.TryGetFromMemory(key, out cachedResult);
#endif
#if !SIMULATE_THUMBNAIL_DISK_CACHE_MISS
		cachedResult ??= this.Cache.LoadFromDisk(key);
#endif
		if (cachedResult is not null && (!isImageSizeNeeded || cachedResult.IsImageSizeLoaded))
			return cachedResult;
		cancellationToken.ThrowIfCancellationRequested();

		// get from providers
		var maxPixelSize = key.Size.MaxPixelSize;
		var isThumbnailNeeded = cachedResult is null;
		var thumbnail = cachedResult?.Thumbnail;
		var imageSize = cachedResult?.ImageSize;
		var isImageSizeLoaded = cachedResult?.IsImageSizeLoaded ?? false;
		foreach (var provider in this.providers)
		{
			// check whether the provider is needed or not
			if (isFileParsingSkipped && provider.IsFileParsed)
				continue;
			var isImageSizeNeededFromProvider = isImageSizeNeeded && !isImageSizeLoaded && provider.IsImageSizeProvided;
			if (!isThumbnailNeeded && !isImageSizeNeededFromProvider)
				continue;

			// get thumbnail
			ThumbnailResult? result;
			try
			{
				result = await provider.GetThumbnailAsync(key.FilePath, maxPixelSize, isImageSizeNeededFromProvider, cancellationToken);
			}
			catch (Exception ex) when (ex is not OperationCanceledException)
			{
				this.logger.LogWarning(ex, "Get thumbnail by {provider}: '{filePath}' [internal_error]", provider.Name, key.FilePath);
				continue;
			}
			cancellationToken.ThrowIfCancellationRequested();
			if (result is null)
				continue;

			// take result
			if (isThumbnailNeeded && result.Thumbnail is not null)
			{
				thumbnail = ScaleDown(result.Thumbnail, maxPixelSize);
				isThumbnailNeeded = false;
				this.logger.LogTrace("Get thumbnail by {provider}: '{filePath}' [ok]", provider.Name, key.FilePath);
			}
			else
				result.Thumbnail?.Dispose();
			if (isImageSizeNeededFromProvider && result.IsImageSizeLoaded)
			{
				imageSize = result.ImageSize;
				isImageSizeLoaded = true;
			}
		}

		// keep in cache
		if (isImageSizeNeeded)
			isImageSizeLoaded = true;
		var thumbnailResult = new ThumbnailResult(thumbnail, imageSize, isImageSizeLoaded);
		if (thumbnail is not null || !isFileParsingSkipped)
			this.Cache.Store(key, thumbnailResult);
		return thumbnailResult;
	}


	// Run given job.
	async Task RunJobAsync(Job job)
	{
		// get thumbnail
		ThumbnailResult? result = null;
		try
		{
			result = await this.GetThumbnailCoreAsync(job.Key, job.IsImageSizeNeeded, job.IsFileParsingSkipped, job.CancellationTokenSource.Token);
		}
		catch (OperationCanceledException)
		{
			this.logger.LogTrace("Get thumbnail: '{filePath}' [cancelled]", job.Key.FilePath);
		}
		catch (Exception ex)
		{
			this.logger.LogError(ex, "Get thumbnail: '{filePath}' [internal_error]", job.Key.FilePath);
			result = new(null, null, job.IsImageSizeNeeded);
		}

		// complete job
		lock (this.jobsLock)
		{
			this.jobs.Remove(job.Key);
			--this.runningJobCount;
			this.StartJobs();
		}
		if (result is not null)
			job.CompletionSource.TrySetResult(result);
		else
			job.CompletionSource.TrySetCanceled();
		job.CancellationTokenSource.Dispose();
	}


	// Scale down given thumbnail, and dispose it if a new one is created.
	static Bitmap ScaleDown(Bitmap thumbnail, int maxPixelSize)
	{
		var scaledThumbnail = ThumbnailBitmaps.ScaleDown(thumbnail, maxPixelSize);
		if (!ReferenceEquals(scaledThumbnail, thumbnail))
			thumbnail.Dispose();
		return scaledThumbnail;
	}


	// Start pending jobs, newest first, the lock of jobs must be held.
	void StartJobs()
	{
		while (this.runningJobCount < MaxConcurrency && this.pendingJobs.IsNotEmpty())
		{
			var job = this.pendingJobs[^1];
			this.pendingJobs.RemoveAt(this.pendingJobs.Count - 1);
			job.IsStarted = true;
			++this.runningJobCount;
			_ = Task.Run(() => this.RunJobAsync(job), CancellationToken.None);
		}
	}


	/// <summary>
	/// Try getting thumbnail from memory without loading it.
	/// </summary>
	/// <param name="key">Key of thumbnail.</param>
	/// <param name="isImageSizeNeeded">Whether the size of image is needed or not.</param>
	/// <param name="result">Thumbnail.</param>
	/// <returns>True if the thumbnail, and the size of image if needed, are in memory.</returns>
	public bool TryGetCachedThumbnail(ThumbnailKey key, bool isImageSizeNeeded, out ThumbnailResult? result)
	{
		if (this.Cache.TryGetFromMemory(key, out result) && result is not null && (!isImageSizeNeeded || result.IsImageSizeLoaded))
			return true;
		result = null;
		return false;
	}
}
