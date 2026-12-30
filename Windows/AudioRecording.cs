using System.Diagnostics;
using System.Threading.Channels;
using IOPath = System.IO.Path;

namespace StreamSift;

internal sealed class AudioRecording : IDisposable
{
    internal static readonly int[] SilenceLevels = [0, -70, -60, -50, -40, -30];
    internal static readonly string[] SilenceChoices = ["Off", "−70 dBFS", "−60 dBFS", "−50 dBFS", "−40 dBFS", "−30 dBFS"];
    internal const string SilenceHelp = "Off records continuously. Try minus 60 dBFS with squelch. A level closer to zero cuts more sound, including quiet speech. Playback volume has no effect.";
    internal static readonly string[] Formats = ["WAV", "FLAC", "MP3", "Opus"];
    internal static string DefaultFolder => IOPath.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Music", "StreamSift");
    internal static string? EncoderPath => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(IOPath.PathSeparator)
        .Concat(OperatingSystem.IsMacOS() ? new[] { "/opt/homebrew/bin", "/usr/local/bin" } : Array.Empty<string>())
        .Where(IOPath.IsPathFullyQualified)
        .Select(path => IOPath.Combine(path, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg")).FirstOrDefault(File.Exists);

    internal string Path { get; private set; }
    private readonly Func<DateTime> clock;
    private readonly DateTime startedAt;
    private readonly string stem;
    private bool finished;
    private readonly WaveRecording? wave;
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
        int skipSilenceDb = 0)
    {
        if (skipSilenceDb != 0 && SilenceLevels.Contains(skipSilenceDb))
            threshold = (int)Math.Ceiling(32768 * Math.Pow(10, skipSilenceDb / 20.0));
        if (!Formats.Contains(format)) throw new InvalidDataException("Choose a supported recording format.");
        this.clock = clock ?? (() => DateTime.Now);
        startedAt = this.clock();
        stem = IOPath.Combine(directory, FormattableString.Invariant($"StreamSift {startedAt:yyyy-MM-dd HH-mm-ss}"));
        var extension = format.ToLowerInvariant();
        Path = $"{stem}.{extension}";
        for (int suffix = 1; File.Exists(Path) || Directory.Exists(Path); suffix++)
            Path = $"{stem}_{suffix}.{extension}";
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

    internal void Write(byte[] data)
    {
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
        if (wave != null) wave.Write(data);
        else if (pump!.IsCompleted || !pending!.Writer.TryWrite((byte[])data.Clone()))
            throw new IOException("The encoder stopped accepting audio.");
    }

    public void Dispose()
    {
        if (finished) return;
        finished = true;
        // Read the clock before draining the encoder. Skipped silence still counts as elapsed time.
        var stop = clock();
        if (wave != null) wave.Dispose();
        else FinishEncoder();

        string end = startedAt.Date == stop.Date
            ? FormattableString.Invariant($"{stop:HH-mm-ss}")
            : FormattableString.Invariant($"{stop:yyyy-MM-dd HH-mm-ss}");
        var extension = IOPath.GetExtension(Path);
        for (int suffix = 0; ; suffix++)
        {
            string number = suffix == 0 ? "" : $"_{suffix}";
            string destination = $"{stem} to {end}{number}{extension}";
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
