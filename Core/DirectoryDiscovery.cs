using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml;
using System.Xml.Linq;

namespace StreamSift;

public sealed class DirectoryDiscovery(HttpClient client, string? cacheDirectory = null)
{
    private const int MaxCatalogueBytes = 96 * 1024 * 1024, MaxMatches = 24, MaxCombinedMatches = 48;
    private static readonly TimeSpan CacheAge = TimeSpan.FromHours(24), CacheTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan FallbackCacheAge = TimeSpan.FromDays(30);
    private const string MirrorPool = "all.api.radio-browser.info", MirrorSuffix = ".api.radio-browser.info";
    private const int MaxDiscoveredMirrors = 3;
    private static readonly TimeSpan MirrorLookupLimit = TimeSpan.FromSeconds(4), MirrorHeaderLimit = TimeSpan.FromSeconds(6);
    private static readonly string[] FallbackMirrors = ["de1.api.radio-browser.info", "de2.api.radio-browser.info"];
    private static readonly Uri Catalogue = new("https://de1.api.radio-browser.info/json/stations/search?hidebroken=true&order=votes&reverse=true&limit=70000");
    private static readonly Uri ProviderPage = new("https://www.radio-browser.info/");
    private static readonly Uri Iprd = new("https://iprd-org.github.io/iprd/site_data/metadata/catalog.json");
    private static readonly Uri IprdPage = new("https://iprd-org.github.io/iprd/");
    private static readonly Uri OpenStationsPage = new("https://github.com/niftyopen/OpenStations");
    private static readonly Lazy<DirectoryEntry[]> OpenStations = new(ReadOpenStations);
    private static readonly Uri XiphPage = new("https://dir.xiph.org/");
    private static readonly Uri XiphExport = new("https://dir.xiph.org/yp.xml");
    private static readonly TimeSpan XiphLookupLimit = TimeSpan.FromSeconds(25);
    private const int QuickMatchLimit = 8, QuickResponseBytes = 256 * 1024;
    private static readonly TimeSpan QuickMirrorHeaderLimit = TimeSpan.FromSeconds(2.5);
    private static readonly TimeSpan GenreLookupLimit = TimeSpan.FromSeconds(10);

    internal Func<CancellationToken, Task<IReadOnlyList<string?>>> FindMirrors { get; init; } = DiscoverMirrorsAsync;

    public async Task<SearchResult> FindAsync(Uri start, CancellationToken cancel, IProgress<int>? progress = null,
        Action<Station>? verified = null)
    {
        if (!PublicNetwork.TryUrl(start.AbsoluteUri, null, out start)) throw new ArgumentException("Invalid public address.");
        var startHost = HostKey(start);
        var startPath = start.AbsolutePath.TrimEnd('/');
        // Default HTTP/HTTPS sites can be equivalent, but custom ports may be different radio tenants.
        var matches = await FindLinksAsync(ProviderPage, (_, home) => HostKey(home) == startHost &&
            (start.IsDefaultPort ? home.IsDefaultPort : home.Scheme == start.Scheme && home.Port == start.Port) &&
            (startPath.Length == 0 || home.AbsolutePath.TrimEnd('/') == startPath) ? 2 : 0, cancel);
        return await new Discovery(client).VerifyListedAsync(start, matches.Select(match => match.Link), cancel, progress,
            verified: verified);
    }

    internal async Task<SearchResult> FindByNameAsync(string name, CancellationToken cancel, bool preferHttpsPlayback = false,
        Action<Station>? onVerified = null)
    {
        string query = SearchSequence.StationWords(SearchSequence.StationText(name));
        if (query.Length == 0) return new SearchResult([], 0, 0, false);
        var compactQuery = SearchSequence.CompactStationKey(query);
        int Score(DirectoryEntry entry, Uri _)
        {
            var key = SearchSequence.StationWords(entry.Name ?? "");
            if (key == query) return 2;
            if (compactQuery.Length >= 4 && SearchSequence.CompactStationKey(key) == compactQuery) return 2;
            return (" " + key + " ").Contains(" " + query + " ", StringComparison.Ordinal) ? 1 : 0;
        }

        var xiphMatches = MatchXiphAsync(Score, cancel);
        var sources = await Task.WhenAll(MatchProvider(ProviderPage), MatchProvider(IprdPage)).ConfigureAwait(false);
        int failed = sources.Count(matches => matches == null);
        cancel.ThrowIfCancellationRequested();
        var candidates = sources.OfType<List<Ranked>>().SelectMany(matches => matches)
            .Concat(CuratedMatches(Score))
            .OrderByDescending(match => match.Score).Select(match => match.Link)
            .DistinctBy(link => link.Url.AbsoluteUri, StringComparer.Ordinal).Take(MaxMatches).ToArray();
        var discovery = new Discovery(client);
        var verified = await discovery.VerifyListedAsync(ProviderPage, candidates, cancel,
            preferHttpsPlayback: preferHttpsPlayback, verified: onVerified);
        var supplement = await xiphMatches.ConfigureAwait(false);
        cancel.ThrowIfCancellationRequested();
        if (supplement == null)
        {
            if (failed == 2 && verified.Stations.Count == 0) throw new HttpRequestException("The public radio directories were unavailable.");
            return verified with { Unreachable = verified.Unreachable + failed + 1 };
        }
        var attempted = candidates.Select(link => link.Url).Concat(verified.Stations.Select(row => row.Url)).ToHashSet();
        var xiph = await discovery.VerifyListedAsync(XiphPage,
            supplement.Select(match => match.Link).Where(link => !attempted.Contains(link.Url)),
            cancel, preferHttpsPlayback: preferHttpsPlayback, verified: onVerified);
        return Combine(verified, xiph, failed);

        async Task<List<Ranked>?> MatchProvider(Uri provider)
        {
            try { return await FindLinksAsync(provider, Score, cancel).ConfigureAwait(false); }
            catch (Exception error) when (!cancel.IsCancellationRequested && IsDirectoryFailure(error)) { return null; }
        }
    }

    internal async Task<SearchResult> FindByGenreAsync(string name, string tag, CancellationToken cancel,
        bool preferHttpsPlayback, Action<Station>? onVerified = null)
    {
        var genreKey = SearchSequence.StationWords(tag);
        int Score(DirectoryEntry entry, Uri _) => entry.Genre?.Split([',', ';', '|'], StringSplitOptions.RemoveEmptyEntries)
            .Any(genre => SearchSequence.StationWords(genre) == genreKey) == true ? 2 : 0;
        var xiphMatches = MatchXiphAsync(Score, cancel);
        var primary = await FindRadioBrowserGenreAsync(name, tag, cancel, preferHttpsPlayback, onVerified).ConfigureAwait(false);
        var matches = await xiphMatches.ConfigureAwait(false);
        var existing = primary.Stations.Select(row => row.Url).ToHashSet();
        var additional = (matches ?? []).Concat(primary.Stations.Count == 0 ? CuratedMatches(Score) : []).Select(match => match.Link)
            .Where(link => existing.Add(link.Url)).Take(MaxMatches);
        var xiph = await new Discovery(client).VerifyListedAsync(XiphPage,
            additional,
            cancel, preferHttpsPlayback: preferHttpsPlayback, verified: onVerified == null ? null : station =>
            {
                if (!station.IsTrack && !station.IsVideo &&
                    (!preferHttpsPlayback || station.Url.Scheme == Uri.UriSchemeHttps)) onVerified(station);
            }).ConfigureAwait(false);
        xiph = xiph with { Stations = xiph.Stations.Where(station => !station.IsTrack && !station.IsVideo &&
            (!preferHttpsPlayback || station.Url.Scheme == Uri.UriSchemeHttps)).ToArray() };
        var joined = Combine(primary, xiph, matches == null ? 1 : 0);
        return joined with { ListingNotice = joined.Stations.Count == 0 ? $"No playable {name} radio stations found." : null };
    }

    private async Task<SearchResult> FindRadioBrowserGenreAsync(string name, string tag, CancellationToken cancel,
        bool preferHttpsPlayback, Action<Station>? onVerified)
    {
        var endpoint = new Uri(Catalogue, $"/json/stations/search?tag={Uri.EscapeDataString(tag)}" +
            $"&tagExact=true&hidebroken=true&order=votes&reverse=true&limit={MaxMatches}" +
            (preferHttpsPlayback ? "&is_https=true" : ""));
        var candidates = new Dictionary<Uri, Link>();
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel))
        {
            deadline.CancelAfter(GenreLookupLimit);
            try
            {
                using var response = await OpenMirrorAsync(endpoint, FallbackMirrors, QuickMirrorHeaderLimit, deadline.Token);
                using var source = await response.Content.ReadAsStreamAsync(deadline.Token);
                using var bounded = new BoundedInput(source, limit: QuickResponseBytes);
                await foreach (var entry in ReadRadioBrowserEntries(bounded, deadline.Token))
                {
                    if (entry?.Name is not { Length: > 0 } display) continue;
                    if (!PublicNetwork.TryUrl(entry.Homepage ?? "", null, out var home)) home = ProviderPage;
                    if (!TryStream(entry.Url, home, out var stream)) continue;
                    Uri? alternate = TryStream(entry.Resolved, home, out var resolved) && resolved != stream ? resolved : null;
                    candidates.TryAdd(stream, new Link(stream, ProviderPage, LinkKind.Audio, Extraction.StationName(display),
                        true, NameOrigin.Directory, alternate));
                    if (candidates.Count == MaxMatches) break;
                }
            }
            catch (Exception error) when (!cancel.IsCancellationRequested && IsDirectoryFailure(error))
            {
                return new SearchResult([], 1, 1, deadline.IsCancellationRequested,
                    ListingNotice: $"The radio directory could not search for {name} right now.");
            }
        }

        var verified = await new Discovery(client).VerifyListedAsync(ProviderPage, candidates.Values, cancel,
            preferHttpsPlayback: preferHttpsPlayback, verified: onVerified == null ? null : station =>
            {
                if (!station.IsTrack && !station.IsVideo &&
                    (!preferHttpsPlayback || station.Url.Scheme == Uri.UriSchemeHttps)) onVerified(station);
            }).ConfigureAwait(false);
        var stations = verified.Stations.Where(station => !station.IsTrack && !station.IsVideo &&
            (!preferHttpsPlayback || station.Url.Scheme == Uri.UriSchemeHttps)).ToArray();
        return verified with { Stations = stations, Requests = verified.Requests + 1,
            ListingNotice = stations.Length == 0 ? $"No playable {name} radio stations found." : null };
    }

    public async Task<IReadOnlyList<Station>> FindQuickByNameAsync(string name, CancellationToken cancel)
    {
        if (!SearchSequence.CanSearchStation(name)) throw new ArgumentException("Invalid station name.", nameof(name));
        var endpoint = new Uri(Catalogue, $"/json/stations/search?name={Uri.EscapeDataString(name)}" +
            $"&nameExact=true&hidebroken=true&order=votes&reverse=true&limit={QuickMatchLimit}");
        var candidates = new List<Link>();
        try
        {
            using var response = await OpenMirrorAsync(endpoint, FallbackMirrors, QuickMirrorHeaderLimit, cancel)
                .ConfigureAwait(false);
            using var source = await response.Content.ReadAsStreamAsync(cancel).ConfigureAwait(false);
            using var bounded = new BoundedInput(source, limit: QuickResponseBytes);
            var key = SearchSequence.StationWords(name);
            await foreach (var entry in ReadRadioBrowserEntries(bounded, cancel).ConfigureAwait(false))
            {
                if (entry?.Name is not { } display || SearchSequence.StationWords(display) != key) continue;
                if (!PublicNetwork.TryUrl(entry.Homepage ?? "", null, out var home)) home = ProviderPage;
                if (!TryStream(entry.Url, home, out var stream)) continue;
                Uri? alternate = TryStream(entry.Resolved, home, out var resolved) && resolved != stream ? resolved : null;
                candidates.Add(new Link(stream, ProviderPage, LinkKind.Audio, Extraction.StationName(display), true,
                    NameOrigin.Directory, alternate));
                if (candidates.Count == QuickMatchLimit) break;
            }
        }
        catch (Exception error) when (!cancel.IsCancellationRequested && IsDirectoryFailure(error)) { return []; }

        if (candidates.Count == 0) return [];
        var verified = await new Discovery(client).VerifyListedAsync(ProviderPage, candidates, cancel,
            preferHttpsPlayback: true).ConfigureAwait(false);
        return verified.Stations.Where(row => !row.IsTrack && !row.IsVideo && row.Url.Scheme == Uri.UriSchemeHttps)
            .ToArray();
    }

    private static bool IsDirectoryFailure(Exception error) => error is
        HttpRequestException or IOException or InvalidDataException or JsonException or XmlException or
        OperationCanceledException or UnauthorizedAccessException;

    private sealed record Ranked(Link Link, int Score);

    private static DirectoryEntry[] ReadOpenStations()
    {
        using var stream = typeof(DirectoryDiscovery).Assembly.GetManifestResourceStream("StreamSift.OpenStations.json")!;
        using var data = JsonDocument.Parse(stream);
        return data.RootElement.GetProperty("stations").EnumerateArray().Select(row =>
            new DirectoryEntry(row.GetProperty("name").GetString(), null, row.GetProperty("url").GetString(),
                null, row.GetProperty("genre").GetString())).ToArray();
    }

    private static IEnumerable<Ranked> CuratedMatches(Func<DirectoryEntry, Uri, int> score)
    {
        foreach (var entry in OpenStations.Value)
        {
            int rank = score(entry, OpenStationsPage);
            if (rank > 0 && TryStream(entry.Url, OpenStationsPage, out var stream))
                yield return new Ranked(new Link(stream, OpenStationsPage, LinkKind.Audio, Extraction.StationName(entry.Name),
                    true, NameOrigin.Directory), rank);
        }
    }

    private static SearchResult Combine(SearchResult primary, SearchResult supplement, int failed = 0) =>
        new(primary.Stations.Concat(supplement.Stations).DistinctBy(row => row.Url).Take(MaxCombinedMatches).ToArray(),
            primary.Requests + supplement.Requests, primary.Unreachable + supplement.Unreachable + failed,
            primary.LimitReached || supplement.LimitReached);

    private async Task<List<Ranked>?> MatchXiphAsync(Func<DirectoryEntry, Uri, int> score, CancellationToken cancel)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(XiphLookupLimit);
        try { return await FindLinksAsync(XiphPage, score, limit.Token).ConfigureAwait(false); }
        catch (Exception error) when (!cancel.IsCancellationRequested && IsDirectoryFailure(error)) { return null; }
    }

    public static Task PrepareRadioBrowserAsync(string? cacheDirectory = null, CancellationToken cancel = default) =>
        Task.Run(async () =>
        {
            using var client = PublicNetwork.CreateClient();
            try { await new DirectoryDiscovery(client, cacheDirectory).WarmRadioBrowserAsync(cancel); }
            catch (Exception error) when (IsDirectoryFailure(error)) { }
        });

    internal Task WarmRadioBrowserAsync(CancellationToken cancel) =>
        FindLinksAsync(ProviderPage, static (_, _) => 0, cancel, warm: true);

    private async Task<List<Ranked>> FindLinksAsync(Uri provider, Func<DirectoryEntry, Uri, int> score,
        CancellationToken cancel, bool warm = false)
    {
        var root = cacheDirectory ?? (OperatingSystem.IsMacOS()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Caches", "StreamSift")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StreamSift", "Cache"));
        var cache = Path.Combine(root, provider == XiphPage ? "xiph-v2.json.gz" :
            provider == IprdPage ? "iprd-v1.json.gz" : "radio-browser-v1.json.gz");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(warm ? TimeSpan.FromMinutes(6) : CacheTimeout);
        var token = deadline.Token;
        var age = File.Exists(cache) ? DateTime.UtcNow - File.GetLastWriteTimeUtc(cache) : TimeSpan.MaxValue;
        bool fresh = age < CacheAge;
        List<Ranked> matches = [];
        if (fresh)
        {
            if (warm) return [];
            try { matches = await MatchAsync(cache, provider, score, token); }
            catch (Exception error) when (error is JsonException or InvalidDataException or IOException) { fresh = false; }
        }
        if (!fresh)
        {
            Directory.CreateDirectory(root);
            // macOS runs each lookup in its own scanner process. A file lock covers both processes and threads.
            FileStream? writerLock = null;
            if (provider == ProviderPage)
            {
                while (writerLock == null)
                {
                    token.ThrowIfCancellationRequested();
                    try { writerLock = File.Open(cache + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None); }
                    catch (IOException) when (File.Exists(cache + ".lock"))
                    {
                        if (warm) return [];
                        if (File.Exists(cache) && DateTime.UtcNow - File.GetLastWriteTimeUtc(cache) < FallbackCacheAge)
                            return await MatchAsync(cache, provider, score, token);
                        await Task.Delay(250, token);
                    }
                }
            }
            using var lease = writerLock;
            if (lease != null && (warm || age >= CacheAge) && File.Exists(cache) &&
                DateTime.UtcNow - File.GetLastWriteTimeUtc(cache) < CacheAge)
                return warm ? [] : await MatchAsync(cache, provider, score, token);
            var incoming = new List<Ranked>();
            var temp = lease == null ? Path.Combine(root, $"station-catalogue-{Guid.NewGuid():N}.tmp") : cache + ".partial";
            if (lease != null && File.Exists(temp)) File.Delete(temp);
            try
            {
                using var response = await OpenAsync();
                response.EnsureSuccessStatusCode();
                await using (var source = await response.Content.ReadAsStreamAsync(token))
                await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                await using (var zip = new GZipStream(file, CompressionLevel.Fastest))
                {
                    using var writer = new Utf8JsonWriter(zip);
                    using var bounded = new BoundedInput(source, token);
                    writer.WriteStartArray();
                    int kept = 0;
                    await foreach (var entry in ReadEntriesAsync(bounded, provider, token))
                    {
                        if (entry == null || !PublicNetwork.TryUrl(entry.Homepage ?? "", null, out var home) ||
                            !TryStream(entry.Url, home, out var stream)) continue;
                        if (!warm && provider == ProviderPage && score(entry, home) is > 0 and var rank)
                        {
                            Uri? alternate = TryStream(entry.Resolved, home, out var alt) && alt != stream ? alt : null;
                            var link = new Link(stream, provider, LinkKind.Audio, Extraction.StationName(entry.Name),
                                true, NameOrigin.Directory, alternate);
                            if (incoming.Count(match => match.Score == rank) < MaxMatches &&
                                incoming.All(match => match.Link.Url != stream)) incoming.Add(new Ranked(link, rank));
                        }
                        writer.WriteStartObject();
                        writer.WriteString("name", Extraction.StationName(entry.Name));
                        writer.WriteString("homepage", entry.Homepage);
                        writer.WriteString("url", entry.Url);
                        if (entry.Genre is { Length: > 0 and <= 512 } genre) writer.WriteString("genre", genre);
                        if (TryStream(entry.Resolved, home, out var resolved) && resolved != stream)
                            writer.WriteString("url_resolved", entry.Resolved);
                        writer.WriteEndObject();
                        if (++kept % 128 == 0) await writer.FlushAsync(token);
                    }
                    if (kept == 0 && (warm || File.Exists(cache)))
                        throw new InvalidDataException("The directory refresh contained no usable stations.");
                    writer.WriteEndArray();
                    await writer.FlushAsync(token);
                }
                // Keep the last complete catalogue if this download is incomplete or invalid.
                matches = await MatchAsync(temp, provider, score, token, validateAll: true);
                File.Move(temp, cache, overwrite: true);
            }
            catch (Exception error) when (!cancel.IsCancellationRequested && IsDirectoryFailure(error))
            {
                if (warm) throw;
                // Only complete, validated rows are candidates. Never replace the cache with a partial download.
                cancel.ThrowIfCancellationRequested();
                if (age < FallbackCacheAge && File.Exists(cache))
                {
                    try { matches = await MatchAsync(cache, provider, score, cancel, validateAll: true); }
                    catch (Exception readError) when (incoming.Count > 0 && !cancel.IsCancellationRequested &&
                        IsDirectoryFailure(readError)) { }
                }
                if (incoming.Count == 0 && matches.Count == 0) throw;
                matches = incoming.Concat(matches).OrderByDescending(match => match.Score)
                    .DistinctBy(match => match.Link.Url).Take(MaxMatches).ToList();
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        return matches;

        Task<HttpResponseMessage> OpenAsync()
        {
            if (provider == XiphPage) return client.GetAsync(XiphExport, HttpCompletionOption.ResponseHeadersRead, token);
            if (provider == IprdPage) return client.GetAsync(Iprd, HttpCompletionOption.ResponseHeadersRead, token);
            return OpenCatalogueAsync(token);
        }
    }

    private static async IAsyncEnumerable<DirectoryEntry?> ReadEntriesAsync(Stream source, Uri provider,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        if (provider == XiphPage)
        {
            await foreach (var entry in ReadXiphEntriesAsync(source, token))
                yield return entry;
            yield break;
        }
        if (provider != IprdPage)
        {
            await foreach (var entry in ReadRadioBrowserEntries(source, token))
                yield return entry;
            yield break;
        }
#if NET6_0
        var catalog = await JsonSerializer.DeserializeAsync<IprdCatalogue>(source, cancellationToken: token);
#else
        var catalog = await JsonSerializer.DeserializeAsync(source, CatalogueJson.Default.IprdCatalogue, token);
#endif
        if (catalog?.Stations == null) throw new JsonException("The IPRD stations list is missing.");
        foreach (var station in catalog.Stations)
        {
            token.ThrowIfCancellationRequested();
            if (station?.Streams == null) continue;
            foreach (var stream in station.Streams.Take(12))
                yield return new DirectoryEntry(station.Name, station.Website, stream?.Url, null);
        }
    }

    private static async IAsyncEnumerable<DirectoryEntry> ReadXiphEntriesAsync(Stream source,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        using var reader = XmlReader.Create(source, new XmlReaderSettings
        {
            Async = true, DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
            MaxCharactersInDocument = MaxCatalogueBytes
        });
        if (await reader.MoveToContentAsync() != XmlNodeType.Element || reader.Name != "directory")
            throw new XmlException("The Icecast directory document is missing.");
        while (await reader.ReadAsync())
        {
            token.ThrowIfCancellationRequested();
            if (reader.NodeType != XmlNodeType.Element || reader.Depth != 1 || reader.Name != "entry") continue;
            using var item = reader.ReadSubtree();
            var entry = await XElement.LoadAsync(item, LoadOptions.None, token);
            var name = Extraction.StationName((string?)entry.Element("server_name"));
            var address = (string?)entry.Element("listen_url");
            if (name != null && !string.IsNullOrWhiteSpace(address))
                yield return new DirectoryEntry(name, XiphPage.AbsoluteUri, address, null, (string?)entry.Element("genre"));
        }
    }

    private static async Task<List<Ranked>> MatchAsync(string path, Uri provider, Func<DirectoryEntry, Uri, int> score,
        CancellationToken token, bool validateAll = false)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 65536, true);
        if (file.Length > MaxCatalogueBytes) throw new InvalidDataException("The cached directory exceeds the size limit.");
        await using var zip = new GZipStream(file, CompressionMode.Decompress);
        using var bounded = new BoundedInput(zip);
        var exact = new Dictionary<string, Ranked>(StringComparer.Ordinal);
        var partial = new Dictionary<string, Ranked>(StringComparer.Ordinal);
        await foreach (var entry in ReadRadioBrowserEntries(bounded, token))
        {
            if (exact.Count == MaxMatches || entry == null ||
                !PublicNetwork.TryUrl(entry.Homepage ?? "", null, out var home)) continue;
            int rank = score(entry, home);
            if (rank == 0 || !TryStream(entry.Url, home, out var stream)) continue;
            var group = rank == 2 ? exact : partial;
            if (group.Count == MaxMatches) continue;
            Uri? resolved = TryStream(entry.Resolved, home, out var alternate) && alternate != stream ? alternate : null;
            group.TryAdd(stream.AbsoluteUri, new Ranked(new Link(stream, provider, LinkKind.Audio, Extraction.StationName(entry.Name),
                true, NameOrigin.Directory, resolved), rank));
            if (!validateAll && exact.Count == MaxMatches) break;
        }
        return exact.Values.Concat(partial.Values).DistinctBy(match => match.Link.Url.AbsoluteUri, StringComparer.Ordinal)
            .Take(MaxMatches).ToList();
    }

    private static bool TryStream(string? raw, Uri home, out Uri stream) =>
        PublicNetwork.TryUrl(raw ?? "", null, out stream) &&
        (!PublicNetwork.IsDiFm(home) || PublicNetwork.IsDiFm(stream));

    private async Task<HttpResponseMessage> OpenCatalogueAsync(CancellationToken token) =>
        await OpenMirrorAsync(Catalogue, MirrorOrder(await FindMirrors(token)), MirrorHeaderLimit, token);

    private async Task<HttpResponseMessage> OpenMirrorAsync(Uri address, IEnumerable<string> hosts, TimeSpan headerLimit,
        CancellationToken token)
    {
        foreach (var host in hosts)
        {
            token.ThrowIfCancellationRequested();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(headerLimit);
            var endpoint = new UriBuilder(address) { Host = host }.Uri;
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
            request.Headers.UserAgent.ParseAdd("StreamSift/1.0 public-directory-lookup");
            try
            {
                var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                if (response.IsSuccessStatusCode) return response;
                response.Dispose();
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is HttpRequestException or OperationCanceledException) { }
        }
        throw new HttpRequestException("No Radio Browser mirror responded successfully.");
    }

    // Radio Browser's DNS mirror discovery, suggested by Jeff Bishop (QUILL Radio).
    private static async Task<IReadOnlyList<string?>> DiscoverMirrorsAsync(CancellationToken cancel)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(MirrorLookupLimit);
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(MirrorPool, deadline.Token);
            var names = addresses.Where(PublicNetwork.IsPublic).Distinct().Take(MaxDiscoveredMirrors * 2)
                .Select(async address =>
                {
                    try { return (await Dns.GetHostEntryAsync(address.ToString(), deadline.Token)).HostName; }
                    catch (SocketException) { return null; }
                });
            return await Task.WhenAll(names).WaitAsync(deadline.Token);
        }
        catch (Exception error) when (!cancel.IsCancellationRequested &&
            error is SocketException or OperationCanceledException or ArgumentException) { return []; }
    }

    private static string[] MirrorOrder(IEnumerable<string?> discovered)
    {
        var hosts = discovered.OfType<string>().Select(name => name.TrimEnd('.').ToLowerInvariant())
            .Where(IsMirror).Distinct(StringComparer.Ordinal).ToArray();
        for (int index = hosts.Length - 1; index > 0; index--)
        {
            int other = Random.Shared.Next(index + 1);
            (hosts[index], hosts[other]) = (hosts[other], hosts[index]);
        }
        return [..hosts.Take(MaxDiscoveredMirrors), ..FallbackMirrors];

        static bool IsMirror(string host) => host.EndsWith(MirrorSuffix, StringComparison.Ordinal) &&
            !FallbackMirrors.Contains(host, StringComparer.Ordinal) &&
            host[..^MirrorSuffix.Length] is { Length: > 0 and <= 63 } label &&
            label[0] != '-' && label[^1] != '-' &&
            label.All(c => Ascii.IsLower(c) || Ascii.IsDigit(c) || c == '-');
    }

    private static string HostKey(Uri address)
    {
        var host = address.IdnHost.TrimEnd('.').ToLowerInvariant();
        return host.StartsWith("www.", StringComparison.Ordinal) ? host[4..] : host;
    }

    private static IAsyncEnumerable<DirectoryEntry?> ReadRadioBrowserEntries(Stream stream, CancellationToken token) =>
#if NET6_0
        JsonSerializer.DeserializeAsyncEnumerable<DirectoryEntry>(stream, cancellationToken: token);
#else
        JsonSerializer.DeserializeAsyncEnumerable(stream, CatalogueJson.Default.DirectoryEntry, cancellationToken: token);
#endif

    private sealed class BoundedInput(Stream source, CancellationToken readToken = default, int limit = MaxCatalogueBytes) : Stream
    {
        private int read;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            readToken.ThrowIfCancellationRequested();
            return Checked(source.Read(buffer, offset, count));
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Checked(await source.ReadAsync(buffer, cancellationToken.CanBeCanceled ? cancellationToken : readToken));
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private int Checked(int count)
        {
            read += count;
            if (read > limit) throw new InvalidDataException("The public directory exceeds the size limit.");
            return count;
        }
    }
}

internal sealed record DirectoryEntry(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("homepage")] string? Homepage,
    [property: JsonPropertyName("url")] string? Url,
    [property: JsonPropertyName("url_resolved")] string? Resolved,
    [property: JsonPropertyName("genre")] string? Genre = null);

internal sealed record IprdCatalogue([property: JsonPropertyName("stations")] IprdStation?[]? Stations);
internal sealed record IprdStation(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("website")] string? Website,
    [property: JsonPropertyName("streams")] IprdStream?[]? Streams);
internal sealed record IprdStream([property: JsonPropertyName("url")] string? Url);

#if !NET6_0
[JsonSerializable(typeof(DirectoryEntry))]
[JsonSerializable(typeof(IprdCatalogue))]
internal sealed partial class CatalogueJson : JsonSerializerContext;
#endif
