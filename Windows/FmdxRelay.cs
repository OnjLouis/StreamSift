using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;

namespace StreamSift;

internal sealed class FmdxRelay : IDisposable
{
    private static readonly TimeSpan PlayerWait = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan RequestWait = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan AudioWait = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan TitleRefresh = TimeSpan.FromSeconds(10);
    private const int MaxRequestBytes = 8192;
    internal const int MetadataInterval = 16 * 1024;
    private readonly string name;
    private readonly Func<CancellationToken, Task<string?>>? readTitle;
    private ReceiverAudioStream? primed;
    private volatile ISessionReceiverTuning? activeSession;
    private readonly bool kiwi;
    private readonly Action<bool>? playbackChanged;
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stop = new();
    private readonly Task processing;
    private int disposed;
    private bool audioStarted;
    private bool deliveringAudio;

    internal FmdxRelay(Func<CancellationToken, Task<ReceiverAudioStream>> openAudio, Action failed,
        string receiverName = "FM receiver", Func<CancellationToken, Task<string?>>? readTitle = null,
        ReceiverAudioStream? primed = null, Action<bool>? playbackChanged = null, bool kiwi = false,
        TimeSpan? initialPlayerWait = null)
    {
        name = new string(receiverName.Where(c => !char.IsControl(c)).Take(120).ToArray()).Trim();
        if (name.Length == 0) name = "FM receiver";
        this.readTitle = readTitle;
        this.primed = primed;
        this.playbackChanged = playbackChanged;
        this.kiwi = kiwi;
        listener.Start(backlog: 2);
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Address = new Uri($"http://127.0.0.1:{port}/{Guid.NewGuid():N}/{Uri.EscapeDataString(name)}.{(kiwi ? "flac" : "mp3")}");
        processing = RunAsync(openAudio, failed, initialPlayerWait ?? PlayerWait, stop.Token);
    }

    internal Uri Address { get; }
    internal string? EndReason { get; private set; }
    internal Station PlaylistEntry => new(name, Address, kiwi ? "FLAC" : "MP3", null, Address, false) { LocalOnly = true };
    internal bool IsPlaying => Volatile.Read(ref deliveringAudio) && Volatile.Read(ref disposed) == 0;
    internal ISessionReceiverTuning? PlayingSession => IsPlaying ? activeSession : null;

    private async Task RunAsync(Func<CancellationToken, Task<ReceiverAudioStream>> openAudio, Action failed,
        TimeSpan initialPlayerWait, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
                // Bound the initial handoff. Once played, the URL stays usable while the desktop player is paused.
                if (!audioStarted) wait.CancelAfter(initialPlayerWait);
                using var player = await listener.AcceptTcpClientAsync(wait.Token).ConfigureAwait(false);
                player.NoDelay = true;
                if (!await ServeAsync(player.GetStream(), openAudio, failed, token).ConfigureAwait(false)) break;
            }
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException) { }
        finally
        {
            primed?.Dispose();
            listener.Stop();
            if (!audioStarted && !token.IsCancellationRequested) failed();
        }
    }

    private async Task<bool> ServeAsync(NetworkStream output, Func<CancellationToken, Task<ReceiverAudioStream>> openAudio,
        Action failed, CancellationToken token)
    {
        PlayerRequest? playerRequest;
        try
        {
            using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
            request.CancelAfter(RequestWait);
            playerRequest = await ReadRequestAsync(output, request.Token).ConfigureAwait(false);
            if (playerRequest == null)
            {
                await output.WriteAsync("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(),
                    request.Token).ConfigureAwait(false);
                return true;
            }
            if (playerRequest.HeadOnly)
            {
                await output.WriteAsync(AudioResponse(playerRequest), request.Token).ConfigureAwait(false);
                return true;
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException) { return true; }

        using var read = CancellationTokenSource.CreateLinkedTokenSource(token);
        read.CancelAfter(AudioWait);
        ReceiverAudioStream? audio = null;
        var buffer = new byte[8192];
        int count;
        try
        {
            audio = primed;
            primed = null;
            audio ??= await openAudio(read.Token).ConfigureAwait(false);
            count = await audio.ReadAsync(buffer, read.Token).ConfigureAwait(false);
            if (count == 0) throw new EndOfStreamException();
        }
        catch (Exception e) when (e is HttpRequestException or IOException or InvalidDataException or
            WebSocketException or OperationCanceledException)
        {
            if (e is InvalidDataException { Message: KiwiAudio.BusyMessage }) EndReason = KiwiAudio.BusyMessage;
            audio?.Dispose();
            if (!token.IsCancellationRequested)
            {
                if (audioStarted) failed();
                try
                {
                    await output.WriteAsync("HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(),
                        token).ConfigureAwait(false);
                }
                catch (IOException) { }
            }
            return false;
        }

        using (audio)
        using (var metadata = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            bool receiverEnded = false;
            try
            {
                await output.WriteAsync(AudioResponse(playerRequest), read.Token).ConfigureAwait(false);
                string title = name;
                var schedule = kiwi && playerRequest.Metadata ? new ScheduleTitle() : null;
                int remaining = MetadataInterval;
                long pollAfter = Environment.TickCount64 + (long)TitleRefresh.TotalMilliseconds;
                Task<string?>? pendingTitle = playerRequest.Metadata && readTitle != null ? ReadTitleAsync(metadata.Token) : null;
                while (count > 0)
                {
                    read.CancelAfter(AudioWait);
                    if (!playerRequest.Metadata)
                        await output.WriteAsync(buffer.AsMemory(0, count), read.Token).ConfigureAwait(false);
                    else
                    {
                        int offset = 0;
                        while (offset < count)
                        {
                            int chunk = Math.Min(remaining, count - offset);
                            await output.WriteAsync(buffer.AsMemory(offset, chunk), read.Token).ConfigureAwait(false);
                            offset += chunk;
                            remaining -= chunk;
                            if (remaining != 0) continue;
                            if (pendingTitle is { IsCompletedSuccessfully: true })
                            {
                                title = pendingTitle.Result ?? name;
                                pendingTitle = null;
                            }
                            if (pendingTitle == null && readTitle != null && Environment.TickCount64 >= pollAfter)
                            {
                                pollAfter = Environment.TickCount64 + (long)TitleRefresh.TotalMilliseconds;
                                pendingTitle = ReadTitleAsync(metadata.Token);
                            }
                            if (schedule != null && audio is ISessionReceiverTuning session)
                                title = schedule.Read(session.Frequency, session.Mode.ToString()) ?? name;
                            await output.WriteAsync(TitleBlock(title), read.Token).ConfigureAwait(false);
                            remaining = MetadataInterval;
                        }
                    }
                    if (!deliveringAudio)
                    {
                        activeSession = audio as ISessionReceiverTuning;
                        audioStarted = true;
                        Volatile.Write(ref deliveringAudio, true);
                        playbackChanged?.Invoke(true);
                    }
                    // A mode change can start while this read is pending. Dream may take time to lock.
                    read.CancelAfter(audio is OpenWebRxAudio { Controls.DrmAvailable: true }
                        ? OpenWebRxAudio.DrmAudioWait : AudioWait);
                    count = await audio.ReadAsync(buffer, read.Token).ConfigureAwait(false);
                }
                receiverEnded = true;
            }
            catch (InvalidDataException e)
            {
                if (e.Message == KiwiAudio.BusyMessage) EndReason = KiwiAudio.BusyMessage;
                receiverEnded = true;
            }
            catch (Exception e) when (e is IOException or WebSocketException or OperationCanceledException) { }
            finally
            {
                metadata.Cancel();
                activeSession = null;
                if (deliveringAudio)
                {
                    Volatile.Write(ref deliveringAudio, false);
                    playbackChanged?.Invoke(false);
                }
            }
            // A Kiwi can end a listening slot due to the operator's policy or time limit.
            if (kiwi && receiverEnded) return false;
        }
        return true;
    }

    private byte[] AudioResponse(PlayerRequest request) => Encoding.Latin1.GetBytes(
        $"HTTP/1.1 200 OK\r\nContent-Type: {(kiwi ? "audio/flac" : "audio/mpeg")}\r\nCache-Control: no-store\r\nConnection: close\r\nicy-name: {name}\r\n" +
        (request.Metadata ? $"icy-metaint: {MetadataInterval}\r\n" : "") + "\r\n");

    private static byte[] TitleBlock(string title)
    {
        var clean = new string(title.Where(c => !char.IsControl(c)).Take(180).ToArray()).Replace("'", "’");
        byte[] text = Encoding.UTF8.GetBytes($"StreamTitle='{clean}';");
        var frame = new byte[1 + (text.Length + 15) / 16 * 16];
        frame[0] = (byte)((frame.Length - 1) / 16);
        text.CopyTo(frame, 1);
        return frame;
    }

    private async Task<string?> ReadTitleAsync(CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try { return await readTitle!(timeout.Token).ConfigureAwait(false); }
        catch (Exception e) when (e is OperationCanceledException or HttpRequestException or IOException or
            InvalidDataException or System.Text.Json.JsonException or ObjectDisposedException) { return null; }
    }

    private async Task<PlayerRequest?> ReadRequestAsync(NetworkStream stream, CancellationToken token)
    {
        byte[] buffer = new byte[MaxRequestBytes];
        int used = 0;
        while (used < buffer.Length)
        {
            int count = await stream.ReadAsync(buffer.AsMemory(used), token).ConfigureAwait(false);
            if (count == 0) return null;
            used += count;
            int end = buffer.AsSpan(0, used).IndexOf("\r\n\r\n"u8);
            if (end < 0) continue;
            var headers = Encoding.ASCII.GetString(buffer, 0, end).Split("\r\n", StringSplitOptions.None);
            return ParseRequest(headers);
        }
        return null;
    }

    private PlayerRequest? ParseRequest(string[] headers)
    {
        var request = headers[0].Split(' ');
        if (request is not [("GET" or "HEAD"), var path, ("HTTP/1.0" or "HTTP/1.1")] ||
            path != Address.AbsolutePath)
            return null;
        var hosts = headers.Skip(1).Where(line => line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase)).ToArray();
        bool correctHost = hosts.Length == 0 && request[2] == "HTTP/1.0" ||
            hosts.Length == 1 && hosts[0][5..].Trim() == Address.Authority;
        if (!correctHost) return null;
        bool metadata = headers.Skip(1).Any(line => line.StartsWith("Icy-MetaData:", StringComparison.OrdinalIgnoreCase) &&
            line["Icy-MetaData:".Length..].Trim() == "1");
        // foobar2000 requests ICY but needs an uninterrupted native FLAC stream for SDRs.
        bool nativeFlac = kiwi && headers.Skip(1).Any(line =>
            line.StartsWith("User-Agent: foobar2000/", StringComparison.OrdinalIgnoreCase));
        return new(request[0] == "HEAD", metadata && !nativeFlac);
    }

    private sealed record PlayerRequest(bool HeadOnly, bool Metadata);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        stop.Cancel();
        _ = processing.ContinueWith(_ => stop.Dispose(), TaskScheduler.Default);
    }
}
