using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using System.Threading;
using Socket;
using Tools;

namespace Data;

[StructLayout(LayoutKind.Sequential, Size = 4)]
public struct Header<T> where T : Enum
{
    // NOT readonly, deliberately. Json.Options sets IncludeFields, and System.Text.Json will happily
    // serialise a readonly field but cannot deserialise into one — so a writable outer Header field
    // (RiskLimit, OrderState) got a freshly zeroed Header<T> assigned over the constructed value, and
    // the message type came back as 0. That silently breaks every dispatcher, since they all switch
    // on the first byte: a RiskLimit restored from <symbol>.risklimit hit `default:` in
    // Server.ReadAdmin and the operator's edit was dropped without a word.
    public T Type;

    // Why: the byte check lives here, not in a static constructor: that cost every row's constructor a class-init check
    // and kept it from inlining; Unsafe.SizeOf<T>() is a JIT-time constant, so for a byte enum this compiles to nothing
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Header(T type)
    {
        if (Unsafe.SizeOf<T>() != sizeof(byte))
            ThrowTypeIsNotByte();
        Type = type;
    }

    [DoesNotReturn, MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowTypeIsNotByte() => throw new InvalidOperationException($"Header<T>.Header: enum {typeof(T).Name} must be a byte: every row's first byte is its type.");
}





// How a contract settles at expiry. A wire value: never renumber.
[RegisterJson]
public enum SettlementType : byte
{
    Unknown = 0,
    Cash = 1,
    Physical = 2,
}

// What a contract trades in: CME's product complex (MDP3 tag 462 UnderlyingProduct, Databento's underlying_product), whose
// numbers these are, so a CME definition's value is cast. CME files its crypto futures under Equity. A wire value: never
// renumber (see Spec.md "Asset class").
[RegisterJson]
public enum AssetClass : byte
{
    Unknown = 0,          // not stamped: a catalog record from before 2026-12-08, or CME's 255 with no underlying to take it from
    Agriculture = 2,      // grains, oilseeds, livestock, dairy, lumber
    Forex = 4,            // currencies
    Equity = 5,           // equity indices, and CME's crypto futures
    Other = 12,           // freight, fertiliser, what CME has no complex for
    InterestRate = 14,
    Energy = 16,
    Metal = 17,
}

// When an option can be exercised; CME's tag 1194 numbers. A wire value: never renumber.
[RegisterJson]
public enum ExerciseType : byte
{
    European = 0,
    American = 1,
}

// CME's variable tick size rule (tag 6350): which of CME's tick tables sets the grid by price. CME numbers them and gives no names,
// so the names are the numbers: every value seen on 2025-11-24 and 2026-11-24 (1-4, 13-18). Only options and spreads use one;
// every future is None. Databento's "none", 255, is written as None. A wire value: never renumber.
[RegisterJson]
public enum TickSizeRuleType : byte
{
    None = 0,
    Rule1 = 1,
    Rule2 = 2,
    Rule3 = 3,
    Rule4 = 4,
    Rule13 = 13,
    Rule14 = 14,
    Rule15 = 15,
    Rule16 = 16,
    Rule17 = 17,   // ES options (114,573 instruments on 2026-11-24)
    Rule18 = 18,   // NQ options (35,778)
}

/// The facts every instrument has, owned by the catalog: the catalog record holds this struct and the row holds the same struct
/// as its first 64 bytes, so each is defined once, and nothing that changes after listing, nothing the server stamps and nothing
/// derived is in it (see Spec.md "Instrument definitions"). Its first byte is the row's type. 64 bytes.
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 64)]
[RegisterJson]
public struct InstrumentDefinition()
{
    [JsonIgnore] public Header<InstrumentType> Header = new Header<InstrumentType>(InstrumentType.Instrument);   // @0: the type; the file's "InstrumentType"
    public Currency Currency;               // @4: what the contract is valued and paid in: a pair's quote, an inverse perpetual's base; USD when unstamped
    [JsonPropertyName("TickRuleType")] public TickSizeRuleType TickSizeRuleType;   // @5: CME's variable tick size rule, whose bands the server's TickSizeBands holds; None for a fixed grid. Why the name: the catalog files keep the key they were written with
    private byte _reserved0;                // @6
    private byte _reserved1;                // @7
    public String8 Exchange;                // @8: the MIC (XCME, XNYM), or a fixed code where there is none (EQUS, BINANCE)
    public String8 Root;                    // @16: the product: ES, the option product EW1, a stock's ticker, an index's code, a pair BTC-USDT
    public String8 ProductGroupRoot;        // @24: the group CME counts message efficiency under (MDP3 SecurityGroup, tag 1151): ZC, SNVDA
    public int ExchangeInstrumentId;        // @32: the venue's own id; reused across years, never a catalog key. int like AllocateInstrument's (-1 none); Databento's is a uint32
    [JsonIgnore] public short MarketDataChannelId;   // @36: the exchange channel its data comes on (CME MDP3, tag 1180), stamped by the live feed's header; 0 in a backtest
    private byte _reserved2;                // @38
    private byte _reserved3;                // @39
    public double PointValue;               // @40: what a price move of 1.0 is worth, in Currency, on one contract (ES 50, ZC 50, BTC-USDT 0.00001)
    public double Multiplier;               // @48: one contract in its unit: 50 for ES, 5,000 bushels for ZC, 0.00001 BTC, 1,000,000 EUR, 1 share
    public double DisplayFactor;            // @56: CME's display factor (tag 9787), which the C++ CME server reads; ends @63

    [JsonPropertyOrder(-1)]   // Why: the catalog files name the type first, as they did when it was a field
    public InstrumentType InstrumentType { readonly get => Header.Type; set => Header.Type = value; }

    // The names a type with no definition of its own takes: an index's, and a pair's from its Root ("BTC-USDT")
    public readonly IndexSymbology NewIndexSymbology() => new IndexSymbology(Exchange.ToString(), Root.ToString());
    public readonly ForexSymbology NewForexSymbology() => new ForexSymbology(Exchange.ToString(), AssetPair.FromString(Root.ToString()));
}

/// What the server allocates or the feed moves on every row, @128: its ids, CoreGroup, trading status and tick limits, the price
/// grid now and the fees. A value that changes over a contract's life holds its current value here: the tick size from a TickSize
/// generic tick (the catalog has the listing value); live, the C++ server sets it from CME. Each type's own run-time fields follow
/// it @208 (see Spec.md "Instrument rows"). 80 bytes.
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 80)]
[RegisterJson]
public struct InstrumentState()
{
    public int InstrumentHeaderId;               // @0 (row @128): its row; the server's
    public int InstrumentId;                     // @4: -1 until a client allocates it
    public byte CoreGroupId;                     // @8
    public TradingStatus TradingStatus;          // @9
    public short ProductGroupId;                 // @10: its row in <server>/MessageEfficiency, set by the server at allocation; -1 until then
    public int UpperTicksBound = int.MaxValue;   // @12: the exchange's daily upper limit now, in grid ticks: nothing trades above it; MaxValue none. Server only (see Spec.md "Generic ticks")
    public int LowerTicksBound = int.MinValue;   // @16: nothing trades below it; MinValue none. Server only
    public Timestamp TradingStatusTimestamp;     // @20: exchange time TradingStatus last changed; MinValue never. Server only, written before TradingStatus
    public double TickSize;                      // @28: the price grid now: the catalog's listing value, moved by a TickSize generic tick (see Spec.md "No schedule")
    public double InverseTickSize;               // @36: 1 / TickSize, written with it by SetTickSize only
    public Fee ExchangeMakerFee;                 // @44: the exchange's fee when our order was the passive one. The server's Fees file
    public Fee ExchangeTakerFee;                 // @53: the exchange's fee when our order took liquidity
    public Fee ClearingFee;                      // @62: the clearing fee
    public bool IsImpliedMatching;               // @71: the exchange makes implied prices in this book now; false until the feed says. Server only
    public int TickBandWidth = int.MaxValue; // @72: how far past its reference the exchange takes an order, in grid ticks; MaxValue none. Server only (see Spec.md "Tick limits"). Four free bytes end the 80

    /// Moves the price grid: TickSize and its inverse together, the inverse exact in decimal so RoundToTicks agrees with the grid.
    public void SetTickSize(double tickSize)
    {
        TickSize = tickSize;
        InverseTickSize = (double)(1.0m / (decimal)tickSize);
    }

    /// The grid tick nearest this price.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly int RoundToTicks(double price) => (price * InverseTickSize).RoundToInt();
}

/// A future's own facts, owned by the catalog. 64 bytes: every type's own definition takes the row's @64-@127.
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 64)]
[RegisterJson]
public struct FutureDefinition()
{
    public Timestamp LastTradeTimestamp;         // @0: when it stops trading (CME event type 7); it can move, so it is never in the name
    public Timestamp FirstPositionTimestamp;     // @8: the open of its first position (intention) day; MinValue when there is none (cash-settled)
    public ContractPeriod Contract;              // @16: its own period (CME tag 200): a month, or the day of a daily or weekly; the name's contract part; 8 bytes
    public SettlementType SettlementType;        // @24
    public AssetClass AssetClass;                // @25: what it trades in (CME tag 462); @26-@63 reserved

    // The last moment a market maker who never takes delivery may hold it: the first position day's open for a physical contract
    // (a long can be assigned delivery from then), else its last trade (see Spec.md "Flat by")
    public readonly Timestamp FlatByTimestamp => FirstPositionTimestamp == Timestamp.MinValue || LastTradeTimestamp < FirstPositionTimestamp ? LastTradeTimestamp : FirstPositionTimestamp;

    public readonly FutureSymbology NewSymbology(in InstrumentDefinition definition) => new FutureSymbology(definition.Exchange.ToString(), definition.Root.ToString(), Contract);
}

/// An option's own facts, owned by the catalog. 64 bytes.
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 64)]
[RegisterJson]
public struct OptionDefinition()
{
    public double StrikePrice;                   // @0: exact, in the underlying's price units; may be negative
    public Timestamp LastTradeTimestamp;         // @8: its expiry
    public ContractPeriod Contract;              // @16: its own period (CME tag 200): a month, a week ("2026-12w1"), or an expiry day (OPRA); 8 bytes
    public OptionType OptionType;                // @24
    public ExerciseType ExerciseType;            // @25
    public SettlementType SettlementType;        // @26
    public AssetClass AssetClass;                // @27: CME tag 462, or its underlying's where CME gives none; @28-@63 reserved

    public readonly OptionSymbology NewSymbology(in InstrumentDefinition definition) =>
        new OptionSymbology(definition.Exchange.ToString(), definition.Root.ToString(), Contract, OptionType, StrikePrice);
}

/// A stock's own facts, owned by the catalog. 64 bytes.
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 64)]
[RegisterJson]
public struct StockDefinition()
{
    public String16 Isin;                        // @0: survives a ticker change; empty when the source has none
    public String8 PrimaryExchange;              // @16: the MIC of its primary exchange (XNAS, XNYS)
    public Timestamp ListingDate;                // @24: set only on a ticker reused by a later company, and then part of its name; MinValue otherwise
    public int RoundLotSize;                     // @32; @36-@63 reserved

    public readonly StockSymbology NewSymbology(in InstrumentDefinition definition) => new StockSymbology(definition.Exchange.ToString(), definition.Root.ToString(), ListingDate);
}

/// A perpetual swap's own facts, owned by the catalog: its pair is its Root, what it pays in its Currency. 64 bytes.
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 64)]
[RegisterJson]
public struct PerpetualDefinition()
{
    public Duration FundingInterval;             // @0: how often funding is paid (8 hours)
    public bool IsInverse;                       // @8: profit paid in the base asset, which is then Definition.Currency; not supported yet; @9-@63 reserved

    public readonly PerpetualSymbology NewSymbology(in InstrumentDefinition definition) =>
        new PerpetualSymbology(definition.Exchange.ToString(), AssetPair.FromString(definition.Root.ToString()));
}

/// One band of a variable tick size rule: from this price up (inclusive, in ticks of the instrument's grid) orders trade on this step.
/// An exclusive bound is the next grid price: CME's "P > 500" on a 5 grid is FromTicks 101. 8 bytes.
[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
public struct TickSizeBand
{
    public int FromTicks;    // @0: int.MinValue for the lowest band
    public int StepTicks;    // @4: the tradable step in grid ticks; 0 marks an unused slot
}

/// One variable tick size rule's bands as its file states them: <server>/TickSizeRules/<rule>.ticksizerule, static JSON the server loads at
/// startup (see Spec.md "Tick size rules"). Cold path.
[RegisterJson]
public sealed class TickSizeRule
{
    public const int s_capacity = byte.MaxValue + 1;   // the server's TickSizeBands rows: one per TickSizeRuleType value

    public TickSizeRuleType TickSizeRuleType { get; set; }
    public TickSizeBand[] TickSizeBands { get; set; } = [];   // lowest first, in grid ticks of the rule's finest step
}

/// The bands of a variable tick size rule (CME tag 6350), lowest first: up to 8, since a rule's levels can mirror around zero (CME
/// rules 17 and 18 have four levels a side from 2026-06-28). One per rule, shared by every instrument on it: the server's
/// TickSizeBands, indexed by TickSizeRuleType (see Spec.md "Tick size rules"). Empty for a fixed grid. Read on the hot path.
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 64)]
public struct TickSizeBands
{
    public const int s_capacity = 8;

    private TickSizeBand _band0;
    private TickSizeBand _band1;
    private TickSizeBand _band2;
    private TickSizeBand _band3;
    private TickSizeBand _band4;
    private TickSizeBand _band5;
    private TickSizeBand _band6;
    private TickSizeBand _band7;

    [UnscopedRef]
    public readonly ReadOnlySpan<TickSizeBand> Bands => MemoryMarshal.CreateReadOnlySpan(in _band0, s_capacity);   // every slot; the used ones end at the first StepTicks 0

    public readonly bool IsEmpty => _band0.StepTicks == 0;

    /// The tradable step at this price, in grid ticks: the last band starting at or below it, 1 for a fixed grid or a price below
    /// every band. At most eight compares, no allocation.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly int GetStepTicks(int priceTicks)
    {
        int _stepTicks = 1;
        foreach (ref readonly TickSizeBand tickSizeBand in Bands)
        {
            if (tickSizeBand.StepTicks == 0 || priceTicks < tickSizeBand.FromTicks)
                break;
            _stepTicks = tickSizeBand.StepTicks;
        }
        return _stepTicks;
    }

    /// The bands as a rule's file states them, checked: at most eight, ascending, every step at least one grid tick. Throws otherwise.
    public static TickSizeBands FromBands(TickSizeBand[] tickSizeBands)
    {
        // Step 1: the file's bands must fit and make sense
        if (tickSizeBands.Length > s_capacity)
            throw new InvalidDataException($"TickSizeBands.FromBands: {tickSizeBands.Length} bands, must be {s_capacity} or fewer; widen TickSizeBands");
        for (int bandIndex = 0; bandIndex < tickSizeBands.Length; bandIndex++)
        {
            bool isAscending = bandIndex == 0 || tickSizeBands[bandIndex].FromTicks > tickSizeBands[bandIndex - 1].FromTicks;
            if (!isAscending || tickSizeBands[bandIndex].StepTicks < 1)
                throw new InvalidDataException($"TickSizeBands.FromBands: band {bandIndex} from {tickSizeBands[bandIndex].FromTicks} step {tickSizeBands[bandIndex].StepTicks}, must start above the band before it with a step of 1 or more ticks; correct the rule's .ticksizerule file");
        }

        // Step 2: copy them in, the rest of the slots left empty
        TickSizeBands _result = default;
        tickSizeBands.CopyTo(MemoryMarshal.CreateSpan(ref _result._band0, s_capacity));
        return _result;
    }
}

/// One instrument's row in <server>/InstrumentHeaders, 256 bytes: its first half is what the catalog fixes (the definition @0,
/// its type's own @64), its second what the server allocates or the feed moves (InstrumentState @128, its type's own @208), so a
/// reader knows from where a field sits whether it can change (see Spec.md "Instrument rows"). Its type's fields are read through
/// the As* views.
// Why every member is readonly: rows are read through ref readonly, where a non-readonly call copies the row and its As* ref points into the dead copy
[StructLayout(LayoutKind.Explicit, Pack = 1, Size = 256)]
[RegisterJson]
public struct InstrumentHeader
{
    [FieldOffset(0)] public InstrumentDefinition Definition;   // @0: the catalog's, copied whole when the row is built; @64-@127 the type's own
    [FieldOffset(128)] public InstrumentState State;           // @128: @208-@255 the type's own

    /// The name its type's header writes; an Instrument has none.
    [JsonIgnore]
    public readonly Symbology Symbology
    {
        get
        {
            InstrumentType instrumentType = Definition.InstrumentType;
            return instrumentType switch
            {
                InstrumentType.Future => AsFuture().Symbology,
                InstrumentType.Option => AsOption().Symbology,
                InstrumentType.Spread => AsLegged().Symbology,
                InstrumentType.Stock => AsStock().Symbology,
                InstrumentType.Perpetual => AsPerpetual().Symbology,
                InstrumentType.Forex => Definition.NewForexSymbology(),
                InstrumentType.Index => Definition.NewIndexSymbology(),
                _ => throw new NotSupportedException($"InstrumentHeader.Symbology: type {instrumentType} has no name"),
            };
        }
    }

    [JsonIgnore]   // derived: PointValue and TickSize are the facts
    public readonly double TickValue => Definition.PointValue * State.TickSize;   // what one tick is worth, in Currency, at the tick size now (MZC 2.50, ES 12.50)

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly ref FutureHeader AsFuture() => ref As<FutureHeader>(InstrumentType.Future);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly ref OptionHeader AsOption() => ref As<OptionHeader>(InstrumentType.Option);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly ref LeggedHeader AsLegged() => ref As<LeggedHeader>(InstrumentType.Spread);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly ref StockHeader AsStock() => ref As<StockHeader>(InstrumentType.Stock);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly ref PerpetualHeader AsPerpetual() => ref As<PerpetualHeader>(InstrumentType.Perpetual);

    // The row as its type's header; throws when the row is another type. Why one helper: the As* differed only in the type
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private readonly ref THeader As<THeader>(InstrumentType instrumentType) where THeader : unmanaged
    {
        if (Definition.InstrumentType != instrumentType)
            ThrowIsNotType(instrumentType);
        return ref Unsafe.As<InstrumentHeader, THeader>(ref Unsafe.AsRef(in this));
    }

    [DoesNotReturn, MethodImpl(MethodImplOptions.NoInlining)]
    private readonly void ThrowIsNotType(InstrumentType instrumentType) =>
        throw new NotSupportedException($"InstrumentHeader.As: the row is a {Definition.InstrumentType}, must be a {instrumentType}");

    // CME charges message efficiency's full weight only for a lead-month outright, a tenth for a back month and for every
    // spread (see Spec.md). Why not AsFuture: it throws for a spread, which is the common answer here, not an error.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool IsFrontMonthOutright() =>
        Definition.InstrumentType == InstrumentType.Future
        && Unsafe.As<InstrumentHeader, FutureHeader>(ref Unsafe.AsRef(in this)).IsFrontMonth;
}

/// A future's row: 209 bytes of the 256.
[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
public struct FutureHeader
{
    public InstrumentDefinition Definition;      // @0
    public FutureDefinition Future;              // @64: the catalog's
    public InstrumentState State;                // @128
    public bool IsFrontMonth;                    // @208: live from CME's lead-month list; in a backtest from last-trade dates (ServerSimulator.SetFrontMonths)

    public readonly FutureSymbology Symbology => Future.NewSymbology(in Definition);
}

/// An option's row: 212 bytes of the 256.
[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
public struct OptionHeader
{
    public InstrumentDefinition Definition;      // @0
    public OptionDefinition Option;              // @64: the catalog's
    public InstrumentState State;                // @128
    public int UnderlyingInstrumentHeaderId;     // @208: the underlying's row (a future, a stock or an index), resolved by name when the row is built; -1 none

    public readonly OptionSymbology Symbology => Option.NewSymbology(in Definition);
}

/// A stock's row: 209 bytes of the 256.
[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
public struct StockHeader
{
    public InstrumentDefinition Definition;      // @0
    public StockDefinition Stock;                // @64: the catalog's
    public InstrumentState State;                // @128
    public ShortSaleStatus ShortSaleStatus;      // @208: Unknown until the feed says (see Spec.md "Generic ticks"). Server only

    public readonly StockSymbology Symbology => Stock.NewSymbology(in Definition);
}

/// A perpetual swap's row: 240 bytes of the 256.
[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
public struct PerpetualHeader
{
    public InstrumentDefinition Definition;      // @0
    public PerpetualDefinition Perpetual;        // @64: the catalog's
    public InstrumentState State;                // @128
    public double FundingRate;                   // @208: the current period's rate, from the feed
    public Timestamp NextFundingTimestamp;       // @216: from the feed
    public double MarkPrice;                     // @224: from the feed
    public double IndexPrice;                    // @232: from the feed

    public readonly PerpetualSymbology Symbology => Perpetual.NewSymbology(in Definition);
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
public struct LegHeader
{
    public int InstrumentHeaderId;
    public int Weight;   // the signed ratio: +1 and -1 for a calendar, +2 and -1 for a 2:1 ratio
}

// A resolved leg for risk decomposition: instrument id + signed weight. 8 bytes, so a full 6-leg
// view fits in one cache line; ids not Instrument refs — the risk loops only need the id.
public readonly record struct InstrumentLeg(int InstrumentId, int Weight);

/// A spread's row: 208 bytes of the 256. Legs may be on other roots, in ratios, and up to six; the catalog names them, the
/// builder resolves them to rows, and they are the spread's own definition @64.
[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
public struct LeggedHeader
{
    public InstrumentDefinition Definition;      // @0
    public int LegCount;                         // @64
    private byte _reserved0;                     // @68
    private byte _reserved1;
    private byte _reserved2;
    private byte _reserved3;                     // @71
    public LegHeader Leg0;                       // @72
    public LegHeader Leg1;
    public LegHeader Leg2;
    public LegHeader Leg3;
    public LegHeader Leg4;
    public LegHeader Leg5;                       // @112
    private byte _reserved4;                     // @120
    private byte _reserved5;
    private byte _reserved6;
    private byte _reserved7;
    private byte _reserved8;
    private byte _reserved9;
    private byte _reserved10;
    private byte _reserved11;                    // @127
    public InstrumentState State;                // @128

    // Live legs, in the name's order. Clamped: LegCount comes from shared memory, and CreateSpan does no validation.
    [UnscopedRef]
    [JsonIgnore]   // derived view over Leg0..Leg5 — the leg fields are the serialized payload
    public Span<LegHeader> Legs => MemoryMarshal.CreateSpan(ref Leg0, Math.Clamp(LegCount, 0, 6));

    // Two legs, one bought for each one sold: the only shape a client may trade (see Spec.md "Spreads must be two-leg +1/-1 calendars"). Why a method: a property would go into the JSON.
    public readonly bool IsOneToOne() => LegCount == 2 && Math.Abs(Leg0.Weight) == 1 && Leg0.Weight == -Leg1.Weight;

    // Legs reference sibling headers by id; the context hooks this.
    public static Func<int, InstrumentHeader>? GetLegHeader;

    public SpreadSymbology Symbology
    {
        get
        {
            List<Symbology> symbologies = new List<Symbology>(LegCount);
            List<int> weights = new List<int>(LegCount);
            foreach (ref readonly LegHeader legHeader in Legs)
            {
                symbologies.Add(GetLegHeader!(legHeader.InstrumentHeaderId).Symbology);
                weights.Add(legHeader.Weight);
            }
            return new SpreadSymbology(Definition.Exchange.ToString(), Definition.Root.ToString(), symbologies, weights);
        }
    }
}

public delegate void MarketByPriceDeltaEvent(in MarketByPrice delta, ReadOnlySpan<byte> bytes);

public delegate void TradeEvent(in Trade trade, ReadOnlySpan<byte> bytes);
public delegate void GenericTickEvent(in Tick tick);
public delegate void TradingStatusUpdateEvent(in TradingStatusUpdate tradingStatusUpdate);

public abstract class Instrument
{
    public int ProductGroupId => Header.State.ProductGroupId;
    // What CME's message-efficiency weight turns on: false for a spread and for a back month (see InstrumentHeader).
    public bool IsFrontMonthOutright => _headerEntry.GetReadonlyRef().IsFrontMonthOutright();

    protected SharedArrayEntry<InstrumentHeader> _headerEntry;
    public ref readonly InstrumentHeader Header => ref _headerEntry.GetReadonlyRef();

    // This instrument's currency's row in the server's ExchangeRates, handed over at construction: Data cannot reach the context.
    protected SharedArrayEntry<double> _exchangeRateEntry;

    // This process's own book, built by its Client from the server's snapshot and the instrument's feed, on the feed thread
    // only; never filled in a process with no feed (the server writes its shared book through its Context, a GUI reads that).
    private MarketByPrice64 _marketByPrice;

    public ref MarketByPrice64 MarketByPrice
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => ref _marketByPrice;
    }


    public Quote Quote => _quote;
    private Quote _quote;
    private bool _isQuoteValid = false;
    private Quote _quoteAtPassStart;                    // the quote when this ReadSocket pass first touched the book
    private bool _isDirty;
    public event Action? QuoteChanged;

    public event Action? MarketByPriceChanged;

    public event MarketByPriceDeltaEvent? MarketByPriceDelta;

    // Phase 1 of a ReadSocket pass, per delta: fold into the image, fire only the per-delta consumers (see Spec.md).
    public void ApplyMarketByPriceDelta(in MarketByPrice delta, ReadOnlySpan<byte> bytes)
    {
        if (!_isDirty)
        {
            _quoteAtPassStart = _quote;
            _isDirty = true;
        }
        ref readonly MarketByPrice64 mbp64 = ref MarketByPrice;
        _quote.Bid = mbp64.BidsCount > 0 ? mbp64.BestBid : default!;
        _quote.Ask = mbp64.AsksCount > 0 ? mbp64.BestAsk : default!;
        _isQuoteValid = mbp64.BidsCount > 0 && mbp64.AsksCount > 0;
        MarketByPriceDelta?.Invoke(delta, bytes);
    }

    // Phase 2, once per pass: QuoteChanged only if the quote differs from the start of the pass.
    public void RaiseChanged()
    {
        _isDirty = false;
        if (_quote.Bid != _quoteAtPassStart.Bid || _quote.Ask != _quoteAtPassStart.Ask)
        {
            QuoteChanged?.Invoke();
        }
        MarketByPriceChanged?.Invoke();
    }

    public event TradeEvent? TradeChanged;
    private int _lastTradeTicks = int.MinValue;   // the last price traded that this process's feed told of; MinValue before the first. Feed thread only

    public void OnTrade(in Trade trade, ReadOnlySpan<byte> bytes)
    {
        ReadOnlySpan<Level> levels = trade.LevelsAsSpan(bytes);
        if (!levels.IsEmpty)
            _lastTradeTicks = levels[^1].Ticks;
        TradeChanged?.Invoke(in trade, bytes);
    }

    public event GenericTickEvent? GenericTickChanged;

    /// A generic tick from the feed: a trading status first moves this instrument's own; every one then goes to GenericTickChanged.
    public void OnGenericTick(in Tick tick)
    {
        if (tick.TickHeader.GenericTickType == GenericTickType.TradingStatus)
            OnTradingStatusUpdate(in tick.As<TradingStatusUpdate>());
        GenericTickChanged?.Invoke(in tick);
    }

    public event TradingStatusUpdateEvent? TradingStatusUpdateEvent;
    private TradingStatus _tradingStatus = TradingStatus.Unknown;
    private void OnTradingStatusUpdate(in TradingStatusUpdate tradingStatusUpdate)
    {
        if (_tradingStatus != tradingStatusUpdate.TradingStatus)
        {
            _tradingStatus = tradingStatusUpdate.TradingStatus;
            TradingStatusUpdateEvent?.Invoke(in tradingStatusUpdate);
        }
    }

    // This process's own book's quote: the one its feed last set, else read from the book (before the first update after the
    // snapshot). False while the instrument is not open or either side is empty. Feed thread only.
    public bool TryGetQuote(out Quote quote)
    {
        if (_isQuoteValid && Header.State.TradingStatus == TradingStatus.Open)
        {
            quote = _quote;
            return true;
        }
        return TryGetQuote(in _marketByPrice, out quote);
    }

    /// Whether an order at these ticks is within the exchange's TickBandWidth of its reference, estimated by its own rule from this process's
    /// feed: the last trade, lifted by a higher bid or dropped by a lower offer (see Spec.md "Tick limits"). Feed thread only; hot path: no allocation.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsWithinTickBand(int sign, int ticks)
    {
        // Step 1: no band, nothing to be within
        int tickBandWidth = Header.State.TickBandWidth;
        if (tickBandWidth == int.MaxValue)
            return true;

        // Step 2: the reference; before the first trade it is only known to lie between the bid and the offer, so an order is measured from the far one
        GetBestTicks(out int bestBidTicks, out int bestAskTicks);
        int farTicks = sign > 0 ? bestAskTicks : bestBidTicks;
        int referenceTicks = _lastTradeTicks == int.MinValue ? farTicks : Math.Min(Math.Max(bestBidTicks, _lastTradeTicks), bestAskTicks);
        return sign * ((long)ticks - referenceTicks) <= tickBandWidth;
    }

    /// The best bid and offer the exchange matches against, as far as this process knows: MinValue for no bid, MaxValue for no offer. Feed thread only.
    protected internal virtual void GetBestTicks(out int bestBidTicks, out int bestAskTicks)
    {
        bestBidTicks = _marketByPrice.BidsCount > 0 ? _marketByPrice.Bids.BestTicks : int.MinValue;
        bestAskTicks = _marketByPrice.AsksCount > 0 ? _marketByPrice.Asks.BestTicks : int.MaxValue;
    }

    // The quote this book shows (this process's own or a copy of the server's); false while the instrument is not open or either side is empty.
    public bool TryGetQuote(in MarketByPrice64 marketByPrice, out Quote quote)
    {
        bool isQuotable = Header.State.TradingStatus == TradingStatus.Open && marketByPrice.BidsCount > 0 && marketByPrice.AsksCount > 0;
        quote = isQuotable ? new Quote(marketByPrice.BestBid, marketByPrice.BestAsk, TickSize) : default;
        return isQuotable;
    }

    // The best level of each side of this book by itself: quantity 0 on an empty side, and on both while the instrument is not open.
    public Quote GetTopOfBook(in MarketByPrice64 marketByPrice)
    {
        ref MarketByPrice64 book = ref Unsafe.AsRef(in marketByPrice);   // Why: the book's getters are not readonly, so each call through in would copy it whole
        bool isOpen = Header.State.TradingStatus == TradingStatus.Open;
        return new Quote(isOpen && book.BidsCount > 0 ? book.BestBid : default, isOpen && book.AsksCount > 0 ? book.BestAsk : default, TickSize);
    }

    // Every spread built in this process that this instrument is a leg of: a spread adds itself as it is built, which is when it is first
    // subscribed. Replaced whole, never edited: a timer may be reading it.
    public Spread[] Spreads { get; private set; } = [];
    internal void AddSpread(Spread spread) => Spreads = [.. Spreads, spread];

    private static readonly Func<Instrument, Quote> s_getOwnTopOfBook = instrument => instrument.GetTopOfBook(in instrument._marketByPrice);
    private ImpliedNetwork? _impliedNetwork;   // the books its implied quote comes from: built when first asked for, and again once there are more spreads

    /// The tightest bid and offer there is for this instrument in this process's own books: its own, or what any chain of the calendars and
    /// outrights it is linked to makes, whichever is better, and whether or not the exchange matches implied prices now (see Spec.md "Implied
    /// quote"). False when a side has neither. Feed thread, or a timer. No allocation but the first time, and the first after a new spread.
    public bool TryGetImpliedQuote(out ImpliedQuote impliedQuote) => TryGetImpliedQuote(s_getOwnTopOfBook, out impliedQuote);

    /// The same from the books getTopOfBook reads: a GUI's are the server's.
    public bool TryGetImpliedQuote(Func<Instrument, Quote> getTopOfBook, out ImpliedQuote impliedQuote)
    {
        int spreadsCount = Spread.Count;   // Why read first: one added while the network is built makes it out of date again
        if (_impliedNetwork is not ImpliedNetwork impliedNetwork || impliedNetwork.SpreadsCount != spreadsCount)
            _impliedNetwork = impliedNetwork = new ImpliedNetwork(this, spreadsCount);
        return impliedNetwork.TryGetQuote(getTopOfBook, out impliedQuote);
    }

    public Symbology Symbology { get; }

    public string Symbol => Symbology.Symbol;
    public string ShortSymbol => Symbology.ShortSymbol;
    public string Exchange => Symbology.Exchange;
    public string Root => Symbology.Root;

    public int InstrumentId => Header.State.InstrumentId;

    public ref readonly InstrumentDefinition Definition => ref Header.Definition;
    public InstrumentType InstrumentType => Header.Definition.InstrumentType;
    public double InverseTickSize => Header.State.InverseTickSize;
    public double TickSize => Header.State.TickSize;
    public int TickDecimals { get; }
    public string PriceFormat { get; }   // "N<TickDecimals>": a price to the tick's decimals, with thousands separators
    public double Multiplier { get; }   // one contract in its unit: 5,000 bushels for ZC, 50 for ES, 0.00001 BTC
    public double PointValue { get; }   // what a price move of 1.0 is worth, in Currency (MZC 5, ES 50, ZN 1 000); a tick-size change never moves it

    // Legs view for risk decomposition: an outright is its own single leg (weight +1); a Spread
    // overwrites with its resolved legs. Frozen at construction — header identity is immutable.
    protected InstrumentLeg[] _legs;
    public ReadOnlySpan<InstrumentLeg> Legs => _legs;
    // > 1: every instrument is its own single leg (base ctor); legged means legs BEYOND itself.
    public bool IsLegged => _legs.Length > 1;

    /// True when the two trade a contract in common: a spread and its leg, or two spreads with a month in common. Cold path.
    public bool SharesLegWith(Instrument otherInstrument)
    {
        foreach (InstrumentLeg leg in Legs)
        {
            foreach (InstrumentLeg otherLeg in otherInstrument.Legs)
            {
                if (leg.InstrumentId == otherLeg.InstrumentId)
                    return true;
            }
        }
        return false;
    }

    protected Instrument(SharedArrayEntry<InstrumentHeader> headerEntry, SharedArrayEntry<double> exchangeRateEntry)
    {
        _headerEntry = headerEntry;
        _exchangeRateEntry = exchangeRateEntry;
        _quote = new Quote() { TickSize = TickSize };
        TickDecimals = Tools.Tools.GetNumberOfDecimalPlaces(TickSize);
        PriceFormat = $"N{TickDecimals}";
        Symbology = headerEntry.GetReadonlyRef().Symbology;
        Multiplier = Header.Definition.Multiplier;
        PointValue = Header.Definition.PointValue;   // Why at construction: profit reads it per fill, and it never changes for a contract
        _legs = [new InstrumentLeg(InstrumentId, 1)];
    }

    // --- Core HFT Helpers ---
    // A price move of 1.0 in dollars: the point value times its currency's rate. The rate is read live, never cached: a GUI open for a
    // week must see a new rate, and every profit figure in the system is USD whatever the contract quotes in (see Spec.md).
    public double UsdPointValue => PointValue * _exchangeRateEntry.GetReadonlyRef();

    // The exchange fee for a fill of this type: the maker's for a passive fill, the taker's for every other (an auction fill pays
    // the taker's). Negative is a rebate.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref readonly Fee GetExchangeFee(FillType fillType) => ref fillType == FillType.Maker ? ref Header.State.ExchangeMakerFee : ref Header.State.ExchangeTakerFee;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double GetProfit(double buyPrice, double sellPrice, int quantity) => quantity == 0 ? 0 : GetValue(sellPrice - buyPrice) * quantity;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double GetValue(double price) => price * UsdPointValue;


    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double TicksToPrice(int ticks) => ticks * TickSize;

    /// The price these ticks show as in a GUI (PriceFormat). Cold path: it allocates the string.
    public string TicksToPriceString(int ticks) => TicksToPrice(ticks).ToString(PriceFormat);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int RoundToTicks(double price) => (price * InverseTickSize).RoundToInt();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double RoundPrice(double price) => (price * InverseTickSize).RoundToInt() * TickSize;

    private const double s_tickTolerance = 1e-6;   // a price this near a tick is on it: the difference of two prices is off by about 1e-11 ticks (see Spec.md "Rounding to ticks")

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int FloorToTicks(double price) => (price * InverseTickSize + s_tickTolerance).FloorToInt();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double FloorPrice(double price) => FloorToTicks(price) * TickSize;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int CeilingToTicks(double price) => (price * InverseTickSize - s_tickTolerance).CeilingToInt();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double CeilingPrice(double price) => CeilingToTicks(price) * TickSize;



    public override string ToString() => $"Instrument {InstrumentId} {Symbology}";
}

// === FUTURE ===
/// A future: a contract month of a root. Its name is its contract month, which never moves; when it stops trading and when a
/// holder must be flat are dates on its header (see Spec.md "Instrument definitions"). Read on any thread; cold to build.
public sealed class Future : Instrument
{
    public ref readonly FutureHeader FutureHeader => ref _headerEntry.GetReadonlyRef().AsFuture();

    public ContractPeriod Contract => FutureHeader.Future.Contract;
    public Timestamp LastTradeTimestamp => FutureHeader.Future.LastTradeTimestamp;
    public Timestamp FirstPositionTimestamp => FutureHeader.Future.FirstPositionTimestamp;
    public Timestamp FlatByTimestamp => FutureHeader.Future.FlatByTimestamp;

    public Future(SharedArrayEntry<FutureHeader> headerEntry, SharedArrayEntry<double> exchangeRateEntry)
        : base(headerEntry.Cast<InstrumentHeader>(), exchangeRateEntry)
    {
    }
}

public class FutureChain
{
    public Future Active {get; private set;}
    public List<Future> Futures { get; } = new List<Future>();
    public int Count => Futures.Count;

    public event Action<Future>? Rolled;

    public FutureChain(List<Future> futures)
    {
        Futures.AddRange(futures);
        Active = Futures[0];
    }

    public void Roll()
    {
        Active = Futures[1];
        Rolled?.Invoke(Active);
    }
}

// === OPTION ===
/// An option on a future, a stock or an index; its header names the underlying's row. Cold to build.
public sealed class Option : Instrument
{
    public ref readonly OptionHeader OptionHeader => ref _headerEntry.GetReadonlyRef().AsOption();

    public ContractPeriod Contract => OptionHeader.Option.Contract;
    public OptionType OptionType => OptionHeader.Option.OptionType;
    public double StrikePrice => OptionHeader.Option.StrikePrice;
    public Timestamp LastTradeTimestamp => OptionHeader.Option.LastTradeTimestamp;

    public Option(SharedArrayEntry<OptionHeader> headerEntry, SharedArrayEntry<double> exchangeRateEntry)
        : base(headerEntry.Cast<InstrumentHeader>(), exchangeRateEntry)
    {
    }
}

// === STOCK ===
/// A stock: one instrument whatever venue it trades on; a tick or an order names its venue (see Spec.md "Venues"). Cold to build.
public sealed class Stock : Instrument
{
    public ref readonly StockHeader StockHeader => ref _headerEntry.GetReadonlyRef().AsStock();

    public Stock(SharedArrayEntry<StockHeader> headerEntry, SharedArrayEntry<double> exchangeRateEntry)
        : base(headerEntry.Cast<InstrumentHeader>(), exchangeRateEntry)
    {
    }
}

// === INDEX ===
/// An index: prices only, never traded, so it has no point value. Cold to build.
public sealed class Index : Instrument
{
    public Index(SharedArrayEntry<InstrumentHeader> headerEntry, SharedArrayEntry<double> exchangeRateEntry)
        : base(headerEntry, exchangeRateEntry)
    {
    }
}

// === FOREX ===
/// A currency pair, fiat or crypto spot: its pair is its Root ("BTC-USDT"), its quote its Currency. Cold to build.
public sealed class Forex : Instrument
{
    public Forex(SharedArrayEntry<InstrumentHeader> headerEntry, SharedArrayEntry<double> exchangeRateEntry)
        : base(headerEntry, exchangeRateEntry)
    {
    }
}

// === PERPETUAL ===
/// A perpetual swap: a future that never expires and pays funding instead. Linear only; the server refuses an inverse one. Cold to build.
public sealed class Perpetual : Instrument
{
    public ref readonly PerpetualHeader PerpetualHeader => ref _headerEntry.GetReadonlyRef().AsPerpetual();

    public Perpetual(SharedArrayEntry<PerpetualHeader> headerEntry, SharedArrayEntry<double> exchangeRateEntry)
        : base(headerEntry.Cast<InstrumentHeader>(), exchangeRateEntry)
    {
    }
}

// === SPREAD ===
/// A spread of up to six legs, in ratios and across roots; each leg is resolved to its instrument at construction. Cold to build.
public sealed class Spread : Instrument
{
    public ref readonly LeggedHeader SpreadHeader => ref _headerEntry.GetReadonlyRef().AsLegged();

    public Instrument[] LegInstruments { get; }   // in the legs' order
    public Instrument Long => LegInstruments[Array.FindIndex(_legs, leg => leg.Weight > 0)];    // a two-leg spread's bought leg
    public Instrument Short => LegInstruments[Array.FindIndex(_legs, leg => leg.Weight < 0)];   // its sold leg

    public bool IsCalendar { get; }               // two months of one product, one for one: it is worth its long month less its short one

    /// The other of a two-leg spread's legs.
    public Instrument GetOtherLeg(Instrument legInstrument) => LegInstruments[0] == legInstrument ? LegInstruments[1] : LegInstruments[0];

    private readonly bool _isOneProduct;          // every leg is of the spread's own product: a calendar, a butterfly
    private readonly double[] _legPriceWeights;   // in the legs' order: what a leg's price adds to the spread's, its weight times the ratio of their price units: an interest-rate calendar is in basis points, its legs in percent

    // Whether the exchange makes prices here from the legs' books now. Why one product only: across products it quotes a spread its own way, not as its legs' sum.
    private bool HasImpliedPrices => Header.State.IsImpliedMatching && _isOneProduct;

    public Spread(SharedArrayEntry<LeggedHeader> headerEntry, SharedArrayEntry<double> exchangeRateEntry, Instrument[] legInstruments)
        : base(headerEntry.Cast<InstrumentHeader>(), exchangeRateEntry)
    {
        LegInstruments = legInstruments;

        // Step 1: the legs as the risk loops read them, with the header's own weights
        LeggedHeader leggedHeader = SpreadHeader;   // Why a copy: Legs is a span over the row, not readonly
        Span<LegHeader> legHeaders = leggedHeader.Legs;
        _legs = new InstrumentLeg[legHeaders.Length];
        _legPriceWeights = new double[legHeaders.Length];
        for (int legIndex = 0; legIndex < legHeaders.Length; legIndex++)
        {
            _legs[legIndex] = new InstrumentLeg(legInstruments[legIndex].InstrumentId, legHeaders[legIndex].Weight);
            _legPriceWeights[legIndex] = legHeaders[legIndex].Weight * Definition.DisplayFactor / legInstruments[legIndex].Definition.DisplayFactor;
        }
        _isOneProduct = Array.TrueForAll(legInstruments, legInstrument => legInstrument.Definition.Root == Definition.Root);
        IsCalendar = _isOneProduct && leggedHeader.IsOneToOne();

        // Step 2: its legs know it from here on, and then the count says so. Why last: a timer can read them at once
        foreach (Instrument legInstrument in legInstruments)
            legInstrument.AddSpread(this);
        Interlocked.Increment(ref s_count);
    }

    /// How many spreads this process has built.
    internal static int Count => Volatile.Read(ref s_count);
    private static int s_count;

    /// On each side the better of its own book's price and the one its legs' books imply, while the exchange matches implied prices here: its own book
    /// can be far wider than what trades.
    protected internal override void GetBestTicks(out int bestBidTicks, out int bestAskTicks)
    {
        // Step 1: its own book, and nothing else unless prices are implied
        base.GetBestTicks(out bestBidTicks, out bestAskTicks);
        if (!HasImpliedPrices)
            return;

        // Step 2: buying the spread hits the bid of each leg sold and lifts the offer of each leg bought; selling it, the reverse
        double _impliedBidPrice = 0;
        double _impliedAskPrice = 0;
        bool _hasImpliedBid = true;
        bool _hasImpliedAsk = true;
        for (int legIndex = 0; legIndex < LegInstruments.Length; legIndex++)
        {
            Instrument legInstrument = LegInstruments[legIndex];
            double legPriceWeight = _legPriceWeights[legIndex];
            legInstrument.GetBestTicks(out int legBestBidTicks, out int legBestAskTicks);
            bool hasLegBid = legBestBidTicks != int.MinValue;
            bool hasLegAsk = legBestAskTicks != int.MaxValue;
            _hasImpliedBid &= legPriceWeight > 0 ? hasLegBid : hasLegAsk;
            _hasImpliedAsk &= legPriceWeight > 0 ? hasLegAsk : hasLegBid;
            _impliedBidPrice += legPriceWeight * legInstrument.TicksToPrice(legPriceWeight > 0 ? legBestBidTicks : legBestAskTicks);
            _impliedAskPrice += legPriceWeight * legInstrument.TicksToPrice(legPriceWeight > 0 ? legBestAskTicks : legBestBidTicks);
        }

        // Step 3: the tighter on each side; a price between two ticks trades at the worse one (see Spec.md "Implied volume")
        if (_hasImpliedBid)
            bestBidTicks = Math.Max(FloorToTicks(_impliedBidPrice), bestBidTicks);
        if (_hasImpliedAsk)
            bestAskTicks = Math.Min(CeilingToTicks(_impliedAskPrice), bestAskTicks);
    }

    /// The book the exchange implies here from the legs' books: what an order would trade through them, price by price, each resting lot of a leg used once
    /// (see Spec.md "Implied volume"). marketsByPrice are the legs' books, in the legs' order. Empty unless it matches implied prices here. Cold path (GUI).
    public MarketByPrice64 NewImpliedMarketByPrice(ReadOnlySpan<MarketByPrice64> marketsByPrice)
    {
        MarketByPrice64 _impliedMarketByPrice = new MarketByPrice64();
        if (!HasImpliedPrices)
            return _impliedMarketByPrice;
        ImpliedPart[] impliedParts = new ImpliedPart[_legs.Length];
        for (int legIndex = 0; legIndex < _legs.Length; legIndex++)
            impliedParts[legIndex] = new ImpliedPart(LegInstruments[legIndex], _legs[legIndex].Weight, _legPriceWeights[legIndex]);
        AddImplied(this, impliedParts, marketsByPrice, ref _impliedMarketByPrice);
        return _impliedMarketByPrice;
    }

    /// Adds to one month's implied book what the exchange makes there from this calendar and the other month: with March less May offered at 100 and May bid at
    /// 440, March is bid at 540. marketsByPrice are this calendar's book and the other month's. Adds nothing unless it matches implied prices in both. Cold path (GUI).
    public void AddImpliedMarketByPrice(Instrument month, ReadOnlySpan<MarketByPrice64> marketsByPrice, ref MarketByPrice64 impliedMarketByPrice)
    {
        if (!IsCalendar || !HasImpliedPrices || !month.Header.State.IsImpliedMatching)
            return;
        int monthIndex = Array.IndexOf(LegInstruments, month);
        double monthPriceWeight = _legPriceWeights[monthIndex];
        double otherMonthPriceWeight = _legPriceWeights[1 - monthIndex];
        AddImplied(month, [new ImpliedPart(this, _legs[monthIndex].Weight, 1 / monthPriceWeight), new ImpliedPart(GetOtherLeg(month), 1, -otherMonthPriceWeight / monthPriceWeight)], marketsByPrice, ref impliedMarketByPrice);
    }

    // One of the instruments that together make another at an implied price: how many of it for one (negative: sold), and what its price adds, in the other's unit.
    private readonly record struct ImpliedPart(Instrument Instrument, int Weight, double PriceWeight);

    // Both sides of what the parts make of impliedInstrument, added to its implied book.
    private static void AddImplied(Instrument impliedInstrument, ReadOnlySpan<ImpliedPart> impliedParts, ReadOnlySpan<MarketByPrice64> marketsByPrice, ref MarketByPrice64 impliedMarketByPrice)
    {
        AddImpliedSide(impliedInstrument, impliedParts, marketsByPrice, ref impliedMarketByPrice.Bids);
        AddImpliedSide(impliedInstrument, impliedParts, marketsByPrice, ref impliedMarketByPrice.Asks);
    }

    // One side of it, best price first, until a part's book runs out or the price leaves the side's window.
    private static void AddImpliedSide(Instrument impliedInstrument, ReadOnlySpan<ImpliedPart> impliedParts, ReadOnlySpan<MarketByPrice64> marketsByPrice, ref SideByPrice64 impliedSide)
    {
        // Step 1: where each part stands: its best level, and later the lots left at the one it has reached
        Span<Level> partLevels = stackalloc Level[impliedParts.Length];
        Span<int> partLevelIndexes = stackalloc int[impliedParts.Length];
        partLevelIndexes.Clear();
        for (int partIndex = 0; partIndex < impliedParts.Length; partIndex++)
        {
            if (!TryGetPartLevel(impliedSide.Side, impliedParts[partIndex].Weight, in marketsByPrice[partIndex], levelIndex: 0, out partLevels[partIndex]))
                return;
        }

        while (true)
        {
            // Step 2: how many the lots there make, and their price
            int _quantity = int.MaxValue;
            double _price = 0;
            for (int partIndex = 0; partIndex < impliedParts.Length; partIndex++)
            {
                ImpliedPart impliedPart = impliedParts[partIndex];
                _quantity = Math.Min(partLevels[partIndex].Quantity / Math.Abs(impliedPart.Weight), _quantity);
                _price += impliedPart.PriceWeight * impliedPart.Instrument.TicksToPrice(partLevels[partIndex].Ticks);
            }

            // Step 3: they join the implied lots at that price; between two ticks the exchange trades them at the worse one, a bid down and an offer up
            int ticks = impliedSide.Side == Side.Buy ? impliedInstrument.FloorToTicks(_price) : impliedInstrument.CeilingToTicks(_price);
            if (_quantity > 0 && !impliedSide.TrySetQuantity(ticks, impliedSide.GetQuantity(ticks) + _quantity, out _))
                return;

            // Step 4: a part with too few lots left for another one goes to its next level
            for (int partIndex = 0; partIndex < impliedParts.Length; partIndex++)
            {
                int absWeight = Math.Abs(impliedParts[partIndex].Weight);
                partLevels[partIndex].Quantity -= _quantity * absWeight;
                bool isLevelUsedUp = partLevels[partIndex].Quantity < absWeight;
                if (isLevelUsedUp && !TryGetPartLevel(impliedSide.Side, impliedParts[partIndex].Weight, in marketsByPrice[partIndex], ++partLevelIndexes[partIndex], out partLevels[partIndex]))
                    return;
            }
        }
    }

    // The level a part trades at for this side: an implied bid sells a bought part to its bids and buys a sold part from its offers. False past its last one.
    private static bool TryGetPartLevel(Side impliedSide, int partWeight, in MarketByPrice64 marketByPrice, int levelIndex, out Level partLevel)
    {
        bool isPartBought = partWeight > 0;
        SideByPrice64 partSide = isPartBought == (impliedSide == Side.Buy) ? marketByPrice.Bids : marketByPrice.Asks;
        bool hasLevel = levelIndex < partSide.Count;
        partLevel = hasLevel ? partSide[levelIndex] : default;
        return hasLevel;
    }

    /// How many of this spread's ticks make one whole tick: the smallest step on its own price grid and on every leg's. 1 when they tick alike, 5 for a
    /// spread in 0.1 on legs in 0.5. Cold path (GUI).
    public int GetTicksPerWholeTick()
    {
        decimal tickSize = (decimal)TickSize;
        decimal _wholeTickSize = tickSize;
        for (int legIndex = 0; legIndex < _legs.Length; legIndex++)
        {
            decimal legTickSize = (decimal)(LegInstruments[legIndex].TickSize * _legPriceWeights[legIndex] / _legs[legIndex].Weight);   // in the spread's price unit
            _wholeTickSize = _wholeTickSize / GetCommonStep(_wholeTickSize, legTickSize) * legTickSize;
        }
        return (int)(_wholeTickSize / tickSize);
    }

    // The largest step both steps are whole multiples of.
    private static decimal GetCommonStep(decimal step, decimal otherStep)
    {
        while (otherStep != 0)
            (step, otherStep) = (otherStep, step % otherStep);
        return step;
    }
}
