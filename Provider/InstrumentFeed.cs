using Data;
using Socket;
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Tools;

namespace Provider;

/// The market data of one process: one ring reader and one book per subscribed instrument, shared by every algo client of the
/// process, so an update is read, applied and raised once however many clients subscribe (see Spec.md "One feed per process").
/// The book is the Instrument of ContextManager.ServerContext, which each algo client's context hands out as its own. Runs on
/// the strategy thread. Hot path: ReadInstrumentData and RaiseChanged, no allocation; Subscribe and Unsubscribe are startup and
/// shutdown.
public sealed class InstrumentFeed
{
    // A saturated ring must not starve phase 2: what is left waits for the next pass, still coalesced.
    private const int s_maximumReadsPerInstrumentPerPass = 64;

    private readonly ReadOnlySocket?[] _instrumentData;    // per instrument: its broadcast ring's reader; null while no client reads it
    private readonly Instrument?[] _instruments;           // per instrument: the process's book, set with its reader
    private readonly Client[][] _clientsByInstrumentId;    // per instrument: the clients that subscribed it
    private Bitset64 _instrumentIds;                       // the instruments with a reader
    private Bitset64 _dirtyBooks;                          // set in phase 1, raised and cleared in phase 2 (see Spec.md)

    public InstrumentFeed(int instrumentCapacity)
    {
        _instrumentData = new ReadOnlySocket?[instrumentCapacity];
        _instruments = new Instrument?[instrumentCapacity];
        _clientsByInstrumentId = new Client[instrumentCapacity][];
        Array.Fill(_clientsByInstrumentId, []);
    }

    /// Adds client to the instrument's subscribers; the first one opens its ring and seeds the book from the server's. Startup.
    public void Subscribe(Client client, Instrument instrument)
    {
        int instrumentId = instrument.InstrumentId;
        _clientsByInstrumentId[instrumentId] = [.. _clientsByInstrumentId[instrumentId], client];
        if (_instrumentData[instrumentId] != null)
            return;

        string name = SocketChannel.GetInstrumentDataName(client.ServerName, instrument.Symbol.ToString());
        ReadOnlySocket reader = new ReadOnlySocket(name, SharedMemory.CreateOrOpen(name, SocketChannel.InstrumentDataChannelLength));

        //Drain to protect against Lapping
        // Why the loop: a message that arrived during the copy may already be in it, so drain and copy again until none did (see Spec.md)
        do
        {
            while (reader.TryRead(out _) == ReadStatus.New) { }
            instrument.MarketByPrice = ContextManager.ServerContext.GetMarketByPrice64(instrumentId).Read();
        } while (reader.TryRead(out _) == ReadStatus.New);
        _instrumentData[instrumentId] = reader;
        _instruments[instrumentId] = instrument;
        _instrumentIds.Set(instrumentId);
    }

    /// Takes client off every instrument; an instrument no client reads any more closes its ring. Shutdown.
    public void Unsubscribe(Client client)
    {
        for (int instrumentId = 0; instrumentId < _clientsByInstrumentId.Length; instrumentId++)
        {
            Client[] remainingClients = Array.FindAll(_clientsByInstrumentId[instrumentId], subscriber => !ReferenceEquals(subscriber, client));
            bool isLastSubscriber = remainingClients.Length == 0 && _clientsByInstrumentId[instrumentId].Length > 0;
            _clientsByInstrumentId[instrumentId] = remainingClients;
            if (!isLastSubscriber)
                continue;
            _instrumentData[instrumentId]!.Dispose();
            _instrumentData[instrumentId] = null;
            _instrumentIds.Clear(instrumentId);
        }
    }

    /// Phase 1 of a pass: folds every queued message of every subscribed instrument into its book and marks the books that changed.
    public void ReadInstrumentData()
    {
        Bitset64 instrumentIds = _instrumentIds;
        while (!instrumentIds.IsEmpty)
        {
            int instrumentId = instrumentIds.LowestSet;
            instrumentIds.Clear(instrumentId);
            ReadInstrumentData(instrumentId);
        }
    }

    /// Phase 2 of a pass: one callback per book that changed, on its final state.
    public void RaiseChanged()
    {
        foreach (int instrumentId in _dirtyBooks)
            _instruments[instrumentId]!.RaiseChanged();
        _dirtyBooks.ClearAll();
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

    private void ReadInstrumentData(int instrumentId)
    {
        ReadOnlySocket readOnlySocket = _instrumentData[instrumentId]!;

        ReadOnlySpan<byte> bytes;
        for (int reads = 0; reads < s_maximumReadsPerInstrumentPerPass; reads++)
        {
            using (Latency latency = new Latency(CallId.ClientReadData))
            {
                if (readOnlySocket.TryRead(out bytes) != ReadStatus.New)
                {
                    latency.Cancel();
                    break;
                }
            }
            OnInstrumentData(instrumentId, bytes);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void OnInstrumentData(int instrumentId, ReadOnlySpan<byte> bytes)
    {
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
            case (byte)TickType.Settlement:
            {
                ref readonly Settlement settlement = ref MemoryMarshal.AsRef<Settlement>(bytes);
                _instruments[instrumentId]!.OnSettlement(in settlement);
                break;
            }
            case (byte)TickType.TradingStatus:
            {
                ref readonly TradingStatusUpdate tradingStatusUpdate = ref MemoryMarshal.AsRef<TradingStatusUpdate>(bytes);
                _instruments[instrumentId]!.OnTradingStatusUpdate(in tradingStatusUpdate);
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
        _dirtyBooks.Set(instrumentId);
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
            _dirtyBooks.Set(instrumentId);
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
            _dirtyBooks.Set(instrumentId);
        }
        else if (mbp.TickHeader.TickType == TickType.MarketByPriceSnapshot)
        {
            ref readonly MarketByPrice future = ref MemoryMarshal.AsRef<MarketByPrice>(rsrc);
            ReadOnlySpan<byte> futureSpan = rsrc;
            Span<byte> pastSpan = stackalloc byte[MarketByPrice.SizeOf(64, 64)];
            Span<byte> updateSpan = stackalloc byte[MarketByPrice.SizeOf(128, 128)];

            mbp64.CopyToSnapshot(instrumentId, pastSpan);
            ref MarketByPrice update = ref MarketByPrice.SnapshotAsUpdate(pastSpan, futureSpan, updateSpan);
            
            Span<byte> deltaSpan = updateSpan.Slice(0, update.SizeOf());

            bool isDeltas = mbp64.TrySetAsDeltas(deltaSpan);

            if (!isDeltas)
                return;

            ref readonly MarketByPrice delta = ref MemoryMarshal.AsRef<MarketByPrice>(deltaSpan);
            instrument.ApplyMarketByPriceDelta(in delta, deltaSpan);
            _dirtyBooks.Set(instrumentId);
        }
    }
}
