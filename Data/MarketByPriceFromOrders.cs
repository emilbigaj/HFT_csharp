using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Data;

/// Receives each price level a MarketByPriceFromOrders writes: the level's new total, 0 when it empties.
public interface IPriceLevelChanged
{
    void OnPriceLevelChanged(Side side, int ticks, int quantity);
}

/// The receiver for a caller that only wants the book.
public struct NoPriceLevelChanged : IPriceLevelChanged
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly void OnPriceLevelChanged(Side side, int ticks, int quantity) { }
}

/// One side of a market-by-order feed's full depth, by price: each level's total in a dense array over a window of ticks around an
/// anchor price, an occupancy bitmap that finds the next level in a few word reads, and a short list for the rare level outside the
/// window (see Spec.md "Market by price from orders"). Feed thread only; hot path: no allocation after construction, no exceptions.
public sealed class PriceLevelsByTicks
{
    public const int s_defaultWidth = 1 << 17;   // 131,072 ticks: at 65,536, NQ's asks near 35,000 overflowed the far-price list (see Spec.md "Market by price from orders")
    public const int s_defaultOutlierCapacity = 64;

    public readonly Side Side;
    private readonly int _width;                 // a power of two
    private readonly int[] _quantities;          // level total by offset from _baseTicks
    private readonly ulong[] _occupied;          // bit set where the total is above 0
    private readonly Level[] _outliers;          // levels outside the window, unordered
    private int _outlierCount;
    private int _levelCount;                     // levels above 0, in the window and outside it
    private int _baseTicks;                      // the ticks of offset 0
    private bool _isAnchored;                    // false until the first level centres the window on itself

    public bool IsEmpty => _levelCount == 0;

    public PriceLevelsByTicks(Side side, int width = s_defaultWidth, int outlierCapacity = s_defaultOutlierCapacity)
    {
        Side = side;
        _width = width;
        _quantities = new int[width];
        _occupied = new ulong[width / 64];
        _outliers = new Level[outlierCapacity];
    }

    /// Empties the side and centres its window on these ticks; the first level centres it when anchorTicks is null. Cold: a snapshot.
    public void Clear(int? anchorTicks)
    {
        Array.Clear(_quantities);
        Array.Clear(_occupied);
        _outlierCount = 0;
        _levelCount = 0;
        _isAnchored = anchorTicks.HasValue;
        _baseTicks = GetBaseTicks(anchorTicks ?? 0);
    }

    // The window's first ticks when centred on these. Why clamped in 64-bit: near int.MinValue or int.MaxValue the window would wrap (see Spec.md "Market by price from orders")
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int GetBaseTicks(int anchorTicks) => (int)Math.Clamp((long)anchorTicks - _width / 2, int.MinValue, (long)int.MaxValue - _width + 1);

    /// Moves the level at these ticks by delta. Returns false, changing nothing, when the total would go negative or a new level
    /// outside the window finds the outlier list full: the feed no longer describes this book.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryAdd(int ticks, int delta, out int total)
    {
        // Step 1: the first level of an unanchored side centres the window on itself
        if (!_isAnchored)
        {
            _baseTicks = GetBaseTicks(ticks);
            _isAnchored = true;
        }

        // Step 2: inside the window, the array, its bit and the level count. Why 64-bit: a far price would wrap into the window
        long longOffset = (long)ticks - _baseTicks;
        if ((ulong)longOffset >= (ulong)_width)
            return TryAddOutlier(ticks, delta, out total);
        int offset = (int)longOffset;
        ref int quantity = ref _quantities[offset];
        total = quantity + delta;
        if (total < 0)
            return false;
        _levelCount += (total > 0 ? 1 : 0) - (quantity > 0 ? 1 : 0);
        quantity = total;
        ref ulong word = ref _occupied[offset >> 6];
        ulong bit = 1UL << (offset & 63);
        word = total > 0 ? word | bit : word & ~bit;
        return true;
    }

    /// The total at these ticks, 0 where there is none.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GetQuantity(int ticks)
    {
        long offset = (long)ticks - _baseTicks;   // Why 64-bit: a far price would wrap into the window
        if ((ulong)offset < (ulong)_width)
            return _quantities[offset];
        for (int outlierIndex = 0; outlierIndex < _outlierCount; outlierIndex++)
            if (_outliers[outlierIndex].Ticks == ticks)
                return _outliers[outlierIndex].Quantity;
        return 0;
    }

    /// The nearest level strictly worse than these ticks (lower for bids, higher for asks); false when the side has none.
    public bool TryGetNextWorse(int ticks, out int nextTicks)
    {
        // Step 1: the window, through the bitmap. Why 64-bit and clamped: an extreme price such as int.MaxValue would wrap the offset
        int clampedOffset = (int)Math.Clamp((long)ticks - _baseTicks, -1L, _width);
        bool _isFound = Side == Side.Buy ? TryFindBelow(clampedOffset, out int offset) : TryFindAbove(clampedOffset, out offset);
        nextTicks = _isFound ? _baseTicks + offset : 0;

        // Step 2: an outlier nearer than that
        for (int outlierIndex = 0; outlierIndex < _outlierCount; outlierIndex++)
        {
            int outlierTicks = _outliers[outlierIndex].Ticks;
            bool isWorse = Side == Side.Buy ? outlierTicks < ticks : outlierTicks > ticks;
            bool isNearer = !_isFound || (Side == Side.Buy ? outlierTicks > nextTicks : outlierTicks < nextTicks);
            if (isWorse && isNearer)
            {
                nextTicks = outlierTicks;
                _isFound = true;
            }
        }
        return _isFound;
    }

    // The highest occupied offset below this one
    private bool TryFindBelow(int offset, out int foundOffset)
    {
        int index = Math.Min(offset, _width) - 1;
        foundOffset = 0;
        if (index < 0)
            return false;
        int wordIndex = index >> 6;
        ulong bits = _occupied[wordIndex] & (~0UL >> (63 - (index & 63)));
        while (true)
        {
            if (bits != 0)
            {
                foundOffset = (wordIndex << 6) + 63 - BitOperations.LeadingZeroCount(bits);
                return true;
            }
            if (--wordIndex < 0)
                return false;
            bits = _occupied[wordIndex];
        }
    }

    // The lowest occupied offset above this one
    private bool TryFindAbove(int offset, out int foundOffset)
    {
        int index = Math.Max(offset, -1) + 1;
        foundOffset = 0;
        if (index >= _width)
            return false;
        int wordIndex = index >> 6;
        ulong bits = _occupied[wordIndex] & (~0UL << (index & 63));
        while (true)
        {
            if (bits != 0)
            {
                foundOffset = (wordIndex << 6) + BitOperations.TrailingZeroCount(bits);
                return true;
            }
            if (++wordIndex == _occupied.Length)
                return false;
            bits = _occupied[wordIndex];
        }
    }

    // A level outside the window: found, added or removed in the short list
    private bool TryAddOutlier(int ticks, int delta, out int total)
    {
        // Step 1: a level already in the list moves, and leaves it when it empties
        for (int outlierIndex = 0; outlierIndex < _outlierCount; outlierIndex++)
        {
            ref Level outlier = ref _outliers[outlierIndex];
            if (outlier.Ticks != ticks)
                continue;
            total = outlier.Quantity + delta;
            if (total < 0)
                return false;
            if (total == 0)
            {
                outlier = _outliers[--_outlierCount];
                _levelCount--;
            }
            else
                outlier = new Level(ticks, total);
            return true;
        }

        // Step 2: a new level joins it while there is room
        total = delta;
        if (delta < 0 || _outlierCount == _outliers.Length)
            return false;
        _outliers[_outlierCount++] = new Level(ticks, delta);
        _levelCount++;
        return true;
    }
}

/// Turns a market-by-order feed into the MarketByPrice64 a strategy reads. Each order event moves its price level's total in full
/// depth, the 64-tick book takes the new total, and when the book's best level empties the levels its window now reaches are put
/// back from full depth: a book fed only the levels that change would miss them (see Spec.md "Market by price from orders"). Feed
/// thread only; hot path: no allocation, lock, delegate or exception per event (15 to 19 ns an event measured). A feed it cannot
/// apply (a level going negative, an unknown action, too many far prices) empties the book and marks it not valid until the next
/// snapshot, so a strategy never quotes off a wrong book; so does Reset, for a gap the feed handler sees. A snapshot comes in one
/// message or in parts (BeginSnapshot, AddSnapshotOrders, EndSnapshot), as CME's order-book snapshot feed sends it.
public sealed class MarketByPriceFromOrders
{
    private readonly PriceLevelsByTicks _bidLevels;
    private readonly PriceLevelsByTicks _askLevels;

    public bool IsValid { get; private set; } = true;   // false after an event it could not apply, a Reset, or while a snapshot loads, until a snapshot ends whole
    private bool _isSnapshotWhole;                       // true from BeginSnapshot until a part fails to go in or a Reset; EndSnapshot validates only a whole snapshot

    public MarketByPriceFromOrders(int width = PriceLevelsByTicks.s_defaultWidth, int outlierCapacity = PriceLevelsByTicks.s_defaultOutlierCapacity)
    {
        _bidLevels = new PriceLevelsByTicks(Side.Buy, width, outlierCapacity);
        _askLevels = new PriceLevelsByTicks(Side.Sell, width, outlierCapacity);
    }

    /// True while this side has any level in full depth.
    public bool HasLevels(Side side) => !GetLevels(side).IsEmpty;

    /// The full-depth total at these ticks, beyond the book's window too; 0 where there is none.
    public int GetQuantity(Side side, int ticks) => GetLevels(side).GetQuantity(ticks);

    /// Applies one [MarketByOrder | bids | asks] message to the book: a snapshot rebuilds it, an update moves its levels.
    public void Apply(ReadOnlySpan<byte> message, ref MarketByPrice64 marketByPrice)
    {
        NoPriceLevelChanged noPriceLevelChanged = default;
        Apply(message, ref marketByPrice, ref noPriceLevelChanged);
    }

    /// The same, telling the receiver every level an update writes; a snapshot tells nothing, the caller reads the rebuilt book.
    public void Apply<TPriceLevelChanged>(ReadOnlySpan<byte> message, ref MarketByPrice64 marketByPrice, ref TPriceLevelChanged priceLevelChanged)
        where TPriceLevelChanged : struct, IPriceLevelChanged
    {
        // Step 1: a snapshot starts the book again; nothing else is applied while the book is not valid
        ref readonly MarketByOrder marketByOrder = ref MemoryMarshal.AsRef<MarketByOrder>(message);
        if (marketByOrder.TickHeader.TickType == TickType.MarketByOrderSnapshot)
            ApplySnapshot(in marketByOrder, message, ref marketByPrice);
        else if (marketByOrder.TickHeader.TickType != TickType.MarketByOrderUpdate)
            Reset(ref marketByPrice);
        else
        {
            // Step 2: each side's events, in feed order
            ApplyOrders(Side.Buy, marketByOrder.BidsAsSpan(message), ref marketByPrice, ref priceLevelChanged);
            ApplyOrders(Side.Sell, marketByOrder.AsksAsSpan(message), ref marketByPrice, ref priceLevelChanged);
        }

        // Step 3: the book's time is the message's
        marketByPrice.ExchangeTimestamp = marketByOrder.TickHeader.ExchangeTimestamp;
        marketByPrice.SendingTimestamp = marketByOrder.TickHeader.SendingTimestamp;
        marketByPrice.NicTimestamp = marketByOrder.TickHeader.NicTimestamp;
    }

    /// One side's order events, in feed order: each level's new total in full depth, then in the book.
    public void ApplyOrders<TPriceLevelChanged>(Side side, ReadOnlySpan<Order> orders, ref MarketByPrice64 marketByPrice, ref TPriceLevelChanged priceLevelChanged)
        where TPriceLevelChanged : struct, IPriceLevelChanged
    {
        PriceLevelsByTicks levels = GetLevels(side);
        ref SideByPrice64 sideByPrice = ref side == Side.Buy ? ref marketByPrice.Bids : ref marketByPrice.Asks;
        foreach (ref readonly Order order in orders)
        {
            // Step 1: a print moves nothing, and a book that is not valid takes nothing until a snapshot
            if (order.IsPrint)
                continue;
            if (!IsValid)
                return;

            // Step 2: the level's change: an add puts lots on, a reduce or a cancel takes them off
            int quantity = order.Level.Quantity;
            int delta = order.OrderAction switch
            {
                MarketByOrderAction.Add => quantity,
                MarketByOrderAction.Reduce or MarketByOrderAction.Cancel => -quantity,
                _ => 0,
            };
            int ticks = order.Level.Ticks;
            if (delta == 0 || !levels.TryAdd(ticks, delta, out int total))
            {
                Reset(ref marketByPrice);
                return;
            }

            // Step 3: the book takes the total; when its best level empties, its window reaches further and is refilled
            bool isBest = !sideByPrice.IsEmpty && ticks == sideByPrice.BestTicks;
            sideByPrice.TrySetQuantity(ticks, total, out _);
            priceLevelChanged.OnPriceLevelChanged(side, ticks, total);
            if (total == 0 && isBest)
                Refill(levels, ref sideByPrice, ticks, ref priceLevelChanged);
        }
    }

    // After the best level at these ticks emptied: every level between the old window's worst edge and the new one's goes back in
    private static void Refill<TPriceLevelChanged>(PriceLevelsByTicks levels, ref SideByPrice64 sideByPrice, int emptiedBestTicks, ref TPriceLevelChanged priceLevelChanged)
        where TPriceLevelChanged : struct, IPriceLevelChanged
    {
        // Step 1: the new best: the book's own, or the next level in full depth when nothing was left in the old window
        int step = sideByPrice.Side == Side.Buy ? -1 : 1;   // towards worse prices
        int windowTicks = SideByPrice64.Capacity - 1;
        if (sideByPrice.IsEmpty)
        {
            if (!levels.TryGetNextWorse(emptiedBestTicks, out int nextBestTicks))
                return;
            int nextBestQuantity = levels.GetQuantity(nextBestTicks);
            sideByPrice.TrySetQuantity(nextBestTicks, nextBestQuantity, out _);
            priceLevelChanged.OnPriceLevelChanged(levels.Side, nextBestTicks, nextBestQuantity);
        }

        // Step 2: the levels past the old window's edge, or past the new best, up to the new window's edge
        // Why 64-bit, the start clamped to int: an edge past int.MinValue or int.MaxValue would wrap and the walk would never end
        long newEdgeTicks = (long)sideByPrice.BestTicks + step * windowTicks;
        int _ticks = (int)Math.Clamp(step * Math.Max(step * ((long)emptiedBestTicks + step * windowTicks), step * (long)sideByPrice.BestTicks), int.MinValue, int.MaxValue);
        while (levels.TryGetNextWorse(_ticks, out int nextTicks) && step * (newEdgeTicks - nextTicks) >= 0L)
        {
            int nextQuantity = levels.GetQuantity(nextTicks);
            sideByPrice.TrySetQuantity(nextTicks, nextQuantity, out _);
            priceLevelChanged.OnPriceLevelChanged(levels.Side, nextTicks, nextQuantity);
            _ticks = nextTicks;
        }
    }

    /// Starts a snapshot sent in parts: empties full depth and the book, which stays not valid until EndSnapshot. Each side's array
    /// centres on that side's best price as the caller knows it (CME's 10-level book), or on its first order when null. Cold.
    public void BeginSnapshot(ref MarketByPrice64 marketByPrice, int? bestBidTicks, int? bestAskTicks)
    {
        _bidLevels.Clear(bestBidTicks);
        _askLevels.Clear(bestAskTicks);
        Reset(ref marketByPrice);
        _isSnapshotWhole = true;
    }

    /// One part of the snapshot: these resting orders of one side into full depth. A part that cannot go in spoils the snapshot.
    public void AddSnapshotOrders(Side side, ReadOnlySpan<Order> orders)
    {
        if (_isSnapshotWhole && !TryAddAll(GetLevels(side), orders))
            _isSnapshotWhole = false;
    }

    /// Ends the snapshot: the book takes each side's best level and the 63 ticks behind it, and becomes valid. A spoiled snapshot,
    /// or one a Reset interrupted, leaves the book empty and not valid.
    public void EndSnapshot(ref MarketByPrice64 marketByPrice)
    {
        if (!_isSnapshotWhole)
            return;
        Fill(_bidLevels, ref marketByPrice.Bids, int.MaxValue);
        Fill(_askLevels, ref marketByPrice.Asks, int.MinValue);
        _isSnapshotWhole = false;
        IsValid = true;
    }

    // A snapshot in one message: the parts calls, centred on its own best prices
    private void ApplySnapshot(in MarketByOrder marketByOrder, ReadOnlySpan<byte> message, ref MarketByPrice64 marketByPrice)
    {
        ReadOnlySpan<Order> bids = marketByOrder.BidsAsSpan(message);
        ReadOnlySpan<Order> asks = marketByOrder.AsksAsSpan(message);
        BeginSnapshot(ref marketByPrice, GetBestTicks(bids, isBid: true), GetBestTicks(asks, isBid: false));
        AddSnapshotOrders(Side.Buy, bids);
        AddSnapshotOrders(Side.Sell, asks);
        EndSnapshot(ref marketByPrice);
    }

    // A snapshot side's resting orders into full depth; false when one cannot go in
    private static bool TryAddAll(PriceLevelsByTicks levels, ReadOnlySpan<Order> orders)
    {
        foreach (ref readonly Order order in orders)
            if (!order.IsPrint && !levels.TryAdd(order.Level.Ticks, order.Level.Quantity, out _))
                return false;
        return true;
    }

    // The best level and every level within the book's window behind it, from full depth
    private static void Fill(PriceLevelsByTicks levels, ref SideByPrice64 sideByPrice, int betterThanEveryTicks)
    {
        if (!levels.TryGetNextWorse(betterThanEveryTicks, out int bestTicks))
            return;
        int step = sideByPrice.Side == Side.Buy ? -1 : 1;
        long edgeTicks = (long)bestTicks + step * (SideByPrice64.Capacity - 1);   // Why 64-bit: an edge past the int range would wrap and the walk would never end
        int _ticks = bestTicks;
        sideByPrice.TrySetQuantity(bestTicks, levels.GetQuantity(bestTicks), out _);
        while (levels.TryGetNextWorse(_ticks, out int nextTicks) && step * (edgeTicks - nextTicks) >= 0L)
        {
            sideByPrice.TrySetQuantity(nextTicks, levels.GetQuantity(nextTicks), out _);
            _ticks = nextTicks;
        }
    }

    // The best price among a snapshot side's orders; null when it has none
    private static int? GetBestTicks(ReadOnlySpan<Order> orders, bool isBid)
    {
        int? _bestTicks = null;
        foreach (ref readonly Order order in orders)
        {
            bool isBetter = _bestTicks == null || (isBid ? order.Level.Ticks > _bestTicks : order.Level.Ticks < _bestTicks);
            if (!order.IsPrint && isBetter)
                _bestTicks = order.Level.Ticks;
        }
        return _bestTicks;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private PriceLevelsByTicks GetLevels(Side side) => side == Side.Buy ? _bidLevels : _askLevels;

    /// Empties the book and marks it not valid until the next snapshot ends whole: for an event it cannot apply, and for the feed
    /// handler's packet gap, channel reset or failed check against the exchange's own book, so nothing quotes off a wrong book.
    public void Reset(ref MarketByPrice64 marketByPrice)
    {
        IsValid = false;
        _isSnapshotWhole = false;
        marketByPrice.Clear();
    }
}
