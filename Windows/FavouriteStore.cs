using System.Text.Json;

namespace StreamSift;

internal sealed class FavouriteStore
{
    private const string FileName = "Favourites.json";
    private const string GroupsFile = "FavouriteGroups.json";
    private const string SyncFile = "SharedFavouritesFolder.json";
    private const int MaxBytes = 4 * 1024 * 1024;
    private readonly string? directory;
    private readonly bool unreadableGroups;
    internal Station[] Items { get; private set; }
    internal SharedFavouriteGroup[] Groups { get; private set; }
    internal SharedFolderSettings? SharedFolder { get; private set; }

    internal string FolderForPlaylistsAndFavourites(string fallback) => SharedFolder?.Folder ?? fallback;

    internal FavouriteStore(string? directory)
    {
        this.directory = directory;
        var existing = Read<SharedFavouriteGroup[]>(GroupsFile);
        var legacy = existing == null ? Read<Station[]>(FileName) : null;
        unreadableGroups = existing == null && directory != null &&
            (File.Exists(Path.Combine(directory, GroupsFile)) || legacy == null && File.Exists(Path.Combine(directory, FileName)));
        Groups = SafeGroups(existing ?? [new("", legacy ?? [])]);
        Items = Flatten(Groups);
        SharedFolder = Read<SharedFolderSettings>(SyncFile);
    }

    internal Station[] InGroup(string? groupKey) => groupKey == null ? Items :
        Groups.FirstOrDefault(group => group.Key.Equals(groupKey, StringComparison.OrdinalIgnoreCase))?.Stations ?? [];

    internal SharedFavouriteGroup[] ReadGroupsForSync()
    {
        if (unreadableGroups) throw new InvalidDataException("The existing favourites library could not be read.");
        return Groups;
    }

    internal bool Contains(Station row, string? groupKey = null) => InGroup(groupKey).Any(item => item.Url == row.Url);

    internal bool RemoveGroup(string key)
    {
        var remaining = Groups.Where(group => !group.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (remaining.Length == Groups.Length) return false;
        Save(remaining);
        return true;
    }

    internal bool Remove(IEnumerable<Uri> addresses, string? groupKey)
    {
        var selection = addresses.ToHashSet();
        if (!InGroup(groupKey).Any(station => selection.Contains(station.Url))) return false;
        Save(Groups.Select(group => groupKey == null || group.Key.Equals(groupKey, StringComparison.OrdinalIgnoreCase)
            ? group with { Stations = group.Stations.Where(station => !selection.Contains(station.Url)).ToArray() }
            : group));
        return true;
    }

    internal bool Toggle(Station row, string? groupKey = null)
    {
        if (Remove([row.Url], groupKey)) return false;
        if (!FavouritePlaylist.CanSave(row)) throw new InvalidDataException("This address could not be saved to Favourites.");
        if (Merge([row], groupKey) == 0) throw new InvalidDataException("Favourites is full.");
        return true;
    }

    internal int Merge(IEnumerable<Station> incoming, string? groupKey = null, bool skipExisting = false)
    {
        groupKey ??= "";
        int room = FavouritePlaylist.MaxEntries - Groups.Sum(group => group.Stations.Length);
        var seen = (skipExisting ? Items : InGroup(groupKey)).Select(station => station.Url).ToHashSet();
        var additions = Safe(incoming).Where(station => seen.Add(station.Url)).Take(room).ToArray();
        if (additions.Length > 0) Save(Groups.Append(new(groupKey, additions)));
        return additions.Length;
    }

    internal string ImportPodcasts(PodcastImport imported)
    {
        var existing = PodcastOpml.FromFavourites(Items);
        int room = FavouritePlaylist.MaxEntries - Groups.Sum(group => group.Stations.Length);
        var merged = imported.Merge(existing, Math.Min(PodcastOpml.MaxSubscriptions, existing.Length + room));
        if (merged.Added > 0)
            Merge(merged.Shows.Skip(existing.Length).Select(PodcastOpml.AsFavourite), "Podcasts", skipExisting: true);
        return merged.Summary;
    }

    internal static string PlaylistName(string filename)
    {
        string name = Path.GetFileNameWithoutExtension(filename).Trim();
        return name.Length is > 0 and <= 128 && !name.Any(char.IsControl) &&
            !name.Equals("Saved in StreamSift", StringComparison.OrdinalIgnoreCase) ? name : "Imported Playlists";
    }

    internal void ApplyShared(SharedFavouriteGroup[] groups)
    {
        var localOnly = Groups.Select(group => group with
        {
            Stations = group.Stations.Where(station => !FavouritePlaylist.CanSave(station, httpsOnly: true)).ToArray()
        });
        Save(groups.Concat(localOnly));
    }

    internal void SetSharedFolder(SharedFolderSettings settings)
    {
        Write(SyncFile, settings);
        SharedFolder = settings;
    }

    private static Station[] Flatten(IEnumerable<SharedFavouriteGroup> groups) =>
        groups.SelectMany(group => group.Stations).DistinctBy(station => station.Url).ToArray();

    private static SharedFavouriteGroup[] SafeGroups(IEnumerable<SharedFavouriteGroup> groups) =>
        groups.Where(group => group is { Key: not null, Stations: not null } &&
                group.Key.Length <= 128 && !group.Key.Any(char.IsControl))
            .GroupBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
            .Select(group => new SharedFavouriteGroup(group.Key, Safe(group.SelectMany(row => row.Stations))))
            .Where(group => group.Stations.Length != 0).OrderBy(group => group.Key.Length != 0).ToArray();

    private static Station[] Safe(IEnumerable<Station> entries) => entries
        .Where(row => FavouritePlaylist.CanSave(row) || PodcastOpml.IsFeed(row)).DistinctBy(row => row.Url)
        .Select(FavouritePlaylist.SafeSource).ToArray();

    private T? Read<T>(string fileName) where T : class
    {
        if (directory == null) return null;
        try
        {
            using var file = File.OpenRead(Path.Combine(directory, fileName));
            return file.Length <= MaxBytes ? JsonSerializer.Deserialize<T>(file) : null;
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    private void Save(IEnumerable<SharedFavouriteGroup> groups)
    {
        if (unreadableGroups) throw new InvalidDataException("The existing favourites library could not be read.");
        var next = SafeGroups(groups);
        if (next.Sum(group => (long)group.Stations.Length) > FavouritePlaylist.MaxEntries)
            throw new InvalidDataException("Favourites is full.");
        Write(GroupsFile, next);
        Groups = next;
        Items = Flatten(next);
    }

    private void Write<T>(string fileName, T next)
    {
        if (directory != null)
        {
            byte[] data = JsonSerializer.SerializeToUtf8Bytes(next);
            if (data.Length > MaxBytes) throw new InvalidDataException("Favourites is full.");
            Directory.CreateDirectory(directory);
            WriteFile(Path.Combine(directory, fileName), data);
        }
    }

    internal static void WriteFile(string path, byte[] content)
    {
        string stage = Path.Combine(Path.GetDirectoryName(path)!, ".favourites-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var output = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                output.Write(content);
            File.Move(stage, path, overwrite: true);
        }
        finally { if (File.Exists(stage)) File.Delete(stage); }
    }
}

internal sealed record SharedFolderSettings(string Folder, SharedFavouriteCheckpoint? Checkpoint, bool? Automatic = null)
{
    internal bool IsAutomatic(string defaultFolder) => Automatic ??
        (Checkpoint != null || !string.Equals(Folder, defaultFolder,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
}
