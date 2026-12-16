using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using Data;
using Tools;

namespace Calendar;

// What an economic event is. A shared-memory and file value: never renumber.
[RegisterJson]
public enum EconomicEventType : byte
{
    Release = 0,     // a data release: CPI, payrolls, GDP
    Speech = 1,      // a speech or a press conference
    Testimony = 2,
    Decision = 3,    // a rate decision
    Meeting = 4,     // a meeting's documents: statement, minutes, projections, assessment
    Auction = 5,
}

// How much Forex Factory says a release moves markets, or that the day is a bank holiday of the currency. A shared-memory and
// file value: never renumber.
[RegisterJson]
public enum ImpactType : byte
{
    Low = 0,
    Medium = 1,
    High = 2,
    Holiday = 3,     // a bank holiday: Timestamp is Forex Factory's, about 08:00 local on the day; for the trader, never an algo (see Spec.md "Calendar")
}

/// A release, speech, decision or bank holiday from Forex Factory. 128 bytes. Cold path.
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 128)]
[RegisterJson]
[method: MethodImpl(MethodImplOptions.AggressiveInlining)]
public struct EconomicEvent() : ICalendarEvent<EconomicEvent>
{
    public CalendarEventHeader CalendarEventHeader = new(CalendarEventType.Economic);   // @0
    public EconomicEventType EconomicEventType;  // @24
    public ImpactType ImpactType;                // @25
    public Currency Currency;                    // @26: the currency it moves; All for one that moves every currency (OPEC)
    private byte _reserved0;                     // @27
    public String8 Previous;                     // @28: as the source shows it ("2.2%"; "3.85|3.4" = revised|first)
    public String8 Forecast;                     // @36: empty when none
    public String64 Title;                       // @44: Forex Factory's title, "Non-Farm Employment Change"; @108-127 spare

    public static CalendarEventType CalendarEventType => CalendarEventType.Economic;

    public readonly string GetSubdirectory() => "";

    /// Forex Factory has no ids, so its time, title and currency: a moved release is a cancel and a new event.
    public readonly bool IsSameEvent(in EconomicEvent other) =>
        CalendarEventHeader.Timestamp == other.CalendarEventHeader.Timestamp && Title == other.Title && Currency == other.Currency;
}

/// Which economic events a handler gets: each set left empty matches any value, except that holidays come only when ImpactTypes
/// names Holiday. Cold path.
public struct EconomicEventFilter() : ICalendarEventFilter<EconomicEvent>
{
    public Bitset64 EconomicEventTypes = new();   // bit n = EconomicEventType n
    public Bitset64 ImpactTypes = new();          // bit n = ImpactType n
    public Bitset64 Currencies = new();           // bit n = Currency n

    public readonly bool IsMatch(in EconomicEvent economicEvent) =>
        EconomicEventTypes.IsEmptyOrContains((int)economicEvent.EconomicEventType)
        && (economicEvent.ImpactType == ImpactType.Holiday ? ImpactTypes[(int)ImpactType.Holiday] : ImpactTypes.IsEmptyOrContains((int)economicEvent.ImpactType))   // Why: a holiday is for the trader; algos act on session events
        && (economicEvent.Currency == Currency.All || Currencies.IsEmptyOrContains((int)economicEvent.Currency));   // Why: All moves every currency
}

/// The economic calendar's source: Forex Factory's free weekly export, this week's releases, speeches, decisions and bank holidays
/// with their impact, forecast and previous value (it has no next week and no actuals). The export changes hourly and refuses a
/// caller who asks more often. Cold path: CalendarPublisher's clock thread; allocates freely.
public static class ForexFactory
{
    public static string ThisWeekUrl { get; set; } = "https://nfs.faireconomy.media/ff_calendar_thisweek.json";

    private static readonly TimeZoneInfo s_newYorkTimeZone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    // Title words that name an event's kind, the first match winning; any other title is a data release
    private static readonly (string TitleWord, EconomicEventType EconomicEventType)[] s_economicEventTypesByTitleWord =
    [
        ("Speaks", EconomicEventType.Speech),
        ("Press Conference", EconomicEventType.Speech),     // Why: the governor answering questions live, not a document
        ("Testifies", EconomicEventType.Testimony),
        ("Testimony", EconomicEventType.Testimony),
        ("Auction", EconomicEventType.Auction),
        ("Funds Rate", EconomicEventType.Decision),
        ("Cash Rate", EconomicEventType.Decision),
        ("Overnight Rate", EconomicEventType.Decision),
        ("Policy Rate", EconomicEventType.Decision),
        ("Refinancing Rate", EconomicEventType.Decision),
        ("Bank Rate", EconomicEventType.Decision),
        ("Statement", EconomicEventType.Meeting),
        ("Minutes", EconomicEventType.Meeting),
        ("Projections", EconomicEventType.Meeting),
        ("Assessment", EconomicEventType.Meeting),
        ("Meeting", EconomicEventType.Meeting),
    ];

    /// This week's events, downloaded now, and the week they cover: Sunday to Sunday in New York, where the export's week runs.
    /// Throws when the export cannot be downloaded or read.
    public static CalendarDownload<EconomicEvent> Download(Timestamp now) => FromJson(CalendarSources.GetString(ThisWeekUrl));

    /// The export's events and their week. A daylight-saving shift is skipped: the export marks it Holiday too, and it is no
    /// holiday (see Spec.md "Calendar"). Throws on an unknown currency, so a new one is added to Currency rather than dropped.
    public static CalendarDownload<EconomicEvent> FromJson(string json)
    {
        // Step 1: each event
        List<EconomicEvent> _economicEvents = new();
        using JsonDocument jsonDocument = JsonDocument.Parse(json);
        foreach (JsonElement eventElement in jsonDocument.RootElement.EnumerateArray())
        {
            string impact = eventElement.GetString("impact");
            string title = eventElement.GetString("title");
            bool isHoliday = impact == "Holiday";
            if (isHoliday && !title.Contains("Holiday", StringComparison.Ordinal))
                continue;
            EconomicEvent economicEvent = new()
            {
                EconomicEventType = GetEconomicEventType(title),
                ImpactType = impact switch { "High" => ImpactType.High, "Medium" => ImpactType.Medium, "Holiday" => ImpactType.Holiday, _ => ImpactType.Low },
                Currency = Currencies.FromString(eventElement.GetString("country")),
                Previous = CalendarSources.NewString8(eventElement.GetString("previous")),
                Forecast = CalendarSources.NewString8(eventElement.GetString("forecast")),
                Title = CalendarSources.NewString64(title),
            };
            economicEvent.CalendarEventHeader.Timestamp = Timestamp.FromDateTime(DateTimeOffset.Parse(eventElement.GetString("date"), CultureInfo.InvariantCulture).UtcDateTime);
            _economicEvents.Add(economicEvent);
        }

        // Step 2: the New York week of its first event. Why from the data, not the clock: the export rolls to the new week on its
        // own schedule, and a week taken from the clock then would cancel every event of the week the export no longer lists
        if (_economicEvents.Count == 0)
            return new CalendarDownload<EconomicEvent>(_economicEvents, new());
        DateTime firstNewYorkTime = TimeZoneInfo.ConvertTimeFromUtc(_economicEvents[0].CalendarEventHeader.Timestamp.ToDateTime, s_newYorkTimeZone);
        DateTime sundayNewYorkTime = firstNewYorkTime.Date.AddDays(-(int)firstNewYorkTime.DayOfWeek);
        Timestamp weekStart = Timestamp.FromDateTime(TimeZoneInfo.ConvertTimeToUtc(sundayNewYorkTime, s_newYorkTimeZone));
        Timestamp weekEnd = Timestamp.FromDateTime(TimeZoneInfo.ConvertTimeToUtc(sundayNewYorkTime.AddDays(7), s_newYorkTimeZone));
        return new CalendarDownload<EconomicEvent>(_economicEvents, new() { [""] = new(weekStart, weekEnd) });
    }

    // The kind its title names
    private static EconomicEventType GetEconomicEventType(string title)
    {
        foreach ((string titleWord, EconomicEventType economicEventType) in s_economicEventTypesByTitleWord)
        {
            if (title.Contains(titleWord, StringComparison.Ordinal))
                return economicEventType;
        }
        return EconomicEventType.Release;
    }
}
