using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Xml.Linq;
using Tools;

namespace Calendar;

// Which weather model or outlook. A shared-memory value: never renumber.
[RegisterJson]
public enum WeatherModel : byte
{
    None = 0,
    Gfs = 1,              // NOAA's model
    Gefs = 2,             // its ensemble
    EcmwfHres = 3,        // the European model
    EcmwfEnsemble = 4,    // its ensemble
    CpcOutlook = 5,       // NOAA's 6-10 and 8-14 day outlooks, once a day
}

/// A weather model's run, from its first data out to its last. Which runs matter is the strategy's call. Filed in Z:\WeatherEvent
/// at its timetable's times, then at the times its data landed (see WeatherRuns). 64 bytes. Cold path.
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 64)]
[RegisterJson]
[method: MethodImpl(MethodImplOptions.AggressiveInlining)]
public struct WeatherEvent() : ICalendarEvent<WeatherEvent>
{
    public CalendarEventHeader CalendarEventHeader = new(CalendarEventType.Weather);   // @0: Timestamp = first data out
    public WeatherModel WeatherModel;            // @24
    private byte _reserved0;                     // @25
    private byte _reserved1;
    private byte _reserved2;
    private byte _reserved3;
    private byte _reserved4;
    private byte _reserved5;
    private byte _reserved6;                     // @31
    public Timestamp RunTimestamp;               // @32: the run's time, 12:00 for a 12z run
    public Timestamp EndTimestamp;               // @40: the run's last data out; @48-63 spare

    public static CalendarEventType CalendarEventType => CalendarEventType.Weather;

    public readonly string GetSubdirectory() => "";

    /// The model and its run.
    public readonly bool IsSameEvent(in WeatherEvent other) => WeatherModel == other.WeatherModel && RunTimestamp == other.RunTimestamp;
}

/// Which weather runs a handler gets: each set left empty matches any value. Cold path.
public struct WeatherEventFilter() : ICalendarEventFilter<WeatherEvent>
{
    public Bitset64 WeatherModels = new();   // bit n = WeatherModel n
    public Bitset64 RunHours = new();   // bit n = the n:00 UTC run, e.g. bit 12 for the 12z only; empty = every run

    public readonly bool IsMatch(in WeatherEvent weatherEvent) =>
        WeatherModels.IsEmptyOrContains((int)weatherEvent.WeatherModel) && RunHours.IsEmptyOrContains(weatherEvent.RunTimestamp.ToDateTime.Hour);
}

/// The weather runs CalendarDownloader files in Z:\WeatherEvent: each run at its timetable's times from the lookahead before, then,
/// as its data lands in the public bucket, the times its first and last file landed. The timetable is the median landing in
/// 2026 (ECMWF since its 2025-10-01 schedule) for GFS (AWS noaa-gfs-bdp-pds, f000 and f384) and GEFS (noaa-gefs-pds, gec00 f000 and geavg f384), ECMWF's
/// dissemination timetable for first data (to paid feeds, never seen, so it stands) with the open data's last file (ecmwf-forecasts),
/// and CPC's outlooks at 15:00 New York every day, never seen (see Spec.md "Weather"). Cold path: CalendarDownloader's main thread
/// and the history builder; allocates freely.
public static class WeatherRuns
{
    // One run a day: its model, its hour in its time zone, and its first and last data's delay after the run
    private readonly record struct WeatherRun(WeatherModel WeatherModel, int RunHour, TimeZoneInfo TimeZone, Duration FirstDataDelay, Duration LastDataDelay);

    /// How far ahead a run is filed at its timetable's times.
    public static Duration Lookahead { get; set; } = Duration.FromDays(8);

    /// How long after its expected first data a run's landing is still looked for and filed.
    public static Duration LandingWindow { get; set; } = Duration.FromDays(1);

    private static readonly TimeZoneInfo s_newYorkTimeZone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    private static readonly WeatherRun[] s_weatherRuns =
    [
        NewWeatherRun(WeatherModel.Gfs, 0, TimeZoneInfo.Utc, 3, 35, 5, 16),
        NewWeatherRun(WeatherModel.Gfs, 6, TimeZoneInfo.Utc, 3, 32, 5, 13),
        NewWeatherRun(WeatherModel.Gfs, 12, TimeZoneInfo.Utc, 3, 33, 5, 14),
        NewWeatherRun(WeatherModel.Gfs, 18, TimeZoneInfo.Utc, 3, 36, 5, 16),
        NewWeatherRun(WeatherModel.Gefs, 0, TimeZoneInfo.Utc, 3, 46, 6, 31),
        NewWeatherRun(WeatherModel.Gefs, 6, TimeZoneInfo.Utc, 3, 46, 6, 31),
        NewWeatherRun(WeatherModel.Gefs, 12, TimeZoneInfo.Utc, 3, 47, 6, 32),
        NewWeatherRun(WeatherModel.Gefs, 18, TimeZoneInfo.Utc, 3, 47, 7, 7),
        NewWeatherRun(WeatherModel.EcmwfHres, 0, TimeZoneInfo.Utc, 5, 45, 7, 35),
        NewWeatherRun(WeatherModel.EcmwfHres, 6, TimeZoneInfo.Utc, 5, 45, 6, 27),
        NewWeatherRun(WeatherModel.EcmwfHres, 12, TimeZoneInfo.Utc, 5, 45, 7, 35),
        NewWeatherRun(WeatherModel.EcmwfHres, 18, TimeZoneInfo.Utc, 5, 45, 6, 27),
        NewWeatherRun(WeatherModel.EcmwfEnsemble, 0, TimeZoneInfo.Utc, 6, 40, 7, 46),
        NewWeatherRun(WeatherModel.EcmwfEnsemble, 6, TimeZoneInfo.Utc, 6, 40, 7, 8),
        NewWeatherRun(WeatherModel.EcmwfEnsemble, 12, TimeZoneInfo.Utc, 6, 40, 7, 46),
        NewWeatherRun(WeatherModel.EcmwfEnsemble, 18, TimeZoneInfo.Utc, 6, 40, 7, 8),
        NewWeatherRun(WeatherModel.CpcOutlook, 15, s_newYorkTimeZone, 0, 0, 0, 5),
    ];

    private static readonly Dictionary<string, Timestamp> s_landingTimestampsByKey = new();   // each landed file's time, looked up once: a landed file does not move

    /// The runs expected from two landing windows before now to the lookahead after, each with the landings seen so far; its span,
    /// in which a filed run no longer listed is cancelled and a landing is filed although it has happened, starts a window before now.
    /// Throws when a bucket cannot be listed.
    public static CalendarDownload<WeatherEvent> Download(Timestamp now)
    {
        // Step 1: the span. Why the runs from a window earlier: a late run whose landing falls in the span is still listed
        CalendarDownload<WeatherEvent> _calendarDownload = new(new(), new()) { ObservedStart = now - LandingWindow };
        _calendarDownload.SpansBySubdirectory[""] = new CalendarSpan(now - LandingWindow, now + Lookahead);

        // Step 2: each run, with its first and last file's landing once due. Why an hour early: a run lands up to minutes before its median
        foreach (WeatherEvent expectedWeatherEvent in NewExpectedWeatherEvents(now - LandingWindow - LandingWindow, now + Lookahead))
        {
            WeatherEvent weatherEvent = expectedWeatherEvent;
            (string bucket, string? firstDataKey, string? lastDataKey) = GetLandingKeys(weatherEvent.WeatherModel, weatherEvent.RunTimestamp);
            bool isFirstDataDue = firstDataKey != null && now >= expectedWeatherEvent.CalendarEventHeader.Timestamp - Duration.FromHours(1);
            if (isFirstDataDue && TryGetLandingTimestamp(bucket, firstDataKey!, out Timestamp firstDataTimestamp))
                weatherEvent.CalendarEventHeader.Timestamp = firstDataTimestamp;
            bool isLastDataDue = lastDataKey != null && now >= expectedWeatherEvent.EndTimestamp - Duration.FromHours(1);
            if (isLastDataDue && TryGetLandingTimestamp(bucket, lastDataKey!, out Timestamp lastDataTimestamp))
                weatherEvent.EndTimestamp = lastDataTimestamp;
            _calendarDownload.CalendarEvents.Add(weatherEvent);
        }
        return _calendarDownload;
    }

    /// Every run whose first data is expected from firstTimestamp up to, not including, endTimestamp, at its timetable's times.
    public static List<WeatherEvent> NewExpectedWeatherEvents(Timestamp firstTimestamp, Timestamp endTimestamp)
    {
        // Step 1: each day's runs, from the day before (an 18z run's first data comes out the next day)
        List<WeatherEvent> _weatherEvents = new();
        for (Timestamp day = firstTimestamp.Date.AddDays(-1); day < endTimestamp; day = day.AddDays(1))
        {
            foreach (WeatherRun weatherRun in s_weatherRuns)
            {
                // Step 2: the run's times, kept when its first data falls in the range
                DateTime runTime = DateTime.SpecifyKind(day.ToDateTime.AddHours(weatherRun.RunHour), DateTimeKind.Unspecified);
                Timestamp runTimestamp = Timestamp.FromDateTime(TimeZoneInfo.ConvertTimeToUtc(runTime, weatherRun.TimeZone));
                Timestamp firstDataTimestamp = runTimestamp + weatherRun.FirstDataDelay;
                if (firstDataTimestamp < firstTimestamp || firstDataTimestamp >= endTimestamp)
                    continue;
                WeatherEvent weatherEvent = new() { WeatherModel = weatherRun.WeatherModel, RunTimestamp = runTimestamp, EndTimestamp = runTimestamp + weatherRun.LastDataDelay };
                weatherEvent.CalendarEventHeader.Timestamp = firstDataTimestamp;
                _weatherEvents.Add(weatherEvent);
            }
        }
        return _weatherEvents;
    }

    /// Whether a model's first file is looked for: not ECMWF's (its paid feeds come first) nor CPC's.
    public static bool IsFirstDataLanded(WeatherModel weatherModel) => GetLandingKeys(weatherModel, Timestamp.MinValue).FirstDataKey != null;

    // The bucket and keys of a run's first and last file; a null key is never looked for, the timetable's time standing. ECMWF's 00z
    // and 12z run to 360 hours, its 06z and 18z to 144 (2026-12)
    private static (string Bucket, string? FirstDataKey, string? LastDataKey) GetLandingKeys(WeatherModel weatherModel, Timestamp runTimestamp)
    {
        DateTime runTime = runTimestamp.ToDateTime;
        string day = runTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        string hour = runTime.ToString("HH", CultureInfo.InvariantCulture);
        string ecmwfRunPrefix = $"{day}/{hour}z/ifs/0p25";
        string ecmwfFilePrefix = $"{day}{hour}0000-{(runTime.Hour is 0 or 12 ? 360 : 144)}h";
        return weatherModel switch
        {
            WeatherModel.Gfs => ("noaa-gfs-bdp-pds", $"gfs.{day}/{hour}/atmos/gfs.t{hour}z.pgrb2.0p25.f000", $"gfs.{day}/{hour}/atmos/gfs.t{hour}z.pgrb2.0p25.f384"),
            WeatherModel.Gefs => ("noaa-gefs-pds", $"gefs.{day}/{hour}/atmos/pgrb2ap5/gec00.t{hour}z.pgrb2a.0p50.f000", $"gefs.{day}/{hour}/atmos/pgrb2ap5/geavg.t{hour}z.pgrb2a.0p50.f384"),
            WeatherModel.EcmwfHres => ("ecmwf-forecasts", null, $"{ecmwfRunPrefix}/oper/{ecmwfFilePrefix}-oper-fc.grib2"),
            WeatherModel.EcmwfEnsemble => ("ecmwf-forecasts", null, $"{ecmwfRunPrefix}/enfo/{ecmwfFilePrefix}-enfo-ef.grib2"),
            _ => ("", null, null),
        };
    }

    // The time the file landed, looked up in the bucket's listing until it has; false while it has not
    private static bool TryGetLandingTimestamp(string bucket, string key, out Timestamp landingTimestamp)
    {
        // Step 1: a landing already seen
        if (s_landingTimestampsByKey.TryGetValue(key, out landingTimestamp))
            return true;

        // Step 2: the listing of the key, which holds it once landed
        XDocument listingDocument = XDocument.Parse(CalendarSources.GetString($"https://{bucket}.s3.amazonaws.com/?list-type=2&prefix={Uri.EscapeDataString(key)}"));
        XNamespace s3Namespace = listingDocument.Root!.Name.Namespace;
        XElement? contentsElement = listingDocument.Root.Elements(s3Namespace + "Contents").FirstOrDefault(element => element.Element(s3Namespace + "Key")?.Value == key);
        if (contentsElement == null)
            return false;
        landingTimestamp = Timestamp.FromDateTime(DateTime.Parse(contentsElement.Element(s3Namespace + "LastModified")!.Value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal));
        s_landingTimestampsByKey[key] = landingTimestamp;
        return true;
    }

    // One timetable row, its delays in hours and minutes
    private static WeatherRun NewWeatherRun(WeatherModel weatherModel, int runHour, TimeZoneInfo timeZone, int firstDataHours, int firstDataMinutes, int lastDataHours, int lastDataMinutes) =>
        new(weatherModel, runHour, timeZone, Duration.FromMinutes(firstDataHours * 60 + firstDataMinutes), Duration.FromMinutes(lastDataHours * 60 + lastDataMinutes));
}
