using Onj.SignedUpdater;

namespace StreamSift;

internal sealed partial class MainWindow
{
    private CancellationTokenSource? updateOperation;
    private UpdateOffer? pendingUpdate;
    private bool reviewUpdate, installingUpdate;

    internal void StartUpdateCheck(string? previousError)
    {
        if (previousError != null)
            _ = Modal(() => Dialogs.TextAsync(Window, "Update could not finish", previousError));
        else if (persist && preferences.CheckForUpdates && AppUpdate.IsInstalled)
            _ = CheckForUpdatesAsync(manual: false);
    }

    private async Task CheckForUpdatesAsync(bool manual)
    {
        if (closing || installingUpdate || (manual && dialogOpen)) return;
        if (updateOperation != null)
        {
            reviewUpdate |= manual;
            return;
        }
        if (pendingUpdate != null)
        {
            reviewUpdate |= manual;
            PresentPendingUpdate();
            return;
        }

        if (manual && !AppUpdate.IsInstalled)
        {
            await Modal(() => Dialogs.TextAsync(Window, "StreamSift for Linux updates",
                "Install StreamSift with Install.sh to use signed updates. For this copy, download the package from GitHub.",
                link: ("Open _releases", () => OpenAddress(AppUpdate.ReleasesUrl))));
            return;
        }

        reviewUpdate = manual;
        using var operation = new CancellationTokenSource();
        updateOperation = operation;
        if (manual) SetStatus("Checking for updates.");
        string? failure = null;
        try
        {
            using var client = AppUpdate.Client();
            pendingUpdate = await AppUpdate.CheckAsync(client, operation.Token);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
            or OperationCanceledException or System.Runtime.Serialization.SerializationException)
        {
            failure = "Could not check for updates. Try again later.";
        }
        finally { updateOperation = null; }

        if (closing) return;
        if (pendingUpdate != null) PresentPendingUpdate();
        else if (reviewUpdate)
            SetStatus(failure ?? $"StreamSift {Program.Version} is up to date.");
    }

    private void PresentPendingUpdate()
    {
        if (pendingUpdate is not { } offer || closing || !CanSearch || dialogOpen || !Window.IsActive) return;
        bool manual = reviewUpdate;
        pendingUpdate = null;
        reviewUpdate = false;
        if (!manual && !preferences.CheckForUpdates) return;
        _ = Modal(() => ConfirmUpdateAsync(offer, !manual && preferences.SilentUpdates));
    }

    private async Task ConfirmUpdateAsync(UpdateOffer offer, bool installSilently)
    {
        if (!installSilently)
        {
            string notes = offer.Notes.Length > 16000 ? offer.Notes[..16000] : offer.Notes;
            if (!await Dialogs.TextAsync(Window, $"StreamSift {offer.Version.ToString(3)} is available",
                    string.IsNullOrWhiteSpace(notes) ? "Install the signed StreamSift update and reopen the app?" : notes,
                    primaryAction: "_Install Update", cancelAction: "_Later"))
            {
                if (!closing) SetStatus("Update deferred.");
                return;
            }
        }

        using var operation = new CancellationTokenSource();
        updateOperation = operation;
        installingUpdate = true;
        UpdateSelection();
        SetStatus("Downloading and verifying the update.");
        string? failure = null;
        try
        {
            using var client = AppUpdate.Client();
            await AppUpdate.StageAsync(client, offer, operation.Token);
            if (!closing) QuitApplication();
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException
            or OperationCanceledException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            failure = error.Message;
        }
        finally
        {
            updateOperation = null;
            installingUpdate = false;
        }
        if (closing) return;
        UpdateSelection();
        if (failure != null)
        {
            SetStatus("Update could not finish.");
            await Dialogs.TextAsync(Window, "Update could not finish", failure);
        }
    }
}
