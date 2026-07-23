using CarinaStudio;
using CarinaStudio.Collections;
using CarinaStudio.IO;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Carina.PixelViewer.Media.FileFormatParsers;

/// <summary>
/// Predefined <see cref="IFileFormatParser"/>s.
/// </summary>
static class FileFormatParsers
{
    // Fields.
    static IApplication? app;
    static volatile ILogger? logger;
    static readonly Dictionary<FileFormat, IFileFormatParser> parsers = new Dictionary<FileFormat, IFileFormatParser>();


    /// <summary>
    /// Initialize.
    /// </summary>
    /// <param name="app">Application.</param>
    /// <remarks>Calling the method again by the same application is allowed and does nothing.</remarks>
    public static void Initialize(IApplication app)
    {
        lock (typeof(FileFormatParsers))
        {
            if (FileFormatParsers.app is not null)
            {
                if (FileFormatParsers.app != app)
                    throw new InvalidOperationException("File format parsers have been initialized by another application.");
                return;
            }
            FileFormatParsers.app = app;
            logger = app.LoggerFactory.CreateLogger(nameof(FileFormatParsers));
        }
        new DngFileFormatParser().Let(it => parsers[it.FileFormat] = it);
        if (Platform.IsMacOS)
            new MacOSHeifFileFormatParser().Let(it => parsers[it.FileFormat] = it);
        else
            new HeifFileFormatParser().Let(it => parsers[it.FileFormat] = it);
        new JpegFileFormatParser().Let(it => parsers[it.FileFormat] = it);
        new PngFileFormatParser().Let(it => parsers[it.FileFormat] = it);
        new TiffFileFormatParser().Let(it => parsers[it.FileFormat] = it);
        new Yuv4Mpeg2FileFormatParser().Let(it => parsers[it.FileFormat] = it);
        new WebPFileFormatParser().Let(it => parsers[it.FileFormat] = it);
    }


    /// <summary>
    /// Check whether at least one parser is registered for the format(s) matching the given file name,
    /// which means the rendering parameters can be detected from the file content automatically.
    /// </summary>
    /// <param name="fileName">Name of file.</param>
    /// <returns>True if a parser is available for the file.</returns>
    public static bool HasParserForFileName(string fileName)
    {
        if (!FileFormats.TryGetFormatsByFileName(fileName, out var fileFormats))
            return false;
        foreach (var fileFormat in fileFormats)
        {
            if (parsers.ContainsKey(fileFormat))
                return true;
        }
        return false;
    }


    /// <summary>
    /// Parse <see cref="Profiles.ImageRenderingProfile"/> from file asynchronously.
    /// </summary>
    /// <param name="source">Image data source.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Task of parsing.</returns>
    public static async Task<Profiles.ImageRenderingProfile?> ParseImageRenderingProfileAsync(IImageDataSource source, CancellationToken cancellationToken)
    {
        // parse by file name
        var remainingParsers = new HashSet<IFileFormatParser>(parsers.Values);
        if (source is FileImageDataSource fileSource
            && FileFormats.TryGetFormatsByFileName(fileSource.FileName, out var fileFormats))
        {
            foreach (var fileFormat in fileFormats)
            {
                if (parsers.TryGetValue(fileFormat, out var parser))
                {
                    remainingParsers.Remove(parser);
                    try
                    {
                        logger?.LogTrace("Use {name} to parse '{fileName}'", parser.GetType().Name, fileSource.FileName);
                        var profile = await parser.ParseImageRenderingProfileAsync(source, cancellationToken);
                        if (profile is not null)
                            return profile;
                        logger?.LogTrace("'{fileName}' is not a {fileFormat} file", fileSource.FileName, parser.FileFormat);
                    }
                    catch (Exception ex)
                    {
                        if (cancellationToken.IsCancellationRequested)
                            throw new TaskCanceledException();
                        logger?.LogWarning(ex, "Unable to parse '{fileName}' as {fileFormat} file", fileSource.FileName, parser.FileFormat);
                    }
                }
            }
            if (remainingParsers.IsEmpty())
            {
                logger?.LogTrace("Unable to identify file format of '{fileName}'", fileSource.FileName);
                return null;
            }
        }

        // open stream
        Stream? stream;
        try
        {
            stream = await source.OpenStreamAsync(StreamAccess.Read, cancellationToken);
        }
        catch
        {
            if (cancellationToken.IsCancellationRequested)
                throw new TaskCanceledException();
            throw;
        }

        // parse by each parser
        try
        {
            foreach (var parser in parsers.Values)
            {
                if (!remainingParsers.Remove(parser))
                    continue;
                try
                {
                    logger?.LogTrace("Use {name} to parse", parser.GetType().Name);
                    var profile = await parser.ParseImageRenderingProfileAsync(source, cancellationToken);
                    if (profile is not null)
                        return profile;
                }
                catch
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }
                finally
                {
                    await Task.Run(() => stream.Position = 0, CancellationToken.None);
                }
            }
        }
        finally
        {
            Global.RunWithoutErrorAsync(stream.Dispose);
        }

        // unable to parse
        logger?.LogTrace("Unable to identify file format");
        return null;
    }
}
