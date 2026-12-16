using System;
using System.Collections.Generic;
using System.IO;
using Data;
using Provider;
using Socket;
using Tools;

namespace Calendar;

/// One ring's writer: holds each scheduled version until its publish time, then appends it in the slot after the last, wrapping,
/// never rewriting one. Started on a ring that still holds entries (CalendarPublisher restarted while a strategy or the Mirror kept it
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

/// Publishes a server's calendar into its rings, the same class live and in a backtest: CalendarPublisher runs it on a realtime clock,
/// the ServerSimulator on the backtest's. At the clock's start it schedules every filed version from today on (in a backtest up to
/// the run's end and the lead): economic, report and weather events, and the sessions of the allocated product groups and the market
/// segments they trade in; each is published at the later of a week before its event and when it was first seen. Every hour it
/// derives the allocated futures' dates; live it first schedules what CalendarDownloader filed since, in a backtest the sessions of a
/// group allocated since (see Spec.md "Calendar"). Cold path: the clock thread; in a backtest nothing allocates after the start but a
/// new contract date's name and a newly allocated group's sessions.
public sealed class CalendarPublisher
{
    public static Duration PublishLead { get; set; } = Duration.FromDays(7);

    private readonly ServerContext _serverContext;
    private readonly CalendarEventWriter<EconomicEvent> _economicEventWriter;
    private readonly CalendarEventWriter<ReportEvent> _reportEventWriter;
    private readonly CalendarEventWriter<ContractEvent> _contractEventWriter;
    private readonly CalendarEventWriter<WeatherEvent> _weatherEventWriter;
    private readonly CalendarEventWriter<SessionEvent> _sessionEventWriter;
    private readonly Dictionary<string, int> _lineCountsByFilePath = new();   // each day file's lines read, every type's, so a read takes only the lines filed since
    private readonly List<String8> _productGroupRoots = new();                 // the allocated groups, in the order first seen
    private readonly List<byte> _marketSegmentIds = new();                     // the segments their sessions name, in the order first seen
    private readonly List<SessionEvent> _sessionEvents = new();                // one pass's session versions; reused
    private readonly ContractEventSource _contractEventSource;
    private readonly FileSystemPath _sessionDirectoryPath;                     // the environment's session folder, Z:\SessionEvent\CME\<environment>
    private readonly Action<Timestamp> _onHour;                               // OnHour, made once so each hour's reminder allocates no delegate
    private Timestamp _endDay = Timestamp.MaxValue;                            // the day files are read up to, not including: live none, in a backtest the day after its end and the lead

    /// Publishes into calendarRings, the sessions from cmeEnvironment's folder: a backtest's are Production's.
    public CalendarPublisher(ServerContext serverContext, CalendarRings calendarRings, CmeEnvironment cmeEnvironment = CmeEnvironment.Production)
    {
        _serverContext = serverContext;
        _sessionDirectoryPath = TradingSessionList.GetDirectoryPath(cmeEnvironment);
        _economicEventWriter = new(calendarRings.EconomicEvents);
        _reportEventWriter = new(calendarRings.ReportEvents);
        _contractEventWriter = new(calendarRings.ContractEvents);
        _weatherEventWriter = new(calendarRings.WeatherEvents);
        _sessionEventWriter = new(calendarRings.SessionEvents);
        _contractEventSource = new(serverContext);
        _onHour = OnHour;
        Clock.Started += OnClockStarted;
    }

    // At the clock's start (warm-up): every filed version from today on, then the first hourly pass
    private void OnClockStarted(Timestamp now)
    {
        // Step 1: the filed versions from the start of today, the same folders live and in a backtest
        if (Clock.End != Timestamp.MaxValue)
            _endDay = (Clock.End + PublishLead).Date.AddDays(1);
        ScheduleFiledVersions(now);

        // Step 2: the first hourly pass
        OnHour(now);
    }

    // Every hour: the next hour's reminder first (so a failed pass does not end them), the versions filed since, then the derived dates
    private void OnHour(Timestamp now)
    {
        // Step 1: the next whole hour, within the run
        Timestamp nextHour = new((now.NanosSinceEpoch / Duration.NanosecondsPerHour + 1) * Duration.NanosecondsPerHour);
        if (nextHour < Clock.End)
            Clock.AddReminder(new Reminder(nextHour, _onHour));

        // Step 2: live the versions CalendarDownloader filed since; in a backtest only a newly allocated group's sessions. Why: a backtest's files are complete at its start
        if (Clock.Mode == ClockMode.Realtime)
            ScheduleFiledVersions(now);
        else
            ScheduleSessionVersions(now);

        // Step 3: the derived ones
        _contractEventWriter.Schedule(_contractEventSource.DeriveChanges(now), now);
    }

    // Schedules every type's versions filed from the start of today that no earlier read took
    private void ScheduleFiledVersions(Timestamp now)
    {
        ScheduleFiledVersions(_economicEventWriter, CalendarEventFiles.GetDirectoryPath(CalendarEventType.Economic), now);
        ScheduleFiledVersions(_reportEventWriter, CalendarEventFiles.GetDirectoryPath(CalendarEventType.Report), now);
        ScheduleFiledVersions(_weatherEventWriter, CalendarEventFiles.GetDirectoryPath(CalendarEventType.Weather), now);
        ScheduleSessionVersions(now);
    }

    // Schedules one folder's versions filed from the start of today that no earlier read took
    private void ScheduleFiledVersions<TEvent>(CalendarEventWriter<TEvent> calendarEventWriter, FileSystemPath directoryPath, Timestamp now) where TEvent : unmanaged, ICalendarEvent<TEvent> =>
        calendarEventWriter.Schedule(CalendarEventFiles.ReadVersions<TEvent>(directoryPath, now.Date, _endDay, _lineCountsByFilePath), now);

    // Schedules the sessions of the allocated groups, then of the segments they trade in: live every folder's lines filed since, in a
    // backtest only the folders of a group or segment new since the last pass
    private void ScheduleSessionVersions(Timestamp now)
    {
        // Step 1: the groups allocated since
        bool isRealtime = Clock.Mode == ClockMode.Realtime;
        int readProductGroupCount = isRealtime ? 0 : _productGroupRoots.Count;
        foreach (int instrumentId in _serverContext.InstrumentIds)
        {
            bool hasInstrumentHeader = _serverContext.GetInstrumentHeaderByInstrumentId(instrumentId).TryCopy(out InstrumentHeader instrumentHeader);
            String8 productGroupRoot = instrumentHeader.Definition.ProductGroupRoot;
            if (hasInstrumentHeader && productGroupRoot != default && !_productGroupRoots.Contains(productGroupRoot))
                _productGroupRoots.Add(productGroupRoot);
        }

        // Step 2: their sessions, noting each segment they name
        _sessionEvents.Clear();
        for (int productGroupIndex = readProductGroupCount; productGroupIndex < _productGroupRoots.Count; productGroupIndex++)
            _sessionEvents.AddRange(ReadSessionVersions(Path.Combine("ProductGroup", _productGroupRoots[productGroupIndex].ToString()), now));
        int readMarketSegmentCount = isRealtime ? 0 : _marketSegmentIds.Count;
        foreach (SessionEvent sessionEvent in _sessionEvents)
        {
            if (!_marketSegmentIds.Contains(sessionEvent.MarketSegmentId))
                _marketSegmentIds.Add(sessionEvent.MarketSegmentId);
        }

        // Step 3: the segments' sessions
        for (int marketSegmentIndex = readMarketSegmentCount; marketSegmentIndex < _marketSegmentIds.Count; marketSegmentIndex++)
            _sessionEvents.AddRange(ReadSessionVersions(SessionEvent.GetMarketSegmentSubdirectory(_marketSegmentIds[marketSegmentIndex]), now));
        _sessionEventWriter.Schedule(_sessionEvents, now);
    }

    // One group's or segment's session versions filed from the start of today that no earlier read took
    private List<SessionEvent> ReadSessionVersions(string subdirectory, Timestamp now) =>
        CalendarEventFiles.ReadVersions<SessionEvent>(_sessionDirectoryPath / subdirectory, now.Date, _endDay, _lineCountsByFilePath);
}
