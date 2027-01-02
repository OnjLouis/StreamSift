namespace StreamSift;

#if WINDOWS
internal sealed partial class MainForm
#else
internal sealed partial class MainWindow
#endif
{
    private readonly DesktopSession playback;
    private CancellationTokenSource? mediaOpening;
    private string? fmTitle;
    private bool paused;
#if WINDOWS
    private DirectReceiver? InternalPlayer => fmdxRelay as DirectReceiver;
    private void Disconnect() => StopFmReceiver();
    private void StartReceiver(FmdxReceiver receiver, Station[]? queue) => OpenReceiver(this, receiver, _ => { }, false, queue);
#else
    private DirectReceiver? InternalPlayer => fmRelay as DirectReceiver;
    private void Disconnect() => StopFM();
    private void StartReceiver(FmdxReceiver receiver, Station[]? queue) => _ = PlayFMAsync(receiver, SetStatus, queue: queue);
#endif

    private bool CanShowNowPlaying => InternalPlayer?.IsPlaying == true ||
        (paused && InternalPlayer == null && playback.Current is { } current &&
         (FmdxReceiver.FromStation(current) != null ? preferences.BuiltInReceivers : preferences.InternalAudio));

    private int? seeking;
    private int Playhead => seeking ?? (InternalPlayer is { IsPlaying: true } player ? player.Position : playback.Position);
    private bool CanSeek => preferences.InternalAudio && playback.Current?.IsTrack == true;
    private int SeekRange => playback.Duration ?? Math.Max(Playhead + 1, InternalPlayer?.BufferedSeconds ?? 0);
    private string PlayheadText => TimeSpan.FromSeconds(Playhead).ToString("c") +
        (playback.Duration is int seconds ? " / " + TimeSpan.FromSeconds(seconds).ToString("c") :
            InternalPlayer is { BufferedSeconds: > 0 } player ? " / buffered to " + TimeSpan.FromSeconds(player.BufferedSeconds).ToString("c") : "");

    private void Seek(int seconds)
    {
        if (!CanSeek || playback.SeekTarget(seconds) is not int target || playback.Current is not { } item) return;
        if (InternalPlayer is { IsPlaying: true } player)
        {
            if (player.Recording) { SetStatus("Stop recording before seeking."); return; }
            if (player.TrySeek(target))
            {
                mediaOpening?.Cancel();
                seeking = null;
                UpdatePlayerView();
                SetStatus(PlayheadText);
                return;
            }
            _ = StartMediaAsync(item, target, playback.Queue, seek: true);
        }
        else
        {
            paused = true;
            playback.Remember(target, false);
            UpdatePlaybackCaption();
            UpdatePlayerView();
        }
    }

    private void UpdatePlaybackCaption()
    {
        if (closing) return;
        string caption = Program.Name;
        if (preferences.BuiltInReceivers || preferences.InternalAudio || InternalPlayer != null)
        {
            if (InternalPlayer is { IsPlaying: true } && playback.Current is { } item)
            {
                var title = PlaybackTitle;
                caption += " - " + (string.IsNullOrEmpty(title) || title == item.Name ? item.Name : $"{title} - {item.Name}");
            }
            else caption += paused && playback.Current != null ? " - Paused: " + playback.Current.Name : " - Stopped";
        }
#if WINDOWS
        if (Text != caption) Text = caption;
#else
        if (Window.GetTitle() != caption) Window.SetTitle(caption);
#endif
        trayIcon?.SetTitle(caption);
    }

    private string PlaybackTitle
    {
        get
        {
            var player = InternalPlayer;
            string title = player?.Title ?? fmTitle ?? "";
            return title.Length == 0 && player?.PlayingSession is { } session
                ? $"{session.Frequency:0.######} MHz, {session.Mode}" : title;
        }
    }

    private string PlayerStatus
    {
        get
        {
            if (playback.Current is not { } item) return "No audio selected.";
            var player = InternalPlayer;
            string state = player?.IsPlaying == true ? "Playing" : paused ? "Paused" : "Stopped";
            string title = player?.IsPlaying == true ? PlaybackTitle : "";
            return $"{state}: {item.Name}" + (title.Length > 0 && title != item.Name ? Environment.NewLine + title : "");
        }
    }

    private void RestorePlayer()
    {
        if (playback.LegacySnapshot && playback.Current is { } restored) playback.RestoreList(visibleResults, restored);
        paused = playback.Current != null;
        UpdatePlayerView();
        UpdatePlaybackCaption();
        if (preferences.ResumeAudio && playback.WasPlaying && playback.Current is { } item &&
            (preferences.InternalAudio || preferences.BuiltInReceivers && FmdxReceiver.FromStation(item) != null))
        {
            PlayInternal(item, playback.Position, playback.LegacySnapshot ? null : playback.Queue);
            if (playback.LegacySnapshot && !playback.HasNeighbours && FmdxReceiver.FromStation(item) != null)
                _ = RestoreReceiverNeighbours(item);
        }
    }

    private async Task RestoreReceiverNeighbours(Station item)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
#if WINDOWS
            var directory = await fmdxCatalogue.GetAsync(client, timeout.Token);
#else
            var directory = await fmCatalogue.GetAsync(client, timeout.Token);
#endif
            if (closing || playback.Current?.Url != item.Url || playback.HasNeighbours ||
                !directory.Rows.Any(row => row.Address == item.Url)) return;
            playback.RestoreList(directory.Rows.Select(row => row.ToStation()).ToArray(), item);
            playback.Remember(playback.Position, playback.WasPlaying);
            UpdatePlayerView();
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or HttpRequestException or IOException) { }
    }

    private void DisconnectOutput()
    {
        if (!closing && !paused && InternalPlayer is { IsPlaying: true } player)
            playback.Remember(player.Position, false);
#if WINDOWS
        fmdxRelay?.Dispose();
#else
        fmRelay?.Dispose();
#endif
    }

    private void SavePlayback()
    {
        if (InternalPlayer is { IsPlaying: true } player) playback.Remember(player.Position, true);
    }

    private void Connected(DirectReceiver player, Station item, Station[]? queue, FmdxReceiver? receiver)
    {
        paused = false;
        fmTitle = null;
        playback.Start(item, queue ?? visibleResults, player.Position);
        playback.LearnDuration(player.Duration);
        playback.Remember(player.Position, true);
        _ = MonitorPlayer(player, receiver);
        UpdatePlayerView();
    }

    private async Task MonitorPlayer(DirectReceiver player, FmdxReceiver? receiver)
    {
        while (!closing && InternalPlayer == player && player.IsPlaying)
        {
            if (receiver is { HasSessionTuning: false })
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                try
                {
                    var title = await FmdxTuner.TitleAsync(client, receiver, timeout.Token);
                    if (closing || InternalPlayer != player) return;
                    fmTitle = title;
                }
                catch (Exception e) when (e is IOException or HttpRequestException or OperationCanceledException or InvalidOperationException) { }
            }
            for (int i = 0; i < 10 && !closing && InternalPlayer == player && player.IsPlaying; i++)
            {
                playback.LearnDuration(player.Duration);
                UpdatePlaybackCaption();
                await Task.Delay(1000);
            }
            if (!closing && InternalPlayer == player && player.IsPlaying && playback.Current?.IsTrack == true)
                SavePlayback();
        }
    }

    private void PlayInternal(Station item, int position = 0, Station[]? queue = null)
    {
        if (FmdxReceiver.FromStation(item) is { } receiver)
        {
            if (preferences.BuiltInReceivers || preferences.InternalAudio) StartReceiver(receiver, queue);
            else SetStatus("Enable the built-in player in Preferences to resume this receiver.");
        }
        else if (preferences.InternalAudio) _ = StartMediaAsync(item, position, queue);
        else SetStatus("Choose StreamSift for all audio in Preferences to resume this item.");
    }

    private async Task StartMediaAsync(Station item, int position, Station[]? queue, bool seek = false)
    {
        mediaOpening?.Cancel();
        seeking = seek ? position : null;
#if WINDOWS
        fmdxPlay?.Cancel();
        pendingFmRelay?.Dispose();
        pendingFmRelay = null;
#else
        startingFM?.Cancel();
        pendingFM?.Dispose();
        pendingFM = null;
#endif
        using var request = new CancellationTokenSource(TimeSpan.FromSeconds(position > 0 ? 90 : 25));
        mediaOpening = request;
        DirectReceiver? candidate = null;
        if (!seek) SetStatus($"Buffering {item.Name}…");
        try
        {
            if (seek)
            {
                UpdatePlayerView();
                await Task.Delay(250, request.Token);
            }
            var audio = await MediaInput.OpenAsync(item, request.Token);
            bool ended = false;
            IProgress<bool> changed = new Progress<bool>(_ =>
            {
                if (closing || candidate == null || InternalPlayer != candidate) return;
                if (!candidate.IsPlaying)
                {
                    if (ended) return;
                    ended = true;
                    if (candidate.Completed)
                    {
                        bool mark = item.IsPodcastEpisode && !playback.IsPlayed(item);
                        playback.Finish();
                        if (mark && visibleResults.Any(playback.IsPlayed))
#if WINDOWS
                            RenderResults(true, playedChanged: true);
#else
                            RenderResults(true);
#endif
                        if (mediaOpening == null && playback.AfterCompletion(preferences.AutoAdvance) is { } next)
                            PlayInternal(next, playback.ResumeAt(next), playback.Queue);
                    }
                    else playback.Remember(candidate.Position, false);
                }
                RefreshPlayerCommands();
                if ((candidate.EndReason ?? candidate.RecordingError ?? candidate.OutputError) is { } error) SetStatus(error);
            });
            candidate = new DirectReceiver(audio, () => changed.Report(true)) { StartPosition = position, SourceName = item.Name };
            candidate.ConfigureOutput(preferences.ReceiverVolume, preferences.ReceiverDevice);
            await candidate.StartAsync(request.Token);
            if (closing || mediaOpening != request || !candidate.IsPlaying || request.IsCancellationRequested) return;
            candidate.ConfigureOutput(preferences.ReceiverVolume, preferences.ReceiverDevice);
            mediaOpening = null;
            Disconnect();
#if WINDOWS
            fmdxRelay = candidate;
#else
            fmRelay = candidate;
#endif
            Connected(candidate, item, queue, null);
            lastPlayed = item.Url;
            RefreshPlayerCommands();
            SetStatus(seek ? TimeSpan.FromSeconds(position).ToString("c") : $"Playing {item.Name}.");
        }
        catch (Exception e) when (e is HttpRequestException or IOException or InvalidDataException or OperationCanceledException or
            InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            if (!closing && mediaOpening == request)
                SetStatus(e is InvalidDataException ? e.Message : "Cannot play this audio. Try Send to external player.");
        }
        finally
        {
            if (mediaOpening == request)
            {
                mediaOpening = null;
                seeking = null;
                if (!closing) UpdatePlayerView();
            }
            if (candidate != InternalPlayer) candidate?.Dispose();
        }
    }

    private void RefreshPlayerCommands()
    {
#if WINDOWS
        RefreshRecording();
        UpdatePlaybackCaption();
#else
        NotifyFmPlayback();
#endif
        UpdatePlayerView();
    }

    private void Transport(int action)
    {
        if (action == 0 && InternalPlayer is { IsPlaying: true } player)
        {
            playback.Remember(player.Position, false);
            paused = true;
            bool recording = player.Recording;
            Disconnect();
            SetStatus(recording ? "Paused. Recording stopped." : "Paused.");
        }
        else if (action == 0 && playback.Current is { } current) PlayInternal(current, playback.Position, playback.Queue);
        else if (action == 0) Preview();
        else if (playback.Move(action) is { } next) PlayInternal(next, playback.ResumeAt(next), playback.Queue);
        else SetStatus("No other items in the playback list.");
        UpdatePlayerView();
    }
}
