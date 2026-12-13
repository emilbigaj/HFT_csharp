using System;
using System.Threading;
using Calendar;
using Provider;
using Tools;

// Calendar <ServerName>: beside a live server, downloads the calendar's sources, files what changed and publishes the calendar into
// the server's rings; exits with the server (see Spec.md "Calendar"). A backtest needs no Calendar.exe: its ServerSimulator publishes.
Clock.Mode = ClockMode.Realtime;
if (args.Length != 1)
{
    Console.Error.WriteLine("Calendar.Main: usage: Calendar <ServerName>");
    return;
}

// Step 1: attach to the running server, read-only
ServerContext serverContext = new(ServerContext.GetDirectoryPath(args[0]), Access.Read);
int serverProcessId = serverContext.ServerHeader.GetReadonlyRef().ServerProcessId;
// Why check before the AlertManager: it waits forever for the dead server's Logging, which exits with that server
if (!ProcessId.IsAlive(serverProcessId))
{
    Console.Error.WriteLine($"Calendar.Main: the posted server header names process {serverProcessId}, which has exited; start Calendar after the server");
    return;
}

// Step 2: alerts under its own name, the publisher on the clock thread. Why its own name: the server already connects to Logging as "<server>.alert"
AlertManager alertManager = new(serverContext, serverContext.DirectoryPath / "Calendar");
Clock.Exception += alertManager.OnException;
CalendarPublisher calendarPublisher = new(serverContext, new CalendarRings(serverContext, Access.Write));
LowLatency.StartBackgroundThread("Clock", Clock.Start);

// Step 3: exit with the server. Why: a restarted server posts a new header, which this process would never read
while (ProcessId.IsAlive(serverProcessId))
    Thread.Sleep(1000);
Console.WriteLine($"Calendar.Main: server process {serverProcessId} has exited; Calendar exits with it");
Clock.Stop();
GC.KeepAlive(calendarPublisher);
alertManager.Dispose();
