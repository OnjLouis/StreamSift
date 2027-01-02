using System.Buffers.Binary;

namespace StreamSift;

// The display requests a short window of PCM. Analysis runs on the reader,
// never on the playback thread, and no PCM is copied with the view closed.
internal sealed class AudioSpectrum
{
    private const int Size = 1024;
    private const int Bands = 32;
    private readonly float[] samples = new float[Size];
    private readonly System.Numerics.Complex[] bins = new System.Numerics.Complex[Size];
    private readonly byte[] levels = new byte[Bands];
    private int cursor, filled;
    private long captureUntil;
    private long lastCapture;

    internal void Capture(ReadOnlySpan<byte> pcm, int channels)
    {
        long now = Environment.TickCount64;
        if (now >= Volatile.Read(ref captureUntil) || !Monitor.TryEnter(samples)) return;
        try
        {
            if (now - lastCapture > 250) filled = 0;
            lastCapture = now;
            for (int i = 0; i < pcm.Length; i += channels * sizeof(short))
            {
                float value = BinaryPrimitives.ReadInt16LittleEndian(pcm[i..]);
                if (channels == 2) value = (value + BinaryPrimitives.ReadInt16LittleEndian(pcm[(i + 2)..])) / 2;
                samples[cursor] = value / 32768f;
                cursor = (cursor + 1) % Size;
                if (filled < Size) filled++;
            }
        }
        finally { Monitor.Exit(samples); }
    }

    internal byte[] Read(int rate)
    {
        long now = Environment.TickCount64;
        Volatile.Write(ref captureUntil, now + 250);
        lock (samples)
        {
            for (int i = 0; i < Size; i++)
                bins[i] = now - lastCapture > 250 || i < Size - filled ? 0 : samples[(i + cursor) % Size];
        }
        for (int i = 0; i < Size; i++) bins[i] *= 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / Size);
        for (int i = 1, j = 0; i < Size; i++)
        {
            int bit = Size / 2;
            while ((j & bit) != 0) { j ^= bit; bit >>= 1; }
            j ^= bit;
            if (i < j) (bins[i], bins[j]) = (bins[j], bins[i]);
        }
        for (int width = 2; width <= Size; width *= 2)
        {
            var step = System.Numerics.Complex.FromPolarCoordinates(1, -2 * Math.PI / width);
            for (int start = 0; start < Size; start += width)
            {
                var phase = System.Numerics.Complex.One;
                for (int i = start; i < start + width / 2; i++, phase *= step)
                {
                    var right = bins[i + width / 2] * phase;
                    bins[i + width / 2] = bins[i] - right;
                    bins[i] += right;
                }
            }
        }
        int first = 1;
        for (int i = 0; i < Bands; i++)
        {
            int end = Math.Max(first + 1, (int)Math.Round(Math.Pow(Math.Min(Size / 2, Size * 18000 / rate), (i + 1.0) / Bands)));
            double peak = 0;
            while (first < end) peak = Math.Max(peak, bins[first++].Magnitude);
            double db = 20 * Math.Log10(Math.Max(0.0001, peak * 4 / Size));
            levels[i] = (byte)Math.Max(levels[i] - 8, Math.Clamp((db + 72) * 100 / 72, 0, 100));
        }
        return levels;
    }
}

internal interface IReceiverPlayback : IDisposable
{
    bool IsPlaying { get; }
    ISessionReceiverTuning? PlayingSession { get; }
    string? EndReason { get; }
}

// Personal receivers already supply signed, big-endian PCM to the FLAC encoder.
internal interface IReceiverPcm
{
    int Rate { get; }
    int Channels { get; }
    ValueTask<int> ReadPcmAsync(Memory<byte> buffer, CancellationToken token);
}

internal interface IReceiverSink : IDisposable
{
    void Write(byte[] data, int count, CancellationToken token);
}

internal sealed class DirectReceiver(ReceiverAudioStream source, Action changed,
    Func<int, int, string, IReceiverSink>? open = null) : IReceiverPlayback
{
    private readonly CancellationTokenSource stop = new();
    private readonly TaskCompletionSource<bool> ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object gate = new();
    private volatile bool playing;
    private int disposed;
    private int rate, channels;
    private AudioRecording? recording;
    private System.Threading.Timer? recordingTimer;
    private RecordingWindow? window;
    internal bool Scheduled { get { lock (gate) return window != null; } }
    internal string RecordingStatus
    {
        get
        {
            lock (gate) return window is { } plan
                ? (recording == null ? $"Scheduled from {plan.Start.LocalDateTime:ddd HH:mm}" : "Recording") +
                    $" until {plan.End.LocalDateTime:ddd HH:mm}."
                : RecordingError ?? "";
        }
    }
    private Task? worker;
    private int blocks;
    private readonly AudioSpectrum spectrum = new();
    internal byte[] Spectrum() => IsPlaying ? spectrum.Read(rate) : [];
    private const int BlocksPerSecond = 50;
    private volatile TrackBuffer? track;
    internal int Position => track?.Position ?? Volatile.Read(ref blocks) / BlocksPerSecond;
    internal int BufferedSeconds => track?.BufferedSeconds ?? 0;
    internal int? Duration => track?.Duration ?? (source as MediaInput)?.Duration;
    internal bool TrySeek(int seconds) => IsPlaying && !Recording && track?.Seek(seconds) == true;

    // Only finite media has a producer. The sink, meter and recorder still consume in real time.
    private sealed class TrackBuffer(int size, int start, Action<byte[]> decode, CancellationTokenSource read) : IDisposable
    {
        private const int AheadSeconds = 120;
        // Includes read-ahead, at most 88 MiB for 48 kHz stereo.
        private const int HistorySeconds = 480;
        private readonly byte[][] pages = new byte[HistorySeconds][];
        private readonly object sync = new();
        private int written, cursor = start * BlocksPerSecond;
        private Exception? end;
        private Task? producer;
        internal int Position => Volatile.Read(ref cursor) / BlocksPerSecond;
        internal int BufferedSeconds => Volatile.Read(ref written) / BlocksPerSecond;
        internal int? Duration
        {
            get
            {
                lock (sync) return end is EndOfStreamException && written > 0
                    ? Math.Max(1, (written + BlocksPerSecond / 2) / BlocksPerSecond) : null;
            }
        }

        internal void Start() => producer = Task.Factory.StartNew(Produce, CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);

        private void Produce()
        {
            var data = new byte[size];
            try
            {
                while (true)
                {
                    read.Token.ThrowIfCancellationRequested();
                    decode(data);
                    read.CancelAfter(Timeout.Infinite);
                    lock (sync)
                    {
                        // A rewind during decoding may have moved the playhead backwards.
                        while (written - cursor >= AheadSeconds * BlocksPerSecond)
                        {
                            read.Token.ThrowIfCancellationRequested();
                            Monitor.Wait(sync, 200);
                        }
                        int page = written / BlocksPerSecond % HistorySeconds;
                        pages[page] ??= new byte[size * BlocksPerSecond];
                        data.CopyTo(pages[page], written % BlocksPerSecond * size);
                        written++;
                        Monitor.PulseAll(sync);
                    }
                }
            }
            catch (Exception ex)
            {
                lock (sync)
                {
                    end = ex;
                    Monitor.PulseAll(sync);
                }
            }
        }

        internal bool Seek(int seconds)
        {
            lock (sync)
            {
                int target = Math.Clamp(seconds, 0, (Duration ?? 604800) - 1) * BlocksPerSecond;
                if (target < written - HistorySeconds * BlocksPerSecond) return false;
                if (end != null && target >= written) return false;
                cursor = target;
                Monitor.PulseAll(sync);
                return true;
            }
        }

        internal void Take(byte[] data)
        {
            lock (sync)
            {
                while (cursor >= written)
                {
                    if (end != null) throw end;
                    read.Token.ThrowIfCancellationRequested();
                    Monitor.Wait(sync, 200);
                }
                pages[cursor / BlocksPerSecond % HistorySeconds].AsSpan(cursor % BlocksPerSecond * size, size).CopyTo(data);
                cursor++;
                Monitor.PulseAll(sync);
            }
        }

        public void Dispose()
        {
            read.Cancel();
            lock (sync) Monitor.PulseAll(sync);
            producer?.GetAwaiter().GetResult();
            Array.Clear(pages, 0, pages.Length);
        }
    }
    internal string SourceName { get; init; } = "";
    internal Uri? FmAddress { get; init; }
    private decimal RecordingFrequency => source is ISessionReceiverTuning session ? session.Frequency :
        FmAddress == null ? 0 : FmdxTuner.RecentFrequency(FmAddress);
    internal int StartPosition { get; init; }
    internal bool Completed { get; private set; }
    private readonly ScheduleTitle schedule = new();
    internal string? Title => PlayingSession is { } session
        ? schedule.Read(session.Frequency, session.Mode.ToString()) : (source as MediaInput)?.Title;
    public string? EndReason { get; private set; }
    public bool IsPlaying => playing && Volatile.Read(ref disposed) == 0;
    public ISessionReceiverTuning? PlayingSession => IsPlaying ? source as ISessionReceiverTuning : null;
    internal bool Recording { get { lock (gate) return recording != null; } }
    internal string? RecordingError { get; private set; }

    private sealed record OutputSettings(int Volume, string Device);
    private volatile OutputSettings settings = new(100, "");
    internal string? OutputError { get; private set; }
    internal void ConfigureOutput(int volume, string? device) =>
        settings = new(Math.Clamp(volume, 0, 100), device ?? "");

    internal async Task StartAsync(CancellationToken token)
    {
        // The MP3 reader and audio drivers use blocking calls. Keep them off the UI and thread pool.
        worker = Task.Factory.StartNew(Play, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try { await ready.Task.WaitAsync(token).ConfigureAwait(false); }
        catch { Dispose(); throw; }
    }

    private void Play()
    {
        IReceiverSink? output = null;
        try
        {
            using var read = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            var raw = source as IReceiverPcm;
            read.CancelAfter(TimeSpan.FromSeconds(12));
            using var mp3 = raw == null ? new NLayer.MpegFile(new ReceiverStream(source, read.Token, this)) : null;
            rate = raw?.Rate ?? mp3!.SampleRate;
            channels = raw?.Channels ?? mp3!.Channels;
            if (rate is < 8000 or > 48000 || channels is not (1 or 2)) throw new InvalidDataException();
            int size = ReceiverOutput.BlockSize(rate, channels);
            var samples = new float[size / 2];
            var a = new byte[size];
            var b = new byte[size];
            void Fill(byte[] data)
            {
                read.CancelAfter(source is OpenWebRxAudio { Mode: KiwiMode.DRM } ?
                    OpenWebRxAudio.DrmAudioWait : TimeSpan.FromSeconds(12));
                if (raw != null)
                {
                    if (raw.ReadPcmAsync(data, read.Token).AsTask().GetAwaiter().GetResult() != size)
                        throw new EndOfStreamException();
                    for (int i = 0; i < size; i += 2) (data[i], data[i + 1]) = (data[i + 1], data[i]);
                }
                else
                {
                    int filled = 0;
                    while (filled < samples.Length)
                    {
                        int n = mp3!.ReadSamples(samples, filled, samples.Length - filled);
                        if (n == 0)
                        {
                            if (filled == 0 || source is not MediaInput { Finite: true }) throw new EndOfStreamException();
                            Array.Clear(samples, filled, samples.Length - filled);
                            break;
                        }
                        filled += n;
                    }
                    for (int i = 0; i < samples.Length; i++)
                        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(i * 2),
                            (short)Math.Clamp((int)(samples[i] * 32768), short.MinValue, short.MaxValue));
                }
                read.Token.ThrowIfCancellationRequested();
            }

            using var buffer = source is MediaInput { Finite: true }
                ? new TrackBuffer(size, StartPosition, Fill, read) : null;
            track = buffer;
            buffer?.Start();
            void Next(byte[] data)
            {
                if (buffer == null) Fill(data);
                else buffer.Take(data);
            }
            Next(a);
            Next(b);
            string requested = settings.Device;
            var scaled = new byte[size];
            IReceiverSink OpenDevice(string id) => (open ?? ReceiverOutput.Open)(rate, channels, id);
            try { output = OpenDevice(requested); }
            catch (IOException) when (requested.Length != 0)
            {
                throw new InvalidDataException("Cannot open the selected receiver output. Choose another device in Preferences.");
            }
            void PlayBlock(byte[] data)
            {
                stop.Token.ThrowIfCancellationRequested();
                blocks++;
                try
                {
                    lock (gate)
                    {
                        recording?.ObserveFrequency(RecordingFrequency);
                        recording?.Write(data);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    StopRecording();
                    RecordingError = "Recording stopped. Check the available space in the recording folder.";
                    changed();
                }

                spectrum.Capture(data, channels);
                var selection = settings;
                var audio = data;
                if (selection.Volume != 100)
                {
                    for (int i = 0; i < size; i += sizeof(short))
                    {
                        int sample = BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(i));
                        BinaryPrimitives.WriteInt16LittleEndian(scaled.AsSpan(i), (short)(sample * selection.Volume / 100));
                    }
                    audio = scaled;
                }
                if (selection.Device != requested)
                {
                    requested = selection.Device;
                    IReceiverSink? next = null;
                    try
                    {
                        next = OpenDevice(requested);
                        next.Write(audio, size, stop.Token);
                        output.Dispose();
                        output = next;
                        next = null;
                        OutputError = null;
                        return;
                    }
                    catch (IOException)
                    {
                        OutputError = "Cannot switch receiver output. Continuing on the previous device.";
                        changed();
                    }
                    finally { next?.Dispose(); }
                }
                output.Write(audio, size, stop.Token);
            }
            PlayBlock(a);
            PlayBlock(b);
            playing = true;
            ready.TrySetResult(true);
            while (true)
            {
                Next(a);
                PlayBlock(a);
            }
        }
        catch (EndOfStreamException) when (playing && source is MediaInput { Finite: true, Ended: true })
        {
            Completed = true;
            stop.Token.WaitHandle.WaitOne(ReceiverOutput.MaximumBuffers * 20);
        }
        catch (Exception error)
        {
            if (!stop.IsCancellationRequested)
                EndReason = error is InvalidDataException && !string.IsNullOrEmpty(error.Message)
                    ? error.Message : "Playback stopped. Check the connection and audio output or try your external player.";
            ready.TrySetException(new IOException(EndReason ?? "Receiver playback was cancelled.", error));
        }
        finally
        {
            output?.Dispose();
            playing = false;
            StopRecording();
            source.Dispose();
            if (!stop.IsCancellationRequested) changed();
        }
    }

    internal string ToggleRecording(string? directory = null, string format = "WAV", int skipSilenceDb = 0)
    {
        if (Recording || Scheduled)
        {
            bool pending = !Recording;
            StopRecording();
            return RecordingError ?? (pending ? "Scheduled recording cancelled." : "Recording saved.");
        }
        try { return $"Recording to {StartRecording(directory, format, skipSilenceDb)}"; }
        catch (InvalidDataException e) { return e.Message; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or
            System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return "Could not record. Check the recording folder and available space.";
        }
    }

    internal string StartRecording(string? directory = null, string format = "WAV", int skipSilenceDb = 0)
    {
        lock (gate)
        {
            if (!IsPlaying || recording != null) throw new IOException("Play audio in StreamSift first.");
            directory ??= AudioRecording.DefaultFolder;
            if (!Path.IsPathFullyQualified(directory)) throw new IOException("Invalid recording folder.");
            Directory.CreateDirectory(directory);
            recording = new AudioRecording(directory, rate, channels, format, skipSilenceDb: skipSilenceDb,
                fmMp3: source.SuppliesMp3, sourceName: SourceName, frequency: RecordingFrequency);
            RecordingError = null;
            return recording.Path;
        }
    }

    internal string ScheduleRecording(RecordingWindow plan, string? folder, string format, int threshold)
    {
        System.Threading.Timer? timer = null;
        lock (gate)
        {
            if (!IsPlaying) return "Play audio in StreamSift first.";
            if (plan.End <= DateTimeOffset.Now || plan.End <= plan.Start) return RecordingWindow.Invalid;
            if (recording != null && plan.Start > DateTimeOffset.Now) return "Already recording. Leave the start blank.";
            recordingTimer?.Dispose();
            RecordingError = null;
            window = plan;
            timer = new System.Threading.Timer(Tick);
            recordingTimer = timer;
            Advance(timer);
            return RecordingStatus;
        }

        void Tick(object? state)
        {
            lock (gate)
            {
                if (timer == null || recordingTimer != timer || !IsPlaying) return;
                bool wasRecording = Recording;
                Advance(timer);
                if (Scheduled && wasRecording == Recording) return;
            }
            changed();
        }

        void Advance(System.Threading.Timer active)
        {
            var now = DateTimeOffset.Now;
            if (now >= plan.End)
            {
                StopRecording();
                return;
            }
            if (now >= plan.Start && recording == null)
            {
                try { StartRecording(folder, format, threshold); }
                catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or
                    ArgumentException or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                    StopRecording();
                    RecordingError = "Could not start the scheduled recording. Check recording settings and disk space.";
                    return;
                }
            }
            var wait = (recording == null ? plan.Start : plan.End) - DateTimeOffset.Now;
            active.Change(Math.Clamp((long)Math.Ceiling(wait.TotalMilliseconds), 1, 10000), Timeout.Infinite);
        }
    }

    internal void StopRecording()
    {
        lock (gate)
        {
            recordingTimer?.Dispose();
            recordingTimer = null;
            window = null;
            try { recording?.Dispose(); }
            catch (IOException) { RecordingError = "Could not finish writing the recording."; }
            finally { recording = null; }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        stop.Cancel();
        StopRecording();
        if (worker == null) { source.Dispose(); stop.Dispose(); }
        else _ = worker.ContinueWith(_ => stop.Dispose(), TaskScheduler.Default);
    }

    private void CaptureSource(ReadOnlySpan<byte> data)
    {
        try { lock (gate) recording?.WriteSource(data); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StopRecording();
            RecordingError = "Recording stopped. Check the available space in the recording folder.";
            changed();
        }
    }

    private sealed class ReceiverStream(ReceiverAudioStream audio, CancellationToken token, DirectReceiver owner) : Stream
    {
        private long position;
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (count == 0) return 0;
            int read = audio.ReadAsync(buffer.AsMemory(offset, count), token).AsTask().GetAwaiter().GetResult();
            if (audio.SuppliesMp3) owner.CaptureSource(buffer.AsSpan(offset, read));
            position += read;
            return read;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

internal sealed class WaveRecording : IDisposable
{
    private readonly BinaryWriter writer;
    private const int HeaderLength = 44;
    internal long Length => writer.BaseStream.Position;
    internal string Path { get; }

    internal WaveRecording(string file, int rate, int channels)
    {
        Path = file;
        writer = new BinaryWriter(new FileStream(Path, FileMode.CreateNew, FileAccess.Write, FileShare.Read));
        try
        {
            writer.Write("RIFF"u8.ToArray());
            writer.Write(HeaderLength - 8);
            writer.Write("WAVEfmt "u8.ToArray());
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)channels);
            writer.Write(rate);
            writer.Write(rate * channels * 2);
            writer.Write((short)(channels * 2));
            writer.Write((short)16);
            writer.Write("data"u8.ToArray());
            writer.Write(0);
        }
        catch { writer.Dispose(); throw; }
    }

    internal void Write(byte[] data)
    {
        if (writer.BaseStream.Position + data.Length - 8 > uint.MaxValue) throw new IOException("WAV size limit reached.");
        writer.Write(data);
    }

    public void Dispose()
    {
        try
        {
            long length = writer.BaseStream.Position;
            writer.BaseStream.Position = 4;
            writer.Write((uint)(length - 8));
            writer.BaseStream.Position = HeaderLength - 4;
            writer.Write((uint)(length - HeaderLength));
        }
        finally { writer.Dispose(); }
    }
}
