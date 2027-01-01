namespace StreamSift;

internal enum DetailKind { StreamAddress, FoundOn, Station, Format, Bitrate, Listeners, Selection, DateModified, FileSize, ScanTitle, DatePublished, Duration, Comment }
internal enum DetailAction { Search = 1, OpenBrowser, Copy, ScanServer, SavePlaylist, Review, AddPlaylist }

internal sealed record DetailRow(DetailKind Kind, string Label, string Value, Uri? Address = null,
    Station? PlaylistStation = null, bool FoundOnIsStream = false)
{
    private const int CommentPreviewLength = 160;
    internal Station? SourcePlaylist => Kind == DetailKind.FoundOn && !FoundOnIsStream
        ? FavouritePlaylist.SourcePlaylist(Address) : null;
    internal string Text => Label + ": " + Value;

    internal string Preview
    {
        get
        {
            if (Kind != DetailKind.Comment) return Text;
            var line = Value.Replace('\n', ' ').Replace('\r', ' ');
            if (line.Length <= CommentPreviewLength) return Label + ": " + line;
            int end = char.IsHighSurrogate(line[CommentPreviewLength - 1]) ? CommentPreviewLength - 1 : CommentPreviewLength;
            return Label + ": " + line[..end].TrimEnd() + "…";
        }
    }
    internal Uri? Server => (Kind == DetailKind.StreamAddress || FoundOnIsStream) && Address is Uri address
        ? new Uri(address.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped) + "/") : null;
    internal DetailAction? EnterAction => Address == null ? null :
        PlaylistStation != null ? DetailAction.SavePlaylist :
        !FoundOnIsStream ? DetailAction.Search :
        Server?.AbsoluteUri != Address.AbsoluteUri ? DetailAction.ScanServer : null;

    internal static DetailRow[] Rows(Station? station, int selectedCount)
    {
        if (station == null) return [];
        var rows = new List<DetailRow>
        {
            new(DetailKind.StreamAddress, station.IsTrack ? "Track address" : "Stream address", station.Url.AbsoluteUri, station.Url,
                PlaylistStation: station.IsHls ? station : null),
            new(DetailKind.FoundOn, "Found on", station.FoundOn.AbsoluteUri, station.FoundOn,
                FoundOnIsStream: station.FoundOn.AbsoluteUri == station.Url.AbsoluteUri),
            new(DetailKind.Station, station.IsTrack ? "Track" : "Station", station.Name),
            new(DetailKind.Format, "Format", station.Format),
            new(DetailKind.Bitrate, "Bitrate", station.Bitrate is int rate ? $"{rate} kbps" : "not reported")
        };
        if (station.Listeners is int count) rows.Add(new(DetailKind.Listeners, "Listeners at scan", count.ToString()));
        if (station.ScanTitle is string title) rows.Add(new(DetailKind.ScanTitle, "Playing", title));
        if (station.DatePublishedLabel is string published) rows.Add(new(DetailKind.DatePublished, "Date published", published));
        if (station.EpisodeDurationLabel is string duration) rows.Add(new(DetailKind.Duration, "Duration", duration));
        if (FmdxTuner.RecentReport(station.Url) is { } report) rows.Add(new(DetailKind.Comment, "Transmitter", report));
        if (station.ReceiverNotes is string notes) rows.Add(new(DetailKind.Comment, "Receiver notes", notes));
        if (station.PodcastComment is string comment) rows.Add(new(DetailKind.Comment, "Comment", comment));
        if (station.DateModifiedLabel is string modified) rows.Add(new(DetailKind.DateModified, "Date modified", modified));
        if (station.FileSizeLabel is string size) rows.Add(new(DetailKind.FileSize, "File size", size));
        if (selectedCount > 1) rows.Add(new(DetailKind.Selection, "Selection",
            $"Details for the first of {selectedCount} {(station.IsTrack ? "tracks" : "streams")}"));
        return rows.ToArray();
    }
}
