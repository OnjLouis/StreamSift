using System.Diagnostics;
using System.Text;

namespace StreamSift;

// Only the app opens network connections. The optional decoder gets audio bytes on stdin.
internal class MediaInput : ReceiverAudioStream
{
    private readonly HttpClient client;
    private readonly HttpResponseMessage response;
    private readonly Stream body;
    private readonly int interval;
    private int left;
    internal string? Title { get; private set; }
    internal bool Finite { get; }
    private volatile int duration;
    internal int? Duration => duration > 0 ? duration : null;

    // The decoder reads a pipe, so it cannot infer the duration from the file size.
    internal static int WaveSeconds(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 12 || !bytes[..4].SequenceEqual("RIFF"u8) || !bytes[8..12].SequenceEqual("WAVE"u8)) return 0;
        uint rate = 0;
        for (int offset = 12; offset <= bytes.Length - 8;)
        {
            var chunk = bytes[offset..];
            uint length = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            if (chunk[..4].SequenceEqual("data"u8) && rate > 0 && length != uint.MaxValue)
            {
                long seconds = (length + (long)rate / 2) / rate;
                return seconds is > 0 and <= 604800 ? (int)seconds : 0;
            }
            if (length > chunk.Length - 8) break;
            if (chunk[..4].SequenceEqual("fmt "u8) && length >= 16)
                rate = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(chunk[16..]);
            offset += 8 + (int)length + (int)(length & 1);
        }
        return 0;
    }
    internal bool Ended { get; private set; }

    private MediaInput(HttpClient client, HttpResponseMessage response, Stream body, bool finite)
    {
        this.client = client;
        this.response = response;
        this.body = body;
        Finite = finite;
        if (response.Headers.TryGetValues("icy-metaint", out var values) &&
            int.TryParse(values.FirstOrDefault(), out int bytes) && bytes > 0) left = interval = bytes;
    }

    internal static async Task<MediaInput> OpenAsync(Station item, CancellationToken token)
    {
        if (!LocalMedia.TryPlaybackAddress(item, out var url)) throw new InvalidDataException("Invalid playback address.");
        var client = item.LocalOnly ? PublicNetwork.CreateLocalClient(url) : PublicNetwork.CreateClient(!item.IsTrack && !item.IsHls);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("StreamSift/1.5");
        HttpResponseMessage? response = null;
        try
        {
            response = await Fetch(client, url, token).ConfigureAwait(false);
            string mime = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() ?? "";
            bool hls = item.IsHls || url.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) ||
                mime.Contains("mpegurl");
            // The playlist reader consumes the first response itself.
            var body = hls ? Stream.Null : await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            if (!hls && (mime is "audio/mpeg" or "audio/mp3" || item.Format.ToUpperInvariant() is "MP3" or "MP2" ||
                url.AbsolutePath.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase)))
                return new MediaInput(client, response, body, item.IsTrack);
            return new Decoded(client, response, body, item.IsTrack, hls);
        }
        catch { response?.Dispose(); client.Dispose(); throw; }
    }

    private static async Task<HttpResponseMessage> Fetch(HttpClient client, Uri url, CancellationToken token)
    {
        for (int i = 0; i < 7; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            var reply = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (reply.IsSuccessStatusCode) return reply;
            using (reply)
            {
                if ((int)reply.StatusCode is not (301 or 302 or 303 or 307 or 308) ||
                    reply.Headers.Location is not Uri location || !Uri.TryCreate(url, location, out var next) ||
                    next.Scheme is not ("http" or "https") || next.UserInfo.Length != 0)
                    throw new IOException("The audio server did not return audio.");
                url = next;
            }
        }
        throw new IOException("Too many audio redirects.");
    }

    protected override async ValueTask<int> ReadAudioAsync(Memory<byte> buffer, CancellationToken token)
    {
        if (interval > 0)
        {
            if (left == 0)
            {
                var length = new byte[1];
                if (await body.ReadAsync(length, token).ConfigureAwait(false) == 0) return 0;
                if (length[0] != 0)
                {
                    var bytes = new byte[length[0] * 16];
                    for (int offset = 0; offset < bytes.Length;)
                    {
                        int n = await body.ReadAsync(bytes.AsMemory(offset), token).ConfigureAwait(false);
                        if (n == 0) throw new EndOfStreamException();
                        offset += n;
                    }
                    string text = Encoding.UTF8.GetString(bytes);
                    const string field = "StreamTitle='";
                    int start = text.IndexOf(field, StringComparison.OrdinalIgnoreCase);
                    if (start >= 0)
                    {
                        start += field.Length;
                        int end = text.IndexOf("';", start, StringComparison.Ordinal);
                        if (end >= start) Title = new string(text[start..end].Where(c => !char.IsControl(c)).Take(256).ToArray()).Trim();
                    }
                }
                left = interval;
            }
            buffer = buffer[..Math.Min(left, buffer.Length)];
        }
        int read = await body.ReadAsync(buffer, token).ConfigureAwait(false);
        if (interval > 0) left -= read;
        if (read == 0) Ended = true;
        return read;
    }

    public override void Dispose()
    {
        response.Dispose();
        client.Dispose();
    }

    private sealed class Decoded : MediaInput, IReceiverPcm
    {
        public int Rate => 48000;
        public int Channels => 2;
        private readonly Process decoder;
        private readonly CancellationTokenSource stop = new();
        private readonly Task pump;
        private int disposed;

        internal Decoded(HttpClient client, HttpResponseMessage response, Stream body, bool finite, bool hls)
            : base(client, response, body, finite)
        {
            var exe = AudioRecording.EncoderPath;
            if (exe == null) throw new InvalidDataException("This format needs FFmpeg. Use Send to external player or install FFmpeg.");
            decoder = Process.Start(new ProcessStartInfo(exe,
                "-nostdin -hide_banner -loglevel error -protocol_whitelist pipe -format_whitelist aac,ac3,asf,flac,matroska,webm,mov,mp4,m4a,3gp,3g2,mj2,mp3,mpegts,ogg,wav,aiff,wv,ape,amr,mpc,mpc8 -probesize 262144 -analyzeduration 1000000 -i pipe:0 -map 0:a:0 -vn -sn -dn -ac 2 -ar 48000 -f s16be pipe:1")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            }) ?? throw new IOException("Cannot open decoder.");
            decoder.BeginErrorReadLine();
            pump = Pump(hls, stop.Token);
        }

        private async Task Pump(bool hls, CancellationToken token)
        {
            using var input = decoder.StandardInput.BaseStream;
            if (hls) { await Segments(input, token).ConfigureAwait(false); return; }
            byte[] buffer = new byte[16384];
            byte[]? header = Finite ? new byte[65536] : null;
            int collected = 0;
            while (true)
            {
                int n = await ReadAudioAsync(buffer, token).ConfigureAwait(false);
                if (n == 0) return;
                if (header != null)
                {
                    int take = Math.Min(n, header.Length - collected);
                    Array.Copy(buffer, 0, header, collected, take);
                    collected += take;
                    duration = WaveSeconds(header.AsSpan(0, collected));
                    if (duration > 0 || collected == header.Length || collected >= 4 && !header.AsSpan(0, 4).SequenceEqual("RIFF"u8))
                        header = null;
                }
                await input.WriteAsync(buffer.AsMemory(0, n), token).ConfigureAwait(false);
            }
        }

        private async Task Segments(Stream output, CancellationToken token)
        {
            var playlist = response;
            var recent = new Queue<Uri>();
            Uri? initialisation = null;
            int depth = 0;
            while (true)
            {
                var origin = playlist.RequestMessage!.RequestUri!;
                string[] lines;
                using (playlist)
                {
                    using var cancel = token.Register(playlist.Dispose);
                    await playlist.Content.LoadIntoBufferAsync(1024 * 1024).WaitAsync(token).ConfigureAwait(false);
                    lines = (await playlist.Content.ReadAsStringAsync(token).ConfigureAwait(false))
                        .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                }
                if (lines.Length == 0 || lines[0] != "#EXTM3U" || lines.Any(l => l.StartsWith("#EXT-X-KEY:") ||
                    l.StartsWith("#EXT-X-BYTERANGE:"))) throw new InvalidDataException("Unsupported or protected HLS playlist.");
                var urls = lines.Where(l => !l.StartsWith('#')).Select(l => new Uri(origin, l)).ToArray();
                if (urls.Length == 0 || urls.Any(u => u.Scheme is not ("http" or "https") || u.UserInfo.Length > 0))
                    throw new InvalidDataException("Invalid HLS playlist.");
                if (lines.Any(l => l.StartsWith("#EXT-X-STREAM-INF:")))
                {
                    if (++depth > 3) throw new InvalidDataException("Too many nested playlists.");
                    playlist = await Fetch(client, urls[0], token).ConfigureAwait(false);
                    continue;
                }
                bool final = lines.Contains("#EXT-X-ENDLIST");
                async Task Copy(Uri address)
                {
                    using var segment = await Fetch(client, address, token).ConfigureAwait(false);
                    await segment.Content.CopyToAsync(output, token).ConfigureAwait(false);
                }
                if (lines.FirstOrDefault(l => l.StartsWith("#EXT-X-MAP:URI=\""))?.Split('"') is [_, var map, ..])
                {
                    var address = new Uri(origin, map);
                    if (address.Scheme is not ("http" or "https") || address.UserInfo.Length != 0) throw new InvalidDataException();
                    if (initialisation != address) await Copy(address).ConfigureAwait(false);
                    initialisation = address;
                }
                foreach (var segment in final ? urls : urls.TakeLast(3))
                {
                    if (recent.Contains(segment)) continue;
                    await Copy(segment).ConfigureAwait(false);
                    recent.Enqueue(segment);
                    if (recent.Count > 32) recent.Dequeue();
                }
                if (final) { Ended = true; return; }
                await Task.Delay(2000, token).ConfigureAwait(false);
                playlist = await Fetch(client, origin, token).ConfigureAwait(false);
            }
        }

        public async ValueTask<int> ReadPcmAsync(Memory<byte> buffer, CancellationToken token)
        {
            int count = 0;
            while (count < buffer.Length)
            {
                int n = await decoder.StandardOutput.BaseStream.ReadAsync(buffer[count..], token).ConfigureAwait(false);
                if (n == 0)
                {
                    if (!pump.IsCompleted && decoder.HasExited && decoder.ExitCode != 0)
                        throw new InvalidDataException("Unsupported audio. Try Send to external player.");
                    await pump.WaitAsync(token).ConfigureAwait(false);
                    if (count == 0) return 0;
                    buffer[count..].Span.Clear();
                    return buffer.Length;
                }
                count += n;
            }
            return count;
        }

        public override void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            stop.Cancel();
            base.Dispose();
            if (!decoder.HasExited && !decoder.WaitForExit(250)) try { decoder.Kill(); } catch (InvalidOperationException) { }
            decoder.Dispose();
            _ = pump.ContinueWith(t => { _ = t.Exception; stop.Dispose(); }, TaskScheduler.Default);
        }
    }
}
