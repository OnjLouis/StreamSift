using System.Net;
using System.Net.Http.Headers;

namespace StreamSift;

public static class PublicLiveRadio
{
    // HTTPS-only remains the default for files, feeds and HLS playlists.
    public static bool CanUseHttp(Station station) => station is { IsTrack: false, IsHls: false, IsVideo: false } &&
        station.Url.Scheme == Uri.UriSchemeHttp && PublicNetwork.TryUrl(station.Url.AbsoluteUri, null, out _);

    public static async Task<HttpResponseMessage> OpenAsync(HttpClient client, Uri address, CancellationToken token,
        bool icy = false, RangeHeaderValue? range = null)
    {
        if (address.Scheme != Uri.UriSchemeHttp) return await OpenChainAsync(client, address, false, icy, range, token).ConfigureAwait(false);
        using (var attempt = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            attempt.CancelAfter(TimeSpan.FromSeconds(3));
            var https = new UriBuilder(address) { Scheme = Uri.UriSchemeHttps, Port = address.IsDefaultPort ? -1 : address.Port }.Uri;
            try
            {
                var candidate = await OpenChainAsync(client, https, false, icy, range, attempt.Token).ConfigureAwait(false);
                if (candidate.IsSuccessStatusCode && IsAudio(candidate.Content.Headers.ContentType?.MediaType)) return candidate;
                candidate.Dispose();
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is HttpRequestException or IOException or OperationCanceledException) { }
        }
        return await OpenChainAsync(client, address, true, icy, range, token).ConfigureAwait(false);
    }

    public static bool IsAudio(string? type) => type is not ("audio/mpegurl" or "audio/x-mpegurl") &&
        (type?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true ||
        type is "application/ogg" or "application/octet-stream");

    private static async Task<HttpResponseMessage> OpenChainAsync(HttpClient client, Uri address, bool allowHttp,
        bool icy, RangeHeaderValue? range, CancellationToken token)
    {
        for (int hop = 0; hop <= 5; hop++)
        {
            if (!PublicNetwork.TryUrl(address.AbsoluteUri, null, out address) || !allowHttp && address.Scheme != Uri.UriSchemeHttps)
                throw new HttpRequestException("The station address is invalid.");
            using var request = new HttpRequestMessage(HttpMethod.Get, address)
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact
            };
            request.Headers.UserAgent.ParseAdd("StreamSift");
            request.Headers.Range = range;
            if (icy) request.Headers.TryAddWithoutValidation("Icy-MetaData", "1");
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)) return response;
            using (response)
            {
                if (response.Headers.Location is not Uri target ||
                    !PublicNetwork.TryUrl(target.OriginalString, address, out address))
                    throw new HttpRequestException("The station redirect is invalid.");
            }
        }
        throw new HttpRequestException("Too many station redirects.");
    }
}
