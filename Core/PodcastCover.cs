namespace StreamSift;

public static class PodcastCover
{
    private const int MaxBytes = 4 * 1024 * 1024;
    public static async Task<byte[]?> LoadAsync(Uri url, CancellationToken token)
    {
        if (!url.IsAbsoluteUri) return null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            using var client = PublicNetwork.CreateClient();
            for (int hop = 0; hop < 4; hop++)
            {
                if (url.Scheme != Uri.UriSchemeHttps || !PublicNetwork.TryUrl(url.AbsoluteUri, null, out _)) return null;
                using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                    .ConfigureAwait(false);
                if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 &&
                    response.Headers.Location is Uri redirect && PublicNetwork.TryUrl(redirect.ToString(), url, out var target))
                {
                    url = target;
                    continue;
                }
                if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxBytes ||
                    response.Content.Headers.ContentType?.MediaType is not ("image/jpeg" or "image/png" or "image/webp")) return null;
                await using var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                using var bytes = new MemoryStream();
                byte[] buffer = new byte[16384];
                int count;
                while ((count = await input.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0)
                {
                    if (bytes.Length + count > MaxBytes) return null;
                    bytes.Write(buffer, 0, count);
                }
                return bytes.ToArray();
            }
        }
        catch (Exception e) when (e is IOException or HttpRequestException or OperationCanceledException) { }
        return null;
    }
}
