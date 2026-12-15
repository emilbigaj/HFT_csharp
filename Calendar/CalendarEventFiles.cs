using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Tools;

namespace Calendar;

/// The calendar's files under a server: CalendarEvents/<type>/<yyyy-MM-dd>.calendarevent, one per downloaded type and UTC day of the
/// event, a JSON line per version, only ever appended, so a backtest replays each version when live first saw it (see Spec.md
/// "Calendar"). Contract and weather events are derived, never filed. Cold path: Calendar.exe live, the publisher's start in a
/// backtest; allocates freely.
public static class CalendarEventFiles
{
    /// A type's folder under the server's.
    public static FileSystemPath GetDirectoryPath(FileSystemPath serverDirectoryPath, CalendarEventType calendarEventType) =>
        serverDirectoryPath / "CalendarEvents" / calendarEventType.ToString();

    /// Appends each version to its day file, first cutting a torn last line a crash mid-append left.
    public static void Append<TEvent>(FileSystemPath serverDirectoryPath, List<TEvent> calendarEvents) where TEvent : unmanaged, ICalendarEvent<TEvent>
    {
        foreach (IGrouping<string, TEvent> dayCalendarEvents in calendarEvents.GroupBy(calendarEvent => GetFilePath<TEvent>(serverDirectoryPath, CalendarEvents.GetReadonlyHeader(in calendarEvent).Timestamp)))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(dayCalendarEvents.Key)!);
            CutTornLine(dayCalendarEvents.Key);
            File.AppendAllLines(dayCalendarEvents.Key, dayCalendarEvents.Select(calendarEvent => Json.SerializeToLine(calendarEvent)));
        }
    }

    /// Every filed version of the days from firstDay up to, not including, endDay, day by day, each day's in filed order. A torn last
    /// line is skipped; any other line that does not parse throws, naming the file and line.
    public static List<TEvent> ReadVersions<TEvent>(FileSystemPath serverDirectoryPath, Timestamp firstDay, Timestamp endDay) where TEvent : unmanaged, ICalendarEvent<TEvent>
    {
        List<TEvent> _calendarEvents = new();
        foreach (string filePath in GetDayFilePaths(GetDirectoryPath(serverDirectoryPath, TEvent.CalendarEventType), "*.calendarevent", firstDay, endDay))
            ReadFile(filePath, _calendarEvents);
        return _calendarEvents;
    }

    /// Every event in a folder of whole-file JSON day files, <yyyy-MM-dd>.<type>event (Z:\EconomicEvent\2026-11-12.economicevent), for the
    /// days from firstDay up to, not including, endDay, day by day: a backtest's history (see Spec.md "Calendar"). A file that does not parse throws, naming it.
    public static List<TEvent> ReadJsonDayFiles<TEvent>(FileSystemPath directoryPath, Timestamp firstDay, Timestamp endDay) where TEvent : unmanaged, ICalendarEvent<TEvent>
    {
        List<TEvent> _calendarEvents = new();
        foreach (string filePath in GetDayFilePaths(directoryPath, $"*.{TEvent.CalendarEventType.ToString().ToLowerInvariant()}event", firstDay, endDay))
        {
            try
            {
                using JsonDocument jsonDocument = JsonDocument.Parse(File.ReadAllText(filePath));
                foreach (JsonElement jsonElement in jsonDocument.RootElement.EnumerateArray())
                {
                    TEvent calendarEvent = Json.Deserialize<TEvent>(jsonElement.GetRawText());
                    CalendarEvents.GetHeader(ref calendarEvent).Header = new(TEvent.CalendarEventType);
                    _calendarEvents.Add(calendarEvent);
                }
            }
            catch (JsonException jsonException)
            {
                throw new InvalidDataException($"CalendarEventFiles.ReadJsonDayFiles: {filePath} is not a JSON array of {TEvent.CalendarEventType} events: {jsonException.Message}; correct or delete the file", jsonException);
            }
        }
        return _calendarEvents;
    }

    // A folder's day files matching the pattern, for the days from firstDay up to, not including, endDay, by the date in their names
    private static List<string> GetDayFilePaths(string directoryPath, string searchPattern, Timestamp firstDay, Timestamp endDay)
    {
        List<(Timestamp Day, string FilePath)> _dayFiles = new();
        if (!Directory.Exists(directoryPath))
            return new List<string>();
        foreach (string filePath in Directory.EnumerateFiles(directoryPath, searchPattern))
        {
            bool isDayFile = DateTime.TryParseExact(Path.GetFileNameWithoutExtension(filePath), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime fileDate);
            Timestamp fileDay = Timestamp.FromDateTime(fileDate);
            if (isDayFile && fileDay >= firstDay && fileDay < endDay)
                _dayFiles.Add((fileDay, filePath));
        }
        _dayFiles.Sort((first, second) => first.Day.CompareTo(second.Day));
        return _dayFiles.ConvertAll(dayFile => dayFile.FilePath);
    }

    /// The latest version of every filed event: the one first seen last.
    public static List<TEvent> ReadLatest<TEvent>(FileSystemPath serverDirectoryPath) where TEvent : unmanaged, ICalendarEvent<TEvent>
    {
        List<TEvent> _latestCalendarEvents = new();
        foreach (TEvent calendarEvent in ReadVersions<TEvent>(serverDirectoryPath, Timestamp.MinValue, Timestamp.MaxValue))
        {
            int latestIndex = _latestCalendarEvents.FindIndex(latestCalendarEvent => latestCalendarEvent.IsSameEvent(in calendarEvent));
            if (latestIndex < 0)
                _latestCalendarEvents.Add(calendarEvent);
            else if (CalendarEvents.GetReadonlyHeader(in calendarEvent).NicTimestamp >= CalendarEvents.GetReadonlyHeader(_latestCalendarEvents[latestIndex]).NicTimestamp)
                _latestCalendarEvents[latestIndex] = calendarEvent;
        }
        return _latestCalendarEvents;
    }

    // The day file a version is filed in: its type's, on its event's UTC day
    private static string GetFilePath<TEvent>(FileSystemPath serverDirectoryPath, Timestamp timestamp) where TEvent : unmanaged, ICalendarEvent<TEvent> =>
        GetDirectoryPath(serverDirectoryPath, TEvent.CalendarEventType) / $"{timestamp.ToDateTime:yyyy-MM-dd}.calendarevent";

    // A day file's versions, added in filed order; the type is stamped, since the folder names it and a hand-written line need not
    private static void ReadFile<TEvent>(string filePath, List<TEvent> calendarEvents) where TEvent : unmanaged, ICalendarEvent<TEvent>
    {
        string[] lines = File.ReadAllLines(filePath);
        bool isTorn = !File.ReadAllText(filePath).EndsWith('\n');
        for (int lineIndex = 0; lineIndex < lines.Length; lineIndex++)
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
                // Why skipped: a crash mid-append leaves the last line torn; the next append cuts it
                if (isTorn && lineIndex == lines.Length - 1)
                    continue;
                throw new InvalidDataException($"CalendarEventFiles.ReadFile: {filePath} line {lineIndex + 1} is not a {TEvent.CalendarEventType} event: {jsonException.Message}; correct or delete the line", jsonException);
            }
            CalendarEvents.GetHeader(ref calendarEvent).Header = new(TEvent.CalendarEventType);
            calendarEvents.Add(calendarEvent);
        }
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
