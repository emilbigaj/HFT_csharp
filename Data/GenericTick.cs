//BEGIN_FILE HFT/Data/GenericTick.cs
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Tools;

namespace Data;

// What a GenericTick holds, in TickHeader.GenericTickType (@2); its record is the struct named after it with "Update". 0 is
// TradingStatus, so every status record written before GenericTick (TickType 20, byte 2 zero) reads as one. 1 to 26 are
// Databento's StatType, so a converter casts, except that its upper (17) and lower (18) price limits are one TickLimit; the
// StatTypes not listed are not kept and their numbers are never reused. HFT's own types start at 100 (moved from 200 on
// 2026-12-13, before any file or live message held one). A file and wire value: never renumber (see Spec.md "Generic ticks").
[RegisterJson]
public enum GenericTickType : byte
{
    TradingStatus = 0,
    OpeningPrice = 1,
    IndicativeOpeningPrice = 2,
    Settlement = 3,
    ClearedVolume = 6,
    OpenInterest = 9,
    FixingPrice = 10,
    ClosePrice = 11,
    UncrossingPrice = 16,
    TickLimit = 17,                          // Databento's 17 and 18: TickLimitUpdate.Side says which; 18 is never written
    // Not kept (2026-12-11): 4, 5, 7, 8 (computed from our own book and trades), 12, 13, 19, 21-23, Databento's 10001 and 10002;
    // (2026-12-12): 14, 15, 20, 24-26, which no CME or stock data we hold carries (see Spec.md "Generic ticks")
    ImpliedMatchingStatus = 100,             // Databento's status trading_event 3 and 4
    ShortSaleStatus = 101,                   // Databento's status is_short_sell_restricted: Y AboveBestBidOnly, N Allowed, ~ Unknown
    TradingSessionChange = 102,              // Databento's status trading_event 2
    TickSize = 103,                          // Databento's definition min_price_increment, on a change and restated each day
    TickBandWidth = 104,                     // CME's MaxPriceVariation (template 50, the definitions and the snapshot); live only
}

// An instrument's trading state: every state CME, the stock exchanges and options venues send, as they send it. What a state allows
// is not here but in TradingRules, one row per venue (see Spec.md "Trading status"). 0-5 kept their numbers when the list grew
// (2026-12-12; 3 was Auction). A file and wire value: never renumber.
[RegisterJson]
public enum TradingStatus : byte
{
    Unknown = 0,                  // nothing heard yet: CME UnknownorInvalid(20) / NoValue(255); allows nothing
    Open = 1,                     // continuous trading: CME ReadyToTrade(17), Databento Trading(7)
    Closed = 2,                   // CME Close(4), Databento Close(12)
    PreOpen = 3,                  // orders rest, nothing matches until the open: CME PreOpen(21), Databento PreOpen(1)
    Halted = 4,                   // CME TradingHalt(2), Databento Halt(8)
    AuctionNoCancel = 5,          // the pre-open's no-cancel window: new orders only, no change or cancel: CME and Databento event NoCancel
    Quoting = 6,                  // quotes but no trades: Databento Quoting(3)
    Paused = 7,                   // Databento Pause(9): Nasdaq's limit-up/limit-down pause
    Suspended = 8,                // Databento Suspend(10)
    PreCross = 9,                 // CME PreCross(24), Databento PreCross(2)
    Cross = 10,                   // CME Cross(25), Databento Cross(4)
    Rotation = 11,                // Databento Rotation(5): an options opening rotation
    NewPriceIndication = 12,      // CME NewPriceIndication(15), Databento NewPriceIndication(6)
    PreClose = 13,                // Databento PreClose(11)
    PostClose = 14,               // CME PostClose(26), Databento PostClose(13)
    NotAvailableForTrading = 15,  // CME NotAvailableForTrading(18), Databento NotAvailableForTrading(15)
}

// What a trading status means whatever the venue: bit n of each mask is the status n. Hot path: one shift and test, no allocation.
public static class TradingStatuses
{
    // Why these: orders rest and nothing matches until an uncross
    private const ulong s_auctionTradingStatuses = 1UL << (int)TradingStatus.PreOpen | 1UL << (int)TradingStatus.AuctionNoCancel
        | 1UL << (int)TradingStatus.Quoting | 1UL << (int)TradingStatus.PreCross | 1UL << (int)TradingStatus.Cross
        | 1UL << (int)TradingStatus.Rotation | 1UL << (int)TradingStatus.NewPriceIndication;
    // Why these: CME's three closed states, one Closed before 2026-12-12; entering one ends the session's day (see Spec.md "Trading status")
    private const ulong s_closedTradingStatuses = 1UL << (int)TradingStatus.Closed | 1UL << (int)TradingStatus.PostClose
        | 1UL << (int)TradingStatus.NotAvailableForTrading;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsAuction(this TradingStatus tradingStatus) => (s_auctionTradingStatuses >> (int)tradingStatus & 1) != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsClosed(this TradingStatus tradingStatus) => (s_closedTradingStatuses >> (int)tradingStatus & 1) != 0;
}

// What one venue allows in each trading status: bit n of each mask is the status n. One row per venue, so each exchange has its own
// rules, kept in code and never in the files: a rule found wrong is fixed here and every recorded day replays with the fix (see
// Spec.md "Trading status"). Hot path: one load, shift and test, no allocation.
public readonly struct TradingRules
{
    public ulong CanSendOrderTradingStatuses { get; init; }     // a new order
    public ulong CanModifyOrderTradingStatuses { get; init; }   // a Replace or a Reduce
    public ulong CanCancelOrderTradingStatuses { get; init; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool CanSendOrder(TradingStatus tradingStatus) => (CanSendOrderTradingStatuses >> (int)tradingStatus & 1) != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool CanModifyOrder(TradingStatus tradingStatus) => (CanModifyOrderTradingStatuses >> (int)tradingStatus & 1) != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool CanCancelOrder(TradingStatus tradingStatus) => (CanCancelOrderTradingStatuses >> (int)tradingStatus & 1) != 0;

    // Why 256 rows: every byte a Venue can hold indexes in range, and a venue with no row allows nothing until its rules are checked
    public static readonly TradingRules[] s_tradingRulesByVenue = NewTradingRulesByVenue();

    /// Every venue's rules: CME's (Own) as they were before 2026-12-12; the stock exchanges' rows are empty until checked.
    private static TradingRules[] NewTradingRulesByVenue()
    {
        // Step 1: CME: anything in continuous trading and the auction states, a new order only in the no-cancel window, a cancel only in a halt
        const ulong s_cmeCanModifyOrderTradingStatuses = 1UL << (int)TradingStatus.Open | 1UL << (int)TradingStatus.PreOpen
            | 1UL << (int)TradingStatus.PreCross | 1UL << (int)TradingStatus.Cross | 1UL << (int)TradingStatus.NewPriceIndication;
        TradingRules[] tradingRulesByVenue = new TradingRules[256];
        tradingRulesByVenue[(int)Venue.Own] = new()
        {
            CanSendOrderTradingStatuses = s_cmeCanModifyOrderTradingStatuses | 1UL << (int)TradingStatus.AuctionNoCancel,
            CanModifyOrderTradingStatuses = s_cmeCanModifyOrderTradingStatuses,
            CanCancelOrderTradingStatuses = s_cmeCanModifyOrderTradingStatuses | 1UL << (int)TradingStatus.Halted,
        };
        return tradingRulesByVenue;
    }
}

// Why the status changed, a halt above all: Databento's StatusReason, as it comes. A file and wire value: never renumber.
[RegisterJson]
public enum TradingStatusReason : ushort
{
    None = 0,
    Scheduled = 1,
    SurveillanceIntervention = 2,
    MarketEvent = 3,                        // activity in the market
    InstrumentActivation = 4,               // a derivative began trading
    InstrumentExpiration = 5,
    RecoveryInProcess = 6,
    Regulatory = 10,
    Administrative = 11,
    NonCompliance = 12,                     // the issuer is not compliant with regulatory requirements
    FilingsNotCurrent = 13,
    SecTradingSuspension = 14,
    NewIssue = 15,
    IssueAvailable = 16,
    IssuesReviewed = 17,
    FilingRequirementsSatisfied = 18,
    NewsPending = 30,
    NewsReleased = 31,
    NewsAndResumptionTimes = 32,            // the news is out and the resumption times are known
    NewsNotForthcoming = 33,
    OrderImbalance = 40,
    LimitUpLimitDownPause = 50,
    Operational = 60,                       // an operational issue at the venue
    AdditionalInformationRequested = 70,
    MergerEffective = 80,
    Etf = 90,                               // an ETF halted for its components
    CorporateAction = 100,
    NewSecurityOffering = 110,
    MarketWideHaltLevel1 = 120,
    MarketWideHaltLevel2 = 121,
    MarketWideHaltLevel3 = 122,
    MarketWideHaltCarryover = 123,          // a market-wide halt carried over from the previous trading day
    MarketWideHaltResumption = 124,
    QuotationNotAvailable = 130,
}

// Databento's stat_flags byte, stored as it comes on every statistic. CME sets it on a settlement (tag 731); the bit names are
// those. A file and wire value: never renumber.
[Flags]
[RegisterJson]
public enum StatisticFlags : byte
{
    None = 0,
    Final = 1,          // final, not preliminary
    Actual = 2,         // actual, not theoretical
    TradingTick = 4,    // rounded to the trading tick where it differs from the clearing tick
    Intraday = 8,       // an intraday settlement, before the official end-of-day one
}

/// A generic tick: 64 bytes whose TickHeader.GenericTickType says which record they are. Read it as that record with As.
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 64)]
[RegisterJson]
public struct Tick
{
    public TickHeader TickHeader;

    /// The tick as the record its GenericTickType names (see GenericTickType); the caller has read the type.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly ref readonly TGenericTick As<TGenericTick>() where TGenericTick : unmanaged => ref Unsafe.As<Tick, TGenericTick>(ref Unsafe.AsRef(in this));

    public override string ToString()
    {
        return Json.Serialize(this);
    }
}

// ----- The exchange's status, from its status messages: each a TickHeader and its own fields -----

/// The exchange's trading status for one instrument, as it said it: the state and why; TickHeader.Venue says which exchange spoke.
/// What the state allows is TradingRules', never the record's. A record written before 2026-12-09 holds no reason (None) (see
/// Spec.md "Trading status"). 64 bytes; a file and wire record.
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 64)]
[RegisterJson]
public struct TradingStatusUpdate
{
    public TickHeader TickHeader;                        // @0
    public TradingStatus TradingStatus;                  // @32: the state in effect; a source row that says no change keeps it and its reason
    private byte _reserved0;                             // @33
    private byte _reserved1;                             // @34
    private byte _reserved2;                             // @35
    private byte _reserved3;                             // @36
    private byte _reserved4;                             // @37
    public TradingStatusReason TradingStatusReason;      // @38: why: a limit-up/limit-down pause, news, a regulator's halt ...

    /// Whether this says what that says, the header aside: a day's restatement of an unchanged status does.
    public readonly bool IsSameStatus(in TradingStatusUpdate tradingStatusUpdate) =>
        TradingStatus == tradingStatusUpdate.TradingStatus && TradingStatusReason == tradingStatusUpdate.TradingStatusReason;

    public override readonly string ToString() => Json.Serialize(this);
}

/// Whether the exchange makes implied prices in this instrument's book now; the server copies it to
/// InstrumentState.IsImpliedMatching. 64 bytes; a file and wire record.
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 64)]
[RegisterJson]
public struct ImpliedMatchingStatusUpdate
{
    public TickHeader TickHeader;                        // @0
    public bool IsImpliedMatching;                       // @32
    public override readonly string ToString() => Json.Serialize(this);
}

// Whether a stock may be sold short now (SEC Rule 201). A file and wire value: never renumber.
[RegisterJson]
public enum ShortSaleStatus : byte
{
    Unknown = 0,           // nothing heard yet: treat it as restricted
    Allowed = 1,
    AboveBestBidOnly = 2,  // restricted: a short sale only at a price above the national best bid
}

/// Whether a stock may be sold short now; the server copies it to StockHeader.ShortSaleStatus. 64 bytes; a file and wire record.
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 64)]
[RegisterJson]
public struct ShortSaleStatusUpdate
{
    public TickHeader TickHeader;                        // @0
    public ShortSaleStatus ShortSaleStatus;              // @32
    public override readonly string ToString() => Json.Serialize(this);
}

/// The instrument's price grid from now on; the server moves InstrumentState.TickSize when it differs. Restated in each day's
/// 00:00 UTC block, so a backtest starting on any day has the grid in force (see Spec.md "Generic ticks"). 64 bytes; a file and
/// wire record.
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 64)]
[RegisterJson]
public struct TickSizeUpdate
{
    public TickHeader TickHeader;                        // @0
    public double TickSize;                              // @32
    public override readonly string ToString() => Json.Serialize(this);
}

/// How far past its own reference price the exchange takes an order: a buy no higher above it, a sell no lower below it. The server copies
/// it to InstrumentState.TickBandWidth (see Spec.md "Tick limits"). 64 bytes; a file and wire record.
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 64)]
[RegisterJson]
public struct TickBandWidthUpdate
{
    public TickHeader TickHeader;                        // @0
    public int Ticks;                                    // @32: in grid ticks at the time, rounded down; int.MaxValue when the exchange sends none
    public override readonly string ToString() => Json.Serialize(this);
}

/// The exchange began a new trading session, and its session statistics start again. 64 bytes; a file and wire record.
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 64)]
[RegisterJson]
public struct TradingSessionChangeUpdate
{
    public TickHeader TickHeader;                        // @0
    public override readonly string ToString() => Json.Serialize(this);
}

// ----- The exchange's statistics: each a StatisticHeader and its own values from @48 -----

/// What every exchange statistic carries, whichever it is: its TickHeader and Databento's fields common to all of them. A price
/// the source leaves undefined is NaN, a quantity long.MinValue (see Spec.md "Generic ticks"). 48 bytes.
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 48)]
[RegisterJson]
public struct StatisticHeader
{
    public TickHeader TickHeader;                        // @0: TickHeader.NewGenericTick
    public Timestamp TradingDate;                        // @32: the trading date it belongs to, at its UTC midnight (Databento's ts_ref); MinValue when none
    public StatisticFlags StatisticFlags;                // @40
    public bool IsDeleted;                               // @41: the exchange withdrew it (Databento's update_action Delete)
}

/// The price of an instrument's first trade. 64 bytes; a file and wire record.
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 64)]
[RegisterJson]
public struct OpeningPriceUpdate
{
    public StatisticHeader StatisticHeader;              // @0
    public double Price;                                 // @48
    public long Quantity;                                // @56: long.MinValue when the venue gives none
    public override readonly string ToString() => Json.Serialize(this);
}

/// The pre-open auction's indicated price, and the quantity that would match at it. 64 bytes; a file and wire record.
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 64)]
[RegisterJson]
public struct IndicativeOpeningPriceUpdate
{
    public StatisticHeader StatisticHeader;              // @0
    public double Price;                                 // @48
    public long Quantity;                                // @56
    public override readonly string ToString() => Json.Serialize(this);
}

/// The exchange's settlement price for TradingDate; StatisticFlags say whether it is final and actual. 64 bytes; a file and
/// wire record.
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 64)]
[RegisterJson]
public struct SettlementUpdate
{
    public StatisticHeader StatisticHeader;              // @0
    public double Price;                                 // @48
    public override readonly string ToString() => Json.Serialize(this);
}

/// The contracts cleared on TradingDate. 64 bytes; a file and wire record.
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 64)]
[RegisterJson]
public struct ClearedVolumeUpdate
{
    public StatisticHeader StatisticHeader;              // @0
    public long Quantity;                                // @48
    public override readonly string ToString() => Json.Serialize(this);
}

/// The contracts open after TradingDate. 64 bytes; a file and wire record.
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 64)]
[RegisterJson]
public struct OpenInterestUpdate
{
    public StatisticHeader StatisticHeader;              // @0
    public long Quantity;                                // @48
    public override readonly string ToString() => Json.Serialize(this);
}

/// The volume-weighted average price over a fixing period. 64 bytes; a file and wire record.
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 64)]
[RegisterJson]
public struct FixingPriceUpdate
{
    public StatisticHeader StatisticHeader;              // @0
    public double Price;                                 // @48
    public override readonly string ToString() => Json.Serialize(this);
}

/// The session's last trade price, a stock's official close. 64 bytes; a file and wire record.
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 64)]
[RegisterJson]
public struct ClosePriceUpdate
{
    public StatisticHeader StatisticHeader;              // @0
    public double Price;                                 // @48
    public long Quantity;                                // @56: long.MinValue when the venue gives none
    public override readonly string ToString() => Json.Serialize(this);
}

/// An auction's uncrossing price, for an auction that is neither the official open nor the official close. 64 bytes; a file and
/// wire record.
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 64)]
[RegisterJson]
public struct UncrossingPriceUpdate
{
    public StatisticHeader StatisticHeader;              // @0
    public double Price;                                 // @48
    public long Quantity;                                // @56: long.MinValue when the venue gives none
    public override readonly string ToString() => Json.Serialize(this);
}

/// One side of the exchange's daily limits, in ticks; the server copies it to InstrumentState.UpperTicksBound or LowerTicksBound,
/// and a deleted limit leaves that side unbounded. 64 bytes; a file and wire record.
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 64)]
[RegisterJson]
public struct TickLimitUpdate
{
    public StatisticHeader StatisticHeader;              // @0
    public int Ticks;                                    // @48: the limit in grid ticks at the time, rounded into the band: an upper limit down, a lower limit up
    public Side Side;                                    // @52: Buy for the upper limit (nothing buys above it), Sell for the lower
    public override readonly string ToString() => Json.Serialize(this);
}

//END_FILE HFT/Data/GenericTick.cs
