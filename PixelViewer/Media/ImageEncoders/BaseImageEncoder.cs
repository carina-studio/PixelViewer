using CarinaStudio;
using CarinaStudio.IO;
using CarinaStudio.Threading.Tasks;
using Microsoft.Extensions.Logging;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Carina.PixelViewer.Media.ImageEncoders;

/// <summary>
/// Base implementation of <see cref="IImageEncoder"/>.
/// </summary>
abstract class BaseImageEncoder : IImageEncoder
{
    // Static fields.
    static readonly TaskFactory EncodingTaskFactory = new TaskFactory(new FixedThreadsTaskScheduler(1));


    /// <summary>
    /// Initialize new <see cref="BaseImageEncoder"/> instance.
    /// </summary>
    /// <param name="name">Name of encoder.</param>
    /// <param name="format">Supported format.</param>
    protected BaseImageEncoder(string name, FileFormat format)
    {
        this.Format = format;
        this.Name = name;
    }


    // Convert the image to the color space to be saved, or share the image if conversion is not needed.
    async Task<IBitmapBuffer> ConvertToOutputColorSpaceAsync(IBitmapBuffer bitmapBuffer, ImageEncodingOptions options, CancellationToken cancellationToken)
    {
        // use the image directly
        var colorSpace = options.ColorSpace;
        if (colorSpace is null
            || !this.IsColorSpaceSupported
            || !bitmapBuffer.ColorSpace.IsConversionNeeded(colorSpace, options.IsSourceColorLinear, false))
        {
            return bitmapBuffer.Share();
        }

        // convert
        var convertedBitmapBuffer = new BitmapBuffer(bitmapBuffer.Format, colorSpace, bitmapBuffer.Width, bitmapBuffer.Height);
        try
        {
            await bitmapBuffer.ConvertToColorSpaceAsync(convertedBitmapBuffer, options.IsSourceColorLinear, false, cancellationToken);
            return convertedBitmapBuffer;
        }
        catch
        {
            convertedBitmapBuffer.Dispose();
            throw;
        }
    }


    /// <inheritdoc/>
    public async Task EncodeAsync(IBitmapBuffer bitmapBuffer, IStreamProvider outputStreamProvider, ImageEncodingOptions options, CancellationToken cancellationToken)
    {
        // convert color space before opening the stream to prevent clearing the existing file if the conversion fails
        using var sharedBitmapBuffer = bitmapBuffer.Share();
        using var bitmapBufferToEncode = await this.ConvertToOutputColorSpaceAsync(sharedBitmapBuffer, options, cancellationToken);

        // open stream
        var stream = await outputStreamProvider.OpenStreamAsync(StreamAccess.ReadWrite, cancellationToken);
        if (cancellationToken.IsCancellationRequested)
        {
            await Task.Run(() =>
            {
                try
                {
                    stream.Close();
                }
                catch { /* best effort */ }
            }, CancellationToken.None);
            throw new TaskCanceledException();
        }

        // encode
        try
        {
            await EncodingTaskFactory.StartNew(() => this.OnEncode(bitmapBufferToEncode, stream, options, cancellationToken), cancellationToken);
        }
        catch (Exception ex)
        {
            if (ex is not TaskCanceledException && cancellationToken.IsCancellationRequested)
                throw new TaskCanceledException();
            throw;
        }
        finally
        {
            await Task.Run(() =>
            {
                try
                {
                    stream.Close();
                }
                catch { /* best effort */ }
            }, CancellationToken.None);
        }
    }


    /// <inheritdoc/>
    public FileFormat Format { get; }


    /// <inheritdoc/>
    public virtual bool IsColorSpaceSupported => true;


    /// <summary>
    /// Get the <see cref="ILogger"/> of the encoder.
    /// </summary>
    protected ILogger? Logger
    {
        get
        {
            field ??= Application.CurrentOrNull?.LoggerFactory.CreateLogger(this.GetType().Name);
            return field;
        }
    }


    /// <inheritdoc/>
    public string Name { get; }


    /// <summary>
    /// Called to encode image and write to stream.
    /// </summary>
    /// <param name="bitmapBuffer"><see cref="IBitmapBuffer"/> contains data of image to be encoded, which has been converted to the color space to be saved.</param>
    /// <param name="stream"><see cref="Stream"/> to write encoded data to.</param>
    /// <param name="options">Options.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    protected abstract void OnEncode(IBitmapBuffer bitmapBuffer, Stream stream, ImageEncodingOptions options, CancellationToken cancellationToken);
}
