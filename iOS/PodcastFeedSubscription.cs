namespace StreamSift.Mobile;

internal static class PodcastFeedSubscription
{
    internal const string AddressHelp = "Enter the public HTTPS address of a podcast feed.";
    internal const string InvalidFeed = "Could not read a podcast feed at this address.";

    internal static bool TryAddress(string? text, out Uri feed)
    {
        feed = null!;
        if (!PublicNetwork.TryUrl(text?.Trim() ?? "", null, out var address) ||
            !SessionStore.CanSubscribe(new PodcastShow("Podcast", null, address))) return false;
        feed = address;
        return true;
    }

    internal static async Task<PodcastShow?> ReadAsync(Uri feed, CancellationToken cancellation)
    {
        using var client = PublicNetwork.CreateClient();
        var search = new SearchSequence(client);
        var result = await search.FindPodcastEpisodesAsync(feed, cancellation, preferHttpsPlayback: true)
            .ConfigureAwait(false);
        return SessionStore.CanSubscribe(result.Podcast) ? result.Podcast : null;
    }
}
