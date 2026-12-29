//BEGIN_FILE HFT/Provider/RiskLayer.cs
using System;
using System.Runtime.CompilerServices;
using Tools;
using Data;
using Execution;
using Socket;

namespace Provider;

// Which room RiskLayer.GetAbsAllowedOrderQuantity measures on each leg.
public enum RiskRoom : byte
{
    Position,   // up to the risk limit's MaxPositionQuantity
    Fills,      // up to the risk limit's MaxFillsPerSession, both sides; algo orders only
    Reduce,     // toward flat and no further: a reduce-only switch's
}

// This class is not thread safe. Only one thread should ever use it.
public class RiskLayer
{
    // The server's context on the server, the client's own on a client: the WorkingRisk and RiskLimit rows checked are its own pool's.
    private readonly Context _context;
    private readonly bool _isServer;
    private readonly SharedArray<PositionHeader> _positionHeaders;
    private readonly SharedArray<RiskLimit> _riskLimits;
    private readonly SharedArray<WorkingRisk> _workingRisks;
    // Per order row (Context.GetOrderRow): its in-flight quantities and worst case. Only this RiskLayer reads or writes them and
    // no other process needs them, so they live here, not in shared memory; allocated at startup, zero = nothing in flight.
    private readonly OrderRisk[] _orderRisks;
    // CLIENT-side only: the high-water mark of this client's own allocations. Valid there because
    // validation runs at send time on one thread, so validation order IS allocation order. The
    // server must NOT run this check: ids come from one per-client counter but travel on per-core-
    // group rings read by different threads, so two same-instant creates on different instruments
    // can legitimately arrive out of allocation order — the old per-client array rejected the
    // slower one (ClientOrderIdOutOfOrder) and stopped the algo, nondeterministically.
    private OrderId _maxClientOrderId;
    private readonly OrderRejectedSource _orderRejectedSource;
    public RiskLayer(Context context, OrderRejectedSource orderRejectedSource)
    {
        _context = context;
        _isServer = context is ServerContext;
        _positionHeaders = context._positionHeaders;
        _riskLimits = context._riskLimits;
        _workingRisks = context._workingRisks;
        _orderRejectedSource = orderRejectedSource;
        _orderRisks = new OrderRisk[context.OrderRowsCapacity];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ref OrderRisk GetOrderRisk(OrderId orderId) => ref _orderRisks[_context.GetOrderRow(orderId)];

    // The position in this RiskLayer's own pool that an order books to: on the server the server's position in the instrument, on a client the strategy's.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ref readonly PositionHeader GetRiskPositionHeader(OrderId orderId)
    {
        int positionId = _isServer && !orderId.IsServerPosition ? _context.GetStrategyPositionHeader(orderId.PositionId).GetReadonlyRef().ServerPositionId : orderId.PositionId;
        return ref _positionHeaders.GetEntry(positionId).GetReadonlyRef();
    }

    // Its id in that pool.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int GetRiskPositionId(in PositionHeader positionHeader) => _isServer ? positionHeader.ServerPositionId : positionHeader.StrategyPositionId;

    // The position one leg of the instrument reserves on, in the same pool: the spread's row names them; an outright is its own single leg.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int GetLegPositionId(in PositionHeader positionHeader, Instrument instrument, int legIndex) =>
        instrument.IsLegged ? positionHeader.LegPositionIds[legIndex] : GetRiskPositionId(in positionHeader);

    // A Create's sender and position: a client the server knows, a position it handed out (whose instrument and strategy it knows
    // then too), and an algo only on its own strategy's.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Bitset64 ValidatePosition(OrderId orderId, Venue venue)
    {
        Bitset64 orderRejectedReasons = new Bitset64();
        if (!_context.IsPositionAllocated(orderId))
        {
            orderRejectedReasons.Set((int)OrderRejectedReason.PositionNotAllocated);
            return orderRejectedReasons;
        }
        if (!_context.ServerHeader.GetReadonlyRef().ClientIds[orderId.ClientId])
            orderRejectedReasons.Set((int)OrderRejectedReason.ClientIdNotAllocated);

        ref readonly PositionHeader positionHeader = ref _context.GetPositionHeader(orderId).GetReadonlyRef();
        if (orderId.IsAlgoOrder() && positionHeader.StrategyId != orderId.ClientId)
            orderRejectedReasons.Set((int)OrderRejectedReason.StrategyIdIsWrong);
        if (orderId.IsAlgoOrder() && orderId.LocalArrayIndex >= positionHeader.OrderRowCount)   // Why: past its block is another position's row
            orderRejectedReasons.Set((int)OrderRejectedReason.ClientOrderIdIsWrong);

        Instrument instrument = _context.GetInstrument(positionHeader.InstrumentId);
        if (!MaySend(instrument.Header.State.TradingStatus, venue, OrderTargetAction.Create))
            orderRejectedReasons.Set((int)GetNotInSessionReason(in instrument.Header));
        return orderRejectedReasons;
    }

    // Whether this venue in this status takes this action: its row of TradingRules (see Spec.md "Trading status").
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool MaySend(TradingStatus tradingStatus, Venue venue, OrderTargetAction orderTargetAction)
    {
        ref readonly TradingRules tradingRules = ref TradingRules.s_tradingRulesByVenue[(int)venue];
        return orderTargetAction switch
        {
            OrderTargetAction.Create => tradingRules.CanSendOrder(tradingStatus),
            OrderTargetAction.Cancel => tradingRules.CanCancelOrder(tradingStatus),
            _ => tradingRules.CanModifyOrder(tradingStatus),   // Replace and Reduce
        };
    }

    // How long after an instrument's status changes a session refusal counts as an order sent before the change was known (see Spec.md).
    public static Duration NotInSessionInFlightWindow { get; set; } = Duration.FromSeconds(1);

    // The reason a session refusal of this instrument carries: in flight within the window of its last status change, else NotInSession.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static OrderRejectedReason GetNotInSessionReason(in InstrumentHeader instrumentHeader)
    {
        bool isWithinWindow = Clock.Now - instrumentHeader.State.TradingStatusTimestamp <= NotInSessionInFlightWindow;
        return isWithinWindow ? OrderRejectedReason.NotInSessionInFlight : OrderRejectedReason.NotInSession;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Bitset64 ValidateCreate(in OrderTarget orderTarget, in OrderState orderState)
    {
        Bitset64 orderRejectedReasons = new Bitset64();
        if (orderTarget.OrderHeader.Seq != 1)
        {
            orderRejectedReasons.Set((int)OrderRejectedReason.SeqOutOfOrder);
        }

        // Client side only — see _maxClientOrderId. The server keeps OrderIndexIsBusy and the
        // amend/cancel header checks; a duplicate create cannot reach it anyway (the ring is
        // read-once, Recover() skips the backlog, a restarted client seeds higher generations).
        if (_orderRejectedSource == OrderRejectedSource.Client)
        {
            if (orderTarget.OrderHeader.OrderId <= _maxClientOrderId)
            {
                orderRejectedReasons.Set((int)OrderRejectedReason.ClientOrderIdOutOfOrder);
            }
            else
            {
                _maxClientOrderId = orderTarget.OrderHeader.OrderId;
            }
        }
        if (orderState.OrderStateStatus == OrderStateStatus.Active)
        {
            orderRejectedReasons.Set((int)OrderRejectedReason.OrderIndexIsBusy);
        }
        return orderRejectedReasons;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Bitset64 ValidateOrderHeader(in OrderHeader stateOrderHeader, in OrderHeader targetOrderHeader)
    {
        Bitset64 orderRejectedReasons = new Bitset64();
        if (targetOrderHeader.OrderId.IsAlgoOrder() && stateOrderHeader.OrderId.ClientId != targetOrderHeader.OrderId.ClientId)
        {
            orderRejectedReasons.Set((int)OrderRejectedReason.ClientIdIsWrong);
        }
        if (stateOrderHeader.OrderId != targetOrderHeader.OrderId)
        {
            orderRejectedReasons.Set((int)OrderRejectedReason.ClientOrderIdIsWrong);
        }
        // Why this reason: a manual slot reused for another position, which is another instrument or another strategy's
        if (!stateOrderHeader.OrderId.IsSamePosition(targetOrderHeader.OrderId))
        {
            orderRejectedReasons.Set((int)OrderRejectedReason.InstrumentIdIsWrong);
        }
        return orderRejectedReasons;
    }

    // Aggregates are per LEG (an outright is its own single leg, weight +1). Applies an ORDER-unit
    // magnitude delta (negative = release) to each leg's side of exposure. legSide = orderSide ×
    // sign(weight) — the sign is applied exactly ONCE, here; signing anywhere else squares it away
    // and drives the short aggregate positive (see Spec.md).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ApplyWorstQuantityDelta(OrderId orderId, int orderSideSign, int magnitudeDelta)
    {
        if (magnitudeDelta == 0)
            return;

        ref readonly PositionHeader positionHeader = ref GetRiskPositionHeader(orderId);
        Instrument instrument = _context.GetInstrument(positionHeader.InstrumentId);
        ReadOnlySpan<InstrumentLeg> legs = instrument.Legs;
        for (int legIndex = 0; legIndex < legs.Length; legIndex++)
        {
            ref readonly InstrumentLeg leg = ref legs[legIndex];
            int legSide = orderSideSign * Math.Sign(leg.Weight);
            int legMagnitudeDelta = magnitudeDelta * Math.Abs(leg.Weight);
            // Seq-bumped (single writer: two volatile stores) so Read() sees an untorn row and the TCP mirror ships the change.
            ref SharedArrayEntry<WorkingRisk> workingRiskEntry = ref _workingRisks.GetEntry(GetLegPositionId(in positionHeader, instrument, legIndex));
            ref WorkingRisk workingRisk = ref workingRiskEntry.GetRef();
            workingRiskEntry.AcquireLock();
            workingRisk.WorstWorkingLongQuantity += legSide > 0 ? legMagnitudeDelta : 0;
            workingRisk.WorstWorkingShortQuantity -= legSide < 0 ? legMagnitudeDelta : 0;
            workingRisk.WorstWorkingFills += orderId.IsAlgoOrder() ? legMagnitudeDelta : 0;
            workingRiskEntry.ReleaseLock();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void OnOrderState(in OrderState orderState)
    {
        // Expects the exchange to acknowledge before it trades: a marketable create or amend arrives as Acked,
        // then its fills. The Acked branch releases the old-to-new quantity change, the Done branch releases
        // the rest of what OrderRisk holds. An ack that rides inside a Fill or Done message is not seen here:
        // its quantity stays reserved until Done, which releases exactly what the order holds (see Spec.md
        // "Acceptance before trade").
        if (orderState.OrderStateReason == OrderStateReason.Acked)
        {
            ref OrderRisk orderRisk = ref GetOrderRisk(orderState.OrderHeader.OrderId);
            Side side = orderState.OrderProfile.Side;

            int worstOrderQuantityBefore = orderRisk.GetAbsWorstOrderQuantity();
            orderRisk.Ack(orderState.OrderProfile.Quantity);
            int worstOrderQuantityAfter = orderRisk.GetAbsWorstOrderQuantity();
            int worstOrderQuantityDelta = (worstOrderQuantityAfter - worstOrderQuantityBefore);

            ApplyWorstQuantityDelta(orderState.OrderHeader.OrderId, side == Side.Buy ? 1 : -1, worstOrderQuantityDelta);
        }
        else if (orderState.OrderStateStatus == OrderStateStatus.Done)
        {
            ref OrderRisk orderRisk = ref GetOrderRisk(orderState.OrderHeader.OrderId);
            Side side = orderState.OrderProfile.Side;

            int worstOrderQuantity = orderRisk.GetAbsWorstOrderQuantity();
            int released = worstOrderQuantity - Math.Abs(orderState.QuantityFilled);

            orderRisk = default;

            ApplyWorstQuantityDelta(orderState.OrderHeader.OrderId, side == Side.Buy ? 1 : -1, -released);
        }
    }


    // Every fill moves Position; only an algo order's counts toward the session's fills, and only an outright fill of an order this RiskLayer
    // reserved releases one: a late fill's order released everything when it ended (see Spec.md "A fill after its order ended").
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void OnFill(in Fill fill, bool isReserved = true)
    {
        ref readonly PositionHeader positionHeader = ref GetRiskPositionHeader(fill.OrderHeader.OrderId);
        ref SharedArrayEntry<WorkingRisk> workingRiskEntry = ref _workingRisks.GetEntry(GetRiskPositionId(in positionHeader));
        ref WorkingRisk workingRisk = ref workingRiskEntry.GetRef();
        workingRiskEntry.AcquireLock();
        workingRisk.Position += fill.Quantity;
        workingRisk.FillsThisSession += fill.OrderHeader.OrderId.IsAlgoOrder() ? Math.Abs(fill.Quantity) : 0;
        workingRiskEntry.ReleaseLock();

        // A legged instrument's own fill is accounting only (volume/position view on the spread row); risk lives on the
        // legs, so releasing it here would double-release the legs the leg fills already covered. Risk is an outright concept.
        if (!isReserved || fill.IsLate || _context.GetInstrument(positionHeader.InstrumentId).IsLegged)
            return;

        ApplyWorstQuantityDelta(fill.OrderHeader.OrderId, fill.Sign, -Math.Abs(fill.Quantity));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void OnOrderRejected(in OrderRejected orderRejected, bool isReserved = true)
    {
        // Nothing to release: a target ValidateOrder refused here reserved nothing, and a cancel never does.
        if (!isReserved || orderRejected.OrderTargetAction == OrderTargetAction.Cancel)
            return;

        ref OrderRisk orderRisk = ref GetOrderRisk(orderRejected.OrderHeader.OrderId);
        Side side = orderRejected.OrderProfile.Side;

        int worstOrderQuantityBefore = orderRisk.GetAbsWorstOrderQuantity();
        orderRisk.Reject(orderRejected.OrderProfile.Quantity);
        int worstOrderQuantityAfter = orderRisk.GetAbsWorstOrderQuantity();
        int worstOrderQuantityDelta = worstOrderQuantityAfter - worstOrderQuantityBefore;

        ApplyWorstQuantityDelta(orderRejected.OrderHeader.OrderId, side == Side.Buy ? 1 : -1, worstOrderQuantityDelta);
    }


    // The largest |order quantity| (filled included) this order may carry and still pass one limit: its current worst plus the
    // room left on every leg, the position's, (algo orders only) the session's fills', where every working algo lot on both sides
    // may fill, or a reduce-only switch's, toward a flat position. Past the limit ValidateOrder lets it keep its worst (a cut always
    // passes); isWithinLimit cuts it back to what fits the limit instead, which the server always accepts (see Spec.md).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GetAbsAllowedOrderQuantity(in OrderTarget orderTarget, RiskRoom riskRoom, bool isWithinLimit = false)
    {
        // A Create's row still holds the previous order's values until ValidateOrder resets it.
        int worstOrderQuantity = orderTarget.OrderTargetAction == OrderTargetAction.Create ? 0 : GetOrderRisk(orderTarget.OrderHeader.OrderId).GetAbsWorstOrderQuantity();
        int sign = orderTarget.OrderProfile.Sign;
        long absAllowedOrderQuantity = int.MaxValue;

        ref readonly PositionHeader positionHeader = ref GetRiskPositionHeader(orderTarget.OrderHeader.OrderId);
        Instrument instrument = _context.GetInstrument(positionHeader.InstrumentId);
        ReadOnlySpan<InstrumentLeg> legs = instrument.Legs;
        for (int legIndex = 0; legIndex < legs.Length; legIndex++)
        {
            // legSide = orderSide × sign(weight), as in ApplyWorstQuantityDelta: a buy calendar reserves the back leg SHORT.
            ref readonly InstrumentLeg leg = ref legs[legIndex];
            int legSide = sign * Math.Sign(leg.Weight);
            int legPositionId = GetLegPositionId(in positionHeader, instrument, legIndex);
            ref readonly RiskLimit riskLimit = ref _riskLimits.GetEntry(legPositionId).GetReadonlyRef();
            ref readonly WorkingRisk workingRisk = ref _workingRisks.GetEntry(legPositionId).GetReadonlyRef();
            long room = riskRoom == RiskRoom.Fills ? (long)riskLimit.MaxFillsPerSession - workingRisk.FillsThisSession - workingRisk.WorstWorkingFills
                : riskRoom == RiskRoom.Position ? (legSide > 0 ? (long)riskLimit.MaxPositionQuantity - workingRisk.Position - workingRisk.WorstWorkingLongQuantity
                    : (long)riskLimit.MaxPositionQuantity + workingRisk.Position + workingRisk.WorstWorkingShortQuantity)
                : legSide > 0 ? (long)Math.Max(-workingRisk.Position, 0) - workingRisk.WorstWorkingLongQuantity
                : (long)Math.Max(workingRisk.Position, 0) + workingRisk.WorstWorkingShortQuantity;
            // Past the limit nothing may grow: keep the worst, or within the limit cut by the overshoot rounded up to whole orders.
            int absWeight = Math.Abs(leg.Weight);
            long roomOrderQuantity = room >= 0 ? room / absWeight : isWithinLimit ? -((absWeight - 1 - room) / absWeight) : 0;
            absAllowedOrderQuantity = Math.Min(absAllowedOrderQuantity, worstOrderQuantity + roomOrderQuantity);
        }
        return (int)absAllowedOrderQuantity;
    }

    // ValidateOrder's position, fills and reduce-only checks: what TryAdd would add must fit that room on every leg.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsWithinRiskLimit(in OrderTarget orderTarget, RiskRoom riskRoom)
    {
        return Math.Abs(orderTarget.OrderProfile.Quantity) <= GetAbsAllowedOrderQuantity(in orderTarget, riskRoom);
    }

    // An algo order that may only take its position toward flat. Why the copies differ: a client's room is its strategy's own position,
    // which either switch reduces; the server's is the firm's, which only the master governs (see Spec.md "Algo stop"). Hot path: byte reads.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsReduceOnly(in OrderTarget orderTarget)
    {
        OrderId orderId = orderTarget.OrderHeader.OrderId;
        return orderId.IsAlgoOrder() && (_orderRejectedSource == OrderRejectedSource.Server
            ? GetRiskPositionHeader(orderId).AlgoStatus == AlgoStatus.ReduceOnly
            : _context.IsAlgoReduceOnly(orderId.PositionId));
    }

    // An algo client took a position: its working risk starts from the position it holds, and its fills count starts again at each
    // close of the instrument. A GUI's client holds none. Startup.
    public void OnPosition(Position position)
    {
        // RiskLayer starts from this strategy's own position, every process: the region can outlive one (the GUI maps it).
        int instrumentId = position.Instrument.InstrumentId;
        _context.GetWorkingRisk(instrumentId).Write(new WorkingRisk { Position = _context.GetPositionHeader(instrumentId).GetReadonlyRef().Quantity });
        position.Instrument.TradingStatusUpdateEvent += OnTradingStatusUpdate;
    }

    // An algo client's subscription to each of its instruments' status: as on the server, the close starts its fills count again.
    public void OnTradingStatusUpdate(in TradingStatusUpdate tradingStatusUpdate)
    {
        if (tradingStatusUpdate.TradingStatus.IsClosed())
            OnSessionClosed(tradingStatusUpdate.TickHeader.InstrumentId);
    }

    // The instrument's session closed: its fills count starts again, as message efficiency's day does. The WorkingRisk row's writer only.
    public void OnSessionClosed(int instrumentId)
    {
        int positionId = _context.GetPositionId(instrumentId);
        if (positionId < 0)
            return;   // an instrument only read: no position, no count
        ref SharedArrayEntry<WorkingRisk> workingRiskEntry = ref _workingRisks.GetEntry(positionId);
        workingRiskEntry.AcquireLock();
        workingRiskEntry.GetRef().FillsThisSession = 0;
        workingRiskEntry.ReleaseLock();
    }

    // Whether the exchange takes a create or a replace at these ticks: within its daily limits and, on a client's own algo order, its tick band,
    // whose reference only that client's feed can estimate (see Spec.md "Tick limits"). Hot path: the header's row, already read, and the client's own book.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsWithinTickLimits(in OrderTarget orderTarget, Instrument instrument)
    {
        if (orderTarget.OrderTargetAction is OrderTargetAction.Cancel or OrderTargetAction.Reduce)
            return true;
        int ticks = orderTarget.OrderProfile.Ticks;
        ref readonly InstrumentState instrumentState = ref instrument.Header.State;
        bool isWithinDailyLimits = ticks <= instrumentState.UpperTicksBound && ticks >= instrumentState.LowerTicksBound;
        return isWithinDailyLimits && (_isServer || instrument.IsWithinTickBand(orderTarget.OrderProfile.Sign, ticks));
    }

    // Lowers a create or amend to the largest quantity within the limits, which ValidateOrder accepts here and on the server
    // whatever the server has read since; false when nothing workable fits.
    public bool TryClipToRiskLimit(ref OrderTarget orderTarget)
    {
        OrderId orderId = orderTarget.OrderHeader.OrderId;
        ref readonly PositionHeader positionHeader = ref GetRiskPositionHeader(orderId);
        Instrument instrument = _context.GetInstrument(positionHeader.InstrumentId);
        if (!IsWithinTickLimits(in orderTarget, instrument))
            return false;
        // An amend with 29 targets already in flight would be refused (TooManyActiveTargets): nothing fits until an ack frees one.
        if (orderTarget.OrderTargetAction != OrderTargetAction.Create && GetOrderRisk(orderId).IsFull)
            return false;
        ref readonly OrderState orderState = ref _context.GetOrderState(orderId).GetReadonlyRef();
        int absQuantityFilled = orderTarget.OrderTargetAction != OrderTargetAction.Create && orderState.OrderHeader.OrderId == orderId ? Math.Abs(orderState.QuantityFilled) : 0;

        // Position room, TryAdd's cap, and the per-order limit ValidateOrder applies to the working quantity on each leg.
        long absAllowedOrderQuantity = Math.Min(Math.Min(GetAbsAllowedOrderQuantity(in orderTarget, RiskRoom.Position, isWithinLimit: true), GetAbsAllowedOrderQuantity(in orderTarget, RiskRoom.Fills, isWithinLimit: true)), OrderRisk.MaxOrderQuantity);
        if (IsReduceOnly(in orderTarget))
            absAllowedOrderQuantity = Math.Min(absAllowedOrderQuantity, GetAbsAllowedOrderQuantity(in orderTarget, RiskRoom.Reduce, isWithinLimit: true));
        ReadOnlySpan<InstrumentLeg> legs = instrument.Legs;
        for (int legIndex = 0; legIndex < legs.Length; legIndex++)
            absAllowedOrderQuantity = Math.Min(absAllowedOrderQuantity, absQuantityFilled + (long)_riskLimits.GetEntry(GetLegPositionId(in positionHeader, instrument, legIndex)).GetReadonlyRef().MaxOrderQuantity / Math.Abs(legs[legIndex].Weight));

        // Nothing left to work: an amend down to the filled quantity would be a cancel.
        if (absAllowedOrderQuantity <= absQuantityFilled)
            return false;
        if (Math.Abs(orderTarget.OrderProfile.Quantity) > absAllowedOrderQuantity)
            orderTarget.OrderProfile.Quantity = orderTarget.OrderProfile.Sign * (int)absAllowedOrderQuantity;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ValidateOrder(in OrderTarget orderTarget, out Bitset64 orderRejectedReasons)
    {
        orderRejectedReasons = new Bitset64();
        try
        {

            // 1. The order's rows
            OrderId orderId = orderTarget.OrderHeader.OrderId;
            ref readonly OrderTarget existingTarget = ref _context.GetOrderTarget(orderId).GetReadonlyRef();
            ref readonly OrderState orderState = ref _context.GetOrderState(orderId).GetReadonlyRef();


            // 3. Validate Creation Logic
            if (orderTarget.OrderTargetAction == OrderTargetAction.Create) // check slot is vacant
            {
                if (!(orderRejectedReasons = ValidatePosition(orderId, orderTarget.Venue)).IsEmpty)
                {
                    return false;
                }

                if (!(orderRejectedReasons = ValidateCreate(in orderTarget, in orderState)).IsEmpty)
                {
                    return false;
                }
            }
            else
            {

                bool isReduceOrReplace = orderTarget.OrderTargetAction == OrderTargetAction.Replace || orderTarget.OrderTargetAction == OrderTargetAction.Reduce;

                if (_orderRejectedSource == OrderRejectedSource.Server)
                {
                    if (!(orderRejectedReasons = ValidateOrderHeader(in orderState.OrderHeader, in orderTarget.OrderHeader)).IsEmpty)
                    {
                        return false;
                    }

                    if (orderState.OrderStateStatus == OrderStateStatus.Done)
                        orderRejectedReasons.Set((int)OrderRejectedReason.StateIsDone);

                    if (isReduceOrReplace && orderState.OrderHeader.Seq + 1 == orderTarget.OrderHeader.Seq && orderState.OrderProfile == orderTarget.OrderProfile)
                        orderRejectedReasons.Set((int)OrderRejectedReason.TargetIsActive);

                    if (existingTarget.OrderHeader.Seq > orderTarget.OrderHeader.Seq)
                        orderRejectedReasons.Set((int)OrderRejectedReason.TargetIsStale);

                    if (isReduceOrReplace && orderState.OrderProfile.Side != orderTarget.OrderProfile.Side)
                        orderRejectedReasons.Set((int)OrderRejectedReason.SideNotValid);
                }

                if (_orderRejectedSource == OrderRejectedSource.Client)
                {

                    if (!(orderRejectedReasons = ValidateOrderHeader(in existingTarget.OrderHeader, in orderTarget.OrderHeader)).IsEmpty)
                    {
                        return false;
                    }

                    if (orderState.OrderHeader.OrderId == orderTarget.OrderHeader.OrderId) //state == target ??
                    {
                        if (orderState.OrderStateStatus == OrderStateStatus.Done)
                            orderRejectedReasons.Set((int)OrderRejectedReason.StateIsDone);
                        if (isReduceOrReplace && existingTarget.OrderTargetStatus == OrderStateStatus.Done && orderState.OrderProfile == orderTarget.OrderProfile)
                            orderRejectedReasons.Set((int)OrderRejectedReason.TargetIsActive);
                    }   

                    if (existingTarget.OrderHeader.Seq >= orderTarget.OrderHeader.Seq)
                        orderRejectedReasons.Set((int)OrderRejectedReason.SeqOutOfOrder);

                    if (existingTarget.OrderTargetStatus == OrderStateStatus.Active) // existingTarget == newTarget ??
                    {
                        if (isReduceOrReplace && existingTarget.OrderProfile == orderTarget.OrderProfile)
                            orderRejectedReasons.Set((int)OrderRejectedReason.TargetIsActive);
                        
                        bool existingTargetWillCancel = existingTarget.OrderHeader.OrderId == orderState.OrderHeader.OrderId && existingTarget.OrderProfile.Sign * (existingTarget.OrderProfile.Quantity - orderState.QuantityFilled) <= 0;
                        if (existingTarget.OrderTargetAction == OrderTargetAction.Cancel || existingTargetWillCancel)
                            orderRejectedReasons.Set((int)OrderRejectedReason.CancelIsActive);
                    }

                    if (isReduceOrReplace && existingTarget.OrderProfile.Side != orderTarget.OrderProfile.Side)
                        orderRejectedReasons.Set((int)OrderRejectedReason.SideNotValid);
                }   
            }

            // Why both switches: the strategy's own, and the server's master for the instrument (see Spec.md "Algo stop")
            bool isCancel = orderTarget.OrderTargetAction == OrderTargetAction.Cancel;
            if (!isCancel && orderId.IsAlgoOrder() && !_context.CanAlgoTrade(orderId.PositionId))
            {
                orderRejectedReasons.Set((int)OrderRejectedReason.AlgoIsStopped);
                return false;
            }

            // The client checks only its own algo orders: a manual order's position sits on another strategy's row.
            if (_orderRejectedSource == OrderRejectedSource.Client && !orderId.IsAlgoOrder())
                return orderRejectedReasons.IsEmpty;

            if (!orderRejectedReasons.IsEmpty)
                return false;

            ref readonly PositionHeader positionHeader = ref GetRiskPositionHeader(orderId);
            Instrument instrument = _context.GetInstrument(positionHeader.InstrumentId);

            if (!IsWithinTickLimits(in orderTarget, instrument))
            {
                orderRejectedReasons.Set((int)OrderRejectedReason.OutsideTickLimits);
                return false;
            }

            if (_orderRejectedSource == OrderRejectedSource.Server)
            {
                ref RollingRateLimit rollingRateLimit = ref _context.GetRateLimit(instrument.Header.State.CoreGroupId).GetRef();

                // A cancel, or a reduce that really is one against the order's current state, is counted but never refused:
                // both only take risk off. A reduce that can't be verified (one behind an unacked replace) is throttled like any amend.
                bool isReduce = orderTarget.OrderTargetAction == OrderTargetAction.Reduce && orderTarget.OrderProfile.IsReduceOf(in orderState.OrderProfile);
                if (isCancel || isReduce)
                {
                    rollingRateLimit.SendOrder(Clock.Now);
                }
                else if (!rollingRateLimit.TrySendOrder(Clock.Now))
                {
                    orderRejectedReasons.Set((int)OrderRejectedReason.TooManyOrdersPerSecond);
                    return false;
                }
            }
            
            // 10. RISK LIMITS
            // Only check risk on New or Amend (increasing size)
            if (!isCancel)
            {
                int quantityFilled = orderState.OrderHeader.OrderId == orderTarget.OrderHeader.OrderId ? orderState.QuantityFilled : 0;
                int workingQuantity = orderTarget.OrderProfile.Quantity - quantityFilled;

                // Why first: a reduce-only refusal is discarded, so an order the switch stops never stops its algo for another reason
                if (IsReduceOnly(in orderTarget) && !IsWithinRiskLimit(in orderTarget, RiskRoom.Reduce))
                {
                    orderRejectedReasons.Set((int)OrderRejectedReason.PositionNotReduced);
                    return false;
                }

                // Max order quantity per leg, in LEG units — before TryAdd, so rejects need no back-out.
                ReadOnlySpan<InstrumentLeg> legs = instrument.Legs;
                for (int legIndex = 0; legIndex < legs.Length; legIndex++)
                {
                    if (Math.Abs(workingQuantity * legs[legIndex].Weight) > _riskLimits.GetEntry(GetLegPositionId(in positionHeader, instrument, legIndex)).GetReadonlyRef().MaxOrderQuantity)
                    {
                        orderRejectedReasons.Set((int)OrderRejectedReason.QuantityExceedsRiskLimit);
                        return false;
                    }
                }

                // Phase 1 — pure: check every leg, write nothing.
                if (!IsWithinRiskLimit(in orderTarget, RiskRoom.Position))
                {
                    orderRejectedReasons.Set((int)OrderRejectedReason.PositionExceedsRiskLimit);
                    return false;
                }
                // Why algo only: a manual order is how an operator exits an algo that used up the fills, so it must never be refused for them
                if (orderTarget.OrderHeader.OrderId.IsAlgoOrder() && !IsWithinRiskLimit(in orderTarget, RiskRoom.Fills))
                {
                    orderRejectedReasons.Set((int)OrderRejectedReason.TooManyFillsPerSession);
                    return false;
                }

                ref OrderRisk orderRisk = ref GetOrderRisk(orderTarget.OrderHeader.OrderId);

                // Why: a slot's row may still hold the slot's previous order's: a Create always starts it empty
                if (orderTarget.OrderTargetAction == OrderTargetAction.Create)
                    orderRisk = new OrderRisk();

                // Phase 2 — commit through the same arithmetic the release hooks use. Single-writer:
                // nothing can change between the phases, so check-then-apply is atomic by ownership.
                int worstOrderQuantityBefore = orderRisk.GetAbsWorstOrderQuantity();
                if (!orderRisk.TryAdd(orderTarget.OrderProfile.Quantity, out OrderRejectedReason reason))
                {
                    orderRejectedReasons.Set((int)reason);
                    return false;
                }
                int worstMagnitudeDelta = orderRisk.GetAbsWorstOrderQuantity() - worstOrderQuantityBefore;
                ApplyWorstQuantityDelta(orderTarget.OrderHeader.OrderId, orderTarget.OrderProfile.Sign, worstMagnitudeDelta);
            }
        }
        catch(Exception ex)
        {
            orderRejectedReasons.Set((int)OrderRejectedReason.ExceptionThrownByRiskLayer);
            Console.WriteLine($"Exception in RiskLayer: {ex}");
        }

        return orderRejectedReasons.IsEmpty;

    }
}
//END_FILE HFT/Provider/RiskLayer.cs
