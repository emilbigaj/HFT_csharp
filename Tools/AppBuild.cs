using System;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Threading.Tasks;

namespace Tools;

/// This build's number and the GitHub releases that desks and phones update from. The box deploy and Publish.ps1 stamp one number
/// (HftBuildNumber, Unix time in minutes) on the box's, the desks' and the phone's builds; any other build carries 0, which never
/// updates and never asks another end to. A Remote older than the end it connects to takes that end's build; one as new or newer
/// runs as it is, so a test build can connect to an older box (see Spec.md "Self-update"). Cold path.
public static class AppBuild
{
    public static string ReleasesUrl { get; set; } = "https://github.com/emilbigaj/HFT_releases/releases/download";   // + /build-<number>/<file>; public, builds only, so the source repo can be private
    public static long Number { get; } = ReadNumber();

    /// The build that a Remote on this build must take before running against an end on otherBuildNumber: that build when this one
    /// is older, else 0 (run as it is).
    public static long GetRequiredNumber(long otherBuildNumber) => Number != 0 && otherBuildNumber > Number ? otherBuildNumber : 0;

    /// Downloads one file of the release of buildNumber (tag build-N) to downloadPath; the caller moves it into place, so a failed download changes nothing.
    public static async Task DownloadReleaseFileAsync(long buildNumber, string fileName, string downloadPath)
    {
        using HttpClient httpClient = new() { Timeout = TimeSpan.FromMinutes(10) };   // Why: the APK is about 48 MB, over a mobile link
        await using Stream releaseStream = await httpClient.GetStreamAsync($"{ReleasesUrl}/build-{buildNumber}/{fileName}");
        await using FileStream downloadStream = File.Create(downloadPath);
        await releaseStream.CopyToAsync(downloadStream);
    }

    // The HftBuildNumber the build wrote into this assembly (Tools.csproj); 0 when it wrote none.
    private static long ReadNumber()
    {
        foreach (AssemblyMetadataAttribute assemblyMetadata in typeof(AppBuild).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
        {
            if (assemblyMetadata.Key == "HftBuildNumber")
                return long.Parse(assemblyMetadata.Value!);
        }
        return 0;
    }
}
