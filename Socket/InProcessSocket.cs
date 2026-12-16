using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Tools;

namespace Socket;

/// Hands unmanaged values from any thread of this process to one reader thread: the sockets' seqlocked ring (Protocol.cs)
/// over private memory, so the reader takes a value only once it is written whole. Writers serialise on its spinlock; the
/// reader takes no lock and looks at the ring only when the written count moved (the ring's own empty check costs 2 ns).
/// Write is cold, TryRead hot; neither allocates. A writer a whole lap ahead overwrites the oldest unread values (see
/// Spec.md "The injection queue is the sockets' ring").
public sealed unsafe class InProcessSocket<T> : IDisposable where T : unmanaged
{
    private readonly byte* _ring;                    // zeroed, 64-byte aligned; freed by Dispose
    private readonly WriteOnlySocket _writeOnlySocket;
    private readonly ReadOnlySocket _readOnlySocket;
    private InProcessSocketCounts _socketCounts;
    private bool _isDisposed;

    /// A zeroed ring of capacity values. Why zeroed: the ring reads a zero sequence as empty.
    public InProcessSocket(string name, int capacity)
    {
        int ringLength = Protocol.GetAlignedEntryLength(Unsafe.SizeOf<T>()) * capacity;
        _ring = (byte*)NativeMemory.AlignedAlloc((nuint)ringLength, Protocol.CacheLine);
        NativeMemory.Clear(_ring, (nuint)ringLength);
        _writeOnlySocket = new WriteOnlySocket(name, new SharedMemoryView(_ring, ringLength, Access.Write));
        _readOnlySocket = new ReadOnlySocket(name, new SharedMemoryView(_ring, ringLength, Access.Read));
    }

    /// Writes the value and publishes it, serialised with the other writers. Any thread of this process.
    public void Write(in T value)
    {
        using RAIISpinLock spinLock = new(ref _socketCounts.WriteLock);
        _writeOnlySocket.Write(in value);
        Volatile.Write(ref _socketCounts.WrittenCount, _socketCounts.WrittenCount + 1);   // Why after: the reader looks only once the count moves
    }

    /// Copies the next value out; false when none is waiting. The reader thread only.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryRead(out T value)
    {
        // Step 1: nothing written since the last drain: skip the ring
        long writtenCount = Volatile.Read(ref _socketCounts.WrittenCount);
        if (writtenCount == _socketCounts.ReadCount)
        {
            value = default;
            return false;
        }

        // Step 2: the next value; once the ring is empty, drained up to the count read in step 1
        if (_readOnlySocket.TryRead(out ReadOnlySpan<byte> rdst) == ReadStatus.New)
        {
            value = MemoryMarshal.Read<T>(rdst);
            return true;
        }
        _socketCounts.ReadCount = writtenCount;
        value = default;
        return false;
    }

    /// Frees the ring; the reader and every writer must have stopped.
    public void Dispose()
    {
        if (_isDisposed)
            return;
        _isDisposed = true;
        _writeOnlySocket.Dispose();
        _readOnlySocket.Dispose();
        NativeMemory.AlignedFree(_ring);
    }
}

// InProcessSocket's lock and counts, each pair on its own cache line. Why the padding: the reader reads WrittenCount every
// loop, so no neighbour's write may share its line. Why not nested: the runtime refuses explicit layout in a generic type
[StructLayout(LayoutKind.Explicit, Size = 192)]
internal struct InProcessSocketCounts
{
    [FieldOffset(64)] public bool WriteLock;      // writers only
    [FieldOffset(72)] public long WrittenCount;   // values written; writers only, under WriteLock
    [FieldOffset(128)] public long ReadCount;     // the written count the reader last drained to; the reader only
}
