using System;
using System.Buffers;
using System.Runtime.InteropServices;
using System.Threading;

namespace Carina.PixelViewer.Media;

/// <summary>
/// <see cref="MemoryManager{T}"/> of zero-initialized memory allocated out of the managed heap.
/// </summary>
/// <remarks>A large buffer, such as the pixels of an image, is allocated by it so that releasing the buffer frees the memory at once, rather than leaving a large array for a full garbage collection to sweep.
/// The memory is freed when the instance has been disposed and no <see cref="MemoryHandle"/> taken from it is still pinning it.</remarks>
sealed unsafe class NativeMemoryManager : MemoryManager<byte>
{
	// Fields.
	byte* address;
	int isDisposed;
	readonly int length;
	int referenceCount = 1;


	/// <summary>
	/// Initialize new <see cref="NativeMemoryManager"/> instance.
	/// </summary>
	/// <param name="length">Length of memory in bytes.</param>
	public NativeMemoryManager(int length)
	{
		ArgumentOutOfRangeException.ThrowIfNegative(length);
		this.address = (byte*)NativeMemory.AllocZeroed((nuint)length);
		this.length = length;
	}


	// Finalizer. It only frees the memory of an instance which has never been disposed. Code reading the memory through a Span keeps the owner of the instance alive until it completes, so the memory cannot be freed while the Span is in use.
#pragma warning disable CA2015
	~NativeMemoryManager() => this.Free();
#pragma warning restore CA2015


	// Add a reference to the memory, or throw if it has been freed.
	void AddReference()
	{
		while (true)
		{
			var count = Volatile.Read(ref this.referenceCount);
			ObjectDisposedException.ThrowIf(count <= 0, this);
			if (Interlocked.CompareExchange(ref this.referenceCount, count + 1, count) == count)
				return;
		}
	}


	/// <inheritdoc/>
	protected override void Dispose(bool disposing)
	{
		if (Interlocked.Exchange(ref this.isDisposed, 1) == 0)
			this.ReleaseReference();
	}


	// Free the memory.
	void Free()
	{
		if (this.address is null)
			return;
		NativeMemory.Free(this.address);
		this.address = null;
		GC.SuppressFinalize(this);
	}


	/// <inheritdoc/>
	public override Span<byte> GetSpan()
	{
		ObjectDisposedException.ThrowIf(Volatile.Read(ref this.referenceCount) <= 0, this);
		return new(this.address, this.length);
	}


	/// <inheritdoc/>
	public override MemoryHandle Pin(int elementIndex = 0)
	{
		ArgumentOutOfRangeException.ThrowIfNegative(elementIndex);
		ArgumentOutOfRangeException.ThrowIfGreaterThan(elementIndex, this.length);
		this.AddReference();
		return new(this.address + elementIndex, pinnable: this);
	}


	// Release a reference to the memory, and free the memory when it is the last one.
	void ReleaseReference()
	{
		if (Interlocked.Decrement(ref this.referenceCount) == 0)
			this.Free();
	}


	/// <inheritdoc/>
	public override void Unpin() => this.ReleaseReference();
}
