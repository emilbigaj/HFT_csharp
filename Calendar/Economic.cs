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

// How much Forex Factory says a release moves markets. A shared-memory and file value: never renumber.
[RegisterJson]
public enum ImpactType : byte
{
    Low = 0,
    Medium = 1,
    High = 2,
}

/// A release, speech or decision from Forex Factory. 108 bytes. Cold path.
[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
[method: MethodImpl(MethodImplOptions.AggressiveInlining)]
public struct EconomicEvent() : ICalendarEvent<EconomicEvent>
{
    public CalendarEventHeader CalendarEventHeader = new(CalendarEventType.Economic);   // @0
    public EconomicEventType EconomicEventType;  // @88
    public ImpactType ImpactType;                // @89
    public Currency Currency;                    // @90: the currency it moves; All for one that moves every currency (OPEC)
    private byte _reserved0;                     // @91
    public String8 Previous;                     // @92: as the source shows it ("2.2%"; "3.85|3.4" = revised|first)
    public String8 Forecast;                     // @100: empty when none

    public static CalendarEventType CalendarEventType => CalendarEventType.Economic;

    /// Forex Factory has no ids, so its time, name and currency: a moved release is a cancel and a new event.
    public readonly bool IsSameEvent(in EconomicEvent other) =>
        CalendarEventHeader.Timestamp == other.CalendarEventHeader.Timestamp && CalendarEventHeader.Name == other.CalendarEventHeader.Name && Currency == other.Currency;
}

/// Which economic events a handler gets: each set left empty matches any value. Cold path.
public struct EconomicEventFilter() : ICalendarEventFilter<EconomicEvent>
{
    public Bitset64<EconomicEventType> EconomicEventTypes = new();
    public Bitset64<ImpactType> ImpactTypes = new();
    public Bitset64<Currency> Currencies = new();

    public readonly bool IsMatch(in EconomicEvent economicEvent) =>
        EconomicEventTypes.IsAnyOrContains(economicEvent.EconomicEventType)
        && ImpactTypes.IsAnyOrContains(economicEvent.ImpactType)
        && (economicEvent.Currency == Currency.All || Currencies.IsAnyOrContains(economicEvent.Currency));   // Why: All moves every currency
}

/// The economic calendar's source: Forex Factory's free weekly export, this week's releases, speeches and decisions with their
/// impact, forecast and previous value (it has no next week and no actuals). The export changes hourly and refuses a caller who
/// asks more often. Cold path: Calendar.exe's clock thread; allocates freely.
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

    /// The export's events and their week. A bank holiday is skipped: it closes no exchange (see Spec.md "Calendar"). Throws on an
    /// unknown currency, so a new one is added to Currency rather than dropped.
    public static CalendarDownload<EconomicEvent> FromJson(string json)
    {
        // Step 1: each event
        List<EconomicEvent> _economicEvents = new();
        using JsonDocument jsonDocument = JsonDocument.Parse(json);
        foreach (JsonElement eventElement in jsonDocument.RootElement.EnumerateArray())
        {
            string impact = eventElement.GetString("impact");
            if (impact == "Holiday")
                continue;
            string title = eventElement.GetString("title");
            EconomicEvent economicEvent = new()
            {
                EconomicEventType = GetEconomicEventType(title),
                ImpactType = impact switch { "High" => ImpactType.High, "Medium" => ImpactType.Medium, _ => ImpactType.Low },
                Currency = Currencies.FromString(eventElement.GetString("country")),
                Previous = CalendarSources.NewString8(eventElement.GetString("previous")),
                Forecast = CalendarSources.NewString8(eventElement.GetString("forecast")),
            };
            economicEvent.CalendarEventHeader.Timestamp = Timestamp.FromDateTime(DateTimeOffset.Parse(eventElement.GetString("date"), CultureInfo.InvariantCulture).UtcDateTime);
            economicEvent.CalendarEventHeader.Name = CalendarSources.NewString64(title);
            _economicEvents.Add(economicEvent);
        }

        // Step 2: the New York week of its first event. Why from the data, not the clock: the export rolls to the new week on its
        // own schedule, and a week taken from the clock then would cancel every event of the week the export no longer lists
        if (_economicEvents.Count == 0)
            return new CalendarDownload<EconomicEvent>(_economicEvents, Timestamp.MinValue, Timestamp.MinValue);
        DateTime firstNewYorkTime = TimeZoneInfo.ConvertTimeFromUtc(_economicEvents[0].CalendarEventHeader.Timestamp.ToDateTime, s_newYorkTimeZone);
        DateTime sundayNewYorkTime = firstNewYorkTime.Date.AddDays(-(int)firstNewYorkTime.DayOfWeek);
        Timestamp weekStart = Timestamp.FromDateTime(TimeZoneInfo.ConvertTimeToUtc(sundayNewYorkTime, s_newYorkTimeZone));
        Timestamp weekEnd = Timestamp.FromDateTime(TimeZoneInfo.ConvertTimeToUtc(sundayNewYorkTime.AddDays(7), s_newYorkTimeZone));
        return new CalendarDownload<EconomicEvent>(_economicEvents, weekStart, weekEnd);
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
