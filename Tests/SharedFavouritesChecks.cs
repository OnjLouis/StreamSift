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
            var insecure = Station("Unshared HTTP station", "http://audio.example/live");
            SharedFavouriteGroup[] source = [new("Playlist", [first, second, insecure])];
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
            return 14;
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
