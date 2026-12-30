using Avalonia;
using Avalonia.Media.Imaging;
using System;
using System.ComponentModel;

namespace Carina.PixelViewer.ViewModels;

/// <summary>
/// Information of a file listed by <see cref="DirectoryFileListViewModel"/>.
/// </summary>
interface IFileInfo : INotifyPropertyChanged
{
	/// <summary>
	/// Get dimension of image as it is shown after opening the file, or null if it is not known.
	/// </summary>
	/// <remarks>The dimension is loaded when it is read while a handler of <see cref="INotifyPropertyChanged.PropertyChanged"/> is attached, so it is null until the change is notified.</remarks>
	PixelSize? Dimension { get; }


	/// <summary>
	/// Check whether the file is opened by the session or not.
	/// </summary>
	bool IsOpened { get; }


	/// <summary>
	/// Get local time of last modification of the file.
	/// </summary>
	DateTime LastModifiedTime { get; }


	/// <summary>
	/// Get name of the file, including its extension.
	/// </summary>
	string Name { get; }


	/// <summary>
	/// Get full path of the file.
	/// </summary>
	string Path { get; }


	/// <summary>
	/// Get size of the file in bytes.
	/// </summary>
	long Size { get; }


	/// <summary>
	/// Get thumbnail of the file, or null if it is not available.
	/// </summary>
	/// <remarks>The thumbnail is loaded when it is read while a handler of <see cref="INotifyPropertyChanged.PropertyChanged"/> is attached, and loading is cancelled when the last handler is removed. It is kept by the cache rather than by the file, so it may become null again after nobody refers to it.</remarks>
	Bitmap? Thumbnail { get; }
}
