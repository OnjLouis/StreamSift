using System.Text.Json;
using System.Text.RegularExpressions;

namespace StreamSift;

// iHeartRadio station sites (<station>.iheart.com) and live pages (www.iheart.com/live/<slug>-<id>/)
// load their player with script. The public live-station record lists the station's own streams.
internal static class IHeart
{
    private const string ApiHost = "api.iheart.com", ApiPath = "/api/v2/content/liveStations/";
    private const int MaxStations = 4;

    internal static bool IsStationSite(Uri uri) => uri.IsDefaultPort && uri.Scheme == "https" &&
        uri.IdnHost.EndsWith(".iheart.com", StringComparison.Ordinal) &&
        uri.IdnHost.Count(c => c == '.') == 2 && uri.IdnHost is not ("www.iheart.com" or "api.iheart.com" or "news.iheart.com");

    internal static string? LiveStationId(Uri uri)
    {
        if (!uri.IsDefaultPort || uri.IdnHost is not ("www.iheart.com" or "iheart.com") ||
            uri.AbsolutePath.Trim('/').Split('/') is not ["live", var slug]) return null;
        int dash = slug.LastIndexOf('-');
        var id = dash < 0 ? slug : slug[(dash + 1)..];
        return id is { Length: > 0 and <= 9 } && id.All(Ascii.IsDigit) ? id : null;
    }

    internal static Uri StationRecord(string id) => new($"https://{ApiHost}{ApiPath}{id}");

    internal static bool IsStationRecord(Uri uri) => uri.Scheme == "https" && uri.IsDefaultPort && uri.IdnHost == ApiHost &&
        uri.AbsolutePath.StartsWith(ApiPath, StringComparison.Ordinal) && uri.Query.Length == 0 &&
        uri.AbsolutePath[ApiPath.Length..] is { Length: > 0 and <= 9 } id && id.All(Ascii.IsDigit);

    // Station pages: the page's own live station, or a station site's configured stream and the live pages it links to.
    internal static IEnumerable<string> PageStations(Uri page, string body, IEnumerable<string?> hrefs)
    {
        if (LiveStationId(page) is string own) return [own];
        if (!IsStationSite(page)) return [];
        var configured = SiteStream.Match(body) is { Success: true } match ? match.Groups[1].Value : null;
        return hrefs.Select(href => href != null && PublicNetwork.TryUrl(href, page, out var uri) ? LiveStationId(uri) : null)
            .Prepend(configured).OfType<string>().Distinct().Take(MaxStations).ToArray();
    }

    private static readonly Regex SiteStream = new("""
        "stream":\{"id":([0-9]{1,9}),"primaryPronouncement"
        """, RegexOptions.None, TimeSpan.FromMilliseconds(300));

    internal static IEnumerable<(string Url, string? Name)> Streams(string body)
    {
        using var json = JsonDocument.Parse(body);
        if (!json.RootElement.TryGetProperty("hits", out var hits) || hits.ValueKind != JsonValueKind.Array) yield break;
        foreach (var hit in hits.EnumerateArray().Take(1))
        {
            if (hit.ValueKind != JsonValueKind.Object || !hit.TryGetProperty("streams", out var streams) ||
                streams.ValueKind != JsonValueKind.Object) continue;
            string? name = hit.TryGetProperty("name", out var label) && label.ValueKind == JsonValueKind.String ? label.GetString() : null;
            // The plain stream suits every player. HLS only resolves to session-bound edge addresses,
            // so it is offered only when a station has no plain stream.
            foreach (var key in new[] { "secure_shoutcast_stream", "secure_hls_stream" })
                if (streams.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String &&
                    value.GetString() is { Length: > 0 } url && url.StartsWith("https://", StringComparison.Ordinal))
                {
                    yield return (url, name);
                    break;
                }
        }
    }
}
