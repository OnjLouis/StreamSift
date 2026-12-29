namespace StreamSift;

internal sealed partial class MainForm
{
    private readonly ReceiverCatalogue fmdxCatalogue = new();
    private readonly FmdxGuestChecks fmAccess = new();
    private CancellationTokenSource? fmdxLoad;
    private CancellationTokenSource? fmdxTune;
    private CancellationTokenSource? fmdxPlay;
    private FmdxRelay? fmdxRelay;
    private FmdxRelay? pendingFmRelay;
    private FmdxReceiver? playingReceiver;
    private FmPickerState fmPickerState = FmPickerState.Empty;
    private int fmdxStepKhz = FmdxTuner.DefaultStepKHz;
    private decimal kiwiStepKhz;
    private readonly ToolStripMenuItem tuneFmCommand;
    private event Action? fmPlaybackChanged;

    private enum RelayUpdate { Playing, Stopped, Failed }

    private FmdxRelay? PlayingRelay(FmdxReceiver receiver) =>
        playingReceiver?.Address == receiver.Address && fmdxRelay is { IsPlaying: true } relay ? relay : null;

    private bool CanTuneReceiver(FmdxReceiver receiver) => PlayingRelay(receiver) is { } relay &&
        (receiver.HasSessionTuning ? relay.PlayingSession != null : fmAccess.CanTune(receiver));

    private void RefreshFmTuning()
    {
        if (!closing && playingReceiver is { } receiver && PlayingRelay(receiver) != null)
            _ = fmAccess.CheckAsync(client, receiver, CancellationToken.None, RefreshFmTuning);
        SetTuneAvailability(!closing && playingReceiver is { } current && CanTuneReceiver(current));
        fmPlaybackChanged?.Invoke();
    }

    private void SetTuneAvailability(bool available)
    {
        if (!available && tuneReceiver.Focused) status.Focus();
        tuneReceiver.Visible = available;
        tuneReceiver.TabStop = tuneReceiver.Enabled = tuneFmCommand.Enabled = available && fmdxTune == null;
    }

    private void StopFmReceiver()
    {
        playingReceiver = null;
        fmdxTune?.Cancel();
        fmdxPlay?.Cancel();
        pendingFmRelay?.Dispose();
        pendingFmRelay = null;
        fmdxRelay?.Dispose();
        fmdxRelay = null;
        RefreshFmTuning();
    }

    private async Task BrowseFmReceiversAsync()
    {
        if (scan != null || updateCheck != null || fmdxLoad != null || closing) return;
        FmdxReceiver[] receivers;
        string directoryStatus;
        using (var request = new CancellationTokenSource(TimeSpan.FromSeconds(8)))
        {
            fmdxLoad = request;
            SetStatus("Loading public radio receivers…");
            try { (receivers, directoryStatus) = await fmdxCatalogue.GetAsync(client, request.Token); }
            catch (Exception e) when (e is OperationCanceledException or HttpRequestException or
                IOException or InvalidDataException or System.Text.Json.JsonException)
            {
                if (!closing && !IsDisposed)
                    ShowText("Radio receivers", "StreamSift could not read the receiver lists. Try again shortly.");
                return;
            }
            finally { fmdxLoad = null; }
        }

        if (closing || IsDisposed || scan != null || updateCheck != null) return;
        var webReceivers = searchResults.Concat(favourites.Items)
            .Select(FmdxReceiver.FromStation).OfType<FmdxReceiver>().Where(receiver => receiver.OpenWebRx)
            .Concat(playingReceiver is { OpenWebRx: true } current ? [current] : [])
            .DistinctBy(receiver => receiver.Address).ToArray();
        receivers = [.. receivers, .. webReceivers];
        if (webReceivers.Length > 0) directoryStatus += $" OpenWebRX receivers from results and Favourites: {webReceivers.Length}.";
        SetStatus(directoryStatus);
        using var dialog = ResultDialog.FmReceiverPicker(receivers, OpenManual, PlayFmReceiver, TuneFmReceiverAsync,
            CanTuneReceiver, out Action refreshTuning, fmAccess.Access,
            (selection, token) => fmAccess.CheckAsync(client, selection, token, RefreshFmTuning),
            () => fmdxRelay is { IsPlaying: true } ? playingReceiver?.Address : null,
            fmPickerState, state => fmPickerState = state, SaveFmFavourite, directoryStatus, OpenReceiverWebsite);
        fmPlaybackChanged += refreshTuning;
        try { dialog.ShowDialog(this); }
        finally { fmPlaybackChanged -= refreshTuning; }
    }

    private void OpenReceiverWebsite(ResultDialog owner, FmdxReceiver receiver, Action<string> report)
    {
        SafeAction(() =>
        {
            if (!LocalMedia.TryPlaybackAddress(receiver.ToStation(), out var address))
                throw new InvalidDataException("The receiver does not have a valid website address.");
            Open(address.AbsoluteUri);
            report("Opened receiver website in browser.");
        }, owner);
    }

    private void SaveFmFavourite(FmdxReceiver receiver, Action<string> report)
    {
        var station = receiver.ToStation();
        try
        {
            if (favourites.Contains(station)) { report("Already in Favourites."); return; }
            if (favourites.Merge([station], skipExisting: true) == 0) { report("Could not add this receiver to Favourites."); return; }
            RefreshFavourites();
            report("Added to Favourites.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            report("Could not save Favourites.");
        }
    }

    private async void PlayFmReceiver(Form owner, FmdxReceiver receiver, Action<string> report)
    {
        var player = StreamPreview.FindPlayer(preferences.MediaPlayer, preferences.CustomPlayerPath);
        if (player == null || player.ShellPlaylist)
        {
            ShowText("Play FM receiver", "Choose a media player such as Foobar2000 or VLC in Preferences, then try again.", owner);
            return;
        }
        fmdxPlay?.Cancel();
        pendingFmRelay?.Dispose();
        pendingFmRelay = null;
        using var request = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        fmdxPlay = request;
        ReceiverAudioStream? primed = null;
        void Status(string message)
        {
            SetStatus(message);
            report(message);
        }
        try
        {
            Status($"Buffering {receiver.Name}…");
            primed = await FmdxAudio.OpenAsync(receiver, request.Token);
            await primed.PrimeAsync(request.Token);
            request.Token.ThrowIfCancellationRequested();
            if (closing || IsDisposed || fmdxPlay != request) return;

            FmdxRelay? next = null;
            IProgress<RelayUpdate> playback = new Progress<RelayUpdate>(update =>
            {
                if (closing || IsDisposed || next == null) return;
                if (ReferenceEquals(pendingFmRelay, next))
                {
                    if (update == RelayUpdate.Stopped) return;
                    pendingFmRelay = null;
                    if (update == RelayUpdate.Playing)
                    {
                        fmdxRelay?.Dispose();
                        fmdxRelay = next;
                        playingReceiver = receiver;
                        lastPlayed = receiver.Address;
                        RefreshFmTuning();
                        Status($"Playing {receiver.Name} through {player.Name}.");
                    }
                    else
                    {
                        next.Dispose();
                        Status($"{player.Name} did not start receiving audio from {receiver.Name}.");
                    }
                }
                else if (ReferenceEquals(fmdxRelay, next))
                {
                    RefreshFmTuning();
                    if (next.EndReason != null) Status(next.EndReason);
                    else if (update == RelayUpdate.Failed)
                        Status($"Could not receive audio from {receiver.Name}. Try another receiver.");
                }
            });
            next = new FmdxRelay(token => FmdxAudio.OpenAsync(receiver, token), () => playback.Report(RelayUpdate.Failed),
                receiver.Name, receiver.HasSessionTuning ? null : token => FmdxTuner.TitleAsync(client, receiver, token), primed,
                playing => playback.Report(playing ? RelayUpdate.Playing : RelayUpdate.Stopped), kiwi: receiver.HasSessionTuning);
            primed = null;
            string? playlist = null;
            try
            {
                // FastPlay's command line opens existing files, including playlists with a relay URL.
                if (player.NeedsReceiverPlaylist)
                    playlist = FoobarHandoff.Stage(FoobarHandoff.Folder, [next.PlaylistEntry]);
                using var process = System.Diagnostics.Process.Start(StreamPreview.ReceiverCommand(player, next, playlist));
                if (process == null) throw new IOException(player.Name + " could not start.");
            }
            catch
            {
                next.Dispose();
                if (playlist != null) try { File.Delete(playlist); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                throw;
            }
            if (playlist != null) handoffs.Start();
            pendingFmRelay = next;
            Status($"Sent {receiver.Name} to {player.Name}.");
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or InvalidDataException or
            HttpRequestException or System.Net.Sockets.SocketException or System.Net.WebSockets.WebSocketException or
            System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            if (!closing && !IsDisposed && fmdxPlay == request)
                Status(e is InvalidDataException ? e.Message : $"Could not start {receiver.Name}. Try another receiver.");
        }
        finally
        {
            primed?.Dispose();
            if (fmdxPlay == request) fmdxPlay = null;
        }
    }

    private Task TuneFmReceiverAsync() => playingReceiver is { } receiver
        ? TuneFmReceiverAsync(this, receiver, message => SetStatus(message))
        : Task.CompletedTask;

    private static void CloseTuning(Form dialog)
    {
        // A nested ShowDialog has its own message loop and can outlive its disabled owner.
        foreach (var child in dialog.OwnedForms)
            if (child.Visible) CloseTuning(child);
        dialog.Close();
    }

    private async Task TuneFmReceiverAsync(Form owner, FmdxReceiver receiver, Action<string> report)
    {
        if (fmdxTune != null || closing || !CanTuneReceiver(receiver) || PlayingRelay(receiver) is not { } relay) return;
        using var request = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        ResultDialog? tuneDialog = null;
        void OwnerClosed(object? sender, FormClosedEventArgs e) => request.Cancel();
        bool StillPlaying() => ReferenceEquals(PlayingRelay(receiver), relay);
        void PlaybackChanged()
        {
            if (StillPlaying()) return;
            request.Cancel();
            if (tuneDialog is { Visible: true }) CloseTuning(tuneDialog);
        }
        fmdxTune = request;
        owner.FormClosed += OwnerClosed;
        fmPlaybackChanged += PlaybackChanged;
        SetTuneAvailability(true);
        try
        {
            if (relay.PlayingSession is { } session)
            {
                request.CancelAfter(Timeout.InfiniteTimeSpan);
                async Task<(string, bool)> Send(decimal target, KiwiMode mode)
                {
                    using var command = CancellationTokenSource.CreateLinkedTokenSource(request.Token);
                    command.CancelAfter(TimeSpan.FromSeconds(5));
                    try
                    {
                        await session.TuneAsync(target, mode, command.Token);
                        return ($"Tuning sent for {target:0.######} MHz, {mode}.", true);
                    }
                    catch (InvalidDataException error) { return (error.Message, false); }
                    catch (Exception error) when (error is OperationCanceledException or IOException or
                        ObjectDisposedException or System.Net.WebSockets.WebSocketException)
                    { return ("The tuning request could not be sent.", false); }
                }
                using var sessionPicker = ResultDialog.TuneFmReceiver(receiver, session.Frequency,
                    OpenManual, kiwiStepKhz, value => kiwiStepKhz = value, target => Send(target, session.Mode),
                    kiwiMode: session.Mode, applyKiwiMode: Send, sessionBand: session.Band,
                    supportedModes: session.SupportedModes, automaticStep: session.AutomaticStepKHz,
                    readSignal: () => session.SignalDbm is int dbm
                        ? $"{(dbm < 0 ? "minus " : "")}{Math.Abs(dbm)} dBm" : null,
                    openListeningOptions: optionsOwner =>
                    {
                        using var options = session is OpenWebRxAudio web
                            ? ResultDialog.ReceiverListening(web, OpenManual, request.Token)
                            : ResultDialog.KiwiBandwidth((KiwiAudio)session, OpenManual, request.Token);
                        options.ShowDialog(optionsOwner);
                    });
                tuneDialog = sessionPicker;
                sessionPicker.ShowDialog(owner);
                request.Cancel();
                return;
            }
            bool hasMonoControl = await FmdxTuner.VerifyGuestControlsAsync(client, receiver, request.Token);
            var state = await FmdxTuner.ReadLiveStateAsync(client, receiver, request.Token);
            decimal frequency = state?.Frequency ?? await FmdxTuner.CurrentAsync(client, receiver, request.Token);
            if (closing || IsDisposed || owner.IsDisposed || !StillPlaying()) return;

            request.CancelAfter(Timeout.InfiniteTimeSpan);
            var commands = new SemaphoreSlim(1);
            async Task<(string Message, bool Confirmed)> Apply(decimal target)
            {
                using var command = CancellationTokenSource.CreateLinkedTokenSource(request.Token);
                command.CancelAfter(TimeSpan.FromSeconds(8));
                string message;
                bool confirmed = false;
                try
                {
                    await commands.WaitAsync(command.Token);
                    try { confirmed = await FmdxTuner.TuneAsync(client, receiver, target, StillPlaying, command.Token); }
                    finally { commands.Release(); }
                    message = confirmed ? $"{receiver.Name} is tuned to {target:0.###} MHz." :
                        $"{receiver.Name} did not confirm the frequency change.";
                }
                catch (InvalidDataException error) { message = error.Message; }
                catch (Exception error) when (error is OperationCanceledException or HttpRequestException or
                    IOException or System.Text.Json.JsonException or System.Net.WebSockets.WebSocketException or ObjectDisposedException)
                {
                    message = "The receiver did not confirm the frequency change.";
                }
                if (!request.IsCancellationRequested && !closing && !IsDisposed && !owner.IsDisposed) report(message);
                return (message, confirmed);
            }
            async Task<(string Message, bool Confirmed)> SetMono(bool forceMono)
            {
                using var command = CancellationTokenSource.CreateLinkedTokenSource(request.Token);
                command.CancelAfter(TimeSpan.FromSeconds(8));
                try
                {
                    await commands.WaitAsync(command.Token);
                    bool confirmed;
                    try { confirmed = await FmdxTuner.SetForcedMonoAsync(client, receiver, forceMono, StillPlaying, command.Token); }
                    finally { commands.Release(); }
                    return confirmed
                        ? (forceMono ? "Forced mono." : "Automatic stereo.", true)
                        : ("The receiver did not confirm the audio mode change.", false);
                }
                catch (InvalidDataException error) { return (error.Message, false); }
                catch (Exception error) when (error is OperationCanceledException or HttpRequestException or
                    IOException or System.Text.Json.JsonException or System.Net.WebSockets.WebSocketException or ObjectDisposedException)
                {
                    return ("The receiver did not confirm the audio mode change.", false);
                }
            }

            async Task<FmdxLiveState?> ReadLive(CancellationToken token)
            {
                var latest = await FmdxTuner.ReadLiveStateAsync(client, receiver, token);
                if (latest.HasValue) state = latest;
                return latest;
            }
            using var picker = ResultDialog.TuneFmReceiver(receiver, frequency, OpenManual, fmdxStepKhz,
                value => fmdxStepKhz = (int)value, Apply, ReadLive, hasMonoControl ? SetMono : null, state?.ForcedMono,
                readSignal: state?.SignalLevel != null ? () => state?.SignalLevel is decimal level
                    ? $"{(level < 0 ? "minus " : "")}{Math.Abs(level):0.#} dBf" : null : null);
            tuneDialog = picker;
            picker.ShowDialog(owner);
            request.Cancel();
        }
        catch (InvalidDataException error)
        {
            if (!closing && !IsDisposed && !owner.IsDisposed && StillPlaying()) ShowText("Tune FM receiver", error.Message, owner);
        }
        catch (Exception error) when (error is OperationCanceledException or HttpRequestException or
            IOException or System.Text.Json.JsonException or System.Net.WebSockets.WebSocketException)
        {
            if (!closing && !IsDisposed && !owner.IsDisposed && StillPlaying())
                ShowText("Tune FM receiver", "The receiver did not confirm the frequency change.", owner);
        }
        finally
        {
            owner.FormClosed -= OwnerClosed;
            fmPlaybackChanged -= PlaybackChanged;
            fmdxTune = null;
            if (!IsDisposed) RefreshFmTuning();
        }
    }
}
