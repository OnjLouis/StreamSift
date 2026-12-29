using Android.Content;
using Android.Media;
using Android.OS;

namespace StreamSift.Mobile;

internal enum TransportState { Empty, Paused, Buffering, Reconnecting, Playing, Finished }

internal sealed partial class AndroidPlayback
{
    private const int CheckpointMilliseconds = 5000;
    private readonly Context context;
    private readonly AudioManager audio;
    private readonly AudioFocusRequestClass focus;
    private readonly Handler main = new(Looper.MainLooper!);
    private Station[] queue = [];
    private Station[]? legacyFmQueue;
    private bool restoredPlaybackQueue;
    private int index = -1;
    private bool favouritesQueue;
    private FilePlayer? file;
    private Mp2Output? layer2;
    private LiveRadioPlayer? radio;
    private readonly LiveRetry liveRetry = new();
    private const int LiveStallMilliseconds = 25000;
    private Action? reconnect;
    private Action? watchStall;
    private bool prepared;
    private bool holdingFocus;
    private bool resumeAfterFocusGain;
    private bool seekOnReady;
    private int stagedPosition;
    private CancellationTokenSource? trackMetadataRead;
    private bool launchResume;
    private readonly Action tick;
    private SavedPlace? savedPlace;

    internal event Action? Changed;
    internal event Action<Station>? PodcastCompleted;
    internal event Action<Station>? RevealRelativeItem;
    internal event Action<string>? Failed;
    internal MobilePreferences Preferences { get; }
    internal SessionStore Store { get; }
    internal FavouriteFiles FavouriteFiles { get; }
    internal SavedPlace? Place => savedPlace;
    internal Station? Current => index >= 0 ? queue[index] : null;
    internal SpectrumInput? Spectrum => layer2?.Spectrum ?? radio?.Spectrum ?? file?.Spectrum;
    internal TransportState State { get; private set; }
    internal bool Active => State is TransportState.Playing or TransportState.Buffering or TransportState.Reconnecting;
    internal ISessionReceiverAudio? ConnectedReceiver(FmdxReceiver receiver) =>
        Active && Current?.Url == receiver.Address ? radio?.ConnectedReceiver : null;
    internal bool CanTuneFm(FmdxReceiver receiver) => State == TransportState.Playing &&
        Current?.Url == receiver.Address && radio?.ReceivingFm == true;
    internal string? StreamTitle { get; private set; }
    internal TrackMetadata? TrackInfo { get; private set; }
    internal float EffectiveSpeed { get; private set; } = PlaybackSpeed.Normal;
    internal string? StationTitle => Current is { } row ? Preferences.DisplayName(row.Name) : null;
    internal string? DisplayTitle => TrackInfo?.Title is { } title ? Preferences.DisplayName(title) :
        StreamTitle == null ? StationTitle : $"{StationTitle}, {StreamTitle}";
    internal bool CanPrevious => index > 0 || Current?.IsTrack == true;
    internal bool CanNext => index >= 0 && index + 1 < queue.Length;
    internal bool CanRandom => index >= 0 && queue.Length > 1;
    internal int Position => Current?.IsTrack != true ? 0 : !prepared || seekOnReady ? stagedPosition : file?.Position ?? stagedPosition;
    internal int Duration => Current?.IsTrack == true && prepared ? file?.Duration ?? 0 : 0;

    internal AndroidPlayback(Context app)
    {
        context = app;
        audio = (AudioManager)app.GetSystemService(Context.AudioService)!;
        var attributes = new AudioAttributes.Builder().SetUsage(AudioUsageKind.Media)!
            .SetContentType(AudioContentType.Music)!.Build()!;
        focus = new AudioFocusRequestClass.Builder(AudioFocus.Gain).SetAudioAttributes(attributes)!
            .SetOnAudioFocusChangeListener(new FocusListener(this), main)!.Build()!;
        Preferences = new MobilePreferences(app);
        Store = new SessionStore(Path.Combine(app.FilesDir!.AbsolutePath, "session"));
        FavouriteFiles = new FavouriteFiles(app);
        Store.FavouritesChanged += () => FavouriteFiles.QueueBackup(Store);
        savedPlace = Store.ReadPlace();
        if (savedPlace?.Media is { } media)
        {
            var savedQueue = Store.ReadPlaybackQueue(savedPlace);
            queue = savedQueue ?? [media];
            index = Array.FindIndex(queue, row => row.Url == media.Url && row.IsTrack == media.IsTrack);
            restoredPlaybackQueue = savedQueue != null;
            stagedPosition = Milliseconds(savedPlace.Seconds);
            State = TransportState.Paused;
            launchResume = savedPlace.WasPlaying && Preferences.ResumeOnLaunch;
            favouritesQueue = savedPlace.FavouritesQueue;
            if (favouritesQueue) RestoreQueue(Store.ReadFavourites().Where(item => !FavouritePlaylist.IsPlaylist(item)).ToArray(), fromFavourites: true);
            else if (savedQueue == null && FmdxReceiver.FromStation(media) != null) legacyFmQueue = queue;
        }
        tick = Tick;
    }

    internal void RestoreQueue(Station[] rows, bool fromFavourites = false)
    {
        if (favouritesQueue != fromFavourites || (!fromFavourites && restoredPlaybackQueue) ||
            Active || file != null || Current is not { } item) return;
        int match = Array.FindIndex(rows, row => row.Url == item.Url && row.IsTrack == item.IsTrack);
        if (match < 0) return;
        queue = rows;
        index = match;
    }

    internal async Task RestoreLegacyFmQueueAsync(ReceiverCatalogue catalogue)
    {
        if (legacyFmQueue == null) return;
        using var client = PublicNetwork.CreateClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var receivers = (await catalogue.GetAsync(client, timeout.Token)).Rows;
            if (!ReferenceEquals(legacyFmQueue, queue) || Current is not { } current || favouritesQueue) return;
            int match = Array.FindIndex(receivers, receiver => receiver.Address == current.Url);
            if (match < 0) return;
            queue = receivers.Select(receiver => receiver.ToStation()).ToArray();
            queue[match] = current;
            index = match;
            legacyFmQueue = null;
            Checkpoint();
            Changed?.Invoke();
        }
        catch (Exception error) when (error is IOException or HttpRequestException or InvalidDataException or
            System.OperationCanceledException or System.Text.Json.JsonException) { }
    }

    internal void ResumeOnLaunch()
    {
        if (!launchResume) return;
        launchResume = false;
        Play();
    }

    internal void SaveBrowse(Guid id, ResultView view, Uri? focused)
    {
        savedPlace = new SavedPlace(id, view, focused, Current, Position / 1000d,
            Active || launchResume || resumeAfterFocusGain, favouritesQueue);
        Store.WritePlace(savedPlace, ReferenceEquals(legacyFmQueue, queue) ? null : queue);
    }

    internal void Checkpoint() => SaveBrowse(savedPlace?.ResultsId ?? Guid.Empty,
        savedPlace?.View ?? default, savedPlace?.Focus);

    internal void Select(Station[] rows, int rowIndex, bool fromFavourites = false)
    {
        var row = rows[rowIndex];
        if (Current is { } current && current.Url == row.Url && current.IsTrack == row.IsTrack)
            StartEntry(rows, rowIndex, fromFavourites, toggleSame: true);
        else
            SwitchItem(rows, rowIndex, fromFavourites);
    }

    private void StartEntry(Station[] rows, int rowIndex, bool fromFavourites, bool toggleSame = false, bool wake = false, Action? reveal = null)
    {
        CancelNext();
        favouritesQueue = fromFavourites;
        bool same = Current is { } current && current.Url == rows[rowIndex].Url &&
            current.IsTrack == rows[rowIndex].IsTrack;
        timers.CancelWake();
        if (same && toggleSame)
        {
            queue = rows;
            index = rowIndex;
            launchResume = false;
            Toggle();
            return;
        }
        SaveOutgoingTrackPosition();
        ResetEngine();
        revealPlayingResult = reveal;
        queue = rows;
        index = rowIndex;
        launchResume = false;
        stagedPosition = Milliseconds(Store.TrackPosition(rows[rowIndex]));
        State = TransportState.Paused;
        if (wake) timers.ArmWake();
        UpdateFades();
        Play(serviceAlreadyStarted: wake);
    }

    private void SaveOutgoingTrackPosition()
    {
        if (State != TransportState.Finished && Current is { IsTrack: true } track)
            Store.SaveTrackPosition(track, Position / 1000d);
    }

    internal void CloseTask()
    {
        if (Casting) DisconnectCast(resume: false);
        Checkpoint();
        CancelVoiceLookup();
        resumeAfterFocusGain = false;
        timers.CancelSleep();
        timers.CancelWake();
        if (fadeTick != null) main.RemoveCallbacks(fadeTick);
        fadeTick = null;
        fadeGain = 1;
        launchResume = savedPlace?.WasPlaying == true && Preferences.ResumeOnLaunch;
        stagedPosition = Position;
        ResetEngine();
        ReleaseFocus();
        main.RemoveCallbacks(tick);
        State = Current == null ? TransportState.Empty : TransportState.Paused;
    }

    internal void Toggle()
    {
        if (Active) Pause();
        else Play();
    }

    internal void Play()
    {
        CancelVoiceLookup();
        Play(serviceAlreadyStarted: false);
    }

    private void Play(bool serviceAlreadyStarted)
    {
        if (Current is not { } item || Active || resumeAfterFocusGain) return;
        launchResume = false;
        if (Casting)
        {
            if (!serviceAlreadyStarted)
            {
                SwitchCastStation(item);
                return;
            }
            DisconnectCast(resume: false);
        }
        if (!holdingFocus)
        {
            holdingFocus = audio.RequestAudioFocus(focus) == AudioFocusRequest.Granted;
            if (!holdingFocus)
            {
                ReportFailure("Audio playback could not start.");
                return;
            }
        }
        if (State == TransportState.Finished)
        {
            stagedPosition = 0;
            ResetEngine();
        }
        SetState(TransportState.Buffering);
        if (!Active) return;
        try { if (!serviceAlreadyStarted) PlaybackService.Start(context); }
        catch (Java.Lang.IllegalStateException)
        {
            ReportFailure("Audio playback could not start.");
            return;
        }
        if (!item.IsTrack)
        {
            liveRetry.Reset();
            StartLive(item);
            return;
        }
        if (file != null && prepared)
        {
            if (!seekOnReady) StartFile();
            return;
        }

        try
        {
            var engine = CreateFilePlayer(item, OutputVolume);
            AttachFilePlayer(engine, item);
            engine.Prepared += () =>
            {
                if (file != engine) return;
                prepared = true;
                if (stagedPosition > 0 && Duration > stagedPosition)
                {
                    seekOnReady = true;
                    engine.Seek(stagedPosition);
                }
                else
                    StartFile();
            };
            engine.Prepare();
        }
        catch (Exception error) when (error is Java.Lang.Exception or IOException or ArgumentException)
        {
            ReportFailure($"Could not play {Preferences.DisplayName(item.Name)}.");
        }
    }

    internal event Action? Paused;

    internal void Pause()
    {
        CancelCastLookup();
        CancelVoiceLookup();
        resumeAfterFocusGain = false;
        if (Casting)
        {
            PauseCast();
        }
        else PausePlayback(retainAudioFocus: false);
        Paused?.Invoke();
    }

    private void PausePlayback(bool retainAudioFocus)
    {
        CancelNext();
        timers.CancelWake();
        launchResume = false;
        if (!Active)
        {
            if (!retainAudioFocus) ReleaseFocus();
            Checkpoint();
            return;
        }
        stagedPosition = Position;
        if (Current?.IsTrack == true && file != null && prepared)
        {
            if (file.PlayRequested) file.Pause();
        }
        else
            ResetEngine();
        if (!retainAudioFocus) ReleaseFocus();
        SetState(TransportState.Paused);
    }

    internal void Previous()
    {
        if (nextTransition == null && Current is { IsTrack: true } row && (index == 0 || Position > 3000))
        {
            Seek(0);
            if (State == TransportState.Playing) RevealRelativeItem?.Invoke(row);
            return;
        }
        PlayRelative(-1);
    }

    internal void Next() => PlayRelative(1);

    internal bool PodcastRemoteSkip => Current?.IsPodcastEpisode == true && Preferences.PodcastRemoteSkip;

    internal void SetPodcastRemoteSkip(bool enabled)
    {
        Preferences.PodcastRemoteSkip = enabled;
        Changed?.Invoke();
    }

    internal void RemotePrevious()
    {
        if (PodcastRemoteSkip) Skip(-Preferences.SkipBackwardSeconds);
        else Previous();
    }

    internal void RemoteNext()
    {
        if (PodcastRemoteSkip) Skip(Preferences.SkipForwardSeconds);
        else Next();
    }

    internal void Skip(int seconds) => Seek(Math.Clamp((long)Position + seconds * 1000L, 0, int.MaxValue));

    internal void Seek(long milliseconds)
    {
        if (Current?.IsTrack != true || seekOnReady) return;
        if (file is { } engine && Duration > 0)
            engine.Seek(Math.Clamp(milliseconds, 0, Duration));
        else if (milliseconds == 0)
        {
            stagedPosition = 0;
            Checkpoint();
            Changed?.Invoke();
        }
    }

    internal void SetVolume(float value)
    {
        Preferences.Volume = value;
        ApplyVolume();
    }

    internal void SetUnderscoresAsSpaces(bool enabled)
    {
        Preferences.UnderscoresAsSpaces = enabled;
        Changed?.Invoke();
    }

    internal void Mp2Started(Mp2Output output) => main.Post(() =>
    {
        if (nextTransition?.Mp2 == output) CommitNext(nextTransition);
        else if (layer2 == output && Active) LivePlaying();
    });

    internal void Mp2Failed(Mp2Output output) => main.Post(() =>
    {
        if (nextTransition?.Mp2 == output) FailNext(nextTransition);
        if (layer2 == output && Current is { } item) Reconnect(item);
    });

    internal void Mp2Title(Mp2Output output, string? title) => main.Post(() =>
    {
        if (nextTransition?.Mp2 == output) nextTransition.Title = title;
        if (layer2 == output && Active) ChangeStreamTitle(title);
    });

    internal void RadioPlaying(LiveRadioPlayer source)
    {
        if (nextTransition?.Radio == source)
        {
            CommitNext(nextTransition);
            return;
        }
        if (radio == source && Active) LivePlaying();
    }

    internal void RadioBuffering(LiveRadioPlayer source)
    {
        if (radio != source || !Active) return;
        liveRetry.Buffering();
        SetState(TransportState.Buffering);
        MonitorLivePlayback();
    }

    internal void RadioFailed(LiveRadioPlayer source) => main.Post(() =>
    {
        if (nextTransition?.Radio == source) FailNext(nextTransition);
        if (radio == source && Current is { } item) Reconnect(item);
    });

    internal void RadioTitle(LiveRadioPlayer source, string? title)
    {
        if (nextTransition?.Radio == source) nextTransition.Title = title;
        if (radio == source && Active) ChangeStreamTitle(title);
    }

    private void ChangeStreamTitle(string? title)
    {
        if (StreamTitle == title) return;
        StreamTitle = title;
        Changed?.Invoke();
    }

    private void StartLive(Station item)
    {
        try
        {
            SetState(TransportState.Buffering);
            if (!Active) return;
            if (!item.IsHls && item.Format.Equals("MP2", StringComparison.OrdinalIgnoreCase))
            {
                layer2 = new Mp2Output(item.Url, OutputVolume, this);
                layer2.Start();
            }
            else
            {
                radio = new LiveRadioPlayer(context, this, OutputVolume, FmdxReceiver.FromStation(item) != null);
                radio.Start(item);
            }
            if (State == TransportState.Buffering) MonitorLivePlayback();
        }
        catch (Exception error) when (error is Java.Lang.Exception or IOException or ArgumentException or InvalidOperationException)
        {
            Reconnect(item);
        }
    }

    private void LivePlaying()
    {
        liveRetry.Playing();
        if (watchStall != null) main.RemoveCallbacks(watchStall);
        watchStall = null;
        SetState(TransportState.Playing);
    }

    private void MonitorLivePlayback()
    {
        if (watchStall != null) return;
        watchStall = () =>
        {
            watchStall = null;
            if (State == TransportState.Buffering && Current is { IsTrack: false } item) Reconnect(item);
        };
        main.PostDelayed(watchStall, LiveStallMilliseconds);
    }

    private void Reconnect(Station item)
    {
        if (!Active) return;
        if (liveRetry.NextDelay() is not { } delay)
        {
            ReportFailure($"Could not play {Preferences.DisplayName(item.Name)}.");
            return;
        }
        ResetEngine();
        reconnect = () =>
        {
            reconnect = null;
            StartLive(item);
        };
        SetState(TransportState.Reconnecting);
        main.PostDelayed(reconnect, (long)delay.TotalMilliseconds);
    }

    private void StartFile()
    {
        if (!Active || file is not { } engine) return;
        float speed = Preferences.Speed;
        if (speed != EffectiveSpeed) ApplySpeed(engine, speed);
        engine.Start();
    }

    internal bool SetSpeed(float speed)
    {
        if (Current?.IsTrack != true) return false;
        speed = PlaybackSpeed.Normalize(speed);
        // Android starts a prepared player when its speed is set. Defer changes while paused.
        if (Active && file is { PlayRequested: true } engine && !ApplySpeed(engine, speed)) return false;
        Preferences.Speed = speed;
        Changed?.Invoke();
        return true;
    }

    private bool ApplySpeed(FilePlayer engine, float speed)
    {
        if (!engine.SetSpeed(speed)) return false;
        EffectiveSpeed = speed;
        return true;
    }

    private FilePlayer CreateFilePlayer(Station item, float volume) =>
        new(context, focus.AudioAttributes!, item, volume, Preferences.LandscapeVisualiser);

    private void AttachFilePlayer(FilePlayer engine, Station item)
    {
        file = engine;
        if (item.Format.Equals("MP3", StringComparison.OrdinalIgnoreCase))
        {
            trackMetadataRead?.Cancel();
            trackMetadataRead?.Dispose();
            trackMetadataRead = new CancellationTokenSource();
            _ = ReadTrackMetadataAsync(item.Url, trackMetadataRead.Token);
        }
        engine.SeekComplete += () =>
        {
            if (file != engine) return;
            if (seekOnReady)
            {
                seekOnReady = false;
                StartFile();
            }
            else
            {
                Checkpoint();
                Changed?.Invoke();
            }
        };
        engine.Playing += () =>
        {
            if (file == engine && Active) SetState(TransportState.Playing);
        };
        engine.Buffering += () =>
        {
            if (file == engine && State == TransportState.Playing) SetState(TransportState.Buffering);
        };
        engine.Completed += () =>
        {
            if (file == engine) Complete();
        };
        engine.Failed += () =>
        {
            if (file == engine) ReportFailure($"Could not play {Preferences.DisplayName(item.Name)}.");
        };
    }

    private async Task ReadTrackMetadataAsync(Uri url, CancellationToken token)
    {
        var tags = await Id3TrackMetadata.ReadAsync(url, token).ConfigureAwait(false);
        if (token.IsCancellationRequested || tags == null) return;
        main.Post(() =>
        {
            if (token.IsCancellationRequested) return;
            TrackInfo = tags;
            Changed?.Invoke();
        });
    }

    private void Complete()
    {
        var row = Current;
        Store.SaveTrackPosition(row, 0);
        if (row != null && Store.MarkPodcastPlayed(row)) PodcastCompleted?.Invoke(row);
        if (timers.SleepRemaining == TimeSpan.Zero)
        {
            UpdateFades();
            return;
        }
        if (nextTransition is { } pending)
        {
            State = TransportState.Finished;
            StartEntry(pending.Entries, pending.Index, pending.FromFavourites, reveal: pending.Reveal);
            return;
        }
        if (Current?.IsTrack == true && Preferences.RepeatFile)
        {
            Seek(0);
            StartFile();
            return;
        }
        if (Current?.IsTrack == true && Preferences.AutoAdvance && CanNext && (favouritesQueue || queue[index + 1].IsTrack))
        {
            State = TransportState.Finished;
            Move(1);
            return;
        }
        ReleaseFocus();
        ResetEngine();
        stagedPosition = 0;
        SetState(TransportState.Finished);
    }

    private void Move(int delta) => MoveTo(index + delta);

    private void MoveTo(int target)
    {
        timers.CancelWake();
        ResetEngine();
        index = target;
        stagedPosition = Milliseconds(Store.TrackPosition(queue[index]));
        State = TransportState.Paused;
        Play();
    }

    private void ResetEngine()
    {
        CancelCastLookup();
        CancelNext();
        if (reconnect != null) main.RemoveCallbacks(reconnect);
        if (watchStall != null) main.RemoveCallbacks(watchStall);
        reconnect = watchStall = null;
        StreamTitle = null;
        trackMetadataRead?.Cancel();
        trackMetadataRead?.Dispose();
        trackMetadataRead = null;
        TrackInfo = null;
        EffectiveSpeed = PlaybackSpeed.Normal;
        var previousRadio = radio;
        radio = null;
        previousRadio?.Release();
        var old = file;
        file = null;
        old?.Release();
        layer2?.Dispose();
        layer2 = null;
        prepared = seekOnReady = false;
    }

    private void ReportFailure(string message)
    {
        timers.CancelWake();
        ResetEngine();
        ReleaseFocus();
        SetState(Current == null ? TransportState.Empty : TransportState.Paused);
        Failed?.Invoke(message);
    }

    private void ReleaseFocus()
    {
        if (!holdingFocus) return;
        holdingFocus = false;
        audio.AbandonAudioFocusRequest(focus);
    }

    internal Android.Graphics.Bitmap? Cover { get; private set; }
    private Uri? coverUrl;
    private CancellationTokenSource? coverRequest;

    private void SelectCover(Uri? url)
    {
        if (url == coverUrl) return;
        coverRequest?.Cancel();
        coverRequest = null;
        coverUrl = url;
        Cover = null;
        if (url != null) _ = LoadCoverAsync(url, coverRequest = new());
    }

    private async Task LoadCoverAsync(Uri url, CancellationTokenSource request)
    {
        try
        {
            var bytes = await PodcastCover.LoadAsync(url, request.Token);
            if (bytes == null || request != coverRequest) return;
            var bitmap = await Task.Run(() =>
            {
                using var options = new Android.Graphics.BitmapFactory.Options { InJustDecodeBounds = true };
                Android.Graphics.BitmapFactory.DecodeByteArray(bytes, 0, bytes.Length, options);
                int side = Math.Max(options.OutWidth, options.OutHeight);
                if (side is <= 0 or > 16384) return null;
                options.InJustDecodeBounds = false;
                options.InSampleSize = 1;
                while (side / options.InSampleSize > 512) options.InSampleSize *= 2;
                return Android.Graphics.BitmapFactory.DecodeByteArray(bytes, 0, bytes.Length, options);
            });
            if (request != coverRequest || bitmap == null) return;
            Cover = bitmap;
            Changed?.Invoke();
        }
        finally
        {
            if (request == coverRequest) coverRequest = null;
            request.Dispose();
        }
    }

    private void SetState(TransportState state)
    {
        State = state;
        SelectCover(Current is { IsPodcastEpisode: true } episode ? episode.PodcastArtwork : null);
        UpdateFades();
        main.RemoveCallbacks(tick);
        if (Active && Current?.IsTrack == true) main.PostDelayed(tick, CheckpointMilliseconds);
        Checkpoint();
        Changed?.Invoke();
        if (State == TransportState.Playing)
        {
            var reveal = revealPlayingResult;
            revealPlayingResult = null;
            reveal?.Invoke();
        }
    }

    private void Tick()
    {
        if (!Active) return;
        Checkpoint();
        main.PostDelayed(tick, CheckpointMilliseconds);
    }

    private static int Milliseconds(double seconds) => (int)Math.Clamp(seconds * 1000, 0, int.MaxValue);

    private sealed class FocusListener(AndroidPlayback owner) : Java.Lang.Object, AudioManager.IOnAudioFocusChangeListener
    {
        public void OnAudioFocusChange(AudioFocus focusChange) => owner.AudioFocusChanged(focusChange);
    }

    private void AudioFocusChanged(AudioFocus change)
    {
        switch (change)
        {
            case AudioFocus.Loss:
                Pause();
                break;
            case AudioFocus.LossTransient when Active:
                resumeAfterFocusGain = true;
                PausePlayback(retainAudioFocus: true);
                break;
            case AudioFocus.Gain when resumeAfterFocusGain:
                resumeAfterFocusGain = false;
                Play(serviceAlreadyStarted: true);
                break;
        }
    }
}
