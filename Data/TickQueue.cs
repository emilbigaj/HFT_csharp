//BEGIN_FILE HFT/Data/TickQueue.cs
using System;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Tools;

namespace Data
{
    /// Fills each file queue's ring from its file, one thread per file, which sleeps 1 ms whenever its ring is full.
    /// Background threads, off the clock thread; started while the backtest loads, so the threads are startup allocations.
    public sealed class TickQueueManager
    {
        private int _threadsCount;           // workers still filling; Stop waits for 0
        private volatile bool _isStopping;   // set once by Stop: a worker leaves at its next wake instead of filling

        /// Starts the thread that fills this queue until its file ends or Stop is called.
        public void Add(TickQueue tickQueue)
        {
            Interlocked.Increment(ref _threadsCount);
            Thread thread = new Thread(() => FillUntilEndOfStream(tickQueue))
            {
                IsBackground = true,
                Name = "TickQueueWorker"
            };
            thread.Start();
        }

        /// Stops every worker and returns once none is filling a queue, so the files behind the queues can be closed.
        public void Stop()
        {
            _isStopping = true;
            while (Volatile.Read(ref _threadsCount) > 0)
                Thread.Sleep(1);
        }

        /// Tops the ring up and sleeps while it is full; returns at the end of the file, once Stop is called, or where the file is broken.
        private void FillUntilEndOfStream(TickQueue tickQueue)
        {
            try
            {
                while (!_isStopping && tickQueue.TryFill())   // Why sleep: a full ring needs nothing until the clock thread reads (see Spec.md "Backtest file reading and merge")
                    Thread.Sleep(1);
            }
            catch (Exception exception)
            {
                tickQueue.Fail(exception);   // Why handed on: this thread reads ahead, and the run has to end where the file is broken (see Spec.md "Broken tick data")
            }
            Interlocked.Decrement(ref _threadsCount);
        }
    }

    // Where a file queue's front event comes in the merge: by exchange time, and at one exchange time a trade ahead of anything else,
    // as the live feed sends a trade ahead of the book message that tells the same change (see Spec.md "A trade moves the book").
    public readonly record struct TickMergeKey(Timestamp ExchangeTimestamp, bool IsTrade) : IComparable<TickMergeKey>
    {
        public int CompareTo(TickMergeKey other)
        {
            int comparison = ExchangeTimestamp.CompareTo(other.ExchangeTimestamp);
            return comparison != 0 ? comparison : other.IsTrade.CompareTo(IsTrade);
        }

        // The key of the event with this header.
        public static TickMergeKey FromTickHeader(in TickHeader tickHeader) => new(tickHeader.ExchangeTimestamp, IsTrade: tickHeader.TickType == TickType.Trade);
    }

    // The file queues merged in exchange-time order, a trade first at one exchange time: each queue with its front event's key in a small array, the earliest
    // found by a scan, the event read in place from the queue's ring. Single consumer: the clock thread (see Simulator/spec.txt).
    public sealed class TickMerge
    {
        // One file queue and where its front event comes in the merge.
        private struct TickMergeEntry
        {
            public TickQueue TickQueue;
            public TickMergeKey FrontTickMergeKey;
            public ulong EnqueueOrder;   // when the front was keyed: at one key the queue keyed first goes first, as in the heap before (see spec.txt)

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public readonly bool IsBefore(in TickMergeEntry other)
            {
                int comparison = FrontTickMergeKey.CompareTo(other.FrontTickMergeKey);
                return comparison < 0 || (comparison == 0 && EnqueueOrder < other.EnqueueOrder);
            }
        }

        private TickMergeEntry[] _tickMergeEntries = new TickMergeEntry[16];
        private int _tickMergeEntriesCount;
        private ulong _enqueueCounter;   // the next EnqueueOrder

        // Adds a file queue once its first event is in its ring (TryPeek waits for the producer); a queue at end of stream is not added.
        public void Add(TickQueue tickQueue)
        {
            if (_tickMergeEntriesCount == _tickMergeEntries.Length)
                Array.Resize(ref _tickMergeEntries, 2 * _tickMergeEntriesCount);
            ref TickMergeEntry tickMergeEntry = ref _tickMergeEntries[_tickMergeEntriesCount];
            tickMergeEntry.TickQueue = tickQueue;
            if (TryKeyFront(ref tickMergeEntry))
                _tickMergeEntriesCount++;
        }

        // The earliest front event, in its file queue's ring: valid until Dequeue.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryPeek(out ReadOnlySpan<byte> src)
        {
            int frontIndex = GetFrontIndex();
            if (frontIndex >= 0)
                return _tickMergeEntries[frontIndex].TickQueue.TryPeek(out src);
            src = default;
            return false;
        }

        // Consumes the earliest front event and re-keys its queue by the event behind it; a queue at end of stream leaves the merge.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Dequeue()
        {
            int frontIndex = GetFrontIndex();
            if (frontIndex < 0)
                throw new InvalidOperationException("TickMerge.Dequeue: nothing to dequeue");
            ref TickMergeEntry tickMergeEntry = ref _tickMergeEntries[frontIndex];
            tickMergeEntry.TickQueue.TryDequeue();
            if (!TryKeyFront(ref tickMergeEntry))
                tickMergeEntry = _tickMergeEntries[--_tickMergeEntriesCount];   // Why a swap is safe: the order is by key and EnqueueOrder, never by slot
        }

        // Keys the entry by its queue's front event; false at end of stream.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryKeyFront(ref TickMergeEntry tickMergeEntry)
        {
            if (!tickMergeEntry.TickQueue.TryPeek(out ReadOnlySpan<byte> src))
                return false;
            ref readonly TickHeader tickHeader = ref MemoryMarshal.AsRef<TickHeader>(src);
            tickMergeEntry.FrontTickMergeKey = TickMergeKey.FromTickHeader(in tickHeader);
            tickMergeEntry.EnqueueOrder = _enqueueCounter++;
            return true;
        }

        // The slot of the earliest front; -1 once every queue has ended.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int GetFrontIndex()
        {
            int frontIndex = -1;
            for (int entryIndex = 0; entryIndex < _tickMergeEntriesCount; entryIndex++)
                if (frontIndex < 0 || _tickMergeEntries[entryIndex].IsBefore(in _tickMergeEntries[frontIndex]))
                    frontIndex = entryIndex;
            return frontIndex;
        }
    }

    public class TickHistoryTickQueue : TickQueue
    {
        private readonly TickHistoryReader _tickHistoryReader;
        public int InstrumentId { get; }
        public TickHistoryTickQueue(TickHistoryReader tickHistoryReader, int instrumentId, int capacity) : base(capacity)
        {
            InstrumentId = instrumentId;
            _tickHistoryReader = tickHistoryReader;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        protected override int MoveNext(Span<byte> dst, out TickType tickType)
        {
            int bytesNeeded = _tickHistoryReader.MoveNext(dst, out tickType);
            if (bytesNeeded > 0)
            {
                ref TickHeader tickHeader = ref MemoryMarshal.AsRef<TickHeader>(dst);
                tickHeader.InstrumentId = InstrumentId;
            }
            return bytesNeeded;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        protected override void ReadTick(Span<byte> dst)
        {
            _tickHistoryReader.ReadTick(dst);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        protected override void ReadTrade(Span<byte> dst)
        {
            _tickHistoryReader.ReadTrade(dst);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        protected override void ReadMarketByPrice(Span<byte> dst)
        {
            _tickHistoryReader.ReadMarketByPrice(dst);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        protected override void ReadMarketByOrder(Span<byte> dst)
        {
            _tickHistoryReader.ReadMarketByOrder(dst);
        }

        public override void Dispose()
        {
            base.Dispose();
            _tickHistoryReader.Dispose();
        }
    }


    public abstract class TickQueue : IDisposable
    {
        public TickQueue(int capacity)
        {
            _capacity = Tools.Tools.NextPowerOfTwo(capacity);
            _mask = _capacity - 1;
            unsafe
            {
                _ring = (byte*)NativeMemory.Alloc((nuint)_capacity); // unmanaged allocation
                for (nuint i = 0; i < (nuint)_capacity; i++)
                    _ring[i] = 0;
            }
        }

        private ulong _writeCount = 0;  // producer only increments
        public ulong WriteCount
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get { return Volatile.Read(ref _writeCount); }
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private set { Volatile.Write(ref _writeCount, value); }
        }

        private ulong _readCount = 0;   // consumer only increments
        public ulong ReadCount
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get { return Volatile.Read(ref _readCount); }
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private set { Volatile.Write(ref _readCount, value); }
        }

        private bool _endOfStream = false;
        public bool EndOfStream
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get { return Volatile.Read(ref _endOfStream); }
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private set { Volatile.Write(ref _endOfStream, value); }
        }

        private volatile Exception? _exception;   // what stopped the file's reading; set by the worker before EndOfStream, null again once the consumer was told

        /// Ends the queue where its file cannot be read on: the consumer still gets every event before that, then this exception, once.
        internal void Fail(Exception exception)
        {
            _exception = exception;
            EndOfStream = true;
        }

        // Tells the consumer, once, what stopped the file's reading
        private void ThrowIfFailed()
        {
            Exception? exception = _exception;
            _exception = null;
            if (exception != null)
                ExceptionDispatchInfo.Throw(exception);
        }

        private int _bytesRead = 0;
        public int BytesRead
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get { return Volatile.Read(ref _bytesRead); }
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private set { Volatile.Write(ref _bytesRead, value); }
        }

        private int _bytesNeeded = 0;
        public int BytesNeeded
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get { return Volatile.Read(ref _bytesNeeded); }
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private set { Volatile.Write(ref _bytesNeeded, value); }
        }


        private readonly int _capacity;       // power of two
        private readonly int _mask;           // _capacity - 1
        private unsafe byte* _ring;
        private bool _disposed = false;
        private object _lock = new object();
        public virtual void Dispose()
        {
            lock (_lock)
            {
                if (!_disposed)
                {
                    _disposed = true;
                    unsafe
                    {
                        NativeMemory.Free(_ring);
                    }
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryPeek(out ReadOnlySpan<byte> dst)
        {
            SpinWait spinner = default;
            while (true)
            {
                bool isEndOfStream = EndOfStream;   // Why before IsEmpty: read after it, an event written just before the end would be missed
                if (!IsEmpty)
                    break;

                if (isEndOfStream)
                {
                    ThrowIfFailed();
                    dst = default;
                    return false;
                }

                if (spinner.Count > 20)
                    Thread.Yield();
                spinner.SpinOnce();
            }

            int readIndex = ReadIndex;
            unsafe
            {
                byte* readPtr = &_ring[readIndex];
                int sizeOf = GetSizeOf(ref readPtr);
                dst = new ReadOnlySpan<byte>(readPtr + sizeof(int), sizeOf);
                BytesRead = dst.Length + sizeof(int);
                return true;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryDequeue()
        {
            if (BytesRead != 0)
            {
                ReadCount += (ulong)BytesRead;
                BytesRead = 0;
                return true;
            }
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private unsafe int GetSizeOf(ref byte* readPtr)
        {
            int free = (int)(_ring + _capacity - readPtr);
            int sizeOf = free < sizeof(int) ? -1 : *(int*)readPtr;
            if (sizeOf == -1) //wrap
            {
                ReadCount += (ulong)free;
                readPtr = _ring;
                SpinWait spinner = default;
                while (IsEmpty)
                {
                    ThrowIfFailed();   // Why: a file can break between this wrap and the event behind it
                    if (spinner.Count > 20)
                        Thread.Yield();
                    spinner.SpinOnce();
                }
                sizeOf = *(int*)readPtr;
            }
            return sizeOf;
        }



        protected int WriteIndex
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get { return (int)(_writeCount & (ulong)_mask); }
        }
        protected int ReadIndex
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get { return (int)(_readCount & (ulong)_mask); }
        }

        public bool IsEmpty
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get { return Count == 0; }
        }

        public int Count
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get { return (int)(WriteCount - ReadCount); }
        }

        public bool IsFull
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get { return Count == _capacity; }
        }


        private byte[] _header = new byte[64];

        // return true if filled all that it can
        public bool TryFill()
        {
            while (true)
            {
                int bytesNeeded = BytesNeeded;

                if (bytesNeeded == 0)
                    BytesNeeded = bytesNeeded = MoveNext(_header, out TickType tickType);


                if (bytesNeeded > _capacity)
                    throw new InvalidOperationException($"{GetType()}.TryFill(): _bytesNeeded {bytesNeeded} > _capacity {_capacity}");

                if (bytesNeeded <= 0)
                {
                    EndOfStream = true;
                    return false;
                }

                if (IsFull)
                    return true;

                int writeIndex = WriteIndex;
                int readIndex = ReadIndex;
                int free = 0;
                if (writeIndex >= readIndex) //since we already exit on full this is the case where reader caught up
                {
                    free = _capacity - writeIndex;
                    if (free < bytesNeeded + sizeof(int)) // wrap
                    {
                        if (free >= sizeof(int))
                        {
                            unsafe
                            {
                                byte* writePtr = _ring + writeIndex;
                                *(int*)writePtr = -1;
                            }
                        }
                        WriteCount += (ulong)free;
                        writeIndex = WriteIndex;
                        free = readIndex - writeIndex;
                    }
                }
                else
                {
                    free = readIndex - writeIndex;
                }

                if (free < bytesNeeded + sizeof(int))
                    return true;



                Span<byte> dst;
                unsafe
                {
                    byte* writePtr = _ring + writeIndex;
                    *(int*)writePtr = bytesNeeded;
                    dst = new Span<byte>(writePtr + sizeof(int), bytesNeeded);
                    ref TickHeader tickHeader = ref MemoryMarshal.AsRef<TickHeader>(_header.AsSpan());

                    if (tickHeader.TickType == TickType.GenericTick)
                    {
                        _header.AsSpan().Slice(0, Unsafe.SizeOf<Tick>()).CopyTo(dst);
                        ReadTick(dst);
                    }
                    else if (tickHeader.TickType == TickType.Trade)
                    {
                        _header.AsSpan().Slice(0, Unsafe.SizeOf<Trade>()).CopyTo(dst);
                        ReadTrade(dst);
                    }
                    else if (tickHeader.TickType == TickType.MarketByPriceUpdate || tickHeader.TickType == TickType.MarketByPriceSnapshot)
                    {
                        _header.AsSpan().Slice(0, Unsafe.SizeOf<MarketByPrice>()).CopyTo(dst);
                        ReadMarketByPrice(dst);
                    }
                    else if (tickHeader.TickType == TickType.MarketByOrderUpdate || tickHeader.TickType == TickType.MarketByOrderSnapshot)
                    {
                        _header.AsSpan().Slice(0, Unsafe.SizeOf<MarketByOrder>()).CopyTo(dst);
                        ReadMarketByOrder(dst);
                    }
                    else
                        throw new NotImplementedException($"Unsupported TickType: {tickHeader.TickType}");

                    Volatile.Write(ref _writeCount, _writeCount + (ulong)(bytesNeeded + sizeof(int)));
                    BytesNeeded = 0;
                }
            }
        }

        protected abstract int MoveNext(Span<byte> dst, out TickType tickType);
        protected abstract void ReadTick(Span<byte> dst);
        protected abstract void ReadTrade(Span<byte> dst);
        protected abstract void ReadMarketByPrice(Span<byte> dst);
        protected abstract void ReadMarketByOrder(Span<byte> dst);

    }
}

//END_FILE HFT/Data/TickQueue.cs