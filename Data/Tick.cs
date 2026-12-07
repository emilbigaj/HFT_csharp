//BEGIN_FILE HFT/Data/Tick.cs
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Serialization;
using Tools;

namespace Data;

[RegisterJson]
public struct MarketByPriceDump
{
    public TickHeader Header { get; set; }
    public int BidsCount { get; set; }
    public int AsksCount { get; set; }
    public Level[] Bids { get; set; }
    public Level[] Asks { get; set; }
}

[RegisterJson]
public enum Side : sbyte
{
    Flat = 0,
    Buy = 1,
    Sell = -1,
}

// Who started a trade. Buy, Sell and None keep the +1, -1 and 0 the Trade message carried before this enum, which the C++
// server sends too: never renumber (see Spec.md "Who started a trade").
[RegisterJson]
public enum AggressorSide : sbyte
{
    Sell = -1,     // a seller hit the bids
    None = 0,      // no aggressor known
    Buy = 1,       // a buyer took the asks
    Auction = 2,   // an auction's uncross: both sides matched at once, no aggressor
    Hidden = 3,        // against liquidity the book never showed (a hidden or midpoint order): no displayed level was taken
    ImpliedBuy = 4,    // a buyer's lots that matched through implied liquidity: no outright level here was taken (see Spec.md "Implied trades")
    ImpliedSell = 5,   // a seller's lots that matched through implied liquidity: no outright level here was taken
    LegBuy = 6,        // a buyer in another book whose implied match took displayed asks here
    LegSell = 7,       // a seller in another book whose implied match took displayed bids here
}

public static class AggressorSides
{
    /// The direction of an aggressor in this book, for order flow: +1 a buyer, -1 a seller, outright or implied; 0 none, auction,
    /// hidden, and a leg (its aggressor was in another book, where it counts). Never what a trade took off the book: see TryGetTakenSide.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int GetSign(this AggressorSide aggressorSide) => aggressorSide switch
    {
        AggressorSide.Buy or AggressorSide.ImpliedBuy => 1,
        AggressorSide.Sell or AggressorSide.ImpliedSell => -1,
        _ => 0,
    };

    /// The book side a trade took displayed lots from: the asks for a buy, the bids for a sell, here or through a leg.
    /// Returns false for a trade that took none: implied, auction, hidden or unknown.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryGetTakenSide(this AggressorSide aggressorSide, out Side takenSide)
    {
        takenSide = aggressorSide is AggressorSide.Buy or AggressorSide.LegBuy ? Side.Sell : Side.Buy;
        return aggressorSide is AggressorSide.Buy or AggressorSide.Sell or AggressorSide.LegBuy or AggressorSide.LegSell;
    }

    /// True for a seller, here, through other books or through a leg: its print rides a market-by-order message's ask array.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsSeller(this AggressorSide aggressorSide) => aggressorSide is AggressorSide.Sell or AggressorSide.ImpliedSell or AggressorSide.LegSell;
}

// dont ever edit this! TickHistory will break.
[RegisterJson]
public enum TickType : byte
{
    Trade = 0,
    Quote = 1,
    MarketByPrice = 2,
    MarketByPriceSnapshot = 3,
    MarketByPriceUpdate = 4,
    MarketByPricePartialUpdate = 5,
    MarketByPriceDelta = 6,
    Settlement = 7,
    MarketByOrder = 8,
    MarketByOrderSnapshot = 9,
    MarketByOrderUpdate = 10,
    MarketByOrderPartialUpdate = 11,
    MarketByOrderDelta = 12,
    TradingStatus = 20,
}

public static class TickTypeExtensions
{
    // A record stored as one 64-byte Tick (header plus fixed fields), not a variable-length message: Settlement, TradingStatus.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsTick(this TickType tickType) => tickType == TickType.Settlement || tickType == TickType.TradingStatus;
}


[RegisterJson]
public enum TradingStatus : byte
{
    Unknown = 0,   // uninitialized, CME UnknownorInvalid(20) / NoValue(255)
    Open,          // ReadyToTrade(17)
    Closed,        // Close(4), NotAvailableForTrading(18), PostClose(26)
    Auction,       // PreOpen(21), NewPriceIndication(15), PreCross(24), Cross(25)
    Halted,        // TradingHalt(2)
};


[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
public struct Level(int Ticks, int Quantity)
{
    public int Ticks = Ticks;
    public int Quantity = Quantity;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator ==(Level left, Level right)
    {
        return left.Ticks == right.Ticks && left.Quantity == right.Quantity;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator !=(Level left, Level right)
    {
        return !(left == right);
    }

    public override string ToString() => Json.Serialize(this);

}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson] // 32 bytes
public struct TickHeader(TickType tickType, int instrumentId, Timestamp exchangeTimestamp, Timestamp sendingTimestamp, Timestamp nicTimestamp, Venue venue = Venue.Own)
{
    public TickType TickType = tickType;
    public Venue Venue = venue;   // @1: where it happened; Own (0) for every CME tick and every file written before venues
    // Why: plain bytes, not a fixed buffer: a fixed buffer puts a stack-cookie check in every frame holding the struct
    private byte _reserved1;
    private byte _reserved2;
    public int InstrumentId = instrumentId;
    public Timestamp ExchangeTimestamp = exchangeTimestamp; // message was received by the Market Segment Gateway and had FIFO order handling applied
    public Timestamp SendingTimestamp = sendingTimestamp; // timestamp from the exchange - when did the exchange put the packet on the wire
    public Timestamp NicTimestamp = nicTimestamp; // when did the packet arrive at the useres network card

    public override string ToString() => Json.Serialize(this);
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
public struct Quote
{
    public double TickSize;
    public Level Bid;
    public Level Ask;

    public Quote(Level bid, Level ask, double tickSize)
    {
        Bid = bid;
        Ask = ask;
        TickSize = tickSize;
    }
    public double MicroPrice => (Bid.Ticks * Ask.Quantity + Ask.Ticks * Bid.Quantity) * TickSize / (Bid.Quantity + Ask.Quantity) ;
    public double MidPrice => (Bid.Ticks + Ask.Ticks) * 0.5 * TickSize;

    public double ClampedMicroPrice
    {
        get
        {
            double mid = (Bid.Ticks + Ask.Ticks) * 0.5 * TickSize;
            double spread = (Ask.Ticks - Bid.Ticks) * TickSize;
            double imbalance = (Bid.Quantity - Ask.Quantity) / (double)(Bid.Quantity + Ask.Quantity);
            return mid + imbalance * Math.Min(spread, TickSize) * 0.5;
        }
    }
    public double BidPrice => Bid.Ticks * TickSize;
    public double AskPrice => Ask.Ticks * TickSize;
}

[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 64)]
[RegisterJson]
public struct Tick
{
    public TickHeader TickHeader;

    public int SizeOf()
    {
        return TickHeader.TickType switch
        {
            TickType.Settlement => Unsafe.SizeOf<Settlement>(),
            TickType.TradingStatus => Unsafe.SizeOf<TradingStatusUpdate>(),
            _ => throw new NotSupportedException($"Unsupported tick type: {TickHeader.TickType}")
        };
    }

    public ref Settlement AsSettlement()
    {
        ref Settlement settlement = ref Unsafe.As<Tick, Settlement>(ref Unsafe.AsRef(in this));
        if (settlement.TickHeader.TickType != TickType.Settlement)
            throw new NotSupportedException();
        return ref settlement;
    }

    public ref TradingStatusUpdate AsTradingStatusUpdate()
    {
        ref TradingStatusUpdate tradingStatusUpdate = ref Unsafe.As<Tick, TradingStatusUpdate>(ref Unsafe.AsRef(in this));
        if (tradingStatusUpdate.TickHeader.TickType != TickType.TradingStatus)
            throw new NotSupportedException();
        return ref tradingStatusUpdate;
    }
    public override string ToString()
    {
        return Json.Serialize(this);
    }
}

[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 64)]
[RegisterJson]
public struct Settlement
{
    public TickHeader TickHeader;
    public double Price;
    public Settlement(int instrumentId, Timestamp timestamp, double price)
    {
        TickHeader = new(TickType.Settlement, instrumentId, timestamp, timestamp, timestamp);
        Price = price;
    }
    public override string ToString()
    {
        return Json.Serialize(this);
    }

}

[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 64)]
[RegisterJson]
public struct TradingStatusUpdate
{
    public TickHeader TickHeader;
    public TradingStatus TradingStatus;
    public TradingStatusUpdate(int instrumentId, Timestamp timestamp, TradingStatus tradingStatus)
    {
        TickHeader = new(TickType.TradingStatus, instrumentId, timestamp, timestamp, timestamp);
        TradingStatus = tradingStatus;
    }
    public override string ToString()
    {
        return Json.Serialize(this);
    }

}


/// One matching event in one packet: every price one aggressor traded at, with the lots there, one level per price. So a Trade has
/// one aggressor (AggressorSide), one exchange timestamp and one NIC timestamp. A matching event too big for one packet comes in two
/// packets and is two Trades. The live feed sends a Trade ahead of the book message that tells the same change (see Spec.md "A trade moves the book").
/// Layout: [ TickHeader | AggressorSide | LevelsCount | levels[0..LevelsCount-1] ]
[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
public struct Trade
{
    public TickHeader TickHeader;
    public AggressorSide AggressorSide;   // who started it; only a Buy or a Sell took displayed levels
    public int LevelsCount;
    public Trade(int instrumentId, Timestamp exchangeTimestamp, Timestamp sendingTimestamp, Timestamp nicTimestamp, AggressorSide aggressorSide, int levelsCount)
    {
        TickHeader = new(TickType.Trade, instrumentId, exchangeTimestamp, sendingTimestamp, nicTimestamp);
        AggressorSide = aggressorSide;
        LevelsCount = levelsCount;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int SizeOf() => SizeOf(LevelsCount);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int SizeOf(int levelsCount)
        => Unsafe.SizeOf<Trade>() + levelsCount * Unsafe.SizeOf<Level>();

    // The most bytes the change of this trade's levels takes as a book message: a level is written only where the book holds one, so never more than one side holds
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int SizeOfDelta() => MarketByPrice.SizeOf(bidsCount: Math.Min(LevelsCount, SideByPrice64.Capacity), asksCount: 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Span<Level> LevelsAsSpan(Span<byte> src)
        => MemoryMarshal.Cast<byte, Level>(src.Slice(Unsafe.SizeOf<Trade>(), LevelsCount * Unsafe.SizeOf<Level>()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<Level> LevelsAsSpan(ReadOnlySpan<byte> src)
        => MemoryMarshal.Cast<byte, Level>(src.Slice(Unsafe.SizeOf<Trade>(), LevelsCount * Unsafe.SizeOf<Level>()));

    public override string ToString()
    {
        return Json.Serialize(this);
    }
}

public enum MarketByOrderAction : byte
{
    Add = 0, // order added to this level
    Reduce = 1, // order quantity reduced in place, keeps queue position; Level.Quantity = quantity reduced by. increases and price changes are treated as a cancel + add
    Cancel = 2, // order removed from this level
    Trade = 3,
    // In memory only, never in a file: what OwnOrderFilter makes of the prints our own live orders took part in (see Spec.md "Own orders")
    OwnTakerTrade = 4,  // a print whose aggressor was our own order
    OwnMakerTrade = 5,  // a print some of whose lots filled our own resting orders: how many is in its priority id field, which a print does not use
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
public struct Order
{
    // byte 0 = the resting order's Side for an add, reduce or cancel, the AggressorSide for a print; byte 1 = action; bytes 2-7 = priority id (48 bits)
    private ulong _packedPriorityIdAndAction;
    public ulong PriorityId => _packedPriorityIdAndAction >> 16;
    public MarketByOrderAction OrderAction => (MarketByOrderAction)((_packedPriorityIdAndAction >> 8) & 0xFF);
    /// The resting order's side: an add, a reduce or a cancel.
    public Side Side => (Side)(sbyte)(_packedPriorityIdAndAction & 0xFF);
    /// A print's kind: who started it and whether it took levels in this book. A file before 2026-12-07 holds only Buy, Sell and None,
    /// the same numbers its side byte had (see Spec.md "Implied trades").
    [JsonIgnore]   // derived view of byte 0, which Side already shows
    public AggressorSide AggressorSide => (AggressorSide)(sbyte)(_packedPriorityIdAndAction & 0xFF);

    public Level Level;
    public Order(ulong priorityId, MarketByOrderAction mboAction, Side sideOfMaker, int ticks, int quantity)
    {
        _packedPriorityIdAndAction = (priorityId << 16) | ((ulong)mboAction << 8) | (byte)sideOfMaker;
        Level = new Level{Ticks = ticks, Quantity = quantity};
    }

    /// True for a print, as recorded or as OwnOrderFilter marked it: it says what traded and moves no order.
    [JsonIgnore]   // derived view of the action
    public bool IsPrint => OrderAction is MarketByOrderAction.Trade or MarketByOrderAction.OwnTakerTrade or MarketByOrderAction.OwnMakerTrade;

    /// How many of this print's lots filled our own resting live orders: 0 on anything but an OwnMakerTrade.
    [JsonIgnore]   // derived view of the priority id field
    public int OwnFillQuantity => OrderAction == MarketByOrderAction.OwnMakerTrade ? (int)PriorityId : 0;

    /// A print of this kind: lots at one price.
    public static Order NewTrade(AggressorSide aggressorSide, int ticks, int quantity) => new()
    {
        _packedPriorityIdAndAction = ((ulong)MarketByOrderAction.Trade << 8) | (byte)aggressorSide,
        Level = new Level { Ticks = ticks, Quantity = quantity },
    };

    /// This print as one whose aggressor was our own live order.
    public Order NewOwnTakerTrade() => new(0, MarketByOrderAction.OwnTakerTrade, Side, Level.Ticks, Level.Quantity);

    /// This print as one ownFillQuantity of whose lots filled our own resting live orders.
    public Order NewOwnMakerTrade(int ownFillQuantity) => new((ulong)ownFillQuantity, MarketByOrderAction.OwnMakerTrade, Side, Level.Ticks, Level.Quantity);
}

/// <summary>
/// Market-by-Order wire message: header + counts + trailing Order arrays (bids then asks).
/// Layout:
/// [ TickHeader | BidsCount:int | AsksCount:int | bidOrders[0..BidsCount-1] | askOrders[0..AsksCount-1] ]
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
public struct MarketByOrder
{
    public TickHeader TickHeader;
    public int BidsCount;
    public int AsksCount;
    public MarketByOrder(TickType mboType, int instrumentId, Timestamp exchangeTimestamp, Timestamp sendingTimestamp, Timestamp nicTimestamp, int bidsCount, int asksCount)
    {
        if (!(mboType == TickType.MarketByOrderSnapshot || mboType == TickType.MarketByOrderUpdate || mboType == TickType.MarketByOrderPartialUpdate || mboType == TickType.MarketByOrderDelta))
            throw new ArgumentException($"Invalid mboType: {mboType}");
        TickHeader = new TickHeader(mboType, instrumentId, exchangeTimestamp, sendingTimestamp, nicTimestamp);
        BidsCount = bidsCount;
        AsksCount = asksCount;
    }

    // ----- Size helpers -----
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int SizeOf() => SizeOf(BidsCount, AsksCount);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int SizeOfOrders() => (BidsCount + AsksCount) * Unsafe.SizeOf<Order>();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int SizeOf(int bidsCount, int asksCount)
        => Unsafe.SizeOf<MarketByOrder>() + (bidsCount + asksCount) * Unsafe.SizeOf<Order>();

    // ===== Instance Span-based accessors (no unsafe/pinning) =====

    /// <summary>Span over bid orders stored immediately after the header.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Span<Order> BidsAsSpan(Span<byte> src)
    {
        int headerBytes = Unsafe.SizeOf<MarketByOrder>();
        int orderBytes = Unsafe.SizeOf<Order>();
        return MemoryMarshal.Cast<byte, Order>(src.Slice(headerBytes, BidsCount * orderBytes));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<Order> BidsAsSpan(ReadOnlySpan<byte> src)
    {
        int headerBytes = Unsafe.SizeOf<MarketByOrder>();
        int orderBytes = Unsafe.SizeOf<Order>();
        return MemoryMarshal.Cast<byte, Order>(src.Slice(headerBytes, BidsCount * orderBytes));
    }

    /// <summary>Span over ask orders stored after the bids block.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Span<Order> AsksAsSpan(Span<byte> src)
    {
        int headerBytes = Unsafe.SizeOf<MarketByOrder>();
        int orderBytes = Unsafe.SizeOf<Order>();
        int bidsBytes = BidsCount * orderBytes;
        return MemoryMarshal.Cast<byte, Order>(src.Slice(headerBytes + bidsBytes, AsksCount * orderBytes));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<Order> AsksAsSpan(ReadOnlySpan<byte> src)
    {
        int headerBytes = Unsafe.SizeOf<MarketByOrder>();
        int orderBytes = Unsafe.SizeOf<Order>();
        int bidsBytes = BidsCount * orderBytes;
        return MemoryMarshal.Cast<byte, Order>(src.Slice(headerBytes + bidsBytes, AsksCount * orderBytes));
    }
}


/// <summary>
/// Market-by-Price wire message: header + counts + trailing Level arrays (bids then asks).
/// Layout:
/// [ TickHeader | BidsCount:int | AsksCount:int | bids[0..BidsCount-1] | asks[0..AsksCount-1] ]
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
public struct MarketByPrice
{
    public TickHeader TickHeader;
    public int BidsCount;
    public int AsksCount;
    public MarketByPrice(TickType mbpType, int instrumentId, Timestamp exchangeTimestamp, Timestamp sendingTimestamp, Timestamp nicTimestamp, int bidsCount, int asksCount)
    {
        if (!(mbpType == TickType.MarketByPriceSnapshot || mbpType == TickType.MarketByPriceUpdate || mbpType == TickType.MarketByPricePartialUpdate || mbpType == TickType.MarketByPricePartialUpdate))
            throw new ArgumentException($"Invalid mbpType: {mbpType}");
        TickHeader = new TickHeader(mbpType, instrumentId, exchangeTimestamp, sendingTimestamp, nicTimestamp);
        BidsCount = bidsCount;
        AsksCount = asksCount;
    }


    // ----- Pointer helpers (unsafe) -----
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public unsafe static Level* GetBidsPtr(MarketByPrice* mbpPtr)
        => (Level*)((byte*)mbpPtr + Unsafe.SizeOf<MarketByPrice>());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public unsafe static Level* GetAsksPtr(MarketByPrice* mbpPtr)
        => GetBidsPtr(mbpPtr) + mbpPtr->BidsCount;

    public readonly string BidsAsString
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            unsafe
            {
                fixed (MarketByPrice* mbpPtr = &this)
                {
                    Level* bidsPtr = GetBidsPtr(mbpPtr);
                    ReadOnlySpan<Level> bids = new ReadOnlySpan<Level>(bidsPtr, BidsCount);
                    return ToString(bids);
                }
            }
        }
    }

    public readonly string AsksAsString
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            unsafe
            {
                fixed (MarketByPrice* mbpPtr = &this)
                {
                    Level* asksPtr = GetAsksPtr(mbpPtr);
                    ReadOnlySpan<Level> asks = new ReadOnlySpan<Level>(asksPtr, AsksCount);
                    return ToString(asks);
                }
            }
        }
    }

    public static string ToString(ReadOnlySpan<Level> levels)
    {
        System.Text.StringBuilder sb = new System.Text.StringBuilder();
        sb.Append("[");
        for (int i = 0; i < levels.Length; i++)
        {
            if (i > 0) sb.Append(", ");
            sb.Append($"({levels[i].Ticks}, {levels[i].Quantity})");
        }
        sb.Append("]");
        return sb.ToString();
    }



    // ----- Size helpers -----
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int SizeOf() => SizeOf(BidsCount, AsksCount);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int SizeOfLevels() => (BidsCount + AsksCount) * Unsafe.SizeOf<Level>();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int SizeOf(int bidsCount, int asksCount)
        => Unsafe.SizeOf<MarketByPrice>() + (bidsCount + asksCount) * Unsafe.SizeOf<Level>();

    // ===== Instance Span-based accessors (no unsafe/pinning) =====

    /// <summary>Span over bids stored immediately after the header.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Span<Level> BidsAsSpan(Span<byte> src)
    {
        int headerBytes = Unsafe.SizeOf<MarketByPrice>();
        int levelBytes = Unsafe.SizeOf<Level>();
        return MemoryMarshal.Cast<byte, Level>(src.Slice(headerBytes, BidsCount * levelBytes));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<Level> BidsAsSpan(ReadOnlySpan<byte> src)
    {
        int headerBytes = Unsafe.SizeOf<MarketByPrice>();
        int levelBytes = Unsafe.SizeOf<Level>();
        return MemoryMarshal.Cast<byte, Level>(src.Slice(headerBytes, BidsCount * levelBytes));
    }

    /// <summary>Span over asks stored after the bids block.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Span<Level> AsksAsSpan(Span<byte> src)
    {
        int headerBytes = Unsafe.SizeOf<MarketByPrice>();
        int levelBytes = Unsafe.SizeOf<Level>();
        int bidsBytes = BidsCount * levelBytes;
        return MemoryMarshal.Cast<byte, Level>(src.Slice(headerBytes + bidsBytes, AsksCount * levelBytes));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<Level> AsksAsSpan(ReadOnlySpan<byte> src)
    {
        int headerBytes = Unsafe.SizeOf<MarketByPrice>();
        int levelBytes = Unsafe.SizeOf<Level>();
        int bidsBytes = BidsCount * levelBytes;
        return MemoryMarshal.Cast<byte, Level>(src.Slice(headerBytes + bidsBytes, AsksCount * levelBytes));
    }


    public readonly override string ToString()
    {
        unsafe
        {
            // Take pointer to this struct instance
            fixed (MarketByPrice* mbpPtr = &this)
            {
                // Derive level pointers
                Level* bidsPtr = GetBidsPtr(mbpPtr);
                Level* asksPtr = GetAsksPtr(mbpPtr);

                // Wrap contiguous memory as spans (no allocation, no copy)
                ReadOnlySpan<Level> bids = new ReadOnlySpan<Level>(bidsPtr, BidsCount);
                ReadOnlySpan<Level> asks = new ReadOnlySpan<Level>(asksPtr, AsksCount);

                // Build a concrete DTO for AOT JSON serialization
                var obj = new MarketByPriceDump
                {
                    Header = TickHeader,
                    BidsCount = BidsCount,
                    AsksCount = AsksCount,
                    Bids = bids.ToArray(), // unavoidable small copy for JSON
                    Asks = asks.ToArray()
                };

                return Json.Serialize(obj);
            }
        }

    }



    public static ref MarketByPrice SnapshotAsUpdate(ReadOnlySpan<byte> past, ReadOnlySpan<byte> future, Span<byte> dst)
    {
        ref readonly MarketByPrice pastMbp = ref MemoryMarshal.AsRef<MarketByPrice>(past);
        ref readonly MarketByPrice futureMbp = ref MemoryMarshal.AsRef<MarketByPrice>(future);

        int maxBidChanges = pastMbp.BidsCount + futureMbp.BidsCount;
        int maxAskChanges = pastMbp.AsksCount + futureMbp.AsksCount;

        int maxSize = SizeOf(maxBidChanges, maxAskChanges);
        if (dst.Length < maxSize)
            throw new ArgumentException($"Destination span too small: {dst.Length} < {maxSize}");

        ref MarketByPrice updateMbp = ref MemoryMarshal.AsRef<MarketByPrice>(dst);

        updateMbp.TickHeader = new TickHeader(
            TickType.MarketByPriceUpdate,
            futureMbp.TickHeader.InstrumentId,
            futureMbp.TickHeader.ExchangeTimestamp,
            futureMbp.TickHeader.SendingTimestamp,
            futureMbp.TickHeader.NicTimestamp
        );

        ReadOnlySpan<Level> pastBids = pastMbp.BidsAsSpan(past);
        ReadOnlySpan<Level> pastAsks = pastMbp.AsksAsSpan(past);
        ReadOnlySpan<Level> futureBids = futureMbp.BidsAsSpan(future);
        ReadOnlySpan<Level> futureAsks = futureMbp.AsksAsSpan(future);

        // ---- BIDS ----
        // temporarily claim max space so BidsAsSpan(...) returns a big span
        updateMbp.BidsCount = maxBidChanges;
        int bidsWritten = DiffBids(pastBids, futureBids, updateMbp.BidsAsSpan(dst));
        updateMbp.BidsCount = bidsWritten;   // final count

        // ---- ASKS ----
        // BidsCount is final now, so asks will start at the correct offset
        updateMbp.AsksCount = maxAskChanges;
        int asksWritten = DiffAsks(pastAsks, futureAsks, updateMbp.AsksAsSpan(dst));
        updateMbp.AsksCount = asksWritten;   // final count

        return ref MemoryMarshal.AsRef<MarketByPrice>(dst);
    }


    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int DiffBids(ReadOnlySpan<Level> past, ReadOnlySpan<Level> future, Span<Level> dst)
    {
        return Diff(past, future, dst, false);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int DiffAsks(ReadOnlySpan<Level> past, ReadOnlySpan<Level> future, Span<Level> dst)
    {
        return Diff(past, future, dst, true);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Diff(ReadOnlySpan<Level> past, ReadOnlySpan<Level> future, Span<Level> dst, bool isAsk)
    {
        int pastIndex = 0;
        int futureIndex = 0;
        int destinationIndex = 0;

        while (pastIndex < past.Length && futureIndex < future.Length)
        {
            int pastTicks = past[pastIndex].Ticks;
            int futureTicks = future[futureIndex].Ticks;

            if (pastTicks == futureTicks)
            {
                if (past[pastIndex].Quantity != future[futureIndex].Quantity)
                {
                    dst[destinationIndex] = future[futureIndex];
                    destinationIndex++;
                }

                pastIndex++;
                futureIndex++;
            }
            else
            {
                bool isPastMissingInFuture = isAsk ? (pastTicks < futureTicks) : (pastTicks > futureTicks);

                if (isPastMissingInFuture)
                {
                    dst[destinationIndex] = new Level(pastTicks, 0);
                    destinationIndex++;
                    pastIndex++;
                }
                else
                {
                    dst[destinationIndex] = future[futureIndex];
                    destinationIndex++;
                    futureIndex++;
                }
            }
        }

        while (futureIndex < future.Length)
        {
            dst[destinationIndex] = future[futureIndex];
            destinationIndex++;
            futureIndex++;
        }

        while (pastIndex < past.Length)
        {
            dst[destinationIndex] = new Level(past[pastIndex].Ticks, 0);
            destinationIndex++;
            pastIndex++;
        }

        return destinationIndex;
    }
}
//END_FILE HFT/Data/Tick.cs