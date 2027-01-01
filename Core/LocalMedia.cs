using System.Net;
using AngleSharp.Html.Parser;

namespace StreamSift;

// Local access starts only from an explicit URL in the search box.
public static class LocalMedia
{
    public const string ReceiverFormat = "Local FM receiver";
    private const int MaximumPageBytes = 512 * 1024;

    public static bool IsDabService(Station item) =>
        item is { LocalOnly: true, Format: "DAB", IsVideo: false, IsTrack: false, IsHls: false } &&
        TryInput(item.Url.AbsoluteUri, out var address) && SameOrigin(item.FoundOn, address) &&
        address.AbsolutePath.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase);

    public static bool TryInput(string text, out Uri address)
    {
        address = null!;
        text = text.Trim();
        if (text.Length is 0 or > 4096 || text.Any(c => char.IsControl(c) || c == '\\') ||
            !Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0) return false;
        string host = uri.IdnHost.TrimEnd('.');
        bool local = IPAddress.TryParse(host.Trim('[', ']'), out var ip) ? IsLocalAddress(ip) :
            host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".lan", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".home.arpa", StringComparison.OrdinalIgnoreCase);
        if (!local) return false;
        address = uri;
        return true;
    }

    internal static bool IsLocalAddress(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip)) return true;
        byte[] bytes = ip.GetAddressBytes();
        return bytes.Length == 4 ? bytes[0] == 10 || bytes[0] == 172 && bytes[1] is >= 16 and <= 31 ||
            bytes[0] == 192 && bytes[1] == 168 || bytes[0] == 100 && bytes[1] is >= 64 and <= 127 :
            (bytes[0] & 0xfe) == 0xfc;
    }

    internal static bool SameOrigin(Uri left, Uri right) => left.Scheme == right.Scheme && left.Port == right.Port &&
        left.IdnHost.Equals(right.IdnHost, StringComparison.OrdinalIgnoreCase);

    public static bool TryPlaybackAddress(Station station, out Uri address) =>
        PublicNetwork.TryUrl(station.Url.AbsoluteUri, null, out address) ||
        station.LocalOnly && TryInput(station.Url.AbsoluteUri, out address) && SameOrigin(station.FoundOn, address);

    internal static async Task<SearchRun> FindAsync(Uri input, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var token = timeout.Token;
        using var client = PublicNetwork.CreateLocalClient(input);
        try
        {
            using var response = await client.GetAsync(input, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return Result([], $"The local server replied with HTTP {(int)response.StatusCode}.");
            string mime = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() ?? "";
            if (AudioFormat(input, mime) is { } audio)
            {
                long? length = response.Content.Headers.ContentLength;
                string file = Uri.UnescapeDataString(input.Segments.LastOrDefault()?.Trim('/') ?? "");
                var station = length > 0 ? FileIndex.Track(input, input, file, audio, null, length) :
                    new Station(Extraction.Label(file) ?? input.IdnHost, input, audio, null, input, false);
                return Result([station with { LocalOnly = true }]);
            }
            if (mime != "text/html") return Result([], "The local address did not return supported audio.");

            await using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            var bytes = await Discovery.Read(body, MaximumPageBytes + 1, token).ConfigureAwait(false);
            if (bytes.Length > MaximumPageBytes) return Result([], "The local page is too large to inspect.");
            using var markup = new MemoryStream(bytes, writable: false);
            var page = await new HtmlParser().ParseDocumentAsync(markup, token).ConfigureAwait(false);
            if (OpenWebRxPage.Read(page, input, local: true) is { } webReceiver)
                return Result([webReceiver]);
            if (FmDxPage.Read(page, input, local: true) is { } receiver)
            {
                using var status = await client.GetAsync(new Uri(receiver.Url, "api"), HttpCompletionOption.ResponseHeadersRead, token)
                    .ConfigureAwait(false);
                if (status.IsSuccessStatusCode && status.Content.Headers.ContentType?.MediaType == "application/json")
                    return Result([receiver]);
            }

            if (input.AbsolutePath == "/" && input.Query.Length == 0)
            {
                var title = Extraction.Label(page.Title) ?? input.IdnHost;
                bool web888 = title.Contains("Web-888", StringComparison.OrdinalIgnoreCase) ||
                    title.Contains("Web888", StringComparison.OrdinalIgnoreCase);
                if (web888 || title.Contains("KiwiSDR", StringComparison.OrdinalIgnoreCase) ||
                    page.QuerySelector("#id-kiwi-container, script[src*='kiwi.js'], script[src*='kiwi.min.js']") != null)
                {
                    string format = web888 ? "Web-888 receiver" : "KiwiSDR receiver";
                    return Result([new Station(title, input, format, null, input, false) { LocalOnly = true }]);
                }
            }

            var rows = new List<Station>();
            var seen = new HashSet<Uri>();
            foreach (var link in page.QuerySelectorAll("a[href]").Take(2048))
            {
                var href = link.GetAttribute("href");
                if (!Uri.TryCreate(input, href, out var target) || !SameOrigin(input, target) ||
                    !TryInput(target.AbsoluteUri, out target) || !seen.Add(target) ||
                    FileIndex.AudioFormat(target.AbsolutePath) is not { } format) continue;
                string file = Uri.UnescapeDataString(target.Segments[^1]);
                if (link.GetAttribute("data-streamsift-live") == "dab" &&
                    target.AbsolutePath.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase))
                    rows.Add(new Station(Extraction.Label(link.TextContent) ?? file, target, "DAB", null, input, false) { LocalOnly = true });
                else
                    rows.Add(FileIndex.Track(target, input, file, format, null, null) with { LocalOnly = true });
                if (rows.Count == 250) break;
            }
            return Result(rows, rows.Count == 0 ? "No same-server audio files were listed on the local page." : null);
        }
        catch (Exception error) when (!cancellation.IsCancellationRequested &&
            error is HttpRequestException or IOException or OperationCanceledException)
        {
            return Result([], "Could not reach the local server. Check your local network or VPN connection.");
        }

        static SearchRun Result(IReadOnlyList<Station> rows, string? notice = null) =>
            new(new SearchResult(rows, 1, 0, false, EntryWasWebsite: true,
                EntryWasFileIndex: rows.Count != 0 && rows.All(s => s.IsTrack), ListingNotice: notice), SearchMethod.Passive, 1, 0);
    }

    private static string? AudioFormat(Uri address, string mime) => mime switch
    {
        "audio/mpeg" => FileIndex.AudioFormat(address.AbsolutePath) ?? "MP3",
        "audio/aac" or "audio/aacp" => "AAC",
        "audio/flac" or "audio/x-flac" => "FLAC",
        "audio/ogg" or "application/ogg" => "Ogg audio",
        "audio/opus" => "Ogg Opus",
        "audio/wav" or "audio/x-wav" => "WAV",
        "audio/mp4" => "M4A",
        "application/octet-stream" => FileIndex.AudioFormat(address.AbsolutePath),
        _ => null
    };
}
