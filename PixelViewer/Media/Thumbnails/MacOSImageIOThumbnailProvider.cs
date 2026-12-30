using Avalonia;
using Avalonia.Media.Imaging;
using CarinaStudio.MacOS.ImageIO;
using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;

namespace Carina.PixelViewer.Media.Thumbnails;

/// <summary>
/// <see cref="IThumbnailProvider"/> based-on ImageIO of macOS, which uses the thumbnail embedded in the file when it is large enough, or decodes the image otherwise.
/// </summary>
[SupportedOSPlatform("macos")]
class MacOSImageIOThumbnailProvider : IThumbnailProvider
{
	// Rectangle of CoreGraphics.
	[StructLayout(LayoutKind.Sequential)]
	struct CGRect(double x, double y, double width, double height)
	{
		public double X = x;
		public double Y = y;
		public double Width = width;
		public double Height = height;
	}


	// Native symbols resolved from the frameworks.
	class NativeSymbols
	{
		public IntPtr BooleanTrue { get; init; }
		public IntPtr ColorSpaceSrgb { get; init; }
		public IntPtr CreateThumbnailFromImageAlways { get; init; }
		public IntPtr CreateThumbnailFromImageIfAbsent { get; init; }
		public IntPtr CreateThumbnailWithTransform { get; init; }
		public IntPtr DictionaryKeyCallBacks { get; init; }
		public IntPtr DictionaryValueCallBacks { get; init; }
		public IntPtr ThumbnailMaxPixelSize { get; init; }
	}


	// Constants.
	const string CoreFoundationLib = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
	const string CoreGraphicsLib = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
	const string ImageIOLib = "/System/Library/Frameworks/ImageIO.framework/ImageIO";
	const uint kCGBitmapByteOrder32Little = 2 << 12;
	const uint kCGImageAlphaPremultipliedFirst = 2;
	const int kCFNumberIntType = 9;
	const int MaxEmbeddedThumbnailSize = 160;


	// Static fields.
	static readonly Lazy<NativeSymbols> nativeSymbols = new(LoadNativeSymbols);


	// Native functions.
	[DllImport(CoreFoundationLib)]
	static extern IntPtr CFDictionaryCreate(IntPtr allocator, IntPtr[] keys, IntPtr[] values, nint numValues, IntPtr keyCallBacks, IntPtr valueCallBacks);
	[DllImport(CoreFoundationLib)]
	static extern IntPtr CFNumberCreate(IntPtr allocator, int theType, ref int valuePtr);
	[DllImport(CoreFoundationLib)]
	static extern void CFRelease(IntPtr cf);
	[DllImport(CoreGraphicsLib)]
	static extern IntPtr CGBitmapContextCreate(IntPtr data, nuint width, nuint height, nuint bitsPerComponent, nuint bytesPerRow, IntPtr space, uint bitmapInfo);
	[DllImport(CoreGraphicsLib)]
	static extern IntPtr CGColorSpaceCreateWithName(IntPtr name);
	[DllImport(CoreGraphicsLib)]
	static extern void CGColorSpaceRelease(IntPtr space);
	[DllImport(CoreGraphicsLib)]
	static extern void CGContextDrawImage(IntPtr c, CGRect rect, IntPtr image);
	[DllImport(CoreGraphicsLib)]
	static extern void CGContextRelease(IntPtr c);
	[DllImport(CoreGraphicsLib)]
	static extern nuint CGImageGetHeight(IntPtr image);
	[DllImport(CoreGraphicsLib)]
	static extern nuint CGImageGetWidth(IntPtr image);
	[DllImport(CoreGraphicsLib)]
	static extern void CGImageRelease(IntPtr image);
	[DllImport(ImageIOLib)]
	static extern IntPtr CGImageSourceCreateThumbnailAtIndex(IntPtr isrc, nint index, IntPtr options);


	// Create options of creating thumbnail.
	static IntPtr CreateThumbnailOptions(NativeSymbols symbols, int maxPixelSize)
	{
		var number = CFNumberCreate(IntPtr.Zero, kCFNumberIntType, ref maxPixelSize);
		try
		{
			// an embedded thumbnail is usually smaller than a large thumbnail, the image is decoded instead of scaling it up
			var creationKey = maxPixelSize > MaxEmbeddedThumbnailSize ? symbols.CreateThumbnailFromImageAlways : symbols.CreateThumbnailFromImageIfAbsent;
			IntPtr[] keys = [ creationKey, symbols.CreateThumbnailWithTransform, symbols.ThumbnailMaxPixelSize ];
			IntPtr[] values = [ symbols.BooleanTrue, symbols.BooleanTrue, number ];
			return CFDictionaryCreate(IntPtr.Zero, keys, values, keys.Length, symbols.DictionaryKeyCallBacks, symbols.DictionaryValueCallBacks);
		}
		finally
		{
			CFRelease(number);
		}
	}


	// Draw given image into a new bitmap in BGRA32 with premultiplied alpha in sRGB.
	static Bitmap DrawImage(NativeSymbols symbols, IntPtr image)
	{
		// create bitmap
		var width = (int)CGImageGetWidth(image);
		var height = (int)CGImageGetHeight(image);
		if (width <= 0 || height <= 0)
			throw new ArgumentException("Invalid size of thumbnail.");
		var bitmap = ThumbnailBitmaps.CreateBgra32(new PixelSize(width, height));

		// draw image
		try
		{
			using var framebuffer = bitmap.Lock();
			var colorSpace = CGColorSpaceCreateWithName(symbols.ColorSpaceSrgb);
			if (colorSpace == IntPtr.Zero)
				throw new InvalidOperationException("Unable to create color space.");
			try
			{
				var context = CGBitmapContextCreate(framebuffer.Address, (nuint)width, (nuint)height, 8, (nuint)framebuffer.RowBytes, colorSpace, kCGImageAlphaPremultipliedFirst | kCGBitmapByteOrder32Little);
				if (context == IntPtr.Zero)
					throw new InvalidOperationException("Unable to create bitmap context.");
				try
				{
					CGContextDrawImage(context, new CGRect(0, 0, width, height), image);
				}
				finally
				{
					CGContextRelease(context);
				}
			}
			finally
			{
				CGColorSpaceRelease(colorSpace);
			}
			return bitmap;
		}
		catch
		{
			bitmap.Dispose();
			throw;
		}
	}


	/// <inheritdoc/>
	public Task<ThumbnailResult?> GetThumbnailAsync(string filePath, int maxPixelSize, bool isImageSizeNeeded, CancellationToken cancellationToken) => Task.Run(() =>
	{
		// open file
		var symbols = nativeSymbols.Value;
		CGImageSource imageSource;
		try
		{
			imageSource = CGImageSource.FromFile(filePath);
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			return null;
		}

		// create thumbnail
		using (imageSource)
		{
			if (imageSource.ImageCount <= 0)
				return null;
			cancellationToken.ThrowIfCancellationRequested();
			var options = CreateThumbnailOptions(symbols, maxPixelSize);
			IntPtr image;
			try
			{
				image = CGImageSourceCreateThumbnailAtIndex(imageSource.Handle, imageSource.PrimaryImageIndex, options);
			}
			finally
			{
				CFRelease(options);
			}
			if (image == IntPtr.Zero)
				return null;
			try
			{
				cancellationToken.ThrowIfCancellationRequested();
				return new ThumbnailResult(DrawImage(symbols, image), null, false);
			}
			finally
			{
				CGImageRelease(image);
			}
		}
	}, cancellationToken);


	/// <inheritdoc/>
	public bool IsFileParsed => false;


	/// <inheritdoc/>
	public bool IsImageSizeProvided => false;


	// Load native symbols from the frameworks.
	static NativeSymbols LoadNativeSymbols()
	{
		var coreFoundation = NativeLibrary.Load(CoreFoundationLib);
		var coreGraphics = NativeLibrary.Load(CoreGraphicsLib);
		var imageIO = NativeLibrary.Load(ImageIOLib);
		return new()
		{
			BooleanTrue = ReadExportedPointer(coreFoundation, "kCFBooleanTrue"),
			ColorSpaceSrgb = ReadExportedPointer(coreGraphics, "kCGColorSpaceSRGB"),
			CreateThumbnailFromImageAlways = ReadExportedPointer(imageIO, "kCGImageSourceCreateThumbnailFromImageAlways"),
			CreateThumbnailFromImageIfAbsent = ReadExportedPointer(imageIO, "kCGImageSourceCreateThumbnailFromImageIfAbsent"),
			CreateThumbnailWithTransform = ReadExportedPointer(imageIO, "kCGImageSourceCreateThumbnailWithTransform"),
			DictionaryKeyCallBacks = NativeLibrary.GetExport(coreFoundation, "kCFTypeDictionaryKeyCallBacks"),
			DictionaryValueCallBacks = NativeLibrary.GetExport(coreFoundation, "kCFTypeDictionaryValueCallBacks"),
			ThumbnailMaxPixelSize = ReadExportedPointer(imageIO, "kCGImageSourceThumbnailMaxPixelSize"),
		};
	}


	/// <inheritdoc/>
	public string Name => "ImageIO";


	// Read the pointer stored in the exported variable.
	static IntPtr ReadExportedPointer(IntPtr library, string name) =>
		Marshal.ReadIntPtr(NativeLibrary.GetExport(library, name));
}
