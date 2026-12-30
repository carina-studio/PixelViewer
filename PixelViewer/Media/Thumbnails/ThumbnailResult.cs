using Avalonia;
using Avalonia.Media.Imaging;

namespace Carina.PixelViewer.Media.Thumbnails;

/// <summary>
/// Result of getting thumbnail of a file.
/// </summary>
/// <param name="Thumbnail">Thumbnail, or null if no thumbnail is available.</param>
/// <param name="ImageSize">Size of image as it is shown after opening the file, or null if it is unknown.</param>
/// <param name="IsImageSizeLoaded">Whether loading the size of image has been attempted or not.</param>
record ThumbnailResult(Bitmap? Thumbnail, PixelSize? ImageSize, bool IsImageSizeLoaded);
