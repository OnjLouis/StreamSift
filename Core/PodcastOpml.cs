using System.Text;
using System.Xml;

namespace StreamSift;

public sealed record PodcastImport(PodcastShow[] Shows, int Duplicates, int Invalid)
{
    public (PodcastShow[] Shows, int Added, int Duplicates, int OverLimit, string Summary) Merge(
        IEnumerable<PodcastShow> existing, int limit)
    {
        var subscriptions = existing.ToList();
        var seen = subscriptions.Select(show => show.Feed).ToHashSet();
        int added = 0, duplicates = Duplicates, overLimit = 0;
        foreach (var show in Shows)
        {
            if (!seen.Add(show.Feed)) duplicates++;
            else if (subscriptions.Count >= limit) overLimit++;
            else
            {
                subscriptions.Add(show);
                added++;
            }
        }
        string summary = $"Added {added} podcast {(added == 1 ? "subscription" : "subscriptions")}.";
        if (duplicates + Invalid + overLimit > 0)
            summary += $" Skipped {duplicates} duplicates, {Invalid} invalid or unsupported feeds and {overLimit} over the limit.";
        return (subscriptions.ToArray(), added, duplicates, overLimit, summary);
    }
}

public static class PodcastOpml
{
    public const string Filename = "StreamSift Podcasts.opml";
    public const string FeedFormat = "Podcast feed";
    public const int MaxSubscriptions = 256;
    private const int MaxDepth = 64;

    public static bool IsFile(string? name) =>
        string.Equals(Path.GetExtension(name), ".opml", StringComparison.OrdinalIgnoreCase);

    public static bool CanSubscribe(PodcastShow? show) =>
        show is { Title.Length: > 0 and <= 512, Feed: { IsAbsoluteUri: true, Scheme: "https" } address } &&
        !show.Title.Any(char.IsControl) &&
        (show.Publisher == null || show.Publisher.Length is > 0 and <= 256 && !show.Publisher.Any(char.IsControl)) &&
        address.AbsoluteUri.Length <= 2048 && address.Fragment.Length == 0 && address.UserInfo.Length == 0 &&
        SafeQuery(address.Query) && PublicNetwork.TryUrl(address.AbsoluteUri, null, out _);

    private static bool SafeQuery(string query)
    {
        if (query.Length == 0) return true;
        var fields = query[1..].Split('=', 2);
        return fields is ["feed" or "xml_feed", { Length: > 0 and <= 128 } value] &&
            value.All(character => character is >= '0' and <= '9' or >= 'A' and <= 'Z' or >= 'a' and <= 'z' or '-' or '_' or '.');
    }

    public static async Task<PodcastImport> ReadAsync(Stream input, CancellationToken token = default) =>
        Parse(await FavouritePlaylist.ReadDocumentAsync(input, token).ConfigureAwait(false));

    public static PodcastImport Parse(byte[] bytes)
    {
        if (bytes.Length > FavouritePlaylist.MaxBytes) throw new InvalidDataException("The OPML file is too large.");
        using var stream = new MemoryStream(bytes, writable: false);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = FavouritePlaylist.MaxBytes,
            IgnoreComments = true
        });
        var feeds = new List<PodcastShow>();
        var seen = new HashSet<Uri>();
        int invalid = 0, duplicates = 0;
        bool body = false, inBody = false;
        try
        {
            if (reader.MoveToContent() != XmlNodeType.Element || reader.LocalName != "opml")
                throw new InvalidDataException("Choose an OPML file containing podcast feeds.");
            while (reader.Read())
            {
                if (reader.Depth > MaxDepth) throw new InvalidDataException("The OPML folders are nested too deeply.");
                if (reader.Depth == 1 && reader.LocalName == "body")
                {
                    inBody = reader.NodeType == XmlNodeType.Element && !reader.IsEmptyElement;
                    body = true;
                }
                if (!inBody || reader.NodeType != XmlNodeType.Element || reader.LocalName != "outline") continue;
                string? address = reader.GetAttribute("xmlUrl") ?? reader.GetAttribute("xmlurl");
                string? type = reader.GetAttribute("type");
                if (address == null && type is not ("rss" or "atom")) continue;
                if (!PublicNetwork.TryUrl(address?.Trim() ?? "", null, out var feed))
                {
                    invalid++;
                    continue;
                }
                var name = reader.GetAttribute("title")?.Trim();
                if (string.IsNullOrWhiteSpace(name)) name = reader.GetAttribute("text")?.Trim();
                if (string.IsNullOrWhiteSpace(name)) name = feed.IdnHost;
                var show = new PodcastShow(name, null, feed);
                if (!CanSubscribe(show)) invalid++;
                else if (!seen.Add(feed)) duplicates++;
                else feeds.Add(show);
            }
        }
        catch (XmlException error) { throw new InvalidDataException("The OPML file is incomplete or invalid.", error); }
        if (!body) throw new InvalidDataException("The OPML file has no body.");
        return new(feeds.ToArray(), duplicates, invalid);
    }

    public static byte[] Export(IEnumerable<PodcastShow> shows)
    {
        using var output = new MemoryStream();
        using (var writer = XmlWriter.Create(output, new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = true }))
        {
            writer.WriteStartElement("opml");
            writer.WriteAttributeString("version", "2.0");
            writer.WriteStartElement("head");
            writer.WriteElementString("title", "StreamSift Podcasts");
            writer.WriteEndElement();
            writer.WriteStartElement("body");
            foreach (var show in shows.Where(CanSubscribe).DistinctBy(show => show.Feed))
            {
                writer.WriteStartElement("outline");
                writer.WriteAttributeString("type", "rss");
                writer.WriteAttributeString("text", show.Title);
                writer.WriteAttributeString("title", show.Title);
                writer.WriteAttributeString("xmlUrl", show.Feed.AbsoluteUri);
                writer.WriteEndElement();
            }
            writer.WriteEndElement();
            writer.WriteEndElement();
        }
        return output.ToArray();
    }

    public static bool IsFeed(Station? station) => station is { Format: FeedFormat, IsTrack: false, IsVideo: false, IsHls: false } &&
        station.Url == station.FoundOn && CanSubscribe(new(station.Name, null, station.Url));

    public static Station AsFavourite(PodcastShow show) =>
        new(show.Title, show.Feed, FeedFormat, null, show.Feed, false);

    public static PodcastShow[] FromFavourites(IEnumerable<Station> stations) =>
        stations.Where(IsFeed).Select(entry => new PodcastShow(entry.Name, null, entry.Url)).ToArray();
}
