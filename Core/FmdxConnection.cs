#if NET7_0_OR_GREATER
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;

namespace StreamSift;

internal sealed class FmdxConnection(WebSocket socket, IDisposable transport, HttpResponseMessage? response = null) : IDisposable
{
    internal WebSocket Socket { get; } = socket;

    internal static async Task<FmdxConnection> OpenAsync(FmdxReceiver receiver, string channel, CancellationToken token)
    {
        var endpoint = FmdxAudio.SocketAddress(receiver, channel);
        string origin = receiver.Address.GetLeftPart(UriPartial.Authority);
        if (receiver.Local)
            return await UpgradeAsync(PublicNetwork.CreateLocalClient(receiver.Address), endpoint, origin, token,
                allowPlaintext: true, local: true).ConfigureAwait(false);
#if NET6_0
        return await UpgradeAsync(PublicNetwork.CreateClient(), endpoint, origin, token,
            allowPlaintext: receiver.Address.Scheme == Uri.UriSchemeHttp).ConfigureAwait(false);
#else
        var invoker = PublicNetwork.CreateWebSocketInvoker();
        var socket = new ClientWebSocket();
        try
        {
            socket.Options.SetRequestHeader("Origin", origin);
            await socket.ConnectAsync(endpoint, invoker, token).ConfigureAwait(false);
            return new FmdxConnection(socket, invoker);
        }
        catch
        {
            socket.Dispose();
            invoker.Dispose();
            throw;
        }
#endif
    }

    // .NET 6 cannot pass our public-address HTTP handler to ClientWebSocket.
    // Use that same handler for the WebSocket upgrade, then let .NET handle WebSocket frames.
    private const string WebSocketAcceptGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
    internal static async Task<FmdxConnection> UpgradeAsync(HttpClient client, Uri endpoint, string? origin,
        CancellationToken token, bool allowPlaintext = false, bool local = false)
    {
        HttpResponseMessage? response = null;
        try
        {
            var url = new UriBuilder(endpoint) { Scheme = endpoint.Scheme == "wss" ? "https" : "http" }.Uri.AbsoluteUri;
            if ((endpoint.Scheme != "wss" && !(allowPlaintext && endpoint.Scheme == "ws")) ||
                !(local ? LocalMedia.TryInput(url, out var address) : PublicNetwork.TryUrl(url, null, out address)))
                throw new WebSocketException(WebSocketError.InvalidMessageType, "The receiver has an invalid connection address.");

            using var request = new HttpRequestMessage(HttpMethod.Get, address) { Version = HttpVersion.Version11 };
            string key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
            request.Headers.Connection.Add("Upgrade");
            request.Headers.Upgrade.ParseAdd("websocket");
            if (origin != null) request.Headers.Add("Origin", origin);
            else request.Headers.UserAgent.ParseAdd("StreamSift");
            request.Headers.Add("Sec-WebSocket-Version", "13");
            request.Headers.Add("Sec-WebSocket-Key", key);
            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            // RFC 6455 requires SHA-1 on the nonce and fixed GUID to validate this upgrade.
            string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + WebSocketAcceptGuid)));
            if (response.StatusCode != HttpStatusCode.SwitchingProtocols ||
                !response.Headers.Connection.Contains("Upgrade", StringComparer.OrdinalIgnoreCase) ||
                !response.Headers.Upgrade.Any(protocol => protocol.Version == null &&
                    protocol.Name.Equals("websocket", StringComparison.OrdinalIgnoreCase)) ||
                !response.Headers.TryGetValues("Sec-WebSocket-Accept", out var received) ||
                !received.SequenceEqual([accept], StringComparer.Ordinal) ||
                response.Headers.Contains("Sec-WebSocket-Protocol") || response.Headers.Contains("Sec-WebSocket-Extensions") ||
                response.Content.Headers.ContentEncoding.Count != 0)
                throw new WebSocketException(WebSocketError.HeaderError, "The receiver did not confirm a WebSocket connection.");

            var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            if (!stream.CanRead || !stream.CanWrite)
                throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely);
            return new FmdxConnection(WebSocket.CreateFromStream(stream, isServer: false,
                subProtocol: null, keepAliveInterval: TimeSpan.FromSeconds(30)), client, response);
        }
        catch
        {
            response?.Dispose();
            client.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        Socket.Dispose();
        response?.Dispose();
        transport.Dispose();
    }
}
#endif
