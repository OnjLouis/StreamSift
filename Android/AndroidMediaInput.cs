using System.Net;
using System.Net.Http.Headers;

namespace StreamSift.Mobile;

internal sealed class AndroidMediaInput : IDisposable
{
    private static readonly HttpClient Client = PublicNetwork.CreateByteRangeClient();
    private static readonly HttpClient LocalClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(3)
    });
    private static readonly TimeSpan NetworkLimit = TimeSpan.FromSeconds(8);
    private readonly HttpResponseMessage response;
    private HttpClient? localRadio;
    private readonly Stream stream;
    private long? remaining;

    private AndroidMediaInput(HttpResponseMessage response, Stream stream, Uri address, long? total, long? length)
    {
        this.response = response;
        this.stream = stream;
        Address = response.RequestMessage?.RequestUri ?? address;
        Total = total;
        Length = remaining = length;
    }

    internal Uri Address { get; }
    internal long? Total { get; }
    internal long? Length { get; }

    internal IEnumerable<KeyValuePair<string, IEnumerable<string>>> Headers =>
        response.Headers.Concat(response.Content.Headers);

    internal static AndroidMediaInput Open(Uri address, long offset, long? length, bool icy, CancellationToken token,
        bool allowHttpRadio = false, Uri? privateRelay = null) =>
        OpenAsync(Client, address, offset, length, icy, token, allowHttpRadio, privateRelay).GetAwaiter().GetResult();

    internal static async Task<AndroidMediaInput> OpenAsync(HttpClient client, Uri address, long offset,
        long? length, bool icy, CancellationToken token, bool allowHttpRadio = false, Uri? privateRelay = null)
    {
        if (offset < 0 || length is <= 0 || (length.HasValue && length.Value - 1 > long.MaxValue - offset))
            throw new IOException("Invalid audio byte range.");
        var range = offset == 0 && length == null ? null :
            new RangeHeaderValue(offset, length.HasValue ? offset + (length.Value - 1) : null);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(NetworkLimit);
        if (privateRelay == address && address.AbsolutePath.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase) &&
            LocalMedia.TryInput(address.AbsoluteUri, out _))
        {
            if (offset != 0) throw new IOException("Live DAB radio cannot seek.");
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
            startup.CancelAfter(TimeSpan.FromSeconds(22));
            var radio = PublicNetwork.CreateLocalClient(address);
            HttpResponseMessage? live = null;
            try
            {
                live = await radio.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, startup.Token).ConfigureAwait(false);
                live.EnsureSuccessStatusCode();
                if (!PublicLiveRadio.IsAudio(live.Content.Headers.ContentType?.MediaType))
                    throw new IOException("Expected live DAB audio.");
                var body = await live.Content.ReadAsStreamAsync(startup.Token).ConfigureAwait(false);
                return new AndroidMediaInput(live, body, address, null, null) { localRadio = radio };
            }
            catch { live?.Dispose(); radio.Dispose(); throw; }
        }
        var response = privateRelay == address && address.Host == "127.0.0.1"
            ? await OpenPrivateRelayAsync(address, icy, deadline.Token).ConfigureAwait(false)
            : allowHttpRadio
                ? await PublicLiveRadio.OpenAsync(client, address, deadline.Token, icy, range).ConfigureAwait(false)
                : await PublicMediaResponse.OpenAsync(client, address, deadline.Token, icy, range).ConfigureAwait(false);
        try
        {
            var content = response.Content.Headers;
            var contentRange = content.ContentRange;
            if (range != null && response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable &&
                contentRange is { Unit: "bytes", HasRange: false, Length: long end } && end == offset)
                return new AndroidMediaInput(response, Stream.Null, address, end, 0);

            response.EnsureSuccessStatusCode();
            if (offset == 0 && privateRelay == null) CastStation.Observe(address, content.ContentType?.MediaType);
            if (content.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
                throw new IOException("Encoded audio byte ranges are unsupported.");

            long? total;
            long? available;
            long skip = 0;
            if (response.StatusCode == HttpStatusCode.PartialContent)
            {
                if (contentRange is not { Unit: "bytes", From: long from, To: long to } ||
                    from != offset || to < from || to - from == long.MaxValue ||
                    (contentRange.Length is long maximum && to >= maximum) ||
                    (range?.Ranges.Single().To is long last && to > last))
                    throw new IOException("The audio server returned a different byte range.");
                total = contentRange.Length;
                available = to - from + 1;
                if (content.ContentLength is long advertised && advertised != available)
                    throw new IOException("The audio byte range length is invalid.");
            }
            else if (response.StatusCode == HttpStatusCode.OK)
            {
                total = content.ContentLength;
                if (total is long size && offset > size)
                    throw new IOException("The requested audio position is past the end.");
                available = total - offset;
                skip = offset;
            }
            else
                throw new IOException("The audio server did not return media bytes.");

            if (length is long requested)
                available = available is long bytes ? Math.Min(bytes, requested) : requested;
            var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            if (skip > 0)
            {
                byte[] scratch = new byte[65536];
                while (skip > 0)
                {
                    int read = await stream.ReadAsync(scratch.AsMemory(0, (int)Math.Min(skip, scratch.Length)),
                        deadline.Token).ConfigureAwait(false);
                    if (read == 0) throw new IOException("The requested audio position is past the end.");
                    skip -= read;
                }
            }
            return new AndroidMediaInput(response, stream, address, total, available);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private static async Task<HttpResponseMessage> OpenPrivateRelayAsync(Uri address, bool icy, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        if (icy) request.Headers.TryAddWithoutValidation("Icy-MetaData", "1");
        return await LocalClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
    }

    internal int Read(Memory<byte> buffer, CancellationToken token)
    {
        int limit = (int)Math.Min(buffer.Length, remaining ?? buffer.Length);
        if (limit == 0) return 0;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(NetworkLimit);
        int count = stream.ReadAsync(buffer[..limit], deadline.Token).AsTask().GetAwaiter().GetResult();
        remaining -= count;
        return count;
    }

    public void Dispose() { response.Dispose(); localRadio?.Dispose(); }
}
