using Android.App;
using Android.Content;
using Android.Content.PM;
using OperationCanceledException = System.OperationCanceledException;

namespace StreamSift.Mobile;

public sealed partial class MainActivity
{
    private CancellationTokenSource? updateOperation;
    private CancellationTokenSource? startupUpdateOperation;

    private async Task CheckForUpdateAsync(bool automatic = false)
    {
        if (updateOperation != null || IsFinishing || IsDestroyed) return;
        if (automatic && startupUpdateOperation != null) return;
        using var operation = new CancellationTokenSource();
        using var dialog = automatic ? null : new AlertDialog.Builder(this).SetTitle("Checking for Updates")!
            .SetNegativeButton("Cancel", (_, _) => operation.Cancel())!.Create()!;
        if (automatic) startupUpdateOperation = operation;
        else
        {
            startupUpdateOperation?.Cancel();
            updateOperation = operation;
            dialog!.CancelEvent += (_, _) => operation.Cancel();
            dialog.Show();
        }

        Version? current = null;
        AndroidRelease? latest = null;
        string? failure = null;
        try
        {
            using var installed = PackageManager?.GetPackageInfo(PackageName!, PackageInfoFlags.MetaData);
            if (!Version.TryParse(installed?.VersionName, out current))
                throw new InvalidDataException("The installed StreamSift version is unavailable.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(operation.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            using var client = PublicNetwork.CreateClient();
            latest = await AndroidReleaseCheck.CheckAsync(client, current, timeout.Token);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (InvalidDataException error) { failure = error.Message; }
        catch (Exception error) when (error is IOException or HttpRequestException or OperationCanceledException or
            System.Text.Json.JsonException or Java.Lang.Exception)
        {
            failure = "Check your connection and try again.";
        }
        finally
        {
            if (automatic) startupUpdateOperation = null;
            else updateOperation = null;
            dialog?.Dismiss();
        }

        if (operation.IsCancellationRequested || IsFinishing || IsDestroyed) return;
        if (automatic && (!preferences.CheckForUpdatesAtStartup || latest == null)) return;
        if (failure != null) UpdateMessage("Update Check Failed", failure);
        else if (latest == null)
            UpdateMessage("No New Android Release", $"Installed version {current}.");
        else ShowUpdateOffer(latest);
    }

    private void ShowUpdateOffer(AndroidRelease release)
    {
        var version = release.Version;
        using var offer = new AlertDialog.Builder(this).SetTitle($"StreamSift {version.ToString(3)} Available")!
            .SetNegativeButton("Cancel", (_, _) => { })!;
        if (release.HasSignedDownload && SupportsUpdateDownloads)
            offer.SetMessage("Download the verified update here, then open it from Downloads to install it.")!
                .SetPositiveButton("Download Update", async (_, _) =>
                {
                    if (SupportsUpdateDownloads)
                        await DownloadUpdateAsync(version);
                })!
                .SetNeutralButton("Open Release Page", (_, _) => OpenUpdateRelease(version));
        else
            offer.SetMessage("Open the release page to download the update and confirm installation in Android.")!
                .SetPositiveButton("Open Release Page", (_, _) => OpenUpdateRelease(version));
        offer.Show();
    }

    private void OpenUpdateRelease(Version version)
    {
        using var address = Android.Net.Uri.Parse(AndroidReleaseCheck.ReleasePage(version));
        using var open = new Intent(Intent.ActionView, address);
        try { StartActivity(open); }
        catch (ActivityNotFoundException) { UpdateMessage("Release Page Unavailable", "No browser is available."); }
    }

    private void UpdateMessage(string title, string message) =>
        new AlertDialog.Builder(this).SetTitle(title)!.SetMessage(message)!
            .SetPositiveButton("Close", (_, _) => { })!.Show();
}
