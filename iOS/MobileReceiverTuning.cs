namespace StreamSift.Mobile;

internal sealed class MobileReceiverTuning(FmdxReceiver receiver, Func<bool> isPlaying,
    Action<string, bool> status, Action<string, bool> audioStatus, Action tuningConfirmed) : IDisposable
{
    private readonly CancellationTokenSource stop = new();
    private (decimal Target, bool Announce)? pending;
    private bool busy;
    private bool disposed;
    private int tuneRevision;
    private int modeRevision;
    private bool changingMode;
    internal static int[] Steps { get; } = [10, 25, 50, 100, 200];

    internal decimal Frequency { get; private set; }
    internal string? StationName { get; private set; }
    internal bool SupportsAudioMode { get; private set; }
    internal decimal? SignalLevel { get; private set; }
    internal bool? ForcedMono { get; private set; }
    internal string AudioModeStatus { get; private set; } = "";

    internal async Task<bool> LoadAsync()
    {
        if (!isPlaying() || disposed) return false;
        try
        {
            using var client = PublicNetwork.CreateClient();
            using var timeout = Deadline();
            bool supported = await FmdxTuner.VerifyGuestControlsAsync(client, receiver, timeout.Token);
            var reported = await FmdxTuner.ReadLiveStateAsync(client, receiver, timeout.Token);
            if (disposed || !isPlaying()) return false;
            if (reported is not { } state)
                throw new InvalidDataException("Could not read the receiver frequency.");
            Frequency = state.Frequency;
            StationName = state.StationName;
            SignalLevel = state.SignalLevel;
            SupportsAudioMode = supported;
            if (SupportsAudioMode) UpdateAudioMode(state.ForcedMono);
            return true;
        }
        catch (Exception error) when (NetworkFailure(error))
        {
            if (!disposed) status(error is InvalidDataException ? error.Message : "Could not read the receiver frequency.", true);
            return false;
        }
    }

    internal void Step(int kilohertz)
    {
        decimal next = Math.Clamp(Frequency + kilohertz / 1000m, FmdxTuner.MinimumFm, FmdxTuner.MaximumFm);
        SelectFrequency(next);
    }

    internal void SelectFrequency(decimal frequency)
    {
        if (frequency != Frequency) Request(frequency, false);
    }

    internal bool Type(string text)
    {
        if (!FmdxTuner.TryFrequency(text, out decimal value)) return false;
        Request(value, true);
        return true;
    }

    internal async Task FollowFrequencyAsync(Action<bool> updated, Func<bool>? inForeground = null)
    {
        using var client = PublicNetwork.CreateClient();
        using var timer = new PeriodicTimer(FmdxTuner.FrequencyRefreshInterval);
        var token = stop.Token;
        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                if (busy || changingMode || !isPlaying() || inForeground?.Invoke() == false) continue;
                int revision = tuneRevision;
                int audioRevision = modeRevision;
                var reported = await FmdxTuner.ReadLiveStateAsync(client, receiver, token);
                if (disposed || !isPlaying() || inForeground?.Invoke() == false || reported is not { } value) continue;
                if (SupportsAudioMode && !changingMode && audioRevision == modeRevision)
                    UpdateAudioMode(value.ForcedMono);
                SignalLevel = value.SignalLevel;
                if (busy || revision != tuneRevision) continue;
                bool frequencyChanged = value.Frequency != Frequency;
                if (!frequencyChanged && value.StationName == StationName) continue;
                Frequency = value.Frequency;
                StationName = value.StationName;
                updated(frequencyChanged);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    internal async Task ToggleAudioModeAsync()
    {
        if (disposed || !isPlaying() || changingMode || !SupportsAudioMode || ForcedMono is not bool active)
        {
            if (!disposed) audioStatus(AudioModeStatus, false);
            return;
        }
        changingMode = true;
        modeRevision++;
        bool target = !active;
        ReportAudioMode(target ? "Requesting forced mono…" : "Requesting automatic stereo…", announce: false);
        string message;
        try
        {
            using var client = PublicNetwork.CreateClient();
            using var timeout = Deadline();
            bool confirmed = await FmdxTuner.SetForcedMonoAsync(client, receiver, target, isPlaying, timeout.Token);
            if (disposed || !isPlaying()) return;
            if (confirmed) ForcedMono = target;
            message = confirmed ? AudioModeText(ForcedMono) : "The receiver did not confirm the audio mode.";
        }
        catch (Exception error) when (NetworkFailure(error))
        {
            message = error is InvalidDataException ? error.Message : "The receiver did not confirm the audio mode.";
        }
        finally { changingMode = false; }
        if (!disposed && isPlaying()) ReportAudioMode(message, announce: true);
    }

    private void UpdateAudioMode(bool? reported)
    {
        if (ForcedMono == reported && AudioModeStatus.Length != 0) return;
        ForcedMono = reported;
        ReportAudioMode(AudioModeText(reported), announce: false);
    }

    private void ReportAudioMode(string message, bool announce)
    {
        AudioModeStatus = message;
        audioStatus(message, announce);
    }

    private static string AudioModeText(bool? mode) => mode switch
    {
        true => "Forced mono.",
        false => "Automatic stereo.",
        null => "The receiver has not reported its audio mode."
    };

    private void Request(decimal frequency, bool announce)
    {
        if (disposed || !isPlaying()) return;
        tuneRevision++;
        Frequency = frequency;
        pending = (frequency, announce);
        _ = SendAsync();
    }

    private async Task SendAsync()
    {
        if (busy) return;
        busy = true;
        try
        {
            using var client = PublicNetwork.CreateClient();
            while (!disposed && pending is { } next && isPlaying())
            {
                pending = null;
                string message;
                bool confirmed = false;
                try
                {
                    using var timeout = Deadline();
                    confirmed = await FmdxTuner.TuneAsync(client, receiver, next.Target, isPlaying, timeout.Token);
                    message = confirmed ? $"Tuned to {next.Target:0.###} MHz." : "The receiver did not confirm tuning.";
                }
                catch (Exception error) when (NetworkFailure(error))
                {
                    message = error is InvalidDataException ? error.Message : "The receiver did not confirm tuning.";
                }
                if (!disposed && pending == null && isPlaying())
                {
                    status(message, next.Announce || !confirmed);
                    if (confirmed) tuningConfirmed();
                }
            }
        }
        finally { busy = false; }
    }

    private CancellationTokenSource Deadline()
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        return timeout;
    }

    private static bool NetworkFailure(Exception error) => error is HttpRequestException or IOException or InvalidDataException or
        OperationCanceledException or System.Net.WebSockets.WebSocketException or System.Text.Json.JsonException;

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        stop.Cancel();
        stop.Dispose();
    }
}
