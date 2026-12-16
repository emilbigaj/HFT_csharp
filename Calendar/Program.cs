using System;
using System.Threading;
using Calendar;
using Provider;
using Socket;
using Tools;

// Calendar <ServerName>: starts before a live server, which refuses to start without it; publishes the calendar CalendarDownloader
// files on Z: into the server's rings, and what it files since each hour; exits with the server (see Spec.md "Calendar"). A backtest needs no
// Calendar.exe: its ServerSimulator publishes.
Clock.Mode = ClockMode.Realtime;
if (args.Length != 1)
{
    Console.Error.WriteLine("Calendar.Main: usage: Calendar <ServerName>");
    return;
}

// Step 1: post this process as the server's calendar; a second Calendar for the same server is refused
FileSystemPath serverName = ServerContext.GetDirectoryPath(args[0]);
using LetterBox<CalendarHeader> calendarHeaderBox = new LetterBox<CalendarHeader>(serverName / "CalendarHeader", Access.Write);
if (!calendarHeaderBox.TryStore(new CalendarHeader() { CalendarProcessId = Environment.ProcessId }))
{
    int previousCalendarProcessId = calendarHeaderBox.GetReadonlyRef().CalendarProcessId;
    Console.Error.WriteLine(ProcessId.IsAlive(previousCalendarProcessId)
        ? $"Calendar.Main: {serverName} already has a Calendar, process {previousCalendarProcessId}; stop it before starting another"
        : $"Calendar.Main: {serverName}'s previous Calendar (process {previousCalendarProcessId}) has exited, but a process still maps its header; stop the server and start again");
    return;
}

// Step 2: wait for the server to post its header, then attach read-only
ServerContext serverContext = new(serverName, Access.Read);
int serverProcessId = serverContext.ServerHeader.GetReadonlyRef().ServerProcessId;
// Why check before the AlertManager: it waits forever for the dead server's Logging, which exits with that server
if (!ProcessId.IsAlive(serverProcessId))
{
    Console.Error.WriteLine($"Calendar.Main: the posted server header names process {serverProcessId}, which has exited; stop the processes that still map that server, then start Calendar and the server again");
    return;
}

// Step 3: alerts under its own name, the publisher on the clock thread. Why its own name: the server already connects to Logging as "<server>.alert"
AlertManager alertManager = new(serverContext, serverContext.DirectoryPath / "Calendar");
Clock.Exception += alertManager.OnException;
CalendarPublisher calendarPublisher = new(serverContext, new CalendarRings(serverContext, Access.Write));
LowLatency.StartBackgroundThread("Clock", Clock.Start);

// Step 4: exit with the server. Why: a restarted server posts a new header, which this process would never read
while (ProcessId.IsAlive(serverProcessId))
    Thread.Sleep(1000);
Console.WriteLine($"Calendar.Main: server process {serverProcessId} has exited; Calendar exits with it");
Clock.Stop();
GC.KeepAlive(calendarPublisher);
alertManager.Dispose();
