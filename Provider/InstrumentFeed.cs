using Data;
using Socket;
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Tools;

namespace Provider;

/// The market data of one process: one ring reader per product group it reads and one book per subscribed instrument, shared by every
/// algo client of the process, so an update is read, applied and raised once however many clients subscribe (see Spec.md "One feed per
/// process"). A ring carries its whole group: messages of instruments nobody here subscribed are passed over (see Spec.md "One ring
/// per product group"). The book is the Instrument of ContextManager.ServerContext, which each algo client's context hands out as its
/// own. Runs on the strategy thread. Hot path: ReadInstrumentData and RaiseChanged, no allocation; Subscribe and Unsubscribe are
/// startup and shutdown.
public sealed class InstrumentFeed
{
    // A saturated ring must not starve phase 2: what is left waits for the next pass, still coalesced.
    private const int s_maximumReadsPerRingPerPass = 256;

    // One product group's ring and how many of its instruments are subscribed here.
    private sealed class MarketDataRing(string name)
    {
        public string Name { get; } = name;
        public ReadOnlySocket ReadOnlySocket { get; } = new(name, SharedMemory.CreateOrOpen(name, SocketChannel.MarketDataRingLength));
        public int SubscribedInstrumentsCount { get; set; }
    }

    private MarketDataRing[] _marketDataRings = [];        // the rings read here, one per product group (and exchange channel)
    private readonly Instrument?[] _instruments;           // per instrument: the process's book; null while no client here reads it
    private readonly Client[][] _clientsByInstrumentId;    // per instrument: the clients that subscribed it
    private readonly IdSet _dirtyInstrumentIds;            // the books changed in phase 1, raised and cleared in phase 2 (see Spec.md)
    private bool _isInPass;                                // true while phase 1 or 2 runs, which is when strategies are called back

    public InstrumentFeed(int instrumentIdsCapacity)
    {
        _instruments = new Instrument?[instrumentIdsCapacity];
        _clientsByInstrumentId = new Client[instrumentIdsCapacity][];
        Array.Fill(_clientsByInstrumentId, []);
        _dirtyInstrumentIds = new IdSet(instrumentIdsCapacity);
    }

    /// Adds client to the instrument's subscribers; the first one opens its group's ring, unless another instrument of the group has,
    /// and seeds the book from the server's. Startup, or between passes (a timer); throws inside a market-data callback.
    public void Subscribe(Client client, Instrument instrument)
    {
        // Why: it reads the ring on, over the message the callback was called for (see Spec.md "One ring per product group")
        if (_isInPass)
            throw new InvalidOperationException($"InstrumentFeed.Subscribe: {instrument.Symbol} asked for inside a market-data callback, must be asked for at startup or from a timer; move the GetInstrument out of the callback");

        // Step 1: read here already
        int instrumentId = instrument.InstrumentId;
        _clientsByInstrumentId[instrumentId] = [.. _clientsByInstrumentId[instrumentId], client];
        if (_instruments[instrumentId] != null)
            return;

        // Step 2: its group's ring
        string name = GetMarketDataRingName(client.ServerName, instrument);
        MarketDataRing? marketDataRing = Array.Find(_marketDataRings, candidate => candidate.Name == name);
        if (marketDataRing == null)
            _marketDataRings = [.. _marketDataRings, marketDataRing = new MarketDataRing(name)];
        marketDataRing.SubscribedInstrumentsCount++;

        // Step 3: the server's book, once every message it holds has been read past. Why the loop: a message of this instrument that arrived
        // during the copy may already be in it, so read on and copy again until none did; the group's other messages go to their books (see Spec.md)
        ReadToEnd(marketDataRing.ReadOnlySocket, instrumentId);
        do
        {
            instrument.MarketByPrice = ContextManager.ServerContext.GetMarketByPrice64(instrumentId).Read();
        } while (ReadToEnd(marketDataRing.ReadOnlySocket, instrumentId));
        _instruments[instrumentId] = instrument;
    }

    private static string GetMarketDataRingName(string serverName, Instrument instrument) =>
        SocketChannel.GetMarketDataRingName(serverName, instrument.Header.Definition.ProductGroupRoot.ToString(), instrument.Header.Definition.MarketDataChannelId);

    // Reads a ring until nothing is queued, each message applied to its book if it is subscribed; true if one was for this instrument.
    private bool ReadToEnd(ReadOnlySocket readOnlySocket, int instrumentId)
    {
        bool _isInstrumentRead = false;
        while (readOnlySocket.TryRead(out ReadOnlySpan<byte> bytes) == ReadStatus.New)
        {
            _isInstrumentRead |= MemoryMarshal.AsRef<TickHeader>(bytes).InstrumentId == instrumentId;
            OnInstrumentData(bytes);
        }
        return _isInstrumentRead;
    }

    /// Takes client off every instrument; a ring none of whose instruments is read any more is closed. Shutdown.
    public void Unsubscribe(Client client)
    {
        for (int instrumentId = 0; instrumentId < _clientsByInstrumentId.Length; instrumentId++)
        {
            Client[] clients = _clientsByInstrumentId[instrumentId];
            if (Array.IndexOf(clients, client) < 0)
                continue;
            _clientsByInstrumentId[instrumentId] = Array.FindAll(clients, subscriber => !ReferenceEquals(subscriber, client));
            if (_clientsByInstrumentId[instrumentId].Length > 0)
                continue;
            string name = GetMarketDataRingName(client.ServerName, _instruments[instrumentId]!);
            _instruments[instrumentId] = null;
            MarketDataRing marketDataRing = Array.Find(_marketDataRings, candidate => candidate.Name == name)!;
            if (--marketDataRing.SubscribedInstrumentsCount > 0)
                continue;
            _marketDataRings = Array.FindAll(_marketDataRings, candidate => candidate != marketDataRing);
            marketDataRing.ReadOnlySocket.Dispose();
        }
    }

    /// Phase 1 of a pass: folds every queued message of every subscribed instrument into its book and marks the books that changed.
    public void ReadInstrumentData()
    {
        _isInPass = true;
        foreach (MarketDataRing marketDataRing in _marketDataRings)
            ReadRing(marketDataRing.ReadOnlySocket);
        _isInPass = false;
    }

    /// Phase 2 of a pass: one callback per book that changed, on its final state.
    public void RaiseChanged()
    {
        _isInPass = true;
        foreach (int instrumentId in _dirtyInstrumentIds)
            _instruments[instrumentId]?.RaiseChanged();   // null when a callback just closed the last client that read it
        _dirtyInstrumentIds.ClearAll();
        _isInPass = false;
    }

    // The message a client's next order is stamped as triggered by: each subscriber of the instrument takes this tick's times.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void StampClients(int instrumentId, in TickHeader tickHeader)
    {
        foreach (Client client in _clientsByInstrumentId[instrumentId])
        {
            client.NicTimestamp = tickHeader.NicTimestamp;
            client.ExchangeTimestamp = tickHeader.ExchangeTimestamp;
        }
    }

    private void ReadRing(ReadOnlySocket readOnlySocket)
    {
        ReadOnlySpan<byte> bytes;
        for (int reads = 0; reads < s_maximumReadsPerRingPerPass; reads++)
        {
            using (Latency latency = new Latency(CallId.ClientReadData))
            {
                if (readOnlySocket.TryRead(out bytes) != ReadStatus.New)
                {
                    latency.Cancel();
                    break;
                }
            }
            OnInstrumentData(bytes);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void OnInstrumentData(ReadOnlySpan<byte> bytes)
    {
        // Why first: most of a group's messages can be for contracts nobody here reads
        int instrumentId = MemoryMarshal.AsRef<TickHeader>(bytes).InstrumentId;
        if (_instruments[instrumentId] == null)
            return;

        byte type = bytes[0];
        switch (type)
        {
            case (byte)TickType.MarketByPriceSnapshot:
            case (byte)TickType.MarketByPriceUpdate:
            case (byte)TickType.MarketByPriceDelta:
                OnMarketByPrice(instrumentId, bytes);
                break;
            case (byte)TickType.Trade:
            {
                ref readonly Trade trade = ref MemoryMarshal.AsRef<Trade>(bytes);
                OnTrade(instrumentId, in trade, bytes);
                break;
            }
            case (byte)TickType.GenericTick:
            {
                ref readonly Tick tick = ref MemoryMarshal.AsRef<Tick>(bytes);
                _instruments[instrumentId]!.OnGenericTick(in tick);
                break;
            }
            default:
                throw new NotImplementedException($"Unknown instrument data type: {type}");
        }
    }

    // A trade takes its lots off this process's own book exactly as the server took them off its book (see Spec.md "A trade moves the book").
    private void OnTrade(int instrumentId, in Trade trade, ReadOnlySpan<byte> bytes)
    {
        StampClients(instrumentId, in trade.TickHeader);

        Instrument instrument = _instruments[instrumentId]!;
        instrument.OnTrade(in trade, bytes);

        // Why no sequence bumps: this is the process's own book, read and written on this thread only
        ref MarketByPrice64 mbp64 = ref instrument.MarketByPrice;
        Span<byte> deltaSpan = stackalloc byte[trade.SizeOfDelta()];

        bool isDeltas = mbp64.OnTrade(in trade, bytes, deltaSpan);
        if (!isDeltas)
            return;

        ref readonly MarketByPrice delta = ref MemoryMarshal.AsRef<MarketByPrice>(deltaSpan);
        instrument.ApplyMarketByPriceDelta(in delta, deltaSpan.Slice(0, delta.SizeOf()));
        _dirtyInstrumentIds.Set(instrumentId);
    }

    private void OnMarketByPrice(int instrumentId, ReadOnlySpan<byte> rsrc)
    {
        ref readonly MarketByPrice mbp = ref MemoryMarshal.AsRef<MarketByPrice>(rsrc);
        StampClients(instrumentId, in mbp.TickHeader);

        Instrument instrument = _instruments[instrumentId]!;
        // Why no sequence bumps: this is the process's own book, read and written on this thread only
        ref MarketByPrice64 mbp64 = ref instrument.MarketByPrice;
        if (mbp.TickHeader.TickType == TickType.MarketByPriceDelta)
        {
            ReadOnlySpan<byte> deltaSpan = rsrc;
            
            bool isDeltas = mbp64.TrySet(deltaSpan);
            if (!isDeltas)
                return;

            instrument.ApplyMarketByPriceDelta(in mbp, deltaSpan);
            _dirtyInstrumentIds.Set(instrumentId);
        }
        else if (mbp.TickHeader.TickType == TickType.MarketByPriceUpdate)
        {
            Span<byte> deltaSpan = stackalloc byte[rsrc.Length];
            rsrc.CopyTo(deltaSpan);

            bool isDeltas = mbp64.TrySetAsDeltas(deltaSpan);

            if (!isDeltas)
                return;

            ref readonly MarketByPrice delta = ref MemoryMarshal.AsRef<MarketByPrice>(deltaSpan);
            instrument.ApplyMarketByPriceDelta(in delta, deltaSpan);
            _dirtyInstrumentIds.Set(instrumentId);
        }
        else if (mbp.TickHeader.TickType == TickType.MarketByPriceSnapshot)
        {
            ref readonly MarketByPrice future = ref MemoryMarshal.AsRef<MarketByPrice>(rsrc);
            ReadOnlySpan<byte> futureSpan = rsrc;
            Span<byte> pastSpan = stackalloc byte[MarketByPrice.SizeOf(64, 64)];
            Span<byte> updateSpan = stackalloc byte[MarketByPrice.SizeOf(128, 128)];

            mbp64.CopyToSnapshot(instrumentId, ref pastSpan);
            ref MarketByPrice update = ref MarketByPrice.SnapshotAsUpdate(pastSpan, futureSpan, updateSpan);
            
            Span<byte> deltaSpan = updateSpan.Slice(0, update.SizeOf());

            bool isDeltas = mbp64.TrySetAsDeltas(deltaSpan);

            if (!isDeltas)
                return;

            ref readonly MarketByPrice delta = ref MemoryMarshal.AsRef<MarketByPrice>(deltaSpan);
            instrument.ApplyMarketByPriceDelta(in delta, deltaSpan);
            _dirtyInstrumentIds.Set(instrumentId);
        }
    }
}
