using System;
using System.Threading;
using Calendar;
using Provider;
using Socket;
using Tools;

// CalendarPublisher Production|NewRelease: publishes the calendar CalendarDownloader files on Z: into the rings of that CME
// environment's server, CME_<environment>, its sessions from the environment's own folder, and what it files since. It may start
// before or after the server, and exits with the server it attached to; a server that requires a calendar refuses to start without
// one (see Spec.md "Production calendar processes"). A backtest needs none: its ServerSimulator publishes.
Clock.Mode = ClockMode.Realtime;
if (args.Length != 1 || Array.IndexOf(Enum.GetNames<CmeEnvironment>(), args[0]) < 0)
{
    Console.Error.WriteLine($"CalendarPublisher.Main: usage: CalendarPublisher {string.Join('|', Enum.GetNames<CmeEnvironment>())}");
    return;
}
CmeEnvironment cmeEnvironment = Enum.Parse<CmeEnvironment>(args[0]);

// Step 1: post this process as the environment's server's calendar; a second publisher for the same server is refused
FileSystemPath serverName = ServerContext.GetDirectoryPath($"CME_{cmeEnvironment}");
using LetterBox<CalendarHeader> calendarHeaderBox = new LetterBox<CalendarHeader>(serverName / "CalendarHeader", Access.Write);
if (!calendarHeaderBox.TryStore(new CalendarHeader() { CalendarProcessId = Environment.ProcessId }))
{
    int previousCalendarProcessId = calendarHeaderBox.GetReadonlyRef().CalendarProcessId;
    Console.Error.WriteLine(ProcessId.IsAlive(previousCalendarProcessId)
        ? $"CalendarPublisher.Main: {serverName} already has a CalendarPublisher, process {previousCalendarProcessId}; stop it before starting another"
        : $"CalendarPublisher.Main: {serverName}'s previous CalendarPublisher (process {previousCalendarProcessId}) has exited, but a process still maps its header; stop the server and start again");
    return;
}

// Step 2: wait for a server header naming a live process, peeking each second; empty or stale (its process exited) means no server yet
Console.WriteLine($"CalendarPublisher.Main: waiting for server {serverName}");
while (!ProcessId.IsAlive(PeekServerProcessId(serverName)))
    Thread.Sleep(1000);
ServerContext serverContext = new(serverName, Access.Read);
int serverProcessId = serverContext.ServerHeader.GetReadonlyRef().ServerProcessId;
// Why check again: a server that exited since the peek would leave the AlertManager waiting forever for its Logging
if (!ProcessId.IsAlive(serverProcessId))
{
    Console.Error.WriteLine($"CalendarPublisher.Main: server process {serverProcessId} exited while attaching; start CalendarPublisher again");
    return;
}

// Step 3: alerts under its own name, the publisher on the clock thread. Why its own name: the server already connects to Logging as "<server>.alert"
AlertManager alertManager = new(serverContext, serverContext.DirectoryPath / "Calendar");
Clock.Exception += alertManager.OnException;
CalendarPublisher calendarPublisher = new(serverContext, new CalendarRings(serverContext, Access.Write), cmeEnvironment);
LowLatency.StartBackgroundThread("Clock", Clock.Start);
Console.WriteLine($"CalendarPublisher.Main: publishing to server process {serverProcessId}");

// Step 4: exit with the server. Why: a restarted server posts a new header, which this process would never read
while (ProcessId.IsAlive(serverProcessId))
    Thread.Sleep(1000);
Console.WriteLine($"CalendarPublisher.Main: server process {serverProcessId} has exited; CalendarPublisher exits with it");
Clock.Stop();
GC.KeepAlive(calendarPublisher);
alertManager.Dispose();

// The process id <server>/ServerHeader names, 0 when none is posted; the box is released at once, as the server's calendar check does
static int PeekServerProcessId(FileSystemPath serverName)
{
    using LetterBox<ServerHeader> serverHeaderBox = new LetterBox<ServerHeader>(serverName / "ServerHeader", Access.Read);
    return serverHeaderBox.TryPeek(out ServerHeader serverHeader) ? serverHeader.ServerProcessId : 0;
}
