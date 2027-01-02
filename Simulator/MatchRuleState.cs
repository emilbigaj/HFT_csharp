using System;
using Data;

namespace Simulator;

/// What an instrument that fills by its own CME match rule keeps beyond a FIFO one (see Spec.md "Pro rata matching"): the rule, every recorded
/// order resting (shares go by order size, so a price's total is not enough) and who holds TOP on each side. A FIFO instrument has none.
public sealed class MatchRuleState(MatchRule matchRule)
{
    public readonly MatchRule MatchRule = matchRule;
    public MarketByOrderBook Orders { get; } = new MarketByOrderBook();   // as recorded, without our simulated orders
    public MatchAllocator MatchAllocator { get; } = new MatchAllocator();
    private TopOrder _bidTopOrder;
    private TopOrder _askTopOrder;

    public ref TopOrder GetTopOrder(Side side) => ref (side == Side.Buy ? ref _bidTopOrder : ref _askTopOrder);

    public void ClearTopOrders()
    {
        _bidTopOrder.Clear();
        _askTopOrder.Clear();
    }
}
