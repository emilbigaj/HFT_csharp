using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Data;
using Tools;

namespace Provider;

/// The calendar's files under a server: CalendarEvents/<type>/<yyyy-MM-dd>.calendarevent, one per type and UTC day, a JSON line
/// per record. Records are appended only when new or amended and kept forever, so a backtest replays the calendar as it stood; the
/// last line of an event wins (see Spec.md "Calendar"). Cold path: the LoggingServer's calendar thread live, the simulator's
/// startup in a backtest; allocates freely.
public static class CalendarEventFiles
{
    private static readonly CalendarEventType[] s_calendarEventTypes = [CalendarEventType.Economic, CalendarEventType.Holiday, CalendarEventType.Corporate, CalendarEventType.Index, CalendarEventType.Contract];

    /// Appends each event its day file holds no line for, or holds an older version of. Returns how many lines it appended.
    public static int AppendCalendarEvents(FileSystemPath directoryPath, List<CalendarEvent128> calendarEvent128s)
    {
        int _appendedCount = 0;
        foreach (IGrouping<string, CalendarEvent128> fileCalendarEvent128s in calendarEvent128s.GroupBy(calendarEvent128 => GetFilePath(directoryPath, in calendarEvent128).ToString()))
        {
            // Step 1: what the file holds now, the last line of each event
            CalendarEventType calendarEventType = fileCalendarEvent128s.First().CalendarEvent.CalendarEventType;
            List<CalendarEvent128> filedCalendarEvent128s = ReadFile(fileCalendarEvent128s.Key, calendarEventType);

            // Step 2: a line for each event that is new or amended; it then counts as filed, so a repeat in the batch is not appended twice
            List<string> lines = new();
            foreach (CalendarEvent128 calendarEvent128 in fileCalendarEvent128s)
            {
                if (TrySetLatest(filedCalendarEvent128s, in calendarEvent128))
                    lines.Add(calendarEvent128.ToLine());
            }

            // Step 3: append them
            if (lines.Count == 0)
                continue;
            Directory.CreateDirectory(Path.GetDirectoryName(fileCalendarEvent128s.Key)!);
            File.AppendAllLines(fileCalendarEvent128s.Key, lines);
            _appendedCount += lines.Count;
        }
        return _appendedCount;
    }

    /// Every filed event on the days from firstDay up to, not including, endDay, the last line of each, in time order. Throws
    /// naming the file and line when a line does not parse.
    public static List<CalendarEvent128> ReadCalendarEvents(FileSystemPath directoryPath, Timestamp firstDay, Timestamp endDay)
    {
        List<CalendarEvent128> _calendarEvent128s = new();
        foreach (CalendarEventType calendarEventType in s_calendarEventTypes)
        {
            // Step 1: the type's day files in range, by the date in their names
            string calendarEventsDirectoryPath = Context.GetCalendarEventsDirectoryPath(directoryPath, calendarEventType);
            if (!Directory.Exists(calendarEventsDirectoryPath))
                continue;
            foreach (string filePath in Directory.EnumerateFiles(calendarEventsDirectoryPath, "*.calendarevent"))
            {
                bool isDayFile = DateTime.TryParseExact(Path.GetFileNameWithoutExtension(filePath), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime fileDate);
                Timestamp fileDay = Timestamp.FromDateTime(fileDate);
                if (!isDayFile || fileDay < firstDay || fileDay >= endDay)
                    continue;

                // Step 2: its events
                _calendarEvent128s.AddRange(ReadFile(filePath, calendarEventType));
            }
        }

        // Step 3: in time order. Why OrderBy: it is stable, so events at one time keep the type and file order they were read in
        return _calendarEvent128s.OrderBy(calendarEvent128 => calendarEvent128.CalendarEvent.Timestamp).ToList();
    }

    // The day file an event is filed in: its type's, on its UTC day
    private static FileSystemPath GetFilePath(FileSystemPath directoryPath, in CalendarEvent128 calendarEvent128) =>
        Context.GetCalendarEventsFilePath(directoryPath, calendarEvent128.CalendarEvent.CalendarEventType, calendarEvent128.CalendarEvent.Timestamp.ToDateTime);

    // A day file's events, the last line of each, in the order each first appeared; empty when there is no file
    private static List<CalendarEvent128> ReadFile(string filePath, CalendarEventType calendarEventType)
    {
        List<CalendarEvent128> _calendarEvent128s = new();
        if (!File.Exists(filePath))
            return _calendarEvent128s;
        int _lineNumber = 0;
        foreach (string line in File.ReadLines(filePath))
        {
            _lineNumber++;
            if (string.IsNullOrWhiteSpace(line))
                continue;
            CalendarEvent128 calendarEvent128;
            try
            {
                calendarEvent128 = CalendarEvent128.FromLine(calendarEventType, line);
            }
            catch (JsonException jsonException)
            {
                throw new InvalidDataException($"CalendarEventFiles.ReadFile: {filePath} line {_lineNumber} is not a {calendarEventType} event: {jsonException.Message}; correct or delete the line", jsonException);
            }
            TrySetLatest(_calendarEvent128s, in calendarEvent128);
        }
        return _calendarEvent128s;
    }

    // Puts the event in place of an older version of it in the list, or at the end; false when the list already holds it unchanged
    private static bool TrySetLatest(List<CalendarEvent128> calendarEvent128s, in CalendarEvent128 calendarEvent128)
    {
        for (int index = 0; index < calendarEvent128s.Count; index++)
        {
            if (!calendarEvent128s[index].IsSameEvent(in calendarEvent128))
                continue;
            if (calendarEvent128s[index].IsIdentical(in calendarEvent128))
                return false;
            calendarEvent128s[index] = calendarEvent128;
            return true;
        }
        calendarEvent128s.Add(calendarEvent128);
        return true;
    }
}
