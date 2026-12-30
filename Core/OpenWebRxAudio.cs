using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace StreamSift;

internal sealed class OpenWebRxAudio(FmdxConnection connection) : ReceiverAudioStream, ISessionReceiverAudio
{
    internal const int Rate = 24000;
    internal static readonly TimeSpan DrmAudioWait = TimeSpan.FromSeconds(50);
    private string receiverKey = "";
    private string BandKey => FormattableString.Invariant($"{receiverKey}-{center}-{span}");

    private const int MaximumMessageBytes = 256 * 1024;
    private const int MaximumAudioBytes = 64 * 1024;
    private static readonly IReadOnlyList<KiwiMode> Modes =
        [KiwiMode.AM, KiwiMode.LSB, KiwiMode.USB, KiwiMode.CW, KiwiMode.NFM, KiwiMode.WFM];
    private static readonly IReadOnlyList<KiwiMode> ModesWithDrm = [.. Modes, KiwiMode.DRM];
    private const int DrmHalfBandwidthHz = 5000;
    private readonly byte[] message = new byte[MaximumMessageBytes];
    private readonly byte[] pcm = new byte[MaximumAudioBytes * 4];
    private readonly byte[] block = new byte[KiwiFlac.BlockBytes];
    private readonly byte[] encoded = new byte[KiwiFlac.MaximumFrameBytes];
    private readonly KiwiFlac flac = new();
    private readonly OpenWebRxAdpcm normalAudio = new(), hdAudio = new();
    private readonly SemaphoreSlim sends = new(1);
    private int center, span, configuredOffset, position, available, framePosition, frameLength;
    private string? compression;
    private KiwiMode configuredMode;
    private volatile int frequency;
    private volatile KiwiMode mode;
    private bool greeted, started;
    private sealed record ProfileChange(string Id, TaskCompletionSource<bool> Confirmation);
    private volatile ProfileChange? pendingProfile;
    internal OpenWebRxSessionControls Controls { get; } = new();

    public KiwiBand Band => new(Math.Max(0, (center - span / 2) / 1000000m), (center + span / 2) / 1000000m);
    public decimal Frequency => frequency / 1000000m;
    public KiwiMode Mode => mode;
    public IReadOnlyList<KiwiMode> SupportedModes =>
        Controls.DrmAvailable && span >= 2 * DrmHalfBandwidthHz ? ModesWithDrm : Modes;
    public int SampleRate => Rate;
    public int? SignalDbm => Controls.SignalDbm;
    protected override int PrerollBytes => 4096;

    internal static async Task<OpenWebRxAudio> OpenAsync(FmdxReceiver receiver, CancellationToken token)
    {
        using (var client = receiver.Local ? PublicNetwork.CreateLocalClient(receiver.Address) : PublicNetwork.CreateClient())
        using (var response = await client.GetAsync(receiver.Address, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false))
        {
            byte[] html = await FmdxCatalogue.ReadDocumentAsync(response, "text/html", token).ConfigureAwait(false);
            using var body = new MemoryStream(html, writable: false);
            var page = await new AngleSharp.Html.Parser.HtmlParser().ParseDocumentAsync(body, token).ConfigureAwait(false);
            if (OpenWebRxPage.Read(page, receiver.Address, receiver.Local) == null)
                throw new InvalidDataException("This address did not return an OpenWebRX receiver page.");
        }

        string origin = receiver.Address.GetLeftPart(UriPartial.Authority);
        var endpoint = new UriBuilder(new Uri(receiver.Address, "ws/"))
        {
            Scheme = receiver.Address.Scheme == "https" ? "wss" : "ws",
            Port = receiver.Address.Port
        }.Uri;
        var transport = await FmdxConnection.UpgradeAsync(
            receiver.Local ? PublicNetwork.CreateLocalClient(receiver.Address) : PublicNetwork.CreateClient(),
            endpoint, origin, token, allowPlaintext: true, local: receiver.Local).ConfigureAwait(false);
        var audio = new OpenWebRxAudio(transport)
        {
            receiverKey = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                Encoding.UTF8.GetBytes(receiver.Address.GetLeftPart(UriPartial.Path))))
        };
        try
        {
            await audio.SendAsync("SERVER DE CLIENT client=StreamSift type=receiver", token).ConfigureAwait(false);
            await audio.SendAsync(FormattableString.Invariant(
                $$$"""{"type":"connectionproperties","params":{"output_rate":{{{Rate}}},"hd_output_rate":{{{Rate}}}}}"""),
                token).ConfigureAwait(false);
            while (!audio.greeted || audio.center == 0 || audio.span == 0 || audio.compression == null)
                if (!await audio.ReceiveAsync(token).ConfigureAwait(false))
                    throw new EndOfStreamException("The OpenWebRX receiver closed before sending its configuration.");

            var (startHz, initial) = audio.ProfileDefault();
            var start = startHz / 1000000m;
            if (TuningMemory.Read(audio.Band, audio.SupportedModes) is { } dial)
            {
                var (_, left, right) = Passband(dial.Mode);
                var delta = dial.Frequency * 1000000m - audio.center;
                if (delta + left >= -audio.span / 2 && delta + right <= audio.span / 2)
                    (start, initial) = dial;
            }
            int threshold = LastSquelch.Read(audio.BandKey);
            audio.Controls.Applied(new(SquelchDbm: threshold));
            await audio.ApplyAsync(start, initial, null, token, remember: false).ConfigureAwait(false);
            await audio.SendAsync("""{"type":"dspcontrol","action":"start"}""", token).ConfigureAwait(false);
            audio.started = true;
            if (!await audio.NextPcmAsync(token).ConfigureAwait(false)) throw new EndOfStreamException();
            byte[] header = KiwiFlac.StreamInfo(Rate);
            header.CopyTo(audio.encoded, 0);
            audio.frameLength = header.Length;
            if (threshold == ReceiverListeningOptions.OpenSquelch) LastSquelch.Clear();
            return audio;
        }
        catch { audio.Dispose(); throw; }
    }

    public Task TuneAsync(decimal target, KiwiMode selectedMode, CancellationToken token) =>
        ApplyAsync(target, selectedMode, null, token);

    internal Task SetBandwidthAsync(bool narrow, CancellationToken token) =>
        ApplyAsync(null, null, current => current with { NarrowFilter = narrow }, token);

    internal Task ConfigureListeningAsync(int squelch, string? decoder, int tone, CancellationToken token) =>
        ApplyAsync(null, null, current => current with { SquelchDbm = squelch, Decoder = decoder, ToneHz = tone }, token);

    private (int Hertz, KiwiMode Mode) ProfileDefault()
    {
        var selected = configuredMode == KiwiMode.WFM && span < 160000 ? KiwiMode.NFM : configuredMode;
        var (_, low, high) = Passband(selected);
        // Some receivers send an offset from a previous band. Both the dial and the sideband must fit.
        int lower = Math.Max(-center, -span / 2 - Math.Min(0, low));
        int upper = span / 2 - Math.Max(0, high);
        int offset = configuredOffset >= lower && configuredOffset <= upper ? configuredOffset : 0;
        return (center + offset, selected);
    }

    internal async Task SelectProfileAsync(string id, CancellationToken token)
    {
        if (!Controls.Profiles.Any(profile => profile.Id == id))
            throw new InvalidDataException("That profile is no longer available.");
        if (Controls.ActiveProfile == id) return;
        var request = new ProfileChange(id, new(TaskCreationOptions.RunContinuationsAsynchronously));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        await sends.WaitAsync(timeout.Token).ConfigureAwait(false);
        try
        {
            if (pendingProfile != null) throw new InvalidDataException("A profile change is in progress.");
            pendingProfile = request;
            string command = $$$"""{"type":"selectprofile","params":{"profile":"{{{JsonEncodedText.Encode(id)}}}"}}""";
            await SendAsync(command, timeout.Token).ConfigureAwait(false);
            await request.Confirmation.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        finally
        {
            if (pendingProfile == request) pendingProfile = null;
            sends.Release();
        }
        LastSquelch.Clear();
        await ApplyAsync(Frequency, Mode, null, timeout.Token, remember: false).ConfigureAwait(false);
    }

    private async Task ApplyAsync(decimal? target, KiwiMode? selectedMode,
        Func<ReceiverListeningOptions, ReceiverListeningOptions>? change,
        CancellationToken token, bool remember = true)
    {
        await sends.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var current = Controls.Options;
            var options = change?.Invoke(current) ?? current;
            KiwiMode nextMode = selectedMode ?? Mode;
            if (!SupportedModes.Contains(nextMode))
                throw new InvalidDataException("This receiver does not offer the selected audio mode.");
            decimal hz = (target ?? Frequency) * 1000000m;
            if (!Band.Contains(hz / 1000000m) || hz != decimal.Truncate(hz))
                throw new InvalidDataException($"Enter a frequency from {Band}.");
            if (options.SquelchDbm is < ReceiverListeningOptions.OpenSquelch or > 0 ||
                options.ToneHz is < ReceiverListeningOptions.MinimumToneHz or > ReceiverListeningOptions.MaximumToneHz)
                throw new InvalidDataException("The tuning options are outside their supported range.");

            if (options.Decoder is { } key)
            {
                var decoder = Controls.Decoders.FirstOrDefault(item => item.Key == key);
                if (decoder == null || !decoder.Supports(nextMode))
                {
                    if (change != null) throw new InvalidDataException("Choose a supported sideband audio mode for this decoder.");
                    options = options with { Decoder = null };
                }
            }
            var (name, low, high) = Passband(nextMode);
            bool drm = nextMode == KiwiMode.DRM;
            if (drm && change != null)
                throw new InvalidDataException("DRM decoding uses its full bandwidth and does not use squelch.");
            if (!drm && options.NarrowFilter && options.Decoder == null)
            {
                int margin = (high - low) / 8;
                low += margin;
                high -= margin;
            }
            int offset = (int)hz - center;
            if (offset + low < -span / 2 || offset + high > span / 2)
                throw new InvalidDataException("This frequency and mode extend past the receiver’s active band.");

            // Only the receiver's advertised, recognised decoder IDs reach this command.
            string secondary = options.Decoder is { } id ? $"\"{id}\"" : "false";
            int squelch = drm ? ReceiverListeningOptions.OpenSquelch : options.SquelchDbm;
            string command = FormattableString.Invariant(
                $$$"""{"type":"dspcontrol","params":{"mod":"{{{name}}}","offset_freq":{{{offset}}},"low_cut":{{{low}}},"high_cut":{{{high}}},"squelch_level":{{{squelch}}},"secondary_mod":{{{secondary}}},"secondary_offset_freq":{{{options.ToneHz}}}}}""");
            await SendAsync(command, token).ConfigureAwait(false);
            if (remember && target.HasValue) TuningMemory.Save(target.Value, nextMode);
            frequency = (int)hz;
            mode = nextMode;
            Controls.Applied(options);
            if (remember && change != null) LastSquelch.Save(BandKey, options.SquelchDbm);
        }
        finally { sends.Release(); }
    }

    private static (string Mode, int Low, int High) Passband(KiwiMode selectedMode) =>
        selectedMode switch
        {
            KiwiMode.LSB => ("lsb", -2700, -300),
            KiwiMode.USB => ("usb", 300, 2700),
            KiwiMode.CW => ("cw", 350, 950),
            KiwiMode.NFM => ("nfm", -4000, 4000),
            KiwiMode.WFM => ("wfm", -75000, 75000),
            KiwiMode.DRM => ("drm", -DrmHalfBandwidthHz, DrmHalfBandwidthHz),
            _ => ("am", -4000, 4000)
        };

    private ValueTask SendAsync(string text, CancellationToken token) =>
        connection.Socket.SendAsync(Encoding.UTF8.GetBytes(text).AsMemory(), WebSocketMessageType.Text, true, token);

    private async Task<bool> ReceiveAsync(CancellationToken token)
    {
        ValueWebSocketReceiveResult received;
        int used = 0;
        do
        {
            if (used == message.Length) throw new InvalidDataException("The OpenWebRX message was too large.");
            received = await connection.Socket.ReceiveAsync(message.AsMemory(used), token).ConfigureAwait(false);
            if (received.MessageType == WebSocketMessageType.Close) return false;
            used += received.Count;
        } while (!received.EndOfMessage);
        if (received.MessageType == WebSocketMessageType.Text)
        {
            try
            {
                ReadText(message.AsMemory(0, used));
            }
            catch (JsonException error) { throw new InvalidDataException("The receiver sent an invalid configuration.", error); }
        }
        else if (started && used > 1 && message[0] is 0x02 or 0x04)
            Decode(used - 1);
        return true;
    }

    private void Decode(int bytes)
    {
        if (bytes > MaximumAudioBytes) throw new InvalidDataException("The OpenWebRX audio packet was too large.");
        position = 0;
        if (compression == "adpcm")
            available = (message[0] == 0x02 ? normalAudio : hdAudio).Decode(message.AsSpan(1, bytes), pcm);
        else
        {
            if ((bytes & 1) != 0) throw new InvalidDataException("The OpenWebRX PCM packet was incomplete.");
            for (int i = 0; i < bytes; i += 2)
            {
                pcm[i] = message[i + 2];
                pcm[i + 1] = message[i + 1];
            }
            available = bytes;
        }
    }

    private void ReadText(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Span.StartsWith("CLIENT DE SERVER"u8))
        {
            greeted = true;
            return;
        }
        if (bytes.Length == 0 || bytes.Span[0] != (byte)'{') return;
        using var json = JsonDocument.Parse(bytes);
        var root = json.RootElement;
        string? type = String(root, "type");
        if (type == "demodulator_error" && Controls.DecoderFailed()) return;
        if (type is "backoff" or "password" or "login" or "sdr_error" or "demodulator_error")
            throw new InvalidDataException("This OpenWebRX receiver is unavailable for guest playback.");
        if (root.TryGetProperty("value", out var value)) Controls.Observe(type, value);
        if (type != "config" || !root.TryGetProperty("value", out var data) || data.ValueKind != JsonValueKind.Object) return;
        int nextCenter = Number(data, "center_freq");
        int nextSpan = Number(data, "samp_rate");
        if (nextCenter is > 0 and <= int.MaxValue - 15_000_000)
        {
            if (started && pendingProfile == null && nextCenter != center) throw new InvalidDataException("The receiver switched bands. Open it again to listen.");
            center = nextCenter;
        }
        if (nextSpan is >= 8000 and <= 30_000_000)
        {
            if (started && pendingProfile == null && nextSpan != span) throw new InvalidDataException("The receiver switched bands. Open it again to listen.");
            span = nextSpan;
        }
        if (String(data, "audio_compression") is { } codec)
        {
            if (codec is not ("none" or "adpcm") || started && codec != compression)
                throw new InvalidDataException("This OpenWebRX audio format is unsupported.");
            compression = codec;
        }
        if (!started || pendingProfile != null)
        {
            if (data.TryGetProperty("start_offset_freq", out _)) configuredOffset = Number(data, "start_offset_freq");
            if (String(data, "start_mod") is { } demodulator && Enum.TryParse(demodulator, ignoreCase: true, out KiwiMode parsed) &&
                Modes.Contains(parsed)) configuredMode = parsed;
        }

        if (nextCenter is > 0 and <= int.MaxValue - 15_000_000 && nextSpan is >= 8000 and <= 30_000_000 &&
            String(data, "sdr_id") != null && String(data, "profile_id") != null &&
            pendingProfile is { } request && Controls.ActiveProfile == request.Id &&
            !request.Confirmation.Task.IsCompleted)
        {
            // Only apply the new dial after the receiver confirms the requested profile.
            var (startHz, selected) = ProfileDefault();
            frequency = startHz;
            mode = selected;
            Controls.Applied(new());
            request.Confirmation.TrySetResult(true);
        }

        static int Number(JsonElement item, string key) =>
            item.TryGetProperty(key, out var property) && property.ValueKind == JsonValueKind.Number &&
            property.TryGetInt32(out int number) ? number : 0;
        static string? String(JsonElement item, string key) =>
            item.TryGetProperty(key, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;
    }

    private async Task<bool> NextPcmAsync(CancellationToken token)
    {
        if (position < available) return true;
        long start = Environment.TickCount64;
        while (position >= available)
        {
            if (!await ReceiveAsync(token).ConfigureAwait(false)) return false;
            // Some servers stop sending audio under squelch. Only bridge silence
            // while other receiver messages still arrive, never a dead socket.
            long gap = Environment.TickCount64 - start;
            if (position >= available && gap >= 100 && mode != KiwiMode.DRM &&
                Controls.Options.SquelchDbm > ReceiverListeningOptions.OpenSquelch)
            {
                position = 0;
                available = (int)Math.Min(gap, 200) * (Rate / 1000) * sizeof(short);
                pcm.AsSpan(0, available).Clear();
            }
        }
        return true;
    }

    protected override async ValueTask<int> ReadAudioAsync(Memory<byte> buffer, CancellationToken token)
    {
        if (framePosition == frameLength)
        {
            int written = 0;
            while (written < block.Length)
            {
                if (!await NextPcmAsync(token).ConfigureAwait(false)) return 0;
                int count = Math.Min(block.Length - written, available - position);
                pcm.AsMemory(position, count).CopyTo(block.AsMemory(written));
                position += count;
                written += count;
            }
            framePosition = 0;
            frameLength = flac.WriteFrame(block, encoded);
        }
        int bytes = Math.Min(buffer.Length, frameLength - framePosition);
        encoded.AsMemory(framePosition, bytes).CopyTo(buffer);
        framePosition += bytes;
        return bytes;
    }

    public async ValueTask<int> ReadSamplesAsync(float[] output, byte[] workspace, CancellationToken token)
    {
        int count = 0;
        while (count < output.Length)
        {
            if (!await NextPcmAsync(token).ConfigureAwait(false)) break;
            int samples = Math.Min(output.Length - count, (available - position) / sizeof(short));
            for (int i = 0; i < samples; i++, position += sizeof(short))
                output[count++] = BinaryPrimitives.ReadInt16BigEndian(pcm.AsSpan(position)) / 32768f;
        }
        return count;
    }

    public override void Dispose() => connection.Dispose();
}

// Resume a single listening session. Do not build a history of receiver addresses.
internal static class LastSquelch
{
    private static string FilePath => Path.Combine(TuningMemory.Folder, "LastSquelch");

    internal static int Read(string band)
    {
        try
        {
            if (File.Exists(FilePath) && new FileInfo(FilePath).Length <= 128 &&
                File.ReadAllText(FilePath).Split(' ') is [var key, var text] && key == band &&
                int.TryParse(text, out int value) && value is > ReceiverListeningOptions.OpenSquelch and <= 0)
                return value;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return ReceiverListeningOptions.OpenSquelch;
    }

    internal static void Clear()
    {
        try { if (File.Exists(FilePath)) File.Delete(FilePath); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    internal static void Save(string band, int value)
    {
        if (value == ReceiverListeningOptions.OpenSquelch) { Clear(); return; }
        var temp = FilePath + "." + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(TuningMemory.Folder);
            File.WriteAllText(temp, FormattableString.Invariant($"{band} {value}"));
            File.Move(temp, FilePath, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
