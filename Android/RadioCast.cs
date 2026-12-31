using Android.App;
using Android.Content;
using Android.Gms.Cast;
using Android.Gms.Cast.Framework;
using Android.Gms.Cast.Framework.Media;
using Android.Runtime;
using AndroidX.MediaRouter.App;
using Object = Java.Lang.Object;

namespace StreamSift.Mobile;

[Register("me.onj.streamsift.RadioCastOptions"), Preserve(AllMembers = true)]
public sealed class RadioCastOptions : Object, IOptionsProvider
{
    public CastOptions GetCastOptions(Context context) => new CastOptions.Builder()
        .SetReceiverApplicationId(CastMediaControlIntent.DefaultMediaReceiverApplicationId)!
        .SetResumeSavedSession(false)!.SetStopReceiverApplicationWhenEndingSession(true)!.Build()!;

    public IList<SessionProvider>? GetAdditionalSessionProviders(Context context) => null;
}

internal sealed partial class AndroidPlayback
{
    private SessionManager? castManager;
    private RadioSessionListener? castListener;
    private CastSession? castSession;
    private Action? castPoll;
    private long castDeadline;
    private bool castPaused;
    internal bool Casting => castSession != null;
    internal string? CastDeviceName => Casting ? castSession?.CastDevice?.FriendlyName ?? "Cast device" : null;

    private CancellationTokenSource? castLookup;

    private void CancelCastLookup()
    {
        castLookup?.Cancel();
        castLookup = null;
    }

    internal async void ChooseCast(Activity activity)
    {
        if (Casting) { DisconnectCast(resume: Active); return; }
        if (Current is not { } item) return;
        CancelCastLookup();
        using var lookup = castLookup = new CancellationTokenSource();
        var mime = await CastStation.ResolveAsync(item, lookup.Token);
        if (lookup != castLookup) return;
        castLookup = null;
        if (activity.IsFinishing || activity.IsDestroyed || Current != item) return;
        if (mime == null) { Failed?.Invoke(CastStation.Unsupported); return; }
        try
        {
            // Delay discovery until the listener actually asks for a speaker.
            var cast = CastContext.GetSharedInstance(activity.ApplicationContext!)!;
            if (castListener == null)
            {
                castManager = cast.SessionManager!;
                var listener = new RadioSessionListener(this);
                castManager.AddSessionManagerListener(listener);
                castListener = listener;
            }
            if (castManager?.CurrentCastSession is { IsConnected: true } connected)
                BeginCast(connected);
            else
            {
                var theme = Resource.Style.CastDialogTheme;
                var host = new Android.Views.ContextThemeWrapper(activity, theme);
                var chooser = new MediaRouteChooserDialog(host, theme) { RouteSelector = cast.MergedSelector! };
                chooser.Show();
            }
        }
        catch (Exception error) when (error is Java.Lang.Throwable or InvalidOperationException or NullReferenceException)
        {
            Android.Util.Log.Warn("StreamSift.Cast", $"Device selection failed ({error.GetType().Name}).");
            Failed?.Invoke("Google Cast is unavailable. Check Google Play services and Wi-Fi.");
        }
    }

    private async void SwitchCastStation(Station item)
    {
        CancelCastLookup();
        if (castPoll != null) main.RemoveCallbacks(castPoll);
        castPoll = null;
        using var lookup = castLookup = new CancellationTokenSource();
        SetState(TransportState.Buffering);
        var mime = await CastStation.ResolveAsync(item, lookup.Token);
        if (lookup != castLookup) return;
        castLookup = null;
        if (mime != null)
        {
            LoadCast(item, mime);
            return;
        }
        Failed?.Invoke(CastStation.LocalReason(item));
        DisconnectCast(resume: false);
        Play(serviceAlreadyStarted: false);
    }

    private void BeginCast(CastSession session)
    {
        if (Casting || Current is not { } row || CastStation.ContentType(row) is not { } mime)
        {
            if (!Casting) castManager?.EndCurrentSession(true);
            return;
        }
        PausePlayback(retainAudioFocus: false);
        castSession = session;
        LoadCast(row, mime);
        if (Casting) CastConnected?.Invoke($"Connected to {CastDeviceName}.");
    }

    internal event Action<string>? CastConnected;

    private void LoadCast(Station row, string mime)
    {
        if (castPoll != null) main.RemoveCallbacks(castPoll);
        try
        {
            var client = castSession?.RemoteMediaClient ?? throw new InvalidOperationException();
            var metadata = new MediaMetadata(MediaMetadata.MediaTypeMusicTrack);
            metadata.PutString(MediaMetadata.KeyTitle!, row.Name);
            var info = new MediaInfo.Builder(row.Url.AbsoluteUri).SetContentType(mime)!
                .SetStreamType(MediaInfo.StreamTypeLive)!.SetMetadata(metadata)!.Build()!;
            castPaused = false;
            castDeadline = Android.OS.SystemClock.ElapsedRealtime() + CastStation.BufferTimeoutMilliseconds;
            SetState(TransportState.Buffering);
            client.Load(new MediaLoadRequestData.Builder().SetMediaInfo(info)!.Build()!);
            castPoll = CheckCast;
            main.PostDelayed(castPoll, 500);
        }
        catch (Exception error) when (error is Java.Lang.Throwable or InvalidOperationException)
        {
            CastFailed();
        }
    }

    private void CheckCast()
    {
        if (castPoll == null || !Casting) return;
        try
        {
            var client = castSession?.RemoteMediaClient;
            if (client != null && client.MediaInfo?.ContentId == Current?.Url.AbsoluteUri)
            {
                if (client.IsPlaying || client.IsPaused)
                {
                    castDeadline = 0;
                    var state = client.IsPlaying ? TransportState.Playing : TransportState.Paused;
                    if (state != State) SetState(state);
                }
                else if (castDeadline == 0 && !castPaused)
                {
                    castDeadline = Android.OS.SystemClock.ElapsedRealtime() + CastStation.BufferTimeoutMilliseconds;
                    SetState(TransportState.Buffering);
                }
            }
            if (castDeadline != 0 && Android.OS.SystemClock.ElapsedRealtime() >= castDeadline)
            {
                CastFailed();
                return;
            }
            if (castPoll != null) main.PostDelayed(castPoll, 1000);
        }
        catch (Java.Lang.Throwable) { CastFailed(); }
    }

    private void PauseCast()
    {
        castPaused = true;
        castDeadline = 0;
        SetState(TransportState.Paused);
        try { castSession?.RemoteMediaClient?.Stop(); }
        catch (Java.Lang.Throwable) { DisconnectCast(resume: false); }
    }

    private void CastFailed()
    {
        DisconnectCast(resume: false);
        Failed?.Invoke("The speaker could not play this station. Press Play to listen here.");
    }

    private void DisconnectCast(bool resume, bool endSession = true)
    {
        CancelCastLookup();
        if (!Casting) return;
        castSession = null;
        if (castPoll != null) main.RemoveCallbacks(castPoll);
        castPoll = null;
        if (endSession)
        {
            try { castManager?.EndCurrentSession(true); }
            catch (Java.Lang.Throwable) { Failed?.Invoke("Check playback on the speaker."); }
        }
        SetState(TransportState.Paused);
        if (resume) Play();
    }

    private sealed class RadioSessionListener(AndroidPlayback player) : Object, ISessionManagerListener
    {
        public void OnSessionStarted(Object session, string id)
        {
            if (player.castManager?.CurrentCastSession is { } current) player.BeginCast(current);
        }
        public void OnSessionEnded(Object session, int error)
        {
            if (session.Equals(player.castSession)) player.DisconnectCast(false, endSession: false);
        }
        public void OnSessionStartFailed(Object session, int error) =>
            player.Failed?.Invoke("Could not connect to the Cast device.");
        public void OnSessionSuspended(Object session, int reason)
        {
            if (session.Equals(player.castSession)) player.castDeadline = Android.OS.SystemClock.ElapsedRealtime() + CastStation.BufferTimeoutMilliseconds;
        }
        public void OnSessionResumeFailed(Object session, int error) => OnSessionEnded(session, error);
        public void OnSessionResumed(Object session, bool suspended) { }
        public void OnSessionResuming(Object session, string id) { }
        public void OnSessionStarting(Object session) { }
        public void OnSessionEnding(Object session) { }
    }
}
