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


    /// <inheritdoc/>
    public async Task EncodeAsync(IBitmapBuffer bitmapBuffer, IStreamProvider outputStreamProvider, ImageEncodingOptions options, CancellationToken cancellationToken)
    {
        // convert color space before opening the stream to prevent clearing the existing file if the conversion fails
        using var sharedBitmapBuffer = bitmapBuffer.Share();
        using var bitmapBufferToEncode = options.ColorSpace is not null && this.IsColorSpaceSupported
            ? await sharedBitmapBuffer.ConvertToColorSpaceAsync(options.ColorSpace, options.IsSourceColorLinear, false, cancellationToken)
            : sharedBitmapBuffer.Share();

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
