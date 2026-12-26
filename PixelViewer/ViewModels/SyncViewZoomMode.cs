namespace Carina.PixelViewer.ViewModels;

/// <summary>
/// Mode of matching the zoom of images in Sync View.
/// </summary>
enum SyncViewZoomMode
{
	/// <summary>
	/// Show the images at the same visual size, so that they cover the same area of the screen.
	/// </summary>
	VisualSize,
	/// <summary>
	/// Show the pixels of the images at the same size.
	/// </summary>
	PixelSize,
}
