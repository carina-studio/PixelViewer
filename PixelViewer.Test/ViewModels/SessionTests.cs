using Avalonia;
using Carina.PixelViewer.Media;
using Carina.PixelViewer.Media.ImageEncoders;
using Carina.PixelViewer.Media.ImageFilters;
using Carina.PixelViewer.Media.ImageRenderers;
using Carina.PixelViewer.Media.Profiles;
using Carina.PixelViewer.ViewModels;
using CarinaStudio;
using CarinaStudio.Windows.Input;
using NUnit.Framework;
using SkiaSharp;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;

namespace Carina.PixelViewer.Test.ViewModels
{
	/// <summary>
	/// Tests of <see cref="Session"/>.
	/// </summary>
	[TestFixture]
	class SessionTests : BaseTests
	{
		// Fields.
		Session? session;
		IDisposable? sessionActivationToken;


		/// <summary>
		/// Close the source opened by the completed test. The <see cref="Session"/> instance is shared by all tests in the
		/// fixture, so a test which fails before closing its source must not leave the source opened for the next test.
		/// </summary>
		[TearDown]
		public void CloseSource()
		{
			this.TestOnApplicationThread(async () =>
			{
				var session = this.session;
				if (session is null || !session.IsSourceOpened)
					return;
				session.ClearSourceCommand.Execute(null);
				await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), false, 1000);
			});
		}


		// Create a color table which maps each 8-bit value of a color channel to a 14-bit color.
		static ColorTable CreateColorTable()
		{
			var colorTable = new ColorTable(256, 14);
			var colors = colorTable.Memory.Span;
			for (var i = colors.Length - 1; i >= 0; --i)
				colors[i] = (uint)(i * 64);
			return colorTable;
		}


		/// <summary>
		/// Create <see cref="Session"/> instance for testing.
		/// </summary>
		[OneTimeSetUp]
		public void CreateSession()
		{
			this.TestOnApplicationThread(async () =>
			{
				// initialize the sub-systems required to construct and run a session
				await this.InitializeSubSystemsAsync();

				// create session for testing and activate it so image rendering is performed
				this.session = new Session(this.Application, null);
				this.sessionActivationToken = this.session.Activate();
			});
		}


		/// <summary>
		/// Dispose created <see cref="Session"/> instance for testing.
		/// </summary>
		[OneTimeTearDown]
		public void DisposeSession()
		{
			this.TestOnApplicationThread(() =>
			{
				this.sessionActivationToken?.Dispose();
				this.session?.Dispose();
			});
		}


		// Generate image file with the given name, file format and dimensions in cache directory.
		async Task<string> GenerateImageFileAsync(string fileName, FileFormat fileFormat, int width, int height)
		{
			// get directory to place the file, name of file needs to be controlled to keep the order of frames stable
			string directoryPath;
			using (var stream = this.CreateCacheFile())
				directoryPath = Path.GetDirectoryName(stream.Name).AsNonNull();

			// encode image with the given dimensions
			ImageEncoders.TryGetEncoderByFormat(fileFormat, out var encoder);
			using var bitmapBuffer = new BitmapBuffer(BitmapFormat.Bgra32, ColorSpace.Default, width, height);
			var filePath = Path.Combine(directoryPath, fileName);
			await encoder.AsNonNull().EncodeAsync(bitmapBuffer, new CarinaStudio.IO.FileStreamProvider(filePath), new ImageEncodingOptions { QualityLevel = 90 }, CancellationToken.None);
			return filePath;
		}


		// Generate JPEG file with the given name and dimensions in cache directory, with a thumbnail of the given dimensions embedded in its EXIF.
		async Task<string> GenerateJpegFileWithThumbnailAsync(string fileName, int width, int height, int thumbnailWidth, int thumbnailHeight)
		{
			// encode image and thumbnail
			var filePath = await this.GenerateImageFileAsync(fileName, FileFormats.Jpeg, width, height);
			var thumbnailFilePath = await this.GenerateImageFileAsync($"{fileName}.thumbnail.jpg", FileFormats.Jpeg, thumbnailWidth, thumbnailHeight);
			var thumbnail = await File.ReadAllBytesAsync(thumbnailFilePath, CancellationToken.None);
			File.Delete(thumbnailFilePath);

			// build EXIF in little-endian TIFF: IFD0 with orientation only, then IFD1 with compression, offset and length of the JPEG thumbnail placed after it
			const int Ifd0Offset = 8;
			const int Ifd1Offset = Ifd0Offset + 2 + 12 + 4;
			const int ThumbnailOffset = Ifd1Offset + 2 + 12 * 3 + 4;
			var tiff = new byte[ThumbnailOffset + thumbnail.Length];
			var span = tiff.AsSpan();
			span[0] = (byte)'I';
			span[1] = (byte)'I';
			BinaryPrimitives.WriteUInt16LittleEndian(span[2..], 42);
			BinaryPrimitives.WriteUInt32LittleEndian(span[4..], Ifd0Offset);
			BinaryPrimitives.WriteUInt16LittleEndian(span[Ifd0Offset..], 1);
			WriteEntry(span[(Ifd0Offset + 2)..], 0x0112, 3, 1);
			BinaryPrimitives.WriteUInt32LittleEndian(span[(Ifd0Offset + 14)..], Ifd1Offset);
			BinaryPrimitives.WriteUInt16LittleEndian(span[Ifd1Offset..], 3);
			WriteEntry(span[(Ifd1Offset + 2)..], 0x0103, 3, 6);
			WriteEntry(span[(Ifd1Offset + 14)..], 0x0201, 4, ThumbnailOffset);
			WriteEntry(span[(Ifd1Offset + 26)..], 0x0202, 4, (uint)thumbnail.Length);
			thumbnail.CopyTo(span[ThumbnailOffset..]);

			// find the segments before the start of scan, except the EXIF written by encoder which is replaced
			var jpeg = await File.ReadAllBytesAsync(filePath, CancellationToken.None);
			var keptSegments = new List<(int, int)>();
			var position = 2;
			while (position + 4 <= jpeg.Length && jpeg[position] == 0xff && jpeg[position + 1] != 0xda)
			{
				var size = 2 + BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(position + 2));
				var isExif = jpeg[position + 1] == 0xe1 && jpeg.AsSpan(position + 4).StartsWith("Exif\0\0"u8);
				if (!isExif)
					keptSegments.Add((position, size));
				position += size;
			}

			// write EXIF as APP1 segment right after the start of image
			var segmentSize = 2 + 6 + tiff.Length;
			using (var stream = File.Create(filePath))
			{
				stream.Write(jpeg, 0, 2);
				stream.Write([ 0xff, 0xe1, (byte)(segmentSize >> 8), (byte)segmentSize ]);
				stream.Write("Exif\0\0"u8);
				stream.Write(tiff);
				foreach (var (segmentPosition, size) in keptSegments)
					stream.Write(jpeg, segmentPosition, size);
				stream.Write(jpeg, position, jpeg.Length - position);
			}
			return filePath;

			// write an IFD entry with single value
			static void WriteEntry(Span<byte> buffer, ushort tag, ushort type, uint value)
			{
				BinaryPrimitives.WriteUInt16LittleEndian(buffer, tag);
				BinaryPrimitives.WriteUInt16LittleEndian(buffer[2..], type);
				BinaryPrimitives.WriteUInt32LittleEndian(buffer[4..], 1);
				if (type == 3)
					BinaryPrimitives.WriteUInt16LittleEndian(buffer[8..], (ushort)value);
				else
					BinaryPrimitives.WriteUInt32LittleEndian(buffer[8..], value);
			}
		}


		// Generate file with the given name filled with random data in cache directory, its file format is unidentifiable.
		string GenerateRawDataFile(string fileName)
		{
			// get directory to place the file, name of file needs to be controlled to keep the order of frames stable
			string directoryPath;
			using (var stream = this.CreateCacheFile())
				directoryPath = Path.GetDirectoryName(stream.Name).AsNonNull();

			// fill file with random data
			var data = new byte[Random.Next(1 << 10, 1 << 16)];
			for (var i = data.Length - 1; i >= 0; --i)
				data[i] = (byte)Random.Next(0, 256);
			var filePath = Path.Combine(directoryPath, fileName);
			File.WriteAllBytes(filePath, data);
			return filePath;
		}


		// Generate source image file with random data.
		string GenerateSourceFile()
		{
			var data = new byte[Random.Next(1 << 10, 1 << 20 + 1)];
			for (var i = data.Length - 1; i >= 0; --i)
				data[i] = (byte)Random.Next(0, 256);
			using var stream = this.CreateCacheFile();
			stream.Write(data);
			return stream.Name;
		}


		// Wait for the rendering triggered by opening a file or changing the renderer to complete.
		// Rendering is scheduled with a delay, so wait for it to start before waiting for it to finish.
		async Task<bool> WaitForRenderingAsync(Session session)
		{
			await this.WaitForPropertyAsync(session, nameof(Session.IsRenderingImage), true, 5000);
			return await this.WaitForPropertyAsync(session, nameof(Session.IsRenderingImage), false, 10000);
		}


		/// <summary>
		/// Test for applying the color tables carried by a profile to the rendering.
		/// </summary>
		[Test]
		public void TestApplyingColorTables()
		{
			var session = this.session ?? throw new AssertionException("No instance for testing.");
			this.TestOnApplicationThread(async () =>
			{
				// open file, its format is unidentifiable so the default profile is kept
				var filePath = this.GenerateSourceFile();
				session.OpenSourceFileCommand.Execute(new Session.SourceFileParam { FileName = filePath });
				Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), true, 1000), Is.True, "Cannot open source file.");
				Assert.That(await this.WaitForRenderingAsync(session), Is.True, "Unable to complete first rendering.");
				Assert.That(session.HasColorTables, Is.False, "No color table should be applied before applying the profile.");

				// prepare a profile which carries 14-bit color tables and a white level which is meaningful in the color domain of the tables only
				ImageRenderers.TryFindByFormatName("Bayer_Pattern_8", out var renderer);
				Assert.That(renderer, Is.Not.Null);
				Assert.That(renderer!.IsColorTableSupported, Is.True, "The renderer selected for testing should support color tables.");
				using var redColorTable = CreateColorTable();
				using var greenColorTable = CreateColorTable();
				using var blueColorTable = CreateColorTable();
				using var profile = new ImageRenderingProfile("Color Tables", renderer).Setup(it =>
				{
					it.Width = 16;
					it.Height = 16;
					it.EffectiveBits = [ 8, 0, 0, 0 ];
					it.BlackLevels = [ 0, 0, 0, 0 ];
					it.WhiteLevels = [ 12000, 0, 0, 0 ];
					it.PixelStrides = [ 1, 0, 0, 0 ];
					it.RowStrides = [ 16, 0, 0, 0 ];
					it.RedColorTable = redColorTable;
					it.GreenColorTable = greenColorTable;
					it.BlueColorTable = blueColorTable;
				});

				// apply the profile and check that the tables decide the effective bits without wiping the white level carried by the profile
				session.Profile = profile;
				Assert.That(await this.WaitForRenderingAsync(session), Is.True, "Unable to complete rendering with color tables.");
				Assert.That(session.HasRenderingError, Is.False, "Rendering with color tables failed.");
				Assert.That(session.HasColorTables, Is.True, $"{nameof(Session.HasColorTables)} should be set once the profile carrying the tables is applied.");
				Assert.That(session.EffectiveBits1, Is.EqualTo(14), "Effective bits should be coerced to the color depth of the tables.");
				Assert.That(session.SourceImageEffectiveBits, Is.EqualTo(14), $"{nameof(Session.SourceImageEffectiveBits)} should follow the color depth of the tables.");
				Assert.That(session.WhiteLevel1, Is.EqualTo(12000u), "White level carried by the profile should survive the coercion of effective bits.");

				// the effective bits set by user are ignored while the tables are applied
				session.EffectiveBits1 = 8;
				Assert.That(session.EffectiveBits1, Is.EqualTo(14), "Effective bits should not be changeable while the color tables are applied.");

				// the tables are dropped when the renderer which applies them is replaced
				ImageRenderers.TryFindByFormatName("L8", out var luminanceRenderer);
				Assert.That(luminanceRenderer, Is.Not.Null);
				Assert.That(luminanceRenderer!.IsColorTableSupported, Is.False, "The renderer selected for testing should not support color tables.");
				session.ImageRenderer = luminanceRenderer;
				Assert.That(session.HasColorTables, Is.False, $"{nameof(Session.HasColorTables)} should be cleared when the renderer does not apply the tables.");
				Assert.That(await this.WaitForRenderingAsync(session), Is.True, "Unable to complete rendering without color tables.");
				session.EffectiveBits1 = 6;
				Assert.That(session.EffectiveBits1, Is.EqualTo(6), "Effective bits should be changeable again once the tables are not applied.");

				// close file
				session.Profile = ImageRenderingProfile.Default;
				session.ClearSourceCommand.Execute(null);
				Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), false, 1000), Is.True, "Cannot close source file.");
				await DeleteFileAsync(filePath);
			});
		}


		/// <summary>
		/// Test for passing the black and white levels carried by a profile of 16-bit RGB to the renderer.
		/// </summary>
		[Test]
		public void TestApplyingLevelsOfRgbProfile()
		{
			var session = this.session ?? throw new AssertionException("No instance for testing.");
			this.TestOnApplicationThread(async () =>
			{
				// open file, its format is unidentifiable so the default profile is kept
				var filePath = this.GenerateSourceFile();
				session.OpenSourceFileCommand.Execute(new Session.SourceFileParam { FileName = filePath });
				Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), true, 1000), Is.True, "Cannot open source file.");
				Assert.That(await this.WaitForRenderingAsync(session), Is.True, "Unable to complete first rendering.");

				// apply the profile which carries valid levels
				ImageRenderers.TryFindByFormatName("RGB_161616", out var renderer);
				Assert.That(renderer, Is.Not.Null);
				ImageRenderingProfile CreateProfile(uint blackLevel, uint whiteLevel) => new ImageRenderingProfile("Levels", renderer!).Setup(it =>
				{
					it.Width = 8;
					it.Height = 8;
					it.EffectiveBits = [ 14, 0, 0, 0 ];
					it.BlackLevels = [ blackLevel, 0, 0, 0 ];
					it.WhiteLevels = [ whiteLevel, 0, 0, 0 ];
					it.PixelStrides = [ 6, 0, 0, 0 ];
					it.RowStrides = [ 8 * 6, 0, 0, 0 ];
				});
				using var profile = CreateProfile(1024, 15000);
				session.Profile = profile;
				Assert.That(await this.WaitForRenderingAsync(session), Is.True, "Unable to complete rendering with levels.");
				Assert.That(session.HasRenderingError, Is.False, "Rendering with valid levels failed.");
				Assert.That(session.AreAdjustableBlackWhiteLevels1, Is.True, "Levels of 16-bit RGB should be adjustable.");
				Assert.That((session.BlackLevel1, session.WhiteLevel1), Is.EqualTo((1024u, 15000u)), "Levels carried by the profile should be applied.");

				// apply the profile which carries invalid levels, which fails only if the levels reach the renderer
				using var invalidProfile = CreateProfile(15000, 1024);
				session.Profile = invalidProfile;
				Assert.That(await this.WaitForRenderingAsync(session), Is.True, "Unable to complete rendering with invalid levels.");
				Assert.That(session.HasRenderingError, Is.True, "Invalid levels should be passed to the renderer and refused by it.");

				// close file
				session.Profile = ImageRenderingProfile.Default;
				session.ClearSourceCommand.Execute(null);
				Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), false, 1000), Is.True, "Cannot close source file.");
				await DeleteFileAsync(filePath);
			});
		}


		/// <summary>
		/// Test for applying base exposure and RGB gains of current profile after selecting a renderer which does not apply them.
		/// </summary>
		[Test]
		public void TestApplyingProfileValuesToRendererWithoutSupport()
		{
			var session = this.session ?? throw new AssertionException("No instance for testing.");
			this.TestOnApplicationThread(async () =>
			{
				// prepare the actions to select renderer and to set and check the values
				void SelectRenderer(string formatName)
				{
					ImageRenderers.TryFindByFormatName(formatName, out var renderer);
					Assert.That(renderer, Is.Not.Null, $"Renderer of {formatName} should be found.");
					session.ImageRenderer = renderer.AsNonNull();
				}
				void SetValues(double baseExposure, double gain)
				{
					session.BaseExposure = baseExposure;
					session.RedColorGain = gain;
					session.GreenColorGain = gain;
					session.BlueColorGain = gain;
				}
				void CheckValues(double baseExposure, double gain, string message)
				{
					Assert.That(session.BaseExposure, Is.EqualTo(baseExposure).Within(ImageRenderingOptions.MinBaseExposureDifference), message);
					Assert.That((session.RedColorGain, session.GreenColorGain, session.BlueColorGain), Is.EqualTo((gain, gain, gain)), message);
				}

				// open file, its format is unidentifiable so the default profile is kept
				var filePath = this.GenerateSourceFile();
				session.OpenSourceFileCommand.Execute(new Session.SourceFileParam { FileName = filePath });
				Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), true, 1000), Is.True, "Cannot open source file.");
				Assert.That(await this.WaitForRenderingAsync(session), Is.True, "Unable to complete first rendering.");
				try
				{
					// the values of the default profile are applied after selecting the renderer which does not apply them, base exposure is applied by the renderer of luminance only if it is supported at all
					SelectRenderer("Bayer_Pattern_16");
					SetValues(1.5, 2.0);
					SelectRenderer("L8");
					CheckValues(session.IsBaseExposureSupported ? 1.5 : 0, 1.0, "RGB gains of default profile should be applied after selecting the renderer which does not apply them.");
					SelectRenderer("P010");
					CheckValues(0, 1.0, "Values of default profile should be applied after selecting the renderer which does not apply them.");
					SelectRenderer("Bayer_Pattern_16");
					CheckValues(0, 1.0, "Values should not come back after selecting the renderer which applies them.");

					// the values of the user-defined profile are applied after selecting the renderer which does not apply them
					ImageRenderers.TryFindByFormatName("Bayer_Pattern_16", out var renderer);
					using var profile = new ImageRenderingProfile("Base Exposure and RGB Gains", renderer.AsNonNull()).Setup(it =>
					{
						it.BaseExposure = 0.75;
						it.RedColorGain = 3.0;
						it.GreenColorGain = 3.0;
						it.BlueColorGain = 3.0;
					});
					session.Profile = profile;
					SetValues(2.5, 1.25);
					SelectRenderer("P010");
					CheckValues(0.75, 3.0, "Values of user-defined profile should be applied after selecting the renderer which does not apply them.");
					SelectRenderer("Bayer_Pattern_16");
					CheckValues(0.75, 3.0, "Values of user-defined profile should be kept after selecting the renderer which applies them.");
					Assert.That(await this.WaitForRenderingAsync(session), Is.True, "Unable to complete rendering.");
				}
				finally
				{
					// close file
					session.Profile = ImageRenderingProfile.Default;
					session.ClearSourceCommand.Execute(null);
					await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), false, 1000);
					await DeleteFileAsync(filePath);
				}
			});
		}


		/// <summary>
		/// Test for selecting brightness, contrast, highlight and shadow by auto brightness adjustment.
		/// </summary>
		[Test]
		public void TestAutoBrightnessAdjustment()
		{
			var session = this.session ?? throw new AssertionException("No instance for testing.");
			this.TestOnApplicationThread(async () =>
			{
				// open file
				var filePath = this.GenerateSourceFile();
				session.OpenSourceFileCommand.Execute(new Session.SourceFileParam { FileName = filePath });
				Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), true, 1000), Is.True, "Cannot open source file.");
				Assert.That(await this.WaitForRenderingAsync(session), Is.True, "Unable to complete first rendering.");
				try
				{
					// select adjustments
					Assert.That(session.SelectBrightnessAdjustmentCommand.CanExecute(null), Is.True, "Auto brightness adjustment should be available after rendering.");
					session.SelectBrightnessAdjustmentCommand.Execute(null);
					Assert.That(Math.Abs(session.BrightnessAdjustment), Is.LessThanOrEqualTo(ColorLut.AutoBrightnessMaxEv), "Selected brightness should be in range.");
					Assert.That(session.ContrastAdjustment, Is.InRange(0, ColorLut.AutoContrastMax), "Selected contrast should be in range.");
					Assert.That(session.HighlightAdjustment, Is.InRange(-ColorLut.AutoHighlightMax, 0), "Selected highlight should be in range.");
					Assert.That(session.ShadowAdjustment, Is.InRange(0, ColorLut.AutoShadowMax), "Selected shadow should be in range.");
				}
				finally
				{
					// close file
					session.BrightnessAdjustment = 0;
					session.ContrastAdjustment = 0;
					session.HighlightAdjustment = 0;
					session.ShadowAdjustment = 0;
					session.ClearSourceCommand.Execute(null);
					await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), false, 1000);
					await DeleteFileAsync(filePath);
				}
			});
		}


		/// <summary>
		/// Test for selecting adjustments by auto brightness adjustment only from the region of source image left by its insets.
		/// </summary>
		[Test]
		public void TestAutoBrightnessAdjustmentInSourceRegion()
		{
			var session = this.session ?? throw new AssertionException("No instance for testing.");
			this.TestOnApplicationThread(async () =>
			{
				// generate L8 image of dark midtones surrounded by a bright border which insets take away, the border is kept away from white so that it is not taken as clipped whatever the color space
				const int Width = 64;
				const int Height = 48;
				var insets = new PixelInsets(4, 3, 10, 5);
				var data = new byte[Width * Height];
				for (var y = Height - 1; y >= 0; --y)
				{
					for (var x = Width - 1; x >= 0; --x)
					{
						var isInside = x >= insets.Left && x < Width - insets.Right && y >= insets.Top && y < Height - insets.Bottom;
						data[y * Width + x] = (byte)(isInside ? 60 : 200);
					}
				}
				string filePath;
				using (var stream = this.CreateCacheFile())
				{
					stream.Write(data);
					filePath = stream.Name;
				}

				// open file and render it as L8
				session.OpenSourceFileCommand.Execute(new Session.SourceFileParam { FileName = filePath });
				Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), true, 1000), Is.True, "Cannot open source file.");
				Assert.That(await this.WaitForRenderingAsync(session), Is.True, "Unable to complete first rendering.");
				try
				{
					// the bright border is taken as highlights without insets
					ImageRenderers.TryFindByFormatName("L8", out var l8Renderer);
					session.ImageRenderer = l8Renderer.AsNonNull();
					session.ImageWidth = Width;
					session.ImageHeight = Height;
					Assert.That(await WaitForConditionAsync(() => session.RenderedImage is { } image && image.PixelSize.Width == Width && image.PixelSize.Height == Height && !session.IsRenderingImage && session.Histograms?.EffectivePixelCount == Width * Height && session.SelectBrightnessAdjustmentCommand.CanExecute(null), 10000), Is.True, "Whole image should be rendered and analyzed.");
					session.SelectBrightnessAdjustmentCommand.Execute(null);
					Assert.That(session.HighlightAdjustment, Is.LessThan(0), "Bright border should be taken as highlights without insets.");
					session.HighlightAdjustment = 0;

					// only the region left by insets is sampled
					session.SourceInsets = insets;
					var regionWidth = Width - insets.Left - insets.Right;
					var regionHeight = Height - insets.Top - insets.Bottom;
					Assert.That(await WaitForConditionAsync(() => session.RenderedImage is { } image && image.PixelSize.Width == regionWidth && image.PixelSize.Height == regionHeight && !session.IsRenderingImage && session.Histograms?.EffectivePixelCount == regionWidth * regionHeight && session.SelectBrightnessAdjustmentCommand.CanExecute(null), 10000), Is.True, "Region left by insets should be shown and analyzed.");
					session.SelectBrightnessAdjustmentCommand.Execute(null);
					Assert.That(session.HighlightAdjustment, Is.EqualTo(0), "Border taken away by insets should not be sampled.");
				}
				finally
				{
					// close file
					session.BrightnessAdjustment = 0;
					session.ContrastAdjustment = 0;
					session.HighlightAdjustment = 0;
					session.ShadowAdjustment = 0;
					session.ClearSourceCommand.Execute(null);
					await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), false, 1000);
					await DeleteFileAsync(filePath);
				}
			});
		}


		/// <summary>
		/// Test for changing image renderer.
		/// </summary>
		/// <returns></returns>
		[Test]
		public void TestChangingImageRenderer()
		{
			var session = this.session ?? throw new AssertionException("No instance for testing.");
			this.TestOnApplicationThread(async () =>
			{
				// open file
				var filePath = this.GenerateSourceFile();
				session.OpenSourceFileCommand.Execute(new Session.SourceFileParam { FileName = filePath });
				Assert.That(await this.WaitForPropertyAsync(session,nameof(Session.IsSourceOpened), true, 1000), Is.True, "Cannot open source file.");

				// wait for first rendering
				Assert.That(await this.WaitForRenderingAsync(session), Is.True, "Unable to complete first rendering.");
				Assert.That(session.RenderedImage, Is.Not.Null, "No rendered image for first rendering.");

				// change renderers
				foreach (var imageRenderer in ImageRenderers.All)
				{
					// skip renderers of compressed formats, which cannot render arbitrary raw data
					if (imageRenderer.Format.Category == ImageFormatCategory.Compressed)
						continue;

					session.ImageRenderer = imageRenderer;
					var planeDescriptors = imageRenderer.Format.PlaneDescriptors;
					Assert.That(await this.WaitForRenderingAsync(session), Is.True, $"Unable to complete rendering by {imageRenderer}.");
					Assert.That(session.RenderedImage, Is.Not.Null, $"No rendered image for rendering by {imageRenderer}.");
					Assert.That(session.ImagePlaneCount, Is.EqualTo(planeDescriptors.Count), "Reported image plane count is incorrect.");
					Assert.That(session.HasImagePlane1, Is.EqualTo(planeDescriptors.Count >= 1), $"{nameof(Session.HasImagePlane1)} is incorrect.");
					Assert.That(session.HasImagePlane2, Is.EqualTo(planeDescriptors.Count >= 2), $"{nameof(Session.HasImagePlane2)} is incorrect.");
					Assert.That(session.HasImagePlane3, Is.EqualTo(planeDescriptors.Count >= 3), $"{nameof(Session.HasImagePlane3)} is incorrect.");
				}

				// close file
				session.ClearSourceCommand.Execute(null);
				Assert.That(await this.WaitForPropertyAsync(session,nameof(Session.IsSourceOpened), false, 1000), Is.True, "Cannot close source file.");
				Assert.That(session.RenderedImage, Is.Null, "Rendered image is still there after closing source file.");
				await DeleteFileAsync(filePath);
			});
		}


		/// <summary>
		/// Test for dropping the image of previous frame while rendering the frame of frame sequence which has another size, and for showing the thumbnail embedded in the frame instead.
		/// </summary>
		[Test]
		public void TestDisplayedImageOfFrameSequence()
		{
			var session = this.session ?? throw new AssertionException("No instance for testing.");
			this.TestOnApplicationThread(async () =>
			{
				// image of previous frame is dropped before showing the frame with another size
				var changes = await MoveToNextFrameAsync(
				[
					await this.GenerateImageFileAsync("displayed_1.png", FileFormats.Png, 64, 48),
					await this.GenerateImageFileAsync("displayed_2.jpg", FileFormats.Jpeg, 32, 24),
				], 32, 24);
				var imageSizes = changes.Where(it => it.PropertyName == nameof(Session.RenderedImage)).Select(it => it.Size).ToList();
				Assert.That(imageSizes, Is.Not.Empty);
				Assert.That(imageSizes[0], Is.Null, "Image of the 1st frame should be dropped before showing the 2nd frame with another size.");

				// image of previous frame is kept until showing the frame with the same size
				changes = await MoveToNextFrameAsync(
				[
					await this.GenerateImageFileAsync("displayed_3.png", FileFormats.Png, 64, 48),
					await this.GenerateImageFileAsync("displayed_4.png", FileFormats.Png, 64, 48),
				], 64, 48);
				imageSizes = changes.Where(it => it.PropertyName == nameof(Session.RenderedImage)).Select(it => it.Size).ToList();
				Assert.That(imageSizes, Does.Not.Contain(null), "Image of the 1st frame should be kept until showing the 2nd frame with the same size.");

				// thumbnail embedded in the frame is shown after dropping image of previous frame, until the image of frame is shown
				changes = await MoveToNextFrameAsync(
				[
					await this.GenerateImageFileAsync("displayed_5.png", FileFormats.Png, 64, 48),
					await this.GenerateJpegFileWithThumbnailAsync("displayed_6.jpg", 32, 24, 16, 12),
				], 32, 24);
				var thumbnailIndex = changes.FindIndex(it => it.PropertyName == nameof(Session.RenderedImageThumbnail) && it.Size == (16, 12));
				var imageIndex = changes.FindIndex(it => it.PropertyName == nameof(Session.RenderedImage) && it.Size == (32, 24));
				Assert.That(thumbnailIndex, Is.GreaterThanOrEqualTo(0), "Thumbnail embedded in the 2nd frame should be shown after dropping image of the 1st frame.");
				Assert.That(thumbnailIndex, Is.LessThan(imageIndex), "Thumbnail embedded in the 2nd frame should be shown before showing image of the 2nd frame.");
			});

			// open the files as frame sequence, move to the 2nd frame and get the changes of image and thumbnail displayed until the image of the given size is shown
			async Task<List<(string PropertyName, (int, int)? Size)>> MoveToNextFrameAsync(string[] frameFilePaths, int width, int height)
			{
				// open files as frame sequence
				session.OpenSourceFilesCommand.Execute(new Session.SourceFilesParam { FileNames = frameFilePaths });
				Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), true, 1000), Is.True, "Cannot open files as frame sequence.");
				Assert.That(await this.WaitForRenderingAsync(session), Is.True, "Unable to complete rendering of the 1st frame.");
				Assert.That(session.RenderedImage, Is.Not.Null, "Image of the 1st frame should be shown.");

				// move to the 2nd frame and record the image and thumbnail displayed
				var changes = new List<(string, (int, int)?)>();
				PropertyChangedEventHandler handler = (_, e) =>
				{
					if (e.PropertyName == nameof(Session.RenderedImage))
						changes.Add((e.PropertyName, session.RenderedImage?.Let(it => ((int, int)?)(it.PixelSize.Width, it.PixelSize.Height))));
					else if (e.PropertyName == nameof(Session.RenderedImageThumbnail))
						changes.Add((e.PropertyName, session.RenderedImageThumbnail?.Let(it => ((int, int)?)(it.PixelSize.Width, it.PixelSize.Height))));
				};
				session.PropertyChanged += handler;
				try
				{
					session.FrameNumber = 2;
					Assert.That(await WaitForRenderedImageSizeAsync(session, width, height), Is.True, "Image of the 2nd frame should be shown.");
					Assert.That(session.HasRenderingError, Is.False, "Unable to render the 2nd frame.");
				}
				finally
				{
					session.PropertyChanged -= handler;
				}

				// close files
				session.ClearSourceCommand.Execute(null);
				Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), false, 1000), Is.True, "Cannot close frame sequence.");
				return changes;
			}

			// wait for the rendered image of the given size to be shown
			static async Task<bool> WaitForRenderedImageSizeAsync(Session session, int width, int height)
			{
				for (var i = 0; i < 200; ++i)
				{
					if (session.RenderedImage is { } image && image.PixelSize.Width == width && image.PixelSize.Height == height && !session.IsRenderingImage)
						return true;
					await Task.Delay(50);
				}
				return false;
			}
		}


		/// <summary>
		/// Test for the size of the final image, which follows the region left by the insets and the rotation.
		/// </summary>
		[Test]
		public void TestFinalImageSize()
		{
			var session = this.session ?? throw new AssertionException("No instance for testing.");
			this.TestOnApplicationThread(async () =>
			{
				// no size without source
				Assert.That(session.FinalImageSize, Is.EqualTo(PixelSize.Empty), "There should be no final image without source.");

				// open file and render it by a format of single plane
				var filePath = this.GenerateSourceFile();
				session.OpenSourceFileCommand.Execute(new Session.SourceFileParam { FileName = filePath });
				Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), true, 1000), Is.True, "Cannot open source file.");
				Assert.That(await this.WaitForRenderingAsync(session), Is.True, "Unable to complete first rendering.");
				ImageRenderers.TryFindByFormatName("L8", out var l8Renderer);
				session.ImageRenderer = l8Renderer.AsNonNull();
				session.ImageWidth = 64;
				session.ImageHeight = 48;
				Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.FinalImageSize), new PixelSize(64, 48), 5000), Is.True, "Final image should be the whole image.");

				// take in the edges
				session.SourceInsets = new PixelInsets(4, 3, 10, 5);
				Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.FinalImageSize), new PixelSize(50, 40), 5000), Is.True, "Final image should be the region left by the insets.");

				// rotate and flip
				session.RotateRightCommand.Execute(null);
				Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.FinalImageSize), new PixelSize(40, 50), 1000), Is.True, "Dimensions of final image should be swapped by rotating sideways.");
				session.FlipXCommand.Execute(null);
				session.FlipYCommand.Execute(null);
				Assert.That(session.FinalImageSize, Is.EqualTo(new PixelSize(40, 50)), "Final image should not be changed by flipping.");
				session.RotateRightCommand.Execute(null);
				Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.FinalImageSize), new PixelSize(50, 40), 1000), Is.True, "Dimensions of final image should be restored by rotating upside down.");

				// close source
				session.SourceInsets = PixelInsets.Empty;
				session.ClearSourceCommand.Execute(null);
				Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.FinalImageSize), PixelSize.Empty, 1000), Is.True, "Final image should be cleared after closing source.");
			});
		}


		/// <summary>
		/// Test for fitting the image to the viewport or keeping the zoom after opening another source, and for keeping the zoom of a duplicate.
		/// </summary>
		[Test]
		public void TestFittingImageToViewportAfterOpeningSource()
		{
			this.TestOnApplicationThread(async () =>
			{
				// prepare source files
				var fileName1 = await this.GenerateImageFileAsync("fit_to_viewport_1.png", FileFormats.Png, 64, 48);
				var fileName2 = await this.GenerateImageFileAsync("fit_to_viewport_2.png", FileFormats.Png, 48, 64);

				// open given file in given session
				async Task OpenSourceFileAsync(Session session, string fileName)
				{
					session.OpenSourceFileCommand.Execute(new Session.SourceFileParam { FileName = fileName });
					Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), true, 5000), Is.True, "Cannot open source file.");
				}

				try
				{
					// fit to viewport after opening another source
					this.Application.Settings.SetValue(SettingKeys.FitImageToViewportAfterOpeningSourceFile, true);
					using var session = new Session(this.Application, null);
					await OpenSourceFileAsync(session, fileName1);
					session.FitImageToViewport = false;
					session.RequestedImageDisplayScale = 2;
					await OpenSourceFileAsync(session, fileName2);
					Assert.That(session.FitImageToViewport, Is.True, "Image should be fitted to the viewport after opening another source.");
					Assert.That(session.IsZooming, Is.False, "Zooming should not be left running after opening another source.");
					Assert.That(session.RequestedImageDisplayScale, Is.EqualTo(2), "Requested scale should be kept after opening another source.");

					// keep the zoom of a duplicate, whose source is opened by restoring state
					session.FitImageToViewport = false;
					using (var duplicate = new Session(this.Application, await session.SaveStateForDuplicationAsync()))
					{
						Assert.That(await this.WaitForPropertyAsync(duplicate, nameof(Session.IsSourceOpened), true, 5000), Is.True, "Cannot open source file of the duplicate.");
						Assert.That(duplicate.FitImageToViewport, Is.False, "Duplicate should not fit the image to the viewport.");
						Assert.That(duplicate.RequestedImageDisplayScale, Is.EqualTo(2), "Duplicate should keep the scale.");

						// fit to viewport after opening another source in the duplicate
						await OpenSourceFileAsync(duplicate, fileName1);
						Assert.That(duplicate.FitImageToViewport, Is.True, "Image should be fitted to the viewport after opening another source in the duplicate.");
					}

					// keep the zoom after opening another source
					this.Application.Settings.SetValue(SettingKeys.FitImageToViewportAfterOpeningSourceFile, false);
					await OpenSourceFileAsync(session, fileName1);
					Assert.That(session.FitImageToViewport, Is.False, "Image should not be fitted to the viewport after opening another source.");
					Assert.That(session.RequestedImageDisplayScale, Is.EqualTo(2), "Scale should be kept after opening another source.");

					// keep fitting to viewport after opening another source
					session.FitImageToViewport = true;
					await OpenSourceFileAsync(session, fileName2);
					Assert.That(session.FitImageToViewport, Is.True, "Image should be kept fitted to the viewport after opening another source.");
				}
				finally
				{
					this.Application.Settings.ResetValue(SettingKeys.FitImageToViewportAfterOpeningSourceFile);
				}
			});
		}


		/// <summary>
		/// Test for flipping the image as it is displayed with each rotation and each combination of flips.
		/// </summary>
		[Test]
		public void TestFlippingDisplayedImage()
		{
			var session = this.session ?? throw new AssertionException("No instance for testing.");
			this.TestOnApplicationThread(async () =>
			{
				// cannot flip without source
				Assert.That(session.FlipXCommand.CanExecute(null), Is.False, "Should not be able to flip horizontally without source.");
				Assert.That(session.FlipYCommand.CanExecute(null), Is.False, "Should not be able to flip vertically without source.");

				// open file
				var filePath = await this.GenerateImageFileAsync("flipping.png", FileFormats.Png, 64, 48);
				session.OpenSourceFileCommand.Execute(new Session.SourceFileParam { FileName = filePath });
				Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), true, 1000), Is.True, "Cannot open source file.");
				Assert.That(await this.WaitForRenderingAsync(session), Is.True, "Unable to complete first rendering.");

				// flip with each rotation and each combination of flips
				for (var rotation = 0; rotation < 360; rotation += 90)
				{
					Assert.That((int)(session.ImageDisplayRotation + 0.5), Is.EqualTo(rotation), "Image should be rotated.");
					for (var i = 0; i < 4; ++i)
					{
						CheckFlipping(session.FlipXCommand, -1, 1);
						CheckFlipping(session.FlipYCommand, 1, -1);

						// move to the next combination
						((i & 1) == 0 ? session.FlipXCommand : session.FlipYCommand).Execute(null);
					}
					session.RotateRightCommand.Execute(null);
				}
			});

			// execute the command twice and check the displayed orientation
			void CheckFlipping(ICommand command, int scaleX, int scaleY)
			{
				// flip
				var rotation = session.ImageDisplayRotation;
				var flips = (session.IsImageFlippedX, session.IsImageFlippedY);
				var (m11, m12, m21, m22) = GetDisplayOrientation();
				command.Execute(null);
				Assert.That(GetDisplayOrientation(), Is.EqualTo((m11 * scaleX, m12 * scaleX, m21 * scaleY, m22 * scaleY)), $"Image should be flipped as it is displayed, rotation: {rotation}, flips: {flips}.");
				Assert.That(session.ImageDisplayRotation, Is.EqualTo(rotation).Within(0.001), "Rotation should not be changed by flipping.");

				// flip again
				command.Execute(null);
				Assert.That((session.IsImageFlippedX, session.IsImageFlippedY), Is.EqualTo(flips), $"Image should be restored by flipping twice, rotation: {rotation}.");
				Assert.That(session.ImageDisplayRotation, Is.EqualTo(rotation).Within(0.001), "Rotation should not be changed by flipping twice.");
			}

			// get the 2x2 matrix in row-major order which maps the source to the displayed image, by flipping then rotating clockwise
			(int, int, int, int) GetDisplayOrientation()
			{
				// get parameters
				var (sin, cos) = (int)(session.ImageDisplayRotation + 0.5) switch
				{
					90 => (1, 0),
					180 => (0, -1),
					270 => (-1, 0),
					_ => (0, 1),
				};
				var scaleX = session.IsImageFlippedX ? -1 : 1;
				var scaleY = session.IsImageFlippedY ? -1 : 1;

				// combine rotation and flips
				return (cos * scaleX, -sin * scaleY, sin * scaleX, cos * scaleY);
			}
		}


		/// <summary>
		/// Test for keeping the centre of viewport only when the image is not fitted to the viewport, both in the session and in the saved state.
		/// </summary>
		[Test]
		public void TestImageViewportCenter()
		{
			this.TestOnApplicationThread(async () =>
			{
				// save the state of session as a JSON string
				static string SaveState(Session session)
				{
					using var stream = new MemoryStream();
					using (var writer = new Utf8JsonWriter(stream))
						session.SaveState(writer);
					return Encoding.UTF8.GetString(stream.ToArray());
				}

				// no centre while the image is fitted to the viewport
				using var session = new Session(this.Application, null);
				session.ImageViewportCenter = new Vector(0.25, 0.75);
				Assert.That(session.ImageViewportCenter, Is.Null, "Centre of viewport should not be kept while the image is fitted to the viewport.");

				// clamp the centre into the content
				session.FitImageToViewport = false;
				session.ImageViewportCenter = new Vector(-0.5, 1.5);
				Assert.That(session.ImageViewportCenter, Is.EqualTo(new Vector(0, 1)), "Centre of viewport should be clamped into the content.");
				session.ImageViewportCenter = new Vector(double.NaN, 0.5);
				Assert.That(session.ImageViewportCenter, Is.Null, "Centre of viewport should not be kept when it is not finite.");

				// clear the centre once the image is fitted to the viewport
				session.ImageViewportCenter = new Vector(0.25, 0.75);
				session.FitImageToViewport = true;
				Assert.That(session.ImageViewportCenter, Is.Null, "Centre of viewport should be cleared once the image is fitted to the viewport.");

				// save and restore the centre when the image is not fitted to the viewport
				session.FitImageToViewport = false;
				session.ImageViewportCenter = new Vector(0.25, 0.75);
				var savedState = SaveState(session);
				session.ImageViewportCenter = null;
				using (var document = JsonDocument.Parse(savedState))
					await session.RestoreState(document.RootElement);
				Assert.That(session.ImageViewportCenter, Is.EqualTo(new Vector(0.25, 0.75)), "Centre of viewport should be restored from the saved state.");

				// the centre is neither saved nor restored when the image is fitted to the viewport
				var fittedState = SaveState(session).Replace($"\"{nameof(Session.FitImageToViewport)}\":false", $"\"{nameof(Session.FitImageToViewport)}\":true");
				using (var document = JsonDocument.Parse(fittedState))
					await session.RestoreState(document.RootElement);
				Assert.That(session.ImageViewportCenter, Is.Null, "Centre of viewport should not be restored when the image is fitted to the viewport in the saved state.");
				savedState = SaveState(session);
				Assert.That(savedState, Does.Not.Contain($"\"{nameof(Session.ImageViewportCenter)}\""), "Centre of viewport should not be written to the saved state when the image is fitted to the viewport.");
				session.FitImageToViewport = false;
				session.ImageViewportCenter = new Vector(0.25, 0.75);
				using (var document = JsonDocument.Parse(savedState))
					await session.RestoreState(document.RootElement);
				Assert.That(session.ImageViewportCenter, Is.Null, "Centre of viewport should be cleared by restoring a state without it.");

				// open source to be duplicated
				session.OpenSourceFileCommand.Execute(new Session.SourceFileParam { FileName = await this.GenerateImageFileAsync("viewport_center.png", FileFormats.Png, 64, 48) });
				Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), true, 1000), Is.True, "Cannot open source file.");
				session.FitImageToViewport = false;
				session.RequestedImageDisplayScale = 2;
				session.ImageViewportCenter = new Vector(0.25, 0.75);

				// a duplicate keeps the scale and the centre from being created, before its source has been opened, which is when a view is attached to it
				var duplicateState = await session.SaveStateForDuplicationAsync();
				using var duplicate = new Session(this.Application, duplicateState);
				Assert.That(duplicate.IsSourceOpened, Is.False, "Source of the duplicate should not have been opened yet.");
				Assert.That(duplicate.FitImageToViewport, Is.False, "Duplicate should not fit the image to the viewport before opening its source.");
				Assert.That(duplicate.RequestedImageDisplayScale, Is.EqualTo(2), "Duplicate should have the scale before opening its source.");
				Assert.That(duplicate.ImageViewportCenter, Is.EqualTo(new Vector(0.25, 0.75)), "Duplicate should have the centre of viewport before opening its source.");

				// the scale and the centre are kept after opening the source
				Assert.That(await this.WaitForPropertyAsync(duplicate, nameof(Session.IsSourceOpened), true, 1000), Is.True, "Cannot open source file of the duplicate.");
				Assert.That(duplicate.FitImageToViewport, Is.False, "Duplicate should not fit the image to the viewport after opening its source.");
				Assert.That(duplicate.RequestedImageDisplayScale, Is.EqualTo(2), "Duplicate should keep the scale after opening its source.");
				Assert.That(duplicate.ImageViewportCenter, Is.EqualTo(new Vector(0.25, 0.75)), "Duplicate should keep the centre of viewport after opening its source.");
			});
		}


		/// <summary>
		/// Test for reporting the lens shading defined by current profile, and for keeping whether it is applied or not in the saved state.
		/// </summary>
		[Test]
		public void TestLensShadingOfProfile()
		{
			var session = this.session ?? throw new AssertionException("No instance for testing.");
			this.TestOnApplicationThread(async () =>
			{
				// save the state of session as a JSON string
				static string SaveState(Session session)
				{
					using var stream = new MemoryStream();
					using (var writer = new Utf8JsonWriter(stream))
						session.SaveState(writer);
					return Encoding.UTF8.GetString(stream.ToArray());
				}

				// open file, its format is unidentifiable so the default profile is kept
				var filePath = this.GenerateSourceFile();
				session.OpenSourceFileCommand.Execute(new Session.SourceFileParam { FileName = filePath });
				Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), true, 1000), Is.True, "Cannot open source file.");
				Assert.That(await this.WaitForRenderingAsync(session), Is.True, "Unable to complete first rendering.");
				try
				{
					// the default profile defines no lens shading
					Assert.That(session.HasLensShading, Is.False, "Default profile should define no lens shading.");

					// the lens shading of the profile is reported only while the renderer renders a mosaic
					ImageRenderers.TryFindByFormatName("Bayer_Pattern_16", out var renderer);
					ImageRenderers.TryFindByFormatName("L8", out var luminanceRenderer);
					Assert.That(renderer, Is.Not.Null);
					Assert.That(luminanceRenderer, Is.Not.Null);
					var gains = new float[2 * 2 * 2 * 2];
					Array.Fill(gains, 2f);
					using var profile = new ImageRenderingProfile("Lens Shading", renderer.AsNonNull()).Setup(it =>
					{
						it.LensShading = new LensShadingMap(0, 0, 16, 16, 2, 2, 2, 2, 0, 0, 1, 1, gains);
					});
					session.Profile = profile;
					Assert.That(session.HasLensShading, Is.True, "Lens shading of the profile should be reported.");
					session.ImageRenderer = luminanceRenderer.AsNonNull();
					Assert.That(session.HasLensShading, Is.False, "Lens shading should not be reported for the renderer which does not render a mosaic.");
					session.ImageRenderer = renderer;
					Assert.That(session.HasLensShading, Is.True, "Lens shading should be reported again for the renderer which renders a mosaic.");
					session.Profile = ImageRenderingProfile.Default;
					Assert.That(session.HasLensShading, Is.False, "Lens shading should not be reported after selecting the profile which defines none.");

					// whether lens shading is applied or not is kept in the saved state, it is written only when it is not applied
					Assert.That(session.ApplyLensShading, Is.True, "Lens shading should be applied by default.");
					Assert.That(SaveState(session), Does.Not.Contain($"\"{nameof(Session.ApplyLensShading)}\""), "Applying lens shading by default should not be written to the saved state.");
					session.ApplyLensShading = false;
					var savedState = SaveState(session);
					Assert.That(savedState, Does.Contain($"\"{nameof(Session.ApplyLensShading)}\""), "Not applying lens shading should be written to the saved state.");
					session.ApplyLensShading = true;
					using (var document = JsonDocument.Parse(savedState))
						await session.RestoreState(document.RootElement);
					Assert.That(session.ApplyLensShading, Is.False, "Not applying lens shading should be restored from the saved state.");
				}
				finally
				{
					// close file
					session.ApplyLensShading = true;
					session.Profile = ImageRenderingProfile.Default;
					session.ClearSourceCommand.Execute(null);
					await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), false, 1000);
					await DeleteFileAsync(filePath);
				}
			});
		}


		/// <summary>
		/// Test for moving to another frame of frame sequence when the current frame cannot be rendered.
		/// </summary>
		[Test]
		public void TestMovingToUnrenderableFrameOfSequence()
		{
			var session = this.session ?? throw new AssertionException("No instance for testing.");
			this.TestOnApplicationThread(async () =>
			{
				// generate frames, file format of the 2nd frame is unidentifiable so it cannot be rendered by renderer of PNG
				var frameFilePaths = new string[]
				{
					await this.GenerateImageFileAsync("unrenderable_1.png", FileFormats.Png, 64, 48),
					this.GenerateRawDataFile("unrenderable_2.dat"),
					await this.GenerateImageFileAsync("unrenderable_3.png", FileFormats.Png, 64, 48),
				};

				// open files as frame sequence
				session.OpenSourceFilesCommand.Execute(new Session.SourceFilesParam { FileNames = frameFilePaths });
				Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), true, 1000), Is.True, "Cannot open files as frame sequence.");
				Assert.That(await this.WaitForRenderingAsync(session), Is.True, "Unable to complete rendering of the 1st frame.");
				Assert.That(session.FrameCount, Is.EqualTo(3L), "Number of frames should be number of files.");
				Assert.That(session.HasRenderingError, Is.False, "Unable to render the 1st frame.");

				// move to the frame which cannot be rendered
				session.FrameNumber = 2;
				Assert.That(await this.WaitForRenderingAsync(session), Is.True, "Unable to complete rendering of the 2nd frame.");
				Assert.That(session.HasRenderingError, Is.True, "The frame with unidentifiable file format should not be rendered.");
				Assert.That(session.MoveToNextFrameCommand.CanExecute(null), Is.True, "Should be able to move to the next frame even if the current frame cannot be rendered.");
				Assert.That(session.MoveToPreviousFrameCommand.CanExecute(null), Is.True, "Should be able to move to the previous frame even if the current frame cannot be rendered.");

				// move to the next frame and check that it can still be rendered
				session.MoveToNextFrameCommand.Execute(null);
				Assert.That(session.FrameNumber, Is.EqualTo(3L), "Should have moved to the 3rd frame.");
				Assert.That(await this.WaitForRenderingAsync(session), Is.True, "Unable to complete rendering of the 3rd frame.");
				Assert.That(session.HasRenderingError, Is.False, "Unable to render the frame after the frame which cannot be rendered.");

				// close files
				session.ClearSourceCommand.Execute(null);
				Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), false, 1000), Is.True, "Cannot close frame sequence.");
			});
		}


		/// <summary>
		/// Test for opening and closing source image file.
		/// </summary>
		[Test]
		public void TestOnApplicationThread()
		{
			var session = this.session ?? throw new AssertionException("No instance for testing.");
			var openCommand = session.OpenSourceFileCommand;
			var closeCommand = session.ClearSourceCommand;
			this.TestOnApplicationThread(async () =>
			{
				// open file 1
				var filePath1 = this.GenerateSourceFile();
				var param1 = new Session.SourceFileParam { FileName = filePath1 };
				Assert.That(openCommand.CanExecute(param1), Is.True, "Source file opening should be able to be executed.");
				Assert.That(session.IsSourceOpened, Is.False, $"{nameof(Session.IsSourceOpened)} should false.");
				openCommand.Execute(param1);
				Assert.That(openCommand.CanExecute(param1), Is.False, "Source file opening should not be able to be executed.");
				Assert.That(session.IsSourceOpened, Is.False, $"{nameof(Session.IsSourceOpened)} should false.");

				// wait for opening
				var waitingResult = await this.WaitForPropertyAsync(session,nameof(Session.IsSourceOpened), true, 1000);
				Assert.That(waitingResult, Is.True, $"{nameof(Session.IsSourceOpened)} should be true.");
				Assert.That(session.SourceFileName, Is.EqualTo(filePath1), "Source file name is different from set one.");
				Assert.That(openCommand.CanExecute(null), Is.True, "Source file opening should be able to be executed.");
				Assert.That(closeCommand.CanExecute(null), Is.True, "Source file closing should be able to be executed.");

				// open file 2
				var filePath2 = this.GenerateSourceFile();
				var param2 = new Session.SourceFileParam { FileName = filePath2 };
				Assert.That(openCommand.CanExecute(param2), Is.True, "Source file opening should be able to be executed.");
				openCommand.Execute(param2);
				Assert.That(openCommand.CanExecute(param2), Is.False, "Source file opening should not be able to be executed.");
				Assert.That(session.IsSourceOpened, Is.False, $"{nameof(Session.IsSourceOpened)} should false.");

				// wait for opening
				waitingResult = await this.WaitForPropertyAsync(session,nameof(Session.IsSourceOpened), true, 1000);
				Assert.That(waitingResult, Is.True, $"{nameof(Session.IsSourceOpened)} should be true.");
				Assert.That(session.SourceFileName, Is.EqualTo(filePath2), "Source file name is different from set one.");
				Assert.That(openCommand.CanExecute(null), Is.True, "Source file opening should be able to be executed.");
				Assert.That(closeCommand.CanExecute(null), Is.True, "Source file closing should be able to be executed.");

				// delete file 1 to make sure that file has been unlocked
				await DeleteFileAsync(filePath1);

				// close file 2
				closeCommand.Execute(null);

				// wait for closing
				waitingResult = await this.WaitForCommandState(closeCommand, false, null, 1000);
				Assert.That(waitingResult, Is.True, "Source file closing should be able to be executed.");
				waitingResult = await this.WaitForPropertyAsync(session,nameof(Session.IsSourceOpened), false, 1000);
				Assert.That(waitingResult, Is.True, $"{nameof(Session.IsSourceOpened)} should be false.");
				Assert.That(openCommand.CanExecute(null), Is.True, "Source file opening should be able to be executed.");

				// delete file 2 to make sure that file has been unlocked
				await DeleteFileAsync(filePath2);
			});
		}


		/// <summary>
		/// Test for refusing to render compressed or tiled data which current renderer cannot handle.
		/// </summary>
		[Test]
		public void TestRenderingCompressedOrTiledData()
		{
			var session = this.session ?? throw new AssertionException("No instance for testing.");
			this.TestOnApplicationThread(async () =>
			{
				// open file
				var filePath = this.GenerateSourceFile();
				session.OpenSourceFileCommand.Execute(new Session.SourceFileParam { FileName = filePath });
				Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), true, 1000), Is.True, "Cannot open source file.");
				Assert.That(await this.WaitForRenderingAsync(session), Is.True, "Unable to complete first rendering.");

				// render by a renderer and dimensions which the data is sufficient for, the session is shared with other tests so its renderer is unknown
				ImageRenderers.TryFindByFormatName("L8", out var renderer);
				Assert.That(renderer, Is.Not.Null);
				session.ImageRenderer = renderer.AsNonNull();
				session.ImageWidth = 16;
				session.ImageHeight = 16;
				Assert.That(await this.WaitForRenderingAsync(session), Is.True, "Unable to complete rendering by the renderer selected for testing.");
				Assert.That(session.HasRenderingError, Is.False, "Rendering data which is not compressed should succeed.");

				// select compression which current renderer cannot decompress
				Assert.That(session.IsCompressionSupported, Is.False, "The renderer selected for testing should not support compression.");
				session.Compression = ImageDataCompression.LosslessJpeg;
				Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.HasRenderingError), true, 5000), Is.True, "Rendering compressed data which cannot be decompressed should fail.");

				// select no compression again
				session.Compression = ImageDataCompression.None;
				Assert.That(await this.WaitForRenderingAsync(session), Is.True, "Unable to complete rendering without compression.");
				Assert.That(session.HasRenderingError, Is.False, "Rendering should succeed again without compression.");

				// select a renderer which cannot handle tiles
				ImageRenderers.TryFindByFormatName("YUYV", out var yuvRenderer);
				Assert.That(yuvRenderer, Is.Not.Null);
				session.ImageRenderer = yuvRenderer.AsNonNull();
				Assert.That(await this.WaitForRenderingAsync(session), Is.True, "Unable to complete rendering by the renderer which cannot handle tiles.");
				Assert.That(session.HasRenderingError, Is.False, "Rendering data which is not tiled should succeed.");

				// select tiles which current renderer cannot handle, one non-zero dimension is enough to make data tiled
				Assert.That(session.IsTileLayoutSupported, Is.False, "The renderer selected for testing should not support tiles.");
				session.TileWidth = 8;
				Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.HasRenderingError), true, 5000), Is.True, "Rendering tiled data which cannot be handled should fail.");

				// select no tiles again
				session.TileWidth = 0;
				Assert.That(await this.WaitForRenderingAsync(session), Is.True, "Unable to complete rendering without tiles.");
				Assert.That(session.HasRenderingError, Is.False, "Rendering should succeed again without tiles.");

				// close file
				session.ClearSourceCommand.Execute(null);
				Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), false, 1000), Is.True, "Cannot close source file.");
				await DeleteFileAsync(filePath);
			});
		}


		/// <summary>
		/// Test for rendering frames of frame sequence which consists of files with different file formats.
		/// </summary>
		[Test]
		public void TestRenderingMixedFormatFrameSequence()
		{
			var session = this.session ?? throw new AssertionException("No instance for testing.");
			this.TestOnApplicationThread(async () =>
			{
				// generate frames with different file formats and dimensions
				var frameFilePaths = new string[]
				{
					await this.GenerateImageFileAsync("mixed_1.png", FileFormats.Png, 64, 48),
					await this.GenerateImageFileAsync("mixed_2.jpg", FileFormats.Jpeg, 32, 24),
				};

				// open files as frame sequence, renderer and dimensions are selected by file format of the 1st frame
				session.OpenSourceFilesCommand.Execute(new Session.SourceFilesParam { FileNames = frameFilePaths });
				Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), true, 1000), Is.True, "Cannot open files as frame sequence.");
				Assert.That(await this.WaitForRenderingAsync(session), Is.True, "Unable to complete rendering of the 1st frame.");
				Assert.That(session.FrameCount, Is.EqualTo(2L), "Number of frames should be number of files.");
				Assert.That(session.HasRenderingError, Is.False, "Unable to render the 1st frame.");
				Assert.That(session.ImageWidth, Is.EqualTo(64), "Width should be selected by file format of the 1st frame.");
				Assert.That(session.ImageHeight, Is.EqualTo(48), "Height should be selected by file format of the 1st frame.");
				var frame1ImageRenderer = session.ImageRenderer;

				// move to the frame with another file format
				session.FrameNumber = 2;
				Assert.That(await this.WaitForRenderingAsync(session), Is.True, "Unable to complete rendering of the 2nd frame.");
				Assert.That(session.HasRenderingError, Is.False, "Unable to render the frame with another file format.");
				Assert.That(session.ImageRenderer, Is.Not.SameAs(frame1ImageRenderer), "Renderer should be selected by file format of the 2nd frame.");
				Assert.That(session.ImageWidth, Is.EqualTo(32), "Width should be selected by file format of the 2nd frame.");
				Assert.That(session.ImageHeight, Is.EqualTo(24), "Height should be selected by file format of the 2nd frame.");

				// move back to the 1st frame
				session.FrameNumber = 1;
				Assert.That(await this.WaitForRenderingAsync(session), Is.True, "Unable to complete rendering after moving back to the 1st frame.");
				Assert.That(session.HasRenderingError, Is.False, "Unable to render the 1st frame again.");
				Assert.That(session.ImageRenderer, Is.SameAs(frame1ImageRenderer), "Renderer should be selected by file format of the 1st frame again.");
				Assert.That(session.ImageWidth, Is.EqualTo(64), "Width should be selected by file format of the 1st frame again.");
				Assert.That(session.ImageHeight, Is.EqualTo(48), "Height should be selected by file format of the 1st frame again.");

				// close files
				session.ClearSourceCommand.Execute(null);
				Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), false, 1000), Is.True, "Cannot close frame sequence.");
			});
		}


		/// <summary>
		/// Test for ignoring the request of rendering while opening a source, and for showing the thumbnail embedded in the source until its image is shown.
		/// </summary>
		[Test]
		public void TestRequestingRenderingWhileOpeningSource()
		{
			var session = this.session ?? throw new AssertionException("No instance for testing.");
			this.TestOnApplicationThread(async () =>
			{
				// request rendering before parsing format of file, and record the image and thumbnail displayed
				var fileName = await this.GenerateJpegFileWithThumbnailAsync("rendering_while_opening.jpg", 64, 48, 16, 12);
				var changes = new List<(string PropertyName, (int, int)? Size)>();
				var isRenderedWhileOpening = false;
				var isRenderingRequested = false;
				PropertyChangedEventHandler handler = (_, e) =>
				{
					switch (e.PropertyName)
					{
						case nameof(Session.IsRenderingImage):
							isRenderedWhileOpening |= session.IsRenderingImage && session.IsOpeningSource;
							break;
						case nameof(Session.RenderedImage):
							changes.Add((e.PropertyName, session.RenderedImage?.Let(it => ((int, int)?)(it.PixelSize.Width, it.PixelSize.Height))));
							break;
						case nameof(Session.RenderedImageThumbnail):
							changes.Add((e.PropertyName, session.RenderedImageThumbnail?.Let(it => ((int, int)?)(it.PixelSize.Width, it.PixelSize.Height))));
							break;
						case nameof(Session.SourceFileName):
							if (session.SourceFileName == fileName)
							{
								// changing the width requests rendering
								session.ImageWidth += 1;
								isRenderingRequested = true;
							}
							break;
					}
				};
				session.PropertyChanged += handler;
				try
				{
					session.OpenSourceFileCommand.Execute(new Session.SourceFileParam { FileName = fileName });
					Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), true, 1000), Is.True, "Cannot open source file.");
					Assert.That(await this.WaitForRenderingAsync(session), Is.True, "Unable to complete rendering.");
				}
				finally
				{
					session.PropertyChanged -= handler;
				}

				// check rendering
				Assert.That(isRenderingRequested, Is.True, "Rendering should be requested while opening the source.");
				Assert.That(isRenderedWhileOpening, Is.False, "Nothing should be rendered while opening the source.");

				// check the image and thumbnail displayed
				var imageSizes = changes.Where(it => it.PropertyName == nameof(Session.RenderedImage) && it.Size.HasValue).Select(it => it.Size).ToList();
				Assert.That(imageSizes, Is.Not.Empty, "Image of the source should be shown.");
				Assert.That(imageSizes, Is.All.EqualTo(((int, int)?)(64, 48)), "Only the image with dimensions of the source should be shown.");
				var thumbnailIndex = changes.FindIndex(it => it.PropertyName == nameof(Session.RenderedImageThumbnail) && it.Size == (16, 12));
				var imageIndex = changes.FindIndex(it => it.PropertyName == nameof(Session.RenderedImage) && it.Size.HasValue);
				Assert.That(thumbnailIndex, Is.GreaterThanOrEqualTo(0), "Thumbnail embedded in the source should be shown.");
				Assert.That(thumbnailIndex, Is.LessThan(imageIndex), "Thumbnail embedded in the source should be shown before its image.");
			});
		}


		/// <summary>
		/// Test for resetting base exposure and RGB gains after changing source, according to where they came from.
		/// </summary>
		[Test]
		public void TestResettingBaseExposureAndRgbGainsAfterChangingSource()
		{
			var session = this.session ?? throw new AssertionException("No instance for testing.");
			this.TestOnApplicationThread(async () =>
			{
				// prepare the actions to open file after closing the current one, and to set and check the values
				var filePaths = new List<string>();
				async Task OpenAsync(string filePath)
				{
					filePaths.Add(filePath);
					if (session.IsSourceOpened)
					{
						session.ClearSourceCommand.Execute(null);
						Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), false, 1000), Is.True, "Cannot close source file.");
					}
					session.OpenSourceFileCommand.Execute(new Session.SourceFileParam { FileName = filePath });
					Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), true, 1000), Is.True, "Cannot open source file.");
					Assert.That(await this.WaitForRenderingAsync(session), Is.True, "Unable to complete first rendering.");
				}
				void SetValues(double baseExposure, double gain)
				{
					session.BaseExposure = baseExposure;
					session.RedColorGain = gain;
					session.GreenColorGain = gain;
					session.BlueColorGain = gain;
				}
				void CheckValues(double baseExposure, double gain, string message)
				{
					Assert.That(session.BaseExposure, Is.EqualTo(baseExposure).Within(ImageRenderingOptions.MinBaseExposureDifference), message);
					Assert.That((session.RedColorGain, session.GreenColorGain, session.BlueColorGain), Is.EqualTo((gain, gain, gain)), message);
				}
				try
				{
					// the values of a source opened with its profile of file format are not applied to the next source
					await OpenAsync(await this.GenerateImageFileAsync("reset_params_1.png", FileFormats.Png, 16, 16));
					Assert.That(session.Profile.IsFileFormat, Is.True, "Profile of file format should be applied.");
					SetValues(1.5, 2.0);
					await OpenAsync(this.GenerateSourceFile());
					CheckValues(0, 1.0, "Values of previous source opened with its profile of file format should be reset.");

					// the values set by user for a source without profile are kept for the next source
					SetValues(-1.25, 1.5);
					await OpenAsync(this.GenerateSourceFile());
					CheckValues(-1.25, 1.5, "Values set by user should be kept for the next source.");

					// the values of the user-defined profile kept selected are applied again to the next source, base exposure is applied only by the renderer which supports it
					ImageRenderers.TryFindByFormatName("Bayer_Pattern_16", out var renderer);
					Assert.That(renderer, Is.Not.Null);
					using var profile = new ImageRenderingProfile("Base Exposure and RGB Gains", renderer!).Setup(it =>
					{
						it.BaseExposure = 0.75;
						it.RedColorGain = 3.0;
						it.GreenColorGain = 3.0;
						it.BlueColorGain = 3.0;
					});
					session.Profile = profile;
					CheckValues(0.75, 3.0, "Values of user-defined profile should be applied.");
					SetValues(2.5, 1.25);
					await OpenAsync(this.GenerateSourceFile());
					Assert.That(session.Profile, Is.SameAs(profile), "User-defined profile should be kept selected.");
					CheckValues(session.IsBaseExposureSupported ? 0.75 : 2.5, 3.0, "Values of user-defined profile should be applied again to the next source.");
				}
				finally
				{
					// close file and delete generated files
					session.Profile = ImageRenderingProfile.Default;
					session.ClearSourceCommand.Execute(null);
					await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), false, 1000);
					foreach (var filePath in filePaths)
						await DeleteFileAsync(filePath);
				}
			});
		}


		/// <summary>
		/// Test for resetting all filter parameters by <see cref="Session.ResetFiltersCommand"/>.
		/// </summary>
		[Test]
		public void TestResettingFilters()
		{
			var session = this.session ?? throw new AssertionException("No instance for testing.");
			this.TestOnApplicationThread(async () =>
			{
				// open file
				var filePath = this.GenerateSourceFile();
				session.OpenSourceFileCommand.Execute(new Session.SourceFileParam { FileName = filePath });
				Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), true, 1000), Is.True, "Cannot open source file.");
				Assert.That(await this.WaitForRenderingAsync(session), Is.True, "Unable to complete first rendering.");
				try
				{
					// start from no adjustment
					session.ResetFiltersCommand.TryExecute();
					Assert.That(session.ResetFiltersCommand.CanExecute(null), Is.False, "Filters should not be resettable without adjustment.");

					// set each parameter and reset all of them
					var parameters = new (string Name, Action<double> Set, Func<double> Get)[]
					{
						(nameof(Session.BrightnessAdjustment), it => session.BrightnessAdjustment = it, () => session.BrightnessAdjustment),
						(nameof(Session.ContrastAdjustment), it => session.ContrastAdjustment = it, () => session.ContrastAdjustment),
						(nameof(Session.HighlightAdjustment), it => session.HighlightAdjustment = it, () => session.HighlightAdjustment),
						(nameof(Session.ShadowAdjustment), it => session.ShadowAdjustment = it, () => session.ShadowAdjustment),
						(nameof(Session.RedColorAdjustment), it => session.RedColorAdjustment = it, () => session.RedColorAdjustment),
						(nameof(Session.GreenColorAdjustment), it => session.GreenColorAdjustment = it, () => session.GreenColorAdjustment),
						(nameof(Session.BlueColorAdjustment), it => session.BlueColorAdjustment = it, () => session.BlueColorAdjustment),
						(nameof(Session.SaturationAdjustment), it => session.SaturationAdjustment = it, () => session.SaturationAdjustment),
						(nameof(Session.VibranceAdjustment), it => session.VibranceAdjustment = it, () => session.VibranceAdjustment),
						(nameof(Session.TintAdjustment), it => session.TintAdjustment = it, () => session.TintAdjustment),
						(nameof(Session.WarmthAdjustment), it => session.WarmthAdjustment = it, () => session.WarmthAdjustment),
					};
					foreach (var (name, set, get) in parameters)
					{
						set(0.3);
						Assert.That(session.ResetFiltersCommand.CanExecute(null), Is.True, $"Filters should be resettable after adjusting {name}.");
						session.ResetFiltersCommand.Execute(null);
						Assert.That(get(), Is.EqualTo(0), $"{name} should be reset.");
						Assert.That(session.ResetFiltersCommand.CanExecute(null), Is.False, $"Filters should not be resettable after resetting {name}.");
					}

					// reset all parameters at once, together with the grayscale filter
					foreach (var (_, set, _) in parameters)
						set(-0.2);
					session.IsGrayscaleFilterEnabled = true;
					session.ResetFiltersCommand.Execute(null);
					foreach (var (name, _, get) in parameters)
						Assert.That(get(), Is.EqualTo(0), $"{name} should be reset together with the others.");
					Assert.That(session.IsGrayscaleFilterEnabled, Is.False, "Grayscale filter should be disabled.");

					// close file with an adjustment left
					session.BrightnessAdjustment = 0.3;
					Assert.That(session.ResetFiltersCommand.CanExecute(null), Is.True, "Filters should be resettable after adjusting.");
					session.ClearSourceCommand.Execute(null);
					Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), false, 1000), Is.True, "Cannot close source file.");
					Assert.That(session.ResetFiltersCommand.CanExecute(null), Is.False, "Filters should not be resettable without source.");
				}
				finally
				{
					// close file
					session.ClearSourceCommand.TryExecute();
					await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), false, 1000);
					session.BrightnessAdjustment = 0;
					await DeleteFileAsync(filePath);
				}
			});
		}


		/// <summary>
		/// Test for restoring the color space embedded in the source, which cannot be found by its name in the registry of color spaces.
		/// </summary>
		[Test]
		public void TestRestoringEmbeddedColorSpaceFromSavedState()
		{
			var session = this.session ?? throw new AssertionException("No instance for testing.");
			this.TestOnApplicationThread(async () =>
			{
				// generate PNG file with an ICC profile which matches no built-in color space
				var srgbMatrix = SKColorSpaceXyz.Srgb;
				var matrix = new SKColorSpaceXyz(
					srgbMatrix[0, 0] * 0.9f, srgbMatrix[1, 0], srgbMatrix[2, 0],
					srgbMatrix[0, 1], srgbMatrix[1, 1] * 0.95f, srgbMatrix[2, 1],
					srgbMatrix[0, 2], srgbMatrix[1, 2], srgbMatrix[2, 2] * 1.1f);
				var embeddedColorSpace = ColorSpace.FromMatrixToXyz(ColorSpaceSource.Embedded, "Embedded Test Color Space", matrix, SKColorSpaceTransferFn.Srgb, null);
				Assert.That(ColorSpace.TryGetBuiltInColorSpace(embeddedColorSpace, out _), Is.False, "Color space to embed should match no built-in color space.");
				string fileName;
				using (var stream = this.CreateCacheFile())
					fileName = Path.Combine(Path.GetDirectoryName(stream.Name).AsNonNull(), "embedded_color_space.png");
				using (var bitmapBuffer = new BitmapBuffer(BitmapFormat.Bgra32, ColorSpace.Default, 64, 48))
				{
					ImageEncoders.TryGetEncoderByFormat(FileFormats.Png, out var encoder);
					await encoder.AsNonNull().EncodeAsync(bitmapBuffer, new CarinaStudio.IO.FileStreamProvider(fileName), new ImageEncodingOptions { ColorSpace = embeddedColorSpace }, CancellationToken.None);
				}

				// open source
				session.OpenSourceFileCommand.Execute(new Session.SourceFileParam { FileName = fileName });
				Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), true, 1000), Is.True, "Cannot open source file.");
				Assert.That(session.ColorSpace.IsEmbedded, Is.True, "Color space embedded in the source should be selected.");
				var colorSpace = session.ColorSpace;

				// restore the source into a new session
				var savedState = await session.SaveStateForDuplicationAsync();
				using var restoredSession = new Session(this.Application, null);
				await restoredSession.RestoreState(savedState);
				Assert.That(restoredSession.IsSourceOpened, Is.True, "Cannot restore source file.");
				Assert.That(restoredSession.ColorSpace.IsEmbedded, Is.True, "Color space embedded in the source should be restored.");
				Assert.That(restoredSession.ColorSpace, Is.EqualTo(colorSpace), "Restored color space should be the one embedded in the source.");
			});
		}


		/// <summary>
		/// Test for telling a source restored from saved state apart from a source opened by user.
		/// </summary>
		[Test]
		public void TestRestoringSourceFromSavedState()
		{
			var session = this.session ?? throw new AssertionException("No instance for testing.");
			this.TestOnApplicationThread(async () =>
			{
				// open source by user
				var fileName = await this.GenerateImageFileAsync("restored_source.png", FileFormats.Png, 64, 48);
				session.OpenSourceFileCommand.Execute(new Session.SourceFileParam { FileName = fileName });
				Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), true, 1000), Is.True, "Cannot open source file.");
				Assert.That(session.IsSourceRestoredFromSavedState, Is.False, "Source opened by user should not be treated as restored.");

				// restore the source into a new session
				var savedState = await session.SaveStateForDuplicationAsync();
				using (var restoredSession = new Session(this.Application, savedState))
				{
					Assert.That(await this.WaitForPropertyAsync(restoredSession, nameof(Session.IsSourceOpened), true, 1000), Is.True, "Cannot restore source file.");
					Assert.That(restoredSession.IsSourceRestoredFromSavedState, Is.True, "Source restored from saved state should be treated as restored.");

					// clear the restored source
					restoredSession.ClearSourceCommand.Execute(null);
					Assert.That(await this.WaitForPropertyAsync(restoredSession, nameof(Session.IsSourceOpened), false, 1000), Is.True, "Cannot clear source.");
					Assert.That(restoredSession.IsSourceRestoredFromSavedState, Is.False, "Clearing source should reset the state.");
				}

				// restore the source into the same session, then open another source by user
				await session.RestoreState(savedState);
				Assert.That(session.IsSourceOpened, Is.True, "Cannot restore source file into the same session.");
				Assert.That(session.IsSourceRestoredFromSavedState, Is.True, "Source restored into the same session should be treated as restored.");
				session.OpenSourceFileCommand.Execute(new Session.SourceFileParam { FileName = await this.GenerateImageFileAsync("restored_source_2.png", FileFormats.Png, 64, 48) });
				Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.IsSourceRestoredFromSavedState), false, 1000), Is.True, "Opening another source by user should reset the state.");
				Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), true, 1000), Is.True, "Cannot open another source file.");
				Assert.That(session.IsSourceRestoredFromSavedState, Is.False, "Source opened by user after restoring should not be treated as restored.");

				// restore a frame sequence
				var frameFilePaths = new string[]
				{
					await this.GenerateImageFileAsync("restored_frame_1.png", FileFormats.Png, 64, 48),
					await this.GenerateImageFileAsync("restored_frame_2.png", FileFormats.Png, 64, 48),
				};
				session.OpenSourceFilesCommand.Execute(new Session.SourceFilesParam { FileNames = frameFilePaths });
				Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.FrameCount), 2L, 1000), Is.True, "Cannot open files as frame sequence.");
				Assert.That(session.IsSourceRestoredFromSavedState, Is.False, "Frame sequence opened by user should not be treated as restored.");
				savedState = await session.SaveStateForDuplicationAsync();
				using (var restoredSession = new Session(this.Application, savedState))
				{
					Assert.That(await this.WaitForPropertyAsync(restoredSession, nameof(Session.IsSourceOpened), true, 1000), Is.True, "Cannot restore frame sequence.");
					Assert.That(restoredSession.IsSourceRestoredFromSavedState, Is.True, "Frame sequence restored from saved state should be treated as restored.");
				}
			});
		}


		/// <summary>
		/// Test for taking the smallest step of each filter parameter as an adjustment which can be reset and is kept in the saved state.
		/// </summary>
		[Test]
		public void TestSmallestFilterParamValues()
		{
			var session = this.session ?? throw new AssertionException("No instance for testing.");
			this.TestOnApplicationThread(async () =>
			{
				// save the state of session as a JSON string
				static string SaveState(Session session)
				{
					using var stream = new MemoryStream();
					using (var writer = new Utf8JsonWriter(stream))
						session.SaveState(writer);
					return Encoding.UTF8.GetString(stream.ToArray());
				}

				// open file
				var filePath = this.GenerateSourceFile();
				session.OpenSourceFileCommand.Execute(new Session.SourceFileParam { FileName = filePath });
				Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), true, 1000), Is.True, "Cannot open source file.");
				Assert.That(await this.WaitForRenderingAsync(session), Is.True, "Unable to complete first rendering.");
				try
				{
					// set each parameter to its smallest step and reset it
					var parameters = new (string Name, Action<double> Set, Func<double> Get, Func<bool> Has, ICommand Reset)[]
					{
						(nameof(Session.BrightnessAdjustment), it => session.BrightnessAdjustment = it, () => session.BrightnessAdjustment, () => session.HasBrightnessAdjustment, session.ResetBrightnessAdjustmentCommand),
						(nameof(Session.ContrastAdjustment), it => session.ContrastAdjustment = it, () => session.ContrastAdjustment, () => session.HasContrastAdjustment, session.ResetContrastAdjustmentCommand),
						(nameof(Session.HighlightAdjustment), it => session.HighlightAdjustment = it, () => session.HighlightAdjustment, () => session.HasHighlightAdjustment, session.ResetHighlightAdjustmentCommand),
						(nameof(Session.ShadowAdjustment), it => session.ShadowAdjustment = it, () => session.ShadowAdjustment, () => session.HasShadowAdjustment, session.ResetShadowAdjustmentCommand),
						(nameof(Session.RedColorAdjustment), it => session.RedColorAdjustment = it, () => session.RedColorAdjustment, () => session.HasColorAdjustment, session.ResetColorAdjustmentCommand),
						(nameof(Session.GreenColorAdjustment), it => session.GreenColorAdjustment = it, () => session.GreenColorAdjustment, () => session.HasColorAdjustment, session.ResetColorAdjustmentCommand),
						(nameof(Session.BlueColorAdjustment), it => session.BlueColorAdjustment = it, () => session.BlueColorAdjustment, () => session.HasColorAdjustment, session.ResetColorAdjustmentCommand),
						(nameof(Session.SaturationAdjustment), it => session.SaturationAdjustment = it, () => session.SaturationAdjustment, () => session.HasSaturationAdjustment, session.ResetSaturationAdjustmentCommand),
						(nameof(Session.VibranceAdjustment), it => session.VibranceAdjustment = it, () => session.VibranceAdjustment, () => session.HasVibranceAdjustment, session.ResetVibranceAdjustmentCommand),
						(nameof(Session.TintAdjustment), it => session.TintAdjustment = it, () => session.TintAdjustment, () => session.HasTintAdjustment, session.ResetTintAdjustmentCommand),
						(nameof(Session.WarmthAdjustment), it => session.WarmthAdjustment = it, () => session.WarmthAdjustment, () => session.HasWarmthAdjustment, session.ResetWarmthAdjustmentCommand),
					};
					foreach (var (name, set, get, has, reset) in parameters)
					{
						foreach (var value in new[] { 0.01, -0.01 })
						{
							set(value);
							Assert.That(has(), Is.True, $"{name} of {value} should be reported as adjusted.");
							Assert.That(reset.CanExecute(null), Is.True, $"{name} of {value} should be resettable.");
							Assert.That(SaveState(session), Does.Contain($"\"{name}\""), $"{name} of {value} should be written to the saved state.");
							reset.Execute(null);
							Assert.That(get(), Is.EqualTo(0), $"{name} of {value} should be reset.");
							Assert.That(has(), Is.False, $"{name} should not be reported as adjusted after resetting.");
						}
					}

					// restore all parameters from the saved state
					foreach (var (_, set, _, _, _) in parameters)
						set(0.01);
					var savedState = SaveState(session);
					foreach (var (_, set, _, _, _) in parameters)
						set(0);
					using (var document = JsonDocument.Parse(savedState))
						await session.RestoreState(document.RootElement);
					foreach (var (name, _, get, _, _) in parameters)
						Assert.That(get(), Is.EqualTo(0.01), $"{name} should be restored from the saved state.");
				}
				finally
				{
					// reset filters and close file
					session.ResetFiltersCommand.TryExecute();
					session.ClearSourceCommand.Execute(null);
					await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), false, 1000);
					await DeleteFileAsync(filePath);
				}
			});
		}


		/// <summary>
		/// Test for showing and analyzing only the region of source image left by its insets, without rendering the image again.
		/// </summary>
		[Test]
		public void TestSourceInsets()
		{
			var session = this.session ?? throw new AssertionException("No instance for testing.");
			this.TestOnApplicationThread(async () =>
			{
				// open file and render it by a format of single plane
				var filePath = this.GenerateSourceFile();
				session.OpenSourceFileCommand.Execute(new Session.SourceFileParam { FileName = filePath });
				Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), true, 1000), Is.True, "Cannot open source file.");
				Assert.That(await this.WaitForRenderingAsync(session), Is.True, "Unable to complete first rendering.");
				ImageRenderers.TryFindByFormatName("L8", out var l8Renderer);
				session.ImageRenderer = l8Renderer.AsNonNull();
				session.ImageWidth = 64;
				session.ImageHeight = 48;
				Assert.That(await WaitForRenderedImageSizeAsync(session, 64, 48), Is.True, "Whole image should be shown without insets.");

				// take in the edges, only the region left is shown and analyzed
				session.SourceInsets = new PixelInsets(4, 3, 10, 5);
				Assert.That(await WaitForRenderedImageSizeAsync(session, 50, 40), Is.True, "Only the region left by insets should be shown.");
				Assert.That(await WaitForHistogramsPixelCountAsync(session, 50 * 40), Is.True, "Only the region left by insets should be analyzed.");
				Assert.That((session.SourceInsetsLeft, session.SourceInsetsTop, session.SourceInsetsRight, session.SourceInsetsBottom), Is.EqualTo((4, 3, 10, 5)), "Edges of insets should be reported.");

				// change an edge of insets
				session.SourceInsetsLeft = 6;
				Assert.That(session.SourceInsets, Is.EqualTo(new PixelInsets(6, 3, 10, 5)), "Changing an edge should change the insets.");
				Assert.That(await WaitForRenderedImageSizeAsync(session, 48, 40), Is.True, "Region left by the changed insets should be shown.");

				// insets which leave nothing or extend the image fail rendering, which recovers after the insets become valid again
				foreach (var invalidInsets in new[] { new PixelInsets(64, 0, 0, 0), new PixelInsets(0, 0, 0, 48), new PixelInsets(-1, 0, 0, 0) })
				{
					session.SourceInsets = invalidInsets;
					Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.HasRenderingError), true, 5000), Is.True, $"Rendering should fail with insets {invalidInsets}.");
					session.SourceInsets = PixelInsets.Empty;
					Assert.That(await WaitForRenderedImageSizeAsync(session, 64, 48), Is.True, $"Rendering should recover after insets {invalidInsets}.");
					Assert.That(session.HasRenderingError, Is.False);
				}

				// insets are applied to the image of multiple planes in the same way
				ImageRenderers.TryFindByFormatName("NV12", out var nv12Renderer);
				session.ImageRenderer = nv12Renderer.AsNonNull();
				session.SourceInsets = new PixelInsets(4, 2, 4, 2);
				Assert.That(await WaitForRenderedImageSizeAsync(session, 56, 44), Is.True, "Only the region left by insets should be shown for format of multiple planes.");

				// insets are reset after closing the file
				session.ClearSourceCommand.Execute(null);
				Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), false, 1000), Is.True, "Cannot close source file.");
				Assert.That(session.SourceInsets.IsEmpty, Is.True, "Insets should be reset after closing source file.");
				await DeleteFileAsync(filePath);
			});

			// wait for the histograms of the given number of pixels
			static async Task<bool> WaitForHistogramsPixelCountAsync(Session session, int pixelCount)
			{
				for (var i = 0; i < 200; ++i)
				{
					if (session.Histograms?.EffectivePixelCount == pixelCount)
						return true;
					await Task.Delay(50);
				}
				return false;
			}

			// wait for the rendered image of the given size to be shown
			static async Task<bool> WaitForRenderedImageSizeAsync(Session session, int width, int height)
			{
				for (var i = 0; i < 200; ++i)
				{
					if (session.RenderedImage is { } image && image.PixelSize.Width == width && image.PixelSize.Height == height && !session.IsRenderingImage)
						return true;
					await Task.Delay(50);
				}
				return false;
			}
		}


		/// <summary>
		/// Test for showing the region of each frame of frame sequence according to the insets and dimensions of the frame itself.
		/// </summary>
		[Test]
		public void TestSourceInsetsOfFrameSequence()
		{
			var session = this.session ?? throw new AssertionException("No instance for testing.");
			this.TestOnApplicationThread(async () =>
			{
				// generate frames with different file formats and dimensions
				var frameFilePaths = new string[]
				{
					await this.GenerateImageFileAsync("insets_1.png", FileFormats.Png, 64, 48),
					await this.GenerateImageFileAsync("insets_2.jpg", FileFormats.Jpeg, 32, 24),
				};

				// open files as frame sequence
				session.OpenSourceFilesCommand.Execute(new Session.SourceFilesParam { FileNames = frameFilePaths });
				Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), true, 1000), Is.True, "Cannot open files as frame sequence.");
				Assert.That(await this.WaitForRenderingAsync(session), Is.True, "Unable to complete rendering of the 1st frame.");
				Assert.That(session.HasRenderingError, Is.False, "Unable to render the 1st frame.");

				// take in the edges of the 1st frame, which leave a region larger than the 2nd frame
				session.SourceInsets = new PixelInsets(4, 3, 10, 5);
				Assert.That(await WaitForRenderedImageSizeAsync(session, 50, 40), Is.True, "Only the region left by insets should be shown for the 1st frame.");

				// move to the frame with another file format, its own profile decides the insets and dimensions
				session.FrameNumber = 2;
				Assert.That(await WaitForRenderedImageSizeAsync(session, 32, 24), Is.True, "Whole image of the 2nd frame should be shown.");
				Assert.That(session.HasRenderingError, Is.False, "Unable to render the 2nd frame.");
				Assert.That(session.SourceInsets.IsEmpty, Is.True, "Insets should be selected by file format of the 2nd frame.");
				session.SelectRenderedImagePixel(31, 23);
				Assert.That(session.HasSelectedRenderedImagePixel, Is.True, "Pixel of the 2nd frame should be selectable.");
				session.SelectRenderedImagePixel(-1, -1);

				// move back to the 1st frame
				session.FrameNumber = 1;
				Assert.That(await WaitForRenderedImageSizeAsync(session, 64, 48), Is.True, "Whole image of the 1st frame should be shown again.");
				Assert.That(session.HasRenderingError, Is.False, "Unable to render the 1st frame again.");
				session.SelectRenderedImagePixel(63, 47);
				Assert.That(session.HasSelectedRenderedImagePixel, Is.True, "Pixel of the 1st frame should be selectable.");
				session.SelectRenderedImagePixel(-1, -1);

				// close files
				session.ClearSourceCommand.Execute(null);
				Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), false, 1000), Is.True, "Cannot close frame sequence.");
			});

			// wait for the rendered image of the given size to be shown
			static async Task<bool> WaitForRenderedImageSizeAsync(Session session, int width, int height)
			{
				for (var i = 0; i < 200; ++i)
				{
					if (session.RenderedImage is { } image && image.PixelSize.Width == width && image.PixelSize.Height == height && !session.IsRenderingImage)
						return true;
					await Task.Delay(50);
				}
				return false;
			}
		}


		/// <summary>
		/// Test for reporting the tone curve defined by current profile, and for keeping whether it is applied or not in the saved state.
		/// </summary>
		[Test]
		public void TestToneCurveOfProfile()
		{
			var session = this.session ?? throw new AssertionException("No instance for testing.");
			this.TestOnApplicationThread(async () =>
			{
				// save the state of session as a JSON string
				static string SaveState(Session session)
				{
					using var stream = new MemoryStream();
					using (var writer = new Utf8JsonWriter(stream))
						session.SaveState(writer);
					return Encoding.UTF8.GetString(stream.ToArray());
				}

				// open file, its format is unidentifiable so the default profile is kept
				var filePath = this.GenerateSourceFile();
				session.OpenSourceFileCommand.Execute(new Session.SourceFileParam { FileName = filePath });
				Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), true, 1000), Is.True, "Cannot open source file.");
				Assert.That(await this.WaitForRenderingAsync(session), Is.True, "Unable to complete first rendering.");
				try
				{
					// the default profile defines no tone curve
					Assert.That(session.HasToneCurve, Is.False, "Default profile should define no tone curve.");

					// the tone curve of the profile is reported only while the renderer renders a mosaic or colors of RGB
					ImageRenderers.TryFindByFormatName("Bayer_Pattern_16", out var renderer);
					ImageRenderers.TryFindByFormatName("RGB_161616", out var rgbRenderer);
					ImageRenderers.TryFindByFormatName("L8", out var luminanceRenderer);
					Assert.That(renderer, Is.Not.Null);
					Assert.That(rgbRenderer, Is.Not.Null);
					Assert.That(luminanceRenderer, Is.Not.Null);
					using var profile = new ImageRenderingProfile("Tone Curve", renderer.AsNonNull()).Setup(it =>
					{
						it.ToneCurve = new ToneCurve([ 0, 0.5, 1 ], [ 0, 0.75, 1 ]);
					});
					session.Profile = profile;
					Assert.That(session.HasToneCurve, Is.True, "Tone curve of the profile should be reported.");
					session.ImageRenderer = luminanceRenderer.AsNonNull();
					Assert.That(session.HasToneCurve, Is.False, "Tone curve should not be reported for the renderer which renders neither a mosaic nor colors of RGB.");
					session.ImageRenderer = rgbRenderer.AsNonNull();
					Assert.That(session.HasToneCurve, Is.True, "Tone curve should be reported for the renderer which renders colors of RGB.");
					session.ImageRenderer = renderer;
					Assert.That(session.HasToneCurve, Is.True, "Tone curve should be reported again for the renderer which renders a mosaic.");
					session.Profile = ImageRenderingProfile.Default;
					Assert.That(session.HasToneCurve, Is.False, "Tone curve should not be reported after selecting the profile which defines none.");

					// whether the tone curve is applied or not is kept in the saved state, it is written only when it is not applied
					Assert.That(session.ApplyToneCurve, Is.True, "Tone curve should be applied by default.");
					Assert.That(SaveState(session), Does.Not.Contain($"\"{nameof(Session.ApplyToneCurve)}\""), "Applying tone curve by default should not be written to the saved state.");
					session.ApplyToneCurve = false;
					var savedState = SaveState(session);
					Assert.That(savedState, Does.Contain($"\"{nameof(Session.ApplyToneCurve)}\""), "Not applying tone curve should be written to the saved state.");
					session.ApplyToneCurve = true;
					using (var document = JsonDocument.Parse(savedState))
						await session.RestoreState(document.RootElement);
					Assert.That(session.ApplyToneCurve, Is.False, "Not applying tone curve should be restored from the saved state.");
				}
				finally
				{
					// close file
					session.ApplyToneCurve = true;
					session.Profile = ImageRenderingProfile.Default;
					session.ClearSourceCommand.Execute(null);
					await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), false, 1000);
					await DeleteFileAsync(filePath);
				}
			});
		}


		/// <summary>
		/// Test for adjusting warmth and tint, keeping them in the saved state, and selecting them by auto color adjustment.
		/// </summary>
		[Test]
		public void TestWarmthAndTintAdjustment()
		{
			var session = this.session ?? throw new AssertionException("No instance for testing.");
			this.TestOnApplicationThread(async () =>
			{
				// save the state of session as a JSON string
				static string SaveState(Session session)
				{
					using var stream = new MemoryStream();
					using (var writer = new Utf8JsonWriter(stream))
						session.SaveState(writer);
					return Encoding.UTF8.GetString(stream.ToArray());
				}

				// open file
				var filePath = this.GenerateSourceFile();
				session.OpenSourceFileCommand.Execute(new Session.SourceFileParam { FileName = filePath });
				Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), true, 1000), Is.True, "Cannot open source file.");
				Assert.That(await this.WaitForRenderingAsync(session), Is.True, "Unable to complete first rendering.");
				try
				{
					// render in a format which has all colors with known dimensions, because neither the format left by other tests nor the name of file is suitable
					Assert.That(ImageRenderers.TryFindByFormatName("BGRA_8888", out var renderer), Is.True);
					session.ImageRenderer = renderer.AsNonNull();
					session.ImageWidth = 16;
					session.ImageHeight = 16;
					Assert.That(await this.WaitForRenderingAsync(session), Is.True, "Unable to complete rendering in the selected format.");

					// adjust warmth and tint, which are coerced to [-1.0, 1.0]
					Assert.That(session.HasWarmthAdjustment || session.HasTintAdjustment, Is.False, "Warmth and tint should not be adjusted by default.");
					Assert.That(SaveState(session), Does.Not.Contain($"\"{nameof(Session.WarmthAdjustment)}\"").And.Not.Contain($"\"{nameof(Session.TintAdjustment)}\""), "Warmth and tint which are not adjusted should not be written to the saved state.");
					session.WarmthAdjustment = 2;
					session.TintAdjustment = -0.4;
					Assert.That(session.WarmthAdjustment, Is.EqualTo(1), "Warmth should be coerced to the range.");
					Assert.That(session.HasWarmthAdjustment, Is.True, "Warmth should be reported as adjusted.");
					Assert.That(session.HasTintAdjustment, Is.True, "Tint should be reported as adjusted.");
					Assert.That(session.ResetWarmthAdjustmentCommand.CanExecute(null), Is.True, "Warmth should be resettable.");
					Assert.That(session.ResetTintAdjustmentCommand.CanExecute(null), Is.True, "Tint should be resettable.");
					Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.IsFilteringRenderedImageNeeded), true, 1000), Is.True, "Filtering should be needed after adjusting warmth and tint.");

					// keep warmth and tint in the saved state
					var savedState = SaveState(session);
					session.ResetWarmthAdjustmentCommand.Execute(null);
					session.ResetTintAdjustmentCommand.Execute(null);
					Assert.That(session.HasWarmthAdjustment || session.HasTintAdjustment, Is.False, "Warmth and tint should be reset.");
					using (var document = JsonDocument.Parse(savedState))
						await session.RestoreState(document.RootElement);
					Assert.That(session.WarmthAdjustment, Is.EqualTo(1), "Warmth should be restored from the saved state.");
					Assert.That(session.TintAdjustment, Is.EqualTo(-0.4), "Tint should be restored from the saved state.");
					Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), true, 5000), Is.True, "Cannot open source file after restoring state.");
					Assert.That(await this.WaitForPropertyAsync(session, nameof(Session.HasHistograms), true, 10000), Is.True, "Unable to complete rendering after restoring state.");

					// auto color adjustment selects warmth, tint and vibrance, and resets the RGB adjustment
					session.RedColorAdjustment = 0.5;
					session.VibranceAdjustment = -0.5;
					Assert.That(session.SelectColorAdjustmentCommand.CanExecute(null), Is.True, "Auto color adjustment should be available after rendering.");
					session.SelectColorAdjustmentCommand.Execute(null);
					Assert.That(session.RedColorAdjustment, Is.EqualTo(0), "RGB adjustment should be reset by auto color adjustment.");
					Assert.That(session.HasColorAdjustment, Is.False, "RGB adjustment should not be reported after auto color adjustment.");
					Assert.That(Math.Abs(session.WarmthAdjustment), Is.LessThanOrEqualTo(1), "Warmth selected by auto color adjustment should be in range.");
					Assert.That(Math.Abs(session.TintAdjustment), Is.LessThanOrEqualTo(1), "Tint selected by auto color adjustment should be in range.");
					Assert.That(session.VibranceAdjustment, Is.GreaterThanOrEqualTo(0).And.LessThanOrEqualTo(this.Application.Configuration.GetValueOrDefault(ConfigurationKeys.MaxAutoVibranceAdjustment)), "Vibrance selected by auto color adjustment should not be reduced, and should not exceed the maximum.");
				}
				finally
				{
					// close file
					session.WarmthAdjustment = 0;
					session.TintAdjustment = 0;
					session.VibranceAdjustment = 0;
					session.RedColorAdjustment = 0;
					session.ClearSourceCommand.Execute(null);
					await this.WaitForPropertyAsync(session, nameof(Session.IsSourceOpened), false, 1000);
					await DeleteFileAsync(filePath);
				}
			});
		}
	}
}
