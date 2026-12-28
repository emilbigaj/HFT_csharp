using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Runtime.InteropServices;
using Tools;
using Data;


namespace Execution;

[RegisterJson]
public enum OrderType : byte
{
    OrderState = 10,
    OrderTarget = 11,
    OrderRejected = 12,
    Fill = 13,
    Position = 14,
    AheadOfOrder = 15,
    RiskLimit = 16,
    WorkingRisk = 17,
    MessageEfficiency = 18,   // a MessageEfficiency row the server posts on its audit channel at a session's close and at shutdown
    PositionOrderTarget = 19, // a client's PositionOrderTarget, and the server's row of it
    PositionOrderState = 20,  // an algo's PositionOrderState row
    AlgoState = 21,           // an algo's AlgoState row
}

[RegisterJson]
public enum PositionOrderType : byte   // explicit values: in the row
{
    Pegged = 0,   // a ladder pegged to ReferencePriceType, one tick closer to it each CreepInterval
}

[RegisterJson]
public enum ReferencePriceType : byte   // explicit values: in the row; what a Pegged order is pegged to
{
    Best = 0,   // the best price on the side the order trades
    Mid = 1,    // the mid, rounded away from crossing
}

[RegisterJson]
public enum AlgoBehaviour : byte   // explicit values: indexes in the AlgoState row, at most 14 (16 until 2026-12-21); the strategy's label for the trader, which an algo may act on (Algo.IsBehaviourActive)
{
    Pull = 0,           // rests nothing, either side
    PullBids = 1,       // rests no bids
    PullAsks = 2,       // rests no offers
    PullExits = 3,      // rests nothing that reduces the position
    Widen = 4,          // quotes wider, both sides
    WidenBids = 5,      // bids wider
    WidenAsks = 6,      // offers wider
    WidenEntries = 7,   // quotes wider on what adds to the position
    WidenExits = 8,     // quotes wider on what reduces the position
    ReduceOnly = 9,     // trades only toward flat
    HedgeOnly = 10,     // trades only toward a flat net with its hedge
    Wait = 11,          // does nothing for a while; what that means is the trader's
    Creep = 12,         // steps toward its price a tick at a time
}

[RegisterJson]
public enum AlgoBehaviourReason : byte   // explicit values: bit positions in the AlgoState row, at most 32 (64 until 2026-12-21); renumbered into groups 2026-12-13
{
    // The strategy itself
    Initializing = 0,      // the strategy's statistics are not yet initialized
    // The market
    InvalidQuote = 1,      // the book has no two-sided quote
    LiquidityGone = 2,     // the book is too thin to trade
    VolatilitySpike = 3,
    BidAskForecast = 4,
    DailyPriceBands = 5,   // near the exchange's daily price limit
    // The calendar
    SessionOpen = 6,       // around the session's open
    SessionClose = 7,      // was EndOfSession
    WeekClose = 8,         // was EndOfWeek
    Holiday = 9,
    FlatBy = 10,           // a contract the strategy trades or prices from is near its flat-by (see Spec.md "Flat by")
    // Scheduled events
    EconomicEvent = 11,
    ReportEvent = 12,
    EarningsEvent = 13,
    WeatherEvent = 14,
    // Risk
    DailyStopLoss = 15,    // the strategy's loss today has reached its daily stop
    // The roll. Why after risk: appended, not renumbered into the calendar group, so rows written before keep their meaning
    RollIn = 16,           // the contract is the one being rolled into: the position is moving onto it
    RollOut = 17,          // the contract is the one being rolled out of: the position is moving off it
}

[RegisterJson]
public enum TimeInForce : byte
{
    Day = 0,
    GoodTillCancel = 1,
    ImmediateOrCancel = 2,
    FillOrKill = 3,
    OpeningAuction = 4,
    ClosingAuction = 5,
}

[RegisterJson]
public enum OrderStateStatus : byte
{
    Done = 0,
    Active = 1,
}

[RegisterJson]
// why are we pushing a new orderstate?
public enum OrderStateReason : byte
{
    Unknown = 0,
    InFlight = 1,   // sent, not yet acked by the exchange (the server writes it; a walk shows it until the server answers)
    Acked = 2,
    Fill = 3,       // partial vs complete lives in OrderStateStatus: Fill+Active / Fill+Done
    Canceled = 4,   // here onwards -> Done unconditionally
    Rejected = 5,   // create rejected, not amend/cancel rejected
    Eliminated = 6,
}

[RegisterJson]
public enum OrderRejectedReason : byte
{
    Unknown = 0,

    // ---- 00..09: Bad orderheader (Create-time validity) ----
    ClientIdNotValid       = 1,
    ClientIdNotAllocated   = 2,
    StrategyIdNotValid     = 3,
    StrategyIdNotAllocated = 4,
    InstrumentIdNotValid   = 5,
    InstrumentNotAllocated = 6,   // not set since 2026-12-03 (PositionNotAllocated is the stronger check); kept so an older record's reason 6 still has its name
    PositionNotAllocated   = 7,   // the strategy has no position in the instrument, whether or not it reads it: ask for one (GetPosition)

    // ---- 10..19: Wrong Amend/Cancel orderheader (mismatch with existing) ----
    ClientIdIsWrong        = 10,
    StrategyIdIsWrong      = 11,
    InstrumentIdIsWrong    = 12,
    ClientOrderIdIsWrong   = 13,
    SeqIsWrong             = 14,

    // ---- 20..29: Bad orderprofile ----
    QuantityNotValid       = 20,
    PriceNotValid          = 21,
    SideNotValid           = 22,
    OrderTypeNotSupported  = 23, // order type/TIF itself rejected — change the order, don't resend

    // ---- 30..39: Sequencing / lifecycle: client misuse of the order slot ----
    ConnectionBroken          = 30,
    SeqOutOfOrder             = 31,
    ClientOrderIdOutOfOrder   = 32,
    CantAllocateClientOrderId = 33,
    OrderIndexIsBusy          = 34,
    OrderNotFound             = 35,
    DuplicateOrderId          = 36, // ClOrdID reuse / would overwrite a resting order

    // ---- 40..49: Discarded: intentional no-ops; system decided not to act, no alert ----
    StateIsDone            = 40,
    CreateIsActive         = 41,
    CancelIsActive         = 42,
    TargetIsActive         = 43,
    TargetIsStale          = 44,
    TooManyActiveTargets   = 45,
    AlgoIsStopped          = 46,
    NotInSessionInFlight   = 47,   // NotInSession within RiskLayer.NotInSessionInFlightWindow of the status change: sent before the change was known
    PositionNotReduced     = 48,   // a reduce-only switch is on and the order could grow the position or turn it over

    // ---- 50..59: Risk and business limits ----
    NotInSession           = 50,
    PositionIsSuspended    = 51,
    QuantityExceedsRiskLimit       = 52,
    QuantityTooLarge           = 53,
    PositionExceedsRiskLimit       = 54,
    NotEnoughMargin        = 55,
    TooManyOrdersPerSecond = 56,
    TooManyFillsPerSession     = 57,   // the session's fills could pass RiskLimit.MaxFillsPerSession (was TooManyOrdersPerSession, never raised)
    MessageEfficiencyViolated  = 58,
    TooManyActiveOrders = 59,
    NotAuthorizedToTrade = 60,

    // ---- 60..69: System ----
    ExceptionThrownByRiskLayer = 63,
}

[RegisterJson]
public enum OrderRejectedSource : byte
{
    Client = 0,
    Server = 1,
    Rival = 2,
    Exchange = 3,
}


[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
[method: MethodImpl(MethodImplOptions.AggressiveInlining)]   // Why: the compiler zeroes every field, so the JIT judges the constructor too big to inline
public struct OrderRejected()
{
    public Header<OrderType> Header = new(OrderType.OrderRejected);
    public OrderHeader OrderHeader;
    public OrderTargetAction OrderTargetAction;
    public OrderRejectedSource OrderRejectedSource;
    // Why: plain bytes, not a fixed buffer: a fixed buffer puts a stack-cookie check in every frame holding the struct
    private byte _reserved0;
    private byte _reserved1;
    public OrderProfile OrderProfile;
    public Bitset64 OrderRejectedReasons;

    public string OrderRejectedReasonsString
    {
        get
        {
            string[] reasons = new string[OrderRejectedReasons.Count];
            int i = 0;
            foreach (int orderRejectedCode in OrderRejectedReasons)
            {
                OrderRejectedReason orderRejectedReason = (OrderRejectedReason)orderRejectedCode;
                reasons[i++] = orderRejectedReason.ToString();
            }
            return string.Join("|", reasons);
        }
    }
    public override string ToString() => Json.Serialize(this);

    // Benign rejection: every reason set is a routine race, absorbed silently by all consumers.
    public bool IsDiscarded => !OrderRejectedReasons.IsEmpty && OrderRejectedReasons.IsSubsetOf(OrderDiscarded);

    // Why: a constant, not a static constructor: that cost every OrderRejected constructor a class-init check and kept IsDiscarded from inlining
    private const ulong s_orderDiscardedMask = 1UL << (int)OrderRejectedReason.CreateIsActive | 1UL << (int)OrderRejectedReason.CancelIsActive
        | 1UL << (int)OrderRejectedReason.TargetIsActive | 1UL << (int)OrderRejectedReason.TargetIsStale | 1UL << (int)OrderRejectedReason.StateIsDone
        | 1UL << (int)OrderRejectedReason.AlgoIsStopped | 1UL << (int)OrderRejectedReason.TooManyOrdersPerSecond | 1UL << (int)OrderRejectedReason.TooManyActiveTargets
        | 1UL << (int)OrderRejectedReason.NotInSessionInFlight | 1UL << (int)OrderRejectedReason.PositionNotReduced;
    public static Bitset64 OrderDiscarded => new Bitset64(s_orderDiscardedMask);

    // The refusals of a create whose id names an order row that is not its sender's position's (see Spec.md "Order rows").
    private const ulong s_orderRowNotOwnedMask = 1UL << (int)OrderRejectedReason.StrategyIdIsWrong | 1UL << (int)OrderRejectedReason.ClientOrderIdIsWrong;
    public static Bitset64 OrderRowNotOwned => new Bitset64(s_orderRowNotOwnedMask);
}


[StructLayout(LayoutKind.Sequential, Pack = 1)] // 28 bytes: config only, written on edits
[RegisterJson]
public struct RiskLimit(int instrumentId)
{
    public Header<OrderType> Header = new(OrderType.RiskLimit);
    public int InstrumentId = instrumentId;
    public Timestamp Timestamp = Timestamp.MinValue;
    public int MaxOrderQuantity = 0;
    public int MaxPositionQuantity = 0;
    public int MaxFillsPerSession = 0;

    public readonly int GetLongQuantityAllowance(in WorkingRisk workingRisk)
    {
        return Math.Max(0, MaxPositionQuantity - workingRisk.Position - workingRisk.WorstWorkingLongQuantity);
    }
    public readonly int GetShortQuantityAllowance(in WorkingRisk workingRisk)
    {
        return Math.Min(0, -MaxPositionQuantity - workingRisk.Position - workingRisk.WorstWorkingShortQuantity);
    }

    public static RiskLimit GetMaxLimits(int instrumentId) => new RiskLimit(instrumentId)
    {
        MaxOrderQuantity = int.MaxValue,
        MaxPositionQuantity = int.MaxValue,
        MaxFillsPerSession = int.MaxValue,
        Timestamp = Clock.Now,
    };
    public static RiskLimit GetMinLimits(int instrumentId) => new RiskLimit(instrumentId)
    {
        MaxOrderQuantity = 0,
        MaxPositionQuantity = 0,
        MaxFillsPerSession = 0,
        Timestamp = Clock.Now,
    };

    // The file's last saved limit, or with no file the mode's default: Max in a simulation, Min in realtime. Allocation only.
    public static RiskLimit FromFile(string riskLimitPath, int instrumentId)
    {
        string? riskLimitLine = Tools.Tools.ReadLastLine(riskLimitPath);
        RiskLimit riskLimit = riskLimitLine != null ? Json.Deserialize<RiskLimit>(riskLimitLine, riskLimitPath) : Clock.Mode == ClockMode.Simulation ? GetMaxLimits(instrumentId) : GetMinLimits(instrumentId);
        riskLimit.InstrumentId = instrumentId;
        return riskLimit;
    }

    public override string ToString()
    {
        return Json.Serialize(this);
    }
}

// What RiskLayer has applied for an instrument: its fills and worst-case working reservations. Never persisted.
[StructLayout(LayoutKind.Sequential, Pack = 1)] // 24 bytes
[RegisterJson]
public struct WorkingRisk()
{
    public Header<OrderType> Header = new(OrderType.WorkingRisk);   // the TCP mirror dispatches every row on its first byte
    public int Position = 0;                       // moves in the same RiskLayer.OnFill as the reservation release
    public int WorstWorkingLongQuantity = 0;       // >= 0: the most the working buys could still fill
    public int WorstWorkingShortQuantity = 0;      // <= 0: the most the working sells could still fill
    public int FillsThisSession = 0;               // >= 0: |fills| of algo orders, both sides, since the session opened (0 again at its Closed); manual fills never count
    public int WorstWorkingFills = 0;              // >= 0: the most the working algo orders, both sides, could still fill: the fills room's reservation

    public override string ToString()
    {
        return Json.Serialize(this);
    }
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct OrderRisk
{
    public const int MaxOrderQuantity = ushort.MaxValue;
    public const int MaxActiveTargets = 29;

    private ushort _activeTargetsCount;                 // struct — must NOT be readonly
    private ushort _worstOrderQuantity;                 // max over the active targets, 0 when there are none
    private ushort _absAckedOrderQuantity;              // the exchange's acked quantity, 0 until the first ack
    private Array29<ushort> _absOrderQuantities;        // one abs quantity per active target, indices [0, _activeTargetsCount)

    /// <summary>Branchless abs. Returns int.MinValue for int.MinValue (no throw);
    /// callers must range-check with an unsigned compare.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Abs(int v)
    {
        uint m = (uint)(v >> 31);
        return (int)(((uint)v ^ m) - m);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly int GetAbsWorstOrderQuantity()
    {
        return Math.Max(_absAckedOrderQuantity, _worstOrderQuantity);
    }

    // TryAdd refuses another target once this many are in flight.
    public readonly bool IsFull => _activeTargetsCount == MaxActiveTargets;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryAdd(int orderQuantity, out OrderRejectedReason reason)
    {
        int absOrderQuantity = Abs(orderQuantity);
        if ((uint)absOrderQuantity > MaxOrderQuantity || absOrderQuantity == 0)
        {
            reason = OrderRejectedReason.QuantityNotValid;
            return false;
        }

        int activeTargetsCount = _activeTargetsCount;
        if (activeTargetsCount == MaxActiveTargets)
        {
            reason = OrderRejectedReason.TooManyActiveTargets;
            return false;
        }

        _absOrderQuantities[activeTargetsCount] = (ushort)absOrderQuantity;
        _activeTargetsCount = (ushort)(activeTargetsCount + 1);
        _worstOrderQuantity = (ushort)Math.Max(_worstOrderQuantity, absOrderQuantity);

        reason = default;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Ack(int orderQuantity)
    {
        Remove(orderQuantity);
        _absAckedOrderQuantity = (ushort)Abs(orderQuantity);   // in range: every acked quantity passed TryAdd
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Reject(int orderQuantity) => Remove(orderQuantity);

    // AggressiveInlining: the JIT will not inline a loop-bearing method on its own (+5 ns per order lifecycle measured).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Remove(int orderQuantity)
    {
        int absOrderQuantity = Abs(orderQuantity);
        if ((uint)absOrderQuantity > MaxOrderQuantity)
            return;

        // Acks retire the oldest target, so the forward scan normally stops at index 0.
        int activeTargetsCount = _activeTargetsCount;
        int targetIndex = 0;
        while (targetIndex < activeTargetsCount && _absOrderQuantities[targetIndex] != absOrderQuantity)
            targetIndex++;
        if (targetIndex == activeTargetsCount)
            return;

        int lastTargetIndex = activeTargetsCount - 1;
        _absOrderQuantities[targetIndex] = _absOrderQuantities[lastTargetIndex];
        _absOrderQuantities[lastTargetIndex] = 0;
        _activeTargetsCount = (ushort)lastTargetIndex;

        if (absOrderQuantity != _worstOrderQuantity)
            return;

        int worstOrderQuantity = 0;
        for (int i = 0; i < lastTargetIndex; i++)
            worstOrderQuantity = Math.Max(worstOrderQuantity, _absOrderQuantities[i]);
        _worstOrderQuantity = (ushort)worstOrderQuantity;
    }
}

[RegisterJson]
public enum OrderTargetAction : byte
{
    Create = 0,
    Replace = 1,   // a new price or more quantity: loses queue priority (was Amend, same wire value)
    Cancel = 2,
    Reduce = 3,    // less quantity at the same price: keeps queue priority, never adds risk
}

[Flags]
[RegisterJson]
public enum OrderFlags : byte
{
    None = 0,
    PostOnly = 1 << 0,
    ReduceOnly = 1 << 1,
    Hidden = 1 << 2,
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
public struct OrderProfile(int ticks, int quantity)
{
    public int Ticks = ticks;       // 4
    public int Quantity = quantity;  // 4

    public Side Side
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get { return (Side)Sign; }
    }

    public int Sign
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get { return Math.Sign(Quantity); }
    }

    // size = 8

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator ==(OrderProfile left, OrderProfile right) => left.Ticks == right.Ticks && left.Quantity == right.Quantity;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator !=(OrderProfile left, OrderProfile right) => left.Ticks != right.Ticks || left.Quantity != right.Quantity;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsThisMoreAggressive(int ticks)
    {
        return (Ticks - ticks) * Sign > 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsThisCrossing(int ticks)
    {
        return (Ticks - ticks) * Sign >= 0;
    }

    // Less quantity at the same price and side: keeps queue priority and can never add risk.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsReduceOf(in OrderProfile orderProfile)
    {
        return Ticks == orderProfile.Ticks && Sign == orderProfile.Sign && Math.Abs(Quantity) < Math.Abs(orderProfile.Quantity);
    }

    public static OrderProfile Cancel
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get{ return new OrderProfile(0, 0); }
    }

    public override string ToString() => Json.Serialize(this);

}

[StructLayout(LayoutKind.Sequential, Pack = 1)] // 28 bytes
[RegisterJson]
public struct OrderHeader
{
    public int Seq;
    public OrderId OrderId;
    public Timestamp ExchangeTimestamp;
    public Timestamp NicTimestamp;
}


[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 64)]   // Why: Size pads the tail, not a fixed buffer: that puts a stack-cookie check in every frame holding the struct
[RegisterJson]
[method: MethodImpl(MethodImplOptions.AggressiveInlining)]   // Why: the compiler zeroes every field, so the JIT judges the constructor too big to inline
public struct Fill()
{
    // 64 bytes; Price sits at offset 40 (4+28+8), naturally 8-aligned. Price is a PRICE, not
    // ticks: spread leg fills are assigned at increments finer than the leg's trading grid (CME
    // leg pricing), so a fill is a terminal price fact — never quantize it back to a grid.
    public Header<OrderType> Header = new(OrderType.Fill);
    public OrderHeader OrderHeader;
    public ulong FillId;
    public double Price;
    public int Quantity;
    public FillType FillType;
    public bool IsLate;   // @53: its order had already ended when it came, or this server never held it: nothing is reserved for it. The server sets it on every order's fill

    public Side Side
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get { return (Side)Sign; }
    }

    public int Sign
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get { return Math.Sign(Quantity); }
    }

    public override string ToString() => Json.Serialize(this);
}

[StructLayout(LayoutKind.Sequential, Pack = 1)] // 64 bytes: no room left
[RegisterJson]
[method: MethodImpl(MethodImplOptions.AggressiveInlining)]   // Why: the compiler zeroes every field, so the JIT judges the constructor too big to inline
public struct OrderState()
{
    public Header<OrderType> Header = new(OrderType.OrderState);
    public OrderHeader OrderHeader;
    public ulong ExchangeOrderId;
    public OrderProfile OrderProfile;
    public TimeInForce TimeInForce;
    public OrderStateStatus OrderStateStatus;
    public OrderStateReason OrderStateReason;
    private byte _reserved;   // Why: a plain byte, not a fixed buffer: that puts a stack-cookie check in every frame holding the struct
    public int QuantityFilled;
    public int QuantityAhead;
    public int QuantityBehind;   // same queue as QuantityAhead; only the simulator reports it

    public int WorkingQuantity => OrderProfile.Quantity - QuantityFilled;

    /// The state of a Create the exchange has not acked yet: Active, InFlight, nothing filled, Seq 0.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void NewInFlight(in OrderTarget orderTarget, out OrderState orderState)
    {
        // Why: constructor, then field stores, into the caller's variable: new() { ... } builds a temporary and copies it (measured +7 ns)
        orderState = new();
        orderState.OrderHeader = orderTarget.OrderHeader;
        orderState.OrderHeader.Seq = 0;   // Why: Seq 0 marks a new order the exchange has not acked
        orderState.OrderProfile = orderTarget.OrderProfile;
        orderState.TimeInForce = orderTarget.TimeInForce;
        orderState.OrderStateStatus = OrderStateStatus.Active;
        orderState.OrderStateReason = OrderStateReason.InFlight;
    }

    /// This state ended by its Create's refusal: Done/Rejected, with the refused order's header and profile.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly void NewRejected(in OrderRejected orderRejected, out OrderState rejectedState)
    {
        // Why: out, not a return: returning by value costs an extra 64-byte copy (+4.7 ns) when the caller passes the result by ref
        rejectedState = this;
        rejectedState.OrderHeader = orderRejected.OrderHeader;
        rejectedState.OrderProfile = orderRejected.OrderProfile;
        rejectedState.OrderStateStatus = OrderStateStatus.Done;
        rejectedState.OrderStateReason = OrderStateReason.Rejected;
    }

    /// The target that cancels this order: its header and profile, action Cancel. Cold path (a GUI's cancel).
    public readonly OrderTarget NewCancel() => new()
    {
        OrderHeader = OrderHeader,
        OrderProfile = OrderProfile,
        OrderTargetAction = OrderTargetAction.Cancel,
    };

    public override string ToString() => Json.Serialize(this);
}

// 20 bytes
[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
public struct AheadOfOrder(ulong clientOrderid, int quantityAhead, int quantityBehind)
{
    public Header<OrderType> Header = new(OrderType.AheadOfOrder);
    public int QuantityAhead = quantityAhead;
    public ulong ClientOrderId = clientOrderid;
    public int QuantityBehind = quantityBehind;
}


[StructLayout(LayoutKind.Sequential, Pack = 1)] // 52 bytes
[RegisterJson]
[method: MethodImpl(MethodImplOptions.AggressiveInlining)]   // Why: the compiler zeroes every field, so the JIT judges the constructor too big to inline
public struct OrderTarget()
{
    public const int s_foreignCancelSeqJump = 1_000_000;   // a cancel sent by someone other than the order's owner jumps past the owner's own seqs

    public Header<OrderType> Header = new(OrderType.OrderTarget);
    public OrderHeader OrderHeader;
    public Timestamp TriggerTimestamp; // NIC arrival of the message this target reacted to; OrderHeader.NicTimestamp is the send time
    public OrderProfile OrderProfile; // 8
    public TimeInForce TimeInForce;  // 1
    public OrderTargetAction OrderTargetAction;  // 1
    public OrderStateStatus OrderTargetStatus = OrderStateStatus.Active;
    public Venue Venue;   // where the order goes; Own (0) is the instrument's own exchange, every future's

    /// True when the state is the latest word on this target: the target was answered, or the state has reached its seq.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool IsConfirmedBy(in OrderState orderState) =>
        OrderTargetStatus == OrderStateStatus.Done
        || (orderState.OrderHeader.OrderId == OrderHeader.OrderId && orderState.OrderHeader.Seq >= OrderHeader.Seq);

    /// The reject that refuses this target, for these reasons, from this source.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly void NewOrderRejected(Bitset64 orderRejectedReasons, OrderRejectedSource orderRejectedSource, out OrderRejected orderRejected)
    {
        // Why: constructor, then field stores, into the caller's variable: new() { ... } builds a temporary and copies it (measured +7 ns)
        orderRejected = new();
        orderRejected.OrderHeader = OrderHeader;
        orderRejected.OrderTargetAction = OrderTargetAction;
        orderRejected.OrderRejectedSource = orderRejectedSource;
        orderRejected.OrderProfile = OrderProfile;
        orderRejected.OrderRejectedReasons = orderRejectedReasons;
    }

    public override string ToString() => Json.Serialize(this);
}

[RegisterJson]
public record struct Target(int Ticks, int WorkingQuantity, TimeInForce TimeInForce = TimeInForce.Day)
{
    public readonly static Target Cancel = new Target(0, 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetQuantity(int workingQuantity)
    {
        WorkingQuantity = workingQuantity;
    }

    public int Sign
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Math.Sign(WorkingQuantity);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsThisMoreAggressive(int ticks)
    {
        return Sign > 0 ? Ticks > ticks : Ticks < ticks;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsThisCrossing(int ticks)
    {
        return Sign > 0 ? Ticks >= ticks : Ticks <= ticks;
    }

    public override string ToString()
    {
        return Json.Serialize(this);
    }
}

/// A position a client wants one strategy's algo to trade to: the user's from a GUI today, the strategy's own later. Numbered and
/// written only by the server (CoreGroup thread); read by the algo and the widget. One row per position, so one at a time. Cold to
/// write; while one works the algo builds its ladder per Target call, hot (see Spec.md "Position orders").
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 64)]   // Why: Size pads the tail, not a fixed buffer: that puts a stack-cookie check in every frame holding the struct
[RegisterJson]
[method: MethodImpl(MethodImplOptions.AggressiveInlining)]   // Why: the compiler zeroes every field, so the JIT judges the constructor too big to inline
public struct PositionOrderTarget()
{
    public Header<OrderType> Header = new(OrderType.PositionOrderTarget);   // @0: 4 bytes, the type in the first
    public OrderHeader OrderHeader;                       // @4: a template OrderId (sender, position); Seq +1 per accepted change and both timestamps = accepted at, by the server
    public PositionOrderType PositionOrderType;           // @32
    public ReferencePriceType ReferencePriceType;         // @33
    public OrderStateStatus PositionOrderTargetStatus;    // @34: Active: the algo works it; Done: none, the strategy trades (a cancel writes Done)
    public int TargetPositionQuantity;                    // @35: signed
    public int QuantityPerLevel;                          // @39: lots per level, the last level holding the rest
    public int TicksFrom;                                 // @43: the nearest level's distance from the reference at acceptance
    public Duration CreepInterval;                        // @47: one tick closer each interval, counted from OrderHeader.NicTimestamp

    /// True when the algo could work it: a cancel always; a working target needs lots per level, a creep interval and a distance of
    /// 0 or more. The server drops any other; the widget greys out its send on the same check.
    public readonly bool IsValid() =>
        PositionOrderTargetStatus == OrderStateStatus.Done || (QuantityPerLevel > 0 && CreepInterval > Duration.Zero && TicksFrom >= 0);

    /// True when the algo has seen this revision: the state has reached its seq. What the widget shows as picked up.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool IsConfirmedBy(in PositionOrderState positionOrderState) => positionOrderState.OrderHeader.Seq >= OrderHeader.Seq;

    /// The target within the strategy's position limit: one past it trades to the limit and ends there (see Spec.md "Position orders").
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly int GetTargetPositionQuantity(int maxPositionQuantity) => Math.Clamp(TargetPositionQuantity, -maxPositionQuantity, maxPositionQuantity);

    /// The signed lots still to trade to the target within the limit: positive buys, negative sells, 0 at it.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly int GetRemainingQuantity(int positionQuantity, int maxPositionQuantity) => GetTargetPositionQuantity(maxPositionQuantity) - positionQuantity;

    /// True once the position stands at the target within the limit: the order ends and the strategy trades again.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool IsReached(int positionQuantity, int maxPositionQuantity) => GetRemainingQuantity(positionQuantity, maxPositionQuantity) == 0;

    /// The algo's state for this revision, with this status, written at this time.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly void NewPositionOrderState(OrderStateStatus positionOrderStateStatus, Timestamp now, out PositionOrderState positionOrderState)
    {
        // Why: constructor, then field stores, into the caller's variable: new() { ... } builds a temporary and copies it (measured +7 ns)
        positionOrderState = new();
        positionOrderState.OrderHeader = OrderHeader;
        positionOrderState.OrderHeader.NicTimestamp = now;
        positionOrderState.PositionOrderStateStatus = positionOrderStateStatus;
    }

    /// The orders that trade the position toward the target now, by this order's type; none at the target. Zero allocation: fills the
    /// caller's list, never past its capacity. Called by Algo (hot), the order widget's preview (cold), and later the server.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly void NewTargets(int positionQuantity, int maxPositionQuantity, in MarketByPrice64 marketByPrice64, Timestamp now, ref StackList<Target> targets)
    {
        switch (PositionOrderType)
        {
            case PositionOrderType.Pegged:
                NewPeggedTargets(positionQuantity, maxPositionQuantity, in marketByPrice64, now, ref targets);
                break;
        }
    }

    // A ladder pegged to the reference: nothing at the target or while the reference side is empty.
    private readonly void NewPeggedTargets(int positionQuantity, int maxPositionQuantity, in MarketByPrice64 marketByPrice64, Timestamp now, ref StackList<Target> targets)
    {
        // Step 1: the side and size still to trade, to the target within the limit
        int remainingQuantity = GetRemainingQuantity(positionQuantity, maxPositionQuantity);
        if (remainingQuantity == 0)
            return;
        int sign = Math.Sign(remainingQuantity);

        // Step 2: the reference
        if (!TryGetReferenceTicks(sign, in marketByPrice64, out int referenceTicks))
            return;

        // Step 3: the nearest level: one tick closer each CreepInterval since acceptance, never past the reference
        int nearestTicksFrom = Math.Max(0, TicksFrom - (int)((now - OrderHeader.NicTimestamp) / CreepInterval));

        // Step 4: QuantityPerLevel per tick away from it, the last level holding the rest
        int remainingAbsQuantity = Math.Abs(remainingQuantity);
        for (int levelIndex = 0; remainingAbsQuantity > 0 && targets.Count < targets.Capacity; levelIndex++)
        {
            int levelQuantity = Math.Min(QuantityPerLevel, remainingAbsQuantity);
            targets.Add(new Target(referenceTicks - sign * (nearestTicksFrom + levelIndex), sign * levelQuantity));
            remainingAbsQuantity -= levelQuantity;
        }
    }

    /// The reference a ladder on this side (sign +1 buys, -1 sells) pegs to: our side's best price, or the mid rounded away from
    /// crossing; false while that side is empty. Called by the algo (hot) and the order widget's ladder marks (cold).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool TryGetReferenceTicks(int sign, in MarketByPrice64 marketByPrice64, out int referenceTicks)
    {
        bool isMid = ReferencePriceType == ReferencePriceType.Mid;
        bool hasReference = isMid ? marketByPrice64.BidsCount > 0 && marketByPrice64.AsksCount > 0
                                  : sign > 0 ? marketByPrice64.BidsCount > 0 : marketByPrice64.AsksCount > 0;
        if (!hasReference)
        {
            referenceTicks = 0;
            return false;
        }
        int bestBidTicks = marketByPrice64.BestBid.Ticks;
        int bestAskTicks = marketByPrice64.BestAsk.Ticks;
        referenceTicks = isMid ? (bestBidTicks + bestAskTicks + (sign > 0 ? 0 : 1)) >> 1 : sign > 0 ? bestBidTicks : bestAskTicks;
        return true;
    }

    public override string ToString() => Json.Serialize(this);
}

/// The algo's acknowledgement of its position's PositionOrderTarget: the revision it saw and whether it is still trading toward it.
/// Written only by that strategy's algo, when either changes (the server resets it at allocation); read by the widget.
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 64)]   // Why: Size pads the tail, not a fixed buffer: that puts a stack-cookie check in every frame holding the struct
[RegisterJson]
[method: MethodImpl(MethodImplOptions.AggressiveInlining)]   // Why: the compiler zeroes every field, so the JIT judges the constructor too big to inline
public struct PositionOrderState()
{
    public Header<OrderType> Header = new(OrderType.PositionOrderState);   // @0: 4 bytes, the type in the first
    public OrderHeader OrderHeader;                      // @4: the target's, Seq the revision the algo saw; NicTimestamp = when the algo wrote it
    public OrderStateStatus PositionOrderStateStatus;    // @32: Active while away from the target; Done at it, or once a cancel is seen

    public override string ToString() => Json.Serialize(this);
}

/// One strategy position's algo: its active orders, and what its algo is doing because the strategy's code said so, and why
/// (for each AlgoBehaviour, the reasons holding it on; several can hold at once, like a reject's reasons). Read by the AlgoWidget;
/// an algo may act on its behaviours (Algo.IsBehaviourActive). Written only by that strategy's Position, on the strategy thread, when
/// an order starts or ends or a reason changes (the server resets it at allocation). Hot path to write, cold to read (see Spec.md
/// "Algo behaviours").
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 128)]   // Why: two cache lines, the orders in the first, the behaviours and their timestamp (read together) in the second; 192 bytes with 16 x Bitset64 before 2026-12-21
[RegisterJson]
[method: MethodImpl(MethodImplOptions.AggressiveInlining)]   // Why: the compiler zeroes every field, so the JIT judges the constructor too big to inline
public struct AlgoState()
{
    public Header<OrderType> Header = new(OrderType.AlgoState);   // @0: 4 bytes, the type in the first
    private byte _reserved4;                                       // @4
    private byte _reserved5;                                       // @5
    private byte _reserved6;                                       // @6
    private byte _reserved7;                                       // @7
    public Bitset64 IsOrderActive;                                 // @8: the slots of the position's order block in use, set at Create, cleared at Done
    private ulong _reserved16;                                     // @16
    private ulong _reserved24;                                     // @24
    private ulong _reserved32;                                     // @32
    private ulong _reserved40;                                     // @40
    private ulong _reserved48;                                     // @48
    private ulong _reserved56;                                     // @56
    public Timestamp Timestamp;                                    // @64, the second line: when a reason last changed
    public Array14<Bitset32> ReasonsByBehaviour;                   // @72: indexed by AlgoBehaviour, the AlgoBehaviourReasons holding it on

    /// "Pull(InvalidQuote) | WidenExits(VolatilitySpike, EconomicEvent)": each behaviour that is on, with its reasons; empty when
    /// none is. Cold: the widget's and the JSON's.
    public readonly string BehavioursString
    {
        get
        {
            List<string> behaviourStrings = new();
            for (int behaviourIndex = 0; behaviourIndex < Array14<Bitset32>.Length; behaviourIndex++)
            {
                Bitset32 reasons = ReasonsByBehaviour[behaviourIndex];
                if (reasons.IsEmpty)
                    continue;
                List<string> reasonNames = new();
                foreach (int reasonIndex in reasons)
                    reasonNames.Add(((AlgoBehaviourReason)reasonIndex).ToString());
                behaviourStrings.Add($"{(AlgoBehaviour)behaviourIndex}({string.Join(", ", reasonNames)})");
            }
            return string.Join(" | ", behaviourStrings);
        }
    }

    public override string ToString() => Json.Serialize(this);
}

[RegisterJson]
[JsonConverter(typeof(AlgoStatusJsonConverter))]
public enum AlgoStatus : byte   // explicit values: on the wire in ControlAlgoStatus and in the position row
{
    Stopped = 0,      // named Paused before 2026-12-07; records with that name still load (AlgoStatusJsonConverter)
    Live = 1,
    ReduceOnly = 2,   // the algo trades, but its RiskLayer refuses any order that could grow its position or turn it over (see Spec.md "Algo stop")
}

public static class AlgoStatusExtensions
{
    /// The stricter of two switches: Stopped, then ReduceOnly, then Live. Not the enum's order, which is the wire's.
    public static AlgoStatus GetStricter(this AlgoStatus algoStatus, AlgoStatus otherAlgoStatus)
    {
        if (algoStatus == AlgoStatus.Stopped || otherAlgoStatus == AlgoStatus.Stopped)
            return AlgoStatus.Stopped;
        return algoStatus == AlgoStatus.ReduceOnly ? algoStatus : otherAlgoStatus;
    }
}

// Why: position files and audit lines written before 2026-12-07 name a stopped switch "Paused"
public sealed class AlgoStatusJsonConverter : JsonConverter<AlgoStatus>
{
    public override AlgoStatus Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        string algoStatusName = reader.GetString()!;
        return algoStatusName == "Paused" ? AlgoStatus.Stopped : Enum.Parse<AlgoStatus>(algoStatusName);
    }

    public override void Write(Utf8JsonWriter writer, AlgoStatus value, JsonSerializerOptions options) => writer.WriteStringValue(value.ToString());
}

/// One position: a strategy's in an instrument, or the server's own in it (every strategy's fills summed). The first cache line says
/// which it is and never changes after its allocation, AlgoStatus apart (a user's click), so every process reads it without waiting
/// for the core that books fills; the second is what a fill moves. Written by the server only: at allocation on its admin thread, then
/// on the instrument's CoreGroup thread. Hot path (see Spec.md "Two pools of positions").
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 128)]
[RegisterJson]
public struct PositionHeader()
{
    public readonly Header<OrderType> Header = new(OrderType.Position);   // @0
    public int StrategyPositionId = -1;          // @4: its row in StrategyPositionHeaders; -1 for the server's own position
    public int ServerPositionId = -1;            // @8: the server's position in the same instrument (its own row, for the server's)
    public int InstrumentId = -1;                // @12
    public byte StrategyId = 0;                  // @16: whose book: the strategy's client id, 0 for the server's
    public AlgoStatus AlgoStatus = AlgoStatus.Stopped;   // @17: the one field here that changes; the server's row holds the master switch
    private byte _reserved18;
    private byte _reserved19;
    public int OrderRowStart = 0;                // @20: its block of algo order rows: the first,
    public byte OrderRowCount = 0;               // @24: and how many (8 unless the strategy asked for more), set once by the strategy's first ask; 0 until then, and for the server's
    private byte _reserved25;
    private byte _reserved26;
    private byte _reserved27;
    public Array6<int> LegPositionIds;           // @28: a spread's legs' positions, in its instrument's leg order, from the same pool as itself; zeros for an outright
    private int _reserved52;
    private ulong _reserved56;
    public OrderId OrderId;                      // @64, the second line: the last fill's order
    public Timestamp ExchangeTimestamp;          // @72: and its times; or a switch's
    public Timestamp NicTimestamp;               // @80
    public int Quantity = 0;                     // @88
    public int QuantityTraded = 0;               // @92
    public double AvgPrice = double.NaN;         // @96
    public double RealizedProfit = 0;            // @104
    public double ExchangeFees = 0;              // @112: exchange fees paid on this book's fills, in dollars; negative is earned (rebates). Already taken out of RealizedProfit
    public double ClearingFees = 0;              // @120: clearing fees paid on this book's fills, in dollars. Already taken out of RealizedProfit

    /// False for a row no position was ever written to. Why by the type byte: it is in the line that never changes, the row's sequence is not.
    [JsonIgnore]
    public readonly bool IsAllocated
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Header.Type == OrderType.Position;
    }

    public override string ToString() => Json.Serialize(this);

    // RealizedProfit is after fees: each fill takes its exchange and clearing fees, which are in dollars already, out of it and adds
    // them to the two totals. The price profit banks in dollars at the rate that applied at the fill, as the clearer sweeps the day's
    // yen: a realized figure never changes afterwards, so an audit line means the same tomorrow (see Spec.md).
    public void OnFill(in Fill fill, Instrument instrument)
    {
        int quantity = fill.Quantity;
        double price = fill.Price;
        OrderId = fill.OrderHeader.OrderId;
        ExchangeTimestamp = fill.OrderHeader.ExchangeTimestamp;
        NicTimestamp = fill.OrderHeader.NicTimestamp;

        int oldQty = Quantity;
        int newQty = oldQty + quantity;
        int oldSide = Math.Sign(oldQty);
        int fillSide = Math.Sign(quantity);

        QuantityTraded += Math.Abs(quantity);
        // Why not a transfer: the server moved a position between two books, so nothing traded and nothing is charged
        if (fill.FillType != FillType.Transfer)
        {
            double contractValue = instrument.GetValue(price);   // one contract's dollar value at the fill price: what a basis-point fee is charged on
            double exchangeFee = Math.Abs(quantity) * instrument.GetExchangeFee(fill.FillType).GetCost(contractValue);
            double clearingFee = Math.Abs(quantity) * instrument.Header.State.ClearingFee.GetCost(contractValue);
            ExchangeFees += exchangeFee;
            ClearingFees += clearingFee;
            RealizedProfit -= exchangeFee + clearingFee;
        }
        if (oldQty == 0 || oldSide == fillSide)
        {
            // Opening or adding to the same side (sign-coded quantities)
            AvgPrice = (oldQty == 0) ? price : (AvgPrice * oldQty + price * quantity) / newQty;
        }
        else
        {
            // Opposite-side trade: close some or all of the existing position
            int closed = Math.Min(Math.Abs(oldQty), Math.Abs(quantity));
            double pnl = (price - AvgPrice) * closed * oldSide * instrument.UsdPointValue;
            RealizedProfit += pnl;

            if (newQty == 0)
            {
                // Fully flat
                AvgPrice = double.NaN;
            }
            else if (Math.Sign(newQty) == oldSide)
            {
                // Partial close, still same side as before – keep old AvgPrice
                // (Quantity shrank; average entry doesn't change)
            }
            else
            {
                // Flipped side: remaining amount is net new position at this fill price
                AvgPrice = price;
            }
        }
        Quantity = newQty;
    }
}
