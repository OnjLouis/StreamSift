namespace StreamSift;

public enum SearchMethod { Passive, Browser, Directory, Podcast }

public sealed record SearchRun(SearchResult Result, SearchMethod Method, int Attempts, int FailedMethods);

public sealed class SearchSequence(HttpClient client, string? cacheDirectory = null)
{
    private static readonly SearchMethod[] FallbackOrder = [SearchMethod.Passive, SearchMethod.Directory, SearchMethod.Browser];
    private static readonly TimeSpan RadioHeadStart = TimeSpan.FromMilliseconds(350);

    public Task<SearchRun> FindAsync(string input, SearchMethod first, bool fallback, CancellationToken cancel,
        Action<SearchMethod, int>? starting = null, Action<Station>? verified = null, bool allowBrowser = true)
    {
        if (first == SearchMethod.Passive && LocalMedia.TryInput(input, out var local))
            return LocalMedia.FindAsync(local, cancel);
        if (!PublicNetwork.TryInput(input, out var address)) throw new ArgumentException("Invalid public address.");
        // Never send a shared folder link to a fallback directory or browser.
        if (DropboxFolder.Matches(address) || GoogleDrive.Matches(address)) { first = SearchMethod.Passive; fallback = false; }
        var plain = ImplicitHttpAlternative(input, address);
        return RunAsync(first, fallback, (method, token) => RunMethod(address, plain, method, token, verified), cancel, starting, allowBrowser);
    }

    internal static Uri? ImplicitHttpAlternative(string input, Uri address)
    {
        if (input.Contains("://", StringComparison.Ordinal) || address.IsDefaultPort || address.Query.Length != 0)
            return null;
        var alternative = new UriBuilder(address) { Scheme = "http", Port = address.Port };
        return PublicNetwork.TryUrl(alternative.Uri.AbsoluteUri, null, out var safe) ? safe : null;
    }

    public static bool CanSearchStation(string input)
    {
        input = StationText(input);
        // A bare FM frequency such as 104.3 can also parse as a shortened IPv4 address.
        if (input.Length is >= 4 and <= 6 && input.Count(c => c == '.') == 1 &&
            input.All(c => Ascii.IsDigit(c) || c == '.') &&
            decimal.TryParse(input, System.Globalization.NumberStyles.AllowDecimalPoint,
                System.Globalization.CultureInfo.InvariantCulture, out var frequency) && frequency is >= 76 and <= 108)
            return true;
        return input is { Length: >= 2 and <= 96 } && input.Any(char.IsLetterOrDigit) &&
            input.All(c => char.IsLetterOrDigit(c) || char.IsWhiteSpace(c) && !char.IsControl(c) ||
                c is '.' or '-' or '\'' or '&' or '’' or '‘' or '–' or '—' or ',' or '!' or '?' or '(' or ')') &&
            (!input.Contains('.') || input.Any(char.IsWhiteSpace)) &&
            !PublicNetwork.TryInput(input, out _);
    }

    internal static string StationText(string input)
    {
        input = input.Trim();
        if (input.Length > 1 && input[0] == '#' && char.IsLetterOrDigit(input[1]) &&
            input.Skip(1).All(c => char.IsLetterOrDigit(c) || c == '_'))
            return input[1..].Replace('_', ' ').TrimEnd();
        // A bare filename is a station-name hint, not a website or a codec filter.
        int dot = input.IndexOf('.');
        if (dot > 0 && input[dot..].ToLowerInvariant() is ".mp3" or ".aac" or ".flac" or ".ogg" or ".opus" &&
            !input.Contains('/') && !input.Contains('\\') && !input.Contains(':')) return input[..dot].TrimEnd();
        return input;
    }

    public async Task<SearchRun> FindStationAsync(string name, CancellationToken cancel,
        IEnumerable<string>? recentSearches = null, bool preferHttpsPlayback = false, bool includePodcasts = false,
        bool listPodcastShows = false, Action<Station>? verified = null, bool allowHttpRadio = false)
    {
        if (!CanSearchStation(name)) throw new ArgumentException("Invalid station name.");
        var directory = new DirectoryDiscovery(client, cacheDirectory);
        if (RadioGenres.Match(StationText(name)) is { } genre)
        {
            var genreResults = await directory
                .FindByGenreAsync(genre.Name, genre.Tag, cancel, preferHttpsPlayback, verified).ConfigureAwait(false);
            return new SearchRun(genreResults, SearchMethod.Directory, 1, 0);
        }
        SearchResult? fromWebsite = null;
        if (FindRecentSite(StationText(name), recentSearches) is Uri site)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            deadline.CancelAfter(TimeSpan.FromSeconds(12));
            try
            {
                fromWebsite = await new Discovery(client).FindAsync(site, deadline.Token, verified: verified).ConfigureAwait(false);
                if (fromWebsite.Stations.Count > 0) return new SearchRun(fromWebsite, SearchMethod.Passive, 1, 0);
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { }
        }
        var run = includePodcasts
            ? await RunNamedSourcesAsync((report, token) => directory.FindByNameAsync(name, token, preferHttpsPlayback, report),
                token => new PodcastDirectory(client).FindAsync(StationText(name), preferHttpsPlayback, listPodcastShows, token),
                preferHttpsPlayback && !allowHttpRadio, verified, cancel).ConfigureAwait(false)
            : new SearchRun(await directory.FindByNameAsync(name, cancel, preferHttpsPlayback, verified).ConfigureAwait(false),
                SearchMethod.Directory, 1, 0);
        return fromWebsite == null ? run : run with
        {
            Result = WithSearchCounts(run.Result, fromWebsite),
            Attempts = run.Attempts + 1
        };
    }

    internal static async Task<SearchRun> RunNamedSourcesAsync(
        Func<Action<Station>, CancellationToken, Task<SearchResult>> scanRadio,
        Func<CancellationToken, Task<SearchResult>> scanPodcasts, bool httpsOnly, Action<Station>? verified,
        CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        using var radioStop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        using var podcastStop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        int winner = 0;
        const int Radio = 1, Podcast = 2;
        int failed = 0, attemptedPodcast = 0;
        var radio = FindRadio();
        var podcast = FindPodcasts();
        try
        {
            if (await Task.WhenAny(radio, podcast).ConfigureAwait(false) == podcast &&
                (await podcast.ConfigureAwait(false)).ExactPodcastMatch &&
                Interlocked.CompareExchange(ref winner, Podcast, 0) == 0)
            {
                radioStop.Cancel();
                return new SearchRun(await podcast.ConfigureAwait(false), SearchMethod.Podcast, 2, failed);
            }
            var foundRadio = await radio.ConfigureAwait(false);
            if (foundRadio.Stations.Any(IsPlayableRadio))
            {
                podcastStop.Cancel();
                return new SearchRun(podcast.IsCompletedSuccessfully ? WithSearchCounts(foundRadio, podcast.Result) : foundRadio,
                    SearchMethod.Directory, 1 + Volatile.Read(ref attemptedPodcast), failed);
            }
            var foundPodcast = await podcast.ConfigureAwait(false);
            bool hasPodcasts = HasPodcasts(foundPodcast);
            return new SearchRun(hasPodcasts ? WithSearchCounts(foundPodcast, foundRadio) :
                WithSearchCounts(foundRadio with { ListingNotice = foundPodcast.ListingNotice }, foundPodcast),
                hasPodcasts ? SearchMethod.Podcast : SearchMethod.Directory, 2, failed);
        }
        finally
        {
            radioStop.Cancel();
            podcastStop.Cancel();
            // Finish unwinding both searches before the caller disposes their shared HTTP client.
            try { await Task.WhenAll(radio, podcast).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            cancel.ThrowIfCancellationRequested();
        }

        bool IsPlayableRadio(Station station) => !station.IsTrack && !station.IsVideo &&
            (!httpsOnly || station.Url.Scheme == Uri.UriSchemeHttps);

        async Task<SearchResult> FindRadio()
        {
            try
            {
                return await scanRadio(station =>
                {
                    if (IsPlayableRadio(station) && !radioStop.IsCancellationRequested &&
                        Interlocked.CompareExchange(ref winner, Radio, 0) != Podcast)
                        verified?.Invoke(station);
                }, radioStop.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is HttpRequestException or IOException)
            {
                radioStop.Token.ThrowIfCancellationRequested();
                failed = 1;
                return new([], 0, 1, false);
            }
        }

        async Task<SearchResult> FindPodcasts()
        {
            // Let a quick cached radio match resolve without an extra network lookup.
            await Task.WhenAny(radio, Task.Delay(RadioHeadStart, podcastStop.Token)).ConfigureAwait(false);
            podcastStop.Token.ThrowIfCancellationRequested();
            if (radio.IsCompletedSuccessfully && radio.Result.Stations.Any(IsPlayableRadio))
                return new([], 0, 0, false);
            Volatile.Write(ref attemptedPodcast, 1);
            try { return await scanPodcasts(podcastStop.Token).ConfigureAwait(false); }
            catch (Exception error) when (error is HttpRequestException or IOException or System.Text.Json.JsonException)
            {
                podcastStop.Token.ThrowIfCancellationRequested();
                return new([], 0, 1, false, ListingNotice: "Podcast lookup could not finish.");
            }
        }

        static bool HasPodcasts(SearchResult result) => result.Stations.Count != 0 || result.PodcastShows.Count != 0;
    }

    private static SearchResult WithSearchCounts(SearchResult result, SearchResult other) => result with
    {
        Requests = result.Requests + other.Requests,
        Unreachable = result.Unreachable + other.Unreachable,
        LimitReached = result.LimitReached || other.LimitReached
    };

    public async Task<SearchResult> FindPodcastEpisodesAsync(Uri feed, CancellationToken cancel, bool preferHttpsPlayback = false)
    {
        if (!feed.IsAbsoluteUri || !PublicNetwork.TryUrl(feed.AbsoluteUri, null, out var address) ||
            preferHttpsPlayback && address.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException("Invalid public podcast feed.", nameof(feed));
        int requests = 0;
        var listing = await new Discovery(client).FindPodcastFeedAsync(address, preferHttpsPlayback,
            () => requests++, cancel).ConfigureAwait(false);
        return new(listing?.Tracks ?? [], requests, listing == null ? 1 : 0, listing?.Truncated == true,
            EntryWasWebsite: true, EntryWasFileIndex: true, PreferListedOrder: true,
            ListingNotice: listing == null ? "The selected address did not return a podcast feed." : listing.Notice)
        {
            Podcast = listing?.Podcast is { } show ? show with { Feed = address } : null
        };
    }

    private static Uri? FindRecentSite(string name, IEnumerable<string>? searched)
    {
        var key = CompactStationKey(name);
        if (key.Length < 3 || searched == null) return null;
        foreach (var entry in searched.Take(10))
        {
            if (!PublicNetwork.TryInput(entry, out var site) || site.HostNameType != UriHostNameType.Dns ||
                !site.IsDefaultPort || site.AbsolutePath != "/" || site.Query.Length != 0 || entry.Contains('#')) continue;
            var host = site.IdnHost.StartsWith("www.", StringComparison.Ordinal) ? site.IdnHost[4..] : site.IdnHost;
            int dot = host.IndexOf('.');
            if (dot > 0 && CompactStationKey(host[..dot]) == key) return site;
        }
        return null;
    }

    internal static string StationWords(string name) =>
        string.Join(' ', new string(name.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray())
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));

    internal static string CompactStationKey(string name) => new(name.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    private Task<SearchResult> RunMethod(Uri address, Uri? plain, SearchMethod method, CancellationToken token,
        Action<Station>? verified) => method switch
    {
        SearchMethod.Passive => new Discovery(client).FindInferredAsync(address, plain, token, verified),
        SearchMethod.Browser when BrowserDiscovery.IsAvailable => new BrowserDiscovery(client).FindAsync(address, token),
        SearchMethod.Browser => throw new InvalidOperationException("Browser search requires Chrome or Microsoft Edge."),
        SearchMethod.Directory => new DirectoryDiscovery(client, cacheDirectory).FindAsync(address, token, verified: verified),
        _ => throw new ArgumentOutOfRangeException(nameof(method))
    };

    internal static async Task<SearchRun> RunAsync(SearchMethod first, bool fallback,
        Func<SearchMethod, CancellationToken, Task<SearchResult>> scan, CancellationToken cancel,
        Action<SearchMethod, int>? starting = null, bool allowBrowser = true)
    {
        IEnumerable<SearchMethod> methods = fallback
            ? new[] { first }.Concat(FallbackOrder.Where(method => method != first && (allowBrowser || method != SearchMethod.Browser)))
            : [first];
        int attempts = 0, failed = 0, requests = 0, unavailable = 0;
        bool limitReached = false;
        SearchMethod last = first;
        foreach (var method in methods)
        {
            cancel.ThrowIfCancellationRequested();
            last = method;
            attempts++;
            starting?.Invoke(method, attempts);
            try
            {
                var result = await scan(method, cancel).ConfigureAwait(false);
                cancel.ThrowIfCancellationRequested();
                requests += result.Requests;
                unavailable += result.Unreachable;
                limitReached |= result.LimitReached;
                if (result.Stations.Count != 0 || result.EntryWasFileIndex)
                    return new SearchRun(result with { Requests = requests, Unreachable = unavailable, LimitReached = limitReached }, method, attempts, failed);
            }
            catch (Exception error) when (fallback && !cancel.IsCancellationRequested && error is
                OperationCanceledException or HttpRequestException or IOException or InvalidOperationException or
                System.ComponentModel.Win32Exception or System.Text.Json.JsonException or UnauthorizedAccessException)
            {
                failed++;
            }
        }
        cancel.ThrowIfCancellationRequested();
        return new SearchRun(new SearchResult([], requests, unavailable, limitReached), last, attempts, failed);
    }
}
