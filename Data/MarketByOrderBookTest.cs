using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace Data;

// Fuzzes MarketByOrderBook against a naive reference model (Dictionary + LINQ sort), checks MarketByPriceFromOrders' 64-tick book
// against the book's full depth, then round-trips a snapshot through the wire Apply path and compares bytes.
public class MarketByOrderBookTest
{
    private sealed class RefOrder
    {
        public ulong Id;
        public Side Side;
        public int Ticks;
        public int Quantity;
        public long Seq;    // queue position: (ticks best-first, Seq ascending)
    }

    private readonly Random _random = new Random(1);
    private readonly Dictionary<ulong, RefOrder> _reference = new Dictionary<ulong, RefOrder>();
    private readonly List<ulong> _liveIds = new List<ulong>();
    private readonly Dictionary<ulong, int> _liveIndex = new Dictionary<ulong, int>();
    private ulong _nextId = 1;
    private long _seq;

    public void Run(int iterations = 100_000, int verifyEvery = 1_000)
    {
        using MarketByOrderBook book = new MarketByOrderBook(initialOrders: 16, initialLevels: 4); // tiny: force pool growth
        MarketByPriceFromOrders mbpByOrder = new MarketByPriceFromOrders(width: 64, outlierCapacity: 256);   // tiny: force the far-price list
        for (int i = 0; i < iterations; i++)
        {
            Step(book, mbpByOrder);
            if (i % verifyEvery == 0)
                Verify(book, mbpByOrder);
        }
        Verify(book, mbpByOrder);
        VerifyWireRoundTrip(book);
        Console.WriteLine($"MarketByOrderBookTest passed: {iterations} ops, final {book}");
    }

    private MarketByPrice64 _marketByPrice64 = new MarketByPrice64();   // the converter's book

    // every event goes to the book and to the converter in lockstep
    private void Apply(MarketByOrderBook book, MarketByPriceFromOrders mbpByOrder, Side side, in Order order)
    {
        book.Apply(side, in order);
        NoPriceLevelChanged noPriceLevelChanged = default;
        mbpByOrder.ApplyOrders(side, new ReadOnlySpan<Order>(in order), ref _marketByPrice64, ref noPriceLevelChanged);
    }

    private void Step(MarketByOrderBook book, MarketByPriceFromOrders mbpByOrder)
    {
        double roll = _random.NextDouble();

        if (_liveIds.Count < 50 || roll < 0.45)
        {
            // Add
            ulong id = _nextId++;
            Side side = _random.NextDouble() < 0.5 ? Side.Buy : Side.Sell;
            int ticks = _random.Next(1000, 1101);
            int quantity = _random.Next(1, 1000);
            Apply(book, mbpByOrder, side, new Order(id, MarketByOrderAction.Add, side, ticks, quantity));
            _reference[id] = new RefOrder { Id = id, Side = side, Ticks = ticks, Quantity = quantity, Seq = ++_seq };
            _liveIndex[id] = _liveIds.Count;
            _liveIds.Add(id);
        }
        else if (roll < 0.70)
        {
            // Reduce shrinks in place and keeps position; increases and price changes arrive as Cancel + Add
            RefOrder reference = _reference[PickLiveId()];
            double kind = _random.NextDouble();
            if (kind < 0.5 && reference.Quantity > 1)
            {
                int quantityReduced = _random.Next(1, reference.Quantity);             // must leave quantity resting
                Apply(book, mbpByOrder, reference.Side, new Order(reference.Id, MarketByOrderAction.Reduce, reference.Side, reference.Ticks, quantityReduced));
                reference.Quantity -= quantityReduced;
            }
            else
            {
                int newTicks = kind < 0.75 ? reference.Ticks : _random.Next(1000, 1101);           // increase and/or price change: cancel + add
                int newQuantity = kind < 0.75 ? reference.Quantity + _random.Next(1, 500) : reference.Quantity;
                Apply(book, mbpByOrder, reference.Side, new Order(reference.Id, MarketByOrderAction.Cancel, reference.Side, reference.Ticks, reference.Quantity));
                Apply(book, mbpByOrder, reference.Side, new Order(reference.Id, MarketByOrderAction.Add, reference.Side, newTicks, newQuantity));
                reference.Ticks = newTicks;
                reference.Quantity = newQuantity;
                reference.Seq = ++_seq;
            }
        }
        else if (roll < 0.90)
        {
            // Cancel
            RefOrder reference = _reference[PickLiveId()];
            Apply(book, mbpByOrder, reference.Side, new Order(reference.Id, MarketByOrderAction.Cancel, reference.Side, reference.Ticks, reference.Quantity));
            RemoveLiveId(reference.Id);
            _reference.Remove(reference.Id);
        }
        else
        {
            // Trade: informational, must not mutate — random junk id on purpose
            Side side = _random.NextDouble() < 0.5 ? Side.Buy : Side.Sell;
            Apply(book, mbpByOrder, side, new Order((ulong)_random.NextInt64(), MarketByOrderAction.Trade, side, _random.Next(1000, 1101), _random.Next(1, 100)));
        }
    }

    private void Verify(MarketByOrderBook book, MarketByPriceFromOrders mbpByOrder)
    {
        byte[] bytes = new byte[book.SnapshotSizeOf()];
        ref MarketByOrder snapshot = ref book.CopyToSnapshot(7, bytes);

        VerifySide(snapshot.BidsAsSpan(bytes.AsSpan()), Side.Buy, bidsBestFirst: true);
        VerifySide(snapshot.AsksAsSpan(bytes.AsSpan()), Side.Sell, bidsBestFirst: false);

        // the converter's 64-tick book must hold exactly the book's levels within 64 ticks of each side's best
        if (!mbpByOrder.IsValid)
            throw new Exception("MarketByPriceFromOrders went not valid on a clean feed");
        VerifyWindow(book, in _marketByPrice64, "event by event");
    }

    private void VerifySide(ReadOnlySpan<Order> actual, Side side, bool bidsBestFirst)
    {
        RefOrder[] expected = _reference.Values
            .Where(o => o.Side == side)
            .OrderBy(o => bidsBestFirst ? -o.Ticks : o.Ticks)
            .ThenBy(o => o.Seq)
            .ToArray();

        if (actual.Length != expected.Length)
            throw new Exception($"{side} count mismatch: book {actual.Length}, reference {expected.Length}");

        for (int i = 0; i < expected.Length; i++)
        {
            ref readonly Order order = ref actual[i];
            RefOrder reference = expected[i];
            if (order.PriorityId != reference.Id || order.Level.Ticks != reference.Ticks || order.Level.Quantity != reference.Quantity ||
                order.OrderAction != MarketByOrderAction.Add || order.Side != side)
                throw new Exception($"{side}[{i}] mismatch: book (Id {order.PriorityId}, Ticks {order.Level.Ticks}, Qty {order.Level.Quantity}, {order.OrderAction}, {order.Side}), reference (Id {reference.Id}, Ticks {reference.Ticks}, Qty {reference.Quantity})");
        }
    }

    private void VerifyWireRoundTrip(MarketByOrderBook book)
    {
        byte[] bytes = new byte[book.SnapshotSizeOf()];
        book.CopyToSnapshot(7, bytes);

        using MarketByOrderBook copy = new MarketByOrderBook();
        copy.Apply(bytes);

        byte[] bytesFromCopy = new byte[copy.SnapshotSizeOf()];
        copy.CopyToSnapshot(7, bytesFromCopy);

        if (!bytes.AsSpan().SequenceEqual(bytesFromCopy))
            throw new Exception("Snapshot -> Apply -> Snapshot round trip is not byte-identical");

        // an MBO snapshot must also rebuild the converter's book to the same 64-tick window
        MarketByPriceFromOrders copyByOrder = new MarketByPriceFromOrders();
        MarketByPrice64 copyMarketByPrice64 = new MarketByPrice64();
        copyByOrder.Apply(bytes, ref copyMarketByPrice64);
        VerifyWindow(book, in copyMarketByPrice64, "from a snapshot");
    }

    // The book's levels within 64 ticks of each side's best must be exactly the 64-tick book's, best first
    private static void VerifyWindow(MarketByOrderBook book, in MarketByPrice64 marketByPrice64, string how)
    {
        byte[] mbpFromBook = new byte[book.MarketByPriceSizeOf(int.MaxValue)];
        ref MarketByPrice fullDepth = ref book.CopyToMarketByPriceSnapshot(7, mbpFromBook, int.MaxValue);
        Level[] expectedBids = Window(fullDepth.BidsAsSpan(mbpFromBook).ToArray());
        Level[] expectedAsks = Window(fullDepth.AsksAsSpan(mbpFromBook).ToArray());
        List<Level> actualBids = new List<Level>();
        foreach (Level level in marketByPrice64.EnumerateBids()) actualBids.Add(level);
        List<Level> actualAsks = new List<Level>();
        foreach (Level level in marketByPrice64.EnumerateAsks()) actualAsks.Add(level);
        if (!expectedBids.SequenceEqual(actualBids) || !expectedAsks.SequenceEqual(actualAsks))
            throw new Exception($"MarketByPriceFromOrders ({how}) diverged: book {book}, bids {actualBids.Count} of {expectedBids.Length}, asks {actualAsks.Count} of {expectedAsks.Length}");
    }

    // A side's levels, best first, within 64 ticks of its best
    private static Level[] Window(Level[] levelsBestFirst) =>
        levelsBestFirst.Length == 0 ? levelsBestFirst : levelsBestFirst.Where(level => Math.Abs(level.Ticks - levelsBestFirst[0].Ticks) < SideByPrice64.Capacity).ToArray();

    private ulong PickLiveId() => _liveIds[_random.Next(_liveIds.Count)];

    private void RemoveLiveId(ulong id)
    {
        int index = _liveIndex[id];
        ulong last = _liveIds[^1];
        _liveIds[index] = last;
        _liveIndex[last] = index;
        _liveIds.RemoveAt(_liveIds.Count - 1);
        _liveIndex.Remove(id);
    }
}
