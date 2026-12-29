using AngleSharp.Html.Parser;
using System.Text;

namespace StreamSift;

internal static class GoogleDrive
{
    private const int InitialPageSize = 50;
    private const string FilePrefix = "https://drive.usercontent.google.com/uc?id=";
    private const string Download = "&export=download";
    internal static FileIndex Unavailable => new([], false, Notice:
        "Google Drive did not offer public audio or folders. The link may require sign-in or permission.");

    internal static bool Matches(Uri page) => page.Scheme == "https" && page.IsDefaultPort &&
        page.IdnHost == "drive.google.com" && page.UserInfo.Length == 0 &&
        (page.AbsolutePath.StartsWith("/drive/", StringComparison.Ordinal) ||
         page.AbsolutePath.StartsWith("/file/d/", StringComparison.Ordinal));

    private static bool ValidId(string id) => id.Length is >= 10 and <= 128 &&
        id.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_');

    internal static FileIndex Read(byte[] bytes, Uri page, CancellationToken token)
    {
        if (!Matches(page) || bytes.Length > Discovery.MetadataLimit) return Unavailable;
        string html = Encoding.UTF8.GetString(bytes);
        var path = page.AbsolutePath.Trim('/').Split('/');
        var document = new HtmlParser().ParseDocument(html);
        if (path is ["file", "d", _] or ["file", "d", _, "view"])
        {
            string id = path[2];
            var name = document.QuerySelector("meta[property='og:title']")?.GetAttribute("content");
            if (!ValidId(id) || name == null || !MediaFolder.ValidName(name) || FileIndex.AudioFormat(name) is not string format)
                return Unavailable;
            string link = FilePrefix + id + Download;
            if (!html.Replace(@"\u003d", "=").Replace(@"\u0026", "&").Replace(@"\/", "/")
                .Contains("\"" + link + "\"", StringComparison.Ordinal)) return Unavailable;
            return new([FileIndex.Track(new Uri(link), page, name, format, null, null)], false);
        }

        if (path is not (["drive", "folders", _] or ["drive", "u", _, "folders", _]) || !ValidId(path[^1]))
            return Unavailable;
        var rows = document.QuerySelectorAll("tr[data-target='doc'][data-id]");
        if (rows.Length == 0) return Unavailable;
        var folders = new List<MediaFolder>();
        var tracks = new List<Station>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        bool partial = rows.Length >= InitialPageSize ||
            int.TryParse(rows[0].Closest("table")?.GetAttribute("aria-rowcount"), out int total) && total > rows.Length;
        foreach (var row in rows.Take(FileIndex.TrackLimit))
        {
            token.ThrowIfCancellationRequested();
            var id = row.GetAttribute("data-id")!;
            var name = row.QuerySelector("strong")?.TextContent.Trim();
            if (!ValidId(id) || id == path[^1] || name == null || !MediaFolder.ValidName(name) || !seen.Add(id)) continue;
            if (row.QuerySelectorAll("[aria-label]").Any(el => el.GetAttribute("aria-label") == name + " Shared folder" ||
                el.GetAttribute("aria-label") == name + " Folder"))
            {
                folders.Add(new(name, new Uri("https://drive.google.com/drive/folders/" + id)));
                continue;
            }
            if (FileIndex.AudioFormat(name) is not string format ||
                row.QuerySelector("button[aria-label='Download']:not([disabled]):not([aria-disabled='true']):not([hidden])") == null)
                continue;
            // Keep the stable public link. The player follows Google's redirect at playback time.
            var address = new Uri(FilePrefix + id + Download);
            var size = row.QuerySelector("[aria-label^='Size: ']")?.GetAttribute("aria-label")?.Split('\n')[0];
            var track = FileIndex.Track(address, page, name, format, null, null);
            if (size != null && FileIndex.FileSize(size[6..]) is { } length)
                track = track with { FileSizeBytes = length.Bytes, FileSizeLabel = length.Label };
            tracks.Add(track);
        }
        if (folders.Count == 0 && tracks.Count == 0 && !partial) return Unavailable;
        return new(tracks, partial, Notice: partial ? "Google Drive may have more items than this page shows." : null)
            { Folders = MediaFolder.Sorted(folders, null) };
    }
}
