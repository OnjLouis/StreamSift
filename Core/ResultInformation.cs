namespace StreamSift;

public sealed record ResultInfoField(string Label, string Value, Uri? Link = null)
{
    public bool IsTitle { get; init; }
}

public static class ResultInformation
{
    public static ResultInfoField[] Fields(Station row, string? playingTitle = null)
    {
        string kind = FavouritePlaylist.IsPlaylist(row) ? "Playlist" : row.IsVideo ? "Video" : row.IsPodcastEpisode ? "Podcast episode" : row.IsTrack ? "Track" : "Live stream";
        var fields = new List<ResultInfoField>
        {
            new("Type", kind),
            new("Format", row.Format)
        };
#if NET7_0_OR_GREATER
        if (FmdxTuner.RecentReport(row.Url) is { } report) fields.Add(new("Transmitter", report));
#endif
        if (!string.IsNullOrWhiteSpace(row.ReceiverNotes)) fields.Add(new("Receiver notes", row.ReceiverNotes));
        if (row.Bitrate is int bitrate) fields.Add(new("Bitrate", $"{bitrate} kbps"));
        if (row.Listeners is int listeners) fields.Add(new("Listeners", listeners.ToString()));
        if (!string.IsNullOrWhiteSpace(playingTitle)) fields.Add(new("Playing", playingTitle) { IsTitle = true });
        else if (!string.IsNullOrWhiteSpace(row.ScanTitle)) fields.Add(new("Title", row.ScanTitle) { IsTitle = true });
        if (row.EpisodeDurationLabel is string duration) fields.Add(new("Duration", duration));
        if (row.DatePublishedLabel is string published) fields.Add(new("Date published", published));
        if (row.FileSizeLabel is string size) fields.Add(new("Size", size));
        if (row.DateModifiedLabel is string modified) fields.Add(new("Date modified", modified));
        fields.Add(new("Found on", row.FoundOn.AbsoluteUri, row.FoundOn));
        fields.Add(new("Address", row.Url.AbsoluteUri, row.Url));
        return fields.ToArray();
    }
}
