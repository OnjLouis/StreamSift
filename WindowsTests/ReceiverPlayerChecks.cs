using System.Net;
using System.Net.Sockets;
using System.Text;
using StreamSift;

internal static class ReceiverPlayerChecks
{
    private sealed class Source : ReceiverAudioStream, IReceiverPcm
    {
        internal readonly SemaphoreSlim Blocks = new(0);
        public int Rate => 12000;
        public int Channels => 2;
        public async ValueTask<int> ReadPcmAsync(Memory<byte> buffer, CancellationToken token)
        {
            await Blocks.WaitAsync(token);
            for (int i = 0; i < buffer.Length; i += 4)
                new byte[] { 0x12, 0x34, 0xab, 0xcd }.CopyTo(buffer.Slice(i, 4));
            return buffer.Length;
        }
        protected override ValueTask<int> ReadAudioAsync(Memory<byte> buffer, CancellationToken token) =>
            throw new InvalidOperationException("Direct playback must bypass FLAC.");
        public override void Dispose() { }
    }

    private sealed class SilentFm : ReceiverAudioStream
    {
        internal override bool SuppliesMp3 => true;
        // MPEG-1 layer III, 128 kbps at 48 kHz, with empty granules.
        private readonly byte[] frame = new byte[384];
        private int position;
        internal SilentFm() { frame[0] = 0xff; frame[1] = 0xfb; frame[2] = 0x94; }
        protected override ValueTask<int> ReadAudioAsync(Memory<byte> buffer, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            int count = Math.Min(buffer.Length, frame.Length - position);
            frame.AsMemory(position, count).CopyTo(buffer);
            position = (position + count) % frame.Length;
            return ValueTask.FromResult(count);
        }
        public override void Dispose() { }
    }

    private sealed class Sink : IReceiverSink
    {
        internal readonly SemaphoreSlim Writes = new(0);
        internal byte[] Last = [];
        internal SemaphoreSlim? Pace;
        public void Write(byte[] data, int count, CancellationToken token)
        {
            Pace?.Wait(token);
            Last = data[..count];
            Writes.Release();
        }
        public void Dispose() { }
    }

    private static async Task CheckLocalPlaylist(Action<bool, string> check)
    {
        if (!(Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Any(path => Path.IsPathFullyQualified(path) && File.Exists(Path.Combine(path, "ffmpeg.exe")))) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        async Task Respond(string path, byte[] data)
        {
            using var client = await listener.AcceptTcpClientAsync(token);
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII);
            check((await reader.ReadLineAsync().WaitAsync(token))?.StartsWith($"GET /{path} ") == true,
                "HLS opens the playlist once and resolves its relative segment");
            while (await reader.ReadLineAsync().WaitAsync(token) is { Length: > 0 }) { }
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                $"HTTP/1.1 200 OK\r\nContent-Length: {data.Length}\r\nConnection: close\r\n\r\n"), token);
            await stream.WriteAsync(data, token);
        }
        async Task Serve()
        {
            await Respond("test.m3u8", Encoding.ASCII.GetBytes(
                "#EXTM3U\n#EXT-X-TARGETDURATION:3\n#EXTINF:3,\nsilence.mp3\n#EXT-X-ENDLIST\n"));
            using var silence = new SilentFm();
            var frame = new byte[384];
            await silence.ReadAsync(frame, token);
            await Respond("silence.mp3", Enumerable.Repeat(frame, 125).SelectMany(x => x).ToArray());
        }
        var server = Serve();
        try
        {
            var url = new Uri($"http://{listener.LocalEndpoint}/test.m3u8");
            var track = new Station("Silence", url, "HLS", null, url, true, IsTrack: true) { LocalOnly = true };
            var input = await MediaInput.OpenAsync(track, token);
            var sink = new Sink();
            using var player = new DirectReceiver(input, () => { }, (_, _, _) => sink) { StartPosition = 1 };
            await player.StartAsync(token);
            await server;
            while (player.IsPlaying) await Task.Delay(10, token);
            check(player.Completed && sink.Writes.CurrentCount is >= 98 and <= 101,
                "Resuming three seconds of HLS one second in plays the two remaining seconds");
            using var silent = new SilentFm();
            byte[] block = new byte[384];
            await silent.ReadAsync(block, token);
            server = Respond("episode.mp3", Enumerable.Repeat(block, 125).SelectMany(x => x).ToArray());
            var episode = track with { Url = new Uri(url, "episode.mp3"), Format = "MP3", IsHls = false, IsPodcastEpisode = true };
            var episodeInput = await MediaInput.OpenAsync(episode, token);
            var episodeSink = new Sink();
            using var resumed = new DirectReceiver(episodeInput, () => { }, (_, _, _) => episodeSink) { StartPosition = 1 };
            await resumed.StartAsync(token);
            await server;
            while (resumed.IsPlaying) await Task.Delay(10, token);
            check(resumed.Completed && episodeSink.Writes.CurrentCount is >= 95 and <= 102,
                "A resumed MP3 episode reaches a natural end after the remaining audio");

            // Same PCM layout as the KK Access episode. No duration supplied by the page.
            using var wav = new MemoryStream();
            using var writer = new BinaryWriter(wav);
            const int seconds = 8, bytesPerSecond = 48000;
            writer.Write(Encoding.ASCII.GetBytes("RIFF"));
            writer.Write(36 + seconds * bytesPerSecond);
            writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)1);
            writer.Write(24000);
            writer.Write(bytesPerSecond);
            writer.Write((short)2);
            writer.Write((short)16);
            writer.Write(Encoding.ASCII.GetBytes("data"));
            writer.Write(seconds * bytesPerSecond);
            for (int n = 0; n < 24000 * seconds; n++) writer.Write((short)((n / 24000 + 1) * 1000));
            server = Respond("episode.wav", wav.ToArray());
            var file = episode with { Url = new Uri(url, "episode.wav"), Format = "WAV" };
            var header = wav.ToArray()[..44];
            BitConverter.GetBytes(19873920).CopyTo(header, 40);
            check(MediaInput.WaveSeconds(header) == 414 && MediaInput.WaveSeconds(header.AsSpan(0, 43)) == 0,
                "24 kHz mono WAV duration works without the payload");
            var wavInput = await MediaInput.OpenAsync(file, token);
            var paced = new Sink { Pace = new SemaphoreSlim(2) };
            using var buffered = new DirectReceiver(wavInput, () => { }, (_, _, _) => paced);
            await buffered.StartAsync(token);
            await server;
            check(buffered.Duration == seconds, "A WAV file without feed metadata supplies its duration");
            while (buffered.BufferedSeconds < seconds) await Task.Delay(5, token);
            await paced.Writes.WaitAsync(token);
            await paced.Writes.WaitAsync(token);
            foreach (int target in new[] { 6, 1, 5 })
            {
                check(buffered.TrySeek(target), "Buffered seeking uses the existing connection");
                paced.Pace.Release(3);
                for (int n = 0; n < 3; n++) await paced.Writes.WaitAsync(token);
                check(buffered.Position == target && Math.Abs(BitConverter.ToInt16(paced.Last, 100) - (target + 1) * 707) < 20,
                    "Seek delivers the selected second of decoded audio");
            }
            check(!listener.Pending(), "Seeking never reopened the test file");
        }
        finally
        {
            listener.Stop();
            timeout.Cancel();
            if (!server.IsCompleted) try { await server; } catch (OperationCanceledException) { }
        }
    }

    internal static async Task Run(Action<bool, string> check, string directory)
    {
        var spectrum = new AudioSpectrum();
        check(spectrum.Read(24000).All(level => level == 0), "A silent player has no synthetic spectrum.");
        var tone = new byte[2048];
        for (int i = 0; i < tone.Length / 2; i++)
            System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(tone.AsSpan(2 * i),
                (short)(16000 * Math.Sin(2 * Math.PI * 64 * i / 1024)));
        spectrum.Capture(tone, 1);
        var levels = spectrum.Read(24000);
        check(levels.Length == 32 && levels.Max() > 85 && levels[0] == 0 && levels[^1] == 0,
            "The visualiser separates a midrange tone from bass and treble.");
        await CheckLocalPlaylist(check);
        var captures = Path.Combine(directory, "Test recordings");
        var preferences = new Preferences(PlaylistFolder: Path.Combine(directory, "Playlists"),
            RecordingFolder: captures, RecordingFormat: "FLAC", SkipSilenceDb: -60);
        preferences.Save(directory);
        var reloaded = Preferences.Load(directory);
        check(reloaded.RecordingFolder == captures && reloaded.RecordingFolder != reloaded.PlaylistFolder &&
            new Preferences().SkipSilenceDb == 0 && reloaded.SkipSilenceDb == -60 && reloaded.RecordingFormat == "FLAC", "Recordings have their own persistent directory and format.");
        Directory.CreateDirectory(captures);
        var named = new AudioRecording(captures, 12000, 2, "WAV", sourceName: "Radio: One/Live", frequency: 98.8m);
        using (named)
        {
            named.Write(new byte[960]);
            named.ObserveFrequency(105.4m);
            named.ObserveFrequency(98.8m);
        }
        check(Path.GetDirectoryName(named.Path) == captures && Path.GetFileName(named.Path).Contains("98.8 MHz - Radio One Live - retuned.wav"),
            "Recording names identify the starting station, stay in the recording folder and remember retuning.");
        var plain = new AudioRecording(captures, 12000, 2, "WAV", sourceName: "https://example.org/secret?token=test");
        using (plain) plain.Write(new byte[960]);
        check(!plain.Path.Contains("secret") && File.Exists(plain.Path), "Recording names omit station addresses.");
        var originalMp3 = new AudioRecording(captures, 48000, 2, "Auto", fmMp3: true);
        var packet = new byte[384];
        packet[0] = 0xff; packet[1] = 0xfb; packet[2] = 0x94;
        var expected = packet.Concat(packet).ToArray();
        using (originalMp3)
        {
            var burst = packet.Skip(88).Concat(expected).Concat(packet.Take(90)).ToArray();
            foreach (var chunk in burst.Chunk(17)) originalMp3.WriteSource(chunk);
        }
        check(File.ReadAllBytes(originalMp3.Path).SequenceEqual(expected),
            "Auto skips partial MP3 frames at the start and end of a recording");
        var start = new DateTime(2026, 12, 30, 10, 36, 44, 696);
        var recordingTime = start;
        var tonight = new DateTimeOffset(new DateTime(2026, 12, 31, 23, 45, 0, DateTimeKind.Local));
        check(RecordingWindow.TryCreate("00:15", "00:45", tonight, out var later) &&
            later.Start == tonight.AddMinutes(30) && later.End == tonight.AddHours(1), "Next-day recording window");
        check(RecordingWindow.TryCreate("", "120", tonight, out var instant) && instant.Start == tonight &&
            instant.End == tonight.AddHours(2), "Duration starts now");
        check(!RecordingWindow.TryCreate("23:00", "23:00", tonight, out _) &&
            !RecordingWindow.TryCreate("", "0", tonight, out _), "Reject ambiguous recording times");
        var parts = Directory.CreateDirectory(Path.Combine(captures, "parts")).FullName;
        using (var split = new AudioRecording(parts, 12000, 2, "WAV", () => start, waveLimit: 52))
            foreach (byte n in new byte[] { 1, 2, 3, 4, 5 }) split.Write([n, 0, n, 0]);
        var chunks = Directory.GetFiles(parts).OrderBy(f => f, StringComparer.Ordinal).Select(File.ReadAllBytes).ToArray();
        check(chunks.Length == 3 && chunks.All(b => b.Length <= 52 && BitConverter.ToInt32(b, 40) == b.Length - 44)
            && chunks.SelectMany(b => b.Skip(44)).Where((_, i) => i % 4 == 0).SequenceEqual(new byte[] { 1,2,3,4,5 }),
            "WAV rotation preserves every frame and finalises all headers");
        foreach (var suffix in new[] { "", "_1", "_2" })
        {
            recordingTime = start;
            var recording = new AudioRecording(captures, 12000, 2, "WAV", () => recordingTime, -60);
            using (recording)
            {
                check(Path.GetFileName(recording.Path) == "StreamSift 2026-12-30 10-36-44.wav",
                    "An active recording has only a start time.");
                recording.Write(new byte[960]);
                recordingTime = start.AddHours(2).AddSeconds(1);
            }
            check(Path.GetFileName(recording.Path) == $"StreamSift 2026-12-30 10-36-44 to 12-36-45{suffix}.wav" &&
                new FileInfo(recording.Path).Length == 44, "Include silent time and number only duplicate finished ranges.");
        }
        check(Directory.GetFiles(captures, "StreamSift 2026-12-30 10-36-44 to *.wav").Length == 3,
            "Finished recordings include their wall-clock stop time.");
        recordingTime = start;
        var overnight = new AudioRecording(captures, 12000, 2, "WAV", () => recordingTime);
        recordingTime = start.AddHours(15);
        overnight.Dispose();
        overnight.Dispose();
        check(Path.GetFileName(overnight.Path) == "StreamSift 2026-12-30 10-36-44 to 2026-12-31 01-36-44.wav" &&
            File.Exists(overnight.Path), "Include both dates across midnight and finish only once.");
        var signal = new byte[960];
        signal[3] = 128; // Full negative sample, right channel only.
        var quiet = new byte[960];
        quiet[1] = 1;
        string Capture(int threshold)
        {
            var file = new AudioRecording(captures, 12000, 2, "WAV", skipSilenceDb: threshold);
            for (int i = 0; i < 50; i++) file.Write(quiet);
            file.Write(signal);
            for (int i = 0; i < 50; i++) file.Write(quiet);
            file.Write(signal);
            for (int i = 0; i < 50; i++) file.Write(quiet);
            file.Dispose();
            return file.Path;
        }
        var gated = File.ReadAllBytes(Capture(-40));
        check(gated.Length == 44 + 62 * 960 && gated[44 + 10 * 960 + 3] == 128 && gated[44 + 41 * 960 + 3] == 128,
            "Trim long gaps, preserving the onset and trailing audio on both stereo bursts.");
        check(File.ReadAllBytes(Capture(0)).Length == 44 + 152 * 960 &&
            File.ReadAllBytes(Capture(-60)).Length == 44 + 152 * 960, "Off records continuously and lower thresholds retain quiet audio.");
        if (AudioRecording.EncoderPath is { } encoderPath)
        {
            foreach (string format in AudioRecording.Formats.Where(f => f != "Auto"))
            {
                var recording = new AudioRecording(captures, 12000, 2, format);
                using (recording)
                {
                    for (int i = 0; i < 50; i++) recording.Write(new byte[960]);
                }
                string file = recording.Path;
                check(Path.GetFileName(file).Contains(" to "), $"The {format} file has both times after finalisation.");
                var magic = format switch { "WAV" => "RIFF", "FLAC" => "fLaC", "MP3" => "ID3", _ => "OggS" };
                check(Path.GetDirectoryName(file) == captures && File.ReadAllBytes(file).AsSpan().StartsWith(Encoding.ASCII.GetBytes(magic)),
                    $"Recording produces a valid {format} header in the selected directory.");
                var full = file;
                recording = new AudioRecording(captures, 12000, 2, format, skipSilenceDb: -40);
                using (recording)
                {
                    for (int i = 0; i < 50; i++) recording.Write(quiet);
                    recording.Write(signal);
                    for (int i = 0; i < 50; i++) recording.Write(quiet);
                }
                file = recording.Path;
                async Task<long> DecodedLength(string path)
                {
                    var decode = new System.Diagnostics.ProcessStartInfo(encoderPath)
                    {
                        CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true
                    };
                    foreach (var arg in new[] { "-nostdin", "-v", "error", "-i", path, "-ar", "12000", "-ac", "2", "-f", "s16le", "pipe:1" })
                        decode.ArgumentList.Add(arg);
                    using var decoder = System.Diagnostics.Process.Start(decode)!;
                    using var decoded = new MemoryStream();
                    await decoder.StandardOutput.BaseStream.CopyToAsync(decoded);
                    await decoder.WaitForExitAsync();
                    check(decoder.ExitCode == 0, $"Decode the {format} recording.");
                    return decoded.Length;
                }
                // Compare durations to cancel the encoder delay on short MP3 files.
                check(await DecodedLength(full) - await DecodedLength(file) == (50 - 31) * 960,
                    $"Skipping silence in {format} keeps just the burst, lead and tail.");
            }
        }
        var url = new Uri("https://example.org/episode.mp3");
        var item = new Station("Episode", url, "MP3", null, url, false, IsTrack: true) { EpisodeDurationSeconds = 3600 };
        var playlist = FavouritePlaylist.SourcePlaylist(new Uri("https://example.org/Stations.m3u"))!;
        var hls = new Station("Live", new Uri("https://example.org/live.m3u8"), "HLS", null, url, true);
        var view = new ResultView(Order: ResultOrder.NameAscending);
        check(view.ApplyFavourites([item, hls, playlist]).SequenceEqual([playlist, item, hls]) &&
            view.Apply([item, hls, playlist]).SequenceEqual([item, hls, playlist]),
            "Keep saved playlists first without moving HLS streams or changing search results.");
        check(new FileResultItem(playlist, playlist.Name, false).Text == $"Playlist: {playlist.Name}",
            "Describe a saved playlist once, even in a mixed list with tracks.");
        var channel = item with { Name = "Radio", IsTrack = false, Url = new Uri("https://example.org/radio") };
        var state = new DesktopSession(directory);
        state.Start(item, [channel, item], 52);
        state.Remember(52, true);
        var loaded = new DesktopSession(directory);
        check(loaded.Current?.EpisodeDurationSeconds == 3600, "Restoring a podcast preserves its position slider range");
        check(loaded.SeekTarget(-8) == 0 && loaded.SeekTarget(4000) == 3599, "Seeking stays inside the playable episode");
        check(loaded.Current?.Url == url && loaded.Position == 52 && loaded.WasPlaying, "Restore a finite item");
        check(state.Move(-1) == channel && state.Move(1) == null, "Next stops at the last item");
        check(loaded.Move(-1)?.Url == channel.Url && loaded.Move(1) == null,
            "Restoring playback keeps the end of the list");
        state.Start(channel, state.Queue, 0);
        check(state.Move(-1) == null && state.Move(1) == item, "Previous stops at the first item");
        var receiver = new FmdxReceiver("One", "", "", "", new Uri("https://example.org:8073/")).ToStation();
        var middleReceiver = receiver with { Name = "Two", Url = new Uri("https://example.net:8073/") };
        var third = receiver with { Name = "Three", Url = new Uri("https://example.com:8074/") };
        state.Start(middleReceiver, [third, middleReceiver, hls, item with { Url = new Uri("https://example.org/ignore?token=secret") }, receiver], 0);
        state.Remember(0, false);
        loaded = new DesktopSession(directory);
        loaded.RestoreList([channel, middleReceiver], loaded.Current!);
        check(!loaded.WasPlaying && loaded.Move(-1)?.Url == third.Url && loaded.Move(1)?.Url == receiver.Url &&
            loaded.Queue.Length == 3, "Restore a paused receiver's filtered list without signed or HLS links");
        check(!Directory.EnumerateFiles(directory, "Playback*.json").Any(file => File.ReadAllText(file).Contains("token=secret")),
            "Queue storage excludes expiring tokens");
        state.Start(channel, [channel], 0);
        check(state.SeekTarget(25) == null, "Live radio has no seek target");
        state.Remember(90, false);
        loaded = new DesktopSession(directory);
        check(!loaded.HasNeighbours, "A new single selection cannot inherit old neighbours");
        check(loaded.Position == 0 && !loaded.WasPlaying, "Live pause discards old audio");
        state.Start(item with { Url = new Uri("https://example.org/file?token=temporary") }, [], 2);
        state.Remember(2, true);
        check(new DesktopSession(directory).Current == null, "Never restore a signed query or a stale previous station");
        var episode = item with { IsPodcastEpisode = true, PodcastEpisodeKey = new string('A', 64) };
        var another = episode with { Url = new Uri("https://example.org/episode2.mp3"), PodcastEpisodeKey = new string('B', 64) };
        state.Start(episode, [episode, another, channel], 0);
        state.Remember(76, true);
        check(!new Preferences().AutoAdvance && state.AfterCompletion(false) == null && state.AfterCompletion(true) == another,
            "Advance only when enabled and a file follows");
        state.Start(another, state.Queue, 0);
        state.Remember(34, false);
        loaded = new DesktopSession(directory);
        check(loaded.ResumeAt(episode with { Url = new Uri("https://example.net/media?token=temporary") }) == 76 &&
            loaded.ResumeAt(another) == 34 && loaded.ResumeAt(channel) == 0, "Resume episodes independently by feed identity");
        check(loaded.AfterCompletion(true) == null && !loaded.IsPlayed(another), "Never auto-advance into radio or mark a pause played");
        loaded.Finish();
        state = new DesktopSession(directory);
        check(state.IsPlayed(another) && !state.IsPlayed(episode) && state.ResumeAt(another) == 0 &&
            state.ResumeAt(episode) == 76, "Finishing a restored episode clears only that position and marks it played");
        check(new ResultView(Order: ResultOrder.PlayedFirst).Apply([episode, another], isPlayed: state.IsPlayed)[0] == another &&
            new ResultView(Order: ResultOrder.UnplayedFirst).Apply([another, episode], isPlayed: state.IsPlayed)[0] == episode,
            "Sort episodes by completion");
        for (int i = 0; i < 100; i++)
        {
            var file = item with { Url = new Uri($"https://example.org/{i}.mp3"), PodcastEpisodeKey = null };
            state.Start(file, [], 0);
            state.Remember(i + 1, false);
        }
        loaded = new DesktopSession(directory);
        check(loaded.ResumeAt(episode) == 0 && loaded.IsPlayed(another) && loaded.ResumeAt(state.Current!) == 100,
            "Keep the latest hundred unfinished files separately from played episodes");
        check(PlayerKeys.Names.Length == 7 && PlayerKeys.Names[6] == "Show or hide StreamSift" &&
            PlayerKeys.Read(Enumerable.Repeat("None", 6).ToArray(), 6) == Keys.None,
            "Show or hide starts unassigned with existing hotkeys");
        check(!PlayerKeys.Valid(Keys.Control | Keys.Shift | Keys.N), "Reserve Open recordings folder");
        check(!PlayerKeys.Valid(Keys.Up) && !PlayerKeys.Valid(Keys.Control | Keys.Down) &&
            !PlayerKeys.Valid(Keys.Alt | Keys.F4) && !PlayerKeys.Valid(Keys.A) &&
            PlayerKeys.Valid(Keys.Control | Keys.Shift | Keys.F9), "Global hotkeys preserve normal navigation");
        foreach (var (key, name) in new[] { (Keys.OemMinus, "Minus"), (Keys.Oemplus, "Equals"),
            (Keys.Subtract, "NumPad Minus"), (Keys.Add, "NumPad Plus") })
        {
            var binding = Keys.Control | Keys.Alt | key;
            check(PlayerKeys.Valid(binding) && PlayerKeys.Read([binding.ToString()], 0) == binding &&
                PlayerKeys.Display(binding) == "Ctrl+Alt+" + name, $"Capture and restore Ctrl+Alt+{name}");
        }
        check(!PlayerKeys.Valid(Keys.OemMinus) && !PlayerKeys.Valid(Keys.Control | Keys.Oemplus) &&
            !PlayerKeys.Valid(Keys.Control | Keys.Alt | Keys.Delete), "Leave ordinary typing and system keys alone");
        foreach (var (key, name) in new[] { (Keys.PageUp, "Page Up"), (Keys.PageDown, "Page Down"),
            (Keys.Home, "Home"), (Keys.End, "End") })
        {
            var binding = Keys.Alt | Keys.Shift | key;
            check(PlayerKeys.Valid(binding) && PlayerKeys.Read([binding.ToString()], 0) == binding &&
                PlayerKeys.Display(binding) == "Alt+Shift+" + name, $"Capture and restore Alt+Shift+{name}");
            check(!PlayerKeys.Valid(key) && !PlayerKeys.Valid(Keys.Shift | key) &&
                !PlayerKeys.Valid(Keys.Control | Keys.Shift | key), $"Preserve {name} navigation and text selection");
        }
        var latency = new ReceiverOutput.Latency();
        long now = Environment.TickCount64;
        for (int i = 1; i <= 10; i++) latency.Observe(true, now + 2000 * i);
        check(latency.Target == 7, "Limit extra buffering after repeated starvation");
        for (int i = 1; i <= 10; i++) latency.Observe(false, now + 20000 + 16000 * i);
        check(latency.Target == 3, "Return to the short queue once stable");
        foreach (var (from, down, up) in new[] { (0, 0, 1), (1, 0, 2), (10, 9, 11), (19, 18, 20),
            (20, 19, 25), (22, 20, 27), (25, 20, 30), (99, 94, 100), (100, 95, 100) })
            check(PlaybackVolume.Step(from, false) == down && PlaybackVolume.Step(from, true) == up,
                $"Volume shortcut step at {from}%");
        int writes = 0, level = 0, failures = 0;
        var destination = Path.Combine(directory, "volume");
        var pending = new ReceiverVolumeSave(() =>
        {
            if (++writes == 1) throw new UnauthorizedAccessException();
            new Preferences(ReceiverVolume: level).Save(destination);
        }, () => failures++);
        Task latest = Task.CompletedTask;
        for (int i = 0; i < 150; i++)
        {
            level = i % 101;
            latest = pending.ScheduleAsync();
        }
        check(writes == 0, "Holding volume does not write preferences on each key repeat");
        await latest;
        check(writes == 2 && failures == 0 && Preferences.Load(destination).ReceiverVolume == level,
            "The last volume is saved after transient access denial");
        level = 25;
        latest = pending.ScheduleAsync();
        pending.Flush();
        await latest;
        check(writes == 3 && Preferences.Load(destination).ReceiverVolume == level,
            "Quitting during volume adjustment flushes once");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var fmSink = new Sink();
        using (var fm = new DirectReceiver(new SilentFm(), () => { }, (rate, channels, _) =>
            rate == 48000 && channels == 2 ? fmSink : throw new InvalidDataException()))
        {
            await fm.StartAsync(timeout.Token);
            check(fm.IsPlaying, "FM-DX plays non-seekable MP3 audio");
            var folder = Path.Combine(directory, "native-fm");
            fm.StartRecording(folder, "Auto");
            int target = fmSink.Writes.CurrentCount + 50;
            while (fmSink.Writes.CurrentCount < target) await Task.Delay(1, timeout.Token);
            fm.StopRecording();
            var encoded = File.ReadAllBytes(Directory.GetFiles(folder, "* to *.mp3").Single());
            var frame = new byte[384];
            frame[0] = 0xff; frame[1] = 0xfb; frame[2] = 0x94;
            check(encoded.Length > 0 && encoded.Chunk(frame.Length).All(block => block.SequenceEqual(frame)),
                "Auto preserves complete FM-DX frames without re-encoding");
            fm.StartRecording(folder, "Auto", -60);
            fm.StopRecording();
            check(Directory.GetFiles(folder, "* to *.wav").Length == 1, "Silence trimming needs decoded samples");
        }
        var source = new Source();
        var sink = new Sink();
        var other = new Sink();
        using var player = new DirectReceiver(source, () => { }, (_, _, device) => device switch
        {
            "" => sink, "second" => other, _ => throw new IOException("Unavailable output")
        });
        var ready = player.StartAsync(timeout.Token);
        check(!ready.IsCompleted && !player.IsPlaying, "Wait for PCM before changing receivers");
        source.Blocks.Release(2);
        await ready;
        await sink.Writes.WaitAsync(timeout.Token);
        await sink.Writes.WaitAsync(timeout.Token);
        check(player.IsPlaying && sink.Last.AsSpan(0, 4).SequenceEqual(new byte[] { 0x34, 0x12, 0xcd, 0xab }),
            "Direct playback preserves the two SDR channels");
        var original = sink.Last;
        var scheduled = Directory.CreateDirectory(Path.Combine(directory, "scheduled")).FullName;
        var due = DateTimeOffset.Now.AddMilliseconds(200);
        player.ScheduleRecording(new RecordingWindow(due, due.AddMilliseconds(350)), scheduled, "WAV", 0);
        check(player.Scheduled && !player.Recording && !Directory.EnumerateFiles(scheduled).Any(), "No early recording");
        while (!player.Recording) await Task.Delay(20, timeout.Token);
        while (player.Recording) await Task.Delay(20, timeout.Token);
        check(!player.Scheduled && Directory.GetFiles(scheduled).Length == 1 && player.IsPlaying, "Timer stops even during squelch");
        player.ScheduleRecording(new RecordingWindow(DateTimeOffset.Now.AddHours(1), DateTimeOffset.Now.AddHours(2)), scheduled, "WAV", 0);
        player.ToggleRecording();
        check(!player.Scheduled && !player.Recording, "Record cancels a pending timer");
        player.ConfigureOutput(50, "");
        source.Blocks.Release();
        await sink.Writes.WaitAsync(timeout.Token);
        check(BitConverter.ToInt16(sink.Last, 0) == 0x1234 / 2 &&
            BitConverter.ToInt16(sink.Last, 2) == unchecked((short)0xabcd) / 2, "Volume applies to both channels");
        player.ConfigureOutput(0, "second");
        var recordings = Directory.CreateDirectory(Path.Combine(directory, "source-level")).FullName;
        player.StartRecording(recordings, "Auto");
        source.Blocks.Release();
        await other.Writes.WaitAsync(timeout.Token);
        check(other.Last.All(b => b == 0), "Switch output and mute without disconnecting");
        player.ConfigureOutput(100, "unavailable");
        source.Blocks.Release();
        await other.Writes.WaitAsync(timeout.Token);
        check(player.IsPlaying && player.OutputError != null && other.Last.SequenceEqual(original),
            "Unavailable output keeps playback on the previous device");
        player.StopRecording();
        var path = Directory.GetFiles(recordings, "* to *.wav").Single();
        var bytes = File.ReadAllBytes(path);
        check(BitConverter.ToInt32(bytes, 24) == 12000 && BitConverter.ToInt16(bytes, 22) == 2 &&
            BitConverter.ToInt32(bytes, 40) == bytes.Length - 44 && bytes.AsSpan(44).SequenceEqual(original.Concat(original).ToArray()),
            "Volume and output changes leave the recording at source level");
        player.StartRecording(recordings);
        player.Dispose();
        var second = Directory.GetFiles(recordings, "* to *.wav").Single(file => file != path);
        check(!player.IsPlaying && second != path && File.ReadAllBytes(path).SequenceEqual(bytes) &&
            File.ReadAllBytes(second).Length == 44, "Stopping finalises recording without overwriting earlier files");
    }
}
