using System;
using System.Collections.Generic;
using Data;
using Provider;
using Socket;
using Tools;

namespace Calendar;

/// One ring's writer: holds each scheduled version until its publish time, then appends it in the slot after the last, wrapping,
/// never rewriting one. Started on a ring that still holds entries (Calendar.exe restarted while a strategy or the Mirror kept it
/// mapped), it continues after the newest entry, finishes a slot a killed writer left mid-write, and skips a version the ring
/// already holds (see Spec.md "Calendar"). Cold path: the clock thread; nothing allocates while the pending list keeps its capacity.
public sealed class CalendarEventWriter<TEvent> where TEvent : unmanaged, ICalendarEvent<TEvent>
{
    private readonly SharedArray<TEvent> _calendarEvents;
    private readonly List<TEvent> _pendingCalendarEvents = new();   // by publish time, in scheduled order among equal times
    private readonly List<TEvent> _ringCalendarEvents = new();      // the entries the ring held when this writer started: not published again
    private readonly Action<Timestamp> _onPublishDue;
    private Timestamp _reminderTimestamp = Timestamp.MaxValue;      // when the reminder set fires; MaxValue = none
    private int _nextIndex;                                         // the slot the next entry goes in

    public CalendarEventWriter(SharedArray<TEvent> calendarEvents)
    {
        _calendarEvents = calendarEvents;
        _onPublishDue = PublishDue;
        _nextIndex = ReadRing();
    }

    /// Adds versions to publish, each at its publish time; any already due is published now.
    public void Schedule(List<TEvent> calendarEvents, Timestamp now)
    {
        foreach (TEvent calendarEvent in calendarEvents)
            Insert(in calendarEvent);
        PublishDue(now);
    }

    // Publishes every pending version due by now, then sets the reminder for the next one, within the run
    private void PublishDue(Timestamp now)
    {
        // Step 1: the due versions, each in the next slot
        int _dueCount = 0;
        while (_dueCount < _pendingCalendarEvents.Count && CalendarEvents.GetReadonlyHeader(_pendingCalendarEvents[_dueCount]).PublishTimestamp <= now)
            Append(_pendingCalendarEvents[_dueCount++]);
        _pendingCalendarEvents.RemoveRange(0, _dueCount);

        // Step 2: a reminder at the next unless one is set at or before it. Why not past the run's end: the backtest steps to its next reminder
        if (now >= _reminderTimestamp)
            _reminderTimestamp = Timestamp.MaxValue;
        Timestamp nextTimestamp = _pendingCalendarEvents.Count == 0 ? Timestamp.MaxValue : CalendarEvents.GetReadonlyHeader(_pendingCalendarEvents[0]).PublishTimestamp;
        if (nextTimestamp >= _reminderTimestamp || nextTimestamp >= Clock.End)
            return;
        if (_reminderTimestamp != Timestamp.MaxValue)
            Clock.TryRemoveReminder(new Reminder(_reminderTimestamp, _onPublishDue));
        Clock.AddReminder(new Reminder(nextTimestamp, _onPublishDue));
        _reminderTimestamp = nextTimestamp;
    }

    // Puts a version after every pending one published no later
    private void Insert(in TEvent calendarEvent)
    {
        Timestamp publishTimestamp = CalendarEvents.GetReadonlyHeader(in calendarEvent).PublishTimestamp;
        int _index = _pendingCalendarEvents.Count;
        while (_index > 0 && CalendarEvents.GetReadonlyHeader(_pendingCalendarEvents[_index - 1]).PublishTimestamp > publishTimestamp)
            _index--;
        _pendingCalendarEvents.Insert(_index, calendarEvent);
    }

    // Writes a version in the next slot, unless the ring held it when this writer started
    private void Append(in TEvent calendarEvent)
    {
        // Step 1: one already in the ring is not published twice
        for (int ringIndex = 0; ringIndex < _ringCalendarEvents.Count; ringIndex++)
        {
            if (!CalendarEvents.IsSameVersion(_ringCalendarEvents[ringIndex], in calendarEvent))
                continue;
            _ringCalendarEvents.RemoveAt(ringIndex);
            return;
        }

        // Step 2: the next slot. Why a slot a killed writer left mid-write is finished, not written: Write would leave it odd
        ref SharedArrayEntry<TEvent> entry = ref _calendarEvents.GetEntry(_nextIndex);
        if (entry.GetSeq().IsWriteInProgress())
        {
            entry.GetRef() = calendarEvent;
            entry.ReleaseLock();
        }
        else
            entry.Write(in calendarEvent);
        _nextIndex = _nextIndex + 1 == _calendarEvents.Capacity ? 0 : _nextIndex + 1;
    }

    // Copies the entries the ring holds and returns the slot after the newest: the first after slot 0 not in slot 0's lap (one
    // being written included), or slot 0 itself when it is being written or every slot is in its lap
    private int ReadRing()
    {
        // Step 1: the entries
        for (int index = 0; index < _calendarEvents.Capacity; index++)
        {
            if (_calendarEvents.GetEntry(index).TryCopy(out TEvent calendarEvent))
                _ringCalendarEvents.Add(calendarEvent);
        }

        // Step 2: the end
        ulong slot0Sequence = _calendarEvents.GetSeq(0);
        if (slot0Sequence == 0 || slot0Sequence.IsWriteInProgress())
            return 0;
        for (int index = 1; index < _calendarEvents.Capacity; index++)
        {
            if (_calendarEvents.GetSeq(index) != slot0Sequence)
                return index;
        }
        return 0;
    }
}

/// Publishes a server's calendar into its rings, the same class live and in a backtest: Calendar.exe runs it on a realtime clock,
/// the ServerSimulator on the backtest's. At the clock's start it schedules every filed version from today on (in a backtest up to
/// the run's end and the lead), each published at the later of a week before its event and when it was first seen; every hour it
/// derives the allocated futures' dates and the weather runs, and live only first downloads each due source, filing what changed
/// (see Spec.md "Calendar"). Holidays are published for the server's own product groups only. Cold path: the clock thread; in a
/// backtest nothing allocates after the start but a new contract date's name.
public sealed class CalendarPublisher
{
    public static Duration PublishLead { get; set; } = Duration.FromDays(7);

    /// Where a backtest reads its economic events: Forex Factory's history as JSON day files, one folder for every server (see Spec.md "Calendar").
    public static FileSystemPath EconomicEventDirectoryPath { get; set; } = @"Z:\EconomicEvent";

    private readonly ServerContext _serverContext;
    private readonly CalendarEventWriter<EconomicEvent> _economicEventWriter;
    private readonly CalendarEventWriter<ReportEvent> _reportEventWriter;
    private readonly CalendarEventWriter<HolidayEvent> _holidayEventWriter;
    private readonly CalendarEventWriter<ContractEvent> _contractEventWriter;
    private readonly CalendarEventWriter<WeatherEvent> _weatherEventWriter;
    private readonly CalendarSource<EconomicEvent> _economicEventSource;
    private readonly CalendarSource<ReportEvent> _reportEventSource;
    private readonly CalendarSource<HolidayEvent> _holidayEventSource;
    private readonly ContractEventSource _contractEventSource;
    private readonly WeatherEventSource _weatherEventSource = new();
    private readonly List<String8> _productGroupRoots = new();          // the server's product groups, set at the clock's start
    private readonly List<HolidayEvent> _serverHolidayEvents = new();   // reused by ScheduleServerHolidays
    private readonly Action<Timestamp> _onHour;                         // OnHour, made once so each hour's reminder allocates no delegate

    public CalendarPublisher(ServerContext serverContext, CalendarRings calendarRings)
    {
        _serverContext = serverContext;
        _economicEventWriter = new(calendarRings.EconomicEvents);
        _reportEventWriter = new(calendarRings.ReportEvents);
        _holidayEventWriter = new(calendarRings.HolidayEvents);
        _contractEventWriter = new(calendarRings.ContractEvents);
        _weatherEventWriter = new(calendarRings.WeatherEvents);
        _economicEventSource = new(serverContext.DirectoryPath, Duration.FromHours(1), ForexFactory.Download);
        _reportEventSource = new(serverContext.DirectoryPath, Duration.FromDays(1), Nass.Download);
        _holidayEventSource = new(serverContext.DirectoryPath, Duration.FromDays(1), CmeTradingSchedules.Download);
        _contractEventSource = new(serverContext);
        _onHour = OnHour;
        Clock.Started += OnClockStarted;
    }

    // At the clock's start (warm-up): the server's product groups, every filed version from today on, then the first hourly pass
    private void OnClockStarted(Timestamp now)
    {
        // Step 1: the server's product groups, whose holidays are published
        foreach (InstrumentHeader instrumentHeader in _serverContext.EnumerateInstrumentHeaders())
        {
            String8 productGroupRoot = instrumentHeader.Definition.ProductGroupRoot;
            if (!_productGroupRoots.Contains(productGroupRoot))
                _productGroupRoots.Add(productGroupRoot);
        }

        // Step 2: the filed versions from the start of today; in a backtest up to the day after its end and the lead, economic events from the history folder
        Timestamp endDay = Clock.End == Timestamp.MaxValue ? Timestamp.MaxValue : (Clock.End + PublishLead).Date.AddDays(1);
        List<EconomicEvent> economicEvents = Clock.Mode == ClockMode.Realtime
            ? CalendarEventFiles.ReadVersions<EconomicEvent>(_serverContext.DirectoryPath, now.Date, endDay)
            : CalendarEventFiles.ReadJsonDayFiles<EconomicEvent>(EconomicEventDirectoryPath, now.Date, endDay);
        _economicEventWriter.Schedule(economicEvents, now);
        _reportEventWriter.Schedule(CalendarEventFiles.ReadVersions<ReportEvent>(_serverContext.DirectoryPath, now.Date, endDay), now);
        ScheduleServerHolidays(CalendarEventFiles.ReadVersions<HolidayEvent>(_serverContext.DirectoryPath, now.Date, endDay), now);

        // Step 3: the first hourly pass
        OnHour(now);
    }

    // Every hour: the next hour's reminder first (so a failed pass does not end them), live the due downloads, then the derived dates and runs
    private void OnHour(Timestamp now)
    {
        // Step 1: the next whole hour, within the run
        Timestamp nextHour = new((now.NanosSinceEpoch / Duration.NanosecondsPerHour + 1) * Duration.NanosecondsPerHour);
        if (nextHour < Clock.End)
            Clock.AddReminder(new Reminder(nextHour, _onHour));

        // Step 2: live only, each due source's changes, filed and scheduled. Why only live: a backtest replays what live filed
        if (Clock.Mode == ClockMode.Realtime)
        {
            _economicEventWriter.Schedule(_economicEventSource.DownloadChanges(now), now);
            _reportEventWriter.Schedule(_reportEventSource.DownloadChanges(now), now);
            ScheduleServerHolidays(_holidayEventSource.DownloadChanges(now), now);
        }

        // Step 3: the derived ones
        _contractEventWriter.Schedule(_contractEventSource.DeriveChanges(now), now);
        _weatherEventWriter.Schedule(_weatherEventSource.DeriveRuns(now), now);
    }

    // Schedules the holidays of the server's product groups; the others' are filed for the backtests of other products
    private void ScheduleServerHolidays(List<HolidayEvent> holidayEvents, Timestamp now)
    {
        _serverHolidayEvents.Clear();
        foreach (HolidayEvent holidayEvent in holidayEvents)
        {
            if (_productGroupRoots.Contains(holidayEvent.ProductGroupRoot))
                _serverHolidayEvents.Add(holidayEvent);
        }
        _holidayEventWriter.Schedule(_serverHolidayEvents, now);
    }
}
