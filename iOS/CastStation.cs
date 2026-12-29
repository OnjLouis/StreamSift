namespace StreamSift.Mobile;

internal static class CastStation
{
    // A receiver must be able to fetch the original address without a phone-side relay.
    internal static string? ContentType(Station? item)
    {
        if (item is not { IsTrack: false, IsVideo: false, LocalOnly: false } ||
            !FavouritePlaylist.CanSave(item) || FmdxReceiver.FromStation(item) != null) return null;
        if (item.IsHls) return "application/x-mpegURL";
        return item.Format.ToUpperInvariant() switch
        {
            "MP3" or "MPEG AUDIO" => "audio/mpeg",
            "AAC" or "AAC+" or "AAC-LC" or "HE-AAC" or "AACP" => "audio/aac",
            "AUDIO" when item.Url.AbsolutePath.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase) => "audio/mpeg",
            "AUDIO" when item.Url.AbsolutePath.EndsWith(".aac", StringComparison.OrdinalIgnoreCase) => "audio/aac",
            _ => null
        };
    }

    internal static string ButtonLabel(string? device) => device == null ? "Cast" : $"Stop casting to {device}";
    internal const string Unsupported = "Choose a public MP3, AAC or live HLS radio station to cast.";
}
