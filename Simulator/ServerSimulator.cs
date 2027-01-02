using Calendar;
using Data;
using Provider;
using Socket;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Tools;
using Execution;
using System.Buffers;
using ZstdSharp.Unsafe;
using System.IO;
using System.Threading;
using System.IO.Enumeration;
using System;
using System.Collections.Generic;

namespace Simulator;

public delegate void QuoteHandler(in Quote quote);

public class InstrumentSimulator
{
    public ExchangeSimulator ExchangeSimulator { get; }
    protected OrderManager Buys { get; }
    protected OrderManager Sells { get; }

    public InstrumentDetails InstrumentDetails { get; }
    private readonly Instrument _instrument;   // the server's instrument: its header's TickSize is the grid in force, moved by a TickSize generic tick

    // The price grid in force now, from the instrument header, not the catalog's listing value (see Spec.md "No schedule")
    public double TickSize => _instrument.TickSize;

    // The one status every fill and every target is judged by. The exchange's recorded status once the contract's .GenericTick
    // history has spoken; for a contract with none (a data source without status), the exchange's SessionManager in ServerSimulator,
    // refined by the book (Auction while crossed in session). Unknown until the first.
    public TradingStatus TradingStatus => _tradingStatusUpdate.TradingStatus;
    private TradingStatusUpdate _tradingStatusUpdate;   // the exchange's last status, all its fields; TradingStatus Unknown until the first
    private TradingStatus _sessionTradingStatus = TradingStatus.Unknown;   // Open or Closed from the exchange's session hours; Unknown until the first
    private bool _hasRecordedTradingStatus;   // true from the first recorded status tick: the schedule and the crossed-book guess stop setting the status


    public int _bidMask = 0;
    public int _askMask = 0;
    private MarketByPrice64 _marketByPrice64 = new MarketByPrice64();
    private readonly RecordedMarket _recordedMarket;   // the market as the MBO files tell it, without our orders; throws where they are broken (see Spec.md "Broken tick data")
    private readonly ArrayList<Level> _changedBids = new ArrayList<Level>(64);   // the levels the recorded message wrote, last total per price; one message at a time
    private readonly ArrayList<Level> _changedAsks = new ArrayList<Level>(64);
    private Timestamp _exchangeEventTimestamp;   // the exchange time of the recorded event being applied: every message with it is one aggressor's doing
    private int _exchangeEventBestBidTicks, _exchangeEventBestAskTicks;   // the recorded best just before that event; int.MinValue and int.MaxValue for an empty side
    private readonly ArrayList<Level> _printedBids = new ArrayList<Level>(8);   // lots an exchange event's recorded prints took at each bid price that the recording's book has not told of yet
    private readonly ArrayList<Level> _printedAsks = new ArrayList<Level>(8);   // the same at each ask price
    private Timestamp _printedExchangeTimestamp;   // the exchange event they belong to
    private readonly ArrayList<Level> _tradeLevels = new ArrayList<Level>(SideByPrice64.Capacity);   // the trade being matched: the lots at each price, one level per price
    private readonly ArrayList<int> _tradedBidTicks = new ArrayList<int>(8);   // bid prices named by the trades published since the last book message: that message states each of them
    private readonly ArrayList<int> _tradedAskTicks = new ArrayList<int>(8);   // the same for asks
    public ref MarketByPrice64 MarketByPrice64 => ref _marketByPrice64;
    internal MatchRuleState? MatchRuleState { get; private set; }   // set when this contract fills by its own CME match rule; null = FIFO (see Spec.md "Pro rata matching")
    internal Timestamp ExchangeEventTimestamp => _exchangeEventTimestamp;
    private int? _repricedFromTicks;   // the price a replaced order is leaving, while it is re-entered: TOP takes a better one than that

    public Quote GetQuote()
    {
        if (_marketByPrice64.BidsCount < 0 || _marketByPrice64.AsksCount < 0)
            throw new InvalidOperationException("Invalid market state: negative bid or ask count.");
        Quote quote = new(_marketByPrice64.BestBid, _marketByPrice64.BestAsk, TickSize);
        return quote;
    }

    // Ahead-blob seeding: full-depth totals when MBO data drives this instrument (the side has levels), the windowed book otherwise
    internal int GetMarketQuantity(Side side, int ticks)
    {
        if (_recordedMarket.HasLevels(side))
            return _recordedMarket.GetQuantity(side, ticks);
        return side == Side.Buy ? _marketByPrice64.GetBidQuantity(ticks) : _marketByPrice64.GetAskQuantity(ticks);
    }

    public int InstrumentId { get; }

    public InstrumentSimulator(ExchangeSimulator exchangeSimulator, InstrumentDetails instrumentDetails, int instrumentId)
    {
        ExchangeSimulator = exchangeSimulator;
        InstrumentDetails = instrumentDetails;
        InstrumentId = instrumentId;
        _instrument = exchangeSimulator.ServerSimulator.ServerContext.GetInstrument(instrumentId);
        _recordedMarket = new RecordedMarket(instrumentDetails.Symbology.Symbol);
        _minClientOrderId = new ulong[ExchangeSimulator.ServerSimulator.ServerHeader.ClientIds.Length];
        Buys = new OrderManager(this, Side.Buy);
        Sells = new OrderManager(this, Side.Sell);
    }

    /// Settles, before this contract's first recorded message, how its trades are shared among the orders at a price: always by its catalog's match
    /// rule (see Spec.md "Pro rata matching"). Throws when it cannot fill by it: FIFO instead would give wrong fills that nobody sees.
    public void StartMatchRule(bool hasMarketByOrder)
    {
        // Step 1: a rule it cannot fill by stops the run
        string symbol = InstrumentDetails.Symbol;
        MatchRule catalogMatchRule = InstrumentDetails.MatchRule;
        if (MatchRules.GetNotImplemented(in catalogMatchRule, InstrumentDetails.Definition.InstrumentType, hasMarketByOrder) is string reason)
            throw new NotImplementedException($"InstrumentSimulator.StartMatchRule: {symbol}: MatchType {catalogMatchRule.MatchType}: {reason}; correct its instrument details or its tick history, or leave the contract out");

        // Step 2: a FIFO contract needs no more than its queues
        MatchRule matchRule = MatchRules.GetEffective(catalogMatchRule);
        MatchRuleState = MatchRules.IsFifo(in matchRule) ? null : new MatchRuleState(matchRule);

        // Step 3: the run says what is not plain FIFO, and what it had to assume
        string assumed = MatchRules.HasStandardSettings(in catalogMatchRule) ? " (the standard settings: its instrument details have none)" : "";
        if (MatchRuleState != null)
            Console.WriteLine($"ExchangeSimulator: {symbol} fills by {MatchRules.Describe(in matchRule)}{assumed}");
        else if (matchRule.MatchType == Data.MatchType.Unknown)
            Console.WriteLine($"ExchangeSimulator: {symbol} fills FIFO: its instrument details have no match rule");
    }

    // The exchange's own state changes at once; the server hears it after the exchange-to-NIC latency.
    private void OnTradingStatus(ref TradingStatusUpdate tradingStatusUpdate)
    {
        bool isClosing = tradingStatusUpdate.TradingStatus.IsClosed() && !TradingStatus.IsClosed();
        _tradingStatusUpdate = tradingStatusUpdate;
        if (isClosing)
        {
            CancelAllOrders();
            Buys.Clear();
            Sells.Clear();
            _bidMask = 0;
            _askMask = 0;
            _minMaskBid = int.MaxValue;
            _maxMaskAsk = int.MinValue;
            MatchRuleState?.ClearTopOrders();
        }
        ExchangeSimulator.ServerSimulator.FromExchangeToNicToClient_Tick(ref Unsafe.As<TradingStatusUpdate, Tick>(ref tradingStatusUpdate));
    }

    // The exchange's own announced status, replayed from a .GenericTick tick history: from its first tick it alone sets the status (see spec.txt).
    public void OnRecordedTradingStatus(ref TradingStatusUpdate tradingStatusUpdate)
    {
        _hasRecordedTradingStatus = true;
        _recordedMarket.OnTradingStatus(in tradingStatusUpdate);
        // Why the check: each day restates the status in effect at 00:00 UTC, which is usually no change
        if (!tradingStatusUpdate.IsSameStatus(in _tradingStatusUpdate))
            OnTradingStatus(ref tradingStatusUpdate);
    }

    // For a contract with no recorded status (a data source without one): the session's hours set the status, and in session a
    // crossed book is taken as the pre-open auction (see spec.txt).
    public void OnSessionChanged(Timestamp timestamp, TradingStatus sessionTradingStatus)
    {
        _sessionTradingStatus = sessionTradingStatus;
        UpdateTradingStatus(timestamp);
    }

    // Publishes the status the session and the book imply, when it changes; a contract with a recorded status history is left to it.
    private void UpdateTradingStatus(Timestamp timestamp)
    {
        if (_hasRecordedTradingStatus)
            return;
        TradingStatus tradingStatus = _sessionTradingStatus == TradingStatus.Open && _marketByPrice64.IsCrossed ? TradingStatus.PreOpen : _sessionTradingStatus;
        if (tradingStatus == TradingStatus)
            return;
        TradingStatusUpdate tradingStatusUpdate = new() { TickHeader = TickHeader.NewGenericTick(GenericTickType.TradingStatus, InstrumentId, timestamp, timestamp, timestamp), TradingStatus = tradingStatus };
        OnTradingStatus(ref tradingStatusUpdate);
    }

    // Collects the levels one recorded message writes, last total per price: a struct so the converter calls it without a delegate
    private readonly struct ChangedLevelsCollector(InstrumentSimulator instrumentSimulator) : IPriceLevelChanged
    {
        public void OnPriceLevelChanged(Side side, int ticks, int quantity) => instrumentSimulator.OnLevelChanged(side, new Level(ticks, quantity));
    }

    // A level the recorded message wrote: its last total replaces an earlier one at the same price
    private void OnLevelChanged(Side side, Level level)
    {
        ArrayList<Level> changedLevels = side == Side.Buy ? _changedBids : _changedAsks;
        for (int levelIndex = 0; levelIndex < changedLevels.Count; levelIndex++)
        {
            if (changedLevels[levelIndex].Ticks == level.Ticks)
            {
                changedLevels[levelIndex] = level;
                return;
            }
        }
        changedLevels.Add(level);
    }
    protected ulong _fillId { get; set; } = 0;

    private int _minMaskBid = int.MaxValue;
    private int _maxMaskAsk = int.MinValue;

    private bool _inOnMarketByPrice = false;
    private bool _inOnMarketByOrder = false;

    public void OnMarketByPrice(in MarketByPrice mbp, ReadOnlySpan<byte> src)
    {
        _inOnMarketByPrice = true;
        if (mbp.TickHeader.TickType == TickType.MarketByPriceSnapshot)
        {
            Span<byte> past = stackalloc byte[MarketByPrice.SizeOf(_marketByPrice64.BidsCount, _marketByPrice64.AsksCount)];
            _marketByPrice64.CopyToSnapshot(InstrumentId, ref past);
            ReadOnlySpan<byte> future = src;
            int maxBidChanges = mbp.BidsCount + _marketByPrice64.BidsCount;
            int maxAskChanges = mbp.AsksCount + _marketByPrice64.AsksCount;
            int maxSize = MarketByPrice.SizeOf(maxBidChanges, maxAskChanges);
            Span<byte> dst = stackalloc byte[maxSize];
            ref readonly MarketByPrice update = ref MarketByPrice.SnapshotAsUpdate(past, future, dst);
            dst = dst.Slice(0, update.SizeOf());
            OnMarketByPriceUpdate(in update, dst);
        }
        else
        {
            OnMarketByPriceUpdate(in mbp, src);
        }
        _inOnMarketByPrice = false;
    }

    public void OnMarketByOrder(in MarketByOrder mbo, ReadOnlySpan<byte> src)
    {
        _inOnMarketByOrder = true;
        if (mbo.TickHeader.TickType == TickType.MarketByOrderSnapshot)
        {
            // the converter rebuilds the recorded book silently; its snapshot diffs through the MBP path instead
            NoPriceLevelChanged noPriceLevelChanged = default;
            _recordedMarket.Apply(src, ref noPriceLevelChanged);
            MatchRuleState?.Orders.Apply(src);

            ref MarketByPrice64 recordedMarketByPrice64 = ref _recordedMarket.MarketByPrice64;
            int size = MarketByPrice.SizeOf(recordedMarketByPrice64.BidsCount, recordedMarketByPrice64.AsksCount);
            byte[] rented = ExchangeSimulator.ByteArrayPool.Rent(size);
            Span<byte> snapshotSpan = rented;
            ref MarketByPrice snapshot = ref recordedMarketByPrice64.CopyToSnapshot(InstrumentId, ref snapshotSpan);
            OnMarketByPrice(in snapshot, snapshotSpan);
            ExchangeSimulator.ByteArrayPool.Return(rented);
        }
        else
        {
            // Trades from both arrays before any queue delta: a trade rides its aggressor's array, its fill-removals the resting side's (see spec.txt).
            // The level update publishes last so AddGhost reads pre-trade totals.
            // Why the best is kept: one exchange event is every message with its exchange time, and a later one can hold a trade after the
            // event's first removals; what its aggressor saw is the best from before it (see Spec.md "Own orders")
            if (mbo.TickHeader.ExchangeTimestamp != _exchangeEventTimestamp)
            {
                _exchangeEventTimestamp = mbo.TickHeader.ExchangeTimestamp;
                _exchangeEventBestBidTicks = _marketByPrice64.BidsCount > 0 ? _marketByPrice64.BestBid.Ticks : int.MinValue;
                _exchangeEventBestAskTicks = _marketByPrice64.AsksCount > 0 ? _marketByPrice64.BestAsk.Ticks : int.MaxValue;
            }
            // Why one trade per kind, outright first: live sends a matching event so: what took this book, what came through others, what a leg took here
            ReadOnlySpan<Order> bids = mbo.BidsAsSpan(src);
            ReadOnlySpan<Order> asks = mbo.AsksAsSpan(src);
            OnMarketByOrderTrades(in mbo, bids, AggressorSide.Buy);
            OnMarketByOrderTrades(in mbo, bids, AggressorSide.ImpliedBuy);
            OnMarketByOrderTrades(in mbo, bids, AggressorSide.LegBuy);
            OnMarketByOrderTrades(in mbo, asks, AggressorSide.Sell);
            OnMarketByOrderTrades(in mbo, asks, AggressorSide.ImpliedSell);
            OnMarketByOrderTrades(in mbo, asks, AggressorSide.LegSell);
            OnMarketByOrder(mbo.BidsAsSpan(src), Buys);
            OnMarketByOrder(mbo.AsksAsSpan(src), Sells);

            // the converter tells every level it writes, the ones its window refills when the best empties included (see Spec.md "Market by price from orders")
            _changedBids.Clear();
            _changedAsks.Clear();
            ChangedLevelsCollector changedLevelsCollector = new ChangedLevelsCollector(this);
            _recordedMarket.Apply(src, ref changedLevelsCollector);
            OnChangedLevels(in mbo.TickHeader);
        }
        _inOnMarketByOrder = false;
    }

    // Synthesizes the historical level update and feeds it to OnMarketByPrice, so the changed levels run
    // the full MBP pipeline: TrySet deltas, crossing, mask overlay, TicksRemoved restore, user overlay, publish.
    private void OnChangedLevels(in TickHeader header)
    {
        Span<byte> span = stackalloc byte[MarketByPrice.SizeOf(_changedBids.Count, _changedAsks.Count)];
        ref MarketByPrice update = ref MemoryMarshal.AsRef<MarketByPrice>(span);
        update = new MarketByPrice(TickType.MarketByPriceUpdate, InstrumentId, header.ExchangeTimestamp, header.SendingTimestamp, header.NicTimestamp, _changedBids.Count, _changedAsks.Count);
        Span<Level> bids = update.BidsAsSpan(span);
        for (int levelIndex = 0; levelIndex < _changedBids.Count; levelIndex++) bids[levelIndex] = _changedBids[levelIndex];
        Span<Level> asks = update.AsksAsSpan(span);
        for (int levelIndex = 0; levelIndex < _changedAsks.Count; levelIndex++) asks[levelIndex] = _changedAsks[levelIndex];
        OnMarketByPrice(in update, span);
    }

    // Pass 1 of an MBO update: one kind of print, in stream order within the array, then the trade the client is told of. A print that
    // filled our own live orders carries how many of its lots did; while those orders were the best price on their side that share is
    // kept or left out (see Spec.md "Own orders"). Only a print that took displayed lots here fills a queue (see Spec.md "Implied trades").
    private void OnMarketByOrderTrades(in MarketByOrder mbo, ReadOnlySpan<Order> orders, AggressorSide aggressorSide)
    {
        for (int orderIndex = 0; orderIndex < orders.Length; orderIndex++)
        {
            ref readonly Order order = ref orders[orderIndex];
            if (!order.IsPrint || order.AggressorSide != aggressorSide)
                continue;
            bool isTaking = aggressorSide.TryGetTakenSide(out Side takenSide);
            if (order.OrderAction == MarketByOrderAction.OwnTakerTrade)
            {
                // Why only the mask: our own live order was the aggressor, and the lots it took leave the recorded book beside it; it fills nobody
                if (TradingStatus == TradingStatus.Open && isTaking)
                    ReleaseMask((sbyte)(-(int)takenSide), order.Level.Quantity);
                continue;
            }
            int ownFillQuantity = order.OwnFillQuantity;
            int quantity = order.Level.Quantity;
            // Why: at a price nobody else was at or better than when the aggressor came, the print may have come only because our order was there
            bool isOwnInsideTrade = ownFillQuantity > 0 && isTaking && IsInsideMarket(takenSide, order.Level.Ticks);
            if (isOwnInsideTrade && !ExchangeSimulator.IsOwnInsideTradeKept)
            {
                quantity -= ownFillQuantity;   // left out: the print is only what filled others
                ownFillQuantity = 0;
            }
            if (quantity == 0)
                continue;
            OnPrint(in mbo.TickHeader, aggressorSide, new Level(order.Level.Ticks, quantity), ownFillQuantity);   // masks + queue fills + trade prints to clients
        }
        PublishTrade(in mbo.TickHeader, aggressorSide);
    }

    /// True when a price was better than every recorded order's on its side just before the current exchange event: a bid above
    /// the best bid, an ask below the best ask. A sweep's later fills are therefore never inside: the levels it took first still count.
    private bool IsInsideMarket(Side side, int ticks) => side == Side.Buy ? ticks > _exchangeEventBestBidTicks : ticks < _exchangeEventBestAskTicks;

    /// A recorded trade in this direction gives back what the simulator's own taking masked on the side it traded against.
    private void ReleaseMask(sbyte direction, int quantity)
    {
        ref int mask = ref (direction > 0 ? ref _askMask : ref _bidMask);
        int oldMask = mask;
        mask = Math.Max(0, mask - quantity);
        if (oldMask > 0)
            UpdateMarketByPrice();
    }

    // Pass 2 of an MBO update: the exact queue deltas, in stream order within the array; trades were handled in pass 1.
    private void OnMarketByOrder(ReadOnlySpan<Order> orders, OrderManager orderManager)
    {
        for (int i = 0; i < orders.Length; i++)
        {
            ref readonly Order order = ref orders[i];
            // Why skipped: a print is pass 1's, and the id field of an OwnMakerTrade is our lots, not a place in a queue
            if (order.IsPrint)
                continue;
            Buys.OnPriorityId(order.PriorityId);
            Sells.OnPriorityId(order.PriorityId);
            if (MatchRuleState != null)
                OnRecordedOrder(MatchRuleState, orderManager, in order);

            switch (order.OrderAction)
            {
                case MarketByOrderAction.Add:
                    orderManager.OnMarketByPriceByOrderDelta(order.PriorityId, order.Level.Ticks, +order.Level.Quantity);
                    break;
                case MarketByOrderAction.Reduce:
                case MarketByOrderAction.Cancel:
                    orderManager.OnMarketByPriceByOrderDelta(order.PriorityId, order.Level.Ticks, -order.Level.Quantity);
                    break;
            }
        }
    }

    // An order event of a contract that fills by its own match rule: who holds TOP, judged against the best price from before the exchange event
    // (so an order replaced at its own price, or an iceberg showing its next lots, improves nothing); then the recorded orders.
    private void OnRecordedOrder(MatchRuleState matchRuleState, OrderManager orderManager, in Order order)
    {
        if (order.OrderAction == MarketByOrderAction.Add && TradingStatus == TradingStatus.Open)
        {
            long recordedBestSidedTicks = orderManager.Side == Side.Buy ? _exchangeEventBestBidTicks : -(long)_exchangeEventBestAskTicks;
            long bestSidedTicks = Math.Max(recordedBestSidedTicks, orderManager.GetBestSidedTicks());
            matchRuleState.GetTopOrder(orderManager.Side).OnOrder(in matchRuleState.MatchRule, orderManager.Side, orderId: 0, order.PriorityId, order.Level.Ticks, order.Level.Quantity, bestSidedTicks);
        }
        matchRuleState.Orders.Apply(orderManager.Side, in order);
    }

    // An order of ours is about to rest: it takes TOP if it improves on the market's best, our other orders there and the price it leaves.
    internal void OnUserOrderResting(OrderManager orderManager, ulong orderId, int ticks, int quantity)
    {
        if (MatchRuleState == null)
            return;
        long bestSidedTicks = orderManager.GetBestSidedTicks();
        if (orderManager.SideByPrice64.Count > 0)
            bestSidedTicks = Math.Max(bestSidedTicks, (long)orderManager.Sign * orderManager.SideByPrice64.BestTicks);
        if (_repricedFromTicks is int repricedFromTicks)
            bestSidedTicks = Math.Max(bestSidedTicks, (long)orderManager.Sign * repricedFromTicks);
        if (TradingStatus != TradingStatus.Open)
            bestSidedTicks = long.MaxValue;   // Why: no order improves a market that is not trading, and one of ours re-entered there still loses TOP
        MatchRuleState.GetTopOrder(orderManager.Side).OnOrder(in MatchRuleState.MatchRule, orderManager.Side, orderId, priorityId: 0, ticks, quantity, bestSidedTicks);
    }

    // Sets a level in the update being built. The list is in feed order, not price order (an MBO update lists levels in event order), so the price is looked for everywhere: one entry per price, never two.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void OverwriteLevel(ref StackList<Level> levels, Level level)
    {
        for (int levelIndex = 0; levelIndex < levels.Count; levelIndex++)
        {
            if (levels[levelIndex].Ticks == level.Ticks)
            {
                levels[levelIndex] = level;
                return;
            }
        }
        levels.Add(level);
    }

    // The quantity the update being built states at a price, else what the recorded book holds there.
    private static int GetStatedQuantity(ref StackList<Level> levels, ref SideByPrice64 sideByPrice, int ticks)
    {
        for (int levelIndex = 0; levelIndex < levels.Count; levelIndex++)
        {
            if (levels[levelIndex].Ticks == ticks)
                return levels[levelIndex].Quantity;
        }
        return sideByPrice.GetQuantity(ticks);
    }

    // A message of another exchange event than the remembered prints': what the recording's book never told of them is owed nothing now.
    private void ExpirePrinted(Timestamp exchangeTimestamp)
    {
        if (exchangeTimestamp == _printedExchangeTimestamp)
            return;
        _printedExchangeTimestamp = exchangeTimestamp;
        _printedBids.Clear();
        _printedAsks.Clear();
    }

    // The recording's book has told of this price: nothing printed there is owed any more.
    private static void RemovePrinted(ArrayList<Level> printedLevels, int ticks)
    {
        for (int levelIndex = printedLevels.Count - 1; levelIndex >= 0; levelIndex--)
        {
            if (printedLevels[levelIndex].Ticks == ticks)
                printedLevels.SwapRemoveAt(levelIndex);
        }
    }

    // States each price the exchange event's prints took lots from less those lots: the exchange's own book has them off already,
    // and the recording says so only in a later message (see spec.txt "A trade moves the book").
    private static void SubtractPrinted(ArrayList<Level> printedLevels, ref StackList<Level> levels, ref SideByPrice64 sideByPrice)
    {
        foreach (Level printedLevel in printedLevels)
            OverwriteLevel(ref levels, new Level(printedLevel.Ticks, Math.Max(GetStatedQuantity(ref levels, ref sideByPrice, printedLevel.Ticks) - printedLevel.Quantity, 0)));
    }

    // States each price a trade published since the last book message named, as it stands: the server took the trade's lots off it,
    // so the book message that follows tells it every one of them (see spec.txt "A trade moves the book").
    private static void StateTraded(ArrayList<int> tradedTicks, ref StackList<Level> levels, ref SideByPrice64 sideByPrice)
    {
        foreach (int ticks in tradedTicks)
            OverwriteLevel(ref levels, new Level(ticks, GetStatedQuantity(ref levels, ref sideByPrice, ticks)));
        tradedTicks.Clear();
    }

    private void OnMarketByPriceUpdate(in MarketByPrice update, ReadOnlySpan<byte> src)
    {
        _marketByPrice64.ExchangeTimestamp = update.TickHeader.ExchangeTimestamp;
        ExpirePrinted(update.TickHeader.ExchangeTimestamp);

        // Why sized from the update: a reopen changes hundreds of levels in one message (NQ 2025-11-28 13:30: 305 bids); the rest is the 64-level book (masks, restores), the user's queues and the printed prices
        int bidCapacity = update.BidsCount + SideByPrice64.Capacity + Buys.TicksRemoved.Count + Buys.QueueManagers.Count + _printedBids.Count + _tradedBidTicks.Count;
        int askCapacity = update.AsksCount + SideByPrice64.Capacity + Sells.TicksRemoved.Count + Sells.QueueManagers.Count + _printedAsks.Count + _tradedAskTicks.Count;
        StackList<Level> _bids = new StackList<Level>(stackalloc Level[bidCapacity]);
        StackList<Level> _asks = new StackList<Level>(stackalloc Level[askCapacity]);

        ReadOnlySpan<Level> marketAsks = update.AsksAsSpan(src);
        foreach (Level ask in marketAsks)
        {
            _asks.Add(ask);
            RemovePrinted(_printedAsks, ask.Ticks);
            if (_marketByPrice64.TrySetAskQuantity(ask.Ticks, ask.Quantity, out int delta))
            {
                if (!_inOnMarketByOrder)   // MBO queues were fed exact per-event deltas; level deltas would double-count
                    Sells.OnMarketByPriceDelta(ask.Ticks, delta);
            }
        }
        ReadOnlySpan<Level> marketBids = update.BidsAsSpan(src);
        foreach (Level bid in marketBids)
        {
            _bids.Add(bid);
            RemovePrinted(_printedBids, bid.Ticks);
            if (_marketByPrice64.TrySetBidQuantity(bid.Ticks, bid.Quantity, out int delta))
            {
                if (!_inOnMarketByOrder)   // MBO queues were fed exact per-event deltas; level deltas would double-count
                    Buys.OnMarketByPriceDelta(bid.Ticks, delta);
            }
        }

       

        if (_marketByPrice64.BidsCount > 10 || _marketByPrice64.AsksCount > 10)
        {
            //Console.WriteLine("Refiviniv data can not have more than 10 bids or asks!!");
            //throw new InvalidOperationException("Refiviniv data can not have more than 10 bids or asks!!");

        }

        RaiseExchangeQuote();

        // Why before matching and before the book is published: a guessed status must govern this update's fills, and the client hears Auction before it sees the crossed book
        UpdateTradingStatus(update.TickHeader.ExchangeTimestamp);

        /// EXECUTE QUEUED ORDERS IF ASK CROSSES BID
        /// loop through the book, and first mask off levels that have already been traded against. ie local mask = _mask
        /// after masking off levels, if there is quantity left, execute against the level, and update _mask with any additional masking from this trade
        /// Only while Open: in a pre-open (Auction) or a halt the matching engine isn't running, so user orders must not be
        /// passively filled and the mask must not accumulate every tick.

        if (TradingStatus == TradingStatus.Open)
        {
            {
                ref QueueManager firstBuys = ref Buys.QueueManagers.FirstRef;
                int askMask = _askMask;
                SideByPrice64.Enumerator asks = _marketByPrice64.Asks.GetEnumerator();
                Level ask;
                while (!Unsafe.IsNullRef(in firstBuys) && asks.MoveNext() && (ask = asks.Current).Ticks <= firstBuys.Ticks)
                {
                    int crossedQuantity = ask.Quantity;
                    int askMasked = Math.Min(ask.Quantity, askMask);
                    crossedQuantity -= askMasked;
                    askMask = Math.Max(askMask - askMasked, 0);
                    if (crossedQuantity <= 0)
                        continue;
                    int crossed = Buys.OnTrade(false, in update.TickHeader, new Level(ask.Ticks, crossedQuantity));
                    if (ExchangeSimulator.MaskCrossed)
                    {
                        _askMask += crossed;
                    }

                    firstBuys = ref Buys.QueueManagers.FirstRef;
                }
                PublishTrade(in update.TickHeader, AggressorSide.Sell);
            }
            {
                ref QueueManager firstSells = ref Sells.QueueManagers.FirstRef;
                int bidMask = _bidMask;
                var bids = _marketByPrice64.Bids.GetEnumerator();
                Level bid;

                while (!Unsafe.IsNullRef(in firstSells) && bids.MoveNext() && (bid = bids.Current).Ticks >= firstSells.Ticks)
                {
                    int crossedQuantity = bid.Quantity;
                    int bidMasked = Math.Min(crossedQuantity, bidMask);
                    crossedQuantity -= bidMasked;
                    bidMask = Math.Max(bidMask - bidMasked, 0);
                    if (crossedQuantity <= 0)
                        continue;
                    int crossed = Sells.OnTrade(false, in update.TickHeader, new Level(bid.Ticks, crossedQuantity));
                    if (ExchangeSimulator.MaskCrossed)
                    {
                        _bidMask += crossed;
                    }

                    firstSells = ref Sells.QueueManagers.FirstRef;
                }
                PublishTrade(in update.TickHeader, AggressorSide.Buy);
            }
            PickOff();   // Why here: the recorded best moved, so an order of ours may now sit strictly inside it and through the fair value
        }

        /// RESTORE DEPTH AT PRICES WHERE USER ORDERS HAVE BEEN REMOVED
        
        foreach (int ticks in Buys.TicksRemoved)
            OverwriteLevel(ref _bids, new Level(ticks, _marketByPrice64.GetBidQuantity(ticks)));
        Buys.TicksRemoved.Clear();

        foreach (int ticks in Sells.TicksRemoved)
            OverwriteLevel(ref _asks, new Level(ticks, _marketByPrice64.GetAskQuantity(ticks)));
        Sells.TicksRemoved.Clear();

        /// FIRST REMOVE MARKET DEPTH WITH MASKS TO CORRECT FOR WHEN WE HIT MARKET OR BIDS CROSSED ASKS
        if (_bidMask > 0 || _minMaskBid < int.MaxValue)
        {
            int bidMask = _bidMask;
            int minMaskBid = _minMaskBid;
            var bids = _marketByPrice64.Bids.GetEnumerator();
            Level bid;
            while (bids.MoveNext() && ((bid = bids.Current).Ticks >= minMaskBid || bidMask > 0))
            {
                _minMaskBid = bidMask > 0 ? bid.Ticks : _minMaskBid;
                int bidQuantity = bid.Quantity;
                int bidMasked = Math.Min(bidQuantity, bidMask);
                bidQuantity -= bidMasked;
                bidMask -= bidMasked;
                OverwriteLevel(ref _bids, new Level(bid.Ticks, bidQuantity));
            }
            _minMaskBid = _bidMask == 0 ? int.MaxValue : _minMaskBid; // reset min mask bid
        }

        if (_askMask > 0 || _maxMaskAsk > int.MinValue)
        {
            int askMask = _askMask;
            int maxMaskAsk = _maxMaskAsk;
            var asks = _marketByPrice64.Asks.GetEnumerator();
            Level ask;
            while (asks.MoveNext() && ((ask = asks.Current).Ticks <= maxMaskAsk || askMask > 0))
            {
                _maxMaskAsk = askMask > 0 ? ask.Ticks : _maxMaskAsk;
                int askQuantity = ask.Quantity;
                int askMasked = Math.Min(askQuantity, askMask);
                askQuantity -= askMasked;
                askMask -= askMasked;
                OverwriteLevel(ref _asks, new Level(ask.Ticks, askQuantity));
            }
            _maxMaskAsk = _askMask == 0 ? int.MinValue : _maxMaskAsk;
        }

        /// THEN TAKE OFF WHAT THIS EXCHANGE EVENT'S PRINTS TOOK AND THE RECORDING HAS NOT TOLD OF YET
        SubtractPrinted(_printedBids, ref _bids, ref _marketByPrice64.Bids);
        SubtractPrinted(_printedAsks, ref _asks, ref _marketByPrice64.Asks);

        // --- BIDS ---
        foreach (QueueManager queueManager in Buys.QueueManagers)
        {
            if (queueManager.UserQuantity == 0)
                continue;

            // Add our UserQuantity to the mask-adjusted quantity
            OverwriteLevel(ref _bids, new Level(queueManager.Ticks, GetStatedQuantity(ref _bids, ref _marketByPrice64.Bids, queueManager.Ticks) + queueManager.UserQuantity));
        }

        // --- ASKS ---
        foreach (QueueManager queueManager in Sells.QueueManagers)
        {
            if (queueManager.UserQuantity == 0)
                continue;

            // Add our UserQuantity to the mask-adjusted quantity
            OverwriteLevel(ref _asks, new Level(queueManager.Ticks, GetStatedQuantity(ref _asks, ref _marketByPrice64.Asks, queueManager.Ticks) + queueManager.UserQuantity));
        }

        /// LAST, STATE EVERY PRICE A TRADE PUBLISHED SINCE THE LAST BOOK MESSAGE NAMED
        StateTraded(_tradedBidTicks, ref _bids, ref _marketByPrice64.Bids);
        StateTraded(_tradedAskTicks, ref _asks, ref _marketByPrice64.Asks);

        FromExchangeToNic_MarketByPriceAggregatedUpdate(in update.TickHeader, _bids, _asks);

    }

    protected void FromExchangeToNic_MarketByPriceAggregatedUpdate(in TickHeader header, StackList<Level> bids, StackList<Level> asks)
    {
        Span<byte> span = stackalloc byte[MarketByPrice.SizeOf(bids.Count, asks.Count)];
        ref MarketByPrice mbp = ref MemoryMarshal.AsRef<MarketByPrice>(span);
        mbp = new MarketByPrice(TickType.MarketByPriceUpdate, InstrumentId, header.ExchangeTimestamp, header.SendingTimestamp, header.NicTimestamp, bids.Count, asks.Count);
        bids.AsSpan().CopyTo(mbp.BidsAsSpan(span));
        asks.AsSpan().CopyTo(mbp.AsksAsSpan(span));
        ExchangeSimulator.ServerSimulator.FromExchangeToNicToClient_MarketByPrice(ref mbp,span);
    }

    private bool IsOrderEmpty(in OrderState orderState) => orderState.OrderStateStatus == OrderStateStatus.Done || orderState.OrderHeader.OrderId == 0;

    private bool IsOrderHere(in OrderState orderState) => ExchangeSimulator.ServerSimulator.ServerContext.GetInstrumentId(orderState.OrderHeader.OrderId) == InstrumentId;

    protected void CancelAllOrders()
    {
        foreach (ref OrderState orderState in ExchangeSimulator.OrderStates)
        {
            if (IsOrderEmpty(in orderState) || !IsOrderHere(in orderState))
                continue;

            if (orderState.OrderHeader.OrderId == Debug.OrderId)
            {
                Console.WriteLine($"InstrumentExecutionSimulator.CancelAllOrders({orderState.OrderHeader.OrderId})");
            }
            OrderManager orderManager = orderState.OrderProfile.Side == Side.Buy ? Buys : Sells;
            Delete(ref orderState, orderManager);
        }
    }

    public void CancelAllOrders(int clientId)
    {
        foreach (ref OrderState orderState in ExchangeSimulator.OrderStates)
        {
            if (IsOrderEmpty(in orderState) || orderState.OrderHeader.OrderId.ClientId != clientId || !IsOrderHere(in orderState))
                continue;

            if (orderState.OrderHeader.OrderId == Debug.OrderId)
            {
                Console.WriteLine($"InstrumentExecutionSimulator.CancelAllOrders({orderState.OrderHeader.OrderId}, ClientId: {clientId})");
            }
            OrderManager orderManager = orderState.OrderProfile.Side == Side.Buy ? Buys : Sells;
            Delete(ref orderState, orderManager);
        }
    }
    double flat = 0;
    // A recorded trade from a Trade file: each price it traded at goes through the queues, what the client is told of it leaves as one trade,
    // then the book once, so the book message never leaves ahead of its trade.
    public void OnTrade(in Trade trade, ReadOnlySpan<byte> src)
    {
        _isTradeOpen = true;
        foreach (Level level in trade.LevelsAsSpan(src))
            OnPrint(in trade.TickHeader, trade.AggressorSide, level);
        PublishTrade(in trade.TickHeader, trade.AggressorSide);
        _isTradeOpen = false;
        UpdateMarketByPrice();
    }

    // One recorded print at one price. A trade that took displayed lots here, outright or through a leg, goes through the queues; an
    // implied one took none, so it only joins the trade the client is told of (see Spec.md "Implied trades").
    private void OnPrint(in TickHeader tickHeader, AggressorSide aggressorSide, Level level, int ownFillQuantity = 0)
    {
        if (aggressorSide.TryGetTakenSide(out Side takenSide))
            OnTrade(in tickHeader, (sbyte)(-(int)takenSide), level, ownFillQuantity);
        else if (TradingStatus == TradingStatus.Open && aggressorSide is AggressorSide.ImpliedBuy or AggressorSide.ImpliedSell)
            AddTradeLevel(level);
    }

    // Lots traded at a price join the trade being matched, one level per price.
    public void AddTradeLevel(Level level)
    {
        foreach (ref Level tradeLevel in _tradeLevels)
        {
            if (tradeLevel.Ticks == level.Ticks)
            {
                tradeLevel.Quantity += level.Quantity;
                return;
            }
        }
        _tradeLevels.Add(level);
    }

    // The trade being matched is complete: one aggressor's lots in one recorded message. Sends it to the client, and has the next book message
    // state its prices; nothing if nothing traded.
    private void PublishTrade(in TickHeader tickHeader, AggressorSide aggressorSide)
    {
        if (_tradeLevels.Count == 0)
            return;
        // Why only a trade that took lots: the next book message states the prices it took; an implied trade took none here
        if (aggressorSide.TryGetTakenSide(out Side takenSide))
        {
            ArrayList<int> tradedTicks = takenSide == Side.Sell ? _tradedAskTicks : _tradedBidTicks;
            foreach (Level tradeLevel in _tradeLevels)
                tradedTicks.Add(tradeLevel.Ticks);
        }
        ExchangeSimulator.ServerSimulator.FromExchangeToNicToClient_Trade(in tickHeader, aggressorSide, _tradeLevels.AsSpan());
        _tradeLevels.Clear();
    }

    // ownFillQuantity: how many of the print's lots filled our own live orders, which the recording took out (see Spec.md "Own orders").
    public void OnTrade(in TickHeader tickHeader, sbyte direction, Level level, int ownFillQuantity = 0)
    {
        if (TradingStatus != TradingStatus.Open)
            return;

        if (direction == 0)
        {
            return;
        }

        ReleaseMask(direction, level.Quantity);

        OrderManager orderManager = direction > 0 ? Sells : Buys;
        orderManager.OnTrade(true, in tickHeader, level, ownFillQuantity);

        // Why after the prints: an update that states the price less these lots must not leave before the trade it follows (see spec.txt)
        ExpirePrinted(tickHeader.ExchangeTimestamp);
        (direction > 0 ? _printedAsks : _printedBids).Add(new Level(level.Ticks, level.Quantity - ownFillQuantity));
    }

    /// Raised when the recorded book's best bid or ask changes, at the exchange time of the event that changed it: what a fast taker watching this instrument sees first.
    public event QuoteHandler? ExchangeQuote;
    private Quote _exchangeQuote;   // the recorded best as last raised

    /// What a fast taker values this instrument at; it trades against any user order PickOffEdgeTicks or more through it (see spec.txt). NaN = no taker modelled.
    public double PickOffFairValuePrice { get; private set; } = double.NaN;
    public int PickOffEdgeTicks { get; set; } = 1;
    private bool _isTradeOpen;   // inside a trade the simulator is still matching (PickOff, a trade from a Trade file): a fill's republish waits until the trade is published

    /// A new fair value for the taker: our orders it now finds through it are picked off at once.
    public void SetPickOffFairValue(double fairValuePrice)
    {
        PickOffFairValuePrice = fairValuePrice;
        PickOff();
    }

    /// Fills every user order at least PickOffEdgeTicks through the taker's fair value and strictly inside the recorded book; the print carries only what filled.
    private void PickOff()
    {
        // Step 1: only while matching, once a fair value is known, and not from inside its own fills
        if (_isTradeOpen || TradingStatus != TradingStatus.Open || double.IsNaN(PickOffFairValuePrice))
            return;

        // Step 2: the prices the taker sells down to and buys up to; at a recorded price the recorded trades already say what came
        double fairValueTicks = PickOffFairValuePrice / TickSize;
        int sellTicks = (int)Math.Ceiling(fairValueTicks + PickOffEdgeTicks);
        int buyTicks = (int)Math.Floor(fairValueTicks - PickOffEdgeTicks);
        if (_marketByPrice64.BidsCount > 0)
            sellTicks = Math.Max(sellTicks, _marketByPrice64.BestBid.Ticks + 1);
        if (_marketByPrice64.AsksCount > 0)
            buyTicks = Math.Min(buyTicks, _marketByPrice64.BestAsk.Ticks - 1);

        // Step 3: one trade each way, as large as our orders there, stamped as this engine's own messages are; then the book once
        Timestamp nicTimestamp = NewEngineNicTimestamp();
        _isTradeOpen = true;
        TickHeader tickHeader = new TickHeader(TickType.Trade, InstrumentId, Clock.Now, Clock.Now, nicTimestamp);
        int quantityFilled = Buys.OnTrade(false, in tickHeader, new Level(sellTicks, int.MaxValue));
        PublishTrade(in tickHeader, AggressorSide.Sell);
        quantityFilled += Sells.OnTrade(false, in tickHeader, new Level(buyTicks, int.MaxValue));
        PublishTrade(in tickHeader, AggressorSide.Buy);
        _isTradeOpen = false;
        if (quantityFilled > 0)
            UpdateMarketByPrice();
    }

    /// Raises ExchangeQuote when the recorded best bid or ask has changed and both sides are there.
    private void RaiseExchangeQuote()
    {
        bool isTwoSided = _marketByPrice64.BidsCount > 0 && _marketByPrice64.AsksCount > 0;
        if (!isTwoSided || (_exchangeQuote.Bid == _marketByPrice64.BestBid && _exchangeQuote.Ask == _marketByPrice64.BestAsk))
            return;
        _exchangeQuote = new Quote(_marketByPrice64.BestBid, _marketByPrice64.BestAsk, TickSize);
        ExchangeQuote?.Invoke(in _exchangeQuote);
    }



    private TickHeader _lastRecordedEvent;   // the latest recorded market event: one end of the latency line the engine's own messages are stamped on
    private bool _hasRecordedEvent;
    private bool _isApplyingRecordedEvent;   // between BeginRecordedEvent and EndRecordedEvent: what the engine sends leaves with that event's market data

    // Brackets the recorded market event being applied: ExchangeSimulator's entry points only, never our own republish.
    public void BeginRecordedEvent(in TickHeader tickHeader) { _lastRecordedEvent = tickHeader; _hasRecordedEvent = true; _isApplyingRecordedEvent = true; }
    public void EndRecordedEvent() => _isApplyingRecordedEvent = false;

    // The NIC time of a message this matching engine sends now: while a recorded event is applied, that event's, as it caused the message; otherwise
    // now plus the feed's latency at this moment, read on the line from the previous recorded event's latency to the next's, so it lands strictly
    // between their NIC times; one neighbour's latency when only one is known, the configured latency when neither is (see spec.txt).
    public Timestamp NewEngineNicTimestamp()
    {
        if (_isApplyingRecordedEvent)
            return _lastRecordedEvent.NicTimestamp;
        Timestamp now = Clock.Now;
        bool hasNext = ExchangeSimulator.DataSimulator.TryPeekNext(InstrumentId, out TickHeader next);
        if (_hasRecordedEvent && hasNext)
        {
            // Why the NIC line rather than the latency line: the same point, but rounding can never put a later message a nanosecond before an earlier one
            long gapNanoseconds = next.ExchangeTimestamp.NanosSinceEpoch - _lastRecordedEvent.ExchangeTimestamp.NanosSinceEpoch;
            double fraction = gapNanoseconds > 0 ? (double)(now.NanosSinceEpoch - _lastRecordedEvent.ExchangeTimestamp.NanosSinceEpoch) / gapNanoseconds : 1.0;
            return _lastRecordedEvent.NicTimestamp.AddNanoseconds((long)(fraction * (next.NicTimestamp.NanosSinceEpoch - _lastRecordedEvent.NicTimestamp.NanosSinceEpoch)));
        }
        long latencyNanoseconds = hasNext ? next.NicTimestamp.NanosSinceEpoch - next.ExchangeTimestamp.NanosSinceEpoch
            : _hasRecordedEvent ? _lastRecordedEvent.NicTimestamp.NanosSinceEpoch - _lastRecordedEvent.ExchangeTimestamp.NanosSinceEpoch
            : ExchangeSimulator.ServerSimulator.FromExchangeToNicLatency * 1_000L;
        return now.AddNanoseconds(latencyNanoseconds);
    }

    protected void UpdateMarketByPrice()
    {
        if (_inOnMarketByPrice || _inOnMarketByOrder || _isTradeOpen)   // the end-of-message synthetic update (or PickOff's) republishes; a mid-walk republish can remove a queue node the trade path still holds a ref to
            return;

        Span<byte> src = stackalloc byte[MarketByPrice.SizeOf(0, 0)];
        ref MarketByPrice update = ref MemoryMarshal.AsRef<MarketByPrice>(src);
        // Why: the republish crosses the exchange->NIC leg like the ack it belongs to, at the same latency (see spec.txt)
        update = new MarketByPrice(TickType.MarketByPriceUpdate, InstrumentId, Clock.Now, Clock.Now, NewEngineNicTimestamp(), 0, 0);
        OnMarketByPrice(in update, src);
    }





    private void Take(ref OrderState orderState, OrderProfile orderProfile, ref int workingQuantity)
    {
        if (orderState.OrderHeader.OrderId == Debug.OrderId)
        {
            Console.WriteLine($"        ExecutionSimulator.Take(ClientOrderId: {orderState.OrderHeader.OrderId}, TargetTicks: {orderProfile.Ticks}, TargetQuantity: {orderProfile.Quantity}, WorkingQuantity: {workingQuantity})");
        }

        int quantityTaken = 0;
        int sign = Math.Sign(workingQuantity);
        int signedTicks = orderProfile.Ticks * sign;
        ref SideByPrice64 sideByPrice = ref _marketByPrice64.Asks;
        ref int _mask = ref _askMask;
        if (sign < 0)
        {
            _mask = ref _bidMask;
            sideByPrice = ref _marketByPrice64.Bids;
        }
        int masked = 0;
        SideByPrice64.Enumerator levels = sideByPrice.GetEnumerator();
        Level level;
        int maskCopy = _mask;
        while (workingQuantity != 0 && levels.MoveNext() && signedTicks >= (level = levels.Current).Ticks * sign)
        {
            int levelQuantity = level.Quantity;
            int maskedQuantity = Math.Min(level.Quantity, maskCopy - masked);
            levelQuantity -= maskedQuantity;
            masked += maskedQuantity;

            if (levelQuantity > 0)
            {
                int fillQuantity = Math.Min(levelQuantity, Math.Abs(workingQuantity));
                int signedFillQuantity = fillQuantity * sign;
                quantityTaken += signedFillQuantity;

                if (orderState.OrderHeader.OrderId == Debug.OrderId)
                {
                    Console.WriteLine($"        ExecutionSimulator.Take.Fill({orderState.OrderHeader.OrderId}, {signedFillQuantity}, {level.Ticks})");
                }

                Update(ref orderState, orderProfile, signedFillQuantity, OrderStateReason.Fill);
                // Why now: a taking fill's market event is the book update its own trade causes, stamped as that update is (UpdateMarketByPrice)
                ExchangeSimulator.ServerSimulator.FromExchangeToNicToClient_Fill(in orderState, _fillId++, level.Ticks, signedFillQuantity, FillType.Taker, Clock.Now, NewEngineNicTimestamp());
                workingQuantity -= signedFillQuantity;
                if (ExchangeSimulator.MaskTaken)
                    _mask += fillQuantity;
            }
        }
    }


    // Keeps our copy of the order state in step with the server's row, and sends only a real change. The row follows only
    // AheadOfOrder (WriteOrderState never copies the pair), so every change to the copy must come through here.
    public void OnQueuePosition(ulong clientOrderId, int quantityAhead, int quantityBehind)
    {
        ref OrderState orderState = ref TryGetOrderState(clientOrderId, out bool found);
        if (!found || (orderState.QuantityAhead == quantityAhead && orderState.QuantityBehind == quantityBehind))
            return;
        orderState.QuantityAhead = quantityAhead;
        orderState.QuantityBehind = quantityBehind;
        ExchangeSimulator.ServerSimulator.FromExchangeToNicToClient_AheadOfOrder(new AheadOfOrder(clientOrderId, quantityAhead, quantityBehind));
    }

    // A resting order filled by the market event in tickHeader, whose exchange and NIC times the fill carries.
    public void Make(ulong clientOrderId, int ticks, int quantityFilled, in TickHeader tickHeader)
    {
        if (clientOrderId == Debug.OrderId)
        {
            Console.WriteLine($"            ExecutionSimulator.Make({clientOrderId}, {ticks}, {quantityFilled})");
        }

        ref OrderState orderState = ref TryGetOrderState(clientOrderId, out bool found);
        if (!found)
            throw new InvalidOperationException($"ExecutionSimulator({InstrumentDetails.Symbol}) can not Make Fill for ClientOrderId {clientOrderId}. its order row is occupied by ClientOrderId {orderState.OrderHeader.OrderId}.");

        Update(ref orderState, orderState.OrderProfile, quantityFilled, OrderStateReason.Fill);
        ExchangeSimulator.ServerSimulator.FromExchangeToNicToClient_Fill(in orderState, _fillId++, ticks, quantityFilled, FillType.Maker, tickHeader.ExchangeTimestamp, tickHeader.NicTimestamp);
    }




    // these need to update marketbyprice
    private void Delete(ref OrderState orderState, OrderManager orderManager)
    {
        if (orderState.OrderHeader.OrderId == Debug.OrderId)
        {
            Console.WriteLine($"    ExecutionSimulator.Delete({orderState.OrderHeader.OrderId}, {orderState.OrderProfile.Ticks})");
        }

        orderManager.Delete(orderState.OrderHeader.OrderId, orderState.OrderProfile.Ticks);
        // FIX shape: a cancel leaves OrderQty alone and reports CumQty; LeavesQty goes to zero by
        // virtue of OrdStatus, not by rewriting the order. Overwriting Quantity with QuantityFilled
        // made every cancel indistinguishable from a complete fill, which is what let the risk layer
        // lose track of the reservation — and it destroyed the order's side when nothing had filled.
        Update(ref orderState, orderState.OrderProfile, 0, OrderStateReason.Canceled);
    }

    //try fill as taker
    private void Enqueue(ref OrderState orderState, OrderManager orderManager, OrderProfile orderProfile)
    {
        if (orderState.OrderHeader.OrderId == Debug.OrderId)
        {
            Console.WriteLine($"    ExecutionSimulator.Enqueue(ClientOrderId: {orderState.OrderHeader.OrderId}, TargetTicks: {orderProfile.Ticks}, TargetQuantity: {orderProfile.Quantity})");
        }
        int workingQuantity = orderProfile.Quantity - orderState.QuantityFilled;

        // CME reports the acceptance before any trade it causes, new order and replace alike (see Spec.md).
        // A marketable order is at the front of whatever it sweeps, so nothing is ahead of it; a resting
        // one takes its place in the book first so the ack carries its real queue position.
        bool isMarketable = IsMarketable(orderProfile, workingQuantity);
        bool isImmediateOrCancel = orderState.TimeInForce == TimeInForce.ImmediateOrCancel;
        // A taking order is at the front of whatever it sweeps. Published through OnQueuePosition, never written into the
        // copy: a direct write would leave the server's row stale and suppress the next publish.
        if (isMarketable || isImmediateOrCancel)
            OnQueuePosition(orderState.OrderHeader.OrderId, 0, 0);
        else
            orderState.QuantityAhead = orderManager.Enqeue(orderState.OrderHeader.OrderId, orderProfile.Ticks, workingQuantity);
        orderState.QuantityBehind = 0;   // a joining order is at the back of its level
        Update(ref orderState, orderProfile, 0, OrderStateReason.Acked);

        // An IOC never rests: it takes what it can, and the exchange eliminates the remainder right after the fills.
        if (isImmediateOrCancel)
        {
            if (isMarketable)
                Take(ref orderState, orderProfile, ref workingQuantity);
            if (workingQuantity != 0)
                Update(ref orderState, orderProfile, 0, OrderStateReason.Eliminated);
            return;
        }

        // Why PickOff on every exit that rests: an order sent late can arrive already through the taker's fair value, and is hit at once
        if (!isMarketable)
        {
            PickOff();
            return;
        }

        Take(ref orderState, orderProfile, ref workingQuantity);
        if (workingQuantity != 0)
        {
            if (orderState.OrderHeader.OrderId == Debug.OrderId)
            {
                Console.WriteLine($"        ExecutionSimulator.Enqueue.Enqueue(WorkingQuantity: {workingQuantity})");
            }
            // Whatever survives the sweep rests at the limit. CME sends no second ack for it, so neither do we.
            orderState.QuantityAhead = orderManager.Enqeue(orderState.OrderHeader.OrderId, orderProfile.Ticks, workingQuantity);
            orderState.QuantityBehind = 0;
        }
        PickOff();
    }

    // Would Take trade at least one lot right now: the same guard Take's loop applies against the opposite best.
    private bool IsMarketable(OrderProfile orderProfile, int workingQuantity)
    {
        if (workingQuantity > 0)
            return _marketByPrice64.AsksCount > 0 && orderProfile.Ticks >= _marketByPrice64.BestAsk.Ticks;
        return _marketByPrice64.BidsCount > 0 && orderProfile.Ticks <= _marketByPrice64.BestBid.Ticks;
    }
    private void Reduce(ref OrderState orderState, OrderManager orderManager, OrderProfile orderProfile)
    {
        if (orderState.OrderHeader.OrderId == Debug.OrderId)
        {
            Console.WriteLine($"    ExecutionSimulator.Reduce(ClientOrderId: {orderState.OrderHeader.OrderId}, StateQuantity: {orderState.OrderProfile.Quantity}, TargetQuantity: {orderProfile.Quantity})");
        }

        orderManager.Reduce(orderState.OrderHeader.OrderId, orderProfile.Ticks, orderProfile.Quantity - orderState.QuantityFilled);
        Update(ref orderState, orderProfile, 0, OrderStateReason.Acked);
    }

    private void Reprice(ref OrderState orderState, OrderManager orderManager, OrderProfile orderProfile)
    {
        if (orderState.OrderHeader.OrderId == Debug.OrderId)
        {
            Console.WriteLine($"    ExecutionSimulator.Reprice(ClientOrderId: {orderState.OrderHeader.OrderId}, StateTicks: {orderState.OrderProfile.Ticks},  TargetTicks: {orderProfile.Ticks})");
        }

        _repricedFromTicks = orderState.OrderProfile.Ticks;
        orderManager.Delete(orderState.OrderHeader.OrderId, orderState.OrderProfile.Ticks);
        Enqueue(ref orderState, orderManager, orderProfile);
        _repricedFromTicks = null;
    }

    // orderStateReason is the TERMINAL reason this event implies — Canceled for a cancel, Filled for
    // anything that completes the order. While quantity is still outstanding the order stays Acked,
    // so the caller does not have to work out whether its own event finished the order.
    private void Update(ref OrderState orderState, OrderProfile orderProfile, int quantityFilled, OrderStateReason orderStateReason)
    {
        if (orderState.OrderStateStatus == OrderStateStatus.Done)
            throw new InvalidOperationException($"ExecutionSimulator({InstrumentDetails.Symbol}) can not update {orderState.OrderHeader.OrderId}. The order is alread done.");


        if (orderState.OrderHeader.OrderId == Debug.OrderId)
        {
            Console.WriteLine($"        ExecutionSimulator.Update(ClientOrderId: {orderState.OrderHeader.OrderId}, Ticks: {orderProfile.Ticks}, Quantity: {orderProfile.Quantity}, QuantityFilled: {quantityFilled})");
        }

        orderState.OrderProfile = orderProfile;
        orderState.QuantityFilled += quantityFilled;
        orderState.OrderHeader.ExchangeTimestamp = Clock.Now;
        // Keep what the caller said: the reason is WHY this state is being published — a fill stays
        // Fill whether or not it completes the order (Done/Active carries that), a rest/amend stays
        // Acked, so RiskLayer's ack path never runs on fills.
        orderState.OrderStateReason = orderStateReason;

        // A cancel is terminal regardless of how much filled. Everything else is terminal only once
        // CumQty reaches OrderQty — which, now that a cancel no longer rewrites OrderQty, can only
        // mean a genuine complete fill.
        bool isDone = orderStateReason >= OrderStateReason.Canceled || orderState.OrderProfile.Quantity == orderState.QuantityFilled;
        orderState.OrderStateStatus = isDone ? OrderStateStatus.Done : OrderStateStatus.Active;

        if (orderState.OrderHeader.OrderId == Debug.OrderId)
        {
            Console.WriteLine($"        ExecutionSimulator.Update.{(isDone ? "Done" : "Active")}({orderStateReason})");
        }

        // A fill's state rides inside its Fill entry (see FromExchangeToNicToClient_Fill) so the
        // server applies the pair atomically; every other state change still travels alone.
        if (orderStateReason != OrderStateReason.Fill)
            ExchangeSimulator.ServerSimulator.FromExchangeToNicToClient_OrderState(in orderState);
        UpdateMarketByPrice();
    }

    private ref OrderState TryGetOrderState(OrderId clientOrderId, out bool found)
    {
        ref OrderState orderState = ref ExchangeSimulator.GetOrderState(clientOrderId);
        found = clientOrderId == orderState.OrderHeader.OrderId && orderState.OrderStateStatus == OrderStateStatus.Active;
        return ref orderState;
    }

    private ulong[] _minClientOrderId;
    public OrderState Target(in OrderTarget orderTarget, out Bitset64 orderRejectedReasons)
    {
        if (orderTarget.OrderHeader.OrderId == Debug.OrderId)
        {
            Console.WriteLine($"ExecutionSimulator.Target(ClientOrderId: {orderTarget.OrderHeader.OrderId}, Client: {orderTarget.OrderHeader.OrderId.ClientId}, Action:{orderTarget.OrderTargetAction}, Seq: {orderTarget.OrderHeader.Seq}, Ticks: {orderTarget.OrderProfile.Ticks}, Quantity: {orderTarget.OrderProfile.Quantity})");
        }
        ref OrderState orderState = ref TryGetOrderState(orderTarget.OrderHeader.OrderId, out bool found);

        OrderProfile targetProfile = orderTarget.OrderProfile;
        orderRejectedReasons = new Bitset64();

        if (found)
        {
            if (orderTarget.OrderTargetAction == OrderTargetAction.Create)
            {
                throw new Exception("Can not create a found order!");
            }

            if (orderState.OrderHeader.OrderId == Debug.OrderId)
            {
                Console.WriteLine($"ExecutionSimulator.Target.Found");
            }

            if (orderState.OrderHeader.Seq >= orderTarget.OrderHeader.Seq)
            {
                if (orderState.OrderHeader.OrderId == Debug.OrderId)
                {
                    Console.WriteLine($"ExecutionSimulator.Target.Found(InvalidSeq)");
                }
                orderRejectedReasons.Set((int)OrderRejectedReason.SeqOutOfOrder);
            }


            if (!RiskLayer.MaySend(TradingStatus, orderTarget.Venue, orderTarget.OrderTargetAction))
            {
                if (orderState.OrderHeader.OrderId == Debug.OrderId)
                {
                    Console.WriteLine($"ExecutionSimulator.Target.Found(Closed)");
                }
                orderRejectedReasons.Set((int)OrderRejectedReason.NotInSession);
            }

            if (!IsOrderHere(in orderState))
            {
                if (orderState.OrderHeader.OrderId == Debug.OrderId)
                {
                    Console.WriteLine($"ExecutionSimulator.Target.Found(InstrumentMismatch)");
                }
                orderRejectedReasons.Set((int)OrderRejectedReason.InstrumentIdNotValid);
            }

            // A refused target changes nothing, a cancel included: an exchange rejects or applies, never both.
            if (!orderRejectedReasons.IsEmpty)
                return orderState;

            orderState.OrderHeader.Seq = orderTarget.OrderHeader.Seq;

            OrderManager orderManager = orderState.OrderProfile.Side == Side.Sell ? Sells : Buys;
            OrderProfile stateProfile = orderState.OrderProfile;

            // Just cancel and skip other checks. An amend downsizing total quantity to at or below
            // the filled quantity is a cancel of the remainder, never a reject — Globex in-flight
            // mitigation. The amend's quantity is never applied: the terminal state keeps the order's
            // own profile (see the FIX-shape comment in Delete), exactly as CME reports it.
            if (orderTarget.OrderTargetAction == OrderTargetAction.Cancel || targetProfile.Sign * (targetProfile.Quantity - orderState.QuantityFilled) <= 0)
            {
                if (orderState.OrderHeader.OrderId == Debug.OrderId)
                {
                    Console.WriteLine($"ExecutionSimulator.Target.Found(Delete)");
                }
                Delete(ref orderState, orderManager);
                return orderState;
            }

            // Reduce or Replace: the simulator tells the two apart from its own state below.


            if (stateProfile == targetProfile)
            {
                if (orderState.OrderHeader.OrderId == Debug.OrderId)
                {
                    Console.WriteLine($"ExecutionSimulator.Target.Found(TargetIsActive)");
                }
                orderRejectedReasons.Set((int)OrderRejectedReason.TargetIsActive);
            }

            if (stateProfile.Side != targetProfile.Side)
            {
                if (orderState.OrderHeader.OrderId == Debug.OrderId)
                {
                    Console.WriteLine($"ExecutionSimulator.Target.Found(InvalidOrderProfile)");
                }
                orderRejectedReasons.Set((int)OrderRejectedReason.SideNotValid);
            }

            if (!orderRejectedReasons.IsEmpty)
                return orderState;



            int quantityDelta = targetProfile.Sign * (targetProfile.Quantity - stateProfile.Quantity);

            if (quantityDelta > 0 || targetProfile.Ticks != stateProfile.Ticks)
            {
                if (orderState.OrderHeader.OrderId == Debug.OrderId)
                {
                    Console.WriteLine($"ExecutionSimulator.Target.Found(Reprice)");
                }
                Reprice(ref orderState, orderManager, targetProfile);
                return orderState;
            }

            if (quantityDelta < 0)
            {
                if (orderState.OrderHeader.OrderId == Debug.OrderId)
                {
                    Console.WriteLine($"ExecutionSimulator.Target.Found(Reduce)");
                }
                Reduce(ref orderState, orderManager, targetProfile);
                return orderState;
            }

            throw new InvalidOperationException("Unreachable code");
        }
        else
        {
            if (!IsOrderEmpty(in orderState) && orderTarget.OrderTargetAction == OrderTargetAction.Create)
                throw new InvalidOperationException($"ExecutionSimulator({InstrumentDetails.Symbol}) can not Create New OrderState for ClientOrderId {orderTarget.OrderHeader.OrderId}. its order row is occupied by ClientOrderId {orderState.OrderHeader.OrderId}.");

            if (orderTarget.OrderHeader.OrderId == Debug.OrderId)
            {
                Console.WriteLine($"ExecutionSimulator.Target.Missed");
            }

            if (!RiskLayer.MaySend(TradingStatus, orderTarget.Venue, orderTarget.OrderTargetAction))
            {
                if (orderState.OrderHeader.OrderId == Debug.OrderId)
                {
                    Console.WriteLine($"ExecutionSimulator.Target.Missed(ExchangeIsClosed)");
                }
                orderRejectedReasons.Set((int)OrderRejectedReason.NotInSession);
            }

            if (orderTarget.OrderTargetAction == OrderTargetAction.Create)
            {
                ref ulong minClientOrderId = ref _minClientOrderId[orderTarget.OrderHeader.OrderId.ClientId];
                if (orderTarget.OrderHeader.OrderId <= minClientOrderId)
                {
                    if (orderState.OrderHeader.OrderId == Debug.OrderId)
                    {
                        Console.WriteLine($"ExecutionSimulator.Target.Missed(DuplicateOrderId)");
                    }
                    orderRejectedReasons.Set((int)OrderRejectedReason.ClientOrderIdOutOfOrder);
                }
                minClientOrderId = Math.Max(minClientOrderId, orderTarget.OrderHeader.OrderId);

            }
            else
            {
                if (orderState.OrderHeader.OrderId == Debug.OrderId)
                {
                    Console.WriteLine($"ExecutionSimulator.Target.Missed(OrderNotFound)");
                }
                orderRejectedReasons.Set((int)OrderRejectedReason.OrderNotFound);
            }


            if (targetProfile.Quantity == 0)
            {
                if (orderState.OrderHeader.OrderId == Debug.OrderId)
                {
                    Console.WriteLine($"ExecutionSimulator.Target.Missed(InvalidOrderProfile)");
                }
                orderRejectedReasons.Set((int)OrderRejectedReason.QuantityNotValid);
                orderRejectedReasons.Set((int)OrderRejectedReason.SideNotValid);
            }

            if (!orderRejectedReasons.IsEmpty)
                return orderState;

            OrderManager orderManager = targetProfile.Side == Side.Sell ? Sells : Buys;
            // Init OrderState 
            orderState = new OrderState()
            {
                OrderHeader = orderTarget.OrderHeader,
                TimeInForce = orderTarget.TimeInForce,
                QuantityFilled = 0,
                QuantityAhead = -1,   // no real position: OnQueuePosition always sends the first one, since the server's InFlight seed is the book quantity, not ours
                OrderStateStatus = OrderStateStatus.Active,
                OrderStateReason = OrderStateReason.Acked,
                OrderProfile = targetProfile,
            };
            orderState.OrderHeader.ExchangeTimestamp = Clock.Now;
            orderState.OrderHeader.NicTimestamp = new Timestamp(0); // will be set when order is enqueued

            Enqueue(ref orderState, orderManager, targetProfile);
            return orderState;
        }
    }


}

public static class Debug
{
    public static ulong OrderId = 0;
}

public class ExchangeSimulator
{
    public bool MaskCrossed { get; set; } = true;
    public bool MaskTaken { get; set; } = true;
    // A user maker fill leaves the market queue it displaced as Ghost; false = the feed removes what really filled (see spec.txt).
    public bool MaskMade { get; set; } = true;
    // With our own live orders taken out of the feed: a trade that filled one of them while it was the best price on its side still
    // fills our simulated orders; false = it never happened, the fills we only got by being there (see Spec.md "Own orders").
    public bool IsOwnInsideTradeKept { get; set; } = true;
    internal FastArrayPool<byte> ByteArrayPool = new FastArrayPool<byte>();

    // The exchange's own state of every order, by order row (Context.GetOrderRow): one array for all instruments, since a row is one order's at a time
    private readonly OrderState[] _orderStates;
    internal ref OrderState GetOrderState(OrderId orderId) => ref _orderStates[ServerSimulator.ServerContext.GetOrderRow(orderId)];
    internal Span<OrderState> OrderStates => _orderStates.AsSpan(0, OrderIdAllocator.ManualOrderRowsCapacity + ServerSimulator.ServerHeader.AlgoOrderRowsCount);   // the rows handed out

    private readonly InstrumentSimulator[] _instrumentSimulators;
    public InstrumentSimulator GetInstrument(int instrumentId)
    {
        InstrumentSimulator instrumentSimulator = _instrumentSimulators[instrumentId];
        if (instrumentSimulator == null)
            throw new ArgumentOutOfRangeException(nameof(instrumentId));
        return instrumentSimulator;
    }
    private readonly ByteQueue _byExchangeTimestamp = new ByteQueue(64 * 4096);

    public DataSimulator DataSimulator { get; }
    public ServerSimulator ServerSimulator { get; }
    public ExchangeSimulator(ServerSimulator serverSimulator)
    {
        ServerSimulator = serverSimulator;
        DataSimulator = new DataSimulator("ExchangeSimulator" + "Data", this);
        _instrumentSimulators = new InstrumentSimulator[ServerSimulator.ServerHeader.InstrumentIdsCapacity];
        _orderStates = new OrderState[serverSimulator.ServerContext.OrderRowsCapacity];
        Clock.Interject += OnInterject;
        Clock.TickTock += OnTickTock;
    }

    public void OnMarketByPrice(in MarketByPrice mbp, ReadOnlySpan<byte> src)
    {
        InstrumentSimulator instrumentSimulator = _instrumentSimulators[mbp.TickHeader.InstrumentId];
        instrumentSimulator.BeginRecordedEvent(in mbp.TickHeader);
        instrumentSimulator.OnMarketByPrice(in mbp, src);
        instrumentSimulator.EndRecordedEvent();
    }

    public void OnMarketByOrder(in MarketByOrder mbo, ReadOnlySpan<byte> src)
    {
        InstrumentSimulator instrumentSimulator = _instrumentSimulators[mbo.TickHeader.InstrumentId];
        instrumentSimulator.BeginRecordedEvent(in mbo.TickHeader);
        instrumentSimulator.OnMarketByOrder(in mbo, src);
        instrumentSimulator.EndRecordedEvent();
    }

    public void OnTrade(in Trade trade, ReadOnlySpan<byte> src)
    {
        InstrumentSimulator instrumentSimulator = _instrumentSimulators[trade.TickHeader.InstrumentId];
        instrumentSimulator.BeginRecordedEvent(in trade.TickHeader);
        instrumentSimulator.OnTrade(in trade, src);
        instrumentSimulator.EndRecordedEvent();
    }

    public void OnTick(ref Tick tick)
    {
        if (tick.TickHeader.TickType != TickType.GenericTick)
        {
            throw new NotSupportedException($"ExchangeSimulator.OnTick does not support TickType {tick.TickHeader.TickType}");
        }
        else if (tick.TickHeader.GenericTickType == GenericTickType.TradingStatus)
        {
            _instrumentSimulators[tick.TickHeader.InstrumentId].OnRecordedTradingStatus(ref Unsafe.As<Tick, TradingStatusUpdate>(ref tick));
        }
        else
        {
            ServerSimulator.FromExchangeToNicToClient_Tick(ref tick);
        }
    }

    public void FromClientToExchange_OrderTarget(in OrderTarget orderTarget)
    {
        Span<byte> dst = _byExchangeTimestamp.Enqueue(Unsafe.SizeOf<OrderTarget>() + Unsafe.SizeOf<Timestamp>());
        ref Timestamp exchangeTimestamp = ref MemoryMarshal.AsRef<Timestamp>(dst);
        dst = dst.Slice(Unsafe.SizeOf<Timestamp>());
        MemoryMarshal.Write(dst, in orderTarget);

        ref OrderTarget orderTargetCopy = ref MemoryMarshal.AsRef<OrderTarget>(dst);
        exchangeTimestamp = orderTargetCopy.OrderHeader.NicTimestamp.AddMicroseconds(ServerSimulator.FromExchangeToNicToClientLatency);
        orderTargetCopy.OrderHeader.ExchangeTimestamp = exchangeTimestamp;   // Why no offer: the pass that follows the server's read at the same instant offers this queue's head (see spec.txt)
    }


    // True only when this call built the simulator; the server allocates once per client, so repeats return false.
    public bool Allocate(InstrumentDetails details, int instrumentId)
    {
        if (_instrumentSimulators[instrumentId] != null)
            return false;

        DataSimulator.Subscribe(details.Symbology, instrumentId);
        _instrumentSimulators[instrumentId] = new InstrumentSimulator(this, details, instrumentId);
        return true;
    }

    private void OnInterject(Timestamp timestamp)
    {
        if (_byExchangeTimestamp.TryPeek(out Span<byte> src))
        {
            Clock.OnInterject(MemoryMarshal.Read<Timestamp>(src));
        }
        DataSimulator.OnInterject(timestamp);
    }
    private void OnTickTock(Timestamp timestamp)
    {
        DataSimulator.OnTickTock(timestamp);

        while (_byExchangeTimestamp.TryPeek(out Span<byte> src) && MemoryMarshal.AsRef<Timestamp>(src) <= timestamp)
        {
            /*
            if (DataSimulator.TryPeek(out Timestamp nextData))
            {
                ref Timestamp nextTarget = ref MemoryMarshal.AsRef<Timestamp>(src);
                Duration queue = nextData - nextTarget;
                if (queue < Duration.FromMicroseconds(ServerSimulator.ExchangeOrderQueueLatency))
                {
                    nextTarget = nextTarget.AddDuration(queue).AddMicroseconds(5);
                    break;
                }
            }
            */
            src = src.Slice(Unsafe.SizeOf<Timestamp>());
            ref readonly OrderTarget orderTarget = ref MemoryMarshal.AsRef<OrderTarget>(src);
            OnOrderTarget(in orderTarget);
            _byExchangeTimestamp.Dequeue();
        }
    }

    public void CancelAllOrders(int clientId)
    {
        foreach (InstrumentSimulator instrumentSimulator in _instrumentSimulators)
        {
            instrumentSimulator?.CancelAllOrders(clientId);
        }
    }

    private void OnOrderTarget(in OrderTarget orderTarget)
    {
        if (orderTarget.OrderHeader.OrderId == Debug.OrderId)
        {
            Console.WriteLine();
        }

        InstrumentSimulator instrumentExecutionSimulator = _instrumentSimulators[ServerSimulator.ServerContext.GetInstrumentId(orderTarget.OrderHeader.OrderId)];
        OrderState orderState = instrumentExecutionSimulator.Target(in orderTarget, out Bitset64 orderRejectedReasons);

        if (orderTarget.OrderHeader.OrderId == Debug.OrderId)
        {
            Console.WriteLine($"ExecutionSimulator.Target.OrderState(ClientOrderId: {orderState.OrderHeader.OrderId}, Client: {orderState.OrderHeader.OrderId.ClientId}, Status:{orderState.OrderStateStatus}, Seq: {orderState.OrderHeader.Seq}, Ticks: {orderState.OrderProfile.Ticks}, WorkingQuantity: {orderState.OrderProfile.Quantity - orderState.QuantityFilled}, Quantity: {orderState.OrderProfile.Quantity}, QuantityFilled: {orderState.QuantityFilled})");
        }

        if (!orderRejectedReasons.IsEmpty)
        {
            orderTarget.NewOrderRejected(orderRejectedReasons, OrderRejectedSource.Exchange, out OrderRejected orderRejected);

            ServerSimulator.FromExchangeToNicToClient_OrderRejected(in orderRejected);
        }
    }

}



public class ServerSimulator
{

    // Primary constructor parameters are *in scope* throughout the class.
    public FileSystemPath ServerName { get; }
    public ref readonly ServerHeader ServerHeader => ref _server.Context.ServerHeader.GetRef();

    // One FIFO per instrument per channel: market data (MDP) and execution reports (iLink) travel separate paths; see spec.txt.
    private readonly DelayChannel _marketData;
    private readonly DelayChannel _execution;

    // One path from the exchange to the client: per instrument, a FIFO of messages each headed by the time it arrives. A queue is made at
    // the instrument's first message, so an instrument that is only in use costs nothing. Clock thread.
    private sealed class DelayChannel(int instrumentIdsCapacity)
    {
        private readonly ByteQueue?[] _byteQueues = new ByteQueue?[instrumentIdsCapacity];
        public IdSet BusyInstrumentIds { get; } = new(instrumentIdsCapacity);   // the instruments with a message queued

        public ByteQueue GetByteQueue(int instrumentId) => _byteQueues[instrumentId]!;   // of a busy instrument

        // Queues length bytes for the instrument and marks it for OnInterject/OnTickTock; the caller fills them.
        public Span<byte> Enqueue(int instrumentId, int length)
        {
            BusyInstrumentIds.Set(instrumentId);
            return (_byteQueues[instrumentId] ??= new ByteQueue(16 * 4096)).Enqueue(length);
        }
    }

    // Everything the server does — sockets, context, risk, instrument rings, audit — lives in Server
    // and is shared with the realtime C++ build. This class only supplies the timing around it:
    //
    //   exchange -> _marketData / _execution -> ServerSimulator -> Server -> socket -> client
    //   client   -> socket -> Server -> ServerSimulator -> _byExchangeTimestamp -> exchange
    //
    // so the client->server leg is instant (Server.ReadExecution/ReadAdmin are called directly) and
    // only the exchange->client leg is delayed.
    private readonly Server _server;

    public bool OverrideNicTimestamp { get; set; } = false;

    // from exchange event to nic, include SendingDelay + Wire
    public int FromExchangeToNicLatency { get; set; } = 100; 

    // Worst case How long it takes to parse a message
    public int FromNicToClientLatency { get; set; } = 100; 
    public int FromExchangeToNicToClientLatency => FromExchangeToNicLatency + FromNicToClientLatency;

    public Server Server => _server;
    public ServerContext ServerContext => _server.Context;

    private const int ServerCoreGroupId = 1; // the single trading CoreGroup all sim instruments use

    public ExchangeSimulator ExchangeSimulator { get; }
    private readonly Func<Instrument, Quote> _getTopOfBook;   // reads the simulated exchange's own books, for an implied quote

    public ServerSimulator(FileSystemPath serverName, bool startLogginServer = false)
    {
        ServerName = serverName;
        Console.WriteLine($"Server Simulator Running PID: {Environment.ProcessId}");
        ServerHeader serverHeader = new ServerHeader()
        {
            ServerName = new String256(ServerName),
        };
        serverHeader.CoreGroupIds.Set(0); // admin / housekeeping channel
        serverHeader.CoreGroupIds.Set(ServerCoreGroupId); // single trading CoreGroup (all sim instruments)

        // Must be up before Server's constructor, which connects its .server and .audit sockets to it.
        if (startLogginServer)
        {
            StartLoggingServer(Provider.Context.GetLoggingServerDirectoryPath(ServerName));
        }

        // The context loads CoreGroups from static JSON files; seed the trading one as "Simulation" if nobody has written it. No cores, a simulation never pins.
        string coreGroupPath = Provider.Context.GetCoreGroupFilePath(ServerName, "Simulation").ToString();
        if (!File.Exists(coreGroupPath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(coreGroupPath)!);
            File.WriteAllText(coreGroupPath, Json.Serialize(new CoreGroup { CoreGroupName = "Simulation", CoreGroupId = ServerCoreGroupId }));
        }

        // Server publishes the header, opens the context, sockets, audit and risk layer.
        _server = new Server(in serverHeader);

        ExchangeSimulator = new ExchangeSimulator(this);
        _getTopOfBook = instrument => instrument.GetTopOfBook(in ExchangeSimulator.GetInstrument(instrument.InstrumentId).MarketByPrice64);

        _marketData = new DelayChannel(ServerHeader.InstrumentIdsCapacity);
        _execution = new DelayChannel(ServerHeader.InstrumentIdsCapacity);

        // Outbound leg: Server validates, and only a target that passes risk reaches the exchange —
        // where ExchangeSimulator applies ExchangeOrderQueueLatency in its own queue.
        _server.OrderTarget += ExchangeSimulator.FromClientToExchange_OrderTarget;

        // Server cancels the dead client's book itself; the exchange has to drop its resting orders.
        _server.ClientClosed += ExchangeSimulator.CancelAllOrders;

        // Fires once per instrument, on first allocation, before any client is attached to it.
        _server.AllocateInstrument += OnServerAllocateInstrument;

        InstrumentDetails.GetInstrumentDetails = symbol => _instrumentDetailsBySymbol[symbol];

        Clock.Interject += OnInterject;
        Clock.TickTock += OnTickTock;

        Init();

        // After Init: the clock's start runs its handlers in order, and Init's waits until the clients have allocated their instruments.
        // Why only a backtest: live, CalendarPublisher publishes; the rings are cleared since an earlier run's may still be mapped (see Spec.md "Calendar")
        if (Clock.Mode == ClockMode.Simulation)
        {
            CalendarRings calendarRings = new(ServerContext, Access.Write);
            calendarRings.Clear();
            new CalendarPublisher(ServerContext, calendarRings);
        }
    }
    public bool OpenConsoleForLogger { get; set; } = false;
    private void StartLoggingServer(string loggingName)
    {
        try
        {
            string[] args = new string[] { loggingName, Environment.ProcessId.ToString() };
            Console.WriteLine($"ServerSimulator launching LoggingServer...");
            Tools.Process.Start("Logging", args, OpenConsoleForLogger);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Failed to start LoggingServer: {ex.Message}");
        }
    }

    // One timetable per exchange (XCME, XCBT, ...), made the first time one of its instruments is allocated.
    public Dictionary<string, SessionManager> SessionManagerByExchange { get; } = new Dictionary<string, SessionManager>();

    // Server has already allocated the instrument and opened its broadcast ring; all that is left is
    // to give the exchange sim a matching book to match against, and to drive its TradingStatus from its exchange's session.
    private void OnServerAllocateInstrument(AllocateInstrument allocateInstrument)
    {
        if (!_instrumentDetailsByInstrumentHeaderId.TryGetValue(allocateInstrument.InstrumentHeaderId, out InstrumentDetails details))
            return;
        if (!ExchangeSimulator.Allocate(details, allocateInstrument.InstrumentId))
            return;   // allocated earlier for another client: already wired to its exchange

        string exchange = details.Definition.Exchange.ToString();
        if (!SessionManagerByExchange.TryGetValue(exchange, out SessionManager? sessionManager))
        {
            sessionManager = new SessionManager(Session.CME);
            SessionManagerByExchange[exchange] = sessionManager;
        }
        InstrumentSimulator instrumentSimulator = ExchangeSimulator.GetInstrument(allocateInstrument.InstrumentId);
        sessionManager.Changed += timestamp => instrumentSimulator.OnSessionChanged(timestamp, sessionManager.IsInSession ? TradingStatus.Open : TradingStatus.Closed);
        // Before the clock starts, SessionManager's start-of-clock check raises Changed; after, send the current state now.
        if (Clock.IsRunning)
            instrumentSimulator.OnSessionChanged(Clock.Now, sessionManager.IsInSession ? TradingStatus.Open : TradingStatus.Closed);
    }

    


    // The fill carries the exchange and NIC times of the market event that reports it, delivered as that event is (see spec.txt).
    public void FromExchangeToNicToClient_Fill(in OrderState orderState, ulong fillId, int ticks, int quantity, FillType fillType, Timestamp eventExchangeTimestamp, Timestamp eventNicTimestamp)
    {
        if (orderState.OrderHeader.OrderId == Debug.OrderId)
        {
            Console.WriteLine($"                ExecutionSimulator.FromExchangeToNic_Fill(ClientOrderId: {orderState.OrderHeader.OrderId}, FillId: {fillId}, Ticks: {ticks}, Quantity: {quantity}, FillType: {fillType})");
        }

        ref readonly PositionHeader positionHeader = ref ServerContext.GetPositionHeader(orderState.OrderHeader.OrderId).GetReadonlyRef();
        int instrumentId = positionHeader.InstrumentId;
        Instrument instrument = ServerContext.GetInstrument(instrumentId);

        // The order's own fill plus one per leg for a legged instrument. The order's own fill is the
        // real fill for an outright, and the accounting/volume fill on the spread row for a spread.
        int fillCount = 1 + (instrument.IsLegged ? instrument.Legs.Length : 0);

        // One ER, one entry: [Timestamp][OrderState][Fill × fillCount]. OrderState leads so the
        // release site dispatches on it; its OrderStateReason.Fill says trailing fills follow, and
        // the entry length gives their count. Server.OnFill applies the whole set atomically.
        Timestamp exchangeTimestamp = eventExchangeTimestamp;
        Span<byte> dst = _execution.Enqueue(instrumentId, Unsafe.SizeOf<Timestamp>() + Unsafe.SizeOf<OrderState>() + fillCount * Unsafe.SizeOf<Fill>());
        Timestamp nicTimestamp = NewClientNicTimestamp(eventExchangeTimestamp, eventNicTimestamp);
        MemoryMarshal.AsRef<Timestamp>(dst) = nicTimestamp;
        dst = dst.Slice(Unsafe.SizeOf<Timestamp>());

        ref OrderState pairedOrderState = ref MemoryMarshal.AsRef<OrderState>(dst);
        pairedOrderState = orderState;
        pairedOrderState.OrderHeader.NicTimestamp = nicTimestamp;

        Span<Fill> fills = MemoryMarshal.Cast<byte, Fill>(dst.Slice(Unsafe.SizeOf<OrderState>()));

        OrderId orderId = orderState.OrderHeader.OrderId;
        int orderSeq = orderState.OrderHeader.Seq;
        Timestamp fillNicTimestamp = nicTimestamp;

        void emplaceFill(ref Fill fill, OrderId fillOrderId, double legPrice, int legQuantity)
        {
            // In-place over raw ring memory: run the field initializers or the wire type byte
            // (Header) is recycled garbage and every downstream reader misdispatches.
            fill = new Fill()
            {
                OrderHeader = new()
                {
                    OrderId = fillOrderId,
                    ExchangeTimestamp = exchangeTimestamp,
                    NicTimestamp = fillNicTimestamp,
                    Seq = orderSeq,
                },
                FillId = fillId,
                FillType = fillType,
                Price = legPrice,
                Quantity = legQuantity,
            };
        }

        // fills[0]: the order's own fill (spread price/quantity for a spread — accounting only).
        emplaceFill(ref fills[0], orderId, instrument.TicksToPrice(ticks), quantity);

        // Leg fills — case by case, because each legged type prices its legs differently. Spread only.
        if (instrument.IsLegged)
        {
            ReadOnlySpan<InstrumentLeg> legs = instrument.Legs;

            // Anchor legs 1..N-1 at their market mid (tick-aligned prices), through the spreads too: a far
            // month's own book can be empty (see Spec.md "Implied quote"). Derive leg 0 EXACTLY
            // so Σ wᵢ·legPriceᵢ reproduces the traded spread price. The derived price is often finer
            // than the leg's trading grid — that is why Fill carries a price, not ticks.
            ServerContext.BuildInstruments();
            Span<double> legPrices = stackalloc double[legs.Length];
            double residual = instrument.TicksToPrice(ticks);
            for (int legIndex = 1; legIndex < legs.Length; legIndex++)
            {
                Instrument anchorLeg = ServerContext.GetInstrument(legs[legIndex].InstrumentId);
                bool isQuoted = anchorLeg.TryGetImpliedQuote(_getTopOfBook, out ImpliedQuote impliedQuote);
                double midPrice = isQuoted ? impliedQuote.MidPrice : ExchangeSimulator.GetInstrument(anchorLeg.InstrumentId).GetQuote().MidPrice;   // linked to nothing quoted: its own book, whatever it shows
                legPrices[legIndex] = anchorLeg.RoundPrice(midPrice);
                residual -= legs[legIndex].Weight * legPrices[legIndex];
            }
            legPrices[0] = residual / legs[0].Weight;

            for (int legIndex = 0; legIndex < legs.Length; legIndex++)
                emplaceFill(ref fills[1 + legIndex], orderId.NewLegOrderId(positionHeader.LegPositionIds[legIndex]), legPrices[legIndex], quantity * legs[legIndex].Weight);
        }
    }

    public void FromExchangeToNicToClient_OrderState(in OrderState orderState)
    {
        if (orderState.OrderHeader.OrderId == Debug.OrderId)
        {
            Console.WriteLine($"                ExecutionSimulator.FromExchangeToNic_OrderState(ClientOrderId: {orderState.OrderHeader.OrderId}, Client: {orderState.OrderHeader.OrderId.ClientId}, Status:{orderState.OrderStateStatus}, Seq: {orderState.OrderHeader.Seq}, Ticks: {orderState.OrderProfile.Ticks}, WorkingQuantity: {orderState.OrderProfile.Quantity - orderState.QuantityFilled}, Quantity: {orderState.OrderProfile.Quantity}, QuantityFilled: {orderState.QuantityFilled})");
        }

        ReadOnlySpan<byte> src = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(in orderState, 1));
        Span<byte> dst = _execution.Enqueue(ServerContext.GetInstrumentId(orderState.OrderHeader.OrderId), Unsafe.SizeOf<OrderState>() + Unsafe.SizeOf<Timestamp>());
        ref Timestamp nicTimestamp = ref MemoryMarshal.AsRef<Timestamp>(dst);
        nicTimestamp = NewEngineClientNicTimestamp(ServerContext.GetInstrumentId(orderState.OrderHeader.OrderId));
        dst = dst.Slice(Unsafe.SizeOf<Timestamp>());
        src.CopyTo(dst);
        MemoryMarshal.AsRef<OrderState>(dst).OrderHeader.NicTimestamp = nicTimestamp;
    }

    public void FromExchangeToNicToClient_OrderRejected(in OrderRejected orderRejected)
    {
        if (orderRejected.OrderHeader.OrderId == Debug.OrderId)
        {
            Console.WriteLine($"                ExecutionSimulator.FromExchangeToNic_OrderRejected(ClientOrderId: {orderRejected.OrderHeader.OrderId}, Client: {orderRejected.OrderHeader.OrderId.ClientId}, Reasons:{orderRejected.OrderRejectedReasonsString}, Seq: {orderRejected.OrderHeader.Seq}, Ticks: {orderRejected.OrderProfile.Ticks}, Quantity: {orderRejected.OrderProfile.Quantity}");
        }

        ReadOnlySpan<byte> src = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(in orderRejected, 1));
        Span<byte> dst = _execution.Enqueue(ServerContext.GetInstrumentId(orderRejected.OrderHeader.OrderId), Unsafe.SizeOf<OrderRejected>() + Unsafe.SizeOf<Timestamp>());
        ref Timestamp nicTimestamp = ref MemoryMarshal.AsRef<Timestamp>(dst);
        nicTimestamp = NewEngineClientNicTimestamp(ServerContext.GetInstrumentId(orderRejected.OrderHeader.OrderId));
        dst = dst.Slice(Unsafe.SizeOf<Timestamp>());
        src.CopyTo(dst);
        MemoryMarshal.AsRef<OrderRejected>(dst).OrderHeader.NicTimestamp = nicTimestamp;
    }



    public void FromExchangeToNicToClient_AheadOfOrder(AheadOfOrder aheadOfOrder)
    {
        ReadOnlySpan<byte> src = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(in aheadOfOrder, 1));
        OrderId orderId = aheadOfOrder.ClientOrderId;
        Span<byte> dst = _execution.Enqueue(ServerContext.GetInstrumentId(orderId), Unsafe.SizeOf<AheadOfOrder>() + Unsafe.SizeOf<Timestamp>());
        ref Timestamp nicTimestamp = ref MemoryMarshal.AsRef<Timestamp>(dst);
        nicTimestamp = NewEngineClientNicTimestamp(ServerContext.GetInstrumentId(orderId));
        dst = dst.Slice(Unsafe.SizeOf<Timestamp>());
        src.CopyTo(dst);
    }

    // The NIC time a market event, or the maker fill it causes, reaches the client: the recorded NIC plus the NIC-to-client leg, or with
    // OverrideNicTimestamp the exchange time plus both legs. One formula, so a maker fill and its trade print arrive together (see spec.txt).
    private Timestamp NewClientNicTimestamp(Timestamp exchangeTimestamp, Timestamp nicTimestamp) =>
        OverrideNicTimestamp ? exchangeTimestamp.AddMicroseconds(FromExchangeToNicToClientLatency) : nicTimestamp.AddMicroseconds(FromNicToClientLatency);

    // When a message the matching engine sends now (an ack, cancel, reject or queue update) reaches the client: the instrument's engine NIC time,
    // delivered as a market event is, so it lags as the feed does (see spec.txt).
    private Timestamp NewEngineClientNicTimestamp(int instrumentId) =>
        NewClientNicTimestamp(Clock.Now, ExchangeSimulator.GetInstrument(instrumentId).NewEngineNicTimestamp());

    public void FromExchangeToNicToClient_MarketByPrice(ref MarketByPrice mbp, ReadOnlySpan<byte> src)
    {
        Timestamp nicTimestamp = NewClientNicTimestamp(mbp.TickHeader.ExchangeTimestamp, mbp.TickHeader.NicTimestamp);
        mbp.TickHeader.NicTimestamp = nicTimestamp;

        Span<byte> dst = _marketData.Enqueue(mbp.TickHeader.InstrumentId, src.Length + Unsafe.SizeOf<Timestamp>());
        ref Timestamp queueTimestamp = ref MemoryMarshal.AsRef<Timestamp>(dst);
        queueTimestamp = mbp.TickHeader.NicTimestamp;

        dst = dst.Slice(Unsafe.SizeOf<Timestamp>());
        src.CopyTo(dst);
    }
    public void FromExchangeToNicToClient_Tick(ref Tick tick)
    {
        Timestamp nicTimestamp = NewClientNicTimestamp(tick.TickHeader.ExchangeTimestamp, tick.TickHeader.NicTimestamp);
        tick.TickHeader.NicTimestamp = nicTimestamp;

        Span<byte> dst = _marketData.Enqueue(tick.TickHeader.InstrumentId, Unsafe.SizeOf<Tick>() + Unsafe.SizeOf<Timestamp>());
        ref Timestamp queueTimestamp = ref MemoryMarshal.AsRef<Timestamp>(dst);
        queueTimestamp = tick.TickHeader.NicTimestamp;

        dst = dst.Slice(Unsafe.SizeOf<Timestamp>());
        ReadOnlySpan<byte> src = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(in tick, 1));
        src.CopyTo(dst);

    }

    // Sends one trade to the client: one aggressor's lots at each price, as the live server gets it (see spec.txt "A trade moves the book").
    public void FromExchangeToNicToClient_Trade(in TickHeader tickHeader, AggressorSide aggressorSide, ReadOnlySpan<Level> levels)
    {
        Timestamp nicTimestamp = NewClientNicTimestamp(tickHeader.ExchangeTimestamp, tickHeader.NicTimestamp);

        Span<byte> dst = _marketData.Enqueue(tickHeader.InstrumentId, Trade.SizeOf(levels.Length) + Unsafe.SizeOf<Timestamp>());
        ref Timestamp queueTimestamp = ref MemoryMarshal.AsRef<Timestamp>(dst);
        queueTimestamp = nicTimestamp;

        dst = dst.Slice(Unsafe.SizeOf<Timestamp>());
        ref Trade trade = ref MemoryMarshal.AsRef<Trade>(dst);
        trade = new Trade(tickHeader.InstrumentId, tickHeader.ExchangeTimestamp, tickHeader.SendingTimestamp, nicTimestamp, aggressorSide, levels.Length);
        levels.CopyTo(trade.LevelsAsSpan(dst));
    }


    private readonly HashMap<string, InstrumentDetails> _instrumentDetailsBySymbol = new HashMap<string, InstrumentDetails>();
    private readonly HashMap<int, InstrumentDetails> _instrumentDetailsByInstrumentHeaderId = new HashMap<int, InstrumentDetails>();
    private readonly HashMap<string, int> _instrumentHeaderIdBySymbol = new HashMap<string, int>();


    /// Publishes one instrument, once. The caller sorts, as for Server.OnInstrumentHeader: legs before their spread, a product's spreads nearest first.
    public void OnInstrumentDetails(InstrumentDetails instrumentDetails)
    {
        if (_instrumentDetailsBySymbol.TryAdd(instrumentDetails.Symbology.Symbol, instrumentDetails))
        {
            int instrumentHeaderId = _instrumentDetailsByInstrumentHeaderId.Count;
            _instrumentDetailsByInstrumentHeaderId.TryAdd(instrumentHeaderId, instrumentDetails);
            _instrumentHeaderIdBySymbol.TryAdd(instrumentDetails.Symbology.Symbol, instrumentHeaderId);

            InstrumentHeader instrumentHeader = instrumentDetails.NewInstrumentHeader(instrumentHeaderId, ServerCoreGroupId, symbol => _instrumentHeaderIdBySymbol[symbol]);
            _server.OnInstrumentHeader(in instrumentHeader);
        }
    }

    // Sets each loaded future's front month (see spec.txt): front from its product's previous future's last trade until its own,
    // by last-trade dates alone. The value at the run's start is written at once; a flip inside the run is a reminder.
    private void SetFrontMonths(Timestamp begin)
    {
        // Step 1: each product's futures, in last-trade order (a product folder is loaded whole)
        Dictionary<string, List<int>> futureInstrumentHeaderIdsByProduct = new Dictionary<string, List<int>>();
        for (int instrumentHeaderId = 0; instrumentHeaderId < _instrumentDetailsByInstrumentHeaderId.Count; instrumentHeaderId++)
        {
            InstrumentDetails instrumentDetails = _instrumentDetailsByInstrumentHeaderId[instrumentHeaderId];
            if (instrumentDetails.Future == null)
                continue;
            string product = $"{instrumentDetails.Definition.Exchange} {instrumentDetails.Definition.Root}";
            if (!futureInstrumentHeaderIdsByProduct.TryGetValue(product, out List<int>? futureInstrumentHeaderIds))
                futureInstrumentHeaderIdsByProduct[product] = futureInstrumentHeaderIds = new List<int>();
            futureInstrumentHeaderIds.Add(instrumentHeaderId);
        }

        // Step 2: each future's window, from the previous future's last trade to its own
        foreach (List<int> futureInstrumentHeaderIds in futureInstrumentHeaderIdsByProduct.Values)
        {
            futureInstrumentHeaderIds.Sort(CompareByLastTrade);
            Timestamp _previousLastTradeTimestamp = Timestamp.MinValue;
            foreach (int instrumentHeaderId in futureInstrumentHeaderIds)
            {
                Timestamp lastTradeTimestamp = GetLastTradeTimestamp(instrumentHeaderId);
                SetFrontMonth(instrumentHeaderId, isFrontMonth: _previousLastTradeTimestamp <= begin && begin < lastTradeTimestamp);
                AddFrontMonthReminder(instrumentHeaderId, _previousLastTradeTimestamp, begin, isFrontMonth: true);
                AddFrontMonthReminder(instrumentHeaderId, lastTradeTimestamp, begin, isFrontMonth: false);
                _previousLastTradeTimestamp = lastTradeTimestamp;
            }
        }
    }

    private Timestamp GetLastTradeTimestamp(int instrumentHeaderId) => _instrumentDetailsByInstrumentHeaderId[instrumentHeaderId].Future!.Value.LastTradeTimestamp;

    // Last trade first; a tie keeps load order (the catalog's file order), as the catalog's own timeline did
    private int CompareByLastTrade(int leftInstrumentHeaderId, int rightInstrumentHeaderId)
    {
        int lastTradeComparison = GetLastTradeTimestamp(leftInstrumentHeaderId).CompareTo(GetLastTradeTimestamp(rightInstrumentHeaderId));
        return lastTradeComparison != 0 ? lastTradeComparison : leftInstrumentHeaderId.CompareTo(rightInstrumentHeaderId);
    }

    // A flip inside the run. Why bounded: a pending reminder past End would drag the last tick past End.
    private void AddFrontMonthReminder(int instrumentHeaderId, Timestamp timestamp, Timestamp begin, bool isFrontMonth)
    {
        if (timestamp <= begin || timestamp >= Clock.End)
            return;
        Clock.AddReminder(new Reminder(timestamp, reminderTimestamp => SetFrontMonth(instrumentHeaderId, isFrontMonth)));
    }

    // Publishes one future's front month, as every header change is written: read the row, change the copy, write it back.
    private void SetFrontMonth(int instrumentHeaderId, bool isFrontMonth)
    {
        ref SharedArrayEntry<InstrumentHeader> instrumentHeaderEntry = ref ServerContext.GetInstrumentHeader(instrumentHeaderId);
        InstrumentHeader changedInstrumentHeader = instrumentHeaderEntry.Read();
        changedInstrumentHeader.AsFuture().IsFrontMonth = isFrontMonth;
        instrumentHeaderEntry.Write(changedInstrumentHeader);
    }

    public void Init()
    {
        if (Clock.IsRunning)
            return;

        bool simReady = false;
        Clock.Started += begin =>
        {
            while (!simReady)
                X86BaseWrapper.Pause();
        };
        Thread thread = new Thread(() =>
        {
            Thread.CurrentThread.Name = $"{ServerName}.Init()";
            while (!Clock.IsRunning)
            {
                // Clients allocate their instruments before the clock starts, so this is the same
                // admin drain the run loop uses — unthrottled, because nothing else is happening yet.
                try
                {
                    _server.ReadAdmin();
                }
                catch (Exception exception)
                {
                    Clock.OnException(exception);   // simulation: the Clock's exceptions are wired into the AlertManager
                }
                X86BaseWrapper.Pause();
            }
            OnInterject(Timestamp.MinValue);
            simReady = true;
        });
        thread.Start();
    }

    public void Connect()
    {
        // Why here and not the constructor: the scenario loads every product after this call but before the clock starts,
        // and Init's own Started handler is registered first, so by ours the admin drain is done and every header is published.
        Clock.Started += SetFrontMonths;
        _server.Connect();
    }

    // interrupt the clock
    private Timestamp _lastAdminRead = Timestamp.MinValue;
    protected void OnInterject(Timestamp timestamp)
    {
        // Client -> socket -> Server, with no delay on this leg. Server validates each target and
        // fires OrderTarget, which is bound to ExchangeSimulator's own latency queue, so the only
        // delay on the way out is the exchange's.
        // Why re-tick now: what the server wrote back on reading (an InFlight, a refusal) is at the client already; without this a refused Create waits for the next market event (see spec.txt)
        if (_server.ReadExecution(ServerCoreGroupId))
            Clock.OnInterject(Clock.Now);

        // Admin is polled at most once a second: allocations happen in Init() before the clock runs,
        // and scanning every client's admin channel on each interject is pure cost during a backtest.
        if (_lastAdminRead.AddSeconds(1) <= timestamp)
        {
            _lastAdminRead = timestamp;
            _server.ReadAdmin();
        }

        Interject(_marketData);
        Interject(_execution);
    }

    // Clock keeps the minimum, so offering every head wakes it at the earliest NIC across all channels.
    private static void Interject(DelayChannel delayChannel)
    {
        foreach (int instrumentId in delayChannel.BusyInstrumentIds)
        {
            if (delayChannel.GetByteQueue(instrumentId).TryPeek(out Span<byte> src))
                Clock.OnInterject(MemoryMarshal.Read<Timestamp>(src));
        }
    }



    protected void OnTickTock(Timestamp now)
    {
        // Release everything the exchange sent whose NIC timestamp has now arrived. This is the only
        // delayed leg: from here on it is plain Server work, identical to what the realtime build does.
        ReleaseToServer(_marketData, now);
        ReleaseToServer(_execution, now);
    }

    // Drains each marked instrument's channel up to now, in FIFO order: an entry stamped earlier than one ahead of it waits for it, as on the wire.
    private void ReleaseToServer(DelayChannel delayChannel, Timestamp now)
    {
        foreach (int instrumentId in delayChannel.BusyInstrumentIds)
        {
            ByteQueue byteQueue = delayChannel.GetByteQueue(instrumentId);
            ReleaseToServer(byteQueue, now);
            if (byteQueue.IsEmpty)
                delayChannel.BusyInstrumentIds.Clear(instrumentId);
        }
    }

    private void ReleaseToServer(ByteQueue byClientTimestamp, Timestamp now)
    {
        while (byClientTimestamp.TryPeek(out Span<byte> src) && MemoryMarshal.AsRef<Timestamp>(src) <= now)
        {
            src = src.Slice(Unsafe.SizeOf<Timestamp>());
            byte type = src[0];
            switch (type)
            {
                case (byte)TickType.MarketByPriceUpdate:
                    ref readonly MarketByPrice update = ref MemoryMarshal.AsRef<MarketByPrice>(src);
                    _server.OnMarketByPrice(in update, src);
                    break;
                case (byte)TickType.GenericTick:
                    ref readonly Tick tick = ref MemoryMarshal.AsRef<Tick>(src);
                    _server.OnGenericTick(in tick);
                    break;
                case (byte)TickType.Trade:
                    ref readonly Trade trade = ref MemoryMarshal.AsRef<Trade>(src);
                    _server.OnTrade(in trade, src);
                    break;
                case (byte)OrderType.AheadOfOrder:
                    ref readonly AheadOfOrder aheadOfOrder = ref MemoryMarshal.AsRef<AheadOfOrder>(src);
                    _server.OnQuantityAhead(aheadOfOrder.ClientOrderId, aheadOfOrder.QuantityAhead, aheadOfOrder.QuantityBehind);
                    break;
                case (byte)OrderType.OrderState:
                    OrderState orderState = MemoryMarshal.Read<OrderState>(src);
                    if (orderState.OrderStateReason == OrderStateReason.Fill)
                    {
                        // A Fill state carries its fills in the same entry: the order's own fill plus
                        // one per leg for a legged instrument. The entry length gives the count.
                        Span<Fill> fills = MemoryMarshal.Cast<byte, Fill>(src.Slice(Unsafe.SizeOf<OrderState>()));
                        _server.OnFill(ref orderState, fills);
                    }
                    else
                    {
                        _server.OnOrderState(ref orderState);
                    }
                    break;
                case (byte)OrderType.OrderRejected:
                    OrderRejected orderRejected = MemoryMarshal.Read<OrderRejected>(src);
                    OnExchangeOrderRejected(ref orderRejected);
                    break;
                default: // unknown
                         // handle/skip
                    break;
            }
            byClientTimestamp.Dequeue();
        }
    }

    // Only the reject: Server.OnOrderRejected publishes a refused Create's Done/Rejected state itself, before the reject.
    private void OnExchangeOrderRejected(ref OrderRejected orderRejected)
    {
        _server.OnOrderRejected(ref orderRejected, "Rejected by Exchange");
    }

}
