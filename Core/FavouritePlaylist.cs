using System.Globalization;
using System.Text;

namespace StreamSift;

public sealed record FavouriteImport(Station[] Stations, int Skipped)
{
    public bool IsStreamSiftExport { get; init; }
    internal int Invalid { get; init; }
    internal int Parameters { get; init; }
    internal int Hls { get; init; }
    internal int Unsupported { get; init; }
    internal int Duplicates { get; init; }
    internal int Insecure { get; init; }
    internal int OverLimit { get; init; }
}

public static class FavouritePlaylist
{
    public const int MaxEntries = 512;
    internal const int MaxBytes = 2 * 1024 * 1024;
    private const string FormatComment = "#STREAMSIFT-FORMAT:";
    private const string ExportComment = "#STREAMSIFT-FAVOURITES:1";
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static string ImportSummary(FavouriteImport list, int added)
    {
        int skipped = list.Skipped + list.Stations.Length - added;
        return $"Added {added} {(added == 1 ? "favourite" : "favourites")}." +
            (skipped > 0 ? $" Skipped {skipped} {(skipped == 1 ? "entry" : "entries")}." : "");
    }

    public static string MobileImportSummary(FavouriteImport list, int added, int alreadySaved, int overLimit,
        int checking, int upgraded = 0, int noHttps = 0, int stopped = 0)
    {
        var lines = new List<string> { $"Added {added} {(added == 1 ? "favourite" : "favourites")}." };
        if (upgraded > 0) lines.Add($"Added {upgraded} more using verified HTTPS.");
        List<string> skipped = [];
        Add(alreadySaved, "already in Favourites", "already in Favourites");
        Add(list.Duplicates, "duplicate entry in the file", "duplicate entries in the file");
        Add(list.Invalid, "invalid or non-public address", "invalid or non-public addresses");
        Add(list.Parameters, "address with URL parameters, a fragment or credentials", "addresses with URL parameters, fragments or credentials");
        Add(list.Hls, "HLS playback link", "HLS playback links");
        Add(list.Unsupported, "unsupported playlist or media entry", "unsupported playlist or media entries");
        Add(list.OverLimit + overLimit, "over the favourites limit", "over the favourites limit");
        Add(list.Insecure + noHttps, "HTTP address without a verified HTTPS version", "HTTP addresses without a verified HTTPS version");
        if (skipped.Count > 0) lines.Add($"Skipped {string.Join("; ", skipped)}.");
        if (checking > 0) lines.Add($"Checking {checking} {(checking == 1 ? "entry" : "entries")} in the background.");
        if (stopped > 0) lines.Add($"Stopped checking {stopped} {(stopped == 1 ? "entry" : "entries")} after Favourites changed.");
        return string.Join(" ", lines);

        void Add(int count, string singular, string plural)
        {
            if (count > 0) skipped.Add($"{count} {(count == 1 ? singular : plural)}");
        }
    }

    public static bool CanSave(Station? station, bool httpsOnly = false) =>
        station is { IsVideo: false, IsHls: false } && SafeText(station.Name, 512) && SafeText(station.Format, 32) &&
        station.Format != PodcastOpml.FeedFormat && !station.Format.Equals("HLS", StringComparison.OrdinalIgnoreCase) &&
        StableAddress(station.Url, httpsOnly) &&
        !station.Url.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);

    public static Station SafeSource(Station station) =>
        station with { FoundOn = StableAddress(station.FoundOn, httpsOnly: false) ? station.FoundOn : station.Url, ScanTitle = null };

    public static byte[] Export(IEnumerable<Station> entries, bool httpsOnly = false)
    {
        var text = new StringBuilder("#EXTM3U\n").Append(ExportComment).Append('\n');
        foreach (var entry in entries.Where(row => CanSave(row, httpsOnly)).DistinctBy(row => row.Url).Take(MaxEntries))
        {
            text.Append("#EXTINF:").Append(entry.IsTrack ? "0," : "-1,").Append(entry.Name).Append('\n');
            text.Append(FormatComment).Append(entry.Format).Append('\n');
            text.Append(entry.Url.AbsoluteUri).Append('\n');
        }
        var bytes = Utf8.GetBytes(text.ToString());
        if (bytes.Length > MaxBytes) throw new InvalidDataException("The favourites playlist exceeds the file size limit.");
        return bytes;
    }

    public static async Task<FavouriteImport> ReadAsync(Stream input, bool httpsOnly = false, CancellationToken token = default) =>
        Parse(await ReadDocumentAsync(input, token).ConfigureAwait(false), httpsOnly);

    public static async Task<byte[]> ReadDocumentAsync(Stream input, CancellationToken token = default)
    {
        using var document = new MemoryStream();
        byte[] buffer = new byte[16384];
        while (document.Length <= MaxBytes)
        {
            int count = await input.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, MaxBytes + 1 - (int)document.Length)), token)
                .ConfigureAwait(false);
            if (count == 0) return document.ToArray();
            document.Write(buffer, 0, count);
        }
        throw new InvalidDataException("The favourites playlist exceeds the file size limit.");
    }

    public static FavouriteImport Parse(ReadOnlySpan<byte> bytes, bool httpsOnly = false)
    {
        if (bytes.Length > MaxBytes) throw new InvalidDataException("The favourites playlist exceeds the file size limit.");
        string content;
        try { content = Utf8.GetString(bytes).TrimStart('\uFEFF'); }
        catch (DecoderFallbackException error) { throw new InvalidDataException("Choose a UTF-8 M3U, M3U8 or PLS playlist.", error); }

        var entries = new List<Station>();
        var seen = new HashSet<Uri>();
        int invalid = 0, parameters = 0, hls = 0, unsupported = 0, duplicates = 0, insecure = 0, overLimit = 0;
        bool markedExport = false, allTagged = true, sawEntry = false;
        if (content.AsSpan().TrimStart().StartsWith("[playlist]", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var entry in Extraction.PlsEntries(content))
                Add(entry.Url.Trim(), entry.Name?.Trim(), null, entry.IsTrack);
            return Result();
        }

        using var reader = new StringReader(content);
        string? name = null, format = null;
        bool track = false;
        while (reader.ReadLine() is { } raw)
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith("#EXT-X-", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Choose a favourites playlist containing station or file addresses.");
            if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
            {
                int comma = line.IndexOf(',');
                name = comma >= 0 ? line[(comma + 1)..].Trim() : null;
                int durationEnd = comma >= 0 ? comma : line.Length;
                track = double.TryParse(line.AsSpan(8, durationEnd - 8), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out double seconds) && double.IsFinite(seconds) && seconds >= 0;
                format = null;
                continue;
            }
            if (line.StartsWith(FormatComment, StringComparison.OrdinalIgnoreCase))
            {
                format = line[FormatComment.Length..].Trim();
                continue;
            }
            if (line == ExportComment) markedExport = true;
            if (line[0] == '#') continue;
            Add(line, name, format, track);
            name = format = null;
            track = false;
        }
        return Result();

        FavouriteImport Result() => new(entries.ToArray(), invalid + parameters + hls + unsupported + duplicates + insecure + overLimit)
        {
            IsStreamSiftExport = markedExport || sawEntry && allTagged,
            Invalid = invalid, Parameters = parameters, Hls = hls, Unsupported = unsupported, Duplicates = duplicates,
            Insecure = insecure, OverLimit = overLimit
        };

        void Add(string line, string? entryName, string? entryFormat, bool isTrack)
        {
            sawEntry = true;
            allTagged &= SafeText(entryFormat, 32);
            if (Uri.TryCreate(line, UriKind.Absolute, out var raw) &&
                (raw.Query.Length > 1 || raw.Fragment.Length > 1 || raw.UserInfo.Length != 0))
            {
                parameters++;
                return;
            }
            if (line.Length > 2048 || !PublicNetwork.TryUrl(line, null, out var url) || url.HostNameType != UriHostNameType.Dns)
            {
                invalid++;
                return;
            }
            if (url.Query == "?") url = new UriBuilder(url) { Query = "" }.Uri;
            var title = SafeText(entryName, 512) ? entryName! : Extraction.Label(url.Segments.LastOrDefault()?.Trim('/')) ?? url.IdnHost;
            var station = new Station(title, url, SafeText(entryFormat, 32) ? entryFormat! : FormatFromAddress(url),
                null, url, false, IsTrack: isTrack);
            if (url.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) ||
                station.Format.Equals("HLS", StringComparison.OrdinalIgnoreCase)) hls++;
            else if (!CanSave(station)) unsupported++;
            else if (httpsOnly && url.Scheme != Uri.UriSchemeHttps) insecure++;
            else if (!seen.Add(url)) duplicates++;
            else if (entries.Count >= MaxEntries) overLimit++;
            else entries.Add(station);
        }
    }

    public static Uri[] HttpsAlternatives(Station station)
    {
        if (!CanSave(station) || station.Url.Scheme != Uri.UriSchemeHttp) return [];
        var secure = new UriBuilder(station.Url) { Scheme = Uri.UriSchemeHttps };
        if (station.Url.IsDefaultPort) return [new UriBuilder(secure.Uri) { Port = -1 }.Uri];
        return new[] { secure.Uri, new UriBuilder(secure.Uri) { Port = -1 }.Uri }.Distinct().ToArray();
    }

    public static Task<Station?> VerifyHttpsAlternativeAsync(Station station, HttpClient publicClient, CancellationToken token) =>
        new Discovery(publicClient).VerifyFavouriteHttpsAsync(station, token);

    private static string FormatFromAddress(Uri url) => Path.GetExtension(url.AbsolutePath).ToLowerInvariant() switch
    {
        ".mp3" => "MP3", ".mp2" => "MP2", ".aac" or ".aacp" or ".m4a" => "AAC", ".wav" => "WAV",
        ".ogg" or ".oga" => "Ogg", ".opus" => "Opus", ".flac" => "FLAC",
        _ => "Audio"
    };

    private static bool SafeText(string? value, int length) =>
        value is { Length: > 0 } && value.Length <= length && !value.Any(char.IsControl);

    private static bool StableAddress(Uri? url, bool httpsOnly) =>
        url is { IsAbsoluteUri: true, HostNameType: UriHostNameType.Dns } &&
        (!httpsOnly || url.Scheme == Uri.UriSchemeHttps) && url.AbsoluteUri.Length <= 2048 &&
        url.Query.Length == 0 && url.Fragment.Length == 0 && url.UserInfo.Length == 0 &&
        PublicNetwork.TryUrl(url.AbsoluteUri, null, out _);
}
