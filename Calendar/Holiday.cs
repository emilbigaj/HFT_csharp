using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Data;
using Provider;
using Tools;

namespace Calendar;

/// One break in a CME product group's trading that its normal week does not have: a closed day, an early close, a late open.
/// 104 bytes. Cold path.
[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
[method: MethodImpl(MethodImplOptions.AggressiveInlining)]
public struct HolidayEvent() : ICalendarEvent<HolidayEvent>
{
    public CalendarEventHeader CalendarEventHeader = new(CalendarEventType.Holiday);   // @0: Timestamp = trading stops; Name = the holiday
    public String4 ProductGroupRoot;             // @88: as InstrumentDefinition.ProductGroupRoot (MDP3 tag 1151)
    private byte _reserved0;                     // @92
    private byte _reserved1;
    private byte _reserved2;
    private byte _reserved3;                     // @95
    public Timestamp EndTimestamp;               // @96: trading resumes

    public static CalendarEventType CalendarEventType => CalendarEventType.Holiday;

    /// Its stop and its group: changed hours are a cancel and a new break.
    public readonly bool IsSameEvent(in HolidayEvent other) =>
        CalendarEventHeader.Timestamp == other.CalendarEventHeader.Timestamp && ProductGroupRoot == other.ProductGroupRoot;
}

/// Which holidays a handler gets. Why a list, not bits: a product group root is a name, not a number. Cold path.
public struct HolidayEventFilter() : ICalendarEventFilter<HolidayEvent>
{
    public String4[] ProductGroupRoots = [];   // e.g. the roots of the strategy's instruments; empty = any

    public readonly bool IsMatch(in HolidayEvent holidayEvent) =>
        ProductGroupRoots.Length == 0 || Array.IndexOf(ProductGroupRoots, holidayEvent.ProductGroupRoot) >= 0;
}

/// The holidays' source: CME's Reference Data API trading schedules (every product group's open and close times, about a year
/// back to more than a year ahead, in UTC), with names from Nager.Date's US public holidays. A break between two open periods is
/// a holiday when its shape, the weekday it stops in Chicago and how long it lasts, is not the normal week's: the daily halt and
/// the weekend come every week, a holiday's shape a few times a year (see Spec.md "Calendar"). The API's credentials are read
/// from their file into memory only, never written or shown. Cold path: Calendar.exe's clock thread; allocates freely.
public static class CmeTradingSchedules
{
    public static FileSystemPath CredentialsFilePath { get; set; } = Context.DirectoriesRoot / "CME" / "Config" / "ReferenceDataApi.json";
    public static string CredentialsEnvironment { get; set; } = "Production";
    public static string HolidayNamesUrlFormat { get; set; } = "https://date.nager.at/api/v3/PublicHolidays/{0}/US";

    private const int s_pageSize = 25;                // Why: the API refuses 30 or more trading schedules a page
    private const int s_usualWeekShare = 3;           // a break whose like comes in a third of the weeks around it or more is the normal week's
    private const long s_daylightSavingMinutes = 60;  // breaks this close in length are alike: a switch weekend's break is an hour off
    private static readonly Duration s_usualWindow = Duration.FromDays(42);   // each side of a break: the weeks its like are counted in
    private static readonly TimeZoneInfo s_chicagoTimeZone = TimeZoneInfo.FindSystemTimeZoneById("America/Chicago");

    /// Every product group's holiday breaks, downloaded now, and the span the schedules running now all cover. Throws when a
    /// download fails or the credentials file is missing.
    public static CalendarDownload<HolidayEvent> Download(Timestamp now) => FromSchedules(DownloadSchedules(), now);

    /// Every product group's holiday breaks in the API's trading schedules, and the span the schedules running now all cover;
    /// downloads the holidays' names.
    public static CalendarDownload<HolidayEvent> FromSchedules(List<JsonElement> schedules, Timestamp now)
    {
        // Step 1: the events, and the span the running schedules cover
        List<HolidayEvent> _holidayEvents = new();
        Timestamp _spanStart = Timestamp.MinValue;
        Timestamp _spanEnd = Timestamp.MaxValue;
        HolidayNames holidayNames = new();
        foreach (JsonElement schedule in schedules)
        {
            // Step 2: its open periods; a test schedule is skipped
            if (schedule.GetProperty("scheduleNames").ToString().Contains("TEST GROUP", StringComparison.Ordinal))
                continue;
            List<(Timestamp Start, Timestamp End)> openPeriods = NewOpenPeriods(schedule);
            if (openPeriods.Count < 2)
                continue;
            // Why only one running now: a group moves to a new schedule on a date, so one that ended or has not begun bounds nothing
            bool isRunningNow = openPeriods[0].Start <= now && now < openPeriods[^1].End;
            if (isRunningNow)
            {
                _spanStart = _spanStart.Max(openPeriods[0].Start);
                _spanEnd = _spanEnd.Min(openPeriods[^1].End);
            }

            // Step 3: its unusual breaks, named, one event per product group
            foreach ((Timestamp stopTimestamp, Timestamp resumeTimestamp) in NewHolidayBreaks(openPeriods))
            {
                String64 name = GetHolidayName(stopTimestamp, resumeTimestamp, holidayNames);
                foreach (JsonElement groupElement in schedule.GetProperty("applicableGlobexGroupCodes").EnumerateArray())
                {
                    string productGroupRoot = groupElement.GetString() ?? "";
                    if (productGroupRoot.Length is 0 or > 4)
                        continue;
                    HolidayEvent holidayEvent = new() { ProductGroupRoot = productGroupRoot, EndTimestamp = resumeTimestamp };
                    holidayEvent.CalendarEventHeader.Timestamp = stopTimestamp;
                    holidayEvent.CalendarEventHeader.Name = name;
                    _holidayEvents.Add(holidayEvent);
                }
            }
        }
        return _spanStart >= _spanEnd ? new CalendarDownload<HolidayEvent>(_holidayEvents, Timestamp.MinValue, Timestamp.MinValue) : new CalendarDownload<HolidayEvent>(_holidayEvents, _spanStart, _spanEnd);
    }

    // Every trading schedule, page by page with one token. Why the credentials never leave this method: they must not reach a log
    private static List<JsonElement> DownloadSchedules()
    {
        // Step 1: the environment's id, password and addresses
        if (!File.Exists(CredentialsFilePath))
            throw new FileNotFoundException($"CmeTradingSchedules.DownloadSchedules: {CredentialsFilePath} is missing, must hold the Reference Data API credentials; copy it from the CME box");
        using JsonDocument credentialsDocument = JsonDocument.Parse(File.ReadAllText(CredentialsFilePath));
        JsonElement credentials = credentialsDocument.RootElement.GetProperty(CredentialsEnvironment);

        // Step 2: a token, the id and password as Basic authentication for client credentials
        using HttpRequestMessage tokenRequest = new(HttpMethod.Post, credentials.GetString("TokenUrl"));
        tokenRequest.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{credentials.GetString("ApiId")}:{credentials.GetString("Password")}")));
        tokenRequest.Content = new StringContent("grant_type=client_credentials", Encoding.ASCII, "application/x-www-form-urlencoded");
        using HttpResponseMessage tokenResponse = CalendarSources.HttpClient.Send(tokenRequest);
        tokenResponse.EnsureSuccessStatusCode();
        using JsonDocument tokenDocument = JsonDocument.Parse(tokenResponse.Content.ReadAsStringAsync().GetAwaiter().GetResult());
        string token = tokenDocument.RootElement.GetString("access_token");

        // Step 3: the pages, until one has no next
        List<JsonElement> _schedules = new();
        for (int pageIndex = 0; ; pageIndex++)
        {
            using HttpRequestMessage pageRequest = new(HttpMethod.Get, $"{credentials.GetString("BaseUrl")}/tradingSchedules?page={pageIndex}&size={s_pageSize}");
            pageRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using HttpResponseMessage pageResponse = CalendarSources.HttpClient.Send(pageRequest);
            pageResponse.EnsureSuccessStatusCode();
            using JsonDocument pageDocument = JsonDocument.Parse(pageResponse.Content.ReadAsStringAsync().GetAwaiter().GetResult());
            foreach (JsonElement schedule in pageDocument.RootElement.GetProperty("_embedded").GetProperty("tradingSchedules").EnumerateArray())
                _schedules.Add(schedule.Clone());
            if (!pageDocument.RootElement.GetProperty("_links").TryGetProperty("next", out _))
                return _schedules;
        }
    }

    // A schedule's open periods in time order: from each "open" to the next event that is not (paused, pcp, closed)
    private static List<(Timestamp Start, Timestamp End)> NewOpenPeriods(JsonElement schedule)
    {
        // Step 1: every market event, in time order
        List<(Timestamp Timestamp, bool IsOpen)> _marketEvents = new();
        foreach (JsonElement dateElement in schedule.GetProperty("marketEventsByDate").EnumerateArray())
        {
            foreach (JsonElement marketEventElement in dateElement.GetProperty("marketEvents").EnumerateArray())
            {
                DateTime marketEventTime = DateTime.ParseExact(marketEventElement.GetString("marketEventTime"), "MM/dd/yyyy HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
                _marketEvents.Add((Timestamp.FromDateTime(marketEventTime), marketEventElement.GetString("marketEventType") == "open"));
            }
        }
        _marketEvents.Sort((first, second) => first.Timestamp.CompareTo(second.Timestamp));

        // Step 2: the periods between
        List<(Timestamp Start, Timestamp End)> _openPeriods = new();
        Timestamp _openTimestamp = Timestamp.MinValue;   // MinValue: not open
        foreach ((Timestamp timestamp, bool isOpen) in _marketEvents)
        {
            if (isOpen && _openTimestamp == Timestamp.MinValue)
                _openTimestamp = timestamp;
            else if (!isOpen && _openTimestamp != Timestamp.MinValue)
            {
                _openPeriods.Add((_openTimestamp, timestamp));
                _openTimestamp = Timestamp.MinValue;
            }
        }
        return _openPeriods;
    }

    // The breaks between open periods that are not the normal week's: in the weeks around one (s_usualWindow each side, within the
    // schedule), fewer than a third as many breaks stop on its Chicago weekday an hour or less longer or shorter (see Spec.md
    // "Calendar"). Why the weeks around it: a schedule's hours change, so an old week's breaks are rare over the whole schedule. Why
    // lengths, not clock times: a schedule kept in another zone moves against Chicago's for the weeks their daylight saving differs
    private static List<(Timestamp Stop, Timestamp Resume)> NewHolidayBreaks(List<(Timestamp Start, Timestamp End)> openPeriods)
    {
        // Step 1: each break, with its shape
        List<(Timestamp Stop, Timestamp Resume, DayOfWeek StopDay, long Minutes)> _breaks = new();
        for (int periodIndex = 1; periodIndex < openPeriods.Count; periodIndex++)
        {
            (DayOfWeek stopDay, long minutes) = GetShape(openPeriods[periodIndex - 1].End, openPeriods[periodIndex].Start);
            _breaks.Add((openPeriods[periodIndex - 1].End, openPeriods[periodIndex].Start, stopDay, minutes));
        }

        // Step 2: those whose like come seldom in the weeks around them
        List<(Timestamp Stop, Timestamp Resume)> _holidayBreaks = new();
        foreach ((Timestamp stopTimestamp, Timestamp resumeTimestamp, DayOfWeek stopDay, long minutes) in _breaks)
        {
            Timestamp windowStart = (stopTimestamp - s_usualWindow).Max(openPeriods[0].Start);
            Timestamp windowEnd = (stopTimestamp + s_usualWindow).Min(openPeriods[^1].End);
            double usualCount = (windowEnd - windowStart).TotalDays / 7 / s_usualWeekShare;
            int alikeCount = _breaks.Count(other => other.Stop >= windowStart && other.Stop <= windowEnd && other.StopDay == stopDay && Math.Abs(other.Minutes - minutes) <= s_daylightSavingMinutes);
            if (alikeCount < usualCount)
                _holidayBreaks.Add((stopTimestamp, resumeTimestamp));
        }
        return _holidayBreaks;
    }

    // A break's shape: the Chicago weekday it stops, and its length in minutes
    private static (DayOfWeek StopDay, long Minutes) GetShape(Timestamp stopTimestamp, Timestamp resumeTimestamp) =>
        (TimeZoneInfo.ConvertTimeFromUtc(stopTimestamp.ToDateTime, s_chicagoTimeZone).DayOfWeek, (long)(resumeTimestamp - stopTimestamp).TotalSeconds / 60);

    // A US public holiday on a Chicago day the break covers, a nationwide one first; else a nationwide one the day before it stops,
    // as an early close; else "Holiday"
    private static String64 GetHolidayName(Timestamp stopTimestamp, Timestamp resumeTimestamp, HolidayNames holidayNames)
    {
        // Step 1: a holiday on a day the break covers. Why nationwide first: a long weekend covers state ones too (Lincoln's Birthday before Presidents Day)
        DateOnly stopDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(stopTimestamp.ToDateTime, s_chicagoTimeZone));
        DateOnly resumeDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(resumeTimestamp.ToDateTime, s_chicagoTimeZone));
        foreach (bool isNationwideOnly in new[] { true, false })
        {
            for (DateOnly day = stopDay; day <= resumeDay; day = day.AddDays(1))
            {
                if (holidayNames.TryGetName(day, isNationwideOnly, out string? holidayName))
                    return CalendarSources.NewString64(holidayName);
            }
        }

        // Step 2: the day after a holiday, as the Friday after Thanksgiving
        return holidayNames.TryGetName(stopDay.AddDays(-1), isNationwideOnly: true, out string? previousHolidayName)
            ? CalendarSources.NewString64($"{previousHolidayName} (early close)")
            : "Holiday";
    }

    // The US public holidays by day, each year's list downloaded the first time a day of it is asked for, a nationwide holiday
    // winning over a state one on the same day. One per download.
    private sealed class HolidayNames
    {
        private readonly Dictionary<DateOnly, (string Name, bool IsNationwide)> _holidaysByDay = new();
        private readonly HashSet<int> _loadedYears = new();

        public bool TryGetName(DateOnly day, bool isNationwideOnly, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? holidayName)
        {
            // Step 1: the year's holidays, once
            if (_loadedYears.Add(day.Year))
            {
                using JsonDocument holidaysDocument = JsonDocument.Parse(CalendarSources.GetString(string.Format(CultureInfo.InvariantCulture, HolidayNamesUrlFormat, day.Year)));
                foreach (JsonElement holidayElement in holidaysDocument.RootElement.EnumerateArray())
                {
                    DateOnly holidayDay = DateOnly.ParseExact(holidayElement.GetString("date"), "yyyy-MM-dd", CultureInfo.InvariantCulture);
                    bool isNationwide = holidayElement.GetProperty("global").GetBoolean();
                    if (isNationwide || !_holidaysByDay.ContainsKey(holidayDay))
                        _holidaysByDay[holidayDay] = (holidayElement.GetString("name"), isNationwide);
                }
            }

            // Step 2: the day's, if it is nationwide when only those are wanted
            bool isFound = _holidaysByDay.TryGetValue(day, out (string Name, bool IsNationwide) holiday) && (holiday.IsNationwide || !isNationwideOnly);
            holidayName = isFound ? holiday.Name : null;
            return isFound;
        }
    }
}
