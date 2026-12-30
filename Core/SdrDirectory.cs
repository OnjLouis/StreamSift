#if NET7_0_OR_GREATER
using System.Text.Json;

namespace StreamSift;

internal sealed class SdrDirectory(string provider, Uri endpoint)
{
    internal const string Uber = "UberSDR", Phantom = "PhantomSDR", Web888 = "Web-888";
    internal static readonly SdrDirectory Web888Directory = new(Web888, new("https://www.rx-888.com/api/devices"));
    internal static readonly SdrDirectory UberDirectory = new(Uber, new("https://instances.ubersdr.org/api/instances"));
    internal static readonly SdrDirectory PhantomDirectory = new(Phantom, new("https://sdr-list.xyz/api/v1/receivers"));
    private sealed record Snapshot(FmdxReceiver[] Rows, DateTimeOffset Expiry);
    private volatile Snapshot? cached;

    internal async Task<FmdxReceiver[]> GetAsync(HttpClient client, CancellationToken token)
    {
        if (cached is { } snapshot && snapshot.Expiry > DateTimeOffset.UtcNow) return snapshot.Rows;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(7));
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.UserAgent.ParseAdd("StreamSift");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        var rows = Read(await FmdxCatalogue.ReadDocumentAsync(response, "application/json", timeout.Token).ConfigureAwait(false), provider);
        if (rows.Length == 0) throw new InvalidDataException($"No public {provider} receivers were listed.");
        cached = new(rows, DateTimeOffset.UtcNow.AddMinutes(10));
        return rows;
    }

    internal static FmdxReceiver[] Read(ReadOnlyMemory<byte> data, string provider)
    {
        using var json = JsonDocument.Parse(data);
        var rows = json.RootElement;
        if (provider == Web888)
        {
            if (rows.ValueKind != JsonValueKind.Object || !rows.TryGetProperty("devices", out rows) ||
                rows.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Unexpected Web-888 directory.");
            var listed = new Dictionary<Uri, FmdxReceiver>();
            foreach (var device in rows.EnumerateArray().Take(2048))
            {
                if (device.ValueKind != JsonValueKind.Object || Text(device, "status") != "active" ||
                    !KiwiCatalogue.TryAddress(Text(device, "url", 2048), out var url) ||
                    Text(device, "bands").Split('-') is not [var lower, var upper] ||
                    !int.TryParse(lower, out int start) || !int.TryParse(upper, out int end) ||
                    KiwiBand.FromHertz(start, end, 0) is not { } range) continue;
                var title = Text(device, "name");
                if (title.Length == 0) continue;
                var antenna = Text(device, "antenna");
                listed.TryAdd(url, new(title, "", "", "", url, range,
                    Notes: antenna.Length == 0 ? null : $"Antenna: {antenna}", Network: Web888));
            }
            return listed.Values.ToArray();
        }
        bool uber = provider == Uber;
        if (uber && (rows.ValueKind != JsonValueKind.Object || !rows.TryGetProperty("instances", out rows)) ||
            rows.ValueKind != JsonValueKind.Array) throw new InvalidDataException($"Unexpected {provider} directory.");
        var receivers = new Dictionary<Uri, FmdxReceiver>();
        foreach (var row in rows.EnumerateArray().Take(2048))
        {
            if (row.ValueKind != JsonValueKind.Object) continue;
            string name = Text(row, "name");
            if (name.Length == 0) continue;
            Uri address;
            KiwiBand? band;
            string network = provider;
            if (uber)
            {
                if (!row.TryGetProperty("is_online", out var online) || online.ValueKind != JsonValueKind.True ||
                    !row.TryGetProperty("human_check", out var check) || check.ValueKind != JsonValueKind.False ||
                    !KiwiCatalogue.TryAddress(Text(row, "public_url", 2048), out address) ||
                    !row.TryGetProperty("tuning_range", out var range) || range.ValueKind != JsonValueKind.Object ||
                    Number(range, "min_frequency") is not int low || Number(range, "max_frequency") is not int high) continue;
                band = KiwiBand.FromHertz(low, high, 0);
            }
            else
            {
                string host = Text(row, "hostname", 253);
                string software = Text(row, "software");
                if (software is not ("PhantomSDR+" or "PhantomSDR" or "OpenWebRX" or "OpenWebRX+" or "OWRXP" or "FlyDog-SDR") ||
                    Number(row, "port") is not (int port and > 0 and <= 65535) ||
                    Uri.CheckHostName(host) is not (UriHostNameType.Dns or UriHostNameType.IPv4) ||
                    !KiwiCatalogue.TryAddress($"{(port == 443 ? "https" : "http")}://{host}:{port}/", out address)) continue;
                if (software is "OpenWebRX" or "OpenWebRX+" or "OWRXP")
                {
                    string location = Text(row, "location_country");
                    receivers.TryAdd(address, new(name, Text(row, "location_city"), location, location, address, OpenWebRx: true));
                    continue;
                }
                if (software == "FlyDog-SDR") network = "FlyDog";
                if (Number(row, "center_frequency") is not int center || Number(row, "bandwidth") is not int width ||
                    width <= 0 || center <= 0 || center > int.MaxValue - width / 2) continue;
                band = KiwiBand.FromHertz(Math.Max(0, center - width / 2), center + width / 2, 0);
            }
            if (band == null) continue;
            string city = Text(row, uber ? "location" : "location_city");
            string country = Text(row, uber ? "country_name" : "location_country");
            string code = uber ? Text(row, "country_code", 2).ToUpperInvariant() : country;
            string callsign = Text(row, "callsign", 48);
            receivers.TryAdd(address, new(name, city, code, country, address, band,
                Notes: callsign.Length > 0 ? callsign : null, Network: network));
        }
        return receivers.Values.ToArray();
    }

    private static string Text(JsonElement row, string key, int limit = 180) =>
        row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String &&
        value.GetString() is { } text && text.Length <= limit && !text.Any(char.IsControl) ? text.Trim() : "";

    private static int? Number(JsonElement item, string key) =>
        item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out int result) ? result : null;
}
#endif
