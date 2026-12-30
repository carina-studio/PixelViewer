using Avalonia;
using Avalonia.Media.Imaging;
using Carina.PixelViewer.Media.FileFormatParsers;
using CarinaStudio;
using CarinaStudio.Threading;
using System.Threading;
using System.Threading.Tasks;

namespace Carina.PixelViewer.Media.Thumbnails;

/// <summary>
/// <see cref="IThumbnailProvider"/> which parses the file by <see cref="FileFormatParsers.FileFormatParsers"/>, the same way as opening it, to take the
/// thumbnail embedded in the file and the size of image.
/// </summary>
/// <param name="app">Application.</param>
class EmbeddedThumbnailProvider(IApplication app) : IThumbnailProvider
{
	// Static fields.
	internal static int ActiveParsingCount;


	/// <inheritdoc/>
	public async Task<ThumbnailResult?> GetThumbnailAsync(string filePath, int maxPixelSize, bool isImageSizeNeeded, CancellationToken cancellationToken)
	{
		// parse file on the application thread, which the profile must be disposed on
		var (thumbnail, rotation, flipX, flipY, imageSize) = await app.SynchronizationContext.SendAsync(async () =>
		{
			// count parsing on the application thread
			Interlocked.Increment(ref ActiveParsingCount);
			try
			{
				// parse
				using var source = new FileImageDataSource(app, filePath);
				var profile = await FileFormatParsers.FileFormatParsers.ParseImageRenderingProfileAsync(source, cancellationToken);
				if (profile is null)
					return ((Bitmap?)null, 0, false, false, (PixelSize?)null);

				// take thumbnail and size of image
				try
				{
					// select size of image as it is shown, the source insets are cut before rotating
					PixelSize? imageSize = null;
					var rotation = ThumbnailBitmaps.NormalizeRotation(profile.Orientation);
					var insets = profile.SourceInsets;
					var width = profile.Width - insets.Left - insets.Right;
					var height = profile.Height - insets.Top - insets.Bottom;
					if (width > 0 && height > 0)
						imageSize = rotation % 180 == 0 ? new PixelSize(width, height) : new PixelSize(height, width);

					// take thumbnail, which is attached to the profile shown in the orientation of the thumbnail
					return (profile.Thumbnail, profile.Orientation, profile.FlipX, profile.FlipY, imageSize);
				}
				finally
				{
					profile.Dispose();
				}
			}
			finally
			{
				Interlocked.Decrement(ref ActiveParsingCount);
			}
		}, cancellationToken);
		cancellationToken.ThrowIfCancellationRequested();

		// rotate thumbnail as the image is shown
		if (thumbnail is not null)
		{
			var transformedThumbnail = await Task.Run(() => ThumbnailBitmaps.Transform(thumbnail, rotation, flipX, flipY), cancellationToken);
			if (!ReferenceEquals(transformedThumbnail, thumbnail))
				thumbnail.Dispose();
			thumbnail = transformedThumbnail;
		}
		return new(thumbnail, imageSize, true);
	}


	/// <inheritdoc/>
	public bool IsFileParsed => true;


	/// <inheritdoc/>
	public bool IsImageSizeProvided => true;


	/// <inheritdoc/>
	public string Name => "Embedded";
}
