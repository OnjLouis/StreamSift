using System.Net;
using System.Net.Http.Headers;
using StreamSift;
using StreamSift.Mobile;

internal static class FavouriteImportChecks
{
    internal static async Task<int> RunAsync()
    {
        var list = FavouritePlaylist.Parse("""
            #EXTM3U
            https://audio.example/listen?
            https://audio.example/listen
            file:///invalid
            https://audio.example/track?token=fixture
            https://audio.example/index.m3u8
            http://audio.example:8000/old
            """u8);
        string reasons = FavouritePlaylist.MobileImportSummary(list, 1, 0, 0, 1);
        Require(list.Stations.Length == 3 && list.Skipped == 3 &&
            reasons.Contains("duplicate entry") && reasons.Contains("invalid or non-public") &&
            reasons.Contains("URL parameters") && list.Stations[1].IsHls && reasons.Contains("background"),
            "The import explains each kind of skip and keeps HTTP entries for checking.");
        var exported = FavouritePlaylist.Parse("""
            #EXTM3U
            #EXTINF:-1,Already imported
            #STREAMSIFT-FORMAT:Audio
            https://audio.example/listen
            #EXTINF:-1,Also in the other playlist after the HTTPS check
            #STREAMSIFT-FORMAT:Audio
            https://audio.example/old
            #EXTINF:-1,Only in the export
            #STREAMSIFT-FORMAT:Audio
            https://audio.example/unique
            """u8);
        Require(exported.IsStreamSiftExport && !list.IsStreamSiftExport &&
            FavouritePlaylist.Parse(FavouritePlaylist.Export(exported.Stations)).IsStreamSiftExport,
            "Both old and new StreamSift exports are recognised.");

        string root = Directory.CreateTempSubdirectory("streamsift-import-").FullName;
        try
        {
            var store = new SessionStore(root);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var importer = new MobileFavouriteImporter(store, () => { }, summary =>
            {
                if (summary.Contains(FavouriteGroup.SavedTitle)) completed.TrySetResult();
            }, () => new HttpClient(new FixtureHandler(async (address, token) =>
            {
                Require(address.Scheme == "https", "Only HTTPS can be tried during repair.");
                if (address.Port == 8000) return new HttpResponseMessage(HttpStatusCode.NotFound);
                await release.Task.WaitAsync(token);
                return Audio();
            })));

            importer.Import(list, "Playlist.m3u");
            Require(store.ReadFavouriteGroups().Single().Stations.Select(row => row.Url.AbsolutePath).SequenceEqual(["/listen", "/index.m3u8"]),
                "The playable HTTPS entry is saved while repairs wait.");
            importer.Import(exported, "StreamSift Favourites.m3u8");
            Require(store.ReadFavouriteGroups().Single(group => group.Key == "").Stations.Select(row => row.Url.AbsolutePath)
                .SequenceEqual(["/unique"]), "Exact overlaps are skipped and pending overlaps are deferred.");
            release.TrySetResult();
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Require(store.ReadFavouriteGroups().Single(group => group.Key == "Playlist").Stations
                    .Select(row => row.Url.AbsolutePath).SequenceEqual(["/listen", "/index.m3u8", "/old"]) &&
                store.ReadFavouriteGroups().Single(group => group.Key == "").Stations.Length == 1 &&
                importer.RecentReports.Contains("2 already in Favourites"),
                "The verified HTTPS replacement stays in the original playlist and is skipped from the exported copy.");

            var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var cancelImport = new MobileFavouriteImporter(store, () => { }, _ => { },
                () => new HttpClient(new FixtureHandler(async (_, token) =>
                {
                    waiting.TrySetResult();
                    try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                    finally { cancelled.TrySetResult(); }
                    return Audio();
                })));
            cancelImport.Import(FavouritePlaylist.Parse("http://audio.example/pending"u8), "Later.m3u");
            await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Require(store.RemoveFavouriteItems(store.ReadFavouriteGroups().SelectMany(group => group.Items).ToHashSet()),
                "The user can clear the library during repair.");
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Require(store.ReadFavourites().Length == 0, "Clearing the library cancels pending HTTPS imports.");

            var oldMount = FavouritePlaylist.Parse("http://audio.example/redirect"u8).Stations.Single();
            using var bad = new HttpClient(new FixtureHandler((address, _) =>
            {
                Require(address.Scheme == "https", "A cleartext redirect must be rejected before requesting it.");
                var response = new HttpResponseMessage(HttpStatusCode.Redirect);
                response.Headers.Location = oldMount.Url;
                return Task.FromResult(response);
            }));
            Require(await FavouritePlaylist.VerifyHttpsAlternativeAsync(oldMount, bad, CancellationToken.None) == null,
                "An HTTP redirect does not become a secure replacement.");
        }
        finally { Directory.Delete(root, recursive: true); }
        return 8;
    }

    private static HttpResponseMessage Audio()
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("RIFF\0\0\0\0WAVE"u8.ToArray()) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        return response;
    }

    private sealed class FixtureHandler(Func<Uri, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await send(request.RequestUri!, cancellationToken);
            response.RequestMessage = request;
            return response;
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
