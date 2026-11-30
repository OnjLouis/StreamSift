using System.Runtime.Versioning;
using System.Security.Cryptography;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Provider;
using OperationCanceledException = System.OperationCanceledException;

namespace StreamSift.Mobile;

public sealed partial class MainActivity
{
    private const string ViewDownloads = "android.intent.action.VIEW_DOWNLOADS";

    [SupportedOSPlatformGuard("android29.0")]
    private static bool SupportsUpdateDownloads => OperatingSystem.IsAndroidVersionAtLeast(29);

    [SupportedOSPlatform("android29.0")]
    private async Task DownloadUpdateAsync(Version version)
    {
        if (updateOperation != null) return;
        using var operation = new CancellationTokenSource();
        updateOperation = operation;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(operation.Token);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        string filename = AndroidReleaseCheck.ApkName(version);
        string path = Path.Combine(CacheDir!.AbsolutePath, $"update-{Guid.NewGuid():N}.apk");
        using var progress = new AlertDialog.Builder(this).SetTitle("Downloading Update")!
            .SetMessage(filename)!
            .SetNegativeButton("Cancel Download", (_, _) => operation.Cancel())!.Create()!;
        progress.CancelEvent += (_, _) => operation.Cancel();
        progress.Show();

        string? failure = null;
        try
        {
            using var key = typeof(MainActivity).Assembly.GetManifestResourceStream("StreamSift.UpdatePublicKey.xml")
                ?? throw new InvalidDataException("This build cannot verify Android updates.");
            using var reader = new StreamReader(key);
            string publicKey = await reader.ReadToEndAsync(timeout.Token);
            using var client = PublicNetwork.CreateByteRangeClient();
            client.DefaultRequestHeaders.UserAgent.ParseAdd("StreamSift-Android");
            await AndroidUpdatePayload.DownloadApkAsync(client, version, publicKey, path, timeout.Token);
            await Task.Run(() => VerifyUpdateApk(path, version), timeout.Token);
            await SaveUpdateToDownloadsAsync(path, filename, timeout.Token);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (InvalidDataException error) { failure = error.Message; }
        catch (Exception error) when (error is IOException or HttpRequestException or OperationCanceledException or
            UnauthorizedAccessException or Java.Lang.Exception)
        {
            failure = "Check your connection and available storage, or use Open Release Page.";
        }
        finally
        {
            try { File.Delete(path); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            updateOperation = null;
            progress.Dismiss();
        }

        if (operation.IsCancellationRequested || IsFinishing || IsDestroyed) return;
        if (failure != null) UpdateMessage("Update Download Failed", failure);
        else
            new AlertDialog.Builder(this).SetTitle("Update Saved")!
                .SetMessage($"Open {filename} in Downloads and confirm the update in Android.")!
                .SetNegativeButton("Close", (_, _) => { })!
                .SetPositiveButton("Open Downloads", (_, _) => OpenUpdateDownloads())!.Show();
    }

    [SupportedOSPlatform("android29.0")]
    private void VerifyUpdateApk(string path, Version version)
    {
        var manager = PackageManager ?? throw new InvalidDataException("Android cannot read the update package.");
        using var installed = manager.GetPackageInfo(PackageName!, PackageInfoFlags.SigningCertificates);
        using var archive = manager.GetPackageArchiveInfo(path, PackageInfoFlags.SigningCertificates);
        if (installed == null || archive == null || archive.PackageName != PackageName ||
            archive.VersionName != version.ToString(3) || archive.LongVersionCode <= installed.LongVersionCode)
            throw new InvalidDataException("The update is not a newer StreamSift package.");
        using var installedSigner = installed.SigningInfo;
        using var archiveSigner = archive.SigningInfo;
        var expected = SignerDigests(installedSigner);
        if (expected.Count == 0 || !expected.SetEquals(SignerDigests(archiveSigner)))
            throw new InvalidDataException("The update APK uses a different signing certificate.");

        static HashSet<string> SignerDigests(SigningInfo? info) =>
            (info?.GetApkContentsSigners() ?? [])
                .Select(signer => Convert.ToHexString(SHA256.HashData(signer.ToByteArray()!))).ToHashSet();
    }

    [SupportedOSPlatform("android29.0")]
    private async Task SaveUpdateToDownloadsAsync(string path, string filename, CancellationToken token)
    {
        var resolver = ContentResolver ?? throw new IOException("Downloads is unavailable.");
        using var values = new ContentValues();
        values.Put(MediaStore.IMediaColumns.DisplayName, filename);
        values.Put(MediaStore.IMediaColumns.MimeType, "application/vnd.android.package-archive");
        values.Put(MediaStore.IMediaColumns.IsPending, 1);
        using var item = resolver.Insert(MediaStore.Downloads.ExternalContentUri!, values)
            ?? throw new IOException("Could not create the update in Downloads.");
        bool saved = false;
        try
        {
            await using (var source = File.OpenRead(path))
            await using (var output = resolver.OpenOutputStream(item) ?? throw new IOException("Downloads is not writable."))
                await source.CopyToAsync(output, token);
            token.ThrowIfCancellationRequested();
            values.Clear();
            values.Put(MediaStore.IMediaColumns.IsPending, 0);
            saved = resolver.Update(item, values, null, null) == 1;
            if (!saved) throw new IOException("Could not finish saving the update.");
        }
        finally
        {
            if (!saved) resolver.Delete(item, null, null);
        }
    }

    private void OpenUpdateDownloads()
    {
        using var intent = new Intent(ViewDownloads);
        try { StartActivity(intent); }
        catch (ActivityNotFoundException) { UpdateMessage("Update Saved", "Open Downloads in your Files app."); }
    }
}
