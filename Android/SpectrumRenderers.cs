using Android.Content;
using AndroidX.Media3.Common;
using AndroidX.Media3.Common.Audio;
using AndroidX.Media3.ExoPlayer;
using AndroidX.Media3.ExoPlayer.Audio;
using Java.Nio;

namespace StreamSift.Mobile;

internal sealed class SpectrumRenderers : DefaultRenderersFactory
{
    private readonly Samples samples;
    private readonly TeeAudioProcessor tap;

    internal SpectrumRenderers(Context context, SpectrumInput input) : base(context)
    {
        samples = new Samples(input);
        tap = new TeeAudioProcessor(samples);
    }

    protected override IAudioSink? BuildAudioSink(Context? context, bool enableFloatOutput, bool enableAudioOutputPlaybackParams)
    {
        using var builder = new DefaultAudioSink.Builder(context!);
        // The tee observes the player's own PCM buffers and passes them through unchanged.
        return builder.SetAudioProcessors(new IAudioProcessor[] { tap })!.Build();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            tap.Dispose();
            samples.Dispose();
        }
        base.Dispose(disposing);
    }

    private sealed class Samples(SpectrumInput input) : Java.Lang.Object, TeeAudioProcessor.IAudioBufferSink
    {
        private int rate, channels, encoding;

        public void Flush(int sampleRateHz, int channelCount, int encoding)
        {
            rate = sampleRateHz;
            channels = channelCount;
            this.encoding = encoding;
        }

        public void HandleBuffer(ByteBuffer? buffer)
        {
            if (buffer != null && encoding is C.EncodingPcm16bit or C.EncodingPcmFloat)
                input.Capture(buffer, channels, rate, encoding == C.EncodingPcmFloat);
        }
    }
}
