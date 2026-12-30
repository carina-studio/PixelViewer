using System;

namespace Carina.PixelViewer.Media.Thumbnails;

/// <summary>
/// Size of thumbnail.
/// </summary>
enum ThumbnailSize
{
	/// <summary>
	/// Default size, at most 256 pixels.
	/// </summary>
	Default,
	/// <summary>
	/// Micro size, at most 64 pixels.
	/// </summary>
	Micro,
	/// <summary>
	/// Small size, at most 128 pixels.
	/// </summary>
	Small,
}


/// <summary>
/// Extensions for <see cref="ThumbnailSize"/>.
/// </summary>
static class ThumbnailSizeExtensions
{
	extension(ThumbnailSize size)
	{
		/// <summary>
		/// Get maximum width and height of thumbnail in pixels.
		/// </summary>
		public int MaxPixelSize => size switch
		{
			ThumbnailSize.Default => 256,
			ThumbnailSize.Micro => 64,
			ThumbnailSize.Small => 128,
			_ => throw new ArgumentOutOfRangeException(nameof(size)),
		};
	}
}
