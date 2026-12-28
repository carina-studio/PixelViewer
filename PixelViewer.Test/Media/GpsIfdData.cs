using Carina.PixelViewer.Media;
using NUnit.Framework;
using System;
using System.Buffers.Binary;
using System.IO;

namespace Carina.PixelViewer.Test.Media;

/// <summary>
/// Data of GPS IFD for testing.
/// </summary>
static class GpsIfdData
{
	// Constants.
	const ushort GpsIfdPointerTagId = 0x8825;


	/// <summary>
	/// Add a GPS IFD to the given TIFF-based data.
	/// </summary>
	/// <param name="data">TIFF-based data without GPS IFD.</param>
	/// <returns>TIFF-based data with GPS IFD.</returns>
	/// <remarks>The first IFD is moved to the end of data with the entry which refers to the GPS IFD, so the positions of the other data are kept.</remarks>
	public static byte[] AddTo(byte[] data)
	{
		// read position and number of entries of the first IFD
		var isLittleEndian = data[0] == 'I';
		var ifdSpan = data.AsSpan((int)ReadUInt32(data.AsSpan(4), isLittleEndian));
		var entryCount = ReadUInt16(ifdSpan, isLittleEndian);

		// write the first IFD at the end of data, its entries are sorted by ID of tag
		using var stream = new MemoryStream();
		stream.Write(data);
		if ((stream.Length & 1) != 0)
			stream.WriteByte(0);
		var ifdPosition = (uint)stream.Length;
		var gpsIfdPosition = (uint)(ifdPosition + 2 + (12 * (entryCount + 1)) + 4);
		var isGpsIfdReferred = false;
		WriteUInt16(stream, (ushort)(entryCount + 1), isLittleEndian);
		for (var i = 0; i < entryCount; ++i)
		{
			var entry = ifdSpan.Slice(2 + (12 * i), 12);
			if (!isGpsIfdReferred && ReadUInt16(entry, isLittleEndian) > GpsIfdPointerTagId)
			{
				WriteEntry(stream, GpsIfdPointerTagId, IfdEntryType.UInt32, 1, gpsIfdPosition, isLittleEndian);
				isGpsIfdReferred = true;
			}
			stream.Write(entry);
		}
		if (!isGpsIfdReferred)
			WriteEntry(stream, GpsIfdPointerTagId, IfdEntryType.UInt32, 1, gpsIfdPosition, isLittleEndian);
		stream.Write(ifdSpan.Slice(2 + (12 * entryCount), 4));

		// write the GPS IFD
		WriteGpsIfd(stream, isLittleEndian);

		// refer to the moved IFD
		stream.Position = 4;
		WriteUInt32(stream, ifdPosition, isLittleEndian);
		return stream.ToArray();
	}


	/// <summary>
	/// Create TIFF-based data whose first IFD is the GPS IFD.
	/// </summary>
	/// <returns>TIFF-based data.</returns>
	public static byte[] CreateTiffData()
	{
		using var stream = new MemoryStream();
		stream.Write("II"u8);
		WriteUInt16(stream, IfdEntryReader.TiffMagic, true);
		WriteUInt32(stream, 8, true);
		WriteGpsIfd(stream, true);
		return stream.ToArray();
	}


	// Read an unsigned 16-bit integer.
	static ushort ReadUInt16(ReadOnlySpan<byte> data, bool isLittleEndian) =>
		isLittleEndian ? BinaryPrimitives.ReadUInt16LittleEndian(data) : BinaryPrimitives.ReadUInt16BigEndian(data);


	// Read an unsigned 32-bit integer.
	static uint ReadUInt32(ReadOnlySpan<byte> data, bool isLittleEndian) =>
		isLittleEndian ? BinaryPrimitives.ReadUInt32LittleEndian(data) : BinaryPrimitives.ReadUInt32BigEndian(data);


	/// <summary>
	/// Verify whether the given metadata has the geo-location kept by the GPS IFD or not.
	/// </summary>
	/// <param name="metadata">Metadata.</param>
	public static void VerifyGeoLocation(IMediaMetadata? metadata)
	{
		Assert.That(metadata?.HasGeoLocation, Is.True, "Geo-location should be read from the GPS IFD.");
		var tiffMetadata = metadata!.Find<TiffMediaMetadata>();
		Assert.That(tiffMetadata, Is.Not.Null);
		Assert.That(tiffMetadata!.TryGetEntryData(IfdNames.Gps, 0x0001, out string? latitudeRef), Is.True);
		Assert.That(latitudeRef, Is.EqualTo("N"));
		Assert.That(tiffMetadata.TryGetEntryData(IfdNames.Gps, 0x0002, out double[]? latitude), Is.True);
		Assert.That(latitude, Is.EqualTo(new[] { 25.0, 2.0, 30.12 }).Within(0.0001));
	}


	// Write an entry of IFD.
	static void WriteEntry(Stream stream, ushort tagId, IfdEntryType type, uint count, uint value, bool isLittleEndian)
	{
		WriteUInt16(stream, tagId, isLittleEndian);
		WriteUInt16(stream, (ushort)type, isLittleEndian);
		WriteUInt32(stream, count, isLittleEndian);
		WriteUInt32(stream, value, isLittleEndian);
	}


	// Write the GPS IFD, whose reference to the next IFD is garbage as the one written by some cameras.
	static void WriteGpsIfd(Stream stream, bool isLittleEndian)
	{
		// write entries, the reference of direction is a string which is short enough to be kept by the entry
		var ifdPosition = (uint)stream.Position;
		var valuePosition = ifdPosition + 2 + (12 * 4) + 4;
		WriteUInt16(stream, 4, isLittleEndian);
		WriteEntry(stream, 0x0001, IfdEntryType.AsciiString, 2, isLittleEndian ? 'N' : (uint)'N' << 24, isLittleEndian);
		WriteEntry(stream, 0x0002, IfdEntryType.URational, 3, valuePosition, isLittleEndian);
		WriteEntry(stream, 0x0003, IfdEntryType.AsciiString, 2, isLittleEndian ? 'E' : (uint)'E' << 24, isLittleEndian);
		WriteEntry(stream, 0x0004, IfdEntryType.URational, 3, valuePosition + 24, isLittleEndian);
		WriteUInt32(stream, valuePosition, isLittleEndian);

		// write coordinates
		foreach (var value in new uint[] { 25, 1, 2, 1, 3012, 100, 121, 1, 33, 1, 45, 1 })
			WriteUInt32(stream, value, isLittleEndian);
	}


	// Write an unsigned 16-bit integer.
	static void WriteUInt16(Stream stream, ushort value, bool isLittleEndian)
	{
		var buffer = new byte[sizeof(ushort)];
		if (isLittleEndian)
			BinaryPrimitives.WriteUInt16LittleEndian(buffer, value);
		else
			BinaryPrimitives.WriteUInt16BigEndian(buffer, value);
		stream.Write(buffer);
	}


	// Write an unsigned 32-bit integer.
	static void WriteUInt32(Stream stream, uint value, bool isLittleEndian)
	{
		var buffer = new byte[sizeof(uint)];
		if (isLittleEndian)
			BinaryPrimitives.WriteUInt32LittleEndian(buffer, value);
		else
			BinaryPrimitives.WriteUInt32BigEndian(buffer, value);
		stream.Write(buffer);
	}
}
