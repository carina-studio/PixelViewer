using CarinaStudio.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Carina.PixelViewer.Media.ImageEncoders;

/// <summary>
/// IMage encoder.
/// </summary>
interface IImageEncoder
{
    /// <summary>
    /// Encode image asynchronously.
    /// </summary>
    /// <param name="bitmapBuffer"><see cref="IBitmapBuffer"/> contains the data of image to be encoded.</param>
    /// <param name="outputStreamProvider"><see cref="IStreamProvider"/> to provide stream to output encoded data.</param>
    /// <param name="options">Options.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Task of encoding.</returns>
    Task EncodeAsync(IBitmapBuffer bitmapBuffer, IStreamProvider outputStreamProvider, ImageEncodingOptions options, CancellationToken cancellationToken);


    /// <summary>
    /// Get file format which supported by this encoder.
    /// </summary>
    FileFormat Format { get; }


    /// <summary>
    /// Check whether color space of image can be saved by this encoder or not.
    /// </summary>
    /// <remarks>If color space is not supported, <see cref="ImageEncodingOptions.ColorSpace"/> will be ignored and the pixels will be saved without conversion.</remarks>
    bool IsColorSpaceSupported { get; }


    /// <summary>
    /// Get unique name of encoder.
    /// </summary>
    string Name { get; }
}


/// <summary>
/// Options to encode image.
/// </summary>
struct ImageEncodingOptions
{
    /// <summary>
    /// Color space of saved image, or Null to save the pixels without conversion and color space.
    /// </summary>
    /// <remarks>The pixels will be converted from <see cref="IBitmapBuffer.ColorSpace"/> if needed.</remarks>
    public ColorSpace? ColorSpace { get; set; }


    /// <summary>
    /// Whether colors of the image to be encoded are linear no matter what its <see cref="IBitmapBuffer.ColorSpace"/> is.
    /// </summary>
    public bool IsSourceColorLinear { get; set; }


    /// <summary>
    /// Orientation to be applied on saved image.
    /// </summary>
    public int Orientation { get; set; }


    /// <summary>
    /// Prefer encoding pixels without compression when the format supports both compressed and uncompressed pixels (e.g. TIFF).
    /// </summary>
    public bool PreferUncompressedPixels { get; set; }


    /// <summary>
    /// Quality level for encoding. Range is [1, 100].
    /// </summary>
    // ReSharper disable once PropertyCanBeMadeInitOnly.Global
    public int QualityLevel { get; set; }
}
