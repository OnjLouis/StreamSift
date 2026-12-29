using System.Text;

namespace StreamSift;

public sealed record MediaFolder(string Name, Uri Url, bool Up = false)
{
    public override string ToString() => Up ? Name : $"{Name}, folder";

    public static bool IsShareSearch(string value)
    {
        if (value.Length > 1024 || value.Any(c => char.IsControl(c) || c is '\\' or '#' or '@') ||
            !Uri.TryCreate(value, UriKind.Absolute, out var url)) return false;
        if (GoogleDrive.Matches(url)) return url.Query is "?usp=sharing" or "?usp=drive_link";
        if (!DropboxFolder.Matches(url) ||
            !string.IsNullOrEmpty(url.UserInfo) || url.Segments.Length < 5 ||
            Path.HasExtension(Uri.UnescapeDataString(url.AbsolutePath.TrimEnd('/')))) return false;
        var fields = url.Query.TrimStart('?').Split('&');
        return fields.Length <= 2 && fields.Count(field => field.StartsWith("rlkey=", StringComparison.Ordinal)) == 1 &&
            fields.All(field => field == "dl=0" || field.StartsWith("rlkey=", StringComparison.Ordinal) &&
                field.Length is > 6 and <= 134 && field.Skip(6).All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_'));
    }

    internal static bool ValidName(string name) => name.Length is > 0 and <= 255 && !name.StartsWith('.') &&
        !name.Any(c => c is '/' or '\\' || char.IsControl(c));

    internal static MediaFolder[] Sorted(List<MediaFolder> children, Uri? parent)
    {
        children.Sort((x, y) => StringComparer.OrdinalIgnoreCase.Compare(x.Name, y.Name));
        if (parent != null) children.Insert(0, new("Up one level", parent, true));
        return children.ToArray();
    }

    public static string Caption(IReadOnlyList<MediaFolder> folders)
    {
        int count = folders.Count - (folders.Count != 0 && folders[0].Up ? 1 : 0);
        return count == 0 ? "Up one level" : count == 1 ? "Browse 1 folder" : $"Browse {count} folders";
    }
}

// Keep only the current path in memory. Shared URLs may carry access keys.
public sealed class FolderTrail
{
    private readonly List<(Uri Child, SearchResult Parent)> parents = [];
    private SearchResult? current;
    private SearchResult? pending;
    public Uri? ReturnTo { get; private set; }

    public void Open(MediaFolder folder)
    {
        ReturnTo = null;
        pending = null;
        if (folder.Up && parents.Count > 0)
        {
            (ReturnTo, pending) = parents[^1];
            parents.RemoveAt(parents.Count - 1);
        }
        else if (!folder.Up && current != null)
        {
            if (parents.Count == 12) parents.RemoveAt(0);
            parents.Add((folder.Url, current));
        }
    }

    public SearchResult? Begin(bool navigating, bool refresh)
    {
        var cached = navigating ? pending : null;
        pending = null;
        if (!navigating)
        {
            ReturnTo = null;
            if (!refresh) parents.Clear();
        }
        return cached;
    }

    public IReadOnlyList<MediaFolder> Remember(SearchResult result)
    {
        if (parents.Count > 0 && !result.Folders.Any(folder => folder.Up))
        {
            var child = parents[^1].Child;
            string path = child.AbsolutePath.TrimEnd('/');
            var parent = parents[^1].Parent.ListingAddress ?? new UriBuilder(child) { Path = path[..(path.LastIndexOf('/') + 1)] }.Uri;
            result = result with { Folders = [new("Up one level", parent, true), .. result.Folders] };
        }
        current = result.Folders.Count > 0 ? result : null;
        return result.Folders;
    }

    public int Selection(IReadOnlyList<MediaFolder> folders)
    {
        for (int i = 0; i < folders.Count; i++)
            if (folders[i].Url == ReturnTo) return i;
        return folders.Count > 1 && folders[0].Up ? 1 : 0;
    }
}

internal static class DropboxFolder
{
    internal static FileIndex Unavailable => new([], false, Notice: "Dropbox did not provide a public folder listing.");
    internal static bool Matches(Uri url) => url.Scheme == "https" && url.IsDefaultPort &&
        url.IdnHost is "www.dropbox.com" or "dropbox.com" && url.AbsolutePath.StartsWith("/scl/fo/", StringComparison.Ordinal);

    // Only read entries embedded in the public page. Never follow preview URLs or download the ZIP.
    internal static FileIndex Read(byte[] bytes, Uri page, CancellationToken token)
    {
        if (bytes.Length > Discovery.MetadataLimit) return Unavailable;
        const string marker = "registerStreamedPrefetch(\"";
        string html = Encoding.UTF8.GetString(bytes);
        int offset = 0;
        while ((offset = html.IndexOf(marker, offset, StringComparison.Ordinal)) >= 0)
        {
            token.ThrowIfCancellationRequested();
            offset += marker.Length;
            int end = html.IndexOf('"', offset);
            if (end < 0) break;
            try
            {
                if (end - offset > 16384 || !Encoding.UTF8.GetString(Convert.FromBase64String(html[offset..end]))
                    .Contains("SharedContentLinkFolderEntriesPropsPrefetch", StringComparison.Ordinal)) continue;
                int start = html.IndexOf('"', end + 1);
                if (start < 0 || html[(end + 1)..start].Trim() != ",") return Unavailable;
                end = html.IndexOf('"', ++start);
                if (end < 0) return Unavailable;
                return Entries(Convert.FromBase64String(html[start..end]), page, token);
            }
            catch (FormatException) { continue; }
            catch (InvalidDataException) { return Unavailable; }
        }
        return Unavailable;
    }

    private static FileIndex Entries(byte[] data, Uri page, CancellationToken token)
    {
        var folders = new List<MediaFolder>();
        var files = new List<Station>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string prefix = page.AbsolutePath.TrimEnd('/') + "/";
        if (page.Segments.Length < 5) return Unavailable;
        bool truncated = false;
        foreach (var field in Fields(data))
        {
            token.ThrowIfCancellationRequested();
            if (field.Id == 6 && field.Number == 1) truncated = true;
            if (field.Id != 5) continue;
            if (seen.Count >= FileIndex.TrackLimit) { truncated = true; break; }
            var row = Fields(field.Value).FirstOrDefault();
            if (row.Id is not (1 or 2)) continue;
            bool folder = row.Id == 2;
            string? name = null, link = null;
            long? size = null;
            DateTime? modified = null;
            foreach (var cell in Fields(row.Value))
            {
                if (cell.Id == (folder ? 2 : 3)) name = Encoding.UTF8.GetString(cell.Value.Span);
                if (cell.Id == (folder ? 4 : 6)) link = Encoding.UTF8.GetString(cell.Value.Span);
                if (!folder && cell.Id == 2 && cell.Number > 0) size = cell.Number;
                if (!folder && cell.Id == 8 && cell.Number is > 0 and <= 253402300799)
                    modified = DateTimeOffset.FromUnixTimeSeconds(cell.Number).LocalDateTime;
            }
            if (name == null || !MediaFolder.ValidName(name) || link == null ||
                !PublicNetwork.TryUrl(link, null, out var url) || !Matches(url) ||
                !url.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal) ||
                Uri.UnescapeDataString(url.AbsolutePath[prefix.Length..]) != name || !seen.Add(name)) continue;
            if (folder) folders.Add(new(name, url));
            else if (FileIndex.AudioFormat(name) is { } format)
            {
                var address = new UriBuilder(url) { Host = "dl.dropboxusercontent.com",
                    Query = string.Join("&", url.Query.TrimStart('?').Split('&').Where(q => q.StartsWith("rlkey=", StringComparison.Ordinal)).Append("raw=1")) }.Uri;
                files.Add(FileIndex.Track(address, page, name, format, null, size) with { DateModified = modified });
            }
        }
        Uri? parent = null;
        var path = page.AbsolutePath.TrimEnd('/');
        if (path.Count(c => c == '/') > 4)
            parent = new UriBuilder(page) { Path = path[..path.LastIndexOf('/')] }.Uri;
        return new(files, truncated, Notice: truncated ? "Dropbox returned a partial listing. More items may be available on the website." : null)
            { Folders = MediaFolder.Sorted(folders, parent) };
    }

    // Bounded protobuf reader for the three levels of the listing. Skip unknown fields.
    private readonly record struct Field(int Id, ReadOnlyMemory<byte> Value, long Number);
    private static IEnumerable<Field> Fields(ReadOnlyMemory<byte> data)
    {
        int pos = 0;
        long Integer()
        {
            long value = 0;
            for (int shift = 0; shift < 63 && pos < data.Length; shift += 7)
            {
                byte b = data.Span[pos++];
                value |= (long)(b & 127) << shift;
                if (b < 128) return value;
            }
            throw new InvalidDataException();
        }
        while (pos < data.Length)
        {
            long tag = Integer();
            if (tag < 8 || tag > uint.MaxValue) throw new InvalidDataException();
            int id = (int)(tag >> 3);
            if ((tag & 7) == 0) { yield return new(id, default, Integer()); continue; }
            long length = (tag & 7) switch { 1 => 8, 2 => Integer(), 5 => 4, _ => throw new InvalidDataException() };
            if (length > data.Length - pos) throw new InvalidDataException();
            yield return new(id, data.Slice(pos, (int)length), 0);
            pos += (int)length;
        }
    }
}
