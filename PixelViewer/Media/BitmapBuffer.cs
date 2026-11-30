using CarinaStudio;
using System;

namespace Carina.PixelViewer.Media
{
	/// <summary>
	/// Default implementation of <see cref="IBitmapBuffer"/>.
	/// </summary>
	class BitmapBuffer : BaseShareableDisposable<BitmapBuffer>, IBitmapBuffer
	{
		// Holder.
		class HolderImpl : BaseResourceHolder
		{
			// Fields.
			public ColorSpace ColorSpace;
			public readonly BitmapFormat Format;
			public readonly int Height;
			public readonly NativeMemoryManager MemoryManager;
			public readonly int RowBytes;
			public readonly int Width;

			// Constructor.
			public HolderImpl(BitmapFormat format, ColorSpace colorSpace, int width, int height)
			{
				this.ColorSpace = colorSpace;
				this.Format = format;
				this.Width = width;
				this.Height = height;
				this.RowBytes = format.CalculateRowBytes(width);
				this.MemoryManager = new NativeMemoryManager(this.RowBytes * height);
			}

			// Release.
			protected override void Release() => ((IDisposable)this.MemoryManager).Dispose();
		}


		// Fields.
		Memory<byte>? memory;


		/// <summary>
		/// Initialize new <see cref="BitmapBuffer"/> instance.
		/// </summary>
		/// <param name="format">Format.</param>
		/// <param name="colorSpace">Color space.</param>
		/// <param name="width">Width in pixel.</param>
		/// <param name="height">Height in pixel.</param>
		public BitmapBuffer(BitmapFormat format, ColorSpace colorSpace, int width, int height) : base(new HolderImpl(format, colorSpace, width, height))
		{
			if (width <= 0)
				throw new ArgumentOutOfRangeException(nameof(width));
			if (height <= 0)
				throw new ArgumentOutOfRangeException(nameof(height));
			this.memory = this.GetResourceHolder<HolderImpl>().MemoryManager.Memory;
		}


		// Constructor.
		BitmapBuffer(HolderImpl holder) : base(holder)
		{
			this.memory = holder.MemoryManager.Memory;
		}


		/// <summary>
		/// Change the color space of bitmap.
		/// </summary>
		/// <param name="colorSpace">New color space.</param>
		public void UpdateColorSpace(ColorSpace colorSpace) =>
			this.GetResourceHolder<HolderImpl>().ColorSpace = colorSpace;


		// Implementations.
		public ColorSpace ColorSpace => this.GetResourceHolder<HolderImpl>().ColorSpace;
		public BitmapFormat Format => this.GetResourceHolder<HolderImpl>().Format;
		protected override void Dispose(bool disposing)
		{
			this.memory = null;
			base.Dispose(disposing);
		}
		public int Height => this.GetResourceHolder<HolderImpl>().Height;
		public bool IsBufferSharedWith(IBitmapBuffer buffer) =>
			buffer is BitmapBuffer bitmapBuffer && this.GetResourceHolder<HolderImpl>() == bitmapBuffer.GetResourceHolder<HolderImpl>();
		IBitmapBuffer IShareableDisposable<IBitmapBuffer>.Share() => this.Share();
		public Memory<byte> Memory => this.memory.GetValueOrDefault();
		public int RowBytes => this.GetResourceHolder<HolderImpl>().RowBytes;
		protected override BitmapBuffer Share(BaseResourceHolder holder) => new BitmapBuffer((HolderImpl)holder);
		public int Width => this.GetResourceHolder<HolderImpl>().Width;
	}
}
