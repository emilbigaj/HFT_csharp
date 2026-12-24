using System;
using System.IO;
using System.Threading.Tasks;
using Android.Content;
using AndroidX.Core.Content;
using Tools;

namespace Phone;

/// The phone's self-update: when the Mirror finds this app older than the relay it connects to (MirrorRunner.RunRemote's
/// onOlderBuild), it downloads that build's HFT.apk from the releases and brings up Android's install prompt. The APK carries its
/// config, so an update needs nothing from the phone's owner but the tap. A newer or equal app runs as it is (see Spec.md
/// "Self-update"). A pool thread; cold path.
public static class PhoneUpdater
{
    private const string s_apkFilePrefix = "HFT-";   // a downloaded release in the cache folder: HFT-<build number>.apk

    /// Takes the APK of the release of requiredBuildNumber on a pool thread and opens the install prompt; a failure is written to the console and the app runs on.
    public static void StartUpdate(long requiredBuildNumber) => Task.Run(async () =>
    {
        // Why: best effort; the app runs as it is when the release cannot be fetched
        try { await UpdateAsync(requiredBuildNumber); }
        catch (Exception exception) { Console.WriteLine($"PhoneUpdater: not updated to build {requiredBuildNumber}: {exception.GetBaseException().Message}"); }
    });

    // Downloads that build's APK into the cache folder unless it is there, deletes any other, and opens Android's install prompt for it.
    private static async Task UpdateAsync(long requiredBuildNumber)
    {
        // Step 1: that build's APK, downloaded once, so an install put off is offered again at the next start without a second download
        Context context = Android.App.Application.Context;
        string cacheDirectory = context.CacheDir!.AbsolutePath;
        string apkPath = Path.Combine(cacheDirectory, $"{s_apkFilePrefix}{requiredBuildNumber}.apk");
        foreach (string otherApkPath in Directory.GetFiles(cacheDirectory, s_apkFilePrefix + "*"))
        {
            if (otherApkPath != apkPath)
                File.Delete(otherApkPath);
        }
        if (!File.Exists(apkPath))
        {
            await AppBuild.DownloadReleaseFileAsync(requiredBuildNumber, "HFT.apk", apkPath + ".download");
            File.Move(apkPath + ".download", apkPath);
        }

        // Step 2: Android's install prompt (the first time, it asks the owner to allow installs from this app)
        Android.Net.Uri apkUri = FileProvider.GetUriForFile(context, $"{context.PackageName}.updates", new Java.IO.File(apkPath))!;
        Intent installIntent = new Intent(Intent.ActionView).SetDataAndType(apkUri, "application/vnd.android.package-archive")!
            .AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.NewTask)!;
        context.StartActivity(installIntent);
    }
}
