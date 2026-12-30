namespace StreamSift;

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
