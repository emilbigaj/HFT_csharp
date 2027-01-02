using System;
using System.Buffers;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Tools;
using Data;
using ZstdSharp.Unsafe;

namespace Simulator;

public class DataSimulator
{
    public System.Collections.Generic.List<TickHistorySearch> Searches { get; } = new System.Collections.Generic.List<TickHistorySearch>();
    public void AddSearch(TickHistorySearch search)
    {
        foreach(TickHistorySearch existing in Searches)
        {
            if (existing.DirectoryPath == search.DirectoryPath)
            {
                if (existing.ToString() == search.ToString())
                    return;
            }
        }
        Searches.Add(search);
    }
    public LockedHashMap<string, int> Subscriptions { get; } = new LockedHashMap<string, int>();
    public int Capacity { get; set; } = 1024 * 1024;
    public System.Collections.Generic.List<string> OwnOrderAuditDirectoryPaths { get; } = new();   // live strategies' folders, or folders above several: the orders in their audit trails are ours and come out of the MBO (see Spec.md "Own orders"); empty = the feed as recorded

    private readonly TickMerge _tickMerge = new();
    private readonly TickQueueManager _tickQueueManager = new TickQueueManager();
    private System.Collections.Generic.List<TickHistoryTickQueue>[] _tickQueuesByInstrumentId = [];   // each instrument's file queues, for TryPeekNext; sized at ClockStarted
    private OwnOrderFilter?[] _ownOrderFiltersByInstrumentId = [];   // what takes our own live orders out of each instrument's MBO; null = the feed as recorded; sized with the queues
    private readonly System.Collections.Generic.List<TickHistoryReader> _tickHistoryReaders = new();   // every file this run opened: closed when the clock stops
    private TickHistoryLock? _tickHistoryLock;   // the folders this run reads a still-written file of; null before ClockStarted
    private readonly byte[] _eventBuffer;   // the event being processed, copied out of its file queue: sized for the largest frame a file queue holds

    public string Name { get; }

    private readonly ExchangeSimulator _exchangeSimulator;

    public DataSimulator(string name, ExchangeSimulator exchangeSimulator)
    {
        Name = name;
        _exchangeSimulator = exchangeSimulator;
        _eventBuffer = new byte[64 * Capacity];
        SubscribeClock();
    }

    private void SubscribeClock()
    {
        Clock.Started += ClockStarted;
        Clock.Stopped += ClockStopped;
    }

    private void ClockStarted(Timestamp timestamp)
    {
        try
        {
            OpenTickHistories();
        }
        catch
        {
            Environment.ExitCode = 1;   // a script that runs backtests sees that this one never began
            throw;
        }
    }

    private void OpenTickHistories()
    {
        using HashMap<string, TickHistory> matched = new HashMap<string, TickHistory>();
        // Build buffers for all searches that match active subscriptions
        foreach (TickHistorySearch search in Searches)
        {
            List<TickHistory> found = TickHistorySearch.Search(search);
            foreach(TickHistory history in found)
            {
                if (Subscriptions.ContainsKey(history.Symbology.Symbol))
                    matched.TryAdd(history.FilePath, history);
            }
        }

        // MBO carries trades in-stream and supersedes MBP: skip MarketByPrice and Trade files for any symbol with MarketByOrder history
        System.Collections.Generic.HashSet<string> marketByOrderSymbols = new System.Collections.Generic.HashSet<string>();
        foreach (System.Collections.Generic.KeyValuePair<string, TickHistory> match in matched)
            if (match.Value.TickType == TickType.MarketByOrder)
                marketByOrderSymbols.Add(match.Value.Symbology.Symbol);

        System.Collections.Generic.List<TickHistory> openedHistories = new System.Collections.Generic.List<TickHistory>();
        System.Collections.Generic.HashSet<string> writableDirectoryPaths = new System.Collections.Generic.HashSet<string>();
        foreach (System.Collections.Generic.KeyValuePair<string, TickHistory> match in matched)
        {
            TickHistory history = match.Value;
            if ((history.TickType == TickType.MarketByPrice || history.TickType == TickType.Trade) && marketByOrderSymbols.Contains(history.Symbology.Symbol))
                continue;
            openedHistories.Add(history);
            if (!history.IsDelisted)
                writableDirectoryPaths.Add(history.DirectoryPath);
        }

        // Why sorted: the hash map's order differs from process to process, and the order the files are opened in decides which of two files' records of one exchange time goes first (see spec.txt)
        openedHistories.Sort((left, right) => string.CompareOrdinal(left.FilePath, right.FilePath));

        // Each contract's match rule, before its first recorded message: a trade fills its orders by it, whichever file the trade comes from
        System.Collections.Generic.HashSet<string> startedSymbols = new System.Collections.Generic.HashSet<string>();
        foreach (TickHistory history in openedHistories)
        {
            string symbol = history.Symbology.Symbol;
            bool isMarket = history.TickType is TickType.MarketByOrder or TickType.MarketByPrice or TickType.Trade;
            if (isMarket && startedSymbols.Add(symbol) && Subscriptions.TryGetValue(symbol, out int instrumentId))
                _exchangeSimulator.GetInstrument(instrumentId).StartMatchRule(hasMarketByOrder: marketByOrderSymbols.Contains(symbol));
        }

        // Wait while a folder with a file that may still be written is being updated, then hold it until the clock stops (see Spec.md "Tick history lock")
        _tickHistoryLock = TickHistoryLock.EnterBacktest(writableDirectoryPaths);

        foreach (TickHistory history in openedHistories)
        {
            if (Subscriptions.TryGetValue(history.Symbology.Symbol, out int instrumentId))
            {
                int capacity = history.TickType == TickType.MarketByOrder ? 64 * Capacity : Capacity;   // MBO midnight snapshots are MBs
                TickHistoryReader reader = new TickHistoryReader(history, begin: Clock.Begin, Clock.End);
                _tickHistoryReaders.Add(reader);
                TickHistoryTickQueue tickQueue = new TickHistoryTickQueue(reader, instrumentId, capacity);
                _tickQueueManager.Add(tickQueue);
                if (instrumentId >= _tickQueuesByInstrumentId.Length)
                {
                    Array.Resize(ref _tickQueuesByInstrumentId, instrumentId + 1);
                    Array.Resize(ref _ownOrderFiltersByInstrumentId, instrumentId + 1);
                }
                (_tickQueuesByInstrumentId[instrumentId] ??= new System.Collections.Generic.List<TickHistoryTickQueue>(4)).Add(tickQueue);
                if (history.TickType == TickType.MarketByOrder && OwnOrderAuditDirectoryPaths.Count > 0)
                    _ownOrderFiltersByInstrumentId[instrumentId] = NewOwnOrderFilter(history, instrumentId, capacity);
                _tickMerge.Add(tickQueue); // blocks until the file's first event is in its ring
            }
        }
    }

    /// This MBO file's filter: our own orders' exchange events over the window and the day before it (the orders resting at its
    /// start), each matched to the record it caused; prints what was found. Throws if an event of ours has no record: one of our
    /// orders would stay in the feed as the market's.
    private OwnOrderFilter NewOwnOrderFilter(TickHistory history, int instrumentId, int messageCapacity)
    {
        // Step 1: our events, and the records they caused
        Timestamp scanBegin = Clock.Begin.AddDays(-1);
        string symbol = history.Symbology.Symbol;
        double tickSize = _exchangeSimulator.GetInstrument(instrumentId).TickSize;
        System.Collections.Generic.List<OwnOrderEvent> ownOrderEvents = OwnOrderAudit.ReadOwnOrderEvents(OwnOrderAuditDirectoryPaths, symbol, tickSize, scanBegin, Clock.End);
        OwnOrderFilter ownOrderFilter = OwnOrderFilter.FromTickHistory(history, scanBegin, Clock.End, ownOrderEvents, messageCapacity);

        // Step 2: every one of them placed, or no run
        if (ownOrderFilter.Unmatched.Count > 0)
            throw new InvalidOperationException($"DataSimulator.NewOwnOrderFilter: {ownOrderFilter.Unmatched.Count:N0} of {ownOrderFilter.OwnEventCount:N0} own order events of {symbol} have no record in {history.FilePath}, the first: {ownOrderFilter.Unmatched[0]}; give OwnOrderAuditDirectoryPaths every folder holding this instrument's orders (a GUI's manual orders are in its own trail) and check the recording covers the window and the day before it");
        Console.WriteLine($"DataSimulator: {symbol}: {ownOrderFilter.OwnEventCount:N0} own order events matched, {ownOrderFilter.OwnPriorityIdCount:N0} own orders taken out of the MBO; our resting orders filled {ownOrderFilter.OwnMakerQuantity:N0} lots ({ownOrderFilter.OwnMakerQuantityWithoutPrint:N0} by prints with no aggressor), our own aggression {ownOrderFilter.OwnTakerQuantity:N0} lots");
        return ownOrderFilter;
    }

    /// The run is over: closes every file it read and lets go of its folders, so the update can write them while this process stays open.
    private void ClockStopped(Timestamp timestamp)
    {
        // Step 1: no worker is reading a file once this returns
        _tickQueueManager.Stop();

        // Step 2: the files, then the folders; the queues' rings stay, as before, for anything that still peeks
        foreach (TickHistoryReader tickHistoryReader in _tickHistoryReaders)
            tickHistoryReader.Dispose();
        _tickHistoryLock?.Dispose();
    }

    // The instrument's next recorded event: the front the merge hands out first among its file queues (its book, its trades, its trading status); false once all are
    // at end of stream, or for an instrument with no files. Waits, as the merge does, for a file whose worker has not unpacked that far yet.
    public bool TryPeekNext(int instrumentId, out TickHeader tickHeader)
    {
        tickHeader = default;
        TickMergeKey tickMergeKey = default;
        bool isFound = false;
        if (instrumentId >= _tickQueuesByInstrumentId.Length || _tickQueuesByInstrumentId[instrumentId] == null)
            return false;
        foreach (TickHistoryTickQueue tickQueue in _tickQueuesByInstrumentId[instrumentId])
        {
            if (!tickQueue.TryPeek(out ReadOnlySpan<byte> src))
                continue;
            ref readonly TickHeader front = ref MemoryMarshal.AsRef<TickHeader>(src);
            TickMergeKey frontTickMergeKey = TickMergeKey.FromTickHeader(in front);
            if (!isFound || frontTickMergeKey.CompareTo(tickMergeKey) < 0)
            {
                tickHeader = front;
                tickMergeKey = frontTickMergeKey;
                isFound = true;
            }
        }
        return isFound;
    }

    public bool TryPeek(out Timestamp timestamp)
    {
        if (_tickMerge.TryPeek(out ReadOnlySpan<byte> dst))
        {
            ref readonly TickHeader tickHeader = ref MemoryMarshal.AsRef<TickHeader>(dst);
            timestamp = tickHeader.ExchangeTimestamp;
            return true;
        }
        timestamp = Timestamp.MaxValue;
        return false;
    }

    internal void OnInterject(Timestamp _)
    {
        if (TryPeek(out Timestamp timestamp))
        {
            Clock.OnInterject(timestamp);
        }
    }

    public void Subscribe(Symbology symbology, int instrumentId)
    {
        Subscriptions.TryAdd(symbology.Symbol, instrumentId);
    }

    private Timestamp _date = new Timestamp();
    internal void OnTickTock(Timestamp now)
    {
        // Drain all ticks with timestamp <= now
        while (_tickMerge.TryPeek(out ReadOnlySpan<byte> head))
        {
            if (MemoryMarshal.AsRef<TickHeader>(head).ExchangeTimestamp > now)
                break;

            // Why a copy, dequeued before it is processed: each file queue's front is then the event behind this one, which the engine's stamps look at (see spec.txt)
            Span<byte> src = _eventBuffer.AsSpan(0, head.Length);
            head.CopyTo(src);
            ref readonly TickHeader tickHeader = ref MemoryMarshal.AsRef<TickHeader>(src);

            if (tickHeader.ExchangeTimestamp.Date > _date)
            {
                _date = tickHeader.ExchangeTimestamp.Date;
                Console.WriteLine(_date);
            }

            try
            {
                _tickMerge.Dequeue();   // Why inside: it looks at the event behind this one, and throws when the file is broken there (see Spec.md "Broken tick data")
                if (tickHeader.TickType == TickType.GenericTick)
                {
                    Tick tick = MemoryMarshal.AsRef<Tick>(src);
                    _exchangeSimulator.OnTick(ref tick);
                }
                else if (tickHeader.TickType == TickType.Trade)
                {
                    ref readonly Trade trade = ref MemoryMarshal.AsRef<Trade>(src);
                    _exchangeSimulator.OnTrade(in trade, src);
                }
                else if (tickHeader.TickType == TickType.MarketByPriceUpdate || tickHeader.TickType == TickType.MarketByPriceSnapshot)
                {
                    ref readonly MarketByPrice mbp = ref MemoryMarshal.AsRef<MarketByPrice>(src);
                    _exchangeSimulator.OnMarketByPrice(in mbp, src);
                }
                else if (tickHeader.TickType == TickType.MarketByOrderUpdate || tickHeader.TickType == TickType.MarketByOrderSnapshot)
                {
                    // Why here: src is this thread's own copy of the message, so our own orders come out before anything reads it (see Spec.md "Own orders")
                    if (_ownOrderFiltersByInstrumentId[tickHeader.InstrumentId] is OwnOrderFilter ownOrderFilter)
                        src = src.Slice(0, ownOrderFilter.Apply(src));
                    ref readonly MarketByOrder mbo = ref MemoryMarshal.AsRef<MarketByOrder>(src);
                    _exchangeSimulator.OnMarketByOrder(in mbo, src);
                }
                else
                {
                    throw new NotImplementedException($"Unsupported TickType: {tickHeader.TickType}");
                }
            }
            catch
            {
                // Why end the run: a message that failed part-way leaves the book damaged, and a retry would apply it twice; nothing after it can be trusted (see spec.txt)
                Clock.Stop();
                Environment.ExitCode = 1;   // a script that runs backtests sees that this one did not get to its end
                throw;
            }
        }
    }
}
