using System.Globalization;
using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Text;

namespace StreamSift;

internal enum KiwiMode { AM, LSB, USB, CW, NFM, WFM, AMN, AMW, SAM, SAL, SAU, SAS, QAM, LSN, USN, CWN, NBFM, NNFM, DRM }

internal interface ISessionReceiverTuning
{
    KiwiBand Band { get; }
    decimal Frequency { get; }
    KiwiMode Mode { get; }
    IReadOnlyList<KiwiMode> SupportedModes { get; }
    int? SignalDbm { get; }
    decimal AutomaticStepKHz(decimal frequency, KiwiMode mode) => 1;
    Task TuneAsync(decimal frequency, KiwiMode mode, CancellationToken token);
}

internal sealed record KiwiPassband(int LowHz, int HighHz)
{
    internal const int MaximumCutoffHz = 6000;
    internal static readonly string[] PresetNames = ["Mode default", "Wide AM (±5 kHz)", "Medium AM (±4 kHz)", "Narrow AM (±2 kHz)"];
    private static readonly int[] AmCutoffHz = [5000, 4000, 2000];

    internal static bool SupportsAmPresets(KiwiMode mode) =>
        mode is KiwiMode.AM or KiwiMode.AMN or KiwiMode.AMW or KiwiMode.SAM or KiwiMode.SAS or KiwiMode.QAM;

    internal static KiwiPassband? Preset(int index) => index == 0 ? null :
        new(-AmCutoffHz[index - 1], AmCutoffHz[index - 1]);

    internal bool IsValid(int limit) => LowHz >= -limit && HighHz <= limit && LowHz < HighHz;

    internal static bool TryParse(string? low, string? high, int limit, out KiwiPassband passband)
    {
        passband = null!;
        if (!int.TryParse(low, NumberStyles.Integer, CultureInfo.InvariantCulture, out int lower) ||
            !int.TryParse(high, NumberStyles.Integer, CultureInfo.InvariantCulture, out int upper)) return false;
        passband = new(lower, upper);
        return passband.IsValid(limit);
    }

    internal static string RangeHelp(int limit) =>
        $"Enter whole hertz from minus {limit} to {limit}. The lower cutoff must be below the upper cutoff.";
}

internal sealed class KiwiAudio(FmdxConnection connection, KiwiBand band, Uri receiverAddress) : ReceiverAudioStream, ISessionReceiverTuning, IReceiverPcm
{
    internal static readonly IReadOnlyList<KiwiMode> Modes = [
        KiwiMode.AM, KiwiMode.AMN, KiwiMode.AMW, KiwiMode.SAM, KiwiMode.SAL, KiwiMode.SAU,
        KiwiMode.SAS, KiwiMode.QAM, KiwiMode.LSB, KiwiMode.LSN, KiwiMode.USB, KiwiMode.USN,
        KiwiMode.CW, KiwiMode.CWN, KiwiMode.NBFM, KiwiMode.NNFM
    ];
    private const int SoundHeaderBytes = 10, StereoTimestampBytes = 10, MaximumMessageBytes = 64 * 1024;
    private const int SignalOffset = 8, SignalBias = 127;
    private const int StereoChannels = 2;
    private const byte StereoSound = 0x08, CompressedSound = 0x10;
    private const byte LittleEndianSound = 0x80;
    private sealed record RememberedTuning(Uri Receiver, decimal Frequency, KiwiMode Mode, bool Narrow, KiwiPassband? Passband);
    private static RememberedTuning? lastTuning;
    private readonly SemaphoreSlim sends = new(1);
    private readonly byte[] frame = new byte[MaximumMessageBytes];
    private readonly byte[] decoded = new byte[MaximumMessageBytes * StereoChannels];
    private readonly KiwiFlac flac = new(StereoChannels);
    private readonly byte[] pcm = new byte[KiwiFlac.BlockBytes * StereoChannels];
    private readonly byte[] encoded = new byte[KiwiFlac.MaximumStereoFrameBytes];
    private int position, end, encodedPosition, encodedEnd, sampleRate;
    private UberAudio? uber;
    private bool phantom;
    private static readonly KiwiMode[] PhantomModes = [KiwiMode.AM, KiwiMode.LSB, KiwiMode.USB, KiwiMode.CW, KiwiMode.NBFM];
    private IReadOnlyList<KiwiMode> SessionModes => uber != null ? UberAudio.Modes : phantom ? PhantomModes : Modes;
    private bool authenticated, configured;
    private long nextKeepAlive;
    private volatile int frequencyHz = (int)(band.Start * 1000000m);
    private volatile KiwiMode mode;
    private volatile int signalDbm = int.MinValue;
    private volatile KiwiPassband? customPassband;
    private volatile KiwiStepPlan stepPlan = KiwiStepPlan.Default;
    internal bool NarrowBandwidth { get; private set; }
    internal int CutoffLimitHz => Math.Min(KiwiPassband.MaximumCutoffHz, sampleRate / 2);
    internal KiwiPassband Passband => customPassband ?? CurrentModeFilter(NarrowBandwidth);
    internal KiwiPassband DefaultPassband => CurrentModeFilter(false);

    private KiwiPassband CurrentModeFilter(bool narrow)
    {
        var (_, low, high) = ModeFilter(Mode, narrow);
        return new(Math.Clamp(low, -CutoffLimitHz, CutoffLimitHz), Math.Clamp(high, -CutoffLimitHz, CutoffLimitHz));
    }

    internal string[] AmPresets()
    {
        if (!KiwiPassband.SupportsAmPresets(Mode)) return [KiwiPassband.PresetNames[0]];
        return CutoffLimitHz >= 5000 ? KiwiPassband.PresetNames : [KiwiPassband.PresetNames[0]];
    }
    internal decimal Frequency => frequencyHz / 1000000m;
    internal KiwiBand Band => band;
    internal KiwiMode Mode => mode;
    KiwiBand ISessionReceiverTuning.Band => Band;
    decimal ISessionReceiverTuning.Frequency => Frequency;
    KiwiMode ISessionReceiverTuning.Mode => Mode;
    IReadOnlyList<KiwiMode> ISessionReceiverTuning.SupportedModes => SessionModes;
    decimal ISessionReceiverTuning.AutomaticStepKHz(decimal frequency, KiwiMode mode) => stepPlan.StepFor(frequency, mode);
    public int? SignalDbm => signalDbm == int.MinValue ? null : signalDbm;
    Task ISessionReceiverTuning.TuneAsync(decimal frequency, KiwiMode selectedMode, CancellationToken token) =>
        TuneAsync(frequency, selectedMode, token);
    protected override int PrerollBytes => KiwiFlac.BlockBytes * StereoChannels;

    internal static async Task<ReceiverAudioStream> OpenAsync(FmdxReceiver receiver, CancellationToken token)
    {
        if (receiver.Kiwi == null || (receiver.Local
                ? receiver.Network is not (null or SdrDirectory.Web888) ||
                  !LocalMedia.TryInput(receiver.Address.AbsoluteUri, out var address) ||
                  address.AbsolutePath != "/" || address.Query.Length != 0
                : !KiwiCatalogue.TryAddress(receiver.Address.AbsoluteUri, out address)))
            throw new InvalidDataException("This is not a valid KiwiSDR address.");
        HttpClient ReceiverClient() => receiver.Local ? PublicNetwork.CreateLocalClient(receiver.Address) : PublicNetwork.CreateClient();
        using var client = ReceiverClient();
        bool isUber = receiver.Network == SdrDirectory.Uber, isPhantom = receiver.Network == SdrDirectory.Phantom;
        bool isWeb888 = receiver.Network == SdrDirectory.Web888;
        if (isWeb888 && !receiver.Local && !(await SdrDirectory.Web888Directory.GetAsync(client, token).ConfigureAwait(false))
            .Any(entry => entry.Address == address))
            throw new InvalidDataException("This Web-888 is no longer publicly listed.");
        KiwiBand currentBand;
        Uri target;
        if (isUber || isPhantom)
        {
            // A synced favourite is not authority to send guest requests to an arbitrary host.
            var directory = isUber ? SdrDirectory.UberDirectory : SdrDirectory.PhantomDirectory;
            var entries = await directory.GetAsync(client, token).ConfigureAwait(false);
            currentBand = entries.FirstOrDefault(row => row.Address == address && row.Network == receiver.Network)?.Kiwi ??
                throw new InvalidDataException("This receiver is no longer listed for public listening.");
            if (isUber)
            {
                var (frequency, mode) = TuningMemory.Read(currentBand, UberAudio.Modes) ?? (currentBand.Start, KiwiMode.AM);
                target = await UberAudio.RequestListeningAsync(client, address, frequency, mode, token).ConfigureAwait(false);
            }
            else
            {
                var statusUrl = new Uri(address, "status");
                using var statusReply = await RequestAsync(statusUrl).ConfigureAwait(false);
                HttpResponseMessage bridge = statusReply;
                if (TryStatusRedirect(statusUrl, statusReply.Headers.Location, (int)statusReply.StatusCode, out var secure))
                {
                    address = new Uri(secure, "/");
                    bridge = await RequestAsync(secure).ConfigureAwait(false);
                }
                using (bridge)
                {
                    var bytes = await FmdxCatalogue.ReadDocumentAsync(bridge, "text/html", token).ConfigureAwait(false);
                    if (!Encoding.UTF8.GetString(bytes).Contains("Kiwi bridge OK", StringComparison.Ordinal))
                        throw new InvalidDataException("This PhantomSDR does not offer a Kiwi bridge.");
                }
                target = new Uri(address, $"kiwi/{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}/SND");
            }
        }
        else
        {
            var statusAddress = new Uri(address, "status");
            using var response = await RequestAsync(statusAddress).ConfigureAwait(false);
            byte[] status;
            if (!receiver.Local && TryStatusRedirect(statusAddress, response.Headers.Location, (int)response.StatusCode, out var redirected))
            {
                using var follow = await RequestAsync(redirected).ConfigureAwait(false);
                status = await FmdxCatalogue.ReadDocumentAsync(follow, "text/plain", token).ConfigureAwait(false);
                address = new Uri(redirected, "/");
            }
            else status = await FmdxCatalogue.ReadDocumentAsync(response, "text/plain", token).ConfigureAwait(false);
            currentBand = ReadStatus(Encoding.UTF8.GetString(status), isWeb888);
            target = new Uri(address, $"{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}/SND");
        }
        var socket = new UriBuilder(target)
        {
            Scheme = address.Scheme == "https" ? "wss" : "ws", Port = address.Port
        }.Uri;
        var transport = await FmdxConnection.UpgradeAsync(ReceiverClient(), socket, null, token,
            allowPlaintext: address.Scheme == "http", local: receiver.Local).ConfigureAwait(false);
        var audio = new KiwiAudio(transport, currentBand, receiver.Address);
        try
        {
            if (isUber)
            {
                audio.uber = new UberAudio();
                audio.sampleRate = UberAudio.Rate;
                await audio.BeginTuningAsync(token).ConfigureAwait(false);
            }
            else
            {
                audio.phantom = isPhantom;
                await audio.SendAsync("SET auth t=kiwi p=#", token).ConfigureAwait(false);
                await audio.SendAsync("SET ident_user=StreamSift", token).ConfigureAwait(false);
                await audio.SendAsync("SET compression=0", token).ConfigureAwait(false);
            }
            if (!await audio.NextAudioAsync(token).ConfigureAwait(false)) throw new EndOfStreamException();
            var header = KiwiFlac.StreamInfo(audio.sampleRate, StereoChannels);
            header.CopyTo(audio.encoded, 0);
            audio.encodedEnd = header.Length;
            LastSquelch.Clear();
            return audio;
        }
        catch { audio.Dispose(); throw; }

        async Task<HttpResponseMessage> RequestAsync(Uri target)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, target);
            request.Headers.UserAgent.ParseAdd("StreamSift");
            return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        }
    }

    internal static bool TryStatusRedirect(Uri original, Uri? location, int status, out Uri target)
    {
        target = null!;
        return status is 301 or 302 or 307 or 308 && location != null &&
            PublicNetwork.TryUrl(location.OriginalString, original, out target) && target.IdnHost == original.IdnHost &&
            target.AbsolutePath == "/status" && target.Query.Length == 0 &&
            (target.Scheme == original.Scheme && (target.Port == original.Port || target.Port == 8073) ||
             original.Scheme == "http" && target.Scheme == "https" && target.Port == 443);
    }

    internal static KiwiBand ReadStatus(string text, bool web888 = false)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in text.Split('\n'))
        {
            int equals = line.IndexOf('=');
            if (equals > 0) fields.TryAdd(line[..equals], line[(equals + 1)..].Trim());
        }
        // Web-888 publishes the external channel capacity as tdoa_ch on older firmware.
        var channelKey = web888 && !fields.ContainsKey("ext_api") &&
            fields.GetValueOrDefault("sw_version")?.StartsWith("Web888_", StringComparison.Ordinal) == true
            ? "tdoa_ch" : "ext_api";
        if (fields.GetValueOrDefault("status") != "active" || fields.GetValueOrDefault("offline") != "no" ||
            !int.TryParse(fields.GetValueOrDefault(channelKey), out int api) || api <= 0)
            throw new InvalidDataException("This KiwiSDR does not currently offer public app playback.");
        if (int.TryParse(fields.GetValueOrDefault("users"), out int users) &&
            int.TryParse(fields.GetValueOrDefault("users_max"), out int available) && users >= available)
            throw new InvalidDataException("This KiwiSDR is full. Try another receiver.");
        if (!decimal.TryParse(fields.GetValueOrDefault("freq_offset", "0"), NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out decimal offset) ||
            fields.GetValueOrDefault("bands")?.Split('-') is not [var lo, var hi] ||
            !int.TryParse(lo, out int low) || !int.TryParse(hi, out int high) || KiwiBand.FromHertz(low, high, offset) is not { } range)
            throw new InvalidDataException("This KiwiSDR's frequency range is unsupported.");
        return range;
    }

    private static (string Name, int Low, int High) ModeFilter(KiwiMode mode, bool narrowBandwidth)
    {
        var (name, low, high) = mode switch
        {
            KiwiMode.AM => ("am", -3500, 3500),
            KiwiMode.AMN => ("amn", -2500, 2500),
            KiwiMode.AMW => ("amw", -6000, 6000),
            KiwiMode.SAM => ("sam", -4900, 4900),
            KiwiMode.SAL => ("sal", -4900, 0),
            KiwiMode.SAU => ("sau", 0, 4900),
            KiwiMode.SAS => ("sas", -4900, 4900),
            KiwiMode.QAM => ("qam", -4900, 4900),
            KiwiMode.LSB => ("lsb", -2700, -300),
            KiwiMode.LSN => ("lsn", -2400, -300),
            KiwiMode.USB => ("usb", 300, 2700),
            KiwiMode.USN => ("usn", 300, 2400),
            KiwiMode.CW => ("cw", 400, 1000),
            KiwiMode.CWN => ("cwn", 470, 530),
            KiwiMode.NBFM => ("nbfm", -6000, 6000),
            KiwiMode.NNFM => ("nnfm", -3000, 3000),
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };
        if (narrowBandwidth)
        {
            int margin = (high - low) / 8;
            low += margin;
            high -= margin;
        }
        return (name, low, high);
    }

    internal static string TuneCommand(decimal mhz, KiwiMode mode, bool narrowBandwidth = false, KiwiPassband? passband = null)
    {
        var (name, low, high) = ModeFilter(mode, narrowBandwidth);
        return FormattableString.Invariant($"SET mod={name} low_cut={passband?.LowHz ?? low} high_cut={passband?.HighHz ?? high} freq={mhz * 1000:0.000}");
    }

    internal Task TuneAsync(decimal mhz, KiwiMode selectedMode, CancellationToken token) =>
        SendTuningAsync(mhz, selectedMode, null, token);

    internal Task SetBandwidthAsync(bool narrow, CancellationToken token) =>
        SendTuningAsync(null, null, narrow, token);

    internal Task SetPassbandAsync(KiwiPassband? passband, CancellationToken token) =>
        SendTuningAsync(null, null, false, token, passband);

    private async Task SendTuningAsync(decimal? frequency, KiwiMode? selectedMode, bool? narrow, CancellationToken token,
        KiwiPassband? passband = null, bool remember = true)
    {
        await sends.WaitAsync(token).ConfigureAwait(false);
        try
        {
            decimal mhz = frequency ?? Frequency;
            KiwiMode nextMode = selectedMode ?? Mode;
            bool reset = narrow.HasValue || nextMode != Mode;
            bool useNarrow = narrow ?? (!reset && NarrowBandwidth);
            KiwiPassband? nextPassband = reset ? passband : customPassband;
            if (nextPassband is { } range && !range.IsValid(CutoffLimitHz))
                throw new InvalidDataException(KiwiPassband.RangeHelp(CutoffLimitHz));
            if (!band.Contains(mhz) || decimal.Round(mhz, 6) != mhz)
                throw new InvalidDataException($"Enter a frequency from {band}.");
            // The receiver expects baseband kHz. The tuner and reconnect state use the dial frequency.
            if (!SessionModes.Contains(nextMode)) throw new InvalidDataException("Unsupported receiver mode.");
            string command;
            if (uber != null)
            {
                var (_, low, high) = ModeFilter(nextMode, useNarrow);
                command = UberAudio.Tune(mhz, nextMode, nextPassband?.LowHz ?? low, nextPassband?.HighHz ?? high);
            }
            else command = TuneCommand(band.BasebandMHz(mhz), nextMode, useNarrow, nextPassband);
            await WriteAsync(command, token).ConfigureAwait(false);
            frequencyHz = (int)(mhz * 1000000m);
            mode = nextMode;
            NarrowBandwidth = useNarrow;
            customPassband = nextPassband;
            if (remember)
            {
                Volatile.Write(ref lastTuning, new(receiverAddress, mhz, nextMode, useNarrow, nextPassband));
                if (frequency.HasValue || selectedMode.HasValue) TuningMemory.Save(mhz, nextMode);
            }
        }
        finally { sends.Release(); }
    }

    int IReceiverPcm.Rate => sampleRate;
    int IReceiverPcm.Channels => StereoChannels;

    public async ValueTask<int> ReadPcmAsync(Memory<byte> target, CancellationToken token)
    {
        int filled = 0;
        while (filled < target.Length)
        {
            if (position == end && !await NextAudioAsync(token).ConfigureAwait(false)) return 0;
            int count = Math.Min(target.Length - filled, end - position);
            decoded.AsMemory(position, count).CopyTo(target.Slice(filled));
            filled += count;
            position += count;
        }
        return target.Length;
    }

    protected override async ValueTask<int> ReadAudioAsync(Memory<byte> output, CancellationToken token)
    {
        if (encodedPosition == encodedEnd)
        {
            if (await ReadPcmAsync(pcm, token).ConfigureAwait(false) == 0) return 0;
            encodedEnd = flac.WriteFrame(pcm, encoded);
            encodedPosition = 0;
        }
        int bytes = Math.Min(output.Length, encodedEnd - encodedPosition);
        encoded.AsMemory(encodedPosition, bytes).CopyTo(output);
        encodedPosition += bytes;
        return bytes;
    }

    private async Task<bool> NextAudioAsync(CancellationToken token)
    {
        while (true)
        {
            if (configured && Environment.TickCount64 >= nextKeepAlive)
            {
                await SendAsync(uber == null ? "SET keepalive" : "{\"type\":\"ping\"}", token).ConfigureAwait(false);
                nextKeepAlive = Environment.TickCount64 + 4000;
            }
            int length = 0;
            ValueWebSocketReceiveResult reply;
            do
            {
                if (length == frame.Length) throw new InvalidDataException("KiwiSDR sent an oversized message.");
                reply = await connection.Socket.ReceiveAsync(frame.AsMemory(length), token).ConfigureAwait(false);
                if (reply.MessageType == WebSocketMessageType.Close) return false;
                length += reply.Count;
            } while (!reply.EndOfMessage);
            if (uber != null)
            {
                if (reply.MessageType != WebSocketMessageType.Binary) continue;
                end = uber.Decode(frame.AsSpan(0, length), decoded);
                position = 0;
                return true;
            }
            if (length >= 4 && frame.AsSpan(0, 3).SequenceEqual("MSG"u8))
                await ApplyMessageAsync(Encoding.UTF8.GetString(frame, 4, length - 4), token).ConfigureAwait(false);
            if (!configured) continue;
            int size = DecodeSound(frame.AsSpan(0, length), decoded, out int dbm);
            if (size == 0) continue;
            signalDbm = dbm;
            position = 0;
            end = size;
            return true;
        }
    }

    internal static int DecodeSound(ReadOnlySpan<byte> message, Span<byte> output, out int dbm)
    {
        dbm = 0;
        if (message.Length <= SoundHeaderBytes || !message[..3].SequenceEqual("SND"u8) ||
            (message[3] & CompressedSound) != 0) return 0;

        bool stereo = (message[3] & StereoSound) != 0;
        int header = stereo ? SoundHeaderBytes + StereoTimestampBytes : SoundHeaderBytes;
        int sampleBytes = (stereo ? StereoChannels : 1) * sizeof(short);
        if (message.Length <= header || (message.Length - header) % sampleBytes != 0) return 0;

        var source = message[header..];
        int frames = source.Length / sampleBytes;
        int size = frames * StereoChannels * sizeof(short);
        if (size > output.Length) return 0;
        dbm = (int)Math.Round(BinaryPrimitives.ReadUInt16BigEndian(message[SignalOffset..]) / 10d - SignalBias);
        bool littleEndian = (message[3] & LittleEndianSound) != 0;
        // Keep two channels for the entire connection, so changing modes never restarts the player.
        for (int i = 0; i < frames; i++)
        {
            int input = i * sampleBytes;
            int target = i * StereoChannels * sizeof(short);
            short left = ReadSample(source[input..], littleEndian);
            short right = stereo ? ReadSample(source[(input + sizeof(short))..], littleEndian) : left;
            BinaryPrimitives.WriteInt16BigEndian(output[target..], left);
            BinaryPrimitives.WriteInt16BigEndian(output[(target + sizeof(short))..], right);
        }
        return size;
    }

    private static short ReadSample(ReadOnlySpan<byte> sample, bool littleEndian) => littleEndian
        ? BinaryPrimitives.ReadInt16LittleEndian(sample)
        : BinaryPrimitives.ReadInt16BigEndian(sample);

    internal const string BusyMessage = "This receiver is busy or has reached its app connection limit. Try another receiver or try again later.";

    private async Task ApplyMessageAsync(string message, CancellationToken token)
    {
        foreach (var field in message.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (field.Split('=', 2) is not [var key, var value]) continue;
            if (key is "load_cfg" or "load_dxcfg") stepPlan = stepPlan.WithMessage(key, value);
            if (key == "too_busy") throw new InvalidDataException(BusyMessage);
            if (key is "down" or "redirect" or "inactivity_timeout" or "kiwi_tlimit" || key == "badp" && value != "0")
                throw new InvalidDataException("The KiwiSDR declined this listening session. Try another receiver.");
            if (key == "badp") authenticated = true;
            if (key == "audio_rate" && int.TryParse(value, out int rate) && rate is >= 8000 and <= 48000 && !configured)
            {
                sampleRate = rate;
                await SendAsync($"SET AR OK in={rate} out=48000", token).ConfigureAwait(false);
            }
        }
        // The PhantomSDR bridge sends audio_rate without Kiwi's separate badp acknowledgement.
        if (configured || (!authenticated && !phantom) || sampleRate == 0) return;
        await SendAsync("SET agc=1 hang=0 thresh=-100 slope=6 decay=1000 manGain=50", token).ConfigureAwait(false);
        await BeginTuningAsync(token).ConfigureAwait(false);
    }

    private async Task BeginTuningAsync(CancellationToken token)
    {
        var restore = TuningMemory.Read(band, SessionModes);
        var saved = Volatile.Read(ref lastTuning);
        if (saved != null && saved.Receiver == receiverAddress && restore == (saved.Frequency, saved.Mode))
        {
            var filter = saved.Passband is { } passband && passband.IsValid(CutoffLimitHz) ? passband : null;
            await SendTuningAsync(saved.Frequency, saved.Mode, saved.Narrow, token, filter, remember: false).ConfigureAwait(false);
        }
        else if (restore is { } dial)
            await SendTuningAsync(dial.Frequency, dial.Mode, false, token, remember: false).ConfigureAwait(false);
        else await SendTuningAsync(band.Start, KiwiMode.AM, false, token, remember: false).ConfigureAwait(false);
        configured = true;
    }

    private async Task SendAsync(string command, CancellationToken token)
    {
        await sends.WaitAsync(token).ConfigureAwait(false);
        try { await WriteAsync(command, token).ConfigureAwait(false); }
        finally { sends.Release(); }
    }

    private ValueTask WriteAsync(string command, CancellationToken token) =>
        connection.Socket.SendAsync(Encoding.ASCII.GetBytes(command).AsMemory(), WebSocketMessageType.Text, true, token);

    public override void Dispose()
    {
        connection.Dispose();
        uber?.Dispose();
    }
}

internal static class TuningMemory
{
    internal static string Folder { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StreamSift", "Tunings");

    // The first command on a new connection uses the last deliberate dial change.
    // Receiver URLs and receiver-specific filters never go into the shared preset.
    internal static (decimal Frequency, KiwiMode Mode)? Read(KiwiBand band, IReadOnlyList<KiwiMode> modes)
    {
        try
        {
            var path = Path.Combine(Folder, "LastDial");
            if (!File.Exists(path) || new FileInfo(path).Length > 64) return null;
            var parts = File.ReadAllText(path).Split(' ');
            if (parts.Length == 2 && int.TryParse(parts[0], out int hz) && hz > 0 &&
                band.Contains(hz / 1000000m) && Enum.TryParse<KiwiMode>(parts[1], out var mode))
            {
                if (mode == KiwiMode.NFM && modes.Contains(KiwiMode.NBFM)) mode = KiwiMode.NBFM;
                else if (mode == KiwiMode.NBFM && modes.Contains(KiwiMode.NFM)) mode = KiwiMode.NFM;
                if (modes.Contains(mode)) return (hz / 1000000m, mode);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return null;
    }

    internal static void Save(decimal mhz, KiwiMode mode)
    {
        var path = Path.Combine(Folder, "LastDial");
        var temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(temp, FormattableString.Invariant($"{mhz * 1000000:0} {mode}"));
            File.Move(temp, path, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temp); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
