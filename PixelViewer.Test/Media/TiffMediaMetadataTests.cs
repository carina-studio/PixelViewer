using Carina.PixelViewer.Media;
using CarinaStudio;
using NUnit.Framework;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Carina.PixelViewer.Test.Media;

/// <summary>
/// Tests of <see cref="TiffMediaMetadata"/>.
/// </summary>
[TestFixture]
class TiffMediaMetadataTests
{
	// Entry of IFD to build TIFF-based data for testing.
	record class TestEntry(ushort TagId, IfdEntryType Type, uint Count, object Values);


	// Constants.
	const ushort ApertureValueTagId = 0x9202;
	const ushort DateTimeOriginalTagId = 0x9003;
	const ushort DateTimeTagId = 0x0132;
	const ushort ExifIfdPointerTagId = 0x8769;
	const ushort ExposureTimeTagId = 0x829a;
	const ushort FNumberTagId = 0x829d;
	const ushort FocalLengthIn35mmFilmTagId = 0xa405;
	const ushort FocalLengthTagId = 0x920a;
	const ushort GpsIfdPointerTagId = 0x8825;
	const ushort GpsLatitudeTagId = 0x0002;
	const ushort GpsLongitudeTagId = 0x0004;
	const ushort GpsVersionTagId = 0x0000;
	const ushort LensMakeTagId = 0xa433;
	const ushort LensModelTagId = 0xa434;
	const ushort MakerNoteTagId = 0x927c;
	const ushort MakeTagId = 0x010f;
	const ushort ModelTagId = 0x0110;
	const ushort OffsetTimeOriginalTagId = 0x9011;
	const ushort OrientationTagId = 0x0112;
	const ushort PhotographicSensitivityTagId = 0x8827;
	const ushort PixelXDimensionTagId = 0xa002;
	const ushort SoftwareTagId = 0x0131;
	const ushort SubSecTimeOriginalTagId = 0x9291;
	const ushort UniqueCameraModelTagId = 0xc614;
	const ushort UserCommentTagId = 0x9286;
	const ushort XmpTagId = 0x02bc;


	/// <summary>
	/// Test for parsing the F-number which is kept as the aperture value in APEX.
	/// </summary>
	[Test]
	public void ApertureValueParsingTest()
	{
		// check that the F-number is used directly when it is available
		var data = BuildTiffData(true, [ [] ],
		[
			URationalEntry(FNumberTagId, 40, 10),
			URationalEntry(ApertureValueTagId, 30, 10),
		]);
		Assert.That(CreateMetadata(data).FNumber, Is.EqualTo(4.0).Within(0.0001));

		// check that the F-number is converted from the aperture value when it is unavailable, the aperture value 3 in APEX is F/2.828
		data = BuildTiffData(true, [ [] ], [ URationalEntry(ApertureValueTagId, 30, 10) ]);
		Assert.That(CreateMetadata(data).FNumber, Is.EqualTo(Math.Sqrt(8)).Within(0.0001));
	}


	// Create an entry which keeps a string.
	static TestEntry AsciiEntry(ushort tagId, string value) =>
		new(tagId, IfdEntryType.AsciiString, (uint)(value.Length + 1), value);


	// Build TIFF-based data which contains the given IFDs.
	static byte[] BuildTiffData(bool isLittleEndian, IList<IList<TestEntry>> chainedIfds, IList<TestEntry>? exifEntries = null, int exifIfdOwnerIndex = 0)
	{
		// collect the IFDs to write, the Exif IFD is referred to by one of the chained IFDs
		var ifds = new List<IList<TestEntry>>(chainedIfds);
		var exifIfdPointerIndex = -1;
		if (exifEntries is not null)
		{
			var owner = new List<TestEntry>(ifds[exifIfdOwnerIndex]);
			exifIfdPointerIndex = owner.Count;
			owner.Add(UInt32Entry(ExifIfdPointerTagId, 0));
			ifds[exifIfdOwnerIndex] = owner;
			ifds.Add(exifEntries);
		}

		// calculate the position of each IFD, the data which cannot be kept by entries is placed after all IFDs
		var ifdPositions = new uint[ifds.Count];
		var dataPosition = 8u;
		for (var i = 0; i < ifds.Count; ++i)
		{
			ifdPositions[i] = dataPosition;
			dataPosition += (uint)(2 + (12 * ifds[i].Count) + 4);
		}

		// correct the entry which refers to the Exif IFD
		if (exifIfdPointerIndex >= 0)
		{
			var owner = (List<TestEntry>)ifds[exifIfdOwnerIndex];
			owner[exifIfdPointerIndex] = UInt32Entry(ExifIfdPointerTagId, ifdPositions[^1]);
		}

		// write the header
		using var stream = new MemoryStream();
		using var dataStream = new MemoryStream();
		stream.Write(isLittleEndian ? "II"u8 : "MM"u8);
		WriteUInt16(stream, isLittleEndian, 0x2a);
		WriteUInt32(stream, isLittleEndian, 8);

		// write each IFD, the last IFD of the chain and the Exif IFD refer to no further IFD
		for (var i = 0; i < ifds.Count; ++i)
		{
			var entries = ifds[i];
			WriteUInt16(stream, isLittleEndian, (ushort)entries.Count);
			foreach (var entry in entries)
			{
				WriteUInt16(stream, isLittleEndian, entry.TagId);
				WriteUInt16(stream, isLittleEndian, (ushort)entry.Type);
				WriteUInt32(stream, isLittleEndian, entry.Count);
				var values = SerializeEntryValues(entry, isLittleEndian);
				if (values.Length <= 4)
				{
					stream.Write(values);
					for (var j = 4 - values.Length; j > 0; --j)
						stream.WriteByte(0);
				}
				else
				{
					WriteUInt32(stream, isLittleEndian, (uint)(dataPosition + dataStream.Length));
					dataStream.Write(values);
				}
			}
			WriteUInt32(stream, isLittleEndian, i + 1 < chainedIfds.Count ? ifdPositions[i + 1] : 0);
		}

		// complete
		dataStream.Position = 0;
		dataStream.CopyTo(stream);
		return stream.ToArray();
	}


	/// <summary>
	/// Test for parsing the information of capture which is kept by the first IFD instead of the Exif IFD.
	/// </summary>
	[TestCase(true)]
	[TestCase(false)]
	public void CaptureInfoOfDefaultIfdParsingTest(bool isLittleEndian)
	{
		// check that the information is taken from the first IFD as entries of the Exif IFD when there is no Exif IFD
		TestEntry[] captureInfo =
		[
			URationalEntry(ExposureTimeTagId, 1, 50),
			URationalEntry(FNumberTagId, 18, 10),
			UInt16Entry(PhotographicSensitivityTagId, 773),
			AsciiEntry(DateTimeOriginalTagId, "2021:12:30 15:03:01"),
			URationalEntry(FocalLengthTagId, 4710, 1000),
		];
		var captureTime = new DateTime(2021, 12, 30, 15, 3, 1);
		var metadata = CreateMetadata(BuildTiffData(isLittleEndian, [ captureInfo ]));
		Assert.That(metadata.ExposureTime, Is.EqualTo(TimeSpan.FromSeconds(1 / 50.0)));
		Assert.That(metadata.FNumber, Is.EqualTo(1.8).Within(0.0001));
		Assert.That(metadata.IsoSpeed, Is.EqualTo(773));
		Assert.That(metadata.CreationTime.GetValueOrDefault().DateTime, Is.EqualTo(captureTime));
		Assert.That(metadata.FocalLength, Is.EqualTo(4.71).Within(0.0001));
		VerifyEntry(metadata, IfdNames.Exif, FNumberTagId, IfdEntryType.URational, 1, [ 18, 0, 0, 0, 10, 0, 0, 0 ]);

		// check that the time when the media was captured is preferred to the time when the media was changed
		metadata = CreateMetadata(BuildTiffData(isLittleEndian, [ [ AsciiEntry(DateTimeTagId, "2026:01:02 03:04:05"), ..captureInfo ] ]));
		Assert.That(metadata.CreationTime.GetValueOrDefault().DateTime, Is.EqualTo(captureTime));

		// check that only the information which is unavailable in the Exif IFD is taken from the first IFD
		metadata = CreateMetadata(BuildTiffData(isLittleEndian, [ captureInfo ],
		[
			UInt16Entry(PhotographicSensitivityTagId, 100),
			AsciiEntry(DateTimeOriginalTagId, "2026:08:24 13:45:30"),
			URationalEntry(FocalLengthTagId, 50, 1),
		]));
		Assert.That(metadata.CreationTime.GetValueOrDefault().DateTime, Is.EqualTo(new DateTime(2026, 8, 24, 13, 45, 30)));
		Assert.That(metadata.FocalLength, Is.EqualTo(50.0).Within(0.0001));
		Assert.That(metadata.ExposureTime, Is.EqualTo(TimeSpan.FromSeconds(1 / 50.0)));
		Assert.That(metadata.FNumber, Is.EqualTo(1.8).Within(0.0001));
		Assert.That(metadata.IsoSpeed, Is.EqualTo(100));

		// check that the information of the Exif IFD is preferred when the first IFD is read later
		metadata = new TiffMediaMetadata();
		using var exifStream = new MemoryStream(BuildTiffData(isLittleEndian, [ [ UInt16Entry(PhotographicSensitivityTagId, 100) ] ]));
		var exifReader = new IfdEntryReader(exifStream, IfdNames.Exif);
		while (exifReader.Read())
			metadata.SetEntry(exifReader);
		using var defaultStream = new MemoryStream(BuildTiffData(isLittleEndian, [ captureInfo ]));
		var defaultReader = new IfdEntryReader(defaultStream);
		while (defaultReader.Read())
			metadata.SetEntry(defaultReader);
		Assert.That(metadata.IsoSpeed, Is.EqualTo(100));
		Assert.That(metadata.FNumber, Is.EqualTo(1.8).Within(0.0001));

		// check that the information of a thumbnail is ignored
		metadata = CreateMetadata(BuildTiffData(isLittleEndian, [ [ AsciiEntry(MakeTagId, "OnePlus") ], captureInfo ]));
		Assert.That(metadata.CreationTime, Is.Null);
		Assert.That(metadata.FocalLength, Is.Null);
		Assert.That(metadata.IsoSpeed, Is.Null);
	}


	/// <summary>
	/// Test for parsing data of entries which are kept by the IFDs of different images.
	/// </summary>
	[Test]
	public void ChainedIfdParsingTest()
	{
		// build data with a chain of IFDs which describe the main image and its thumbnail
		var data = BuildTiffData(true,
		[
			[ AsciiEntry(MakeTagId, "Canon"), AsciiEntry(ModelTagId, "EOS R5") ],
			[ AsciiEntry(MakeTagId, "Thumbnail"), AsciiEntry(ModelTagId, "Thumbnail Model") ],
		]);

		// check that only the entries of the main image are parsed
		var metadata = CreateMetadata(data);
		Assert.That(metadata.IfdIndex, Is.EqualTo(0));
		Assert.That(metadata.CameraManufacturer, Is.EqualTo("Canon"));
		Assert.That(metadata.CameraModel, Is.EqualTo("EOS R5"));

		// check that the metadata of the thumbnail keeps the entries of the thumbnail only
		metadata = CreateMetadata(data, 1);
		Assert.That(metadata.IfdIndex, Is.EqualTo(1));
		Assert.That(metadata.CameraManufacturer, Is.EqualTo("Thumbnail"));
		Assert.That(metadata.CameraModel, Is.EqualTo("Thumbnail Model"));
	}


	// Create metadata which keeps the given entries of the GPS IFD.
	static TiffMediaMetadata CreateGpsMetadata(bool isLittleEndian, params TestEntry[] gpsEntries)
	{
		// build data whose first IFD contains the given entries
		var data = BuildTiffData(isLittleEndian, [ gpsEntries ]);

		// read the first IFD as the GPS IFD
		using var stream = new MemoryStream(data);
		var reader = new IfdEntryReader(stream, IfdNames.Gps);
		var metadata = new TiffMediaMetadata();
		while (reader.Read())
			metadata.SetEntry(reader);
		return metadata;
	}


	// Create metadata of the main image from the given TIFF-based data.
	static TiffMediaMetadata CreateMetadata(byte[] data)
	{
		var isCreated = TiffMediaMetadata.TryCreate(data, 0, out var metadata);
		Assert.That(isCreated, Is.True);
		return metadata.AsNonNull();
	}


	// Create metadata of the image described by the IFD with the given index from the given TIFF-based data.
	static TiffMediaMetadata CreateMetadata(byte[] data, int ifdIndex)
	{
		using var stream = new MemoryStream(data);
		var reader = new IfdEntryReader(stream);
		var metadata = new TiffMediaMetadata(ifdIndex);
		while (reader.Read())
			metadata.SetEntry(reader);
		return metadata;
	}


	/// <summary>
	/// Test for parsing the time when the media was created.
	/// </summary>
	[Test]
	public void CreationTimeParsingTest()
	{
		// check that the time is treated as UTC when the source of media provides no time zone
		var data = BuildTiffData(true, [ [] ], [ AsciiEntry(DateTimeOriginalTagId, "2026:08:24 13:45:30") ]);
		var creationTime = CreateMetadata(data).CreationTime;
		Assert.That(creationTime, Is.Not.Null);
		Assert.That(creationTime.GetValueOrDefault().DateTime, Is.EqualTo(new DateTime(2026, 8, 24, 13, 45, 30)));
		Assert.That(creationTime.GetValueOrDefault().Offset, Is.EqualTo(TimeSpan.Zero));

		// check that the time zone provided by the source of media is used without changing the time itself
		data = BuildTiffData(true, [ [] ],
		[
			AsciiEntry(DateTimeOriginalTagId, "2026:08:24 13:45:30"),
			AsciiEntry(OffsetTimeOriginalTagId, "+08:00"),
		]);
		creationTime = CreateMetadata(data).CreationTime;
		Assert.That(creationTime, Is.Not.Null);
		Assert.That(creationTime.GetValueOrDefault().DateTime, Is.EqualTo(new DateTime(2026, 8, 24, 13, 45, 30)));
		Assert.That(creationTime.GetValueOrDefault().Offset, Is.EqualTo(TimeSpan.FromHours(8)));

		// check that a negative offset to UTC is parsed
		data = BuildTiffData(true, [ [] ],
		[
			AsciiEntry(DateTimeOriginalTagId, "2026:08:24 13:45:30"),
			AsciiEntry(OffsetTimeOriginalTagId, "-05:30"),
		]);
		Assert.That(CreateMetadata(data).CreationTime.GetValueOrDefault().Offset, Is.EqualTo(TimeSpan.FromHours(-5.5)));

		// check that the fraction of second is added to the time
		data = BuildTiffData(true, [ [] ],
		[
			AsciiEntry(DateTimeOriginalTagId, "2026:08:24 13:45:30"),
			AsciiEntry(SubSecTimeOriginalTagId, "25"),
		]);
		Assert.That(CreateMetadata(data).CreationTime.GetValueOrDefault().DateTime, Is.EqualTo(new DateTime(2026, 8, 24, 13, 45, 30, 250)));

		// check that the time when the media was changed is used when the time when the media was captured is unavailable
		data = BuildTiffData(true, [ [ AsciiEntry(DateTimeTagId, "2026:01:02 03:04:05") ] ]);
		Assert.That(CreateMetadata(data).CreationTime.GetValueOrDefault().DateTime, Is.EqualTo(new DateTime(2026, 1, 2, 3, 4, 5)));

		// check that a malformed time is dropped
		data = BuildTiffData(true, [ [ AsciiEntry(MakeTagId, "Nikon") ] ], [ AsciiEntry(DateTimeOriginalTagId, "yesterday") ]);
		Assert.That(CreateMetadata(data).CreationTime, Is.Null);
	}


	/// <summary>
	/// Test for parsing data of entries which are kept by the first IFD.
	/// </summary>
	[TestCase(true)]
	[TestCase(false)]
	public void DefaultIfdParsingTest(bool isLittleEndian)
	{
		// build data with entries which describe the camera, the same expectations are applied to both byte orderings
		var data = BuildTiffData(isLittleEndian,
		[
			[
				AsciiEntry(MakeTagId, "NIKON CORPORATION"),
				AsciiEntry(ModelTagId, "NIKON D850"),
				AsciiEntry(SoftwareTagId, "Ver.1.01"),
			],
		]);

		// check that every entry is parsed, the name of manufacturer which is repeated by the name of model is kept
		var metadata = CreateMetadata(data);
		Assert.That(metadata.CameraManufacturer, Is.EqualTo("NIKON CORPORATION"));
		Assert.That(metadata.CameraModel, Is.EqualTo("NIKON D850"));
		Assert.That(metadata.Software, Is.EqualTo("Ver.1.01"));
	}


	/// <summary>
	/// Test for keeping the type and data of entries as they are.
	/// </summary>
	[TestCase(true)]
	[TestCase(false)]
	public void EntryDataKeepingTest(bool isLittleEndian)
	{
		// build data with entries of different types
		byte[] byteData = [ 1, 2, 3, 4, 5 ];
		var data = BuildTiffData(isLittleEndian, [ [ AsciiEntry(MakeTagId, "Nikon ") ] ],
		[
			URationalEntry(ExposureTimeTagId, 10, 2500),
			UInt16Entry(PhotographicSensitivityTagId, 400),
			UInt32Entry(0x8831, 0x12345678),
			new TestEntry(0x9204, IfdEntryType.Rational, 1, new[] { unchecked((uint)-1), 3u }),
			new TestEntry(0xa301, IfdEntryType.Undefined, 5, byteData),
		]);

		// check that data of each entry is kept in little-endian without being converted
		var metadata = CreateMetadata(data);
		Assert.That(metadata.Entries.Count, Is.EqualTo(6));
		VerifyEntry(metadata, IfdNames.Default, MakeTagId, IfdEntryType.AsciiString, 7, "Nikon \0"u8.ToArray());
		VerifyEntry(metadata, IfdNames.Exif, ExposureTimeTagId, IfdEntryType.URational, 1, [ 10, 0, 0, 0, 0xc4, 0x09, 0, 0 ]);
		VerifyEntry(metadata, IfdNames.Exif, PhotographicSensitivityTagId, IfdEntryType.UInt16, 1, [ 0x90, 0x01 ]);
		VerifyEntry(metadata, IfdNames.Exif, 0x8831, IfdEntryType.UInt32, 1, [ 0x78, 0x56, 0x34, 0x12 ]);
		VerifyEntry(metadata, IfdNames.Exif, 0x9204, IfdEntryType.Rational, 1, [ 0xff, 0xff, 0xff, 0xff, 3, 0, 0, 0 ]);
		VerifyEntry(metadata, IfdNames.Exif, 0xa301, IfdEntryType.Undefined, 5, byteData);
		Assert.That(metadata.TryGetEntryData(IfdNames.Exif, 0x9204, out double[]? exposureBias), Is.True);
		Assert.That(exposureBias.AsNonNull()[0], Is.EqualTo(-1 / 3.0).Within(0.0001));
	}


	/// <summary>
	/// Test for parsing data which are kept by entries themselves or placed after IFDs.
	/// </summary>
	[Test]
	public void EntryDataPlacementParsingTest()
	{
		// build data with a string which is short enough to be kept by its entry and a string which is not
		var data = BuildTiffData(true,
		[
			[
				AsciiEntry(MakeTagId, "ABC"),
				AsciiEntry(ModelTagId, "A Very Long Name of Model"),
			],
		]);

		// check that both strings are parsed
		var metadata = CreateMetadata(data);
		Assert.That(metadata.CameraManufacturer, Is.EqualTo("ABC"));
		Assert.That(metadata.CameraModel, Is.EqualTo("A Very Long Name of Model"));
	}


	/// <summary>
	/// Test for parsing data of entries which are kept by the Exif IFD.
	/// </summary>
	[Test]
	public void ExifIfdParsingTest()
	{
		// build data with an Exif IFD which is referred to by the first IFD
		var data = BuildTiffData(true, [ [ AsciiEntry(MakeTagId, "Nikon") ] ],
		[
			URationalEntry(ExposureTimeTagId, 1, 250),
			URationalEntry(FNumberTagId, 28, 10),
			UInt16Entry(PhotographicSensitivityTagId, 400),
			URationalEntry(FocalLengthTagId, 50, 1),
			UInt16Entry(FocalLengthIn35mmFilmTagId, 75),
			AsciiEntry(LensMakeTagId, "Nikkor"),
			AsciiEntry(LensModelTagId, "50mm f/1.8"),
		]);

		// check that every entry of the Exif IFD is parsed
		var metadata = CreateMetadata(data);
		Assert.That(metadata.CameraManufacturer, Is.EqualTo("Nikon"));
		Assert.That(metadata.ExposureTime, Is.EqualTo(TimeSpan.FromSeconds(1 / 250.0)));
		Assert.That(metadata.FNumber, Is.EqualTo(2.8).Within(0.0001));
		Assert.That(metadata.IsoSpeed, Is.EqualTo(400));
		Assert.That(metadata.FocalLength, Is.EqualTo(50.0).Within(0.0001));
		Assert.That(metadata.FocalLengthIn35mmFilm, Is.EqualTo(75));
		Assert.That(metadata.LensManufacturer, Is.EqualTo("Nikkor"));
		Assert.That(metadata.LensModel, Is.EqualTo("50mm f/1.8"));
	}


	/// <summary>
	/// Test for checking whether the metadata keeps a valid geo-location or not.
	/// </summary>
	[TestCase(true)]
	[TestCase(false)]
	public void GeoLocationCheckingTest(bool isLittleEndian)
	{
		// prepare coordinates
		var latitude = new TestEntry(GpsLatitudeTagId, IfdEntryType.URational, 3, new[] { 25u, 1u, 2u, 1u, 3012u, 100u });
		var longitude = new TestEntry(GpsLongitudeTagId, IfdEntryType.URational, 3, new[] { 121u, 1u, 33u, 1u, 0u, 1u });
		var version = new TestEntry(GpsVersionTagId, IfdEntryType.Byte, 4, new byte[] { 2, 3, 0, 0 });

		// check that the geo-location needs both of the coordinates
		var metadata = CreateGpsMetadata(isLittleEndian, version, latitude, longitude);
		Assert.That(metadata.HasGeoLocation, Is.True);
		Assert.That(metadata.HasContentToKeep, Is.True);
		VerifyEntry(metadata, IfdNames.Gps, GpsVersionTagId, IfdEntryType.Byte, 4, [ 2, 3, 0, 0 ]);
		Assert.That(CreateGpsMetadata(isLittleEndian, version, latitude).HasGeoLocation, Is.False);

		// check that the GPS IFD of the camera which knows no position is not a geo-location
		metadata = CreateGpsMetadata(isLittleEndian, version);
		Assert.That(metadata.IsEmpty, Is.False);
		Assert.That(metadata.HasGeoLocation, Is.False);
		Assert.That(metadata.HasContentToKeep, Is.False);

		// check that an unknown or invalid coordinate is not a geo-location
		var unknownLatitude = new TestEntry(GpsLatitudeTagId, IfdEntryType.URational, 3, new uint[6]);
		var invalidLatitude = new TestEntry(GpsLatitudeTagId, IfdEntryType.URational, 3, new[] { 91u, 1u, 0u, 1u, 0u, 1u });
		Assert.That(CreateGpsMetadata(isLittleEndian, unknownLatitude, longitude).HasGeoLocation, Is.False);
		Assert.That(CreateGpsMetadata(isLittleEndian, invalidLatitude, longitude).HasGeoLocation, Is.False);
	}


	/// <summary>
	/// Test for checking whether the metadata has content to keep or not.
	/// </summary>
	[Test]
	public void HavingContentToKeepTest()
	{
		// check that neither the software nor the XMP data is worth keeping by itself
		var metadata = new TiffMediaMetadata();
		Assert.That(metadata.HasContentToKeep, Is.False);
		metadata.SetEntry(IfdNames.Default, SoftwareTagId, "PixelViewer");
		metadata.SetEntry(IfdNames.Default, XmpTagId, "<x/>"u8.ToArray());
		Assert.That(metadata.IsEmpty, Is.False);
		Assert.That(metadata.HasContentToKeep, Is.False);

		// check that any other entry is worth keeping
		metadata.SetEntry(IfdNames.Default, MakeTagId, "Nikon");
		Assert.That(metadata.HasContentToKeep, Is.True);
	}


	/// <summary>
	/// Test for dropping the entries which are valid for the source of media only.
	/// </summary>
	[Test]
	public void IgnoredEntryParsingTest()
	{
		// build data with entries which describe the source, and entries which are placed in a wrong IFD
		var data = BuildTiffData(true,
		[
			[
				AsciiEntry(MakeTagId, "Nikon"),
				UInt16Entry(OrientationTagId, 6),
				UInt32Entry(GpsIfdPointerTagId, 0),
				AsciiEntry(LensMakeTagId, "Nikkor"),
			],
		],
		[
			UInt16Entry(OrientationTagId, 6),
			UInt32Entry(PixelXDimensionTagId, 8256),
			new TestEntry(MakerNoteTagId, IfdEntryType.Undefined, 6, "Nikon\0"u8.ToArray()),
			new TestEntry(UserCommentTagId, IfdEntryType.Undefined, 16, "ASCII\0\0\0        "u8.ToArray()),
			new TestEntry(0xa430, (IfdEntryType)99, 1, new byte[1]),
			AsciiEntry(LensModelTagId, "50mm f/1.8"),
		]);

		// check that only the entries which are still valid in another file are kept
		var metadata = CreateMetadata(data);
		Assert.That(metadata.Entries.Count, Is.EqualTo(2));
		Assert.That(metadata.CameraManufacturer, Is.EqualTo("Nikon"));
		Assert.That(metadata.LensManufacturer, Is.Null);
		Assert.That(metadata.LensModel, Is.EqualTo("50mm f/1.8"));
	}


	/// <summary>
	/// Test for creating metadata from invalid data.
	/// </summary>
	[Test]
	public void InvalidDataParsingTest()
	{
		// check that data with an invalid header is rejected
		byte[] invalidData = [ 0x1, 0x2, 0x3, 0x4, 0x5, 0x6, 0x7, 0x8 ];
		Assert.That(TiffMediaMetadata.TryCreate(invalidData, 0, out _), Is.False);
		Assert.That(TiffMediaMetadata.TryCreate([], 0, out _), Is.False);

		// check that an invalid offset to the header of data is rejected
		var data = BuildTiffData(true, [ [ AsciiEntry(MakeTagId, "Nikon") ] ]);
		Assert.That(TiffMediaMetadata.TryCreate(data, -1, out _), Is.False);
		Assert.That(TiffMediaMetadata.TryCreate(data, data.Length, out _), Is.False);

		// check that truncated data is handled without throwing exception
		for (var length = 1; length < data.Length; ++length)
		{
			var truncatedData = new byte[length];
			Array.Copy(data, truncatedData, length);
			Assert.DoesNotThrow(() => TiffMediaMetadata.TryCreate(truncatedData, 0, out _));
		}

		// check that data which contains no entry needed by the metadata is rejected
		data = BuildTiffData(true, [ [ UInt16Entry(OrientationTagId, 1) ] ]);
		Assert.That(TiffMediaMetadata.TryCreate(data, 0, out _), Is.False);
	}


	/// <summary>
	/// Test for the entry which declares an oversized size of data.
	/// </summary>
	[Test]
	public void OversizedEntryParsingTest()
	{
		// build data with an entry which declares a size of data much larger than the data it keeps
		var data = BuildTiffData(true,
		[
			[
				new TestEntry(MakeTagId, IfdEntryType.AsciiString, 1 << 20, "Malformed"),
				AsciiEntry(ModelTagId, "EOS R5"),
			],
		]);

		// check that the size of data declared by the entry is reported before the data is read
		using var stream = new MemoryStream(data);
		var reader = new IfdEntryReader(stream);
		var declaredDataSize = 0L;
		while (reader.Read())
		{
			if (reader.CurrentEntryId == MakeTagId)
				declaredDataSize = reader.CurrentEntryDataSize;
		}
		Assert.That(declaredDataSize, Is.EqualTo(1 << 20));

		// check that the oversized entry is dropped and the other entries are still parsed
		var metadata = CreateMetadata(data);
		Assert.That(metadata.CameraManufacturer, Is.Null);
		Assert.That(metadata.CameraModel, Is.EqualTo("EOS R5"));
	}


	// Serialize values of the given entry with the given byte ordering.
	static byte[] SerializeEntryValues(TestEntry entry, bool isLittleEndian)
	{
		using var stream = new MemoryStream();
		switch (entry.Values)
		{
			case string stringValue:
				stream.Write(Encoding.ASCII.GetBytes(stringValue + '\0'));
				break;
			case byte[] byteValues:
				stream.Write(byteValues);
				break;
			case ushort[] ushortValues:
				foreach (var value in ushortValues)
					WriteUInt16(stream, isLittleEndian, value);
				break;
			case uint[] uintValues:
				foreach (var value in uintValues)
					WriteUInt32(stream, isLittleEndian, value);
				break;
			default:
				throw new NotSupportedException();
		}
		return stream.ToArray();
	}


	/// <summary>
	/// Test for setting and getting data of entries directly.
	/// </summary>
	[Test]
	public void SettingEntryDataTest()
	{
		// set data of entries with each type of data
		byte[] xmpData = [ 1, 2 ];
		uint[] isoSpeedData = [ 100u ];
		double[] fNumberData = [ 1.8 ];
		var metadata = new TiffMediaMetadata();
		metadata.SetEntry(IfdNames.Default, MakeTagId, "Sony");
		metadata.SetEntry(IfdNames.Default, XmpTagId, xmpData);
		metadata.SetEntry(IfdNames.Exif, PhotographicSensitivityTagId, isoSpeedData);
		metadata.SetEntry(IfdNames.Exif, FNumberTagId, fNumberData);

		// check that data of every entry is got with the type it was set with
		Assert.That(metadata.TryGetEntryData(IfdNames.Default, MakeTagId, out string? stringData), Is.True);
		Assert.That(stringData, Is.EqualTo("Sony"));
		Assert.That(metadata.TryGetEntryData(IfdNames.Default, XmpTagId, out byte[]? byteData), Is.True);
		Assert.That(byteData, Is.EqualTo(xmpData));
		Assert.That(metadata.TryGetEntryData(IfdNames.Exif, PhotographicSensitivityTagId, out uint[]? uintData), Is.True);
		Assert.That(uintData, Is.EqualTo(isoSpeedData));
		Assert.That(metadata.CameraManufacturer, Is.EqualTo("Sony"));
		Assert.That(metadata.IsoSpeed, Is.EqualTo(100));
		Assert.That(metadata.FNumber, Is.EqualTo(1.8).Within(0.0001));
		VerifyEntry(metadata, IfdNames.Exif, FNumberTagId, IfdEntryType.URational, 1, [ 18, 0, 0, 0, 10, 0, 0, 0 ]);

		// check that a negative number is kept as a signed rational number
		metadata.SetEntry(IfdNames.Exif, 0x9204, [ -0.5 ]);
		VerifyEntry(metadata, IfdNames.Exif, 0x9204, IfdEntryType.Rational, 1, [ 0xfb, 0xff, 0xff, 0xff, 10, 0, 0, 0 ]);

		// check that data of an entry cannot be got with a different type
		Assert.That(metadata.TryGetEntryData(IfdNames.Default, MakeTagId, out uintData), Is.False);
		Assert.That(uintData, Is.Null);
		Assert.That(metadata.TryGetEntryData(IfdNames.Exif, FNumberTagId, out stringData), Is.False);

		// check that data of an entry which was not set cannot be got
		Assert.That(metadata.TryGetEntryData(IfdNames.Exif, MakeTagId, out stringData), Is.False);
		Assert.That(metadata.TryGetEntryData(IfdNames.Default, ModelTagId, out stringData), Is.False);

		// check that the entry is removed when its data is empty
		metadata.SetEntry(IfdNames.Default, MakeTagId, "");
		Assert.That(metadata.TryGetEntryData(IfdNames.Default, MakeTagId, out stringData), Is.False);
		Assert.That(metadata.CameraManufacturer, Is.Null);
	}


	/// <summary>
	/// Test for keeping the string which is not in ASCII.
	/// </summary>
	[Test]
	public void StringEncodingTest()
	{
		// build data with a string in UTF-8 which doesn't end with a null character
		var stringData = Encoding.UTF8.GetBytes("\u651d\u5f71\u5e2b");
		var data = BuildTiffData(true, [ [ new TestEntry(MakeTagId, IfdEntryType.AsciiString, (uint)stringData.Length, stringData) ] ]);

		// check that the string is kept and ends with a null character
		var metadata = CreateMetadata(data);
		Assert.That(metadata.CameraManufacturer, Is.EqualTo("\u651d\u5f71\u5e2b"));
		VerifyEntry(metadata, IfdNames.Default, MakeTagId, IfdEntryType.AsciiString, stringData.Length + 1, [ ..stringData, 0 ]);
	}


	/// <summary>
	/// Test for the entry which refers to the Exif IFD of a thumbnail.
	/// </summary>
	[Test]
	public void ThumbnailExifIfdParsingTest()
	{
		// build data with a chain of IFDs where the Exif IFD is referred to by the thumbnail
		var data = BuildTiffData(true,
		[
			[ AsciiEntry(MakeTagId, "Canon") ],
			[ AsciiEntry(ModelTagId, "Thumbnail Model") ],
		], [ AsciiEntry(LensModelTagId, "RF 50mm F1.2") ], 1);

		// check that the Exif IFD of the thumbnail is not read
		var metadata = CreateMetadata(data);
		Assert.That(metadata.CameraManufacturer, Is.EqualTo("Canon"));
		Assert.That(metadata.LensModel, Is.Null);
	}


	/// <summary>
	/// Test for trimming the string which is kept by an entry.
	/// </summary>
	[Test]
	public void TrimmingStringDataTest()
	{
		// build data with strings which are padded with null characters and spaces
		var data = BuildTiffData(true,
		[
			[
				AsciiEntry(MakeTagId, "  Fujifilm \0\0"),
				AsciiEntry(ModelTagId, "X-T5\0\0\0\0"),
				AsciiEntry(SoftwareTagId, " \0 "),
			],
		]);

		// check that the padding is trimmed and the entry which keeps nothing else is dropped
		var metadata = CreateMetadata(data);
		Assert.That(metadata.CameraManufacturer, Is.EqualTo("Fujifilm"));
		Assert.That(metadata.CameraModel, Is.EqualTo("X-T5"));
		Assert.That(metadata.Software, Is.Null);
	}


	// Create an entry which keeps unsigned 16-bit integers.
	static TestEntry UInt16Entry(ushort tagId, params ushort[] values) =>
		new(tagId, IfdEntryType.UInt16, (uint)values.Length, values);


	// Create an entry which keeps unsigned 32-bit integers.
	static TestEntry UInt32Entry(ushort tagId, params uint[] values) =>
		new(tagId, IfdEntryType.UInt32, (uint)values.Length, values);


	/// <summary>
	/// Test for parsing the model of camera which is kept by the entry defined by DNG.
	/// </summary>
	[Test]
	public void UniqueCameraModelParsingTest()
	{
		// check that the model of camera defined by DNG is used when the model of camera is unavailable
		var data = BuildTiffData(true,
		[
			[
				AsciiEntry(MakeTagId, "Leica"),
				AsciiEntry(UniqueCameraModelTagId, "Leica M11"),
			],
		]);
		Assert.That(CreateMetadata(data).CameraModel, Is.EqualTo("Leica M11"));

		// check that the model of camera is used when both of the entries are available
		data = BuildTiffData(true,
		[
			[
				AsciiEntry(ModelTagId, "M11"),
				AsciiEntry(UniqueCameraModelTagId, "Leica M11"),
			],
		]);
		Assert.That(CreateMetadata(data).CameraModel, Is.EqualTo("M11"));
	}


	// Create an entry which keeps an unsigned rational number.
	static TestEntry URationalEntry(ushort tagId, uint numerator, uint denominator)
	{
		uint[] values = [ numerator, denominator ];
		return new(tagId, IfdEntryType.URational, 1, values);
	}


	/// <summary>
	/// Test for keeping the comment in Unicode, whose byte ordering depends on the source of media.
	/// </summary>
	[TestCase(true)]
	[TestCase(false)]
	public void UserCommentKeepingTest(bool isLittleEndian)
	{
		// check that the comment which follows the byte ordering of the source is kept in little-endian
		var textEncoding = isLittleEndian ? Encoding.Unicode : Encoding.BigEndianUnicode;
		byte[] comment = [ .."UNICODE\0"u8, ..textEncoding.GetBytes("Test") ];
		byte[] expectedComment = [ .."UNICODE\0"u8, ..Encoding.Unicode.GetBytes("Test") ];
		var data = BuildTiffData(isLittleEndian, [ [] ], [ new TestEntry(UserCommentTagId, IfdEntryType.Undefined, (uint)comment.Length, comment) ]);
		VerifyEntry(CreateMetadata(data), IfdNames.Exif, UserCommentTagId, IfdEntryType.Undefined, comment.Length, expectedComment);

		// check that the byte ordering specified by the comment itself is preferred
		comment = [ .."UNICODE\0"u8, 0xff, 0xfe, ..Encoding.Unicode.GetBytes("Test") ];
		data = BuildTiffData(isLittleEndian, [ [] ], [ new TestEntry(UserCommentTagId, IfdEntryType.Undefined, (uint)comment.Length, comment) ]);
		VerifyEntry(CreateMetadata(data), IfdNames.Exif, UserCommentTagId, IfdEntryType.Undefined, comment.Length, comment);

		// check that the comment in ASCII is kept as it is
		comment = "ASCII\0\0\0Test"u8.ToArray();
		data = BuildTiffData(isLittleEndian, [ [] ], [ new TestEntry(UserCommentTagId, IfdEntryType.Undefined, (uint)comment.Length, comment) ]);
		VerifyEntry(CreateMetadata(data), IfdNames.Exif, UserCommentTagId, IfdEntryType.Undefined, comment.Length, comment);
	}


	// Verify the entry which is kept by the given metadata.
	static void VerifyEntry(TiffMediaMetadata metadata, string ifdName, ushort tagId, IfdEntryType type, int count, byte[] data)
	{
		var entries = metadata.Entries.Where(it => it.IfdName == ifdName && it.TagId == tagId).ToArray();
		Assert.That(entries.Length, Is.EqualTo(1));
		Assert.That(entries[0].Type, Is.EqualTo(type));
		Assert.That(entries[0].Count, Is.EqualTo(count));
		Assert.That(entries[0].Data.ToArray(), Is.EqualTo(data));
	}


	// Write an unsigned 16-bit integer with the given byte ordering.
	static void WriteUInt16(Stream stream, bool isLittleEndian, ushort value)
	{
		var buffer = new byte[sizeof(ushort)];
		if (isLittleEndian)
			BinaryPrimitives.WriteUInt16LittleEndian(buffer, value);
		else
			BinaryPrimitives.WriteUInt16BigEndian(buffer, value);
		stream.Write(buffer);
	}


	// Write an unsigned 32-bit integer with the given byte ordering.
	static void WriteUInt32(Stream stream, bool isLittleEndian, uint value)
	{
		var buffer = new byte[sizeof(uint)];
		if (isLittleEndian)
			BinaryPrimitives.WriteUInt32LittleEndian(buffer, value);
		else
			BinaryPrimitives.WriteUInt32BigEndian(buffer, value);
		stream.Write(buffer);
	}


	/// <summary>
	/// Test for the entry which keeps a rational number with a zero denominator.
	/// </summary>
	[Test]
	public void ZeroDenominatorParsingTest()
	{
		// build data with a rational number which cannot be converted to a real number
		var data = BuildTiffData(true, [ [ AsciiEntry(MakeTagId, "Nikon") ] ],
		[
			URationalEntry(ExposureTimeTagId, 1, 0),
			URationalEntry(FNumberTagId, 28, 10),
		]);

		// check that the entry is dropped and the other entries are still parsed
		var metadata = CreateMetadata(data);
		Assert.That(metadata.ExposureTime, Is.Null);
		Assert.That(metadata.FNumber, Is.EqualTo(2.8).Within(0.0001));
	}
}
