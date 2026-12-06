using Android.Content;
using Android.Media;
using Android.OS;
using AndroidX.Media3.Common;
using AndroidX.Media3.ExoPlayer;
using AndroidX.Media3.ExoPlayer.Source;
using AndroidX.Media3.Extractor;

namespace StreamSift.Mobile;

internal sealed class FilePlayer(Context context, Android.Media.AudioAttributes attributes, Station item,
    float volume, bool useSpectrum) : Java.Lang.Object, IPlayerListener
{
    private readonly Handler main = new(Looper.MainLooper!);
    private MediaPlayer? native;
    private PublicFileSource? nativeInput;
    private IExoPlayer? exo;
    private CancellationTokenSource? lifetime;
    private DefaultMediaSourceFactory? mediaFactory;
    private PublicRadioSource.Factory? inputFactory;
    private SpectrumRenderers? renderers;
    private bool ready;
    private bool seeking;
    private bool closed;
    private float gain = volume;

    internal event Action? Prepared;
    internal event Action? SeekComplete;
    internal event Action? Playing;
    internal event Action? Buffering;
    internal event Action? Completed;
    internal event Action? Failed;

    internal SpectrumInput? Spectrum { get; private set; }
    internal int Position => exo != null ? ToMilliseconds(exo.CurrentPosition) : native?.CurrentPosition ?? 0;
    internal int Duration => !ready ? 0 :
        exo != null ? ToMilliseconds(exo.Duration) : Math.Max(0, native?.Duration ?? 0);
    internal bool PlayRequested => exo?.PlayWhenReady ?? native?.IsPlaying ?? false;

    internal float Volume
    {
        set
        {
            gain = value;
            if (exo != null) exo.Volume = value;
            native?.SetVolume(value, value);
        }
    }

    internal void Prepare()
    {
        if (useSpectrum && item.Format.ToUpperInvariant() is
            "MP3" or "M4A" or "AAC" or "FLAC" or "WAV" or "OGG AUDIO" or "OGG VORBIS" or "OGG OPUS" or "OGG FLAC")
        {
            try
            {
                var cancellation = new CancellationTokenSource();
                lifetime = cancellation;
                inputFactory = new PublicRadioSource.Factory(cancellation.Token);
                using var extractors = new DefaultExtractorsFactory();
                extractors.SetConstantBitrateSeekingEnabled(true);
                mediaFactory = new DefaultMediaSourceFactory(inputFactory, extractors);
                Spectrum = new SpectrumInput();
                renderers = new SpectrumRenderers(context, Spectrum);
                exo = new ExoPlayerBuilder(context, renderers).SetMediaSourceFactory(mediaFactory)!.Build()
                    ?? throw new InvalidOperationException("Audio player could not initialize.");
                exo.Volume = gain;
                exo.SetWakeMode(C.WakeModeLocal);
                exo.AddListener(this);
                exo.SetMediaItem(new MediaItem.Builder().SetUri(item.Url.AbsoluteUri)!.Build()!);
                exo.Prepare();
                return;
            }
            catch (Exception error) when (error is Java.Lang.Exception or ArgumentException or InvalidOperationException)
            {
                ReleaseExo();
            }
        }
        PrepareNative();
    }

    private void PrepareNative()
    {
        var engine = new MediaPlayer();
        native = engine;
        engine.SetAudioAttributes(attributes);
        engine.SetWakeMode(context, WakeLockFlags.Partial);
        engine.SetVolume(gain, gain);
        engine.Prepared += (_, _) =>
        {
            if (closed) return;
            ready = true;
            Prepared?.Invoke();
        };
        engine.SeekComplete += (_, _) => { if (!closed) SeekComplete?.Invoke(); };
        engine.Completion += (_, _) => { if (!closed) Completed?.Invoke(); };
        engine.Error += (_, args) =>
        {
            args.Handled = true;
            if (!closed) Failed?.Invoke();
        };
        nativeInput = new PublicFileSource(item.Url);
        engine.SetDataSource(nativeInput);
        engine.PrepareAsync();
    }

    internal void Start()
    {
        if (exo != null)
        {
            exo.Play();
            return;
        }
        native?.Start();
        Playing?.Invoke();
    }

    internal void Pause()
    {
        if (exo != null) exo.Pause();
        else native?.Pause();
    }

    internal void Seek(long milliseconds)
    {
        if (exo is not { } player)
        {
            native?.SeekTo(milliseconds, MediaPlayerSeekMode.Closest);
            return;
        }
        if (!player.IsCurrentMediaItemSeekable)
        {
            SeekComplete?.Invoke();
            return;
        }
        seeking = true;
        player.SeekTo(milliseconds);
        // Media3 can seek within an already-buffered segment without leaving Ready.
        main.Post(() => { if (exo == player) FinishSeek(player.PlaybackState); });
    }

    internal bool SetSpeed(float speed)
    {
        try
        {
            if (exo != null)
            {
                exo.SetPlaybackSpeed(speed);
                return true;
            }
            using var parameters = native?.PlaybackParams;
            if (parameters == null) return false;
            parameters.SetSpeed(speed);
            native!.PlaybackParams = parameters;
            return true;
        }
        catch (Exception error) when (error is Java.Lang.IllegalArgumentException or Java.Lang.IllegalStateException)
        {
            return false;
        }
    }

    public void OnIsPlayingChanged(bool isPlaying)
    {
        if (!closed && isPlaying) Playing?.Invoke();
    }

    public void OnPlaybackStateChanged(int playbackState)
    {
        if (closed) return;
        if (playbackState == BasePlayer.InterfaceConsts.StateReady)
        {
            if (!ready)
            {
                ready = true;
                Prepared?.Invoke();
            }
            else
                FinishSeek(playbackState);
        }
        if (playbackState == BasePlayer.InterfaceConsts.StateBuffering && ready && PlayRequested)
            Buffering?.Invoke();
        if (playbackState == BasePlayer.InterfaceConsts.StateEnded)
            Completed?.Invoke();
    }

    public void OnPlayerError(PlaybackException? error) => main.Post(() =>
    {
        if (closed || exo == null) return;
        // Keep the platform decoder available if Media3 cannot open this file.
        if (!ready)
        {
            ReleaseExo();
            try
            {
                PrepareNative();
                return;
            }
            catch (Exception failure) when (failure is Java.Lang.Exception or IOException or ArgumentException)
            {
            }
        }
        Failed?.Invoke();
    });

    private void FinishSeek(int state)
    {
        if (!seeking || state != BasePlayer.InterfaceConsts.StateReady) return;
        seeking = false;
        SeekComplete?.Invoke();
    }

    internal void Release()
    {
        closed = true;
        ReleaseExo();
        nativeInput?.Close();
        native?.Release();
        native?.Dispose();
        native = null;
        // MediaPlayer can call Close on a Binder thread after Release returns.
        nativeInput = null;
        Dispose();
    }

    private void ReleaseExo()
    {
        Spectrum?.SetEnabled(false);
        Spectrum = null;
        lifetime?.Cancel();
        var previous = exo;
        exo = null;
        previous?.RemoveListener(this);
        previous?.Release();
        previous?.Dispose();
        renderers?.Dispose();
        renderers = null;
        mediaFactory?.Dispose();
        mediaFactory = null;
        inputFactory?.Dispose();
        inputFactory = null;
        lifetime?.Dispose();
        lifetime = null;
    }

    private static int ToMilliseconds(long value) => (int)Math.Clamp(value, 0, int.MaxValue);
}
