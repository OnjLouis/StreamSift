namespace StreamSift;

public sealed record ResultInfoField(string Label, string Value, Uri? Link = null);

public static class ResultInformation
{
    public static ResultInfoField[] Fields(Station row, string? playingTitle = null)
    {
        string kind = row.IsVideo ? "Video" : row.IsPodcastEpisode ? "Podcast episode" : row.IsTrack ? "Track" : "Live stream";
        var fields = new List<ResultInfoField>
        {
            new("Type", kind),
            new("Format", row.Format)
        };
        if (row.Bitrate is int bitrate) fields.Add(new("Bitrate", $"{bitrate} kbps"));
        if (row.Listeners is int listeners) fields.Add(new("Listeners", listeners.ToString()));
        if (playingTitle is { Length: > 0 }) fields.Add(new("Playing", playingTitle));
        else if (row.ScanTitle is { Length: > 0 } title) fields.Add(new("Title", title));
        if (row.EpisodeDurationLabel is string duration) fields.Add(new("Duration", duration));
        if (row.DatePublishedLabel is string published) fields.Add(new("Date published", published));
        if (row.FileSizeLabel is string size) fields.Add(new("Size", size));
        if (row.DateModifiedLabel is string modified) fields.Add(new("Date modified", modified));
        fields.Add(new("Found on", row.FoundOn.AbsoluteUri, row.FoundOn));
        fields.Add(new("Address", row.Url.AbsoluteUri, row.Url));
        return fields.ToArray();
    }
}
