using System;
using System.Runtime.CompilerServices;
using Provider;
using Socket;
using Tools;

namespace Calendar;

/// A server's five calendar rings, one per event type, under the server's name: whoever opens one first creates it (the publisher,
/// a strategy, a widget or the Mirror), so the server allocates nothing for the calendar. One writer per ring, the publisher, appends
/// each version in the next slot and never rewrites one. Opening them registers them with the context after its own arrays, so the
/// Mirror copies them to a remote desk like any other array; both Mirror ends open them, in this order (see Spec.md "Calendar").
/// Cold path.
public sealed class CalendarRings : IDisposable
{
    public const int s_economicCapacity = 1024;   // a week of Forex Factory is about 130
    public const int s_reportCapacity = 256;      // the kept NASS releases are about 150 a year
    public const int s_contractCapacity = 256;    // three dates per allocated future, 64 at most
    public const int s_weatherCapacity = 1024;    // 17 runs a day
    public const int s_sessionCapacity = 4096;    // an allocated group's week is about 25 changes, 64 groups and their segments

    public SharedArray<EconomicEvent> EconomicEvents { get; }
    public SharedArray<ReportEvent> ReportEvents { get; }
    public SharedArray<ContractEvent> ContractEvents { get; }
    public SharedArray<WeatherEvent> WeatherEvents { get; }
    public SharedArray<SessionEvent> SessionEvents { get; }

    public CalendarRings(Context context, Access access)
    {
        EconomicEvents = NewCalendarRing<EconomicEvent>(context, s_economicCapacity, access);
        ReportEvents = NewCalendarRing<ReportEvent>(context, s_reportCapacity, access);
        ContractEvents = NewCalendarRing<ContractEvent>(context, s_contractCapacity, access);
        WeatherEvents = NewCalendarRing<WeatherEvent>(context, s_weatherCapacity, access);
        SessionEvents = NewCalendarRing<SessionEvent>(context, s_sessionCapacity, access);
    }

    // One type's ring, <server>/<Type>Events. Throws unless the type is 64 or 128 bytes, the calendar's rule (see Spec.md "Calendar")
    private static SharedArray<TEvent> NewCalendarRing<TEvent>(Context context, int capacity, Access access) where TEvent : unmanaged, ICalendarEvent<TEvent>
    {
        int eventSize = Unsafe.SizeOf<TEvent>();
        if (eventSize != 64 && eventSize != 128)
            throw new InvalidOperationException($"CalendarRings.NewCalendarRing<{typeof(TEvent).Name}>: {eventSize} bytes, must be 64 or 128; pad the struct with StructLayout Size");
        return context.NewSharedArray<TEvent>(context.ServerName / $"{TEvent.CalendarEventType}Events", capacity, access);
    }

    /// Empties every slot of every ring: a backtest's calendar starts from nothing, whatever an earlier run left mapped.
    public void Clear()
    {
        ClearSlots(EconomicEvents);
        ClearSlots(ReportEvents);
        ClearSlots(ContractEvents);
        ClearSlots(WeatherEvents);
        ClearSlots(SessionEvents);
    }

    public void Dispose()
    {
        EconomicEvents.Dispose();
        ReportEvents.Dispose();
        ContractEvents.Dispose();
        WeatherEvents.Dispose();
        SessionEvents.Dispose();
    }

    // Every slot of one ring back to unwritten
    private static void ClearSlots(SharedArray calendarEvents)
    {
        for (int index = 0; index < calendarEvents.Capacity; index++)
            calendarEvents.Clear(index);
    }
}
