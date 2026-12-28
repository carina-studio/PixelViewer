using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Carina.PixelViewer.Runtime.InteropServices;
using CarinaStudio;
using CarinaStudio.AppSuite;
using Microsoft.Extensions.Logging;
using SkiaSharp;
using System;
using System.Buffers;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Application = CarinaStudio.Application;

// ReSharper disable AccessToDisposedClosure

namespace Carina.PixelViewer.Media
{
	/// <summary>
	/// Data buffer of <see cref="IBitmap"/>.
	/// </summary>
	interface IBitmapBuffer : IShareableDisposable<IBitmapBuffer>, IMemoryOwner<byte>
	{
		/// <summary>
		/// Color space of bitmap.
		/// </summary>
		ColorSpace ColorSpace { get; }


		/// <summary>
		/// Format of bitmap.
		/// </summary>
		BitmapFormat Format { get; }


		/// <summary>
		/// Height of bitmap in pixels.
		/// </summary>
		int Height { get; }


		/// <summary>
		/// Check whether the internal buffer is shared with the given <see cref="IBitmapBuffer"/> or not.
		/// </summary>
		/// <param name="buffer"><see cref="IBitmapBuffer"/> to check.</param>
		/// <returns>True if the internal buffer is shared with <paramref name="buffer"/>.</returns>
		/// <remarks>True is also returned if <paramref name="buffer"/> is the same instance. None of the instances should be disposed before calling the method.</remarks>
		bool IsBufferSharedWith(IBitmapBuffer buffer);


		/// <summary>
		/// Bytes per row.
		/// </summary>
		int RowBytes { get; }


		/// <summary>
		/// Width of bitmap in pixels.
		/// </summary>
		int Width { get; }
	}


	/// <summary>
	/// Extensions for <see cref="IBitmapBuffer"/>.
	/// </summary>
	static class BitmapBufferExtensions
	{
		// Constants.
		const int ThumbnailSampleCount = 4;


		// Fields.
		static readonly ILogger? Logger = Application.CurrentOrNull?.LoggerFactory.CreateLogger(nameof(BitmapBufferExtensions));


		/// <summary>
		/// Expose a region of the bitmap as another <see cref="IBitmapBuffer"/> without copying its data.
		/// </summary>
		/// <param name="bitmapBuffer">Source <see cref="IBitmapBuffer"/>.</param>
		/// <param name="region">Region of bitmap.</param>
		/// <returns><see cref="IBitmapBuffer"/> of the region, which keeps the row stride of source, or a shared instance of source if the region covers the whole bitmap.</returns>
		/// <remarks>Use <see cref="Copy(IBitmapBuffer)"/> on the result to get the data of the region whose rows are packed without padding.</remarks>
		public static IBitmapBuffer Clip(this IBitmapBuffer bitmapBuffer, PixelRect region) =>
			region.X == 0 && region.Y == 0 && region.Width == bitmapBuffer.Width && region.Height == bitmapBuffer.Height
				? bitmapBuffer.Share()
				: new ClippedBitmapBuffer(bitmapBuffer, region);


		/// <summary>
		/// Convert format of <paramref name="bitmapBuffer"/> to <see cref="BitmapFormat.Bgra32"/>.
		/// </summary>
		/// <param name="bitmapBuffer">Source <see cref="IBitmapBuffer"/>.</param>
		/// <param name="resultBitmapBuffer"><see cref="IBitmapBuffer"/> to receive converted data.</param>
		/// <param name="cancellationToken">Cancellation token.</param>
		/// <returns>Task of conversion.</returns>
		public static async Task ConvertToBgra32Async(this IBitmapBuffer bitmapBuffer, IBitmapBuffer resultBitmapBuffer, CancellationToken cancellationToken)
        {
			// check parameters
			if (resultBitmapBuffer == bitmapBuffer)
				throw new ArgumentException("Cannot convert color space in same bitmap buffer.");
			if (!bitmapBuffer.ColorSpace.Equals(resultBitmapBuffer.ColorSpace))
				throw new ArgumentException("Cannot convert to bitmap with different color spaces.");
			if (resultBitmapBuffer.Format != BitmapFormat.Bgra32)
				throw new ArgumentException("Format of result bitmap buffer is not Bgra32.");
			if (bitmapBuffer.Width != resultBitmapBuffer.Width || bitmapBuffer.Height != resultBitmapBuffer.Height)
				throw new ArgumentException("Cannot convert to bitmap with different dimensions.");

			// convert
			using var sharedBitmapBuffer = bitmapBuffer.Share();
			using var sharedResultBitmapBuffer = resultBitmapBuffer.Share();
			await Task.Run(() =>
			{
				unsafe
				{
					// copy directly
					if (sharedBitmapBuffer.Format == BitmapFormat.Bgra32)
					{
						sharedBitmapBuffer.CopyTo(sharedResultBitmapBuffer);
						return;
					}

					// convert to BGRA32
					var width = sharedBitmapBuffer.Width;
					var srcRowStride = sharedBitmapBuffer.RowBytes;
					var destRowStride = sharedResultBitmapBuffer.RowBytes;
					var stopWatch = IAppSuiteApplication.CurrentOrNull?.IsDebugMode == true
						? new Stopwatch().Also(it => it.Start())
						: null;
					sharedBitmapBuffer.Memory.Pin(srcBaseAddr =>
					{
						sharedResultBitmapBuffer.Memory.Pin(destBaseAddr =>
						{
							switch (sharedBitmapBuffer.Format)
							{
								case BitmapFormat.Bgra64:
									{
										var unpackFunc = ImageProcessing.SelectBgra64Unpacking();
										var packFunc = ImageProcessing.SelectBgra32Packing();
										ImageProcessing.ParallelFor(0, sharedBitmapBuffer.Height, (y) =>
										{
											var b = (ushort)0;
											var g = (ushort)0;
											var r = (ushort)0;
											var a = (ushort)0;
											var srcPixelPtr = (ulong*)((byte*)srcBaseAddr + (y * srcRowStride));
											var destPixelPtr = (uint*)((byte*)destBaseAddr + (y * destRowStride));
											for (var x = width; x > 0; --x, ++srcPixelPtr, ++destPixelPtr)
											{
												unpackFunc(*srcPixelPtr, &b, &g, &r, &a);
												*destPixelPtr = packFunc((byte)(b >> 8), (byte)(g >> 8), (byte)(r >> 8), (byte)(a >> 8));
											}
										});
									}
									break;
							}
						});
					});
					if (cancellationToken.IsCancellationRequested)
						throw new TaskCanceledException();
					if (stopWatch != null)
					{
						stopWatch.Stop();
						Logger?.LogTrace("Take {duration} ms to convert format of {width}x{height} bitmap buffer from {format} to Bgra32", stopWatch.ElapsedMilliseconds, width, sharedBitmapBuffer.Height, sharedBitmapBuffer.Format);
					}
				}
			}, cancellationToken);
		}


		/// <summary>
		/// Convert color space of <paramref name="bitmapBuffer"/> to <paramref name="colorSpace"/>.
		/// </summary>
		/// <param name="bitmapBuffer">Source <see cref="IBitmapBuffer"/>.</param>
		/// <param name="colorSpace">Color space to convert to.</param>
		/// <param name="useLinearSourceColorSpace">True to treat colors of source as linear colors.</param>
		/// <param name="useLinearTargetColorSpace">True to get linear colors as result.</param>
		/// <param name="cancellationToken">Cancellation token.</param>
		/// <returns>Task of conversion. The result is a new <see cref="IBitmapBuffer"/>, or a shared instance of source if conversion is not needed.</returns>
		public static async Task<IBitmapBuffer> ConvertToColorSpaceAsync(this IBitmapBuffer bitmapBuffer, ColorSpace colorSpace, bool useLinearSourceColorSpace, bool useLinearTargetColorSpace, CancellationToken cancellationToken)
		{
			// use the bitmap directly
			if (!bitmapBuffer.ColorSpace.IsConversionNeeded(colorSpace, useLinearSourceColorSpace, useLinearTargetColorSpace))
				return bitmapBuffer.Share();

			// convert
			var resultBitmapBuffer = new BitmapBuffer(bitmapBuffer.Format, colorSpace, bitmapBuffer.Width, bitmapBuffer.Height);
			try
			{
				await bitmapBuffer.ConvertToColorSpaceAsync(resultBitmapBuffer, useLinearSourceColorSpace, useLinearTargetColorSpace, cancellationToken);
				return resultBitmapBuffer;
			}
			catch
			{
				resultBitmapBuffer.Dispose();
				throw;
			}
		}


		/// <summary>
		/// Convert color space of <paramref name="bitmapBuffer"/> to the color space of <paramref name="resultBitmapBuffer"/>.
		/// </summary>
		/// <param name="bitmapBuffer">Source <see cref="IBitmapBuffer"/>.</param>
		/// <param name="resultBitmapBuffer"><see cref="IBitmapBuffer"/> to receive converted data.</param>
		/// <param name="useLinearSourceColorSpace">Whether color space of <paramref name="bitmapBuffer"/> should be treat as linear color space or not.</param>
		/// <param name="useLinearTargetColorSpace">Whether color space of <paramref name="resultBitmapBuffer"/> should be treat as linear color space or not.</param>
		/// <param name="cancellationToken">Cancellation token.</param>
		/// <returns>Task of conversion.</returns>
		public static async Task ConvertToColorSpaceAsync(this IBitmapBuffer bitmapBuffer, IBitmapBuffer resultBitmapBuffer, bool useLinearSourceColorSpace, bool useLinearTargetColorSpace, CancellationToken cancellationToken)
		{
			// check parameters
			if (resultBitmapBuffer == bitmapBuffer)
				throw new ArgumentException("Cannot convert color space in same bitmap buffer.");
			if (bitmapBuffer.Format != resultBitmapBuffer.Format)
				throw new ArgumentException("Cannot convert to bitmap with different formats.");
			if (bitmapBuffer.Width != resultBitmapBuffer.Width || bitmapBuffer.Height != resultBitmapBuffer.Height)
				throw new ArgumentException("Cannot convert to bitmap with different dimensions.");
			
			// copy directly if conversion is not needed
			if (!bitmapBuffer.ColorSpace.IsConversionNeeded(resultBitmapBuffer.ColorSpace, useLinearSourceColorSpace, useLinearTargetColorSpace))
			{
				await Task.Run(() => CopyTo(bitmapBuffer, resultBitmapBuffer), cancellationToken);
				return;
			}

			// convert
			using var sharedBitmapBuffer = bitmapBuffer.Share();
			using var sharedResultBitmapBuffer = resultBitmapBuffer.Share();
			await Task.Run(() =>
			{
				unsafe
				{
					// select color space converter
					var srcColorSpace = sharedBitmapBuffer.ColorSpace;
					var targetColorSpace = resultBitmapBuffer.ColorSpace;
					var converter = srcColorSpace.CreateConverter(targetColorSpace, useLinearSourceColorSpace, useLinearTargetColorSpace);

					// convert to target color space
					var width = sharedBitmapBuffer.Width;
					var srcRowStride = sharedBitmapBuffer.RowBytes;
					var destRowStride = sharedResultBitmapBuffer.RowBytes;
					var stopWatch = IAppSuiteApplication.CurrentOrNull?.IsDebugMode == true
						? new Stopwatch().Also(it => it.Start())
						: null;
					sharedBitmapBuffer.Memory.Pin(srcBaseAddr =>
					{
						sharedResultBitmapBuffer.Memory.Pin(destBaseAddr =>
						{
							switch (sharedBitmapBuffer.Format)
							{
								case BitmapFormat.Bgra32:
									{
										var unpackFunc = ImageProcessing.SelectBgra32Unpacking();
										var packFunc = ImageProcessing.SelectBgra32Packing();
										ImageProcessing.ParallelFor(0, sharedBitmapBuffer.Height, (y) =>
										{
											var b = (byte)0;
											var g = (byte)0;
											var r = (byte)0;
											var a = (byte)0;
											var srcPixelPtr = (uint*)((byte*)srcBaseAddr + (y * srcRowStride));
											var destPixelPtr = (uint*)((byte*)destBaseAddr + (y * destRowStride));
											for (var x = width; x > 0; --x, ++srcPixelPtr, ++destPixelPtr)
											{
												unpackFunc(*srcPixelPtr, &b, &g, &r, &a);
												(r, g, b) = converter.Convert(r, g, b);
												*destPixelPtr = packFunc(b, g, r, a);
											}
										});
									}
									break;
								case BitmapFormat.Bgra64:
									{
										var unpackFunc = ImageProcessing.SelectBgra64Unpacking();
										var packFunc = ImageProcessing.SelectBgra64Packing();
										ImageProcessing.ParallelFor(0, sharedBitmapBuffer.Height, (y) =>
										{
											var b = (ushort)0;
											var g = (ushort)0;
											var r = (ushort)0;
											var a = (ushort)0;
											var srcPixelPtr = (ulong*)((byte*)srcBaseAddr + (y * srcRowStride));
											var destPixelPtr = (ulong*)((byte*)destBaseAddr + (y * destRowStride));
											for (var x = width; x > 0; --x, ++srcPixelPtr, ++destPixelPtr)
											{
												unpackFunc(*srcPixelPtr, &b, &g, &r, &a);
												(r, g, b) = converter.Convert(r, g, b);
												*destPixelPtr = packFunc(b, g, r, a);
											}
										});
									}
									break;
							}
						});
					});
					if (cancellationToken.IsCancellationRequested)
						throw new TaskCanceledException();
					if (stopWatch != null)
					{
						stopWatch.Stop();
						Logger?.LogTrace("Take {duration} ms to convert color space of {width}x{height} bitmap buffer from {srcColorSpace} to {targetColorSpace}", stopWatch.ElapsedMilliseconds, width, sharedBitmapBuffer.Height, srcColorSpace, targetColorSpace);
					}
				}
			}, cancellationToken);
		}


		/// <summary>
		/// Copy data as new bitmap buffer.
		/// </summary>
		/// <param name="source">Source <see cref="IBitmapBuffer"/>.</param>
		/// <returns><see cref="IBitmapBuffer"/> with copied data.</returns>
		public static IBitmapBuffer Copy(this IBitmapBuffer source) => new BitmapBuffer(source.Format, source.ColorSpace, source.Width, source.Height).Also(source.CopyTo);


		/// <summary>
		/// Copy data to given bitmap buffer.
		/// </summary>
		/// <param name="source">Source <see cref="IBitmapBuffer"/>.</param>
		/// <param name="dest">Destination <see cref="IBitmapBuffer"/>.</param>
		public static unsafe void CopyTo(this IBitmapBuffer source, IBitmapBuffer dest)
		{
			if (source.IsBufferSharedWith(dest))
				return;
			if (source.Format != dest.Format)
				throw new ArgumentException("Cannot copy to bitmap with different formats.");
			if (!source.ColorSpace.Equals(dest.ColorSpace))
				throw new ArgumentException("Cannot copy to bitmap with different color spaces.");
			if (source.Width != dest.Width || source.Height != dest.Height)
				throw new ArgumentException("Cannot copy to bitmap with different dimensions.");
			source.Memory.Pin(sourceBaseAddr =>
			{
				dest.Memory.Pin(destBaseAddr =>
				{
					var sourceRowStride = source.RowBytes;
					var destRowStride = dest.RowBytes;
					if (sourceRowStride == destRowStride)
						Marshal.Copy((void*)sourceBaseAddr, (void*)destBaseAddr, sourceRowStride * source.Height);
					else
					{
						var sourceRowPtr = (byte*)sourceBaseAddr;
						var destRowPtr = (byte*)destBaseAddr;
						var minRowStride = Math.Min(sourceRowStride, destRowStride);
						for (var y = source.Height; y > 0; --y, sourceRowPtr += sourceRowStride, destRowPtr += destRowStride)
							Marshal.Copy(sourceRowPtr, destRowPtr, minRowStride);
					}
				});
			});
		}


		// Copy bitmap data with same format and size including rotated size.
		static unsafe void CopyTo(IntPtr srcBaseAddress, BitmapFormat format, int width, int height, int srcRowStride, IntPtr destBaseAddress, int destRowStride, int orientation, CancellationToken cancellationToken)
		{
			switch (format)
			{
				case BitmapFormat.Bgra32:
					switch (orientation)
					{
						case 0:
							var minRowStride = Math.Min(srcRowStride, destRowStride);
							ImageProcessing.ParallelFor(0, height, (y) =>
							{
								if (cancellationToken.IsCancellationRequested)
									throw new TaskCanceledException();
								var srcRowPtr = ((byte*)srcBaseAddress + (y * srcRowStride));
								var destRowPtr = ((byte*)destBaseAddress + (y * destRowStride));
								Marshal.Copy(srcRowPtr, destRowPtr, minRowStride);
							});
							break;
						case 90:
							ImageProcessing.ParallelFor(0, height, (y) =>
							{
								if (cancellationToken.IsCancellationRequested)
									throw new TaskCanceledException();
								var srcPixelPtr = (uint*)((byte*)srcBaseAddress + (y * srcRowStride));
								var destPixelPtr = ((byte*)destBaseAddress + ((height - y - 1) * sizeof(uint)));
								for (var x = width; x > 0; --x, ++srcPixelPtr, destPixelPtr += destRowStride)
									*(uint*)destPixelPtr = *srcPixelPtr;
							});
							break;
						case 180:
							ImageProcessing.ParallelFor(0, height, (y) =>
							{
								if (cancellationToken.IsCancellationRequested)
									throw new TaskCanceledException();
								var srcPixelPtr = (uint*)((byte*)srcBaseAddress + (y * srcRowStride));
								var destPixelPtr = (uint*)((byte*)destBaseAddress + ((height - y - 1) * destRowStride) + ((width - 1) * sizeof(uint)));
								for (var x = width; x > 0; --x, ++srcPixelPtr, --destPixelPtr)
									*destPixelPtr = *srcPixelPtr;
							});
							break;
						case 270:
							ImageProcessing.ParallelFor(0, height, (y) =>
							{
								if (cancellationToken.IsCancellationRequested)
									throw new TaskCanceledException();
								var srcPixelPtr = (uint*)((byte*)srcBaseAddress + (y * srcRowStride));
								var destPixelPtr = ((byte*)destBaseAddress + ((width - 1) * destRowStride) + (y * sizeof(uint)));
								for (var x = width; x > 0; --x, ++srcPixelPtr, destPixelPtr -= destRowStride)
									*(uint*)destPixelPtr = *srcPixelPtr;
							});
							break;
						default:
							throw new ArgumentException();
					}
					break;

				case BitmapFormat.Bgra64:
					switch (orientation)
					{
						case 0:
							var minRowStride = Math.Min(srcRowStride, destRowStride);
							ImageProcessing.ParallelFor(0, height, (y) =>
							{
								if (cancellationToken.IsCancellationRequested)
									throw new TaskCanceledException();
								var srcRowPtr = ((byte*)srcBaseAddress + (y * srcRowStride));
								var destRowPtr = ((byte*)destBaseAddress + (y * destRowStride));
								Marshal.Copy(srcRowPtr, destRowPtr, minRowStride);
							});
							break;
						case 90:
							ImageProcessing.ParallelFor(0, height, (y) =>
							{
								if (cancellationToken.IsCancellationRequested)
									throw new TaskCanceledException();
								var srcPixelPtr = (ulong*)((byte*)srcBaseAddress + (y * srcRowStride));
								var destPixelPtr = ((byte*)destBaseAddress + ((height - y - 1) * sizeof(ulong)));
								for (var x = width; x > 0; --x, ++srcPixelPtr, destPixelPtr += destRowStride)
									*(ulong*)destPixelPtr = *srcPixelPtr;
							});
							break;
						case 180:
							ImageProcessing.ParallelFor(0, height, (y) =>
							{
								if (cancellationToken.IsCancellationRequested)
									throw new TaskCanceledException();
								var srcPixelPtr = (ulong*)((byte*)srcBaseAddress + (y * srcRowStride));
								var destPixelPtr = (ulong*)((byte*)destBaseAddress + ((height - y - 1) * destRowStride) + ((width - 1) * sizeof(ulong)));
								for (var x = width; x > 0; --x, ++srcPixelPtr, --destPixelPtr)
									*destPixelPtr = *srcPixelPtr;
							});
							break;
						case 270:
							ImageProcessing.ParallelFor(0, height, (y) =>
							{
								if (cancellationToken.IsCancellationRequested)
									throw new TaskCanceledException();
								var srcPixelPtr = (ulong*)((byte*)srcBaseAddress + (y * srcRowStride));
								var destPixelPtr = ((byte*)destBaseAddress + ((width - 1) * destRowStride) + (y * sizeof(ulong)));
								for (var x = width; x > 0; --x, ++srcPixelPtr, destPixelPtr -= destRowStride)
									*(ulong*)destPixelPtr = *srcPixelPtr;
							});
							break;
						default:
							throw new ArgumentException();
					}
					break;

				default:
					throw new NotSupportedException();
			}
		}


		/// <summary>
		/// Copy data to given <see cref="WriteableBitmap"/>.
		/// </summary>
		/// <param name="bitmapBuffer"><see cref="IBitmapBuffer"/>.</param>
		/// <param name="bitmap"><see cref="WriteableBitmap"/>.</param>
		/// <param name="cancellationToken">Cancellation token.</param>
		/// <returns>Task of copying data.</returns>
		public static async Task CopyToAvaloniaBitmapAsync(this IBitmapBuffer bitmapBuffer, WriteableBitmap bitmap, CancellationToken cancellationToken = default)
		{
			// check size
			if (bitmapBuffer.Width != bitmap.PixelSize.Width || bitmapBuffer.Height != bitmap.PixelSize.Height)
				throw new ArgumentException("Size of bitmaps are different.");

			// copy
			using var destBitmapBuffer = bitmap.Lock();
			using var srcBitmapBuffer = bitmapBuffer.Share();
			await Task.Run(() =>
			{
				srcBitmapBuffer.Memory.Pin(srcBaseAddress =>
				{
					var bitmapFormat = bitmap.Format.GetValueOrDefault();
					if (bitmapFormat == PixelFormats.Bgra8888)
						CopyToBgra32(srcBaseAddress, srcBitmapBuffer.Format, srcBitmapBuffer.Width, srcBitmapBuffer.Height, srcBitmapBuffer.RowBytes, destBitmapBuffer.Address, destBitmapBuffer.RowBytes, 0, cancellationToken); 
					else if (bitmapFormat == PixelFormats.Rgba64)
						CopyToRgba64(srcBaseAddress, srcBitmapBuffer.Format, srcBitmapBuffer.Width, srcBitmapBuffer.Height, srcBitmapBuffer.RowBytes, destBitmapBuffer.Address, destBitmapBuffer.RowBytes, 0, cancellationToken);
					else
						throw new NotSupportedException();
				});
			}, cancellationToken);
		}


		// Copy bitmap data to BGRA32 with same size including rotated size.
		static unsafe void CopyToBgra32(IntPtr srcBaseAddress, BitmapFormat srcFormat, int width, int height, int srcRowStride, IntPtr destBaseAddress, int destRowStride, int orientation, CancellationToken cancellationToken)
		{
			switch (srcFormat)
			{
				case BitmapFormat.Bgra32:
					CopyTo(srcBaseAddress, srcFormat, width, height, srcRowStride, destBaseAddress, destRowStride, orientation, cancellationToken);
					break;

				case BitmapFormat.Bgra64:
					var unpackFunc = ImageProcessing.SelectBgra64Unpacking();
					var packFunc = ImageProcessing.SelectBgra32Packing();
					switch (orientation)
					{
						case 0:
							ImageProcessing.ParallelFor(0, height, (y) =>
							{
								if (cancellationToken.IsCancellationRequested)
									throw new TaskCanceledException();
								var b = (ushort)0;
								var g = (ushort)0;
								var r = (ushort)0;
								var a = (ushort)0;
								var srcPixelPtr = (ulong*)((byte*)srcBaseAddress + (y * srcRowStride));
								var destPixelPtr = (uint*)((byte*)destBaseAddress + (y * destRowStride));
								for (var x = width; x > 0; --x, ++srcPixelPtr, ++destPixelPtr)
								{
									unpackFunc(*srcPixelPtr, &b, &g, &r, &a);
									*destPixelPtr = packFunc((byte)(b >> 8), (byte)(g >> 8), (byte)(r >> 8), (byte)(a >> 8));
								}
							});
							break;
						case 90:
							ImageProcessing.ParallelFor(0, height, (y) =>
							{
								if (cancellationToken.IsCancellationRequested)
									throw new TaskCanceledException();
								var b = (ushort)0;
								var g = (ushort)0;
								var r = (ushort)0;
								var a = (ushort)0;
								var srcPixelPtr = (ulong*)((byte*)srcBaseAddress + (y * srcRowStride));
								var destPixelPtr = ((byte*)destBaseAddress + ((height - y - 1) * sizeof(uint)));
								for (var x = width; x > 0; --x, ++srcPixelPtr, destPixelPtr += destRowStride)
								{
									unpackFunc(*srcPixelPtr, &b, &g, &r, &a);
									*(uint*)destPixelPtr = packFunc((byte)(b >> 8), (byte)(g >> 8), (byte)(r >> 8), (byte)(a >> 8));
								}
							});
							break;
						case 180:
							ImageProcessing.ParallelFor(0, height, (y) =>
							{
								if (cancellationToken.IsCancellationRequested)
									throw new TaskCanceledException();
								var b = (ushort)0;
								var g = (ushort)0;
								var r = (ushort)0;
								var a = (ushort)0;
								var srcPixelPtr = (ulong*)((byte*)srcBaseAddress + (y * srcRowStride));
								var destPixelPtr = (uint*)((byte*)destBaseAddress + ((height - y - 1) * destRowStride) + ((width - 1) * sizeof(uint)));
								for (var x = width; x > 0; --x, ++srcPixelPtr, --destPixelPtr)
								{
									unpackFunc(*srcPixelPtr, &b, &g, &r, &a);
									*destPixelPtr = packFunc((byte)(b >> 8), (byte)(g >> 8), (byte)(r >> 8), (byte)(a >> 8));
								}
							});
							break;
						case 270:
							ImageProcessing.ParallelFor(0, height, (y) =>
							{
								if (cancellationToken.IsCancellationRequested)
									throw new TaskCanceledException();
								var b = (ushort)0;
								var g = (ushort)0;
								var r = (ushort)0;
								var a = (ushort)0;
								var srcPixelPtr = (ulong*)((byte*)srcBaseAddress + (y * srcRowStride));
								var destPixelPtr = ((byte*)destBaseAddress + ((width - 1) * destRowStride) + (y * sizeof(uint)));
								for (var x = width; x > 0; --x, ++srcPixelPtr, destPixelPtr -= destRowStride)
								{
									unpackFunc(*srcPixelPtr, &b, &g, &r, &a);
									*(uint*)destPixelPtr = packFunc((byte)(b >> 8), (byte)(g >> 8), (byte)(r >> 8), (byte)(a >> 8));
								}
							});
							break;
					}
					break;

				default:
					throw new NotSupportedException();
			}
		}


		/// <summary>
		/// Copy data to given quarter-size <see cref="WriteableBitmap"/>.
		/// </summary>
		/// <param name="bitmapBuffer"><see cref="IBitmapBuffer"/>.</param>
		/// <param name="bitmap"><see cref="WriteableBitmap"/>.</param>
		/// <param name="cancellationToken">Cancellation token.</param>
		/// <returns>Task of copying data.</returns>
		public static async Task CopyToQuarterSizeAvaloniaBitmapAsync(this IBitmapBuffer bitmapBuffer, WriteableBitmap bitmap, CancellationToken cancellationToken = default)
		{
			// check size
			if ((bitmapBuffer.Width >> 1) != bitmap.PixelSize.Width || (bitmapBuffer.Height >> 1) != bitmap.PixelSize.Height)
				throw new ArgumentException("Invalid bitmap size.");

			// copy
			using var destBitmapBuffer = bitmap.Lock();
			using var srcBitmapBuffer = bitmapBuffer.Share();
			await Task.Run(() =>
			{
				srcBitmapBuffer.Memory.Pin(srcBaseAddress =>
				{
					var bitmapFormat = bitmap.Format;
					if (bitmapFormat == PixelFormats.Bgra8888)
						CopyToQuarterBgra32(srcBaseAddress, srcBitmapBuffer.Format, srcBitmapBuffer.Width, srcBitmapBuffer.Height, srcBitmapBuffer.RowBytes, destBitmapBuffer.Address, destBitmapBuffer.RowBytes, cancellationToken);
					else if (bitmapFormat == PixelFormats.Rgba64)
						CopyToQuarterRgba64(srcBaseAddress, srcBitmapBuffer.Format, srcBitmapBuffer.Width, srcBitmapBuffer.Height, srcBitmapBuffer.RowBytes, destBitmapBuffer.Address, destBitmapBuffer.RowBytes, cancellationToken);
					else
						throw new NotSupportedException();
				});
			}, cancellationToken);
		}


		// Copy bitmap data with same format and size, mirroring along requested axes.
		static unsafe void CopyToFlipped(IntPtr srcBaseAddress, BitmapFormat format, int width, int height, int srcRowStride, IntPtr destBaseAddress, int destRowStride, bool flipX, bool flipY, CancellationToken cancellationToken)
		{
			switch (format)
			{
				case BitmapFormat.Bgra32:
					ImageProcessing.ParallelFor(0, height, (y) =>
					{
						if (cancellationToken.IsCancellationRequested)
							throw new TaskCanceledException();
						var srcPixelPtr = (uint*)((byte*)srcBaseAddress + (y * srcRowStride));
						var destRow = flipY ? (height - y - 1) : y;
						if (flipX)
						{
							var destPixelPtr = (uint*)((byte*)destBaseAddress + (destRow * destRowStride) + ((width - 1) * sizeof(uint)));
							for (var x = width; x > 0; --x, ++srcPixelPtr, --destPixelPtr)
								*destPixelPtr = *srcPixelPtr;
						}
						else
						{
							var destPixelPtr = (uint*)((byte*)destBaseAddress + (destRow * destRowStride));
							for (var x = width; x > 0; --x, ++srcPixelPtr, ++destPixelPtr)
								*destPixelPtr = *srcPixelPtr;
						}
					});
					break;
				case BitmapFormat.Bgra64:
					ImageProcessing.ParallelFor(0, height, (y) =>
					{
						if (cancellationToken.IsCancellationRequested)
							throw new TaskCanceledException();
						var srcPixelPtr = (ulong*)((byte*)srcBaseAddress + (y * srcRowStride));
						var destRow = flipY ? (height - y - 1) : y;
						if (flipX)
						{
							var destPixelPtr = (ulong*)((byte*)destBaseAddress + (destRow * destRowStride) + ((width - 1) * sizeof(ulong)));
							for (var x = width; x > 0; --x, ++srcPixelPtr, --destPixelPtr)
								*destPixelPtr = *srcPixelPtr;
						}
						else
						{
							var destPixelPtr = (ulong*)((byte*)destBaseAddress + (destRow * destRowStride));
							for (var x = width; x > 0; --x, ++srcPixelPtr, ++destPixelPtr)
								*destPixelPtr = *srcPixelPtr;
						}
					});
					break;
				default:
					throw new NotSupportedException();
			}
		}


		// Copy bitmap data to BGRA32 with quarter size.
		static unsafe void CopyToQuarterBgra32(IntPtr srcBaseAddress, BitmapFormat srcFormat, int width, int height, int srcRowStride, IntPtr destBaseAddress, int destRowStride, CancellationToken cancellationToken)
		{
			width >>= 1;
			height >>= 1;
			switch (srcFormat)
			{
				case BitmapFormat.Bgra32:
				{
					var unpackFunc = ImageProcessing.SelectBgra32Unpacking();
					var packFunc = ImageProcessing.SelectBgra32Packing();
					ImageProcessing.ParallelFor(0, height, (y) =>
					{
						if (cancellationToken.IsCancellationRequested)
							throw new TaskCanceledException();
						var r1 = (byte)0;
						var r2 = (byte)0;
						var g1 = (byte)0;
						var g2 = (byte)0;
						var b1 = (byte)0;
						var b2 = (byte)0;
						var a1 = (byte)0;
						var a2 = (byte)0;
						var selection = y;
						var srcRowPtr = (uint*)((byte*)srcBaseAddress + (y * 2 * srcRowStride));
						var srcNextRowPtr = (uint*)((byte*)srcRowPtr + srcRowStride);
						var destPixelPtr = (uint*)((byte*)destBaseAddress + (y * destRowStride));
						for (var x = width; x > 0; --x, srcRowPtr += 2, srcNextRowPtr += 2, ++destPixelPtr, ++selection)
						{
							if ((selection & 0x1) == 0)
							{
								unpackFunc(srcRowPtr[0], &b1, &g1, &r1, &a1);
								unpackFunc(srcNextRowPtr[1], &b2, &g2, &r2, &a2);
							}
							else
							{
								unpackFunc(srcRowPtr[1], &b1, &g1, &r1, &a1);
								unpackFunc(srcNextRowPtr[0], &b2, &g2, &r2, &a2);
							}
							*destPixelPtr = packFunc((byte)((b1 + b2) >> 1), (byte)((g1 + g2) >> 1), (byte)((r1 + r2) >> 1), (byte)((a1 + a2) >> 1));
						}
					});
					break;
				}
				case BitmapFormat.Bgra64:
				{
					var unpackFunc = ImageProcessing.SelectBgra64Unpacking();
					var packFunc = ImageProcessing.SelectBgra32Packing();
					ImageProcessing.ParallelFor(0, height, (y) =>
					{
						if (cancellationToken.IsCancellationRequested)
							throw new TaskCanceledException();
						var r1 = (ushort)0;
						var r2 = (ushort)0;
						var g1 = (ushort)0;
						var g2 = (ushort)0;
						var b1 = (ushort)0;
						var b2 = (ushort)0;
						var a1 = (ushort)0;
						var a2 = (ushort)0;
						var selection = y;
						var srcRowPtr = (ulong*)((byte*)srcBaseAddress + (y * 2 * srcRowStride));
						var srcNextRowPtr = (ulong*)((byte*)srcRowPtr + srcRowStride);
						var destPixelPtr = (uint*)((byte*)destBaseAddress + (y * destRowStride));
						for (var x = width; x > 0; --x, srcRowPtr += 2, srcNextRowPtr += 2, ++destPixelPtr, ++selection)
						{
							if ((selection & 0x1) == 0)
							{
								unpackFunc(srcRowPtr[0], &b1, &g1, &r1, &a1);
								unpackFunc(srcNextRowPtr[1], &b2, &g2, &r2, &a2);
							}
							else
							{
								unpackFunc(srcRowPtr[1], &b1, &g1, &r1, &a1);
								unpackFunc(srcNextRowPtr[0], &b2, &g2, &r2, &a2);
							}
							var b = (byte)(((b1 + b2) >> 9) & 0xff);
							var g = (byte)(((g1 + g2) >> 9) & 0xff);
							var r = (byte)(((r1 + r2) >> 9) & 0xff);
							var a = (byte)(((a1 + a2) >> 9) & 0xff);
							*destPixelPtr = packFunc(b, g, r, a);
						}
					});
					break;
				}
				default:
					throw new NotSupportedException($"Unsupported bitmap format: {srcFormat}");
			}
		}
		
		
		// Copy bitmap data to RGBA64 with quarter size.
		static unsafe void CopyToQuarterRgba64(IntPtr srcBaseAddress, BitmapFormat srcFormat, int width, int height, int srcRowStride, IntPtr destBaseAddress, int destRowStride, CancellationToken cancellationToken)
		{
			width >>= 1;
			height >>= 1;
			switch (srcFormat)
			{
				case BitmapFormat.Bgra32:
				{
					ushort ExtendToUInt16(byte n) => (ushort)((n << 8) | n);
					var unpackFunc = ImageProcessing.SelectBgra32Unpacking();
					var packFunc = ImageProcessing.SelectRgba64Packing();
					ImageProcessing.ParallelFor(0, height, (y) =>
					{
						if (cancellationToken.IsCancellationRequested)
							throw new TaskCanceledException();
						var r1 = (byte)0;
						var r2 = (byte)0;
						var g1 = (byte)0;
						var g2 = (byte)0;
						var b1 = (byte)0;
						var b2 = (byte)0;
						var a1 = (byte)0;
						var a2 = (byte)0;
						var selection = y;
						var srcRowPtr = (uint*)((byte*)srcBaseAddress + (y * 2 * srcRowStride));
						var srcNextRowPtr = (uint*)((byte*)srcRowPtr + srcRowStride);
						var destPixelPtr = (ulong*)((byte*)destBaseAddress + (y * destRowStride));
						for (var x = width; x > 0; --x, srcRowPtr += 2, srcNextRowPtr += 2, ++destPixelPtr, ++selection)
						{
							if ((selection & 0x1) == 0)
							{
								unpackFunc(srcRowPtr[0], &b1, &g1, &r1, &a1);
								unpackFunc(srcNextRowPtr[1], &b2, &g2, &r2, &a2);
							}
							else
							{
								unpackFunc(srcRowPtr[1], &b1, &g1, &r1, &a1);
								unpackFunc(srcNextRowPtr[0], &b2, &g2, &r2, &a2);
							}
							*destPixelPtr = packFunc(ExtendToUInt16((byte)((r1 + r2) >> 1)), ExtendToUInt16((byte)((g1 + g2) >> 1)), ExtendToUInt16((byte)((b1 + b2) >> 1)), ExtendToUInt16((byte)((a1 + a2) >> 1)));
						}
					});
					break;
				}
				case BitmapFormat.Bgra64:
				{
					var unpackFunc = ImageProcessing.SelectBgra64Unpacking();
					var packFunc = ImageProcessing.SelectRgba64Packing();
					ImageProcessing.ParallelFor(0, height, (y) =>
					{
						if (cancellationToken.IsCancellationRequested)
							throw new TaskCanceledException();
						var r1 = (ushort)0;
						var r2 = (ushort)0;
						var g1 = (ushort)0;
						var g2 = (ushort)0;
						var b1 = (ushort)0;
						var b2 = (ushort)0;
						var a1 = (ushort)0;
						var a2 = (ushort)0;
						var selection = y;
						var srcRowPtr = (ulong*)((byte*)srcBaseAddress + (y * 2 * srcRowStride));
						var srcNextRowPtr = (ulong*)((byte*)srcRowPtr + srcRowStride);
						var destPixelPtr = (ulong*)((byte*)destBaseAddress + (y * destRowStride));
						for (var x = width; x > 0; --x, srcRowPtr += 2, srcNextRowPtr += 2, ++destPixelPtr, ++selection)
						{
							if ((selection & 0x1) == 0)
							{
								unpackFunc(srcRowPtr[0], &b1, &g1, &r1, &a1);
								unpackFunc(srcNextRowPtr[1], &b2, &g2, &r2, &a2);
							}
							else
							{
								unpackFunc(srcRowPtr[1], &b1, &g1, &r1, &a1);
								unpackFunc(srcNextRowPtr[0], &b2, &g2, &r2, &a2);
							}
							*destPixelPtr = packFunc((ushort)((r1 + r2) >> 1), (ushort)((g1 + g2) >> 1), (ushort)((b1 + b2) >> 1), (ushort)((a1 + a2) >> 1));
						}
					});
					break;
				}
				default:
					throw new NotSupportedException($"Unsupported bitmap format: {srcFormat}");
			}
		}
		
		
		// Copy bitmap data to RGBA64 with same size including rotated size.
		static unsafe void CopyToRgba64(IntPtr srcBaseAddress, BitmapFormat srcFormat, int width, int height, int srcRowStride, IntPtr destBaseAddress, int destRowStride, int orientation, CancellationToken cancellationToken)
		{
			switch (srcFormat)
			{
				case BitmapFormat.Bgra32:
				{
					ushort ExtendToUInt16(byte n) => (ushort)((n << 8) | n);
					var unpackFunc = ImageProcessing.SelectBgra32Unpacking();
					var packFunc = ImageProcessing.SelectRgba64Packing();
					switch (orientation)
					{
						case 0:
							ImageProcessing.ParallelFor(0, height, (y) =>
							{
								if (cancellationToken.IsCancellationRequested)
									throw new TaskCanceledException();
								var b = (byte)0;
								var g = (byte)0;
								var r = (byte)0;
								var a = (byte)0;
								var srcPixelPtr = (uint*)((byte*)srcBaseAddress + (y * srcRowStride));
								var destPixelPtr = (ulong*)((byte*)destBaseAddress + (y * destRowStride));
								for (var x = width; x > 0; --x, ++srcPixelPtr, ++destPixelPtr)
								{
									unpackFunc(*srcPixelPtr, &b, &g, &r, &a);
									*destPixelPtr = packFunc(ExtendToUInt16(r), ExtendToUInt16(g), ExtendToUInt16(b), ExtendToUInt16(a));
								}
							});
							break;
						case 90:
							ImageProcessing.ParallelFor(0, height, (y) =>
							{
								if (cancellationToken.IsCancellationRequested)
									throw new TaskCanceledException();
								var b = (byte)0;
								var g = (byte)0;
								var r = (byte)0;
								var a = (byte)0;
								var srcPixelPtr = (uint*)((byte*)srcBaseAddress + (y * srcRowStride));
								var destPixelPtr = ((byte*)destBaseAddress + ((height - y - 1) * sizeof(ulong)));
								for (var x = width; x > 0; --x, ++srcPixelPtr, destPixelPtr += destRowStride)
								{
									unpackFunc(*srcPixelPtr, &b, &g, &r, &a);
									*(ulong*)destPixelPtr = packFunc(ExtendToUInt16(r), ExtendToUInt16(g), ExtendToUInt16(b), ExtendToUInt16(a));
								}
							});
							break;
						case 180:
							ImageProcessing.ParallelFor(0, height, (y) =>
							{
								if (cancellationToken.IsCancellationRequested)
									throw new TaskCanceledException();
								var b = (byte)0;
								var g = (byte)0;
								var r = (byte)0;
								var a = (byte)0;
								var srcPixelPtr = (uint*)((byte*)srcBaseAddress + (y * srcRowStride));
								var destPixelPtr = (ulong*)((byte*)destBaseAddress + ((height - y - 1) * destRowStride) + ((width - 1) * sizeof(ulong)));
								for (var x = width; x > 0; --x, ++srcPixelPtr, --destPixelPtr)
								{
									unpackFunc(*srcPixelPtr, &b, &g, &r, &a);
									*destPixelPtr = packFunc(ExtendToUInt16(r), ExtendToUInt16(g), ExtendToUInt16(b), ExtendToUInt16(a));
								}
							});
							break;
						case 270:
							ImageProcessing.ParallelFor(0, height, (y) =>
							{
								if (cancellationToken.IsCancellationRequested)
									throw new TaskCanceledException();
								var b = (byte)0;
								var g = (byte)0;
								var r = (byte)0;
								var a = (byte)0;
								var srcPixelPtr = (uint*)((byte*)srcBaseAddress + (y * srcRowStride));
								var destPixelPtr = ((byte*)destBaseAddress + ((width - 1) * destRowStride) + (y * sizeof(ulong)));
								for (var x = width; x > 0; --x, ++srcPixelPtr, destPixelPtr -= destRowStride)
								{
									unpackFunc(*srcPixelPtr, &b, &g, &r, &a);
									*(ulong*)destPixelPtr = packFunc(ExtendToUInt16(r), ExtendToUInt16(g), ExtendToUInt16(b), ExtendToUInt16(a));
								}
							});
							break;
					}
					break;
				}
				case BitmapFormat.Bgra64:
				{
					var unpackFunc = ImageProcessing.SelectBgra64Unpacking();
					var packFunc = ImageProcessing.SelectRgba64Packing();
					switch (orientation)
					{
						case 0:
							ImageProcessing.ParallelFor(0, height, (y) =>
							{
								if (cancellationToken.IsCancellationRequested)
									throw new TaskCanceledException();
								var b = (ushort)0;
								var g = (ushort)0;
								var r = (ushort)0;
								var a = (ushort)0;
								var srcPixelPtr = (ulong*)((byte*)srcBaseAddress + (y * srcRowStride));
								var destPixelPtr = (ulong*)((byte*)destBaseAddress + (y * destRowStride));
								for (var x = width; x > 0; --x, ++srcPixelPtr, ++destPixelPtr)
								{
									unpackFunc(*srcPixelPtr, &b, &g, &r, &a);
									*destPixelPtr = packFunc(r, g, b, a);
								}
							});
							break;
						case 90:
							ImageProcessing.ParallelFor(0, height, (y) =>
							{
								if (cancellationToken.IsCancellationRequested)
									throw new TaskCanceledException();
								var b = (ushort)0;
								var g = (ushort)0;
								var r = (ushort)0;
								var a = (ushort)0;
								var srcPixelPtr = (ulong*)((byte*)srcBaseAddress + (y * srcRowStride));
								var destPixelPtr = ((byte*)destBaseAddress + ((height - y - 1) * sizeof(ulong)));
								for (var x = width; x > 0; --x, ++srcPixelPtr, destPixelPtr += destRowStride)
								{
									unpackFunc(*srcPixelPtr, &b, &g, &r, &a);
									*(ulong*)destPixelPtr = packFunc(r, g, b, a);
								}
							});
							break;
						case 180:
							ImageProcessing.ParallelFor(0, height, (y) =>
							{
								if (cancellationToken.IsCancellationRequested)
									throw new TaskCanceledException();
								var b = (ushort)0;
								var g = (ushort)0;
								var r = (ushort)0;
								var a = (ushort)0;
								var srcPixelPtr = (ulong*)((byte*)srcBaseAddress + (y * srcRowStride));
								var destPixelPtr = (ulong*)((byte*)destBaseAddress + ((height - y - 1) * destRowStride) + ((width - 1) * sizeof(ulong)));
								for (var x = width; x > 0; --x, ++srcPixelPtr, --destPixelPtr)
								{
									unpackFunc(*srcPixelPtr, &b, &g, &r, &a);
									*destPixelPtr = packFunc(r, g, b, a);
								}
							});
							break;
						case 270:
							ImageProcessing.ParallelFor(0, height, (y) =>
							{
								if (cancellationToken.IsCancellationRequested)
									throw new TaskCanceledException();
								var b = (ushort)0;
								var g = (ushort)0;
								var r = (ushort)0;
								var a = (ushort)0;
								var srcPixelPtr = (ulong*)((byte*)srcBaseAddress + (y * srcRowStride));
								var destPixelPtr = ((byte*)destBaseAddress + ((width - 1) * destRowStride) + (y * sizeof(ulong)));
								for (var x = width; x > 0; --x, ++srcPixelPtr, destPixelPtr -= destRowStride)
								{
									unpackFunc(*srcPixelPtr, &b, &g, &r, &a);
									*(ulong*)destPixelPtr = packFunc(r, g, b, a);
								}
							});
							break;
					}
					break;
				}
				default:
					throw new NotSupportedException();
			}
		}


		// Copy bitmap data to BGRA32 thumbnail, each pixel of thumbnail is the average of the pixels sampled evenly from the region of source it covers.
		static unsafe void CopyToThumbnailBgra32(IntPtr srcBaseAddress, BitmapFormat srcFormat, int width, int height, int srcRowStride, IntPtr destBaseAddress, int destWidth, int destHeight, int destRowStride, CancellationToken cancellationToken)
		{
			// select positions of samples, which are the centers of sub-regions of each region covered by a pixel of thumbnail
			var sampleXs = new int[destWidth * ThumbnailSampleCount];
			for (var i = sampleXs.Length - 1; i >= 0; --i)
				sampleXs[i] = (int)(((i << 1) + 1L) * width / (sampleXs.Length << 1));
			var sampleYs = new int[destHeight * ThumbnailSampleCount];
			for (var i = sampleYs.Length - 1; i >= 0; --i)
				sampleYs[i] = (int)(((i << 1) + 1L) * height / (sampleYs.Length << 1));

			// copy
			const int sampleCountPerPixel = ThumbnailSampleCount * ThumbnailSampleCount;
			var packFunc = ImageProcessing.SelectBgra32Packing();
			switch (srcFormat)
			{
				case BitmapFormat.Bgra32:
				{
					var unpackFunc = ImageProcessing.SelectBgra32Unpacking();
					ImageProcessing.ParallelFor(0, destHeight, (y) =>
					{
						cancellationToken.ThrowIfCancellationRequested();
						var b = (byte)0;
						var g = (byte)0;
						var r = (byte)0;
						var a = (byte)0;
						var destPixelPtr = (uint*)((byte*)destBaseAddress + (y * destRowStride));
						for (var x = 0; x < destWidth; ++x, ++destPixelPtr)
						{
							var sumB = 0;
							var sumG = 0;
							var sumR = 0;
							var sumA = 0;
							for (var sy = 0; sy < ThumbnailSampleCount; ++sy)
							{
								var srcRowPtr = (uint*)((byte*)srcBaseAddress + ((long)sampleYs[y * ThumbnailSampleCount + sy] * srcRowStride));
								for (var sx = 0; sx < ThumbnailSampleCount; ++sx)
								{
									unpackFunc(srcRowPtr[sampleXs[x * ThumbnailSampleCount + sx]], &b, &g, &r, &a);
									sumB += b;
									sumG += g;
									sumR += r;
									sumA += a;
								}
							}
							*destPixelPtr = packFunc((byte)(sumB / sampleCountPerPixel), (byte)(sumG / sampleCountPerPixel), (byte)(sumR / sampleCountPerPixel), (byte)(sumA / sampleCountPerPixel));
						}
					});
					break;
				}
				case BitmapFormat.Bgra64:
				{
					var unpackFunc = ImageProcessing.SelectBgra64Unpacking();
					ImageProcessing.ParallelFor(0, destHeight, (y) =>
					{
						cancellationToken.ThrowIfCancellationRequested();
						var b = (ushort)0;
						var g = (ushort)0;
						var r = (ushort)0;
						var a = (ushort)0;
						var destPixelPtr = (uint*)((byte*)destBaseAddress + (y * destRowStride));
						for (var x = 0; x < destWidth; ++x, ++destPixelPtr)
						{
							var sumB = 0;
							var sumG = 0;
							var sumR = 0;
							var sumA = 0;
							for (var sy = 0; sy < ThumbnailSampleCount; ++sy)
							{
								var srcRowPtr = (ulong*)((byte*)srcBaseAddress + ((long)sampleYs[y * ThumbnailSampleCount + sy] * srcRowStride));
								for (var sx = 0; sx < ThumbnailSampleCount; ++sx)
								{
									unpackFunc(srcRowPtr[sampleXs[x * ThumbnailSampleCount + sx]], &b, &g, &r, &a);
									sumB += b;
									sumG += g;
									sumR += r;
									sumA += a;
								}
							}
							*destPixelPtr = packFunc((byte)((sumB / sampleCountPerPixel) >> 8), (byte)((sumG / sampleCountPerPixel) >> 8), (byte)((sumR / sampleCountPerPixel) >> 8), (byte)((sumA / sampleCountPerPixel) >> 8));
						}
					});
					break;
				}
				default:
					throw new NotSupportedException();
			}
		}


		/// <summary>
		/// Create <see cref="IBitmap"/> which copied data from this <see cref="IBitmapBuffer"/>.
		/// </summary>
		/// <param name="buffer"><see cref="IBitmapBuffer"/>.</param>
		/// <param name="orientation">Orientation.</param>
		/// <param name="cancellationToken">Cancellation token.</param>
		/// <returns><see cref="IBitmap"/>.</returns>
		public static Bitmap CreateAvaloniaBitmap(this IBitmapBuffer buffer, int orientation = 0, CancellationToken cancellationToken = default)
		{
			if (cancellationToken.IsCancellationRequested)
				throw new TaskCanceledException();
			return buffer.Memory.Pin(srcBaseAddr =>
			{
				var srcWidth = buffer.Width;
				var srcHeight = buffer.Height;
				var avaloniaPixelFormat = buffer.Format switch
				{
					BitmapFormat.Bgra32 => PixelFormats.Bgra8888,
					BitmapFormat.Bgra64 => PixelFormats.Rgba64,
					_ => throw new NotSupportedException(),
				};
				var avaloniaBitmap = orientation switch
				{
					0 or 180 => new WriteableBitmap(new PixelSize(srcWidth, srcHeight), new Vector(96, 96), avaloniaPixelFormat, AlphaFormat.Unpremul),
					90 or 270 => new WriteableBitmap(new PixelSize(srcHeight, srcWidth), new Vector(96, 96), avaloniaPixelFormat, AlphaFormat.Unpremul),
					_ => throw new ArgumentException(),
				};
				using var avaloniaBitmapBuffer = avaloniaBitmap.Lock();
				var stopWatch = IAppSuiteApplication.CurrentOrNull?.IsDebugMode == true
					? new Stopwatch().Also(it => it.Start())
					: null;
				switch (buffer.Format)
				{
					case BitmapFormat.Bgra32:
						CopyTo(srcBaseAddr, buffer.Format, srcWidth, srcHeight, buffer.RowBytes, avaloniaBitmapBuffer.Address, avaloniaBitmapBuffer.RowBytes, orientation, cancellationToken);
						break;
					case BitmapFormat.Bgra64:
						CopyToRgba64(srcBaseAddr, buffer.Format, srcWidth, srcHeight, buffer.RowBytes, avaloniaBitmapBuffer.Address, avaloniaBitmapBuffer.RowBytes, orientation, cancellationToken);
						break;
					default:
						throw new NotSupportedException($"Unsupported bitmap format: {buffer.Format}");
				}
				if (stopWatch != null)
				{
					stopWatch.Stop();
					Logger?.LogTrace("Take {duration} ms to convert from {srcWidth}x{srcHeight} {format} bitmap buffer to Avalonia bitmap", stopWatch.ElapsedMilliseconds, srcWidth, buffer.Height, buffer.Format);
				}
				return avaloniaBitmap;
			});
		}


		/// <summary>
		/// Create <see cref="IBitmap"/> which copied data from this <see cref="IBitmapBuffer"/> asynchronously.
		/// </summary>
		/// <param name="buffer"><see cref="IBitmapBuffer"/>.</param>
		/// <param name="orientation">Orientation.</param>
		/// <param name="cancellationToken">Cancellation token.</param>
		/// <returns>Task of creating <see cref="IBitmap"/>.</returns>
		public static async Task<Bitmap> CreateAvaloniaBitmapAsync(this IBitmapBuffer buffer, int orientation = 0, CancellationToken cancellationToken = default)
		{
			using var sharedBuffer = buffer.Share();
			return await Task.Run(() => CreateAvaloniaBitmap(sharedBuffer, orientation, cancellationToken), cancellationToken);
		}


		/// <summary>
		/// Create <see cref="IBitmap"/> with quarter size which copied data from this <see cref="IBitmapBuffer"/>.
		/// </summary>
		/// <param name="bitmapBuffer"><see cref="IBitmapBuffer"/>.</param>
		/// <param name="cancellationToken">Cancellation token.</param>
		/// <returns><see cref="IBitmap"/>.</returns>
		public static Bitmap CreateQuarterSizeAvaloniaBitmap(this IBitmapBuffer bitmapBuffer, CancellationToken cancellationToken = default)
        {
			// check size
			var width = bitmapBuffer.Width;
			var height = bitmapBuffer.Height;
			if (width <= 2 || height <= 2)
				return bitmapBuffer.CreateAvaloniaBitmap();

			// create bitmap
			var pixelFormat = bitmapBuffer.Format switch
			{
				BitmapFormat.Bgra32 => PixelFormats.Bgra8888,
				BitmapFormat.Bgra64 => PixelFormats.Rgba64,
				_ => throw new NotSupportedException(),
			};
			width >>= 1;
			height >>= 1;
			return new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), pixelFormat, AlphaFormat.Unpremul).Also(bitmap =>
			{
				using var bitmapFrame = bitmap.Lock();
				var srcRowStride = bitmapBuffer.RowBytes;
				var destRowStride = bitmapFrame.RowBytes;
				var stopWatch = IAppSuiteApplication.CurrentOrNull?.IsDebugMode == true
					? new Stopwatch().Also(it => it.Start())
					: null;
				bitmapBuffer.Memory.Pin(srcBaseAddr =>
				{
					var destBaseAddr = bitmapFrame.Address;
					switch (bitmapBuffer.Format)
					{
						case BitmapFormat.Bgra32:
							unsafe
							{
								var unpackFunc = ImageProcessing.SelectBgra32Unpacking();
								var packFunc = ImageProcessing.SelectBgra32Packing();
								ImageProcessing.ParallelFor(0, height, (y) =>
								{
									if (cancellationToken.IsCancellationRequested)
										throw new TaskCanceledException();
									var r1 = (byte)0;
									var r2 = (byte)0;
									var g1 = (byte)0;
									var g2 = (byte)0;
									var b1 = (byte)0;
									var b2 = (byte)0;
									var a1 = (byte)0;
									var a2 = (byte)0;
									var selection = y;
									var srcRowPtr = (uint*)((byte*)srcBaseAddr + (y * 2 * srcRowStride));
									var srcNextRowPtr = (uint*)((byte*)srcRowPtr + srcRowStride);
									var destPixelPtr = (uint*)((byte*)destBaseAddr + (y * destRowStride));
									for (var x = width; x > 0; --x, srcRowPtr += 2, srcNextRowPtr += 2, ++destPixelPtr, ++selection)
									{
										if ((selection & 0x1) == 0)
										{
											unpackFunc(srcRowPtr[0], &b1, &g1, &r1, &a1);
											unpackFunc(srcNextRowPtr[1], &b2, &g2, &r2, &a2);
										}
										else
										{
											unpackFunc(srcRowPtr[1], &b1, &g1, &r1, &a1);
											unpackFunc(srcNextRowPtr[0], &b2, &g2, &r2, &a2);
										}
										*destPixelPtr = packFunc((byte)((b1 + b2) >> 1), (byte)((g1 + g2) >> 1), (byte)((r1 + r2) >> 1), (byte)((a1 + a2) >> 1));
									}
								});
							}
							break;
						case BitmapFormat.Bgra64:
							unsafe
							{
								var unpackFunc = ImageProcessing.SelectBgra64Unpacking();
								var packFunc = ImageProcessing.SelectRgba64Packing();
								ImageProcessing.ParallelFor(0, height, (y) =>
								{
									if (cancellationToken.IsCancellationRequested)
										throw new TaskCanceledException();
									var r1 = (ushort)0;
									var r2 = (ushort)0;
									var g1 = (ushort)0;
									var g2 = (ushort)0;
									var b1 = (ushort)0;
									var b2 = (ushort)0;
									var a1 = (ushort)0;
									var a2 = (ushort)0;
									var selection = y;
									var srcRowPtr = (ulong*)((byte*)srcBaseAddr + (y * 2 * srcRowStride));
									var srcNextRowPtr = (ulong*)((byte*)srcRowPtr + srcRowStride);
									var destPixelPtr = (ulong*)((byte*)destBaseAddr + (y * destRowStride));
									for (var x = width; x > 0; --x, srcRowPtr += 2, srcNextRowPtr += 2, ++destPixelPtr, ++selection)
									{
										if ((selection & 0x1) == 0)
										{
											unpackFunc(srcRowPtr[0], &b1, &g1, &r1, &a1);
											unpackFunc(srcNextRowPtr[1], &b2, &g2, &r2, &a2);
										}
										else
										{
											unpackFunc(srcRowPtr[1], &b1, &g1, &r1, &a1);
											unpackFunc(srcNextRowPtr[0], &b2, &g2, &r2, &a2);
										}
										*destPixelPtr = packFunc((ushort)((r1 + r2) >> 1), (ushort)((g1 + g2) >> 1), (ushort)((b1 + b2) >> 1), (ushort)((a1 + a2) >> 1));
									}
								});
							}
							break;
						default:
							throw new NotSupportedException($"Unsupported bitmap format: {bitmapBuffer.Format}");
					}
				});
				if (stopWatch != null)
				{
					stopWatch.Stop();
					Logger?.LogTrace("Take {duration} ms to convert from {width}x{height} {format} bitmap buffer to quarter size Avalonia bitmap", stopWatch.ElapsedMilliseconds, bitmapBuffer.Width, bitmapBuffer.Height, bitmapBuffer.Format);
				}
			});
        }


		/// <summary>
		/// Create <see cref="IBitmap"/> with quarter size which copied data from this <see cref="IBitmapBuffer"/> asynchronously.
		/// </summary>
		/// <param name="bitmapBuffer"><see cref="IBitmapBuffer"/>.</param>
		/// <param name="cancellationToken">Cancellation token.</param>
		/// <returns>Task of creating <see cref="IBitmap"/>.</returns>
		public static async Task<Bitmap> CreateQuarterSizeAvaloniaBitmapAsync(this IBitmapBuffer bitmapBuffer, CancellationToken cancellationToken)
		{
			using var sharedBitmapBuffer = bitmapBuffer.Share();
			var bitmap = await Task.Run(() => CreateQuarterSizeAvaloniaBitmap(sharedBitmapBuffer), cancellationToken);
			if (cancellationToken.IsCancellationRequested)
				throw new TaskCanceledException();
			return bitmap;
		}


		/// <summary>
		/// Create <see cref="SKBitmap"/> which copied data from this <see cref="IBitmapBuffer"/>.
		/// </summary>
		/// <param name="bitmapBuffer"><see cref="IBitmapBuffer"/>.</param>
		/// <param name="orientation">Orientation.</param>
		/// <param name="colorSpace">Color space.</param>
		/// <param name="cancellationToken">Cancellation token.</param>
		/// <returns><see cref="SKBitmap"/>.</returns>
		public static SKBitmap CreateSkiaBitmap(this IBitmapBuffer bitmapBuffer, int orientation = 0, ColorSpace? colorSpace = null, CancellationToken cancellationToken = default)
		{
			var srcWidth = bitmapBuffer.Width;
			var srcHeight = bitmapBuffer.Height;
			var skiaColorType = bitmapBuffer.Format switch
			{
				BitmapFormat.Bgra32
				or BitmapFormat.Bgra64 => SKColorType.Bgra8888,
				_ => throw new NotSupportedException($"Unsupported bitmap format: {bitmapBuffer.Format}"),
			};
			var skiaImageInfo = orientation switch
			{ 
				0 or 180 => new SKImageInfo(srcWidth, srcHeight, skiaColorType, SKAlphaType.Unpremul),
				90 or 270 => new SKImageInfo(srcHeight, srcWidth, skiaColorType, SKAlphaType.Unpremul),
				_ => throw new ArgumentException(),
			};
			if (colorSpace is not null)
				skiaImageInfo.ColorSpace = colorSpace.ToSkiaColorSpace();
			return new SKBitmap(skiaImageInfo).Also(skiaBitmap =>
			{
				using var skiaPixels = skiaBitmap.PeekPixels().AsNonNull();
				var stopWatch = IAppSuiteApplication.CurrentOrNull?.IsDebugMode == true
					? new Stopwatch().Also(it => it.Start())
					: null;
				bitmapBuffer.Memory.Pin(srcBaseAddr =>
				{
					switch (bitmapBuffer.Format)
					{
						case BitmapFormat.Bgra32:
							CopyTo(srcBaseAddr, bitmapBuffer.Format, srcWidth, srcHeight, bitmapBuffer.RowBytes, skiaPixels.GetPixels(), skiaPixels.RowBytes, orientation, cancellationToken);
							break;
						case BitmapFormat.Bgra64:
							CopyToBgra32(srcBaseAddr, bitmapBuffer.Format, srcWidth, srcHeight, bitmapBuffer.RowBytes, skiaPixels.GetPixels(), skiaPixels.RowBytes, orientation, cancellationToken);
							break;
					}
				});
				if (stopWatch != null)
				{
					stopWatch.Stop();
					Logger?.LogTrace("Take {duration} ms to convert from {width}x{height} {format} bitmap buffer to Skia bitmap", stopWatch.ElapsedMilliseconds, bitmapBuffer.Width, bitmapBuffer.Height, bitmapBuffer.Format);
				}
			});
		}


		/// <summary>
		/// Create thumbnail in BGRA32 which copied data from this <see cref="IBitmapBuffer"/> asynchronously.
		/// </summary>
		/// <param name="bitmapBuffer"><see cref="IBitmapBuffer"/>.</param>
		/// <param name="maxSize">Maximum width and height of thumbnail in pixels.</param>
		/// <param name="cancellationToken">Cancellation token.</param>
		/// <returns>Task of creating thumbnail.</returns>
		/// <remarks>Each pixel of thumbnail is the average of 4x4 pixels sampled evenly from the region of this bitmap it covers, so the cost does not depend on the size of this bitmap.</remarks>
		public static async Task<WriteableBitmap> CreateThumbnailAvaloniaBitmapAsync(this IBitmapBuffer bitmapBuffer, int maxSize, CancellationToken cancellationToken)
		{
			// check parameters
			if (maxSize <= 0)
				throw new ArgumentOutOfRangeException(nameof(maxSize));
			var width = bitmapBuffer.Width;
			var height = bitmapBuffer.Height;
			if (width <= 0 || height <= 0)
				throw new ArgumentException("Invalid bitmap size.");

			// select size of thumbnail, the aspect ratio is kept
			var scale = Math.Min(1.0, (double)maxSize / Math.Max(width, height));
			var thumbnailWidth = Math.Max(1, (int)(width * scale + 0.5));
			var thumbnailHeight = Math.Max(1, (int)(height * scale + 0.5));

			// create thumbnail
			using var srcBitmapBuffer = bitmapBuffer.Share();
			var thumbnail = await Task.Run(() =>
			{
				var bitmap = new WriteableBitmap(new PixelSize(thumbnailWidth, thumbnailHeight), new Vector(96, 96), PixelFormats.Bgra8888, AlphaFormat.Unpremul);
				try
				{
					using var destBitmapBuffer = bitmap.Lock();
					srcBitmapBuffer.Memory.Pin(srcBaseAddress =>
					{
						CopyToThumbnailBgra32(srcBaseAddress, srcBitmapBuffer.Format, width, height, srcBitmapBuffer.RowBytes, destBitmapBuffer.Address, thumbnailWidth, thumbnailHeight, destBitmapBuffer.RowBytes, cancellationToken);
					});
				}
				catch
				{
					bitmap.Dispose();
					throw;
				}
				return bitmap;
			}, cancellationToken);

			// complete
			if (cancellationToken.IsCancellationRequested)
			{
				thumbnail.Dispose();
				cancellationToken.ThrowIfCancellationRequested();
			}
			return thumbnail;
		}


		/// <summary>
		/// Flip <see cref="IBitmapBuffer"/> along the requested axes to a new <see cref="IBitmapBuffer"/> instance.
		/// </summary>
		/// <param name="bitmapBuffer"><see cref="IBitmapBuffer"/>.</param>
		/// <param name="flipX">True to mirror horizontally.</param>
		/// <param name="flipY">True to mirror vertically.</param>
		/// <param name="cancellationToken">Cancellation token.</param>
		/// <returns>Flipped <see cref="IBitmapBuffer"/>.</returns>
		public static IBitmapBuffer Flip(this IBitmapBuffer bitmapBuffer, bool flipX, bool flipY, CancellationToken cancellationToken = default)
		{
			if (!flipX && !flipY)
				return bitmapBuffer.Copy();
			return new BitmapBuffer(bitmapBuffer.Format, bitmapBuffer.ColorSpace, bitmapBuffer.Width, bitmapBuffer.Height).Also(flippedBitmapBuffer =>
			{
				bitmapBuffer.Memory.Pin(srcBaseAddr =>
				{
					flippedBitmapBuffer.Memory.Pin(destBaseAddr =>
					{
						CopyToFlipped(srcBaseAddr, bitmapBuffer.Format, bitmapBuffer.Width, bitmapBuffer.Height, bitmapBuffer.RowBytes, destBaseAddr, flippedBitmapBuffer.RowBytes, flipX, flipY, cancellationToken);
					});
				});
			});
		}


		/// <summary>
		/// Get byte offset to pixel on given position.
		/// </summary>
		/// <param name="buffer"><see cref="IBitmapBuffer"/>.</param>
		/// <param name="x">Horizontal position of pixel.</param>
		/// <param name="y">Vertical position of pixel.</param>
		/// <returns>Byte offset to pixel.</returns>
		public static int GetPixelOffset(this IBitmapBuffer buffer, int x, int y) => (y * buffer.RowBytes) + (x * buffer.Format.GetByteSize());


		/// <summary>
		/// Rotate <see cref="IBitmapBuffer"/> with given orientation to new <see cref="IBitmapBuffer"/> instance.
		/// </summary>
		/// <param name="bitmapBuffer"><see cref="IBitmapBuffer"/>.</param>
		/// <param name="orientation">Orientation, must be one of 0, 90, 180 and 270.</param>
		/// <param name="cancellationToken">Cancellation token.</param>
		/// <returns>Rotated <see cref="IBitmapBuffer"/>.</returns>
		public static IBitmapBuffer Rotate(this IBitmapBuffer bitmapBuffer, int orientation, CancellationToken cancellationToken = default) => orientation switch
		{
			0 => bitmapBuffer.Copy(),
			90 or 270 => new BitmapBuffer(bitmapBuffer.Format, bitmapBuffer.ColorSpace, bitmapBuffer.Height, bitmapBuffer.Width).Also(rotatedBitmapBuffer=>
            {
				bitmapBuffer.Memory.Pin(srcBaseAddr =>
				{
					rotatedBitmapBuffer.Memory.Pin(destBaseAddr =>
					{
						CopyTo(srcBaseAddr, bitmapBuffer.Format, bitmapBuffer.Width, bitmapBuffer.Height, bitmapBuffer.RowBytes, destBaseAddr, rotatedBitmapBuffer.RowBytes, orientation, cancellationToken);
					});
				});
            }),
			180 => new BitmapBuffer(bitmapBuffer.Format, bitmapBuffer.ColorSpace, bitmapBuffer.Width, bitmapBuffer.Height).Also(rotatedBitmapBuffer =>
			{
				bitmapBuffer.Memory.Pin(srcBaseAddr =>
				{
					rotatedBitmapBuffer.Memory.Pin(destBaseAddr =>
					{
						CopyTo(srcBaseAddr, bitmapBuffer.Format, bitmapBuffer.Width, bitmapBuffer.Height, bitmapBuffer.RowBytes, destBaseAddr, rotatedBitmapBuffer.RowBytes, orientation, cancellationToken);
					});
				});
			}),
			_ => throw new ArgumentException(),
		};
	}
}
