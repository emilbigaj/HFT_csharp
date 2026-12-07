using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using Data;
using Tools;

namespace Logging;

/// The economic calendar's source: Forex Factory's free weekly export, this week's releases, speeches and decisions with their
/// impact (it has no next week, and no actuals). The export changes hourly and refuses a caller who asks more often, so the
/// LoggingServer fetches it at most hourly. Cold path: the LoggingServer's calendar thread; allocates freely.
public static class ForexFactoryCalendar
{
    public static string ThisWeekUrl { get; set; } = "https://nfs.faireconomy.media/ff_calendar_thisweek.json";

    private static readonly HttpClient s_httpClient = NewHttpClient();

    // Title words that name an event's kind, the first match winning; any other title is a data release
    private static readonly (string TitleWord, EconomicEventType EconomicEventType)[] s_economicEventTypesByTitleWord =
    [
        ("Speaks", EconomicEventType.Speech),
        ("Testifies", EconomicEventType.Testimony),
        ("Testimony", EconomicEventType.Testimony),
        ("Auction", EconomicEventType.Auction),
        ("Funds Rate", EconomicEventType.Decision),
        ("Cash Rate", EconomicEventType.Decision),
        ("Overnight Rate", EconomicEventType.Decision),
        ("Policy Rate", EconomicEventType.Decision),
        ("Refinancing Rate", EconomicEventType.Decision),
        ("Bank Rate", EconomicEventType.Decision),
        ("Press Conference", EconomicEventType.Meeting),
        ("Statement", EconomicEventType.Meeting),
        ("Minutes", EconomicEventType.Meeting),
        ("Projections", EconomicEventType.Meeting),
        ("Assessment", EconomicEventType.Meeting),
        ("Meeting", EconomicEventType.Meeting),
    ];

    // Why a generic agent: the export refuses requests without one, and nothing identifying is sent
    private static HttpClient NewHttpClient()
    {
        HttpClient httpClient = new() { Timeout = TimeSpan.FromSeconds(30) };
        httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; CalendarFetcher/1.0)");
        return httpClient;
    }

    /// This week's events, fetched now. Throws when the export cannot be fetched or read.
    public static List<CalendarEvent128> FetchThisWeek() => FromJson(s_httpClient.GetStringAsync(ThisWeekUrl).GetAwaiter().GetResult());

    /// The export's events as rows. A bank holiday is skipped: it closes no exchange (see Spec.md "Calendar"). Throws on an
    /// unknown currency, so a new one is added to Currency rather than dropped.
    public static List<CalendarEvent128> FromJson(string json)
    {
        List<CalendarEvent128> _calendarEvent128s = new();
        using JsonDocument jsonDocument = JsonDocument.Parse(json);
        foreach (JsonElement eventElement in jsonDocument.RootElement.EnumerateArray())
        {
            // Step 1: the impact, which also marks a bank holiday
            string impact = eventElement.GetString("impact");
            if (impact == "Holiday")
                continue;

            // Step 2: the event
            string title = eventElement.GetString("title");
            EconomicEventType economicEventType = GetEconomicEventType(title);
            Currency currency = Currencies.FromString(eventElement.GetString("country"));
            EconomicEvent economicEvent = new()
            {
                CalendarEvent = new()
                {
                    Timestamp = Timestamp.FromDateTime(DateTimeOffset.Parse(eventElement.GetString("date"), CultureInfo.InvariantCulture).UtcDateTime),
                    CalendarEventType = CalendarEventType.Economic,
                    Name = title.Length <= 64 ? title : title[..64],
                },
                EconomicEventType = economicEventType,
                ImpactType = impact switch { "High" => ImpactType.High, "Medium" => ImpactType.Medium, _ => ImpactType.Low },
                Currency = currency,
                Institution = economicEventType == EconomicEventType.Release || economicEventType == EconomicEventType.Auction ? "" : GetCentralBank(currency),
            };
            _calendarEvent128s.Add(CalendarEvent128.FromEvent(in economicEvent));
        }
        return _calendarEvent128s;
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

    // The central bank whose speakers and decisions move a currency; empty for All
    private static string GetCentralBank(Currency currency) => currency switch
    {
        Currency.USD => "Fed",
        Currency.EUR => "ECB",
        Currency.GBP => "BOE",
        Currency.JPY => "BOJ",
        Currency.AUD => "RBA",
        Currency.NZD => "RBNZ",
        Currency.CAD => "BOC",
        Currency.CHF => "SNB",
        Currency.CNY => "PBOC",
        _ => "",
    };
}
