using System.Globalization;
using System.Net.WebSockets;

namespace StreamSift.Mobile;

internal readonly struct KiwiFrequencyScale
{
    private readonly KiwiBand band;
    private readonly decimal first;
    private readonly decimal step;
    private readonly int regularCount;
    private readonly bool includeLower;
    private readonly bool includeUpper;

    internal KiwiFrequencyScale(KiwiBand band, decimal current, decimal stepKHz)
    {
        this.band = band;
        step = stepKHz / 1000m;
        current = Math.Clamp(current, band.Minimum, band.Maximum);
        // Preserve the current frequency's offset when choosing a new step size.
        first = band.Minimum + (current - band.Minimum) % step;
        regularCount = (int)decimal.Floor((band.Maximum - first) / step) + 1;
        includeLower = first > band.Minimum;
        includeUpper = first + (regularCount - 1) * step < band.Maximum;
    }

    internal int Count => regularCount + (includeLower ? 1 : 0) + (includeUpper ? 1 : 0);

    internal decimal FrequencyAt(int index)
    {
        index = Math.Clamp(index, 0, Count - 1);
        if (includeLower && index == 0) return band.Minimum;
        if (includeUpper && index == Count - 1) return band.Maximum;
        return first + (index - (includeLower ? 1 : 0)) * step;
    }

    internal int IndexOf(decimal frequency)
    {
        if (frequency <= band.Minimum) return 0;
        if (frequency >= band.Maximum) return Count - 1;
        int regular = (int)decimal.Round((frequency - first) / step, 0, MidpointRounding.AwayFromZero);
        return Math.Clamp(regular, 0, regularCount - 1) + (includeLower ? 1 : 0);
    }
}

internal sealed class KiwiTuning(Func<ISessionReceiverAudio?> listening, Action changed, Action<string> announce, Action? tuned = null)
{
    private const int AutomaticStep = 0;
    internal static readonly decimal[] StepsKHz = [0, 0.1m, 1m, 5m, 9m, 10m, 12.5m];
    private ISessionReceiverAudio? session;
    private KiwiFrequencyScale scale;
    private CancellationTokenSource? worker;
    private (decimal Frequency, KiwiMode Mode)? queued;
    private bool attached;
    private decimal gridStepKHz;

    internal int Step { get; private set; } = AutomaticStep;
    internal KiwiMode Mode { get; private set; }
    internal decimal Frequency { get; private set; }
    internal bool Available => session != null;
    internal int GridRevision { get; private set; }
    internal int FrequencyPositions => Available ? scale.Count : 1;
    internal int FrequencyPosition => Available ? scale.IndexOf(Frequency) : 0;
    internal string ReceiverStatus { get; private set; } = "Play this receiver to tune it.";
    internal string FrequencyText => Available ? Number(Frequency) : "";
    internal string FrequencyAt(int position) => $"{Number(scale.FrequencyAt(position))} MHz";
    internal string StepAt(int position) => position == AutomaticStep
        ? $"Automatic ({AutomaticStepKHz()} kHz)"
        : $"{StepsKHz[position]} kHz";
    private IReadOnlyList<KiwiMode> Modes => session?.SupportedModes ?? KiwiAudio.Modes;
    internal int ModeCount => Modes.Count;
    internal int ModePosition => Enumerable.Range(0, ModeCount).FirstOrDefault(index => Modes[index] == Mode);
    internal string ModeAt(int position) => Modes[position].ToString();

    internal FrequencyEntry[] Find(string query, int category, int order, bool now, bool favourites, string? country) =>
        session == null ? [] : FrequencyDirectory.Find(session.Band.Minimum, session.Band.Maximum,
            Modes.Select(m => m.ToString()), query, category, order, now, favourites, country: country, compact: FrequencyDirectory.CompactView);

    internal static int Browse(FrequencyEntry[] rows, int selected, int direction)
    {
        if (rows.Length == 0) return -1;
        string? current = (uint)selected < rows.Length ? rows[selected].Key : null;
        if (direction == 0)
        {
            var choices = Enumerable.Range(0, rows.Length).Where(index => rows[index].Key != current)
                .DistinctBy(index => rows[index].Key).ToArray();
            return choices.Length == 0 ? -1 : choices[Random.Shared.Next(choices.Length)];
        }
        int cursor = current == null ? (direction > 0 ? -1 : 0) : selected;
        for (int step = 0; step < rows.Length; step++)
        {
            cursor = (cursor + direction + rows.Length) % rows.Length;
            if (rows[cursor].Key != current) return cursor;
        }
        return -1;
    }

    internal bool TuneListing(FrequencyEntry row)
    {
        Refresh();
        if (session == null || !session.Band.Contains(row.Dial) ||
            !Enum.TryParse<KiwiMode>(row.Mode, out var mode) || !Modes.Contains(mode)) return false;
        Select(row.Dial, mode, centerScale: true);
        return true;
    }

    internal void Attach()
    {
        attached = true;
        Refresh();
    }

    internal void Detach()
    {
        attached = false;
        Refresh();
    }

    private string? activeProfile;

    internal void Refresh()
    {
        var current = attached ? listening() : null;
        var profile = (current as OpenWebRxAudio)?.Controls.ActiveProfile;
        if (!ReferenceEquals(session, current) || activeProfile != profile)
        {
            activeProfile = profile;
            queued = null;
            worker?.Cancel();
            session = current;
            ReceiverStatus = current?.Band.ToString() ?? "Play this receiver to tune it.";
            if (current != null)
            {
                Frequency = current.Frequency;
                Mode = current.Mode;
                UpdateScale();
            }
        }
        else if (session != null && StepSizeKHz() != gridStepKHz)
        {
            UpdateScale();
        }
        changed();
    }

    internal void SelectStep(int position)
    {
        Step = Math.Clamp(position, 0, StepsKHz.Length - 1);
        UpdateScale();
        changed();
    }

    internal void SelectFrequency(int position)
    {
        if (Available) Select(scale.FrequencyAt(position), Mode);
    }

    internal void SelectMode(int position) =>
        Select(Frequency, Modes[Math.Clamp(position, 0, ModeCount - 1)]);

    internal bool EnterFrequency(string text)
    {
        if (session == null) return false;
        if (!KiwiAudio.TryFrequency(text, session.Band, out decimal frequency))
        {
            announce($"Enter a frequency from {session.Band}.");
            return false;
        }

        Select(frequency, Mode, centerScale: true);
        return true;
    }

    private void UpdateScale()
    {
        if (session == null) return;
        gridStepKHz = StepSizeKHz();
        scale = new(session.Band, Frequency, gridStepKHz);
        GridRevision++;
    }

    private decimal AutomaticStepKHz() => session?.AutomaticStepKHz(Frequency, Mode) ?? 5;

    private decimal StepSizeKHz() => Step == AutomaticStep ? AutomaticStepKHz() : StepsKHz[Step];

    private void Select(decimal frequency, KiwiMode mode, bool centerScale = false)
    {
        if (session == null || !ReferenceEquals(session, listening()) || (frequency == Frequency && mode == Mode)) return;
        Frequency = frequency;
        Mode = mode;
        if (centerScale || StepSizeKHz() != gridStepKHz) UpdateScale();
        queued = (frequency, mode);
        changed();
        if (worker == null && session is { } current) _ = SendAsync(current);
    }

    private async Task SendAsync(ISessionReceiverAudio current)
    {
        using var lifetime = new CancellationTokenSource();
        worker = lifetime;
        try
        {
            // Keep the latest request when several accessibility adjustments arrive during a write.
            while (queued is { } target && !lifetime.IsCancellationRequested && ReferenceEquals(current, listening()))
            {
                queued = null;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                deadline.CancelAfter(TimeSpan.FromSeconds(5));
                await current.TuneAsync(target.Frequency, target.Mode, deadline.Token);
                if (attached && !lifetime.IsCancellationRequested && queued == null && ReferenceEquals(current, listening()))
                    tuned?.Invoke();
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or WebSocketException or ObjectDisposedException or
            InvalidDataException or OperationCanceledException)
        {
            if (attached && ReferenceEquals(current, listening()))
            {
                queued = null;
                Frequency = current.Frequency;
                Mode = current.Mode;
                UpdateScale();
                changed();
                announce(error is InvalidDataException ? error.Message : "The tuning request could not be sent.");
            }
        }
        finally
        {
            worker = null;
            if (!ReferenceEquals(session, listening()) && attached) Refresh();
            if (queued != null && attached && session is { } next) _ = SendAsync(next);
        }
    }

    private static string Number(decimal value) => value.ToString("0.######", CultureInfo.CurrentCulture);
}

