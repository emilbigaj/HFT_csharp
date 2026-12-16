using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Data;
using Tools;

namespace Calendar;

// Which USDA report. A shared-memory and file value: never renumber.
[RegisterJson]
public enum ReportType : byte
{
    None = 0,
    CropProduction = 1,
    CropProgress = 2,            // weekly: planting in spring, condition in summer, harvest in autumn
    GrainStocks = 3,
    Acreage = 4,
    ProspectivePlantings = 5,
    SmallGrainsSummary = 6,
    WinterWheatSeedings = 7,
    GrainCrushings = 8,
    FatsAndOils = 9,
    RiceStocks = 10,
    FlourMilling = 11,
    CattleOnFeed = 12,
    HogsAndPigs = 13,
    LivestockSlaughter = 14,
    ColdStorage = 15,
    Cattle = 16,
    MilkProduction = 17,
    DairyProducts = 18,
}

// What a report is about. A shared-memory and file value: never renumber.
[RegisterJson]
public enum Commodity : byte
{
    None = 0,
    Corn = 1,
    Soybeans = 2,
    SoybeanOil = 3,
    SoybeanMeal = 4,
    Wheat = 5,
    Oats = 6,
    Rice = 7,
    LiveCattle = 8,
    FeederCattle = 9,
    LeanHogs = 10,
    Milk = 11,
    Butter = 12,
    Cheese = 13,
    DryWhey = 14,
    NonfatDryMilk = 15,
}

/// A scheduled USDA report on a market CME trades. 64 bytes. Cold path.
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 64)]
[RegisterJson]
[method: MethodImpl(MethodImplOptions.AggressiveInlining)]
public struct ReportEvent() : ICalendarEvent<ReportEvent>
{
    public CalendarEventHeader CalendarEventHeader = new(CalendarEventType.Report);   // @0: Timestamp = released
    public ReportType ReportType;                     // @24
    private byte _reserved0;                          // @25
    private byte _reserved1;
    private byte _reserved2;                          // @27
    public int ReleaseId;                             // @28: NASS's id for the release (its .ics UID nass-release-6687)
    public Bitset64 Commodities = new();   // @32: what the report covers, from its type (bit n = Commodity n); @40-63 spare

    public static CalendarEventType CalendarEventType => CalendarEventType.Report;

    public readonly string GetSubdirectory() => "";

    /// NASS's own id: a moved release is an amendment.
    public readonly bool IsSameEvent(in ReportEvent other) => ReleaseId == other.ReleaseId;
}

/// Which reports a handler gets: each set left empty matches any value. Cold path.
public struct ReportEventFilter() : ICalendarEventFilter<ReportEvent>
{
    public Bitset64 ReportTypes = new();   // bit n = ReportType n
    public Bitset64 Commodities = new();   // bit n = Commodity n; matches a report about any of them

    public readonly bool IsMatch(in ReportEvent reportEvent) =>
        ReportTypes.IsEmptyOrContains((int)reportEvent.ReportType) && Commodities.IsEmptyOrOverlaps(reportEvent.Commodities);
}

/// The agricultural reports' source: NASS's release calendar (.ics), the year's releases with NASS's own ids. Only the titles in
/// the table are kept: the others (peanuts, eggs, poultry, annual summaries) move no CME future. WASDE has no schedule of its own
/// here yet (see Spec.md "Calendar"). Cold path: CalendarPublisher's clock thread; allocates freely.
public static class Nass
{
    public static string ReleaseCalendarUrl { get; set; } = "https://www.nass.usda.gov/data-and-statistics/calendar/release-calendar.ics";

    private static readonly Bitset64 s_grains = new Bitset64().With((int)Commodity.Corn).With((int)Commodity.Soybeans).With((int)Commodity.Wheat).With((int)Commodity.Oats).With((int)Commodity.Rice);

    // Each kept title, its report and what it covers
    private static readonly Dictionary<string, (ReportType ReportType, Bitset64 Commodities)> s_reportsByTitle = new()
    {
        ["Crop Production"] = (ReportType.CropProduction, s_grains),
        ["Crop Progress"] = (ReportType.CropProgress, s_grains),
        ["Grain Stocks"] = (ReportType.GrainStocks, new Bitset64().With((int)Commodity.Corn).With((int)Commodity.Soybeans).With((int)Commodity.Wheat).With((int)Commodity.Oats)),
        ["Acreage"] = (ReportType.Acreage, s_grains),
        ["Prospective Plantings"] = (ReportType.ProspectivePlantings, s_grains),
        ["Small Grains Summary"] = (ReportType.SmallGrainsSummary, new Bitset64().With((int)Commodity.Wheat).With((int)Commodity.Oats)),
        ["Winter Wheat and Canola Seedings"] = (ReportType.WinterWheatSeedings, new Bitset64().With((int)Commodity.Wheat)),
        ["Winter Wheat/Canola Seedings"] = (ReportType.WinterWheatSeedings, new Bitset64().With((int)Commodity.Wheat)),   // NASS's title in 2024, 2025 and 2027
        ["Grain Crushings"] = (ReportType.GrainCrushings, new Bitset64().With((int)Commodity.Corn).With((int)Commodity.Soybeans).With((int)Commodity.SoybeanOil).With((int)Commodity.SoybeanMeal)),
        ["Fats & Oils"] = (ReportType.FatsAndOils, new Bitset64().With((int)Commodity.Soybeans).With((int)Commodity.SoybeanOil).With((int)Commodity.SoybeanMeal)),
        ["Rice Stocks"] = (ReportType.RiceStocks, new Bitset64().With((int)Commodity.Rice)),
        ["Flour Milling"] = (ReportType.FlourMilling, new Bitset64().With((int)Commodity.Wheat)),
        ["Cattle on Feed"] = (ReportType.CattleOnFeed, new Bitset64().With((int)Commodity.LiveCattle).With((int)Commodity.FeederCattle)),
        ["Hogs and Pigs"] = (ReportType.HogsAndPigs, new Bitset64().With((int)Commodity.LeanHogs)),
        ["Livestock Slaughter"] = (ReportType.LivestockSlaughter, new Bitset64().With((int)Commodity.LiveCattle).With((int)Commodity.LeanHogs)),
        ["Cold Storage"] = (ReportType.ColdStorage, new Bitset64().With((int)Commodity.LeanHogs).With((int)Commodity.Butter).With((int)Commodity.Cheese)),
        ["Cattle"] = (ReportType.Cattle, new Bitset64().With((int)Commodity.LiveCattle).With((int)Commodity.FeederCattle)),
        ["Milk Production"] = (ReportType.MilkProduction, new Bitset64().With((int)Commodity.Milk)),
        ["Dairy Products"] = (ReportType.DairyProducts, new Bitset64().With((int)Commodity.Butter).With((int)Commodity.Cheese).With((int)Commodity.DryWhey).With((int)Commodity.NonfatDryMilk)),
    };

    /// The calendar's kept releases, downloaded now, and the span they cover: its first release to its last. Throws when the
    /// calendar cannot be downloaded or read.
    public static CalendarDownload<ReportEvent> Download(Timestamp now) => FromIcs(CalendarSources.GetString(ReleaseCalendarUrl));

    /// The .ics text's kept releases and their span. Throws naming the release when its UID or start does not parse.
    public static CalendarDownload<ReportEvent> FromIcs(string ics)
    {
        // Step 1: each release's UID, start and title, the span over all of them
        CalendarDownload<ReportEvent> _calendarDownload = new(new(), new());
        foreach (string eventText in ics.Split("BEGIN:VEVENT")[1..])
        {
            string uid = GetIcsValue(eventText, "UID");
            Timestamp releaseTimestamp = Timestamp.FromDateTime(DateTime.ParseExact(GetIcsValue(eventText, "DTSTART"), "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal));
            _calendarDownload.WidenSpan("", releaseTimestamp);

            // Step 2: a kept title as a report
            string title = GetIcsValue(eventText, "SUMMARY").Replace("\\,", ",");
            if (!s_reportsByTitle.TryGetValue(title, out (ReportType ReportType, Bitset64 Commodities) report))
                continue;
            ReportEvent reportEvent = new()
            {
                ReportType = report.ReportType,
                ReleaseId = int.Parse(uid["nass-release-".Length..uid.IndexOf('@')], CultureInfo.InvariantCulture),
                Commodities = report.Commodities,
            };
            reportEvent.CalendarEventHeader.Timestamp = releaseTimestamp;
            _calendarDownload.CalendarEvents.Add(reportEvent);
        }
        return _calendarDownload;
    }

    // The value of one "NAME:value" line of an event; throws when the event has none
    private static string GetIcsValue(string eventText, string name)
    {
        foreach (string line in eventText.Split('\n'))
        {
            if (line.StartsWith(name + ":", StringComparison.Ordinal))
                return line[(name.Length + 1)..].TrimEnd('\r');
        }
        throw new FormatException($"Nass.GetIcsValue: a release has no {name}, must have one: {eventText.Trim()}");
    }
}
