using CarinaStudio.Collections;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace Carina.PixelViewer.Media;

/// <summary>
/// Metadata of media which is parsed from TIFF-based data.
/// </summary>
/// <param name="ifdIndex">Index of IFD which the metadata is parsed from.</param>
/// <remarks>The instance is not thread-safe, it should be completely set-up before being shared with other threads.</remarks>
class TiffMediaMetadata(int ifdIndex = 0) : IMediaMetadata
{
    /// <summary>
    /// Entry of IFD which is kept by the metadata.
    /// </summary>
    /// <param name="IfdName">Name of IFD which the entry belongs to.</param>
    /// <param name="TagId">ID of tag of the entry.</param>
    /// <param name="Type">Type of data of the entry.</param>
    /// <param name="Data">Data of the entry in little-endian, no matter which byte ordering is used by the source of media.</param>
    public readonly record struct Entry(string IfdName, ushort TagId, IfdEntryType Type, ReadOnlyMemory<byte> Data)
    {
        /// <summary>
        /// Get number of values which are kept by the entry.
        /// </summary>
        public int Count => this.Data.Length / GetValueSize(this.Type);
    }


    // Constants.
    const ushort ApertureValueTagId = 0x9202;
    const ushort ArtistTagId = 0x013b;
    const ushort CfaPatternTagId = 0xa302;
    const ushort ColorSpaceTagId = 0xa001;
    const ushort ComponentsConfigurationTagId = 0x9101;
    const ushort CompressedBitsPerPixelTagId = 0x9102;
    const ushort CopyrightTagId = 0x8298;
    const ushort DateTimeOriginalTagId = 0x9003;
    const ushort DateTimeTagId = 0x0132;
    const ushort DeviceSettingDescriptionTagId = 0xa40b;
    const ushort ExifIfdPointerTagId = 0x8769;
    const ushort ExifVersionTagId = 0x9000;
    const ushort ExposureTimeTagId = 0x829a;
    const ushort FlashpixVersionTagId = 0xa000;
    const ushort FNumberTagId = 0x829d;
    const ushort FocalLengthIn35mmFilmTagId = 0xa405;
    const ushort FocalLengthTagId = 0x920a;
    const ushort FocalPlaneResolutionUnitTagId = 0xa210;
    const ushort FocalPlaneXResolutionTagId = 0xa20e;
    const ushort FocalPlaneYResolutionTagId = 0xa20f;
    const ushort GammaTagId = 0xa500;
    const ushort GpsIfdPointerTagId = 0x8825;
    const ushort GpsLatitudeTagId = 0x0002;
    const ushort GpsLongitudeTagId = 0x0004;
    const ushort HostComputerTagId = 0x013c;
    const ushort ImageDescriptionTagId = 0x010e;
    const ushort InteroperabilityIfdPointerTagId = 0xa005;
    const ushort LensMakeTagId = 0xa433;
    const ushort LensModelTagId = 0xa434;
    const ushort MakerNoteTagId = 0x927c;
    const ushort MakeTagId = 0x010f;
    const double MaxApertureValue = 20;
    const int MaxEntryCountToRead = 4096;
    const int MaxEntryDataSize = 0xffff;
    const double MaxExposureTimeSeconds = 86400;
    const int MaxTotalEntryDataSize = 1 << 20;
    const int MaxXmpDataSize = 2 << 20;
    const ushort ModelTagId = 0x0110;
    const ushort OecfTagId = 0x8828;
    const ushort OffsetSchemaTagId = 0xea1d;
    const ushort OffsetTimeOriginalTagId = 0x9011;
    const ushort OffsetTimeTagId = 0x9010;
    const ushort PaddingTagId = 0xea1c;
    const ushort PhotographicSensitivityTagId = 0x8827;
    const ushort PixelXDimensionTagId = 0xa002;
    const ushort PixelYDimensionTagId = 0xa003;
    const ushort RatingPercentTagId = 0x4749;
    const ushort RatingTagId = 0x4746;
    const ushort SoftwareTagId = 0x0131;
    const ushort SpatialFrequencyResponseTagId = 0xa20c;
    const ushort SubjectAreaTagId = 0x9214;
    const ushort SubjectLocationTagId = 0xa214;
    const ushort SubSecTimeOriginalTagId = 0x9291;
    const ushort UniqueCameraModelTagId = 0xc614;
    const int UserCommentCharacterCodeSize = 8;
    const ushort UserCommentTagId = 0x9286;
    const ushort XmpTagId = 0x02bc;
    const ushort XpAuthorTagId = 0x9c9d;
    const ushort XpCommentTagId = 0x9c9c;
    const ushort XpKeywordsTagId = 0x9c9e;
    const ushort XpSubjectTagId = 0x9c9f;
    const ushort XpTitleTagId = 0x9c9b;


    // Static fields.
    // Tags of the Exif IFD which are also taken from the first IFD, where some phones place them in DNG files.
    static readonly HashSet<ushort> captureInfoTagIds =
    [
        DateTimeOriginalTagId,
        ExposureTimeTagId,
        FNumberTagId,
        FocalLengthTagId,
        PhotographicSensitivityTagId,
    ];
    // Tags of the first IFD to be kept. Only the known tags are taken because the first IFD of a raw file mostly describes its raw data.
    static readonly HashSet<ushort> defaultIfdTagIds =
    [
        ArtistTagId,
        CopyrightTagId,
        DateTimeTagId,
        HostComputerTagId,
        ImageDescriptionTagId,
        MakeTagId,
        ModelTagId,
        RatingPercentTagId,
        RatingTagId,
        SoftwareTagId,
        UniqueCameraModelTagId,
        XmpTagId,
        XpAuthorTagId,
        XpCommentTagId,
        XpKeywordsTagId,
        XpSubjectTagId,
        XpTitleTagId,
    ];
    // Tags of the Exif IFD not to be kept, which describe the pixels or encoding of the source, or refer to data by its position in the source.
    static readonly HashSet<ushort> ignoredExifIfdTagIds =
    [
        CfaPatternTagId,
        ColorSpaceTagId,
        ComponentsConfigurationTagId,
        CompressedBitsPerPixelTagId,
        DeviceSettingDescriptionTagId,
        ExifIfdPointerTagId,
        ExifVersionTagId,
        FlashpixVersionTagId,
        FocalPlaneResolutionUnitTagId,
        FocalPlaneXResolutionTagId,
        FocalPlaneYResolutionTagId,
        GammaTagId,
        GpsIfdPointerTagId,
        InteroperabilityIfdPointerTagId,
        MakerNoteTagId,
        OecfTagId,
        OffsetSchemaTagId,
        PaddingTagId,
        PixelXDimensionTagId,
        PixelYDimensionTagId,
        SpatialFrequencyResponseTagId,
        SubjectAreaTagId,
        SubjectLocationTagId,
    ];


    // Fields.
    readonly Dictionary<(string IfdName, ushort TagId), Entry> entries = new();
    long totalReadEntryDataSize;


    /// <inheritdoc/>
    public string? CameraManufacturer => this.GetStringEntryData(IfdNames.Default, MakeTagId);


    /// <inheritdoc/>
    public string? CameraModel =>
        this.GetStringEntryData(IfdNames.Default, ModelTagId)
        ?? this.GetStringEntryData(IfdNames.Default, UniqueCameraModelTagId);


    /// <inheritdoc/>
    public DateTimeOffset? CreationTime
    {
        get
        {
            // get the time when the media was captured, or the time when the media was changed
            var timeString = this.GetStringEntryData(IfdNames.Exif, DateTimeOriginalTagId);
            string? offsetString;
            string? subSecString = null;
            if (timeString is not null)
            {
                offsetString = this.GetStringEntryData(IfdNames.Exif, OffsetTimeOriginalTagId);
                subSecString = this.GetStringEntryData(IfdNames.Exif, SubSecTimeOriginalTagId);
            }
            else
            {
                timeString = this.GetStringEntryData(IfdNames.Default, DateTimeTagId);
                if (timeString is null)
                    return null;
                offsetString = this.GetStringEntryData(IfdNames.Exif, OffsetTimeTagId);
            }

            // parse the time which is represented in the format defined by TIFF
            if (!DateTime.TryParseExact(timeString, "yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
                return null;

            // add the fraction of second which is kept by another entry
            if (subSecString is not null
                && double.TryParse($"0.{subSecString}", NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var subSec))
            {
                time = time.AddSeconds(subSec);
            }

            // use the offset to UTC provided by the source of media, or treat the time as UTC if it is unavailable
            var offset = TimeSpan.Zero;
            if (offsetString is not null && TryParseUtcOffset(offsetString, out var parsedOffset))
                offset = parsedOffset;

            // combine the time and the offset, the time may be out of range after applying the offset
            try
            {
                return new DateTimeOffset(time, offset);
            }
            catch
            {
                return null;
            }
        }
    }


    /// <summary>
    /// Get all entries which are kept by the metadata.
    /// </summary>
    public IReadOnlyCollection<Entry> Entries => this.entries.Values;


    /// <inheritdoc/>
    public TimeSpan? ExposureTime
    {
        get
        {
            // get the exposure time in seconds
            if (!this.TryGetEntryData(IfdNames.Exif, ExposureTimeTagId, out double[]? data))
                return null;

            // convert to time span, the value is bounded to keep it convertible
            var seconds = data[0];
            if (seconds < 0 || seconds > MaxExposureTimeSeconds)
                return null;
            return TimeSpan.FromSeconds(seconds);
        }
    }


    /// <inheritdoc/>
    public double? FNumber
    {
        get
        {
            // use the F-number provided by the source of media
            if (this.TryGetEntryData(IfdNames.Exif, FNumberTagId, out double[]? data) && data[0] > 0)
                return data[0];

            // convert from the aperture value which is represented in APEX
            if (this.TryGetEntryData(IfdNames.Exif, ApertureValueTagId, out data) && data[0] >= 0 && data[0] <= MaxApertureValue)
                return Math.Pow(2, data[0] / 2);

            // no F-number is available
            return null;
        }
    }


    /// <inheritdoc/>
    public double? FocalLength
    {
        get
        {
            if (this.TryGetEntryData(IfdNames.Exif, FocalLengthTagId, out double[]? data) && data[0] > 0)
                return data[0];
            return null;
        }
    }


    /// <inheritdoc/>
    public int? FocalLengthIn35mmFilm
    {
        get
        {
            if (this.TryGetEntryData(IfdNames.Exif, FocalLengthIn35mmFilmTagId, out uint[]? data) && data[0] > 0 && data[0] <= int.MaxValue)
                return (int)data[0];
            return null;
        }
    }


    // Get data of the entry with the given tag as string, or Null if the data is unavailable.
    string? GetStringEntryData(string ifdName, ushort tagId) =>
        this.TryGetEntryData(ifdName, tagId, out string? data) ? data : null;


    // Get size of a single value with the given type in bytes, or 0 if the type is unknown.
    static int GetValueSize(IfdEntryType type) => type switch
    {
        IfdEntryType.AsciiString or IfdEntryType.Byte or IfdEntryType.SByte or IfdEntryType.Undefined => 1,
        IfdEntryType.Int16 or IfdEntryType.UInt16 => 2,
        IfdEntryType.Int32 or IfdEntryType.Single or IfdEntryType.UInt32 => 4,
        IfdEntryType.Double or IfdEntryType.Rational or IfdEntryType.URational => 8,
        _ => 0,
    };


    /// <inheritdoc/>
    public bool HasContentToKeep
    {
        get
        {
            var hasGeoLocation = this.HasGeoLocation;
            foreach (var (ifdName, tagId) in this.entries.Keys)
            {
                switch (ifdName)
                {
                    case IfdNames.Default when tagId is SoftwareTagId or XmpTagId:
                        // the software is always written when saving the media, and the XMP data is represented by another metadata
                        break;
                    case IfdNames.Gps when !hasGeoLocation:
                        break;
                    default:
                        return true;
                }
            }
            return false;
        }
    }


    /// <inheritdoc/>
    /// <remarks>The GPS IFD may be written by a camera which knows no position, so both of the latitude and longitude need to be valid.</remarks>
    public bool HasGeoLocation => this.IsValidGpsCoordinate(GpsLatitudeTagId, 90) && this.IsValidGpsCoordinate(GpsLongitudeTagId, 180);


    /// <summary>
    /// Get index of IFD which the metadata is parsed from.
    /// </summary>
    public int IfdIndex { get; } = ifdIndex;


    /// <summary>
    /// Check whether no data of entry is kept by the metadata or not.
    /// </summary>
    public bool IsEmpty => this.entries.IsEmpty();


    /// <inheritdoc/>
    public int? IsoSpeed
    {
        get
        {
            if (this.TryGetEntryData(IfdNames.Exif, PhotographicSensitivityTagId, out uint[]? data) && data[0] > 0 && data[0] <= int.MaxValue)
                return (int)data[0];
            return null;
        }
    }


    // Check whether the string which is kept by the given data is blank or not.
    static bool IsBlankString(ReadOnlySpan<byte> data) =>
        data.Trim("\0 \t\r\n"u8).IsEmpty;


    // Check whether the given entry of the GPS IFD keeps a valid coordinate or not, which consists of degrees, minutes and seconds.
    bool IsValidGpsCoordinate(ushort tagId, double maxDegrees)
    {
        // get values, a value is not finite if it is unknown
        if (!this.entries.TryGetValue((IfdNames.Gps, tagId), out var entry))
            return false;
        var values = ReadRealNumbers(entry);
        if (values.IsNullOrEmpty())
            return false;

        // check range of the coordinate
        var degrees = 0.0;
        var scale = 1.0;
        foreach (var value in values)
        {
            degrees += value * scale;
            scale /= 60;
        }
        return double.IsFinite(degrees) && Math.Abs(degrees) <= maxDegrees;
    }


    /// <inheritdoc/>
    public string? LensManufacturer => this.GetStringEntryData(IfdNames.Exif, LensMakeTagId);


    /// <inheritdoc/>
    public string? LensModel => this.GetStringEntryData(IfdNames.Exif, LensModelTagId);


    // Normalize byte ordering of data which was read from the source of media to little-endian.
    static void NormalizeByteOrdering(string ifdName, ushort tagId, IfdEntryType type, byte[] data, bool isLittleEndian)
    {
        // the byte ordering of a comment in Unicode may be specified by the comment itself, the byte ordering of the source is used otherwise
        if (ifdName == IfdNames.Exif && tagId == UserCommentTagId)
        {
            if (!data.AsSpan().StartsWith("UNICODE\0"u8))
                return;
            var text = data.AsSpan(UserCommentCharacterCodeSize);
            var isBigEndianText = !isLittleEndian;
            if (text.StartsWith((ReadOnlySpan<byte>)[ 0xff, 0xfe ]))
                isBigEndianText = false;
            else if (text.StartsWith((ReadOnlySpan<byte>)[ 0xfe, 0xff ]))
                isBigEndianText = true;
            if (isBigEndianText)
                ReverseByteOrdering(text, sizeof(char));
            return;
        }

        // a rational number is represented by a pair of 32-bit integers
        if (!isLittleEndian)
            ReverseByteOrdering(data, type is IfdEntryType.Rational or IfdEntryType.URational ? sizeof(uint) : GetValueSize(type));
    }


    // Read real numbers from the given entry, or Null if the entry doesn't keep real numbers. A rational number whose denominator is zero is read as NaN.
    static double[]? ReadRealNumbers(Entry entry)
    {
        // check type of data
        if (entry.Type is not (IfdEntryType.Double or IfdEntryType.Rational or IfdEntryType.URational))
            return null;

        // read numbers
        var values = new double[entry.Count];
        for (var i = 0; i < values.Length; ++i)
        {
            var valueData = entry.Data.Span.Slice(i * sizeof(double), sizeof(double));
            if (entry.Type == IfdEntryType.Double)
            {
                values[i] = BinaryPrimitives.ReadDoubleLittleEndian(valueData);
                continue;
            }
            var numerator = BinaryPrimitives.ReadUInt32LittleEndian(valueData);
            var denominator = BinaryPrimitives.ReadUInt32LittleEndian(valueData[sizeof(uint)..]);
            if (denominator == 0)
                values[i] = double.NaN;
            else if (entry.Type == IfdEntryType.Rational)
                values[i] = (int)numerator / (double)(int)denominator;
            else
                values[i] = numerator / (double)denominator;
        }
        return values;
    }


    // Reverse the byte ordering of each value with the given size.
    static void ReverseByteOrdering(Span<byte> data, int valueSize)
    {
        if (valueSize <= 1)
            return;
        for (var i = data.Length - (data.Length % valueSize) - valueSize; i >= 0; i -= valueSize)
            data.Slice(i, valueSize).Reverse();
    }


    /// <summary>
    /// Set data of the entry with the given tag, the entry will be removed if the data is empty.
    /// </summary>
    /// <param name="ifdName">Name of IFD which the entry belongs to.</param>
    /// <param name="tagId">ID of tag of the entry.</param>
    /// <param name="data">Data of the entry.</param>
    public void SetEntry(string ifdName, ushort tagId, string data)
    {
        // trim the data, the string kept by an entry may be padded with null characters or spaces
        var trimmedData = data.Trim('\0', ' ', '\t', '\r', '\n');

        // set or remove the entry
        if (trimmedData.Length == 0)
            this.entries.Remove((ifdName, tagId));
        else
            this.SetEntry(ifdName, tagId, IfdEntryType.AsciiString, Encoding.UTF8.GetBytes(trimmedData + '\0'));
    }


    /// <summary>
    /// Set data of the entry with the given tag, the entry will be removed if the data is empty.
    /// </summary>
    /// <param name="ifdName">Name of IFD which the entry belongs to.</param>
    /// <param name="tagId">ID of tag of the entry.</param>
    /// <param name="data">Data of the entry.</param>
    public void SetEntry(string ifdName, ushort tagId, byte[] data) =>
        this.SetEntry(ifdName, tagId, IfdEntryType.Byte, (byte[])data.Clone());


    /// <summary>
    /// Set data of the entry with the given tag, the entry will be removed if the data is empty.
    /// </summary>
    /// <param name="ifdName">Name of IFD which the entry belongs to.</param>
    /// <param name="tagId">ID of tag of the entry.</param>
    /// <param name="data">Data of the entry.</param>
    public void SetEntry(string ifdName, ushort tagId, uint[] data)
    {
        var bytes = new byte[data.Length * sizeof(uint)];
        for (var i = 0; i < data.Length; ++i)
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * sizeof(uint)), data[i]);
        this.SetEntry(ifdName, tagId, IfdEntryType.UInt32, bytes);
    }


    /// <summary>
    /// Set data of the entry with the given tag, the entry will be removed if the data is empty.
    /// </summary>
    /// <param name="ifdName">Name of IFD which the entry belongs to.</param>
    /// <param name="tagId">ID of tag of the entry.</param>
    /// <param name="data">Data of the entry, the values which are not finite are dropped.</param>
    /// <remarks>The values are kept as rational numbers, which are signed only if one of the values is negative.</remarks>
    public void SetEntry(string ifdName, ushort tagId, double[] data)
    {
        // drop the values which are not finite, they cannot be represented as rational numbers
        var finiteData = data.Where(double.IsFinite).ToArray();

        // convert to rational numbers
        var type = finiteData.Any(it => it < 0) ? IfdEntryType.Rational : IfdEntryType.URational;
        var maxNumerator = type == IfdEntryType.Rational ? int.MaxValue : uint.MaxValue;
        var bytes = new byte[finiteData.Length * sizeof(double)];
        for (var i = 0; i < finiteData.Length; ++i)
        {
            var (numerator, denominator) = ToRationalNumber(finiteData[i], maxNumerator);
            var valueBytes = bytes.AsSpan(i * sizeof(double));
            BinaryPrimitives.WriteUInt32LittleEndian(valueBytes, unchecked((uint)numerator));
            BinaryPrimitives.WriteUInt32LittleEndian(valueBytes[sizeof(uint)..], denominator);
        }
        this.SetEntry(ifdName, tagId, type, bytes);
    }


    /// <summary>
    /// Set data of the current entry of the given reader if the entry is needed by the metadata.
    /// </summary>
    /// <param name="reader">Reader of entries of IFDs.</param>
    /// <remarks>The method doesn't enqueue the sub IFD referenced by the current entry, the caller decides which sub IFDs to read.</remarks>
    public void SetEntry(IfdEntryReader reader)
    {
        // check whether the entry is needed or not, IFDs with the same name are chained for different images
        var ifdName = reader.CurrentIfdName;
        var tagId = reader.CurrentEntryId;
        switch (ifdName)
        {
            case IfdNames.Default:
                if (reader.CurrentIfdIndex != this.IfdIndex)
                    return;
                if (captureInfoTagIds.Contains(tagId))
                {
                    // treat as an entry of the Exif IFD, which is preferred no matter which IFD is read first
                    ifdName = IfdNames.Exif;
                    if (this.entries.ContainsKey((ifdName, tagId)))
                        return;
                }
                else if (!defaultIfdTagIds.Contains(tagId))
                    return;
                break;
            case IfdNames.Exif:
                // the tags defined for the Exif IFD start from the exposure time, the others describe the source of media
                if (tagId < ExposureTimeTagId || ignoredExifIfdTagIds.Contains(tagId))
                    return;
                break;
            case IfdNames.Gps:
                // no IFD is chained after the GPS IFD, the reference to the next IFD may be garbage
                if (reader.CurrentIfdIndex > 0)
                    return;
                break;
            default:
                return;
        }

        // keep the XMP data as it is, whose type depends on the software which wrote it
        if (ifdName == IfdNames.Default && tagId == XmpTagId)
        {
            if (reader.CurrentEntryDataSize <= MaxXmpDataSize && reader.TryGetEntryData(out byte[]? xmpData))
                this.SetEntry(ifdName, tagId, IfdEntryType.Byte, xmpData);
            return;
        }

        // read data, the size is bounded because entries may be malformed or refer to the same data
        var type = reader.CurrentEntryType;
        if (GetValueSize(type) == 0
            || reader.CurrentEntryDataSize > MaxEntryDataSize
            || this.totalReadEntryDataSize + reader.CurrentEntryDataSize > MaxTotalEntryDataSize
            || !reader.TryGetEntryData(out byte[]? data))
        {
            return;
        }
        this.totalReadEntryDataSize += data.Length;

        // drop the text which is blank, and make sure that a string ends with a null character
        if (type == IfdEntryType.AsciiString)
        {
            if (IsBlankString(data))
                return;
            if (data[^1] != 0)
                Array.Resize(ref data, data.Length + 1);
        }
        else if (ifdName == IfdNames.Exif && tagId == UserCommentTagId && IsBlankString(data.AsSpan(Math.Min(data.Length, UserCommentCharacterCodeSize))))
            return;

        // keep the entry
        NormalizeByteOrdering(ifdName, tagId, type, data, reader.IsLittleEndian);
        this.SetEntry(ifdName, tagId, type, data);
    }


    // Set data of the entry which is represented in little-endian, or remove the entry if the data is empty.
    void SetEntry(string ifdName, ushort tagId, IfdEntryType type, byte[] data)
    {
        if (data.IsEmpty())
            this.entries.Remove((ifdName, tagId));
        else
            this.entries[(ifdName, tagId)] = new Entry(ifdName, tagId, type, data);
    }


    /// <inheritdoc/>
    public string? Software => this.GetStringEntryData(IfdNames.Default, SoftwareTagId);


    // Convert the given finite real number to a rational number, whose denominator is a power of 10.
    static (long Numerator, uint Denominator) ToRationalNumber(double value, long maxNumerator)
    {
        // find the smallest denominator which represents the number precisely, or the largest denominator which keeps the numerator in range
        var denominator = 1u;
        while (denominator < 1_000_000_000)
        {
            var scaledValue = value * denominator;
            if (Math.Abs(scaledValue - Math.Round(scaledValue)) <= Math.Abs(scaledValue) * 1e-9 || Math.Abs(scaledValue) * 10 > maxNumerator)
                break;
            denominator *= 10;
        }

        // complete
        return ((long)Math.Clamp(Math.Round(value * denominator), -maxNumerator, maxNumerator), denominator);
    }


    /// <summary>
    /// Try creating <see cref="TiffMediaMetadata"/> from the TIFF-based data in the given stream.
    /// </summary>
    /// <param name="stream">Seekable <see cref="Stream"/> which is positioned at the header of TIFF-based data.</param>
    /// <param name="metadata">Created metadata.</param>
    /// <returns>True if the metadata is created successfully.</returns>
    /// <remarks>The metadata is parsed from the first IFD, and the Exif IFD and GPS IFD referenced by it.</remarks>
    public static bool TryCreate(Stream stream, [NotNullWhen(true)] out TiffMediaMetadata? metadata)
    {
        // create reader of entries, the header of TIFF-based data is checked by the reader
        IfdEntryReader reader;
        try
        {
            reader = new IfdEntryReader(stream);
        }
        catch
        {
            metadata = null;
            return false;
        }

        // read entries of the first IFD, and the Exif IFD and GPS IFD referenced by it, the number of entries is bounded because IFDs may refer to each other
        var createdMetadata = new TiffMediaMetadata();
        try
        {
            for (var i = MaxEntryCountToRead; i > 0 && reader.Read(); --i)
            {
                if (reader.CurrentEntryId is ExifIfdPointerTagId or GpsIfdPointerTagId
                    && reader.CurrentIfdName == IfdNames.Default
                    && reader.CurrentIfdIndex == 0
                    && reader.TryGetEntryData(out uint[]? ifdOffsets)
                    && ifdOffsets.IsNotEmpty())
                {
                    reader.EnqueueIfdToRead(reader.InitialStreamPosition + ifdOffsets[0], reader.CurrentEntryId == ExifIfdPointerTagId ? IfdNames.Exif : IfdNames.Gps);
                }
                else
                    createdMetadata.SetEntry(reader);
            }
        }
        catch
        {
            // the data may be malformed, keep the entries which were read before the failure
        }

        // no metadata is available if no entry needed by the metadata was read
        if (createdMetadata.IsEmpty)
        {
            metadata = null;
            return false;
        }

        // complete
        metadata = createdMetadata;
        return true;
    }


    /// <summary>
    /// Try creating <see cref="TiffMediaMetadata"/> from the TIFF-based data in the given memory.
    /// </summary>
    /// <param name="data">Data which contains TIFF-based data.</param>
    /// <param name="offset">Offset to the header of TIFF-based data in <paramref name="data"/>.</param>
    /// <param name="metadata">Created metadata.</param>
    /// <returns>True if the metadata is created successfully.</returns>
    /// <remarks>The metadata is parsed from the first IFD, and the Exif IFD and GPS IFD referenced by it.</remarks>
    public static bool TryCreate(byte[] data, int offset, [NotNullWhen(true)] out TiffMediaMetadata? metadata)
    {
        // check offset to the header of TIFF-based data
        if (offset < 0 || offset >= data.Length)
        {
            metadata = null;
            return false;
        }

        // create metadata from the data in memory
        using var stream = new MemoryStream(data);
        stream.Position = offset;
        return TryCreate(stream, out metadata);
    }


    /// <summary>
    /// Try creating <see cref="TiffMediaMetadata"/> from the given Exif data.
    /// </summary>
    /// <param name="data">Exif data, which is TIFF-based data placed after an optional identifier.</param>
    /// <param name="metadata">Created metadata.</param>
    /// <returns>True if the metadata is created successfully.</returns>
    /// <remarks>The identifier is defined for JPEG only, but it is also written by some software in the other formats.</remarks>
    public static bool TryCreateFromExif(byte[] data, [NotNullWhen(true)] out TiffMediaMetadata? metadata)
    {
        var identifier = "Exif\0\0"u8;
        return TryCreate(data, data.AsSpan().StartsWith(identifier) ? identifier.Length : 0, out metadata);
    }


    /// <summary>
    /// Try getting data of the entry with the given tag.
    /// </summary>
    /// <param name="ifdName">Name of IFD which the entry belongs to.</param>
    /// <param name="tagId">ID of tag of the entry.</param>
    /// <param name="data">Data of the entry, the null characters and whitespaces which surround the string are trimmed.</param>
    /// <returns>True if the data is got successfully.</returns>
    public bool TryGetEntryData(string ifdName, ushort tagId, [NotNullWhen(true)] out string? data)
    {
        if (this.entries.TryGetValue((ifdName, tagId), out var entry) && entry.Type == IfdEntryType.AsciiString)
        {
            data = Encoding.UTF8.GetString(entry.Data.Span).Trim('\0', ' ', '\t', '\r', '\n');
            return true;
        }
        data = null;
        return false;
    }


    /// <summary>
    /// Try getting data of the entry with the given tag.
    /// </summary>
    /// <param name="ifdName">Name of IFD which the entry belongs to.</param>
    /// <param name="tagId">ID of tag of the entry.</param>
    /// <param name="data">Data of the entry.</param>
    /// <returns>True if the data is got successfully.</returns>
    public bool TryGetEntryData(string ifdName, ushort tagId, [NotNullWhen(true)] out byte[]? data)
    {
        if (this.entries.TryGetValue((ifdName, tagId), out var entry) && entry.Type is IfdEntryType.Byte or IfdEntryType.Undefined)
        {
            data = entry.Data.ToArray();
            return true;
        }
        data = null;
        return false;
    }


    /// <summary>
    /// Try getting data of the entry with the given tag.
    /// </summary>
    /// <param name="ifdName">Name of IFD which the entry belongs to.</param>
    /// <param name="tagId">ID of tag of the entry.</param>
    /// <param name="data">Data of the entry, the data of an entry which keeps unsigned 16-bit integers is widened to unsigned 32-bit integers.</param>
    /// <returns>True if the data is got successfully.</returns>
    public bool TryGetEntryData(string ifdName, ushort tagId, [NotNullWhen(true)] out uint[]? data)
    {
        // check type of data
        if (!this.entries.TryGetValue((ifdName, tagId), out var entry) || entry.Type is not (IfdEntryType.UInt16 or IfdEntryType.UInt32))
        {
            data = null;
            return false;
        }

        // read integers
        data = new uint[entry.Count];
        for (var i = 0; i < data.Length; ++i)
        {
            data[i] = entry.Type == IfdEntryType.UInt16
                ? BinaryPrimitives.ReadUInt16LittleEndian(entry.Data.Span[(i * sizeof(ushort))..])
                : BinaryPrimitives.ReadUInt32LittleEndian(entry.Data.Span[(i * sizeof(uint))..]);
        }
        return true;
    }


    /// <summary>
    /// Try getting data of the entry with the given tag.
    /// </summary>
    /// <param name="ifdName">Name of IFD which the entry belongs to.</param>
    /// <param name="tagId">ID of tag of the entry.</param>
    /// <param name="data">Data of the entry, the values which are not finite are dropped.</param>
    /// <returns>True if the data is got successfully.</returns>
    public bool TryGetEntryData(string ifdName, ushort tagId, [NotNullWhen(true)] out double[]? data)
    {
        // read real numbers, the denominator of a rational number kept by an entry may be zero
        data = this.entries.TryGetValue((ifdName, tagId), out var entry)
            ? ReadRealNumbers(entry)?.Where(double.IsFinite).ToArray()
            : null;

        // the data is unavailable if there is no valid value
        if (data.IsNotEmpty())
            return true;
        data = null;
        return false;
    }


    // Try parsing the offset to UTC which is represented in the format defined by Exif, ex. "+08:00".
    static bool TryParseUtcOffset(string s, out TimeSpan offset)
    {
        // check format
        offset = TimeSpan.Zero;
        if (s.Length != 6 || s[3] != ':')
            return false;
        if (s[0] != '+' && s[0] != '-')
            return false;

        // parse hours and minutes
        if (!int.TryParse(s.AsSpan(1, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var hours)
            || !int.TryParse(s.AsSpan(4, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var minutes)
            || hours > 23
            || minutes > 59)
        {
            return false;
        }

        // complete
        offset = new TimeSpan(hours, minutes, 0);
        if (s[0] == '-')
            offset = -offset;
        return true;
    }
}
