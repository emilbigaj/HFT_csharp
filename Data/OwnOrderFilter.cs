using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Tools;

namespace Data;

/// What one exchange event of one of our own live orders did, as its strategy's audit recorded it: the MBO messages with exactly
/// this exchange time hold the record it caused.
public enum OwnOrderEventKind : byte
{
    New,        // the exchange accepted a new order: an Add of its side, price and working quantity, less anything it traded on arrival
    Replace,    // the exchange accepted a replace: the same id reduced in place, or its Cancel and an Add of the new state
    Cancel,     // the exchange removed the order: a Cancel of its id
    MakerFill,  // an aggressor traded into the resting order: its id reduced or cancelled, after that aggressor's print
    TakerFill,  // the order traded on arrival: prints with its side as the aggressor
}

/// One exchange event of one of our own live orders. Ticks and Quantity are the order's state after the event (a fill's own price and
/// quantity); Previous* the state the exchange held before a Replace, 0 when unknown.
public readonly record struct OwnOrderEvent(long ExchangeNanoseconds, OwnOrderEventKind Kind, ulong ClientOrderId, Side Side, int Ticks, int Quantity, int PreviousTicks, int PreviousQuantity);

/// Takes our own live orders out of one instrument's recorded MBO, so the simulator replays the market as it was without them (see
/// Spec.md "Own orders"). Built once at a backtest's start by reading the file over the replay window and the day before it and
/// matching every exchange event of ours to the record it caused, by exchange time, side, price and quantity: that names each of
/// our orders' PriorityIds and gives each print the lots of it that filled our resting orders. Apply then rewrites each message as
/// the simulator takes it: our Adds, Reduces and Cancels removed, a print that filled our resting orders made OwnMakerTrade with
/// those lots, a print of our own aggression made OwnTakerTrade. Cold path: the matching pass at the clock's start; Apply once per
/// MBO message on the simulation's clock thread, where it allocates nothing.
public sealed class OwnOrderFilter
{
    /// Where one print sits in the file: its message's two times and its place among that message's records.
    private readonly record struct PrintKey(long ExchangeNanoseconds, long NicNanoseconds, int RecordIndex);

    /// One print of the exchange event being matched that took displayed lots here, and how many of its lots our fills have taken so far.
    private struct EventPrint
    {
        public PrintKey PrintKey;
        public Side TakenSide;   // the book side it took lots from: the asks for a buy, outright or through a leg
        public int Ticks;
        public int Quantity;
        public int OwnFillQuantity;
    }

    /// One exchange event of ours at the exchange time being matched: whether its record has been found, and for a fill on
    /// arrival the lots whose prints are still to be found.
    private struct OpenEvent
    {
        public OwnOrderEvent OwnOrderEvent;
        public bool IsMatched;
        public int TakerQuantityLeft;
    }

    /// What the matching pass carries from message to message: the PriorityId of each of our orders named so far and, for the
    /// exchange time being matched, our events at it and the prints and removed quantities its messages have held so far.
    private sealed class MatchState
    {
        public readonly Dictionary<ulong, ulong> PriorityIdByClientOrderId = new();
        public readonly List<OpenEvent> OpenEvents = new();
        public readonly List<EventPrint> EventPrints = new();
        public readonly Dictionary<(Side Side, int Ticks), int> QuantityRemovedByLevel = new();
        public readonly Dictionary<ulong, int> UnfilledRemovedQuantityByPriorityId = new();   // per order of ours, the lots its removals took off that no fill of ours has yet accounted for
    }

    private const int s_stackRecordCount = 1024;   // a message of up to this many records keeps its claim flags on the stack

    private readonly HashSet<ulong> _ownPriorityIds = new();
    private readonly Dictionary<PrintKey, int> _ownFillQuantityByPrint = new();   // the lots of each print that filled our resting orders
    private readonly HashSet<PrintKey> _ownTakerPrints = new();   // the prints whose aggressor was one of our orders
    private readonly HashSet<long> _ownPrintNanoseconds = new();   // the exchange times of every print in either: Apply looks no further at the others

    public int OwnPriorityIdCount => _ownPriorityIds.Count;
    public int OwnEventCount { get; private set; }
    public int MatchedEventCount { get; private set; }
    public long OwnMakerQuantity { get; private set; }               // lots of our resting orders the matched fills took
    public long OwnMakerQuantityWithoutPrint { get; private set; }   // of them, lots no aggressor's print at their price held: a print with no aggressor filled them
    public long OwnTakerQuantity { get; private set; }               // lots of our own aggression the matched prints carried
    public List<string> Unmatched { get; } = new();   // each event of ours no record was found for, in words

    private OwnOrderFilter() { }

    /// Reads tickHistory from scanBegin to end and matches ownOrderEvents (in exchange time order) to the records they caused.
    /// messageCapacity is the largest message the file can hold, as the replay's own queue of it is sized.
    public static OwnOrderFilter FromTickHistory(TickHistory tickHistory, Timestamp scanBegin, Timestamp end, IReadOnlyList<OwnOrderEvent> ownOrderEvents, int messageCapacity)
    {
        // Why its own TickHistory: every reader of one shares its single decompressor, and this pass stops mid-block where the replay's reader starts
        OwnOrderFilter ownOrderFilter = new();
        TickHistory scanTickHistory = TickHistory.FromFilePath(tickHistory.FilePath);
        try
        {
            ownOrderFilter.Match(scanTickHistory, scanBegin, end, ownOrderEvents, messageCapacity);
        }
        finally
        {
            scanTickHistory.Dispose();
        }
        return ownOrderFilter;
    }

    /// The matching pass. One exchange event is every message with one exchange time (its prints, then its removals, often in later
    /// messages): our events at that time stay open across all of them, and any still open when the time moves on are reported.
    private void Match(TickHistory scanTickHistory, Timestamp scanBegin, Timestamp end, IReadOnlyList<OwnOrderEvent> ownOrderEvents, int messageCapacity)
    {
        // Step 1: the file's messages in order, read as TickQueue reads them
        using TickHistoryReader tickHistoryReader = new(scanTickHistory, scanBegin, end);
        byte[] messageBuffer = new byte[messageCapacity];
        byte[] headerBuffer = new byte[64];
        MatchState matchState = new();
        int _nextEventIndex = 0;
        long _openNanoseconds = long.MinValue;
        OwnEventCount = ownOrderEvents.Count;
        for (int bytesNeeded = tickHistoryReader.MoveNext(headerBuffer, out TickType tickType); bytesNeeded > 0; bytesNeeded = tickHistoryReader.MoveNext(headerBuffer, out tickType))
        {
            Span<byte> message = messageBuffer.AsSpan(0, bytesNeeded);
            if (tickType == TickType.GenericTick)
            {
                headerBuffer.AsSpan(0, Unsafe.SizeOf<Tick>()).CopyTo(message);
                tickHistoryReader.ReadTick(message);
                continue;
            }
            headerBuffer.AsSpan(0, Unsafe.SizeOf<MarketByOrder>()).CopyTo(message);
            ref MarketByOrder marketByOrder = ref tickHistoryReader.ReadMarketByOrder(message);
            if (marketByOrder.TickHeader.TickType != TickType.MarketByOrderUpdate)
                continue;

            // Step 2: a new exchange time closes the event before it and opens ours at this one
            long nanoseconds = marketByOrder.TickHeader.ExchangeTimestamp.NanosSinceEpoch;
            if (nanoseconds != _openNanoseconds)
            {
                CloseExchangeEvent(matchState);
                _nextEventIndex = OpenEventsAt(matchState, ownOrderEvents, _nextEventIndex, nanoseconds);
                _openNanoseconds = nanoseconds;
            }

            // Step 3: this message's records against the events still open
            if (matchState.OpenEvents.Count > 0)
                MatchMessage(matchState, in marketByOrder, GetRecords(message));
        }

        // Step 4: the last event, and ours the file never reached
        CloseExchangeEvent(matchState);
        OpenEventsAt(matchState, ownOrderEvents, _nextEventIndex, long.MaxValue);
    }

    /// The exchange time being matched is over: its events whose record was found are counted, the others reported, and its
    /// prints and removals forgotten.
    private void CloseExchangeEvent(MatchState matchState)
    {
        foreach (OpenEvent openEvent in matchState.OpenEvents)
        {
            if (openEvent.IsMatched)
                MatchedEventCount++;
            else
                Unmatched.Add($"{openEvent.OwnOrderEvent}: no record of it in the MBO messages at that exchange time");
        }
        matchState.OpenEvents.Clear();
        matchState.EventPrints.Clear();
        matchState.QuantityRemovedByLevel.Clear();
        matchState.UnfilledRemovedQuantityByPriorityId.Clear();
    }

    /// Moves on to the exchange time of the next message: our events before it had no message at their time (reported, unless they
    /// changed nothing), and ours at it are opened. Returns the index of the first event after it.
    private int OpenEventsAt(MatchState matchState, IReadOnlyList<OwnOrderEvent> ownOrderEvents, int eventIndex, long nanoseconds)
    {
        for (; eventIndex < ownOrderEvents.Count && ownOrderEvents[eventIndex].ExchangeNanoseconds <= nanoseconds; eventIndex++)
        {
            OwnOrderEvent ownOrderEvent = ownOrderEvents[eventIndex];
            if (IsRecordless(in ownOrderEvent))
                MatchedEventCount++;
            else if (ownOrderEvent.ExchangeNanoseconds < nanoseconds)
                Unmatched.Add($"{ownOrderEvent}: no MBO message at that exchange time");
            else
                matchState.OpenEvents.Add(new OpenEvent { OwnOrderEvent = ownOrderEvent, TakerQuantityLeft = ownOrderEvent.Quantity });
        }
        return eventIndex;
    }

    /// Matches the events still open to one message's records, each record claimed by one event at most, then adds the message's
    /// prints and removals to the exchange event's.
    private void MatchMessage(MatchState matchState, in MarketByOrder marketByOrder, ReadOnlySpan<Order> records)
    {
        // Step 1: the message's prints that took lots here join the event's first: a fill's print can ride in the message of its removal
        long nanoseconds = marketByOrder.TickHeader.ExchangeTimestamp.NanosSinceEpoch;
        long nicNanoseconds = marketByOrder.TickHeader.NicTimestamp.NanosSinceEpoch;
        for (int recordIndex = 0; recordIndex < records.Length; recordIndex++)
        {
            Order record = records[recordIndex];
            if (record.OrderAction == MarketByOrderAction.Trade && record.AggressorSide.TryGetTakenSide(out Side takenSide))
                matchState.EventPrints.Add(new EventPrint { PrintKey = new PrintKey(nanoseconds, nicNanoseconds, recordIndex), TakenSide = takenSide, Ticks = record.Level.Ticks, Quantity = record.Level.Quantity });
        }

        // Step 2: each open event against the records no event has claimed
        Span<bool> isClaimed = records.Length <= s_stackRecordCount ? stackalloc bool[records.Length] : new bool[records.Length];
        for (int eventIndex = 0; eventIndex < matchState.OpenEvents.Count; eventIndex++)
        {
            OpenEvent openEvent = matchState.OpenEvents[eventIndex];
            if (openEvent.IsMatched)
                continue;
            switch (openEvent.OwnOrderEvent.Kind)
            {
                case OwnOrderEventKind.New:
                case OwnOrderEventKind.Replace:
                    openEvent.IsMatched = TryMatchAck(matchState, in openEvent.OwnOrderEvent, records, isClaimed);
                    break;
                case OwnOrderEventKind.Cancel:
                    openEvent.IsMatched = TryMatchCancel(matchState, in openEvent.OwnOrderEvent, records, isClaimed);
                    break;
                case OwnOrderEventKind.MakerFill:
                    openEvent.IsMatched = TryMatchMakerFill(matchState, in openEvent.OwnOrderEvent, records, isClaimed);
                    break;
                case OwnOrderEventKind.TakerFill:
                    openEvent.IsMatched = TryMatchTakerFill(ref openEvent, nanoseconds, nicNanoseconds, records, isClaimed);
                    break;
            }
            matchState.OpenEvents[eventIndex] = openEvent;
        }

        // Step 3: the message's removals join the event's, so a fill in a later message knows its place at its price
        foreach (Order record in records)
        {
            if (IsRemoval(in record))
                matchState.QuantityRemovedByLevel[(record.Side, record.Level.Ticks)] = matchState.QuantityRemovedByLevel.GetValueOrDefault((record.Side, record.Level.Ticks)) + record.Level.Quantity;
        }
    }

    /// A new order or a replace. A cut at the same price keeps the id: its Reduce is ours by id. Anything else queues afresh: an Add
    /// of its side, price and what is left after any trades on arrival, whose id is ours from then on. Returns true when found.
    private bool TryMatchAck(MatchState matchState, in OwnOrderEvent ownOrderEvent, ReadOnlySpan<Order> records, Span<bool> isClaimed)
    {
        bool isReducedInPlace = ownOrderEvent.Kind == OwnOrderEventKind.Replace && ownOrderEvent.Ticks == ownOrderEvent.PreviousTicks && ownOrderEvent.Quantity < ownOrderEvent.PreviousQuantity;
        if (isReducedInPlace)
            return matchState.PriorityIdByClientOrderId.TryGetValue(ownOrderEvent.ClientOrderId, out ulong priorityId) && HasRecord(records, MarketByOrderAction.Reduce, priorityId);
        int restingQuantity = ownOrderEvent.Quantity - GetTakerQuantity(matchState.OpenEvents, ownOrderEvent.ClientOrderId);
        if (restingQuantity <= 0)
            return true;   // it traded in full on arrival: no Add, and its prints are its TakerFill events'
        return TryClaimOrder(matchState, in ownOrderEvent, records, isClaimed, MarketByOrderAction.Add, restingQuantity);
    }

    /// A cancel: the Cancel of its id; of an order resting since before the scan, a Cancel of its side, price and quantity, which
    /// names it. Returns true when found.
    private bool TryMatchCancel(MatchState matchState, in OwnOrderEvent ownOrderEvent, ReadOnlySpan<Order> records, Span<bool> isClaimed)
    {
        if (matchState.PriorityIdByClientOrderId.TryGetValue(ownOrderEvent.ClientOrderId, out ulong priorityId))
            return HasRecord(records, MarketByOrderAction.Cancel, priorityId);
        return TryClaimOrder(matchState, in ownOrderEvent, records, isClaimed, MarketByOrderAction.Cancel, ownOrderEvent.Quantity);
    }

    /// Names an order of ours by a record no event has claimed: the first with this action, the event's side and price, and this
    /// quantity. Its PriorityId is ours from then on. Returns true when one was there.
    private bool TryClaimOrder(MatchState matchState, in OwnOrderEvent ownOrderEvent, ReadOnlySpan<Order> records, Span<bool> isClaimed, MarketByOrderAction orderAction, int quantity)
    {
        for (int recordIndex = 0; recordIndex < records.Length; recordIndex++)
        {
            Order record = records[recordIndex];
            if (isClaimed[recordIndex] || record.OrderAction != orderAction || record.Side != ownOrderEvent.Side || record.Level.Ticks != ownOrderEvent.Ticks || record.Level.Quantity != quantity)
                continue;
            isClaimed[recordIndex] = true;
            _ownPriorityIds.Add(record.PriorityId);
            matchState.PriorityIdByClientOrderId[ownOrderEvent.ClientOrderId] = record.PriorityId;
            return true;
        }
        return false;
    }

    /// A fill of a resting order: the Reduce or Cancel of its id; of an order no trail acked (a manual order from a GUI whose trail
    /// is elsewhere), a removal of its side, price and quantity that is not already ours, which names it. The removal's lots go
    /// to the event's prints. Returns true once removals of the order cover the fill.
    private bool TryMatchMakerFill(MatchState matchState, in OwnOrderEvent ownOrderEvent, ReadOnlySpan<Order> records, Span<bool> isClaimed)
    {
        // Step 1: what this order's removals took off in this exchange event beyond its earlier fills: two prints can fill one order, which the recording then removes once
        bool _isAcked = matchState.PriorityIdByClientOrderId.TryGetValue(ownOrderEvent.ClientOrderId, out ulong _priorityId);
        int _quantityRemoved = _isAcked ? matchState.UnfilledRemovedQuantityByPriorityId.GetValueOrDefault(_priorityId) : 0;

        // Step 2: its removals no event has claimed, until they cover the fill
        for (int recordIndex = 0; recordIndex < records.Length && _quantityRemoved < ownOrderEvent.Quantity; recordIndex++)
        {
            Order record = records[recordIndex];
            bool isOfUnackedOrder = !_isAcked && !_ownPriorityIds.Contains(record.PriorityId) && record.Side == ownOrderEvent.Side && record.Level.Ticks == ownOrderEvent.Ticks && record.Level.Quantity == ownOrderEvent.Quantity;
            bool isOfThisOrder = _isAcked ? record.PriorityId == _priorityId : isOfUnackedOrder;
            if (isClaimed[recordIndex] || !IsRemoval(in record) || !isOfThisOrder)
                continue;
            isClaimed[recordIndex] = true;
            _isAcked = true;
            _priorityId = record.PriorityId;
            _ownPriorityIds.Add(_priorityId);
            matchState.PriorityIdByClientOrderId[ownOrderEvent.ClientOrderId] = _priorityId;
            _quantityRemoved += record.Level.Quantity;
            OwnMakerQuantity += record.Level.Quantity;
            OwnMakerQuantityWithoutPrint += ShareWithPrints(matchState.EventPrints, in record, GetQuantityRemovedBefore(matchState, records, recordIndex));
        }

        // Step 3: what they took off beyond this fill is left for the order's next fill in the event
        bool isFound = _quantityRemoved >= ownOrderEvent.Quantity;
        if (_isAcked)
            matchState.UnfilledRemovedQuantityByPriorityId[_priorityId] = _quantityRemoved - (isFound ? ownOrderEvent.Quantity : 0);
        return isFound;
    }

    /// A fill on arrival: the prints with the order's side as aggressor at its price, over every message of the exchange event,
    /// as many lots as it filled there. Returns true once all its lots are found.
    private bool TryMatchTakerFill(ref OpenEvent openEvent, long nanoseconds, long nicNanoseconds, ReadOnlySpan<Order> records, Span<bool> isClaimed)
    {
        for (int recordIndex = 0; recordIndex < records.Length && openEvent.TakerQuantityLeft > 0; recordIndex++)
        {
            Order record = records[recordIndex];
            // Why GetSign: our order is this book's aggressor, its lots outright or implied; a leg print's aggressor was in another book
            bool isOfThisOrder = record.OrderAction == MarketByOrderAction.Trade && record.AggressorSide.GetSign() == (int)openEvent.OwnOrderEvent.Side && record.Level.Ticks == openEvent.OwnOrderEvent.Ticks;
            if (isClaimed[recordIndex] || !isOfThisOrder || record.Level.Quantity > openEvent.TakerQuantityLeft)
                continue;
            isClaimed[recordIndex] = true;
            _ownTakerPrints.Add(new PrintKey(nanoseconds, nicNanoseconds, recordIndex));
            _ownPrintNanoseconds.Add(nanoseconds);
            openEvent.TakerQuantityLeft -= record.Level.Quantity;
            OwnTakerQuantity += record.Level.Quantity;
        }
        return openEvent.TakerQuantityLeft == 0;
    }

    /// The lots the exchange event removed at a record's side and price before that record: in its earlier messages and earlier in this one.
    private static int GetQuantityRemovedBefore(MatchState matchState, ReadOnlySpan<Order> records, int recordIndex)
    {
        Order record = records[recordIndex];
        int _quantityRemovedBefore = matchState.QuantityRemovedByLevel.GetValueOrDefault((record.Side, record.Level.Ticks));
        for (int earlierRecordIndex = 0; earlierRecordIndex < recordIndex; earlierRecordIndex++)
        {
            Order earlierRecord = records[earlierRecordIndex];
            if (IsRemoval(in earlierRecord) && earlierRecord.Side == record.Side && earlierRecord.Level.Ticks == record.Level.Ticks)
                _quantityRemovedBefore += earlierRecord.Level.Quantity;
        }
        return _quantityRemovedBefore;
    }

    /// Gives the lots of one fill-removal of ours to the event's prints that traded against its side at its price: the prints those
    /// lots fell in, counting the removals at that price and the prints' lots in the order they came; lots past the prints go to the
    /// last ones with room. Returns the lots no print could take: a print with no aggressor filled them.
    private int ShareWithPrints(List<EventPrint> eventPrints, in Order fillRemoval, int quantityRemovedBefore)
    {
        // Step 1: the prints whose lots, in print order, hold the fill's place among the removals
        int _quantityLeft = fillRemoval.Level.Quantity;
        int _printBegin = 0;
        for (int printIndex = 0; printIndex < eventPrints.Count && _quantityLeft > 0; printIndex++)
        {
            if (!IsPrintAgainst(eventPrints[printIndex], in fillRemoval))
                continue;
            int printEnd = _printBegin + eventPrints[printIndex].Quantity;
            int overlap = Math.Min(printEnd, quantityRemovedBefore + fillRemoval.Level.Quantity) - Math.Max(_printBegin, quantityRemovedBefore);
            _quantityLeft -= GiveToPrint(eventPrints, printIndex, Math.Min(overlap, _quantityLeft));
            _printBegin = printEnd;
        }

        // Step 2: prints can be short of their removals (the rest traded with no aggressor): what is left goes to the last prints with room
        for (int printIndex = eventPrints.Count - 1; printIndex >= 0 && _quantityLeft > 0; printIndex--)
        {
            if (IsPrintAgainst(eventPrints[printIndex], in fillRemoval))
                _quantityLeft -= GiveToPrint(eventPrints, printIndex, _quantityLeft);
        }
        return _quantityLeft;
    }

    /// Gives up to quantity lots of a fill of ours to one print, as far as it has lots not already ours. Returns the lots it took.
    private int GiveToPrint(List<EventPrint> eventPrints, int printIndex, int quantity)
    {
        EventPrint eventPrint = eventPrints[printIndex];
        int share = Math.Min(quantity, eventPrint.Quantity - eventPrint.OwnFillQuantity);
        if (share <= 0)
            return 0;
        eventPrint.OwnFillQuantity += share;
        eventPrints[printIndex] = eventPrint;
        _ownFillQuantityByPrint[eventPrint.PrintKey] = eventPrint.OwnFillQuantity;
        _ownPrintNanoseconds.Add(eventPrint.PrintKey.ExchangeNanoseconds);
        return share;
    }

    /// True when a print took lots from a resting record's side at its price.
    private static bool IsPrintAgainst(in EventPrint eventPrint, in Order restingRecord) =>
        eventPrint.TakenSide == restingRecord.Side && eventPrint.Ticks == restingRecord.Level.Ticks;

    /// True for a record that takes quantity off a resting order: a fill's, when it follows a print.
    private static bool IsRemoval(in Order record) => record.OrderAction is MarketByOrderAction.Reduce or MarketByOrderAction.Cancel;

    /// A replace that changed nothing: the venue's modify left the book as it was, so the MBO holds no record of it.
    private static bool IsRecordless(in OwnOrderEvent ownOrderEvent) =>
        ownOrderEvent.Kind == OwnOrderEventKind.Replace && ownOrderEvent.Ticks == ownOrderEvent.PreviousTicks && ownOrderEvent.Quantity == ownOrderEvent.PreviousQuantity;

    /// The lots this order traded on arrival at the exchange time being matched: its TakerFill events among the open ones.
    private static int GetTakerQuantity(List<OpenEvent> openEvents, ulong clientOrderId)
    {
        int _takerQuantity = 0;
        foreach (OpenEvent openEvent in openEvents)
        {
            if (openEvent.OwnOrderEvent.Kind == OwnOrderEventKind.TakerFill && openEvent.OwnOrderEvent.ClientOrderId == clientOrderId)
                _takerQuantity += openEvent.OwnOrderEvent.Quantity;
        }
        return _takerQuantity;
    }

    /// True when the message holds a record of this action for the order with this PriorityId.
    private static bool HasRecord(ReadOnlySpan<Order> records, MarketByOrderAction orderAction, ulong priorityId)
    {
        foreach (Order record in records)
        {
            if (record.OrderAction == orderAction && record.PriorityId == priorityId)
                return true;
        }
        return false;
    }

    /// A message's records as one span, bids first and then asks: a record's place in it is its record index.
    private static Span<Order> GetRecords(Span<byte> message)
    {
        ref MarketByOrder marketByOrder = ref MemoryMarshal.AsRef<MarketByOrder>(message);
        return MemoryMarshal.Cast<byte, Order>(message.Slice(Unsafe.SizeOf<MarketByOrder>(), marketByOrder.SizeOfOrders()));
    }

    /// Rewrites one MBO message in place without our own orders: our Adds, Reduces and Cancels removed, a print that filled our
    /// resting orders made OwnMakerTrade with those lots, a print of our own aggression made OwnTakerTrade. Returns its new length.
    public int Apply(Span<byte> message)
    {
        // Step 1: the message as recorded
        ref MarketByOrder marketByOrder = ref MemoryMarshal.AsRef<MarketByOrder>(message);
        long nanoseconds = marketByOrder.TickHeader.ExchangeTimestamp.NanosSinceEpoch;
        long nicNanoseconds = marketByOrder.TickHeader.NicTimestamp.NanosSinceEpoch;
        bool hasOwnPrint = _ownPrintNanoseconds.Contains(nanoseconds);
        int bidsCount = marketByOrder.BidsCount;
        Span<Order> records = GetRecords(message);

        // Step 2: each record kept, rewritten or dropped, the kept ones moved up to close the gaps (bids first, then asks)
        int _keptBidsCount = 0;
        int _keptCount = 0;
        for (int recordIndex = 0; recordIndex < records.Length; recordIndex++)
        {
            Order record = records[recordIndex];
            if (record.OrderAction == MarketByOrderAction.Trade)
            {
                PrintKey printKey = new(nanoseconds, nicNanoseconds, recordIndex);
                if (hasOwnPrint && _ownTakerPrints.Contains(printKey))
                    record = record.NewOwnTakerTrade();
                else if (hasOwnPrint && _ownFillQuantityByPrint.TryGetValue(printKey, out int ownFillQuantity))
                    record = record.NewOwnMakerTrade(ownFillQuantity);
            }
            else if (_ownPriorityIds.Contains(record.PriorityId))
                continue;
            records[_keptCount++] = record;
            if (recordIndex < bidsCount)
                _keptBidsCount++;
        }

        // Step 3: the counts and the new length
        marketByOrder.BidsCount = _keptBidsCount;
        marketByOrder.AsksCount = _keptCount - _keptBidsCount;
        return marketByOrder.SizeOf();
    }
}
