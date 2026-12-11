using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace VeriCopy;

/// <summary>
/// 4KiBアライン済みのネイティブメモリ。非バッファI/O (FILE_FLAG_NO_BUFFERING) は
/// バッファアドレスとサイズがセクタ境界に揃っている必要があるため、GC管理外で確保する。
/// </summary>
internal sealed unsafe class AlignedBuffer : MemoryManager<byte>
{
    public const int Alignment = 4096;
    private byte* _ptr;
    public int Length { get; }

    public AlignedBuffer(int length)
    {
        Length = length;
        _ptr = (byte*)NativeMemory.AlignedAlloc((nuint)length, Alignment);
    }

    public override Span<byte> GetSpan() => new(_ptr, Length);
    public override MemoryHandle Pin(int elementIndex = 0) => new(_ptr + elementIndex);
    public override void Unpin() { }

    protected override void Dispose(bool disposing)
    {
        if (_ptr != null) { NativeMemory.AlignedFree(_ptr); _ptr = null; }
    }
}

/// <summary>
/// 物理メモリ上のI/Oバッファプール。総量 (--ram) を超えて確保しないことでメモリ使用量を上限管理する。
/// バッファは必要になった時点で確保し、以後は再利用する。
/// </summary>
internal sealed class BufferPool : IDisposable
{
    private readonly ConcurrentBag<AlignedBuffer> _free = new();
    private readonly ConcurrentBag<AlignedBuffer> _all = new();
    private readonly SemaphoreSlim _slots;

    public int ChunkSize { get; }
    public int Capacity { get; }

    public BufferPool(int chunkSize, int capacity)
    {
        ChunkSize = chunkSize;
        Capacity = capacity;
        _slots = new SemaphoreSlim(capacity, capacity);
    }

    public async ValueTask<AlignedBuffer> RentAsync(CancellationToken ct)
    {
        await _slots.WaitAsync(ct).ConfigureAwait(false);
        return Take();
    }

    public AlignedBuffer Rent(CancellationToken ct)
    {
        _slots.Wait(ct);
        return Take();
    }

    public bool TryRent(out AlignedBuffer? buf)
    {
        if (_slots.Wait(0)) { buf = Take(); return true; }
        buf = null;
        return false;
    }

    private AlignedBuffer Take()
    {
        if (_free.TryTake(out var b)) return b;
        b = new AlignedBuffer(ChunkSize);
        _all.Add(b);
        return b;
    }

    public void Return(AlignedBuffer buf)
    {
        _free.Add(buf);
        _slots.Release();
    }

    public void Dispose()
    {
        foreach (var b in _all) ((IDisposable)b).Dispose();
        _slots.Dispose();
    }
}
