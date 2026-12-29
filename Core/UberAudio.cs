#if NET7_0_OR_GREATER
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Concentus;

namespace StreamSift;

internal sealed class UberAudio : IDisposable
{
    private const int HeaderBytes = 21; // Version 2 timestamp, sample rate, channels and two signal fields.
    internal const int Rate = 24000;
    private const int Channels = 2;
    private const int MaxFrames = Rate * 120 / 1000;
    private readonly short[] pcm = new short[MaxFrames * Channels];
    private readonly IOpusDecoder decoder;
    internal static readonly KiwiMode[] Modes = [KiwiMode.AM, KiwiMode.SAM, KiwiMode.LSB, KiwiMode.USB, KiwiMode.CW, KiwiMode.NBFM];

    internal UberAudio()
    {
        OpusCodecFactory.AttemptToUseNativeLibrary = false;
        decoder = OpusCodecFactory.CreateDecoder(Rate, Channels);
    }

    internal static async Task<Uri> RequestListeningAsync(HttpClient client, Uri address, decimal mhz, KiwiMode mode, CancellationToken token)
    {
        string session = Guid.NewGuid().ToString();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(address, "connection"))
        {
            Content = new StringContent("{\"user_session_id\":\"" + session + "\"}", Encoding.UTF8, "application/json")
        };
        request.Headers.UserAgent.ParseAdd("StreamSift");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        using var json = JsonDocument.Parse(await FmdxCatalogue.ReadDocumentAsync(response, "application/json", token).ConfigureAwait(false));
        if (json.RootElement.ValueKind != JsonValueKind.Object ||
            !json.RootElement.TryGetProperty("allowed", out var allowed) || allowed.ValueKind != JsonValueKind.True)
            throw new InvalidDataException("This UberSDR is not accepting guest listeners.");
        return new Uri(address, $"ws?frequency={(int)(mhz * 1000000m)}&mode={WireMode(mode)}&format=opus&version=2&user_session_id={session}");
    }

    private static string WireMode(KiwiMode mode) => mode switch
    {
        KiwiMode.CW => "cwu",
        KiwiMode.NBFM => "nfm",
        _ => mode.ToString().ToLowerInvariant()
    };

    internal static string Tune(decimal mhz, KiwiMode mode, int low, int high)
    {
        string name = WireMode(mode);
        return FormattableString.Invariant($"{{\"type\":\"tune\",\"frequency\":{(int)(mhz * 1000000m)},\"mode\":\"{name}\",\"bandwidthLow\":{low},\"bandwidthHigh\":{high}}}");
    }

    internal int Decode(ReadOnlySpan<byte> packet, Span<byte> output)
    {
        if (packet.Length <= HeaderBytes || packet.Length > HeaderBytes + 4096 ||
            BinaryPrimitives.ReadUInt32LittleEndian(packet[8..]) is not (8000 or 12000 or 16000 or 24000 or 48000) ||
            packet[12] is not (1 or 2)) throw new InvalidDataException("Invalid UberSDR audio packet.");
        int frames = decoder.Decode(packet[HeaderBytes..], pcm.AsSpan(), MaxFrames);
        if (frames <= 0 || frames > MaxFrames) throw new InvalidDataException("Could not decode UberSDR audio.");
        for (int i = 0; i < frames * Channels; i++)
            BinaryPrimitives.WriteInt16BigEndian(output[(i * sizeof(short))..], pcm[i]);
        return frames * Channels * sizeof(short);
    }

    public void Dispose() => decoder.Dispose();
}
#endif
