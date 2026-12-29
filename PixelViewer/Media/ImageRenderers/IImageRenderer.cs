using Avalonia;
using Avalonia.Media.Imaging;
using Carina.PixelViewer.Media.Demosaicing;
using CarinaStudio;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Carina.PixelViewer.Media.ImageRenderers;

/// <summary>
/// Object to render image into <see cref="Bitmap"/>.
/// </summary>
interface IImageRenderer : INotifyPropertyChanged
{
	/// <summary>
	/// Create default rendering options for each plane.
	/// </summary>
	/// <param name="width">Width of image in pixels.</param>
	/// <param name="height">Height of pixel in pixels.</param>
	/// <returns>List of <see cref="ImagePlaneOptions"/>.</returns>
	IList<ImagePlaneOptions> CreateDefaultPlaneOptions(int width, int height);


	/// <summary>
	/// Evaluate pixel count for data provided by given <see cref="IImageDataSource"/>.
	/// </summary>
	/// <param name="source"><see cref="IImageDataSource"/>.</param>
	/// <returns>Pixel count.</returns>
	int EvaluatePixelCount(IImageDataSource source);


	/// <summary>
	/// Evaluate size of data need to be consumed from source.
	/// </summary>
	/// <param name="width">Width of image in pixels.</param>
	/// <param name="height">Height of image in pixels.</param>
	/// <param name="renderingOptions">Rendering options.</param>
	/// <param name="planeOptions">Rendering options for each plane.</param>
	/// <returns>Data size in bytes.</returns>
	long EvaluateSourceDataSize(int width, int height, ImageRenderingOptions renderingOptions, IList<ImagePlaneOptions> planeOptions);


	/// <summary>
	/// Format supported by this renderer.
	/// </summary>
	/// <remarks>A user-defined format is replaced by a new instance when the user edits it, <see cref="INotifyPropertyChanged.PropertyChanged"/> is raised in that case.</remarks>
	ImageFormat Format { get; }


	/// <summary>
	/// Check whether this renderer is a built-in renderer or not.
	/// </summary>
	/// <remarks>The format of a built-in renderer is fixed, only the format of a non-built-in renderer can be changed by user.</remarks>
	bool IsBuiltIn { get; }


	/// <summary>
	/// Check whether <see cref="ImageRenderingOptions.BaseExposure"/> is applied by this renderer or not.
	/// </summary>
	/// <remarks>The base exposure is ignored by a renderer which reports False.</remarks>
	bool IsBaseExposureSupported => false;


	/// <summary>
	/// Check whether the color tables in <see cref="ImageRenderingOptions"/> are applied by this renderer or not.
	/// </summary>
	/// <remarks>The color tables are ignored by a renderer which reports False, so the effective bits of the image
	/// should keep being applied by the caller in that case.</remarks>
	bool IsColorTableSupported { get; }


	/// <summary>
	/// Check whether <see cref="ImageRenderingOptions.BlueGain"/>, <see cref="ImageRenderingOptions.GreenGain"/> and <see cref="ImageRenderingOptions.RedGain"/> are applied by this renderer or not.
	/// </summary>
	/// <remarks>The gains are ignored by a renderer which reports False.</remarks>
	bool IsRgbGainSupported => false;


	/// <summary>
	/// Start rendering.
	/// </summary>
	/// <param name="source"><see cref="IImageDataSource"/>.</param>
	/// <param name="bitmapBuffer"><see cref="IBitmapBuffer"/> to receive rendered image. The format of buffer should be same as result of <see cref="SelectRenderedFormatAsync"/>.</param>
	/// <param name="renderingOptions">Rendering options.</param>
	/// <param name="planeOptions">Rendering options for each plane.</param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>Task of rendering.</returns>
	Task<ImageRenderingResult> RenderAsync(IImageDataSource source, IBitmapBuffer bitmapBuffer, ImageRenderingOptions renderingOptions, IList<ImagePlaneOptions> planeOptions, CancellationToken cancellationToken);


	/// <summary>
	/// Select proper format to be rendered by this renderer.
	/// </summary>
	/// <param name="source"><see cref="IImageDataSource"/>.</param>
	/// <param name="renderingOptions">Rendering options.</param>
	/// <param name="planeOptions">Rendering options for each plane.</param>
	/// <param name="cancellationToken">Cancellation token.</param>
	/// <returns>Task of format selection.</returns>
	Task<BitmapFormat> SelectRenderedFormatAsync(IImageDataSource source, ImageRenderingOptions renderingOptions, IList<ImagePlaneOptions> planeOptions, CancellationToken cancellationToken = default);
}


/// <summary>
/// Options of single plane for rendering image.
/// </summary>
struct ImagePlaneOptions : IEquatable<ImagePlaneOptions>
{
	/// <summary>
	/// Initialize fields in <see cref="ImagePlaneOptions"/> structure.
	/// </summary>
	/// <param name="pixelStride">Pixel stride in bytes.</param>
	/// <param name="rowStride">Row stride in bytes.</param>
	public ImagePlaneOptions(int pixelStride, int rowStride) : this(pixelStride << 3, pixelStride, rowStride)
	{ }


	/// <summary>
	/// Initialize fields in <see cref="ImagePlaneOptions"/> structure.
	/// </summary>
	/// <param name="effectiveBits">Effective bits to render color in each pixel.</param>
	/// <param name="pixelStride">Pixel stride in bytes.</param>
	/// <param name="rowStride">Row stride in bytes.</param>
	public ImagePlaneOptions(int effectiveBits, int pixelStride, int rowStride)
	{
		this.BlackLevel = null;
		this.EffectiveBits = effectiveBits;
		this.PixelStride = pixelStride;
		this.RowStride = rowStride;
		this.WhiteLevel = null;
	}


	/// <summary>
	/// Initialize fields in <see cref="ImagePlaneOptions"/> structure.
	/// </summary>
	/// <param name="effectiveBits">Effective bits to render color in each pixel.</param>
	/// <param name="blackLevel">Black level.</param>
	/// <param name="whiteLevel">White level.</param>
	/// <param name="pixelStride">Pixel stride in bytes.</param>
	/// <param name="rowStride">Row stride in bytes.</param>
	public ImagePlaneOptions(int effectiveBits, uint blackLevel, uint whiteLevel, int pixelStride, int rowStride)
	{
		this.BlackLevel = blackLevel;
		this.EffectiveBits = effectiveBits;
		this.PixelStride = pixelStride;
		this.RowStride = rowStride;
		this.WhiteLevel = whiteLevel;
	}


	/// <summary>
	/// Black level.
	/// </summary>
	public uint? BlackLevel { get; set; }


	/// <inheritdoc/>
	public bool Equals(ImagePlaneOptions options) =>
		this.BlackLevel == options.BlackLevel
		&& this.EffectiveBits == options.EffectiveBits
		&& this.PixelStride == options.PixelStride
		&& this.RowStride == options.RowStride
		&& this.WhiteLevel == options.WhiteLevel;


	/// <inheritdoc/>
	public override bool Equals([NotNullWhen(true)] object? obj) =>
		obj is ImagePlaneOptions options && this.Equals(options);


    /// <summary>
    /// Effective bits to render color in each pixel.
    /// </summary>
    public int EffectiveBits { get; set; }


	/// <inheritdoc/>
	public override int GetHashCode() =>
		this.RowStride;


    /// <summary>
    /// Equality operator.
    /// </summary>
    public static bool operator ==(ImagePlaneOptions left, ImagePlaneOptions right) =>
		left.Equals(right);


	/// <summary>
	/// Inequality operator.
	/// </summary>
	public static bool operator !=(ImagePlaneOptions left, ImagePlaneOptions right) =>
		!left.Equals(right);


	/// <summary>
	/// Pixel stride in bytes.
	/// </summary>
	public int PixelStride { get; set; }


	/// <summary>
	/// Row stride in bytes.
	/// </summary>
	public int RowStride { get; set; }


	/// <summary>
	/// White level.
	/// </summary>
	public uint? WhiteLevel { get; set; }
}


/// <summary>
/// Extensions for <see cref="IImageRenderer"/>.
/// </summary>
static class ImageRendererExtensions
{
	// Static fields.
	static readonly Regex NumberRegex = new Regex("[\\d]+");


	/// <summary>
	/// Evaluate rendering dimensions for given <see cref="IImageDataSource"/>.
	/// </summary>
	/// <param name="renderer"><see cref="IImageRenderer"/>.</param>
	/// <param name="source"><see cref="IImageDataSource"/>.</param>
	/// <param name="aspectRatio">Preferred aspect ratio.</param>
	/// <param name="alignment">Size alignment.</param>
	/// <returns>Evaluated dimensions, or null if unable to evaluate.</returns>
	public static PixelSize? EvaluateDimensions(this IImageRenderer renderer, IImageDataSource source, AspectRatio aspectRatio, int alignment = 16)
	{
		// check pixel count
		int maxPixelCount = renderer.EvaluatePixelCount(source);
		if (maxPixelCount <= 0)
			return null;

		// evaluate by name of file, or by name of its directory if the name of file has no dimensions
		if (aspectRatio == AspectRatio.Unknown)
		{
			if (source is not FileImageDataSource fileImageDataSource)
				return null;
			var filePath = fileImageDataSource.FileName;
			return EvaluateDimensionsByName(Path.GetFileName(filePath), maxPixelCount)
				?? EvaluateDimensionsByName(Path.GetFileName(Path.GetDirectoryName(filePath)), maxPixelCount);
		}

		// evaluate by aspect ratio
		if (alignment < 0)
			throw new ArgumentOutOfRangeException(nameof(alignment));
		var ratio = aspectRatio.CalculateRatio();
		if (double.IsNaN(ratio))
			return null;
		var height = (int)Math.Sqrt(maxPixelCount / ratio);
		var width = (int)(height * ratio);
		return new PixelSize(
			width.Let((it) =>
			{
				if (alignment == 0)
					return it;
				return Math.Max(1, it - (it % alignment));
			}),
			height.Let((it) =>
			{
				if (alignment == 0)
					return it;
				return Math.Max(1, it - (it % alignment));
			})
		);
	}


	// Evaluate dimensions by the adjacent numbers in given name whose product is the nearest to the maximum pixel count without exceeding it.
	static PixelSize? EvaluateDimensionsByName(string? name, int maxPixelCount)
	{
		// check name
		if (string.IsNullOrEmpty(name))
			return null;

		// find the nearest dimensions
		PixelSize? nearestDimensions = null;
		var nearestPixelCount = 0L;
		int? width = null;
		for (var match = NumberRegex.Match(name); match.Success; match = match.NextMatch())
		{
			// skip the number which is too large to be a dimension, such as a timestamp, without pairing the numbers around it
			if (!int.TryParse(match.Value, out var number))
			{
				width = null;
				continue;
			}

			// check the dimensions made of previous number and the number
			if (width is not null)
			{
				var pixelCount = (long)width.Value * number;
				if (pixelCount > nearestPixelCount && pixelCount <= maxPixelCount)
				{
					nearestDimensions = new PixelSize(width.Value, number);
					nearestPixelCount = pixelCount;
				}
			}

			// use the number as width of next dimensions
			width = number;
		}
		return nearestDimensions;
	}
}


/// <summary>
/// Options for rendering image.
/// </summary>
struct ImageRenderingOptions : IEquatable<ImageRenderingOptions>
{
	/// <summary>
	/// Maximum value of <see cref="BaseExposure"/> in EV.
	/// </summary>
	public const double MaxBaseExposure = 10;


	/// <summary>
	/// Maximum value of <see cref="BlueGain"/>, <see cref="GreenGain"/> and <see cref="RedGain"/>.
	/// </summary>
	public const double MaxRgbGain = 100;


	/// <summary>
	/// Minimum value of <see cref="BaseExposure"/> in EV.
	/// </summary>
	public const double MinBaseExposure = -10;


	/// <summary>
	/// Minimum difference between two values of <see cref="BaseExposure"/> in EV for them to be treated as different.
	/// </summary>
	public const double MinBaseExposureDifference = 0.001;


	/// <summary>
	/// Minimum value of <see cref="BlueGain"/>, <see cref="GreenGain"/> and <see cref="RedGain"/>.
	/// </summary>
	public const double MinRgbGain = 0.01;


	/// <summary>
	/// Minimum difference between two values of <see cref="BlueGain"/>, <see cref="GreenGain"/> or <see cref="RedGain"/> for them to be treated as different.
	/// </summary>
	public const double MinRgbGainDifference = 0.00001;


	/// <summary>
	/// Table which maps the value of alpha channel of source image to the color to be rendered, or Null if the values are rendered directly.
	/// </summary>
	/// <remarks>The instance is borrowed from the caller, the renderer should share it before rendering the image.</remarks>
	public ColorTable? AlphaColorTable { get; set; }


	/// <summary>
	/// Base exposure in EV, the colors of rendered image are scaled by 2^<see cref="BaseExposure"/>.
	/// </summary>
	public double BaseExposure { get; set; }


	/// <summary>
	/// Pattern of Bayer Filter.
	/// </summary>
	public BayerPattern BayerPattern { get; set; }


	/// <summary>
	/// Table which maps the value of blue channel of source image to the color to be rendered, or Null if the values are rendered directly.
	/// </summary>
	/// <remarks>The instance is borrowed from the caller, the renderer should share it before rendering the image.</remarks>
	public ColorTable? BlueColorTable { get; set; }


	/// <summary>
	/// Gain of blue color when rendering.
	/// </summary>
	public double BlueGain { get; set; }


	/// <summary>
	/// Byte ordering.
	/// </summary>
	public ByteOrdering ByteOrdering { get; set; }


	/// <summary>
	/// Function to transfer normalized linear color to normalized color of source image, or Null if colors of source image are linear.
	/// </summary>
	/// <remarks>The base exposure and the RGB gains are applied to linear colors. The function is used only when <see cref="ColorTransferFuncToLinear"/> is also defined, and it should be the inverse of that function.</remarks>
	public Func<double, double>? ColorTransferFuncFromLinear { get; set; }


	/// <summary>
	/// Function to transfer normalized color of source image to normalized linear color, or Null if colors of source image are linear.
	/// </summary>
	/// <remarks>The base exposure and the RGB gains are applied to linear colors. The function is used only when <see cref="ColorTransferFuncFromLinear"/> is also defined, and it should be the inverse of that function.</remarks>
	public Func<double, double>? ColorTransferFuncToLinear { get; set; }


	/// <summary>
	/// Coerce base exposure into valid range.
	/// </summary>
	/// <param name="baseExposure">Original base exposure in EV.</param>
	/// <returns>Valid base exposure in EV.</returns>
	public static double CoerceBaseExposure(double baseExposure)
	{
		if (!double.IsFinite(baseExposure))
			return 0;
		return Math.Clamp(baseExposure, MinBaseExposure, MaxBaseExposure);
	}


	/// <summary>
	/// Compression of data starting from <see cref="DataOffset"/>.
	/// </summary>
	public ImageDataCompression Compression { get; set; }


	/// <summary>
	/// Offset to first byte of data provided by <see cref="IImageDataSource"/>.
	/// </summary>
	/// <remarks>The offset is applied to the compressed data when <see cref="Compression"/> is not <see cref="ImageDataCompression.None"/>.</remarks>
	public long DataOffset { get; set; }


	/// <summary>
	/// Algorithm to perform demosaicing, or Null if demosaicing is not needed.
	/// </summary>
	public DemosaicingAlgorithm? Demosaicing { get; set; }


	/// <inheritdoc/>
	public bool Equals(ImageRenderingOptions options) =>
		this.AlphaColorTable.IsSameAs(options.AlphaColorTable)
		&& Math.Abs(this.BaseExposure - options.BaseExposure) < MinBaseExposureDifference
		&& this.BayerPattern == options.BayerPattern
		&& this.BlueColorTable.IsSameAs(options.BlueColorTable)
		&& Math.Abs(this.BlueGain - options.BlueGain) < MinRgbGainDifference
		&& this.ByteOrdering == options.ByteOrdering
		&& Equals(this.ColorTransferFuncFromLinear, options.ColorTransferFuncFromLinear)
		&& Equals(this.ColorTransferFuncToLinear, options.ColorTransferFuncToLinear)
		&& this.Compression == options.Compression
		&& this.DataOffset == options.DataOffset
		&& this.Demosaicing == options.Demosaicing
		&& this.GreenColorTable.IsSameAs(options.GreenColorTable)
		&& Math.Abs(this.GreenGain - options.GreenGain) < MinRgbGainDifference
		&& this.RedColorTable.IsSameAs(options.RedColorTable)
		&& Math.Abs(this.RedGain - options.RedGain) < MinRgbGainDifference
		&& this.TileHeight == options.TileHeight
		&& this.TileWidth == options.TileWidth
		&& this.YuvToBgraConverter == options.YuvToBgraConverter;


	/// <inheritdoc/>
	public override bool Equals([NotNullWhen(true)] object? obj) =>
		obj is ImageRenderingOptions options && this.Equals(options);


	/// <inheritdoc/>
	public override int GetHashCode() =>
		(((int)this.ByteOrdering & 0xf) << 28) | (((this.YuvToBgraConverter?.GetHashCode() ?? 0) & 0xfff) << 16) | (int)(this.DataOffset & 0xffff);


	/// <summary>
	/// Get valid gain of RGB color.
	/// </summary>
	/// <param name="gain">Original gain of RGB color.</param>
	/// <returns>Valid gain of RGB color.</returns>
	public static double GetValidRgbGain(double gain)
	{
		if (!double.IsFinite(gain))
			return 1;
		if (gain < MinRgbGain)
			return MinRgbGain;
		if (gain > MaxRgbGain)
			return MaxRgbGain;
		return gain;
	}


	/// <summary>
	/// Table which maps the value of green channel of source image to the color to be rendered, or Null if the values are rendered directly.
	/// </summary>
	/// <remarks>The instance is borrowed from the caller, the renderer should share it before rendering the image.</remarks>
	public ColorTable? GreenColorTable { get; set; }


	/// <summary>
	/// Gain of green color when rendering.
	/// </summary>
	public double GreenGain { get; set; }


	/// <summary>
	/// Check whether <see cref="BaseExposure"/> changes the colors of rendered image or not.
	/// </summary>
	public bool HasBaseExposure => Math.Abs(CoerceBaseExposure(this.BaseExposure)) >= MinBaseExposureDifference;


	/// <summary>
	/// Check whether at least one color table is defined to map the values of color channels or not.
	/// </summary>
	public bool HasColorTables => this.AlphaColorTable is not null
		|| this.BlueColorTable is not null
		|| this.GreenColorTable is not null
		|| this.RedColorTable is not null;


	/// <summary>
	/// Check whether colors of source image are transferred to linear colors before applying the base exposure and the RGB gains or not.
	/// </summary>
	public bool HasColorTransferFunctions => this.ColorTransferFuncFromLinear is not null && this.ColorTransferFuncToLinear is not null;


	/// <summary>
	/// Check whether at least one of <see cref="BlueGain"/>, <see cref="GreenGain"/> and <see cref="RedGain"/> changes the colors of rendered image or not.
	/// </summary>
	public bool HasRgbGain => Math.Abs(GetValidRgbGain(this.BlueGain) - 1) >= MinRgbGainDifference
		|| Math.Abs(GetValidRgbGain(this.GreenGain) - 1) >= MinRgbGainDifference
		|| Math.Abs(GetValidRgbGain(this.RedGain) - 1) >= MinRgbGainDifference;


	/// <summary>
	/// Equality operator.
	/// </summary>
	public static bool operator ==(ImageRenderingOptions x, ImageRenderingOptions y) =>
		x.Equals(y);


	/// <summary>
	/// Inequality operator.
	/// </summary>
	public static bool operator !=(ImageRenderingOptions x, ImageRenderingOptions y) =>
		!x.Equals(y);


	/// <summary>
	/// Table which maps the value of red channel of source image to the color to be rendered, or Null if the values are rendered directly.
	/// </summary>
	/// <remarks>The instance is borrowed from the caller, the renderer should share it before rendering the image.</remarks>
	public ColorTable? RedColorTable { get; set; }


	/// <summary>
	/// Gain of red color when rendering.
	/// </summary>
	public double RedGain { get; set; }


	/// <summary>
	/// Height of each tile in pixels, or 0 if data is not stored as tiles.
	/// </summary>
	/// <remarks>Data is stored as tiles when either <see cref="TileWidth"/> or <see cref="TileHeight"/> is not 0.</remarks>
	public int TileHeight { get; set; }


	/// <summary>
	/// Width of each tile in pixels, or 0 if data is not stored as tiles.
	/// </summary>
	/// <remarks>Data is stored as tiles when either <see cref="TileWidth"/> or <see cref="TileHeight"/> is not 0.</remarks>
	public int TileWidth { get; set; }


	/// <summary>
	/// YUV to RGB converter.
	/// </summary>
	public YuvToBgraConverter? YuvToBgraConverter { get; set; }
}


/// <summary>
/// Result of image rendering.
/// </summary>
struct ImageRenderingResult
{
	/// <summary>
	/// Initialize fields of <see cref="ImageRenderingResult"/> structure.
	/// </summary>
	public ImageRenderingResult()
	{ }


	/// <summary>
	/// Check whether maximum of RGB is valid or not.
	/// </summary>
	public bool HasMaxOfRgb => this.MaxOfBlue > 0 || this.MaxOfGreen > 0 || this.MaxOfRed > 0;


	/// <summary>
	/// Check whether mean of RGB is valid or not.
	/// </summary>
	public bool HasMeanOfRgb => double.IsFinite(this.MeanOfBlue) && double.IsFinite(this.MeanOfGreen) && double.IsFinite(this.MeanOfRed);


	/// <summary>
	/// Check whether minimum of RGB is valid or not.
	/// </summary>
	public bool HasMinOfRgb => this.MinOfBlue > 0 || this.MinOfGreen > 0 || this.MinOfRed > 0;


	/// <summary>
	/// Check whether weighted mean of RGB is valid or not.
	/// </summary>
	public bool HasWeightedMeanOfRgb => double.IsFinite(this.WeightedMeanOfBlue) && double.IsFinite(this.WeightedMeanOfGreen) && double.IsFinite(this.WeightedMeanOfRed);


	/// <summary>
	/// Maximum color of blue.
	/// </summary>
	public int MaxOfBlue { get; set; } = 0;


	/// <summary>
	/// Maximum color of green.
	/// </summary>
	public int MaxOfGreen { get; set; } = 0;


	/// <summary>
	/// Maximum color of red.
	/// </summary>
	public int MaxOfRed { get; set; } = 0;


	/// <summary>
	/// Mean of blue color.
	/// </summary>
	public double MeanOfBlue { get; set; } = double.NaN;


	/// <summary>
	/// Mean of green color.
	/// </summary>
	public double MeanOfGreen { get; set; } = double.NaN;


	/// <summary>
	/// Mean of red color.
	/// </summary>
	public double MeanOfRed { get; set; } = double.NaN;


	/// <summary>
	/// Minimum color of blue.
	/// </summary>
	public int MinOfBlue { get; set; } = 0;


	/// <summary>
	/// Minimum color of green.
	/// </summary>
	public int MinOfGreen { get; set; } = 0;


	/// <summary>
	/// Minimum color of red.
	/// </summary>
	public int MinOfRed { get; set; } = 0;


	/// <summary>
	/// Weighted mean of blue color.
	/// </summary>
	public double WeightedMeanOfBlue { get; set; } = double.NaN;


	/// <summary>
	/// Weighted mean of green color.
	/// </summary>
	public double WeightedMeanOfGreen { get; set; } = double.NaN;


	/// <summary>
	/// Weighted mean of red color.
	/// </summary>
	public double WeightedMeanOfRed { get; set; } = double.NaN;
}
