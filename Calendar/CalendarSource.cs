using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using Tools;

namespace Calendar;

/// The times one download covers in one folder: a filed event there, inside them, that the download no longer lists is cancelled.
public readonly record struct CalendarSpan(Timestamp Start, Timestamp End)
{
    /// The span widened to hold timestamp.
    public CalendarSpan With(Timestamp timestamp) => new(Start.Min(timestamp), End.Max(timestamp + Duration.FromNanoseconds(1)));

    public bool Contains(Timestamp timestamp) => timestamp >= Start && timestamp < End;
}

/// What one download of a source brought: its events, and the span it covers in each folder, keyed by GetSubdirectory(). Why per
/// folder: each CME product group lists its own trade dates. A folder without a span cancels nothing.
public readonly record struct CalendarDownload<TEvent>(List<TEvent> CalendarEvents, Dictionary<string, CalendarSpan> SpansBySubdirectory) where TEvent : unmanaged
{
    /// The earliest any span starts: nothing filed before it is read or kept, since no later download changes it; MinValue with no span.
    public Timestamp SpanStart => SpansBySubdirectory.Count == 0 ? Timestamp.MinValue : SpansBySubdirectory.Values.Min(calendarSpan => calendarSpan.Start);

    /// From this time on the download reports what the source saw happen (a weather run's data landing) or lists it whole (a CME
    /// week's sessions), so such an event is filed although it has happened; MaxValue, the default: the download only announces, and
    /// what has happened is never filed.
    public Timestamp ObservedStart { get; init; } = Timestamp.MaxValue;

    /// Widens the folder's span to hold timestamp.
    public void WidenSpan(string subdirectory, Timestamp timestamp) =>
        SpansBySubdirectory[subdirectory] = SpansBySubdirectory.TryGetValue(subdirectory, out CalendarSpan calendarSpan) ? calendarSpan.With(timestamp) : new(timestamp, timestamp + Duration.FromNanoseconds(1));
}

/// What every downloaded source shares: one HttpClient, and text cut to fit a row. Cold path: CalendarDownloader; allocates freely.
public static class CalendarSources
{
    private static readonly HttpClient s_httpClient = NewHttpClient();

    public static HttpClient HttpClient => s_httpClient;

    /// The body at url. Throws when it cannot be downloaded.
    public static string GetString(string url) => s_httpClient.GetStringAsync(url).GetAwaiter().GetResult();

    /// The text, cut to the row's 8 characters.
    public static String8 NewString8(string text) => text.Length <= 8 ? text : text[..8];

    /// The text, cut to the row's 64 characters.
    public static String64 NewString64(string text) => text.Length <= 64 ? text : text[..64];

    // Why a generic agent: Forex Factory refuses requests without one, and nothing identifying is sent
    private static HttpClient NewHttpClient()
    {
        HttpClient httpClient = new() { Timeout = TimeSpan.FromSeconds(60) };
        httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; CalendarFetcher/1.0)");
        return httpClient;
    }
}

/// One downloaded source of one event type, live only: downloads when due, files every new, amended or cancelled version stamped
/// with when it was first seen, and returns them (see Spec.md "Calendar"). Cold path: CalendarDownloader's main thread; allocates freely.
public sealed class CalendarSource<TEvent> where TEvent : unmanaged, ICalendarEvent<TEvent>
{
    private readonly FileSystemPath _directoryPath;              // the type's folder
    private readonly Duration _downloadInterval;
    private readonly Func<Timestamp, CalendarDownload<TEvent>> _download;
    private List<TEvent>? _latestCalendarEvents;                 // the latest version of each filed event from the span on, read from the files at the first download
    private Timestamp _downloadTimestamp = Timestamp.MinValue;   // the last download tried
    private bool _isFailing;                                     // the last download or filing failed: tried again at each pass, and the next failure is not raised again

    public CalendarSource(FileSystemPath directoryPath, Duration downloadInterval, Func<Timestamp, CalendarDownload<TEvent>> download)
    {
        _directoryPath = directoryPath;
        _downloadInterval = downloadInterval;
        _download = download;
    }

    /// Downloads when due, files what changed and returns it; empty when not due or when the download or filing failed. A failure is
    /// raised on Clock.Exception once per run of failures, and tried again at each pass until a download is filed.
    public List<TEvent> DownloadChanges(Timestamp now)
    {
        // Step 1: due once the interval has passed since the last try, or at once while failing
        if (!_isFailing && now - _downloadTimestamp < _downloadInterval)
            return new List<TEvent>();
        _downloadTimestamp = now;

        // Step 2: the download. Why the catch: one source down must not stop the others
        CalendarDownload<TEvent> calendarDownload;
        try
        {
            calendarDownload = _download(now);
        }
        catch (Exception exception)
        {
            if (!_isFailing)
                Clock.OnException(new InvalidOperationException($"CalendarSource<{typeof(TEvent).Name}>.DownloadChanges: the download for {_directoryPath} failed, tried again at each pass until it works: {exception.Message}", exception));
            _isFailing = true;
            return new List<TEvent>();
        }

        // Step 3: what differs from the files, appended. Why the catch: Z: away must not stop the others, and the next try files it (see Spec.md "CalendarDownloader")
        List<TEvent> changedCalendarEvents;
        try
        {
            _latestCalendarEvents ??= CalendarEventFiles.ReadLatest<TEvent>(_directoryPath, calendarDownload.SpanStart.Date);
            changedCalendarEvents = NewChanges(in calendarDownload, now);
            CalendarEventFiles.Append(_directoryPath, changedCalendarEvents);
        }
        catch (Exception exception)
        {
            _latestCalendarEvents = null;
            if (!_isFailing)
                Clock.OnException(new IOException($"CalendarSource<{typeof(TEvent).Name}>.DownloadChanges: filing in {_directoryPath} failed, tried again at each pass until it works: {exception.Message}", exception));
            _isFailing = true;
            return new List<TEvent>();
        }
        _isFailing = false;

        // Step 4: forget events before every span, which no later download changes. Why: a year of sessions would make each comparison slow
        _latestCalendarEvents.RemoveAll(latestCalendarEvent => CalendarEvents.GetReadonlyHeader(in latestCalendarEvent).Timestamp < calendarDownload.SpanStart);
        return changedCalendarEvents;
    }

    // Each event the download lists that is new or differs from its latest version, stamped now; then a cancelled copy of each filed
    // event in the span that it no longer lists. Why never one that has happened: a source's view of the past is partial (a CME
    // file's first days) or late, and what live saw then stands (see Spec.md "Calendar")
    private List<TEvent> NewChanges(in CalendarDownload<TEvent> calendarDownload, Timestamp now)
    {
        // Step 1: the listed events
        List<TEvent> latestCalendarEvents = _latestCalendarEvents!;
        int filedCount = latestCalendarEvents.Count;
        HashSet<int> _listedIndexes = new();
        List<TEvent> _changedCalendarEvents = new();
        foreach (TEvent downloadedCalendarEvent in calendarDownload.CalendarEvents)
        {
            int latestIndex = latestCalendarEvents.FindIndex(latestCalendarEvent => latestCalendarEvent.IsSameEvent(in downloadedCalendarEvent));
            _listedIndexes.Add(latestIndex);
            bool isUnchanged = latestIndex >= 0 && CalendarEvents.IsSameVersion(latestCalendarEvents[latestIndex], in downloadedCalendarEvent);
            Timestamp downloadedTimestamp = CalendarEvents.GetReadonlyHeader(in downloadedCalendarEvent).Timestamp;
            bool hasHappened = downloadedTimestamp <= now && downloadedTimestamp < calendarDownload.ObservedStart;
            if (isUnchanged || hasHappened)
                continue;
            TEvent changedCalendarEvent = downloadedCalendarEvent;
            CalendarEvents.GetHeader(ref changedCalendarEvent).NicTimestamp = now;
            _changedCalendarEvents.Add(changedCalendarEvent);
            if (latestIndex >= 0)
                latestCalendarEvents[latestIndex] = changedCalendarEvent;
            else
                latestCalendarEvents.Add(changedCalendarEvent);
        }

        // Step 2: the filed events of the span it no longer lists, cancelled
        for (int latestIndex = 0; latestIndex < filedCount; latestIndex++)
        {
            TEvent cancelledCalendarEvent = latestCalendarEvents[latestIndex];
            ref CalendarEventHeader cancelledHeader = ref CalendarEvents.GetHeader(ref cancelledCalendarEvent);
            bool isInFutureSpan = calendarDownload.SpansBySubdirectory.TryGetValue(cancelledCalendarEvent.GetSubdirectory(), out CalendarSpan calendarSpan) && calendarSpan.Contains(cancelledHeader.Timestamp) && cancelledHeader.Timestamp > now;
            if (!isInFutureSpan || cancelledHeader.IsCancelled || _listedIndexes.Contains(latestIndex))
                continue;
            cancelledHeader.IsCancelled = true;
            cancelledHeader.NicTimestamp = now;
            _changedCalendarEvents.Add(cancelledCalendarEvent);
            latestCalendarEvents[latestIndex] = cancelledCalendarEvent;
        }
        return _changedCalendarEvents;
    }
}
