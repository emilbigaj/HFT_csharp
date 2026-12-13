using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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

/// A weather model's run, from its first data out to its last. Which runs matter is the strategy's call. Never filed: derived from
/// the timetable the same way live and in a backtest. 112 bytes. Cold path.
[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
[method: MethodImpl(MethodImplOptions.AggressiveInlining)]
public struct WeatherEvent() : ICalendarEvent<WeatherEvent>
{
    public CalendarEventHeader CalendarEventHeader = new(CalendarEventType.Weather);   // @0: Timestamp = first data out; Name "GFS 12z"
    public WeatherModel WeatherModel;            // @88
    private byte _reserved0;                     // @89
    private byte _reserved1;
    private byte _reserved2;
    private byte _reserved3;
    private byte _reserved4;
    private byte _reserved5;
    private byte _reserved6;                     // @95
    public Timestamp RunTimestamp;               // @96: the run's time, 12:00 for a 12z run
    public Timestamp EndTimestamp;               // @104: the run's last data out

    public static CalendarEventType CalendarEventType => CalendarEventType.Weather;

    /// The model and its run.
    public readonly bool IsSameEvent(in WeatherEvent other) => WeatherModel == other.WeatherModel && RunTimestamp == other.RunTimestamp;
}

/// Which weather runs a handler gets: each set left empty matches any value. Cold path.
public struct WeatherEventFilter() : ICalendarEventFilter<WeatherEvent>
{
    public Bitset64<WeatherModel> WeatherModels = new();
    public Bitset64 RunHours = new();   // bit n = the n:00 UTC run, e.g. bit 12 for the 12z only; empty = every run

    public readonly bool IsMatch(in WeatherEvent weatherEvent) =>
        WeatherModels.IsAnyOrContains(weatherEvent.WeatherModel) && (RunHours.IsEmpty || RunHours[weatherEvent.RunTimestamp.ToDateTime.Hour]);
}

/// The weather runs, derived from each model's timetable the same way live and in a backtest. The times are the median landings of
/// 2026-12-01 to 12-07 for GFS (AWS noaa-gfs-bdp-pds, f000 and f384) and GEFS (noaa-gefs-pds, gec00 f000 and geavg f384), ECMWF's
/// dissemination timetable (first data to paid feeds; the last is the free open data at 00z and 12z), and CPC's outlooks at 15:00 New
/// York every day (see Spec.md "Calendar"). A late run shows at its usual time. Cold path: the publisher's hourly pass on the clock
/// thread; after the first pass nothing allocates.
public sealed class WeatherEventSource
{
    // One run a day: its model, its hour in its time zone, its first and last data's delay after the run, and its name
    private readonly record struct WeatherRun(WeatherModel WeatherModel, int RunHour, TimeZoneInfo TimeZone, Duration FirstDataDelay, Duration LastDataDelay, String64 Name);

    private static readonly TimeZoneInfo s_newYorkTimeZone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    private static readonly WeatherRun[] s_weatherRuns =
    [
        NewWeatherRun(WeatherModel.Gfs, 0, TimeZoneInfo.Utc, 3, 34, 5, 15, "GFS 00z"),
        NewWeatherRun(WeatherModel.Gfs, 6, TimeZoneInfo.Utc, 3, 31, 5, 14, "GFS 06z"),
        NewWeatherRun(WeatherModel.Gfs, 12, TimeZoneInfo.Utc, 3, 33, 5, 20, "GFS 12z"),
        NewWeatherRun(WeatherModel.Gfs, 18, TimeZoneInfo.Utc, 3, 32, 5, 13, "GFS 18z"),
        NewWeatherRun(WeatherModel.Gefs, 0, TimeZoneInfo.Utc, 3, 47, 6, 33, "GEFS 00z"),
        NewWeatherRun(WeatherModel.Gefs, 6, TimeZoneInfo.Utc, 3, 46, 6, 32, "GEFS 06z"),
        NewWeatherRun(WeatherModel.Gefs, 12, TimeZoneInfo.Utc, 3, 49, 6, 34, "GEFS 12z"),
        NewWeatherRun(WeatherModel.Gefs, 18, TimeZoneInfo.Utc, 3, 50, 7, 8, "GEFS 18z"),
        NewWeatherRun(WeatherModel.EcmwfHres, 0, TimeZoneInfo.Utc, 5, 45, 7, 34, "ECMWF HRES 00z"),
        NewWeatherRun(WeatherModel.EcmwfHres, 6, TimeZoneInfo.Utc, 5, 45, 6, 27, "ECMWF HRES 06z"),
        NewWeatherRun(WeatherModel.EcmwfHres, 12, TimeZoneInfo.Utc, 5, 45, 7, 34, "ECMWF HRES 12z"),
        NewWeatherRun(WeatherModel.EcmwfHres, 18, TimeZoneInfo.Utc, 5, 45, 6, 27, "ECMWF HRES 18z"),
        NewWeatherRun(WeatherModel.EcmwfEnsemble, 0, TimeZoneInfo.Utc, 6, 40, 7, 40, "ECMWF ENS 00z"),
        NewWeatherRun(WeatherModel.EcmwfEnsemble, 6, TimeZoneInfo.Utc, 6, 40, 7, 4, "ECMWF ENS 06z"),
        NewWeatherRun(WeatherModel.EcmwfEnsemble, 12, TimeZoneInfo.Utc, 6, 40, 7, 40, "ECMWF ENS 12z"),
        NewWeatherRun(WeatherModel.EcmwfEnsemble, 18, TimeZoneInfo.Utc, 6, 40, 7, 4, "ECMWF ENS 18z"),
        NewWeatherRun(WeatherModel.CpcOutlook, 15, s_newYorkTimeZone, 0, 0, 0, 5, "CPC 6-10 and 8-14 day outlooks"),
    ];

    private readonly List<WeatherEvent> _weatherEvents = new();
    private Timestamp _derivedEnd = Timestamp.MinValue;   // runs whose first data comes out before this are derived; MinValue = none yet

    /// The runs whose first data comes out from the last call's end (the start of today at the first call) to the end of the day after
    /// the publish lead. The list is reused by the next call.
    public List<WeatherEvent> DeriveRuns(Timestamp now)
    {
        // Step 1: the span this call adds
        _weatherEvents.Clear();
        Timestamp derivedStart = _derivedEnd == Timestamp.MinValue ? now.Date : _derivedEnd;
        Timestamp derivedEnd = (now + CalendarPublisher.PublishLead).Date.AddDays(2);

        // Step 2: each day's runs in it, from the day before (an 18z run's first data comes out the next day)
        for (Timestamp day = derivedStart.Date.AddDays(-1); day < derivedEnd; day = day.AddDays(1))
        {
            foreach (WeatherRun weatherRun in s_weatherRuns)
            {
                DateTime runTime = DateTime.SpecifyKind(day.ToDateTime.AddHours(weatherRun.RunHour), DateTimeKind.Unspecified);
                Timestamp runTimestamp = Timestamp.FromDateTime(TimeZoneInfo.ConvertTimeToUtc(runTime, weatherRun.TimeZone));
                Timestamp firstDataTimestamp = runTimestamp + weatherRun.FirstDataDelay;
                if (firstDataTimestamp < derivedStart || firstDataTimestamp >= derivedEnd)
                    continue;
                WeatherEvent weatherEvent = new() { WeatherModel = weatherRun.WeatherModel, RunTimestamp = runTimestamp, EndTimestamp = runTimestamp + weatherRun.LastDataDelay };
                weatherEvent.CalendarEventHeader.Timestamp = firstDataTimestamp;
                weatherEvent.CalendarEventHeader.Name = weatherRun.Name;
                _weatherEvents.Add(weatherEvent);
            }
        }
        _derivedEnd = derivedEnd;
        return _weatherEvents;
    }

    // One timetable row, its delays in hours and minutes
    private static WeatherRun NewWeatherRun(WeatherModel weatherModel, int runHour, TimeZoneInfo timeZone, int firstDataHours, int firstDataMinutes, int lastDataHours, int lastDataMinutes, string name) =>
        new(weatherModel, runHour, timeZone, Duration.FromMinutes(firstDataHours * 60 + firstDataMinutes), Duration.FromMinutes(lastDataHours * 60 + lastDataMinutes), name);
}
