using System;
using System.Runtime.CompilerServices;
using Data;
using Tools;

namespace Simulator;

/// One price's queue on an instrument that does not fill FIFO (see Spec.md "Pro rata matching"). It holds every resting order by itself,
/// recorded and ours together in time order, and shares each trade among all of them by the contract's rule. Each recorded order carries the
/// lots the recording says it has (SimOrder.RecordedQuantity) beside the lots it has here: more here is Ghost, a maker whose fill went to us;
/// fewer is what a trade took from it here and the recording has not taken yet, or never will. Backtests only, on the clock thread.
public sealed class MatchRuleQueueManager : QueueManager
{
    private readonly MatchRuleState _matchRuleState;
    private Timestamp _tradedExchangeTimestamp;   // the exchange event of the last print here: only within it is a removal that print's fill

    // Why the event's time: a print can be larger than the removals after it (it also met implied volume); what is left belongs to nobody
    private bool IsAwaitingRemovals => _traded > 0 && _tradedExchangeTimestamp == InstrumentSimulator.ExchangeEventTimestamp;

    // Why it waits: the print that filled our last order here leaves its Ghost only as the removals arrive
    public override bool IsSpent => base.IsSpent && !IsAwaitingRemovals;

    public MatchRuleQueueManager(int ticks, OrderManager orderManager, MatchRuleState matchRuleState) : base(ticks, orderManager)
    {
        _matchRuleState = matchRuleState;
    }

    /// The orders resting at seedTicks when the queue starts, oldest first.
    public override void SeedMarket(int seedTicks, int quantity)
    {
        foreach (Order order in _matchRuleState.Orders.EnumerateOrders(Side, seedTicks))
            AddMarketOrder(order.PriorityId, order.Level.Quantity);
    }

    /// Shares the trade's lots left at this price among the orders here. Same contract as the FIFO queue's.
    public override void OnTrade(bool isHistoricalTrade, in TickHeader tickHeader, Level level, ref int marketQuantityFilled, ref int userQuantityFilled, int ownFillQuantity = 0)
    {
        int quantityUnfilled = level.Quantity - marketQuantityFilled - userQuantityFilled;
        StackList<(ulong OrderId, int Quantity)> makerFills = new StackList<(ulong OrderId, int Quantity)>(stackalloc (ulong OrderId, int Quantity)[Orders.Count]);
        if (quantityUnfilled > 0)
        {
            // Step 1: each order's share
            ReadOnlySpan<int> fills = Allocate(quantityUnfilled);

            // Step 2: take it from each
            int _orderIndex = 0;
            foreach (ref NodeList<SimOrder>.Node node in Orders.Nodes)
            {
                ref SimOrder order = ref node.Item;
                int fill = fills[_orderIndex++];
                if (fill == 0)
                    continue;
                if (isHistoricalTrade || order.IsUserOrder)
                    InstrumentSimulator.AddTradeLevel(new Level(Ticks, fill));
                if (order.IsUserOrder)
                {
                    order.AmendTo(order.Quantity - fill);
                    UserQuantity -= fill;
                    userQuantityFilled += fill;
                    makerFills.Add((order.OrderId, fill * Sign));
                }
                else
                {
                    SetMarketOrder(ref order, order.Quantity - fill, order.RecordedQuantity);
                    marketQuantityFilled += fill;
                }
                if (order.Quantity == 0)
                    Orders.Remove(in node);
            }
        }

        // Step 3: with MaskMade the recording's removals for this print are skipped, so a maker whose fill went to us stays as Ghost (see Spec.md)
        if (isHistoricalTrade && level.Ticks == Ticks && InstrumentSimulator.ExchangeSimulator.MaskMade)
        {
            _traded = (IsAwaitingRemovals ? _traded : 0) + level.Quantity - ownFillQuantity;
            _tradedExchangeTimestamp = InstrumentSimulator.ExchangeEventTimestamp;
        }
        foreach ((ulong orderId, int quantity) in makerFills)
            InstrumentSimulator.Make(orderId, Ticks, quantity, in tickHeader);
        PublishQuantityAhead();
    }

    // Each order's share of quantity lots by the contract's rule, oldest order first; counts what the top order step gave against its maximum.
    private ReadOnlySpan<int> Allocate(int quantity)
    {
        ref TopOrder topOrder = ref _matchRuleState.GetTopOrder(Side);
        MatchAllocator matchAllocator = _matchRuleState.MatchAllocator;
        matchAllocator.Clear();
        int _orderIndex = 0;
        int _topIndex = -1;
        foreach (ref NodeList<SimOrder>.Node node in Orders.Nodes)
        {
            matchAllocator.Add(node.Item.Quantity);
            if (topOrder.IsHeldBy(Ticks, node.Item.OrderId, node.Item.PriorityId))
                _topIndex = _orderIndex;
            _orderIndex++;
        }
        topOrder.OnFilled(matchAllocator.Allocate(in _matchRuleState.MatchRule, quantity, _topIndex, topOrder.GetQuantityMaximum(in _matchRuleState.MatchRule)));
        return matchAllocator.Fills;
    }

    public override void OnMarketByPriceByOrderDelta(ulong priorityId, int delta)
    {
        if (delta > 0)
            AddMarketOrder(priorityId, delta);
        else if (delta < 0)
            RemoveRecorded(priorityId, -delta);
        PublishQuantityAhead();
    }

    // The recording takes quantity lots off one order: a fill the trade already shared out here, or a cancel.
    private void RemoveRecorded(ulong priorityId, int quantity)
    {
        int quantitySkipped = IsAwaitingRemovals ? Math.Min(_traded, quantity) : 0;
        _traded -= quantitySkipped;
        foreach (ref NodeList<SimOrder>.Node node in Orders.Nodes)
        {
            ref SimOrder order = ref node.Item;
            if (order.IsUserOrder || order.PriorityId != priorityId)
                continue;
            // Why the shortfall first: lots a trade took here and the recording still showed are gone already, not taken a second time
            int recordedQuantity = order.RecordedQuantity - quantitySkipped;
            int quantityCanceled = quantity - quantitySkipped;
            int quantityShort = Math.Max(recordedQuantity - order.Quantity, 0);
            int quantityRemoved = Math.Min(Math.Max(quantityCanceled - quantityShort, 0), order.Quantity);
            SetMarketOrder(ref order, order.Quantity - quantityRemoved, recordedQuantity - quantityCanceled);
            if (order.Quantity == 0)
                Orders.Remove(in node);
            return;
        }
        // Not here: a trade filled it whole in this market before the recording did
    }

    // Ghost that decays comes off the displaced makers' own extra lots, the youngest order's first. DecayGhost has taken it off Ghost already.
    protected override void RemoveGhost(int quantity)
    {
        while (quantity > 0)
        {
            ref NodeList<SimOrder>.Node youngest = ref Unsafe.NullRef<NodeList<SimOrder>.Node>();
            foreach (ref NodeList<SimOrder>.Node node in Orders.Nodes)
                if (node.Item.GhostQuantity > 0)
                    youngest = ref node;
            if (Unsafe.IsNullRef(in youngest))
                break;
            int quantityRemoved = Math.Min(youngest.Item.GhostQuantity, quantity);
            youngest.Item.AmendTo(youngest.Item.Quantity - quantityRemoved);
            MarketQuantity -= quantityRemoved;
            quantity -= quantityRemoved;
            if (youngest.Item.Quantity == 0)
                Orders.Remove(in youngest);
        }
        PublishQuantityAhead();
    }

    private void AddMarketOrder(ulong priorityId, int quantity)
    {
        Orders.AddLast(new SimOrder(0, priorityId, quantity) { RecordedQuantity = quantity });
        MarketQuantity += quantity;
    }

    // Every change to a recorded order's lots, here or in the recording, moves the price's market total and its Ghost with it.
    private void SetMarketOrder(ref SimOrder order, int quantity, int recordedQuantity)
    {
        MarketQuantity += quantity - order.Quantity;
        Ghost -= order.GhostQuantity;
        order.AmendTo(quantity);
        order.RecordedQuantity = recordedQuantity;
        Ghost += order.GhostQuantity;
    }
}
