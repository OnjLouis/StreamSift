namespace StreamSift.Mobile;

internal sealed class MobileReceiverTuning(FmdxReceiver receiver, Func<bool> isPlaying,
    Action<string, bool> status) : IDisposable
{
    private readonly CancellationTokenSource stop = new();
    private (decimal Target, bool Announce)? pending;
    private bool busy;
    private bool disposed;
    private int tuneRevision;
    internal static int[] Steps { get; } = [10, 25, 50, 100, 200];

    internal decimal Frequency { get; private set; }
    internal string? StationName { get; private set; }

    internal async Task<bool> LoadAsync()
    {
        if (!isPlaying() || disposed) return false;
        try
        {
            using var client = PublicNetwork.CreateClient();
            using var timeout = Deadline();
            await FmdxTuner.EnsureTuningAllowedAsync(client, receiver, timeout.Token);
            Frequency = Math.Clamp(await FmdxTuner.CurrentAsync(client, receiver, timeout.Token),
                FmdxTuner.MinimumFm, FmdxTuner.MaximumFm);
            return !disposed && isPlaying();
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
                if (busy || !isPlaying() || inForeground?.Invoke() == false) continue;
                int revision = tuneRevision;
                var reported = await FmdxTuner.ReadLiveStateAsync(client, receiver, token);
                if (disposed || busy || revision != tuneRevision || !isPlaying() || inForeground?.Invoke() == false ||
                    reported is not { } value) continue;
                bool frequencyChanged = value.Frequency != Frequency;
                if (!frequencyChanged && value.StationName == StationName) continue;
                Frequency = value.Frequency;
                StationName = value.StationName;
                updated(frequencyChanged);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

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
                if (!disposed && pending == null) status(message, next.Announce || !confirmed);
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
