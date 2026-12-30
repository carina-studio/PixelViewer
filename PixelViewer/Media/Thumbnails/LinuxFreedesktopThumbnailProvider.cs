using Avalonia.Media.Imaging;
using System;
using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Carina.PixelViewer.Media.Thumbnails;

/// <summary>
/// <see cref="IThumbnailProvider"/> which looks up the thumbnail cache shared by desktop environments of Linux, as defined by the Thumbnail Managing Standard of freedesktop.org.
/// </summary>
/// <remarks>The cache is only read, a thumbnail is valid only when its <c>Thumb::MTime</c> matches the time of last modification of the file.</remarks>
class LinuxFreedesktopThumbnailProvider : IThumbnailProvider
{
	// Constants.
	const int MaxThumbnailFileSize = 16 << 20;
	const string MTimeKey = "Thumb::MTime";


	// Static fields.
	static readonly string[] LargeThumbnailDirectoryNames = [ "large", "x-large", "xx-large", "normal" ];
	static readonly byte[] PngSignature = [ 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a ];
	static readonly string[] SmallThumbnailDirectoryNames = [ "normal", "large", "x-large", "xx-large" ];


	/// <inheritdoc/>
	public Task<ThumbnailResult?> GetThumbnailAsync(string filePath, int maxPixelSize, bool isImageSizeNeeded, CancellationToken cancellationToken) => Task.Run(() =>
	{
		// get time of last modification of file
		var lastModifiedTime = new DateTimeOffset(File.GetLastWriteTimeUtc(filePath)).ToUnixTimeSeconds();

		// find thumbnail
		var thumbnailFileName = $"{Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(new Uri(filePath).AbsoluteUri)))}.png";
		var cacheDirectoryPath = Environment.GetEnvironmentVariable("XDG_CACHE_HOME") is string path && Path.IsPathRooted(path)
			? path
			: Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache");
		foreach (var directoryName in maxPixelSize <= 128 ? SmallThumbnailDirectoryNames : LargeThumbnailDirectoryNames)
		{
			// read thumbnail
			cancellationToken.ThrowIfCancellationRequested();
			var thumbnailFilePath = Path.Combine(cacheDirectoryPath, "thumbnails", directoryName, thumbnailFileName);
			if (!File.Exists(thumbnailFilePath))
				continue;
			var data = File.ReadAllBytes(thumbnailFilePath);
			if (data.Length > MaxThumbnailFileSize)
				continue;

			// check time of last modification
			if (!TryReadTextChunk(data, MTimeKey, out var mTimeString)
			    || !long.TryParse(mTimeString, NumberStyles.Integer, CultureInfo.InvariantCulture, out var mTime)
			    || mTime != lastModifiedTime)
			{
				continue;
			}

			// decode thumbnail
			using var stream = new MemoryStream(data);
			return new ThumbnailResult(new Bitmap(stream), null, false);
		}
		return null;
	}, cancellationToken);


	/// <inheritdoc/>
	public bool IsFileParsed => false;


	/// <inheritdoc/>
	public bool IsImageSizeProvided => false;


	/// <inheritdoc/>
	public string Name => "Freedesktop";


	// Read the value of given keyword from the tEXt chunks of PNG data.
	static bool TryReadTextChunk(byte[] data, string keyword, out string? value)
	{
		// check signature
		value = null;
		if (data.Length < PngSignature.Length || !data.AsSpan(0, PngSignature.Length).SequenceEqual(PngSignature))
			return false;

		// find chunk
		var offset = PngSignature.Length;
		while (offset + 12 <= data.Length)
		{
			var length = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(offset));
			if (length < 0 || offset + 12L + length > data.Length)
				return false;
			var type = Encoding.ASCII.GetString(data, offset + 4, 4);
			if (type == "IEND")
				return false;
			if (type == "tEXt")
			{
				var chunkData = data.AsSpan(offset + 8, length);
				var separatorIndex = chunkData.IndexOf((byte)0);
				if (separatorIndex > 0 && Encoding.Latin1.GetString(chunkData[..separatorIndex]) == keyword)
				{
					value = Encoding.Latin1.GetString(chunkData[(separatorIndex + 1)..]);
					return true;
				}
			}
			offset += 12 + length;
		}
		return false;
	}
}
