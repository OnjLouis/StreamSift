namespace StreamSift.Mobile;

internal sealed record TrackMetadata(string? Title, string? Artist, string? Album, string? Comment)
{
    private const int MaxCommentLength = 4096;

    internal string? Details => (Artist, Album) switch
    {
        (string artist, string album) => $"Artist: {artist}\nAlbum: {album}",
        (string artist, null) => $"Artist: {artist}",
        (null, string album) => $"Album: {album}",
        _ => null
    };

    internal static TrackMetadata? Create(string? title, string? artist, string? album, string? comment = null)
    {
        title = LiveAudioStream.CleanTitle(title);
        artist = LiveAudioStream.CleanTitle(artist);
        album = LiveAudioStream.CleanTitle(album);
        if (comment != null)
            comment = string.Concat(comment.Trim().Take(MaxCommentLength)
                .Where(character => !char.IsControl(character) || character is '\n' or '\r' or '\t')).Trim();
        if (string.IsNullOrWhiteSpace(comment)) comment = null;
        return (title ?? artist ?? album ?? comment) == null ? null : new(title, artist, album, comment);
    }
}
