using CarinaStudio;
using CarinaStudio.IO;
using System;
using System.Collections.Generic;
using System.IO;

namespace Carina.PixelViewer.Media;

/// <summary>
/// Predefined file formats.
/// </summary>
static class FileFormats
{
    // Fields.
    static volatile IApplication? app;
    static volatile FileFormat? arw;
    static volatile FileFormat? bmp;
    static volatile FileFormat? cr2;
    static volatile FileFormat? cr3;
    static volatile FileFormat? dng;
    static readonly ISet<FileFormat> emptyFormats = new HashSet<FileFormat>().AsReadOnly();
    static readonly Dictionary<string, ISet<FileFormat>> formatsByExtensions = new(PathEqualityComparer.Default);
    static readonly Dictionary<string, FileFormat> formatsById = new();
    static volatile FileFormat? heif;
    static volatile FileFormat? jpeg;
    static volatile FileFormat? nef;
    static volatile FileFormat? orf;
    static volatile FileFormat? png;
    static volatile FileFormat? raf;
    static volatile FileFormat? rawBgra;
    static volatile FileFormat? rw2;
    static volatile FileFormat? tiff;
    static volatile FileFormat? yuv4mpeg2;
    static volatile FileFormat? webP;
    
    
    /// <summary>
    /// Sony RAW format.
    /// </summary>
    public static FileFormat Arw => arw ?? throw new InvalidOperationException("File format is not ready yet.");


    /// <summary>
    /// Windows Bitmap.
    /// </summary>
    public static FileFormat Bmp => bmp ?? throw new InvalidOperationException("File format is not ready yet.");
    
    
    /// <summary>
    /// Canon RAW v2.
    /// </summary>
    public static FileFormat Cr2 => cr2 ?? throw new InvalidOperationException("File format is not ready yet.");


    /// <summary>
    /// Canon RAW v3.
    /// </summary>
    public static FileFormat Cr3 => cr3 ?? throw new InvalidOperationException("File format is not ready yet.");


    /// <summary>
    /// Digital Negative (DNG).
    /// </summary>
    public static FileFormat Dng => dng ?? throw new InvalidOperationException("File format is not ready yet.");


    /// <summary>
    /// Get all defined formats.
    /// </summary>
    public static IEnumerable<FileFormat> Formats => formatsById.Values;


    /// <summary>
    /// High Efficiency Image File Format (HEIF).
    /// </summary>
    public static FileFormat Heif => heif ?? throw new InvalidOperationException("File format is not ready yet.");


    /// <summary>
    /// Initialize.
    /// </summary>
    /// <param name="app">Application.</param>
    /// <remarks>Calling the method again by the same application is allowed and does nothing.</remarks>
    public static void Initialize(IApplication app)
    {
        lock (typeof(FileFormats))
        {
            if (FileFormats.app is not null)
            {
                if (FileFormats.app != app)
                    throw new InvalidOperationException("File formats have been initialized by another application.");
                return;
            }
            FileFormats.app = app;
        }
        arw = Register(new FileFormat(app, "Arw", [ ".arw" ], isRawPhoto: true));
        bmp = Register(new FileFormat(app, "Bmp", [ ".bmp" ]));
        cr2 = Register(new FileFormat(app, "Cr2", [ ".cr2" ], isRawPhoto: true));
        cr3 = Register(new FileFormat(app, "Cr3", [ ".cr3" ], isRawPhoto: true));
        dng = Register(new FileFormat(app, "Dng", [ ".dng" ], isRawPhoto: true));
        heif = Register(new FileFormat(app, "Heif", [ ".heif", ".heic", ".hif" ]));
        jpeg = Register(new FileFormat(app, "Jpeg", [ ".jpg", ".jpeg", ".jpe", ".jfif" ]));
        nef = Register(new FileFormat(app, "Nef", [ ".nef", ".nrw" ], isRawPhoto: true));
        orf = Register(new FileFormat(app, "Orf", [ ".orf", ".ori" ], isRawPhoto: true));
        png = Register(new FileFormat(app, "Png", [ ".png" ]));
        raf = Register(new FileFormat(app, "Raf", [ ".raf" ], isRawPhoto: true));
        rawBgra = Register(new FileFormat(app, "RawBgra", [ ".bgra" ]));
        rw2 = Register(new FileFormat(app, "Rw2", [ ".rw2", ".rwl" ], isRawPhoto: true));
        tiff = Register(new FileFormat(app, "Tiff", [ ".tif", ".tiff" ]));
        yuv4mpeg2 = Register(new FileFormat(app, "Yuv4Mpeg2", [ ".y4m" ]));
        webP = Register(new FileFormat(app, "WebP", [ ".webp" ]));
    }


    /// <summary>
    /// JPEG.
    /// </summary>
    public static FileFormat Jpeg => jpeg ?? throw new InvalidOperationException("File format is not ready yet.");
    
    
    /// <summary>
    /// NEF.
    /// </summary>
    public static FileFormat Nef => nef ?? throw new InvalidOperationException("File format is not ready yet.");


    /// <summary>
    /// Olympus RAW of the cameras of Olympus and OM System, which names the frame of the high resolution shot ORI.
    /// </summary>
    public static FileFormat Orf => orf ?? throw new InvalidOperationException("File format is not ready yet.");


    /// <summary>
    /// Portable Network Graphic (PNG).
    /// </summary>
    public static FileFormat Png => png ?? throw new InvalidOperationException("File format is not ready yet.");


    /// <summary>
    /// Fujifilm RAW (RAF).
    /// </summary>
    public static FileFormat Raf => raf ?? throw new InvalidOperationException("File format is not ready yet.");


    /// <summary>
    /// Raw BGRA data.
    /// </summary>
    public static FileFormat RawBgra => rawBgra ?? throw new InvalidOperationException("File format is not ready yet.");


    /// <summary>
    /// Panasonic RAW, which Leica names RWL for the cameras made by Panasonic.
    /// </summary>
    public static FileFormat Rw2 => rw2 ?? throw new InvalidOperationException("File format is not ready yet.");


    /// <summary>
    /// Tag Image File Format (TIFF).
    /// </summary>
    public static FileFormat Tiff => tiff ?? throw new InvalidOperationException("File format is not ready yet.");


    // Register format.
    static FileFormat Register(FileFormat format)
    {
        foreach (var extension in format.Extensions)
        {
            if (!formatsByExtensions.TryGetValue(extension, out var formatSet))
            {
                formatSet = new HashSet<FileFormat>();
                formatsByExtensions[extension] = formatSet;
            }
            formatSet.Add(format);
        }
        formatsById[format.Id] = format;
        return format;
    }


    // Get format by ID.
    public static bool TryGetFormatById(string id, out FileFormat? format) => formatsById.TryGetValue(id, out format);


    // Select formats by file name.
    public static bool TryGetFormatsByFileName(string fileName, out ISet<FileFormat> formats)
    {
        if (formatsByExtensions.TryGetValue(Path.GetExtension(fileName).ToLower(), out var result))
        {
            formats = result.AsReadOnly();
            return true;
        }
        formats = emptyFormats;
        return false;
    }


    /// <summary>
    /// YUV4MPEG2.
    /// </summary>
    public static FileFormat Yuv4Mpeg2 => yuv4mpeg2 ?? throw new InvalidOperationException("File format is not ready yet.");
    
    
    /// <summary>
    /// WebP.
    /// </summary>
    public static FileFormat WebP => webP ?? throw new InvalidOperationException("File format is not ready yet.");
}
