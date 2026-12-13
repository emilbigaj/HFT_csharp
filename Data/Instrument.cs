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

// CME's variable tick rule (tag 6350): which of CME's tick tables sets the grid by price. CME numbers them and gives no names,
// so the names are the numbers: every value seen on 2025-11-24 and 2026-11-24 (1-4, 13-18). Only options and spreads use one;
// every future is None. Databento's "none", 255, is written as None. A wire value: never renumber.
[RegisterJson]
public enum TickRuleType : byte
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

/// The facts every instrument has, owned by the catalog: the catalog record holds this struct and the header holds the same
/// struct, so each is defined once, and nothing that changes after listing, nothing the server stamps and nothing derived is in
/// it (see Spec.md "Instrument definitions"). 52 bytes.
[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
public struct InstrumentDefinition()
{
    public InstrumentType InstrumentType;   // @0
    public Currency Currency;               // @1: what the contract is valued and paid in: a pair's quote, an inverse perpetual's base; USD when unstamped
    public TickRuleType TickRuleType;       // @2: CME's variable tick rule; None for a fixed grid
    private byte _reserved0;                // @3
    public String8 Exchange;                // @4: the MIC (XCME, XNYM), or a fixed code where there is none (EQUS, BINANCE)
    public String8 Root;                    // @12: the product: ES, the option product EW1, a stock's ticker, an index's code, a pair BTC-USDT
    public String4 ProductGroupRoot;        // @20: the group CME counts message efficiency under (MDP3 SecurityGroup)
    public int ExchangeInstrumentId;        // @24: the venue's own id; reused across years, never a catalog key. int like AllocateInstrument's (-1 none); Databento's is a uint32
    public double PointValue;               // @28: what a price move of 1.0 is worth, in Currency, on one contract (ES 50, ZC 50, BTC-USDT 0.00001)
    public double Multiplier;               // @36: one contract in its unit: 50 for ES, 5,000 bushels for ZC, 0.00001 BTC, 1,000,000 EUR, 1 share
    public double DisplayFactor;            // @44: CME's display factor (tag 9787), which the C++ CME server reads

    // The names a type with no definition of its own takes: an index's, and a pair's from its Root ("BTC-USDT")
    public readonly IndexSymbology NewIndexSymbology() => new IndexSymbology(Exchange.ToString(), Root.ToString());
    public readonly ForexSymbology NewForexSymbology() => new ForexSymbology(Exchange.ToString(), AssetPair.FromString(Root.ToString()));
}

/// What every published header starts with: the catalog's definition, then the run time: what the server stamps (ids, CoreGroup,
/// trading status, fees) and the price grid now. A value that changes over a contract's life holds its current value here: the
/// tick size from a TickSize generic tick (the catalog has the listing value), a future's front month from last-trade dates in a
/// backtest; live, the C++ server sets both from CME (see Spec.md "Instrument definitions").
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 128)]
[RegisterJson]
public struct InstrumentHeader()
{
    public Header<InstrumentType> Header = new Header<InstrumentType>(InstrumentType.Instrument);   // @0
    public InstrumentDefinition Definition;      // @4: the catalog's, copied whole when the header is built
    public int InstrumentHeaderId;               // @56: its row; the server's
    public int InstrumentId;                     // @60: -1 until a client allocates it
    public byte CoreGroupId;                     // @64
    public TradingStatus TradingStatus;          // @65
    public sbyte ProductGroupId;                 // @66: its row in <server>/MessageEfficiency, set by the server at allocation; -1 until then
    public bool IsImpliedMatching;               // @67: the exchange makes implied prices in this book now; false until the feed says. Server only
    public int UpperTicksBound = int.MaxValue;   // @68: the exchange's daily price band now, in grid ticks: nothing trades above it; MaxValue none. Server only (see Spec.md "Generic ticks")
    public int LowerTicksBound = int.MinValue;   // @72: nothing trades below it; MinValue none. Server only
    public Timestamp TradingStatusTimestamp;     // @76: exchange time TradingStatus last changed; MinValue never. Server only, written before TradingStatus
    public double TickSize;                      // @84: the price grid now: the catalog's listing value, moved by its schedule (see Spec.md "Prices and ticks")
    public double InverseTickSize;               // @92: 1 / TickSize, written with it by SetTickSize only
    public Fee ExchangeMakerFee;                 // @100: the exchange's fee when our order was the passive one. The server's Fees file
    public Fee ExchangeTakerFee;                 // @109: the exchange's fee when our order took liquidity
    public Fee ClearingFee;                      // @118: the clearing fee; ends @127

    /// Moves the price grid: TickSize and its inverse together, the inverse exact in decimal so RoundToTicks agrees with the grid.
    public void SetTickSize(double tickSize)
    {
        TickSize = tickSize;
        InverseTickSize = (double)(1.0m / (decimal)tickSize);
    }

    /// The grid tick nearest this price.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly int RoundToTicks(double price) => (price * InverseTickSize).RoundToInt();

    [JsonIgnore]   // derived: PointValue and TickSize are the facts
    public readonly double TickValue => Definition.PointValue * TickSize;   // what one tick is worth, in Currency, at the tick size now (MZC 2.50, ES 12.50)
}

/// A future's own facts, owned by the catalog. 32 bytes.
[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
public struct FutureDefinition()
{
    public Timestamp LastTradeTimestamp;         // @0: when it stops trading (CME event type 7); it can move, so it is never in the name
    public Timestamp FirstPositionTimestamp;     // @8: the open of its first position (intention) day; MinValue when there is none (cash-settled)
    public ContractPeriod Contract;              // @16: its own period (CME tag 200): a month, or the day of a daily or weekly; the name's contract part; 8 bytes
    public SettlementType SettlementType;        // @24
    public AssetClass AssetClass;                // @25: what it trades in (CME tag 462)
    private byte _reserved1;                     // @26
    private byte _reserved2;
    private byte _reserved3;
    private byte _reserved4;
    private byte _reserved5;
    private byte _reserved6;                     // @31

    // The last moment a market maker who never takes delivery may hold it: the first position day's open for a physical contract
    // (a long can be assigned delivery from then), else its last trade (see Spec.md "Flat by")
    public readonly Timestamp FlatByTimestamp => FirstPositionTimestamp == Timestamp.MinValue || LastTradeTimestamp < FirstPositionTimestamp ? LastTradeTimestamp : FirstPositionTimestamp;

    public readonly FutureSymbology NewSymbology(in InstrumentDefinition definition) => new FutureSymbology(definition.Exchange.ToString(), definition.Root.ToString(), Contract);
}

/// An option's own facts, owned by the catalog. 32 bytes.
[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
public struct OptionDefinition()
{
    public double StrikePrice;                   // @0: exact, in the underlying's price units; may be negative
    public Timestamp LastTradeTimestamp;         // @8: its expiry
    public ContractPeriod Contract;              // @16: its own period (CME tag 200): a month, a week ("2026-12w1"), or an expiry day (OPRA); 8 bytes
    public OptionType OptionType;                // @24
    public ExerciseType ExerciseType;            // @25
    public SettlementType SettlementType;        // @26
    public AssetClass AssetClass;                // @27: CME tag 462, or its underlying's where CME gives none
    private byte _reserved1;                     // @28
    private byte _reserved2;
    private byte _reserved3;
    private byte _reserved4;                     // @31

    public readonly OptionSymbology NewSymbology(in InstrumentDefinition definition) =>
        new OptionSymbology(definition.Exchange.ToString(), definition.Root.ToString(), Contract, OptionType, StrikePrice);
}

/// A stock's own facts, owned by the catalog. 40 bytes.
[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
public struct StockDefinition()
{
    public String16 Isin;                        // @0: survives a ticker change; empty when the source has none
    public String8 PrimaryExchange;              // @16: the MIC of its primary exchange (XNAS, XNYS)
    public Timestamp ListingDate;                // @24: set only on a ticker reused by a later company, and then part of its name; MinValue otherwise
    public int RoundLotSize;                     // @32
    private byte _reserved0;                     // @36
    private byte _reserved1;
    private byte _reserved2;
    private byte _reserved3;                     // @39

    public readonly StockSymbology NewSymbology(in InstrumentDefinition definition) => new StockSymbology(definition.Exchange.ToString(), definition.Root.ToString(), ListingDate);
}

/// A perpetual swap's own facts, owned by the catalog: its pair is its Root, what it pays in its Currency. 16 bytes.
[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
public struct PerpetualDefinition()
{
    public Duration FundingInterval;             // @0: how often funding is paid (8 hours)
    public bool IsInverse;                       // @8: profit paid in the base asset, which is then Definition.Currency; not supported yet
    private byte _reserved0;                     // @9
    private byte _reserved1;
    private byte _reserved2;
    private byte _reserved3;
    private byte _reserved4;
    private byte _reserved5;
    private byte _reserved6;                     // @15

    public readonly PerpetualSymbology NewSymbology(in InstrumentDefinition definition) =>
        new PerpetualSymbology(definition.Exchange.ToString(), AssetPair.FromString(definition.Root.ToString()));
}

/// One band of a variable tick rule: from this price up (inclusive, in ticks of the instrument's grid) orders trade on this step.
/// An exclusive bound is the next grid price: CME's "P > 500" on a 5 grid is FromTicks 101. 8 bytes.
[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
public struct TickBand
{
    public int FromTicks;    // @0: int.MinValue for the lowest band
    public int StepTicks;    // @4: the tradable step in grid ticks; 0 marks an unused slot
}

/// The current bands of an instrument's variable tick rule (CME tag 6350), lowest first: up to 8, since a rule's levels can
/// mirror around zero (CME rules 17 and 18 have four levels a side from 2026-06-28). Only options have a rule, and options are not
/// replayed, so the catalog's TickBands are copied in when the header is built (see Spec.md "Tick bands"). Empty for a fixed grid. The last 64
/// bytes of every type's 256-byte row, after the longest type header (LeggedHeader, 184). Read on the hot path.
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 64)]
public struct TickBands
{
    public const int s_capacity = 8;
    public const int s_offset = 192;   // where every row holds them

    private TickBand _band0;
    private TickBand _band1;
    private TickBand _band2;
    private TickBand _band3;
    private TickBand _band4;
    private TickBand _band5;
    private TickBand _band6;
    private TickBand _band7;

    [UnscopedRef]
    public readonly ReadOnlySpan<TickBand> Bands => MemoryMarshal.CreateReadOnlySpan(in _band0, s_capacity);   // every slot; the used ones end at the first StepTicks 0

    public readonly bool IsEmpty => _band0.StepTicks == 0;

    /// The tradable step at this price, in grid ticks: the last band starting at or below it, 1 for a fixed grid or a price below
    /// every band. At most eight compares, no allocation.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly int GetStepTicks(int priceTicks)
    {
        int _stepTicks = 1;
        foreach (ref readonly TickBand tickBand in Bands)
        {
            if (tickBand.StepTicks == 0 || priceTicks < tickBand.FromTicks)
                break;
            _stepTicks = tickBand.StepTicks;
        }
        return _stepTicks;
    }

    /// The bands as the catalog states them, checked: at most eight, ascending, every step at least one grid tick. Throws otherwise.
    public static TickBands FromBands(TickBand[] tickBands)
    {
        // Step 1: the catalog's bands must fit and make sense
        if (tickBands.Length > s_capacity)
            throw new InvalidDataException($"TickBands.FromBands: {tickBands.Length} bands, must be {s_capacity} or fewer; widen TickBands");
        for (int bandIndex = 0; bandIndex < tickBands.Length; bandIndex++)
        {
            bool isAscending = bandIndex == 0 || tickBands[bandIndex].FromTicks > tickBands[bandIndex - 1].FromTicks;
            if (!isAscending || tickBands[bandIndex].StepTicks < 1)
                throw new InvalidDataException($"TickBands.FromBands: band {bandIndex} from {tickBands[bandIndex].FromTicks} step {tickBands[bandIndex].StepTicks}, must start above the band before it with a step of 1 or more ticks; correct the catalog's TickBands entry");
        }

        // Step 2: copy them in, the rest of the slots left empty
        TickBands _result = default;
        tickBands.CopyTo(MemoryMarshal.CreateSpan(ref _result._band0, s_capacity));
        return _result;
    }
}

// Why every member is readonly: rows are read through ref readonly, where a non-readonly call copies the row and its As* ref points into the dead copy
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct InstrumentHeader256
{
    private unsafe fixed byte _raw[256];

    /// The name its type's header writes; an Instrument has none.
    public readonly Symbology Symbology
    {
        get
        {
            InstrumentType instrumentType = AsInstrumentHeader().Definition.InstrumentType;
            return instrumentType switch
            {
                InstrumentType.Future => AsFuture().Symbology,
                InstrumentType.Option => AsOption().Symbology,
                InstrumentType.Spread => AsLegged().Symbology,
                InstrumentType.Stock => AsStock().Symbology,
                InstrumentType.Perpetual => AsPerpetual().Symbology,
                InstrumentType.Forex => AsInstrumentHeader().Definition.NewForexSymbology(),
                InstrumentType.Index => AsInstrumentHeader().Definition.NewIndexSymbology(),
                _ => throw new NotSupportedException($"InstrumentHeader256.Symbology: type {instrumentType} has no name"),
            };
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly ref InstrumentHeader AsInstrumentHeader() => ref Unsafe.As<InstrumentHeader256, InstrumentHeader>(ref Unsafe.AsRef(in this));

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
        if (AsInstrumentHeader().Definition.InstrumentType != instrumentType)
            ThrowIsNotType(instrumentType);
        return ref Unsafe.As<InstrumentHeader256, THeader>(ref Unsafe.AsRef(in this));
    }

    [DoesNotReturn, MethodImpl(MethodImplOptions.NoInlining)]
    private readonly void ThrowIsNotType(InstrumentType instrumentType) =>
        throw new NotSupportedException($"InstrumentHeader256.As: the row is a {AsInstrumentHeader().Definition.InstrumentType}, must be a {instrumentType}");

    // CME charges message efficiency's full weight only for a lead-month outright, a tenth for a back month and for every
    // spread (see Spec.md). Why not AsFuture: it throws for a spread, which is the common answer here, not an error.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool IsFrontMonthOutright() =>
        AsInstrumentHeader().Definition.InstrumentType == InstrumentType.Future
        && Unsafe.As<InstrumentHeader256, FutureHeader>(ref Unsafe.AsRef(in this)).IsFrontMonth;

    // The row's variable tick bands, the same 64 bytes for every type (see TickBands)
    public readonly ref TickBands TickBands
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => ref Unsafe.As<byte, TickBands>(ref Unsafe.Add(ref Unsafe.As<InstrumentHeader256, byte>(ref Unsafe.AsRef(in this)), TickBands.s_offset));
    }
}

/// A future's row: 161 bytes.
[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
public struct FutureHeader
{
    public InstrumentHeader InstrumentHeader;    // @0
    public FutureDefinition Future;              // @128: the catalog's
    public bool IsFrontMonth;                    // @160: live from CME's lead-month list; in a backtest from last-trade dates (ServerSimulator.SetFrontMonths)

    public readonly FutureSymbology Symbology => Future.NewSymbology(in InstrumentHeader.Definition);
}

/// An option's row: 164 bytes.
[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
public struct OptionHeader
{
    public InstrumentHeader InstrumentHeader;    // @0
    public OptionDefinition Option;              // @128: the catalog's
    public int UnderlyingInstrumentHeaderId;     // @160: the underlying's row (a future, a stock or an index), resolved by name when the header is built; -1 none

    public readonly OptionSymbology Symbology => Option.NewSymbology(in InstrumentHeader.Definition);
}

/// A stock's row: 169 bytes.
[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
public struct StockHeader
{
    public InstrumentHeader InstrumentHeader;    // @0
    public StockDefinition Stock;                // @128: the catalog's
    public ShortSaleStatus ShortSaleStatus;      // @168: Unknown until the feed says (see Spec.md "Generic ticks"). Server only

    public readonly StockSymbology Symbology => Stock.NewSymbology(in InstrumentHeader.Definition);
}

/// A perpetual swap's row: 176 bytes.
[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
public struct PerpetualHeader
{
    public InstrumentHeader InstrumentHeader;    // @0
    public PerpetualDefinition Perpetual;        // @128: the catalog's
    public double FundingRate;                   // @144: the current period's rate, from the feed
    public Timestamp NextFundingTimestamp;       // @152: from the feed
    public double MarkPrice;                     // @160: from the feed
    public double IndexPrice;                    // @168: from the feed

    public readonly PerpetualSymbology Symbology => Perpetual.NewSymbology(in InstrumentHeader.Definition);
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

/// A spread's row: 184 bytes. Legs may be on other roots, in ratios, and up to six; the catalog names them, the builder resolves
/// them to rows.
[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
public struct LeggedHeader
{
    public InstrumentHeader InstrumentHeader;    // @0
    public int LegCount;                         // @128
    private byte _reserved0;                     // @132
    private byte _reserved1;
    private byte _reserved2;
    private byte _reserved3;                     // @135
    public LegHeader Leg0;                       // @136
    public LegHeader Leg1;
    public LegHeader Leg2;
    public LegHeader Leg3;
    public LegHeader Leg4;
    public LegHeader Leg5;                       // @176 → 184

    // Live legs, in the name's order. Clamped: LegCount comes from shared memory, and CreateSpan does no validation.
    [UnscopedRef]
    [JsonIgnore]   // derived view over Leg0..Leg5 — the leg fields are the serialized payload
    public Span<LegHeader> Legs => MemoryMarshal.CreateSpan(ref Leg0, Math.Clamp(LegCount, 0, 6));

    // Legs reference sibling headers by id; the context hooks this.
    public static Func<int, InstrumentHeader256>? GetLegHeader;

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
            return new SpreadSymbology(InstrumentHeader.Definition.Exchange.ToString(), InstrumentHeader.Definition.Root.ToString(), symbologies, weights);
        }
    }
}

public delegate void MarketByPriceDeltaEvent(in MarketByPrice delta, ReadOnlySpan<byte> bytes);

public delegate void TradeEvent(in Trade trade, ReadOnlySpan<byte> bytes);
public delegate void GenericTickEvent(in Tick tick);
public delegate void TradingStatusUpdateEvent(in TradingStatusUpdate tradingStatusUpdate);

public abstract class Instrument
{
    public int ProductGroupId => Header.ProductGroupId;
    // What CME's message-efficiency weight turns on: false for a spread and for a back month (see InstrumentHeader256).
    public bool IsFrontMonthOutright => _headerEntry.GetReadonlyRef().IsFrontMonthOutright();

    protected SharedArrayEntry<InstrumentHeader256> _headerEntry;
    public ref readonly InstrumentHeader Header => ref _headerEntry.GetReadonlyRef().AsInstrumentHeader();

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

    public void OnTrade(in Trade trade, ReadOnlySpan<byte> bytes)
    {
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
        if (_isQuoteValid && Header.TradingStatus == TradingStatus.Open)
        {
            quote = _quote;
            return true;
        }
        return TryGetQuote(in _marketByPrice, out quote);
    }

    // The quote this book shows (this process's own or a copy of the server's); false while the instrument is not open or either side is empty.
    public bool TryGetQuote(in MarketByPrice64 marketByPrice, out Quote quote)
    {
        bool isQuotable = Header.TradingStatus == TradingStatus.Open && marketByPrice.BidsCount > 0 && marketByPrice.AsksCount > 0;
        quote = isQuotable ? new Quote(marketByPrice.BestBid, marketByPrice.BestAsk, TickSize) : default;
        return isQuotable;
    }

    public Symbology Symbology { get; }

    public string Symbol => Symbology.Symbol;
    public string ShortSymbol => Symbology.ShortSymbol;
    public string Exchange => Symbology.Exchange;
    public string Root => Symbology.Root;

    public int InstrumentId => Header.InstrumentId;

    public ref readonly InstrumentDefinition Definition => ref Header.Definition;
    public InstrumentType InstrumentType => Header.Definition.InstrumentType;
    public double InverseTickSize => Header.InverseTickSize;
    public double TickSize => Header.TickSize;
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

    protected Instrument(SharedArrayEntry<InstrumentHeader256> headerEntry, SharedArrayEntry<double> exchangeRateEntry)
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
    public ref readonly Fee GetExchangeFee(FillType fillType) => ref fillType == FillType.Maker ? ref Header.ExchangeMakerFee : ref Header.ExchangeTakerFee;

    // The tradable step at this price, in grid ticks: 1 on a fixed grid, the variable tick rule's band otherwise (see TickBands)
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GetStepTicks(int priceTicks) => _headerEntry.GetReadonlyRef().TickBands.GetStepTicks(priceTicks);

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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int FloorToTicks(double price) => (price * InverseTickSize).FloorToInt();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double FloorPrice(double price) => (price * InverseTickSize).FloorToInt() * TickSize;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int CeilingToTicks(double price) => (price * InverseTickSize).CeilingToInt();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double CeilingPrice(double price) => (price * InverseTickSize).CeilingToInt()*TickSize;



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
        : base(headerEntry.Cast<InstrumentHeader256>(), exchangeRateEntry)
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
        : base(headerEntry.Cast<InstrumentHeader256>(), exchangeRateEntry)
    {
    }
}

// === STOCK ===
/// A stock: one instrument whatever venue it trades on; a tick or an order names its venue (see Spec.md "Venues"). Cold to build.
public sealed class Stock : Instrument
{
    public ref readonly StockHeader StockHeader => ref _headerEntry.GetReadonlyRef().AsStock();

    public Stock(SharedArrayEntry<StockHeader> headerEntry, SharedArrayEntry<double> exchangeRateEntry)
        : base(headerEntry.Cast<InstrumentHeader256>(), exchangeRateEntry)
    {
    }
}

// === INDEX ===
/// An index: prices only, never traded, so it has no point value. Cold to build.
public sealed class Index : Instrument
{
    public Index(SharedArrayEntry<InstrumentHeader256> headerEntry, SharedArrayEntry<double> exchangeRateEntry)
        : base(headerEntry, exchangeRateEntry)
    {
    }
}

// === FOREX ===
/// A currency pair, fiat or crypto spot: its pair is its Root ("BTC-USDT"), its quote its Currency. Cold to build.
public sealed class Forex : Instrument
{
    public Forex(SharedArrayEntry<InstrumentHeader256> headerEntry, SharedArrayEntry<double> exchangeRateEntry)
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
        : base(headerEntry.Cast<InstrumentHeader256>(), exchangeRateEntry)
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

    public Spread(SharedArrayEntry<LeggedHeader> headerEntry, SharedArrayEntry<double> exchangeRateEntry, Instrument[] legInstruments)
        : base(headerEntry.Cast<InstrumentHeader256>(), exchangeRateEntry)
    {
        LegInstruments = legInstruments;

        // Step 1: the legs as the risk loops read them, with the header's own weights
        LeggedHeader leggedHeader = SpreadHeader;   // Why a copy: Legs is a span over the row, not readonly
        Span<LegHeader> legHeaders = leggedHeader.Legs;
        _legs = new InstrumentLeg[legHeaders.Length];
        for (int legIndex = 0; legIndex < legHeaders.Length; legIndex++)
            _legs[legIndex] = new InstrumentLeg(legInstruments[legIndex].InstrumentId, legHeaders[legIndex].Weight);
    }
}
