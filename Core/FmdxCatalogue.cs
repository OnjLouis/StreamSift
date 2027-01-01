#if NET7_0_OR_GREATER
using AngleSharp.Html.Parser;
using System.Net.WebSockets;
using System.Text.Json;

namespace StreamSift;

public sealed record FmdxReceiver(string Name, string City, string Country, string CountryName, Uri Address,
    KiwiBand? Kiwi = null, bool Local = false, bool OpenWebRx = false, string? Notes = null, string? Network = null, string? AdvertisedBands = null, bool Offline = false)
{
    public const string MediaFormat = "FM receiver";
    internal const string KiwiMediaFormat = "KiwiSDR receiver";
    public bool HasSessionTuning => OpenWebRx || Kiwi != null;
    public bool IsDab => Network is "DAB" or "DAB+";
    public string Provider => IsDab ? Network! : OpenWebRx ? OpenWebRxPage.Provider : Kiwi == null ? "FM-DX" : Network ?? "KiwiSDR";

    public Station ToStation() => new(Name, Address, IsDab ? "MP3" : OpenWebRx ? OpenWebRxPage.MediaFormat :
        Local && Kiwi == null ? LocalMedia.ReceiverFormat : Kiwi == null ? MediaFormat : Network == "FlyDog" ? KiwiMediaFormat : Provider + " receiver",
        null, Address, false) { LocalOnly = Local, ReceiverNotes = Notes };

    public static FmdxReceiver? FromStation(Station? row) =>
        row is { IsTrack: false, IsHls: false, IsVideo: false } ? row.Format switch
        {
            OpenWebRxPage.MediaFormat when LocalMedia.TryPlaybackAddress(row, out var web) && web.Query.Length == 0 =>
                new(row.Name, "", "", "", web, Local: row.LocalOnly, OpenWebRx: true),
            MediaFormat when PublicNetwork.TryUrl(row.Url.AbsoluteUri, null, out var fm) &&
                fm.Query.Length == 0 => new(row.Name, "", "", "", fm),
            KiwiMediaFormat or "Web-888 receiver" when row.LocalOnly &&
                LocalMedia.TryInput(row.Url.AbsoluteUri, out var home) && LocalMedia.SameOrigin(home, row.FoundOn) &&
                home.AbsolutePath == "/" && home.Query.Length == 0 =>
                new(row.Name, "", "", "", home, new KiwiBand(0.001m, 30m), Local: true,
                    Network: row.Format == KiwiMediaFormat ? null : SdrDirectory.Web888),
            "Web-888 receiver" or "UberSDR receiver" or "PhantomSDR receiver" when KiwiCatalogue.TryAddress(row.Url.AbsoluteUri, out var sdr) =>
                new(row.Name, "", "", "", sdr, new KiwiBand(0.001m, 30m), Notes: row.ReceiverNotes,
                    Network: row.Format.Split(' ')[0]),
            KiwiMediaFormat when KiwiCatalogue.TryAddress(row.Url.AbsoluteUri, out var kiwi) =>
                new(row.Name, "", "", "", kiwi, new KiwiBand(0.001m, 30m)),
            LocalMedia.ReceiverFormat when row.LocalOnly && LocalMedia.TryInput(row.Url.AbsoluteUri, out var local) &&
                local.Query.Length == 0 && LocalMedia.SameOrigin(local, row.FoundOn) => new(row.Name, "", "", "", local, Local: true),
            _ => null
        } : null;

    public bool SharedTuner => Kiwi == null;
    public string Coverage
    {
        get
        {
            if (AdvertisedBands != null) return AdvertisedBands;
            if (Kiwi == null) return "";
            bool Covers(decimal low, decimal high) => Kiwi.Minimum < high && Kiwi.Maximum > low;
            var names = new List<string>();
            if (Covers(118, 137)) names.Add("Airband");
            if (Covers(446, 446.2m)) names.Add("PMR446");
            if (Covers(462.55m, 462.725m) || Covers(467.55m, 467.725m)) names.Add("GMRS");
            return string.Join(", ", names);
        }
    }

    public override string ToString() => string.Join(", ", new[] { Name, City, Country, Kiwi == null ? Provider : $"{Provider}, {Kiwi}", Coverage }
        .Where(value => value.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase));

    public bool Matches(string query)
    {
        const System.Globalization.CompareOptions options = System.Globalization.CompareOptions.IgnoreCase |
            System.Globalization.CompareOptions.IgnoreNonSpace;
        return query.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(word =>
            System.Globalization.CultureInfo.InvariantCulture.CompareInfo.IndexOf(
                $"{Name} {City} {Country} {CountryName} {Provider} {Kiwi} {Address.IdnHost} {Notes} {Coverage}", word, options) >= 0);
    }
}

public sealed class FmdxCatalogue
{
    private static readonly Uri Catalogue = new("https://servers.fmdx.org/api/");
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(15);
    private const int PublicStatus = 1, MaximumEntries = 2048, MaximumResponseBytes = 2 * 1024 * 1024;
    private FmdxReceiver[]? cached;
    private DateTimeOffset expires;

    public static bool IsCatalogueAddress(string input) => PublicNetwork.TryInput(input, out var uri) &&
        uri.IdnHost is "fmdx.org" or "www.fmdx.org" or "servers.fmdx.org" &&
        uri.AbsolutePath == "/" && uri.Query.Length == 0;

    public async Task<FmdxReceiver[]> GetAsync(HttpClient client, CancellationToken token)
    {
        if (cached != null && DateTimeOffset.UtcNow < expires) return cached;
        using var response = await client.GetAsync(Catalogue, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        var bytes = await ReadDocumentAsync(response, "application/json", token).ConfigureAwait(false);
        var receivers = Read(bytes);
        if (receivers.Length == 0) throw new InvalidDataException("FMDX returned no public receivers.");
        cached = receivers;
        expires = DateTimeOffset.UtcNow.Add(CacheLifetime);
        return receivers;
    }

    internal static FmdxReceiver[] Read(ReadOnlyMemory<byte> bytes)
    {
        using var json = JsonDocument.Parse(bytes);
        if (json.RootElement.ValueKind != JsonValueKind.Object ||
            !json.RootElement.TryGetProperty("dataset", out var records) || records.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("FMDX returned an unrecognised receiver list.");

        var receivers = new Dictionary<Uri, FmdxReceiver>();
        foreach (var entry in records.EnumerateArray().Take(MaximumEntries))
        {
            if (entry.ValueKind != JsonValueKind.Object ||
                !entry.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.Number ||
                !status.TryGetInt32(out int state) || state != PublicStatus ||
                !PublicNetwork.TryUrl(Text(entry, "url", 2048), null, out var address) ||
                address.Query.Length != 0)
                continue;

            var directory = new UriBuilder(address) { Path = address.AbsolutePath.TrimEnd('/') + "/" }.Uri;
            string name = Text(entry, "name", 180);
            if (name.Length == 0) continue;
            string country = Text(entry, "country", 32).ToUpperInvariant();
            string countryName = Text(entry, "countryName", 180);
            // The directory can publish a UK name with an IE code for a receiver in Northern Ireland.
            if (country is "GB" or "UK" || countryName.Equals("United Kingdom", StringComparison.OrdinalIgnoreCase) ||
                countryName.StartsWith("United Kingdom of Great Britain and Northern Ireland", StringComparison.OrdinalIgnoreCase))
                (country, countryName) = ("GB", "United Kingdom");
            receivers.TryAdd(directory, new(name, Text(entry, "city", 100), country, countryName, directory,
                Notes: Text(entry, "desc", 1024) is { Length: > 0 } notes ? notes : null));
        }
        return receivers.Values.OrderBy(receiver => receiver.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();

        static string Text(JsonElement entry, string key, int max) =>
            entry.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String &&
            value.GetString() is string text && text.Length <= max && !text.Any(char.IsControl) ? text.Trim() : "";
    }

    internal static async Task<byte[]> ReadDocumentAsync(HttpResponseMessage response, string mediaType, CancellationToken token)
    {
        response.EnsureSuccessStatusCode();
        if (!string.Equals(response.Content.Headers.ContentType?.MediaType, mediaType, StringComparison.OrdinalIgnoreCase)
            || response.Content.Headers.ContentLength > MaximumResponseBytes)
            throw new InvalidDataException("The receiver sent an unexpected response.");

        await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var result = new MemoryStream();
        var buffer = new byte[8192];
        int count;
        while ((count = await input.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            if (result.Length + count > MaximumResponseBytes)
                throw new InvalidDataException("The receiver response was too large.");
            result.Write(buffer, 0, count);
        }
        return result.ToArray();
    }
}

public static class FmdxAudio
{
    internal static async Task<AngleSharp.Html.Dom.IHtmlDocument> ReadPlayerPageAsync(
        HttpClient client, FmdxReceiver receiver, CancellationToken token)
    {
        using var scoped = receiver.Local ? PublicNetwork.CreateLocalClient(receiver.Address) : null;
        using var page = await (scoped ?? client).GetAsync(receiver.Address, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        var body = await FmdxCatalogue.ReadDocumentAsync(page, "text/html", token).ConfigureAwait(false);
        using var markup = new MemoryStream(body, writable: false);
        var document = await new HtmlParser().ParseDocumentAsync(markup, token).ConfigureAwait(false);
        if (document.QuerySelector("button.playbutton:not([disabled])") == null ||
            document.QuerySelector("script[src$='/3las.js']") == null)
            throw new InvalidDataException("This receiver is not offering public playback.");
        return document;
    }

    internal static Uri SocketAddress(FmdxReceiver receiver, string path) =>
        new UriBuilder(new Uri(receiver.Address, path))
        {
            Scheme = receiver.Address.Scheme == Uri.UriSchemeHttp ? "ws" : "wss", Port = receiver.Address.Port
        }.Uri;

    public static async Task<ReceiverAudioStream> OpenAsync(FmdxReceiver receiver, CancellationToken token)
    {
        if (receiver.OpenWebRx) return await OpenWebRxAudio.OpenAsync(receiver, token).ConfigureAwait(false);
        if (receiver.Kiwi != null) return await KiwiAudio.OpenAsync(receiver, token).ConfigureAwait(false);
        using (var pageClient = PublicNetwork.CreateClient())
            await ReadPlayerPageAsync(pageClient, receiver, token).ConfigureAwait(false);

        var connection = await FmdxConnection.OpenAsync(receiver, "audio", token).ConfigureAwait(false);
        try
        {
            // Request the same read-only MP3 fallback used by the receiver's public player.
            await connection.Socket.SendAsync("{\"type\":\"fallback\",\"data\":\"mp3\"}"u8.ToArray().AsMemory(),
                WebSocketMessageType.Text, true, token).ConfigureAwait(false);
            LastSquelch.Clear();
            return new FmdxAudioStream(connection.Socket, connection);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }
}

public abstract class ReceiverAudioStream : IDisposable
{
    private byte[]? preroll;
    private int prerollOffset;
    protected virtual int PrerollBytes => 12 * 1024;

    public async Task PrimeAsync(CancellationToken token)
    {
        var buffer = new byte[PrerollBytes];
        for (int used = 0; used < buffer.Length;)
        {
            int count = await ReadAudioAsync(buffer.AsMemory(used), token).ConfigureAwait(false);
            if (count == 0) throw new EndOfStreamException("The receiver stopped before audio was ready.");
            used += count;
        }
        preroll = buffer;
    }

    internal ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token)
    {
        if (preroll is not { } staged) return ReadAudioAsync(buffer, token);
        token.ThrowIfCancellationRequested();
        int bytes = Math.Min(buffer.Length, staged.Length - prerollOffset);
        staged.AsMemory(prerollOffset, bytes).CopyTo(buffer);
        prerollOffset += bytes;
        if (prerollOffset == staged.Length) preroll = null;
        return ValueTask.FromResult(bytes);
    }

    protected abstract ValueTask<int> ReadAudioAsync(Memory<byte> buffer, CancellationToken token);
    public abstract void Dispose();
}

internal sealed class FmdxAudioStream(WebSocket socket, FmdxConnection? connection = null) : ReceiverAudioStream
{
    protected override async ValueTask<int> ReadAudioAsync(Memory<byte> buffer, CancellationToken token)
    {
        while (true)
        {
            var frame = await socket.ReceiveAsync(buffer, token).ConfigureAwait(false);
            if (frame.MessageType == WebSocketMessageType.Close) return 0;
            if (frame is { MessageType: WebSocketMessageType.Binary, Count: > 0 }) return frame.Count;
        }
    }

    public override void Dispose()
    {
        if (connection == null) socket.Dispose();
        else connection.Dispose();
    }
}
#endif
