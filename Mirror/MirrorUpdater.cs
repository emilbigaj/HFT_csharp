using System;
using System.IO;
using Socket;
using Tools;

namespace Mirror;

/// A desk's self-update, which Start.bat runs as Mirror.exe --update before it starts this folder's Mirror and Workspace. It dials the
/// end MirrorConfig.json names, reads the build number in that end's first packet and, when this desk's build is older, swaps in that
/// build's Workspace.exe and Mirror.exe from the releases. It starts nothing else and keeps no link. When no end answers within 10 s,
/// this build is as new or newer, or a download fails, it changes nothing and the desk starts as it is (see Spec.md "Self-update").
/// Main thread; cold path.
public static class MirrorUpdater
{
    public const string s_updateArgument = "--update";
    private static readonly TimeSpan s_connectTimeout = TimeSpan.FromSeconds(10);
    private static readonly string[] s_exeNames = ["Workspace.exe", "Mirror.exe"];   // Why Mirror last: its build number decides, so a swap that fails halfway is tried again

    /// Takes the other end's build when this one is older; a failure is written to the console and nothing changes.
    public static void Update(TcpLinkConnector tcpLinkConnector)
    {
        try
        {
            // Step 1: the other end's build number, from its first packet
            tcpLinkConnector.Start();
            using TcpLink? tcpLink = MirrorRunner.ReadMirrorServerHeader(tcpLinkConnector, s_connectTimeout, out MirrorServerHeader mirrorServerHeader);
            if (tcpLink == null)
            {
                MirrorConsole.WriteLine($"MirrorUpdater: no end answered within {s_connectTimeout.TotalSeconds} s; build {AppBuild.Number} starts as it is");
                return;
            }
            long requiredBuildNumber = AppBuild.GetRequiredNumber(mirrorServerHeader.BuildNumber);
            if (requiredBuildNumber == 0)
            {
                MirrorConsole.WriteLine($"MirrorUpdater: build {AppBuild.Number}, the other end's {mirrorServerHeader.BuildNumber}; no update");
                return;
            }

            // Step 2: both exes of that build downloaded beside the running ones
            MirrorConsole.WriteLine($"MirrorUpdater: build {AppBuild.Number} is older than the other end's {requiredBuildNumber}; downloading it");
            foreach (string exeName in s_exeNames)
                AppBuild.DownloadReleaseFileAsync(requiredBuildNumber, exeName, GetExePath(exeName) + ".download").GetAwaiter().GetResult();

            // Step 3: swapped in. Why rename: Windows lets a running exe (this one) be renamed but not overwritten
            foreach (string exeName in s_exeNames)
            {
                string exePath = GetExePath(exeName);
                File.Move(exePath, exePath + ".old", overwrite: true);
                File.Move(exePath + ".download", exePath);
            }
            MirrorConsole.WriteLine($"MirrorUpdater: updated to build {requiredBuildNumber}");
        }
        catch (Exception exception)
        {
            // Why: the desk starts as it is when the release cannot be fetched or swapped in
            MirrorConsole.WriteLine($"MirrorUpdater: not updated: {exception.GetBaseException().Message}");
        }
    }

    // An exe of this desk's folder.
    private static string GetExePath(string exeName) => Path.Combine(AppContext.BaseDirectory, exeName);
}
