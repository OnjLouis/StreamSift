using StreamSift;

internal static class SharedFavouritesChecks
{
    internal static int Run()
    {
        string root = Directory.CreateTempSubdirectory("streamsift-shared-favourites-").FullName;
        try
        {
            var first = Station("First", "https://audio.example/first");
            var second = Station("Second", "https://audio.example/second");
            var third = Station("Third", "https://audio.example/third");
            var insecure = Station("Local file", "http://audio.example/live.mp3") with { IsTrack = true };
            SharedFavouriteGroup[] source = [new("Playlist", [first, second, insecure])];
            var radio = Station("Public HTTP", "http://audio.example/radio.m3u8") with { IsHls = true };
            var address = new Uri("https://radio.example/stuff/tibtv/playlist.m3u");
            var bookmark = FavouritePlaylist.SourcePlaylist(address);
            Check(bookmark?.Name == "tibtv" && bookmark.Url == address && FavouritePlaylist.IsPlaylist(bookmark),
                "Generic playlist filenames use the containing folder.");
            Check(FavouritePlaylist.SourcePlaylist(new Uri("https://radio.example/City%20Radio.PLS"))?.Name == "City Radio" &&
                FavouritePlaylist.SourcePlaylist(new Uri("https://radio.example/live.m3u8?token=x")) == null &&
                FavouritePlaylist.SourcePlaylist(new Uri("https://radio.example/index.html")) == null &&
                FavouritePlaylist.SourcePlaylist(new Uri("http://127.0.0.1/local.m3u")) == null,
                "Only stable public playlist sources can be saved.");
            var savedList = SharedFavouriteFolder.Sync(Directory.CreateDirectory(Path.Combine(root, "lists")).FullName,
                [new("", [bookmark!, bookmark!])], null);
            var exported = FavouritePlaylist.Parse(FavouritePlaylist.Export(savedList.Groups.Single().Stations));
            var chosen = Path.Combine(root, "lists", "StreamSift Shared Favourites");
            var fromChild = SharedFavouriteFolder.Sync(chosen + Path.DirectorySeparatorChar, [], null);
            Check(fromChild.Checkpoint == savedList.Checkpoint && !Directory.Exists(Path.Combine(chosen, "StreamSift Shared Favourites")),
                "Choosing the shared directory directly uses its history without nesting.");
            var oldRoot = Directory.CreateDirectory(Path.Combine(root, "old")).FullName;
            var stale = SharedFavouriteFolder.Sync(oldRoot, [new("", [first])], null);
            Directory.Move(Path.Combine(oldRoot, "StreamSift Shared Favourites"), Path.Combine(chosen, "StreamSift Shared Favourites"));
            var repaired = SharedFavouriteFolder.Sync(chosen, stale.Groups, stale.Checkpoint);
            Check(repaired.Groups.Single().Stations.Length == 2 && repaired.Groups.Single().Stations.Any(FavouritePlaylist.IsPlaylist),
                "Nested checkpoint recovers the saved playlist and preserves local additions.");
            Check(exported.Stations.Length == 1 && FavouritePlaylist.IsPlaylist(exported.Stations[0]) &&
                exported.Stations[0].Url == address && !FavouritePlaylist.IsPlaylist(radio),
                "One playlist favourite survives sync and export without reclassifying HLS.");

            var kiwi = Station("Receiver", "http://kiwi.example:8073/") with { Format = "KiwiSDR receiver" };
            string mixed = Directory.CreateDirectory(Path.Combine(root, "mixed")).FullName;
            var legacy = SharedFavouriteFolder.Sync(mixed, [new("", [first, second])], null);
            var upgraded = SharedFavouriteFolder.Sync(mixed, [new("", [first, radio, second]), new("Radio", [kiwi])], legacy.Checkpoint);
            var fresh = SharedFavouriteFolder.Sync(mixed, [], null);
            Check(fresh.Groups.Length == 2 && fresh.Groups[0].Stations.SequenceEqual([first, radio, second]) &&
                fresh.Groups[1].Stations.Single() == kiwi, "HTTP live HLS and receivers sync in order after upgrade.");
            string pathToHistory = Path.Combine(mixed, "StreamSift Shared Favourites");
            var snapshot = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(pathToHistory, upgraded.Checkpoint.Revision.ToString("N") + ".json")))!;
            Check(!snapshot["Groups"]!.ToJsonString().Contains("http://"), "Legacy clients see only HTTPS.");
            var oldEdit = Guid.NewGuid();
            var visible = new[] { new SharedFavouriteGroup("", [first, third]) };
            File.WriteAllText(Path.Combine(pathToHistory, oldEdit.ToString("N") + ".json"),
                System.Text.Json.JsonSerializer.Serialize(new { Version = 1, Id = oldEdit, Parents = new[] { upgraded.Checkpoint.Revision }, Groups = visible }));
            var afterEdit = SharedFavouriteFolder.Sync(mixed, fresh.Groups, fresh.Checkpoint);
            Check(afterEdit.Groups[0].Stations.SequenceEqual([first, radio, third]) && afterEdit.Groups[1].Stations.Single() == kiwi,
                "Older clients can edit HTTPS stations without losing HTTP stations.");
            var removed = SharedFavouriteFolder.Sync(mixed, visible, afterEdit.Checkpoint);
            Check(SharedFavouriteFolder.Sync(mixed, [], null).Groups.Single().Stations.SequenceEqual([first, third]),
                "Explicitly removing all HTTP stations sticks.");
            Check(SharedFavouriteFolder.SyncSummary([new("", [radio, kiwi])]) == "Favourites synced." &&
                SharedFavouriteFolder.Sync(mixed, [new("", [first, third, radio with { IsTrack = true },
                    Station("LAN", "http://192.168.1.10/live"), Station("Temporary", "http://audio.example/live?token=private")])],
                    removed.Checkpoint).Checkpoint == removed.Checkpoint, "Only stable, public live HTTP addresses can sync.");

            var a = SharedFavouriteFolder.Sync(root, source, null);
            Check(a.Groups.Single().Stations.SequenceEqual([first, second]), "Shared snapshots contain mobile-compatible favourites.");
            Check(SharedFavouriteFolder.SyncSummary(source).Contains("One favourite stays on this device", StringComparison.Ordinal) &&
                SharedFavouriteFolder.SyncSummary(a.Groups) == "Favourites synced.",
                "The sync confirmation distinguishes local-only favourites.");
            var b = SharedFavouriteFolder.Sync(root, [new("", [first, third]), new("Other Playlist", [second])], null);
            Check(b.Groups[0].Stations.SequenceEqual([third]),
                "A new device keeps the existing playlist placement and shares only new default favourites.");
            Check(b.Groups.Select(group => group.Key).SequenceEqual(["", "Playlist", "Other Playlist"]), "The first sync retains both libraries and groups.");
            a = SharedFavouriteFolder.Sync(root, a.Groups, a.Checkpoint);
            Check(a.Checkpoint == b.Checkpoint && a.Groups[0].Stations.SequenceEqual([third]), "The other device pulls the same revision.");
            a = SharedFavouriteFolder.Sync(root, [a.Groups[0], new("Playlist", [second, first]), a.Groups[2]], a.Checkpoint);
            b = SharedFavouriteFolder.Sync(root, b.Groups, b.Checkpoint);
            Check(b.Groups[1].Stations.SequenceEqual([second, first]), "An explicit reorder syncs in the same order.");
            a = SharedFavouriteFolder.Sync(root, [a.Groups[0], new("Playlist", [first]), a.Groups[2]], a.Checkpoint);
            b = SharedFavouriteFolder.Sync(root, b.Groups, b.Checkpoint);
            Check(b.Groups[1].Stations.SequenceEqual([first]), "A deletion syncs without reintroducing the deleted entry.");
            var addedOnA = Station("New A", "https://audio.example/a");
            var addedOnB = Station("New B", "https://audio.example/b");
            a = SharedFavouriteFolder.Sync(root, [.. a.Groups, new("New", [addedOnA])], a.Checkpoint);
            SharedFavouriteGroup[] bChanges = [.. b.Groups, new("New", [addedOnB])];
            bool refused = false;
            try { SharedFavouriteFolder.Sync(root, bChanges, b.Checkpoint); }
            catch (SharedFavouriteConflictException) { refused = true; }
            Check(refused, "Concurrent local and remote edits require a decision.");
            b = SharedFavouriteFolder.Sync(root, bChanges, b.Checkpoint, mergeConflicts: true);
            Check(b.Groups.Single(group => group.Key == "New").Stations.SequenceEqual([addedOnB, addedOnA]),
                "Merging retains both independently added favourites.");
            Check(SharedFavouriteFolder.ReadCheckpoint(SharedFavouriteFolder.WriteCheckpoint(b.Checkpoint)) == b.Checkpoint,
                "The device checkpoint can be restored after a restart.");

            var common = b;
            var playlist = common.Groups.Single(group => group.Key == "Playlist");
            var deletedRemotely = SharedFavouriteFolder.Sync(root, common.Groups.Where(group => group != playlist).ToArray(),
                common.Checkpoint);
            var addedLocally = SharedFavouriteFolder.Sync(root, [.. common.Groups, new("Keep", [second])],
                common.Checkpoint, mergeConflicts: true);
            Check(addedLocally.Groups.All(group => group.Key != "Playlist") &&
                addedLocally.Groups.Single(group => group.Key == "Keep").Stations.SequenceEqual([second]),
                "Concurrent additions do not resurrect a remotely deleted playlist.");
            var receiver = SharedFavouriteFolder.Sync(root, deletedRemotely.Groups, deletedRemotely.Checkpoint);
            Check(receiver.Checkpoint == addedLocally.Checkpoint, "Both devices converge after an automatic merge.");

            string fork = Path.Combine(root, "offline");
            const string history = "StreamSift Shared Favourites";
            string forkHistory = Path.Combine(fork, history);
            Directory.CreateDirectory(forkHistory);
            foreach (string revision in Directory.EnumerateFiles(Path.Combine(root, history), "*.json"))
                File.Copy(revision, Path.Combine(forkHistory, Path.GetFileName(revision)));
            _ = SharedFavouriteFolder.Sync(root, addedLocally.Groups.Where(group => group.Key != "Keep").ToArray(),
                addedLocally.Checkpoint);
            var offline = SharedFavouriteFolder.Sync(fork, [.. addedLocally.Groups, new("Offline", [first])],
                addedLocally.Checkpoint);
            foreach (string revision in Directory.EnumerateFiles(forkHistory, "*.json")
                         .Where(path => !File.Exists(Path.Combine(root, history, Path.GetFileName(path)))))
                File.Copy(revision, Path.Combine(root, history, Path.GetFileName(revision)));
            var reunited = SharedFavouriteFolder.Sync(root, offline.Groups, offline.Checkpoint, mergeConflicts: true);
            Check(reunited.Groups.All(group => group.Key != "Keep") &&
                reunited.Groups.Single(group => group.Key == "Offline").Stations.SequenceEqual([first]),
                "Joining cloud revisions keeps changes from both branches and respects removals.");
            Check(SharedFavouriteFolder.Sync(root, reunited.Groups, reunited.Checkpoint).Checkpoint == reunited.Checkpoint,
                "The merged library has one stable revision.");
            return 22;
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static Station Station(string name, string address)
    {
        var uri = new Uri(address);
        return new Station(name, uri, "MP3", 128, uri, false);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
