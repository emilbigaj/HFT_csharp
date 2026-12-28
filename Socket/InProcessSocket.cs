using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Tools;

namespace Socket;

/// Hands messages from any thread of this process to one reader thread: the sockets' seqlocked ring (Protocol.cs) over private
/// memory, so the reader takes a message only once it is written whole, and reads it as it reads a client's socket. Writers serialise
/// on its spinlock; the reader takes no lock and looks at the ring only when the written count moved (the ring's own empty check costs
/// 2 ns). Write is cold, TryRead hot; neither allocates. A writer waits while the ring is full, so no message is ever overwritten
/// unread (see Spec.md "The injection queue is the sockets' ring").
public sealed unsafe class InProcessSocket : IDisposable
{
    private readonly byte* _ring;                    // zeroed, 64-byte aligned; freed by Dispose
    private readonly int _capacity;                  // messages the ring holds; a writer waits while this many are unread
    private readonly int _maxMessageLength;          // bytes; every entry's room is counted as this much
    private readonly WriteOnlySocket _writeOnlySocket;
    private readonly ReadOnlySocket _readOnlySocket;
    private InProcessSocketCounts _socketCounts;
    private bool _isDisposed;

    /// A zeroed ring of capacity messages, each of at most maxMessageLength bytes. Why zeroed: the ring reads a zero sequence as empty.
    public InProcessSocket(string name, int capacity, int maxMessageLength)
    {
        _capacity = capacity;
        _maxMessageLength = maxMessageLength;
        // Why 2 spare entries: the ring's last entry only ever holds the wrap marker, and each write clears the next entry's header
        int ringLength = Protocol.GetAlignedEntryLength(maxMessageLength) * (capacity + 2);
        _ring = (byte*)NativeMemory.AlignedAlloc((nuint)ringLength, Protocol.CacheLine);
        NativeMemory.Clear(_ring, (nuint)ringLength);
        _writeOnlySocket = new WriteOnlySocket(name, new SharedMemoryView(_ring, ringLength, Access.Write));
        _readOnlySocket = new ReadOnlySocket(name, new SharedMemoryView(_ring, ringLength, Access.Read));
    }

    /// Writes the message and publishes it, serialised with the other writers; waits while the ring is full. Any thread of this process.
    public void Write<T>(in T value) where T : unmanaged
    {
        // Step 1: take the writers' lock, then wait for room
        if (Unsafe.SizeOf<T>() > _maxMessageLength)
            throw new ArgumentException($"InProcessSocket.Write: a {typeof(T).Name} is {Unsafe.SizeOf<T>()} bytes, must be at most {_maxMessageLength}; make the socket with room for it", nameof(value));
        using RAIISpinLock spinLock = new(ref _socketCounts.WriteLock);
        // Why sleep, not spin: the writer shares housekeeping cores; a full ring means the reader stopped, so speed gains nothing (see Spec.md)
        while (_socketCounts.WrittenCount - Volatile.Read(ref _socketCounts.ReadCount) == _capacity)
            Thread.Sleep(1);

        // Step 2: publish the message, then the count. Why after: the reader looks only once the count moves
        _writeOnlySocket.Write(in value);
        Volatile.Write(ref _socketCounts.WrittenCount, _socketCounts.WrittenCount + 1);
    }

    /// The next message, as a client's socket gives it: a copy in the reader's own buffer, good until the next read; Empty when none is
    /// waiting. The reader thread only.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadStatus TryRead(out ReadOnlySpan<byte> rdst)
    {
        // Step 1: everything written is read: skip the ring
        long readCount = _socketCounts.ReadCount;
        if (Volatile.Read(ref _socketCounts.WrittenCount) == readCount)
        {
            rdst = default;
            return ReadStatus.Empty;
        }

        // Step 2: the count moved only after the message was published, and no writer laps, so the next entry is it
        ReadStatus readStatus = _readOnlySocket.TryRead(out rdst);
        if (readStatus == ReadStatus.New)   // Why the test: always so while no writer laps; else retried next loop, not counted
            Volatile.Write(ref _socketCounts.ReadCount, readCount + 1);   // Why per read: the writers wait on it
        return readStatus;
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
    [FieldOffset(72)] public long WrittenCount;   // messages written; writers only, under WriteLock
    [FieldOffset(128)] public long ReadCount;     // messages read; the reader only, read by writers waiting for room
}
