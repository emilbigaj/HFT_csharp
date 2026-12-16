using Tools;

namespace Calendar;

/// Who runs the one CalendarDownloader, rewritten every minute in <DirectoriesRoot>/CalendarDownloader/CalendarDownloader.heartbeat
/// (whole-file JSON): a second downloader refuses to start while the first is alive (see Spec.md "Calendar downloader"). Cold path.
[RegisterJson]
public struct CalendarDownloaderHeartbeat
{
    public string MachineName;
    public int ProcessId;
    public Timestamp Timestamp;   // Clock.Now when written
}
