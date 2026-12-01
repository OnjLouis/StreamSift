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
            Check(store.RemoveFavouriteItems(new HashSet<FavouriteItem> { new(onj, next.Url), new(music, station.Url) }) &&
                store.ReadFavouriteGroups().Length == 2 && store.IsFavourite(station),
                "Bulk delete removes only selected memberships and hides empty groups.");
            Check(store.SetFavourite(station, false) && !new SessionStore(root).IsFavourite(station) &&
                File.ReadAllText(legacy) == original, "Global removal clears memberships and the legacy file remains available for rollback.");
            return 8;
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
    }
}
