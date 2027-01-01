namespace StreamSift;

internal sealed partial class MainForm
{
    private readonly ReceiverCatalogue fmdxCatalogue = new();
    private readonly FmdxGuestChecks fmAccess = new();
    private CancellationTokenSource? fmdxLoad;
    private CancellationTokenSource? fmdxTune;
    private CancellationTokenSource? fmdxPlay;
    private IReceiverPlayback? fmdxRelay;
    private FmdxRelay? pendingFmRelay;
    private FmdxReceiver? playingReceiver;
    private FmPickerState fmPickerState = FmPickerState.Empty;
    private int fmdxStepKhz = FmdxTuner.DefaultStepKHz;
    private decimal kiwiStepKhz;
    private readonly ToolStripMenuItem tuneFmCommand;
    private event Action? fmPlaybackChanged;

    private readonly ToolStripMenuItem recordReceiver, stopReceiver;

    internal static bool ReceiverShortcut(Form caller, Keys key)
    {
        Form start = caller is PlayerWindow panel ? panel.PlayerOwner : caller;
        if (key is (Keys.Control | Keys.Left) or (Keys.Control | Keys.Right))
        {
            if (caller.ActiveControl is TextBoxBase { ReadOnly: false } or ComboBox { DropDownStyle: not ComboBoxStyle.DropDownList } or UpDownBase)
                return false;
            for (Form? owner = start; owner != null; owner = owner.Owner)
            {
                if (owner is not MainForm main) continue;
                if (!main.CanSeek) return false;
                main.Seek(main.Playhead + ((key & Keys.KeyCode) == Keys.Left ? -main.preferences.SkipBack : main.preferences.SkipForward));
                return true;
            }
            return false;
        }
        if (key is (Keys.Control | Keys.P) or (Keys.Control | Keys.Space) or
            (Keys.Control | Keys.PageUp) or (Keys.Control | Keys.PageDown))
        {
            for (Form? owner = start; owner != null; owner = owner.Owner)
            {
                if (owner is not MainForm window) continue;
                if (key == (Keys.Control | Keys.P)) window.TogglePlayer(caller);
                else window.Transport((key & Keys.KeyCode) switch { Keys.PageUp => -1, Keys.PageDown => 1, _ => 0 });
                return true;
            }
        }
        if (key is not ((Keys.Control | Keys.Up) or (Keys.Control | Keys.Down) or
            (Keys.Control | Keys.R) or (Keys.Control | Keys.OemPeriod))) return false;
        for (Form? owner = start; owner != null; owner = owner.Owner)
        {
            if (owner is not MainForm main || main.InternalPlayer?.IsPlaying != true &&
                !(main.paused && (main.preferences.BuiltInReceivers || main.preferences.InternalAudio))) continue;
            if ((key & Keys.KeyCode) is Keys.R or Keys.OemPeriod) main.ReceiverControl(key == (Keys.Control | Keys.OemPeriod));
            else
            {
                int volume = PlaybackVolume.Step(main.preferences.ReceiverVolume, key == (Keys.Control | Keys.Up));
                if (volume == main.preferences.ReceiverVolume) return true;
                main.SetPlaybackVolume(volume);
                var message = $"Volume {volume}%";
                main.SetStatus(message);
                if (caller != main && caller.ActiveControl is not TrackBar && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 16299))
                    caller.AccessibilityObject.RaiseAutomationNotification(
                        System.Windows.Forms.Automation.AutomationNotificationKind.Other,
                        System.Windows.Forms.Automation.AutomationNotificationProcessing.MostRecent, message);
            }
            return true;
        }
        return false;
    }

    private void SetPlaybackVolume(int volume)
    {
        if (preferences.ReceiverVolume == volume) return;
        preferences = preferences with { ReceiverVolume = volume };
        InternalPlayer?.ConfigureOutput(volume, preferences.ReceiverDevice);
        if (restoreLastResults) _ = receiverVolumeSave.ScheduleAsync();
        UpdatePlayerView();
    }

    internal void ReceiverControl(bool stop)
    {
        if (fmdxRelay is not DirectReceiver { IsPlaying: true } direct) return;
        if (stop)
        {
            StopFmReceiver();
            SetStatus(direct.RecordingError ?? "Playback stopped.");
            return;
        }
        SetStatus(direct.ToggleRecording(preferences.RecordingFolder, preferences.RecordingFormat, preferences.SkipSilenceDb));
        RefreshRecording();
    }

    private void RefreshRecording()
    {
        recordReceiver.Enabled = stopReceiver.Enabled = fmdxRelay is DirectReceiver { IsPlaying: true };
        recordReceiver.Text = fmdxRelay is DirectReceiver { Recording: true } ? "Stop recording no&w" :
            fmdxRelay is DirectReceiver { Scheduled: true } ? "Cancel recording &window" : "Record audio no&w";
    }

    private enum RelayUpdate { Playing, Stopped, Failed }

    private IReceiverPlayback? PlayingRelay(FmdxReceiver receiver) =>
        playingReceiver?.Address == receiver.Address && fmdxRelay is { IsPlaying: true } relay ? relay : null;

    private bool CanTuneReceiver(FmdxReceiver receiver) => PlayingRelay(receiver) is { } relay &&
        (receiver.HasSessionTuning ? relay.PlayingSession != null : fmAccess.CanTune(receiver));

    private void RefreshFmTuning()
    {
        if (!closing && playingReceiver is { } receiver && PlayingRelay(receiver) != null)
            _ = fmAccess.CheckAsync(client, receiver, CancellationToken.None, RefreshFmTuning);
        SetTuneAvailability(!closing && playingReceiver is { } current && CanTuneReceiver(current));
        RefreshRecording();
        UpdatePlaybackCaption();
        if (!closing) UpdatePlayerView();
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
        seeking = null;
        mediaOpening?.Cancel();
        mediaOpening = null;
        playingReceiver = null;
        fmdxTune?.Cancel();
        fmdxPlay?.Cancel();
        pendingFmRelay?.Dispose();
        pendingFmRelay = null;
        DisconnectOutput();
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
        receivers = receivers.Concat(webReceivers).DistinctBy(row => row.Address).ToArray();
        if (webReceivers.Length > 0) directoryStatus += $" OpenWebRX receivers from results and Favourites: {webReceivers.Length}.";
        SetStatus(directoryStatus);
        using var dialog = ResultDialog.FmReceiverPicker(receivers, OpenManual, PlayFmReceiver, TuneFmReceiverAsync,
            CanTuneReceiver, out Action refreshTuning, fmAccess.Access,
            (selection, token) => fmAccess.CheckAsync(client, selection, token, RefreshFmTuning),
            () => fmdxRelay is { IsPlaying: true } ? playingReceiver?.Address : null,
            fmPickerState, state => fmPickerState = state, ToggleFmFavourite, directoryStatus, OpenReceiverWebsite,
            receiver => favourites.Contains(receiver.ToStation()));
        var player = dialog.AddNowPlaying(() => OpenReceiverPlayer(dialog));
        void RefreshPlayerButton() => player.Visible = InternalPlayer != null;
        RefreshPlayerButton();
        fmPlaybackChanged += RefreshPlayerButton;
        fmPlaybackChanged += refreshTuning;
        try { dialog.ShowDialog(this); }
        finally { fmPlaybackChanged -= refreshTuning; fmPlaybackChanged -= RefreshPlayerButton; }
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

    private void ToggleFmFavourite(FmdxReceiver receiver, Action<string> report)
    {
        var station = receiver.ToStation();
        try
        {
            bool added = favourites.Toggle(station);
            RefreshFavourites();
            report(added ? "Added to Favourites." : "Removed from Favourites.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            report("Could not save Favourites.");
        }
    }

    private void PlayFmReceiver(Form owner, FmdxReceiver receiver, Action<string> report) =>
        OpenReceiver(owner, receiver, report, false);

    private async void OpenReceiver(Form owner, FmdxReceiver receiver, Action<string> report, bool externalOnly, Station[]? queue = null)
    {
        if (receiver.IsDab)
        {
            if (!externalOnly && (preferences.InternalAudio || preferences.BuiltInReceivers))
                _ = StartMediaAsync(receiver.ToStation(), 0, queue ?? (owner as ResultDialog)?.ReceiverQueue);
            else Play([receiver.ToStation()], externalOnly: true);
            return;
        }
        mediaOpening?.Cancel();
        bool builtIn = !externalOnly && (preferences.BuiltInReceivers || preferences.InternalAudio);
        var external = builtIn ? null : StreamPreview.FindPlayer(preferences.MediaPlayer, preferences.CustomPlayerPath);
        if (!builtIn && (external == null || external.ShellPlaylist))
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
            if (builtIn)
            {
                DirectReceiver? direct = null;
                IProgress<bool> changes = new Progress<bool>(_ =>
                {
                    if (closing || IsDisposed || direct == null || fmdxRelay != direct) return;
                    RefreshFmTuning();
                    if ((direct.EndReason ?? direct.RecordingError ?? direct.OutputError) is { } error) SetStatus(error);
                });
                direct = new DirectReceiver(primed, () => changes.Report(true))
                { SourceName = receiver.Name, FmAddress = receiver.HasSessionTuning ? null : receiver.Address };
                primed = null;
                direct.ConfigureOutput(preferences.ReceiverVolume, preferences.ReceiverDevice);
                await direct.StartAsync(request.Token);
                if (closing || IsDisposed || fmdxPlay != request || request.IsCancellationRequested || !direct.IsPlaying)
                {
                    direct.Dispose();
                    return;
                }
                DisconnectOutput();
                fmdxRelay = direct;
                playingReceiver = receiver;
                lastPlayed = receiver.Address;
                Connected(direct, receiver.ToStation(), queue ?? (owner is ResultDialog picker ? picker.ReceiverQueue : null), receiver);
                RefreshFmTuning();
                Status($"Playing {receiver.Name}.");
                return;
            }
            var player = external!;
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
                        DisconnectOutput();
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

    private ResultDialog? openTuner;

    private void OpenReceiverPlayer(Form caller)
    {
        if (caller.Owner is PlayerWindow parent)
        {
            caller.Close();
            parent.Activate();
            return;
        }
        if (playerView != null && playerView.Owner != caller) playerView.Close();
        if (playerView == null) ShowPlayer(caller);
        else playerView.Activate();
    }

    private void ShowTuner(ResultDialog tuner, Form owner)
    {
        openTuner = tuner;
        try
        {
            if (InternalPlayer != null) tuner.AddNowPlaying(() => OpenReceiverPlayer(tuner));
            tuner.ShowDialog(owner);
        }
        finally { openTuner = null; }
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
                var controls = (session as OpenWebRxAudio)?.Controls;
                while (StillPlaying() && !request.IsCancellationRequested)
                {
                    bool reopen = false;
                    using var sessionPicker = ResultDialog.TuneFmReceiver(receiver, session.Frequency,
                        OpenManual, kiwiStepKhz, value => kiwiStepKhz = value, target => Send(target, session.Mode),
                        kiwiMode: session.Mode, applyKiwiMode: Send, sessionBand: session.Band,
                        supportedModes: session.SupportedModes, automaticStep: session.AutomaticStepKHz,
                        readSignal: () => session.SignalDbm is int dbm
                            ? $"{(dbm < 0 ? "minus " : "")}{Math.Abs(dbm)} dBm" : null,
                        webSession: session as OpenWebRxAudio, session: request.Token, openListeningOptions: optionsOwner =>
                        {
                            var profile = controls?.ActiveProfile;
                            using var options = session is OpenWebRxAudio web
                                ? ResultDialog.ReceiverListening(web, OpenManual, request.Token)
                                : ResultDialog.KiwiBandwidth((KiwiAudio)session, OpenManual, request.Token);
                            options.ShowDialog(optionsOwner);
                            if (controls?.ActiveProfile != profile) { reopen = true; optionsOwner.Close(); }
                        });
                    tuneDialog = sessionPicker;
                    ShowTuner(sessionPicker, owner);
                    if (!reopen) break;
                }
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
            ShowTuner(picker, owner);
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
