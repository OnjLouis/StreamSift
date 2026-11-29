using System.Text.Json;

namespace StreamSift;

public sealed record PodcastShow(string Title, string? Publisher, Uri Feed);

internal sealed class PodcastDirectory(HttpClient client)
{
    private const int ResultLimit = 12, FeedLimit = 3, ResponseLimit = 256 * 1024;
    private static readonly TimeSpan SearchLimit = TimeSpan.FromSeconds(15);

    internal async Task<SearchResult> FindAsync(string title, bool preferHttpsPlayback, bool listShows, CancellationToken cancel)
    {
        var key = SearchSequence.CompactStationKey(title);
        var phrase = " " + SearchSequence.StationWords(title) + " ";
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

            var shows = results.EnumerateArray().Take(ResultLimit)
                .Select(entry => MatchShow(entry, key, phrase, preferHttpsPlayback, listShows))
                .Where(match => match.HasValue)
                .Select(match => match.GetValueOrDefault())
                .OrderByDescending(match => match.Rank)
                .Select(match => match.Show)
                .DistinctBy(show => show.Feed).ToArray();
            if (listShows && shows.Length > 1)
                return new([], requests, 0, false) { PodcastShows = shows };
            var discovery = new Discovery(client);
            foreach (var show in shows.Take(FeedLimit))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var listing = await discovery.FindPodcastFeedAsync(show.Feed, preferHttpsPlayback, () => requests++, token);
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

    private static (PodcastShow Show, int Rank)? MatchShow(JsonElement entry, string key, string phrase,
        bool preferHttpsPlayback, bool listShows)
    {
        if (entry.ValueKind != JsonValueKind.Object || Text(entry, "kind") != "podcast" ||
            (Text(entry, "collectionName") ?? Text(entry, "trackName")) is not string title ||
            !PublicNetwork.TryUrl(Text(entry, "feedUrl") ?? "", null, out var feed) ||
            preferHttpsPlayback && feed.Scheme != Uri.UriSchemeHttps)
            return null;
        int rank = TitleRank(title, key, phrase, listShows);
        return rank == 0 ? null : (new PodcastShow(Label(title, 512) ?? key, Label(Text(entry, "artistName"), 256), feed), rank);
    }

    private static int TitleRank(string title, string key, string phrase, bool allowPartial)
    {
        const int ExactOrPrefix = 2, InteriorPhrase = 1;
        if (SearchSequence.CompactStationKey(title) == key) return ExactOrPrefix;
        if (!allowPartial) return 0;

        // Keep the directory's order among the exact and prefix matches already shown.
        for (int boundary = 1; boundary < title.Length && boundary <= 192; boundary++)
            if (char.IsLetterOrDigit(title[boundary - 1]) && !char.IsLetterOrDigit(title[boundary]) &&
                SearchSequence.CompactStationKey(title[..boundary]) == key)
                return ExactOrPrefix;

        return (" " + SearchSequence.StationWords(title) + " ").Contains(phrase, StringComparison.Ordinal) ? InteriorPhrase : 0;
    }

    private static string? Label(string? text, int limit)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var label = string.Concat(text.Trim().Take(limit).Select(c => char.IsControl(c) ? ' ' : c)).Trim();
        return label.Length == 0 ? null : label;
    }

    private static string? Text(JsonElement entry, string field) =>
        entry.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
