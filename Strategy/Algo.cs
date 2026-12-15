using Data;
using Execution;
using Provider;
using Socket;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Tools;

namespace Strategy;

[SkipLocalsInit]
public unsafe abstract class Algo
{
    private readonly SharedArrayEntry<AlgoState> _algoStateEntry;   // only this algo writes it (the server resets it at allocation)
    private AlgoState _algoState = new();                            // this algo's copy of its row

    // Turns one behaviour on or off for one reason, and publishes the row when that changed it; returns isActive, so a rule reads as
    // one if (see Spec.md "Algo behaviours"). Hot path: a bit compare; on a change a Clock.Now and a row write. No allocation.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool SetBehaviour(AlgoBehaviour algoBehaviour, AlgoBehaviourReason algoBehaviourReason, bool isActive)
    {
        // Step 1: nothing to do when the reason already reads so
        ref Bitset64 reasons = ref _algoState.ReasonsByBehaviour[(int)algoBehaviour];
        if (reasons[(int)algoBehaviourReason] == isActive)
            return isActive;

        // Step 2: record the change and publish it for the AlgoWidget
        reasons[(int)algoBehaviourReason] = isActive;
        _algoState.Timestamp = Clock.Now;
        _algoStateEntry.Write(in _algoState);
        return isActive;
    }

    // True while any reason holds this behaviour on, for an algo that acts on a behaviour its strategy set. Hot path: one compare.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsBehaviourActive(AlgoBehaviour algoBehaviour) => !_algoState.ReasonsByBehaviour[(int)algoBehaviour].IsEmpty;

    public Instrument Instrument { get; }
    public Client Client { get; }
    public Position Position { get; }

    public ulong Count { get; private set; }

    /// <summary>
    /// Hold at most one working order per (side, price).
    ///
    /// When a target is matched against a resting order at the same price and quantity is left over,
    /// the remainder is discarded rather than becoming a second order at that price. A second order
    /// rests behind our own size, so it only fills once the level is swept -- i.e. exactly when we
    /// did not want it. The size is collected instead on the next reprice, where a price change has
    /// already forfeited queue priority and the amend-up is therefore free, clipped to the risk limits.
    ///
    /// Cost: we quote underweight for as long as the price is stable.
    /// Set false to restore the split-order behaviour.
    /// </summary>
    public bool IsOneOrderPerPrice { get; set; } = true;

    private const int s_maxOrders = 64;

    public Algo(Client client, Position position)
    {
        Position = position;
        Instrument = Position.Instrument;
        Client = client;
        _positionOrderTargetEntry = client.Context.GetPositionOrderTarget(client.Context.ClientId, Instrument.InstrumentId);
        _positionOrderStateEntry = client.Context.GetPositionOrderState(client.Context.ClientId, Instrument.InstrumentId);
        _algoStateEntry = client.Context.GetAlgoState(client.Context.ClientId, Instrument.InstrumentId);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SortKey
    {
        public ulong PackedScore;
        public int Index;
    }

    private readonly ArrayList<ActiveTarget> _activeTargets = new ArrayList<ActiveTarget>(s_maxOrders);
    private bool _hasSnapshot;

    // Take at the top of the tick, BEFORE reading position — the era rule (see Spec.md).
    public void SnapshotActives()
    {
        _hasSnapshot = true;
        _activeTargets.Clear();
        Position.ActiveTargetsEnumerator activeTargets = Position.ActiveTargets.GetEnumerator();
        while (activeTargets.MoveNext())
        {
            _activeTargets.Add(activeTargets.Current);
        }
    }

    protected int GetPositionQuantity()
    {
        while(true)
        {
            ref readonly SharedArrayEntry<PositionHeader> positionHeaderEntry = ref Position.PositionHeader;
            ulong seq0 = positionHeaderEntry.GetSeq();
            // Odd = fill transaction in progress: without this, a pass that runs entirely inside the
            // write window sees seq0 == seq1 (both odd) and validates the mid-transaction pair.
            if (Protocol.IsWriteInProgress(seq0)) { X86BaseWrapper.Pause(); continue; }
            SnapshotActives();
            int quantity = positionHeaderEntry.GetReadonlyRef().Quantity;
            ulong seq1 = positionHeaderEntry.GetSeq();
            if (seq0 == seq1)
                return quantity;
        }
    }

    private struct SortKeyComparer : IComparer<SortKey>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Compare(SortKey x, SortKey y) => x.PackedScore.CompareTo(y.PackedScore);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong GetPackedActiveKey(in ActiveTarget active)
    {
        int sign = active.Target.Sign;
        ulong signPart = (ulong)((~(sign >> 31)) & 1);
        ulong ticksPart = (ulong)((long)active.Target.Ticks - int.MinValue);
        ticksPart ^= (ulong)(~(sign >> 31));
        uint queuePart = (uint)active.QuantityAhead & 0x7FFFFFFF;
        return (signPart << 63) | (ticksPart << 31) | queuePart;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong GetPackedTargetKey(in Target target)
    {
        int sign = target.Sign;
        ulong signPart = (ulong)((~(sign >> 31)) & 1);
        ulong ticksPart = (ulong)((long)target.Ticks - int.MinValue);
        ticksPart ^= (ulong)(~(sign >> 31));
        return (signPart << 63) | (ticksPart << 31);
    }

    // Sends the targets as asked, except what the exchange's session would refuse (RiskLayer.MaySend): anything refused comes back as a reject
    // and stops the algo, so a strategy bug shows (see Spec.md).
    public void Target(ref StackList<Target> targets)
    {
        Target(ref targets, isBestEffort: false);
    }

    // Best effort on the risk limits: clipped to them, dropped when they would refuse it, never a reject; the session rule is Target's;
    // false when a target was not sent as asked (see Spec.md).
    public bool TryTarget(ref StackList<Target> targets)
    {
        return Target(ref targets, isBestEffort: true);
    }

    // Set per Target call: Send and CancelAllOrders follow the mode of the call that runs them.
    private bool _isBestEffort;
    private bool _isTargetAchieved;

    private readonly SharedArrayEntry<PositionOrderTarget> _positionOrderTargetEntry;   // only the server writes it
    private readonly SharedArrayEntry<PositionOrderState> _positionOrderStateEntry;     // only this algo writes it (the server resets it at allocation)
    private PositionOrderTarget _positionOrderTarget = new();   // the last whole copy of the server's row: a write in progress keeps it for that pass
    private ulong _positionOrderTargetSeq;                       // the row's seq when _positionOrderTarget was copied; 0 before the first copy
    private PositionOrderState _positionOrderState = new();     // this algo's copy of its row

    // A working PositionOrderTarget replaces the strategy's targets until the position first reaches it, or it is cancelled (see Spec.md "Position orders").
    // Why the seq first: with no change the cost is one read of a line the server rarely writes, not a 64-byte copy.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool Target(ref StackList<Target> targets, bool isBestEffort)
    {
        // Step 1: the server's row when it changed, copied without waiting: a write in progress keeps the last copy for this pass
        ulong positionOrderTargetSeq = _positionOrderTargetEntry.GetSeq();
        if (positionOrderTargetSeq != _positionOrderTargetSeq && _positionOrderTargetEntry.TryCopy(out PositionOrderTarget positionOrderTarget))
        {
            _positionOrderTarget = positionOrderTarget;
            _positionOrderTargetSeq = positionOrderTargetSeq;
        }

        // Step 2: a working target trades the position until it first stands there; ended, cancelled or none, its state says Done and the strategy trades
        bool isPositionOrderEnded = _positionOrderTarget.PositionOrderTargetStatus != OrderStateStatus.Active
            || (_positionOrderTarget.IsConfirmedBy(in _positionOrderState) && _positionOrderState.PositionOrderStateStatus == OrderStateStatus.Done)
            || _positionOrderTarget.IsReached(GetPositionQuantity(), GetMaxPositionQuantity());
        if (!isPositionOrderEnded)
            return TargetPositionOrderTarget();
        UpdatePositionOrderState(OrderStateStatus.Done);
        return TargetCore(ref targets, isBestEffort);
    }

    // Trades the position toward the target within the strategy's position limit, best effort (risk clips the ladder, never a reject), until Target sees it reached.
    private bool TargetPositionOrderTarget()
    {
        // Step 1: the state: Active while the position is short of the target
        int positionQuantity = GetPositionQuantity();
        UpdatePositionOrderState(OrderStateStatus.Active);

        // Step 2: the ladder, through the path a strategy's targets take
        StackList<Target> ladderTargets = new(stackalloc Target[s_maxOrders]);
        _positionOrderTarget.NewTargets(positionQuantity, GetMaxPositionQuantity(), in Instrument.MarketByPrice, Clock.Now, ref ladderTargets);
        return TargetCore(ref ladderTargets, isBestEffort: true);
    }

    // The strategy's own position limit on this instrument, which a position order's target is clipped to.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int GetMaxPositionQuantity() => Client.Context.GetRiskLimit(Instrument.InstrumentId).GetReadonlyRef().MaxPositionQuantity;

    // Writes this algo's state row when the revision it saw or its status changed; otherwise nothing.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void UpdatePositionOrderState(OrderStateStatus positionOrderStateStatus)
    {
        bool isStateChanged = _positionOrderState.OrderHeader.Seq != _positionOrderTarget.OrderHeader.Seq
            || _positionOrderState.PositionOrderStateStatus != positionOrderStateStatus;
        if (!isStateChanged)
            return;
        _positionOrderTarget.NewPositionOrderState(positionOrderStateStatus, Clock.Now, out _positionOrderState);
        _positionOrderStateEntry.Write(in _positionOrderState);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool TargetCore(ref StackList<Target> targets, bool isBestEffort)
    {
        //using Latency latency = new Latency(CallId.AlgoTarget);
        _isBestEffort = isBestEffort;
        _isTargetAchieved = true;
        // Consumed before any early return or throw, so a later call never works from this tick's snapshot.
        bool hasSnapshot = _hasSnapshot;
        _hasSnapshot = false;

        if (!Position.CanAlgoTrade)
        {
            CancelAllOrders();
            return false;
        }

        // ---------------------------------------------------------
        // 0. Validate strategy logic
        // ---------------------------------------------------------

        if (targets.Count > s_maxOrders)
            ThrowOrderCountExceeded(targets.Count);

        // One pass: drop zero quantities (a target with no side is not a target), take IOCs out (they never rest, so they
        // never take part in the zipper; Phase 8 sends them), and bound buys and sells across both for the self-cross guard.
        Target* immediateOrCancelPtr = stackalloc Target[targets.Count];
        UnsafeStackList<Target> immediateOrCancelTargets = new UnsafeStackList<Target>(immediateOrCancelPtr);
        int maxBuyTicks = int.MinValue;
        int minSellTicks = int.MaxValue;
        int writeIndex = 0;
        for (int readIndex = 0; readIndex < targets.Count; readIndex++)
        {
            Target target = targets[readIndex];
            if (target.WorkingQuantity == 0)
                continue;
            int mask = target.WorkingQuantity >> 31;   // -1 sell, 0 buy
            maxBuyTicks = Math.Max(maxBuyTicks, (target.Ticks & ~mask) | (int.MinValue & mask));
            minSellTicks = Math.Min(minSellTicks, (target.Ticks & mask) | (int.MaxValue & ~mask));
            if (target.TimeInForce == TimeInForce.ImmediateOrCancel)
                immediateOrCancelTargets.Add() = target;
            else if (target.TimeInForce == TimeInForce.Day)
                targets[writeIndex++] = target;
            else
                throw new NotImplementedException($"TimeInForce {target.TimeInForce}: an algo target is Day or ImmediateOrCancel");
        }
        while (targets.Count > writeIndex)
            targets.SwapRemoveAt(targets.Count - 1);
        if (maxBuyTicks >= minSellTicks)
            ThrowSelfCrossingTargets(maxBuyTicks, minSellTicks);


        // ---------------------------------------------------------
        // 1. Setup & Aggregate + Sort Targets
        // ---------------------------------------------------------

        AggregateTargets(ref targets);

        int targetCount = targets.Count;


        Target* sortedTargetPtr = stackalloc Target[targetCount + 1]; // add 1 for sentinel
        UnsafeStackList<Target> sortedTargets = new(sortedTargetPtr, targetCount);

        fixed(Target* targetsPtr = targets.AsSpan())
        {
            Unsafe.CopyBlock(sortedTargetPtr, targetsPtr, (uint)(targetCount * sizeof(Target)));
        }
        // add loop break sentinel
        sortedTargets[targetCount] = new Target(int.MinValue, 1);

        // ---------------------------------------------------------
        // 2. Setup & Sort Actives
        // ---------------------------------------------------------
        // Un-migrated caller: snapshot now — era-unsafe but identical to pre-snapshot behaviour; never zipper a previous tick's actives.
        if (!hasSnapshot)
            SnapshotActives();
        _hasSnapshot = false; // consumed; next tick must re-take it

        SortKey* activeKeysPtr = stackalloc SortKey[_activeTargets.Count + 1]; // add 1 for sentinel
        UnsafeStackList<SortKey> activeKeys = new(activeKeysPtr);

        int minActiveSellPrice = int.MaxValue;
        int maxActiveBuyPrice = int.MinValue;

        foreach (ActiveTarget active in _activeTargets)
        {
            activeKeys.Add() = new SortKey
            {
                PackedScore = GetPackedActiveKey(in active),
                Index = activeKeys.Count-1
            };

            int ticks = active.Target.Ticks;
            int sign = active.Target.Sign;
            int mask = sign >> 31;
            int buyInput = (ticks & ~mask) | (int.MinValue & mask);
            int sellInput = (ticks & mask) | (int.MaxValue & ~mask);
            maxActiveBuyPrice = Math.Max(maxActiveBuyPrice, buyInput);
            minActiveSellPrice = Math.Min(minActiveSellPrice, sellInput);
        }


        InsertionSortKeysInplace(activeKeysPtr, activeKeys.Count);
        activeKeys.Add(new SortKey { PackedScore = ulong.MaxValue });


        // ---------------------------------------------------------
        // Phase 1: Pointer Zipper (Output -> Bitset64)
        // ---------------------------------------------------------
        // GOAL: Minimize churn by matching existing Active Orders to new Targets.
        // STRATEGY: "Zipper Merge" on two sorted lists (O(N) complexity).
        //
        // SORT ORDER (Critical):
        // 1. Aggressive Sells (Lowest Price)
        // 2. Passive Sells (Highest Price)
        // 3. Aggressive Buys (Highest Price)
        // 4. Passive Buys (Lowest Price)
        //
        // TERTIARY SORT (Active Orders Only):
        // If Price & Side match, orders are sorted by 'QuantityAhead' (Ascending).
        // This ensures we match/keep orders at the FRONT of the queue first,
        // preserving our most valuable queue position.

        Bitset64 unmatchedTargets = new Bitset64();
        Bitset64 unmatchedActiveKeys = new Bitset64();

        // Targets a same-price order was matched against that still have quantity left over. Under
        // IsOneOrderPerPrice that remainder is dropped rather than handed to Phase 7 as a second
        // order at the same price. With the flag off nothing is ever set here, so every target
        // reaches Phase 7 exactly as before.
        Bitset64 partiallyMatchedTargets = new Bitset64();

        {
            Target* target = sortedTargets.Ptr;
            SortKey* activeKey = activeKeys.Ptr;

            while (true)
            {
                ulong targetKeyScore = GetPackedTargetKey(in *target) >> 31; // zero queue priority
                ulong activeKeyScore = activeKey->PackedScore >> 31;  // zero queue priority

                if (targetKeyScore == activeKeyScore) // => imples sign is equal
                {
                    if (targetKeyScore == (ulong.MaxValue >> 31))
                        break;

                    int activeIndex = activeKey->Index;
                    ref ActiveTarget active = ref _activeTargets[activeIndex];

                    int absTargetQty = (target->WorkingQuantity < 0) ? -target->WorkingQuantity : target->WorkingQuantity;
                    int absActiveQty = (active.Target.WorkingQuantity < 0) ? -active.Target.WorkingQuantity : active.Target.WorkingQuantity;

                    if (absActiveQty <= absTargetQty)
                    {
                        target->SetQuantity(target->WorkingQuantity - active.Target.WorkingQuantity);
                        activeKey++;
                        if (target->WorkingQuantity == 0)
                            target++;
                        else if (IsOneOrderPerPrice)
                            partiallyMatchedTargets.Set((int)(target - sortedTargets.Ptr));
                    }
                    else
                    {
                        // Best effort: a reduce cut further misses its target, and one nothing workable fits becomes a cancel,
                        // so a level never stays above its target (see Spec.md).
                        OrderTarget reduceOrder = NewAmend(in active, in *target);
                        int orderQuantity = reduceOrder.OrderProfile.Quantity;
                        if (_isBestEffort && !Client.RiskLayer.TryClipToRiskLimit(ref reduceOrder))
                            reduceOrder = NewAmend(in active, active.Target.Ticks, 0);
                        _isTargetAchieved &= reduceOrder.OrderProfile.Quantity == orderQuantity;
                        Send(ref reduceOrder);
                        target++;
                        activeKey++;
                    }
                }
                else if (targetKeyScore < activeKeyScore)
                {
                    int targetIndex = (int)(target - sortedTargets.Ptr);
                    if (!partiallyMatchedTargets[targetIndex])
                        unmatchedTargets.Set(targetIndex);
                    target++;
                }
                else
                {
                    unmatchedActiveKeys.Set((int)(activeKey - activeKeys.Ptr));
                    activeKey++;
                }
            }
        }

        // ---------------------------------------------------------
        // Phase 2: Reprice
        // ---------------------------------------------------------
        // Each unmatched target takes unmatched same-side actives in price order, largest first among actives at one price. Best effort clips
        // every amend to the risk limits, so when the whole move fits the first active takes the full target and the rest are
        // cancelled in Phase 5; when it doesn't, actives are repriced at the sizes that fit until the target is covered.
        // Strict sends the whole move as asked. IsOneOrderPerPrice drops what is left of a target after its first active.
        // Capacity: every target and every active yields at most one delayed order.
        OrderTarget* delayedPtr = stackalloc OrderTarget[unmatchedTargets.Count + unmatchedActiveKeys.Count];
        UnsafeStackList<OrderTarget> delayed = new UnsafeStackList<OrderTarget>(delayedPtr);

        // ITERATORS: Create local copies of the Bitsets.
        // We modify these copies to drive the loop iteration.
        Bitset64 unmatchedTargetsCopy = unmatchedTargets;
        Bitset64 unmatchedActiveKeysCopy = unmatchedActiveKeys;

        while (!unmatchedTargetsCopy.IsEmpty && !unmatchedActiveKeysCopy.IsEmpty)
        {
            int targetIndex = unmatchedTargetsCopy.LowestSet;
            // A reprice gives up the old queue, so among our actives at one price the largest goes first: it carries the most of the target within its own reservation (see Spec.md).
            int activeKeyIndex = GetLargestActiveKeyIndexAtPrice(activeKeysPtr, unmatchedActiveKeysCopy, unmatchedActiveKeysCopy.LowestSet);

            ref Target target = ref sortedTargets[targetIndex];
            ref ActiveTarget active = ref _activeTargets[activeKeys[activeKeyIndex].Index];

            if (target.Sign == active.Target.Sign)
            {
                // SAME SIDE: Reprice. The active is settled either way: amended here, or cancelled in Phase 5 when nothing workable fits.
                unmatchedActiveKeysCopy.Clear(activeKeyIndex);

                OrderTarget repriceOrder = NewAmend(in active, in target);
                if (_isBestEffort && !Client.RiskLayer.TryClipToRiskLimit(ref repriceOrder))
                    continue;
                unmatchedActiveKeys.Clear(activeKeyIndex);

                if (target.IsThisMoreAggressive(active.Target.Ticks))
                    delayed.Add() = repriceOrder;
                else
                    Send(ref repriceOrder);

                target.SetQuantity(target.WorkingQuantity - (repriceOrder.OrderProfile.Quantity - active.QuantityFilled));
                if (target.WorkingQuantity == 0 || IsOneOrderPerPrice)
                {
                    // Under IsOneOrderPerPrice a reprice may grow, so a remainder here exists only because the risk clip cut it: a miss, not policy.
                    _isTargetAchieved &= target.WorkingQuantity == 0;
                    unmatchedTargetsCopy.Clear(targetIndex);
                    unmatchedTargets.Clear(targetIndex);
                }
            }
            else
            {
                // DIFFERENT SIDE: Advance the "earlier" sort key
                if (target.Sign < active.Target.Sign)
                    unmatchedTargetsCopy.Clear(targetIndex); // incremnets targetIndex
                else
                    unmatchedActiveKeysCopy.Clear(activeKeyIndex); // increments activeKeyIndex
            }
        }


        // ---------------------------------------------------------
        // Phase 5: Cancel Unused
        // ---------------------------------------------------------
        // A cancel frees nothing until its Done; the risk check counts it until then (see Spec.md).
        while (unmatchedActiveKeys.TryPopLowest(out int activeKeyIndex))
        {
            ref ActiveTarget active = ref _activeTargets[activeKeys[activeKeyIndex].Index];
            OrderTarget cancelOrder = NewAmend(in active, active.Target.Ticks, 0);
            Send(ref cancelOrder);
        }

        // ---------------------------------------------------------
        // Phase 7: New Orders
        // ---------------------------------------------------------
        while (unmatchedTargets.TryPopLowest(out int targetIndex))
        {
            ref Target target = ref sortedTargets[targetIndex];

            // BUY SIDE LOGIC
            if (target.WorkingQuantity > 0)
            {
                if (target.IsThisCrossing(minActiveSellPrice))
                    delayed.Add() = NewOrder(in target); // Delay if aggressive
                else
                {
                    OrderTarget buyOrder = NewOrder(in target);
                    Send(ref buyOrder);
                }
            }
            // SELL SIDE LOGIC
            else if (target.WorkingQuantity < 0)
            {
                if (target.IsThisCrossing(maxActiveBuyPrice))
                    delayed.Add() = NewOrder(in target); // Delay if aggressive
                else
                {
                    OrderTarget sellOrder = NewOrder(in target);
                    Send(ref sellOrder);
                }
            }
        }

        // ---------------------------------------------------------
        // Phase 6: Flush (Send Delayed Orders Last)
        // ---------------------------------------------------------
        // Now using the explicit list pointer for maximum speed
        for (int i = 0; i < delayed.Count; i++)
        {
            Send(ref delayed[i]);
        }

        // ---------------------------------------------------------
        // Phase 8: IOCs
        // ---------------------------------------------------------
        // Last, so this tick's cancels and amends reach the exchange first. Free for all: no match-off against IOCs in flight.
        for (int i = 0; i < immediateOrCancelTargets.Count; i++)
        {
            OrderTarget immediateOrCancelOrder = NewOrder(in immediateOrCancelTargets[i]);
            Send(ref immediateOrCancelOrder);
        }

        return _isTargetAchieved;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void InsertionSortKeysInplace(SortKey* ptr, int count)
    {
        for (int i = 1; i < count; i++)
        {
            SortKey key = ptr[i];
            int j = i - 1;
            while (j >= 0 && ptr[j].PackedScore > key.PackedScore)
            {
                ptr[j + 1] = ptr[j];
                j--;
            }
            ptr[j + 1] = key;
        }
    }


    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    protected void AggregateTargets(ref StackList<Target> targets)
    {
        int count = targets.Count;
        if (count == 0)
            return;

        SortKey* keysPtr = stackalloc SortKey[count];

        for (int i = 0; i < count; i++)
        {
            keysPtr[i] = new SortKey
            {
                Index = i,
                PackedScore = GetPackedTargetKey(targets[i])
            };
        }

        InsertionSortKeysInplace(keysPtr, count);

        Target* pTempSorted = stackalloc Target[count];
        for (int i = 0; i < count; i++)
            pTempSorted[i] = targets[keysPtr[i].Index];

        int writeIndex = 0;
        Target currentAggregatedTarget = pTempSorted[0];

        for (int readIndex = 1; readIndex < count; readIndex++)
        {
            Target nextTarget = pTempSorted[readIndex];
            if (currentAggregatedTarget.Ticks == nextTarget.Ticks && currentAggregatedTarget.Sign == nextTarget.Sign)
            {
                currentAggregatedTarget.SetQuantity(currentAggregatedTarget.WorkingQuantity + nextTarget.WorkingQuantity);
            }
            else
            {
                if (currentAggregatedTarget.WorkingQuantity != 0)
                    targets[writeIndex++] = currentAggregatedTarget;
                currentAggregatedTarget = nextTarget;
            }
        }
        if (currentAggregatedTarget.WorkingQuantity != 0)
            targets[writeIndex++] = currentAggregatedTarget;

        while (targets.Count > writeIndex)
            targets.SwapRemoveAt(targets.Count - 1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal OrderTarget NewAmend(in ActiveTarget active, int newTicks, int newWorkingQuantity)
    {
        int maxOrderQuantity = OrderRisk.MaxOrderQuantity;
        bool isCancel = newWorkingQuantity == 0;
        int orderQuantity = Math.Clamp((isCancel ? active.Target.WorkingQuantity : newWorkingQuantity) + active.QuantityFilled, -maxOrderQuantity, maxOrderQuantity);
        OrderProfile orderProfile = new OrderProfile(newTicks, orderQuantity);
        OrderProfile activeProfile = new OrderProfile(active.Target.Ticks, active.Target.WorkingQuantity + active.QuantityFilled);
        return new OrderTarget
        {
            OrderHeader = new OrderHeader
            {
                OrderId = active.ClientOrderId,
                Seq = active.Seq + 1
            },
            OrderProfile = orderProfile,
            TimeInForce = active.Target.TimeInForce,
            OrderTargetAction = isCancel ? OrderTargetAction.Cancel : orderProfile.IsReduceOf(in activeProfile) ? OrderTargetAction.Reduce : OrderTargetAction.Replace
        };
    }

    // The largest unmatched active among those sharing activeKeyIndex's side and price (keys at one price are contiguous).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int GetLargestActiveKeyIndexAtPrice(SortKey* activeKeys, Bitset64 unmatchedActiveKeys, int activeKeyIndex)
    {
        ulong priceScore = activeKeys[activeKeyIndex].PackedScore >> 31;
        int largestActiveKeyIndex = activeKeyIndex;
        int largestQuantity = Math.Abs(_activeTargets[activeKeys[activeKeyIndex].Index].Target.WorkingQuantity);
        for (int i = activeKeyIndex + 1; activeKeys[i].PackedScore >> 31 == priceScore; i++)
        {
            int quantity = Math.Abs(_activeTargets[activeKeys[i].Index].Target.WorkingQuantity);
            if (unmatchedActiveKeys[i] && quantity > largestQuantity)
            {
                largestActiveKeyIndex = i;
                largestQuantity = quantity;
            }
        }
        return largestActiveKeyIndex;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal OrderTarget NewAmend(in ActiveTarget active, in Target target)
    {
        return NewAmend(in active, target.Ticks, target.WorkingQuantity);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal OrderTarget NewOrder(in Target target)
    {
        return new OrderTarget
        {
            OrderHeader = new OrderHeader
            {
                // Why the ids: TryClipToRiskLimit reads the strategy's reduce-only switch from them before Client.Create stamps them again
                OrderId = new OrderId { ClientId = Client.Context.ClientId, StrategyId = Client.Context.StrategyId, InstrumentId = Instrument.InstrumentId },
                Seq = 1
            },
            OrderProfile = new OrderProfile
            {
                Ticks = target.Ticks,
                Quantity = target.WorkingQuantity
            },
            TimeInForce = target.TimeInForce,
            OrderTargetAction = OrderTargetAction.Create
        };
    }

    // Both modes drop what the exchange's session would refuse (RiskLayer.MaySend), noting the miss; best effort also drops a Create
    // with no free order slot and clips what would not fit the risk limits; strict sends the rest as asked.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Send(ref OrderTarget orderTarget)
    {
        if (!RiskLayer.MaySend(Instrument.Header.State.TradingStatus, orderTarget.Venue, orderTarget.OrderTargetAction))
        {
            _isTargetAchieved = false;
            return;
        }
        if (_isBestEffort)
        {
            int quantity = orderTarget.OrderProfile.Quantity;
            bool isSendable = (orderTarget.OrderTargetAction != OrderTargetAction.Create || Client.HasFreeOrderSlot)
                && (orderTarget.OrderTargetAction == OrderTargetAction.Cancel || Client.RiskLayer.TryClipToRiskLimit(ref orderTarget));
            _isTargetAchieved &= isSendable && orderTarget.OrderProfile.Quantity == quantity;
            if (!isSendable)
                return;
        }
        Count += Client.OnOrderTarget(ref orderTarget) ? 1UL : 0UL;
    }

    // Sends the same cancel as Phase 5 (working + filled) for every active, in the mode of the Target call that runs it.
    private void CancelAllOrders()
    {
        foreach (ActiveTarget activeTarget in Position.ActiveTargets)
        {
            OrderTarget cancelOrder = NewAmend(in activeTarget, activeTarget.Target.Ticks, 0);
            Send(ref cancelOrder);
        }
    }

    [DoesNotReturn, MethodImpl(MethodImplOptions.NoInlining)]
    protected static void ThrowOrderCountExceeded(int count)
    {
        throw new InvalidOperationException($"Order count {count} exceeds limit {s_maxOrders}");
    }

    [DoesNotReturn, MethodImpl(MethodImplOptions.NoInlining)]
    protected static void ThrowSelfCrossingTargets(int maxBuyTicks, int minSellTicks)
    {
        throw new InvalidOperationException($"Self-crossing targets: max buy ticks {maxBuyTicks} >= min sell ticks {minSellTicks}");    
    }
}
