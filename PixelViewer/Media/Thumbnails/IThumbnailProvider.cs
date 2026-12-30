using System.Threading;
using System.Threading.Tasks;

namespace Carina.PixelViewer.Media.Thumbnails;

/// <summary>
/// Provider of thumbnails of files.
/// </summary>
interface IThumbnailProvider
{
	/// <summary>
	/// Get thumbnail of a file.
	/// </summary>
	/// <param name="filePath">Full path of the file.</param>
	/// <param name="maxPixelSize">Maximum width and height of thumbnail in pixels, a larger thumbnail is scaled down by the caller.</param>
	/// <param name="isImageSizeNeeded">Whether the size of image is needed or not.</param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>Task of getting thumbnail, the result is null if the provider is unable to handle the file.</returns>
	/// <remarks>The thumbnail is in the orientation the image is shown after opening the file.</remarks>
	Task<ThumbnailResult?> GetThumbnailAsync(string filePath, int maxPixelSize, bool isImageSizeNeeded, CancellationToken cancellationToken);


	/// <summary>
	/// Check whether the provider parses the file in the same way as opening it or not.
	/// </summary>
	bool IsFileParsed { get; }


	/// <summary>
	/// Check whether the provider is able to provide the size of image or not.
	/// </summary>
	bool IsImageSizeProvided { get; }


	/// <summary>
	/// Get name of the provider.
	/// </summary>
	string Name { get; }
}
