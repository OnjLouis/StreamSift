namespace StreamSift;

internal static class PlaybackVolume
{
    private const int FineLimit = 20;
    private const int NormalStep = 5;

    internal static int Step(int level, bool up)
    {
        if (up) return Math.Min(100, level + (level < FineLimit ? 1 : NormalStep));
        return level <= FineLimit ? Math.Max(0, level - 1) : Math.Max(FineLimit, level - NormalStep);
    }
}

// Run on the UI context so a delayed save always includes the latest preferences.
internal sealed class ReceiverVolumeSave(Action save, Action failed)
{
    private CancellationTokenSource? pending;
    private const int QuietMilliseconds = 650;
    private const int MaxAttempts = 4;

    internal async Task ScheduleAsync()
    {
        pending?.Cancel();
        using var request = new CancellationTokenSource();
        pending = request;
        try
        {
            for (int attempt = 0; attempt < MaxAttempts; attempt++)
            {
                await Task.Delay(QuietMilliseconds, request.Token);
                request.Token.ThrowIfCancellationRequested();
                if (TrySave()) return;
            }
            failed();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally { if (pending == request) pending = null; }
    }

    internal void Flush()
    {
        if (pending == null) return;
        pending.Cancel();
        pending = null;
        if (!TrySave()) failed();
    }

    private bool TrySave()
    {
        try { save(); return true; }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException) { return false; }
    }
}
