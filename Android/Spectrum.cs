namespace StreamSift.Mobile;

internal sealed class SpectrumInput
{
    internal const int Frames = 1024;
    private readonly object gate = new();
    private readonly float[] frame = new float[Frames];
    private volatile bool enabled;
    private int used, rate;

    internal void SetEnabled(bool value)
    {
        lock (gate)
        {
            enabled = value;
            used = 0;
        }
    }

    internal void Capture(ReadOnlySpan<float> interleaved, int channels, int sampleRate)
    {
        if (!enabled || channels < 1 || sampleRate < 1 || !Monitor.TryEnter(gate)) return;
        try
        {
            if (!Prepare(sampleRate)) return;
            int count = interleaved.Length / channels;
            if (count >= Frames)
            {
                used = 0;
                interleaved = interleaved[((count - Frames) * channels)..];
                count = Frames;
            }
            for (int i = 0; i < count && used < Frames; i++)
                frame[used++] = interleaved[i * channels];
        }
        finally { Monitor.Exit(gate); }
    }

    internal void Capture(Java.Nio.ByteBuffer buffer, int channels, int sampleRate, bool floatPcm)
    {
        if (!enabled || channels < 1 || sampleRate < 1 || !Monitor.TryEnter(gate)) return;
        try
        {
            if (!Prepare(sampleRate)) return;
            int stride = (floatPcm ? sizeof(float) : sizeof(short)) * channels;
            int count = buffer.Remaining() / stride;
            int offset = buffer.Position();
            if (count >= Frames)
            {
                used = 0;
                offset += (count - Frames) * stride;
                count = Frames;
            }
            buffer.Order(Java.Nio.ByteOrder.NativeOrder()!);
            for (int i = 0; i < count && used < Frames; i++, offset += stride)
                frame[used++] = floatPcm ? buffer.GetFloat(offset) : buffer.GetShort(offset) / 32768f;
        }
        finally { Monitor.Exit(gate); }
    }

    private bool Prepare(int sampleRate)
    {
        if (!enabled) return false;
        if (rate != sampleRate)
        {
            rate = sampleRate;
            used = 0;
        }
        // While the view owns a complete frame, the audio thread has no more work to do.
        return used < Frames;
    }

    internal int Read(Span<float> output)
    {
        if (!Monitor.TryEnter(gate)) return 0;
        try
        {
            if (!enabled || used < Frames) return 0;
            frame.CopyTo(output);
            used = 0;
            return rate;
        }
        finally { Monitor.Exit(gate); }
    }
}

internal sealed class Spectrum
{
    private const int Frames = SpectrumInput.Frames;
    private const float MinimumDb = -65, MaximumDb = -12;
    private static readonly int[] Edges =
        [45, 86, 130, 180, 250, 350, 500, 700, 1000, 1400, 2000, 2800, 4000, 5600, 8000, 11000, 16000];
    private static readonly float[] Window = Enumerable.Range(0, Frames)
        .Select(index => .5f * (1 - MathF.Cos(MathF.Tau * index / (Frames - 1)))).ToArray();
    private readonly float[] real = new float[Frames], imaginary = new float[Frames];
    internal float[] Bands { get; } = new float[Edges.Length - 1];

    internal void Calculate(ReadOnlySpan<float> frame, int sampleRate)
    {
        for (int i = 0, mirrored = 0; i < Frames; i++)
        {
            real[mirrored] = (float.IsFinite(frame[i]) ? frame[i] : 0) * Window[i];
            imaginary[mirrored] = 0;
            int bit = Frames / 2;
            for (; (mirrored & bit) != 0; bit /= 2) mirrored ^= bit;
            mirrored ^= bit;
        }
        for (int size = 2; size <= Frames; size *= 2)
        {
            var step = MathF.SinCos(-MathF.Tau / size);
            int half = size / 2;
            for (int start = 0; start < Frames; start += size)
            {
                float sine = 0, cosine = 1;
                for (int offset = 0; offset < half; offset++)
                {
                    int low = start + offset, high = low + half;
                    float r = real[high] * cosine - imaginary[high] * sine;
                    float i = imaginary[high] * cosine + real[high] * sine;
                    real[high] = real[low] - r;
                    imaginary[high] = imaginary[low] - i;
                    real[low] += r;
                    imaginary[low] += i;
                    (sine, cosine) = (sine * step.Cos + cosine * step.Sin, cosine * step.Cos - sine * step.Sin);
                }
            }
        }
        for (int band = 0; band < Bands.Length; band++)
        {
            int lo = Math.Max(1, (int)Math.Ceiling(Edges[band] * (double)Frames / sampleRate));
            int hi = Math.Min(Frames / 2, (int)Math.Ceiling(Edges[band + 1] * (double)Frames / sampleRate));
            float peak = 0;
            for (int bin = lo; bin < hi; bin++)
                peak = Math.Max(peak, real[bin] * real[bin] + imaginary[bin] * imaginary[bin]);
            float db = 20 * MathF.Log10(Math.Max(float.Epsilon, MathF.Sqrt(peak) * 4 / Frames));
            Bands[band] = Math.Clamp((db - MinimumDb) / (MaximumDb - MinimumDb), 0, 1);
        }
    }
}
