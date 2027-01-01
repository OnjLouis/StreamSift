using System.Text;
using System.Text.Json;

namespace StreamSift;

internal sealed record ReceiverDecoder(string Key, string Name, bool Usb, bool Lsb)
{
    internal bool Supports(KiwiMode mode) => mode == KiwiMode.USB && Usb || mode == KiwiMode.LSB && Lsb;
}

internal sealed record ReceiverListeningOptions(bool NarrowFilter = false, int SquelchDbm = -150,
    string? Decoder = null, int ToneHz = 1000)
{
    internal const int OpenSquelch = -150;
    internal const int MinimumToneHz = 400, MaximumToneHz = 2300;
}

internal sealed record ReceiverProfile(string Id, string Name);

internal sealed class OpenWebRxSessionControls
{
    private volatile ReceiverProfile[] profiles = [];
    private volatile string? activeProfile;
    private string? activeSdr;
    internal IReadOnlyList<ReceiverProfile> Profiles => profiles;
    internal string? ActiveProfile => activeProfile;
    internal const string ProfileWarning = "Changing this profile can switch bands for everyone using the same tuner.";

    private static string? Field(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 and <= 192 } text &&
        !string.IsNullOrWhiteSpace(text) && !text.Any(char.IsControl) ? text : null;

    private const int TranscriptLimit = 16384;
    private const int MaximumChunk = 4096;
    private readonly object textGate = new();
    private readonly StringBuilder transcript = new();
    private volatile ReceiverDecoder[] decoders = [];
    private volatile bool drmAvailable;
    private volatile ReceiverListeningOptions options = new();
    private volatile int signalDbm = int.MinValue;
    private string? decoderError;
    private int revision;

    internal ReceiverListeningOptions Options => options;
    internal IReadOnlyList<ReceiverDecoder> Decoders => decoders;
    internal bool DrmAvailable => drmAvailable;
    internal int? SignalDbm => signalDbm == int.MinValue ? null : signalDbm;

    internal void Observe(string? type, JsonElement value)
    {
        if (type == "profiles" && value.ValueKind == JsonValueKind.Array)
        {
            var choices = new List<ReceiverProfile>();
            foreach (var item in value.EnumerateArray().Take(512))
                if (Field(item, "id") is { } id && id.Split('|') is [{ Length: > 0 }, { Length: > 0 }] &&
                    Field(item, "name") is { } name) choices.Add(new(id, name));
            profiles = choices.DistinctBy(item => item.Id).ToArray();
        }
        else if (type == "config")
        {
            if (Field(value, "sdr_id") is { } sdr && sdr != activeSdr)
            {
                activeSdr = sdr;
                activeProfile = null;
            }
            if (activeSdr != null && Field(value, "profile_id") is { } profile)
                activeProfile = activeSdr + "|" + profile;
        }
        else if (type == "modes" && value.ValueKind == JsonValueKind.Array)
        {
            drmAvailable = value.EnumerateArray().Take(128).Any(IsDrmMode);
            decoders = value.EnumerateArray().Take(128).Select(ReadDecoder).OfType<ReceiverDecoder>()
                .DistinctBy(mode => mode.Key).ToArray();
        }
        else if (type == "smeter" && value.ValueKind == JsonValueKind.Number &&
                 value.TryGetDouble(out double dbm) && dbm is >= -200 and <= 60)
            signalDbm = (int)Math.Round(dbm);
        else if (type == "secondary_demod" && value.ValueKind == JsonValueKind.String &&
                 value.GetString() is { Length: > 0 and <= MaximumChunk } text)
        {
            lock (textGate)
            {
                if (options.Decoder == null || decoderError != null) return;
                int before = transcript.Length;
                foreach (char c in text)
                    if (c is '\n' or '\t' or >= ' ' and <= '~' or '\uFFFD') transcript.Append(c);
                if (transcript.Length == before) return;
                if (transcript.Length > TranscriptLimit)
                    transcript.Remove(0, transcript.Length - TranscriptLimit);
                revision++;
            }
        }
    }

    private static bool IsDrmMode(JsonElement item) =>
        item.ValueKind == JsonValueKind.Object &&
        item.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.ValueEquals("analog") &&
        item.TryGetProperty("modulation", out var mode) && mode.ValueKind == JsonValueKind.String && mode.ValueEquals("drm");

    internal void Applied(ReceiverListeningOptions value)
    {
        lock (textGate)
        {
            if (value.Decoder != null && value.Decoder != options.Decoder) transcript.Clear();
            if (value.Decoder != options.Decoder || value.ToneHz != options.ToneHz)
            {
                decoderError = null;
                revision++;
            }
            options = value;
        }
    }

    internal bool DecoderFailed()
    {
        lock (textGate)
        {
            if (options.Decoder == null) return false;
            decoderError = "The receiver could not run this decoder.";
            revision++;
            return true;
        }
    }

    internal (int Revision, string? Text, string? Error) ReadTranscript(int lastRevision)
    {
        lock (textGate)
            return (revision, lastRevision == revision ? null : transcript.ToString(), decoderError);
    }

    private static ReceiverDecoder? ReadDecoder(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("type", out var kind) ||
            kind.ValueKind != JsonValueKind.String || !kind.ValueEquals("digimode") ||
            !item.TryGetProperty("modulation", out var key) || key.ValueKind != JsonValueKind.String ||
            key.GetString() is not { } id || !item.TryGetProperty("underlying", out var modes) ||
            modes.ValueKind != JsonValueKind.Array) return null;

        string? label = id switch
        {
            "cwdecoder" => "Morse code",
            "rtty170" => "RTTY 170 Hz, 45 baud",
            "rtty450" => "RTTY 450 Hz, 50 baud",
            "rtty85" => "RTTY 85 Hz, 50 baud",
            "bpsk31" => "BPSK31",
            "bpsk63" => "BPSK63",
            _ => null
        };
        if (label == null) return null;
        bool usb = false, lsb = false;
        foreach (var mode in modes.EnumerateArray())
        {
            if (mode.ValueKind != JsonValueKind.String) continue;
            usb |= mode.ValueEquals("usb");
            lsb |= mode.ValueEquals("lsb");
        }
        return usb || lsb ? new(id, label, usb, lsb) : null;
    }
}
