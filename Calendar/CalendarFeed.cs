using System.Collections.Generic;
using Provider;
using Socket;
using Tools;

namespace Calendar;

/// Reads one ring in the order its publisher appended, each entry once, by the slot it read last and that slot's sequence. Every
/// append is one write (+2) in slot order, so a lap's slots share a sequence and slot 0 of the next lap is 2 higher: the next slot
/// holds a new entry when its sequence equals the last one's (2 more at slot 0); lower, nothing yet; one lower, being written;
/// higher, the publisher lapped this reader, which starts again from the oldest entry left. Starts at the oldest entry in the ring.
/// Reads the server's own rings: a remote desk's copy has the Mirror's sequences, not the publisher's (see Spec.md "Calendar").
/// Cold path: never waits, never allocates.
public sealed class CalendarEventReader<TEvent> where TEvent : unmanaged
{
    private readonly SharedArray<TEvent> _calendarEvents;
    private int _lastIndex;          // the slot read last
    private ulong _lastSequence;     // its sequence when read

    public int LappedCount { get; private set; }   // how often the publisher overwrote entries before they were read

    public CalendarEventReader(SharedArray<TEvent> calendarEvents)
    {
        _calendarEvents = calendarEvents;
        StartAtOldest();
    }

    /// The next entry, copied; false while there is none, or it is being written.
    public bool TryRead(out TEvent calendarEvent)
    {
        // Step 1: the sequence the next slot has once it holds the next entry
        int nextIndex = _lastIndex + 1 == _calendarEvents.Capacity ? 0 : _lastIndex + 1;
        ulong expectedSequence = nextIndex == 0 ? _lastSequence + 2 : _lastSequence;
        ref SharedArrayEntry<TEvent> entry = ref _calendarEvents.GetEntry(nextIndex);

        // Step 2: lapped: again from the oldest entry left
        ulong sequence = entry.GetSeq();
        if (sequence > expectedSequence)
        {
            LappedCount++;
            StartAtOldest();
            return TryRead(out calendarEvent);
        }

        // Step 3: the entry, unless it is not there yet or is being written; the sequence is checked again after the copy
        calendarEvent = default;
        if (sequence != expectedSequence || !entry.TryCopy(out calendarEvent) || entry.GetSeq() != expectedSequence)
            return false;
        _lastIndex = nextIndex;
        _lastSequence = expectedSequence;
        return true;
    }

    // Just before the oldest entry: slot 0's lap is the newest, and the first later slot below it (allowing the one a slot being
    // written into it has) starts the older lap, whose entries are the oldest; with no older lap, slot 0 holds the oldest
    private void StartAtOldest()
    {
        ulong newestLapSequence = (_calendarEvents.GetSeq(0) + 1) & ~1UL;   // Why rounded up: an odd slot 0 is being written into the next lap
        ulong olderLapSequence = newestLapSequence < 2 ? 0 : newestLapSequence - 2;
        _lastIndex = _calendarEvents.Capacity - 1;
        _lastSequence = olderLapSequence;
        for (int index = 1; index < _calendarEvents.Capacity; index++)
        {
            if (_calendarEvents.GetSeq(index) + 1 >= newestLapSequence)
                continue;
            if (olderLapSequence > 0)
                _lastIndex = index - 1;
            return;
        }
    }
}

/// One handler and the filter it subscribed with.
public readonly record struct CalendarSubscription<TEvent, TFilter>(TFilter Filter, CalendarEventHandler<TEvent> Handler)
    where TEvent : unmanaged where TFilter : struct, ICalendarEventFilter<TEvent>;

/// One event type's ring as a strategy process reads it: its reader, and each subscribed handler with its filter. Cold path: read
/// once a minute on the clock thread; nothing allocates after the subscriptions.
public sealed class CalendarEventFeed<TEvent, TFilter> where TEvent : unmanaged where TFilter : struct, ICalendarEventFilter<TEvent>
{
    private readonly CalendarEventReader<TEvent> _calendarEventReader;
    private readonly List<CalendarSubscription<TEvent, TFilter>> _calendarSubscriptions = new();

    public CalendarEventFeed(SharedArray<TEvent> calendarEvents)
    {
        _calendarEventReader = new CalendarEventReader<TEvent>(calendarEvents);
    }

    public int LappedCount => _calendarEventReader.LappedCount;

    /// Calls handler on the clock thread with every version the filter matches, from the next read on: subscribed before the clock
    /// starts, it gets every entry still in the ring first.
    public void Subscribe(TFilter filter, CalendarEventHandler<TEvent> handler) => _calendarSubscriptions.Add(new CalendarSubscription<TEvent, TFilter>(filter, handler));

    /// Hands every version appended since the last read to each handler whose filter matches.
    public void ReadNew()
    {
        while (_calendarEventReader.TryRead(out TEvent calendarEvent))
        {
            foreach (CalendarSubscription<TEvent, TFilter> calendarSubscription in _calendarSubscriptions)
            {
                if (calendarSubscription.Filter.IsMatch(in calendarEvent))
                    calendarSubscription.Handler(in calendarEvent);
            }
        }
    }
}

/// The calendar as a strategy process reads it: one feed per event type, all read every minute on the clock thread, live and in a
/// backtest alike, each subscription's handler called there (see Spec.md "Calendar"). One per process, the Scenario's. Cold path:
/// nothing allocates after the subscriptions.
public sealed class CalendarFeed
{
    public static Duration ReadInterval { get; set; } = Duration.FromMinutes(1);

    public CalendarEventFeed<EconomicEvent, EconomicEventFilter> EconomicEvents { get; }
    public CalendarEventFeed<ReportEvent, ReportEventFilter> ReportEvents { get; }
    public CalendarEventFeed<ContractEvent, ContractEventFilter> ContractEvents { get; }
    public CalendarEventFeed<WeatherEvent, WeatherEventFilter> WeatherEvents { get; }
    public CalendarEventFeed<SessionEvent, SessionEventFilter> SessionEvents { get; }

    public CalendarFeed(Context context)
    {
        // Step 1: a reader per ring, each at its oldest entry
        CalendarRings calendarRings = new(context, Access.Read);
        EconomicEvents = new(calendarRings.EconomicEvents);
        ReportEvents = new(calendarRings.ReportEvents);
        ContractEvents = new(calendarRings.ContractEvents);
        WeatherEvents = new(calendarRings.WeatherEvents);
        SessionEvents = new(calendarRings.SessionEvents);

        // Step 2: read every minute on the clock thread
        new TickTocker(nameof(CalendarFeed), (int)ReadInterval.TotalMilliseconds, ReadNew);
    }

    // Each ring's new versions to its subscribers
    private void ReadNew(Timestamp now)
    {
        EconomicEvents.ReadNew();
        ReportEvents.ReadNew();
        ContractEvents.ReadNew();
        WeatherEvents.ReadNew();
        SessionEvents.ReadNew();
    }
}
