using Data;
using Execution;
using Socket;
using System;
using System.Runtime.CompilerServices;
using System.Threading;
using Tools;

namespace Provider;

[RegisterJson]
public record struct ActiveTarget(ulong ClientOrderId, int QuantityAhead, int QuantityBehind, int QuantityFilled, int Seq, Target Target)
{
    public override string ToString()
    {
        return Json.SerializeToLine(this);
    }
}

[RegisterJson]
public struct Profit(Timestamp timestamp, double total, double floating, double realized, int quantity, double avgPrice, double midPrice)
{
    public Timestamp Timestamp = timestamp;
    public double Total = total;
    public double Floating = floating;
    public double Realized = realized;
    public int Quantity = quantity;
    public double AvgPrice = avgPrice;
    public double MidPrice = midPrice;

    public override string ToString()
    {
        return Json.SerializeToLine(this);
    }
}



public sealed class Position
{
    public AlgoStatus AlgoStatus => _headerEntry.GetReadonlyRef().AlgoStatus;

    // True while this strategy's algo may trade the position: neither its own switch nor the server's master is Stopped. Hot path: two
    // byte reads. The server's own position has no algo: its switch is the master itself.
    public bool CanAlgoTrade => _positionOrderId.IsServerPosition ? AlgoStatus != AlgoStatus.Stopped : _context.CanAlgoTrade(PositionId);

    public Instrument Instrument { get; }

    // A StrategyPositionId; the server's own positions' is a ServerPositionId (see Spec.md "Two pools of positions").
    public int PositionId => _positionOrderId.PositionId;

    // How many working orders it may have at once: fixed for the week when the strategy first asked for the position (Client.GetPosition); 0 until then.
    public int OrderRowCount => _headerEntry.GetReadonlyRef().OrderRowCount;

    public const string s_profitSeriesName = "Profit";       // a book's profit series; a root's and a contract's put their own name after it
    public const string s_positionSeriesName = "Position";   // a root's and a contract's quantity series, followed by its name
    public string ProfitSeriesName => $"{s_profitSeriesName} {Instrument.ShortSymbol}";       // its profit series, "Profit ES Dec26": its equity curve
    public string PositionSeriesName => $"{s_positionSeriesName} {Instrument.ShortSymbol}";   // its quantity series, "Position ES Dec26"

    // Direct access to the specific header entry for this position
    private readonly SharedArrayEntry<PositionHeader> _headerEntry;
    public ref readonly SharedArrayEntry<PositionHeader> PositionHeader => ref _headerEntry;


    public Profit Profit
    {
        get
        {
            unsafe
            {
                // Access the header directly from the shared memory entry
                if (_headerEntry.IsEmpty())
                    return new Profit(Clock.Now, double.NaN, double.NaN, 0, 0, double.NaN, double.NaN);

                PositionHeader positionHeader = _headerEntry.Read();

                // No quote (the instrument is not Open, or a side is empty) marks at NaN, which GetProfit turns into 0 for a flat row: nothing to revalue.
                double midPrice = _context.TryGetQuote(Instrument.InstrumentId, out Quote quote) ? quote.MidPrice : double.NaN;
                double floating = Instrument.GetProfit(positionHeader.AvgPrice, midPrice, positionHeader.Quantity);
                return new Profit(Clock.Now, floating + positionHeader.RealizedProfit, floating, positionHeader.RealizedProfit, positionHeader.Quantity, positionHeader.AvgPrice, midPrice);
            }
        }
    }

    // Profit marked at the tightest quote there is, through the spreads too, where Profit marks at the instrument's own book: a far month's can
    // be empty while its spreads trade (see Spec.md "Implied quote"). What the profit series and the GUI show. Cold path: it reads every linked
    // book. Why for a flat position too: the first pass then builds every network, none in the middle of trading.
    public Profit ImpliedProfit
    {
        get
        {
            Profit profit = Profit;
            if (!_context.TryGetImpliedQuote(Instrument.InstrumentId, out ImpliedQuote impliedQuote))
                return profit;
            double floating = Instrument.GetProfit(profit.AvgPrice, impliedQuote.MidPrice, profit.Quantity);
            return profit with { Total = floating + profit.Realized, Floating = floating, MidPrice = impliedQuote.MidPrice };
        }
    }

    public event PositionHeaderHandler? PositionChanged;
    private PositionHeader _lastPositionHeader;

    // Phase 1 of a ReadSocket pass, per message: keep the latest header, raise nothing (see Spec.md).
    public void ApplyPositionHeader(in PositionHeader positionHeader)
    {
        _lastPositionHeader = positionHeader;
    }

    // Phase 2, once per pass.
    public void RaiseChanged()
    {
        PositionChanged?.Invoke(in _lastPositionHeader);
    }

    public event RefAction<Fill>? Fill;
    public void OnFill(in Fill fill)
    {
        Fill?.Invoke(in fill);
    }

    // A Create needs one of the position's order slots; a slot frees only on its order's Done (a Create refused here never keeps one).
    public bool HasFreeOrderSlot => (uint)_algoState.IsOrderActive.LowestClear < (uint)OrderRowCount;

    // Makes the order's id one of this position's: its lowest free slot, with a new generation; false when all are in use. Hot path,
    // strategy thread: no allocation.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryAllocateOrderId(ref OrderId orderId)
    {
        orderId = _positionOrderId;   // Why: an id copied from another strategy's order would stop that strategy when refused (see Spec.md "Order ids")
        if (!OrderIdAllocator.TryAllocate(ref _algoState.IsOrderActive, OrderRowCount, ref orderId))
            return false;
        _ackedSeqs[orderId.LocalArrayIndex] = 0;
        return true;
    }

    // The Create went out: the widget sees the order from here, before the server has answered it. Why in place, not a row write: one
    // aligned 8-byte store, never seen torn (see Spec.md "Algo behaviours").
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void OnOrderActive() => _algoStateEntry.GetRef().IsOrderActive = _algoState.IsOrderActive;

    // The order ended, or its Create was refused here: its slot is free.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void OnOrderDone(int localArrayIndex)
    {
        _algoState.IsOrderActive.Clear(localArrayIndex);
        _algoStateEntry.GetRef().IsOrderActive = _algoState.IsOrderActive;
    }

    // Whether the RiskLayer has yet to apply this state: a Done of a slot still in use, or an ack past the last one applied. An echo
    // repeats a Done or an ack this client already saw. A late fill sends a second Done with more filled, which must not be applied: the
    // first one freed the slot, so it is not (see Spec.md "A fill after its order ended").
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool IsRiskEvent(in OrderState orderState)
    {
        int localArrayIndex = orderState.OrderHeader.OrderId.LocalArrayIndex;
        if (!_algoState.IsOrderActive[localArrayIndex])
            return false;
        if (orderState.OrderStateReason == OrderStateReason.Acked && orderState.OrderHeader.Seq > _ackedSeqs[localArrayIndex])
        {
            _ackedSeqs[localArrayIndex] = orderState.OrderHeader.Seq;
            return true;
        }
        return orderState.OrderStateStatus == OrderStateStatus.Done;
    }

    // Turns one behaviour on or off for one reason, and publishes the row when that changed it; returns isActive, so a rule reads as
    // one if (see Spec.md "Algo behaviours"). Hot path: a bit compare; on a change a Clock.Now and a row write. No allocation.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool SetBehaviour(AlgoBehaviour algoBehaviour, AlgoBehaviourReason algoBehaviourReason, bool isActive)
    {
        // Step 1: nothing to do when the reason already reads so
        ref Bitset32 reasons = ref _algoState.ReasonsByBehaviour[(int)algoBehaviour];
        if (reasons[(int)algoBehaviourReason] == isActive)
            return isActive;

        // Step 2: record the change and publish it for the AlgoWidget
        reasons[(int)algoBehaviourReason] = isActive;
        _algoState.Timestamp = Clock.Now;
        _algoStateEntry.Write(in _algoState);
        return isActive;
    }

    // True while any reason holds this behaviour on. Hot path: one compare.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsBehaviourActive(AlgoBehaviour algoBehaviour) => !_algoState.ReasonsByBehaviour[(int)algoBehaviour].IsEmpty;

    // A template order id naming one of the position's order slots: IsOrderActive holds slots, and Context.GetOrderState and
    // GetOrderTarget take ids. Its generation is 0, so it equals no order's id.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public OrderId GetOrderId(int localArrayIndex) => _positionOrderId with { LocalArrayIndex = localArrayIndex };

    // The template a Create of this strategy's algo starts from: the position and its strategy.
    public OrderId NewOrderId() => _positionOrderId;

    public Bitset64 IsOrderActive => _algoState.IsOrderActive;
    private readonly SharedArrayEntry<AlgoState> _algoStateEntry;   // its algo's row; none for the server's own positions, which never take an order
    private AlgoState _algoState = new();                            // this process's copy of that row; only the strategy thread writes it
    private readonly int[] _ackedSeqs = new int[OrderIdAllocator.MaxOrdersPerPosition];   // per order slot: the last seq whose ack the RiskLayer applied
    private readonly Context _context;
    private readonly OrderId _positionOrderId;                       // a template: the position, sent by its strategy

    public Position(Instrument instrument, Context context, OrderId positionOrderId)
    {
        Instrument = instrument;
        _context = context;
        _positionOrderId = positionOrderId;
        _headerEntry = context.GetPositionHeader(positionOrderId);
        if (context is ClientContext clientContext)
        {
            _positionOrderId.ClientId = clientContext.ClientId;
            _algoStateEntry = clientContext.GetAlgoState(PositionId);
        }
    }


    private Quote _reconciledQuote;           // the last quote from a book that showed all our orders' latest states
    private bool _isReconciledQuoteValid;     // false until the first such quote, and again at every close

    // Our quote with our own resting orders taken out of the book; while the book and our order states describe different
    // moments it holds the last quote they agreed on (see Spec.md). False while the instrument is not open or a side is empty.
    [SkipLocalsInit]
    public bool TryGetQuote(out Quote quote)
    {
        using Latency latency = new Latency(CallId.PositionTryGetQuote);

        // Step 1: no quote while the instrument is not open, and none held across a close
        ref readonly MarketByPrice64 marketByPrice = ref Instrument.MarketByPrice;
        if (Instrument.Header.State.TradingStatus != TradingStatus.Open)
        {
            _isReconciledQuoteValid = false;
            quote = default;
            return false;
        }

        // Step 2: our resting levels per side, while the book shows every order's latest state
        bool isBookCaughtUp = true;
        Bitset64 isOrderActive = _algoState.IsOrderActive;
        StackList<Level> userBids = new StackList<Level>(stackalloc Level[isOrderActive.Count]);
        StackList<Level> userAsks = new StackList<Level>(stackalloc Level[isOrderActive.Count]);
        while (isBookCaughtUp && !isOrderActive.IsEmpty)
        {
            int localOrderIndex = isOrderActive.LowestSet;
            isOrderActive.Clear(localOrderIndex);
            isBookCaughtUp = TryGetActiveLevel(localOrderIndex, marketByPrice.ExchangeTimestamp, out Side side, out Level level);
            if (level.Quantity == 0)
                continue;
            if (side == Side.Buy)
                userBids.Add(level);
            else
                userAsks.Add(level);
        }

        // Step 3: a caught-up book gives a fresh quote; otherwise hold the last one
        if (isBookCaughtUp)
        {
            bool hasBestBid = marketByPrice.Bids.TryGetBestLevelExcluding(userBids.AsSpan(), out Level bestBid);
            bool hasBestAsk = marketByPrice.Asks.TryGetBestLevelExcluding(userAsks.AsSpan(), out Level bestAsk);
            _isReconciledQuoteValid = hasBestBid && hasBestAsk;
            _reconciledQuote = _isReconciledQuoteValid ? new Quote(bestBid, bestAsk, Instrument.TickSize) : default;
        }
        quote = _reconciledQuote;
        return _isReconciledQuoteValid;
    }

    // One order's resting level as the book shows it (quantity 0 when it rests nowhere: an IOC or a Done order); false while
    // the exchange has not answered its latest target or the book has not caught up with its state.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryGetActiveLevel(int localOrderIndex, Timestamp bookExchangeTimestamp, out Side side, out Level level)
    {
        // Step 1: an IOC never rests
        OrderId orderId = GetOrderId(localOrderIndex);
        ref readonly OrderTarget target = ref _context.GetOrderTarget(orderId).GetReadonlyRef();
        side = target.OrderProfile.Side;
        level = default;
        if (target.TimeInForce == TimeInForce.ImmediateOrCancel)
            return true;

        // Step 2: read the state under its seqlock and compare its exchange time with the book's
        SharedArrayEntry<OrderState> stateEntry = _context.GetOrderState(orderId);
        ref readonly OrderState state = ref stateEntry.GetReadonlyRef();
        while (true)
        {
            ulong seq0 = stateEntry.GetSeq();
            if (Protocol.IsWriteInProgress(seq0))
            {
                X86BaseWrapper.Pause();
                continue;
            }
            bool isStateInBook = target.IsConfirmedBy(in state) && state.OrderHeader.ExchangeTimestamp <= bookExchangeTimestamp;
            bool isDone = state.OrderStateStatus == OrderStateStatus.Done;
            level = isDone ? default : new Level(state.OrderProfile.Ticks, Math.Abs(state.WorkingQuantity));
            if (seq0 == stateEntry.GetSeq())
                return isStateInBook;
        }
    }

    public ActiveTargetsEnumerable ActiveTargets
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get { return new ActiveTargetsEnumerable(this); }
    }

    // --- Nested types ---

    public readonly struct ActiveTargetsEnumerable
    {
        private readonly Position _position;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ActiveTargetsEnumerable(Position position)
        {
            _position = position;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ActiveTargetsEnumerator GetEnumerator()
        {
            return new ActiveTargetsEnumerator(_position);
        }
    }

    public ref struct ActiveTargetsEnumerator
    {
        private Bitset64 _isOrderActive;
        private Context _context;
        private ActiveTarget _current;
        private Position _position;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ActiveTargetsEnumerator(Position position)
        {
            // We can access private members of Position because we are a nested type
            _position = position;
            _context = position._context;
            _isOrderActive = position._algoState.IsOrderActive;
            _current = default;
        }

        public readonly ActiveTarget Current
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get { return _current; }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext()
        {
            //using Latency latency = new Latency(CallId.PositionGetActiveTargets);
        NextOrder:
            while (!_isOrderActive.IsEmpty)
            {
                int localOrderIndex = _isOrderActive.LowestSet;
                _isOrderActive.Clear(localOrderIndex);

                OrderId orderId = _position.GetOrderId(localOrderIndex);
                SharedArrayEntry<OrderState> stateEntry = _context.GetOrderState(orderId);

                // 1. Get Reference (Zero-Copy)
                ref readonly OrderState state = ref stateEntry.GetReadonlyRef();
                ref readonly OrderTarget target = ref _context.GetOrderTarget(orderId).GetReadonlyRef();

                // An IOC never rests, so it is never an active target; it stays reserved in the client's WorkingRisk until its Done.
                if (target.TimeInForce == TimeInForce.ImmediateOrCancel)
                    goto NextOrder;

                ulong seq0, seq1 = 0;
                while(true)
                {
                    seq0 = stateEntry.GetSeq();
                    if (Protocol.IsWriteInProgress(seq0))
                    {
                        X86BaseWrapper.Pause();
                        continue;
                    }

                    // if last target is rejected we assume OrderState is truth
                    bool targetRejected = target.OrderTargetStatus == OrderStateStatus.Done;

                    // might be false if New not set yet by server, OrderTargetAction.Create must be inflight
                    bool isSameOrder = state.OrderHeader.OrderId == target.OrderHeader.OrderId;

                    // Until the server reads the Create, the state row still holds the slot's previous order: its fills are not ours.
                    int quantityFilled = isSameOrder ? state.QuantityFilled : 0;

                    bool targetIsCancel = !targetRejected && (target.OrderTargetAction == OrderTargetAction.Cancel || target.OrderProfile.Sign * (target.OrderProfile.Quantity - quantityFilled) <= 0);

                    bool stateIsTruth = target.IsConfirmedBy(in state);

                    // Done once the state says so, or as soon as a cancel is sent, even before the server has read the Create.
                    bool isOrderDone = (isSameOrder && state.OrderStateStatus == OrderStateStatus.Done) || targetIsCancel;

                    if (isOrderDone)
                    {
                        seq1 = stateEntry.GetSeq();
                        if (seq0 != seq1)
                            continue; // Retry inner loop if torn read
                        // A cancel-pending order stays reserved in the client's WorkingRisk until its Done (see Spec.md).
                        goto NextOrder;
                    }

                    // An in-flight reduce keeps the order's place in the queue; a new price or more size does not.
                    bool reduceOnly = !targetRejected && isSameOrder && target.OrderTargetAction == OrderTargetAction.Reduce && target.OrderHeader.Seq == state.OrderHeader.Seq + 1;

                    OrderProfile orderProfile = stateIsTruth ? state.OrderProfile : target.OrderProfile;
                    int quantityAhead;
                    int quantityBehind;
                    if (stateIsTruth || reduceOnly)
                    {
                        long queuePosition = Unsafe.As<int, long>(ref Unsafe.AsRef(in state.QuantityAhead));   // one load: Server.OnQuantityAhead writes the pair with one store
                        quantityAhead = (int)queuePosition;
                        quantityBehind = (int)(queuePosition >> 32);
                    }
                    else
                    {
                        // Unconfirmed: it joins behind everything resting at its price, as Server's InFlight seed assumes.
                        ref readonly MarketByPrice64 mbp64 = ref _position.Instrument.MarketByPrice;
                        quantityAhead = orderProfile.Side == Side.Buy ? mbp64.Bids.GetQuantity(orderProfile.Ticks) : mbp64.Asks.GetQuantity(orderProfile.Ticks);
                        quantityBehind = 0;
                    }
                    seq1 = stateEntry.GetSeq();

                    int workingQuantity = orderProfile.Quantity - quantityFilled;
                    _current = new ActiveTarget(target.OrderHeader.OrderId, quantityAhead, quantityBehind, quantityFilled, target.OrderHeader.Seq, new Target(orderProfile.Ticks, workingQuantity, target.TimeInForce));

                    if (seq0 == seq1)
                        break;
                }

                return true;
            }

            return false;
        }
    }
}
