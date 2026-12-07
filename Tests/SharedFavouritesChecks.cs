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
            var a = SharedFavouriteFolder.Sync(root, [new("Playlist", [first, second, insecure])], null);
            Check(a.Groups.Single().Stations.SequenceEqual([first, second]), "Shared snapshots contain mobile-compatible favourites.");
            var b = SharedFavouriteFolder.Sync(root, [new("", [first, third])], null);
            Check(b.Groups.Select(group => group.Key).SequenceEqual(["", "Playlist"]), "The first sync retains both libraries and groups.");
            a = SharedFavouriteFolder.Sync(root, a.Groups, a.Checkpoint);
            Check(a.Checkpoint == b.Checkpoint && a.Groups[0].Stations.SequenceEqual([third]), "The other device pulls the same revision.");
            a = SharedFavouriteFolder.Sync(root, [a.Groups[0], new("Playlist", [second, first])], a.Checkpoint);
            b = SharedFavouriteFolder.Sync(root, b.Groups, b.Checkpoint);
            Check(b.Groups[1].Stations.SequenceEqual([second, first]), "An explicit reorder syncs in the same order.");
            a = SharedFavouriteFolder.Sync(root, [a.Groups[0], new("Playlist", [first])], a.Checkpoint);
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
            string sharedFolder = Path.Combine(root, SharedFavouriteFolder.FolderName);
            var documents = Directory.EnumerateFiles(sharedFolder, "*.json").Select(path =>
                (Path.GetFileName(path), (Func<Stream>)(() => new ProviderStream(File.ReadAllBytes(path)))));
            var edited = SharedFavouriteFolder.Sync(documents, (name, data) => File.WriteAllBytes(Path.Combine(sharedFolder, name), data),
                [.. b.Groups, new("Android", [second])], b.Checkpoint);
            var pulled = SharedFavouriteFolder.Sync(root, b.Groups, b.Checkpoint);
            Check(pulled.Checkpoint == edited.Checkpoint && pulled.Groups.Last().Stations.SequenceEqual([second]),
                "A non-seekable document provider reads the desktop history and publishes a compatible revision.");
            return 9;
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

    private sealed class ProviderStream(byte[] data) : MemoryStream(data, writable: false)
    {
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
    }
}
