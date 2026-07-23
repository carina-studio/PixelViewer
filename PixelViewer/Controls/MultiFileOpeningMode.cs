namespace Carina.PixelViewer.Controls;

/// <summary>
/// Mode of opening multiple files.
/// </summary>
enum MultiFileOpeningMode
{
	/// <summary>
	/// Open each file in a tab of the current window.
	/// </summary>
	InCurrentWindow,
	/// <summary>
	/// Open all files as a single frame sequence.
	/// </summary>
	FrameSequence,
	/// <summary>
	/// Open each file in a separate window.
	/// </summary>
	InSeparateWindows,
	/// <summary>
	/// Open all files as a single side-by-side comparison.
	/// </summary>
	CompareImages,
}
