using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace StreamSift;

internal sealed record KiwiBand(decimal Minimum, decimal Maximum)
{
    private const decimal HertzPerMHz = 1_000_000m;
    private const decimal KilohertzPerMHz = 1_000m;
    private const int MinimumDialHz = 1_000;
    private decimal OffsetKHz { get; init; }

    internal decimal Start => Math.Clamp(5m, Minimum, Maximum);
    internal bool Contains(decimal mhz) => mhz >= Minimum && mhz <= Maximum;
    internal decimal BasebandMHz(decimal mhz) => mhz - OffsetKHz / KilohertzPerMHz;
    public override string ToString() => $"{Minimum:0.######} to {Maximum:0.######} MHz";

    internal static KiwiBand? FromHertz(int low, int high, decimal offsetKHz)
    {
        int minimum = Math.Max(MinimumDialHz, low);
        if (low < 0 || high <= minimum || offsetKHz < -int.MaxValue / 1000m ||
            offsetKHz > int.MaxValue / 1000m || decimal.Round(offsetKHz, 3) != offsetKHz)
            return null;
        var band = new KiwiBand(minimum / HertzPerMHz, high / HertzPerMHz) { OffsetKHz = offsetKHz };
        return band.BasebandMHz(band.Minimum) >= 0 && band.BasebandMHz(band.Maximum) <= int.MaxValue / HertzPerMHz
            ? band : null;
    }
}

internal sealed class KiwiCatalogue
{
    private const int MaximumLabelLength = 180;
    private const int UnicodeEscapeLength = 6;
    private static readonly Uri Directory = new("https://cdn.aethersdr.com/kiwi.json");
    private FmdxReceiver[]? cached;
    private DateTimeOffset expires;

    internal async Task<FmdxReceiver[]> GetAsync(HttpClient client, CancellationToken token)
    {
        if (cached != null && DateTimeOffset.UtcNow < expires) return cached;
        using var request = new HttpRequestMessage(HttpMethod.Get, Directory);
        request.Headers.UserAgent.ParseAdd("StreamSift");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        var bytes = await FmdxCatalogue.ReadDocumentAsync(response, "application/json", token).ConfigureAwait(false);
        cached = Read(bytes);
        expires = DateTimeOffset.UtcNow.AddMinutes(30);
        return cached;
    }

    internal static FmdxReceiver[] Read(ReadOnlyMemory<byte> bytes)
    {
        using var json = JsonDocument.Parse(bytes);
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object || Number(root, "schema") != 1 ||
            !root.TryGetProperty("receivers", out var rows) || rows.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("KiwiSDR returned an unrecognised receiver list.");

        var receivers = new Dictionary<Uri, FmdxReceiver>();
        foreach (var row in rows.EnumerateArray().Take(2048))
        {
            if (row.ValueKind != JsonValueKind.Object || Number(row, "ext_api") <= 0 ||
                !False(row, "offline") || !False(row, "flagged") || Text(row, "status", 20) != "active" ||
                !TryAddress(Text(row, "url", 2048), out var address) ||
                !row.TryGetProperty("bands", out var range) || range.ValueKind != JsonValueKind.Array ||
                range.GetArrayLength() != 2 || Int(range[0]) is not int low || Int(range[1]) is not int high ||
                Offset(row) is not decimal offset || KiwiBand.FromHertz(low, high, offset) is not { } band)
                continue;
            string name = Label(row, "name"), location = Label(row, "loc");
            if (name.Length == 0) continue;
            int separator = name.LastIndexOf('|');
            if (separator > 0 && location.Length != 0 &&
                name.AsSpan(separator + 1).Trim().Equals(location, StringComparison.OrdinalIgnoreCase))
                name = name[..separator].TrimEnd();
            var notes = new List<string>();
            if (Label(row, "antenna") is { Length: > 0 } aerial) notes.Add($"Antenna: {aerial}");
            if (Label(row, "sdr_hw") is { Length: > 0 } hardware) notes.Add($"Receiver: {hardware}");
            receivers.TryAdd(address, new(name, location, "", "", address, band,
                Notes: notes.Count == 0 ? null : string.Join(". ", notes)));
        }
        return receivers.Values.ToArray();
    }

    internal static bool TryAddress(string text, out Uri address) =>
        PublicNetwork.TryUrl(text, null, out address) && address.AbsolutePath == "/" && address.Query.Length == 0;

    private static int? Int(JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number)
        ? number : null;

    private static int Number(JsonElement item, string key, int missing = -1) =>
        item.TryGetProperty(key, out var value) ? Int(value) ?? -1 : missing;

    private static decimal? Offset(JsonElement item)
    {
        if (!item.TryGetProperty("freq_offset", out var value)) return 0;
        return value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out decimal offset) ? offset : null;
    }

    private static bool False(JsonElement item, string key) =>
        item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.False;

    private static string Text(JsonElement item, string key, int max) =>
        item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String &&
        value.GetString() is { } text && text.Length <= max && !text.Any(char.IsControl) ? text.Trim() : "";

    private static string Label(JsonElement item, string key)
    {
        var text = Text(item, key, MaximumLabelLength * UnicodeEscapeLength);
        // Some directory labels contain literal JSON escapes after the first decode.
        text = Regex.Replace(text, @"(?:\\u[0-9a-fA-F]{4})+", match =>
        {
            try
            {
                using var json = JsonDocument.Parse($"\"{match.Value}\"");
                var decoded = json.RootElement.GetString();
                if (decoded != null && !decoded.Any(char.IsControl)) return decoded;
            }
            catch (InvalidOperationException) { }
            return match.Value;
        }).Trim();
        return text.Length <= MaximumLabelLength ? text : "";
    }

    internal static bool TryFrequency(string text, KiwiBand band, out decimal mhz) =>
        (decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.CurrentCulture, out mhz) ||
         decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out mhz)) &&
        decimal.Round(mhz, 6) == mhz && band.Contains(mhz);
}

internal sealed class ReceiverCatalogue
{
    // Verified from each host's public status.json. A profile need not be active when a guest connects.
    internal static async Task<HashSet<string>> AvailabilityAsync(HttpClient client, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://onj.me/streamsift/availability.txt");
            request.Headers.UserAgent.ParseAdd(DirectoryClient.UserAgent);
            request.Headers.CacheControl = new() { NoCache = true };
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await response.Content.LoadIntoBufferAsync(150000).WaitAsync(deadline.Token).ConfigureAwait(false);
            return VerifyAvailability(await response.Content.ReadAsByteArrayAsync(deadline.Token).ConfigureAwait(false), DateTimeOffset.UtcNow);
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or IOException or
            OperationCanceledException or FormatException or System.Security.Cryptography.CryptographicException or NotSupportedException)
        {
            return new();
        }
    }

    internal static HashSet<string> VerifyAvailability(byte[] file, DateTimeOffset now)
    {
        if (file.Length > 150000 || !Signed(file)) return new();
        var lines = System.Text.Encoding.ASCII.GetString(file, 89, file.Length - 89).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length is 0 or > 513 || lines[0].Split(' ') is not ["StreamSift-Availability-1", var stamp] ||
            !long.TryParse(stamp, out var seconds) || now.ToUnixTimeSeconds() - seconds is < -60 or > 2100) return new();
        return lines.Skip(1).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static bool Signed(byte[] file)
    {
        if (file.Length < 90 || file[88] != 10) return false;
        Span<byte> signature = stackalloc byte[64];
        if (!Convert.TryFromBase64String(System.Text.Encoding.ASCII.GetString(file, 0, 88), signature, out var count) || count != 64) return false;
        using var verifier = System.Security.Cryptography.ECDsa.Create();
        verifier.ImportSubjectPublicKeyInfo(Convert.FromBase64String("MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEaNQ96Miia5tln8k1rPT5SYHKG0Fz4MFA/IAcEyqumnVdffXQohPzn4ncGGZgMv92r5y5QtA8NT/5ENUsthIwxw=="), out _);
        if (!verifier.VerifyData(file.AsSpan(89), signature, System.Security.Cryptography.HashAlgorithmName.SHA256)) return false;
        return true;
    }

    private const int DirectoryLimit = 512_089;
    private static async Task<FmdxReceiver[]> DirectoryAsync(HttpClient client, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://onj.me/streamsift/receivers.txt");
            request.Headers.UserAgent.ParseAdd(DirectoryClient.UserAgent);
            using var response = await client.SendAsync(request,
                HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await response.Content.LoadIntoBufferAsync(DirectoryLimit).WaitAsync(deadline.Token).ConfigureAwait(false);
            return VerifyDirectory(await response.Content.ReadAsByteArrayAsync(deadline.Token).ConfigureAwait(false), DateTimeOffset.UtcNow);
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or IOException or
            OperationCanceledException or FormatException or System.Security.Cryptography.CryptographicException or NotSupportedException)
        {
            return [];
        }
    }

    internal static FmdxReceiver[] VerifyDirectory(byte[] file, DateTimeOffset now)
    {
        if (file.Length > DirectoryLimit || !Signed(file)) return [];
        var lines = System.Text.Encoding.UTF8.GetString(file, 89, file.Length - 89).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length is 0 or > 1025 || lines[0].Split(' ') is not ["StreamSift-Receivers-1", var stamp] ||
            !long.TryParse(stamp, out long seconds) || now.ToUnixTimeSeconds() - seconds is < -300 or > 259200) return [];
        return lines.Skip(1).Select(DirectoryRow).OfType<FmdxReceiver>().DistinctBy(row => row.Address).ToArray();
    }

    internal static FmdxReceiver? DirectoryRow(string line)
    {
        if (line.Split('\t') is not [var type, var name, var city, var country, var region, var url,
            var bands, var notes, var low, var high] || string.IsNullOrWhiteSpace(name) || name.Length > 180 ||
            city.Length > 100 || country.Length != 2 || region.Length > 80 || notes.Length > 500 || bands.Length > 100 ||
            line.Any(c => c != '\t' && char.IsControl(c)) || url.Length > 1024 || url.Contains('#') || url.Contains('?') ||
            !PublicNetwork.TryUrl(url, null, out var address) || address.Port == 0) return null;
        var row = new FmdxReceiver(name, city, country, region, address,
            Notes: notes.Length == 0 ? null : notes, AdvertisedBands: bands.Length == 0 ? null : bands);
        if (type is "DAB" or "DAB+")
            return address.Scheme == "https" && address.AbsolutePath.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase)
                ? row with { Network = type } : null;
        if (address.AbsolutePath != "/") return null;
        if (type == "OpenWebRX") return row with { OpenWebRx = true };
        if (type == "FM-DX") return row;
        if (type is not ("KiwiSDR" or "Web-888" or "UberSDR" or "PhantomSDR") ||
            !int.TryParse(low, out var start) || !int.TryParse(high, out var end) ||
            KiwiBand.FromHertz(start, end, 0) is not { } band) return null;
        return row with { Kiwi = band, Network = type == "KiwiSDR" ? null : type };
    }


    internal static readonly FmdxReceiver[] OpenWebReceivers =
    [
        new("G0XBU", "Manchester", "GB", "United Kingdom", new Uri("http://g0xbuwebsdr.ddns.net:8073/"), OpenWebRx: true, AdvertisedBands: "Airband, PMR446"),
        new("WM9H", "Milwaukee, Wisconsin", "US", "United States", new Uri("http://wm9h.asuscomm.com/"), OpenWebRx: true, AdvertisedBands: "Airband, GMRS"),
        new("W5SAT", "Hyde Park, Utah", "US", "United States", new Uri("http://www.w5sat.com/"), OpenWebRx: true, AdvertisedBands: "GMRS"),
        new("KJ7ABK", "Las Vegas, Nevada", "US", "United States", new Uri("https://websdr.kj7abk.com/"), OpenWebRx: true, AdvertisedBands: "Airband, GMRS"),
        new("HB3YLK", "Gais", "CH", "Switzerland", new Uri("http://109.202.205.254:8080/"), OpenWebRx: true, AdvertisedBands: "Airband, PMR446"),
        new("SDR Pagorzyna", "Gorlice", "PL", "Poland", new Uri("http://46.232.212.142:8074/"), OpenWebRx: true, AdvertisedBands: "Airband, PMR446"),
        new("FARAON", "Bielsko-Biała", "PL", "Poland", new Uri("http://faraon.ath.cx:8073/"), OpenWebRx: true, AdvertisedBands: "PMR446"),
        new("SDRPT3", "Santarém", "PT", "Portugal", new Uri("http://sdrpt.dynip.sapo.pt:8074/"), OpenWebRx: true, AdvertisedBands: "Airband"),
        new("MM3NDH", "Central Scotland", "GB", "United Kingdom", new Uri("https://websdr2.scotlandchat.co.uk/"), OpenWebRx: true, AdvertisedBands: "Airband, PMR446"),
        new("Dannenberg", "Elbe", "DE", "Germany", new Uri("http://hgdyn.spdns.org:8099/"), OpenWebRx: true, AdvertisedBands: "PMR446"),
        new("HK Solutions", "South East Netherlands", "NL", "Netherlands", new Uri("http://openwebrx.hksolutions.nl:8073/"), OpenWebRx: true, AdvertisedBands: "Airband, PMR446"),
    ];

    private readonly FmdxCatalogue fmdx = new();
    private readonly KiwiCatalogue kiwi = new();

    internal async Task<(FmdxReceiver[] Rows, string Status)> GetAsync(HttpClient client, CancellationToken token)
    {
        var availability = AvailabilityAsync(client, token);
        var directory = DirectoryAsync(client, token);
        var fm = Load(fmdx.GetAsync(client, token));
        var sdr = Load(kiwi.GetAsync(client, token));
        var uber = Load(SdrDirectory.UberDirectory.GetAsync(client, token));
        var phantom = Load(SdrDirectory.PhantomDirectory.GetAsync(client, token));
        var web888 = Load(SdrDirectory.Web888Directory.GetAsync(client, token));
        var groups = await Task.WhenAll(fm, sdr, uber, phantom, web888).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        string[] providers = ["FM-DX", "KiwiSDR", SdrDirectory.Uber, SdrDirectory.Phantom, SdrDirectory.Web888];
        var offline = await availability.ConfigureAwait(false);
        var extra = await directory.ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var rows = extra.Concat(OpenWebReceivers).Concat(groups.SelectMany(group => group ?? [])).DistinctBy(row => row.Address)
            .Select(row => !row.Local && (row.OpenWebRx || row.Network is "PhantomSDR" or "FlyDog" || row.IsDab) &&
                offline.Contains($"{row.Address.IdnHost}:{row.Address.Port}") ? row with { Offline = true } : row).ToArray();
        var counts = rows.GroupBy(row => row.Provider).Select(group => $"{group.Count()} {group.Key}");
        var unavailable = providers.Where((_, index) => groups[index] == null).Select(name => name + " unavailable");
        string status = $"{rows.Length} receivers. " + string.Join(", ", counts.Concat(unavailable)) + ".";
        return (rows, status);

        static async Task<FmdxReceiver[]?> Load(Task<FmdxReceiver[]> source)
        {
            try { return await source.ConfigureAwait(false); }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException or
                IOException or InvalidDataException or JsonException) { return null; }
        }
    }
}
