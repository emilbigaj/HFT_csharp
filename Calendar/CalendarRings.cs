using System;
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
    public const int s_holidayCapacity = 1024;    // the server's product groups' breaks
    public const int s_contractCapacity = 256;    // three dates per allocated future, 64 at most
    public const int s_weatherCapacity = 1024;    // 17 runs a day

    public SharedArray<EconomicEvent> EconomicEvents { get; }
    public SharedArray<ReportEvent> ReportEvents { get; }
    public SharedArray<HolidayEvent> HolidayEvents { get; }
    public SharedArray<ContractEvent> ContractEvents { get; }
    public SharedArray<WeatherEvent> WeatherEvents { get; }

    public CalendarRings(Context context, Access access)
    {
        EconomicEvents = context.NewSharedArray<EconomicEvent>(context.ServerName / "EconomicEvents", s_economicCapacity, access);
        ReportEvents = context.NewSharedArray<ReportEvent>(context.ServerName / "ReportEvents", s_reportCapacity, access);
        HolidayEvents = context.NewSharedArray<HolidayEvent>(context.ServerName / "HolidayEvents", s_holidayCapacity, access);
        ContractEvents = context.NewSharedArray<ContractEvent>(context.ServerName / "ContractEvents", s_contractCapacity, access);
        WeatherEvents = context.NewSharedArray<WeatherEvent>(context.ServerName / "WeatherEvents", s_weatherCapacity, access);
    }

    /// Empties every slot of every ring: a backtest's calendar starts from nothing, whatever an earlier run left mapped.
    public void Clear()
    {
        ClearSlots(EconomicEvents);
        ClearSlots(ReportEvents);
        ClearSlots(HolidayEvents);
        ClearSlots(ContractEvents);
        ClearSlots(WeatherEvents);
    }

    public void Dispose()
    {
        EconomicEvents.Dispose();
        ReportEvents.Dispose();
        HolidayEvents.Dispose();
        ContractEvents.Dispose();
        WeatherEvents.Dispose();
    }

    // Every slot of one ring back to unwritten
    private static void ClearSlots(SharedArray calendarEvents)
    {
        for (int index = 0; index < calendarEvents.Capacity; index++)
            calendarEvents.Clear(index);
    }
}
