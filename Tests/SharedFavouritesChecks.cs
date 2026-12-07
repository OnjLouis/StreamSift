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
            return 10;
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
