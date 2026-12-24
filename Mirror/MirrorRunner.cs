using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Calendar;
using Provider;
using Socket;
using Tools;

namespace Mirror;

/// The Remote end's run loops, callable from any host: Mirror.exe on a desk (its Program) and the phone app (a thread beside its
/// GUI, over in-process memory). Cold path.
public static class MirrorRunner
{
    public const string s_layoutMismatchAdvice = "deploy the same build to both ends (a desk older than the box takes the box's build when Start.bat next starts it, a phone older than the relay when the app next connects)";

    // Where people sit: keeps a copy of the server that local Workspaces attach to, and, as a relay, serves it to further Remotes.
    // onOlderBuild: called with the other end's build number when this build is older (the phone's update); a desk updates at its next Start.bat.
    public static void RunRemote(FileSystemPath serverName, TcpLinkConnector tcpLinkConnector, MirrorConfig mirrorConfig, int passIntervalMilliseconds = 1, Action<long>? onOlderBuild = null)
    {
        // Step 1: the first link's first packet is the trading server's header; posted here, it sizes the copy
        tcpLinkConnector.Start();
        LetterBox<ServerHeader> serverHeaderBox = new(serverName / "ServerHeader", Access.Write);
        TcpLink tcpLink = ReadServerHeader(serverName, tcpLinkConnector, out ServerHeader serverHeader, out MirrorServerHeader mirrorServerHeader);
        uint localLayoutHash = mirrorServerHeader.LayoutHash;
        // Why before the layout check: an older build is what a changed layout most often means, and the update is its cure (see Spec.md "Self-update")
        long requiredBuildNumber = AppBuild.GetRequiredNumber(mirrorServerHeader.BuildNumber);
        if (requiredBuildNumber != 0)
        {
            MirrorConsole.WriteLine($"Mirror.RunRemote: this build is {AppBuild.Number}, older than the other end's {requiredBuildNumber}, which it takes at its next start");
            onOlderBuild?.Invoke(requiredBuildNumber);
        }
        // Why reuse: Workspaces still open from the last Remote keep its copy, header posted; it is rebuilt as on a server restart, and they rebuild on this Remote (see Spec.md "Remote workspaces")
        bool isCopyReused = !serverHeaderBox.TryStore(in serverHeader);
        ServerContext serverContext = new(serverName, Access.Write);
        // Why: until the copy's ServerContext maps the header region, this is the only handle keeping it alive on Windows
        GC.KeepAlive(serverHeaderBox);
        // Why here: the calendar's rings are arrays the Mirror copies, opened after the server's on both ends so the layouts match (see Spec.md "Calendar")
        new CalendarRings(serverContext, Access.Read);

        // Step 2: the layouts. Why at startup and loudly: rows are tagged by array number, so a desk built differently would put them in the wrong arrays and show plausible but wrong orders
        if (localLayoutHash != serverContext.GetLayoutHash())
            throw new InvalidDataException(isCopyReused
                ? $"Mirror.RunRemote: the CME box's array layout is {localLayoutHash:X8}, the copy this desk's open Workspaces still map is {serverContext.GetLayoutHash():X8}, must match; the server's sizes or the build changed: close the Workspaces, then start the Mirror again"
                : $"Mirror.RunRemote: the CME box's array layout is {localLayoutHash:X8}, this desk's is {serverContext.GetLayoutHash():X8}, must match; {s_layoutMismatchAdvice}");
        if (isCopyReused)
            MirrorConsole.WriteLine("Mirror.RunRemote: Workspaces from the last run are still open; the copy is rebuilt and they rebuild themselves");

        // Step 3: the copy's keeper, and the folder sync when this desk asks for it
        FileSyncRemote? fileSyncRemote = mirrorConfig.IsFolderSyncOn ? new(Context.DirectoriesRoot) : null;   // Why null: a desk with the sync off says so in its GuiList, so the box sends it nothing
        RemoteMirror remoteMirror = new(serverContext, tcpLinkConnector, tcpLink, newServerHeader: isCopyReused ? serverHeader : null, fileSyncRemote);

        // Step 4: a relay serves this copy to further Remotes (a phone) on its own thread, as the Local Mirror beside a server does (see Spec.md "Relay")
        if (mirrorConfig.RelayListenPort > 0)
        {
            TcpLinkConnector relayTcpLinkConnector = new(mirrorConfig.RelayListenPort, mirrorConfig.RelayIPWhitelist, []);
            relayTcpLinkConnector.Start();
            LowLatency.StartBackgroundThread("Relay", () => RunRelay(serverContext, relayTcpLinkConnector));
        }

        // Step 5: keep the copy current; a restarted server gets a fresh RemoteMirror over the same copy and link (see Spec.md "Remote workspaces")
        while (!Application.IsExiting)
        {
            // Why: one bad packet must not stop the copy for everyone
            try
            {
                remoteMirror.Read();
                if (remoteMirror.NewServerHeader is ServerHeader newServerHeader)
                {
                    MirrorConsole.WriteLine($"Mirror.RunRemote: the server restarted (process {serverContext.ServerHeader.GetReadonlyRef().ServerProcessId} is now {newServerHeader.ServerProcessId}); the copy is rebuilt and the Workspaces rebuild themselves");
                    remoteMirror.Dispose();
                    remoteMirror = new RemoteMirror(serverContext, tcpLinkConnector, remoteMirror.TcpLink, newServerHeader, fileSyncRemote);
                }
            }
            catch (Exception exception)
            {
                MirrorConsole.WriteLine($"Mirror.RunRemote: {exception}");
            }
            Thread.Sleep(passIntervalMilliseconds);   // 1 ms on a desk; a phone passes less often for its battery
        }
    }

    // Relay thread: serves the copy to the Remotes that dial the relay port; each GUI they list stands in as a RemoteClient of this desk,
    // so the box sees it as one more GUI of this desk. Starts afresh for a restarted server, as the Local Mirror beside a server does.
    private static void RunRelay(ServerContext serverContext, TcpLinkConnector relayTcpLinkConnector)
    {
        // Why the letterbox: the RemoteMirror posts this process's id once its first snapshot is complete; a phone must not take a half-filled copy
        using LetterBox<int> remoteMirrorProcessIdBox = new(RemoteClient.GetRemoteMirrorProcessIdPath(serverContext.ServerName), Access.Read);
        while (!Application.IsExiting && remoteMirrorProcessIdBox.GetReadonlyRef() != Environment.ProcessId)
            Thread.Sleep(10);
        while (!Application.IsExiting)
        {
            // Step 1: the server this relay serves: its process id in the copy's header
            int serverProcessId = serverContext.ServerHeader.GetReadonlyRef().ServerProcessId;
            LocalMirror relayMirror = new(serverContext, relayTcpLinkConnector, (clientName, _) => new RemoteClient(clientName, serverContext.ServerName));

            // Step 2: the phones' packets every millisecond, rows every 100 ms, until a restarted server's header replaces the copy's (its first heartbeat)
            while (!Application.IsExiting && serverContext.ServerHeader.GetReadonlyRef().ServerProcessId == serverProcessId)
            {
                // Why: one bad packet or refused GUI must not stop the relay for everyone
                try
                {
                    relayMirror.Read();
                    if (relayMirror.IsPublishDue)
                        relayMirror.Publish();
                }
                catch (Exception exception)
                {
                    MirrorConsole.WriteLine($"Mirror.RunRelay: {exception}");
                }
                Thread.Sleep(1);
            }

            // Step 3: every phone's session ends: it redials and takes the new server's snapshot, header first
            relayMirror.Dispose();
        }
    }

    // Waits for a link and its first packet, the server header, and checks it is the configured server; returns the link, the
    // header with this desk's names, and the header as it travelled (the Local end's layout hash and build number).
    private static TcpLink ReadServerHeader(FileSystemPath serverName, TcpLinkConnector tcpLinkConnector, out ServerHeader serverHeader, out MirrorServerHeader mirrorServerHeader)
    {
        TcpLink tcpLink = ReadMirrorServerHeader(tcpLinkConnector, TimeSpan.MaxValue, out mirrorServerHeader)!;
        serverHeader = mirrorServerHeader.ServerHeader;
        serverHeader.ServerName = MirrorPacket.RewriteName(serverHeader.ServerName, isTravelling: false);
        FileSystemPath mirroredServerName = serverHeader.ServerName.ToString();
        if (mirroredServerName != serverName)
            throw new InvalidDataException($"Mirror.ReadServerHeader: the Local end serves {mirroredServerName}; this Remote is configured for {serverName} (ServerName must match)");
        return tcpLink;
    }

    /// Waits up to timeout for a link and its first packet, the server header. Returns the link and the header as it travelled, or
    /// null when no link brought one in time.
    public static TcpLink? ReadMirrorServerHeader(TcpLinkConnector tcpLinkConnector, TimeSpan timeout, out MirrorServerHeader mirrorServerHeader)
    {
        long startTimestamp = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(startTimestamp) < timeout)
        {
            if (!tcpLinkConnector.TryTakeNewLink(out TcpLink? tcpLink))
            {
                Thread.Sleep(10);
                continue;
            }
            while (tcpLink.IsConnected && Stopwatch.GetElapsedTime(startTimestamp) < timeout)
            {
                if (!tcpLink.TryRead(out Span<byte> packet))
                {
                    Thread.Sleep(1);
                    continue;
                }
                if ((MirrorPacketType)packet[0] != MirrorPacketType.ServerHeader)
                    throw new InvalidDataException("Mirror.ReadMirrorServerHeader: a mirror link must start with the server header");
                mirrorServerHeader = MirrorServerHeader.FromPacket(packet);
                return tcpLink;
            }
            tcpLink.Dispose();
        }
        mirrorServerHeader = new();
        return null;
    }
}
