using AngleSharp.Dom;

namespace StreamSift;

public static class OpenWebRxPage
{
    public const string Provider = "OpenWebRX";
    public const string MediaFormat = Provider + " receiver";
    public const string DirectoryUrl = "https://www.receiverbook.de/";

    public static Station? Read(IDocument page, Uri address, bool local = false)
    {
        if (address.Query.Length != 0 || page.QuerySelector("#openwebrx-frequency-container") == null ||
            !page.QuerySelectorAll("script[src]").Any(script =>
                Uri.TryCreate(address, script.GetAttribute("src"), out var asset) &&
                LocalMedia.SameOrigin(address, asset) &&
                (asset.AbsolutePath.EndsWith("/compiled/receiver.js", StringComparison.Ordinal) ||
                 asset.AbsolutePath.EndsWith("/openwebrx.js", StringComparison.Ordinal))))
            return null;

        var root = new UriBuilder(address) { Path = address.AbsolutePath.TrimEnd('/') + "/" }.Uri;
        return new Station(Extraction.Label(page.Title) ?? address.IdnHost, root, MediaFormat,
            null, root, false) {
                LocalOnly = local,
                ReceiverNotes = Extraction.Label(page.QuerySelector("meta[name=description],meta[property='og:description']")?.GetAttribute("content"))
            };
    }
}
