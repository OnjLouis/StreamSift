namespace StreamSift.Mobile;

internal static class CastStation
{
    internal const int BufferTimeoutMilliseconds = 60_000;
    private const int MaxEntries = 128;
    private static readonly Dictionary<string, (string Mime, long Expires)> Formats = new();
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);

    internal static void Observe(Uri original, string? type)
    {
        // Keep the address selected by the listener, never a redirected or signed CDN address.
        var mime = type?.ToLowerInvariant() switch
        {
            "audio/mpeg" or "audio/mp3" or "audio/x-mp3" => "audio/mpeg",
            "audio/aac" or "audio/aacp" or "audio/x-aac" or "audio/aac+" => "audio/aac",
            "application/vnd.apple.mpegurl" or "application/x-mpegurl" => "application/x-mpegURL",
            _ => null
        };
        if (mime == null || !FavouritePlaylist.CanSave(new Station("Radio", original, "Audio", null, original, false))) return;
        lock (Formats)
        {
            if (Formats.Count >= MaxEntries) Formats.Remove(Formats.MinBy(entry => entry.Value.Expires).Key);
            Formats[original.AbsoluteUri] = (mime, Environment.TickCount64 + (long)Lifetime.TotalMilliseconds);
        }
    }

    private static string? Detected(Uri address)
    {
        lock (Formats)
            return Formats.TryGetValue(address.AbsoluteUri, out var entry) && entry.Expires > Environment.TickCount64
                ? entry.Mime : null;
    }

    private static bool PublicStation(Station? item) =>
        item is { IsTrack: false, IsVideo: false, LocalOnly: false } && FavouritePlaylist.CanSave(item) &&
        FmdxReceiver.FromStation(item) == null;

    internal static bool CanCheck(Station? item) =>
        item != null && item.Format.Equals("Audio", StringComparison.OrdinalIgnoreCase) && PublicStation(item);

    internal static async Task<string?> ResolveAsync(Station item, CancellationToken token, HttpClient? client = null)
    {
        var known = ContentType(item);
        if (known != null || !CanCheck(item)) return known;

        // Switching directly between Cast stations skips the phone's normal playback request.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        using var owned = client == null ? PublicNetwork.CreateClient() : null;
        try
        {
            using var response = await PublicLiveRadio.OpenAsync(client ?? owned!, item.Url, deadline.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || deadline.IsCancellationRequested) return null;
            Observe(item.Url, response.Content.Headers.ContentType?.MediaType);
            return ContentType(item);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException)
        {
            return null;
        }
    }

    internal static string LocalReason(Station item) =>
        item.IsTrack || item.IsVideo ? "Casting stopped. Files and podcasts play on this device." :
        !PublicStation(item) ? "Casting stopped. The speaker needs a direct public radio address." :
        CanCheck(item) ? "Casting stopped. Could not confirm a supported audio format. Playing on this device." :
        "Casting stopped. This station is not MP3, AAC or live HLS. Playing on this device.";

    // A receiver must be able to fetch the original address without a phone-side relay.
    internal static string? ContentType(Station? item)
    {
        if (item == null || !PublicStation(item)) return null;
        if (item.IsHls) return "application/x-mpegURL";
        return item.Format.ToUpperInvariant() switch
        {
            "MP3" or "MPEG AUDIO" => "audio/mpeg",
            "AAC" or "AAC+" or "AAC-LC" or "HE-AAC" or "AACP" => "audio/aac",
            "AUDIO" when Detected(item.Url) is { } detected => detected,
            "AUDIO" when item.Url.AbsolutePath.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase) => "audio/mpeg",
            "AUDIO" when item.Url.AbsolutePath.EndsWith(".aac", StringComparison.OrdinalIgnoreCase) => "audio/aac",
            _ => null
        };
    }

    internal static string ButtonLabel(string? device) => device == null ? "Cast" : $"Stop casting to {device}";
    internal const string Unsupported = "Could not confirm a Cast format. Choose a public MP3, AAC or live HLS radio station.";
}
