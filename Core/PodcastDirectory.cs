using System.Text.Json;

namespace StreamSift;

public sealed record PodcastShow(string Title, string? Publisher, Uri Feed);

internal sealed class PodcastDirectory(HttpClient client)
{
    private const int ResultLimit = 12, FeedLimit = 3, ResponseLimit = 256 * 1024;
    private const int ExactOrPrefix = 4, InteriorPhrase = 3, PartialWord = 2, CloseSpelling = 1;
    private const int MinimumPartialLength = 4, MaximumMissingLetters = 3;
    private static readonly TimeSpan SearchLimit = TimeSpan.FromSeconds(15);

    internal async Task<SearchResult> FindAsync(string title, bool preferHttpsPlayback, bool listShows, CancellationToken cancel)
    {
        var key = SearchSequence.CompactStationKey(title);
        var phrase = " " + SearchSequence.StationWords(title) + " ";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(SearchLimit);
        var token = deadline.Token;
        var query = Uri.EscapeDataString(title);
        int requests = 0, unavailable = 0;
        bool limitReached = false;
        string? notice = null;
        try
        {
            var matches = await LookupAsync($"https://api.podcastindex.org/search?term={query}&limit={ResultLimit}");
            if (listShows && unavailable == 0 && !limitReached && !matches.Any(match => match.Rank >= InteriorPhrase))
                matches.InsertRange(0, await LookupAsync($"https://itunes.apple.com/search?term={query}&entity=podcast&limit={ResultLimit}"));
            bool hasWholePhrase = matches.Any(match => match.Rank >= InteriorPhrase);
            var shows = matches.Where(match => !hasWholePhrase || match.Rank >= InteriorPhrase)
                .OrderByDescending(match => match.Rank)
                .Select(match => match.Show)
                .DistinctBy(show => show.Feed).ToArray();
            if (listShows && shows.Length > 1)
                return new([], requests, unavailable, limitReached)
                {
                    PodcastShows = shows,
                    ExactPodcastMatch = shows.Any(show => SearchSequence.CompactStationKey(show.Title) == key)
                };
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
                            EntryWasWebsite: true, EntryWasFileIndex: true, PreferListedOrder: listing.PreferListedOrder)
                        {
                            Podcast = show,
                            ExactPodcastMatch = SearchSequence.CompactStationKey(show.Title) == key
                        };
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
            notice ??= "Podcast lookup could not finish.";
        }
        cancel.ThrowIfCancellationRequested();
        return new([], requests, unavailable, limitReached, ListingNotice: notice);

        async Task<List<(PodcastShow Show, int Rank)>> LookupAsync(string address)
        {
            bool primary = requests == 0;
            requests++;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, address);
                request.Headers.UserAgent.ParseAdd("StreamSift/1.0");
                request.Headers.Accept.ParseAdd("application/json");
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                response.EnsureSuccessStatusCode();
                await using var body = await response.Content.ReadAsStreamAsync(token);
                var content = await Discovery.Read(body, ResponseLimit + 1, token);
                if (content.Length > ResponseLimit)
                {
                    limitReached = true;
                    return [];
                }
                using var json = JsonDocument.Parse(content);
                if (json.RootElement.ValueKind != JsonValueKind.Object ||
                    !json.RootElement.TryGetProperty("results", out var entries) || entries.ValueKind != JsonValueKind.Array)
                    throw new JsonException("The podcast directory did not return a results list.");
                return entries.EnumerateArray().Take(ResultLimit)
                    .Select(entry => MatchShow(entry, key, phrase, preferHttpsPlayback, listShows))
                    .Where(match => match.HasValue).Select(match => match.GetValueOrDefault()).ToList();
            }
            catch (Exception error) when (!cancel.IsCancellationRequested &&
                error is HttpRequestException or IOException or JsonException or OperationCanceledException)
            {
                unavailable++;
                limitReached |= token.IsCancellationRequested;
                notice ??= primary ? "Podcast Index lookup could not finish." : "Apple Podcasts lookup could not finish.";
                return [];
            }
        }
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
        if (SearchSequence.CompactStationKey(title) == key) return ExactOrPrefix;
        if (!allowPartial) return 0;

        // Keep the directory's order among the exact and prefix matches already shown.
        for (int boundary = 1; boundary < title.Length && boundary <= 192; boundary++)
            if (char.IsLetterOrDigit(title[boundary - 1]) && !char.IsLetterOrDigit(title[boundary]) &&
                SearchSequence.CompactStationKey(title[..boundary]) == key)
                return ExactOrPrefix;

        var titleWords = SearchSequence.StationWords(title);
        if ((" " + titleWords + " ").Contains(phrase, StringComparison.Ordinal)) return InteriorPhrase;
        return ApproximatePhraseRank(phrase.Split(' ', StringSplitOptions.RemoveEmptyEntries), titleWords.Split(' '));
    }

    private static int ApproximatePhraseRank(string[] query, string[] title)
    {
        if (query.Length == 0) return 0;
        int best = 0;
        for (int start = 0; start + query.Length <= title.Length; start++)
        {
            int rank = 0;
            int word = 0;
            for (; word < query.Length; word++)
            {
                var typed = query[word];
                var candidate = title[start + word];
                if (typed == candidate) continue;
                if (rank != 0 || typed.Length < MinimumPartialLength) break;
                if (word == query.Length - 1 && candidate.Length - typed.Length is > 0 and <= MaximumMissingLetters &&
                    candidate.StartsWith(typed, StringComparison.Ordinal)) rank = PartialWord;
                else if (typed.Length >= (query.Length == 1 ? 5 : MinimumPartialLength) && OneEditApart(typed, candidate))
                    rank = CloseSpelling;
                else break;
            }
            if (word == query.Length) best = Math.Max(best, rank);
        }
        return best;
    }

    private static bool OneEditApart(ReadOnlySpan<char> first, ReadOnlySpan<char> second)
    {
        if (first.Length < second.Length) return OneEditApart(second, first);
        if (first.Length - second.Length > 1) return false;
        int prefix = 0;
        while (prefix < second.Length && first[prefix] == second[prefix]) prefix++;
        first = first[prefix..];
        second = second[prefix..];
        if (first.IsEmpty) return false;
        if (first.Length > second.Length) return first[1..].SequenceEqual(second);
        return first[1..].SequenceEqual(second[1..]) ||
            first.Length >= 2 && first[0] == second[1] && first[1] == second[0] && first[2..].SequenceEqual(second[2..]);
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
