using System;
using Tools;

namespace Mirror;

/// What every end of the mirror writes to its console, or to Mirror.log once it has left the console: one line, the
/// UTC time first, so a disconnect or a refusal can be placed beside the server's and the desk's own records.
/// Any thread; cold path.
public static class MirrorConsole
{
    /// Writes the message as one line with the clock's time before it.
    public static void WriteLine(string message) => Console.WriteLine($"{Clock.Now} {message}");
}
