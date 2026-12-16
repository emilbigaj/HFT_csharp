using System;
using System.IO;
using System.Linq;
using System.Threading;
using Calendar;
using Provider;
using Tools;

// CalendarDownloader: runs 24/7, one at a time; each hour downloads every due source (Forex Factory, each CME environment's
// TradingSessionList.dat and the weather buckets hourly, NASS daily) and appends what changed to Z:, which every server
// reads, live and in a backtest; alerts on its own Telegram; Ctrl+C or SIGTERM stops it after the source it is downloading (see
// Spec.md "Calendar downloader"). Cold path: the process has no hot path, so it allocates freely.
Clock.Mode = ClockMode.Realtime;
FileSystemPath directoryPath = Context.DirectoriesRoot / "CalendarDownloader";
FileSystemPath heartbeatFilePath = directoryPath / "CalendarDownloader.heartbeat";
Duration heartbeatTimeout = Duration.FromHours(2);   // Why 2 hours: the heartbeat is hourly, and a pass's downloads can hold the next one back

// Step 1: refuse while another downloader is alive: on this machine its process, on another its heartbeat
if (File.Exists(heartbeatFilePath))
{
    CalendarDownloaderHeartbeat heartbeat = Json.Deserialize<CalendarDownloaderHeartbeat>(File.ReadAllText(heartbeatFilePath));
    bool isOtherDownloaderAlive = heartbeat.MachineName == Platform.Name
        ? heartbeat.ProcessId != Environment.ProcessId && ProcessId.IsAlive(heartbeat.ProcessId)
        : Clock.Now - heartbeat.Timestamp < heartbeatTimeout;
    if (isOtherDownloaderAlive)
    {
        Console.Error.WriteLine($"CalendarDownloader.Main: process {heartbeat.ProcessId} on {heartbeat.MachineName} is downloading (heartbeat {heartbeat.Timestamp}); stop it before starting another");
        return;
    }
}

// Step 2: failures to the console and the downloader's own Telegram
Telegram telegram = new(Context.GetTelegramFilePath(directoryPath, "Alert"));   // disposed by step 6, once the loop has stopped
Clock.Exception += exception =>
{
    Console.Error.WriteLine($"{Clock.Now}: {exception}");
    telegram.Send($"CalendarDownloader on {Platform.Name}", exception.Message);
};

// Step 3: the sources, each due on its own interval
CalendarSource<EconomicEvent> economicEventSource = new(CalendarEventFiles.GetDirectoryPath(CalendarEventType.Economic), Duration.FromHours(1), ForexFactory.Download);
CalendarSource<ReportEvent> reportEventSource = new(CalendarEventFiles.GetDirectoryPath(CalendarEventType.Report), Duration.FromDays(1), Nass.Download);
CalendarSource<SessionEvent>[] sessionEventSources = Array.ConvertAll(Enum.GetValues<CmeEnvironment>(), cmeEnvironment =>
    new CalendarSource<SessionEvent>(TradingSessionList.GetDirectoryPath(cmeEnvironment), Duration.FromHours(1), downloadTimestamp => TradingSessionList.Download(cmeEnvironment, downloadTimestamp)));
CalendarSource<WeatherEvent> weatherEventSource = new(CalendarEventFiles.GetDirectoryPath(CalendarEventType.Weather), Duration.FromHours(1), WeatherRuns.Download);

// Step 4: Ctrl+C or SIGTERM asks the loop to stop, and the process ends once it has. Why wait: the signal ends the process as the exit actions return, which could cut a file's append in half
ManualResetEventSlim stopRequestedEvent = new(false);   // set by the exit action: no further source starts, and the hourly wait ends
ManualResetEventSlim stoppedEvent = new(false);         // set by step 6 once the loop has stopped and Telegram has sent what it held
Application.AddExitAction("Stop CalendarDownloader", () =>
{
    stopRequestedEvent.Set();
    stoppedEvent.Wait();
});

// Step 5: each hour the heartbeat and the due downloads (the user's choice: a failure is retried, and a weather landing seen, at the next pass)
bool _isHeartbeatFailing = false;   // the last heartbeat could not be written, so the next failure is not raised again
while (!stopRequestedEvent.IsSet)
{
    Timestamp now = Clock.Now;
    // Why the catch: S: away for a while must not end the downloads
    try
    {
        WriteHeartbeat(now);
        _isHeartbeatFailing = false;
    }
    catch (IOException ioException)
    {
        if (!_isHeartbeatFailing)
            Clock.OnException(ioException);
        _isHeartbeatFailing = true;
    }
    int economicChangeCount = DownloadChangeCount(economicEventSource, now);
    int reportChangeCount = DownloadChangeCount(reportEventSource, now);
    int sessionChangeCount = sessionEventSources.Sum(sessionEventSource => DownloadChangeCount(sessionEventSource, now));
    int weatherChangeCount = DownloadChangeCount(weatherEventSource, now);
    if (economicChangeCount + reportChangeCount + sessionChangeCount + weatherChangeCount > 0)
        Console.WriteLine($"{now}: filed {economicChangeCount} economic, {reportChangeCount} report, {sessionChangeCount} session and {weatherChangeCount} weather versions");
    stopRequestedEvent.Wait(TimeSpan.FromHours(1));
}

// Step 6: stopped between sources: Telegram sends what it holds, then the exit action lets the process end
Console.WriteLine($"{Clock.Now}: CalendarDownloader stopped");
telegram.Dispose();
stoppedEvent.Set();

// The versions one source filed now, 0 once a stop is asked for, so the loop stops before the next source starts
int DownloadChangeCount<TEvent>(CalendarSource<TEvent> calendarSource, Timestamp now) where TEvent : unmanaged, ICalendarEvent<TEvent> =>
    stopRequestedEvent.IsSet ? 0 : calendarSource.DownloadChanges(now).Count;

// Writes this process's heartbeat whole, through a temporary file, so a reader never sees half of one
void WriteHeartbeat(Timestamp now)
{
    Directory.CreateDirectory(directoryPath);
    string temporaryFilePath = heartbeatFilePath + ".tmp";
    File.WriteAllText(temporaryFilePath, Json.Serialize(new CalendarDownloaderHeartbeat() { MachineName = Platform.Name, ProcessId = Environment.ProcessId, Timestamp = now }));
    File.Move(temporaryFilePath, heartbeatFilePath, overwrite: true);
}
