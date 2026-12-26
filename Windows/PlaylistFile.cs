using System.Text;

namespace StreamSift;

internal static class PlaylistFile
{
    private static readonly UTF8Encoding Utf8 = new(false);

    internal static string SuggestedName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var name = string.Concat(value.Take(96).Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c)).Trim(' ', '.');
        if (name.Length == 0) return "Stream";
        var first = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        if (first is "CON" or "PRN" or "AUX" or "NUL" ||
            first.Length == 4 && (first.StartsWith("COM", StringComparison.Ordinal) || first.StartsWith("LPT", StringComparison.Ordinal)) &&
            first[3] is >= '0' and <= '9' or '\u00b9' or '\u00b2' or '\u00b3')
            return "_" + name;
        return name;
    }

    internal static string SuggestedName(IReadOnlyList<Station> stations) =>
        stations.Count == 1 ? SuggestedName(stations[0].Name) : "Streams";

    internal static string Text(IReadOnlyList<Station> stations)
    {
        if (stations.Count == 0) throw new InvalidDataException("Select at least one stream.");
        var playlist = new StringBuilder("#EXTM3U\r\n");
        foreach (var station in stations)
        {
            if (PodcastOpml.IsFeed(station)) throw new InvalidDataException("Open a podcast feed to choose an episode first.");
            if (!LocalMedia.TryPlaybackAddress(station, out var address))
                throw new InvalidDataException("A stream does not have a public HTTP or HTTPS address.");
            string title = string.Concat(station.Name.Take(160).Select(c => char.IsControl(c) ? ' ' : c)).Trim();
            playlist.Append("#EXTINF:-1,").Append(title).Append("\r\n").Append(address.AbsoluteUri).Append("\r\n");
        }
        return playlist.ToString();
    }

    internal static void Write(string path, IReadOnlyList<Station> stations, bool replace)
    {
        var payload = Text(stations);
        using var file = new FileStream(path, replace ? FileMode.Create : FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        try { using var writer = new StreamWriter(file, Utf8, leaveOpen: true); writer.Write(payload); }
        catch
        {
            // A failed new export must not leave an empty or partial file.
            file.Dispose();
            if (!replace) try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    internal static string SaveNew(string folder, IReadOnlyList<Station> stations)
    {
        Directory.CreateDirectory(folder);
        var stem = SuggestedName(stations);
        for (int i = 1; i <= 100; i++)
        {
            var path = Path.Combine(folder, i == 1 ? stem + ".m3u8" : $"{stem} ({i}).m3u8");
            try { Write(path, stations, replace: false); return path; }
            catch (IOException) when (File.Exists(path)) { }
        }
        throw new IOException("There are too many playlists with that name in the selected folder.");
    }
}
