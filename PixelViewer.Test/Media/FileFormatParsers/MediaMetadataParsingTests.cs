using Carina.PixelViewer.Media;
using Carina.PixelViewer.Media.FileFormatParsers;
using Carina.PixelViewer.Media.ImageEncoders;
using Carina.PixelViewer.Media.Profiles;
using CarinaStudio.IO;
using NUnit.Framework;
using SkiaSharp;
using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.IO.Hashing;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Carina.PixelViewer.Test.Media.FileFormatParsers;

/// <summary>
/// Tests of parsing metadata of media from the formats which are not raw formats of cameras.
/// </summary>
[TestFixture]
class MediaMetadataParsingTests : BaseTests
{
	// Constants.
	const int ImageHeight = 4;
	const int ImageWidth = 6;
	const string XmpKeyword = "XML:com.adobe.xmp";


	// Static fields.
	static readonly byte[] xmpData = Encoding.UTF8.GetBytes("<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description xmlns:tiff=\"http://ns.adobe.com/tiff/1.0/\" xmlns:photoshop=\"http://ns.adobe.com/photoshop/1.0/\" tiff:Model=\"XMP Model\" photoshop:City=\"Taipei\"/></rdf:RDF></x:xmpmeta>");


	// Create Exif data which contains the name of manufacturer of camera and the GPS IFD.
	static byte[] CreateExifData(bool isLittleEndian = true)
	{
		byte[] data = isLittleEndian
			? [ .."II"u8, 0x2a, 0, 8, 0, 0, 0, 1, 0, 0x0f, 0x01, 2, 0, 4, 0, 0, 0, .."ABC\0"u8, 0, 0, 0, 0 ]
			: [ .."MM"u8, 0, 0x2a, 0, 0, 0, 8, 0, 1, 0x01, 0x0f, 0, 2, 0, 0, 0, 4, .."ABC\0"u8, 0, 0, 0, 0 ];
		return GpsIfdData.AddTo(data);
	}


	// Create an encoded image.
	static byte[] CreateImage(SKEncodedImageFormat format)
	{
		using var bitmap = new SKBitmap(ImageWidth, ImageHeight);
		bitmap.Erase(SKColors.Gray);
		using var data = bitmap.Encode(format, 90);
		return data.ToArray();
	}


	// Create a chunk of PNG.
	static byte[] CreatePngChunk(string type, byte[] data)
	{
		var chunk = new byte[4 + 4 + data.Length + 4];
		BinaryPrimitives.WriteUInt32BigEndian(chunk, (uint)data.Length);
		Encoding.ASCII.GetBytes(type).CopyTo(chunk.AsSpan(4));
		data.CopyTo(chunk.AsSpan(8));
		BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(8 + data.Length), Crc32.HashToUInt32(chunk.AsSpan(4, 4 + data.Length)));
		return chunk;
	}


	// Create the 'iTXt' chunk of PNG.
	static byte[] CreatePngTextChunk(string keyword, byte[] text, bool isCompressed)
	{
		if (isCompressed)
		{
			using var stream = new MemoryStream();
			using (var compressionStream = new ZLibStream(stream, CompressionLevel.Optimal, true))
				compressionStream.Write(text);
			text = stream.ToArray();
		}
		return CreatePngChunk("iTXt", [ ..Encoding.ASCII.GetBytes(keyword), 0, isCompressed ? (byte)1 : (byte)0, 0, .."en\0"u8, .."XMP\0"u8, ..text ]);
	}


	// Create PNG file with the given chunks, which are placed either before or after the image data.
	static byte[] CreatePng(bool isAfterImageData, params byte[][] chunks)
	{
		var image = CreateImage(SKEncodedImageFormat.Png);
		var position = isAfterImageData ? image.Length - 12 : 8 + 25;
		using var stream = new MemoryStream();
		stream.Write(image.AsSpan(0, position));
		foreach (var chunk in chunks)
			stream.Write(chunk);
		stream.Write(image.AsSpan(position));
		return stream.ToArray();
	}


	// Create WebP file with the given Exif data and XMP data.
	static byte[] CreateWebP(byte[] exifData, byte[] xmpData)
	{
		// write header and the chunk which describes the features of file
		var image = CreateImage(SKEncodedImageFormat.Webp);
		using var stream = new MemoryStream();
		stream.Write(image.AsSpan(0, 12));
		if (!image.AsSpan(12, 4).SequenceEqual("VP8X"u8))
			WriteChunk("VP8X"u8, [ 0x08 | 0x04, 0, 0, 0, ImageWidth - 1, 0, 0, ImageHeight - 1, 0, 0 ]);
		stream.Write(image.AsSpan(12));

		// write metadata and correct the size of file
		WriteChunk("EXIF"u8, exifData);
		WriteChunk("XMP "u8, xmpData);
		var file = stream.ToArray();
		BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(4), (uint)file.Length - 8);
		return file;

		// write a chunk which is padded to even size
		void WriteChunk(ReadOnlySpan<byte> type, byte[] data)
		{
			var sizeBuffer = new byte[4];
			BinaryPrimitives.WriteUInt32LittleEndian(sizeBuffer, (uint)data.Length);
			stream.Write(type);
			stream.Write(sizeBuffer);
			stream.Write(data);
			if ((data.Length & 1) != 0)
				stream.WriteByte(0);
		}
	}


	/// <summary>
	/// Test for parsing the GPS IFD from Exif data directly, which is the way to parse the Exif data in HEIF file.
	/// </summary>
	[Test]
	public void ExifDataTest([Values] bool isLittleEndian, [Values] bool hasIdentifier)
	{
		var data = CreateExifData(isLittleEndian);
		if (hasIdentifier)
			data = [ .."Exif\0\0"u8, ..data ];
		Assert.That(TiffMediaMetadata.TryCreateFromExif(data, out var metadata), Is.True);
		Assert.That(metadata!.CameraManufacturer, Is.EqualTo("ABC"));
		GpsIfdData.VerifyGeoLocation(metadata);
	}


	/// <summary>
	/// Test for parsing the GPS IFD from JPEG file.
	/// </summary>
	[Test]
	public void JpegTest([Values] bool isLittleEndian) => this.TestOnApplicationThread(async () =>
	{
		// create file
		await this.InitializeSubSystemsAsync();
		var image = CreateImage(SKEncodedImageFormat.Jpeg);
		var exifData = CreateExifData(isLittleEndian);
		var segmentHeader = new byte[] { 0xff, 0xe1, 0, 0 };
		BinaryPrimitives.WriteUInt16BigEndian(segmentHeader.AsSpan(2), (ushort)(2 + 6 + exifData.Length));
		byte[] file = [ ..image[..2], ..segmentHeader, .."Exif\0\0"u8, ..exifData, ..image[2..] ];

		// parse
		using var profile = await this.ParseAsync(new JpegFileFormatParser(), file);
		Assert.That(profile.MediaMetadata?.CameraManufacturer, Is.EqualTo("ABC"));
		GpsIfdData.VerifyGeoLocation(profile.MediaMetadata);
	});


	// Parse file by the given parser.
	async Task<ImageRenderingProfile> ParseAsync(IFileFormatParser parser, byte[] file)
	{
		// write file
		string filePath;
		await using (var stream = this.CreateCacheFile())
		{
			await stream.WriteAsync(file, CancellationToken.None);
			filePath = stream.Name;
		}

		// parse
		using var source = new FileImageDataSource(this.Application, filePath);
		var profile = await parser.ParseImageRenderingProfileAsync(source, CancellationToken.None);
		Assert.That(profile, Is.Not.Null, "Unable to parse.");
		return profile!;
	}


	/// <summary>
	/// Test for parsing PNG file whose chunks of metadata are malformed or carry something else.
	/// </summary>
	[Test]
	public void PngInvalidMetadataTest() => this.TestOnApplicationThread(async () =>
	{
		// check that the image without metadata has no metadata
		await this.InitializeSubSystemsAsync();
		using var profileWithoutMetadata = await this.ParseAsync(new PngFileFormatParser(), CreateImage(SKEncodedImageFormat.Png));
		Assert.That(profileWithoutMetadata.MediaMetadata, Is.Null);

		// check that the chunks which cannot be parsed are skipped
		foreach (var chunk in new[]
		{
			CreatePngChunk("eXIf", []),
			CreatePngChunk("eXIf", [ 1, 2, 3 ]),
			CreatePngChunk("iTXt", []),
			CreatePngChunk("iTXt", Encoding.ASCII.GetBytes(XmpKeyword + "\0")),
			CreatePngChunk("iTXt", Encoding.ASCII.GetBytes(XmpKeyword + "\0\0\0en")),
			CreatePngChunk("iTXt", [ ..Encoding.ASCII.GetBytes(XmpKeyword), 0, 1, 0, 0, 0, 1, 2, 3 ]),
			CreatePngTextChunk(XmpKeyword, new byte[(2 << 20) + 1], true),
			CreatePngTextChunk("Comment", xmpData, false),
		})
		{
			using var profile = await this.ParseAsync(new PngFileFormatParser(), CreatePng(false, chunk));
			Assert.That(profile.MediaMetadata, Is.Null);
		}

		// check that the metadata after the chunks which cannot be parsed is still parsed
		using var profileWithMetadata = await this.ParseAsync(new PngFileFormatParser(), CreatePng(false, CreatePngChunk("eXIf", [ 1, 2, 3 ]), CreatePngChunk("eXIf", CreateExifData())));
		GpsIfdData.VerifyGeoLocation(profileWithMetadata.MediaMetadata);
	});


	/// <summary>
	/// Test for parsing Exif and XMP from PNG file.
	/// </summary>
	[Test]
	public void PngTest([Values] bool isAfterImageData, [Values] bool isCompressed) => this.TestOnApplicationThread(async () =>
	{
		await this.InitializeSubSystemsAsync();
		var file = CreatePng(isAfterImageData, CreatePngChunk("eXIf", CreateExifData()), CreatePngTextChunk(XmpKeyword, xmpData, isCompressed));
		using var profile = await this.ParseAsync(new PngFileFormatParser(), file);
		Assert.That((profile.Width, profile.Height), Is.EqualTo((ImageWidth, ImageHeight)));
		Assert.That(profile.MediaMetadata, Is.InstanceOf<PngCompoundMediaMetadata>());
		Assert.That((profile.MediaMetadata!.CameraManufacturer, profile.MediaMetadata.CameraModel), Is.EqualTo(("ABC", "XMP Model")));
		Assert.That(profile.MediaMetadata.Find<XmpMediaMetadata>()?.HasGeoLocation, Is.True);
		GpsIfdData.VerifyGeoLocation(profile.MediaMetadata);
	});


	/// <summary>
	/// Test for parsing the GPS IFD from TIFF file, whose pixels are either rendered directly or decoded.
	/// </summary>
	[Test]
	public void TiffTest([Values] bool isCompressed) => this.TestOnApplicationThread(async () =>
	{
		// create file
		await this.InitializeSubSystemsAsync();
		using var bitmapBuffer = new BitmapBuffer(BitmapFormat.Bgra32, ColorSpace.Srgb, ImageWidth, ImageHeight);
		var streamProvider = new MemoryStreamProvider();
		await new TiffImageEncoder().EncodeAsync(bitmapBuffer, streamProvider, new() { PreferUncompressedPixels = !isCompressed }, CancellationToken.None);

		// parse
		using var profile = await this.ParseAsync(new TiffFileFormatParser(), GpsIfdData.AddTo(streamProvider.ToByteArray()));
		GpsIfdData.VerifyGeoLocation(profile.MediaMetadata);
	});


	/// <summary>
	/// Test for parsing Exif and XMP from WebP file.
	/// </summary>
	[Test]
	public void WebPTest([Values] bool hasIdentifier) => this.TestOnApplicationThread(async () =>
	{
		// check that the image without metadata has no metadata
		await this.InitializeSubSystemsAsync();
		using var profileWithoutMetadata = await this.ParseAsync(new WebPFileFormatParser(), CreateImage(SKEncodedImageFormat.Webp));
		Assert.That(profileWithoutMetadata.MediaMetadata, Is.Null);

		// check that Exif is parsed no matter whether it is placed after an identifier or not, and XMP is parsed after the padding of Exif
		byte[] exifData = [ ..CreateExifData(), 0 ];
		if (hasIdentifier)
			exifData = [ .."Exif\0\0"u8, ..exifData ];
		Assert.That(exifData.Length & 1, Is.EqualTo(1));
		using var profile = await this.ParseAsync(new WebPFileFormatParser(), CreateWebP(exifData, xmpData));
		Assert.That((profile.Width, profile.Height), Is.EqualTo((ImageWidth, ImageHeight)));
		Assert.That(profile.MediaMetadata, Is.InstanceOf<WebPCompoundMediaMetadata>());
		Assert.That((profile.MediaMetadata!.CameraManufacturer, profile.MediaMetadata.CameraModel), Is.EqualTo(("ABC", "XMP Model")));
		GpsIfdData.VerifyGeoLocation(profile.MediaMetadata);
	});
}
