using System;
using System.Collections.Generic;
using System.Net.Http;
using Tools;

namespace Calendar;

/// What one download of a source brought: its events, and the span they cover, inside which a filed event the download no longer
/// lists is cancelled. An empty span cancels nothing.
public readonly record struct CalendarDownload<TEvent>(List<TEvent> CalendarEvents, Timestamp SpanStart, Timestamp SpanEnd) where TEvent : unmanaged;

/// What every downloaded source shares: one HttpClient, and text cut to fit a row. Cold path: Calendar.exe; allocates freely.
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
/// with when it was first seen, and hands those versions back to be published (see Spec.md "Calendar"). Cold path: Calendar.exe's
/// clock thread; allocates freely.
public sealed class CalendarSource<TEvent> where TEvent : unmanaged, ICalendarEvent<TEvent>
{
    private readonly FileSystemPath _directoryPath;
    private readonly Duration _downloadInterval;
    private readonly Func<Timestamp, CalendarDownload<TEvent>> _download;
    private List<TEvent>? _latestCalendarEvents;                 // the latest version of each filed event, read from the files at the first download
    private Timestamp _downloadTimestamp = Timestamp.MinValue;   // the last download that succeeded
    private bool _isFailing;                                     // the last download failed, so the next failure is not raised again

    public CalendarSource(FileSystemPath directoryPath, Duration downloadInterval, Func<Timestamp, CalendarDownload<TEvent>> download)
    {
        _directoryPath = directoryPath;
        _downloadInterval = downloadInterval;
        _download = download;
    }

    /// Downloads when due, files what changed and returns it; empty when not due or when the download failed. A failure is raised on
    /// Clock.Exception once per run of failures, and retried at the next pass.
    public List<TEvent> DownloadChanges(Timestamp now)
    {
        // Step 1: due once the interval has passed since the last download that succeeded
        if (now - _downloadTimestamp < _downloadInterval)
            return new List<TEvent>();

        // Step 2: the download. Why the catch: one source down must not stop the others, nor the publishing
        CalendarDownload<TEvent> calendarDownload;
        try
        {
            calendarDownload = _download(now);
        }
        catch (Exception exception)
        {
            if (!_isFailing)
                Clock.OnException(new InvalidOperationException($"CalendarSource<{typeof(TEvent).Name}>.DownloadChanges: the download failed, retried each hour until it works: {exception.Message}", exception));
            _isFailing = true;
            return new List<TEvent>();
        }
        _isFailing = false;
        _downloadTimestamp = now;

        // Step 3: what differs from the files, appended to them
        _latestCalendarEvents ??= CalendarEventFiles.ReadLatest<TEvent>(_directoryPath);
        List<TEvent> changedCalendarEvents = NewChanges(in calendarDownload, now);
        CalendarEventFiles.Append(_directoryPath, changedCalendarEvents);
        return changedCalendarEvents;
    }

    // Each event the download lists that is new or differs from its latest version, stamped now (always known, 0, when first seen
    // after it happened); then a cancelled copy of each filed event in the span that it no longer lists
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
            if (isUnchanged)
                continue;
            TEvent changedCalendarEvent = downloadedCalendarEvent;
            ref CalendarEventHeader changedHeader = ref CalendarEvents.GetHeader(ref changedCalendarEvent);
            changedHeader.NicTimestamp = latestIndex < 0 && changedHeader.Timestamp <= now ? Timestamp.MinValue : now;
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
            bool isInSpan = cancelledHeader.Timestamp >= calendarDownload.SpanStart && cancelledHeader.Timestamp < calendarDownload.SpanEnd;
            if (!isInSpan || cancelledHeader.IsCancelled || _listedIndexes.Contains(latestIndex))
                continue;
            cancelledHeader.IsCancelled = true;
            cancelledHeader.NicTimestamp = now;
            _changedCalendarEvents.Add(cancelledCalendarEvent);
            latestCalendarEvents[latestIndex] = cancelledCalendarEvent;
        }
        return _changedCalendarEvents;
    }
}
