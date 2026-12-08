namespace StreamSift.Mobile;

internal readonly struct ReceiverFrequencyGrid
{
    private const int KilohertzPerMegahertz = 1000;
    private const int Minimum = (int)(FmdxTuner.MinimumFm * KilohertzPerMegahertz);
    private const int Maximum = (int)(FmdxTuner.MaximumFm * KilohertzPerMegahertz);
    private readonly int first;
    private readonly int step;
    private readonly int alignedCount;
    private readonly bool includesLowerEndpoint;
    private readonly bool includesUpperEndpoint;

    internal ReceiverFrequencyGrid(decimal frequency, int stepKHz)
    {
        step = stepKHz;
        int current = (int)Math.Round(Math.Clamp(frequency, FmdxTuner.MinimumFm, FmdxTuner.MaximumFm) *
            KilohertzPerMegahertz, MidpointRounding.AwayFromZero);
        // Anchor the wheel to the current station so stepping from an off-grid frequency preserves its offset.
        first = Minimum + (current - Minimum) % step;
        alignedCount = (Maximum - first) / step + 1;
        includesLowerEndpoint = first > Minimum;
        includesUpperEndpoint = first + (alignedCount - 1) * step < Maximum;
        SelectedRow = (current - first) / step + (includesLowerEndpoint ? 1 : 0);
    }

    internal int Count => alignedCount + (includesLowerEndpoint ? 1 : 0) + (includesUpperEndpoint ? 1 : 0);
    internal int SelectedRow { get; }

    internal decimal FrequencyAt(int row)
    {
        if ((uint)row >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(row));
        if (includesLowerEndpoint && row == 0) return FmdxTuner.MinimumFm;
        if (includesUpperEndpoint && row == Count - 1) return FmdxTuner.MaximumFm;
        int alignedRow = row - (includesLowerEndpoint ? 1 : 0);
        return (first + alignedRow * step) / (decimal)KilohertzPerMegahertz;
    }
}
