//#define SKIP_MAPPING_EMBEDDED_COLOR_SPACE_TO_BUILT_IN

using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Carina.PixelViewer.Media;
using Carina.PixelViewer.Media.Demosaicing;
using Carina.PixelViewer.Media.ImageEncoders;
using Carina.PixelViewer.Media.ImageFilters;
using Carina.PixelViewer.Media.ImageRenderers;
using Carina.PixelViewer.Media.Profiles;
using Carina.PixelViewer.Media.Thumbnails;
using CarinaStudio;
using CarinaStudio.Animation;
using CarinaStudio.AppSuite;
using CarinaStudio.Collections;
using CarinaStudio.Configuration;
using CarinaStudio.IO;
using CarinaStudio.Threading;
using CarinaStudio.Windows.Input;
using CarinaStudio.ViewModels;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;

namespace Carina.PixelViewer.ViewModels;

/// <summary>
/// A session of rendering and displaying image.
/// </summary>
class Session : ViewModel<IAppSuiteApplication>
{
	// Activation token.
	class ActivationToken(Session session) : IDisposable
	{
		// Dispose.
		public void Dispose() => session.Deactivate(this);
	}

	// Frame of image.
	class ImageFrame : BaseDisposable
	{
		// Fields.
		readonly long dataSize;
		bool isTransferred;
		readonly IDisposable memoryUsageToken;
		readonly Session session;

		// Constructor
		ImageFrame(Session session, IDisposable memoryUsageToken, BitmapBuffer bitmapBuffer, long dataSize, long frameNumber)
		{
			this.BitmapBuffer = bitmapBuffer;
			this.dataSize = dataSize;
			this.FrameNumber = frameNumber;
			this.memoryUsageToken = memoryUsageToken;
			this.session = session;
		}
		ImageFrame(Session session, IDisposable memoryUsageToken, ImageFrame source)
        {
			this.BitmapBuffer = source.BitmapBuffer.Share();
			this.dataSize = source.dataSize;
			this.FrameNumber = source.FrameNumber;
			this.IsColorLinear = source.IsColorLinear;
			this.memoryUsageToken = memoryUsageToken;
			this.session = session;
			this.SourceRegion = source.SourceRegion;
		}

		public static ImageFrame Allocate(Session session, long frameNumber, BitmapFormat format, ColorSpace colorSpace, int width, int height)
		{
			var renderedImageDataSize = ((long)width * height * format.GetByteSize()); // no need to reserve for Avalonia bitmap
			var memoryUsageToken = session.RequestRenderedImageMemoryUsage(renderedImageDataSize);
			if (memoryUsageToken is null)
			{
				session.Logger.LogError("Unable to request memory usage for image frame");
				throw new OutOfMemoryException();
			}
			try
			{
				var bitmapBuffer = new BitmapBuffer(format, colorSpace, width, height);
				return new ImageFrame(session, memoryUsageToken, bitmapBuffer, renderedImageDataSize, frameNumber);
			}
			catch
			{
				memoryUsageToken.Dispose();
				throw;
			}
		}

		// Bitmap buffer.
		public readonly BitmapBuffer BitmapBuffer;

		// Dispose.
		protected override void Dispose(bool disposing)
		{
			this.BitmapBuffer.Dispose();
			if (this.session.CheckAccess())
				this.memoryUsageToken.Dispose();
			else
				this.session.SynchronizationContext.Post(this.memoryUsageToken.Dispose);
		}

		// Frame number.
		public readonly long FrameNumber;

		// Histograms.
		public BitmapHistograms? Histograms { get; set; }

		// Image renderer to render this frame.
		public IImageRenderer? ImageRenderer { get; set; }

		// Whether colors of this frame are linear no matter what the color space of its buffer is.
		public bool IsColorLinear { get; set; }

		// Plane options.
		public IList<ImagePlaneOptions>? PlaneOptions { get; set; }

		// Rendering options.
		public ImageRenderingOptions RenderingOptions { get; set; }

		// Rendering result.
		public ImageRenderingResult RenderingResult { get; set; } = new();

		// Share the bitmap buffer of the region of source image to be shown, the rows of which keep the row stride of the frame.
		public IBitmapBuffer ShareSourceRegion() => this.SourceRegion is { } region
			? this.BitmapBuffer.Clip(region)
			: this.BitmapBuffer.Share();

		// Region of source image to be shown after taking in the insets of source, or Null if the whole image is shown.
		public PixelRect? SourceRegion { get; set; }

		// Transfer resource ownership.
		// ReSharper disable once UnusedMember.Local
		public ImageFrame? Transfer(Session session)
		{
			// check state
			this.session.VerifyAccess();
			if (this.isTransferred)
				throw new InvalidOperationException();

			// update state
			this.isTransferred = true;

			// release memory usage
			this.memoryUsageToken.Dispose();

            // request memory usage
            var memoryUsageToken = session.RequestRenderedImageMemoryUsage(this.dataSize);
			if (memoryUsageToken is null)
			{
				this.session.Logger.LogError("Failed to transfer image frame to {session}", session);
				return null;
			}

			// transfer
			return new ImageFrame(session, memoryUsageToken, this);
        }
    }


	/// <summary>
	/// Data for image saving completed event.
	/// </summary>
	public class ImageSavingCompletedEventArgs : EventArgs
	{
		/// <summary>
		/// Initialize new <see cref="ImageSavingCompletedEventArgs"/> instance.
		/// </summary>
		/// <param name="fileName">File name to save image to.</param>
		/// <param name="succeeded">Whether image saving is succeeded or not.</param>
		public ImageSavingCompletedEventArgs(string fileName, bool succeeded)
		{
			this.FileName = fileName;
			this.IsSucceeded = succeeded;
		}
		
		/// <summary>
		/// File name to save image to.
		/// </summary>
		public string FileName { get; }
		
		/// <summary>
		/// Whether image saving is succeeded or not.
		/// </summary>
		public bool IsSucceeded { get; }
	}


	/// <summary>
	/// Parameters of saving image.
	/// </summary>
	public struct ImageSavingParams
    {
		/// <summary>
		/// Image encoder.
		/// </summary>
		public IImageEncoder? Encoder { get; set; }


		/// <summary>
		/// File name.
		/// </summary>
		public string? FileName { get; set; }


		/// <summary>
		/// Image encoding options.
		/// </summary>
		public ImageEncodingOptions Options { get; set; }
    }


	// Token of memory usage of rendered image.
	class RenderedImageMemoryUsageToken(Session session, long dataSize) : IDisposable
	{
		// Fields.
		public readonly long DataSize = dataSize;
		bool isDisposed;

		// Dispose.
		public void Dispose()
		{
			if (this.isDisposed)
				return;
			this.isDisposed = true;
			session.ReleaseRenderedImageMemoryUsage(this);
		}
	}


	/// <summary>
	/// Parameters of opening a source file.
	/// </summary>
	public class SourceFileParam
	{
		/// <summary>
		/// Name of the file.
		/// </summary>
		public required string FileName { get; init; }
	}


	/// <summary>
	/// Parameters of opening multiple source files as a single frame sequence.
	/// </summary>
	public class SourceFilesParam
	{
		/// <summary>
		/// Names of the files, one per frame.
		/// </summary>
		public required IList<string> FileNames { get; init; }
	}


	// Buffer for a demosaicing algorithm to keep its own intermediate result. The content is meaningless outside a single demosaicing, only the allocation is kept so that a burst of renderings reuses it instead of allocating a large array again and again.
	class WorkingBuffer : BaseDisposable
	{
		// Fields.
		readonly NativeMemoryManager memoryManager;
		readonly IDisposable memoryUsageToken;
		readonly Session session;

		// Constructor.
		WorkingBuffer(Session session, IDisposable memoryUsageToken, NativeMemoryManager memoryManager)
		{
			this.memoryManager = memoryManager;
			this.memoryUsageToken = memoryUsageToken;
			this.session = session;
		}

		// Allocate.
		public static WorkingBuffer Allocate(Session session, int size)
		{
			var memoryUsageToken = session.RequestRenderedImageMemoryUsage(size);
			if (memoryUsageToken is null)
			{
				session.Logger.LogError("Unable to request memory usage for working buffer of demosaicing");
				throw new OutOfMemoryException();
			}
			try
			{
				return new WorkingBuffer(session, memoryUsageToken, new NativeMemoryManager(size));
			}
			catch
			{
				memoryUsageToken.Dispose();
				throw;
			}
		}

		// Buffer to be used by the algorithm.
		public Memory<byte> Buffer => this.memoryManager.Memory;

		/// <inheritdoc/>
		protected override void Dispose(bool disposing)
		{
			// free buffer
			((IDisposable)this.memoryManager).Dispose();

			// release memory usage
			if (this.session.CheckAccess())
				this.memoryUsageToken.Dispose();
			else
				this.session.SynchronizationContext.Post(this.memoryUsageToken.Dispose);
		}
	}


	/// <summary>
	/// Maximum width of panel of histograms in pixels.
	/// </summary>
	public const double MaxHistogramsPanelSize = 400;
	/// <summary>
	/// Maximum scaling ratio of rendered image.
	/// </summary>
	public const double MaxRenderedImageScale = 20.0;
	/// <summary>
	/// Maximum size of panel of rendering parameters in pixels.
	/// </summary>
	public const double MaxRenderingParametersPanelSize = 400;
	/// <summary>
	/// Minimum width of panel of histograms in pixels.
	/// </summary>
	public const double MinHistogramsPanelSize = 150;
	/// <summary>
	/// Minimum scaling ratio of rendered image.
	/// </summary>
	public const double MinRenderedImageScale = 0.1;
	/// <summary>
	/// Minimum size of panel of rendering parameters in pixels.
	/// </summary>
	public const double MinRenderingParametersPanelSize = 200;


	/// <summary>
	/// Property of <see cref="ApplyLensShading"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> ApplyLensShadingProp = ObservableProperty.Register<Session, bool>(nameof(ApplyLensShading), true);
	/// <summary>
	/// Property of <see cref="ApplyToneCurve"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> ApplyToneCurveProp = ObservableProperty.Register<Session, bool>(nameof(ApplyToneCurve), true);
	/// <summary>
	/// Property of <see cref="AreAdjustableBlackWhiteLevels1"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> AreAdjustableBlackWhiteLevels1Prop = ObservableProperty.Register<Session, bool>(nameof(AreAdjustableBlackWhiteLevels1));
	/// <summary>
	/// Property of <see cref="AreAdjustableBlackWhiteLevels2"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> AreAdjustableBlackWhiteLevels2Prop = ObservableProperty.Register<Session, bool>(nameof(AreAdjustableBlackWhiteLevels2));
	/// <summary>
	/// Property of <see cref="AreAdjustableBlackWhiteLevels3"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> AreAdjustableBlackWhiteLevels3Prop = ObservableProperty.Register<Session, bool>(nameof(AreAdjustableBlackWhiteLevels3));
	/// <summary>
	/// Property of <see cref="BaseExposure"/>.
	/// </summary>
	public static readonly ObservableProperty<double> BaseExposureProp = ObservableProperty.Register<Session, double>(nameof(BaseExposure), 0, coerce: (_, it) => ImageRenderingOptions.CoerceBaseExposure(it));
	/// <summary>
	/// Property of <see cref="BayerPattern"/>.
	/// </summary>
	public static readonly ObservableProperty<BayerPattern> BayerPatternProp = ObservableProperty.Register<Session, BayerPattern>(nameof(BayerPattern));
	/// <summary>
	/// Property of <see cref="BlueColorAdjustment"/>.
	/// </summary>
	public static readonly ObservableProperty<double> BlueColorAdjustmentProp = ObservableProperty.Register<Session, double>(nameof(BlueColorAdjustment), 0, validate: double.IsFinite);
	/// <summary>
	/// Property of <see cref="BlueColorGain"/>.
	/// </summary>
	public static readonly ObservableProperty<double> BlueColorGainProp = ObservableProperty.Register<Session, double>(nameof(BlueColorGain), 1.0, coerce: (_, it) => ImageRenderingOptions.GetValidRgbGain(it));
	/// <summary>
	/// Property of <see cref="BrightnessAdjustment"/>.
	/// </summary>
	public static readonly ObservableProperty<double> BrightnessAdjustmentProp = ObservableProperty.Register<Session, double>(nameof(BrightnessAdjustment), 0, validate: double.IsFinite);
	/// <summary>
	/// Property of <see cref="ByteOrdering"/>.
	/// </summary>
	public static readonly ObservableProperty<ByteOrdering> ByteOrderingProp = ObservableProperty.Register<Session, ByteOrdering>(nameof(ByteOrdering), ByteOrdering.BigEndian);
	/// <summary>
	/// Property of <see cref="ColorSpace"/>.
	/// </summary>
	public static readonly ObservableProperty<ColorSpace> ColorSpaceProp = ObservableProperty.Register<Session, ColorSpace>(nameof(ColorSpace), ColorSpace.Default);
	/// <summary>
	/// Property of <see cref="Compression"/>.
	/// </summary>
	public static readonly ObservableProperty<ImageDataCompression> CompressionProp = ObservableProperty.Register<Session, ImageDataCompression>(nameof(Compression), ImageDataCompression.None);
	/// <summary>
	/// Property of <see cref="ContrastAdjustment"/>.
	/// </summary>
	public static readonly ObservableProperty<double> ContrastAdjustmentProp = ObservableProperty.Register<Session, double>(nameof(ContrastAdjustment), 0, validate: double.IsFinite);
	/// <summary>
	/// Property of <see cref="CustomTitle"/>.
	/// </summary>
	public static readonly ObservableProperty<string?> CustomTitleProp = ObservableProperty.Register<Session, string?>(nameof(CustomTitle));
	/// <summary>
	/// Property of <see cref="DataOffset"/>.
	/// </summary>
	public static readonly ObservableProperty<long> DataOffsetProp = ObservableProperty.Register<Session, long>(nameof(DataOffset), 0L);
	/// <summary>
	/// Property of <see cref="DemosaicingAlgorithm"/>.
	/// </summary>
	public static readonly ObservableProperty<DemosaicingAlgorithm> DemosaicingAlgorithmProp = ObservableProperty.Register<Session, DemosaicingAlgorithm>(nameof(DemosaicingAlgorithm), Media.Demosaicing.DemosaicingAlgorithms.Default, coerce: (session, it) => it.IsBayerPatternSupported(session.BayerPattern) ? it : session.SelectDefaultDemosaicingAlgorithm(session.BayerPattern));
	/// <summary>
	/// Property of <see cref="FinalImageSize"/>.
	/// </summary>
	public static readonly ObservableProperty<PixelSize> FinalImageSizeProp = ObservableProperty.Register<Session, PixelSize>(nameof(FinalImageSize));
	/// <summary>
	/// Property of <see cref="FitImageToViewport"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> FitImageToViewportProp = ObservableProperty.Register<Session, bool>(nameof(FitImageToViewport), true);
	/// <summary>
	/// Property of <see cref="FrameCount"/>.
	/// </summary>
	public static readonly ObservableProperty<long> FrameCountProp = ObservableProperty.Register<Session, long>(nameof(FrameCount), 0);
	/// <summary>
	/// Property of <see cref="FrameNumber"/>.
	/// </summary>
	public static readonly ObservableProperty<long> FrameNumberProp = ObservableProperty.Register<Session, long>(nameof(FrameNumber), 0);
	/// <summary>
	/// Property of <see cref="FramePaddingSize"/>.
	/// </summary>
	public static readonly ObservableProperty<long> FramePaddingSizeProp = ObservableProperty.Register<Session, long>(nameof(FramePaddingSize), 0L);
	/// <summary>
	/// Property of <see cref="FramePlaybackRate"/>.
	/// </summary>
	public static readonly ObservableProperty<int> FramePlaybackRateProp = ObservableProperty.Register<Session, int>(nameof(FramePlaybackRate), 30, coerce: (_, it) => Math.Max(MinFramePlaybackRate, Math.Min(MaxFramePlaybackRate, it)));
	/// <summary>
	/// Property of <see cref="GreenColorAdjustment"/>.
	/// </summary>
	public static readonly ObservableProperty<double> GreenColorAdjustmentProp = ObservableProperty.Register<Session, double>(nameof(GreenColorAdjustment), 0, validate: double.IsFinite);
	/// <summary>
	/// Property of <see cref="GreenColorGain"/>.
	/// </summary>
	public static readonly ObservableProperty<double> GreenColorGainProp = ObservableProperty.Register<Session, double>(nameof(GreenColorGain), 1.0, coerce: (_, it) => ImageRenderingOptions.GetValidRgbGain(it));
	/// <summary>
	/// Property of <see cref="HasBrightnessAdjustment"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> HasBrightnessAdjustmentProp = ObservableProperty.Register<Session, bool>(nameof(HasBrightnessAdjustment));
	/// <summary>
	/// Property of <see cref="HasColorAdjustment"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> HasColorAdjustmentProp = ObservableProperty.Register<Session, bool>(nameof(HasColorAdjustment));
	/// <summary>
	/// Property of <see cref="HasColorTables"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> HasColorTablesProp = ObservableProperty.Register<Session, bool>(nameof(HasColorTables));
	/// <summary>
	/// Property of <see cref="HasContrastAdjustment"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> HasContrastAdjustmentProp = ObservableProperty.Register<Session, bool>(nameof(HasContrastAdjustment));
	/// <summary>
	/// Property of <see cref="HasHighlightAdjustment"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> HasHighlightAdjustmentProp = ObservableProperty.Register<Session, bool>(nameof(HasHighlightAdjustment));
	/// <summary>
	/// Property of <see cref="HasHistograms"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> HasHistogramsProp = ObservableProperty.Register<Session, bool>(nameof(HasHistograms));
	/// <summary>
	/// Property of <see cref="HasImagePlane1"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> HasImagePlane1Prop = ObservableProperty.Register<Session, bool>(nameof(HasImagePlane1), true);
	/// <summary>
	/// Property of <see cref="HasImagePlane2"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> HasImagePlane2Prop = ObservableProperty.Register<Session, bool>(nameof(HasImagePlane2));
	/// <summary>
	/// Property of <see cref="HasImagePlane3"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> HasImagePlane3Prop = ObservableProperty.Register<Session, bool>(nameof(HasImagePlane3));
	/// <summary>
	/// Property of <see cref="HasLensShading"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> HasLensShadingProp = ObservableProperty.Register<Session, bool>(nameof(HasLensShading));
	/// <summary>
	/// Property of <see cref="HasMultipleByteOrderings"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> HasMultipleByteOrderingsProp = ObservableProperty.Register<Session, bool>(nameof(HasMultipleByteOrderings));
	/// <summary>
	/// Property of <see cref="HasMultipleFrames"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> HasMultipleFramesProp = ObservableProperty.Register<Session, bool>(nameof(HasMultipleFrames));
	/// <summary>
	/// Property of <see cref="HasQuarterSizeRenderedImage"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> HasQuarterSizeRenderedImageProp = ObservableProperty.Register<Session, bool>(nameof(HasQuarterSizeRenderedImage));
	/// <summary>
	/// Property of <see cref="HasRenderedImage"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> HasRenderedImageProp = ObservableProperty.Register<Session, bool>(nameof(HasRenderedImage));
	/// <summary>
	/// Property of <see cref="HasRenderingError"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> HasRenderingErrorProp = ObservableProperty.Register<Session, bool>(nameof(HasRenderingError));
	/// <summary>
	/// Property of <see cref="HasRgbGain"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> HasRgbGainProp = ObservableProperty.Register<Session, bool>(nameof(HasRgbGain));
	/// <summary>
	/// Property of <see cref="HasSaturationAdjustment"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> HasSaturationAdjustmentProp = ObservableProperty.Register<Session, bool>(nameof(HasSaturationAdjustment));
	/// <summary>
	/// Property of <see cref="HasSelectedRenderedImagePixel"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> HasSelectedRenderedImagePixelProp = ObservableProperty.Register<Session, bool>(nameof(HasSelectedRenderedImagePixel));
	/// <summary>
	/// Property of <see cref="HasShadowAdjustment"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> HasShadowAdjustmentProp = ObservableProperty.Register<Session, bool>(nameof(HasShadowAdjustment));
	/// <summary>
	/// Property of <see cref="HasSourceDataSize"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> HasSourceDataSizeProp = ObservableProperty.Register<Session, bool>(nameof(HasSourceDataSize));
	/// <summary>
	/// Property of <see cref="HasTintAdjustment"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> HasTintAdjustmentProp = ObservableProperty.Register<Session, bool>(nameof(HasTintAdjustment));
	/// <summary>
	/// Property of <see cref="HasToneCurve"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> HasToneCurveProp = ObservableProperty.Register<Session, bool>(nameof(HasToneCurve));
	/// <summary>
	/// Property of <see cref="HasVibranceAdjustment"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> HasVibranceAdjustmentProp = ObservableProperty.Register<Session, bool>(nameof(HasVibranceAdjustment));
	/// <summary>
	/// Property of <see cref="HasWarmthAdjustment"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> HasWarmthAdjustmentProp = ObservableProperty.Register<Session, bool>(nameof(HasWarmthAdjustment));
	/// <summary>
	/// Property of <see cref="HighlightAdjustment"/>.
	/// </summary>
	public static readonly ObservableProperty<double> HighlightAdjustmentProp = ObservableProperty.Register<Session, double>(nameof(HighlightAdjustment), 0, validate: double.IsFinite);
	/// <summary>
	/// Property of <see cref="HistogramsPanelSize"/>.
	/// </summary>
	public static readonly ObservableProperty<double> HistogramsPanelSizeProp = ObservableProperty.Register<Session, double>(nameof(HistogramsPanelSize), 240,
		coerce: (_, it) =>
		{
			if (it >= MaxHistogramsPanelSize)
				return MaxHistogramsPanelSize;
			if (it <= MinHistogramsPanelSize)
				return MinHistogramsPanelSize;
			return it;
		},
		validate: double.IsFinite);
	/// <summary>
	/// Property of <see cref="Histograms"/>.
	/// </summary>
	public static readonly ObservableProperty<BitmapHistograms?> HistogramsProp = ObservableProperty.Register<Session, BitmapHistograms?>(nameof(Histograms));
	/// <summary>
	/// Property of <see cref="ImageDisplayRotation"/>.
	/// </summary>
	public static readonly ObservableProperty<double> ImageDisplayRotationProp = ObservableProperty.Register<Session, double>(nameof(ImageDisplayRotation));
	/// <summary>
	/// Property of <see cref="ImageDisplayScale"/>.
	/// </summary>
	public static readonly ObservableProperty<double> ImageDisplayScaleProp = ObservableProperty.Register<Session, double>(nameof(ImageDisplayScale), double.NaN);
	/// <summary>
	/// Property of <see cref="ImageDisplaySize"/>.
	/// </summary>
	public static readonly ObservableProperty<Size> ImageDisplaySizeProp = ObservableProperty.Register<Session, Size>(nameof(ImageDisplaySize));
	/// <summary>
	/// Property of <see cref="ImageHeight"/>.
	/// </summary>
	public static readonly ObservableProperty<int> ImageHeightProp = ObservableProperty.Register<Session, int>(nameof(ImageHeight), 1, coerce: (_, it) => Math.Max(1, it));
	/// <summary>
	/// Property of <see cref="ImagePlaneCount"/>.
	/// </summary>
	public static readonly ObservableProperty<int> ImagePlaneCountProp = ObservableProperty.Register<Session, int>(nameof(ImagePlaneCount), 1);
	/// <summary>
	/// Property of <see cref="ImageViewportCenter"/>.
	/// </summary>
	public static readonly ObservableProperty<Vector?> ImageViewportCenterProp = ObservableProperty.Register<Session, Vector?>(nameof(ImageViewportCenter), coerce: (session, it) =>
	{
		if (it is not { } center || session.FitImageToViewport || !double.IsFinite(center.X) || !double.IsFinite(center.Y))
			return null;
		return new Vector(Math.Clamp(center.X, 0, 1), Math.Clamp(center.Y, 0, 1));
	});
	/// <summary>
	/// Property of <see cref="ImageViewportSize"/>.
	/// </summary>
	public static readonly ObservableProperty<Size> ImageViewportSizeProp = ObservableProperty.Register<Session, Size>(nameof(ImageViewportSize));
	/// <summary>
	/// Property of <see cref="ImageRenderer"/>.
	/// </summary>
	public static readonly ObservableProperty<IImageRenderer?> ImageRendererProp = ObservableProperty.Register<Session, IImageRenderer?>(nameof(ImageRenderer));
	/// <summary>
	/// Property of <see cref="ImageWidth"/>.
	/// </summary>
	public static readonly ObservableProperty<int> ImageWidthProp = ObservableProperty.Register<Session, int>(nameof(ImageWidth), 1, coerce: (_, it) => Math.Max(1, it));
	/// <summary>
	/// Property of <see cref="InsufficientMemoryForRenderedImage"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> InsufficientMemoryForRenderedImageProp = ObservableProperty.Register<Session, bool>(nameof(InsufficientMemoryForRenderedImage));
	/// <summary>
	/// Property of <see cref="IsActivated"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsActivatedProp = ObservableProperty.Register<Session, bool>(nameof(IsActivated));
	/// <summary>
	/// Property of <see cref="IsAdjustableEffectiveBits1"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsAdjustableEffectiveBits1Prop = ObservableProperty.Register<Session, bool>(nameof(IsAdjustableEffectiveBits1));
	/// <summary>
	/// Property of <see cref="IsAdjustableEffectiveBits2"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsAdjustableEffectiveBits2Prop = ObservableProperty.Register<Session, bool>(nameof(IsAdjustableEffectiveBits2));
	/// <summary>
	/// Property of <see cref="IsAdjustableEffectiveBits3"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsAdjustableEffectiveBits3Prop = ObservableProperty.Register<Session, bool>(nameof(IsAdjustableEffectiveBits3));
	/// <summary>
	/// Property of <see cref="IsAdjustablePixelStride1"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsAdjustablePixelStride1Prop = ObservableProperty.Register<Session, bool>(nameof(IsAdjustablePixelStride1));
	/// <summary>
	/// Property of <see cref="IsAdjustablePixelStride2"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsAdjustablePixelStride2Prop = ObservableProperty.Register<Session, bool>(nameof(IsAdjustablePixelStride2));
	/// <summary>
	/// Property of <see cref="IsAdjustablePixelStride3"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsAdjustablePixelStride3Prop = ObservableProperty.Register<Session, bool>(nameof(IsAdjustablePixelStride3));
	/// <summary>
	/// Property of <see cref="IsAlphaChannelAvailable"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsAlphaChannelAvailableProp = ObservableProperty.Register<Session, bool>(nameof(IsAlphaChannelAvailable));
	/// <summary>
	/// Property of <see cref="IsBaseExposureSupported"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsBaseExposureSupportedProp = ObservableProperty.Register<Session, bool>(nameof(IsBaseExposureSupported));
	/// <summary>
	/// Property of <see cref="IsBayerPatternSupported"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsBayerPatternSupportedProp = ObservableProperty.Register<Session, bool>(nameof(IsBayerPatternSupported));
	/// <summary>
	/// Property of <see cref="IsBrightnessAdjustmentSupported"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsBrightnessAdjustmentSupportedProp = ObservableProperty.Register<Session, bool>(nameof(IsBrightnessAdjustmentSupported));
	/// <summary>
	/// Property of <see cref="IsColorAdjustmentSupported"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsColorAdjustmentSupportedProp = ObservableProperty.Register<Session, bool>(nameof(IsColorAdjustmentSupported));
	/// <summary>
	/// Property of <see cref="IsColorSpaceManagementEnabled"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsColorSpaceManagementEnabledProp = ObservableProperty.Register<Session, bool>(nameof(IsColorSpaceManagementEnabled));
	/// <summary>
	/// Property of <see cref="IsCompressedImageFormat"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsCompressedImageFormatProp = ObservableProperty.Register<Session, bool>(nameof(IsCompressedImageFormat));
	/// <summary>
	/// Property of <see cref="IsCompressionSupported"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsCompressionSupportedProp = ObservableProperty.Register<Session, bool>(nameof(IsCompressionSupported));
	/// <summary>
	/// Property of <see cref="IsContrastAdjustmentSupported"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsContrastAdjustmentSupportedProp = ObservableProperty.Register<Session, bool>(nameof(IsContrastAdjustmentSupported));
	/// <summary>
	/// Property of <see cref="IsConvertingColorSpace"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsConvertingColorSpaceProp = ObservableProperty.Register<Session, bool>(nameof(IsConvertingColorSpace));
	/// <summary>
	/// Property of <see cref="IsDemosaicingSupported"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsDemosaicingSupportedProp = ObservableProperty.Register<Session, bool>(nameof(IsDemosaicingSupported));
	/// <summary>
	/// Property of <see cref="IsFilteringRenderedImage"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsFilteringRenderedImageProp = ObservableProperty.Register<Session, bool>(nameof(IsFilteringRenderedImage));
	/// <summary>
	/// Property of <see cref="IsFilteringRenderedImageNeeded"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsFilteringRenderedImageNeededProp = ObservableProperty.Register<Session, bool>(nameof(IsFilteringRenderedImageNeeded));
	/// <summary>
	/// Property of <see cref="IsFilterPanelVisible"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsFilterPanelVisibleProp = ObservableProperty.Register<Session, bool>(nameof(IsFilterPanelVisible));
	/// <summary>
	/// Property of <see cref="IsGrayscaleFilterEnabled"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsGrayscaleFilterEnabledProp = ObservableProperty.Register<Session, bool>(nameof(IsGrayscaleFilterEnabled));
	/// <summary>
	/// Property of <see cref="IsGrayscaleFilterSupported"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsGrayscaleFilterSupportedProp = ObservableProperty.Register<Session, bool>(nameof(IsGrayscaleFilterSupported));
	/// <summary>
	/// Property of <see cref="IsHibernated"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsHibernatedProp = ObservableProperty.Register<Session, bool>(nameof(IsHibernated));
	/// <summary>
	/// Property of <see cref="IsHighlightAdjustmentSupported"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsHighlightAdjustmentSupportedProp = ObservableProperty.Register<Session, bool>(nameof(IsHighlightAdjustmentSupported));
	/// <summary>
	/// Property of <see cref="IsHistogramMeanMarkerVisible"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsHistogramMeanMarkerVisibleProp = ObservableProperty.Register<Session, bool>(nameof(IsHistogramMeanMarkerVisible), true);
	/// <summary>
	/// Property of <see cref="IsHistogramsVisible"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsHistogramsVisibleProp = ObservableProperty.Register<Session, bool>(nameof(IsHistogramsVisible));
	/// <summary>
	/// Property of <see cref="IsImageFlippedX"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsImageFlippedXProp = ObservableProperty.Register<Session, bool>(nameof(IsImageFlippedX));
	/// <summary>
	/// Property of <see cref="IsImageFlippedY"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsImageFlippedYProp = ObservableProperty.Register<Session, bool>(nameof(IsImageFlippedY));
	/// <summary>
	/// Property of <see cref="IsOpeningSource"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsOpeningSourceProp = ObservableProperty.Register<Session, bool>(nameof(IsOpeningSource));
	/// <summary>
	/// Property of <see cref="IsFramePlaybackLooping"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsFramePlaybackLoopingProp = ObservableProperty.Register<Session, bool>(nameof(IsFramePlaybackLooping), true);
	/// <summary>
	/// Property of <see cref="IsFramePlaybackRateUnlimited"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsFramePlaybackRateUnlimitedProp = ObservableProperty.Register<Session, bool>(nameof(IsFramePlaybackRateUnlimited));
	/// <summary>
	/// Property of <see cref="IsPlayingFrames"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsPlayingFramesProp = ObservableProperty.Register<Session, bool>(nameof(IsPlayingFrames));
	/// <summary>
	/// Property of <see cref="IsProcessingImage"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsProcessingImageProp = ObservableProperty.Register<Session, bool>(nameof(IsProcessingImage));
	/// <summary>
	/// Property of <see cref="IsProVersionActivated"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsProVersionActivatedProp = ObservableProperty.Register<Session, bool>(nameof(IsProVersionActivated));
	/// <summary>
	/// Property of <see cref="IsRenderingImage"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsRenderingImageProp = ObservableProperty.Register<Session, bool>(nameof(IsRenderingImage));
	/// <summary>
	/// Property of <see cref="IsRenderingParametersPanelVisible"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsRenderingParametersPanelVisibleProp = ObservableProperty.Register<Session, bool>(nameof(IsRenderingParametersPanelVisible), true);
	/// <summary>
	/// Property of <see cref="IsRgbGainSupported"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsRgbGainSupportedProp = ObservableProperty.Register<Session, bool>(nameof(IsRgbGainSupported));
	/// <summary>
	/// Property of <see cref="IsSaturationAdjustmentSupported"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsSaturationAdjustmentSupportedProp = ObservableProperty.Register<Session, bool>(nameof(IsSaturationAdjustmentSupported));
	/// <summary>
	/// Property of <see cref="IsSavingFilteredImage"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsSavingFilteredImageProp = ObservableProperty.Register<Session, bool>(nameof(IsSavingFilteredImage));
	/// <summary>
	/// Property of <see cref="IsSavingImage"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsSavingImageProp = ObservableProperty.Register<Session, bool>(nameof(IsSavingImage));
	/// <summary>
	/// Property of <see cref="IsSavingRenderedImage"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsSavingRenderedImageProp = ObservableProperty.Register<Session, bool>(nameof(IsSavingRenderedImage));
	/// <summary>
	/// Property of <see cref="IsShadowAdjustmentSupported"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsShadowAdjustmentSupportedProp = ObservableProperty.Register<Session, bool>(nameof(IsShadowAdjustmentSupported));
	/// <summary>
	/// Property of <see cref="IsSourceOpened"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsSourceOpenedProp = ObservableProperty.Register<Session, bool>(nameof(IsSourceOpened));
	/// <summary>
	/// Property of <see cref="IsSourceRestoredFromSavedState"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsSourceRestoredFromSavedStateProp = ObservableProperty.Register<Session, bool>(nameof(IsSourceRestoredFromSavedState));
	/// <summary>
	/// Property of <see cref="IsTileLayoutSupported"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsTileLayoutSupportedProp = ObservableProperty.Register<Session, bool>(nameof(IsTileLayoutSupported));
	/// <summary>
	/// Property of <see cref="IsVibranceAdjustmentSupported"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsVibranceAdjustmentSupportedProp = ObservableProperty.Register<Session, bool>(nameof(IsVibranceAdjustmentSupported));
	/// <summary>
	/// Property of <see cref="IsYuvToBgraConverterSupported"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsYuvToBgraConverterSupportedProp = ObservableProperty.Register<Session, bool>(nameof(IsYuvToBgraConverterSupported));
	/// <summary>
	/// Property of <see cref="IsZooming"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> IsZoomingProp = ObservableProperty.Register<Session, bool>(nameof(IsZooming));
	/// <summary>
	/// Property of <see cref="LuminanceHistogramGeometry"/>.
	/// </summary>
	public static readonly ObservableProperty<Geometry?> LuminanceHistogramGeometryProp = ObservableProperty.Register<Session, Geometry?>(nameof(LuminanceHistogramGeometry));
	/// <summary>
	/// Property of <see cref="Profile"/>.
	/// </summary>
	public static readonly ObservableProperty<ImageRenderingProfile> ProfileProp = ObservableProperty.Register<Session, ImageRenderingProfile>(nameof(Profile), ImageRenderingProfile.Default);
	/// <summary>
	/// Property of <see cref="QuarterSizeRenderedImage"/>.
	/// </summary>
	public static readonly ObservableProperty<Bitmap?> QuarterSizeRenderedImageProp = ObservableProperty.Register<Session, Bitmap?>(nameof(QuarterSizeRenderedImage));
	/// <summary>
	/// Property of <see cref="RedColorAdjustment"/>.
	/// </summary>
	public static readonly ObservableProperty<double> RedColorAdjustmentProp = ObservableProperty.Register<Session, double>(nameof(RedColorAdjustment), 0, validate: double.IsFinite);
	/// <summary>
	/// Property of <see cref="RedColorGain"/>.
	/// </summary>
	public static readonly ObservableProperty<double> RedColorGainProp = ObservableProperty.Register<Session, double>(nameof(RedColorGain), 1.0, coerce: (_, it) => ImageRenderingOptions.GetValidRgbGain(it));
	/// <summary>
	/// Property of <see cref="RenderedImage"/>.
	/// </summary>
	public static readonly ObservableProperty<Bitmap?> RenderedImageProp = ObservableProperty.Register<Session, Bitmap?>(nameof(RenderedImage));
	/// <summary>
	/// Property of <see cref="RenderedImagesMemoryUsage"/>.
	/// </summary>
	public static readonly ObservableProperty<long> RenderedImagesMemoryUsageProp = ObservableProperty.Register<Session, long>(nameof(RenderedImagesMemoryUsage));
	/// <summary>
	/// Property of <see cref="RenderedImageThumbnail"/>.
	/// </summary>
	public static readonly ObservableProperty<Bitmap?> RenderedImageThumbnailProp = ObservableProperty.Register<Session, Bitmap?>(nameof(RenderedImageThumbnail));
	/// <summary>
	/// Property of <see cref="RenderingParametersPanelSize"/>.
	/// </summary>
	public static readonly ObservableProperty<double> RenderingParametersPanelSizeProp = ObservableProperty.Register<Session, double>(nameof(RenderingParametersPanelSize), (MinRenderingParametersPanelSize + MaxRenderingParametersPanelSize) / 2, 
		coerce: (_, it) =>
		{
			if (it >= MaxRenderingParametersPanelSize)
				return MaxRenderingParametersPanelSize;
			if (it <= MinRenderingParametersPanelSize)
				return MinRenderingParametersPanelSize;
			return it;
		}, 
		validate: double.IsFinite);
	/// <summary>
	/// Property of <see cref="RequestedImageDisplayScale"/>.
	/// </summary>
	public static readonly ObservableProperty<double> RequestedImageDisplayScaleProp = ObservableProperty.Register<Session, double>(nameof(RequestedImageDisplayScale), 1.0,
		coerce: (_, it) =>
		{
			if (it < MinRenderedImageScale)
				return MinRenderedImageScale;
			if (it > MaxRenderedImageScale)
				return MaxRenderedImageScale;
			return it;
		},
		validate: double.IsFinite);
	/// <summary>
	/// Property of <see cref="SaturationAdjustment"/>.
	/// </summary>
	public static readonly ObservableProperty<double> SaturationAdjustmentProp = ObservableProperty.Register<Session, double>(nameof(SaturationAdjustment), 0, 
		coerce: (_, it) => 
		{
			if (it < -1)
				return -1;
			if (it > 1)
				return 1;
			return it;
		},
		validate: double.IsFinite);
	/// <summary>
	/// Property of <see cref="ScreenPixelDensity"/>.
	/// </summary>
	public static readonly ObservableProperty<double> ScreenPixelDensityProp = ObservableProperty.Register<Session, double>(nameof(ScreenPixelDensity), 1, 
		coerce: (_, it) => Math.Max(1, it),
		validate: double.IsFinite);
	/// <summary>
	/// Property of <see cref="SelectedRenderedImagePixelColor"/>.
	/// </summary>
	public static readonly ObservableProperty<Color64> SelectedRenderedImagePixelColorProp = ObservableProperty.Register<Session, Color64>(nameof(SelectedRenderedImagePixelColor));
	/// <summary>
	/// Property of <see cref="SelectedRenderedImagePixelLabColor"/>.
	/// </summary>
	public static readonly ObservableProperty<Tuple<double, double, double>> SelectedRenderedImagePixelLabColorProp = ObservableProperty.Register<Session, Tuple<double, double, double>>(nameof(SelectedRenderedImagePixelLabColor), new(0, 0, 0));
	/// <summary>
	/// Property of <see cref="SelectedRenderedImagePixelXyzColor"/>.
	/// </summary>
	public static readonly ObservableProperty<Tuple<double, double, double>> SelectedRenderedImagePixelXyzColorProp = ObservableProperty.Register<Session, Tuple<double, double, double>>(nameof(SelectedRenderedImagePixelXyzColor), new(0, 0, 0));
	/// <summary>
	/// Property of <see cref="SelectedRenderedImagePixelPositionX"/>.
	/// </summary>
	public static readonly ObservableProperty<int> SelectedRenderedImagePixelPositionXProp = ObservableProperty.Register<Session, int>(nameof(SelectedRenderedImagePixelPositionX), -1);
	/// <summary>
	/// Property of <see cref="SelectedRenderedImagePixelPositionY"/>.
	/// </summary>
	public static readonly ObservableProperty<int> SelectedRenderedImagePixelPositionYProp = ObservableProperty.Register<Session, int>(nameof(SelectedRenderedImagePixelPositionY), -1);
	/// <summary>
	/// Property of <see cref="ShadowAdjustment"/>.
	/// </summary>
	public static readonly ObservableProperty<double> ShadowAdjustmentProp = ObservableProperty.Register<Session, double>(nameof(ShadowAdjustment), 0, validate: double.IsFinite);
	/// <summary>
	/// Property of <see cref="ShowUnfilteredImage"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> ShowUnfilteredImageProp = ObservableProperty.Register<Session, bool>(nameof(ShowUnfilteredImage));
	/// <summary>
	/// Property of <see cref="SourceDataSize"/>.
	/// </summary>
	public static readonly ObservableProperty<long> SourceDataSizeProp = ObservableProperty.Register<Session, long>(nameof(SourceDataSize));
	/// <summary>
	/// Property of <see cref="SourceFileName"/>.
	/// </summary>
	public static readonly ObservableProperty<string?> SourceFileNameProp = ObservableProperty.Register<Session, string?>(nameof(SourceFileName));
	/// <summary>
	/// Property of <see cref="SourceSizeString"/>.
	/// </summary>
	public static readonly ObservableProperty<string?> SourceSizeStringProp = ObservableProperty.Register<Session, string?>(nameof(SourceSizeString));
	/// <summary>
	/// Property of <see cref="SourceImageEffectiveBits"/>.
	/// </summary>
	public static readonly ObservableProperty<int> SourceImageEffectiveBitsProp = ObservableProperty.Register<Session, int>(nameof(SourceImageEffectiveBits), 8);
	/// <summary>
	/// Property of <see cref="SourceInsets"/>.
	/// </summary>
	public static readonly ObservableProperty<PixelInsets> SourceInsetsProp = ObservableProperty.Register<Session, PixelInsets>(nameof(SourceInsets), PixelInsets.Empty);
	/// <summary>
	/// Property of <see cref="TileHeight"/>.
	/// </summary>
	public static readonly ObservableProperty<int> TileHeightProp = ObservableProperty.Register<Session, int>(nameof(TileHeight), 0, coerce: (_, it) => Math.Max(0, it));
	/// <summary>
	/// Property of <see cref="TileWidth"/>.
	/// </summary>
	public static readonly ObservableProperty<int> TileWidthProp = ObservableProperty.Register<Session, int>(nameof(TileWidth), 0, coerce: (_, it) => Math.Max(0, it));
	/// <summary>
	/// Property of <see cref="TintAdjustment"/>.
	/// </summary>
	public static readonly ObservableProperty<double> TintAdjustmentProp = ObservableProperty.Register<Session, double>(nameof(TintAdjustment), 0,
		coerce: (_, it) => Math.Clamp(it, -1, 1),
		validate: double.IsFinite);
	/// <summary>
	/// Property of <see cref="TotalRenderedImagesMemoryUsage"/>.
	/// </summary>
	public static readonly ObservableProperty<long> TotalRenderedImagesMemoryUsageProp = ObservableProperty.Register<Session, long>(nameof(TotalRenderedImagesMemoryUsage));
	/// <summary>
	/// Property of <see cref="UseLinearColorSpace"/>.
	/// </summary>
	public static readonly ObservableProperty<bool> UseLinearColorSpaceProp = ObservableProperty.Register<Session, bool>(nameof(UseLinearColorSpace), false);
	/// <summary>
	/// Property of <see cref="VibranceAdjustment"/>.
	/// </summary>
	public static readonly ObservableProperty<double> VibranceAdjustmentProp = ObservableProperty.Register<Session, double>(nameof(VibranceAdjustment), 0, 
		coerce: (_, it) => 
		{
			if (it < -1)
				return -1;
			if (it > 1)
				return 1;
			return it;
		},
		validate: double.IsFinite);
	/// <summary>
	/// Property of <see cref="WarmthAdjustment"/>.
	/// </summary>
	public static readonly ObservableProperty<double> WarmthAdjustmentProp = ObservableProperty.Register<Session, double>(nameof(WarmthAdjustment), 0,
		coerce: (_, it) => Math.Clamp(it, -1, 1),
		validate: double.IsFinite);
	/// <summary>
	/// Property of <see cref="YuvToBgraConverter"/>.
	/// </summary>
	public static readonly ObservableProperty<YuvToBgraConverter> YuvToBgraConverterProp = ObservableProperty.Register<Session, YuvToBgraConverter>(nameof(YuvToBgraConverter), YuvToBgraConverter.Default);


	// Constants.
	/// <summary>
	/// Maximum frame rate (frames per second) for frame sequence playback.
	/// </summary>
	public const int MaxFramePlaybackRate = 60;
	/// <summary>
	/// Minimum frame rate (frames per second) for frame sequence playback.
	/// </summary>
	public const int MinFramePlaybackRate = 1;
	const int FilterParamsSelectionSampleCount = 256 * 256;
	const int ImageReadyCheckingInterval = 50;
	const string IsColorSpaceEmbeddedStateKey = "IsColorSpaceEmbedded";
	const double MaxEmbeddedThumbnailAspectRatioDifference = 0.02;
	const double MinFilterParamValueDifference = 0.001;
	const int ReleaseCachedImagesDelay = 3000;
	const int RenderImageDelay = 500;
	const int RenderedImageThumbnailSize = 256;
	const string SourceFileNamesStateKey = "SourceFileNames";


	// Static fields.
	static readonly SettingKey<bool> IsInitFramePlaybackLooping = new("Session.IsInitFramePlaybackLooping", true);
	static readonly SettingKey<bool> IsInitFramePlaybackRateUnlimited = new("Session.IsInitFramePlaybackRateUnlimited", false);
	static readonly SettingKey<bool> IsInitHistogramMeanMarkerVisible = new("Session.IsInitHistogramMeanMarkerVisible", true);
	static readonly SettingKey<bool> IsInitHistogramsPanelVisible = new("Session.IsInitHistogramsPanelVisible", false);
	static readonly SettingKey<int> LatestFramePlaybackRate = new("Session.LatestFramePlaybackRate", FramePlaybackRateProp.DefaultValue);
	static readonly SettingKey<int> LatestHistogramsPanelSize = new("Session.LatestHistogramsPanelSize", (int)(HistogramsPanelSizeProp.DefaultValue + 0.5));
	static readonly SettingKey<int> LatestRenderingParamsPanelSize = new("Session.LatestRenderingParamsPanelSize", (int)(RenderingParametersPanelSizeProp.DefaultValue + 0.5));
	static readonly MutableObservableInt64 SharedRenderedImagesMemoryUsage = new();
	static readonly Func<double, double> ZoomingInterpolator = Interpolators.FastDeceleration;


	// Fields.
	readonly List<ActivationToken> activationTokens = new();
	ColorTable? alphaColorTable;
	IDisposable? avaQuarterSizeRenderedImageMemoryUsageToken;
	IDisposable? avaRenderedImageMemoryUsageToken;
	readonly uint[] blackLevels = new uint[ImageFormat.MaxPlaneCount];
	ColorTable? blueColorTable;
	WriteableBitmap? cachedAvaQuarterSizeRenderedImage;
	IDisposable? cachedAvaQuarterSizeRenderedImageMemoryUsageToken;
	WriteableBitmap? cachedAvaRenderedImage;
	IDisposable? cachedAvaRenderedImageMemoryUsageToken;
	readonly List<ImageFrame> cachedFilteredImageFrames = new(2);
	ImageFrame? cachedMosaicImageFrame;
	WorkingBuffer? cachedWorkingBuffer;
	readonly MutableObservableBoolean canApplyProfile = new();
	readonly MutableObservableBoolean canMoveToNextFrame = new();
	readonly MutableObservableBoolean canMoveToPreviousFrame = new();
	readonly MutableObservableBoolean canOpenSource = new(true);
	readonly MutableObservableBoolean canPlayFrames = new();
	readonly MutableObservableBoolean canResetBrightnessAdjustment = new();
	readonly MutableObservableBoolean canResetColorAdjustment = new();
	readonly MutableObservableBoolean canResetContrastAdjustment = new();
	readonly ForwardedObservableBoolean canResetFilters;
	readonly MutableObservableBoolean canResetHighlightAdjustment = new();
	readonly MutableObservableBoolean canResetSaturationAdjustment = new();
	readonly MutableObservableBoolean canResetShadowAdjustment = new();
	readonly MutableObservableBoolean canResetTintAdjustment = new();
	readonly MutableObservableBoolean canResetVibranceAdjustment = new();
	readonly MutableObservableBoolean canResetWarmthAdjustment = new();
	readonly MutableObservableBoolean canSaveAsNewProfile = new();
	readonly MutableObservableBoolean canSaveOrDeleteProfile = new();
	readonly MutableObservableBoolean canSaveFilteredImage = new();
	readonly MutableObservableBoolean canSaveRenderedImage = new();
	readonly MutableObservableBoolean canSelectFilterParams = new();
	readonly MutableObservableBoolean canSelectRgbGain = new();
	readonly MutableObservableBoolean canZoomIn = new();
	readonly MutableObservableBoolean canZoomOut = new();
	readonly MutableObservableBoolean canZoomTo = new();
	TaskCompletionSource? colorSpaceConversionCompletionSource;
	ImageFrame? colorSpaceConvertedImageFrame;
	readonly SortedObservableList<ColorSpace> colorSpaces = new((lhs, rhs) =>
	{
		if (lhs.IsEmbedded)
			return rhs.IsEmbedded ? string.CompareOrdinal(lhs.Name, rhs.Name) : -1;
		if (rhs.IsEmbedded)
			return 1;
		if (lhs.IsBuiltIn)
			return rhs.IsBuiltIn ? string.CompareOrdinal(lhs.Name, rhs.Name) : -1;
		if (rhs.IsBuiltIn)
			return 1;
		if (lhs.IsSystemDefined)
			return rhs.IsSystemDefined ? string.CompareOrdinal(lhs.Name, rhs.Name) : -1;
		if (rhs.IsSystemDefined)
			return 1;
		return string.CompareOrdinal(lhs.Name, rhs.Name);
	});
	int colorTableBitDepth;
	readonly ObservableList<DemosaicingAlgorithm> demosaicingAlgorithms = new();
	readonly int[] effectiveBits = new int[ImageFormat.MaxPlaneCount];
	readonly Observer<ColorSpace> effectiveScreenColorSpaceObserver;
	IDisposable? effectiveScreenColorSpaceObserverToken;
	CancellationTokenSource? fallbackThumbnailCancellationTokenSource;
	ImageRenderingProfile? fileFormatProfile;
	readonly ScheduledAction filterImageAction;
	ImageFrame? filteredImageFrame;
	double fitRenderedImageToViewportScale = double.NaN;
	double fitRenderedImageToViewportScaleSwapped = double.NaN;
	bool hasPendingImageRendering;
	IImageDataSource? frameImageDataSource;
	long framePlaybackBaseFrameNumber;
	double framePlaybackBaseTime;
	long framePlaybackNextFrameNumber;
	readonly Stopwatch framePlaybackStopwatch = new();
	ColorTable? greenColorTable;
	IImageDataSource? imageDataSource;
	CancellationTokenSource? imageFilteringCancellationTokenSource;
	TaskCompletionSource? imageFilteringCompletionSource;
	int imageFilteringRequestId;
	CancellationTokenSource? imageRenderingCancellationTokenSource;
	TaskCompletionSource? imageRenderingCompletionSource;
	int imageRenderingRequestId;
	CancellationTokenSource? imageReportingCancellationTokenSource;
	DoubleAnimator? imageScalingAnimator;
	bool isImageDimensionsEvaluationNeeded = true;
	bool isImagePlaneOptionsResetNeeded = true;
	bool isImageRenderingForced;
	bool isRestoringSource;
	readonly int[] pixelStrides = new int[ImageFormat.MaxPlaneCount];
	readonly ScheduledAction playFrameAction;
	readonly SortedObservableList<ImageRenderingProfile> profiles = new(CompareProfiles);
	ColorTable? redColorTable;
	readonly ScheduledAction releasedCachedImagesAction;
	ImageFrame? renderedImageFrame;
	readonly ScheduledAction renderImageAction;
	readonly int[] rowStrides = new int[ImageFormat.MaxPlaneCount];
	readonly IDisposable sharedRenderedImagesMemoryUsageObserverToken;
	readonly ScheduledAction updateFilterSupportingAction;
	readonly ScheduledAction updateImageDisplaySizeAction;
	readonly ScheduledAction updateIsFilteringImageNeededAction;
	readonly ScheduledAction updateIsProcessingImageAction;
	readonly uint[] whiteLevels = new uint[ImageFormat.MaxPlaneCount];


	/// <summary>
	/// Initialize new <see cref="Session"/> instance.
	/// </summary>
	public Session(IAppSuiteApplication app, JsonElement? savedState) : base(app)
	{
		// create command states
		this.canResetFilters = new(ForwardedObservableBoolean.CombinationMode.And,
			false,
			this.GetValueAsObservable(IsSourceOpenedProp),
			new ForwardedObservableBoolean(ForwardedObservableBoolean.CombinationMode.Or,
				false,
				this.canResetBrightnessAdjustment,
				this.canResetColorAdjustment,
				this.canResetContrastAdjustment,
				this.canResetHighlightAdjustment,
				this.canResetSaturationAdjustment,
				this.canResetShadowAdjustment,
				this.canResetTintAdjustment,
				this.canResetVibranceAdjustment,
				this.canResetWarmthAdjustment));

		// create commands
		var isSrcFileOpenedObservable = this.GetValueAsObservable(IsSourceOpenedProp);
		this.AlignImageHeightCommand = new Command<int>(this.AlignImageHeight, isSrcFileOpenedObservable);
		this.AlignImageWidthCommand = new Command<int>(this.AlignImageWidth, isSrcFileOpenedObservable);
		this.AlignRowStride1Command = new Command<int>(this.AlignRowStride1, isSrcFileOpenedObservable);
		this.AlignRowStride2Command = new Command<int>(this.AlignRowStride2, isSrcFileOpenedObservable);
		this.AlignRowStride3Command = new Command<int>(this.AlignRowStride3, isSrcFileOpenedObservable);
		this.ApplyProfileCommand = new Command(this.ApplyProfile, this.canApplyProfile);
		this.ClearSourceCommand = new Command(this.ClearSource, isSrcFileOpenedObservable);
		this.DeleteProfileCommand = new Command(this.DeleteProfile, this.canSaveOrDeleteProfile);
		this.EvaluateImageDimensionsCommand = new Command<AspectRatio>(this.EvaluateImageDimensions, isSrcFileOpenedObservable);
		this.FlipXCommand = new Command(this.FlipX, isSrcFileOpenedObservable);
		this.FlipYCommand = new Command(this.FlipY, isSrcFileOpenedObservable);
		this.MoveToFirstFrameCommand = new Command(() =>
		{
			if (this.canMoveToPreviousFrame.Value)
				this.FrameNumber = 1;
		}, this.canMoveToPreviousFrame);
		this.MoveToLastFrameCommand = new Command(() =>
		{
			if (this.canMoveToNextFrame.Value)
				this.FrameNumber = this.FrameCount;
		}, this.canMoveToNextFrame);
		this.MoveToNextFrameCommand = new Command(() =>
		{
			if (this.canMoveToNextFrame.Value)
				++this.FrameNumber;
		}, this.canMoveToNextFrame);
		this.MoveToPreviousFrameCommand = new Command(() =>
		{
			if (this.canMoveToPreviousFrame.Value)
				--this.FrameNumber;
		}, this.canMoveToPreviousFrame);
		this.OpenSourceFileCommand = new Command<SourceFileParam>(param => _ = this.OpenSourceFile(param), this.canOpenSource);
		this.OpenSourceFilesCommand = new Command<SourceFilesParam>(param => _ = this.OpenSourceFiles(param), this.canOpenSource);
		this.PlayFramesCommand = new Command(this.TogglePlayingFrames, this.canPlayFrames);
		this.RenderImageCommand = new Command(() => _ = this.ClearAndRenderImageAsync(), this.GetValueAsObservable(IsSourceOpenedProp));
		this.ResetBrightnessAdjustmentCommand = new Command(this.ResetBrightnessAdjustment, this.canResetBrightnessAdjustment);
		this.ResetColorAdjustmentCommand = new Command(this.ResetColorAdjustment, this.canResetColorAdjustment);
		this.ResetContrastAdjustmentCommand = new Command(this.ResetContrastAdjustment, this.canResetContrastAdjustment);
		this.ResetFiltersCommand = new Command(this.ResetFilters, this.canResetFilters);
		this.ResetHighlightAdjustmentCommand = new Command(this.ResetHighlightAdjustment, this.canResetHighlightAdjustment);
		this.ResetRgbGainCommand = new Command(this.ResetRgbGain, this.GetValueAsObservable(HasRgbGainProp));
		this.ResetSaturationAdjustmentCommand = new Command(this.ResetSaturationAdjustment, this.canResetSaturationAdjustment);
		this.ResetShadowAdjustmentCommand = new Command(this.ResetShadowAdjustment, this.canResetShadowAdjustment);
		this.ResetTintAdjustmentCommand = new Command(this.ResetTintAdjustment, this.canResetTintAdjustment);
		this.ResetVibranceAdjustmentCommand = new Command(this.ResetVibranceAdjustment, this.canResetVibranceAdjustment);
		this.ResetWarmthAdjustmentCommand = new Command(this.ResetWarmthAdjustment, this.canResetWarmthAdjustment);
		this.RotateLeftCommand = new Command(this.RotateLeft, isSrcFileOpenedObservable);
		this.RotateRightCommand = new Command(this.RotateRight, isSrcFileOpenedObservable);
		this.SaveAsNewProfileCommand = new Command<string>(this.SaveAsNewProfile, this.canSaveAsNewProfile);
		this.SaveFilteredImageCommand = new Command<ImageSavingParams>(this.SaveFilteredImage, this.canSaveFilteredImage);
		this.SaveProfileCommand = new Command(this.SaveProfile, this.canSaveOrDeleteProfile);
		this.SaveRenderedImageCommand = new Command<ImageSavingParams>(this.SaveRenderedImage, this.canSaveRenderedImage);
		this.SelectBrightnessAdjustmentCommand = new Command(this.SelectBrightnessAdjustment, this.canSelectFilterParams);
		this.SelectColorAdjustmentCommand = new Command(this.SelectColorAdjustment, this.canSelectFilterParams);
		this.SelectRgbGainCommand = new Command(this.SelectRgbGain, this.canSelectRgbGain);
		this.ZoomInCommand = new Command(this.ZoomIn, this.canZoomIn);
		this.ZoomOutCommand = new Command(this.ZoomOut, this.canZoomOut);
		this.ZoomToCommand = new Command<double>(scale => 
		{
			scale = this.ZoomTo(scale);
			if (double.IsFinite(scale))
				this.SetValue(RequestedImageDisplayScaleProp, scale);
		}, this.canZoomTo);

		// setup operations
		this.effectiveScreenColorSpaceObserver = new(_ => this.OnScreenColorSpaceChanged());
		this.filterImageAction = new ScheduledAction(() => _ = this.FilterImage());
		this.releasedCachedImagesAction = new ScheduledAction(() => this.ReleaseCachedImages());
		this.renderImageAction = new ScheduledAction(this.RenderImage, true);
		this.playFrameAction = new ScheduledAction(this.PlayNextFrame);
		this.updateFilterSupportingAction = new ScheduledAction(() =>
		{
			if (this.IsDisposed)
				return;
			if (!this.IsSourceOpened)
			{
				this.SetValue(IsBrightnessAdjustmentSupportedProp, false);
				this.SetValue(IsColorAdjustmentSupportedProp, false);
				this.SetValue(IsContrastAdjustmentSupportedProp, false);
				this.SetValue(IsGrayscaleFilterSupportedProp, false);
				this.SetValue(IsHighlightAdjustmentSupportedProp, false);
				this.SetValue(IsSaturationAdjustmentSupportedProp, false);
				this.SetValue(IsShadowAdjustmentSupportedProp, false);
				this.SetValue(IsVibranceAdjustmentSupportedProp, false);
			}
			else
			{
				var format = this.ImageRenderer.Format;
				this.SetValue(IsBrightnessAdjustmentSupportedProp, true);
				this.SetValue(IsColorAdjustmentSupportedProp, true);
				this.SetValue(IsContrastAdjustmentSupportedProp, true);
				this.SetValue(IsGrayscaleFilterSupportedProp, format.Category != ImageFormatCategory.Luminance);
				this.SetValue(IsHighlightAdjustmentSupportedProp, true);
				this.SetValue(IsSaturationAdjustmentSupportedProp, true);
				this.SetValue(IsShadowAdjustmentSupportedProp, true);
				this.SetValue(IsVibranceAdjustmentSupportedProp, true);
			}
		});
		this.updateImageDisplaySizeAction = new ScheduledAction(() =>
		{
			// check state
			if (this.IsDisposed)
				return;
			
			// get original image size, which is the size of region of source image to be shown by the placeholder before rendering any image
			var displayedImageSize = this.GetDisplayedImageSize();
			this.UpdateFinalImageSize();
			if (displayedImageSize is not { } imageSize)
			{
				this.ResetValue(ImageDisplaySizeProp);
				return;
			}
			var screenPixelDensity = this.GetValue(ScreenPixelDensityProp);
			var imageWidth = imageSize.Width / screenPixelDensity;
			var imageHeight = imageSize.Height / screenPixelDensity;

			// calculate display size
			double scale;
			if (!this.GetValue(FitImageToViewportProp))
			{
				scale = this.GetValue(ImageDisplayScaleProp);
				if (!double.IsFinite(scale))
				{
					scale = this.GetValue(RequestedImageDisplayScaleProp);
					this.SetValue(ImageDisplayScaleProp, scale);
					this.CompleteZooming(true);
				}
			}
			else if (double.IsFinite(this.fitRenderedImageToViewportScale))
			{
				scale = this.GetValue(ImageDisplayScaleProp);
				if (!double.IsFinite(scale))
				{
					scale = this.fitRenderedImageToViewportScale;
					this.SetValue(ImageDisplayScaleProp, scale);
					this.CompleteZooming(true);
				}
			}
			else
			{
				// get size of viewport
				var viewport = this.GetValue(ImageViewportSizeProp);
				var viewportWidth = viewport.Width;
				var viewportHeight = viewport.Height;
				if (viewportWidth <= 0 || viewportHeight <= 0)
				{
					this.ResetValue(ImageDisplaySizeProp);
					return;
				}
				var useSwappedScale = (((int)(this.ImageDisplayRotation + 0.5) % 180) != 0);

				// calculate display size
				this.fitRenderedImageToViewportScale = Math.Min(viewportWidth / imageWidth, viewportHeight / imageHeight);
				this.fitRenderedImageToViewportScaleSwapped = Math.Min(viewportHeight / imageWidth, viewportWidth / imageHeight);
				this.CompleteZooming(true);
				scale = useSwappedScale ? this.fitRenderedImageToViewportScaleSwapped : this.fitRenderedImageToViewportScale;
				this.SetValue(ImageDisplayScaleProp, scale);
				this.SetValue(ImageDisplaySizeProp, new Size(imageWidth * scale, imageHeight * scale));
			}
			this.SetValue(ImageDisplaySizeProp, new Size(imageWidth * scale, imageHeight * scale));
		});
		this.updateIsProcessingImageAction = new ScheduledAction(() =>
		{
			if (this.IsDisposed)
				return;
			this.SetValue(IsProcessingImageProp, this.IsFilteringRenderedImage
				|| this.IsOpeningSource
				|| this.IsRenderingImage
				|| this.IsSavingImage);
		});
		this.updateIsFilteringImageNeededAction = new ScheduledAction(() =>
		{
			if (this.IsDisposed)
				return;
			this.SetValue(IsFilteringRenderedImageNeededProp, this.canResetBrightnessAdjustment.Value
				|| this.canResetColorAdjustment.Value
				|| this.canResetContrastAdjustment.Value
				|| this.canResetHighlightAdjustment.Value
				|| this.canResetSaturationAdjustment.Value
				|| this.canResetShadowAdjustment.Value
				|| this.canResetTintAdjustment.Value
				|| this.canResetVibranceAdjustment.Value
				|| this.canResetWarmthAdjustment.Value
				|| (this.IsGrayscaleFilterEnabled && this.IsGrayscaleFilterSupported));
		});
		
		// attach to application
		app.PropertyChanged += this.OnApplicationPropertyChanged;
		this.SetValue(IsProVersionActivatedProp, (app as App)?.IsProVersionActivated == true);

		// create view-model of files in directory of source
		this.DirectoryFileList = new(this);

		// setup rendered images memory usage
		this.SetValue(TotalRenderedImagesMemoryUsageProp, SharedRenderedImagesMemoryUsage.Value);
		this.sharedRenderedImagesMemoryUsageObserverToken = SharedRenderedImagesMemoryUsage.Subscribe(new Observer<long>(this.OnSharedRenderedImagesMemoryUsageChanged));

		// attach to profiles
		this.profiles.Add(ImageRenderingProfile.Default);
		foreach (var profile in ImageRenderingProfiles.UserDefinedProfiles)
		{
			profile.PropertyChanged += this.OnProfilePropertyChanged;
			this.profiles.Add(profile);
		}
		this.Profiles = ListExtensions.AsReadOnly(this.profiles);
		((INotifyCollectionChanged)ImageRenderingProfiles.UserDefinedProfiles).CollectionChanged += this.OnUserDefinedProfilesChanged;

		// select default image renderer
		this.SetValue(ImageRendererProp, this.SelectDefaultImageRenderer());

		// select default byte ordering
		this.SetValue(ByteOrderingProp, this.Settings.GetValueOrDefault(SettingKeys.DefaultByteOrdering));

		// attach to color spaces
		this.ColorSpaces = ListExtensions.AsReadOnly(this.colorSpaces);
		this.colorSpaces.AddAll(ColorSpace.AllColorSpaces);
		(ColorSpace.AllColorSpaces as INotifyCollectionChanged)?.Let(it =>
			it.CollectionChanged += this.OnAllColorSpacesChanged);

		// attach to demosaicing algorithms and select the one which the settings prefer, the list is narrowed to the current pattern afterwards
		this.DemosaicingAlgorithms = ListExtensions.AsReadOnly(this.demosaicingAlgorithms);
		this.SetValue(DemosaicingAlgorithmProp, this.SelectDefaultDemosaicingAlgorithm(this.BayerPattern));
		this.UpdateDemosaicingAlgorithms();
		(Media.Demosaicing.DemosaicingAlgorithms.All as INotifyCollectionChanged)?.Let(it =>
			it.CollectionChanged += this.OnAllDemosaicingAlgorithmsChanged);

		// select default YUV to RGB converter
		if (YuvToBgraConverter.TryGetByName(this.Settings.GetValueOrDefault(SettingKeys.DefaultYuvToBgraConversion), out var converter))
			this.SetValue(YuvToBgraConverterProp, converter);

		// setup color space management
		this.SetValue(IsColorSpaceManagementEnabledProp, this.Settings.GetValueOrDefault(SettingKeys.EnableColorSpaceManagement));
		if (ColorSpace.TryGetColorSpace(this.Settings.GetValueOrDefault(SettingKeys.DefaultColorSpaceName), out var colorSpace))
			this.SetValue(ColorSpaceProp, colorSpace);

		// setup title
		this.UpdateTitle();

		// restore state
		if (savedState.HasValue)
			_ = this.RestoreState(savedState.Value);
		else
		{
			this.SetValue(FramePlaybackRateProp, this.PersistentState.GetValueOrDefault(LatestFramePlaybackRate));
			this.SetValue(HistogramsPanelSizeProp, this.PersistentState.GetValueOrDefault(LatestHistogramsPanelSize));
			this.SetValue(IsFramePlaybackLoopingProp, this.PersistentState.GetValueOrDefault(IsInitFramePlaybackLooping));
			this.SetValue(IsFramePlaybackRateUnlimitedProp, this.PersistentState.GetValueOrDefault(IsInitFramePlaybackRateUnlimited));
			this.SetValue(IsHistogramMeanMarkerVisibleProp, this.PersistentState.GetValueOrDefault(IsInitHistogramMeanMarkerVisible));
			this.SetValue(IsHistogramsVisibleProp, this.PersistentState.GetValueOrDefault(IsInitHistogramsPanelVisible));
			this.SetValue(RenderingParametersPanelSizeProp, this.PersistentState.GetValueOrDefault(LatestRenderingParamsPanelSize));
		}

		// add event handlers
		ColorSpace.RemovingUserDefinedColorSpace += this.OnRemovingUserDefinedColorSpace;
	}


	/// <summary>
	/// Activate session.
	/// </summary>
	/// <returns>Token of activation.</returns>
	public IDisposable Activate()
	{
		// check state
		this.VerifyAccess();
		this.VerifyDisposed();

		// create token
		var token = new ActivationToken(this);
		this.activationTokens.Add(token);

		// activate
		if (this.activationTokens.Count == 1)
		{
			this.Logger.LogDebug("Activate");
			if (this.IsHibernated)
			{
				this.Logger.LogWarning("Leave hibernation");
				this.SetValue(IsHibernatedProp, false);
			}
			if (!this.HasRenderedImage)
				this.renderImageAction.Reschedule();
			this.SetValue(IsActivatedProp, true);
		}
		return token;
	}
	
	
	// Acquire the buffer which the given demosaicing algorithm needs to keep its own intermediate result, reusing the buffer of an earlier rendering when it fits. The flag reports whether the algorithm can be run or not, it is false only when a buffer is needed but cannot be acquired.
	async Task<(WorkingBuffer? Buffer, bool IsAcquired)> AcquireWorkingBuffer(DemosaicingAlgorithm algorithm, ImageRenderingOptions renderingOptions, BitmapFormat format, bool hasDedicatedOutputBuffer)
	{
		// ask the algorithm how much it needs, the buffer kept for an earlier rendering is useless once it needs none
		var size = algorithm.CheckWorkingBufferSize(renderingOptions, this.ImageWidth, this.ImageHeight, format, hasDedicatedOutputBuffer);
		if (size <= 0)
		{
			this.cachedWorkingBuffer = this.cachedWorkingBuffer.DisposeAndReturnNull();
			return (null, true);
		}

		// reuse the buffer of an earlier rendering unless it is too small, or so large that keeping it would waste most of it. It is taken out of the cache so that releasing the cached images while rendering cannot dispose the buffer being written into
		var cachedBuffer = this.cachedWorkingBuffer;
		if (cachedBuffer is not null)
		{
			if (cachedBuffer.Buffer.Length >= size && (size << 1) > cachedBuffer.Buffer.Length)
			{
				this.cachedWorkingBuffer = null;
				if (this.Application.IsDebugMode)
					this.Logger.LogTrace("Use cached working buffer of demosaicing, size: {size}", ((long)cachedBuffer.Buffer.Length).ToFileSizeString());
				return (cachedBuffer, true);
			}
			this.cachedWorkingBuffer = this.cachedWorkingBuffer.DisposeAndReturnNull(); // released before allocating the new one so that the 2 sizes are never held at the same time
		}

		// allocate a new buffer
		if (this.Application.IsDebugMode)
			this.Logger.LogWarning("Allocate working buffer of demosaicing, size: {size}", size.ToFileSizeString());
		var buffer = await this.AllocateWorkingBuffer(size);
		return (buffer, buffer is not null);
	}
	
	
	// Change height of image with given alignment.
	void AlignImageHeight(int bytes) =>
		this.SetValue(ImageHeightProp, this.AlignToInteger(this.GetValue(ImageHeightProp), bytes));
	
	
	/// <summary>
	/// Command to change height of image with given alignment.
	/// </summary>
	/// <remarks>The parameter is number to align, type is <see cref="int"/>.</remarks>
	public ICommand AlignImageHeightCommand { get; }
	
	
	// Change width of image with given alignment.
	void AlignImageWidth(int bytes) =>
		this.SetValue(ImageWidthProp, this.AlignToInteger(this.GetValue(ImageWidthProp), bytes));
	
	
	/// <summary>
	/// Command to change width of image with given alignment.
	/// </summary>
	/// <remarks>The parameter is number to align, type is <see cref="int"/>.</remarks>
	public ICommand AlignImageWidthCommand { get; }
	
	
	// Change row stride of 1st plane of image with given alignment.
	void AlignRowStride1(int bytes) =>
		this.ChangeRowStride(0, this.AlignToInteger(this.rowStrides[0], bytes));
	
	
	/// <summary>
	/// Command to change row stride of 1st plane of image with given alignment.
	/// </summary>
	/// <remarks>The parameter is number to align, type is <see cref="int"/>.</remarks>
	public ICommand AlignRowStride1Command { get; }
	
	
	// Change row stride of 2nd plane of image with given alignment.
	void AlignRowStride2(int bytes) =>
		this.ChangeRowStride(1, this.AlignToInteger(this.rowStrides[1], bytes));
	
	
	/// <summary>
	/// Command to change row stride of 2nd plane of image with given alignment.
	/// </summary>
	/// <remarks>The parameter is number to align, type is <see cref="int"/>.</remarks>
	public ICommand AlignRowStride2Command { get; }
	
	
	// Change row stride of 3rd plane of image with given alignment.
	void AlignRowStride3(int bytes) =>
		this.ChangeRowStride(2, this.AlignToInteger(this.rowStrides[2], bytes));
	
	
	/// <summary>
	/// Command to change row stride of 3rd plane of image with given alignment.
	/// </summary>
	/// <remarks>The parameter is number to align, type is <see cref="int"/>.</remarks>
	public ICommand AlignRowStride3Command { get; }


	// Align value to given integer.
	int AlignToInteger(int value, int n)
	{
		if (n <= 1)
			return value;
		var remaining = value % n;
		return remaining > 0 ? value + n - remaining : value;
	}


	// Try allocating image frame for filtered image.
	Task<ImageFrame?> AllocateFilteredImageFrame(ImageFrame renderedImageFrame) =>
		this.AllocateRenderingBuffer("filtered image frame", () => ImageFrame.Allocate(this, renderedImageFrame.FrameNumber, renderedImageFrame.BitmapBuffer.Format, renderedImageFrame.BitmapBuffer.ColorSpace, renderedImageFrame.BitmapBuffer.Width, renderedImageFrame.BitmapBuffer.Height), () =>
		{
			// the filtered image is released only when the cached images are gone. the image being displayed is a copy of it, so it is kept to prevent
			// the image from disappearing while filtering continuously, until the filtering completes and reports the next one
			if (this.filteredImageFrame is null)
				return false;
			this.Logger.LogWarning("Release current filtered image");
			this.filteredImageFrame = this.filteredImageFrame.DisposeAndReturnNull();
			return true;
		});


	// Try allocating image frame for rendered image.
	Task<ImageFrame?> AllocateRenderedImageFrame(long frameNumber, BitmapFormat format, ColorSpace colorSpace, int width, int height) =>
		this.AllocateRenderingBuffer("rendered image frame", () => ImageFrame.Allocate(this, frameNumber, format, colorSpace, width, height), this.ReleaseCurrentRenderedImages);


	// Allocate the object which needs the memory of rendered images, releasing the memory which can be released and trying again for as long as there is anything left to release. The steps escalate: the images cached only to avoid reallocation go first, then the images this session is showing, and then the images of another session.
	async Task<T?> AllocateRenderingBuffer<T>(string usage, Func<T> allocate, Func<bool> releaseCurrentImages) where T : class
	{
		var extraWaitingPerformed = false;
		while (true)
		{
			try
			{
				if (!this.IsActivated)
				{
					this.Logger.LogWarning("No need to allocate {target} because session has been deactivated", usage);
					return null;
				}
				return allocate();
			}
			catch (Exception ex)
			{
				// only running out of memory is worth releasing anything for
				if (ex is not OutOfMemoryException)
				{
					this.Logger.LogError(ex, "Unable to allocate {target}", usage);
					return null;
				}

				// the cached images are kept only to avoid reallocation, releasing them first keeps the image being displayed until there is really nothing else to release
				if (this.ReleaseCachedImages())
				{
					this.Logger.LogWarning("Unable to request memory usage for {target}, release cached images", usage);
					continue;
				}
				if (releaseCurrentImages())
				{
					this.Logger.LogWarning("Unable to request memory usage for {target}, dispose current images", usage);
					continue;
				}

				// nothing of this session is left to release, another session is asked to hibernate and is given one extra moment to complete it
				if (!await this.HibernateAnotherSessionAsync())
				{
					if (extraWaitingPerformed)
					{
						this.Logger.LogWarning("Unable to release rendered image from another session for {target}", usage);
						return null;
					}
					extraWaitingPerformed = true;
					await Task.Delay(1000);
				}
			}
		}
	}


	// Allocate the buffer for a demosaicing algorithm to keep its own intermediate result.
	Task<WorkingBuffer?> AllocateWorkingBuffer(long size)
	{
		// the buffer is addressed by a 32-bit index, so a size beyond that cannot be served at all and releasing images would not bring it into range
		if (size > int.MaxValue)
		{
			this.Logger.LogError("Working buffer of {size} for demosaicing is too large to be allocated", size.ToFileSizeString());
			return Task.FromResult((WorkingBuffer?)null);
		}

		// allocate the buffer, releasing the images which can be released to make room for it
		return this.AllocateRenderingBuffer("working buffer of demosaicing", () => WorkingBuffer.Allocate(this, (int)size), this.ReleaseCurrentRenderedImages);
	}


	// Apply given filter.
	Task<bool> ApplyImageFilterAsync(IImageFilter<ImageFilterParams> filter, ImageFrame sourceFrame, ImageFrame resultFrame, CancellationToken cancellationToken) =>
		this.ApplyImageFilterAsync(filter, sourceFrame, resultFrame, ImageFilterParams.Empty, cancellationToken);
	async Task<bool> ApplyImageFilterAsync<TParam>(IImageFilter<TParam> filter, ImageFrame sourceFrame, ImageFrame resultFrame, TParam parameters, CancellationToken cancellationToken) where TParam : ImageFilterParams
	{
		try
		{
			await filter.ApplyFilterAsync(sourceFrame.BitmapBuffer, resultFrame.BitmapBuffer, parameters, cancellationToken);
			return true;
		}
		catch (Exception ex)
		{
			if (!cancellationToken.IsCancellationRequested)
				this.Logger.LogError(ex, "Error occurred while applying filter {filter}", filter);
			return false;
		}
	}


	// Apply values which are derived from format of given image renderer.
	void ApplyImageRendererFormat(IImageRenderer imageRenderer)
	{
		// evaluate dimensions if needed
		if (this.Settings.GetValueOrDefault(SettingKeys.EvaluateImageDimensionsAfterChangingRenderer))
			this.isImageDimensionsEvaluationNeeded = true;

		// setup values according to format and renderer
		var imageFormatCategory = imageRenderer.Format.Category;
		var isBayerPatternFormat = imageFormatCategory == ImageFormatCategory.Bayer;
		this.SetValue(HasMultipleByteOrderingsProp, imageRenderer.Format.HasMultipleByteOrderings);
		this.SetValue(IsBayerPatternSupportedProp, isBayerPatternFormat);
		this.SetValue(IsCompressedImageFormatProp, imageFormatCategory == ImageFormatCategory.Compressed);
		this.SetValue(IsDemosaicingSupportedProp, isBayerPatternFormat);
		this.UpdateHasLensShading();
		this.UpdateHasToneCurve();
		this.SetValue(IsRgbGainSupportedProp, imageRenderer.IsRgbGainSupported);
		this.SetValue(IsYuvToBgraConverterSupportedProp, imageFormatCategory == ImageFormatCategory.YUV);
		this.UpdateHasColorTables();
		this.UpdateIsAlphaChannelAvailable();

		// apply base exposure and RGB gains of current profile if they are not applied by the renderer, so the ones left by the previous renderer do not come back after switching to a renderer which applies them
		var profile = this.Profile;
		if (!this.IsBaseExposureSupported)
			this.SetValue(BaseExposureProp, profile.BaseExposure);
		if (!this.IsRgbGainSupported)
		{
			this.SetValue(RedColorGainProp, profile.RedColorGain);
			this.SetValue(GreenColorGainProp, profile.GreenColorGain);
			this.SetValue(BlueColorGainProp, profile.BlueColorGain);
		}

		// reset plane options and restart rendering
		this.isImagePlaneOptionsResetNeeded = true;
		this.updateFilterSupportingAction.Reschedule();
		this.renderImageAction.Reschedule();
	}


	/// <summary>
	/// Get or set whether the lens shading defined by current <see cref="Profile"/> should be corrected or not.
	/// </summary>
	public bool ApplyLensShading
	{
		get => this.GetValue(ApplyLensShadingProp);
		set => this.SetValue(ApplyLensShadingProp, value);
	}


	// Apply parameters defined in current profile.
	void ApplyProfile()
	{
		// get profile
		var profile = this.Profile;

		// update state
		this.UpdateCanSaveDeleteProfile();
		this.UpdateHasLensShading();
		this.UpdateHasToneCurve();

		// apply profile
		if (profile.Type != ImageRenderingProfileType.Default)
		{
			// renderer
			this.SetValue(ImageRendererProp, profile.Renderer);

			// data offset
			this.SetValue(DataOffsetProp, profile.DataOffset);

			// compression
			this.SetValue(CompressionProp, profile.Compression);

			// tile size
			this.SetValue(TileWidthProp, profile.TileWidth);
			this.SetValue(TileHeightProp, profile.TileHeight);

			// insets of source image
			this.SetValue(SourceInsetsProp, profile.SourceInsets);

			// frame padding size
			this.SetValue(FramePaddingSizeProp, profile.FramePaddingSize);

			// byte ordering
			this.SetValue(ByteOrderingProp, profile.ByteOrdering);

			// bayer pattern
			this.SetValue(BayerPatternProp, profile.BayerPattern);

			// YUV to RGB converter
			this.SetValue(YuvToBgraConverterProp, profile.YuvToBgraConverter);

			// color space
			this.colorSpaces.RemoveAll(it => it.IsEmbedded);
			ColorSpace colorSpace;
			if (profile.Type != ImageRenderingProfileType.UserDefined && this.IsYuvToBgraConverterSupported)
				colorSpace = this.YuvToBgraConverter.ColorSpace;
			else
			{
				colorSpace = profile.ColorSpace;
				if (colorSpace.IsEmbedded)
				{
#if SKIP_MAPPING_EMBEDDED_COLOR_SPACE_TO_BUILT_IN
					this.colorSpaces.Add(colorSpace);
#else
					if (ColorSpace.TryGetBuiltInColorSpace(colorSpace, out var builtInColorSpace))
						colorSpace = builtInColorSpace;
					else
						this.colorSpaces.Add(colorSpace);
#endif
				}
			}
			this.SetValue(ColorSpaceProp, colorSpace);
			this.SetValue(UseLinearColorSpaceProp, profile.UseLinearColorSpace);

			// demosaicing, a profile which names no algorithm of its own or names one the pattern rules out leaves the choice to the session, which is what a profile generated for a file format always does because no parser fills one in
			var demosaicingAlgorithm = profile.DemosaicingAlgorithm ?? Media.Demosaicing.DemosaicingAlgorithms.Bypass;
			if (demosaicingAlgorithm == Media.Demosaicing.DemosaicingAlgorithms.Undefined || !demosaicingAlgorithm.IsBayerPatternSupported(this.BayerPattern))
				demosaicingAlgorithm = this.SelectDefaultDemosaicingAlgorithm(this.BayerPattern);
			this.SetValue(DemosaicingAlgorithmProp, demosaicingAlgorithm);

			// dimensions
			this.SetValue(ImageWidthProp, profile.Width);
			this.SetValue(ImageHeightProp, profile.Height);

			// color tables, they need to be applied before the plane options because they decide the effective bits of every plane
			this.ChangeColorTables(profile.RedColorTable, profile.GreenColorTable, profile.BlueColorTable, profile.AlphaColorTable);

			// plane options
			var imageFormat = this.ImageRenderer.Format;
			var defaultPlaneOptions = Global.Run(() =>
			{
				try
				{
					return this.ImageRenderer.CreateDefaultPlaneOptions(profile.Width, profile.Height);
				}
				catch (Exception ex)
				{
					this.Logger.LogError(ex, "Unable to get default plane options with dimensions {w}x{h}", profile.Width, profile.Height);
					return new ImagePlaneOptions[imageFormat.PlaneCount];
				}
			});
			for (var i = imageFormat.PlaneCount - 1; i >= 0; --i)
			{
				var planeDescriptor = imageFormat.PlaneDescriptors[i];
				this.ChangeEffectiveBits(i, profile.EffectiveBits[i].Let(it =>
				{
					// [Workaround] Override stale persisted value when effective bits is not user-adjustable.
					if (!planeDescriptor.IsAdjustableEffectiveBits && defaultPlaneOptions[i].EffectiveBits > 0)
						return defaultPlaneOptions[i].EffectiveBits;
					return it;
				}));
				this.ChangeBlackLevel(i, profile.BlackLevels[i]);
				this.ChangeWhiteLevel(i, profile.WhiteLevels[i].Let(it =>
				{
					// [Workaround] Handle case of white levels not saved to profile
					if (planeDescriptor.AreAdjustableBlackWhiteLevels && it == 0)
					{
						if (defaultPlaneOptions[i].WhiteLevel.HasValue)
							return defaultPlaneOptions[i].WhiteLevel.GetValueOrDefault();
						return (uint)(1 << planeDescriptor.MaxEffectiveBits) - 1;
					}
					return it;
				}));
				this.ChangePixelStride(i, profile.PixelStrides[i]);
				this.ChangeRowStride(i, profile.RowStrides[i]);
			}

			// base exposure
			if (this.IsBaseExposureSupported)
				this.SetValue(BaseExposureProp, profile.BaseExposure);

			// RGB gain
			if (this.IsRgbGainSupported)
			{
				this.SetValue(RedColorGainProp, profile.RedColorGain);
				this.SetValue(GreenColorGainProp, profile.GreenColorGain);
				this.SetValue(BlueColorGainProp, profile.BlueColorGain);
			}

			// rotation and flip
			if (profile.IsFileFormat)
			{
				var rotation = profile.Orientation;
				if (rotation < 0)
					rotation += 360;
				else if (rotation > 360)
					rotation -= 360;
				rotation = (int)(rotation / 90.0 + 0.5) * 90;
				this.SetValue(ImageDisplayRotationProp, rotation);
				this.SetValue(IsImageFlippedXProp, profile.FlipX);
				this.SetValue(IsImageFlippedYProp, profile.FlipY);
				if (this.GetValue(FitImageToViewportProp)
					&& double.IsFinite(this.fitRenderedImageToViewportScale))
				{
					var scale = (rotation % 180) == 0
						? this.fitRenderedImageToViewportScale
						: this.fitRenderedImageToViewportScaleSwapped;
					this.ZoomTo(scale, false);
				}
				else
					this.updateImageDisplaySizeAction.Schedule();
			}

			// update state
			if (this.renderImageAction.IsScheduled)
			{
				this.isImageDimensionsEvaluationNeeded = false;
				this.isImagePlaneOptionsResetNeeded = false;
			}
		}
		else
		{
			// the default profile carries no color table, the effective bits become adjustable by user again
			this.ChangeColorTables(null, null, null, null);
		}
	}


	/// <summary>
	/// Command to apply parameters defined by current <see cref="Profile"/>.
	/// </summary>
	public ICommand ApplyProfileCommand { get; }


	/// <summary>
	/// Get or set whether the tone curve defined by current <see cref="Profile"/> should be applied or not.
	/// </summary>
	public bool ApplyToneCurve
	{
		get => this.GetValue(ApplyToneCurveProp);
		set => this.SetValue(ApplyToneCurveProp, value);
	}


	/// <summary>
	/// Check whether black/white levels for 1st image plane is adjustable or not according to current <see cref="ImageRenderer"/>.
	/// </summary>
	public bool AreAdjustableBlackWhiteLevels1 => this.GetValue(AreAdjustableBlackWhiteLevels1Prop);


	/// <summary>
	/// Check whether black/white levels for 2nd image plane is adjustable or not according to current <see cref="ImageRenderer"/>.
	/// </summary>
	public bool AreAdjustableBlackWhiteLevels2 => this.GetValue(AreAdjustableBlackWhiteLevels2Prop);


	/// <summary>
	/// Check whether black/white levels for 3rd image plane is adjustable or not according to current <see cref="ImageRenderer"/>.
	/// </summary>
	public bool AreAdjustableBlackWhiteLevels3 => this.GetValue(AreAdjustableBlackWhiteLevels3Prop);


	/// <summary>
	/// Get or set base exposure in EV for rendered image.
	/// </summary>
	public double BaseExposure
	{
		get => this.GetValue(BaseExposureProp);
		set => this.SetValue(BaseExposureProp, value);
	}


	/// <summary>
	/// Get or set <see cref="BayerPattern"/> for rendered image.
	/// </summary>
	public BayerPattern BayerPattern
	{
		get => this.GetValue(BayerPatternProp);
		set => this.SetValue(BayerPatternProp, value);
	}


	/// <summary>
	/// Get or set black level of 1st image plane.
	/// </summary>
	public uint BlackLevel1
	{
		get => this.blackLevels[0];
		set => this.ChangeBlackLevel(0, value);
	}


	/// <summary>
	/// Get or set black level of 2nd image plane.
	/// </summary>
	public uint BlackLevel2
	{
		get => this.blackLevels[1];
		set => this.ChangeBlackLevel(1, value);
	}


	/// <summary>
	/// Get or set black level of 3rd image plane.
	/// </summary>
	public uint BlackLevel3
	{
		get => this.blackLevels[2];
		set => this.ChangeBlackLevel(2, value);
	}


	/// <summary>
	/// Get or set blue color adjustment.
	/// </summary>
	public double BlueColorAdjustment
	{
		get => this.GetValue(BlueColorAdjustmentProp);
		set => this.SetValue(BlueColorAdjustmentProp, value);
	}


	/// <summary>
	/// Get or set gain of blue color.
	/// </summary>
	public double BlueColorGain
	{
		get => this.GetValue(BlueColorGainProp);
		set => this.SetValue(BlueColorGainProp, value);
	}


	/// <summary>
	/// Get or set brightness adjustment for filter in EV.
	/// </summary>
	public double BrightnessAdjustment
	{
		get => this.GetValue(BrightnessAdjustmentProp);
		set => this.SetValue(BrightnessAdjustmentProp, value);
	}


	/// <summary>
	/// Get or set byte ordering.
	/// </summary>
	public ByteOrdering ByteOrdering
	{
		get => this.GetValue(ByteOrderingProp);
		set => this.SetValue(ByteOrderingProp, value);
	}


	// Cancel filtering image and wait for the completion of the filtering being cancelled.
	Task CancelFilteringImageAsync()
	{
		// cancel
		this.filterImageAction.Cancel();
		if (this.imageFilteringCancellationTokenSource is not null)
		{
			this.Logger.LogWarning("Cancel filtering image for source '{sourceFileName}'", this.SourceFileName);
			this.imageFilteringCancellationTokenSource.Cancel();
			if (this.imageFilteringCancellationTokenSource == this.imageReportingCancellationTokenSource)
			{
				this.Logger.LogWarning("Cancel reporting rendered image by cancelling filtering image");
				this.imageReportingCancellationTokenSource = null;
			}
			this.imageFilteringCancellationTokenSource = null;
			if (this.GetValue(IsConvertingColorSpaceProp))
				this.Logger.LogWarning("Cancel color space conversion for filtering image"); // the state is reset by ConvertColorSpaceAsync() when the conversion unwinds
		}

		// wait for the completion of the filtering being cancelled, the filtering is still in progress until it reaches its next cancellation check
		return this.WaitForImageFilteringCompletionAsync();
	}
	
	
	// Cancel reporting rendered image.
	bool CancelReportingRenderedImage()
	{
		if (this.imageReportingCancellationTokenSource is null)
			return false;
		this.Logger.LogWarning("Cancel reporting rendered image for source '{sourceFileName}'", this.SourceFileName);
		this.imageReportingCancellationTokenSource.Cancel();
		this.imageReportingCancellationTokenSource = null;
		if (this.GetValue(IsConvertingColorSpaceProp))
			this.Logger.LogWarning("Cancel color space conversion for reporting rendered image"); // the state is reset by ConvertColorSpaceAsync() when the conversion unwinds
		return true;
	}


	// Cancel rendering image and wait for the completion of the rendering being cancelled.
	Task CancelRenderingImageAsync(bool cancelPendingRendering = false)
	{
		// cancel
		this.renderImageAction.Cancel();
		if (cancelPendingRendering)
			this.hasPendingImageRendering = false;
		if (this.imageRenderingCancellationTokenSource is not null)
		{
			this.Logger.LogWarning("Cancel rendering image for source '{sourceFileName}'", this.SourceFileName);
			this.imageRenderingCancellationTokenSource.Cancel();
			if (this.imageRenderingCancellationTokenSource == this.imageReportingCancellationTokenSource)
			{
				this.Logger.LogWarning("Cancel reporting rendered image by cancelling rendering image");
				this.imageReportingCancellationTokenSource = null;
			}
			this.imageRenderingCancellationTokenSource = null;
			if (this.GetValue(IsConvertingColorSpaceProp))
				this.Logger.LogWarning("Cancel color space conversion for rendering image"); // the state is reset by ConvertColorSpaceAsync() when the conversion unwinds
		}

		// wait for the completion of the rendering being cancelled, the rendering is still in progress until it reaches its next cancellation check
		return this.WaitForImageRenderingCompletionAsync();
	}


	// Check whether the given algorithm can be selected by the session itself for an image rendered with the given pattern of Bayer Filter or not. The algorithm which the user selects is never subject to this: it is kept as it is, and whatever prevents it from rendering is reported instead of being corrected silently.
	bool CanUseDemosaicingAlgorithmAsDefault(DemosaicingAlgorithm algorithm, BayerPattern bayerPattern) =>
		algorithm.IsBayerPatternSupported(bayerPattern);


	// Change black level of given image plane.
	void ChangeBlackLevel(int index, uint blackLevel)
	{
		this.VerifyAccess();
		this.VerifyDisposed();
		if (this.blackLevels[index] == blackLevel)
			return;
		this.blackLevels[index] = blackLevel;
		this.OnBlackLevelChanged(index);
		this.renderImageAction.Reschedule(RenderImageDelay);
	}


	// Change the color tables applied to the rendering. The session shares the given tables so that they keep being alive after their provider is released.
	void ChangeColorTables(ColorTable? redColorTable, ColorTable? greenColorTable, ColorTable? blueColorTable, ColorTable? alphaColorTable)
	{
		// check state
		this.VerifyAccess();
		this.VerifyDisposed();
		if (this.alphaColorTable.IsSameAs(alphaColorTable)
			&& this.blueColorTable.IsSameAs(blueColorTable)
			&& this.greenColorTable.IsSameAs(greenColorTable)
			&& this.redColorTable.IsSameAs(redColorTable))
		{
			return;
		}

		// replace the tables, the previous tables are released after the new ones are shared in case they share the same colors
		var prevAlphaColorTable = this.alphaColorTable;
		var prevBlueColorTable = this.blueColorTable;
		var prevGreenColorTable = this.greenColorTable;
		var prevRedColorTable = this.redColorTable;
		this.alphaColorTable = alphaColorTable?.Share();
		this.blueColorTable = blueColorTable?.Share();
		this.greenColorTable = greenColorTable?.Share();
		this.redColorTable = redColorTable?.Share();
		prevAlphaColorTable?.Dispose();
		prevBlueColorTable?.Dispose();
		prevGreenColorTable?.Dispose();
		prevRedColorTable?.Dispose();

		// the colors of all tables are rendered into the same image, so the deepest table decides the color depth of the rendered image
		var colorTableBitDepth = Math.Max(this.alphaColorTable?.ColorBitDepth ?? 0, this.blueColorTable?.ColorBitDepth ?? 0);
		colorTableBitDepth = Math.Max(colorTableBitDepth, this.greenColorTable?.ColorBitDepth ?? 0);
		colorTableBitDepth = Math.Max(colorTableBitDepth, this.redColorTable?.ColorBitDepth ?? 0);
		this.colorTableBitDepth = colorTableBitDepth;

		// update state, the rendering also needs to be updated when only the tables are changed
		this.UpdateHasColorTables();
		this.renderImageAction.Reschedule(RenderImageDelay);
	}


	// Change effective bits of given image plane.
	void ChangeEffectiveBits(int index, int effectiveBits)
	{
		// check state
		this.VerifyAccess();
		this.VerifyDisposed();
		effectiveBits = this.CoerceEffectiveBitsToColorTables(effectiveBits);
		if (this.effectiveBits[index] == effectiveBits)
			return;

		// update effective bits
		this.effectiveBits[index] = effectiveBits;
		this.OnEffectiveBitsChanged(index);
		this.UpdateSourceImageEffectiveBits();
		this.renderImageAction.Reschedule(RenderImageDelay);

		// update black/white levels
		if (effectiveBits > 0)
		{
			var imageFormat = this.GetValue(ImageRendererProp)?.Format;
			if (imageFormat is not null && imageFormat.PlaneDescriptors.Count > index)
			{
				var planeDescriptor = imageFormat.PlaneDescriptors[index];
				if (planeDescriptor.AreAdjustableBlackWhiteLevels)
				{
					var maxWhiteLevel = (uint)(1 << effectiveBits) - 1;
					this.ChangeWhiteLevel(index, maxWhiteLevel);
					if (this.blackLevels[index] >= maxWhiteLevel)
						this.ChangeBlackLevel(index, maxWhiteLevel - 1);
				}
			}
		}
	}


	// Change pixel stride of given image plane.
	void ChangePixelStride(int index, int pixelStride)
	{
		this.VerifyAccess();
		this.VerifyDisposed();
		if (this.pixelStrides[index] == pixelStride)
			return;
		this.pixelStrides[index] = pixelStride;
		this.OnPixelStrideChanged(index);
		this.renderImageAction.Reschedule(RenderImageDelay);
	}


	// Change row stride of given image plane.
	void ChangeRowStride(int index, int rowStride)
	{
		this.VerifyAccess();
		this.VerifyDisposed();
		if (this.rowStrides[index] == rowStride)
			return;
		this.rowStrides[index] = rowStride;
		this.OnRowStrideChanged(index);
		this.renderImageAction.Reschedule(RenderImageDelay);
	}


	// Change white level of given image plane.
	void ChangeWhiteLevel(int index, uint whiteLevel)
	{
		this.VerifyAccess();
		this.VerifyDisposed();
		if (this.whiteLevels[index] == whiteLevel)
			return;
		this.whiteLevels[index] = whiteLevel;
		this.OnWhiteLevelChanged(index);
		this.renderImageAction.Reschedule(RenderImageDelay);
	}
	
	
	// Check whether the insets of source image can be applied to the image of given size or not, and get the region of image left by them, which is the whole image if the insets are empty.
	static bool CheckSourceInsets(PixelInsets insets, int width, int height, out PixelRect region)
	{
		// check empty insets
		region = new PixelRect(0, 0, width, height);
		if (insets.IsEmpty)
			return true;

		// check the insets, which can neither extend the image nor leave nothing of it
		var insetsRegion = insets.GetRegion(width, height);
		if (insets.Left < 0 || insets.Top < 0 || insets.Right < 0 || insets.Bottom < 0 || insetsRegion.Width <= 0 || insetsRegion.Height <= 0)
			return false;
		region = insetsRegion;
		return true;
	}


	// Clear the rendered image and render it again, which is what requesting rendering explicitly does.
	async Task ClearAndRenderImageAsync()
	{
		// clear the rendered image, the images are released only after the rendering being cancelled completes
		await this.ClearRenderedImageAsync();

		// render again
		if (!this.IsDisposed)
			this.renderImageAction.Reschedule();
	}


	// Clear filtered image.
	async Task ClearFilteredImageAsync()
	{
		// cancel filtering and wait for the completion of the filtering being cancelled
		await this.CancelFilteringImageAsync();

		// keep the images if a new filtering has taken over them while waiting
		if (this.IsDisposed || this.imageFilteringCompletionSource is not null)
			return;

		// release the images
		this.DisposeFilteredImage();
	}


	// Clear rendered image.
	async Task ClearRenderedImageAsync()
	{
		// clear filtered image, then cancel rendering and wait for the completion of the rendering being cancelled
		await this.ClearFilteredImageAsync();
		await this.CancelRenderingImageAsync(true);

		// keep the images if a new rendering has taken over them while waiting
		if (this.IsDisposed || this.imageRenderingCompletionSource is not null)
			return;

		// release the images
		this.DisposeRenderedImage();
	}


	// Close and clear the current source.
	void ClearSource()
	{
		// close source
		this.CloseSource(false);

		// update state, name of source file is cleared by CloseSource()
		this.SetValue(SourceSizeStringProp, null);
		this.UpdateDirectoryFileListSourceFiles();
		
		// reset scaling
		this.FitImageToViewport = true;
		this.RequestedImageDisplayScale = 1.0;

		// update title
		this.UpdateTitle();
	}
	
	
	/// <summary>
	/// Command for clearing the opened source.
	/// </summary>
	public ICommand ClearSourceCommand { get; }


	/// <summary>
	/// Close all panels to leave more room for the image.
	/// </summary>
	public void CloseAllPanels()
	{
		this.IsFilterPanelVisible = false;
		this.IsHistogramsVisible = false;
		this.IsRenderingParametersPanelVisible = false;
		this.DirectoryFileList.IsPanelVisible = false;
	}


	// Close current source.
	void CloseSource(bool disposing)
	{
		// stop frame playback
		this.StopPlayingFrames();

		// stop loading thumbnail to replace the missing embedded one
		this.fallbackThumbnailCancellationTokenSource?.Cancel();
		this.fallbackThumbnailCancellationTokenSource = null;

		// clear selected pixel
		this.SelectRenderedImagePixel(-1, -1);

		// complete zooming
		this.CompleteZooming(!disposing);

		// update state
		if (!disposing)
		{
			this.SetValue(CompressionProp, ImageDataCompression.None);
			this.SetValue(DataOffsetProp, 0L);
			this.SetValue(SourceInsetsProp, PixelInsets.Empty);
			this.SetValue(TileHeightProp, 0);
			this.SetValue(TileWidthProp, 0);
			this.SetValue(FrameCountProp, 0);
			this.SetValue(FrameNumberProp, 0);
			this.SetValue(FramePaddingSizeProp, 0L);
			this.SetValue(HistogramsProp, null);
			this.SetValue(QuarterSizeRenderedImageProp, null);
			this.SetValue(RenderedImageProp, null);
			this.SetValue(RenderedImageThumbnailProp, null);
			this.SetValue(IsSourceOpenedProp, false);
			this.SetValue(IsSourceRestoredFromSavedStateProp, false);
			this.SetValue(LuminanceHistogramGeometryProp, null);
			this.canMoveToNextFrame.Update(false);
			this.canMoveToPreviousFrame.Update(false);
			this.canSaveRenderedImage.Update(false);
			this.canSelectFilterParams.Update(false);
			this.canSelectRgbGain.Update(false);
			this.SetValue(SourceDataSizeProp, 0);
			this.UpdateCanSaveDeleteProfile();
		}
		this.filteredImageFrame = this.filteredImageFrame.DisposeAndReturnNull();
		this.renderedImageFrame = this.renderedImageFrame.DisposeAndReturnNull();
		this.colorSpaceConvertedImageFrame = this.colorSpaceConvertedImageFrame.DisposeAndReturnNull();
		this.isImageRenderingForced = false;
		if (!disposing)
		{
			this.ResetValue(ImageDisplayRotationProp);
			this.ResetValue(HasRenderingErrorProp);
			this.ResetValue(InsufficientMemoryForRenderedImageProp);
			this.ResetValue(IsImageFlippedXProp);
			this.ResetValue(IsImageFlippedYProp);
		}

		// release cached images
		this.ReleaseCachedImages();

		// release memory usage tokens
		this.avaQuarterSizeRenderedImageMemoryUsageToken = this.avaQuarterSizeRenderedImageMemoryUsageToken.DisposeAndReturnNull();
		this.avaRenderedImageMemoryUsageToken = this.avaRenderedImageMemoryUsageToken.DisposeAndReturnNull();

		// update zooming state
		this.canZoomTo.Update(false);
		this.UpdateCanZoomInOut();

		// cancel rendering image, the frames have been released above so there is no need to wait for the cancellation to complete
		_ = this.CancelFilteringImageAsync();
		_ = this.CancelRenderingImageAsync(true);
		this.CancelReportingRenderedImage();

		// remove profile generated for file format
		if (this.fileFormatProfile is not null)
		{
			if (!disposing)
			{
				if (this.Profile == this.fileFormatProfile)
				{
					// base exposure and RGB gains of file format are defined for the file only, they should not be applied to the next source
					this.SwitchToProfileWithoutApplying(ImageRenderingProfile.Default);
					this.ResetValue(BaseExposureProp);
					this.ResetValue(BlueColorGainProp);
					this.ResetValue(GreenColorGainProp);
					this.ResetValue(RedColorGainProp);
				}
				this.profiles.Remove(this.fileFormatProfile);
			}
			this.fileFormatProfile.Dispose();
			this.fileFormatProfile = null;
		}

		// dispose image data source
		var imageDataSource = this.imageDataSource;
		var sourceFileName = this.SourceFileName;
		this.frameImageDataSource = this.frameImageDataSource.DisposeAndReturnNull();
		this.imageDataSource = null;
		if (!disposing)
		{
			// name of source file describes the source which has been closed, so it is cleared along with the source
			this.SetValue(SourceFileNameProp, null);
			this.UpdateTitle(); // title is selected by source, so it is updated after the source has been detached
		}
		if (imageDataSource is not null)
		{
			_ = Task.Run(() =>
			{
				this.Logger.LogDebug("Dispose source for '{sourceFileName}'", sourceFileName);
				imageDataSource.Dispose();
			});
		}
	}
	
	
	// Replace the effective bits of an image plane by the color depth of the color tables when the tables are applied.
	// The tables define the colors to be rendered, so the value set by user has no effect on the rendering and reporting it would be misleading.
	int CoerceEffectiveBitsToColorTables(int effectiveBits) =>
		this.GetValue(HasColorTablesProp) ? this.colorTableBitDepth : effectiveBits;


	// Clamp the frame number into [1, frameCount], applying the correction to the property and cancelling
	// the redundant re-render it would otherwise trigger. Returns the coerced frame number.
	long CoerceFrameNumberToRange(long frameNumber, long frameCount)
	{
		if (frameNumber < 1)
		{
			frameNumber = 1;
			this.SetValue(FrameNumberProp, 1);
			this.renderImageAction.Cancel(); // prevent re-rendering caused by change of frame number
		}
		else if (frameNumber > frameCount)
		{
			frameNumber = frameCount;
			this.SetValue(FrameNumberProp, frameCount);
			this.renderImageAction.Cancel(); // prevent re-rendering caused by change of frame number
		}
		return frameNumber;
	}


	/// <summary>
	/// Get or set color space of rendered image.
	/// </summary>
	public ColorSpace ColorSpace 
	{
		get => this.GetValue(ColorSpaceProp);
		set => this.SetValue(ColorSpaceProp, value);
	}


	/// <summary>
	/// Get available color spaces.
	/// </summary>
	public IList<ColorSpace> ColorSpaces { get; }


	// Compare profiles.
	static int CompareProfiles(ImageRenderingProfile? x, ImageRenderingProfile? y)
	{
		if (x is null)
			return y is null ? 0 : -1;
		if (y is null)
			return 1;
		var result = x.Type.CompareTo(y.Type);
		if (result != 0)
			return result;
		result = string.CompareOrdinal(x.Name, y.Name);
		return result != 0 ? result : x.GetHashCode() - y.GetHashCode();
	}


	// Complete opening image data source: update state, apply the given profile, then start rendering.
	void CompleteOpeningSource(IImageDataSource source, Action applyProfile)
	{
		// update state
		this.canZoomTo.Update(!this.GetValue(FitImageToViewportProp));
		this.SetValue(CompressionProp, ImageDataCompression.None);
		this.SetValue(DataOffsetProp, 0L);
		this.SetValue(SourceInsetsProp, PixelInsets.Empty);
		this.SetValue(TileHeightProp, 0);
		this.SetValue(TileWidthProp, 0);
		this.SetValue(FrameNumberProp, 1);
		this.SetValue(FramePaddingSizeProp, 0L);
		this.SetValue(IsOpeningSourceProp, false);
		this.SetValue(IsSourceOpenedProp, true);
		this.canOpenSource.Update(true);
		this.SetValue(SourceSizeStringProp, source.Size.ToFileSizeString());
		this.UpdateCanSaveDeleteProfile();
		this.UpdateDirectoryFileListSourceFiles();

		// apply base exposure and RGB gains of the user-defined profile which is kept selected, they may have been changed since the profile was applied
		var profile = this.Profile;
		if (profile.Type == ImageRenderingProfileType.UserDefined)
		{
			if (this.IsBaseExposureSupported)
				this.SetValue(BaseExposureProp, profile.BaseExposure);
			if (this.IsRgbGainSupported)
			{
				this.SetValue(RedColorGainProp, profile.RedColorGain);
				this.SetValue(GreenColorGainProp, profile.GreenColorGain);
				this.SetValue(BlueColorGainProp, profile.BlueColorGain);
			}
		}

		// apply profile
		applyProfile();

		// show the thumbnail embedded in the source as placeholder until the image is rendered, or load one from the thumbnails of files if no thumbnail is embedded
		this.ShowEmbeddedThumbnail();
		if (this.Profile is { Type: ImageRenderingProfileType.FileFormat, Thumbnail: null } fileFormatProfile
		    && this.imageDataSource is FileImageDataSource
		    && this.SourceFileName is string sourceFileName)
		{
			this.fallbackThumbnailCancellationTokenSource = new();
			_ = this.LoadFallbackThumbnailAsync(fileFormatProfile, sourceFileName, this.fallbackThumbnailCancellationTokenSource.Token);
		}

		// render image
		if (this.Settings.GetValueOrDefault(SettingKeys.EvaluateImageDimensionsAfterOpeningSourceFile) && this.Profile.Type == ImageRenderingProfileType.Default)
		{
			this.isImageDimensionsEvaluationNeeded = true;
			this.isImagePlaneOptionsResetNeeded = true;
		}
		if (this.IsActivated)
			this.renderImageAction.Reschedule();
		else
			this.renderImageAction.Cancel();

		// update zooming state
		this.UpdateCanZoomInOut();
	}


	// Complete current smooth zooming.
	void CompleteZooming(bool resetIsZooming)
	{
		if (this.imageScalingAnimator is null)
			return;
		this.imageScalingAnimator.Cancel();
		this.imageScalingAnimator = null;
		if (resetIsZooming)
			this.SetValue(IsZoomingProp, false);
	}


	/// <summary>
	/// Get or set compression of data starting from <see cref="DataOffset"/>.
	/// </summary>
	/// <remarks>Rendering fails when the compression is not <see cref="ImageDataCompression.None"/> but <see cref="IsCompressionSupported"/> is false.</remarks>
	public ImageDataCompression Compression
	{
		get => this.GetValue(CompressionProp);
		set => this.SetValue(CompressionProp, value);
	}


	/// <summary>
	/// Get or set contrast adjustment.
	/// </summary>
	public double ContrastAdjustment
	{
		get => this.GetValue(ContrastAdjustmentProp);
		set => this.SetValue(ContrastAdjustmentProp, value);
	}


	// Convert color space asynchronously.
	async Task<ImageFrame?> ConvertColorSpaceAsync(ImageFrame src, ColorSpace srcColorSpace, ColorSpace destColorSpace, CancellationToken cancellationToken)
	{
		// check state
		if (this.GetValue(IsConvertingColorSpaceProp))
		{
			this.Logger.LogError("Previous color space conversion is not completed yet");
			return null;
		}

		// update state, the state is kept until the conversion completes or unwinds so that it is not reported as completed while it is still being cancelled
		var completionSource = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		this.colorSpaceConversionCompletionSource = completionSource;
		this.SetValue(IsConvertingColorSpaceProp, true);
		try
		{
			// allocate frame
			var isReusingImageFrame = false;
			var colorSpaceConvertedImageFrame = this.colorSpaceConvertedImageFrame;
			if (colorSpaceConvertedImageFrame is not null
			    && colorSpaceConvertedImageFrame.BitmapBuffer.Width == src.BitmapBuffer.Width
			    && colorSpaceConvertedImageFrame.BitmapBuffer.Height == src.BitmapBuffer.Height
			    && colorSpaceConvertedImageFrame.BitmapBuffer.Format == src.BitmapBuffer.Format)
			{
				if (this.Application.IsDebugMode)
					this.Logger.LogDebug("Reuse color space converted image frame, size: {width}x{height}", src.BitmapBuffer.Width, src.BitmapBuffer.Height);
				colorSpaceConvertedImageFrame.BitmapBuffer.ColorSpace = destColorSpace;
				isReusingImageFrame = true;
			}
			else
			{
				if (this.Application.IsDebugMode)
					this.Logger.LogWarning("Allocate color space converted image frame, size: {width}x{height}", src.BitmapBuffer.Width, src.BitmapBuffer.Height);
				colorSpaceConvertedImageFrame = await this.AllocateRenderedImageFrame(src.FrameNumber, src.BitmapBuffer.Format, destColorSpace, src.BitmapBuffer.Width, src.BitmapBuffer.Height);
				if (colorSpaceConvertedImageFrame is null)
				{
					if (cancellationToken.IsCancellationRequested)
					{
						this.Logger.LogWarning("Color space conversion has been cancelled");
						cancellationToken.ThrowIfCancellationRequested();
					}
					this.Logger.LogError("Unable to allocate image frame for color space conversion");
					this.SetValue(InsufficientMemoryForRenderedImageProp, true);
					return null;
				}
			}

			// convert the frame, release it unless it is handed over to the caller
			var isImageFrameHandedOver = false;
			try
			{
				// give up if the conversion has been cancelled before it starts
				cancellationToken.ThrowIfCancellationRequested();

				// convert color space
				this.Logger.LogTrace("Convert color space from {s} to {d}", srcColorSpace, destColorSpace);
				await src.BitmapBuffer.ConvertToColorSpaceAsync(colorSpaceConvertedImageFrame.BitmapBuffer, this.UseLinearColorSpace, false, cancellationToken);
				colorSpaceConvertedImageFrame.RenderingResult = src.RenderingResult;
				colorSpaceConvertedImageFrame.SourceRegion = src.SourceRegion;

				// generate histogram
				using (var sourceRegionBitmapBuffer = colorSpaceConvertedImageFrame.ShareSourceRegion())
					colorSpaceConvertedImageFrame.Histograms = await BitmapHistograms.CreateAsync(sourceRegionBitmapBuffer, this.SourceImageEffectiveBits, cancellationToken);

				// give up if the conversion has been cancelled while converting, such as by closing the source, which may have released the frame reused from the session
				cancellationToken.ThrowIfCancellationRequested();

				// complete
				this.Logger.LogTrace("Color space converted");
				isImageFrameHandedOver = true;
				return colorSpaceConvertedImageFrame;
			}
			catch (OperationCanceledException)
			{
				this.Logger.LogWarning("Color space conversion has been cancelled");
				throw;
			}
			finally
			{
				// the frame allocated by this conversion is owned by it until the caller takes it, the frame reused from the session is owned by the session
				if (!isImageFrameHandedOver && !isReusingImageFrame)
					colorSpaceConvertedImageFrame.Dispose();
			}
		}
		finally
		{
			this.colorSpaceConversionCompletionSource = null;
			if (!this.IsDisposed)
				this.ResetValue(IsConvertingColorSpaceProp);
			completionSource.TrySetResult();
		}
	}


	/// <summary>
	/// Get or set custom title.
	/// </summary>
	public string? CustomTitle
    {
		get => this.GetValue(CustomTitleProp);
		set => this.SetValue(CustomTitleProp, value);
    }


	/// <summary>
	/// Get or set offset to first byte of data to render image.
	/// </summary>
	public long DataOffset
	{
		get => this.GetValue(DataOffsetProp);
		set => this.SetValue(DataOffsetProp, value);
	}


	// Deactivate.
	void Deactivate(ActivationToken token)
	{
		// check state
		this.VerifyAccess();
		if (this.IsDisposed)
			return;

		// remove token
		if (!this.activationTokens.Remove(token) || this.activationTokens.IsNotEmpty())
			return;

		// deactivate
		this.Logger.LogDebug("Deactivate");
		this.SetValue(IsActivatedProp, false);

		// stop frame playback while the session is not active
		this.StopPlayingFrames();

		// hibernate directly, the hibernation completes after the rendering being cancelled completes so it is not waited for here
		if (!this.HasRenderedImage)
		{
			this.Logger.LogWarning("No rendered image before deactivation, hibernate the session");
			_ = this.HibernateAsync();
		}
	}


	// Delete current profile.
	void DeleteProfile()
	{
		// check state
		if (!this.canSaveOrDeleteProfile.Value)
			return;
		var profile = this.Profile;
		if (profile.Type != ImageRenderingProfileType.UserDefined)
		{
			this.Logger.LogError("Cannot delete non user defined profile");
			return;
		}

		// remove profile
		this.SwitchToProfileWithoutApplying(ImageRenderingProfile.Default);
		ImageRenderingProfiles.RemoveUserDefinedProfile(profile);
		profile.Dispose();
	}


	/// <summary>
	/// Command to delete current profile.
	/// </summary>
	public ICommand DeleteProfileCommand { get; }


	// Perform demosaicing on the image rendered with bayer filter pattern. The destination buffer is the same buffer as the source one unless the algorithm requires a dedicated buffer to receive the result.
	async Task DemosaicImageAsync(DemosaicingAlgorithm algorithm, IBitmapBuffer srcBuffer, IBitmapBuffer destBuffer, Memory<byte> workingBuffer, ImageRenderingOptions renderingOptions, CancellationToken cancellationToken)
	{
		// check state
		if (srcBuffer.Format != destBuffer.Format || srcBuffer.Width != destBuffer.Width || srcBuffer.Height != destBuffer.Height)
			throw new ArgumentException("Format or dimensions of source and destination buffers of demosaicing are different.");
		if (srcBuffer.IsBufferSharedWith(destBuffer) && algorithm.CheckOutputBufferRequirement(renderingOptions, srcBuffer.Width, srcBuffer.Height) == OutputBufferRequirement.Required)
			throw new ArgumentException($"In-place demosaicing is not supported by '{algorithm.Id}'.");

		// prepare
		var bayerPattern = renderingOptions.BayerPattern;
		var colorComponentSelector = bayerPattern.CreateColorComponentSelector();
		var stopwatch = Stopwatch.StartNew();

		// perform demosaicing
		using var sharedSrcBuffer = srcBuffer.Share();
		using var sharedDestBuffer = destBuffer.Share();
		await Task.Run(() => algorithm.Demosaic(sharedSrcBuffer, sharedDestBuffer, bayerPattern, colorComponentSelector, workingBuffer, renderingOptions, cancellationToken), cancellationToken);
		cancellationToken.ThrowIfCancellationRequested();

		// complete
		stopwatch.Stop();
		this.Logger.LogTrace("Demosaic: {algorithm} [ok], time: {duration} ms", algorithm.Id, stopwatch.ElapsedMilliseconds);
	}


	/// <summary>
	/// Get or set whether demosaicing is needed to be performed or not.
	/// </summary>
	/// <remarks>The property is the on/off view of <see cref="DemosaicingAlgorithm"/>, setting it to true selects <see cref="Media.Demosaicing.DemosaicingAlgorithms.Default"/>.</remarks>
	public bool Demosaicing
	{
		get => this.DemosaicingAlgorithm != Media.Demosaicing.DemosaicingAlgorithms.Bypass;
		set => this.SetValue(DemosaicingAlgorithmProp, value ? Media.Demosaicing.DemosaicingAlgorithms.Default : Media.Demosaicing.DemosaicingAlgorithms.Bypass);
	}


	/// <summary>
	/// Get or set <see cref="DemosaicingAlgorithm"/> to perform demosaicing.
	/// </summary>
	/// <remarks><see cref="Media.Demosaicing.DemosaicingAlgorithms.Bypass"/> means that demosaicing will not be performed.</remarks>
	public DemosaicingAlgorithm DemosaicingAlgorithm
	{
		get => this.GetValue(DemosaicingAlgorithmProp);
		set => this.SetValue(DemosaicingAlgorithmProp, value);
	}


	/// <summary>
	/// Get list of <see cref="DemosaicingAlgorithm"/>s which support the current <see cref="BayerPattern"/>.
	/// </summary>
	/// <remarks>The list is the subset of <see cref="Media.Demosaicing.DemosaicingAlgorithms.All"/> to be selected by user, an algorithm which doesn't support the pattern is excluded instead of falling back to another behavior silently.</remarks>
	public IList<DemosaicingAlgorithm> DemosaicingAlgorithms { get; }


	/// <summary>
	/// Get view-model of the list of files in the directory of the source.
	/// </summary>
	public DirectoryFileListViewModel DirectoryFileList { get; }


	// Dispose.
	protected override void Dispose(bool disposing)
	{
		// close source file
		if (disposing)
			this.CloseSource(true);

		// stop listing files in directory of source
		if (disposing)
			this.DirectoryFileList.Dispose();

		// detach from application
		this.Application.PropertyChanged -= this.OnApplicationPropertyChanged;

		// detach from image renderer
		this.GetValue(ImageRendererProp)?.Let(it => it.PropertyChanged -= this.OnImageRendererPropertyChanged);

		// detach from profiles
		((INotifyCollectionChanged)ImageRenderingProfiles.UserDefinedProfiles).CollectionChanged -= this.OnUserDefinedProfilesChanged;
		foreach (var profile in this.profiles)
			profile.PropertyChanged -= this.OnProfilePropertyChanged;
		
		// detach from color spaces
		(ColorSpace.AllColorSpaces as INotifyCollectionChanged)?.Let(it =>
			it.CollectionChanged -= this.OnAllColorSpacesChanged);

		// detach from demosaicing algorithms
		(Media.Demosaicing.DemosaicingAlgorithms.All as INotifyCollectionChanged)?.Let(it =>
			it.CollectionChanged -= this.OnAllDemosaicingAlgorithmsChanged);

		// release color tables
		this.alphaColorTable = this.alphaColorTable.DisposeAndReturnNull();
		this.blueColorTable = this.blueColorTable.DisposeAndReturnNull();
		this.greenColorTable = this.greenColorTable.DisposeAndReturnNull();
		this.redColorTable = this.redColorTable.DisposeAndReturnNull();

		// detach from shared rendered images memory usage
		this.sharedRenderedImagesMemoryUsageObserverToken.Dispose();

		// remove event handlers
		if (!disposing)
			ColorSpace.RemovingUserDefinedColorSpace -= this.OnRemovingUserDefinedColorSpace;

		// call super
		base.Dispose(disposing);
	}


	// Release the filtered image and the frames cached for filtering. The caller needs to make sure that no filtering is in progress.
	void DisposeFilteredImage()
	{
		// check state
		if (this.filteredImageFrame is null)
			return;

		// release the images
		this.SetValue(HistogramsProp, null);
		this.SetValue(QuarterSizeRenderedImageProp, null);
		this.SetValue(RenderedImageProp, null);
		foreach (var cachedFrame in this.cachedFilteredImageFrames)
			cachedFrame.Dispose();
		this.cachedFilteredImageFrames.Clear();
		this.filteredImageFrame = this.filteredImageFrame.DisposeAndReturnNull();
	}


	// Release the rendered image and the frame converted from it. The caller needs to make sure that no rendering is in progress.
	void DisposeRenderedImage()
	{
		// release the frame and the buffer cached for demosaicing, they are released even if no rendered image is kept because nothing else can reach them
		this.cachedMosaicImageFrame = this.cachedMosaicImageFrame.DisposeAndReturnNull();
		this.cachedWorkingBuffer = this.cachedWorkingBuffer.DisposeAndReturnNull();

		// check state
		if (this.renderedImageFrame is null)
			return;

		// release the images
		this.SetValue(HistogramsProp, null);
		this.SetValue(QuarterSizeRenderedImageProp, null);
		this.SetValue(RenderedImageProp, null);
		this.canSelectFilterParams.Update(false);
		this.canSelectRgbGain.Update(false);
		this.renderedImageFrame = this.renderedImageFrame.DisposeAndReturnNull();
		this.colorSpaceConvertedImageFrame = this.colorSpaceConvertedImageFrame.DisposeAndReturnNull();
	}


	/// <summary>
	/// Get or set effective bits on 1st image plane.
	/// </summary>
	public int EffectiveBits1
	{
		get => this.effectiveBits[0];
		set => this.ChangeEffectiveBits(0, value);
	}


	/// <summary>
	/// Get or set effective bits on 2nd image plane.
	/// </summary>
	public int EffectiveBits2
	{
		get => this.effectiveBits[1];
		set => this.ChangeEffectiveBits(1, value);
	}


	/// <summary>
	/// Get or set effective bits on 3rd image plane.
	/// </summary>
	public int EffectiveBits3
	{
		get => this.effectiveBits[2];
		set => this.ChangeEffectiveBits(2, value);
	}


	// Evaluate image dimensions.
	void EvaluateImageDimensions(AspectRatio aspectRatio)
	{
		// check state, dimensions are evaluated by data of single frame
		var imageDataSource = this.frameImageDataSource ?? this.imageDataSource;
		if (imageDataSource is null or IMultiFrameImageDataSource)
			return;

		// evaluate
		this.ImageRenderer.EvaluateDimensions(imageDataSource, aspectRatio)?.Also((ref it) =>
		{
			if (this.ImageWidth != it.Width || this.ImageHeight != it.Height)
			{
				this.ImageWidth = it.Width;
				this.ImageHeight = it.Height;
				this.isImagePlaneOptionsResetNeeded = true;
				this.renderImageAction.ExecuteIfScheduled();
			}
		});
	}


	/// <summary>
	/// Command for image dimension evaluation.
	/// </summary>
	public ICommand EvaluateImageDimensionsCommand { get; }


	// Filter image.
	async Task FilterImage()
	{
		// check state
		if (!this.IsFilteringRenderedImageNeeded)
			return;

		// cancel current filtering and wait for the completion of the filtering being cancelled
		var requestId = ++this.imageFilteringRequestId;
		await this.CancelFilteringImageAsync();
		if (this.IsDisposed)
			return;
		if (requestId != this.imageFilteringRequestId)
		{
			this.Logger.LogWarning("Give up filtering image, a newer filtering has been requested while waiting for the cancellation");
			return;
		}

		// check state again, the state may have been changed while waiting for the cancellation
		if (!this.IsFilteringRenderedImageNeeded)
			return;
		var renderedImageFrame = this.SelectImageFrameToFilter();
		if (renderedImageFrame is null)
			return;

		// filter, then release whoever is waiting for the completion of this filtering
		var completionSource = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		this.imageFilteringCompletionSource = completionSource;
		this.SetValue(IsFilteringRenderedImageProp, true);
		try
		{
			await this.FilterImageCore(renderedImageFrame);
		}
		finally
		{
			this.imageFilteringCompletionSource = null;
			if (!this.IsDisposed)
				this.SetValue(IsFilteringRenderedImageProp, false);
			completionSource.TrySetResult();
		}
	}


	// Filter image according to current state, after the state has been checked by FilterImage().
	async Task FilterImageCore(ImageFrame renderedImageFrame)
	{
		// log
		if (this.Application.IsDebugMode)
			this.Logger.LogTrace("Start filtering image");

		// prepare
		CancellationTokenSource cancellationTokenSource = new();
		this.imageFilteringCancellationTokenSource = cancellationTokenSource;
		this.canSaveFilteredImage.Update(false);
		var isColorSpaceConverted = renderedImageFrame == this.colorSpaceConvertedImageFrame;

		// check filters needed
		var filterCount = 0;
		var isLuminanceLutFilterNeeded = false;
		var isColorLutFilterNeeded = false;
		var isSaturationFilterNeeded = false;
		var isGrayscaleFilterNeeded = false;
		if (this.canResetBrightnessAdjustment.Value 
			|| this.canResetContrastAdjustment.Value
			|| this.canResetHighlightAdjustment.Value
			|| this.canResetShadowAdjustment.Value)
		{
			isLuminanceLutFilterNeeded = true;
			++filterCount;
		}
		if (this.canResetSaturationAdjustment.Value 
			|| this.canResetVibranceAdjustment.Value)
		{
			isSaturationFilterNeeded = true;
			++filterCount;
		}
		if (this.canResetColorAdjustment.Value
			|| this.canResetTintAdjustment.Value
			|| this.canResetWarmthAdjustment.Value)
		{
			isColorLutFilterNeeded = true;
			++filterCount;
		}
		if (this.IsGrayscaleFilterEnabled && this.IsGrayscaleFilterSupported)
		{
			isGrayscaleFilterNeeded = true;
			++filterCount;
		}

		// release cached frames which is not suitable
		var width = renderedImageFrame.BitmapBuffer.Width;
		var height = renderedImageFrame.BitmapBuffer.Height;
		var format = renderedImageFrame.BitmapBuffer.Format;
		for (var i = this.cachedFilteredImageFrames.Count - 1; i >= 0; --i)
		{
			var cachedFrame = this.cachedFilteredImageFrames[i];
			if (cachedFrame.BitmapBuffer.Width != width 
				|| cachedFrame.BitmapBuffer.Height != height
				|| cachedFrame.BitmapBuffer.Format != format)
            {
				if (this.Application.IsDebugMode)
					this.Logger.LogTrace("Released cached filtered image frame, size: {width}x{height}", cachedFrame.BitmapBuffer.Width, cachedFrame.BitmapBuffer.Height);
				this.cachedFilteredImageFrames.RemoveAt(i);
				cachedFrame.Dispose();
            }
		}

		// allocate frames
		ImageFrame? filteredImageFrame1;
		var cachedFrameCount = this.cachedFilteredImageFrames.Count;
		if (cachedFrameCount > 0)
		{
			if (this.Application.IsDebugMode)
				this.Logger.LogTrace("Use cached filtered image frame 1");
			filteredImageFrame1 = this.cachedFilteredImageFrames[cachedFrameCount - 1];
			this.cachedFilteredImageFrames.RemoveAt(cachedFrameCount - 1);
		}
		else
        {
			if (this.Application.IsDebugMode)
				this.Logger.LogWarning("Allocate filtered image frame 1, size: {width}x{height}", width, height);
			filteredImageFrame1 = await this.AllocateFilteredImageFrame(renderedImageFrame);
		}
		if (filteredImageFrame1 is null)
		{
			if (!cancellationTokenSource.IsCancellationRequested)
			{
				this.imageFilteringCancellationTokenSource = null;
				this.SetValue(InsufficientMemoryForRenderedImageProp, this.IsActivated);
				Global.RunWithoutError(() => _ = this.ReportRenderedImageAsync(cancellationTokenSource));
				if (!this.IsActivated && !this.IsHibernated)
				{
					this.Logger.LogWarning("Unable to allocate filtered image frame after deactivation, hibernate the session");
					_ = this.HibernateAsync(); // the images are released after this filtering completes, waiting for it here would wait for this filtering itself
				}
			}
			else
				this.Logger.LogWarning("Filtering image has been cancelled");
			return;
		}
		var filteredImageFrame2 = (ImageFrame?)null;
		if (filterCount > 1)
		{
			cachedFrameCount = this.cachedFilteredImageFrames.Count;
			if (cachedFrameCount > 0)
			{
				if (this.Application.IsDebugMode)
					this.Logger.LogTrace("Use cached filtered image frame 2");
				filteredImageFrame2 = this.cachedFilteredImageFrames[cachedFrameCount - 1];
				this.cachedFilteredImageFrames.RemoveAt(cachedFrameCount - 1);
			}
			else
			{
				if (this.Application.IsDebugMode)
					this.Logger.LogWarning("Allocate filtered image frame 2, size: {width}x{height}", width, height);
				filteredImageFrame2 = await this.AllocateFilteredImageFrame(renderedImageFrame);
			}
			if (filteredImageFrame2 is null)
			{
				if (!cancellationTokenSource.IsCancellationRequested)
				{
					this.imageFilteringCancellationTokenSource = null;
					this.SetValue(InsufficientMemoryForRenderedImageProp, true);
					Global.RunWithoutError(() => _ = this.ReportRenderedImageAsync(cancellationTokenSource));
				}
				else
					this.Logger.LogWarning("Filtering image has been cancelled");
				filteredImageFrame1.Dispose();
				return;
			}
		}
		var sourceImageFrame = renderedImageFrame;
		var resultImageFrame = filteredImageFrame1;
		var failedToApply = false;
		this.SetValue(InsufficientMemoryForRenderedImageProp, false);

		// prepare for performance check
		var stopwatch = this.Application.IsDebugMode ? new Stopwatch() : null;

		// get transfer functions and luminance weights of colors of the frame
		var (toLinear, fromLinear) = SelectColorTransferFunctions(renderedImageFrame, isColorSpaceConverted);
		var luminanceWeights = ToneCurveImageFilter.SelectLuminanceWeights(renderedImageFrame.BitmapBuffer.ColorSpace);

		// apply color LUT filter
		if (!failedToApply && isColorLutFilterNeeded)
		{
			// prepare LUT
			var rLut = ColorLut.ObtainIdentity(renderedImageFrame.BitmapBuffer.Format);
			var gLut = ColorLut.ObtainIdentity(renderedImageFrame.BitmapBuffer.Format);
			var bLut = ColorLut.ObtainIdentity(renderedImageFrame.BitmapBuffer.Format);
			try
			{
				// apply warmth and tint to linear color
				stopwatch?.Restart();
				if (this.canResetTintAdjustment.Value || this.canResetWarmthAdjustment.Value)
				{
					var warmth = this.canResetWarmthAdjustment.Value ? this.WarmthAdjustment : 0;
					var tint = this.canResetTintAdjustment.Value ? this.TintAdjustment : 0;
					var (rGain, gGain, bGain) = ColorLut.SelectWhiteBalanceGains(warmth, tint, luminanceWeights);
					await ColorLut.GainTransformAsync(rLut, rGain, toLinear, fromLinear, cancellationTokenSource.Token);
					await ColorLut.GainTransformAsync(gLut, gGain, toLinear, fromLinear, cancellationTokenSource.Token);
					await ColorLut.GainTransformAsync(bLut, bGain, toLinear, fromLinear, cancellationTokenSource.Token);
				}

				// apply RGB adjustment
				if (this.canResetColorAdjustment.Value)
				{
					unsafe
					{
						var rFactor = this.RedColorAdjustment.Let(it => it > 0.001 ? it + 1 : -1 / (it - 1));
						var gFactor = this.GreenColorAdjustment.Let(it => it > 0.001 ? it + 1 : -1 / (it - 1));
						var bFactor = this.BlueColorAdjustment.Let(it => it > 0.001 ? it + 1 : -1 / (it - 1));
						var correction = 1 / ImageProcessing.SelectRgbToLuminanceConversion()(rFactor, gFactor, bFactor);
						rFactor *= correction;
						gFactor *= correction;
						bFactor *= correction;
						ColorLut.Multiply(rLut, rFactor);
						ColorLut.Multiply(gLut, gFactor);
						ColorLut.Multiply(bLut, bFactor);
					}
				}

				// report time
				if (stopwatch is not null)
					this.Logger.LogTrace("Take {ms} ms to prepare color LUT", stopwatch.ElapsedMilliseconds);
			}
			catch (Exception ex)
			{
				if (!cancellationTokenSource.IsCancellationRequested)
					this.Logger.LogError(ex, "Failed to prepare color LUT to filter image");
				else if (this.Application.IsDebugMode)
					this.Logger.LogWarning("Filtering cancelled when preparing color LUT");
			}

			// apply filter
			var parameters = new ColorLutImageFilter.Params()
			{
				RedLookupTable = rLut,
				GreenLookupTable = gLut,
				BlueLookupTable = bLut,
				AlphaLookupTable = ColorLut.ObtainReadOnlyIdentity(renderedImageFrame.BitmapBuffer.Format)
			};
			stopwatch?.Restart();
			if (await this.ApplyImageFilterAsync(new ColorLutImageFilter(), sourceImageFrame.AsNonNull(), resultImageFrame.AsNonNull(), parameters, cancellationTokenSource.Token))
			{
				if (stopwatch is not null)
					this.Logger.LogTrace("Take {ms} ms to apply color LUT filter", stopwatch.ElapsedMilliseconds);
				if (sourceImageFrame == renderedImageFrame)
				{
					sourceImageFrame = resultImageFrame;
					resultImageFrame = filteredImageFrame2;
				}
				else
					(sourceImageFrame, resultImageFrame) = (resultImageFrame, sourceImageFrame);
			}
			else
				failedToApply = true;
			ColorLut.Recycle(rLut);
			ColorLut.Recycle(gLut);
			ColorLut.Recycle(bLut);
		}

		// apply saturation filter
		if (!failedToApply && isSaturationFilterNeeded)
		{
			var parameters = new SaturationImageFilter.Params()
			{
				Saturation = this.SaturationAdjustment,
				Vibrance = this.VibranceAdjustment,
			};
			stopwatch?.Restart();
			if (await this.ApplyImageFilterAsync(new SaturationImageFilter(), sourceImageFrame.AsNonNull(), resultImageFrame.AsNonNull(), parameters, cancellationTokenSource.Token))
			{
				if (stopwatch is not null)
					this.Logger.LogTrace("Take {ms} ms to apply saturation filter", stopwatch.ElapsedMilliseconds);
				if (sourceImageFrame == renderedImageFrame)
				{
					sourceImageFrame = resultImageFrame;
					resultImageFrame = filteredImageFrame2;
				}
				else
					(sourceImageFrame, resultImageFrame) = (resultImageFrame, sourceImageFrame);
			}
			else
				failedToApply = true;
		}

		// apply luminance LUT filter
		if (!failedToApply && isLuminanceLutFilterNeeded)
		{
			// prepare LUT
			var lut = ColorLut.ObtainIdentity(renderedImageFrame.BitmapBuffer.Format);
			try
			{
				stopwatch?.Restart();
				if (this.canResetBrightnessAdjustment.Value)
					await ColorLut.BrightnessTransformAsync(lut, this.BrightnessAdjustment, toLinear, fromLinear, cancellationTokenSource.Token);
				if (this.canResetContrastAdjustment.Value)
					await ColorLut.ContrastTransformAsync(lut, this.ContrastAdjustment, toLinear, fromLinear, cancellationTokenSource.Token);
				if (this.canResetHighlightAdjustment.Value)
					await ColorLut.HighlightTransformAsync(lut, this.HighlightAdjustment, toLinear, fromLinear, cancellationTokenSource.Token);
				if (this.canResetShadowAdjustment.Value)
					await ColorLut.ShadowTransformAsync(lut, this.ShadowAdjustment, toLinear, fromLinear, cancellationTokenSource.Token);
				if (stopwatch is not null)
					this.Logger.LogTrace("Take {ms} ms to prepare luminance LUT", stopwatch.ElapsedMilliseconds);
			}
			catch (Exception ex)
			{
				if (!cancellationTokenSource.IsCancellationRequested)
					this.Logger.LogError(ex, "Failed to prepare luminance LUT to filter image");
				else if (this.Application.IsDebugMode)
					this.Logger.LogWarning("Filtering cancelled when preparing luminance LUT");
			}

			// apply filter
			var parameters = new ToneCurveImageFilter.Params()
			{
				ColorTransferFuncFromLinear = fromLinear,
				ColorTransferFuncToLinear = toLinear,
				LookupTable = lut,
				LuminanceWeights = luminanceWeights,
			};
			stopwatch?.Restart();
			if (await this.ApplyImageFilterAsync(new ToneCurveImageFilter(), sourceImageFrame.AsNonNull(), resultImageFrame.AsNonNull(), parameters, cancellationTokenSource.Token))
			{
				if (stopwatch is not null)
					this.Logger.LogTrace("Take {ms} ms to apply tone curve filter", stopwatch.ElapsedMilliseconds);
				if (sourceImageFrame == renderedImageFrame)
				{
					sourceImageFrame = resultImageFrame;
					resultImageFrame = filteredImageFrame2;
				}
				else
					(sourceImageFrame, resultImageFrame) = (resultImageFrame, sourceImageFrame);
			}
			else
				failedToApply = true;
			ColorLut.Recycle(lut);
		}

		// apply grayscale filter
		if (!failedToApply && isGrayscaleFilterNeeded)
		{
			stopwatch?.Restart();
			if (await this.ApplyImageFilterAsync(new LuminanceImageFilter(), sourceImageFrame.AsNonNull(), resultImageFrame.AsNonNull(), cancellationTokenSource.Token))
			{
				if (stopwatch is not null)
					this.Logger.LogTrace("Take {ms} ms to apply grayscale filter", stopwatch.ElapsedMilliseconds);
				if (sourceImageFrame == renderedImageFrame)
				{
					sourceImageFrame = resultImageFrame;
					// ReSharper disable once RedundantAssignment
					resultImageFrame = filteredImageFrame2;
				}
				else
					(sourceImageFrame, resultImageFrame) = (resultImageFrame, sourceImageFrame);
			}
			else
				failedToApply = true;
		}

		// check filtering result
		if (failedToApply)
		{
			this.cachedFilteredImageFrames.Add(filteredImageFrame1);
			if (filteredImageFrame2 is not null)
				this.cachedFilteredImageFrames.Add(filteredImageFrame2);
			if (!cancellationTokenSource.IsCancellationRequested)
			{
				this.imageFilteringCancellationTokenSource = null;
				this.SetValue(HasRenderingErrorProp, true);
				Global.RunWithoutError(() => _ = this.ReportRenderedImageAsync(cancellationTokenSource));
			}
			else if (this.Application.IsDebugMode)
				this.Logger.LogWarning("Filtering has been cancelled");
			return;
		}

		// generate histograms
		try
		{
			var filteredImageFrame = sourceImageFrame.AsNonNull();
			filteredImageFrame.BitmapBuffer.ColorSpace = renderedImageFrame.BitmapBuffer.ColorSpace;
			filteredImageFrame.IsColorLinear = renderedImageFrame.IsColorLinear;
			filteredImageFrame.SourceRegion = renderedImageFrame.SourceRegion;
			using var sourceRegionBitmapBuffer = filteredImageFrame.ShareSourceRegion();
			filteredImageFrame.Histograms = await BitmapHistograms.CreateAsync(sourceRegionBitmapBuffer, this.SourceImageEffectiveBits, cancellationTokenSource.Token);
		}
		catch (Exception ex)
		{
			if (!cancellationTokenSource.IsCancellationRequested)
				this.Logger.LogError(ex, "Failed to generate histograms for filtered image");
			else if (this.Application.IsDebugMode)
				this.Logger.LogWarning("Filtering cancelled when generating histograms");
		}

		// cancellation check
		if (cancellationTokenSource.IsCancellationRequested)
		{
			this.cachedFilteredImageFrames.Add(filteredImageFrame1);
			if (filteredImageFrame2 is not null)
				this.cachedFilteredImageFrames.Add(filteredImageFrame2);
			if (this.Application.IsDebugMode)
				this.Logger.LogWarning("Filtering cancelled");
			return;
		}

		// log
		if (this.Application.IsDebugMode)
			this.Logger.LogTrace("Complete filtering image");

		// complete
		this.imageFilteringCancellationTokenSource = null;
		if (this.filteredImageFrame is not null)
			this.cachedFilteredImageFrames.Add(this.filteredImageFrame);
		if (sourceImageFrame == filteredImageFrame1)
		{
			this.filteredImageFrame = filteredImageFrame1;
			if (filteredImageFrame2 is not null)
				this.cachedFilteredImageFrames.Add(filteredImageFrame2);
		}
		else
		{
			this.filteredImageFrame = filteredImageFrame2;
			if (filteredImageFrame1 is not null)
				this.cachedFilteredImageFrames.Add(filteredImageFrame1);
		}
		try
		{
			await this.ReportRenderedImageAsync(cancellationTokenSource);
		}
		catch (Exception ex)
		{
			if (ex is TaskCanceledException)
				return;
		}
		this.imageFilteringCancellationTokenSource = null;
	}


	/// <summary>
	/// Get size of the final image in pixels, which is the image shown in the orientation it is displayed in, or an empty size if there is no image to be shown.
	/// </summary>
	public PixelSize FinalImageSize => this.GetValue(FinalImageSizeProp);


	/// <summary>
	/// Get or set whether rendered image should be fitted into viewport or not.
	/// </summary>
	public bool FitImageToViewport
	{
		get => this.GetValue(FitImageToViewportProp);
		set => this.SetValue(FitImageToViewportProp, value);
	}


	// Flip the displayed image horizontally.
	void FlipX()
	{
		if (!this.IsSourceOpened)
			return;
		this.ToggleImageFlipping(this.IsImageDisplaySizeSwapped ? IsImageFlippedYProp : IsImageFlippedXProp);
	}


	/// <summary>
	/// Command for flipping the image horizontally as it is displayed, including its rotation.
	/// </summary>
	public ICommand FlipXCommand { get; }


	// Flip the displayed image vertically.
	void FlipY()
	{
		if (!this.IsSourceOpened)
			return;
		this.ToggleImageFlipping(this.IsImageDisplaySizeSwapped ? IsImageFlippedXProp : IsImageFlippedYProp);
	}


	/// <summary>
	/// Command for flipping the image vertically as it is displayed, including its rotation.
	/// </summary>
	public ICommand FlipYCommand { get; }


	/// <summary>
	/// Get number of frames in source file.
	/// </summary>
	public long FrameCount => this.GetValue(FrameCountProp);


	/// <summary>
	/// Get of set index of frame to render.
	/// </summary>
	public long FrameNumber
	{
		get => this.GetValue(FrameNumberProp);
		set
		{
			this.StopPlayingFrames(); // moving to frame explicitly stops playback
			this.SetValue(FrameNumberProp, value);
		}
	}


	/// <summary>
	/// Get of set padding size between frames in bytes.
	/// </summary>
	public long FramePaddingSize
	{
		get => this.GetValue(FramePaddingSizeProp);
		set => this.SetValue(FramePaddingSizeProp, value);
	}


	/// <summary>
	/// Get or set the target frame rate (frames per second) used when playing the frame sequence.
	/// </summary>
	public int FramePlaybackRate
	{
		get => this.GetValue(FramePlaybackRateProp);
		set => this.SetValue(FramePlaybackRateProp, value);
	}


	/// <summary>
	/// Get or set whether frame sequence playback loops back to the first frame after the last one.
	/// </summary>
	public bool IsFramePlaybackLooping
	{
		get => this.GetValue(IsFramePlaybackLoopingProp);
		set => this.SetValue(IsFramePlaybackLoopingProp, value);
	}


	/// <summary>
	/// Get or set whether frames are played as fast as possible, ignoring <see cref="FramePlaybackRate"/>.
	/// </summary>
	public bool IsFramePlaybackRateUnlimited
	{
		get => this.GetValue(IsFramePlaybackRateUnlimitedProp);
		set => this.SetValue(IsFramePlaybackRateUnlimitedProp, value);
	}


	/// <summary>
	/// Check whether the frame sequence is currently being played or not.
	/// </summary>
	public bool IsPlayingFrames => this.GetValue(IsPlayingFramesProp);


	/// <summary>
	/// Generate proper name for new profile according to current parameters.
	/// </summary>
	/// <returns>Name for new profile.</returns>
	public string GenerateNameForNewProfile()
	{
		// describe the image and the camera which captured it, the metadata is kept by the profile generated for the file format no matter which profile is being used
		var name = $"{this.ImageWidth}x{this.ImageHeight} [{this.ImageRenderer.Format.DisplayName}]";
		var cameraName = GetCameraNameForProfile(this.fileFormatProfile?.MediaMetadata);
		if (cameraName is not null)
			name = $"{cameraName} {name}";

		// make the name unique
		if (ImageRenderingProfiles.ValidateNewUserDefinedProfileName(name))
			return name;
		for (var i = 1; i <= 1000; ++i)
		{
			var alternativeName = $"{name} ({i})";
			if (ImageRenderingProfiles.ValidateNewUserDefinedProfileName(alternativeName))
				return alternativeName;
		}
		return "";
	}


	/// <summary>
	/// Get or set green color adjustment.
	/// </summary>
	public double GreenColorAdjustment
	{
		get => this.GetValue(GreenColorAdjustmentProp);
		set => this.SetValue(GreenColorAdjustmentProp, value);
	}


	// Get the name of camera which captured the media to be used by the name of profile, or Null if the camera is unknown.
	static string? GetCameraNameForProfile(IMediaMetadata? metadata)
	{
		// use the name which is available when the other one is unavailable
		var manufacturer = metadata?.CameraManufacturer;
		var model = metadata?.CameraModel;
		if (string.IsNullOrEmpty(model))
			return string.IsNullOrEmpty(manufacturer) ? null : manufacturer;
		if (string.IsNullOrEmpty(manufacturer))
			return model;

		// the name of model usually starts with the name of manufacturer, the name of model describes the camera by itself in that case
		return GetFirstWord(manufacturer).Equals(GetFirstWord(model), StringComparison.OrdinalIgnoreCase)
			? model
			: $"{manufacturer} {model}";
	}


	// Get size of the image being displayed, which is the size of region of source image to be shown by the placeholder before rendering any image, or null if there is no image.
	PixelSize? GetDisplayedImageSize()
	{
		// use the rendered image
		if (this.GetValue(RenderedImageProp) is { } image)
			return new PixelSize((int)(image.Size.Width + 0.5), (int)(image.Size.Height + 0.5));

		// use the region of source image
		if (!this.GetValue(IsSourceOpenedProp) || this.GetValue(IsOpeningSourceProp))
			return null;
		CheckSourceInsets(this.GetValue(SourceInsetsProp), this.GetValue(ImageWidthProp), this.GetValue(ImageHeightProp), out var region);
		return region.Width > 0 && region.Height > 0 ? region.Size : null;
	}


	/// <summary>
	/// Get the color space of the image which is saved by <see cref="SaveFilteredImageCommand"/> or <see cref="SaveRenderedImageCommand"/> when color space management is enabled.
	/// </summary>
	/// <param name="isFilteredImage">True to get color space of the image saved by <see cref="SaveFilteredImageCommand"/>.</param>
	/// <returns>Color space of the image before converting to the color space of the file.</returns>
	public ColorSpace GetColorSpaceOfImageToSave(bool isFilteredImage) =>
		isFilteredImage && this.Settings.GetValueOrDefault(SettingKeys.ColorSpaceConversionTiming) == ColorSpaceConversionTiming.BeforeApplyingFilters
			? this.ScreenColorSpace
			: this.ColorSpace;


	// Get the first word of the given string.
	static ReadOnlySpan<char> GetFirstWord(string s)
	{
		var index = s.IndexOf(' ');
		return index >= 0 ? s.AsSpan(0, index) : s.AsSpan();
	}


	/// <summary>
	/// Get or set gain of green color.
	/// </summary>
	public double GreenColorGain
	{
		get => this.GetValue(GreenColorGainProp);
		set => this.SetValue(GreenColorGainProp, value);
	}


	/// <summary>
	/// Check whether <see cref="BrightnessAdjustment"/> is non-zero or not.
	/// </summary>
	public bool HasBrightnessAdjustment => this.GetValue(HasBrightnessAdjustmentProp);


	/// <summary>
	/// Check whether at least one of <see cref="RedColorAdjustment"/>, <see cref="GreenColorAdjustment"/>, <see cref="BlueColorAdjustment"/> is non-zero or not.
	/// </summary>
	public bool HasColorAdjustment => this.GetValue(HasColorAdjustmentProp);


	/// <summary>
	/// Check whether at least one color table is applied to the current rendering or not.
	/// </summary>
	/// <remarks>The color tables define the colors to be rendered, so the effective bits of image planes are decided by the tables instead of the value set by user.</remarks>
	public bool HasColorTables => this.GetValue(HasColorTablesProp);


	/// <summary>
	/// Check whether <see cref="ContrastAdjustment"/> is non-zero or not.
	/// </summary>
	public bool HasContrastAdjustment => this.GetValue(HasContrastAdjustmentProp);


	/// <summary>
	/// Check whether <see cref="HighlightAdjustment"/> is non-zero or not.
	/// </summary>
	public bool HasHighlightAdjustment => this.GetValue(HasHighlightAdjustmentProp);


	/// <summary>
	/// Check whether <see cref="Histograms"/> is valid or not.
	/// </summary>
	public bool HasHistograms => this.GetValue(HasHistogramsProp);


	/// <summary>
	/// Check whether 1st image plane exists or not according to current <see cref="ImageRenderer"/>.
	/// </summary>
	public bool HasImagePlane1 => this.GetValue(HasImagePlane1Prop);


	/// <summary>
	/// Check whether 2nd image plane exists or not according to current <see cref="ImageRenderer"/>.
	/// </summary>
	public bool HasImagePlane2 => this.GetValue(HasImagePlane2Prop);


	/// <summary>
	/// Check whether 3rd image plane exists or not according to current <see cref="ImageRenderer"/>.
	/// </summary>
	public bool HasImagePlane3 => this.GetValue(HasImagePlane3Prop);


	/// <summary>
	/// Check whether current <see cref="Profile"/> defines lens shading which can be corrected for current <see cref="ImageRenderer"/> or not.
	/// </summary>
	public bool HasLensShading => this.GetValue(HasLensShadingProp);


	/// <summary>
	/// Check whether multiple byte orderings are supported by the format of current <see cref="ImageRenderer"/> or not.
	/// </summary>
	public bool HasMultipleByteOrderings => this.GetValue(HasMultipleByteOrderingsProp);


	/// <summary>
	/// Check whether multiple frames are contained in source file or not.
	/// </summary>
	public bool HasMultipleFrames => this.GetValue(HasMultipleFramesProp);


	/// <summary>
	/// Check whether <see cref="QuarterSizeRenderedImage"/> is non-null or not.
	/// </summary>
	public bool HasQuarterSizeRenderedImage => this.GetValue(HasQuarterSizeRenderedImageProp);


	/// <summary>
	/// Check whether <see cref="RenderedImage"/> is non-null or not.
	/// </summary>
	public bool HasRenderedImage => this.GetValue(HasRenderedImageProp);


	/// <summary>
	/// Check whether error was occurred when rendering or not.
	/// </summary>
	public bool HasRenderingError => this.GetValue(HasRenderingErrorProp);


	/// <summary>
	/// Check whether RGB gain is not 1.0 or not.
	/// </summary>
	public bool HasRgbGain => this.GetValue(HasRgbGainProp);


	/// <summary>
	/// Check whether <see cref="SaturationAdjustment"/> is non-zero or not.
	/// </summary>
	public bool HasSaturationAdjustment => this.GetValue(HasSaturationAdjustmentProp);


	/// <summary>
	/// Check whether there is a pixel selected on rendered image or not.
	/// </summary>
	public bool HasSelectedRenderedImagePixel => this.GetValue(HasSelectedRenderedImagePixelProp);


	/// <summary>
	/// Check whether <see cref="ShadowAdjustment"/> is non-zero or not.
	/// </summary>
	public bool HasShadowAdjustment => this.GetValue(HasShadowAdjustmentProp);


	/// <summary>
	/// Check whether <see cref="SourceDataSize"/> is non-zero or not.
	/// </summary>
	public bool HasSourceDataSize => this.GetValue(HasSourceDataSizeProp);


	/// <summary>
	/// Check whether <see cref="TintAdjustment"/> is non-zero or not.
	/// </summary>
	public bool HasTintAdjustment => this.GetValue(HasTintAdjustmentProp);


	/// <summary>
	/// Check whether current <see cref="Profile"/> defines a tone curve which can be applied for current <see cref="ImageRenderer"/> or not.
	/// </summary>
	public bool HasToneCurve => this.GetValue(HasToneCurveProp);


	/// <summary>
	/// Check whether <see cref="VibranceAdjustment"/> is non-zero or not.
	/// </summary>
	public bool HasVibranceAdjustment => this.GetValue(HasVibranceAdjustmentProp);


	/// <summary>
	/// Check whether <see cref="WarmthAdjustment"/> is non-zero or not.
	/// </summary>
	public bool HasWarmthAdjustment => this.GetValue(HasWarmthAdjustmentProp);


	// Hibernate another session.
	async Task<bool> HibernateAnotherSessionAsync()
	{
		var maxMemoryUsage = 0L;
		var sessionToClearRenderedImage = (Session?)null;
		foreach (var candidateSession in ((Workspace)this.Owner.AsNonNull()).Sessions)
		{
			if (candidateSession == this || candidateSession.IsActivated || candidateSession.IsHibernated)
				continue;
			if (candidateSession.RenderedImagesMemoryUsage > maxMemoryUsage)
			{
				maxMemoryUsage = candidateSession.RenderedImagesMemoryUsage;
				sessionToClearRenderedImage = candidateSession;
			}
		}
		if (sessionToClearRenderedImage is not null)
		{
			this.Logger.LogWarning("Hibernate {sessionToClearRenderedImage}", sessionToClearRenderedImage);
			if (await sessionToClearRenderedImage.HibernateAsync()) // the images of the session are released before it completes, so no extra waiting is needed for the memory to be reclaimed
				return true;
			this.Logger.LogError("Failed to hibernate {sessionToClearRenderedImage}", sessionToClearRenderedImage);
			return false;
		}
		this.Logger.LogWarning("No deactivated session to hibernate");
		return false;
	}


	// Hibernate.
	async Task<bool> HibernateAsync()
    {
		// check state
		if (this.IsDisposed || this.IsActivated)
			return false;
		if (this.IsHibernated)
			return true;

		// cancel reporting, filtering and rendering, then wait for the completion of what is being cancelled
		this.CancelReportingRenderedImage();
		await this.CancelFilteringImageAsync();
		await this.CancelRenderingImageAsync(true);

		// give up if the session has been activated or disposed while waiting, the images belong to the activated session again
		if (this.IsDisposed)
			return false;
		if (this.IsActivated)
		{
			this.Logger.LogWarning("Give up hibernation, the session has been activated");
			return false;
		}
		if (this.imageFilteringCompletionSource is not null || this.imageRenderingCompletionSource is not null)
		{
			this.Logger.LogWarning("Give up hibernation, a new rendering has been started");
			return false;
		}
		if (this.IsHibernated)
			return true;

		this.Logger.LogWarning("Hibernate");

		// update state and release the images
		this.SetValue(IsHibernatedProp, true);
		this.DisposeFilteredImage();
		this.DisposeRenderedImage();

		// complete
		return true;
    }


	/// <summary>
	/// Get or set highlight adjustment for filter.
	/// </summary>
	public double HighlightAdjustment
	{
		get => this.GetValue(HighlightAdjustmentProp);
		set => this.SetValue(HighlightAdjustmentProp, value);
	}


	/// <summary>
	/// Get histograms of <see cref="RenderedImage"/>.
	/// </summary>
	public BitmapHistograms? Histograms => this.GetValue(HistogramsProp);


	/// <summary>
	/// Get or set width of panel of histograms in pixels.
	/// </summary>
	public double HistogramsPanelSize
	{
		get => this.GetValue(HistogramsPanelSizeProp);
		set => this.SetValue(HistogramsPanelSizeProp, value);
	}


	/// <summary>
	/// Get rotation for displaying rendered image.
	/// </summary>
	public double ImageDisplayRotation => this.GetValue(ImageDisplayRotationProp);


	/// <summary>
	/// Get proper scale for displaying rendered image.
	/// </summary>
	public double ImageDisplayScale => this.GetValue(ImageDisplayScaleProp);


	/// <summary>
	/// Get proper size for displaying rendered image.
	/// </summary>
	public Size ImageDisplaySize => this.GetValue(ImageDisplaySizeProp);


	/// <summary>
	/// Get or set the requested height of <see cref="RenderedImage"/> in pixels.
	/// </summary>
	public int ImageHeight
	{
		get => this.GetValue(ImageHeightProp);
		set => this.SetValue(ImageHeightProp, value);
	}


	/// <summary>
	/// Get number of image planes according to current <see cref="ImageRenderer"/>.
	/// </summary>
	public int ImagePlaneCount => this.GetValue(ImagePlaneCountProp);


	/// <summary>
	/// Get or set <see cref="IImageRenderer"/> for rendering image from current source file.
	/// </summary>
	// ReSharper disable NullCoalescingConditionIsAlwaysNotNullAccordingToAPIContract
	public IImageRenderer ImageRenderer
	{
		get => this.GetValue(ImageRendererProp).AsNonNull();
		set => this.SetValue(ImageRendererProp, value ?? this.SelectDefaultImageRenderer());
	}
	// ReSharper restore NullCoalescingConditionIsAlwaysNotNullAccordingToAPIContract


	/// <summary>
	/// Raised when image saving completed.
	/// </summary>
	public event EventHandler<ImageSavingCompletedEventArgs>? ImageSavingCompleted;


	/// <summary>
	/// Get or set the centre of viewport of showing rendered image, as fractions of the content of the viewport.
	/// </summary>
	/// <remarks>The centre is kept by the view which shows the session, so that a view showing the session next, such as in another window, a duplicate of the session or the session restored after restarting, can show the same part of the image. It is Null while <see cref="FitImageToViewport"/> is true, and is cleared once the image is fitted to the viewport.</remarks>
	public Vector? ImageViewportCenter
	{
		get => this.GetValue(ImageViewportCenterProp);
		set => this.SetValue(ImageViewportCenterProp, value);
	}


	/// <summary>
	/// Get or set size of viewport of showing rendered image.
	/// </summary>
	public Size ImageViewportSize
	{
		get => this.GetValue(ImageViewportSizeProp);
		set => this.SetValue(ImageViewportSizeProp, value);
	}


	/// <summary>
	/// Get or set the requested width of <see cref="RenderedImage"/> in pixels.
	/// </summary>
	public int ImageWidth
	{
		get => this.GetValue(ImageWidthProp);
		set => this.SetValue(ImageWidthProp, value);
	}


	/// <summary>
	/// Value to indicate whether there is insufficient memory for rendered image or not.
	/// </summary>
	public bool InsufficientMemoryForRenderedImage => this.GetValue(InsufficientMemoryForRenderedImageProp);


	/// <summary>
	/// Check whether session is activated or not.
	/// </summary>
	public bool IsActivated => this.GetValue(IsActivatedProp);


	/// <summary>
	/// Check whether effective bits for 1st image plane is adjustable or not according to current <see cref="ImageRenderer"/>.
	/// </summary>
	public bool IsAdjustableEffectiveBits1 => this.GetValue(IsAdjustableEffectiveBits1Prop);


	/// <summary>
	/// Check whether effective bits for 2nd image plane is adjustable or not according to current <see cref="ImageRenderer"/>.
	/// </summary>
	public bool IsAdjustableEffectiveBits2 => this.GetValue(IsAdjustableEffectiveBits2Prop);


	/// <summary>
	/// Check whether effective bits for 3rd image plane is adjustable or not according to current <see cref="ImageRenderer"/>.
	/// </summary>
	public bool IsAdjustableEffectiveBits3 => this.GetValue(IsAdjustableEffectiveBits3Prop);


	/// <summary>
	/// Check whether pixel stride for 1st image plane is adjustable or not according to current <see cref="ImageRenderer"/>.
	/// </summary>
	public bool IsAdjustablePixelStride1 => this.GetValue(IsAdjustablePixelStride1Prop);


	/// <summary>
	/// Check whether pixel stride for 2nd image plane is adjustable or not according to current <see cref="ImageRenderer"/>.
	/// </summary>
	public bool IsAdjustablePixelStride2 => this.GetValue(IsAdjustablePixelStride2Prop);


	/// <summary>
	/// Check whether pixel stride for 3rd image plane is adjustable or not according to current <see cref="ImageRenderer"/>.
	/// </summary>
	public bool IsAdjustablePixelStride3 => this.GetValue(IsAdjustablePixelStride3Prop);


	/// <summary>
	/// Check whether the source image carries a meaningful alpha channel. True for ARGB-category renderers and for Compressed-category renderers whose source <see cref="FileFormat"/> is PNG, WebP, or HEIF; false otherwise.
	/// </summary>
	public bool IsAlphaChannelAvailable => this.GetValue(IsAlphaChannelAvailableProp);


	/// <summary>
	/// Check whether <see cref="BaseExposure"/> is supported by current <see cref="ImageRenderer"/> or not.
	/// </summary>
	public bool IsBaseExposureSupported => this.GetValue(IsBaseExposureSupportedProp);


	/// <summary>
	/// Check whether <see cref="BayerPattern"/> is supported by current <see cref="ImageRenderer"/> or not.
	/// </summary>
	public bool IsBayerPatternSupported =>this.GetValue(IsBayerPatternSupportedProp);


	/// <summary>
	/// Check whether brightness adjustment is supported or not.
	/// </summary>
	public bool IsBrightnessAdjustmentSupported => this.GetValue(IsBrightnessAdjustmentSupportedProp);


	/// <summary>
	/// Check whether color adjustment is supported or not.
	/// </summary>
	public bool IsColorAdjustmentSupported => this.GetValue(IsColorAdjustmentSupportedProp);


	/// <summary>
	/// Check whether color space management is enabled or not.
	/// </summary>
	public bool IsColorSpaceManagementEnabled => this.GetValue(IsColorSpaceManagementEnabledProp);


	/// <summary>
	/// Check whether image format supported by current <see cref="ImageRenderer"/> is a compressed format or not.
	/// </summary>
	public bool IsCompressedImageFormat => this.GetValue(IsCompressedImageFormatProp);


	/// <summary>
	/// Check whether current <see cref="ImageRenderer"/> accepts raw image data compressed by any <see cref="ImageDataCompression"/> other than <see cref="ImageDataCompression.None"/>.
	/// </summary>
	/// <remarks>It is about compressed raw data selected by <see cref="Compression"/>, which is different from a compressed image format such as JPEG or PNG reported by <see cref="IsCompressedImageFormat"/>.</remarks>
	public bool IsCompressionSupported => this.GetValue(IsCompressionSupportedProp);


	/// <summary>
	/// Check whether contrast adjustment is supported or not.
	/// </summary>
	public bool IsContrastAdjustmentSupported => this.GetValue(IsContrastAdjustmentSupportedProp);


	// Check whether the image in the given color space needs to be converted to the color space of screen, which is also needed by linear pixels in the color space of screen.
	bool IsConversionToScreenColorSpaceNeeded(ColorSpace colorSpace) =>
		this.IsColorSpaceManagementEnabled && colorSpace.IsConversionNeeded(this.ScreenColorSpace, this.UseLinearColorSpace, false);


	/// <summary>
	/// Check whether color space of rendered image is being converted or not.
	/// </summary>
	public bool IsConvertingColorSpace => this.GetValue(IsConvertingColorSpaceProp);


	/// <summary>
	/// Check whether demosaicing is supported by current <see cref="ImageRenderer"/> or not.
	/// </summary>
	public bool IsDemosaicingSupported => this.GetValue(IsDemosaicingSupportedProp);


	/// <summary>
	/// Check whether rendered image is being filtered or not.
	/// </summary>
	public bool IsFilteringRenderedImage => this.GetValue(IsFilteringRenderedImageProp);


	/// <summary>
	/// Check whether rendered image is needed to be filtered or not.
	/// </summary>
	public bool IsFilteringRenderedImageNeeded => this.GetValue(IsFilteringRenderedImageNeededProp);


	/// <summary>
	/// Get or set whether filter panel is visible or not.
	/// </summary>
	public bool IsFilterPanelVisible
	{
		get => this.GetValue(IsFilterPanelVisibleProp);
		set => this.SetValue(IsFilterPanelVisibleProp, value);
	}


	/// <summary>
	/// Enable or disable grayscale filter.
	/// </summary>
	public bool IsGrayscaleFilterEnabled
	{
		get => this.GetValue(IsGrayscaleFilterEnabledProp);
		set => this.SetValue(IsGrayscaleFilterEnabledProp, value);
	}


	/// <summary>
	/// Check whether grayscale filter is supported or not.
	/// </summary>
	public bool IsGrayscaleFilterSupported => this.GetValue(IsGrayscaleFilterSupportedProp);


	/// <summary>
	/// Check whether instance is hibernated or not.
	/// </summary>
	public bool IsHibernated => this.GetValue(IsHibernatedProp);


	/// <summary>
	/// Check whether highlight adjustment is supported or not.
	/// </summary>
	public bool IsHighlightAdjustmentSupported => this.GetValue(IsHighlightAdjustmentSupportedProp);


	/// <summary>
	/// Get or set whether the mean marker of histograms is visible or not.
	/// </summary>
	public bool IsHistogramMeanMarkerVisible
	{
		get => this.GetValue(IsHistogramMeanMarkerVisibleProp);
		set => this.SetValue(IsHistogramMeanMarkerVisibleProp, value);
	}


	/// <summary>
	/// Get or set whether histograms of image is visible or not
	/// </summary>
	public bool IsHistogramsVisible
	{
		get => this.GetValue(IsHistogramsVisibleProp);
		set => this.SetValue(IsHistogramsVisibleProp, value);
	}


	// Check whether width and height of the displayed image are swapped by the rotation or not.
	bool IsImageDisplaySizeSwapped => ((int)(this.GetValue(ImageDisplayRotationProp) + 0.5) % 180) != 0;


	/// <summary>
	/// Check whether displayed image is mirrored horizontally before applying the rotation or not.
	/// </summary>
	public bool IsImageFlippedX => this.GetValue(IsImageFlippedXProp);


	/// <summary>
	/// Check whether displayed image is mirrored vertically before applying the rotation or not.
	/// </summary>
	public bool IsImageFlippedY => this.GetValue(IsImageFlippedYProp);


	/// <summary>
	/// Check whether source file is being opened or not.
	/// </summary>
	public bool IsOpeningSource => this.GetValue(IsOpeningSourceProp);


	/// <summary>
	/// Check whether image is being processed or not.
	/// </summary>
	public bool IsProcessingImage => this.GetValue(IsProcessingImageProp);


	/// <summary>
	/// Check whether PixelViewer Pro is activated or not.
	/// </summary>
	public bool IsProVersionActivated => this.GetValue(IsProVersionActivatedProp);


	/// <summary>
	/// Check whether image is being rendered or not.
	/// </summary>
	public bool IsRenderingImage => this.GetValue(IsRenderingImageProp);


	/// <summary>
	/// Get or set whether panel of rendering parameters is visible or not.
	/// </summary>
	public bool IsRenderingParametersPanelVisible
    {
		get => this.GetValue(IsRenderingParametersPanelVisibleProp);
		set => this.SetValue(IsRenderingParametersPanelVisibleProp, value);
    }


	/// <summary>
	/// Check whether RGB gain is available for current <see cref="ImageRenderer"/> or not.
	/// </summary>
	public bool IsRgbGainSupported => this.GetValue(IsRgbGainSupportedProp);


	/// <summary>
	/// Check whether saturation adjustment is supported or not.
	/// </summary>
	public bool IsSaturationAdjustmentSupported => this.GetValue(IsSaturationAdjustmentSupportedProp);


	/// <summary>
	/// Check whether filtered image is being saved or not.
	/// </summary>
	public bool IsSavingFilteredImage => this.GetValue(IsSavingFilteredImageProp);


	/// <summary>
	/// Check whether at least one image is being saved or not.
	/// </summary>
	public bool IsSavingImage => this.GetValue(IsSavingImageProp);


	/// <summary>
	/// Check whether rendered image is being saved or not.
	/// </summary>
	public bool IsSavingRenderedImage => this.GetValue(IsSavingRenderedImageProp);


	/// <summary>
	/// Check whether shadow adjustment is supported or not.
	/// </summary>
	public bool IsShadowAdjustmentSupported => this.GetValue(IsShadowAdjustmentSupportedProp);


	/// <summary>
	/// Check whether source image file has been opened or not.
	/// </summary>
	public bool IsSourceOpened => this.GetValue(IsSourceOpenedProp);


	/// <summary>
	/// Check whether current source has been opened by restoring saved state rather than by user, such as restoring the state after restarting the application or duplicating the session.
	/// </summary>
	public bool IsSourceRestoredFromSavedState => this.GetValue(IsSourceRestoredFromSavedStateProp);


	/// <summary>
	/// Check whether current <see cref="ImageRenderer"/> accepts data stored as tiles.
	/// </summary>
	public bool IsTileLayoutSupported => this.GetValue(IsTileLayoutSupportedProp);


	/// <summary>
	/// Check whether vibrance adjustment is supported or not.
	/// </summary>
	public bool IsVibranceAdjustmentSupported => this.GetValue(IsVibranceAdjustmentSupportedProp);


	/// <summary>
	/// Check whether <see cref="YuvToBgraConverter"/> is supported by current <see cref="ImageRenderer"/> or not.
	/// </summary>
	public bool IsYuvToBgraConverterSupported => this.GetValue(IsYuvToBgraConverterSupportedProp);


	/// <summary>
	/// Check whether smooth zooming is on-going or not.
	/// </summary>
	public bool IsZooming => this.GetValue(IsZoomingProp);


	// Load thumbnail of the source file from ThumbnailManager to be shown as placeholder, when no thumbnail is embedded in the file.
	async Task LoadFallbackThumbnailAsync(ImageRenderingProfile profile, string fileName, CancellationToken cancellationToken)
	{
		// get thumbnail, the file has just been parsed so the providers which parse it are skipped
		ThumbnailResult result;
		try
		{
			var fileInfo = new FileInfo(fileName);
			var key = new ThumbnailKey(fileName, fileInfo.Length, fileInfo.LastWriteTimeUtc.Ticks, ThumbnailSize.Default);
			result = await ThumbnailManager.Default.GetThumbnailAsync(key, false, true, cancellationToken);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			this.Logger.LogWarning(ex, "Load fallback thumbnail: '{fileName}' [io_error]", fileName);
			return;
		}
		if (result.Thumbnail is null)
			return;

		// turn the thumbnail back to the orientation the image is stored in, the profile turns it when showing
		var thumbnail = await Task.Run(() => ThumbnailBitmaps.InvertTransform(result.Thumbnail, profile.Orientation, profile.FlipX, profile.FlipY), cancellationToken);
		cancellationToken.ThrowIfCancellationRequested();
		if (this.IsDisposed || this.Profile != profile || profile.Thumbnail is not null || this.HasRenderedImage)
			return;

		// show thumbnail
		this.Logger.LogDebug("Load fallback thumbnail: '{fileName}' [ok], size: {width}x{height}", fileName, thumbnail.PixelSize.Width, thumbnail.PixelSize.Height);
		profile.Thumbnail = thumbnail;
		this.ShowEmbeddedThumbnail();
	}


	/// <summary>
	/// Get <see cref="Geometry"/> of luminance histogram.
	/// </summary>
	public Geometry? LuminanceHistogramGeometry => this.GetValue(LuminanceHistogramGeometryProp);


	/// <summary>
	/// Command to move to first frame and render.
	/// </summary>
	public ICommand MoveToFirstFrameCommand { get; }


	/// <summary>
	/// Command to move to last frame and render.
	/// </summary>
	public ICommand MoveToLastFrameCommand { get; }


	/// <summary>
	/// Command to move to next frame and render.
	/// </summary>
	public ICommand MoveToNextFrameCommand { get; }


	/// <summary>
	/// Command to move to previous frame and render.
	/// </summary>
	public ICommand MoveToPreviousFrameCommand { get; }


	// Called when list of all color spaces changed.
	void OnAllColorSpacesChanged(object? sender, NotifyCollectionChangedEventArgs e)
	{
		switch (e.Action)
		{
			case NotifyCollectionChangedAction.Add:
				this.colorSpaces.AddAll(e.NewItems.AsNonNull().Cast<ColorSpace>());
				break;
			case NotifyCollectionChangedAction.Remove:
				this.colorSpaces.RemoveAll(e.OldItems.AsNonNull().Cast<ColorSpace>());
				break;
		}
	}


	// Called when list of all demosaicing algorithms changed.
	void OnAllDemosaicingAlgorithmsChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
		this.UpdateDemosaicingAlgorithms();
	
	
	// Called when property of application changed.
	void OnApplicationPropertyChanged(object? sender, PropertyChangedEventArgs e)
	{
		if (e.PropertyName == nameof(App.IsProVersionActivated))
			this.SetValue(IsProVersionActivatedProp, (sender as App)?.IsProVersionActivated == true);
	}


	// Called when strings updated.
	protected override void OnApplicationStringsUpdated()
	{
		base.OnApplicationStringsUpdated();
		this.UpdateTitle();
	}


	// Raise PropertyChanged event for black level.
	void OnBlackLevelChanged(int index) => this.OnPropertyChanged(index switch
	{
		0 => nameof(this.BlackLevel1),
		1 => nameof(this.BlackLevel2),
		2 => nameof(this.BlackLevel3),
		_ => throw new ArgumentOutOfRangeException(nameof(index)),
	});


	// Raise PropertyChanged event for effective bits.
	void OnEffectiveBitsChanged(int index) => this.OnPropertyChanged(index switch
	{
		0 => nameof(this.EffectiveBits1),
		1 => nameof(this.EffectiveBits2),
		2 => nameof(this.EffectiveBits3),
		_ => throw new ArgumentOutOfRangeException(nameof(index)),
	});


	// Called when property of current image renderer changed.
	void OnImageRendererPropertyChanged(object? sender, PropertyChangedEventArgs e)
	{
		// ignore event from renderer which is no longer the current one
		if (sender is not IImageRenderer imageRenderer || !ReferenceEquals(imageRenderer, this.GetValue(ImageRendererProp)))
			return;

		// apply swapped format
		switch (e.PropertyName)
		{
			case nameof(IImageRenderer.Format):
				this.isImageRenderingForced = true;
				this.ApplyImageRendererFormat(imageRenderer);
				break;
		}
	}


	// Called when owner changed.
	protected override void OnOwnerChanged(ViewModel? prevOwner, ViewModel? newOwner)
	{
		base.OnOwnerChanged(prevOwner, newOwner);
		this.effectiveScreenColorSpaceObserverToken = this.effectiveScreenColorSpaceObserverToken.DisposeAndReturnNull();
		this.effectiveScreenColorSpaceObserverToken = (newOwner as Workspace)?.GetValueAsObservable(Workspace.EffectiveScreenColorSpaceProp).Subscribe(this.effectiveScreenColorSpaceObserver);
		this.OnScreenColorSpaceChanged();
	}


	// Raise PropertyChanged event for pixel stride.
	void OnPixelStrideChanged(int index) => this.OnPropertyChanged(index switch
	{
		0 => nameof(this.PixelStride1),
		1 => nameof(this.PixelStride2),
		2 => nameof(this.PixelStride3),
		_ => throw new ArgumentOutOfRangeException(nameof(index)),
	});


	// Called when property of profile changed.
	void OnProfilePropertyChanged(object? sender, PropertyChangedEventArgs e)
	{
		if (e.PropertyName == nameof(ImageRenderingProfile.Name))
			(sender as ImageRenderingProfile)?.Let(it => this.profiles.Sort(it));
	}


	// Property changed.
	protected override void OnPropertyChanged(ObservableProperty property, object? oldValue, object? newValue)
	{
		base.OnPropertyChanged(property, oldValue, newValue);
		if (property == BayerPatternProp)
		{
			this.UpdateDemosaicingAlgorithms();
			if (this.IsBayerPatternSupported)
				this.renderImageAction.Reschedule();
		}
		else if (property == BlueColorAdjustmentProp
			|| property == GreenColorAdjustmentProp
			|| property == RedColorAdjustmentProp)
		{
			this.SetValue(HasColorAdjustmentProp, Math.Abs(this.BlueColorAdjustment) >= MinFilterParamValueDifference
				|| Math.Abs(this.GreenColorAdjustment) >= MinFilterParamValueDifference
				|| Math.Abs(this.RedColorAdjustment) >= MinFilterParamValueDifference);
			this.canResetColorAdjustment.Update(this.HasColorAdjustment && this.IsColorAdjustmentSupported);
			this.updateIsFilteringImageNeededAction.Schedule();
			this.filterImageAction.Schedule(RenderImageDelay);
		}
		else if (property == BlueColorGainProp
			|| property == GreenColorGainProp
			|| property == RedColorGainProp)
		{
			if (this.IsRgbGainSupported)
				this.renderImageAction.Reschedule(RenderImageDelay);
			this.SetValue(HasRgbGainProp, Math.Abs(this.BlueColorGain - 1) > 0.001
				|| Math.Abs(this.GreenColorGain - 1) > 0.001
				|| Math.Abs(this.RedColorGain - 1) > 0.001);
		}
		else if (property == BrightnessAdjustmentProp)
		{
			this.SetValue(HasBrightnessAdjustmentProp, Math.Abs((double)newValue.AsNonNull()) >= MinFilterParamValueDifference);
			this.canResetBrightnessAdjustment.Update(this.HasBrightnessAdjustment && this.IsBrightnessAdjustmentSupported);
			this.updateIsFilteringImageNeededAction.Schedule();
			this.filterImageAction.Schedule(RenderImageDelay);
		}
		else if (property == ByteOrderingProp)
		{
			if (this.HasMultipleByteOrderings)
				this.renderImageAction.Reschedule();
		}
		else if (property == ColorSpaceProp
			|| property == UseLinearColorSpaceProp)
		{
			if (this.IsColorSpaceManagementEnabled)
				this.renderImageAction.Reschedule();
		}
		else if (property == ContrastAdjustmentProp)
		{
			this.SetValue(HasContrastAdjustmentProp, Math.Abs((double)newValue.AsNonNull()) >= MinFilterParamValueDifference);
			this.canResetContrastAdjustment.Update(this.HasContrastAdjustment && this.IsContrastAdjustmentSupported);
			this.updateIsFilteringImageNeededAction.Schedule();
			this.filterImageAction.Schedule(RenderImageDelay);
		}
		else if (property == CustomTitleProp)
			this.UpdateTitle();
		else if (property == CompressionProp
			|| property == DataOffsetProp
			|| property == FrameNumberProp
			|| property == FramePaddingSizeProp
			|| property == ImageHeightProp
			|| property == TileHeightProp
			|| property == TileWidthProp)
		{
			if (property == ImageHeightProp)
			{
				this.SetValue(RenderedImageThumbnailProp, null);
				this.UpdatePlaceholderImageDisplaySize();
			}
			this.renderImageAction.Reschedule();
		}
		else if (property == DemosaicingAlgorithmProp)
		{
			// notify the change of on/off state of demosaicing
			this.OnPropertyChanged(nameof(this.Demosaicing));

			// re-render the image
			if (this.IsDemosaicingSupported)
				this.renderImageAction.Reschedule();
		}
		else if (property == FitImageToViewportProp)
		{
			var fitToViewport = (bool)newValue.AsNonNull();
			if (fitToViewport)
				this.ResetValue(ImageViewportCenterProp);
			this.canZoomTo.Update(!fitToViewport && this.IsSourceOpened);
			this.UpdateCanZoomInOut();
			if (!fitToViewport)
				this.ZoomTo(this.GetValue(RequestedImageDisplayScaleProp));
			else if (double.IsFinite(this.fitRenderedImageToViewportScale))
			{
				var scale = ((int)(this.GetValue(ImageDisplayRotationProp) + 0.5) % 180) == 0
					? this.fitRenderedImageToViewportScale
					: this.fitRenderedImageToViewportScaleSwapped;
				this.ZoomTo(scale);
			}
			else
				this.updateImageDisplaySizeAction.Execute();
		}
		else if (property == FrameCountProp)
		{
			this.SetValue(HasMultipleFramesProp, (long)newValue.AsNonNull() > 1);
			this.UpdateCanPlayFrames();
		}
		else if (property == FramePlaybackRateProp)
		{
			this.PersistentState.SetValue(LatestFramePlaybackRate, (int)newValue.AsNonNull());
			this.RestartFramePlaybackTimeline();
		}
		else if (property == IsFramePlaybackLoopingProp)
			this.PersistentState.SetValue(IsInitFramePlaybackLooping, (bool)newValue.AsNonNull());
		else if (property == IsFramePlaybackRateUnlimitedProp)
		{
			this.PersistentState.SetValue(IsInitFramePlaybackRateUnlimited, (bool)newValue.AsNonNull());
			this.RestartFramePlaybackTimeline();
		}
		else if (property == HasRenderingErrorProp)
		{
			if ((bool)newValue.AsNonNull())
				this.SetValue(RenderedImageThumbnailProp, null);
		}
		else if (property == HighlightAdjustmentProp)
		{
			this.SetValue(HasHighlightAdjustmentProp, Math.Abs((double)newValue.AsNonNull()) >= MinFilterParamValueDifference);
			this.canResetHighlightAdjustment.Update(this.HasHighlightAdjustment && this.IsHighlightAdjustmentSupported);
			this.updateIsFilteringImageNeededAction.Schedule();
			this.filterImageAction.Schedule(RenderImageDelay);
		}
		else if (property == HistogramsPanelSizeProp)
			this.PersistentState.SetValue(LatestHistogramsPanelSize, (int)(this.HistogramsPanelSize + 0.5));
		else if (property == HistogramsProp)
			this.SetValue(HasHistogramsProp, newValue is not null);
		else if (property == ImageDisplayRotationProp)
			this.UpdateFinalImageSize();
		else if (property == ImageRendererProp)
		{
			// detach from previous renderer, its format may be swapped when user edits it
			(oldValue as IImageRenderer)?.Let(it => it.PropertyChanged -= this.OnImageRendererPropertyChanged);

			// attach to new renderer and apply its format
			if (ImageRenderers.All.Contains(newValue))
			{
				var imageRenderer = (IImageRenderer)newValue.AsNonNull();
				imageRenderer.PropertyChanged += this.OnImageRendererPropertyChanged;
				this.ApplyImageRendererFormat(imageRenderer);
			}
			else
				this.Logger.LogError("{newValue} is not part of available image renderer list", newValue);
		}
		else if (property == ImageViewportSizeProp
			|| property == ScreenPixelDensityProp)
		{
			this.fitRenderedImageToViewportScale = double.NaN;
			this.updateImageDisplaySizeAction.Schedule();
		}
		else if (property == ImageWidthProp)
		{
			if (this.Settings.GetValueOrDefault(SettingKeys.ResetImagePlaneOptionsAfterChangingImageDimensions))
				this.isImagePlaneOptionsResetNeeded = true;
			this.SetValue(RenderedImageThumbnailProp, null);
			this.UpdatePlaceholderImageDisplaySize();
			this.renderImageAction.Reschedule();
		}
		else if (property == InsufficientMemoryForRenderedImageProp)
		{
			if ((bool)newValue.AsNonNull())
				this.SetValue(RenderedImageThumbnailProp, null);
		}
		else if (property == IsBrightnessAdjustmentSupportedProp)
		{
			this.canResetBrightnessAdjustment.Update(this.HasBrightnessAdjustment && (bool)newValue.AsNonNull());
			this.updateIsFilteringImageNeededAction.Schedule();
			this.filterImageAction.Reschedule();
		}
		else if (property == IsColorAdjustmentSupportedProp)
		{
			this.canResetColorAdjustment.Update(this.HasColorAdjustment && (bool)newValue.AsNonNull());
			this.canResetTintAdjustment.Update(this.HasTintAdjustment && (bool)newValue.AsNonNull());
			this.canResetWarmthAdjustment.Update(this.HasWarmthAdjustment && (bool)newValue.AsNonNull());
			this.updateIsFilteringImageNeededAction.Schedule();
			this.filterImageAction.Reschedule();
		}
		else if (property == IsColorSpaceManagementEnabledProp)
		{
			if (this.IsActivated)
				this.renderImageAction.Reschedule();
			else
				_ = this.ClearRenderedImageAsync();
		}
		else if (property == IsContrastAdjustmentSupportedProp)
		{
			this.canResetContrastAdjustment.Update(this.HasContrastAdjustment && (bool)newValue.AsNonNull());
			this.updateIsFilteringImageNeededAction.Schedule();
			this.filterImageAction.Reschedule();
		}
		else if (property == IsFilteringRenderedImageNeededProp)
		{
			if ((bool)newValue.AsNonNull())
				this.filterImageAction.Schedule();
			else
			{
				// report the image without filtering after the filtering being cancelled completes, whose color space conversion would make the
				// one of reporting fail and the image disappear. the filtering reports the image instead if it is needed again while waiting
				var cancellationTask = this.CancelFilteringImageAsync();
				this.SynchronizationContext.Post(async () =>
				{
					try
					{
						await cancellationTask;
						if (this.IsDisposed || this.IsFilteringRenderedImageNeeded)
							return;
						using var cancellationTokenSource = new CancellationTokenSource();
						await this.ReportRenderedImageAsync(cancellationTokenSource);
					}
					catch (Exception ex)
					{
						// an exception thrown out of the posted callback would end the process
						this.Logger.LogError(ex, "Error occurred while reporting the image without filtering");
					}
				});

				// release the filtered image
				this.filteredImageFrame = this.filteredImageFrame.DisposeAndReturnNull();

				// stop showing the image without filters, which would hide the filters applied later otherwise
				this.SetValue(ShowUnfilteredImageProp, false);
			}
		}
		else if (property == IsFilteringRenderedImageProp
			|| property == IsOpeningSourceProp
			|| property == IsRenderingImageProp)
		{
			this.updateIsProcessingImageAction.Schedule();
			if (property == IsOpeningSourceProp)
				this.UpdatePlaceholderImageDisplaySize();
			else if (property == IsRenderingImageProp && !(bool)newValue.AsNonNull())
				this.ScheduleNextFrameForPlayback(); // rendering of current frame completed, playback moves to next frame
		}
		else if (property == IsGrayscaleFilterEnabledProp
			|| property == IsGrayscaleFilterSupportedProp)
		{
			this.updateIsFilteringImageNeededAction.Schedule();
			this.filterImageAction.Schedule();
		}
		else if (property == IsHighlightAdjustmentSupportedProp)
		{
			this.canResetHighlightAdjustment.Update(this.HasHighlightAdjustment && (bool)newValue.AsNonNull());
			this.updateIsFilteringImageNeededAction.Schedule();
			this.filterImageAction.Reschedule();
		}
		else if (property == IsHistogramMeanMarkerVisibleProp)
			this.PersistentState.SetValue(IsInitHistogramMeanMarkerVisible, (bool)newValue.AsNonNull());
		else if (property == IsHistogramsVisibleProp)
			this.PersistentState.SetValue(IsInitHistogramsPanelVisible, (bool)newValue.AsNonNull());
		else if (property == IsSaturationAdjustmentSupportedProp)
		{
			this.canResetSaturationAdjustment.Update(this.HasSaturationAdjustment && (bool)newValue.AsNonNull());
			this.updateIsFilteringImageNeededAction.Schedule();
			this.filterImageAction.Reschedule();
		}
		else if (property == IsSavingFilteredImageProp
			|| property == IsSavingRenderedImageProp)
		{
			this.SetValue(IsSavingImageProp, this.IsSavingFilteredImage || this.IsSavingRenderedImage);
			this.updateIsProcessingImageAction.Schedule();
		}
		else if (property == IsShadowAdjustmentSupportedProp)
		{
			this.canResetShadowAdjustment.Update(this.HasShadowAdjustment && (bool)newValue.AsNonNull());
			this.updateIsFilteringImageNeededAction.Schedule();
			this.filterImageAction.Reschedule();
		}
		else if (property == IsSourceOpenedProp)
		{
			if (this.IsSourceOpened)
				this.updateFilterSupportingAction.Schedule();
			else
				this.updateFilterSupportingAction.Execute();
			this.UpdateCanZoomInOut();
			this.UpdatePlaceholderImageDisplaySize();
			this.UpdateCanPlayFrames();
		}
		else if (property == IsVibranceAdjustmentSupportedProp)
		{
			this.canResetVibranceAdjustment.Update(this.HasVibranceAdjustment && (bool)newValue.AsNonNull());
			this.updateIsFilteringImageNeededAction.Schedule();
			this.filterImageAction.Reschedule();
		}
		else if (property == IsYuvToBgraConverterSupportedProp)
		{
			if ((bool)newValue.AsNonNull())
			{
				this.SetValue(ColorSpaceProp, this.YuvToBgraConverter.ColorSpace);
				if (this.IsColorSpaceManagementEnabled)
					this.renderImageAction.Reschedule();
			}
		}
		else if (property == ProfileProp)
		{
			this.canApplyProfile.Update(((ImageRenderingProfile)newValue.AsNonNull()).Type != ImageRenderingProfileType.Default);
			this.ApplyProfile();
		}
		else if (property == QuarterSizeRenderedImageProp)
		{
			if (newValue is null)
			{
				this.cachedAvaQuarterSizeRenderedImage = null;
				this.avaQuarterSizeRenderedImageMemoryUsageToken = this.avaQuarterSizeRenderedImageMemoryUsageToken.DisposeAndReturnNull();
				this.cachedAvaQuarterSizeRenderedImageMemoryUsageToken = this.cachedAvaQuarterSizeRenderedImageMemoryUsageToken.DisposeAndReturnNull();
			}
			this.SetValue(HasQuarterSizeRenderedImageProp, newValue is not null);
		}
		else if (property == RenderedImageProp)
		{
			if (newValue is null)
			{
				this.cachedAvaRenderedImage = null;
				this.avaRenderedImageMemoryUsageToken = this.avaRenderedImageMemoryUsageToken.DisposeAndReturnNull();
				this.cachedAvaRenderedImageMemoryUsageToken = this.cachedAvaRenderedImageMemoryUsageToken.DisposeAndReturnNull();
			}
			this.SetValue(HasRenderedImageProp, newValue is not null);
			if (oldValue is null || newValue is null || ((IImage)oldValue).Size != ((IImage)newValue).Size)
				this.fitRenderedImageToViewportScale = double.NaN;
			this.updateImageDisplaySizeAction.Execute();
		}
		else if (property == RenderingParametersPanelSizeProp)
			this.PersistentState.SetValue(LatestRenderingParamsPanelSize, (int)(this.RenderingParametersPanelSize + 0.5));
		else if (property == RequestedImageDisplayScaleProp)
		{
			if (!this.GetValue(FitImageToViewportProp))
			{
				var scale = (double)newValue.AsNonNull();
				this.UpdateCanZoomInOut();
				if (this.imageScalingAnimator is null 
					|| Math.Abs(this.imageScalingAnimator.EndValue - scale) > 0.0001)
				{
					this.ZoomTo(scale, false);
				}
			}
		}
		else if (property == SaturationAdjustmentProp)
		{
			this.SetValue(HasSaturationAdjustmentProp, Math.Abs((double)newValue.AsNonNull()) >= MinFilterParamValueDifference);
			this.canResetSaturationAdjustment.Update(this.HasSaturationAdjustment && this.IsSaturationAdjustmentSupported);
			this.updateIsFilteringImageNeededAction.Schedule();
			this.filterImageAction.Schedule(RenderImageDelay);
		}
		else if (property == ShadowAdjustmentProp)
		{
			this.SetValue(HasShadowAdjustmentProp, Math.Abs((double)newValue.AsNonNull()) >= MinFilterParamValueDifference);
			this.canResetShadowAdjustment.Update(this.HasShadowAdjustment && this.IsShadowAdjustmentSupported);
			this.updateIsFilteringImageNeededAction.Schedule();
			this.filterImageAction.Schedule(RenderImageDelay);
		}
		else if (property == ShowUnfilteredImageProp)
		{
			// report the image with or without filters. the rendering or filtering in progress reports it instead, whose cancellation token
			// would be cancelled by another reporting and stop it
			if (this.IsFilteringRenderedImageNeeded && !this.IsRenderingImage && !this.IsFilteringRenderedImage)
			{
				var cancellationTokenSource = new CancellationTokenSource();
				Global.RunWithoutError(() => _ = this.ReportRenderedImageAsync(cancellationTokenSource));
			}
		}
		else if (property == SourceDataSizeProp)
			this.SetValue(HasSourceDataSizeProp, (long)newValue.AsNonNull() > 0);
		else if (property == SourceImageEffectiveBitsProp)
			this.Logger.LogTrace("Source image effective bits: {bits}", newValue);
		else if (property == SourceInsetsProp)
		{
			// update the edges
			this.OnPropertyChanged(nameof(SourceInsetsBottom));
			this.OnPropertyChanged(nameof(SourceInsetsLeft));
			this.OnPropertyChanged(nameof(SourceInsetsRight));
			this.OnPropertyChanged(nameof(SourceInsetsTop));

			// show the region, which needs no rendering if the image has been rendered. the thumbnail of another region cannot be its placeholder
			this.SetValue(RenderedImageThumbnailProp, null);
			this.UpdatePlaceholderImageDisplaySize();
			this.renderImageAction.Reschedule();
		}
		else if (property == TintAdjustmentProp)
		{
			this.SetValue(HasTintAdjustmentProp, Math.Abs((double)newValue.AsNonNull()) >= MinFilterParamValueDifference);
			this.canResetTintAdjustment.Update(this.HasTintAdjustment && this.IsColorAdjustmentSupported);
			this.updateIsFilteringImageNeededAction.Schedule();
			this.filterImageAction.Schedule(RenderImageDelay);
		}
		else if (property == VibranceAdjustmentProp)
		{
			this.SetValue(HasVibranceAdjustmentProp, Math.Abs((double)newValue.AsNonNull()) >= MinFilterParamValueDifference);
			this.canResetVibranceAdjustment.Update(this.HasVibranceAdjustment && this.IsVibranceAdjustmentSupported);
			this.updateIsFilteringImageNeededAction.Schedule();
			this.filterImageAction.Schedule(RenderImageDelay);
		}
		else if (property == WarmthAdjustmentProp)
		{
			this.SetValue(HasWarmthAdjustmentProp, Math.Abs((double)newValue.AsNonNull()) >= MinFilterParamValueDifference);
			this.canResetWarmthAdjustment.Update(this.HasWarmthAdjustment && this.IsColorAdjustmentSupported);
			this.updateIsFilteringImageNeededAction.Schedule();
			this.filterImageAction.Schedule(RenderImageDelay);
		}
		else if (property == YuvToBgraConverterProp)
		{
			if (this.IsYuvToBgraConverterSupported)
			{
				this.SetValue(ColorSpaceProp, ((YuvToBgraConverter)newValue.AsNonNull()).ColorSpace);
				this.renderImageAction.Reschedule();
			}
		}
    }


	// Called before removing user-defined color space.
	void OnRemovingUserDefinedColorSpace(object? sender, ColorSpaceEventArgs e)
	{
		if (e.ColorSpace.Equals(this.GetValue(ColorSpaceProp)))
		{
			this.Logger.LogWarning("Color space '{colorSpace}' is being removed, switch back to default color space", e.ColorSpace);
			ColorSpace.TryGetColorSpace(this.Settings.GetValueOrDefault(SettingKeys.DefaultColorSpaceName), out var colorSpace);
			this.SetValue(ColorSpaceProp, colorSpace);
		}
	}


	// Raise PropertyChanged event for row stride.
	void OnRowStrideChanged(int index) => this.OnPropertyChanged(index switch
	{
		0 => nameof(this.RowStride1),
		1 => nameof(this.RowStride2),
		2 => nameof(this.RowStride3),
		_ => throw new ArgumentOutOfRangeException(nameof(index)),
	});


	// Called when screen color space changed.
	void OnScreenColorSpaceChanged()
	{
		var prevScreenColorSpace = this.colorSpaces.FirstOrDefault(it => it.IsSystemDefined);
		if (prevScreenColorSpace is not null)
		{
			if (this.GetValue(ColorSpaceProp).Equals(prevScreenColorSpace))
			{
				ColorSpace.TryGetColorSpace(this.Settings.GetValueOrDefault(SettingKeys.DefaultColorSpaceName), out var colorSpace);
				this.SetValue(ColorSpaceProp, colorSpace);
			}
			this.colorSpaces.Remove(prevScreenColorSpace);
		}
		(this.Owner as Workspace)?.EffectiveScreenColorSpace.Let(screenColorSpace =>
		{
			if (screenColorSpace.IsSystemDefined)
				this.colorSpaces.Add(screenColorSpace);
		});
		if (this.IsColorSpaceManagementEnabled)
			this.renderImageAction.Reschedule();
	}


	// Setting changed.
    protected override void OnSettingChanged(SettingChangedEventArgs e)
    {
        base.OnSettingChanged(e);
		var key = e.Key;
		if (key == SettingKeys.ColorSpaceConversionTiming
		         || key == SettingKeys.ReduceDemosaicingQualityWhenInsufficientMemory
		         || key == SettingKeys.Render32BitColorsOnly)
		{
			this.RenderImageCommand.TryExecute();
		}
		else if (key == SettingKeys.EnableColorSpaceManagement)
			this.SetValue(IsColorSpaceManagementEnabledProp, (bool)e.Value.AsNonNull());
    }


    // Called when total memory usage of rendered images changed.
    void OnSharedRenderedImagesMemoryUsageChanged(long usage)
	{
		if (!this.IsDisposed)
			this.SetValue(TotalRenderedImagesMemoryUsageProp, usage);
	}


	// Called when user defined profiles changed.
	void OnUserDefinedProfilesChanged(object? sender, NotifyCollectionChangedEventArgs e)
	{
		switch (e.Action)
		{
			case NotifyCollectionChangedAction.Add:
				foreach (var profile in e.NewItems.AsNonNull().Cast<ImageRenderingProfile>())
				{
					profile.PropertyChanged += this.OnProfilePropertyChanged;
					this.profiles.Add(profile);
				}
				break;
			case NotifyCollectionChangedAction.Remove:
				foreach (var profile in e.OldItems.AsNonNull().Cast<ImageRenderingProfile>())
				{
					if (profile == this.Profile)
						this.SwitchToProfileWithoutApplying(ImageRenderingProfile.Default);
					profile.PropertyChanged -= this.OnProfilePropertyChanged;
					this.profiles.Remove(profile);
				}
				break;
		}
	}


	// Raise PropertyChanged event for white level.
	void OnWhiteLevelChanged(int index) => this.OnPropertyChanged(index switch
	{
		0 => nameof(this.WhiteLevel1),
		1 => nameof(this.WhiteLevel2),
		2 => nameof(this.WhiteLevel3),
		_ => throw new ArgumentOutOfRangeException(nameof(index)),
	});


    // Open given file as image data source.
    async Task OpenSourceFile(SourceFileParam? param)
	{
		if (param is null)
			return;
		var fileName = param.FileName;
		await this.OpenSourceCore(fileName, () => Task.Run<IImageDataSource?>(() =>
		{
			try
			{
				this.Logger.LogDebug("Create source for '{fileName}'", fileName);
				return new FileImageDataSource(this.Application, fileName);
			}
			catch (Exception ex)
			{
				this.Logger.LogError(ex, "Unable to create source for '{fileName}'", fileName);
				return null;
			}
		}));
	}


	/// <summary>
	/// Open multiple files as a single frame sequence which can be viewed frame-by-frame or played like a video.
	/// </summary>
	/// <param name="param">Parameters of opening the files.</param>
	public async Task OpenSourceFiles(SourceFilesParam? param)
	{
		var fileNames = param?.FileNames;
		if (fileNames is null || fileNames.Count == 0)
			return;
		if (fileNames.Count == 1)
		{
			await this.OpenSourceFile(new SourceFileParam { FileName = fileNames[0] });
			return;
		}
		var sortedFiles = FileSequenceImageDataSource.SortFiles(fileNames);
		await this.OpenSourceCore(sortedFiles[0], () => Task.Run<IImageDataSource?>(() =>
		{
			try
			{
				this.Logger.LogDebug("Create frame sequence source of {count} file(s)", sortedFiles.Length);
				return new FileSequenceImageDataSource(this.Application, sortedFiles);
			}
			catch (Exception ex)
			{
				this.Logger.LogError(ex, "Unable to create frame sequence source");
				return null;
			}
		}));
	}


	// Open image data source produced by the given factory and complete the opening flow.
	async Task OpenSourceCore(string fileName, Func<Task<IImageDataSource?>> createDataSource)
	{
		// take whether the source is being restored from saved state, which applies to the source being opened only
		var isRestoringSource = this.isRestoringSource;
		this.isRestoringSource = false;

		// check state
		if (!this.canOpenSource.Value)
		{
			this.Logger.LogError("Cannot open '{fileName}' in current state", fileName);
			return;
		}

		// reset filter parameters
		if (this.Settings.GetValueOrDefault(SettingKeys.ResetFilterParamsAfterOpeningSourceFile))
		{
			this.ResetFilterParams();
			this.filterImageAction.Cancel();
		}

		// fit to viewport before closing current source so that zooming to the fitted size is cancelled by closing it, the source being restored keeps the scaling which has been restored
		if (!isRestoringSource && this.Settings.GetValueOrDefault(SettingKeys.FitImageToViewportAfterOpeningSourceFile))
			this.FitImageToViewport = true;

		// close current source file
		this.CloseSource(false);

		// update state
		this.canOpenSource.Update(false);
		this.SetValue(IsOpeningSourceProp, true);

		// create image data source
		var imageDataSource = await createDataSource();
		if (this.IsDisposed)
		{
			this.Logger.LogWarning("Source for '{fileName}' created after disposing", fileName);
			if (imageDataSource is not null)
				_ = Task.Run(imageDataSource.Dispose);
			return;
		}
		if (imageDataSource is FileImageDataSource)
			this.SetValue(SourceFileNameProp, fileName);
		else if (imageDataSource is null)
		{
			// reset state
			this.SetValue(SourceFileNameProp, null);
			this.SetValue(IsSourceOpenedProp, false);
			this.SetValue(IsOpeningSourceProp, false);
			this.canOpenSource.Update(true);
			this.canZoomTo.Update(false);
			this.UpdateDirectoryFileListSourceFiles();

			// update title
			this.UpdateTitle();

			// stop opening file
			return;
		}
		this.imageDataSource = imageDataSource;
		if (isRestoringSource)
			this.SetValue(IsSourceRestoredFromSavedStateProp, true);
		
		// update title
		this.UpdateTitle();

		// parse file format, format is parsed from data of the first frame
		var formatParsingSource = (IImageDataSource?)null;
		try
		{
			if (imageDataSource is IMultiFrameImageDataSource multiFrameImageDataSource)
				formatParsingSource = await multiFrameImageDataSource.GetFrameAsync(0, CancellationToken.None);
			this.fileFormatProfile = await Media.FileFormatParsers.FileFormatParsers.ParseImageRenderingProfileAsync(formatParsingSource ?? imageDataSource, CancellationToken.None);
			if (this.fileFormatProfile is not null)
				this.profiles.Add(this.fileFormatProfile);
		}
		catch
		{ /* best effort */ }
		finally
		{
			formatParsingSource?.Dispose();
		}

		// select image renderer by file name
		var evaluatedImageRenderer = (IImageRenderer?)null;
		if (this.fileFormatProfile is null 
			&& this.Settings.GetValueOrDefault(SettingKeys.EvaluateImageRendererByFileName)
			&& ImageFormat.TryGetByFileName(fileName, out var imageFormat)
			&& imageFormat is not null)
		{
			foreach (var candidateRenderer in ImageRenderers.All)
			{
				if (candidateRenderer.Format.Equals(imageFormat))
				{
					evaluatedImageRenderer = candidateRenderer;
					break;
				}
			}
		}

		// complete opening
		this.CompleteOpeningSource(imageDataSource, () =>
		{
			// use profile of file format or reset to default renderer
			if (this.fileFormatProfile is not null)
				this.Profile = this.fileFormatProfile;
			else if (evaluatedImageRenderer is not null)
			{
				this.SetValue(ImageRendererProp, evaluatedImageRenderer);
				if (this.Settings.GetValueOrDefault(SettingKeys.EvaluateImageDimensionsAfterChangingRenderer))
					this.isImageDimensionsEvaluationNeeded = true;
				this.isImagePlaneOptionsResetNeeded = true;
			}
			else if (this.Settings.GetValueOrDefault(SettingKeys.UseDefaultImageRendererAfterOpeningSourceFile))
			{
				this.Logger.LogWarning("Use default image renderer after opening source '{fileName}'", fileName);
				var defaultImageRenderer = this.SelectDefaultImageRenderer();
				if (this.ImageRenderer != defaultImageRenderer)
				{
					this.SetValue(ImageRendererProp, defaultImageRenderer);
					if (this.Settings.GetValueOrDefault(SettingKeys.EvaluateImageDimensionsAfterChangingRenderer))
						this.isImageDimensionsEvaluationNeeded = true;
					this.isImagePlaneOptionsResetNeeded = true;
				}
			}
		});
	}


	/// <summary>
	/// Command for opening source file. The parameter is <see cref="SourceFileParam"/>.
	/// </summary>
	public ICommand OpenSourceFileCommand { get; }


	/// <summary>
	/// Command for opening multiple files as a single frame sequence. The parameter is <see cref="SourceFilesParam"/>.
	/// </summary>
	public ICommand OpenSourceFilesCommand { get; }


	/// <summary>
	/// Command to start or stop playing the frame sequence. Only available when the image has multiple frames.
	/// </summary>
	public ICommand PlayFramesCommand { get; }


	// Move to the frame which was selected for playback.
	void PlayNextFrame()
	{
		// check state
		if (!this.GetValue(IsPlayingFramesProp))
			return;

		// move to the selected frame, render the current frame again if all frames were dropped in this round
		if (this.GetValue(FrameNumberProp) == this.framePlaybackNextFrameNumber)
			this.renderImageAction.Reschedule();
		else
			this.SetValue(FrameNumberProp, this.framePlaybackNextFrameNumber);
	}


	// Anchor the playback timeline to the frame being displayed so that the current frame rate takes effect immediately.
	void RestartFramePlaybackTimeline()
	{
		if (!this.GetValue(IsPlayingFramesProp))
			return;
		this.framePlaybackBaseFrameNumber = this.GetValue(FrameNumberProp);
		this.framePlaybackBaseTime = this.framePlaybackStopwatch.Elapsed.TotalMilliseconds;
		this.ScheduleNextFrameForPlayback();
	}


	// Select the frame to be rendered next and schedule moving to it.
	void ScheduleNextFrameForPlayback()
	{
		// check state
		if (!this.GetValue(IsPlayingFramesProp) || this.hasPendingImageRendering)
			return;
		if (!this.canPlayFrames.Value)
		{
			this.StopPlayingFrames();
			return;
		}

		// select the frame to be rendered next
		var frameInterval = this.GetValue(IsFramePlaybackRateUnlimitedProp)
			? 0.0
			: 1000.0 / this.GetValue(FramePlaybackRateProp);
		var nextFrame = SelectNextFrameForPlayback(this.framePlaybackBaseFrameNumber, this.framePlaybackBaseTime, this.framePlaybackStopwatch.Elapsed.TotalMilliseconds, frameInterval, this.GetValue(FrameCountProp), this.GetValue(IsFramePlaybackLoopingProp));
		if (nextFrame is null)
		{
			this.StopPlayingFrames();
			return;
		}

		// anchor the timeline to the selected frame so that the next selection moves forward from it
		this.framePlaybackBaseFrameNumber = nextFrame.Value.FrameNumber;
		this.framePlaybackBaseTime = nextFrame.Value.PresentTime;

		// schedule moving to the frame at the time it should be presented
		this.framePlaybackNextFrameNumber = nextFrame.Value.FrameNumber;
		this.playFrameAction.Reschedule(nextFrame.Value.Delay);
	}


	/// <summary>
	/// Select the frame to be rendered next when playing frames.
	/// </summary>
	/// <param name="baseFrameNumber">1-based number of the frame which the playback timeline is anchored to.</param>
	/// <param name="baseTime">Time when the anchored frame was presented, in milliseconds.</param>
	/// <param name="currentTime">Current time in milliseconds.</param>
	/// <param name="frameInterval">Interval between frames in milliseconds, or 0 to play frames as fast as possible.</param>
	/// <param name="frameCount">Total number of frames.</param>
	/// <param name="looping">Whether playback loops back to the first frame after the last one.</param>
	/// <returns>Number of the frame to be rendered next, the delay before moving to it and the time it should be presented at, or null if playback should stop.</returns>
	/// <remarks>Frames are dropped when rendering is unable to catch up with the given frame interval, so that playback keeps the timeline instead of falling behind. The returned time should be used as the base time of the next selection, so that the timeline does not drift.</remarks>
	internal static (long FrameNumber, int Delay, double PresentTime)? SelectNextFrameForPlayback(long baseFrameNumber, double baseTime, double currentTime, double frameInterval, long frameCount, bool looping)
	{
		// check state
		if (frameCount <= 1)
			return null;
		if (baseFrameNumber < 1)
			baseFrameNumber = 1;

		// select the frame which should be presented next, frames are dropped if rendering took more than one interval
		var frameOffset = 1L;
		if (frameInterval > 0)
		{
			var elapsedFrameCount = (long)((currentTime - baseTime) / frameInterval);
			if (elapsedFrameCount > 0)
				frameOffset += elapsedFrameCount;
		}
		var frameNumber = baseFrameNumber + frameOffset;

		// stop or loop back after the last frame
		if (frameNumber > frameCount)
		{
			if (!looping)
				return null;
			frameNumber = ((frameNumber - 1) % frameCount) + 1;
		}

		// calculate the time the frame should be presented at and the delay before presenting it
		var presentTime = frameInterval > 0
			? baseTime + (frameOffset * frameInterval)
			: currentTime;
		return (frameNumber, (int)Math.Max(0, presentTime - currentTime), presentTime);
	}


	// Start playing the frame sequence.
	void StartPlayingFrames()
	{
		this.VerifyAccess();
		this.VerifyDisposed();
		if (!this.canPlayFrames.Value || this.GetValue(IsPlayingFramesProp))
			return;
		this.SetValue(IsPlayingFramesProp, true);
		this.framePlaybackBaseFrameNumber = this.GetValue(FrameNumberProp);
		this.framePlaybackBaseTime = 0;
		this.framePlaybackStopwatch.Restart();
		this.ScheduleNextFrameForPlayback();
	}


	/// <summary>
	/// Stop playing the frame sequence.
	/// </summary>
	public void StopPlayingFrames()
	{
		// check state
		if (!this.GetValue(IsPlayingFramesProp))
			return;

		// stop playback
		this.playFrameAction.Cancel();
		this.framePlaybackStopwatch.Stop();

		// update state, the property cannot be updated after the session has been disposed
		if (!this.IsDisposed)
			this.SetValue(IsPlayingFramesProp, false);
	}


	// Toggle between playing and stopping the frame sequence.
	void TogglePlayingFrames()
	{
		if (this.GetValue(IsPlayingFramesProp))
			this.StopPlayingFrames();
		else
			this.StartPlayingFrames();
	}


	// Update whether moving to previous/next frame is available or not.
	void UpdateCanMoveToFrames(long frameNumber, bool isFrameRendered)
	{
		// each frame of multi-frame source is rendered by its own source, keep moving to another frame available so that the frame which cannot be rendered can be skipped
		var canMove = isFrameRendered || this.imageDataSource is IMultiFrameImageDataSource;
		this.canMoveToNextFrame.Update(canMove && frameNumber < this.GetValue(FrameCountProp));
		this.canMoveToPreviousFrame.Update(canMove && frameNumber > 1);
	}


	// Update whether the frame sequence can be played and stop playback when it cannot.
	void UpdateCanPlayFrames()
	{
		var canPlay = this.GetValue(IsSourceOpenedProp) && this.GetValue(HasMultipleFramesProp);
		this.canPlayFrames.Update(canPlay);
		if (!canPlay)
			this.StopPlayingFrames();
	}


	// Replace the profile generated for file format by the profile generated for file format of the given frame, so that each frame of frame sequence is rendered according to its own file format.
	async Task UpdateFileFormatProfileAsync(IImageDataSource frameImageDataSource, long frameNumber, CancellationToken cancellationToken)
	{
		// parse file format of frame
		var currentProfile = this.fileFormatProfile.AsNonNull();
		var frameProfile = (ImageRenderingProfile?)null;
		try
		{
			frameProfile = await Media.FileFormatParsers.FileFormatParsers.ParseImageRenderingProfileAsync(frameImageDataSource, cancellationToken);
		}
		catch (Exception ex)
		{
			if (ex is OperationCanceledException)
				throw;
			this.Logger.LogWarning(ex, "Unable to parse file format of frame {frameNumber}", frameNumber);
		}
		if (this.IsDisposed)
			return;

		// keep the current profile if file format of frame is unidentifiable, rendering the frame may fail if its format is actually different
		if (frameProfile is null)
		{
			this.Logger.LogWarning("Unable to identify file format of frame {frameNumber}, render it by renderer of {format}", frameNumber, currentProfile.Renderer.Format.Name);
			return;
		}

		// keep the current profile if frame is rendered in the same way, the metadata of frame is still carried by the current profile because it describes the frame instead of the way to render it
		if (currentProfile.HasSameRenderingParameters(frameProfile))
		{
			currentProfile.MediaMetadata = frameProfile.MediaMetadata;
			frameProfile.Dispose();
			return;
		}

		// keep the shape of the image being displayed, which is the image of previous frame until the frame is reported
		CheckSourceInsets(this.SourceInsets, this.ImageWidth, this.ImageHeight, out var prevRegion);
		var prevRotation = this.GetValue(ImageDisplayRotationProp);
		var prevFlipX = this.GetValue(IsImageFlippedXProp);
		var prevFlipY = this.GetValue(IsImageFlippedYProp);

		// replace the profile generated for file format and apply it to the rendering which is in progress
		this.Logger.LogDebug("Render frame {frameNumber} by profile of {format} instead of {currentFormat}", frameNumber, frameProfile.Renderer.Format.Name, currentProfile.Renderer.Format.Name);
		this.fileFormatProfile = frameProfile;
		this.profiles.Add(frameProfile);
		this.SetValue(ProfileProp, frameProfile); // parameters of profile are applied by ApplyProfile()
		this.profiles.Remove(currentProfile);
		currentProfile.Dispose();
		this.renderImageAction.Cancel(); // prevent re-rendering caused by change of parameters

		// stop displaying the image of previous frame if the frame has another size or orientation, otherwise the image would be shown in the size or orientation of the frame until the frame is reported
		CheckSourceInsets(this.SourceInsets, this.ImageWidth, this.ImageHeight, out var region);
		if (region.Width != prevRegion.Width
		    || region.Height != prevRegion.Height
		    || Math.Abs(this.GetValue(ImageDisplayRotationProp) - prevRotation) > 0.001
		    || this.GetValue(IsImageFlippedXProp) != prevFlipX
		    || this.GetValue(IsImageFlippedYProp) != prevFlipY)
		{
			// drop the image
			this.Logger.LogDebug("Drop the image being displayed, frame {frameNumber} has another size or orientation", frameNumber);
			this.SetValue(QuarterSizeRenderedImageProp, null);
			this.SetValue(RenderedImageProp, null);
			this.SetValue(RenderedImageThumbnailProp, null);

			// show the thumbnail embedded in the frame as placeholder until the frame is reported
			this.ShowEmbeddedThumbnail();
		}
	}


	/// <summary>
	/// Get or set pixel stride of 1st image plane.
	/// </summary>
	public int PixelStride1
	{
		get => this.pixelStrides[0];
		set => this.ChangePixelStride(0, value);
	}


	/// <summary>
	/// Get or set pixel stride of 2nd image plane.
	/// </summary>
	public int PixelStride2
	{
		get => this.pixelStrides[1];
		set => this.ChangePixelStride(1, value);
	}


	/// <summary>
	/// Get or set pixel stride of 3rd image plane.
	/// </summary>
	public int PixelStride3
	{
		get => this.pixelStrides[2];
		set => this.ChangePixelStride(2, value);
	}
	
	
	/// <summary>
	/// Get or set current profile.
	/// </summary>
	public ImageRenderingProfile Profile
	{
		get => this.GetValue(ProfileProp);
		set => this.SetValue(ProfileProp, value);
	}


	/// <summary>
	/// Get available profiles.
	/// </summary>
	public IList<ImageRenderingProfile> Profiles { get; }


	/// <summary>
	/// Get rendered image with quarter size.
	/// </summary>
	public Bitmap? QuarterSizeRenderedImage => this.GetValue(QuarterSizeRenderedImageProp);


	/// <summary>
	/// Get or set red color adjustment.
	/// </summary>
	public double RedColorAdjustment
	{
		get => this.GetValue(RedColorAdjustmentProp);
		set => this.SetValue(RedColorAdjustmentProp, value);
	}


	/// <summary>
	/// Get or set gain of red color.
	/// </summary>
	public double RedColorGain
	{
		get => this.GetValue(RedColorGainProp);
		set => this.SetValue(RedColorGainProp, value);
	}


	// Release all cached images.
	bool ReleaseCachedImages()
	{
		var released = false;
		if (this.cachedAvaQuarterSizeRenderedImageMemoryUsageToken is not null)
		{
			released = true;
			this.cachedAvaQuarterSizeRenderedImageMemoryUsageToken = this.cachedAvaQuarterSizeRenderedImageMemoryUsageToken.DisposeAndReturnNull();
			this.cachedAvaQuarterSizeRenderedImage = null;
		}
		if (this.cachedAvaRenderedImageMemoryUsageToken is not null)
		{
			released = true;
			this.cachedAvaRenderedImageMemoryUsageToken = this.cachedAvaRenderedImageMemoryUsageToken.DisposeAndReturnNull();
			this.cachedAvaRenderedImage = null;
		}
		if (this.cachedFilteredImageFrames.IsNotEmpty())
		{
			released = true;
			foreach (var frame in this.cachedFilteredImageFrames)
				frame.Dispose();
			this.cachedFilteredImageFrames.Clear();
		}
		if (this.cachedMosaicImageFrame is not null)
		{
			released = true;
			this.cachedMosaicImageFrame = this.cachedMosaicImageFrame.DisposeAndReturnNull();
		}
		if (this.cachedWorkingBuffer is not null)
		{
			released = true;
			this.cachedWorkingBuffer = this.cachedWorkingBuffer.DisposeAndReturnNull();
		}
		this.releasedCachedImagesAction.Cancel();
		return released;
	}


	// Release the images which this session is showing to make room for another allocation, and report whether anything has been released or not. Dropping them makes the image flicker while rendering continuously, so it is done only after the cached images are gone.
	bool ReleaseCurrentRenderedImages()
	{
		if (this.renderedImageFrame is null)
			return false;
		this.Logger.LogWarning("Release current rendered images");
		this.SetValue(HistogramsProp, null);
		this.SetValue(QuarterSizeRenderedImageProp, null);
		this.SetValue(RenderedImageProp, null);
		this.canSelectFilterParams.Update(false);
		this.canSelectRgbGain.Update(false);
		this.filteredImageFrame = this.filteredImageFrame.DisposeAndReturnNull();
		this.renderedImageFrame = this.renderedImageFrame.DisposeAndReturnNull();
		this.colorSpaceConvertedImageFrame = this.colorSpaceConvertedImageFrame.DisposeAndReturnNull();
		return true;
	}


	// Release token for rendered image memory usage.
	void ReleaseRenderedImageMemoryUsage(RenderedImageMemoryUsageToken token)
	{
		var maxUsage = this.Settings.GetValueOrDefault(SettingKeys.MaxRenderedImagesMemoryUsageMB) << 20;
		if (!this.IsDisposed)
			this.SetValue(RenderedImagesMemoryUsageProp, this.RenderedImagesMemoryUsage - token.DataSize);
		SharedRenderedImagesMemoryUsage.Decrease(token.DataSize);
		this.Logger.LogDebug("Release {dataSize} for rendered image, total: {totalUsage}, max: {maxUsage}", token.DataSize.ToFileSizeString(), SharedRenderedImagesMemoryUsage.Value.ToFileSizeString(), maxUsage.ToFileSizeString());
	}


	/// <summary>
	/// Get rendered image.
	/// </summary>
	public Bitmap? RenderedImage => this.GetValue(RenderedImageProp);


	/// <summary>
	/// Get memory usage of rendered images by this session in bytes.
	/// </summary>
	public long RenderedImagesMemoryUsage => this.GetValue(RenderedImagesMemoryUsageProp);


	/// <summary>
	/// Get low-resolution thumbnail of the image reported latest, which is shown as placeholder until the image is rendered again.
	/// </summary>
	/// <remarks>The thumbnail is kept after releasing the rendered image, and cleared only when it no longer matches the image to be rendered: closing the source, changing the dimensions or the insets of the image, or failing to render or show the image.</remarks>
	public Bitmap? RenderedImageThumbnail => this.GetValue(RenderedImageThumbnailProp);


	// Render image according to current state.
	async Task RenderImage()
	{
		// cancel current filtering and rendering, then wait for the completion of what is being cancelled
		var requestId = ++this.imageRenderingRequestId;
		this.hasPendingImageRendering = true;
		await this.CancelFilteringImageAsync();
		await this.CancelRenderingImageAsync();
		if (this.IsDisposed)
			return;
		if (requestId != this.imageRenderingRequestId)
		{
			this.Logger.LogWarning("Give up rendering image, a newer rendering has been requested while waiting for the cancellation");
			return;
		}

		// check state, the dimensions and format are unknown while opening the source, which requests rendering after completion
		if (this.imageDataSource is null || this.IsOpeningSource)
			return;
		if (!this.IsActivated && !this.HasRenderedImage)
		{
			if (!this.IsHibernated)
			{
				this.Logger.LogWarning("No image rendered before deactivation, hibernate the session");
				await this.HibernateAsync();
			}
			return;
		}
		this.hasPendingImageRendering = false;

		// render, then release whoever is waiting for the completion of this rendering
		var completionSource = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		this.imageRenderingCompletionSource = completionSource;
		this.SetValue(IsRenderingImageProp, true);
		try
		{
			await this.RenderImageCore();
		}
		finally
		{
			this.imageRenderingCompletionSource = null;
			if (!this.IsDisposed)
				this.SetValue(IsRenderingImageProp, false);
			completionSource.TrySetResult();
		}
	}


	/// <summary>
	/// Command to request rendering image.
	/// </summary>
	public ICommand RenderImageCommand { get; }


	// Render image according to current state, after the state has been checked by RenderImage().
	async Task RenderImageCore()
	{
		// get state
		var imageDataSource = this.imageDataSource.AsNonNull();
		var sourceFileName = this.SourceFileName;

		// give up rendering compressed or tiled data which cannot be handled by current renderer, the error of previous rendering is reset first so that the view reports it to user again
		var compression = this.Compression;
		var isCompressionUnsupported = compression != ImageDataCompression.None && !this.IsCompressionSupported;
		var isTileLayoutUnsupported = (this.TileWidth != 0 || this.TileHeight != 0) && !this.IsTileLayoutSupported;
		if (isCompressionUnsupported || isTileLayoutUnsupported)
		{
			if (isCompressionUnsupported)
				this.Logger.LogError("Unable to render image of '{sourceFileName}', renderer does not support compression {compression}", sourceFileName, compression);
			if (isTileLayoutUnsupported)
				this.Logger.LogError("Unable to render image of '{sourceFileName}', renderer does not support tiles, tile width: {tileWidth}, tile height: {tileHeight}", sourceFileName, this.TileWidth, this.TileHeight);
			this.ResetValue(HasRenderingErrorProp);
			this.SetValue(HasRenderingErrorProp, true);
			this.DisposeFilteredImage();
			this.DisposeRenderedImage();
			return;
		}

		// get source which provides data of frame to render
		var cancellationTokenSource = new CancellationTokenSource();
		this.imageRenderingCancellationTokenSource = cancellationTokenSource;
		var frameNumber = this.FrameNumber;
		var renderingImageDataSource = imageDataSource;
		if (imageDataSource is IMultiFrameImageDataSource multiFrameImageDataSource)
		{
			// frames are provided by the source itself, one source for each frame
			var frameCount = (long)multiFrameImageDataSource.FrameCount;
			frameNumber = this.CoerceFrameNumberToRange(frameNumber, frameCount);
			this.SetValue(FrameCountProp, frameCount);
			this.frameImageDataSource = this.frameImageDataSource.DisposeAndReturnNull();
			try
			{
				this.frameImageDataSource = await multiFrameImageDataSource.GetFrameAsync((int)(frameNumber - 1), cancellationTokenSource.Token);
				if (this.IsDisposed)
					return;
				renderingImageDataSource = this.frameImageDataSource;

				// renderer and rendering parameters are selected by file format of each frame if they were selected by file format of source
				if (this.fileFormatProfile is not null && this.Profile == this.fileFormatProfile)
					await this.UpdateFileFormatProfileAsync(renderingImageDataSource, frameNumber, cancellationTokenSource.Token);
			}
			catch (Exception ex)
			{
				this.imageRenderingCancellationTokenSource = null;
				if (ex is OperationCanceledException)
					this.Logger.LogWarning("Preparing frame {frameNumber} of '{sourceFileName}' has been cancelled", frameNumber, sourceFileName);
				else
				{
					this.Logger.LogError(ex, "Unable to get source of frame {frameNumber} of '{sourceFileName}'", frameNumber, sourceFileName);
					this.SetValue(HasRenderingErrorProp, true);
					this.DisposeFilteredImage();
					this.DisposeRenderedImage();
					this.UpdateCanMoveToFrames(frameNumber, false);
					this.ScheduleNextFrameForPlayback(); // playback moves to the next frame instead of stopping at the frame which cannot be rendered
				}
				return;
			}
			if (this.IsDisposed)
				return;

			// messages of rendering refer to the file of the frame being rendered instead of the first file of source
			if (renderingImageDataSource is FileImageDataSource frameFileImageDataSource)
				sourceFileName = frameFileImageDataSource.FileName;
		}
		var imageRenderer = this.ImageRenderer;

		// evaluate dimensions
		if (this.isImageDimensionsEvaluationNeeded)
		{
			this.Logger.LogDebug("Evaluate dimensions of image for '{sourceFileName}'", sourceFileName);
			this.isImageDimensionsEvaluationNeeded = false;
			imageRenderer.EvaluateDimensions(renderingImageDataSource, this.Settings.GetValueOrDefault(SettingKeys.DefaultImageDimensionsEvaluationAspectRatio))?.Also((ref it) =>
			{
				this.SetValue(ImageWidthProp, it.Width);
				this.SetValue(ImageHeightProp, it.Height);
				this.renderImageAction.Cancel(); // prevent re-rendering caused by change of dimensions
			});
		}

		// select the region of source image to be shown after the profile of frame and the dimensions have been settled, give up rendering if the insets extend the image or leave nothing of it. the error of previous rendering is reset first so that the view reports it to user again
		var sourceInsets = this.SourceInsets;
		if (!CheckSourceInsets(sourceInsets, this.ImageWidth, this.ImageHeight, out var region))
		{
			this.Logger.LogError("Unable to render image of '{sourceFileName}', invalid insets of source image: {insets}, width: {width}, height: {height}", sourceFileName, sourceInsets, this.ImageWidth, this.ImageHeight);
			this.imageRenderingCancellationTokenSource = null;
			this.ResetValue(HasRenderingErrorProp);
			this.SetValue(HasRenderingErrorProp, true);
			this.DisposeFilteredImage();
			this.DisposeRenderedImage();
			return;
		}
		PixelRect? sourceRegion = sourceInsets.IsEmpty ? null : region;

		// sync format information
		var planeDescriptors = imageRenderer.Format.PlaneDescriptors;
		if (imageRenderer.Format.Category != ImageFormatCategory.Compressed)
		{
			this.SetValue(HasImagePlane1Prop, true);
			if (this.ImagePlaneCount != planeDescriptors.Count)
			{
				this.SetValue(ImagePlaneCountProp, planeDescriptors.Count);
				this.SetValue(HasImagePlane2Prop, planeDescriptors.Count >= 2);
				this.SetValue(HasImagePlane3Prop, planeDescriptors.Count >= 3);
			}
		}
		else
		{
			this.SetValue(ImagePlaneCountProp, 0);
			this.SetValue(HasImagePlane1Prop, false);
			this.SetValue(HasImagePlane2Prop, false);
			this.SetValue(HasImagePlane3Prop, false);
		}
		for (var i = planeDescriptors.Count - 1; i >= 0; --i)
		{
			this.SetValue(i switch
			{
				0 => AreAdjustableBlackWhiteLevels1Prop,
				1 => AreAdjustableBlackWhiteLevels2Prop,
				2 => AreAdjustableBlackWhiteLevels3Prop,
				_ => throw new ArgumentException(),
			}, planeDescriptors[i].AreAdjustableBlackWhiteLevels);
			this.SetValue(i switch
			{
				0 => IsAdjustableEffectiveBits1Prop,
				1 => IsAdjustableEffectiveBits2Prop,
				2 => IsAdjustableEffectiveBits3Prop,
				_ => throw new ArgumentException(),
			}, planeDescriptors[i].IsAdjustableEffectiveBits);
			this.SetValue(i switch
			{
				0 => IsAdjustablePixelStride1Prop,
				1 => IsAdjustablePixelStride2Prop,
				2 => IsAdjustablePixelStride3Prop,
				_ => throw new ArgumentException(),
			}, planeDescriptors[i].IsAdjustablePixelStride);
		}

		// prepare plane options
		var planeOptionsList = new List<ImagePlaneOptions>(imageRenderer.CreateDefaultPlaneOptions(this.ImageWidth, this.ImageHeight));
		if (this.isImagePlaneOptionsResetNeeded)
		{
			this.isImagePlaneOptionsResetNeeded = false;
			for (var i = planeOptionsList.Count - 1; i >= 0; --i)
			{
				var planeOptions = planeOptionsList[i];
				this.effectiveBits[i] = this.CoerceEffectiveBitsToColorTables(planeOptions.EffectiveBits);
				if (planeOptions.BlackLevel.HasValue && planeOptions.WhiteLevel.HasValue)
				{
					this.blackLevels[i] = planeOptions.BlackLevel.GetValueOrDefault();
					this.whiteLevels[i] = planeOptions.WhiteLevel.GetValueOrDefault();
				}
				else
				{
					this.blackLevels[i] = 0;
					this.whiteLevels[i] = (uint)(1 << this.effectiveBits[i]) - 1;
				}
				this.pixelStrides[i] = planeOptions.PixelStride;
				this.rowStrides[i] = planeOptions.RowStride;
				this.OnEffectiveBitsChanged(i);
				this.OnBlackLevelChanged(i);
				this.OnWhiteLevelChanged(i);
				this.OnPixelStrideChanged(i);
				this.OnRowStrideChanged(i);
			}
		}
		else
		{
			for (var i = planeOptionsList.Count - 1; i >= 0; --i)
			{
				planeOptionsList[i] = planeOptionsList[i].Let((it) =>
				{
					it.EffectiveBits = this.effectiveBits[i];
					if (planeDescriptors[i].AreAdjustableBlackWhiteLevels)
					{
						it.BlackLevel = this.blackLevels[i];
						it.WhiteLevel = this.whiteLevels[i];
					}
					it.PixelStride = this.pixelStrides[i];
					it.RowStride = this.rowStrides[i];
					return it;
				});
			}
		}
		
		// report effective bits
		this.UpdateSourceImageEffectiveBits();

		// prepare rendering options and calculate frame count of packed frames
		var isColorTableSupported = imageRenderer.IsColorTableSupported;
		var isRgbGainSupported = this.IsRgbGainSupported;
		var sourceColorSpace = this.IsColorSpaceManagementEnabled ? this.ColorSpace : ColorSpace.Default;
		var isSourceColorLinear = (this.IsColorSpaceManagementEnabled && this.UseLinearColorSpace) || sourceColorSpace.IsLinear;
		var renderingOptions = new ImageRenderingOptions
		{
			AlphaColorTable = isColorTableSupported ? this.alphaColorTable : null,
			BayerPattern = this.BayerPattern,
			BlueColorTable = isColorTableSupported ? this.blueColorTable : null,
			BlueGain = isRgbGainSupported ?this.BlueColorGain : 1.0,
			ByteOrdering = this.ByteOrdering,
			ColorTransferFuncFromLinear = isSourceColorLinear ? null : sourceColorSpace.NumericalTransferFromLinear,
			ColorTransferFuncToLinear = isSourceColorLinear ? null : sourceColorSpace.NumericalTransferToLinear,
			Compression = this.Compression,
			DataOffset = this.DataOffset,
			Demosaicing = (this.IsDemosaicingSupported && this.DemosaicingAlgorithm != Media.Demosaicing.DemosaicingAlgorithms.Bypass) ? this.DemosaicingAlgorithm : null,
			GreenColorTable = isColorTableSupported ? this.greenColorTable : null,
			GreenGain = isRgbGainSupported ? this.GreenColorGain : 1.0,
			RedColorTable = isColorTableSupported ? this.redColorTable : null,
			RedGain = isRgbGainSupported ? this.RedColorGain : 1.0,
			TileHeight = this.TileHeight,
			TileWidth = this.TileWidth,
			YuvToBgraConverter = this.YuvToBgraConverter,
		};
		var frameDataSize = imageRenderer.EvaluateSourceDataSize(this.ImageWidth, this.ImageHeight, renderingOptions, planeOptionsList);
		if ((renderingOptions.Compression != ImageDataCompression.None || renderingOptions.TileWidth != 0 || renderingOptions.TileHeight != 0) && imageDataSource is not IMultiFrameImageDataSource)
		{
			// size of compressed or tiled data cannot tell number of frames packed in it, so it is treated as a single frame
			frameNumber = this.CoerceFrameNumberToRange(frameNumber, 1);
			this.SetValue(FrameCountProp, 1L);
		}
		else if (imageDataSource is not IMultiFrameImageDataSource)
		{
			// frames are packed in data of source, locate the frame by its offset in data
			try
			{
				var totalDataSize = imageDataSource.Size - this.DataOffset;
				var frameCount = frameDataSize > 0
					? (totalDataSize <= frameDataSize)
						? 1
						: 1 + (totalDataSize - frameDataSize) / (frameDataSize + this.FramePaddingSize)
					: 1;
				frameNumber = this.CoerceFrameNumberToRange(frameNumber, frameCount);
				this.SetValue(FrameCountProp, frameCount);
			}
			catch (Exception ex)
			{
				this.imageRenderingCancellationTokenSource = null;
				this.Logger.LogError(ex, "Unable to update frame count and index of '{sourceFileName}'", this.SourceFileName);
				this.SetValue(HasRenderingErrorProp, true);
				this.DisposeFilteredImage();
				this.DisposeRenderedImage();
				return;
			}
			renderingOptions.DataOffset += ((frameDataSize + this.FramePaddingSize) * (frameNumber - 1));
		}

		// update state, image rendered before can still be saved while rendering the next one
		this.canSaveRenderedImage.Update(this.renderedImageFrame is not null && !this.IsSavingRenderedImage);

        // check color space
        var renderedColorSpace = this.IsColorSpaceManagementEnabled ? this.ColorSpace : ColorSpace.Default;
		var isRenderedColorLinear = this.IsColorSpaceManagementEnabled && this.UseLinearColorSpace;

		// check whether rendering is needed or not, rendering by an edited renderer is forced because the parameters below cannot tell that the image it generates has changed
		var isRenderingNeeded = this.isImageRenderingForced || (this.renderedImageFrame?.Let(it =>
		{
			if (it.FrameNumber != frameNumber)
				return true;
			if (it.ImageRenderer != imageRenderer)
				return true;
			if (it.BitmapBuffer.Width != this.ImageWidth || it.BitmapBuffer.Height != this.ImageHeight)
				return true;
			if (it.RenderingOptions != renderingOptions)
				return true;
			var planeOptions = it.PlaneOptions;
			if (planeOptions is null || planeOptions.Count != planeOptionsList.Count)
				return true;
			for (var i = planeOptionsList.Count - 1; i >= 0; --i)
            {
				if (planeOptions[i] != planeOptionsList[i])
					return true;
            }
			return false;
		}) ?? true);
		
		// select rendered format
		BitmapFormat renderedFormat;
		try
		{
			renderedFormat = await imageRenderer.SelectRenderedFormatAsync(renderingImageDataSource, renderingOptions, planeOptionsList, cancellationTokenSource.Token);
			this.Logger.LogTrace("Select {format} as rendered format", renderedFormat);
		}
		catch (Exception ex)
		{
			if (ex is TaskCanceledException)
				this.Logger.LogWarning("Image rendering for '{sourceFileName}' has been cancelled", sourceFileName);
			else
			{
				// log error
				this.Logger.LogError(ex, "Error occurred while selecting rendered format for '{sourceFileName}'", sourceFileName);
				this.imageRenderingCancellationTokenSource = null;

				// drop cached frames so that the pending report does not resurrect the previous image and reset HasRenderingError
				this.DisposeFilteredImage();
				this.colorSpaceConvertedImageFrame = this.colorSpaceConvertedImageFrame.DisposeAndReturnNull();
				this.renderedImageFrame = this.renderedImageFrame.DisposeAndReturnNull();
				this.UpdateCanMoveToFrames(frameNumber, false);
				this.canSelectFilterParams.Update(false);
				this.canSelectRgbGain.Update(false);

				// request reporting and update state
				Global.RunWithoutError(() => _ = this.ReportRenderedImageAsync(cancellationTokenSource));
				this.SetValue(HasRenderingErrorProp, true);
			}
			return;
		}

		// release the cached mosaic image which cannot be used by this rendering. A dedicated buffer is acquired for the algorithm which prefers one as well as for the algorithm which requires one, but failing to acquire it aborts the rendering only for the latter, the former keeps rendering with the reduced quality of demosaicing in-place instead
		var demosaicingAlgorithm = renderingOptions.Demosaicing;
		var outputBufferRequirement = demosaicingAlgorithm?.CheckOutputBufferRequirement(renderingOptions, this.ImageWidth, this.ImageHeight) ?? OutputBufferRequirement.NotRequired;
		var isMosaicImageNeeded = outputBufferRequirement != OutputBufferRequirement.NotRequired;
		var isMosaicImageMandatory = outputBufferRequirement == OutputBufferRequirement.Required
			|| (outputBufferRequirement == OutputBufferRequirement.Preferred && !this.Settings.GetValueOrDefault(SettingKeys.ReduceDemosaicingQualityWhenInsufficientMemory));
		if (this.cachedMosaicImageFrame is not null)
		{
			var cachedMosaicBitmapBuffer = this.cachedMosaicImageFrame.BitmapBuffer;
			if (!isMosaicImageNeeded
			    || cachedMosaicBitmapBuffer.Width != this.ImageWidth
			    || cachedMosaicBitmapBuffer.Height != this.ImageHeight
			    || cachedMosaicBitmapBuffer.Format != renderedFormat)
			{
				if (this.Application.IsDebugMode)
					this.Logger.LogTrace("Released cached mosaic image frame, size: {width}x{height}", cachedMosaicBitmapBuffer.Width, cachedMosaicBitmapBuffer.Height);
				this.cachedMosaicImageFrame = this.cachedMosaicImageFrame.DisposeAndReturnNull();
			}
		}

		// create rendered image
		if (this.Application.IsDebugMode && isRenderingNeeded)
			this.Logger.LogWarning("Allocate rendered image frame, size: {width}x{height}", this.ImageWidth, this.ImageHeight);
		var renderedImageFrame = isRenderingNeeded ? await this.AllocateRenderedImageFrame(frameNumber, renderedFormat, renderedColorSpace, this.ImageWidth, this.ImageHeight) : null;

		// create the image to keep the mosaic if the algorithm requires or prefers a dedicated buffer to receive the result, the cached frame is taken out of the cache so that releasing the cached images while rendering cannot dispose the frame being rendered into
		var mosaicImageFrame = (ImageFrame?)null;
		if (isRenderingNeeded && isMosaicImageNeeded && renderedImageFrame is not null)
		{
			mosaicImageFrame = this.cachedMosaicImageFrame;
			if (mosaicImageFrame is not null)
			{
				this.cachedMosaicImageFrame = null;
				mosaicImageFrame.BitmapBuffer.ColorSpace = renderedColorSpace;
				if (this.Application.IsDebugMode)
					this.Logger.LogTrace("Use cached mosaic image frame");
			}
			else
			{
				if (this.Application.IsDebugMode)
					this.Logger.LogWarning("Allocate mosaic image frame for demosaicing, size: {width}x{height}", this.ImageWidth, this.ImageHeight);
				mosaicImageFrame = await this.AllocateRenderedImageFrame(frameNumber, renderedFormat, renderedColorSpace, this.ImageWidth, this.ImageHeight);
			}

			// keep rendering without the dedicated buffer, the algorithm which only prefers one interpolates in-place with a reduced quality
			if (mosaicImageFrame is null && !isMosaicImageMandatory)
				this.Logger.LogWarning("Unable to acquire the mosaic image frame, reduce the quality of demosaicing by '{algorithm}'", demosaicingAlgorithm.AsNonNull().Id);
		}
		// acquire the buffer which the algorithm keeps its own intermediate result in. The size is asked only after the arrangement of the output buffer is settled, because an algorithm may keep a different intermediate result in each of them
		var workingBuffer = (WorkingBuffer?)null;
		var isWorkingBufferAcquired = true;
		if (isRenderingNeeded && renderedImageFrame is not null && demosaicingAlgorithm is not null)
		{
			// allocate
			(workingBuffer, isWorkingBufferAcquired) = await this.AcquireWorkingBuffer(demosaicingAlgorithm, renderingOptions, renderedFormat, mosaicImageFrame is not null);

			// the algorithm which only prefers a dedicated output buffer interpolates without one as well, so the one it is holding is given back and the intermediate result of the other arrangement, which may be smaller, is tried before giving up
			if (!isWorkingBufferAcquired && mosaicImageFrame is not null && !isMosaicImageMandatory)
			{
				this.Logger.LogWarning("Unable to acquire the working buffer of demosaicing by '{algorithm}', release the mosaic image frame and reduce the quality", demosaicingAlgorithm.Id);
				mosaicImageFrame = mosaicImageFrame.DisposeAndReturnNull();
				(workingBuffer, isWorkingBufferAcquired) = await this.AcquireWorkingBuffer(demosaicingAlgorithm, renderingOptions, renderedFormat, false);
			}
		}
		if (isRenderingNeeded)
		{
			if (renderedImageFrame is null 
			    || (isMosaicImageMandatory && mosaicImageFrame is null) 
			    || !isWorkingBufferAcquired)
			{
				if (!cancellationTokenSource.IsCancellationRequested)
				{
					this.imageRenderingCancellationTokenSource = null;
					this.SetValue(InsufficientMemoryForRenderedImageProp, this.IsActivated);
					Global.RunWithoutError(() => _ = this.ReportRenderedImageAsync(cancellationTokenSource));
					if (!this.IsActivated && !this.IsHibernated)
					{
						this.Logger.LogWarning("Unable to allocate rendered image frame after deactivation, hibernate the session");
						_ = this.HibernateAsync(); // the images are released after this rendering completes, waiting for it here would wait for this rendering itself
					}
				}
				workingBuffer?.Dispose();
				mosaicImageFrame?.Dispose();
				renderedImageFrame?.Dispose();
				return;
			}
		}

		// update state
		this.SetValue(InsufficientMemoryForRenderedImageProp, false);

		// render
		this.Logger.LogDebug("Render image for '{sourceFileName}', dimensions: {width}x{height}", sourceFileName, this.ImageWidth, this.ImageHeight);
		bool isColorSpaceConversionNeeded = false;
		var isSourceRegionChanged = false;
		var colorSpaceConvertedImageFrame = default(ImageFrame);
		var exception = (Exception?)null;
		try
		{
			// render
			if (isRenderingNeeded && renderedImageFrame is not null)
			{
				// render image, the mosaic image receives the rendered image if demosaicing needs another buffer to put its result into
				var renderingImageFrame = mosaicImageFrame ?? renderedImageFrame;
				renderedImageFrame.RenderingResult = await imageRenderer.RenderAsync(renderingImageDataSource, renderingImageFrame.BitmapBuffer, renderingOptions, planeOptionsList, cancellationTokenSource.Token);

				// perform demosaicing, its duration is counted as part of rendering because it was performed by the image renderer before
				if (demosaicingAlgorithm is not null)
					await this.DemosaicImageAsync(demosaicingAlgorithm, renderingImageFrame.BitmapBuffer, renderedImageFrame.BitmapBuffer, workingBuffer?.Buffer ?? default, renderingOptions, cancellationTokenSource.Token);

				// update state of rendered image
				renderedImageFrame.ImageRenderer = imageRenderer;
				renderedImageFrame.IsColorLinear = isRenderedColorLinear;
				renderedImageFrame.RenderingOptions = renderingOptions;
				renderedImageFrame.PlaneOptions = planeOptionsList;
				renderedImageFrame.SourceRegion = sourceRegion;
			}
			else
			{
				// update the image rendered before, its histograms are generated again for the region of source image which has changed
				this.Logger.LogTrace("No need to render image again with same options");
				var prevRenderedImageFrame = this.renderedImageFrame.AsNonNull();
				prevRenderedImageFrame.BitmapBuffer.ColorSpace = renderedColorSpace;
				prevRenderedImageFrame.IsColorLinear = isRenderedColorLinear;
				if (prevRenderedImageFrame.SourceRegion != sourceRegion)
				{
					prevRenderedImageFrame.SourceRegion = sourceRegion;
					isSourceRegionChanged = true;
				}
			}
			
			// convert color space
			isColorSpaceConversionNeeded = this.Settings.GetValueOrDefault(SettingKeys.ColorSpaceConversionTiming) == ColorSpaceConversionTiming.BeforeApplyingFilters;
			if (isColorSpaceConversionNeeded && !cancellationTokenSource.IsCancellationRequested)
			{
				var screenColorSpace = this.ScreenColorSpace;
				if (this.IsConversionToScreenColorSpaceNeeded(renderedColorSpace))
					colorSpaceConvertedImageFrame = await this.ConvertColorSpaceAsync(renderedImageFrame ?? this.renderedImageFrame.AsNonNull(), renderedColorSpace, screenColorSpace, cancellationTokenSource.Token);
			}
		}
		catch (Exception ex)
		{
			exception = ex;
		}

		// cache the mosaic image for the next rendering, its content is not needed anymore because the demosaiced image is kept by the rendered image
		if (mosaicImageFrame is not null)
		{
			if (this.IsHibernated || !this.IsActivated)
				mosaicImageFrame.Dispose();
			else
			{
				if (this.cachedMosaicImageFrame != mosaicImageFrame)
					this.cachedMosaicImageFrame?.Dispose();
				this.cachedMosaicImageFrame = mosaicImageFrame;
			}
		}
		if (workingBuffer is not null)
		{
			if (this.IsHibernated || !this.IsActivated)
				workingBuffer.Dispose();
			else
			{
				if (this.cachedWorkingBuffer != workingBuffer)
					this.cachedWorkingBuffer?.Dispose();
				this.cachedWorkingBuffer = workingBuffer;
			}
		}

		// generate histograms
		if (exception is null && !cancellationTokenSource.IsCancellationRequested)
		{
			try
			{
				var analyzedImageFrame = renderedImageFrame ?? (isSourceRegionChanged ? this.renderedImageFrame : null);
				if (analyzedImageFrame is not null)
				{
					using var sourceRegionBitmapBuffer = analyzedImageFrame.ShareSourceRegion();
					analyzedImageFrame.Histograms = await BitmapHistograms.CreateAsync(sourceRegionBitmapBuffer, this.SourceImageEffectiveBits, cancellationTokenSource.Token);
				}
			}
			catch (Exception ex)
			{
				if (ex is not TaskCanceledException)
					this.Logger.LogError(ex, "Failed to generate histograms");
			}
		}

		// check whether rendering has been cancelled or not
		if (cancellationTokenSource.IsCancellationRequested)
		{
			this.Logger.LogWarning("Image rendering for '{sourceFileName}' has been cancelled", sourceFileName);
			this.SynchronizationContext.Post(() =>
            {
				colorSpaceConvertedImageFrame?.Dispose();
				renderedImageFrame?.Dispose();
            });
			return;
		}
		this.imageRenderingCancellationTokenSource = null;
		if (this.IsDisposed)
			return;

		// update state and continue filtering if needed
		if (exception is null)
		{
			this.Logger.LogDebug("Image for '{sourceFileName}' rendered", sourceFileName);

			// update state
			if (isColorSpaceConversionNeeded && this.colorSpaceConvertedImageFrame != colorSpaceConvertedImageFrame)
			{
				this.colorSpaceConvertedImageFrame?.Dispose();
				this.colorSpaceConvertedImageFrame = colorSpaceConvertedImageFrame;
			}
			if (renderedImageFrame is not null)
			{
				this.isImageRenderingForced = false;
				this.renderedImageFrame?.Dispose();
				this.renderedImageFrame = renderedImageFrame;
			}
			this.ResetValue(HasRenderingErrorProp);
			this.SetValue(SourceDataSizeProp, frameDataSize);
			this.UpdateCanMoveToFrames(frameNumber, true);
			this.canSelectFilterParams.Update((colorSpaceConvertedImageFrame ?? renderedImageFrame)?.Histograms is not null);
			this.canSelectRgbGain.Update((colorSpaceConvertedImageFrame ?? renderedImageFrame)?.RenderingResult.Let(it =>
				it.HasMeanOfRgb || it.HasWeightedMeanOfRgb) ?? false);

			// filter image or report now
			if (this.IsFilteringRenderedImageNeeded && this.SelectImageFrameToFilter() is not null)
			{
				this.Logger.LogDebug("Continue filtering image after rendering");
				_ = this.FilterImage();
			}
			else
			{
				try
				{
					await this.ReportRenderedImageAsync(cancellationTokenSource);
				}
				catch (Exception ex)
				{
					if (ex is TaskCanceledException)
						return;
				}
			}
		}
		else
		{
			this.Logger.LogError(exception, "Error occurred while rendering image for '{sourceFileName}'", sourceFileName);

			// clear filtered image
			this.DisposeFilteredImage();

			// update state
			colorSpaceConvertedImageFrame?.Dispose();
			renderedImageFrame?.Dispose();
			this.colorSpaceConvertedImageFrame = this.colorSpaceConvertedImageFrame.DisposeAndReturnNull();
			this.renderedImageFrame = this.renderedImageFrame.DisposeAndReturnNull();
			this.SetValue(HasRenderingErrorProp, true);
			this.UpdateCanMoveToFrames(frameNumber, false);
			this.canSelectFilterParams.Update(false);
			this.canSelectRgbGain.Update(false);
			Global.RunWithoutError(() => _ = this.ReportRenderedImageAsync(cancellationTokenSource));
		}
	}


	/// <summary>
	/// Get or set width/height of panel of rendering parameters.
	/// </summary>
	public double RenderingParametersPanelSize
    {
		get => this.GetValue(RenderingParametersPanelSizeProp);
		set => this.SetValue(RenderingParametersPanelSizeProp, value);
    }


	/// <summary>
	/// Get or set requested scaling ratio of rendered image.
	/// </summary>
	public double RequestedImageDisplayScale
	{
		get => this.GetValue(RequestedImageDisplayScaleProp);
		set => this.SetValue(RequestedImageDisplayScaleProp, value);
	}


	// Request token for rendered image memory usage.
	IDisposable? RequestRenderedImageMemoryUsage(long dataSize)
	{
		var maxUsage = this.Settings.GetValueOrDefault(SettingKeys.MaxRenderedImagesMemoryUsageMB) << 20;
		var totalMemoryUsage = SharedRenderedImagesMemoryUsage.Value + dataSize;
		if (totalMemoryUsage <= maxUsage)
		{
			SharedRenderedImagesMemoryUsage.Update(totalMemoryUsage);
			this.SetValue(RenderedImagesMemoryUsageProp, this.RenderedImagesMemoryUsage + dataSize);
			this.Logger.LogDebug("Request {dataSize} for rendered image, total: {totalMemoryUsage}, max: {maxUsage}", dataSize.ToFileSizeString(), totalMemoryUsage.ToFileSizeString(), maxUsage.ToFileSizeString());
			return new RenderedImageMemoryUsageToken(this, dataSize);
		}
		this.Logger.LogError("Unable to request {dataSize} for rendered image, total: {totalMemoryUsage}, max: {maxUsage}", dataSize.ToFileSizeString(), SharedRenderedImagesMemoryUsage.Value.ToFileSizeString(), maxUsage.ToFileSizeString());
		return null;
	}


	// Report rendered image according to current state.
	async Task ReportRenderedImageAsync(CancellationTokenSource cancellationTokenSource)
	{
		// cancel current reporting
		if (this.Application.IsDebugMode)
			this.Logger.LogTrace("Start reporting rendered image");
		this.CancelReportingRenderedImage();
		this.imageReportingCancellationTokenSource = cancellationTokenSource;

		// wait for the color space conversion which is still in progress, such as the one of the reporting being cancelled until it unwinds, which would
		// make the conversion of this reporting fail and the image disappear. a newer reporting takes over if this one is cancelled while waiting
		if (this.IsConvertingColorSpace)
		{
			await this.WaitForColorSpaceConversionCompletionAsync();
			if (cancellationTokenSource.IsCancellationRequested)
			{
				this.Logger.LogWarning("Reporting rendered image has been cancelled while waiting for color space conversion");
				return;
			}
		}

		// get image frame to be used
		var imageFrame = Global.Run(() =>
		{
			if (this.IsFilteringRenderedImageNeeded && !this.ShowUnfilteredImage)
				return this.filteredImageFrame;
			if (this.Settings.GetValueOrDefault(SettingKeys.ColorSpaceConversionTiming) == ColorSpaceConversionTiming.BeforeApplyingFilters)
			{
				// report the rendered image directly if there is no need to convert, but not if the conversion has failed
				if (this.colorSpaceConvertedImageFrame is not null || this.IsConversionToScreenColorSpaceNeeded(this.ColorSpace))
					return this.colorSpaceConvertedImageFrame;
			}
			return this.renderedImageFrame;
		});
		
		// convert color space if needed
		var colorSpaceConvertedImageFrame = default(ImageFrame);
		if (imageFrame is not null && this.Settings.GetValueOrDefault(SettingKeys.ColorSpaceConversionTiming) == ColorSpaceConversionTiming.BeforeRenderingToDisplay)
		{
			var screenColorSpace = this.ScreenColorSpace;
			if (this.IsConversionToScreenColorSpaceNeeded(this.ColorSpace))
			{
				try
				{
					if (this.Application.IsDebugMode)
						this.Logger.LogTrace("Convert color space before reporting rendered image");
					colorSpaceConvertedImageFrame = await this.ConvertColorSpaceAsync(imageFrame, this.ColorSpace, screenColorSpace, cancellationTokenSource.Token);
					if (colorSpaceConvertedImageFrame is null)
						this.Logger.LogError("Failed to convert color space before reporting rendered image");
					imageFrame = colorSpaceConvertedImageFrame;
					if (this.colorSpaceConvertedImageFrame != colorSpaceConvertedImageFrame)
					{
						this.colorSpaceConvertedImageFrame?.Dispose();
						this.colorSpaceConvertedImageFrame = colorSpaceConvertedImageFrame;
					}
				}
				catch (Exception ex)
				{
					// the conversion reports cancellation by OperationCanceledException, TaskCanceledException derives from it
					if (ex is OperationCanceledException)
					{
						this.Logger.LogWarning("Color space conversion has been cancelled before reporting rendered image");
						return;
					}
					this.Logger.LogError(ex, "Error occurred while converting color space before reporting rendered image");
				}

				// give up if the reporting has been cancelled while converting, such as by closing the source, which releases the frame to be reported
				if (cancellationTokenSource.IsCancellationRequested)
				{
					this.Logger.LogWarning("Reporting rendered image has been cancelled while converting color space");
					return;
				}
			}
		}
		
		// report
		if (imageFrame is not null)
		{
			// released cached image if it is not suitable, only the region of source image to be shown is reported
			using var sourceRegionBitmapBuffer = imageFrame.ShareSourceRegion();
			var width = sourceRegionBitmapBuffer.Width;
			var height = sourceRegionBitmapBuffer.Height;
			var avaloniaPixelFormat = this.Settings.GetValueOrDefault(SettingKeys.Render32BitColorsOnly)
				? PixelFormats.Bgra8888
				: sourceRegionBitmapBuffer.Format switch
				{
					BitmapFormat.Bgra32 => PixelFormats.Bgra8888,
					BitmapFormat.Bgra64 => PixelFormats.Rgba64,
					_ => throw new NotSupportedException(),
				};
			if (this.cachedAvaRenderedImage is not null)
			{
				if (this.cachedAvaRenderedImage.PixelSize.Width != width
				    || this.cachedAvaRenderedImage.PixelSize.Height != height
				    || this.cachedAvaRenderedImage.Format != avaloniaPixelFormat)
                {
					if (this.Application.IsDebugMode)
						this.Logger.LogTrace("Release cached Avalonia bitmap, size: {w}x{h}", this.cachedAvaRenderedImage.PixelSize.Width, this.cachedAvaRenderedImage.PixelSize.Height);
					this.cachedAvaRenderedImage = null;
					this.cachedAvaRenderedImageMemoryUsageToken = this.cachedAvaRenderedImageMemoryUsageToken.DisposeAndReturnNull();
                }
            }

			// request memory usage
			IDisposable? memoryUsageToken;
			if (this.cachedAvaRenderedImage is not null)
			{
				if (this.Application.IsDebugMode)
					this.Logger.LogTrace("Use cached Avalonia bitmap, size: {w}x{h}", this.cachedAvaRenderedImage.PixelSize.Width, this.cachedAvaRenderedImage.PixelSize.Height);
				memoryUsageToken = this.cachedAvaRenderedImageMemoryUsageToken.AsNonNull();
				this.cachedAvaRenderedImageMemoryUsageToken = null;
			}
			else
			{
				var dataSize = width * height * (avaloniaPixelFormat.BitsPerPixel >> 3);
				memoryUsageToken = this.RequestRenderedImageMemoryUsage(dataSize);
				while (memoryUsageToken is null)
				{
					// the cached images are kept only to avoid reallocation, releasing them first keeps the image being displayed until
					// there is really nothing else to release, dropping it also drops the bitmap which the next reporting would reuse
					if (this.ReleaseCachedImages())
					{
						this.Logger.LogWarning("Unable to request memory usage for Avalonia Bitmap, release cached images");
						memoryUsageToken = this.RequestRenderedImageMemoryUsage(dataSize);
						continue;
					}
					if (this.RenderedImage is not null)
					{
						this.Logger.LogWarning("Unable to request memory usage for Avalonia Bitmap, drop the image being displayed");
						this.SetValue(QuarterSizeRenderedImageProp, null);
						this.SetValue(RenderedImageProp, null);
						memoryUsageToken = this.RequestRenderedImageMemoryUsage(dataSize);
						continue;
					}
					this.Logger.LogWarning("Unable to request memory usage for Avalonia Bitmap, try hibernating another session");
					if (await HibernateAnotherSessionAsync())
						memoryUsageToken = this.RequestRenderedImageMemoryUsage(dataSize);
					else
					{
						this.Logger.LogError("Unable to request memory usage for Avalonia Bitmap");
						if (colorSpaceConvertedImageFrame != this.colorSpaceConvertedImageFrame)
							colorSpaceConvertedImageFrame?.Dispose();
						this.canSelectFilterParams.Update(false);
						this.canSelectRgbGain.Update(false);
						this.ResetValue(HasRenderingErrorProp);
						this.SetValue(InsufficientMemoryForRenderedImageProp, true);
						this.SetValue(HistogramsProp, null);
						this.SetValue(QuarterSizeRenderedImageProp, null);
						this.SetValue(RenderedImageProp, null);
						return;
					}
				}
			}
			var quarterSizeMemoryUsageToken = (IDisposable?)null;

			// convert to Avalonia bitmap
			var bitmap = (WriteableBitmap?)null;
			var quarterSizeBitmap = (WriteableBitmap?)null;
			WriteableBitmap? thumbnail = null;
			try
			{
				// create full-size Avalonia bitmap
				if (this.cachedAvaRenderedImage is not null)
				{
					bitmap = this.cachedAvaRenderedImage;
					this.cachedAvaRenderedImage = null;
				}
				else
				{
					if (this.Application.IsDebugMode)
						this.Logger.LogWarning("Allocate Avalonia bitmap, size: {width}x{height}", width, height);
					bitmap = await Task.Run(() => new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), avaloniaPixelFormat, AlphaFormat.Unpremul));
				}
				await sourceRegionBitmapBuffer.CopyToAvaloniaBitmapAsync(bitmap, cancellationTokenSource.Token);

				// create quarter-size Avalonia bitmap
				var halfWidth = width >> 1;
				var halfHeight = height >> 1;
				if (!cancellationTokenSource.IsCancellationRequested 
				    && (halfWidth > 1024 || halfHeight > 1024) 
				    && halfWidth > 0 
				    && halfHeight > 0)
				{
					// released cached image if it is not suitable
					if (this.cachedAvaQuarterSizeRenderedImage is not null)
					{
						if (this.cachedAvaQuarterSizeRenderedImage.PixelSize.Width != halfWidth
							|| this.cachedAvaQuarterSizeRenderedImage.PixelSize.Height != halfHeight
							|| this.cachedAvaQuarterSizeRenderedImage.Format != avaloniaPixelFormat)
						{
							if (this.Application.IsDebugMode)
								this.Logger.LogTrace("Release cached quarter-size Avalonia bitmap, size: {w}x{h}", this.cachedAvaQuarterSizeRenderedImage.PixelSize.Width, this.cachedAvaQuarterSizeRenderedImage.PixelSize.Height);
							this.cachedAvaQuarterSizeRenderedImage = null;
							this.cachedAvaQuarterSizeRenderedImageMemoryUsageToken = this.cachedAvaQuarterSizeRenderedImageMemoryUsageToken.DisposeAndReturnNull();
						}
					}

					// request memory usage
					if (this.cachedAvaQuarterSizeRenderedImage is not null)
                    {
						quarterSizeMemoryUsageToken = this.cachedAvaQuarterSizeRenderedImageMemoryUsageToken;
						this.cachedAvaQuarterSizeRenderedImageMemoryUsageToken = null;
                    }
					else
						quarterSizeMemoryUsageToken = this.RequestRenderedImageMemoryUsage(halfWidth * halfHeight * (avaloniaPixelFormat.BitsPerPixel >> 3));

					// create bitmap
					if (quarterSizeMemoryUsageToken is not null)
					{
						if (this.cachedAvaQuarterSizeRenderedImage is not null)
						{
							quarterSizeBitmap = this.cachedAvaQuarterSizeRenderedImage;
							this.cachedAvaQuarterSizeRenderedImage = null;
						}
						else
						{
							if (this.Application.IsDebugMode)
								this.Logger.LogWarning("Allocate quarter-size Avalonia bitmap, size: {halfWidth}x{halfHeight}", halfWidth, halfHeight);
							quarterSizeBitmap = await Task.Run(() => new WriteableBitmap(new PixelSize(halfWidth, halfHeight), new Vector(96, 96), avaloniaPixelFormat, AlphaFormat.Unpremul));
						}
						await sourceRegionBitmapBuffer.CopyToQuarterSizeAvaloniaBitmapAsync(quarterSizeBitmap, cancellationTokenSource.Token);
					}
					else
						this.Logger.LogWarning("Unable to request memory usage for quarter-size Avalonia bitmap");
				}

				// create thumbnail to be shown as placeholder after releasing the image, the image is still reported without it
				if (!cancellationTokenSource.IsCancellationRequested)
				{
					try
					{
						thumbnail = await sourceRegionBitmapBuffer.CreateThumbnailAvaloniaBitmapAsync(RenderedImageThumbnailSize, cancellationTokenSource.Token);
					}
					catch (Exception ex) when (ex is not OperationCanceledException)
					{
						this.Logger.LogError(ex, "Failed to create thumbnail of rendered image");
					}
				}
			}
			catch (Exception ex)
			{
				this.cachedAvaQuarterSizeRenderedImage = null;
				this.cachedAvaRenderedImage = null;
				if (colorSpaceConvertedImageFrame != this.colorSpaceConvertedImageFrame)
					colorSpaceConvertedImageFrame?.Dispose();
				quarterSizeMemoryUsageToken?.Dispose();
				if (bitmap is null)
					memoryUsageToken.Dispose();
				if (ex is OperationCanceledException)
				{
					if (this.Application.IsDebugMode)
						this.Logger.LogWarning("Reporting rendered image has been cancelled");
					memoryUsageToken.Dispose();
					throw;
				}
				this.Logger.LogError(ex, "Failed to convert to Avalonia bitmap");
			}
			if (cancellationTokenSource.IsCancellationRequested)
			{
				if (this.Application.IsDebugMode)
					this.Logger.LogWarning("Reporting rendered image has been cancelled");
				thumbnail?.Dispose();
				throw new TaskCanceledException();
			}

			// update state
			this.cachedAvaRenderedImageMemoryUsageToken = this.cachedAvaRenderedImageMemoryUsageToken.DisposeAndReturnNull();
			this.cachedAvaRenderedImage = this.GetValue(RenderedImageProp) as WriteableBitmap;
			this.cachedAvaRenderedImageMemoryUsageToken = this.avaRenderedImageMemoryUsageToken;
			this.cachedAvaQuarterSizeRenderedImageMemoryUsageToken = this.cachedAvaQuarterSizeRenderedImageMemoryUsageToken.DisposeAndReturnNull();
			this.cachedAvaQuarterSizeRenderedImage = this.GetValue(QuarterSizeRenderedImageProp) as WriteableBitmap;
			this.cachedAvaQuarterSizeRenderedImageMemoryUsageToken = this.avaQuarterSizeRenderedImageMemoryUsageToken;
			this.avaQuarterSizeRenderedImageMemoryUsageToken = quarterSizeMemoryUsageToken;
			this.avaRenderedImageMemoryUsageToken = memoryUsageToken;
			this.canSaveFilteredImage.Update(!this.IsSavingFilteredImage && this.filteredImageFrame is not null);
			this.canSaveRenderedImage.Update(!this.IsSavingRenderedImage);
			this.canSelectFilterParams.Update(imageFrame.Histograms is not null);
			this.canSelectRgbGain.Update(imageFrame.RenderingResult.Let(it =>
				it.HasMeanOfRgb || it.HasWeightedMeanOfRgb));
			this.ResetValue(HasRenderingErrorProp);
			this.SetValue(InsufficientMemoryForRenderedImageProp, false);
			this.SetValue(HistogramsProp, imageFrame.Histograms);
			this.SetValue(QuarterSizeRenderedImageProp, quarterSizeBitmap);
			this.SetValue(RenderedImageProp, bitmap);
			this.SetValue(RenderedImageThumbnailProp, thumbnail);
		}
		else if (!this.IsFilteringRenderedImageNeeded || this.RenderedImage is null)
		{
			// there is nothing to report, the image reported before is kept when the frame is missing only because the filtering
			// which generates it has not completed yet, clearing it would make the image flicker while filtering continuously
			this.canSaveFilteredImage.Update(false);
			this.canSaveRenderedImage.Update(false);
			this.canSelectFilterParams.Update(false);
			this.canSelectRgbGain.Update(false);
			this.SetValue(HistogramsProp, null);
			this.SetValue(QuarterSizeRenderedImageProp, null);
			this.SetValue(RenderedImageProp, null);
		}
		this.imageReportingCancellationTokenSource = null;
		this.releasedCachedImagesAction.Reschedule(ReleaseCachedImagesDelay);
		if (this.Application.IsDebugMode)
			this.Logger.LogTrace("Rendered image reported");
	}


	// Reset brightness adjustment.
	void ResetBrightnessAdjustment()
    {
		this.VerifyAccess();
		if (this.IsDisposed)
			return;
		this.SetValue(BrightnessAdjustmentProp, 0);
    }


	/// <summary>
	/// Command to reset <see cref="BrightnessAdjustment"/>.
	/// </summary>
	public ICommand ResetBrightnessAdjustmentCommand { get; }


	// Reset color adjustment.
	void ResetColorAdjustment()
	{
		this.VerifyAccess();
		if (this.IsDisposed)
			return;
		this.SetValue(BlueColorAdjustmentProp, 0);
		this.SetValue(GreenColorAdjustmentProp, 0);
		this.SetValue(RedColorAdjustmentProp, 0);
	}


	/// <summary>
	/// Command to reset <see cref="BlueColorAdjustment"/>, <see cref="GreenColorAdjustment"/> and <see cref="RedColorAdjustment"/>.
	/// </summary>
	public ICommand ResetColorAdjustmentCommand { get; }


	// Reset contrast adjustment.
	void ResetContrastAdjustment()
	{
		this.VerifyAccess();
		if (this.IsDisposed)
			return;
		this.SetValue(ContrastAdjustmentProp, 0);
	}


	/// <summary>
	/// Command to reset <see cref="ContrastAdjustment"/>.
	/// </summary>
	public ICommand ResetContrastAdjustmentCommand { get; }


	// Reset all filter parameters.
	void ResetFilterParams()
	{
		this.ResetBrightnessAdjustment();
		this.ResetColorAdjustment();
		this.ResetContrastAdjustment();
		this.ResetHighlightAdjustment();
		this.ResetSaturationAdjustment();
		this.ResetShadowAdjustment();
		this.ResetTintAdjustment();
		this.ResetVibranceAdjustment();
		this.ResetWarmthAdjustment();
		this.SetValue(IsGrayscaleFilterEnabledProp, false);
	}


	// Reset all filter parameters by command.
	void ResetFilters()
	{
		// check state
		this.VerifyAccess();
		if (this.IsDisposed || !this.IsSourceOpened)
			return;

		// reset
		this.ResetFilterParams();
	}


	/// <summary>
	/// Command to reset all filter parameters. Only available when source is opened.
	/// </summary>
	public ICommand ResetFiltersCommand { get; }


	// Reset highlight adjustment.
	void ResetHighlightAdjustment()
	{
		this.VerifyAccess();
		if (this.IsDisposed)
			return;
		this.SetValue(HighlightAdjustmentProp, 0);
	}


	/// <summary>
	/// Command to reset <see cref="HighlightAdjustment"/>.
	/// </summary>
	public ICommand ResetHighlightAdjustmentCommand { get; }


	// Reset RGB gain.
	void ResetRgbGain()
	{
		this.VerifyAccess();
		this.VerifyDisposed();
		this.SetValue(BlueColorGainProp, 1.0);
		this.SetValue(GreenColorGainProp, 1.0);
		this.SetValue(RedColorGainProp, 1.0);
		this.renderImageAction.Reschedule();
	}


	/// <summary>
	/// Command to reset RGB gain.
	/// </summary>
	public ICommand ResetRgbGainCommand { get; }


	// Reset saturation adjustment.
	void ResetSaturationAdjustment()
	{
		this.VerifyAccess();
		if (this.IsDisposed)
			return;
		this.SetValue(SaturationAdjustmentProp, 0);
	}


	/// <summary>
	/// Command to reset <see cref="SaturationAdjustment"/>.
	/// </summary>
	public ICommand ResetSaturationAdjustmentCommand { get; }


	// Reset shadow adjustment.
	void ResetShadowAdjustment()
	{
		this.VerifyAccess();
		if (this.IsDisposed)
			return;
		this.SetValue(ShadowAdjustmentProp, 0);
	}


	/// <summary>
	/// Command to reset <see cref="ShadowAdjustment"/>.
	/// </summary>
	public ICommand ResetShadowAdjustmentCommand { get; }


	// Reset tint adjustment.
	void ResetTintAdjustment()
	{
		this.VerifyAccess();
		if (this.IsDisposed)
			return;
		this.SetValue(TintAdjustmentProp, 0);
	}


	/// <summary>
	/// Command to reset <see cref="TintAdjustment"/>.
	/// </summary>
	public ICommand ResetTintAdjustmentCommand { get; }


	// Reset vibrance adjustment.
	void ResetVibranceAdjustment()
	{
		this.VerifyAccess();
		if (this.IsDisposed)
			return;
		this.SetValue(VibranceAdjustmentProp, 0);
	}


	/// <summary>
	/// Command to reset <see cref="VibranceAdjustment"/>.
	/// </summary>
	public ICommand ResetVibranceAdjustmentCommand { get; }


	// Reset warmth adjustment.
	void ResetWarmthAdjustment()
	{
		this.VerifyAccess();
		if (this.IsDisposed)
			return;
		this.SetValue(WarmthAdjustmentProp, 0);
	}


	/// <summary>
	/// Command to reset <see cref="WarmthAdjustment"/>.
	/// </summary>
	public ICommand ResetWarmthAdjustmentCommand { get; }


	/// <summary>
	/// Restore state.
	/// </summary>
	/// <param name="savedState">Root JSON element represents saved state.</param>
	public async Task RestoreState(JsonElement savedState)
    {
		// check parameter
		if (savedState.ValueKind != JsonValueKind.Object)
			return;

		this.Logger.LogWarning("Start restoring state");

		// load rendering parameters
		var fileName = (string?)null;
		List<string>? fileNames = null;
		if (savedState.TryGetProperty(nameof(SourceFileName), out var jsonProperty) && jsonProperty.ValueKind == JsonValueKind.String)
			fileName = jsonProperty.GetString().AsNonNull();
		else if (savedState.TryGetProperty(SourceFileNamesStateKey, out jsonProperty) && jsonProperty.ValueKind == JsonValueKind.Array)
		{
			fileNames = [];
			foreach (var jsonValue in jsonProperty.EnumerateArray())
			{
				if (jsonValue.ValueKind == JsonValueKind.String)
					fileNames.Add(jsonValue.GetString().AsNonNull());
			}
		}
		else
			this.Logger.LogDebug("Restoring state without source file");
		var profile = Global.Run(() =>
		{
			if (savedState.TryGetProperty(nameof(Profile), out var jsonProperty))
			{
				if (jsonProperty.ValueKind == JsonValueKind.Null)
					return ImageRenderingProfile.Default;
				if (jsonProperty.ValueKind == JsonValueKind.String)
				{
					var name = jsonProperty.GetString();
					return ImageRenderingProfiles.UserDefinedProfiles.FirstOrDefault(it => it.Name == name);
				}
			}
			return null;
		});
		var renderer = Global.Run(() =>
		{
			if (savedState.TryGetProperty(nameof(ImageRenderer), out var jsonProperty)
				&& jsonProperty.ValueKind == JsonValueKind.String)
			{
				if (ImageRenderers.TryFindByFormatName(jsonProperty.GetString().AsNonNull(), out var renderer))
					return renderer;
				this.Logger.LogWarning("Cannot find image renderer of '{s}' to restore", jsonProperty.GetString());
			}
			return null;
		});
		var dataOffset = 0L;
		var compression = ImageDataCompression.None;
		var tileWidth = 0;
		var tileHeight = 0;
		var sourceInsets = PixelInsets.Empty;
		var framePaddingSize = 0L;
		var byteOrdering = ByteOrdering.BigEndian;
		var yuvToBgraConverter = this.YuvToBgraConverter;
		string? colorSpaceName = null;
		var isColorSpaceEmbedded = false;
		var useLinearColorSpace = false;
		var demosaicingAlgorithm = this.SelectDefaultDemosaicingAlgorithm(this.BayerPattern);
		var width = 1;
		var height = 1;
		var effectiveBits = new int[this.effectiveBits.Length];
		var blackLevels = new uint[this.blackLevels.Length];
		var whiteLevels = new uint[this.whiteLevels.Length];
		var pixelStrides = new int[this.pixelStrides.Length];
		var rowStrides = new int[this.rowStrides.Length];
		var baseExposure = 0.0;
		var applyLensShading = true;
		var applyToneCurve = true;
		var rGain = 1.0;
		var gGain = 1.0;
		var bGain = 1.0;
		if (savedState.TryGetProperty(nameof(DataOffset), out jsonProperty))
			jsonProperty.TryGetInt64(out dataOffset);
		if (savedState.TryGetProperty(nameof(Compression), out jsonProperty)
			&& (!Enum.TryParse(jsonProperty.GetString(), out compression) || !Enum.IsDefined(compression)))
		{
			this.Logger.LogWarning("Unknown compression '{compression}' to restore", jsonProperty.GetString());
			compression = ImageDataCompression.None;
		}
		if (savedState.TryGetProperty(nameof(TileWidth), out jsonProperty))
			jsonProperty.TryGetInt32(out tileWidth);
		if (savedState.TryGetProperty(nameof(TileHeight), out jsonProperty))
			jsonProperty.TryGetInt32(out tileHeight);
		if (savedState.TryGetProperty(nameof(SourceInsets), out jsonProperty) && !PixelInsets.TryLoadFromJson(jsonProperty, out sourceInsets))
			this.Logger.LogWarning("Unable to restore {name}", nameof(SourceInsets));
		if (savedState.TryGetProperty(nameof(FramePaddingSize), out jsonProperty))
			jsonProperty.TryGetInt64(out framePaddingSize);
		if (savedState.TryGetProperty(nameof(ByteOrdering), out jsonProperty)
			&& Enum.TryParse(jsonProperty.GetString(), out byteOrdering))
		{ }
		if (savedState.TryGetProperty(nameof(YuvToBgraConverter), out jsonProperty))
			YuvToBgraConverter.TryGetByName(jsonProperty.GetString(), out yuvToBgraConverter);
		if (savedState.TryGetProperty(nameof(ColorSpace), out jsonProperty) && jsonProperty.ValueKind == JsonValueKind.String)
			colorSpaceName = jsonProperty.GetString();
		if (savedState.TryGetProperty(IsColorSpaceEmbeddedStateKey, out jsonProperty))
			isColorSpaceEmbedded = jsonProperty.ValueKind == JsonValueKind.True;
		if (savedState.TryGetProperty(nameof(UseLinearColorSpace), out jsonProperty))
			useLinearColorSpace = jsonProperty.ValueKind == JsonValueKind.True;
		if (savedState.TryGetProperty(nameof(DemosaicingAlgorithm), out jsonProperty) && jsonProperty.ValueKind == JsonValueKind.String)
		{
			var demosaicingAlgorithmId = jsonProperty.GetString();
			if (!Media.Demosaicing.DemosaicingAlgorithms.TryGetById(demosaicingAlgorithmId, out demosaicingAlgorithm))
				this.Logger.LogWarning("Unknown demosaicing algorithm to restore, id: {id}", demosaicingAlgorithmId);
		}
		else if (savedState.TryGetProperty("Demosaicing", out jsonProperty) && jsonProperty.ValueKind == JsonValueKind.False)
			demosaicingAlgorithm = Media.Demosaicing.DemosaicingAlgorithms.Bypass;
		if (savedState.TryGetProperty(nameof(ImageWidth), out jsonProperty))
			jsonProperty.TryGetInt32(out width);
		if (savedState.TryGetProperty(nameof(ImageHeight), out jsonProperty))
			jsonProperty.TryGetInt32(out height);
		if (savedState.TryGetProperty("EffectiveBits", out jsonProperty) && jsonProperty.ValueKind == JsonValueKind.Array)
		{
			var index = 0;
			foreach (var jsonValue in jsonProperty.EnumerateArray())
			{
				if (jsonValue.TryGetInt32(out var intValue))
					effectiveBits[index] = intValue;
				++index;
				if (index >= this.effectiveBits.Length)
					break;
			}
		}
		if (savedState.TryGetProperty("BlackLevels", out jsonProperty) && jsonProperty.ValueKind == JsonValueKind.Array)
		{
			var index = 0;
			foreach (var jsonValue in jsonProperty.EnumerateArray())
			{
				if (jsonValue.TryGetUInt32(out var uintValue))
					blackLevels[index] = uintValue;
				++index;
				if (index >= this.blackLevels.Length)
					break;
			}
		}
		if (savedState.TryGetProperty("WhiteLevels", out jsonProperty) && jsonProperty.ValueKind == JsonValueKind.Array)
		{
			var index = 0;
			foreach (var jsonValue in jsonProperty.EnumerateArray())
			{
				if (jsonValue.TryGetUInt32(out var uintValue))
					whiteLevels[index] = uintValue;
				++index;
				if (index >= this.blackLevels.Length)
					break;
			}
		}
		if (savedState.TryGetProperty("PixelStrides", out jsonProperty) && jsonProperty.ValueKind == JsonValueKind.Array)
		{
			var index = 0;
			foreach (var jsonValue in jsonProperty.EnumerateArray())
			{
				if (jsonValue.TryGetInt32(out var intValue))
					pixelStrides[index] = intValue;
				++index;
				if (index >= this.pixelStrides.Length)
					break;
			}
		}
		if (savedState.TryGetProperty("RowStrides", out jsonProperty) && jsonProperty.ValueKind == JsonValueKind.Array)
		{
			var index = 0;
			foreach (var jsonValue in jsonProperty.EnumerateArray())
			{
				if (jsonValue.TryGetInt32(out var intValue))
					rowStrides[index] = intValue;
				++index;
				if (index >= this.rowStrides.Length)
					break;
			}
		}
		if (savedState.TryGetProperty(nameof(BaseExposure), out jsonProperty) && jsonProperty.TryGetDouble(out baseExposure))
			baseExposure = ImageRenderingOptions.CoerceBaseExposure(baseExposure);
		if (savedState.TryGetProperty(nameof(ApplyLensShading), out jsonProperty))
			applyLensShading = jsonProperty.ValueKind != JsonValueKind.False;
		if (savedState.TryGetProperty(nameof(ApplyToneCurve), out jsonProperty))
			applyToneCurve = jsonProperty.ValueKind != JsonValueKind.False;
		if (savedState.TryGetProperty(nameof(RedColorGain), out jsonProperty) && jsonProperty.TryGetDouble(out rGain))
			rGain = ImageRenderingOptions.GetValidRgbGain(rGain);
		if (savedState.TryGetProperty(nameof(GreenColorGain), out jsonProperty) && jsonProperty.TryGetDouble(out gGain))
			gGain = ImageRenderingOptions.GetValidRgbGain(gGain);
		if (savedState.TryGetProperty(nameof(BlueColorGain), out jsonProperty) && jsonProperty.TryGetDouble(out bGain))
			bGain = ImageRenderingOptions.GetValidRgbGain(bGain);

		// load filtering parameters
		var blueColorAdjustment = 0.0;
		var brightnessAdjustment = 0.0;
		var contrastAdjustment = 0.0;
		var greenColorAdjustment = 0.0;
		var highlightAdjustment = 0.0;
		var isGrayscaleFilterEnabled = false;
		var redColorAdjustment = 0.0;
		var saturationAdjustment = 0.0;
		var shadowAdjustment = 0.0;
		var tintAdjustment = 0.0;
		var vibranceAdjustment = 0.0;
		var warmthAdjustment = 0.0;
		if (savedState.TryGetProperty(nameof(BlueColorAdjustment), out jsonProperty))
			jsonProperty.TryGetDouble(out blueColorAdjustment);
		if (savedState.TryGetProperty(nameof(BrightnessAdjustment), out jsonProperty))
			jsonProperty.TryGetDouble(out brightnessAdjustment);
		if (savedState.TryGetProperty(nameof(ContrastAdjustment), out jsonProperty))
			jsonProperty.TryGetDouble(out contrastAdjustment);
		if (savedState.TryGetProperty(nameof(GreenColorAdjustment), out jsonProperty))
			jsonProperty.TryGetDouble(out greenColorAdjustment);
		if (savedState.TryGetProperty(nameof(HighlightAdjustment), out jsonProperty))
			jsonProperty.TryGetDouble(out highlightAdjustment);
		if (savedState.TryGetProperty(nameof(IsGrayscaleFilterEnabled), out jsonProperty))
			isGrayscaleFilterEnabled = jsonProperty.ValueKind != JsonValueKind.False;
		if (savedState.TryGetProperty(nameof(RedColorAdjustment), out jsonProperty))
			jsonProperty.TryGetDouble(out redColorAdjustment);
		if (savedState.TryGetProperty(nameof(SaturationAdjustment), out jsonProperty))
			jsonProperty.TryGetDouble(out saturationAdjustment);
		if (savedState.TryGetProperty(nameof(ShadowAdjustment), out jsonProperty))
			jsonProperty.TryGetDouble(out shadowAdjustment);
		if (savedState.TryGetProperty(nameof(TintAdjustment), out jsonProperty))
			jsonProperty.TryGetDouble(out tintAdjustment);
		if (savedState.TryGetProperty(nameof(VibranceAdjustment), out jsonProperty))
			jsonProperty.TryGetDouble(out vibranceAdjustment);
		if (savedState.TryGetProperty(nameof(WarmthAdjustment), out jsonProperty))
			jsonProperty.TryGetDouble(out warmthAdjustment);

		// load displaying parameters
		var fitToViewport = true;
		var frameNumber = 1L;
		var framePlaybackRate = this.PersistentState.GetValueOrDefault(LatestFramePlaybackRate);
		var histogramsPanelSize = HistogramsPanelSizeProp.DefaultValue;
		Vector? imageViewportCenter = null;
		var isFilterPanelVisible = false;
		var isFramePlaybackLooping = this.PersistentState.GetValueOrDefault(IsInitFramePlaybackLooping);
		var isFramePlaybackRateUnlimited = this.PersistentState.GetValueOrDefault(IsInitFramePlaybackRateUnlimited);
		var isHistogramMeanMarkerVisible = this.PersistentState.GetValueOrDefault(IsInitHistogramMeanMarkerVisible);
		var isHistogramsVisible = this.PersistentState.GetValueOrDefault(IsInitHistogramsPanelVisible);
		var isImageFlippedX = false;
		var isImageFlippedY = false;
		var isRenderingParamsPanelVisible = true;
		var renderingParamsPanelSize = RenderingParametersPanelSizeProp.DefaultValue;
		var rotation = 0;
		var scale = 1.0;
		if (savedState.TryGetProperty(nameof(FitImageToViewport), out jsonProperty))
			fitToViewport = jsonProperty.ValueKind != JsonValueKind.False;
		if (savedState.TryGetProperty(nameof(FrameNumber), out jsonProperty) && jsonProperty.TryGetInt64(out frameNumber))
			frameNumber = Math.Max(1, frameNumber);
		if (savedState.TryGetProperty(nameof(ImageDisplayRotation), out jsonProperty))
			jsonProperty.TryGetInt32(out rotation);
		if (savedState.TryGetProperty(nameof(ImageViewportCenter), out jsonProperty)
		    && jsonProperty.ValueKind == JsonValueKind.Object
		    && jsonProperty.TryGetProperty(nameof(Vector.X), out var centerXProperty)
		    && centerXProperty.TryGetDouble(out var centerX)
		    && jsonProperty.TryGetProperty(nameof(Vector.Y), out var centerYProperty)
		    && centerYProperty.TryGetDouble(out var centerY))
		{
			imageViewportCenter = new Vector(centerX, centerY);
		}
		if (savedState.TryGetProperty(nameof(FramePlaybackRate), out jsonProperty))
			jsonProperty.TryGetInt32(out framePlaybackRate);
		if (savedState.TryGetProperty(nameof(IsFilterPanelVisible), out jsonProperty))
			isFilterPanelVisible = jsonProperty.ValueKind == JsonValueKind.True;
		if (savedState.TryGetProperty(nameof(IsFramePlaybackLooping), out jsonProperty))
			isFramePlaybackLooping = jsonProperty.ValueKind != JsonValueKind.False;
		if (savedState.TryGetProperty(nameof(IsFramePlaybackRateUnlimited), out jsonProperty))
			isFramePlaybackRateUnlimited = jsonProperty.ValueKind == JsonValueKind.True;
		if (savedState.TryGetProperty(nameof(IsHistogramMeanMarkerVisible), out jsonProperty))
			isHistogramMeanMarkerVisible = jsonProperty.ValueKind != JsonValueKind.False;
		if (savedState.TryGetProperty(nameof(IsHistogramsVisible), out jsonProperty))
			isHistogramsVisible = jsonProperty.ValueKind != JsonValueKind.False;
		if (savedState.TryGetProperty(nameof(IsImageFlippedX), out jsonProperty))
			isImageFlippedX = jsonProperty.ValueKind != JsonValueKind.False;
		if (savedState.TryGetProperty(nameof(IsImageFlippedY), out jsonProperty))
			isImageFlippedY = jsonProperty.ValueKind != JsonValueKind.False;
		if (savedState.TryGetProperty(nameof(IsRenderingParametersPanelVisible), out jsonProperty))
			isRenderingParamsPanelVisible = jsonProperty.ValueKind != JsonValueKind.False;
		if (savedState.TryGetProperty(nameof(RequestedImageDisplayScale), out jsonProperty))
			jsonProperty.TryGetDouble(out scale);
		if (savedState.TryGetProperty(nameof(HistogramsPanelSize), out jsonProperty)
			&& jsonProperty.TryGetDouble(out histogramsPanelSize))
		{
			histogramsPanelSize = this.CoerceValue(HistogramsPanelSizeProp, histogramsPanelSize);
			if (!HistogramsPanelSizeProp.ValidationFunction(histogramsPanelSize))
				histogramsPanelSize = HistogramsPanelSizeProp.DefaultValue;
		}
		if (savedState.TryGetProperty(nameof(RenderingParametersPanelSize), out jsonProperty)
			&& jsonProperty.TryGetDouble(out renderingParamsPanelSize))
		{
			renderingParamsPanelSize = this.CoerceValue(RenderingParametersPanelSizeProp, renderingParamsPanelSize);
			if (!RenderingParametersPanelSizeProp.ValidationFunction(renderingParamsPanelSize))
				renderingParamsPanelSize = RenderingParametersPanelSizeProp.DefaultValue;
		}

		// load other state
		if (savedState.TryGetProperty(nameof(CustomTitle), out jsonProperty) && jsonProperty.ValueKind == JsonValueKind.String)
			this.SetValue(CustomTitleProp, jsonProperty.GetString());

		// restore size and visibility of side panels and histograms before opening the source (opening the source may block for a while)
		this.SetValue(RenderingParametersPanelSizeProp, renderingParamsPanelSize);
		this.SetValue(IsFilterPanelVisibleProp, isFilterPanelVisible);
		this.SetValue(IsRenderingParametersPanelVisibleProp, isRenderingParamsPanelVisible);
		this.SetValue(HistogramsPanelSizeProp, histogramsPanelSize);
		this.SetValue(IsHistogramMeanMarkerVisibleProp, isHistogramMeanMarkerVisible);
		this.SetValue(IsHistogramsVisibleProp, isHistogramsVisible);

		// restore scaling and the centre of viewport before opening the source, so that a view attached to the session meanwhile, such as the one of a duplicate, shows the image at the restored scale and centre without zooming from the fitted size
		this.SetValue(FitImageToViewportProp, fitToViewport);
		this.SetValue(RequestedImageDisplayScaleProp, scale);
		this.SetValue(ImageViewportCenterProp, imageViewportCenter);

		// restore parameters of frame playback
		this.SetValue(FramePlaybackRateProp, framePlaybackRate);
		this.SetValue(IsFramePlaybackLoopingProp, isFramePlaybackLooping);
		this.SetValue(IsFramePlaybackRateUnlimitedProp, isFramePlaybackRateUnlimited);

		// open source file
		if (fileName is not null)
		{
			this.isRestoringSource = true;
			await this.OpenSourceFile(new SourceFileParam { FileName = fileName });
			if (!this.IsSourceOpened)
				this.Logger.LogError("Unable to restore source file '{fileName}'", fileName);
		}
		else if (fileNames.IsNotEmpty())
		{
			this.isRestoringSource = true;
			await this.OpenSourceFiles(new SourceFilesParam { FileNames = fileNames });
			if (!this.IsSourceOpened)
				this.Logger.LogError("Unable to restore frame sequence of {count} file(s)", fileNames.Count);
		}

		// apply profile
		if (profile is not null)
			this.SetValue(ProfileProp, profile);

		// select color space after opening the source and applying the profile, so that the color space embedded in the source, which is named differently each time the source is opened, and the one of screen, which are known by the session only, can be restored
		var colorSpace = ColorSpace.Default;
		if (isColorSpaceEmbedded)
		{
			var embeddedColorSpace = this.colorSpaces.FirstOrDefault(it => it.IsEmbedded);
			if (embeddedColorSpace is not null)
				colorSpace = embeddedColorSpace;
			else
				this.Logger.LogWarning("Cannot find embedded color space to restore");
		}
		else if (colorSpaceName is not null)
		{
			var sessionColorSpace = this.colorSpaces.FirstOrDefault(it => it.Name == colorSpaceName);
			if (sessionColorSpace is not null)
				colorSpace = sessionColorSpace;
			else if (!ColorSpace.TryGetColorSpace(colorSpaceName, out colorSpace))
				this.Logger.LogWarning("Cannot find color space '{name}' to restore", colorSpaceName);
		}

		// apply rendering parameters
		if (renderer is not null)
			this.SetValue(ImageRendererProp, renderer);
		this.SetValue(DataOffsetProp, dataOffset);
		this.SetValue(CompressionProp, compression);
		this.SetValue(TileWidthProp, tileWidth);
		this.SetValue(TileHeightProp, tileHeight);
		this.SetValue(SourceInsetsProp, sourceInsets);
		this.SetValue(FramePaddingSizeProp, framePaddingSize);
		this.SetValue(ByteOrderingProp, byteOrdering);
		this.SetValue(YuvToBgraConverterProp, yuvToBgraConverter);
		this.SetValue(ColorSpaceProp, colorSpace);
		this.SetValue(UseLinearColorSpaceProp, useLinearColorSpace);
		this.SetValue(DemosaicingAlgorithmProp, demosaicingAlgorithm);
		this.SetValue(ImageWidthProp, width);
		this.SetValue(ImageHeightProp, height);
		for (var i = effectiveBits.Length - 1; i >= 0; --i)
			this.ChangeEffectiveBits(i, effectiveBits[i]);
		for (var i = blackLevels.Length - 1; i >= 0; --i)
			this.ChangeBlackLevel(i, blackLevels[i]);
		for (var i = whiteLevels.Length - 1; i >= 0; --i)
			this.ChangeWhiteLevel(i, whiteLevels[i]);
		for (var i = pixelStrides.Length - 1; i >= 0; --i)
			this.ChangePixelStride(i, pixelStrides[i]);
		for (var i = rowStrides.Length - 1; i >= 0; --i)
			this.ChangeRowStride(i, rowStrides[i]);
		this.SetValue(BaseExposureProp, baseExposure);
		this.SetValue(ApplyLensShadingProp, applyLensShading);
		this.SetValue(ApplyToneCurveProp, applyToneCurve);
		this.SetValue(RedColorGainProp, rGain);
		this.SetValue(GreenColorGainProp, gGain);
		this.SetValue(BlueColorGainProp, bGain);

		// apply filtering parameters
		this.SetValue(BlueColorAdjustmentProp, blueColorAdjustment);
		this.SetValue(BrightnessAdjustmentProp, brightnessAdjustment);
		this.SetValue(ContrastAdjustmentProp, contrastAdjustment);
		this.SetValue(GreenColorAdjustmentProp, greenColorAdjustment);
		this.SetValue(HighlightAdjustmentProp, highlightAdjustment);
		this.SetValue(IsGrayscaleFilterEnabledProp, isGrayscaleFilterEnabled);
		this.SetValue(RedColorAdjustmentProp, redColorAdjustment);
		this.SetValue(SaturationAdjustmentProp, saturationAdjustment);
		this.SetValue(ShadowAdjustmentProp, shadowAdjustment);
		this.SetValue(TintAdjustmentProp, tintAdjustment);
		this.SetValue(VibranceAdjustmentProp, vibranceAdjustment);
		this.SetValue(WarmthAdjustmentProp, warmthAdjustment);

		// apply displaying parameters, rotation and flips override the ones applied by opening the source
		this.SetValue(FrameNumberProp, frameNumber);
		this.SetValue(ImageDisplayRotationProp, rotation);
		this.SetValue(IsImageFlippedXProp, isImageFlippedX);
		this.SetValue(IsImageFlippedYProp, isImageFlippedY);

		// restore list of files in directory of source
		this.DirectoryFileList.RestoreState(savedState);

		this.Logger.LogWarning("State restored");

		// start rendering
		this.isImageDimensionsEvaluationNeeded = false;
		this.isImagePlaneOptionsResetNeeded = false;
		if (this.IsActivated)
			this.renderImageAction.Reschedule();
		else
			this.renderImageAction.Cancel();
    }


	// Rotate rendered image counter-clockwise.
	void RotateLeft()
	{
		if (!this.IsSourceOpened)
			return;
		var rotation = (int)(this.GetValue(ImageDisplayRotationProp) + 0.5) switch
		{
			0 => 270,
			180 => 90,
			270 => 180,
			_ => 0,
		};
		this.SetValue(ImageDisplayRotationProp, rotation);
		if (this.GetValue(FitImageToViewportProp) 
			&& double.IsFinite(this.fitRenderedImageToViewportScale))
		{
			var scale = (rotation % 180) == 0
				? this.fitRenderedImageToViewportScale
				: this.fitRenderedImageToViewportScaleSwapped;
			this.ZoomTo(scale, false);
		}
		else
			this.updateImageDisplaySizeAction.Schedule();
	}


	/// <summary>
	/// Command for rotating rendered image counter-clockwise.
	/// </summary>
	public ICommand RotateLeftCommand { get; }


	// Rotate rendered image clockwise.
	void RotateRight()
	{
		if (!this.IsSourceOpened)
			return;
		var rotation = (int)(this.GetValue(ImageDisplayRotationProp) + 0.5) switch
		{
			0 => 90,
			90 => 180,
			180 => 270,
			_ => 0,
		};
		this.SetValue(ImageDisplayRotationProp, rotation);
		if (this.GetValue(FitImageToViewportProp) 
			&& double.IsFinite(this.fitRenderedImageToViewportScale))
		{
			var scale = (rotation % 180) == 0
				? this.fitRenderedImageToViewportScale
				: this.fitRenderedImageToViewportScaleSwapped;
			this.ZoomTo(scale, false);
		}
		else
			this.updateImageDisplaySizeAction.Schedule();
	}


	/// <summary>
	/// Command for rotating rendered image clockwise.
	/// </summary>
	public ICommand RotateRightCommand { get; }


	/// <summary>
	/// Get or set row stride of 1st image plane.
	/// </summary>
	public int RowStride1
	{
		get => this.rowStrides[0];
		set => this.ChangeRowStride(0, value);
	}


	/// <summary>
	/// Get or set row stride of 2nd image plane.
	/// </summary>
	public int RowStride2
	{
		get => this.rowStrides[1];
		set => this.ChangeRowStride(1, value);
	}


	/// <summary>
	/// Get or set row stride of 3rd image plane.
	/// </summary>
	public int RowStride3
	{
		get => this.rowStrides[2];
		set => this.ChangeRowStride(2, value);
	}


	// Sample normalized colors from the region of source to be shown of the given frame evenly, after applying the given warmth and tint to them.
	static unsafe List<(double, double, double)> SampleColors(ImageFrame imageFrame, double warmth, double tint, Func<double, double>? toLinear, Func<double, double>? fromLinear)
	{
		// prepare white balancing, sampling only the region of source to be shown rather than the padding around it
		using var buffer = imageFrame.ShareSourceRegion();
		var (gainR, gainG, gainB) = ColorLut.SelectWhiteBalanceGains(warmth, tint, ToneCurveImageFilter.SelectLuminanceWeights(buffer.ColorSpace));
		if (toLinear is null || fromLinear is null)
		{
			toLinear = static it => it;
			fromLinear = static it => it;
		}
		double ApplyGain(double color, double gain) => fromLinear(Math.Min(toLinear(color) * gain, 1));

		// sample colors
		var width = buffer.Width;
		var height = buffer.Height;
		var step = Math.Max(1, (int)Math.Ceiling(Math.Sqrt((double)width * height / FilterParamsSelectionSampleCount)));
		var colors = new List<(double, double, double)>((width / step + 1) * (height / step + 1));
		buffer.Memory.Pin(baseAddress =>
		{
			var rowStride = buffer.RowBytes;
			var r = 0.0;
			var g = 0.0;
			var b = 0.0;
			var a = 0.0;
			switch (buffer.Format)
			{
				case BitmapFormat.Bgra32:
					{
						var unpackFunc = ImageProcessing.SelectBgra32UnpackingAndNormalizing();
						for (var y = 0; y < height; y += step)
						{
							var pixelPtr = (uint*)((byte*)baseAddress + rowStride * y);
							for (var x = 0; x < width; x += step)
							{
								unpackFunc(pixelPtr[x], &b, &g, &r, &a);
								colors.Add((ApplyGain(r, gainR), ApplyGain(g, gainG), ApplyGain(b, gainB)));
							}
						}
					}
					break;
				case BitmapFormat.Bgra64:
					{
						var unpackFunc = ImageProcessing.SelectBgra64UnpackingAndNormalizing();
						for (var y = 0; y < height; y += step)
						{
							var pixelPtr = (ulong*)((byte*)baseAddress + rowStride * y);
							for (var x = 0; x < width; x += step)
							{
								unpackFunc(pixelPtr[x], &b, &g, &r, &a);
								colors.Add((ApplyGain(r, gainR), ApplyGain(g, gainG), ApplyGain(b, gainB)));
							}
						}
					}
					break;
			}
		});
		return colors;
	}


	/// <summary>
	/// Get or set saturation adjustment. Range is [-1.0, 1.0].
	/// </summary>
	public double SaturationAdjustment
	{
		get => this.GetValue(SaturationAdjustmentProp);
		set => this.SetValue(SaturationAdjustmentProp, value);
	}


	// Save as new profile.
	void SaveAsNewProfile(string name)
	{
		// check state
		if (!this.canSaveAsNewProfile.Value)
			return;

		// check name
		if (name.Length == 0)
		{
			this.Logger.LogError("Cannot create profile with empty name");
			return;
		}

		// create profile
		var profile = new ImageRenderingProfile(name, this.ImageRenderer).Also(this.WriteParametersToProfile);
		if (!ImageRenderingProfiles.AddUserDefinedProfile(profile))
		{
			this.Logger.LogError("Unable to add profile '{name}'", name);
			return;
		}

		// switch to profile
		this.SwitchToProfileWithoutApplying(profile);
	}


	/// <summary>
	/// Command for saving current parameters as new profile.
	/// </summary>
	public ICommand SaveAsNewProfileCommand { get; }


	// Save filtered image.
	async Task<bool> SaveFilteredImage(ImageSavingParams parameters)
	{
		// check state
		if (string.IsNullOrWhiteSpace(parameters.FileName))
			return false;
		if (!this.canSaveFilteredImage.Value)
			return false;
		var filteredImageFrame = this.filteredImageFrame;
		if (filteredImageFrame is null)
		{
			this.Logger.LogError("No filtered image to save");
			return false;
		}

		// select color space
		var options = parameters.Options;
		options.ColorSpace = this.SelectOutputColorSpace(filteredImageFrame, options.ColorSpace);
		options.IsSourceColorLinear = filteredImageFrame.IsColorLinear;

		// save image
		var encoder = parameters.Encoder;
		if (encoder is null && !ImageEncoders.TryGetEncoderByFormat(FileFormats.Png, out encoder))
			return false;
		var applyTransformation = this.Settings.GetValueOrDefault(SettingKeys.SaveRenderedImageWithTransformation);
		var flipX = applyTransformation && this.GetValue(IsImageFlippedXProp);
		var flipY = applyTransformation && this.GetValue(IsImageFlippedYProp);
		if (applyTransformation)
			options.Orientation = (int)(this.GetValue(ImageDisplayRotationProp) + 0.5);
		this.canSaveFilteredImage.Update(false);
		this.SetValue(IsSavingFilteredImageProp, true);
		try
		{
			using var sourceRegionBitmapBuffer = filteredImageFrame.ShareSourceRegion();
			using IBitmapBuffer bufferToEncode = flipX || flipY || filteredImageFrame.SourceRegion is not null
				? sourceRegionBitmapBuffer.Flip(flipX, flipY)
				: sourceRegionBitmapBuffer.Share();
			await encoder.AsNonNull().EncodeAsync(bufferToEncode, new FileStreamProvider(parameters.FileName), options, new CancellationToken());
			this.ImageSavingCompleted?.Invoke(this, new(parameters.FileName, true));
			return true;
		}
		catch (Exception ex)
		{
			this.Logger.LogError(ex, "Unable to save filtered image");
			this.ImageSavingCompleted?.Invoke(this, new(parameters.FileName, false));
			return false;
		}
		finally
		{
			this.canSaveFilteredImage.Update(!this.IsFilteringRenderedImage);
			this.SetValue(IsSavingFilteredImageProp, false);
		}
	}


	/// <summary>
	/// Command for saving filtered image to file or stream.
	/// </summary>
	/// <remarks>Type of parameter is <see cref="ImageSavingParams"/>.</remarks>
	public ICommand SaveFilteredImageCommand { get; }


	// Save current parameters to profile.
	async Task SaveProfile()
	{
		// check state
		if (!this.canSaveOrDeleteProfile.Value)
			return;
		var profile = this.Profile;
		if (profile.Type != ImageRenderingProfileType.UserDefined)
		{
			this.Logger.LogError("Cannot save non user defined profile");
			return;
		}

		// update parameters
		this.WriteParametersToProfile(profile);

		// save
		try
		{
			await profile.SaveAsync();
		}
		catch (Exception ex)
		{
			this.Logger.LogError(ex, "Failed to save profile '{profileName}'", profile.Name);
		}
	}


	/// <summary>
	/// Command to save parameters to current profile.
	/// </summary>
	public ICommand SaveProfileCommand { get; }


	// Save rendered image.
	async Task<bool> SaveRenderedImage(ImageSavingParams parameters)
	{
		// check state
		if (string.IsNullOrWhiteSpace(parameters.FileName))
			return false;
		if (!this.canSaveRenderedImage.Value)
			return false;
		var renderedImageFrame = this.renderedImageFrame;
		if (renderedImageFrame is null)
		{
			this.Logger.LogError("No rendered image to save");
			return false;
		}

		// select color space
		var options = parameters.Options;
		options.ColorSpace = this.SelectOutputColorSpace(renderedImageFrame, options.ColorSpace);
		options.IsSourceColorLinear = renderedImageFrame.IsColorLinear;

		// save image
		var encoder = parameters.Encoder;
		if (encoder is null && !ImageEncoders.TryGetEncoderByFormat(FileFormats.Png, out encoder))
			return false;
		var applyTransformation = this.Settings.GetValueOrDefault(SettingKeys.SaveRenderedImageWithTransformation);
		var flipX = applyTransformation && this.GetValue(IsImageFlippedXProp);
		var flipY = applyTransformation && this.GetValue(IsImageFlippedYProp);
		if (applyTransformation)
			options.Orientation = (int)(this.GetValue(ImageDisplayRotationProp) + 0.5);
		this.canSaveRenderedImage.Update(false);
		this.SetValue(IsSavingRenderedImageProp, true);
		try
		{
			using var sourceRegionBitmapBuffer = renderedImageFrame.ShareSourceRegion();
			using IBitmapBuffer bufferToEncode = flipX || flipY || renderedImageFrame.SourceRegion is not null
				? sourceRegionBitmapBuffer.Flip(flipX, flipY)
				: sourceRegionBitmapBuffer.Share();
			await encoder.AsNonNull().EncodeAsync(bufferToEncode, new FileStreamProvider(parameters.FileName), options, new CancellationToken());
			this.ImageSavingCompleted?.Invoke(this, new(parameters.FileName, true));
			return true;
		}
		catch (Exception ex)
		{
			this.Logger.LogError(ex, "Unable to save rendered image");
			this.ImageSavingCompleted?.Invoke(this, new(parameters.FileName, false));
			return false;
		}
		finally
		{
			this.SetValue(IsSavingRenderedImageProp, false);
			this.canSaveRenderedImage.Update(this.renderedImageFrame is not null);
		}
	}


	/// <summary>
	/// Command for saving rendered image to file or stream.
	/// </summary>
	/// <remarks>Type of parameter is <see cref="ImageSavingParams"/>.</remarks>
	public ICommand SaveRenderedImageCommand { get; }


	/// <summary>
	/// Save instance state in JSON format.
	/// </summary>
	public void SaveState(Utf8JsonWriter writer)
	{
		// start
		writer.WriteStartObject();
	
		// file and profile
		var fileName = this.SourceFileName;
		if (!string.IsNullOrEmpty(fileName))
			writer.WriteString(nameof(SourceFileName), fileName.AsNonNull());
		else if (this.imageDataSource is IFileSequenceImageDataSource fileSequenceImageDataSource)
		{
			writer.WritePropertyName(SourceFileNamesStateKey);
			writer.WriteStartArray();
			foreach (var sequenceFileName in fileSequenceImageDataSource.FileNames)
				writer.WriteStringValue(sequenceFileName);
			writer.WriteEndArray();
		}
		else
			this.Logger.LogDebug("Saving state without source file");

		// rendering parameters
		switch (this.Profile.Type)
		{
			case ImageRenderingProfileType.Default:
				writer.WriteNull(nameof(Profile));
				break;
			case ImageRenderingProfileType.UserDefined:
				writer.WriteString(nameof(Profile), this.Profile.Name);
				break;
		}
		writer.WriteString(nameof(ImageRenderer), this.ImageRenderer.Format.Name);
		writer.WriteNumber(nameof(DataOffset), this.DataOffset);
		writer.WriteString(nameof(Compression), this.Compression.ToString());
		writer.WriteNumber(nameof(TileWidth), this.TileWidth);
		writer.WriteNumber(nameof(TileHeight), this.TileHeight);
		if (!this.SourceInsets.IsEmpty)
		{
			writer.WritePropertyName(nameof(SourceInsets));
			this.SourceInsets.WriteToJson(writer);
		}
		writer.WriteNumber(nameof(FramePaddingSize), this.FramePaddingSize);
		writer.WriteString(nameof(ByteOrdering), this.ByteOrdering.ToString());
		writer.WriteString(nameof(YuvToBgraConverter), this.YuvToBgraConverter.Name);
		writer.WriteString(nameof(ColorSpace), this.ColorSpace.Name);
		if (this.ColorSpace.IsEmbedded)
			writer.WriteBoolean(IsColorSpaceEmbeddedStateKey, true);
		if (this.UseLinearColorSpace)
			writer.WriteBoolean(nameof(UseLinearColorSpace), true);
		writer.WriteString(nameof(DemosaicingAlgorithm), this.DemosaicingAlgorithm.Id);
		writer.WriteNumber(nameof(ImageWidth), this.ImageWidth);
		writer.WriteNumber(nameof(ImageHeight), this.ImageHeight);
		writer.WritePropertyName("EffectiveBits");
		writer.WriteStartArray();
		foreach (var n in this.effectiveBits)
			writer.WriteNumberValue(n);
		writer.WriteEndArray();
		writer.WritePropertyName("BlackLevels");
		writer.WriteStartArray();
		foreach (var n in this.blackLevels)
			writer.WriteNumberValue(n);
		writer.WriteEndArray();
		writer.WritePropertyName("WhiteLevels");
		writer.WriteStartArray();
		foreach (var n in this.whiteLevels)
			writer.WriteNumberValue(n);
		writer.WriteEndArray();
		writer.WritePropertyName("PixelStrides");
		writer.WriteStartArray();
		foreach (var n in this.pixelStrides)
			writer.WriteNumberValue(n);
		writer.WriteEndArray();
		writer.WritePropertyName("RowStrides");
		writer.WriteStartArray();
		foreach (var n in this.rowStrides)
			writer.WriteNumberValue(n);
		writer.WriteEndArray();
		if (this.IsBaseExposureSupported)
			writer.WriteNumber(nameof(BaseExposure), this.BaseExposure);
		if (!this.ApplyLensShading)
			writer.WriteBoolean(nameof(ApplyLensShading), false);
		if (!this.ApplyToneCurve)
			writer.WriteBoolean(nameof(ApplyToneCurve), false);
		if (this.IsRgbGainSupported)
		{
			writer.WriteNumber(nameof(RedColorGain), this.RedColorGain);
			writer.WriteNumber(nameof(GreenColorGain), this.GreenColorGain);
			writer.WriteNumber(nameof(BlueColorGain), this.BlueColorGain);
		}

		// filtering parameters
		if (this.HasBrightnessAdjustment)
			writer.WriteNumber(nameof(BrightnessAdjustment), this.BrightnessAdjustment);
		if (this.HasColorAdjustment)
		{
			writer.WriteNumber(nameof(BlueColorAdjustment), this.BlueColorAdjustment);
			writer.WriteNumber(nameof(GreenColorAdjustment), this.GreenColorAdjustment);
			writer.WriteNumber(nameof(RedColorAdjustment), this.RedColorAdjustment);
		}
		if (this.HasContrastAdjustment)
			writer.WriteNumber(nameof(ContrastAdjustment), this.ContrastAdjustment);
		if (this.HasHighlightAdjustment)
			writer.WriteNumber(nameof(HighlightAdjustment), this.HighlightAdjustment);
		if (this.HasSaturationAdjustment)
			writer.WriteNumber(nameof(SaturationAdjustment), this.SaturationAdjustment);
		if (this.HasShadowAdjustment)
			writer.WriteNumber(nameof(ShadowAdjustment), this.ShadowAdjustment);
		if (this.HasTintAdjustment)
			writer.WriteNumber(nameof(TintAdjustment), this.TintAdjustment);
		if (this.HasVibranceAdjustment)
			writer.WriteNumber(nameof(VibranceAdjustment), this.VibranceAdjustment);
		if (this.HasWarmthAdjustment)
			writer.WriteNumber(nameof(WarmthAdjustment), this.WarmthAdjustment);
		writer.WriteBoolean(nameof(IsGrayscaleFilterEnabled), this.IsGrayscaleFilterEnabled);

		// displaying parameters, the centre of viewport is meaningful only when the image is not fitted to the viewport
		var fitToViewport = this.GetValue(FitImageToViewportProp);
		writer.WriteBoolean(nameof(FitImageToViewport), fitToViewport);
		writer.WriteNumber(nameof(FrameNumber), this.FrameNumber);
		writer.WriteNumber(nameof(FramePlaybackRate), this.FramePlaybackRate);
		writer.WriteNumber(nameof(HistogramsPanelSize), this.HistogramsPanelSize);
		writer.WriteNumber(nameof(ImageDisplayRotation), (int)(this.GetValue(ImageDisplayRotationProp) + 0.5));
		if (!fitToViewport && this.GetValue(ImageViewportCenterProp) is { } imageViewportCenter)
		{
			writer.WritePropertyName(nameof(ImageViewportCenter));
			writer.WriteStartObject();
			writer.WriteNumber(nameof(Vector.X), imageViewportCenter.X);
			writer.WriteNumber(nameof(Vector.Y), imageViewportCenter.Y);
			writer.WriteEndObject();
		}
		writer.WriteBoolean(nameof(IsFilterPanelVisible), this.IsFilterPanelVisible);
		writer.WriteBoolean(nameof(IsFramePlaybackLooping), this.IsFramePlaybackLooping);
		writer.WriteBoolean(nameof(IsFramePlaybackRateUnlimited), this.IsFramePlaybackRateUnlimited);
		writer.WriteBoolean(nameof(IsHistogramMeanMarkerVisible), this.IsHistogramMeanMarkerVisible);
		writer.WriteBoolean(nameof(IsHistogramsVisible), this.IsHistogramsVisible);
		writer.WriteBoolean(nameof(IsImageFlippedX), this.IsImageFlippedX);
		writer.WriteBoolean(nameof(IsImageFlippedY), this.IsImageFlippedY);
		writer.WriteBoolean(nameof(IsRenderingParametersPanelVisible), this.IsRenderingParametersPanelVisible);
		writer.WriteNumber(nameof(RequestedImageDisplayScale), this.GetValue(RequestedImageDisplayScaleProp));
		writer.WriteNumber(nameof(RenderingParametersPanelSize), this.RenderingParametersPanelSize);

		// list of files in directory of source
		this.DirectoryFileList.SaveState(writer);

		// other state
		if (this.CustomTitle is not null)
			writer.WriteString(nameof(CustomTitle), this.CustomTitle ?? "");
		
		// complete
		writer.WriteEndObject();
	}


	/// <summary>
	/// Save state of the session to be restored by a duplicate of the session.
	/// </summary>
	/// <returns>Task of saving state. The result is the saved state, which is independent of any <see cref="JsonDocument"/>.</returns>
	public Task<JsonElement> SaveStateForDuplicationAsync()
	{
		// save state
		using var stream = new MemoryStream();
		using (var writer = new Utf8JsonWriter(stream))
			this.SaveState(writer);

		// clone the state because restoring state keeps reading it after the document has been disposed
		using var document = JsonDocument.Parse(stream.ToArray());
		return Task.FromResult(document.RootElement.Clone());
	}
	
	
	// Effective color space of screen.
	ColorSpace ScreenColorSpace => (this.Owner as Workspace)?.EffectiveScreenColorSpace ?? Global.Run(() =>
	{
		ColorSpace.TryGetColorSpace(this.Settings.GetValueOrDefault(SettingKeys.ScreenColorSpaceName), out var colorSpace);
		return colorSpace;
	});


	/// <summary>
	/// Get or set pixel density of current screen.
	/// </summary>
	public double ScreenPixelDensity
	{
		get => this.GetValue(ScreenPixelDensityProp);
		set => this.SetValue(ScreenPixelDensityProp, value);
	}


	// Perform auto brightness adjustment by selecting brightness, contrast, highlight and shadow by the luminance of the image.
	void SelectBrightnessAdjustment()
	{
		// check state
		this.VerifyAccess();
		this.VerifyDisposed();

		// sample luminance of colors which warmth and tint have been applied to
		var imageFrame = this.SelectImageFrameToFilter();
		if (imageFrame is null)
			return;
		var (toLinear, fromLinear) = SelectColorTransferFunctions(imageFrame, imageFrame == this.colorSpaceConvertedImageFrame);
		var warmth = this.canResetWarmthAdjustment.Value ? this.WarmthAdjustment : 0;
		var tint = this.canResetTintAdjustment.Value ? this.TintAdjustment : 0;
		var colors = SampleColors(imageFrame, warmth, tint, toLinear, fromLinear);
		var (weightR, weightG, weightB) = ToneCurveImageFilter.SelectLuminanceWeights(imageFrame.BitmapBuffer.ColorSpace);
		var toLinearOrSelf = toLinear is not null && fromLinear is not null ? toLinear : static it => it;
		var luminances = new double[colors.Count];
		for (var i = colors.Count - 1; i >= 0; --i)
		{
			var (r, g, b) = colors[i];
			luminances[i] = weightR * toLinearOrSelf(r) + weightG * toLinearOrSelf(g) + weightB * toLinearOrSelf(b);
		}

		// select adjustments
		var (brightness, contrast, highlight, shadow) = ColorLut.SelectToneAdjustments(luminances);

		// apply adjustments
		if (this.IsBrightnessAdjustmentSupported)
			this.SetValue(BrightnessAdjustmentProp, brightness);
		if (this.IsContrastAdjustmentSupported)
			this.SetValue(ContrastAdjustmentProp, contrast);
		if (this.IsHighlightAdjustmentSupported)
			this.SetValue(HighlightAdjustmentProp, highlight);
		if (this.IsShadowAdjustmentSupported)
			this.SetValue(ShadowAdjustmentProp, shadow);
		if (this.filterImageAction.IsScheduled)
			this.filterImageAction.Reschedule();
	}


	/// <summary>
	/// Command to apply auto brightness adjustment.
	/// </summary>
	/// <remarks>It selects <see cref="BrightnessAdjustment"/>, <see cref="ContrastAdjustment"/>, <see cref="HighlightAdjustment"/> and <see cref="ShadowAdjustment"/> by the luminance of the image after applying <see cref="WarmthAdjustment"/> and <see cref="TintAdjustment"/>.</remarks>
	public ICommand SelectBrightnessAdjustmentCommand { get; }


	// Perform auto color adjustment by selecting warmth and tint which make the means of linear R, G and B weighted towards neutral colors equal except a slight color cast, and vibrance by how colorful the white balanced image is.
	void SelectColorAdjustment()
	{
		// check state
		this.VerifyAccess();
		this.VerifyDisposed();
		
		// sample linear colors
		var imageFrame = this.SelectImageFrameToFilter();
		if (imageFrame is null)
			return;
		var (toLinear, fromLinear) = SelectColorTransferFunctions(imageFrame, imageFrame == this.colorSpaceConvertedImageFrame);
		var toLinearOrSelf = toLinear is not null && fromLinear is not null ? toLinear : static it => it;
		var colors = SampleColors(imageFrame, 0, 0, toLinear, fromLinear);
		for (var i = colors.Count - 1; i >= 0; --i)
		{
			var (r, g, b) = colors[i];
			colors[i] = (toLinearOrSelf(r), toLinearOrSelf(g), toLinearOrSelf(b));
		}

		// calculate means of linear colors weighted towards neutral colors
		var (meanR, meanG, meanB) = ColorLut.SelectNeutralMeans(colors);
		if (!double.IsFinite(meanR) || !double.IsFinite(meanG) || !double.IsFinite(meanB))
			return;
		if (meanR <= 0 || meanG <= 0 || meanB <= 0)
			return;

		// select warmth and tint, keeping a slight color cast which is likely expected
		var (warmth, tint) = ColorLut.SelectWarmthAndTint(1 / meanR, 1 / meanG, 1 / meanB);
		(warmth, tint) = ColorLut.ApplyAutoWhiteBalanceBands(warmth, tint);
		warmth = Math.Round(Math.Clamp(warmth, -1, 1), 2);
		tint = Math.Round(Math.Clamp(tint, -1, 1), 2);

		// select vibrance
		var vibrance = this.IsVibranceAdjustmentSupported
			? this.SelectVibrance(imageFrame, warmth, tint, toLinear, fromLinear)
			: this.VibranceAdjustment;

		// apply color adjustment
		this.ResetColorAdjustment();
		this.SetValue(TintAdjustmentProp, tint);
		this.SetValue(VibranceAdjustmentProp, vibrance);
		this.SetValue(WarmthAdjustmentProp, warmth);
		if (this.filterImageAction.IsScheduled)
			this.filterImageAction.Reschedule();
	}


	/// <summary>
	/// Command to apply auto color adjustment.
	/// </summary>
	/// <remarks>It selects <see cref="WarmthAdjustment"/> and <see cref="TintAdjustment"/> which make the means of linear R, G and B of the image, weighted towards neutral colors, equal, except a slight color cast which is likely expected, selects <see cref="VibranceAdjustment"/> which is larger for a less colorful white balanced image and never negative, and resets <see cref="BlueColorAdjustment"/>, <see cref="GreenColorAdjustment"/> and <see cref="RedColorAdjustment"/>.</remarks>
	public ICommand SelectColorAdjustmentCommand { get; }


	// Select the functions to transfer colors of given frame to linear colors and back, or Null if colors of the frame are linear.
	static (Func<double, double>?, Func<double, double>?) SelectColorTransferFunctions(ImageFrame frame, bool isColorSpaceConverted)
	{
		// colors converted to the color space of screen
		if (isColorSpaceConverted)
		{
			var colorSpace = frame.BitmapBuffer.ColorSpace;
			if (colorSpace.IsLinear)
				return (null, null);
			return (colorSpace.NumericalTransferToLinear, colorSpace.NumericalTransferFromLinear);
		}

		// rendered colors
		return (frame.RenderingOptions.ColorTransferFuncToLinear, frame.RenderingOptions.ColorTransferFuncFromLinear);
	}


	// Select the default algorithm to replace the one which cannot be used for the given bayer pattern. The algorithm named by the settings comes first, then the one preferred for the pattern, then the default one, and Bypass is the last resort because it supports every pattern by definition.
	DemosaicingAlgorithm SelectDefaultDemosaicingAlgorithm(BayerPattern bayerPattern)
	{
		Media.Demosaicing.DemosaicingAlgorithms.TryGetById(this.Settings.GetValueOrDefault(SettingKeys.DefaultDemosaicingAlgorithm), out var algorithm);
		if (this.CanUseDemosaicingAlgorithmAsDefault(algorithm, bayerPattern))
			return algorithm;
		var preferredAlgorithm = Media.Demosaicing.DemosaicingAlgorithms.SelectPreferred(bayerPattern);
		if (this.CanUseDemosaicingAlgorithmAsDefault(preferredAlgorithm, bayerPattern))
			return preferredAlgorithm;
		var defaultAlgorithm = Media.Demosaicing.DemosaicingAlgorithms.Default;
		if (this.CanUseDemosaicingAlgorithmAsDefault(defaultAlgorithm, bayerPattern))
			return defaultAlgorithm;
		return Media.Demosaicing.DemosaicingAlgorithms.Bypass;
	}


	// Select the image frame which the filters should be applied on, according to the timing of color space conversion.
	ImageFrame? SelectImageFrameToFilter()
	{
		if (this.colorSpaceConvertedImageFrame is not null
		    && this.Settings.GetValueOrDefault(SettingKeys.ColorSpaceConversionTiming) == ColorSpaceConversionTiming.BeforeApplyingFilters)
		{
			return this.colorSpaceConvertedImageFrame;
		}
		return this.renderedImageFrame;
	}


	// Select the color space to export the given frame in, or return null to export its pixels without color space. The colors are exported in the preferred color space if there is one, otherwise in a color space which other applications know.
	ColorSpace? SelectOutputColorSpace(ImageFrame imageFrame, ColorSpace? preferredColorSpace)
	{
		if (!this.Settings.GetValueOrDefault(SettingKeys.EnableColorSpaceManagement))
			return null;
		return preferredColorSpace ?? imageFrame.BitmapBuffer.ColorSpace.SelectOutputColorSpace();
	}


	// Perform auto RGB gain selection.
	void SelectRgbGain()
	{
		// check state
		this.VerifyAccess();
		this.VerifyDisposed();
		
		// get rendering result
		var renderingResult = (this.renderedImageFrame?.RenderingResult).GetValueOrDefault();
		if (double.IsNaN(renderingResult.MeanOfBlue)
			|| double.IsNaN(renderingResult.MeanOfGreen)
			|| double.IsNaN(renderingResult.MeanOfRed))
		{
			return;
		}
		
		// calculate ratio of RGB
		double rRatio;
		double gRatio;
		double bRatio;
		//double mean;
		var refR = renderingResult.WeightedMeanOfRed;
		var refG = renderingResult.WeightedMeanOfGreen;
		var refB = renderingResult.WeightedMeanOfBlue;
		if (double.IsNaN(refR) || double.IsNaN(refG) || double.IsNaN(refB))
		{
			refR = renderingResult.MeanOfRed;
			refG = renderingResult.MeanOfGreen;
			refB = renderingResult.MeanOfBlue;
		}
		if (refR > refG)
		{
			if (refR > refB)
			{
				if (refG > refB) // R > G > B
				{
					rRatio = refG / refR;
					gRatio = 1.0;
					bRatio = refG / refB;
					//mean = refG;
				}
				else // R > B >= G
				{
					rRatio = refB / refR;
					gRatio = refB / refG;
					bRatio = 1.0;
					//mean = refB;
				}
			}
			else // B >= R > G
			{
				rRatio = 1.0;
				gRatio = refR / refG;
				bRatio = refR / refB;
				//mean = refR;
			}
		}
		else if (refG > refB)
		{
			if (refR > refB) // G > R > B
			{
				rRatio = 1.0;
				gRatio = refR / refG;
				bRatio = refR / refB;
				//mean = refR;
			}
			else // G > B >= R
			{
				rRatio = refB / refR;
				gRatio = refB / refG;
				bRatio = 1.0;
				//mean = refB;
			}
		}
		else // B >= G >= R
		{
			rRatio = refG / refR;
			gRatio = 1.0;
			bRatio = refG / refB;
			//mean = refG;
		}
		if (!double.IsFinite(rRatio) || !double.IsFinite(gRatio) || !double.IsFinite(bRatio))
			return;
		if (rRatio == 0 || gRatio == 0 || bRatio == 0)
			return;
		
		// apply RGB gain
		static double Quantize(double value) => (int)(value * 100 + 0.5) / 100.0;
		this.SetValue(RedColorGainProp, Quantize(rRatio));
		this.SetValue(GreenColorGainProp, Quantize(gRatio));
		this.SetValue(BlueColorGainProp, Quantize(bRatio));
		if (this.renderImageAction.IsScheduled)
			this.renderImageAction.Reschedule();
	}


	/// <summary>
	/// Command to apply auto RGB gain selection.
	/// </summary>
	public ICommand SelectRgbGainCommand { get; }


	// Select vibrance by colors sampled from the given frame after applying the given warmth and tint to them.
	double SelectVibrance(ImageFrame imageFrame, double warmth, double tint, Func<double, double>? toLinear, Func<double, double>? fromLinear)
	{
		// sample colors
		var colors = SampleColors(imageFrame, warmth, tint, toLinear, fromLinear);

		// select vibrance
		var saturation = this.canResetSaturationAdjustment.Value ? this.SaturationAdjustment : 0;
		var targetColorfulness = this.Application.Configuration.GetValueOrDefault(ConfigurationKeys.AutoVibranceAdjustmentTargetColorfulness);
		var maxVibrance = this.Application.Configuration.GetValueOrDefault(ConfigurationKeys.MaxAutoVibranceAdjustment);
		return SaturationImageFilter.SelectVibrance(colors, saturation, targetColorfulness, maxVibrance);
	}


	// Select default image renderer according to settings.
	IImageRenderer SelectDefaultImageRenderer()
	{
		if (ImageRenderers.TryFindByFormatName(this.Settings.GetValueOrDefault(SettingKeys.DefaultImageRendererFormatName), out var imageRenderer))
			return imageRenderer.AsNonNull();
		return ImageRenderers.All.SingleOrDefault((candidate) => candidate is L8ImageRenderer) ?? ImageRenderers.All[0];
	}


	/// <summary>
	/// Get color of selected pixel on rendered image.
	/// </summary>
	public Color64 SelectedRenderedImagePixelColor => this.GetValue(SelectedRenderedImagePixelColorProp);


	/// <summary>
	/// Get L*a*b* color of selected pixel on rendered image.
	/// </summary>
	public Tuple<double, double, double> SelectedRenderedImagePixelLabColor => this.GetValue(SelectedRenderedImagePixelLabColorProp);


	/// <summary>
	/// Get XYZ color of selected pixel on rendered image.
	/// </summary>
	public Tuple<double, double, double> SelectedRenderedImagePixelXyzColor => this.GetValue(SelectedRenderedImagePixelXyzColorProp);


	/// <summary>
	/// Get horizontal position of selected pixel on rendered image. Return -1 if no pixel selected.
	/// </summary>
	public int SelectedRenderedImagePixelPositionX => this.GetValue(SelectedRenderedImagePixelPositionXProp);


	/// <summary>
	/// Get vertical position of selected pixel on rendered image. Return -1 if no pixel selected.
	/// </summary>
	public int SelectedRenderedImagePixelPositionY => this.GetValue(SelectedRenderedImagePixelPositionYProp);


	/// <summary>
	/// Select pixel on rendered image.
	/// </summary>
	/// <param name="x">Horizontal position of selected pixel.</param>
	/// <param name="y">Vertical position of selected pixel.</param>
	public unsafe void SelectRenderedImagePixel(int x, int y)
	{
		if (this.IsDisposed)
			return;
		var imageFrame = Global.Run(() =>
		{
			if (this.IsFilteringRenderedImageNeeded && !this.ShowUnfilteredImage)
				return this.filteredImageFrame;
			if (this.Settings.GetValueOrDefault(SettingKeys.ColorSpaceConversionTiming) == ColorSpaceConversionTiming.BeforeApplyingFilters)
				return this.colorSpaceConvertedImageFrame ?? this.renderedImageFrame;
			return this.renderedImageFrame;
		});
		using var renderedImageBuffer = imageFrame?.ShareSourceRegion();
		if (renderedImageBuffer is null 
			|| x < 0 || x >= renderedImageBuffer.Width
			|| y < 0 || y >= renderedImageBuffer.Height)
		{
			if (this.HasSelectedRenderedImagePixel)
			{
				this.SetValue(HasSelectedRenderedImagePixelProp, false);
				this.SetValue(SelectedRenderedImagePixelColorProp, SelectedRenderedImagePixelColorProp.DefaultValue);
				this.SetValue(SelectedRenderedImagePixelLabColorProp, SelectedRenderedImagePixelLabColorProp.DefaultValue);
				this.SetValue(SelectedRenderedImagePixelXyzColorProp, SelectedRenderedImagePixelXyzColorProp.DefaultValue);
				this.SetValue(SelectedRenderedImagePixelPositionXProp, -1);
				this.SetValue(SelectedRenderedImagePixelPositionYProp, -1);
			}
		}
		else
		{
			// get color of pixel
			var argbR = 0.0;
			var argbG = 0.0;
			var argbB = 0.0;
			var color = renderedImageBuffer.Memory.Pin((baseAddress) =>
			{
				var pixelPtr = (byte*)baseAddress + renderedImageBuffer.GetPixelOffset(x, y);
				return renderedImageBuffer.Format switch
				{
					BitmapFormat.Bgra32 => new Color64(pixelPtr[3], pixelPtr[2], pixelPtr[1], pixelPtr[0]).Also((ref it) =>
					{
						argbR = pixelPtr[2] / 255.0;
						argbG = pixelPtr[1] / 255.0;
						argbB = pixelPtr[0] / 255.0;
					}),
					BitmapFormat.Bgra64 => Global.Run(()=>
                    {
						var blue = (ushort)0;
						var green = (ushort)0;
						var red = (ushort)0;
						var alpha = (ushort)0;
						var unpackFunc = ImageProcessing.SelectBgra64Unpacking();
						unpackFunc(*(ulong*)pixelPtr, &blue, &green, &red, &alpha);
						argbR = red / 65535.0;
						argbG = green / 65535.0;
						argbB = blue / 65535.0;
						return new Color64(alpha, red, green, blue);
					}),
					_ => default,
				};
			});

			// convert to Lab color
			var colorSpace = this.ColorSpace;
			var (labL, labA, labB) = colorSpace.RgbToLab(argbR, argbG, argbB);
			labL *= 100;
			labA *= 128;
			labB *= 128;

			// convert to XYZ color
			var (xyzX, xyzY, xyzZ) = colorSpace.RgbToXyz(argbR, argbG, argbB);
			xyzX *= 100;
			xyzY *= 100;
			xyzZ *= 100;

			// update state
			this.SetValue(SelectedRenderedImagePixelColorProp, color);
			this.SetValue(SelectedRenderedImagePixelLabColorProp, new Tuple<double, double, double>(labL, labA, labB));
			this.SetValue(SelectedRenderedImagePixelXyzColorProp, new Tuple<double, double, double>(xyzX, xyzY, xyzZ));
			this.SetValue(SelectedRenderedImagePixelPositionXProp, x);
			this.SetValue(SelectedRenderedImagePixelPositionYProp, y);
			this.SetValue(HasSelectedRenderedImagePixelProp, true);
		}
	}


	/// <summary>
	/// Get or set shadow adjustment for filter.
	/// </summary>
	public double ShadowAdjustment
	{
		get => this.GetValue(ShadowAdjustmentProp);
		set => this.SetValue(ShadowAdjustmentProp, value);
	}


	// Show the thumbnail embedded in the source as placeholder until the image is rendered, if no thumbnail is shown. Only the profile of file format describes the image of the source, and the thumbnail is skipped unless it has the shape of the region to be shown, which drops the thumbnails letterboxed into another shape rather than stretching them.
	void ShowEmbeddedThumbnail()
	{
		// get thumbnail
		var thumbnail = this.Profile.Let(it => it.Type == ImageRenderingProfileType.FileFormat ? it.Thumbnail : null);
		if (thumbnail is null || this.RenderedImageThumbnail is not null)
			return;

		// check shape of thumbnail
		CheckSourceInsets(this.SourceInsets, this.ImageWidth, this.ImageHeight, out var region);
		var thumbnailSize = thumbnail.PixelSize;
		if (region.Width <= 0 || region.Height <= 0 || thumbnailSize.Width <= 0 || thumbnailSize.Height <= 0)
			return;
		var aspectRatio = (double)region.Width / region.Height;
		var thumbnailAspectRatio = (double)thumbnailSize.Width / thumbnailSize.Height;
		if (Math.Abs(thumbnailAspectRatio - aspectRatio) > aspectRatio * MaxEmbeddedThumbnailAspectRatioDifference)
		{
			this.Logger.LogDebug("Skip embedded thumbnail of different shape, size: {thumbnailWidth}x{thumbnailHeight}, region: {width}x{height}", thumbnailSize.Width, thumbnailSize.Height, region.Width, region.Height);
			return;
		}

		// show thumbnail
		this.SetValue(RenderedImageThumbnailProp, thumbnail);
	}


	/// <summary>
	/// Get or set whether the image without filters should be shown instead of the filtered one temporarily.
	/// </summary>
	/// <remarks>The value is not persisted, and it is reset once filtering is no longer needed.</remarks>
	public bool ShowUnfilteredImage
	{
		get => this.GetValue(ShowUnfilteredImageProp);
		set => this.SetValue(ShowUnfilteredImageProp, value);
	}


	/// <summary>
	/// Get size of source image data in bytes.
	/// </summary>
	public long SourceDataSize => this.GetValue(SourceDataSizeProp);


	/// <summary>
	/// Get name of source image file.
	/// </summary>
	public string? SourceFileName => this.GetValue(SourceFileNameProp);


	/// <summary>
	/// Get description of size of source image file.
	/// </summary>
	public string? SourceSizeString => this.GetValue(SourceSizeStringProp);


	/// <summary>
	/// Get the highest effective bits-per-channel among the source image's planes. Returns 8 when no image renderer or planes are available.
	/// </summary>
	public int SourceImageEffectiveBits => this.GetValue(SourceImageEffectiveBitsProp);


	/// <summary>
	/// Get or set number of pixels taken in from each edge of the source image, which is applied before flipping and rotating the image.
	/// </summary>
	/// <remarks>The image is rendered in full and only the region left is shown, analyzed and saved, so changing the insets does not render the image again.
	/// Rendering fails when an inset is negative, which extends the image, or when the insets leave nothing of the image.</remarks>
	public PixelInsets SourceInsets
	{
		get => this.GetValue(SourceInsetsProp);
		set => this.SetValue(SourceInsetsProp, value);
	}


	/// <summary>
	/// Get or set number of pixels taken in from the bottom edge of the source image, which is <see cref="PixelInsets.Bottom"/> of <see cref="SourceInsets"/>.
	/// </summary>
	public int SourceInsetsBottom
	{
		get => this.SourceInsets.Bottom;
		set => this.SourceInsets = this.SourceInsets.Let(it => new PixelInsets(it.Left, it.Top, it.Right, value));
	}


	/// <summary>
	/// Get or set number of pixels taken in from the left edge of the source image, which is <see cref="PixelInsets.Left"/> of <see cref="SourceInsets"/>.
	/// </summary>
	public int SourceInsetsLeft
	{
		get => this.SourceInsets.Left;
		set => this.SourceInsets = this.SourceInsets.Let(it => new PixelInsets(value, it.Top, it.Right, it.Bottom));
	}


	/// <summary>
	/// Get or set number of pixels taken in from the right edge of the source image, which is <see cref="PixelInsets.Right"/> of <see cref="SourceInsets"/>.
	/// </summary>
	public int SourceInsetsRight
	{
		get => this.SourceInsets.Right;
		set => this.SourceInsets = this.SourceInsets.Let(it => new PixelInsets(it.Left, it.Top, value, it.Bottom));
	}


	/// <summary>
	/// Get or set number of pixels taken in from the top edge of the source image, which is <see cref="PixelInsets.Top"/> of <see cref="SourceInsets"/>.
	/// </summary>
	public int SourceInsetsTop
	{
		get => this.SourceInsets.Top;
		set => this.SourceInsets = this.SourceInsets.Let(it => new PixelInsets(it.Left, value, it.Right, it.Bottom));
	}


	// Switch profile without applying parameters.
	void SwitchToProfileWithoutApplying(ImageRenderingProfile profile)
	{
		this.SetValue(ProfileProp, profile);
		this.UpdateCanSaveDeleteProfile();
	}


	/// <summary>
	/// Get or set height of each tile in pixels, or 0 if data is not stored as tiles.
	/// </summary>
	/// <remarks>Data is stored as tiles when either <see cref="TileWidth"/> or <see cref="TileHeight"/> is not 0. Rendering fails when data is stored as tiles but <see cref="IsTileLayoutSupported"/> is false.</remarks>
	public int TileHeight
	{
		get => this.GetValue(TileHeightProp);
		set => this.SetValue(TileHeightProp, value);
	}


	/// <summary>
	/// Get or set width of each tile in pixels, or 0 if data is not stored as tiles.
	/// </summary>
	/// <remarks>Data is stored as tiles when either <see cref="TileWidth"/> or <see cref="TileHeight"/> is not 0. Rendering fails when data is stored as tiles but <see cref="IsTileLayoutSupported"/> is false.</remarks>
	public int TileWidth
	{
		get => this.GetValue(TileWidthProp);
		set => this.SetValue(TileWidthProp, value);
	}


	/// <summary>
	/// Get or set tint adjustment. Range is [-1.0, 1.0].
	/// </summary>
	/// <remarks>Positive value moves colors towards magenta and negative value towards green. It is applied to linear colors before the RGB adjustment.</remarks>
	public double TintAdjustment
	{
		get => this.GetValue(TintAdjustmentProp);
		set => this.SetValue(TintAdjustmentProp, value);
	}


	/// <summary>
	/// Get title of session.
	/// </summary>
	public string? Title { get; private set; }


	// Toggle the given flag of flipping.
	void ToggleImageFlipping(ObservableProperty<bool> property) =>
		this.SetValue(property, !this.GetValue(property));


	/// <summary>
	/// Get total memory usage for rendered images in bytes.
	/// </summary>
	public long TotalRenderedImagesMemoryUsage => this.GetValue(TotalRenderedImagesMemoryUsageProp);


	// Update CanSaveOrDeleteProfile and CanSaveAsNewProfile according to current state.
	void UpdateCanSaveDeleteProfile()
	{
		if (this.IsDisposed)
			return;
		if (!this.IsSourceOpened)
		{
			this.canSaveAsNewProfile.Update(false);
			this.canSaveOrDeleteProfile.Update(false);
		}
		else
		{
			this.canSaveAsNewProfile.Update(true);
			this.canSaveOrDeleteProfile.Update(this.Profile.Type == ImageRenderingProfileType.UserDefined);
		}
	}


	// Update CanZoomIn and CanZoomOut according to current state.
	void UpdateCanZoomInOut()
	{
		if (this.IsDisposed)
			return;
		if (this.GetValue(FitImageToViewportProp) || !this.IsSourceOpened)
		{
			this.canZoomIn.Update(false);
			this.canZoomOut.Update(false);
		}
		else
		{
			var scale = this.GetValue(RequestedImageDisplayScaleProp);
			this.canZoomIn.Update(scale < (MaxRenderedImageScale - 0.001));
			this.canZoomOut.Update(scale > (MinRenderedImageScale + 0.001));
		}
	}


	// Update the list of demosaicing algorithms which support the current bayer pattern.
	void UpdateDemosaicingAlgorithms()
	{
		// insert the algorithms which are supported but not listed yet, each right after the listed algorithm preceding it in the registry so that Bypass is still the first algorithm
		var bayerPattern = this.BayerPattern;
		var allAlgorithms = Media.Demosaicing.DemosaicingAlgorithms.All;
		DemosaicingAlgorithm? previousAlgorithm = null;
		foreach (var algorithm in allAlgorithms)
		{
			if (!this.demosaicingAlgorithms.Contains(algorithm))
			{
				if (!algorithm.IsBayerPatternSupported(bayerPattern))
					continue;
				this.demosaicingAlgorithms.Insert(previousAlgorithm is null ? 0 : this.demosaicingAlgorithms.IndexOf(previousAlgorithm) + 1, algorithm);
			}
			previousAlgorithm = algorithm;
		}

		// select another algorithm after the new one is listed and before the selected one is removed from the list, otherwise the selection of the combo box is reset to null
		var demosaicingAlgorithm = this.DemosaicingAlgorithm;
		if (!demosaicingAlgorithm.IsBayerPatternSupported(bayerPattern) || !allAlgorithms.Contains(demosaicingAlgorithm))
			this.SetValue(DemosaicingAlgorithmProp, this.SelectDefaultDemosaicingAlgorithm(bayerPattern));

		// remove the algorithms which are unsupported or unregistered
		for (var i = this.demosaicingAlgorithms.Count - 1; i >= 0; --i)
		{
			var algorithm = this.demosaicingAlgorithms[i];
			if (!algorithm.IsBayerPatternSupported(bayerPattern) || !allAlgorithms.Contains(algorithm))
				this.demosaicingAlgorithms.RemoveAt(i);
		}

		// follow the order of the registry, which renaming a user-defined algorithm changes, without moving the selected algorithm because the combo box loses the selection of an item being moved, the algorithms in front of it are moved behind it instead
		var selectedAlgorithm = this.DemosaicingAlgorithm;
		var index = 0;
		foreach (var algorithm in allAlgorithms)
		{
			if (!algorithm.IsBayerPatternSupported(bayerPattern))
				continue;
			while (this.demosaicingAlgorithms[index] != algorithm)
			{
				if (algorithm != selectedAlgorithm)
					this.demosaicingAlgorithms.Move(this.demosaicingAlgorithms.IndexOf(algorithm), index);
				else
					this.demosaicingAlgorithms.Move(index, this.demosaicingAlgorithms.IndexOf(algorithm));
			}
			++index;
		}
	}


	// Pass files of the current source to the list of files in directory of source.
	void UpdateDirectoryFileListSourceFiles()
	{
		IList<string> fileNames = this.imageDataSource switch
		{
			IFileSequenceImageDataSource fileSequenceImageDataSource => fileSequenceImageDataSource.FileNames,
			_ => this.SourceFileName is string fileName ? [ fileName ] : [],
		};
		this.DirectoryFileList.SetSourceFiles(fileNames);
	}


	// Update FinalImageSize by the size of region of source image to be shown and the orientation it is displayed in.
	void UpdateFinalImageSize()
	{
		// check state
		if (this.IsDisposed)
			return;
		if (this.GetDisplayedImageSize() is not { } size)
		{
			this.ResetValue(FinalImageSizeProp);
			return;
		}

		// swap the dimensions if the image is rotated sideways
		this.SetValue(FinalImageSizeProp, this.IsImageDisplaySizeSwapped ? new PixelSize(size.Height, size.Width) : size);
	}


	// Update HasColorTables according to the tables held by the session and whether the current renderer applies them or not.
	void UpdateHasColorTables()
	{
		if (this.IsDisposed)
			return;
		var hasColorTables = this.GetValue(ImageRendererProp)?.IsColorTableSupported is true
			&& (this.alphaColorTable is not null
				|| this.blueColorTable is not null
				|| this.greenColorTable is not null
				|| this.redColorTable is not null);
		this.SetValue(HasColorTablesProp, hasColorTables);
	}


	// Update HasLensShading according to the map defined by current profile and whether the current renderer renders a mosaic or not.
	void UpdateHasLensShading()
	{
		if (this.IsDisposed)
			return;
		this.SetValue(HasLensShadingProp, this.IsDemosaicingSupported && this.Profile.LensShading is not null);
	}


	// Update HasToneCurve according to the curve defined by current profile and whether the current renderer renders colors of RGB or a mosaic or not.
	void UpdateHasToneCurve()
	{
		if (this.IsDisposed)
			return;
		var imageFormatCategory = this.GetValue(ImageRendererProp)?.Format.Category;
		this.SetValue(HasToneCurveProp, imageFormatCategory is ImageFormatCategory.Bayer or ImageFormatCategory.RGB && this.Profile.ToneCurve is not null);
	}


	// Update IsAlphaChannelAvailable based on the current renderer's category and (for Compressed) the profile's file format.
	void UpdateIsAlphaChannelAvailable()
	{
		if (this.IsDisposed)
			return;
		var renderer = this.GetValue(ImageRendererProp);
		var available = renderer?.Format.Category switch
		{
			ImageFormatCategory.ARGB => true,
			ImageFormatCategory.Compressed => Global.Run(() =>
			{
				var fileFormat = this.Profile.FileFormat;
				return fileFormat == FileFormats.Png
					|| fileFormat == FileFormats.WebP
					|| fileFormat == FileFormats.Heif
					|| fileFormat == FileFormats.Tiff;
			}),
			_ => false,
		};
		this.SetValue(IsAlphaChannelAvailableProp, available);
	}


	// Update the display size of the placeholder which is shown before rendering any image, the size of a rendered image is kept until the next one is reported.
	void UpdatePlaceholderImageDisplaySize()
	{
		if (this.GetValue(RenderedImageProp) is not null)
			return;
		this.fitRenderedImageToViewportScale = double.NaN;
		this.updateImageDisplaySizeAction.Schedule();
	}


	// Update SourceImageEffectiveBits to the maximum effective bits across the current image's planes, capped at the 16 bits which rendered colors can carry.
	void UpdateSourceImageEffectiveBits()
	{
		if (this.IsDisposed)
			return;
		var imageRenderer = this.GetValue(ImageRendererProp);
		var format = imageRenderer?.Format;
		var maxBits = 0;
		if (format is null || format.Category == ImageFormatCategory.Compressed)
			maxBits = 8;
		else
		{
			var planeCount = format.PlaneDescriptors.Count;
			for (var i = 0; i < planeCount; ++i)
			{
				var bits = this.effectiveBits[i];
				if (bits > maxBits)
					maxBits = bits;
			}
			if (maxBits <= 0)
				maxBits = 8;
			else if (maxBits > 16)
				maxBits = 16;
		}
		this.SetValue(SourceImageEffectiveBitsProp, maxBits);
	}


	// Update title.
	void UpdateTitle()
	{
		// check state
		if (this.IsDisposed)
			return;

		// generate title
		var title = this.CustomTitle
		            ?? (this.SourceFileName is not null
			            ? Path.GetFileName(this.SourceFileName)
			            : this.imageDataSource switch
			            {
				            IFileSequenceImageDataSource fileSequenceImageDataSource => this.Application.GetFormattedString("Session.MultipleFiles", fileSequenceImageDataSource.FrameCount),
				            IMultiFrameImageDataSource multiFrameImageDataSource => this.Application.GetFormattedString("Session.FrameSequence", multiFrameImageDataSource.FrameCount),
				            _ => this.Application.GetString("Session.EmptyTitle")
			            });

		// update property
		if (this.Title != title)
		{
			this.Title = title;
			this.OnPropertyChanged(nameof(this.Title));
		}
	}


	/// <summary>
	/// Get or set whether <see cref="ColorSpace"/> should be treat as linear color space or not.
	/// </summary>
	/// <value></value>
	public bool UseLinearColorSpace
	{
		get => this.GetValue(UseLinearColorSpaceProp);
		set => this.SetValue(UseLinearColorSpaceProp, value);
	}


	/// <summary>
	/// Get or set vibrance adjustment. Range is [-1.0, 1.0].
	/// </summary>
	public double VibranceAdjustment
	{
		get => this.GetValue(VibranceAdjustmentProp);
		set => this.SetValue(VibranceAdjustmentProp, value);
	}


	// Wait for the completion of the color space conversion which is in progress.
	Task WaitForColorSpaceConversionCompletionAsync() =>
		this.colorSpaceConversionCompletionSource?.Task ?? Task.CompletedTask;


	// Wait for the completion of the image filtering which is in progress.
	Task WaitForImageFilteringCompletionAsync() =>
		this.imageFilteringCompletionSource?.Task ?? Task.CompletedTask;


	/// <summary>
	/// Wait for the completion of rendering and filtering image, including the ones which have been requested but are not started yet.
	/// </summary>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>Task of waiting.</returns>
	public async Task WaitForImageReadyAsync(CancellationToken cancellationToken)
	{
		this.VerifyAccess();
		while (!this.IsDisposed
			&& this.IsSourceOpened
			&& this.IsActivated
			&& (this.hasPendingImageRendering
				|| this.renderImageAction.IsScheduled
				|| this.IsRenderingImage
				|| this.filterImageAction.IsScheduled
				|| this.IsFilteringRenderedImage))
		{
			await Task.Delay(ImageReadyCheckingInterval, cancellationToken);
		}
	}


	// Wait for the completion of the image rendering which is in progress.
	Task WaitForImageRenderingCompletionAsync() =>
		this.imageRenderingCompletionSource?.Task ?? Task.CompletedTask;


	/// <summary>
	/// Get or set warmth adjustment. Range is [-1.0, 1.0].
	/// </summary>
	/// <remarks>Positive value makes colors warmer and negative value makes them cooler. It is applied to linear colors before the RGB adjustment.</remarks>
	public double WarmthAdjustment
	{
		get => this.GetValue(WarmthAdjustmentProp);
		set => this.SetValue(WarmthAdjustmentProp, value);
	}


	/// <summary>
	/// Get or set white level of 1st image plane.
	/// </summary>
	public uint WhiteLevel1
	{
		get => this.whiteLevels[0];
		set => this.ChangeWhiteLevel(0, value);
	}


	/// <summary>
	/// Get or set white level of 2nd image plane.
	/// </summary>
	public uint WhiteLevel2
	{
		get => this.whiteLevels[1];
		set => this.ChangeWhiteLevel(1, value);
	}


	/// <summary>
	/// Get or set white level of 3rd image plane.
	/// </summary>
	public uint WhiteLevel3
	{
		get => this.whiteLevels[2];
		set => this.ChangeWhiteLevel(2, value);
	}


	// Write current parameters to given profile.
	void WriteParametersToProfile(ImageRenderingProfile profile)
	{
		profile.Renderer = this.ImageRenderer;
		profile.DataOffset = this.DataOffset;
		profile.Compression = this.Compression;
		profile.TileWidth = this.TileWidth;
		profile.TileHeight = this.TileHeight;
		profile.SourceInsets = this.SourceInsets;
		profile.FramePaddingSize = this.FramePaddingSize;
		profile.ByteOrdering = this.ByteOrdering;
		profile.BayerPattern = this.BayerPattern;
		profile.YuvToBgraConverter = this.YuvToBgraConverter;
		if (this.IsColorSpaceManagementEnabled)
		{
			profile.ColorSpace = this.ColorSpace;
			profile.UseLinearColorSpace = this.UseLinearColorSpace;
		}
		profile.DemosaicingAlgorithm = this.DemosaicingAlgorithm;
		profile.Width = this.ImageWidth;
		profile.Height = this.ImageHeight;
		profile.EffectiveBits = this.effectiveBits;
		profile.BlackLevels = this.blackLevels;
		profile.WhiteLevels = this.whiteLevels;
		profile.PixelStrides = this.pixelStrides;
		profile.RowStrides = this.rowStrides;
		if (this.IsBaseExposureSupported)
			profile.BaseExposure = this.BaseExposure;
		if (this.IsRgbGainSupported)
		{
			profile.RedColorGain = this.RedColorGain;
			profile.GreenColorGain = this.GreenColorGain;
			profile.BlueColorGain = this.BlueColorGain;
		}
		profile.RedColorTable = this.redColorTable;
		profile.GreenColorTable = this.greenColorTable;
		profile.BlueColorTable = this.blueColorTable;
		profile.AlphaColorTable = this.alphaColorTable;
		profile.LensShading = this.Profile.LensShading;
		profile.ToneCurve = this.Profile.ToneCurve;
	}


	/// <summary>
	/// Get or set YUV to RGB converter.
	/// </summary>
	public YuvToBgraConverter YuvToBgraConverter
    {
		get => this.GetValue(YuvToBgraConverterProp);
		set => this.SetValue(YuvToBgraConverterProp, value);
    }


	// Zoom-in rendered image.
	void ZoomIn()
	{
		this.VerifyAccess();
		this.VerifyDisposed();
		if (!this.canZoomIn.Value)
			return;
		var scale = this.GetValue(RequestedImageDisplayScaleProp).Let((it) =>
		{
			if (it <= 0.999)
				return (Math.Floor(it * 20) + 1) / 20;
			return (int)it + 1;
		});
		scale = this.ZoomTo(scale);
		if (double.IsFinite(scale))
			this.SetValue(RequestedImageDisplayScaleProp, scale);
	}


	/// <summary>
	/// Command of zooming-in rendered image.
	/// </summary>
	public ICommand ZoomInCommand { get; }


	// Zoom-out rendered image.
	void ZoomOut()
	{
		this.VerifyAccess();
		this.VerifyDisposed();
		if (!this.canZoomOut.Value)
			return;
		var scale = this.GetValue(RequestedImageDisplayScaleProp).Let((it) =>
		{
			if (it <= 1.001)
				return (Math.Ceiling(it * 20) - 1) / 20;
			return Math.Ceiling(it) - 1;
		});
		scale = this.ZoomTo(scale);
		if (double.IsFinite(scale))
			this.SetValue(RequestedImageDisplayScaleProp, scale);
	}


	/// <summary>
	/// Command of zooming-out rendered image.
	/// </summary>
	public ICommand ZoomOutCommand { get; }


	/// <summary>
	/// Zoom rendered image to given scale.
	/// </summary>
	/// <param name="scale">Target scale. Clamped to the allowed range unless fitting to viewport.</param>
	/// <param name="animate">Whether to animate the zoom; pass <see langword="false"/> for direct manipulation (e.g. pinch).</param>
	/// <returns>The actually applied scale, or <see cref="double.NaN"/> if the request was rejected.</returns>
	public double ZoomTo(double scale, bool animate = true)
    {
		// check state
		this.VerifyAccess();
		this.VerifyDisposed();
		if (!this.GetValue(FitImageToViewportProp) && !this.canZoomTo.Value)
			return double.NaN;
		if (!double.IsFinite(scale))
			return double.NaN;

		// check zoom
		if (!this.GetValue(FitImageToViewportProp))
		{
			if (scale < MinRenderedImageScale)
				scale = MinRenderedImageScale;
			else if (scale > MaxRenderedImageScale)
				scale = MaxRenderedImageScale;
		}
		var initScale = this.GetValue(ImageDisplayScaleProp);
		if (!double.IsFinite(initScale))
			animate = false;

		// cancel current zooming
		this.CompleteZooming(false);

		// start zooming
		if (animate)
		{
			this.imageScalingAnimator = new DoubleAnimator(initScale, scale).Also(it =>
			{
				it.Completed += (_, _) => 
				{
					this.SetValue(ImageDisplayScaleProp, it.EndValue);
					this.updateImageDisplaySizeAction.Execute();
					this.CompleteZooming(true);
				};
				it.Duration = TimeSpan.FromMilliseconds(this.Application.Configuration.GetValueOrDefault(ConfigurationKeys.ZoomAnimationDuration));
				it.Interpolator = ZoomingInterpolator;
				it.ProgressChanged += (_, _) =>
				{
					this.SetValue(ImageDisplayScaleProp, it.Value);
					this.updateImageDisplaySizeAction.Execute();
				};
				it.Start();
			});
			this.SetValue(IsZoomingProp, true);
		}
		else
		{
			this.SetValue(ImageDisplayScaleProp, scale);
			this.SetValue(IsZoomingProp, false);
			this.updateImageDisplaySizeAction.Execute();
		}
		return scale;
    }


	/// <summary>
	/// Command to start smooth zooming to given scale.
	/// </summary>
	/// <remarks>Type of parameter is <see cref="double"/>.</remarks>
	public ICommand ZoomToCommand { get; }
}
