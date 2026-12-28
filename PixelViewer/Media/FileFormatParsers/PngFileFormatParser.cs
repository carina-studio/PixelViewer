using Carina.PixelViewer.Media.ImageRenderers;
using Carina.PixelViewer.Media.Profiles;
using CarinaStudio.Collections;
using SkiaSharp;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;

namespace Carina.PixelViewer.Media.FileFormatParsers;

/// <summary>
/// <see cref="IFileFormatParser"/> to parse PNG file.
/// </summary>
class PngFileFormatParser : SkiaFileFormatParser
{
    // Constants.
    const int MaxMetadataSize = 2 << 20;


    /// <summary>
    /// Initialize new <see cref="PngFileFormatParser"/> instance.
    /// </summary>
    public PngFileFormatParser() : base(FileFormats.Png, SKEncodedImageFormat.Png, ImageRenderers.ImageRenderers.All.First(it => it is PngImageRenderer))
    { }


    /// <summary>
    /// Check whether header of file represents PNG or not.
    /// </summary>
    /// <param name="stream">Stream to read image data.</param>
    /// <returns>True if header represents PNG.</returns>
    public static bool CheckFileHeader(Stream stream)
    {
        var buffer = new byte[8];
        return stream.Read(buffer, 0, 8) == 8
            && buffer[0] == 0x89
            && buffer[1] == 0x50
            && buffer[2] == 0x4e
            && buffer[3] == 0x47
            && buffer[4] == 0x0d
            && buffer[5] == 0x0a
            && buffer[6] == 0x1a
            && buffer[7] == 0x0a;
    }


    /// <inheritdoc/>
    protected override bool OnCheckFileHeader(Stream stream) =>
        CheckFileHeader(stream);


    /// <inheritdoc/>
    protected override async Task OnParseExtraInformationAsync(Stream stream, ImageRenderingProfile profile, CancellationToken cancellationToken)
    {
        // parse EXIF and XMP
        TiffMediaMetadata? exifMetadata = null;
        XmpMediaMetadata? xmpMetadata = null;
        await Task.Run(() =>
        {
            // skip file header
            var chunkHeaderBuffer = new byte[8];
            stream.Seek(8, SeekOrigin.Current);

            // find EXIF and XMP in chunks, which may be placed after the image data
            while (exifMetadata is null || xmpMetadata is null)
            {
                // read header of chunk
                cancellationToken.ThrowIfCancellationRequested();
                if (stream.ReadAtLeast(chunkHeaderBuffer, chunkHeaderBuffer.Length, false) < chunkHeaderBuffer.Length)
                    return;
                var dataSize = BinaryPrimitives.ReadUInt32BigEndian(chunkHeaderBuffer);
                var chunkType = chunkHeaderBuffer.AsSpan(4);
                if (chunkType.SequenceEqual("IEND"u8))
                    return;

                // skip the chunk which carries no metadata
                var isExif = exifMetadata is null && chunkType.SequenceEqual("eXIf"u8);
                var isText = xmpMetadata is null && chunkType.SequenceEqual("iTXt"u8);
                if ((!isExif && !isText) || dataSize > MaxMetadataSize)
                {
                    stream.Seek(dataSize + 4L, SeekOrigin.Current);
                    continue;
                }

                // read data of chunk
                var data = new byte[dataSize];
                if (stream.ReadAtLeast(data, data.Length, false) < data.Length)
                    return;
                stream.Seek(4, SeekOrigin.Current);

                // parse metadata
                if (isText)
                    xmpMetadata = ParseXmp(data);
                else if (TiffMediaMetadata.TryCreateFromExif(data, out var parsedExifMetadata))
                    exifMetadata = parsedExifMetadata;
            }
        }, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        // setup profile
        if (exifMetadata is not null || xmpMetadata is not null)
            profile.MediaMetadata = new PngCompoundMediaMetadata(exifMetadata, xmpMetadata);
    }


    /// <inheritdoc/>
    protected override byte[] OnReadIccProfileToMemory(Stream stream)
    {
        using var compressedStream = new ZLibStream(stream, CompressionMode.Decompress, leaveOpen: true);
        var data = new List<byte>(256);
        var buffer = new byte[256];
        var count = compressedStream.Read(buffer, 0, buffer.Length);
        while (count > 0)
        {
            if (count < buffer.Length)
                data.AddRange(buffer.ToArray(0, count));
            else
                data.AddRange(buffer);
            count = compressedStream.Read(buffer, 0, buffer.Length);
        }
        return data.ToArray();
    }
    

    /// <inheritdoc/>
    protected override bool OnSeekToIccProfile(Stream stream) =>
        SeekToIccProfile(stream);


    // Parse XMP from data of the given 'iTXt' chunk, or return null if the chunk carries another text.
    static XmpMediaMetadata? ParseXmp(byte[] data)
    {
        // check keyword
        var keyword = "XML:com.adobe.xmp\0"u8;
        if (data.Length < keyword.Length + 2 || !data.AsSpan().StartsWith(keyword))
            return null;

        // get compression, which is defined by a flag and a method
        var isCompressed = data[keyword.Length] != 0;
        if (isCompressed && data[keyword.Length + 1] != 0)
            return null;

        // skip language and translated keyword, both of them end with a null character
        var offset = keyword.Length + 2;
        for (var i = 0; i < 2; ++i)
        {
            var length = data.AsSpan(offset).IndexOf((byte)0);
            if (length < 0)
                return null;
            offset += length + 1;
        }

        // parse text
        XmpMediaMetadata? metadata;
        if (!isCompressed)
            return XmpMediaMetadata.TryCreate(data, offset, data.Length - offset, out metadata) ? metadata : null;

        // decompress and parse text, the size of decompressed text is unknown until it is decompressed so it needs to be bounded
        var text = new byte[MaxMetadataSize];
        int textSize;
        try
        {
            using var stream = new ZLibStream(new MemoryStream(data, offset, data.Length - offset), CompressionMode.Decompress);
            textSize = stream.ReadAtLeast(text, text.Length, false);
            if (textSize == text.Length && stream.ReadByte() >= 0)
                return null;
        }
        catch (InvalidDataException)
        {
            return null;
        }
        return XmpMediaMetadata.TryCreate(text, 0, textSize, out metadata) ? metadata : null;
    }


    /// <summary>
    /// Seek to embedded ICC profile.
    /// </summary>
    /// <param name="stream">Stream to read PNG image.</param>
    /// <returns>True if seeking successfully.</returns>
    public static bool SeekToIccProfile(Stream stream)
    {
        // skip file header
        var chunkHeaderBuffer = new byte[8];
        stream.Seek(8, SeekOrigin.Current);

        // find ICC profile in 'iCCP' chunk
        while (stream.Read(chunkHeaderBuffer, 0, 8) == 8)
        {
            var dataSize = BinaryPrimitives.ReadUInt32BigEndian(chunkHeaderBuffer.AsSpan());
            if (chunkHeaderBuffer[4] == 'i' 
                && chunkHeaderBuffer[5] == 'C'
                && chunkHeaderBuffer[6] == 'C'
                && chunkHeaderBuffer[7] == 'P'
                && dataSize > 0)
            {
                // skip profile name
                --dataSize;
                var n = stream.ReadByte();
                while (n > 0 && dataSize > 0)
                {
                    --dataSize;
                    n = stream.ReadByte();
                }
                if (n < 0 || dataSize < 2)
                    return false;
                
                // check compression method
                if (stream.ReadByte() != 0)
                    return false;
                
                // complete
                return true;
            }
            stream.Seek(dataSize + 4, SeekOrigin.Current);
        }
        return false;
    }
}