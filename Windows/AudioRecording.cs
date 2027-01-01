using System.Diagnostics;
using System.Threading.Channels;
using IOPath = System.IO.Path;

namespace StreamSift;

internal readonly record struct RecordingWindow(DateTimeOffset Start, DateTimeOffset End)
{
    internal const string Help = "Start in local 24-hour time, or leave blank for now. End at a time such as 23:30 or after a number of minutes, such as 120. Earlier times roll over to tomorrow. Keep this item playing and the computer awake.";
    internal const string Invalid = "Use HH:mm for times or 1 to 1440 minutes for the duration. Start and end must differ.";

    internal static bool TryCreate(string start, string end, DateTimeOffset now, out RecordingWindow window)
    {
        window = default;
        var from = now;
        if (start.Trim().Length != 0 && !Next(start, now, true, out from)) return false;
        if (int.TryParse(end, out int minutes) && minutes is > 0 and <= 1440)
            window = new(from, from.AddMinutes(minutes));
        else if (Next(end, from, false, out var until)) window = new(from, until);
        else return false;
        return true;
    }

    private static bool Next(string text, DateTimeOffset origin, bool starting, out DateTimeOffset value)
    {
        value = origin;
        if (!TimeOnly.TryParseExact(text.Trim(), new[] { "H:mm", "HH:mm" },
            System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var clock)) return false;
        var local = origin.LocalDateTime;
        if (clock.Hour == local.Hour && clock.Minute == local.Minute) return starting;
        var candidate = local.Date.Add(clock.ToTimeSpan());
        if (candidate < local) candidate = candidate.AddDays(1);
        if (TimeZoneInfo.Local.IsInvalidTime(DateTime.SpecifyKind(candidate, DateTimeKind.Unspecified))) return false;
        value = new DateTimeOffset(candidate);
        return value > origin;
    }
}

internal sealed class AudioRecording : IDisposable
{
    internal static readonly int[] SilenceLevels = [0, -70, -60, -50, -40, -30];
    internal static readonly string[] SilenceChoices = ["Off", "−70 dBFS", "−60 dBFS", "−50 dBFS", "−40 dBFS", "−30 dBFS"];
    internal const string SilenceHelp = "Off records continuously. Try minus 60 dBFS with squelch. A level closer to zero cuts more sound, including quiet speech. Playback volume has no effect.";
    internal static readonly string[] Formats = ["WAV", "FLAC", "MP3", "Opus", "Auto"];
    internal static string DefaultFolder => IOPath.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Music", "StreamSift");
    internal static string? EncoderPath => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(IOPath.PathSeparator)
        .Concat(OperatingSystem.IsMacOS() ? new[] { "/opt/homebrew/bin", "/usr/local/bin" } : Array.Empty<string>())
        .Where(IOPath.IsPathFullyQualified)
        .Select(path => IOPath.Combine(path, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg")).FirstOrDefault(File.Exists);

    internal string Path { get; private set; }
    private readonly Func<DateTime> clock;
    private DateTime startedAt;
    private string stem;
    private readonly string sourceName;
    private decimal startFrequency, lastFrequency;
    private bool retuned;

    internal void ObserveFrequency(decimal frequency)
    {
        if (frequency <= 0) return;
        if (startFrequency == 0) startFrequency = frequency;
        lastFrequency = frequency;
        retuned |= frequency != startFrequency;
    }

    private static string SafeName(string name)
    {
        if (name.Contains("://") || name.Contains('?') && name.Contains('=')) return "";
        var result = new System.Text.StringBuilder();
        foreach (var c in name.EnumerateRunes())
        {
            if (result.Length + c.Utf16SequenceLength > 56) break;
            if (System.Text.Rune.IsControl(c) || System.Text.Rune.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format ||
                c.IsAscii && "<>:\"/\\|?*".Contains((char)c.Value))
            {
                if (result.Length > 0 && result[^1] != ' ') result.Append(' ');
                continue;
            }
            if (c.Value != ' ' || result.Length == 0 || result[^1] != ' ') result.Append(c.ToString());
        }
        return result.ToString().Trim(' ', '.');
    }
    private readonly int rate, channels;
    private readonly long waveLimit;
    private bool finished;
    private WaveRecording? wave;
    private readonly Mp3Capture? original;
    private readonly Process? encoder;
    private readonly Channel<byte[]>? pending;
    private readonly Task? pump;

    // DirectReceiver writes 20 ms blocks. Keep 200 ms before and 400 ms after sound.
    private const int LeadBlocks = 10;
    private const int TailBlocks = 20;
    private readonly byte[][] lead = new byte[LeadBlocks][];
    private readonly int threshold;
    private int queued, cursor, tail;

    internal AudioRecording(string directory, int rate, int channels, string format, Func<DateTime>? clock = null,
        int skipSilenceDb = 0, long waveLimit = int.MaxValue, bool fmMp3 = false,
        string sourceName = "", decimal frequency = 0)
    {
        this.rate = rate;
        this.channels = channels;
        this.waveLimit = waveLimit;
        this.sourceName = SafeName(sourceName);
        ObserveFrequency(frequency);
        if (skipSilenceDb != 0 && SilenceLevels.Contains(skipSilenceDb))
            threshold = (int)Math.Ceiling(32768 * Math.Pow(10, skipSilenceDb / 20.0));
        if (!Formats.Contains(format)) throw new InvalidDataException("Choose a supported recording format.");
        this.clock = clock ?? (() => DateTime.Now);
        startedAt = this.clock();
        stem = IOPath.Combine(directory, FormattableString.Invariant($"StreamSift {startedAt:yyyy-MM-dd HH-mm-ss}"));
        bool copyFrames = format == "Auto" && fmMp3 && threshold == 0;
        if (format == "Auto") format = copyFrames ? "MP3" : "WAV";
        var extension = format.ToLowerInvariant();
        Path = $"{stem}.{extension}";
        for (int suffix = 1; File.Exists(Path) || Directory.Exists(Path); suffix++)
            Path = $"{stem}_{suffix}.{extension}";
        if (copyFrames)
        {
            original = new Mp3Capture(Path, rate);
            return;
        }
        if (format == "WAV")
        {
            wave = new WaveRecording(Path, rate, channels);
            return;
        }

        var start = new ProcessStartInfo(EncoderPath ??
            throw new InvalidDataException("This recording format needs FFmpeg. Choose WAV in Recording preferences or install FFmpeg."))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardError = true
        };
        string[] options = format switch
        {
            "FLAC" => ["-c:a", "flac"],
            "MP3" => ["-c:a", "libmp3lame", "-b:a", "192k"],
            _ => ["-c:a", "libopus", "-b:a", "128k"]
        };
        foreach (string arg in new[] { "-nostdin", "-hide_banner", "-loglevel", "error", "-n", "-f", "s16le",
            "-ar", rate.ToString(), "-ac", channels.ToString(), "-i", "pipe:0" }.Concat(options))
            start.ArgumentList.Add(arg);
        start.ArgumentList.Add(Path);
        encoder = Process.Start(start) ?? throw new IOException("Cannot start FFmpeg.");
        encoder.BeginErrorReadLine();
        // Playback reuses its buffers. Queue at most two seconds of 20 ms blocks for the encoder.
        pending = Channel.CreateBounded<byte[]>(100);
        pump = PumpAsync(encoder.StandardInput.BaseStream, pending.Reader);
    }

    private static async Task PumpAsync(Stream input, ChannelReader<byte[]> reader)
    {
        using (input)
            await foreach (var block in reader.ReadAllAsync().ConfigureAwait(false))
                await input.WriteAsync(block).ConfigureAwait(false);
    }

    internal void WriteSource(ReadOnlySpan<byte> bytes) => original?.Write(bytes);

    internal void Write(byte[] data)
    {
        if (original != null) return;
        if (threshold != 0)
        {
            bool audible = false;
            for (int i = 0; i < data.Length; i += sizeof(short))
            {
                int sample = System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(i));
                if (Math.Abs(sample) >= threshold) { audible = true; break; }
            }
            if (audible)
            {
                while (queued > 0)
                {
                    Emit(lead[(cursor + LeadBlocks - queued) % LeadBlocks]);
                    queued--;
                }
                tail = TailBlocks;
            }
            else if (tail > 0) tail--;
            else
            {
                lead[cursor] ??= new byte[data.Length];
                data.CopyTo(lead[cursor], 0);
                cursor = (cursor + 1) % LeadBlocks;
                queued = Math.Min(LeadBlocks, queued + 1);
                return;
            }
        }
        Emit(data);
    }

    private void Emit(byte[] data)
    {
        if (wave != null)
        {
            if (wave.Length + data.Length > waveLimit)
            {
                var boundary = clock();
                finished = true;
                FinishPart(boundary);
                startedAt = boundary;
                startFrequency = lastFrequency;
                retuned = false;
                stem = IOPath.Combine(IOPath.GetDirectoryName(Path)!, FormattableString.Invariant($"StreamSift {startedAt:yyyy-MM-dd HH-mm-ss}"));
                Path = stem + ".wav";
                for (int suffix = 1; File.Exists(Path) || Directory.Exists(Path); suffix++)
                    Path = $"{stem}_{suffix}.wav";
                wave = new WaveRecording(Path, rate, channels);
                finished = false;
            }
            wave.Write(data);
        }
        else if (pump!.IsCompleted || !pending!.Writer.TryWrite((byte[])data.Clone()))
            throw new IOException("The encoder stopped accepting audio.");
    }

    public void Dispose()
    {
        if (finished) return;
        finished = true;
        // Read the clock before draining the encoder. Skipped silence still counts as elapsed time.
        FinishPart(clock());
    }

    private void FinishPart(DateTime stop)
    {
        if (original != null) original.Dispose();
        else if (wave != null) wave.Dispose();
        else FinishEncoder();

        string end = startedAt.Date == stop.Date
            ? FormattableString.Invariant($"{stop:HH-mm-ss}")
            : FormattableString.Invariant($"{stop:yyyy-MM-dd HH-mm-ss}");
        string label = startFrequency > 0 ? FormattableString.Invariant($" - {startFrequency:0.######} MHz") : "";
        if (sourceName.Length > 0) label += " - " + sourceName;
        if (retuned) label += " - retuned";
        var extension = IOPath.GetExtension(Path);
        for (int suffix = 0; ; suffix++)
        {
            string number = suffix == 0 ? "" : $"_{suffix}";
            string destination = $"{stem} to {end}{label}{number}{extension}";
            try
            {
                File.Move(Path, destination);
                Path = destination;
                return;
            }
            catch (IOException) when (File.Exists(destination) || Directory.Exists(destination)) { }
            // Some shares allow writing but deny renames. Keep the completed start-only file.
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
        }
    }

    // A recording can begin part way through a frame and a socket read can split its header.
    private sealed class Mp3Capture(string path, int rate) : IDisposable
    {
        private static readonly int[] Mpeg1 = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 0];
        private static readonly int[] Mpeg2 = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160, 0];
        private static readonly int[] Rates = [44100, 48000, 32000];
        private readonly FileStream stream = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        private readonly byte[] buffer = new byte[4096];
        private int used;
        private bool aligned;

        private int FrameSize(ReadOnlySpan<byte> header)
        {
            if (header[0] != 0xff || (header[1] & 0xe6) != 0xe2) return 0;
            int version = (header[1] >> 3) & 3;
            int index = (header[2] >> 2) & 3;
            if (version == 1 || index == 3 || Rates[index] / (version == 3 ? 1 : version == 2 ? 2 : 4) != rate) return 0;
            int kbps = (version == 3 ? Mpeg1 : Mpeg2)[header[2] >> 4];
            return kbps == 0 ? 0 : (version == 3 ? 144000 : 72000) * kbps / rate + ((header[2] >> 1) & 1);
        }

        internal void Write(ReadOnlySpan<byte> bytes)
        {
            while (!bytes.IsEmpty)
            {
                int take = Math.Min(buffer.Length - used, bytes.Length);
                bytes[..take].CopyTo(buffer.AsSpan(used));
                bytes = bytes[take..];
                used += take;
                var remaining = buffer.AsSpan(0, used);
                while (remaining.Length >= 4)
                {
                    int size = FrameSize(remaining);
                    if (size != 0 && remaining.Length < size + (aligned ? 0 : 4)) break;
                    if (size == 0 || !aligned && FrameSize(remaining[size..]) == 0)
                    {
                        aligned = false;
                        remaining = remaining[1..];
                        continue;
                    }
                    stream.Write(remaining[..size]);
                    aligned = true;
                    remaining = remaining[size..];
                }
                remaining.CopyTo(buffer);
                used = remaining.Length;
            }
        }

        public void Dispose()
        {
            bool empty = stream.Position == 0;
            stream.Dispose();
            if (empty) throw new IOException("No complete audio frames received.");
        }
    }

    private void FinishEncoder()
    {
        pending!.Writer.TryComplete();
        using var process = encoder!;
        try
        {
            Task.WhenAll(pump!, process.WaitForExitAsync()).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            if (process.ExitCode != 0 || !File.Exists(Path)) throw new IOException("Recording failed.");
        }
        catch (TimeoutException e)
        {
            if (!process.HasExited) { process.Kill(); process.WaitForExit(1000); }
            throw new IOException("The encoder did not finish.", e);
        }
    }
}
