using Data;
using Execution;
using Provider;
using System;
using System.Runtime.CompilerServices;
using Tools;

namespace Strategy;

/// The execution algo both template strategies quote with: the strategy decides the price, the algo only works the orders. At each
/// Requote the strategy hands it a fair value and a half spread; it rests s_levelCount levels a side, a lot a level, TicksBetweenLevels
/// apart from the half spread off the fair value outward, never at or through the far side of its own book (without our orders), and
/// on each side only as many levels as take the position to MaximumPosition. The levels that take the position toward flat are its
/// exits, the rest its entries; while its strategy holds Pull on (SetBehaviour) nothing rests, and while it holds ReduceOnly on only
/// the exits rest. On its own fills it requotes at the last prices it was handed. Best effort: what the risk limits refuse is clipped
/// or dropped, never a reject. Runs on the strategy thread. Hot path: no allocation after construction (the targets are on the stack).
internal sealed class TemplateLadderAlgo : Algo
{
    private const int s_levelCount = 3;   // levels a side

    public int MaximumPosition { get; set; }                           // lots either way, counting the position and what rests on the adding side
    public double FairValuePrice { get; private set; } = double.NaN;   // the strategy's at the last Requote; NaN = none, so nothing rests
    public double HalfSpreadPrice { get; private set; } = double.NaN;  // must be above 0 for anything to rest, so the two sides never meet
    public int TicksBetweenLevels { get; set; } = 1;                   // the strategy's; 1 = every tick

    /// An algo on one of strategy's positions; it rests nothing until the first Requote.
    public TemplateLadderAlgo(Strategy strategy, Position position, int maximumPosition) : base(strategy.Client, position)
    {
        MaximumPosition = maximumPosition;
        position.Fill += OnFill;
    }

    /// Takes the strategy's fair value and half spread, and requotes.
    public void Requote(double fairValuePrice, double halfSpreadPrice)
    {
        FairValuePrice = fairValuePrice;
        HalfSpreadPrice = halfSpreadPrice;
        Execute();
    }

    // Sends this pass's targets; with nothing to rest it sends none, which cancels whatever is working
    private void Execute()
    {
        // Step 1: the position, read after the snapshot of our working orders (see Spec.md)
        StackList<Target> targets = new StackList<Target>(stackalloc Target[2 * s_levelCount]);
        int positionQuantity = GetPositionQuantity();

        // Step 2: the ladders, while the book has a quote, the strategy a price and Pull is off; else none, which pulls what works
        // Why no label here: the strategy, which sees every book it prices from, labels why (see Spec.md "Algo behaviours")
        bool isQuoting = Position.TryGetQuote(out Quote quote) && !IsBehaviourActive(AlgoBehaviour.Pull) && double.IsFinite(FairValuePrice) && HalfSpreadPrice > 0;
        if (isQuoting)
            AddLadderTargets(in quote, positionQuantity, ref targets);

        // Step 3: best effort: what the risk limits refuse is clipped or dropped, never a reject
        TryTarget(ref targets);
    }

    // Requotes at once on the new position, at the last prices
    private void OnFill(in Fill fill) => Execute();

    // A lot a level, from the half spread off the fair value outward, each side's best a tick inside the far side of our book; on each
    // side as many levels as take the position to the maximum, at most s_levelCount. The exits are the first levels of the side that
    // takes the position toward flat, a level a lot of it; the rest are entries, and none rests while ReduceOnly is on
    private void AddLadderTargets(in Quote quote, int positionQuantity, ref StackList<Target> targets)
    {
        // Step 1: each side's best price and levels, and how many of them are exits
        int bestBidTicks = Math.Min(Instrument.FloorToTicks(FairValuePrice - HalfSpreadPrice), quote.Ask.Ticks - 1);
        int bestAskTicks = Math.Max(Instrument.CeilingToTicks(FairValuePrice + HalfSpreadPrice), quote.Bid.Ticks + 1);
        int buyLevelCount = Math.Clamp(MaximumPosition - positionQuantity, 0, s_levelCount);
        int sellLevelCount = Math.Clamp(MaximumPosition + positionQuantity, 0, s_levelCount);
        int buyExitLevelCount = Math.Clamp(-positionQuantity, 0, buyLevelCount);   // the bids that take a short toward flat
        int sellExitLevelCount = Math.Clamp(positionQuantity, 0, sellLevelCount);  // the offers that take a long toward flat

        // Step 2: the exits
        AddLevelTargets(bestBidTicks, sign: 1, firstLevelIndex: 0, buyExitLevelCount, ref targets);
        AddLevelTargets(bestAskTicks, sign: -1, firstLevelIndex: 0, sellExitLevelCount, ref targets);

        // Step 3: the entries, unless ReduceOnly is on
        if (IsBehaviourActive(AlgoBehaviour.ReduceOnly))
            return;
        AddLevelTargets(bestBidTicks, sign: 1, buyExitLevelCount, buyLevelCount, ref targets);
        AddLevelTargets(bestAskTicks, sign: -1, sellExitLevelCount, sellLevelCount, ref targets);
    }

    // One side's levels from firstLevelIndex up to levelCount, a lot each, TicksBetweenLevels a level away from bestTicks; sign is 1 for
    // bids, -1 for offers
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AddLevelTargets(int bestTicks, int sign, int firstLevelIndex, int levelCount, ref StackList<Target> targets)
    {
        for (int levelIndex = firstLevelIndex; levelIndex < levelCount; levelIndex++)
            targets.Add(new Target(bestTicks - sign * levelIndex * TicksBetweenLevels, sign));
    }
}
