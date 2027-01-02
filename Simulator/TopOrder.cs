using System;
using Data;

namespace Simulator;

/// The order holding CME's TOP status on one side: the one that last improved the market there. One order a side holds it, and it is
/// served first by the rules with a top order step (see Spec.md "Pro rata matching", "Top order").
public struct TopOrder
{
    private bool _isSet;
    private ulong _orderId;            // ours; 0 for a recorded order
    private ulong _priorityId;         // the recorded order's
    private int _ticks;
    private int _quantityFilled;       // lots the top order step has given it, against the rule's maximum
    private bool _isPriceOpen;         // the market was last improved by an order too small for TOP: the next one there that is large enough takes it
    private int _openTicks;

    public void Clear() => this = default;

    /// An order comes to rest. bestSidedTicks is the best price on its side just before it came, times the side's sign, long.MinValue
    /// for an empty side. An order of the same id loses TOP first: it comes back only by a new price or a larger size.
    public void OnOrder(in MatchRule matchRule, Side side, ulong orderId, ulong priorityId, int ticks, int quantity, long bestSidedTicks)
    {
        if (_isSet && orderId != 0 && orderId == _orderId)
            _isSet = false;
        bool isImproving = (long)side * ticks > bestSidedTicks;
        if (!isImproving && !(_isPriceOpen && ticks == _openTicks))
            return;
        bool isLargeEnough = quantity >= matchRule.TopMinimumLots;
        _isPriceOpen = !isLargeEnough;
        _openTicks = ticks;
        if (isLargeEnough)
        {
            _isSet = true;
            _orderId = orderId;
            _priorityId = priorityId;
            _ticks = ticks;
            _quantityFilled = 0;
        }
    }

    /// True when this order, at this price, holds TOP: orderId for ours, else the recorded order's priorityId.
    public readonly bool IsHeldBy(int ticks, ulong orderId, ulong priorityId) =>
        _isSet && ticks == _ticks && orderId == _orderId && (orderId != 0 || priorityId == _priorityId);

    /// The lots the top order step may still give the holder: the rule's maximum less what it gave, or no limit when the rule has none.
    public readonly int GetQuantityMaximum(in MatchRule matchRule) =>
        matchRule.TopMaximumLots > 0 ? Math.Max(matchRule.TopMaximumLots - _quantityFilled, 0) : int.MaxValue;

    public void OnFilled(int quantity) => _quantityFilled += quantity;

    /// A recorded print at a price the simulator keeps no queue for: a holder there was served its percent.
    public void OnRecordedPrint(in MatchRule matchRule, Level level)
    {
        if (_isSet && level.Ticks == _ticks)
            _quantityFilled += Math.Min(MatchRules.GetTopQuantity(in matchRule, level.Quantity), GetQuantityMaximum(in matchRule));
    }
}
