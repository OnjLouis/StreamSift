using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace StreamSift;

internal static class PodcastFeed
{
    private static readonly XNamespace Atom = "http://www.w3.org/2005/Atom";
    private static readonly XNamespace Content = "http://purl.org/rss/1.0/modules/content/";
    private static readonly XNamespace ITunes = "http://www.itunes.com/dtds/podcast-1.0.dtd";
    internal const string EmptyNotice = "The podcast feed lists no supported audio enclosures.";

    internal static bool IsFeedType(string? type) => type?.Split(';')[0].Trim().ToLowerInvariant() is
        "application/rss+xml" or "application/atom+xml";

    internal static bool LooksLikeFeed(string text) =>
        text.TrimStart('\uFEFF', ' ', '\t', '\r', '\n').StartsWith('<') &&
        (text.Contains("<rss", StringComparison.OrdinalIgnoreCase) || text.Contains(Atom.NamespaceName, StringComparison.Ordinal));

    internal static IEnumerable<(Uri Address, bool Subscription)> Advertised(IDocument document, Uri page)
    {
        foreach (var link in document.QuerySelectorAll("link[rel][type][href], a[href]"))
        {
            if (!PublicNetwork.TryUrl(link.GetAttribute("href") ?? "", page, out var address)) continue;
            bool typed = IsFeedType(link.GetAttribute("type"));
            if (link.LocalName == "link")
            {
                var rel = link.GetAttribute("rel")?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (typed && rel?.Contains("alternate", StringComparer.OrdinalIgnoreCase) == true) yield return (address, false);
            }
            else if (typed || FileIndex.SameOrigin(page, address) &&
                (link.TextContent.Contains("subscribe", StringComparison.OrdinalIgnoreCase) ||
                 link.TextContent.Contains("RSS", StringComparison.OrdinalIgnoreCase)) &&
                (Path.GetExtension(address.AbsolutePath).ToLowerInvariant() is ".xml" or ".rss" or ".atom" ||
                 address.Query.TrimStart('?').Split('&').Any(field =>
                     field.StartsWith("xml_feed=", StringComparison.OrdinalIgnoreCase))))
                yield return (address, true);
        }
    }

    internal static FileIndex? Read(byte[] content, Uri address, Uri foundOn, CancellationToken token)
    {
        try
        {
            using var reader = XmlReader.Create(new MemoryStream(content, writable: false), new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, CloseInput = true,
                MaxCharactersInDocument = Discovery.MetadataLimit
            });
            var root = XDocument.Load(reader).Root;
            if (root == null) return null;
            bool atom = root.Name == Atom + "feed";
            var channel = atom ? root : root.Name == "rss" ? root.Element("channel") : null;
            if (channel == null) return null;
            var episodes = channel.Elements(atom ? Atom + "entry" : "item");
            string name = CleanShowLabel(channel.Element(atom ? Atom + "title" : "title")?.Value, 512) ?? address.IdnHost;
            string? publisher = CleanShowLabel(atom ? channel.Element(Atom + "author")?.Element(Atom + "name")?.Value :
                channel.Element(ITunes + "author")?.Value, 256);
            var show = new PodcastShow(name, publisher, address);

            var showArtwork = Artwork(atom ? root : root.Element("channel")!, address);
            var tracks = new List<Station>();
            var seen = new HashSet<Uri>();
            foreach (var episode in episodes)
            {
                token.ThrowIfCancellationRequested();
                var links = atom ? episode.Elements(Atom + "link").Where(link => (string?)link.Attribute("rel") == "enclosure") :
                    episode.Elements("enclosure");
                var episodeKey = EpisodeKey(episode, atom, address);
                (DateTimeOffset? Published, int? Duration, string? Comment)? metadata = null;
                foreach (var link in links)
                {
                    if (!PublicNetwork.TryUrl((string?)link.Attribute(atom ? "href" : "url") ?? "", address, out var media)) continue;
                    var file = Uri.UnescapeDataString(media.Segments.LastOrDefault() ?? "");
                    var type = ((string?)link.Attribute("type"))?.Split(';')[0].Trim().ToLowerInvariant();
                    if (type?.StartsWith("video/", StringComparison.Ordinal) == true) continue;
                    var format = FileIndex.AudioFormat(file) ?? (type switch
                    {
                        "audio/mpeg" or "audio/mp3" => "MP3", "audio/mp2" => "MP2", "audio/aac" => "AAC",
                        "audio/mp4" or "audio/x-m4a" => "M4A", "audio/flac" or "audio/x-flac" => "FLAC",
                        "audio/wav" or "audio/x-wav" => "WAV", "audio/ogg" => "Ogg audio", "audio/opus" => "Ogg Opus",
                        _ => null
                    });
                    if (format == null || !seen.Add(media)) continue;
                    if (tracks.Count == FileIndex.TrackLimit) return new(tracks, true, PreferListedOrder: true) { Podcast = show };
                    var title = episode.Element(atom ? Atom + "title" : "title")?.Value;
                    long? size = long.TryParse((string?)link.Attribute("length"), NumberStyles.None,
                        CultureInfo.InvariantCulture, out long bytes) && bytes > 0 ? bytes : null;
                    var details = metadata ?? (Published(episode, atom), Duration(episode), Comment(episode, atom));
                    metadata = details;
                    tracks.Add(FileIndex.Track(media, foundOn, file, format, title, size) with
                    {
                        IsPodcastEpisode = true, PodcastArtwork = Artwork(episode, address) ?? showArtwork,
                        PodcastEpisodeKey = episodeKey, DatePublished = details.Item1,
                        EpisodeDurationSeconds = details.Item2, PodcastComment = details.Item3
                    });
                }
            }
            return new(tracks, false, PreferListedOrder: true, Notice: tracks.Count == 0 ? EmptyNotice : null) { Podcast = show };
        }
        catch (XmlException) { return null; }
    }

    private static string? CleanShowLabel(string? value, int limit)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return string.Join(" ", value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Where(character => !char.IsControl(character)).Take(limit).ToArray() is { Length: > 0 } characters
            ? new string(characters) : null;
    }

    private static bool PublicImageOptions(string query)
    {
        if (query.Length == 0) return true;
        foreach (var part in query[1..].Split('&'))
        {
            var field = part.Split('=', 2);
            if (field.Length != 2) return false;
            var value = field[1].ToLowerInvariant();
            if (field[0].ToLowerInvariant() switch
            {
                "w" or "h" or "width" or "height" or "s" or "c" or "q" or "quality" or "size" or "v"
                    => value.Length is > 0 and <= 10 && value.All(char.IsAsciiDigit),
                "f" or "format" or "fm" => value is "jpg" or "jpeg" or "png" or "webp" or "auto",
                "fit" => value is "crop" or "cover" or "contain" or "scale" or "fill",
                _ => false
            }) continue;
            return false;
        }
        return true;
    }

    private static Uri? Artwork(XElement node, Uri feed)
    {
        var candidates = new[] { (string?)node.Element(ITunes + "image")?.Attribute("href"),
            node.Element("image")?.Element("url")?.Value, node.Element(Atom + "logo")?.Value,
            node.Element(Atom + "icon")?.Value };
        foreach (var value in candidates)
            if (!string.IsNullOrWhiteSpace(value) && PublicNetwork.TryUrl(value.Trim(), feed, out var url) &&
                url.Scheme == Uri.UriSchemeHttps && url.AbsoluteUri.Length <= 2048 && PublicImageOptions(url.Query))
                return url;
        return null;
    }

    private static string? EpisodeKey(XElement episode, bool atom, Uri feed)
    {
        var id = episode.Element(atom ? Atom + "id" : "guid")?.Value.Trim();
        if (id is not { Length: > 0 and <= 2048 } || id.Any(char.IsControl)) return null;
        // Keep RSS identity stable across enclosure redirects and token changes without persisting either URL.
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"podcast\n{feed.AbsoluteUri}\n{id}")));
    }

    private static DateTimeOffset? Published(XElement episode, bool atom) =>
        DateTimeOffset.TryParse(episode.Element(atom ? Atom + "published" : "pubDate")?.Value,
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var published) ? published : null;

    private static int? Duration(XElement episode)
    {
        var pieces = episode.Element(ITunes + "duration")?.Value.Trim().Split(':');
        if (pieces == null || pieces.Length > 3) return null;
        long total = 0;
        for (int i = 0; i < pieces.Length; i++)
        {
            if (!int.TryParse(pieces[i], NumberStyles.None, CultureInfo.InvariantCulture, out int number) ||
                i > 0 && number >= 60) return null;
            total = total * 60 + number;
            if (total > int.MaxValue) return null;
        }
        return total > 0 ? (int)total : null;
    }

    private static string? Comment(XElement episode, bool atom)
    {
        XName[] sources = atom ? [Atom + "content", Atom + "summary"] : [Content + "encoded", "description", ITunes + "summary"];
        foreach (var name in sources)
        {
            if (episode.Element(name) is not { } element || string.IsNullOrWhiteSpace(element.Value)) continue;
            string text = element.Value;
            if ((!atom || (string?)element.Attribute("type") is "html" or "xhtml") &&
                (element.HasElements || text.IndexOfAny(['<', '&']) >= 0))
            {
                if (element.HasElements) text = string.Concat(element.Nodes().Select(node => node.ToString()));
                var document = new HtmlParser().ParseDocument(text);
                foreach (var hidden in document.QuerySelectorAll("script, style, template")) hidden.Remove();
                foreach (var block in document.QuerySelectorAll("p, div, li, br, h1, h2, h3, h4, blockquote"))
                    block.AppendChild(document.CreateTextNode("\n"));
                text = document.Body?.TextContent ?? "";
            }
            string result = string.Join('\n', text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n')
                .Select(line => string.Join(' ', line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)))
                .Where(line => line.Length != 0));
            if (result.Length != 0) return result;
        }
        return null;
    }
}
