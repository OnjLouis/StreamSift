using Android.Content;
using AndroidX.Media3.Common;
using AndroidX.Media3.ExoPlayer;
using AndroidX.Media3.ExoPlayer.Source;
using AndroidX.Media3.Extractor.Metadata.Icy;

namespace StreamSift.Mobile;

internal sealed class LiveRadioPlayer : Java.Lang.Object, IPlayerListener
{
    private readonly IExoPlayer player;
    private readonly AndroidPlayback owner;
    private readonly CancellationTokenSource lifetime = new();
    private readonly PublicRadioSource.Factory sourceFactory;
    private readonly DefaultMediaSourceFactory mediaFactory;
    private readonly SpectrumRenderers renderers;
    private bool hls;
    private FmdxRelay? fmRelay;
    private const int FmMinimumBufferMs = 750, FmMaximumBufferMs = 1500;
    internal bool ReceivingFm => fmRelay?.IsPlaying == true;
    internal ISessionReceiverAudio? ConnectedReceiver => fmRelay?.ConnectedSession;
    internal SpectrumInput Spectrum { get; } = new();

    internal LiveRadioPlayer(Context context, AndroidPlayback owner, float volume, bool fmReceiver)
    {
        this.owner = owner;
        sourceFactory = new PublicRadioSource.Factory(lifetime.Token);
        mediaFactory = new DefaultMediaSourceFactory(sourceFactory);
        renderers = new SpectrumRenderers(context, Spectrum);
        var builder = new ExoPlayerBuilder(context, renderers).SetMediaSourceFactory(mediaFactory)!;
        if (fmReceiver)
        {
            var load = new DefaultLoadControl.Builder()
                .SetBufferDurationsMs(FmMinimumBufferMs, FmMaximumBufferMs, 250, 500)!
                .SetPrioritizeTimeOverSizeThresholds(true)!.Build();
            builder.SetLoadControl(load);
        }
        player = builder.Build()
            ?? throw new InvalidOperationException("Radio player could not initialize.");
        player.Volume = volume;
        player.SetWakeMode(C.WakeModeLocal);
        player.AddListener(this);
    }

    internal float Volume { set => player.Volume = value; }

    internal void Start(Station station)
    {
        Uri address = station.Url;
        if (FmdxReceiver.FromStation(station) is { } receiver)
        {
            fmRelay = new FmdxRelay(token => FmdxAudio.OpenAsync(receiver, token), () => { }, receiver.Name,
                receiver.HasSessionTuning ? null : async token =>
                {
                    using var client = PublicNetwork.CreateClient();
                    return await FmdxTuner.TitleAsync(client, receiver, token);
                }, kiwi: receiver.HasSessionTuning);
            if (receiver.HasSessionTuning) _ = WatchSchedule(lifetime.Token);
            address = fmRelay.Address;
            sourceFactory.PrivateRelay = address;
        }
        else sourceFactory.PrivateRelay = LocalMedia.IsDabService(station) ? address : null;
        sourceFactory.AllowHttpRadio = PublicLiveRadio.CanUseHttp(station);
        var item = new MediaItem.Builder().SetUri(address.AbsoluteUri)!;
        hls = station.IsHls;
        if (hls) item.SetMimeType(MimeTypes.ApplicationM3u8);
        else if (FmdxReceiver.FromStation(station)?.HasSessionTuning == true) item.SetMimeType("audio/flac");
        player.SetMediaItem(item.Build()!);
        player.Prepare();
        player.Play();
    }

    private async Task WatchSchedule(CancellationToken token)
    {
        var schedule = new ScheduleTitle();
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(1000, token);
                if (ConnectedReceiver is { } session)
                    owner.RadioTitle(this, schedule.Read(session.Frequency, session.Mode.ToString()));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    internal void Release()
    {
        Spectrum.SetEnabled(false);
        lifetime.Cancel();
        fmRelay?.Dispose();
        fmRelay = null;
        player.RemoveListener(this);
        player.Release();
        player.Dispose();
        renderers.Dispose();
        mediaFactory.Dispose();
        sourceFactory.Dispose();
        lifetime.Dispose();
        Dispose();
    }

    public void OnIsPlayingChanged(bool isPlaying)
    {
        if (isPlaying) owner.RadioPlaying(this);
    }

    public void OnPlaybackStateChanged(int playbackState)
    {
        if (playbackState == BasePlayer.InterfaceConsts.StateBuffering) owner.RadioBuffering(this);
        if (playbackState == BasePlayer.InterfaceConsts.StateEnded) owner.RadioFailed(this);
    }

    public void OnPlayerError(PlaybackException? error) => owner.RadioFailed(this);

    public void OnMetadata(Metadata? metadata)
    {
        if (metadata == null) return;
        for (int index = 0; index < metadata.Length(); index++)
        {
            if (metadata.Get(index) is not IcyInfo info) continue;
            owner.RadioTitle(this, LiveAudioStream.CleanTitle(info.Title));
            return;
        }
    }

    public void OnMediaMetadataChanged(MediaMetadata? metadata)
    {
        if (!hls || metadata == null) return;
        var title = LiveAudioStream.CleanTitle(metadata.Title?.ToString());
        var artist = LiveAudioStream.CleanTitle(metadata.Artist?.ToString());
        owner.RadioTitle(this, title != null && artist != null ? $"{artist} - {title}" : title);
    }
}
