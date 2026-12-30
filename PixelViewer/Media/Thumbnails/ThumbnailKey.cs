namespace Carina.PixelViewer.Media.Thumbnails;

/// <summary>
/// Key which identifies a thumbnail of a file in a specific state.
/// </summary>
/// <param name="FilePath">Full path of the file.</param>
/// <param name="FileSize">Size of the file in bytes.</param>
/// <param name="LastModifiedTimeTicks">Ticks of time of last modification of the file in UTC.</param>
/// <param name="Size">Size of thumbnail.</param>
readonly record struct ThumbnailKey(string FilePath, long FileSize, long LastModifiedTimeTicks, ThumbnailSize Size);
