using System.Net;
using System.Net.Sockets;

namespace StreamSift;

public static class PublicNetwork
{
    private static readonly byte[] WellKnownNat64Prefix = IPAddress.Parse("64:ff9b::").GetAddressBytes()[..12];

    public static bool TryUrl(string text, Uri? parent, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(text) || text.Length > 4096 ||
            text.Any(c => char.IsControl(c) || c == '\\')) return false;
        if (!(parent == null ? Uri.TryCreate(text.Trim(), UriKind.Absolute, out var parsed)
                            : Uri.TryCreate(parent, text.Trim(), out parsed))) return false;
        if (parsed.Scheme is not ("https" or "http") || parsed.UserInfo.Length != 0 ||
            parsed.HostNameType == UriHostNameType.Unknown || parsed.IsLoopback) return false;
        var host = parsed.IdnHost.TrimEnd('.');
        if (parsed.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6)
        {
            if (!IPAddress.TryParse(host.Trim('[', ']'), out var ip) || !IsPublic(ip)) return false;
        }
        else if (!host.Contains('.') || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
                 host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".lan", StringComparison.OrdinalIgnoreCase) ||
                 host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase) ||
                 host.EndsWith(".home.arpa", StringComparison.OrdinalIgnoreCase)) return false;
        if (IsDiFm(parsed) && IsDiFmSubscriberRoute(parsed)) return false;
        uri = new UriBuilder(parsed) { Fragment = "" }.Uri;
        return true;
    }

    internal static bool IsDiFm(Uri address)
    {
        var host = address.IdnHost.TrimEnd('.');
        return host == "di.fm" || host.EndsWith(".di.fm", StringComparison.Ordinal);
    }

    private static bool IsDiFmSubscriberRoute(Uri address)
    {
        var label = address.IdnHost.Split('.')[0];
        return (label.StartsWith("prem", StringComparison.Ordinal) && label.Length > 4 && label[4..].All(Ascii.IsDigit)) ||
            Uri.UnescapeDataString(address.AbsolutePath).StartsWith("/premium", StringComparison.OrdinalIgnoreCase) ||
            address.Query.TrimStart('?').Split('&').Any(field =>
                Uri.UnescapeDataString(field.Split('=', 2)[0]).Equals("listen_key", StringComparison.OrdinalIgnoreCase));
    }

    public static bool TryInput(string text, out Uri uri)
    {
        text = text.Trim();
        if (!text.Contains("://", StringComparison.Ordinal)) text = "https://" + text;
        return TryUrl(text, null, out uri);
    }

    public static bool IsPublic(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        var b = ip.GetAddressBytes();
        if (b.Length == 4)
        {
            return b[0] != 0 && b[0] != 10 && b[0] != 127 && b[0] < 224 &&
                !(b[0] == 100 && b[1] is >= 64 and <= 127) &&
                !(b[0] == 169 && b[1] == 254) && !(b[0] == 172 && b[1] is >= 16 and <= 31) &&
                !(b[0] == 192 && (b[1] == 168 || (b[1] == 0 && b[2] is 0 or 2) || (b[1] == 88 && b[2] == 99))) &&
                !(b[0] == 198 && (b[1] is 18 or 19 || (b[1] == 51 && b[2] == 100))) &&
                !(b[0] == 203 && b[1] == 0 && b[2] == 113);
        }
        // Only global unicast IPv6; reject transition, documentation and special-purpose ranges.
        return (b[0] & 0xe0) == 0x20 && !(b[0] == 0x20 && (b[1] == 2 ||
            (b[1] == 1 && (b[2] < 2 || (b[2] == 0x0d && b[3] == 0xb8))))) &&
            !(b[0] == 0x3f && b[1] == 0xff);
    }

    internal static bool IsPublicDnsAddress(IPAddress address)
    {
        // A DNS64 answer can route a public IPv4 destination through the RFC 6052 prefix.
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            Span<byte> bytes = stackalloc byte[16];
            if (address.TryWriteBytes(bytes, out _) && bytes.StartsWith(WellKnownNat64Prefix))
                return IsPublic(new IPAddress(bytes[WellKnownNat64Prefix.Length..]));
        }

        return IsPublic(address);
    }

    public static HttpClient CreateClient() => CreateClient(readStreamTitles: false);

    public static HttpClient CreateLocalClient(Uri origin)
    {
        if (!LocalMedia.TryInput(origin.AbsoluteUri, out var local))
            throw new ArgumentException("Expected an explicit local address.", nameof(origin));
        var handler = CreateHandler(DecompressionMethods.None);
        handler.ConnectCallback = (context, token) =>
            !context.DnsEndPoint.Host.Equals(local.IdnHost.Trim('[', ']'), StringComparison.OrdinalIgnoreCase) ||
            context.DnsEndPoint.Port != local.Port || context.InitialRequestMessage.RequestUri is not Uri requested ||
            !LocalMedia.SameOrigin(local, requested)
                ? ValueTask.FromException<Stream>(new HttpRequestException("The request leaves the selected local server."))
                : ConnectChecked(context, LocalMedia.IsLocalAddress, token);
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public static HttpClient CreateClient(bool readStreamTitles) =>
        CreateClient(readStreamTitles, DecompressionMethods.All);

    public static HttpClient CreateByteRangeClient()
    {
        var client = CreateClient(false, DecompressionMethods.None);
        client.DefaultRequestHeaders.AcceptEncoding.ParseAdd("identity");
        return client;
    }

    private static HttpClient CreateClient(bool readStreamTitles, DecompressionMethods decompression)
    {
        var client = new HttpClient(CreateHandler(decompression)) { Timeout = Timeout.InfiniteTimeSpan };
        if (readStreamTitles) client.DefaultRequestHeaders.TryAddWithoutValidation(IcyScanTitle.RequestHeader, "1");
        return client;
    }

#if NET7_0_OR_GREATER
    internal static HttpMessageInvoker CreateWebSocketInvoker() => new(CreateHandler(DecompressionMethods.All));
#endif

    private static SocketsHttpHandler CreateHandler(DecompressionMethods decompression) => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            AutomaticDecompression = decompression,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            MaxResponseHeadersLength = 32,
            MaxResponseDrainSize = 0,
#if NET6_0
            SslOptions = new System.Net.Security.SslClientAuthenticationOptions
            {
                EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12
            },
#endif
            ConnectCallback = Connect
        };

    internal static async Task<bool> ArePublicMediaHostsAsync(string[] hosts, CancellationToken token)
    {
        try
        {
            foreach (string host in hosts)
            {
                var addresses = await Dns.GetHostAddressesAsync(host, token).ConfigureAwait(false);
                if (addresses.Length == 0 || addresses.Any(address => !IsPublicDnsAddress(address))) return false;
            }
            return true;
        }
        catch (SocketException) { return false; }
    }

    private static ValueTask<Stream> Connect(SocketsHttpConnectionContext context, CancellationToken token) =>
        ConnectChecked(context, IsPublicDnsAddress, token);

    private static async ValueTask<Stream> ConnectChecked(SocketsHttpConnectionContext context,
        Func<IPAddress, bool> allowed, CancellationToken token)
    {
        var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, token);
        if (addresses.Length == 0 || addresses.Any(ip => !allowed(ip)))
            throw new HttpRequestException("The hostname resolves outside the permitted address range.");
        // Connect to the checked address, not the name, so a DNS change cannot redirect this request.
        foreach (var address in addresses.Distinct().Take(6))
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), token);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException) { socket.Dispose(); }
            catch { socket.Dispose(); throw; }
        }
        throw new HttpRequestException("No permitted address was reachable.");
    }
}
