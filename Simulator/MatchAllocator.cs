using System;
using Data;
using Tools;

namespace Simulator;

/// Shares an aggressor's lots among the orders resting at one price, by CME's matching steps for the instrument's rule
/// (see Spec.md "Pro rata matching"). Holds the orders of one match at a time, oldest first: Clear, Add each, Allocate, read Fills.
/// Allocates nothing once its lists have grown to the largest level.
public sealed class MatchAllocator
{
    private readonly ArrayList<int> _quantities = new ArrayList<int>(64);      // each order's working lots before the match
    private readonly ArrayList<int> _fills = new ArrayList<int>(64);           // the lots each has been given so far
    private readonly ArrayList<long> _levelingKeys = new ArrayList<long>(64);  // the orders pro rata gave nothing, sorted into leveling's order
    private long _quantityTotal;

    /// What each added order gets, in the order they were added.
    public ReadOnlySpan<int> Fills => _fills.AsReadOnlySpan();

    public void Clear()
    {
        _quantities.Clear();
        _fills.Clear();
        _quantityTotal = 0;
    }

    /// The next order in time, with its working lots.
    public void Add(int quantity)
    {
        _quantities.Add(quantity);
        _fills.Add(0);
        _quantityTotal += quantity;
    }

    /// Sets Fills to each order's share of quantity lots; all of them are given out unless every order is filled. topIndex is the
    /// order holding TOP, -1 for none, and topQuantityMaximum the lots the top order step may still give it. Returns the lots that
    /// step gave.
    public int Allocate(in MatchRule matchRule, int quantity, int topIndex, int topQuantityMaximum)
    {
        // Step 1: an aggressor that takes the whole price fills everybody, whatever the rule (CME's "FIFO exception")
        if (quantity >= _quantityTotal)
        {
            _quantities.AsSpan().CopyTo(_fills.AsSpan());
            return 0;
        }

        // Step 2: the order that made this price takes its percent first
        int quantityLeft = quantity;
        int topFill = 0;
        if (topIndex >= 0 && MatchRules.HasTop(in matchRule))
        {
            topFill = Math.Min(MatchRules.GetTopQuantity(in matchRule, quantity), Math.Min(_quantities[topIndex], topQuantityMaximum));
            _fills[topIndex] = topFill;
            quantityLeft -= topFill;
        }

        // Step 3: a split rule (K) gives its FIFO percent, rounded up, in time order; the rest is shared by size, then leveled
        if (MatchRules.HasProRata(in matchRule))
        {
            bool isSplit = matchRule.MatchType == MatchType.Configurable;
            int quantityFifo = isSplit ? (int)(((long)quantityLeft * matchRule.FifoPercent + 99) / 100) : 0;
            FillInTimeOrder(quantityFifo);
            quantityLeft = FillProRata(quantityLeft - quantityFifo, matchRule.ProRataMinimumLots, isSplit && matchRule.IsLevelingEnabled);
        }

        // Step 4: the lots rounding left over, or a FIFO rule's every lot, go in time order
        FillInTimeOrder(quantityLeft);
        return topFill;
    }

    private void FillInTimeOrder(int quantity)
    {
        for (int orderIndex = 0; orderIndex < _quantities.Count && quantity > 0; orderIndex++)
        {
            int fill = Math.Min(_quantities[orderIndex] - _fills[orderIndex], quantity);
            _fills[orderIndex] += fill;
            quantity -= fill;
        }
    }

    // Shares quantity by each order's lots still working over the price's, rounded down, nothing below quantityMinimum. With leveling,
    // the lots left then go one each to the orders this gave nothing, the largest first and the older of two alike. Returns what is left.
    private int FillProRata(int quantity, int quantityMinimum, bool isLeveling)
    {
        // Step 1: the lots still working at the price, what the shares are of
        long quantityWorking = 0;
        for (int orderIndex = 0; orderIndex < _quantities.Count; orderIndex++)
            quantityWorking += _quantities[orderIndex] - _fills[orderIndex];

        // Step 2: each order's share; a key that sorts larger orders first and older ones first among equals, for those given none
        _levelingKeys.Clear();
        int quantityLeft = quantity;
        for (int orderIndex = 0; orderIndex < _quantities.Count; orderIndex++)
        {
            int working = _quantities[orderIndex] - _fills[orderIndex];
            if (working == 0)
                continue;
            int fill = (int)((long)working * quantity / quantityWorking);
            if (fill == 0 || fill < quantityMinimum)
            {
                _levelingKeys.Add(((long)(int.MaxValue - working) << 32) | (uint)orderIndex);
                continue;
            }
            _fills[orderIndex] += fill;
            quantityLeft -= fill;
        }

        // Step 3: leveling
        if (!isLeveling || quantityLeft == 0)
            return quantityLeft;
        Span<long> levelingKeys = _levelingKeys.AsSpan();
        levelingKeys.Sort();
        for (int keyIndex = 0; keyIndex < levelingKeys.Length && quantityLeft > 0; keyIndex++)
        {
            _fills[(int)(levelingKeys[keyIndex] & uint.MaxValue)]++;
            quantityLeft--;
        }
        return quantityLeft;
    }
}
