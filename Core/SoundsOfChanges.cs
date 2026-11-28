using AngleSharp.Dom;

namespace StreamSift;

internal static class SoundsOfChanges
{
    internal static bool IsPage(Uri page) => IsSite(page) && (IsCatalogue(page) || IsRecording(page));

    internal static IEnumerable<Link> Recordings(IDocument document, Uri page, CancellationToken token)
    {
        if (!IsCatalogue(page))
        {
            var heading = document.QuerySelector("main h1.wp-block-post-title");
            if (heading?.ParentElement is IElement feature && AudioLink(feature, heading, page) is Link recording)
                yield return recording;
            yield break;
        }

        var seen = new HashSet<Uri>();
        foreach (var card in document.QuerySelectorAll("#sound-filter-results article.sound"))
        {
            token.ThrowIfCancellationRequested();
            var heading = card.QuerySelector("a.post-title-link[href]");
            if (heading == null || !PublicNetwork.TryUrl(heading.GetAttribute("href")!, page, out var detail) ||
                !IsSite(detail) || !IsRecording(detail) || detail.Query.Length != 0 ||
                AudioLink(card, heading, detail) is not Link recording || !seen.Add(recording.Url)) continue;
            yield return recording;
        }
    }

    private static Link? AudioLink(IElement container, IElement heading, Uri detail)
    {
        var name = Extraction.Label(heading.TextContent);
        if (name == null) return null;

        Uri? wave = null;
        foreach (var source in container.QuerySelectorAll(".sound-player audio source[src]"))
        {
            if (!PublicNetwork.TryUrl(source.GetAttribute("src")!, detail, out var address) || !IsSite(address) ||
                address.Query.Length != 0 || !address.AbsolutePath.StartsWith("/soundfiles/", StringComparison.Ordinal))
                continue;

            // MP3 uses less bandwidth. WAV is supported by the mobile players for recordings without MP3.
            switch (Path.GetExtension(address.AbsolutePath).ToLowerInvariant())
            {
                case ".mp3": return Track(address);
                case ".wav": wave ??= address; break;
            }
        }
        return wave == null ? null : Track(wave);

        Link Track(Uri audio) => new(audio, detail, LinkKind.Audio, name, true, NameOrigin.Directory, PageAudio: true);
    }

    private static bool IsSite(Uri url) => url.Scheme == Uri.UriSchemeHttps && url.IsDefaultPort &&
        url.IdnHost is "www.soundsofchanges.eu" or "soundsofchanges.eu";

    private static bool IsCatalogue(Uri url) => url.AbsolutePath.Trim('/').Split('/') switch
    {
        ["sounds"] => true,
        ["sounds", "page", { Length: > 0 } index] => index.All(Ascii.IsDigit),
        _ => false
    };

    private static bool IsRecording(Uri url) => url.AbsolutePath.Trim('/').Split('/') is ["sound", { Length: > 0 }];
}
