using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Tools;
using ZstdSharp;


namespace Data;

[RegisterJson]
public enum Format : byte
{
    zstd = 0,
    csv = 1,
}

[RegisterJson]
public enum Frequency : int
{
    Tick = 0,
    MS = 1,
    MS10 = 10,
    MS100 = 100,
    Second = 1_000,
    Minute = 60_000,
}

[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 64)]
[RegisterJson]
public struct TickHistoryHeader
{
    public long Position;
    public long PositionOfTomorrow;
    public long PositionOfYesterday;
    public long Length => Math.Max(0, PositionOfTomorrow - Position - Unsafe.SizeOf<TickHistoryHeader>());

    public Timestamp ExchangeTimestamp;
    public ulong PriorityId;
    public int Ticks;
    public int Quantity;

    public override string ToString()
    {
        return Json.Serialize(this);
    }
}

/// How a tick file ended: where its footer stood and every byte from there on. TickHistory.RestoreEnd puts the file back to it.
public readonly record struct TickHistoryEnd(long FooterPosition, byte[] FooterBytes);

[RegisterJson]
public class TickHistorySearch
{
    public InstrumentType? InstrumentType { get; set; }
    public string? Exchange { get; set; }
    public string? Root { get; set; }
    public string? Ticker { get; set; }
    public Frequency? Frequency { get; set; }
    public Format? Format { get; set; }
    public TickType? TickType { get; set; }

    public FileSystemPath DirectoryPath { get; set; } = @"Z:\TickHistory";

    public override string ToString()
    {
        return Json.Serialize(this);
    }


    /// Every tick history file in the search's folder that matches its filters, by file name; none when the folder is missing.
    /// Throws on a file that does not parse. Cold path: startup only.
    public static List<TickHistory> Search(TickHistorySearch search)
    {
        if (search is null)
            throw new ArgumentNullException(nameof(search));

        Console.WriteLine($"TickHistorySearch::Search({Json.SerializeToLine(search)})");


        List<TickHistory> _results = new List<TickHistory>(16);

        if (string.IsNullOrWhiteSpace(search.DirectoryPath) || !Directory.Exists(search.DirectoryPath))
            return _results;


        // Bound concurrency: IO-bound, so > CPU count helps, but cap to avoid storage saturation
        ParallelOptions parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Min(16, LowLatency.HouseKeepingCores.Length)
        };

        string[] filePaths = Directory.GetFiles(search.DirectoryPath, "*.zstd");

        object resultsLock = new object();

        // Each thread gathers its own matches and takes the lock once, at its end
        Parallel.ForEach<string, List<TickHistory>>(filePaths, parallelOptions, () => new List<TickHistory>(64), (string filePath, ParallelLoopState loopState, List<TickHistory> threadResults) =>
        {
            TickHistory tickHistory;
            try
            {
                tickHistory = TickHistory.FromFilePath(filePath);
            }
            catch (Exception exception)
            {
                Console.WriteLine($"TickHistorySearch.Search() Failed to parse: {filePath}");
                Console.WriteLine(exception.ToString());
                throw;
            }

            // --- Apply filters (only when specified) ---
            // InstrumentType
            if (search.InstrumentType.HasValue && tickHistory.Symbology.InstrumentType != search.InstrumentType.Value)
                return threadResults;

            if (search.TickType.HasValue && tickHistory.TickType != search.TickType.Value)
                return threadResults;

            // Ticker (case-insensitive)
            if (!string.IsNullOrWhiteSpace(search.Ticker) &&
                !tickHistory.Symbology.Ticker.Equals(search.Ticker, StringComparison.OrdinalIgnoreCase))
                return threadResults;

            // Exchange (case-insensitive)
            if (!string.IsNullOrWhiteSpace(search.Exchange) &&
                !tickHistory.Symbology.Exchange.Equals(search.Exchange, StringComparison.OrdinalIgnoreCase))
                return threadResults;

            // RootSymbol (maps to Symbology.Root) (case-insensitive)
            if (!string.IsNullOrWhiteSpace(search.Root) &&
                !tickHistory.Symbology.Root.Equals(search.Root, StringComparison.OrdinalIgnoreCase))
                return threadResults;

            // Frequency
            if (search.Frequency.HasValue && tickHistory.Frequency != search.Frequency.Value)
                return threadResults;

            // Format
            if (search.Format.HasValue && tickHistory.Format != search.Format.Value)
                return threadResults;

            threadResults.Add(tickHistory);

            return threadResults;
        },
        (List<TickHistory> threadResults) =>
        {
            lock (resultsLock)
                _results.AddRange(threadResults);
        });

        _results.Sort((TickHistory left, TickHistory right) => string.CompareOrdinal(left.FileName, right.FileName));

        return _results;
    }
}

// Data layout:
// [ TickHistoryHeader | Zstd Data | TickHistoryHeader ... ]
// All writes end with a write of TickHistoryHeader for tomorrow. Therefore GetLastTime stamp is a matter of reading the lastheader.Timestmap
public class TickHistoryWriter : IDisposable
{
    private readonly FastArrayPool<byte> _byteArrayPool = new FastArrayPool<byte>();
    private MarketByPrice64 _mpb64 = new MarketByPrice64();
    private MarketByOrderBook _mbob = new MarketByOrderBook();

    private bool _isDisposed = false;
    public override string ToString() => $"TickHistoryWriter {TickHistory.FilePath}";
    private readonly FileStream _fileStream;
    private CompressionStream _compressionStream = null!;
    public TickHistory TickHistory { get; }

    private TickHistoryHeader _tomorrow = default;
    private TickHistoryHeader _today = default;
    public long Count { get; private set; } = 0;

    // One past the highest Add PriorityId written; each day header carries it as its base, so the footer seeds the next id to issue (see Spec.md).
    private ulong _nextPriorityId = 0;

    // Cancelled on Dispose: left registered, the exit queue keeps every writer ever opened (and its book) alive for the life of the process.
    private readonly Application.ExitAction _exitAction;

    public TickHistoryWriter(TickHistory tickHistory)
    {
        TickHistory = tickHistory;
        _ = tickHistory.Compressor; // init compressor
        Directory.CreateDirectory(Path.GetDirectoryName(tickHistory.FilePath)!);
        _fileStream = new FileStream(tickHistory.FilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, 4096, FileOptions.SequentialScan);
        // Why after the open: a file another process holds throws there, and an exit action already registered would then dispose a writer with no file
        _exitAction = Application.AddExitAction($"Dispose {this}", Dispose);
        SetHeaders();
    }
    // Everytime a chunk
    private void SetHeaders()
    {
        if (_fileStream.Length > 0)
        {
            TickHistory.Navigate(_fileStream, ref _tomorrow, Timestamp.MaxValue);
            _nextPriorityId = _tomorrow.PriorityId;   // the footer carries the next id to issue
            if (TickHistory.TickType == TickType.MarketByPrice)
            {
                LimitedStream limitedStream = new LimitedStream(_fileStream, _fileStream.Length - _fileStream.Position);
                using Decompressor decompressor = TickHistory.NewDecompressor();
                DecompressionStream decompressionStream = new DecompressionStream(limitedStream, decompressor);
                Span<byte> header = stackalloc byte[64];
                int bytesNeeded = TickHistory.MoveNext(_fileStream, decompressor, ref limitedStream, ref decompressionStream, ref _tomorrow, header, out TickType tickType);
                Span<byte> dst = stackalloc byte[bytesNeeded];
                header[..Math.Min(header.Length, dst.Length)].CopyTo(dst);
                ref MarketByPrice mbp = ref MemoryMarshal.AsRef<MarketByPrice>(dst);
                TickHistory.ReadExact(decompressionStream, dst.Slice(Unsafe.SizeOf<MarketByPrice>(), mbp.SizeOfLevels()));
                TickHistoryHeader tomorrowCopy = _tomorrow;
                TickHistory.RestoreMarketByPrice(ref tomorrowCopy, dst);
                _mpb64.TrySet(dst);
                limitedStream.Dispose();
                decompressionStream.Dispose();
            }
            else if (TickHistory.TickType == TickType.MarketByOrder)
            {
                LimitedStream limitedStream = new LimitedStream(_fileStream, _fileStream.Length - _fileStream.Position);
                using Decompressor decompressor = TickHistory.NewDecompressor();
                DecompressionStream decompressionStream = new DecompressionStream(limitedStream, decompressor);
                Span<byte> header = stackalloc byte[64];
                int bytesNeeded = TickHistory.MoveNext(_fileStream, decompressor, ref limitedStream, ref decompressionStream, ref _tomorrow, header, out TickType tickType);
                byte[] rented = _byteArrayPool.Rent(bytesNeeded);   // MBO snapshots are MBs: rent, not stackalloc
                Span<byte> dst = rented.AsSpan(0, bytesNeeded);
                header[..Math.Min(header.Length, dst.Length)].CopyTo(dst);
                ref MarketByOrder mbo = ref MemoryMarshal.AsRef<MarketByOrder>(dst);
                TickHistory.ReadExact(decompressionStream, dst.Slice(Unsafe.SizeOf<MarketByOrder>(), mbo.SizeOfOrders()));
                TickHistoryHeader tomorrowCopy = _tomorrow;
                TickHistory.RestoreMarketByOrder(ref tomorrowCopy, dst);
                _mbob.Apply(dst);
                _byteArrayPool.Return(rented);
                limitedStream.Dispose();
                decompressionStream.Dispose();
            }
            _fileStream.Position = _tomorrow.PositionOfYesterday;
            _today = TickHistory.ReadHeader(_fileStream);
            _fileStream.Position = _tomorrow.Position;
            // no compression stream yet: a never-written stream would emit an empty frame on dispose, shifting the rollover rewrite off its committed bytes
        }
    }

    


    // Remember we always write the current Timestamp to Tomorrow not Today! so that when tomorrow is written it has the lastTimestmap
    public void WriteTick(in Tick tick)
    {
        Tick copy = tick;
        EnsureHeader(copy.TickHeader.ExchangeTimestamp);
        if (copy.TickHeader.TickType != TickType.GenericTick)
            throw new NotSupportedException($"WriteTick does not support TickType {copy.TickHeader.TickType}");
        TickHistory.DeltaHeader(ref _tomorrow, ref copy.TickHeader);   // header-only: their other fields are stored as they are
        _compressionStream.Write(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref copy, 1)));
        Count++;
    }

    // [ Trade | levels[] ] must be in this format
    public void WriteTrade(Span<byte> bytes)
    {
        ref Trade trade = ref MemoryMarshal.AsRef<Trade>(bytes);

        Span<byte> copy = stackalloc byte[trade.SizeOf()];
        bytes.Slice(0, copy.Length).CopyTo(copy);

        EnsureHeader(trade.TickHeader.ExchangeTimestamp);

        TickHistory.DeltaTrade(ref _tomorrow, copy);
        _compressionStream.Write(copy);
        Count++;
    }

    // [ MarketByPrice | bids[] | asks[] ] must be in this format
    public void WriteMarketByPrice(Span<byte> bytes)
    {
        ref MarketByPrice mbp = ref MemoryMarshal.AsRef<MarketByPrice>(bytes);

        Span<byte> copy = stackalloc byte[mbp.SizeOf()];
        bytes.Slice(0, copy.Length).CopyTo(copy);

        EnsureHeader(mbp.TickHeader.ExchangeTimestamp);

        if (!_mpb64.TrySet(copy))
            return;

        TickHistory.DeltaMarketByPrice(ref _tomorrow, copy);
        _compressionStream.Write(copy);
        Count++;
    }

    // [ MarketByOrder | bidOrders[] | askOrders[] ] must be in this format
    public void WriteMarketByOrder(Span<byte> bytes)
    {
        ref MarketByOrder mbo = ref MemoryMarshal.AsRef<MarketByOrder>(bytes);

        byte[] rented = _byteArrayPool.Rent(mbo.SizeOf());   // snapshots are MBs: rent, not stackalloc
        Span<byte> copy = rented.AsSpan(0, mbo.SizeOf());
        bytes.Slice(0, copy.Length).CopyTo(copy);

        EnsureHeader(mbo.TickHeader.ExchangeTimestamp);

        _mbob.Apply(copy);

        // Before the ids become deltas: only an Add issues an id; trades (id 0) and removals of older orders never lower it.
        foreach (Order order in mbo.BidsAsSpan(copy)) if (order.OrderAction == MarketByOrderAction.Add) _nextPriorityId = Math.Max(_nextPriorityId, order.PriorityId + 1);
        foreach (Order order in mbo.AsksAsSpan(copy)) if (order.OrderAction == MarketByOrderAction.Add) _nextPriorityId = Math.Max(_nextPriorityId, order.PriorityId + 1);

        TickHistory.DeltaMarketByOrder(ref _tomorrow, copy);
        _compressionStream.Write(copy);
        _byteArrayPool.Return(rented);
        Count++;
    }

    private void WriteSnapshot(Timestamp timestamp)
    {
        if (TickHistory.TickType == TickType.MarketByPrice)
        {
            byte[] bytes = _byteArrayPool.Rent(MarketByPrice.SizeOf(_mpb64.BidsCount, _mpb64.AsksCount));
            Span<byte> src = bytes;
            ref MarketByPrice mbp = ref _mpb64.CopyToSnapshot(0, ref src);

            mbp.TickHeader.ExchangeTimestamp = timestamp;
            mbp.TickHeader.SendingTimestamp = timestamp;
            mbp.TickHeader.NicTimestamp = timestamp;
            WriteMarketByPrice(src);
            _byteArrayPool.Return(bytes);
        }
        else if (TickHistory.TickType == TickType.MarketByOrder)
        {
            byte[] bytes = _byteArrayPool.Rent(MarketByOrder.SizeOf(_mbob.BidsCount, _mbob.AsksCount));
            ref MarketByOrder mbo = ref _mbob.CopyToSnapshot(0, bytes);
            
            Span<byte> src = bytes.AsSpan(0, mbo.SizeOf());
            mbo.TickHeader.ExchangeTimestamp = timestamp;
            mbo.TickHeader.SendingTimestamp = timestamp;
            mbo.TickHeader.NicTimestamp = timestamp;
            WriteMarketByOrder(src);
            _byteArrayPool.Return(bytes);
        }
    }

    private void EnsureHeader(Timestamp timestamp)
    {
        // Why here: every write passes it before its first byte, so a broken file is never made (see Spec.md "Broken tick data")
        if (timestamp < _tomorrow.ExchangeTimestamp)
            throw new InvalidDataException($"TickHistoryWriter.EnsureHeader: {TickHistory.FilePath}: the next message is at {timestamp}, must not be earlier than the last one at {_tomorrow.ExchangeTimestamp}; the source has to write its messages in time order");

        if (_fileStream.Position == 0)
        {
            _today = new TickHistoryHeader
            {
                Position = 0,
                PositionOfYesterday = -1,
                Ticks = 0,
                Quantity = 0,
                ExchangeTimestamp = timestamp.Date,
                PriorityId = 0,
                PositionOfTomorrow = -1,
            };
            TickHistory.WriteHeader(_fileStream, _today);
            _tomorrow = _today;
            _tomorrow.PositionOfYesterday = _today.Position;
            _tomorrow.Position = -1;
        }
        else if (timestamp.Date > _tomorrow.ExchangeTimestamp.Date)
        {
            WriteTomorrowHeader(timestamp.Date);
        }
        _compressionStream ??= new CompressionStream(_fileStream, TickHistory.Compressor);
    }

    private void WriteTomorrowHeader(Timestamp date)
    {
        // finalize yesterday block (null after a resume: nothing was written, nothing to finalize)
        _compressionStream?.Flush();
        _compressionStream?.Dispose();

        _today.PositionOfTomorrow = _fileStream.Position;
        long fsPosition = _fileStream.Position;
        TickHistory.WriteHeader(_fileStream, in _today);
        _fileStream.Position = fsPosition;

        _tomorrow.ExchangeTimestamp = date;
        _tomorrow.Position = _fileStream.Position;
        _tomorrow.PositionOfYesterday = _today.Position;
        _tomorrow.PositionOfTomorrow = -1;
        _tomorrow.PriorityId = _nextPriorityId;   // the day's delta base: the reader decodes from the header, so the writer may pick it
        TickHistory.WriteHeader(_fileStream, in _tomorrow);

        _today = _tomorrow;

        _compressionStream = new CompressionStream(_fileStream, TickHistory.Compressor);
        WriteSnapshot(date);
        _compressionStream.Flush(); // load-bearing: closes the snapshot block at the same boundary Dispose does, so a resume rollover overwrites it byte-identically (Spec.md, TickHistoryWriter crash safety)
    }

    private object _lock = new object();
    public void Dispose()
    {
        lock (_lock)
        {
            if (!_isDisposed)
            {
                _isDisposed = true;
                _exitAction.Cancel();
                bool deleteFile = _fileStream.Length == 0;

                if (Count > 0)
                    WriteTomorrowHeader(_tomorrow.ExchangeTimestamp);

                _compressionStream?.Flush();
                _compressionStream?.Dispose();
                if (Count > 0)
                    _fileStream.SetLength(_fileStream.Position);   // drop the stale tail when a resumed session shrank the trailing block
                _fileStream?.Flush();
                _fileStream?.Dispose();
                _mbob.Dispose();
                if (deleteFile)
                    File.Delete(TickHistory.FilePath);
                else
                    File.SetCreationTimeUtc(TickHistory.FilePath, _tomorrow.ExchangeTimestamp.ToDateTime);
            }
        }
    }
}


public class TickHistoryReader : IDisposable
{
    private bool _isDisposed = false;
    public override string ToString() => $"TickHistoryReader {TickHistory.FilePath} {Begin} - {End}";
    public TickHistory TickHistory { get; }
    private FileStream _fileStream;
    private LimitedStream _limitedStream;

    private readonly Decompressor _decompressor;   // this reader's own: it holds its place inside the block
    private DecompressionStream _decompressionStream;
    public Timestamp Begin { get; }
    public Timestamp End { get; }

    private bool _endOfStream;
    public bool EndOfStream
    {
        get => _endOfStream;
        set => _endOfStream = value;
    }

    private TickHistoryHeader _today = default;
    public TickHistoryReader(TickHistory tickHistory, Timestamp? begin = null, Timestamp? end = null)
    {
        TickHistory = tickHistory;
        Begin = begin ?? Timestamp.MinValue;
        End = end ?? Timestamp.MaxValue;
        // Why Delete: the update may rename a delisted file a backtest of the past is reading, which holds no lock (see Spec.md "Tick history lock")
        _fileStream = new FileStream(TickHistory.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 4096, FileOptions.SequentialScan);
        TickHistory.Navigate(_fileStream, ref _today, Begin);
        _limitedStream = new LimitedStream(_fileStream, _today.Length);
        _decompressor = TickHistory.NewDecompressor();
        _decompressionStream = new DecompressionStream(_limitedStream, _decompressor);
    }

    private object _lock = new object();
    public void Dispose()
    {
        lock(_lock)
        {
            if (!_isDisposed)
            {
                _isDisposed = true;
                EndOfStream = true;
                _limitedStream?.Dispose();
                _fileStream?.Dispose();
                _decompressionStream?.Dispose();
                _decompressor?.Dispose();
            }
        }
    }

    public int MoveNext(Span<byte> dst, out TickType tickType)
    {
        if (_today.ExchangeTimestamp >= End || _today.Length == 0)
        {
            tickType = default;
            return 0;
        }

        int bytes = TickHistory.MoveNext(_fileStream, _decompressor, ref _limitedStream, ref _decompressionStream, ref _today, dst, out tickType);

        if (_today.ExchangeTimestamp >= End)
            return 0;
        
        return bytes;
    }

    public ref Tick ReadTick(Span<byte> dst) => ref TickHistory.ReadTick(ref _today, dst);
    public ref MarketByPrice ReadMarketByPrice(Span<byte> dst) => ref TickHistory.ReadMarketByPrice(_decompressionStream, ref _today, dst);
    public ref Trade ReadTrade(Span<byte> dst) => ref TickHistory.ReadTrade(_decompressionStream, ref _today, dst);
    public ref MarketByOrder ReadMarketByOrder(Span<byte> dst) => ref TickHistory.ReadMarketByOrder(_decompressionStream, ref _today, dst);


}


// File Format
// [TickHistoryHeader][Compressed Data][TickHistoryHeader][Compressed Data][TickHistoryHeader][Compressed Data]...[TickHistoryHeader]
// At the end of writing 

[RegisterJson]
public class TickHistory
{
    public static readonly int SizeOfHeader = Unsafe.SizeOf<TickHistoryHeader>();
    private byte[]? _dictionary;       // the folder's zstd dictionary; read once
    private byte[] Dictionary => _dictionary ??= File.ReadAllBytes(DictionaryPath);
    private Compressor? _compressor;
    public Compressor Compressor => _compressor ??= NewCompressor();

    public FileSystemPath DirectoryPath { get; init; } = @"Z:\TickHistory";
    public FileSystemPath DictionaryPath => Path.Combine(DirectoryPath, "TickHistory.zd");
    public Symbology Symbology { get; }
    public TickType TickType { get; }
    public Frequency Frequency { get; }
    public Format Format { get; }

    public string FileName => $"{Symbology.Symbol}.{TickType}.{Frequency}.{Format}";
    public FileSystemPath FilePath => Path.Combine(DirectoryPath, FileName);

    public TickHistory(Symbology symbology, TickType tickType, Frequency frequency, Format format)
    {
        Symbology = symbology;
        TickType = tickType;
        Frequency = frequency;
        Format = format;
    }

    public void Dispose() => _compressor?.Dispose();

    public static TickHistory FromFilePath(FileSystemPath filePath)
    {
        string directoryPath = Path.GetDirectoryName(filePath)!;
        string fileName = Path.GetFileName(filePath);
        string[] tokens = fileName.Split('.');

        if (tokens.Length < 4)
            throw new ArgumentException("Filename must be in the form \"{Symbology}.{TickType}.{Frequency}.{Format}[.ext]\".", nameof(filePath));

        // Why from the right: a symbol may hold dots itself (a strike "C95.0625", a share class "BRK.B"); the three tokens after it
        // never do, and the last token is the Format unless an extension follows it
        int formatIndex = Enum.TryParse(tokens[^1], true, out Format _) ? tokens.Length - 1 : tokens.Length - 2;
        Symbology symbology = Symbology.FromString(string.Join('.', tokens, 0, formatIndex - 2));
        TickType tickType = Enum.Parse<TickType>(tokens[formatIndex - 2], true);
        Frequency frequency = Enum.Parse<Frequency>(tokens[formatIndex - 1], true);
        Format format = Enum.Parse<Format>(tokens[formatIndex], true);

        TickHistory tickHistory = new TickHistory(symbology, tickType, frequency, format)
        {
            DirectoryPath = directoryPath,
        };

        return tickHistory;
    }

    private Compressor NewCompressor()
    {
        Compressor compressor = new Compressor();
        compressor.LoadDictionary(Dictionary);
        return compressor;
    }

    // Why one for each reader: it holds the place inside a block, so sharing one breaks the next reader when another is closed half-way or reads beside it
    internal Decompressor NewDecompressor()
    {
        Decompressor decompressor = new Decompressor();
        decompressor.LoadDictionary(Dictionary);
        return decompressor;
    }

    internal static void RestoreTickHeader(ref TickHistoryHeader day, ref TickHeader tick)
    {
        tick.ExchangeTimestamp = new Timestamp(day.ExchangeTimestamp.NanosSinceEpoch + tick.ExchangeTimestamp.NanosSinceEpoch);
        tick.SendingTimestamp = new Timestamp(tick.ExchangeTimestamp.NanosSinceEpoch + tick.SendingTimestamp.NanosSinceEpoch);
        tick.NicTimestamp = new Timestamp(tick.ExchangeTimestamp.NanosSinceEpoch + tick.NicTimestamp.NanosSinceEpoch);
        day.ExchangeTimestamp = tick.ExchangeTimestamp;
    }

    internal static void DeltaHeader(ref TickHistoryHeader day, ref TickHeader tick)
    {
        tick.SendingTimestamp = tick.SendingTimestamp.Max(tick.ExchangeTimestamp);
        tick.NicTimestamp = tick.NicTimestamp.Max(tick.ExchangeTimestamp);

        Timestamp exchangeTimestamp = new Timestamp(tick.ExchangeTimestamp.NanosSinceEpoch - day.ExchangeTimestamp.NanosSinceEpoch);
        Timestamp sendingTimestamp = new Timestamp(tick.SendingTimestamp.NanosSinceEpoch - tick.ExchangeTimestamp.NanosSinceEpoch);
        Timestamp nicTimestamp = new Timestamp(tick.NicTimestamp.NanosSinceEpoch - tick.ExchangeTimestamp.NanosSinceEpoch);

        day.ExchangeTimestamp = tick.ExchangeTimestamp;

        tick.ExchangeTimestamp = exchangeTimestamp;
        tick.SendingTimestamp = sendingTimestamp;
        tick.NicTimestamp = nicTimestamp;
    }

    internal static void RestoreLevel(ref TickHistoryHeader tickHistoryHeader, ref Level level)
    {
        level.Ticks = level.Ticks + tickHistoryHeader.Ticks;
        level.Quantity = level.Quantity + tickHistoryHeader.Quantity;
        tickHistoryHeader.Ticks = level.Ticks;
        tickHistoryHeader.Quantity = level.Quantity;
    }

    internal static void DeltaLevel(ref TickHistoryHeader tickHistoryHeader, ref Level level)
    {
        // ✅ compute delta *before* advancing the running baseline
        int priceDelta = level.Ticks - tickHistoryHeader.Ticks;
        int qtyDelta = level.Quantity - tickHistoryHeader.Quantity;

        tickHistoryHeader.Ticks = level.Ticks;
        tickHistoryHeader.Quantity = level.Quantity;

        level.Ticks = priceDelta;
        level.Quantity = qtyDelta;
    }

    // 48 bits: PriorityId occupies bytes 2-7 of Order's packed word (byte 0 side, byte 1 action)
    private const ulong PriorityId48Mask = (1UL << 48) - 1;

    internal static void RestorePriorityId(ref TickHistoryHeader tickHistoryHeader, ref Order order)
    {
        ref ulong packed = ref Unsafe.As<Order, ulong>(ref order);
        ulong priorityId = (tickHistoryHeader.PriorityId + (packed >> 16)) & PriorityId48Mask;
        tickHistoryHeader.PriorityId = priorityId;
        packed = (priorityId << 16) | (packed & 0xFFFF);
    }

    internal static void DeltaPriorityId(ref TickHistoryHeader tickHistoryHeader, ref Order order)
    {
        ref ulong packed = ref Unsafe.As<Order, ulong>(ref order);
        ulong priorityId = packed >> 16;
        ulong delta = (priorityId - tickHistoryHeader.PriorityId) & PriorityId48Mask;
        tickHistoryHeader.PriorityId = priorityId;
        packed = (delta << 16) | (packed & 0xFFFF);
    }

    internal static void DeltaTrade(ref TickHistoryHeader tickHistoryHeader, Span<byte> bytes)
    {
        ref Trade trade = ref MemoryMarshal.AsRef<Trade>(bytes);

        DeltaHeader(ref tickHistoryHeader, ref trade.TickHeader);

        foreach (ref Level level in trade.LevelsAsSpan(bytes))
            DeltaLevel(ref tickHistoryHeader, ref level);
    }

    internal static void DeltaMarketByPrice(ref TickHistoryHeader tickHistoryHeader, Span<byte> bytes)
    {
        ref MarketByPrice mbp = ref MemoryMarshal.AsRef<MarketByPrice>(bytes);

        // First, write the header deltas
        DeltaHeader(ref tickHistoryHeader, ref mbp.TickHeader);

        {
            // Bids
            Span<Level> bids = mbp.BidsAsSpan(bytes);
            for (int i = 0; i < bids.Length; i++)
            {
                DeltaLevel(ref tickHistoryHeader, ref bids[i]);
            }
        }

        {
            // Asks come after all bids
            Span<Level> asks = mbp.AsksAsSpan(bytes);
            for (int i = 0; i < asks.Length; i++)
            {
                DeltaLevel(ref tickHistoryHeader, ref asks[i]);
            }
        }
    }

    internal static void DeltaMarketByOrder(ref TickHistoryHeader tickHistoryHeader, Span<byte> bytes)
    {
        ref MarketByOrder mbo = ref MemoryMarshal.AsRef<MarketByOrder>(bytes);

        // First, write the header deltas
        DeltaHeader(ref tickHistoryHeader, ref mbo.TickHeader);

        {
            // Bids
            Span<Order> bids = mbo.BidsAsSpan(bytes);
            for (int i = 0; i < bids.Length; i++)
            {
                DeltaPriorityId(ref tickHistoryHeader, ref bids[i]);
                DeltaLevel(ref tickHistoryHeader, ref bids[i].Level);
            }
        }

        {
            // Asks come after all bids
            Span<Order> asks = mbo.AsksAsSpan(bytes);
            for (int i = 0; i < asks.Length; i++)
            {
                DeltaPriorityId(ref tickHistoryHeader, ref asks[i]);
                DeltaLevel(ref tickHistoryHeader, ref asks[i].Level);
            }
        }
    }

    internal ref Tick ReadTick(ref TickHistoryHeader dayHeader, Span<byte> dst)
    {
        ref Tick tick = ref MemoryMarshal.AsRef<Tick>(dst);
        if (tick.TickHeader.TickType == TickType.GenericTick)
        {
            RestoreTickHeader(ref dayHeader, ref tick.TickHeader);   // header-only, as WriteTick stored them
        }
        else
        {
            throw new NotSupportedException($"ReadTick does not support TickType {tick.TickHeader.TickType}");
        }
        return ref tick;
    }
    internal ref Trade ReadTrade(DecompressionStream decompressionStream, ref TickHistoryHeader dayHeader, Span<byte> dst)
    {
        ref Trade trade = ref MemoryMarshal.AsRef<Trade>(dst);
        TickHistory.ReadExact(decompressionStream, MemoryMarshal.AsBytes(trade.LevelsAsSpan(dst)));
        TickHistory.RestoreTrade(ref dayHeader, dst);
        return ref trade;
    }

    internal ref MarketByPrice ReadMarketByPrice(DecompressionStream decompressionStream, ref TickHistoryHeader dayHeader, Span<byte> dst)
    {
        ref MarketByPrice mbp = ref MemoryMarshal.AsRef<MarketByPrice>(dst);
        TickHistory.ReadExact(decompressionStream, dst.Slice(Unsafe.SizeOf<MarketByPrice>(), mbp.SizeOfLevels()));
        TickHistory.RestoreMarketByPrice(ref dayHeader, dst);
        return ref mbp;
    }

    internal ref MarketByOrder ReadMarketByOrder(DecompressionStream decompressionStream, ref TickHistoryHeader dayHeader, Span<byte> dst)
    {
        ref MarketByOrder mbo = ref MemoryMarshal.AsRef<MarketByOrder>(dst);
        TickHistory.ReadExact(decompressionStream, dst.Slice(Unsafe.SizeOf<MarketByOrder>(), mbo.SizeOfOrders()));
        TickHistory.RestoreMarketByOrder(ref dayHeader, dst);
        return ref mbo;
    }

    internal static void RestoreTrade(ref TickHistoryHeader tickHistoryHeader, Span<byte> bytes)
    {
        ref Trade trade = ref MemoryMarshal.AsRef<Trade>(bytes);

        RestoreTickHeader(ref tickHistoryHeader, ref trade.TickHeader);

        foreach (ref Level level in trade.LevelsAsSpan(bytes))
            RestoreLevel(ref tickHistoryHeader, ref level);
    }

    internal static void RestoreMarketByPrice(ref TickHistoryHeader tickHistoryHeader, Span<byte> bytes)
    {
        ref MarketByPrice mbp = ref MemoryMarshal.AsRef<MarketByPrice>(bytes);

        // First, expand the header deltas back to absolute timestamps
        RestoreTickHeader(ref tickHistoryHeader, ref mbp.TickHeader);

        Span<Level> bidsSpan = mbp.BidsAsSpan(bytes);
        for (int i = 0; i < bidsSpan.Length; i++)
        {
            RestoreLevel(ref tickHistoryHeader, ref bidsSpan[i]);
        }

        Span<Level> asksSpan = mbp.AsksAsSpan(bytes);
        for (int i = 0; i < asksSpan.Length; i++)
        {
            RestoreLevel(ref tickHistoryHeader, ref asksSpan[i]);
        }
    }

    internal static void RestoreMarketByOrder(ref TickHistoryHeader tickHistoryHeader, Span<byte> bytes)
    {
        ref MarketByOrder mbo = ref MemoryMarshal.AsRef<MarketByOrder>(bytes);

        // First, expand the header deltas back to absolute timestamps
        RestoreTickHeader(ref tickHistoryHeader, ref mbo.TickHeader);

        Span<Order> bidsSpan = mbo.BidsAsSpan(bytes);
        for (int i = 0; i < bidsSpan.Length; i++)
        {
            RestorePriorityId(ref tickHistoryHeader, ref bidsSpan[i]);
            RestoreLevel(ref tickHistoryHeader, ref bidsSpan[i].Level);
        }

        Span<Order> asksSpan = mbo.AsksAsSpan(bytes);
        for (int i = 0; i < asksSpan.Length; i++)
        {
            RestorePriorityId(ref tickHistoryHeader, ref asksSpan[i]);
            RestoreLevel(ref tickHistoryHeader, ref asksSpan[i].Level);
        }
    }

    private const int s_firstFooterSearchLength = 1 << 16;   // 64 KB holds most footers with the book they close on
    private const int s_lastFooterSearchLength = 1 << 25;    // 32 MB: the largest books close on over a megabyte; a file with no footer in it is broken

    /// Finds the footer from the file's end, without walking every day's header. False for a file its writer did not close, or one copied without
    /// its times: those are walked (see Spec.md "Finding a tick file's end"). Cold path.
    private static bool TryFindFooter(FileStream fileStream, out TickHistoryHeader footer)
    {
        footer = default;
        for (long searchLength = s_firstFooterSearchLength; searchLength <= s_lastFooterSearchLength; searchLength *= 8)
        {
            // Step 1: the file's last bytes
            long searchPosition = Math.Max(0, fileStream.Length - searchLength);
            byte[] lastBytes = new byte[fileStream.Length - searchPosition];
            fileStream.Position = searchPosition;
            fileStream.ReadExactly(lastBytes);

            // Step 2: the last header in them: it holds its own position and no next day
            for (int headerIndex = lastBytes.Length - SizeOfHeader; headerIndex >= 0; headerIndex--)
            {
                footer = MemoryMarshal.Read<TickHistoryHeader>(lastBytes.AsSpan(headerIndex));
                bool isFooter = footer.Position == searchPosition + headerIndex && footer.PositionOfTomorrow < 0;
                if (!isFooter)
                    continue;

                // Step 3: trusted only when the close that wrote it was finished: its last step sets the creation time to the footer's
                fileStream.Position = footer.Position + SizeOfHeader;
                return footer.ExchangeTimestamp.ToDateTime == File.GetCreationTimeUtc(fileStream.SafeFileHandle);
            }
            if (searchPosition == 0)
                break;
        }
        return false;
    }

    internal void Navigate(FileStream fileStream, ref TickHistoryHeader dayHeader, Timestamp begin)
    {
        if (begin == Timestamp.MaxValue && TryFindFooter(fileStream, out TickHistoryHeader footer))
        {
            dayHeader = footer;
            return;
        }
        do
        {
            fileStream.Position = dayHeader.PositionOfTomorrow;
            dayHeader = ReadHeader(fileStream);
        }
        while (dayHeader.ExchangeTimestamp < begin && dayHeader.PositionOfTomorrow >= 0);

        /*
        if (dayHeader.ExchangeTimestamp > begin && dayHeader.PositionOfYesterday >= 0)
        {
            fileStream.Position = dayHeader.PositionOfYesterday;
            dayHeader = ReadHeader(fileStream);
        }
        */
    }

    internal int MoveNext(FileStream fileStream, Decompressor decompressor, ref LimitedStream limitedStream, ref DecompressionStream decompressionStream, ref TickHistoryHeader today, Span<byte> dst, out TickType tickType)
    {
        if (dst.Length < 64)
            throw new ArgumentException("dst must be at least 64 bytes");

        // read the next tickheader
        int sizeOfTickHeader = Unsafe.SizeOf<TickHeader>();
        int bytesRead = ReadExact(decompressionStream, dst.Slice(0, sizeOfTickHeader));
        while (bytesRead == 0)
        {
            limitedStream.Dispose();
            decompressionStream.Dispose();
            fileStream.Position = today.PositionOfTomorrow;
            today = ReadHeader(fileStream);
            //Console.WriteLine(Json.Serialize(today));
            if (today.Length <= 0) // EndOfStream
            {
                tickType = default;
                return 0;
            }
            limitedStream = new LimitedStream(fileStream, today.Length);
            decompressionStream = new DecompressionStream(limitedStream, decompressor);
            bytesRead = ReadExact(decompressionStream, dst.Slice(0, sizeOfTickHeader));
        }
        ref TickHeader tickHeader = ref MemoryMarshal.AsRef<TickHeader>(dst);
        tickType = tickHeader.TickType;
        // Why here: a file stores each time as the step from the one before, so a step below zero is a message out of order, whatever its type
        long stepNanoseconds = tickHeader.ExchangeTimestamp.NanosSinceEpoch;
        if (stepNanoseconds < 0)
            throw new InvalidDataException($"TickHistory.MoveNext: {FilePath}: a message at {today.ExchangeTimestamp.AddNanoseconds(stepNanoseconds)} follows one at {today.ExchangeTimestamp}, must not be earlier; the file is broken, build it again from the raw data");

        // Every Tick-shaped (64-byte) record shares one decode path.
        if (tickHeader.TickType == TickType.GenericTick)
        {
            int sizeOfTick = Unsafe.SizeOf<Tick>();
            bytesRead = ReadExact(decompressionStream, dst.Slice(sizeOfTickHeader, sizeOfTick - sizeOfTickHeader));
            return sizeOfTick;
        }
        else if (tickHeader.TickType == TickType.Trade)
        {
            int sizeOfTrade = Unsafe.SizeOf<Trade>();
            bytesRead = ReadExact(decompressionStream, dst.Slice(sizeOfTickHeader, sizeOfTrade - sizeOfTickHeader));
            ref Trade trade = ref MemoryMarshal.AsRef<Trade>(dst);
            return trade.SizeOf();
        }
        else if (tickHeader.TickType == TickType.MarketByPriceUpdate || tickHeader.TickType == TickType.MarketByPriceSnapshot)
        {
            int sizeOfMarketByPrice = Unsafe.SizeOf<MarketByPrice>();
            bytesRead = ReadExact(decompressionStream, dst.Slice(sizeOfTickHeader, sizeOfMarketByPrice - sizeOfTickHeader));
            ref MarketByPrice mbp = ref MemoryMarshal.AsRef<MarketByPrice>(dst);
            return mbp.SizeOf();
        }
        else if (tickHeader.TickType == TickType.MarketByOrderUpdate || tickHeader.TickType == TickType.MarketByOrderSnapshot)
        {
            int sizeOfMarketByOrder = Unsafe.SizeOf<MarketByOrder>();
            bytesRead = ReadExact(decompressionStream, dst.Slice(sizeOfTickHeader, sizeOfMarketByOrder - sizeOfTickHeader));
            ref MarketByOrder mbo = ref MemoryMarshal.AsRef<MarketByOrder>(dst);
            return mbo.SizeOf();
        }
        else
        {
            throw new NotImplementedException();
        }
    }

    internal static TickHistoryHeader ReadHeader(FileStream fileStream)
    {
        int size = Unsafe.SizeOf<TickHistoryHeader>();
        Span<byte> buffer = stackalloc byte[size];
        fileStream.ReadExactly(buffer);
        TickHistoryHeader header = MemoryMarshal.Read<TickHistoryHeader>(buffer);
        return header;
    }

    internal static int ReadExact(DecompressionStream decompressionStream, Span<byte> dst)
    {
        int total = 0;
        while (total < dst.Length)
        {
            int got = decompressionStream.Read(dst.Slice(total));
            if (got == 0)
                break;
            total += got;
        }
        return total;
    }

    public void Delist(Timestamp delisted)
    {
        FileInfo fileInfo = new FileInfo(FilePath);
        FileAttributes fileAttributes = (fileInfo.Exists ? File.GetAttributes(FilePath) : FileAttributes.None) & FileAttributes.ReadOnly;
        if (fileAttributes == FileAttributes.ReadOnly)
            return;

        using FileStream fileStream = new FileStream(FilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, SizeOfHeader, FileOptions.RandomAccess);
        TickHistoryHeader footer = default;
        
        if (fileStream.Length > 0)
            Navigate(fileStream, ref footer, Timestamp.MaxValue);

        delisted = footer.ExchangeTimestamp.RoundUpDay().Max(delisted);
        footer.ExchangeTimestamp = delisted;
        WriteHeader(fileStream, footer);
        fileStream.SetLength(fileStream.Position);
        File.SetCreationTimeUtc(FilePath, footer.ExchangeTimestamp.ToDateTime);
        File.SetAttributes(FilePath, FileAttributes.ReadOnly);
    }

    internal void WriteHeader(FileStream fileStream, in TickHistoryHeader header)
    {
        fileStream.Position = header.Position;
        fileStream.Write(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(in header, 1)));
    }

    public bool IsDelisted
    {
        get
        {
            FileInfo fileInfo = new FileInfo(FilePath);
            return fileInfo.Exists && fileInfo.IsReadOnly;
        }
    }

    public TickHistoryHeader Footer
    {
        get
        {
            FileInfo fileInfo = new FileInfo(FilePath);
            if (!fileInfo.Exists || fileInfo.Length == 0)
                return default;
            using FileStream fileStream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read, SizeOfHeader, FileOptions.SequentialScan);
            TickHistoryHeader footer = default;
            Navigate(fileStream, ref footer, Timestamp.MaxValue);
            return footer;
        }
    }

    /// How the file ends now, taken before a writer opens it, so RestoreEnd can take out what that writer adds; no bytes when there is no
    /// file yet. Cold path.
    public TickHistoryEnd GetEnd()
    {
        if (!File.Exists(FilePath))
            return new TickHistoryEnd(0, []);
        long footerPosition = Footer.Position;
        using FileStream fileStream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        byte[] footerBytes = new byte[fileStream.Length - footerPosition];
        fileStream.Position = footerPosition;
        fileStream.ReadExactly(footerBytes);
        return new TickHistoryEnd(footerPosition, footerBytes);
    }

    /// Puts the file back to this end, byte for byte, taking out everything written since; a file that did not exist then is deleted. Its
    /// writer must be closed first. Cold path.
    public void RestoreEnd(in TickHistoryEnd tickHistoryEnd)
    {
        // Step 1: a file that is new since has nothing to go back to
        if (tickHistoryEnd.FooterBytes.Length == 0)
        {
            File.Delete(FilePath);
            return;
        }

        // Step 2: the closing time, then the footer over what was written on it, then the cut. Why in this order: killed in between, the file is walked
        File.SetCreationTimeUtc(FilePath, MemoryMarshal.Read<TickHistoryHeader>(tickHistoryEnd.FooterBytes).ExchangeTimestamp.ToDateTime);
        using (FileStream fileStream = new FileStream(FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            fileStream.Position = tickHistoryEnd.FooterPosition;
            fileStream.Write(tickHistoryEnd.FooterBytes);
            fileStream.SetLength(fileStream.Position);
        }
    }

    public static byte[] ToDict(System.Collections.Generic.IEnumerable<byte[]> samples)
    {
        long bytes = 0;
        // 1) Transform + materialize
        System.Collections.Generic.List<byte[]> prepared = new System.Collections.Generic.List<byte[]>();
        TickHistoryHeader header = default;
        foreach (byte[] sample in samples)
        {
            if (sample == null || sample.Length == 0) continue;

            byte[] copy = (byte[])sample.Clone();
            DeltaMarketByPrice(ref header, copy);   // must not change copy.Length
            if (copy.Length > 0)
            {
                prepared.Add(copy);
                bytes += copy.Length;
            }
        }

        int dictLength = 256_000;

        if (bytes < dictLength * 100)
            throw new ArgumentException($"Not enough sample data. Need at least {dictLength * 100} bytes, got {bytes} bytes.");

        // 2) Higher-quality FastCover params for your use case
        ZstdSharp.Unsafe.ZDICT_fastCover_params_t p = new ZstdSharp.Unsafe.ZDICT_fastCover_params_t
        {
            d = 8,                 // fine segmenting for binary/tick data
            f = 20,                // 2^20 freq table
            steps = 8,             // more refinement passes
            k = 4000,              // segment size
            nbThreads = (uint)System.Environment.ProcessorCount,
        };

        // 3) Train
        return ZstdSharp.DictBuilder.TrainFromBufferFastCover(prepared, p, dictLength).ToArray();
    }

}

public sealed class LimitedStream(Stream s, long length, bool leaveOpen = true) : Stream
{
    private readonly Stream _s = s ?? throw new ArgumentNullException(nameof(s));
    private readonly bool _leaveOpen = leaveOpen;
    private readonly long _start = s.CanSeek ? s.Position : throw new NotSupportedException("Base must be seekable.");
    private readonly long _len = length >= 0 ? length : throw new ArgumentOutOfRangeException(nameof(length));
    private long _pos;

    public override bool CanRead => _s.CanRead;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _len;
    public override long Position { get => _pos; set { if (value < 0 || value > _len) throw new ArgumentOutOfRangeException(); _pos = value; _s.Position = _start + _pos; } }

    public override void Flush() { }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (_pos >= _len) return 0;
        int toRead = (int)Math.Min((long)count, _len - _pos);
        _s.Position = _start + _pos;
        int n = _s.Read(buffer, offset, toRead);
        _pos += n;
        return n;
    }

    public override int Read(Span<byte> buffer)
    {
        if (_pos >= _len) return 0;
        int toRead = (int)Math.Min((long)buffer.Length, _len - _pos);
        _s.Position = _start + _pos;
        int n = _s.Read(buffer[..toRead]);
        _pos += n;
        return n;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        long t = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => _pos + offset, SeekOrigin.End => _len + offset, _ => throw new ArgumentOutOfRangeException() };
        return Position = t;
    }

    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Write(ReadOnlySpan<byte> buffer) => throw new NotSupportedException();

    protected override void Dispose(bool disposing) { if (disposing && !_leaveOpen) _s.Dispose(); base.Dispose(disposing); }
}