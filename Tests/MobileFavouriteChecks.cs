using System.Text.Json;
using StreamSift;
using StreamSift.Mobile;

internal static class MobileFavouriteChecks
{
    internal static int Run()
    {
        string root = Directory.CreateTempSubdirectory("streamsift-favourites-").FullName;
        try
        {
            var url = new Uri("https://audio.example/radio");
            var station = new Station("listen", url, "MP2", 192, url, false);
            var next = station with { Name = "Next", Url = new Uri(url, "next") };
            var link = FavouritePlaylist.SourcePlaylist(new Uri(url, "playlist.m3u"))!;
            var saved = new FavouriteGroup("", [station, link, next]);
            Check(FavouriteRow.Visible([saved], new HashSet<string>()).Select(row => row.Index).SequenceEqual([-1, 1, 0, 2]) &&
                FavouriteRow.Visible([saved], new HashSet<string>(), expandAll: true).Select(row => row.Index).SequenceEqual([-1, 0, 1, 2]),
                "Pin playlist links for browsing without changing saved positions in Edit.");
            var publicList = FavouritePlaylist.Parse("""
                #EXTM3U
                #EXTINF:-1,Radio
                https://audio.example/bbc-audio%3d320000.norewind.m3u8
                http://93.184.216.34:8000/live
                https://radio.example/get_link?url=https://music.example/live.mp3&lang=es&gdpr=0&gdpr_consent=null
                """u8);
            var fresh = new SessionStore(Path.Combine(root, "round-trip"));
            Check(publicList.Stations.Length == 3 && publicList.Stations.All(row => fresh.SetFavourite(row, true)),
                "Stable HLS, public IP and station selectors can be saved.");
            var restoredRadio = new SessionStore(Path.Combine(root, "round-trip")).ReadFavourites();
            Check(restoredRadio.SequenceEqual(publicList.Stations) && restoredRadio[0].IsHls &&
                FavouritePlaylist.Parse(FavouritePlaylist.Export(restoredRadio)).Stations.SequenceEqual(restoredRadio),
                "Mobile restarts and exports keep HLS live and preserve the original address.");
            var legacy = Path.Combine(root, "Favourites.json");
            File.WriteAllText(legacy, JsonSerializer.Serialize(new[] { station }, SessionJson.Default.StationArray));
            string original = File.ReadAllText(legacy);
            var store = new SessionStore(root);
            Check(store.ReadFavouriteGroups().Single().Key == "", "Existing flat favourites are in Saved in StreamSift.");
            string onj = SessionStore.FavouriteGroupFromFilename("Onj Streams.m3u8");
            string music = SessionStore.FavouriteGroupFromFilename("Music and News.pls");
            Check(onj == "Onj Streams" && music == "Music and News", "Playlist titles come from filenames.");
            Check(store.ImportFavourites([station, next, next], onj) == 2 &&
                store.ImportFavourites([next], "ONJ STREAMS") == 0 &&
                store.ImportFavourites([station], music) == 1, "Duplicates are scoped to the playlist.");
            var item = new FavouriteItem(onj, station.Url);
            Check(!store.RenameFavourite(item, "bad\nname") && store.RenameFavourite(item, "  My Radio  ") &&
                store.MoveFavourite(item, 1) && !store.MoveFavourite(item, 1), "Rename sanitizes names and reorder respects group boundaries.");
            store = new SessionStore(root);
            var groups = store.ReadFavouriteGroups();
            Check(groups.Select(group => group.Key).SequenceEqual(["", onj, music]) &&
                groups[1].Stations.Select(row => row.Name).SequenceEqual(["Next", "My Radio"]) &&
                groups[2].Stations[0].Name == "listen", "Names, separate memberships and order survive reload.");
            Check(store.ReadFavourites().Select(row => row.Url).Distinct().Count() == 2,
                "Global lookup keeps one result per address.");
            var selection = new HashSet<FavouriteItem> { item };
            groups[1].ToggleSelection(selection);
            Check(selection.SetEquals([new(onj, next.Url), item]),
                "Activating a partly selected playlist selects all its entries.");
            groups[1].ToggleSelection(selection);
            Check(selection.Count == 0, "Activating a fully selected playlist clears its selection.");
            selection.UnionWith(groups.SelectMany(group => group.Items));
            Check(selection.Count == 4 && selection.Contains(new(music, station.Url)),
                "Select All includes separate memberships for the same address.");
            var hidden = new HashSet<string> { onj };
            Check(FavouriteRow.Visible(groups, hidden, expandAll: true).Count(row => !row.IsHeader) == selection.Count,
                "Editing makes the entries of collapsed playlists available for individual selection.");
            string backups = Path.Combine(root, "Backups");
            Check(store.BackupFavourites(backups) && store.BackupFavourites(backups) && Directory.GetFiles(backups).Length == 1,
                "The same library produces one grouped snapshot.");
            var firstBackup = Directory.GetFiles(backups).Single();
            Check(store.RemoveFavouriteItems(new HashSet<FavouriteItem> { new(onj, next.Url), new(music, station.Url) }) &&
                store.ReadFavouriteGroups().Length == 2 && store.IsFavourite(station),
                "Bulk delete removes only selected memberships and hides empty groups.");
            Check(store.SetFavourite(station, false) && !new SessionStore(root).IsFavourite(station) &&
                File.ReadAllText(legacy) == original, "Global removal clears memberships and the legacy file remains available for rollback.");
            Check(store.ImportFavourites([next], onj) == 1, "The cleared library can be rebuilt.");
            selection.Clear();
            selection.UnionWith(store.ReadFavouriteGroups().SelectMany(group => group.Items));
            Check(store.RemoveFavouriteItems(selection) && new SessionStore(root).ReadFavouriteGroups().Length == 0,
                "Deleting the entire selection stays empty when the library is reopened.");
            Check(store.BackupFavourites(backups) && File.Exists(firstBackup) && Directory.GetFiles(backups).Length == 2,
                "An empty backup preserves the earlier full backup.");
            File.WriteAllText(Path.Combine(root, "FavouriteLibrary.json"), "{damaged");
            var damaged = new SessionStore(root);
            Check(!damaged.BackupFavourites(backups) &&
                damaged.RestoreFavouriteBackup(SessionStore.ReadFavouriteBackup(firstBackup)),
                "A validated backup can replace an unreadable library without backing up the damage.");
            var restored = new SessionStore(root).ReadFavouriteGroups();
            Check(restored.Select(group => group.Key).SequenceEqual(["", onj, music]) &&
                restored[1].Stations.Select(station => station.Name).SequenceEqual(["Next", "My Radio"]),
                "Restoring preserves playlist membership, custom names and order.");
            Check(!damaged.RestoreFavouriteBackup(new FavouriteBackup(999, [])) &&
                new SessionStore(root).ReadFavouriteGroups().Length == 3, "An unsupported backup leaves the library intact.");
            var localAddress = new Uri("http://audio.example/legacy");
            var localOnly = station with { Name = "Local Only", Url = localAddress, FoundOn = localAddress };
            Check(store.ImportFavourites([localOnly], "Local Playlist") == 1 &&
                store.ApplySharedFavourites([new SharedFavouriteGroup("Remote Playlist", [next])]) &&
                !new SessionStore(root).ReadFavouriteGroups().Any(group => group.Key == "Local Playlist") &&
                store.ReadFavouriteGroups().Any(group =>
                    group.Key == "Remote Playlist" && group.Stations.Single().Url == next.Url),
                "Pulling favourites respects deletion of a shared HTTP station.");
            var feed = new PodcastShow("Existing", null, new Uri("https://example.com/feed"));
            var other = new PodcastShow("Another", null, new Uri("https://example.com/another"));
            Check(store.UpdateSubscription(feed, true), "The original podcast can be saved.");
            var imported = new PodcastImport([feed with { Title = "Replacement" }, other], 0, 0);
            store.ImportSubscriptions(imported);
            Check(new SessionStore(root).ReadSubscriptions().SequenceEqual([other, feed]),
                "Import adds feeds without replacing existing titles.");
            Check(store.ImportSubscriptions(imported).Contains("Added 0") && store.ReadSubscriptions().Length == 2,
                "Reimport is idempotent.");
            var subscriptions = Path.Combine(root, "PodcastSubscriptions.json");
            File.WriteAllText(subscriptions, "{invalid");
            try
            {
                store.ImportSubscriptions(imported);
                throw new Exception("Overwrote an unreadable podcast library.");
            }
            catch (InvalidDataException) { }
            Check(File.ReadAllText(subscriptions) == "{invalid", "Damaged subscriptions are preserved.");
            return 25;
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
    }
}
