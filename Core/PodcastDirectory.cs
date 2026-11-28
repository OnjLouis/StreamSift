using System.Text.Json;

namespace StreamSift;

internal sealed class PodcastDirectory(HttpClient client)
{
    private const int ResultLimit = 12, FeedLimit = 3, ResponseLimit = 256 * 1024;
    private static readonly TimeSpan SearchLimit = TimeSpan.FromSeconds(15);

    internal async Task<SearchResult> FindAsync(string title, bool preferHttpsPlayback, CancellationToken cancel)
    {
        var key = SearchSequence.CompactStationKey(title);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(SearchLimit);
        var token = deadline.Token;
        var address = new Uri($"https://api.podcastindex.org/search?term={Uri.EscapeDataString(title)}&limit={ResultLimit}");
        int requests = 1, unavailable = 0;
        bool limitReached = false;
        string? notice = null;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.UserAgent.ParseAdd("StreamSift/1.0");
            request.Headers.Accept.ParseAdd("application/json");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            await using var body = await response.Content.ReadAsStreamAsync(token);
            var content = await Discovery.Read(body, ResponseLimit + 1, token);
            if (content.Length > ResponseLimit) return new([], requests, 0, true);
            using var json = JsonDocument.Parse(content);
            if (json.RootElement.ValueKind != JsonValueKind.Object ||
                !json.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
                throw new JsonException("Podcast Index did not return a results list.");

            var feeds = results.EnumerateArray().Take(ResultLimit).Select(entry => Feed(entry, key, preferHttpsPlayback))
                .OfType<Uri>().Distinct().Take(FeedLimit).ToArray();
            var discovery = new Discovery(client);
            foreach (var feed in feeds)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var listing = await discovery.FindPodcastFeedAsync(feed, preferHttpsPlayback, () => requests++, token);
                    if (listing == null)
                    {
                        unavailable++;
                        continue;
                    }
                    if (listing.Tracks.Count != 0)
                        return new(listing.Tracks, requests, unavailable, limitReached || listing.Truncated,
                            EntryWasWebsite: true, EntryWasFileIndex: true, PreferListedOrder: listing.PreferListedOrder);
                    limitReached |= listing.Truncated;
                    notice ??= listing.Notice;
                }
                catch (Exception error) when (error is HttpRequestException or IOException ||
                    error is OperationCanceledException && !token.IsCancellationRequested)
                {
                    unavailable++;
                }
            }
        }
        catch (Exception error) when (!cancel.IsCancellationRequested &&
            error is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            unavailable++;
            limitReached |= token.IsCancellationRequested;
            notice ??= "Podcast Index lookup could not finish.";
        }
        cancel.ThrowIfCancellationRequested();
        return new([], requests, unavailable, limitReached, ListingNotice: notice);
    }

    private static Uri? Feed(JsonElement entry, string key, bool preferHttpsPlayback)
    {
        if (entry.ValueKind != JsonValueKind.Object || Text(entry, "kind") != "podcast" ||
            (Text(entry, "collectionName") ?? Text(entry, "trackName")) is not string title ||
            SearchSequence.CompactStationKey(title) != key ||
            !PublicNetwork.TryUrl(Text(entry, "feedUrl") ?? "", null, out var feed) ||
            preferHttpsPlayback && feed.Scheme != Uri.UriSchemeHttps)
            return null;
        return feed;
    }

    private static string? Text(JsonElement entry, string field) =>
        entry.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
