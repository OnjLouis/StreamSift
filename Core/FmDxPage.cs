using AngleSharp.Dom;

namespace StreamSift;

internal static class FmDxPage
{
    internal static Station? Read(IDocument page, Uri address, bool local = false)
    {
        if (address.Query.Length != 0 || page.QuerySelector("button.playbutton:not([disabled])") == null ||
            !page.QuerySelectorAll("script[src$='/3las.js']").Any(script =>
                Uri.TryCreate(address, script.GetAttribute("src"), out var asset) && LocalMedia.SameOrigin(address, asset)))
            return null;
        var root = new UriBuilder(address) { Path = address.AbsolutePath.TrimEnd('/') + "/" }.Uri;
        return new Station(Extraction.Label(page.Title) ?? address.IdnHost, root,
            local ? LocalMedia.ReceiverFormat : "FM receiver", null, address, false) {
                LocalOnly = local,
                ReceiverNotes = Extraction.Label(page.QuerySelector("meta[name=description],meta[property='og:description']")?.GetAttribute("content"))
            };
    }
}
