using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Tools;

namespace Calendar;

/// The calendar's files: under a type's folder, each event's GetSubdirectory(), then <yyyy-MM-dd>.<type>event, one per UTC day of the
/// event, a JSON line per version, only ever appended, so a backtest replays each version when live first saw it (see Spec.md
/// "Calendar"). Each type has one folder that live appends to and backtests read, Z:\EconomicEvent, Z:\ReportEvent; sessions one per
/// CME environment, under TradingSessionList.GetDirectoryPath. Contract and weather events are derived, never filed. Cold path: CalendarPublisher live, the
/// publisher's start in a backtest; allocates freely.
public static class CalendarEventFiles
{
    /// The root of every type's folder, the same for live and backtests (see Spec.md "Calendar").
    public static FileSystemPath DirectoryPath { get; set; } = @"Z:\";

    /// A type's folder: Z:\EconomicEvent, Z:\ReportEvent.
    public static FileSystemPath GetDirectoryPath(CalendarEventType calendarEventType) => DirectoryPath / $"{calendarEventType}Event";

    /// A type's day-file extension: "economicevent", "sessionevent".
    public static string GetFileExtension<TEvent>() where TEvent : unmanaged, ICalendarEvent<TEvent> =>
        $"{TEvent.CalendarEventType.ToString().ToLowerInvariant()}event";

    /// Appends each version to its day file, first cutting a torn last line a crash mid-append left.
    public static void Append<TEvent>(FileSystemPath directoryPath, List<TEvent> calendarEvents) where TEvent : unmanaged, ICalendarEvent<TEvent>
    {
        foreach (IGrouping<string, TEvent> dayCalendarEvents in calendarEvents.GroupBy(calendarEvent => GetFilePath(directoryPath, in calendarEvent)))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(dayCalendarEvents.Key)!);
            CutTornLine(dayCalendarEvents.Key);
            File.AppendAllLines(dayCalendarEvents.Key, dayCalendarEvents.Select(calendarEvent => Json.SerializeToLine(calendarEvent)));
        }
    }

    /// Every filed version of the days from firstDay up to, not including, endDay, in every subfolder, day by day, each day's in
    /// filed order; given the line counts of an earlier read, only the lines filed since, counted on. A last line without its
    /// newline is not read yet; any other line that does not parse throws, naming the file and line.
    public static List<TEvent> ReadVersions<TEvent>(FileSystemPath directoryPath, Timestamp firstDay, Timestamp endDay, Dictionary<string, int>? lineCountsByFilePath = null) where TEvent : unmanaged, ICalendarEvent<TEvent>
    {
        List<TEvent> _calendarEvents = new();
        lineCountsByFilePath ??= new();
        foreach (string filePath in GetDayFilePaths(directoryPath, $"*.{GetFileExtension<TEvent>()}", firstDay, endDay))
            ReadFile(filePath, _calendarEvents, lineCountsByFilePath);
        return _calendarEvents;
    }

    // A folder's day files matching the pattern, in it and every subfolder, for the days from firstDay up to, not including, endDay,
    // by the date in their names, day by day
    private static List<string> GetDayFilePaths(string directoryPath, string searchPattern, Timestamp firstDay, Timestamp endDay)
    {
        List<(Timestamp Day, string FilePath)> _dayFiles = new();
        if (!Directory.Exists(directoryPath))
            return new List<string>();
        foreach (string filePath in Directory.EnumerateFiles(directoryPath, searchPattern, SearchOption.AllDirectories))
        {
            bool isDayFile = DateTime.TryParseExact(Path.GetFileNameWithoutExtension(filePath), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime fileDate);
            Timestamp fileDay = Timestamp.FromDateTime(fileDate);
            if (isDayFile && fileDay >= firstDay && fileDay < endDay)
                _dayFiles.Add((fileDay, filePath));
        }
        _dayFiles.Sort((first, second) => first.Day != second.Day ? first.Day.CompareTo(second.Day) : string.CompareOrdinal(first.FilePath, second.FilePath));
        return _dayFiles.ConvertAll(dayFile => dayFile.FilePath);
    }

    /// The latest version of every event filed from firstDay on: the one first seen last.
    public static List<TEvent> ReadLatest<TEvent>(FileSystemPath directoryPath, Timestamp firstDay) where TEvent : unmanaged, ICalendarEvent<TEvent>
    {
        List<TEvent> _latestCalendarEvents = new();
        foreach (TEvent calendarEvent in ReadVersions<TEvent>(directoryPath, firstDay, Timestamp.MaxValue))
        {
            int latestIndex = _latestCalendarEvents.FindIndex(latestCalendarEvent => latestCalendarEvent.IsSameEvent(in calendarEvent));
            if (latestIndex < 0)
                _latestCalendarEvents.Add(calendarEvent);
            else if (CalendarEvents.GetReadonlyHeader(in calendarEvent).NicTimestamp >= CalendarEvents.GetReadonlyHeader(_latestCalendarEvents[latestIndex]).NicTimestamp)
                _latestCalendarEvents[latestIndex] = calendarEvent;
        }
        return _latestCalendarEvents;
    }

    // The day file a version is filed in: its type folder's, its own subfolder, on its event's UTC day
    private static string GetFilePath<TEvent>(FileSystemPath directoryPath, in TEvent calendarEvent) where TEvent : unmanaged, ICalendarEvent<TEvent> =>
        directoryPath / calendarEvent.GetSubdirectory() / $"{CalendarEvents.GetReadonlyHeader(in calendarEvent).Timestamp.ToDateTime:yyyy-MM-dd}.{GetFileExtension<TEvent>()}";

    // A day file's full lines after those counted, added in filed order, and its new count. Why a last line without its newline is
    // left: an append is writing it, or a crash left it and the next append cuts it. The type is stamped, since the folder names it
    // and a hand-written line need not
    private static void ReadFile<TEvent>(string filePath, List<TEvent> calendarEvents, Dictionary<string, int> lineCountsByFilePath) where TEvent : unmanaged, ICalendarEvent<TEvent>
    {
        string[] lines = File.ReadAllText(filePath).Split('\n');
        int fullLineCount = lines.Length - 1;
        lineCountsByFilePath.TryGetValue(filePath, out int readLineCount);
        for (int lineIndex = readLineCount; lineIndex < fullLineCount; lineIndex++)
        {
            if (string.IsNullOrWhiteSpace(lines[lineIndex]))
                continue;
            TEvent calendarEvent;
            try
            {
                calendarEvent = Json.Deserialize<TEvent>(lines[lineIndex]);
            }
            catch (JsonException jsonException)
            {
                throw new InvalidDataException($"CalendarEventFiles.ReadFile: {filePath} line {lineIndex + 1} is not a {TEvent.CalendarEventType} event: {jsonException.Message}; correct or delete the line", jsonException);
            }
            CalendarEvents.GetHeader(ref calendarEvent).Header = new(TEvent.CalendarEventType);
            calendarEvents.Add(calendarEvent);
        }
        lineCountsByFilePath[filePath] = fullLineCount;
    }

    // Cuts the file back to its last full line, so a line appended next does not join a torn one
    private static void CutTornLine(string filePath)
    {
        if (!File.Exists(filePath))
            return;
        byte[] bytes = File.ReadAllBytes(filePath);
        if (bytes.Length == 0 || bytes[^1] == (byte)'\n')
            return;
        using FileStream fileStream = new(filePath, FileMode.Open, FileAccess.Write);
        fileStream.SetLength(Array.LastIndexOf(bytes, (byte)'\n') + 1);
    }
}
