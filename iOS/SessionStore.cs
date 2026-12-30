using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace StreamSift.Mobile;

internal sealed record SavedResults(Guid Id, string Input, Station[] Stations, bool FileIndex, PodcastShow? Podcast = null, bool PreferListedOrder = false)
{
    private const int MaxResults = 2048;

    internal static SavedResults? Capture(string input, IEnumerable<Station> stations, bool fileIndex, Guid? id = null,
        PodcastShow? podcast = null, bool preferListedOrder = false)
    {
        var safe = stations.Where(SessionStore.CanSave).DistinctBy(row => row.Url).Take(MaxResults)
            .Select(SessionStore.WithoutScanTitle).ToArray();
        if (safe.Length == 0) return null;
        var show = SessionStore.CanSubscribe(podcast) && safe.Any(row => row.IsPodcastEpisode) ? podcast : null;
        return new SavedResults(id ?? Guid.NewGuid(), input.Trim(), safe, fileIndex, show, preferListedOrder);
    }
}

internal sealed record SavedPlace(Guid ResultsId, ResultView View, Uri? Focus, Station? Media, double Seconds,
    bool WasPlaying = false, bool FavouritesQueue = false, int QueueSlot = 0);

internal sealed record TrackPositionEntry(string Key, double Seconds);

internal sealed record FavouriteGroup(string Key, Station[] Stations)
{
    internal const string SavedTitle = "Saved in StreamSift";
    internal string Title => Key.Length == 0 ? SavedTitle : Key;
    internal IEnumerable<FavouriteItem> Items => Stations.Select(station => new FavouriteItem(Key, station.Url));

    internal void ToggleSelection(HashSet<FavouriteItem> selected)
    {
        if (Items.All(selected.Contains)) selected.ExceptWith(Items);
        else selected.UnionWith(Items);
    }
}

internal readonly record struct FavouriteItem(string Group, Uri Url);

internal sealed record FavouriteBackup(int Version, FavouriteGroup[] Groups);

internal sealed record FavouriteRow(FavouriteGroup Group, int Index)
{
    internal bool IsHeader => Index < 0;
    internal Station? Station => IsHeader ? null : Group.Stations[Index];
    internal FavouriteItem Item => new(Group.Key, Group.Stations[Index].Url);

    internal static FavouriteRow[] Visible(IEnumerable<FavouriteGroup> groups, IReadOnlySet<string> collapsed, bool expandAll = false) =>
        groups.SelectMany(group => (!expandAll && collapsed.Contains(group.Key) ? Enumerable.Empty<FavouriteRow>() :
            Enumerable.Range(0, group.Stations.Length)
                .OrderByDescending(index => !expandAll && FavouritePlaylist.IsPlaylist(group.Stations[index]))
                .Select(index => new FavouriteRow(group, index)))
            .Prepend(new FavouriteRow(group, -1))).ToArray();
}

internal sealed class SessionStore(string directory)
{
    internal const string FavouritesExportFilename = "StreamSift Favourites.m3u8";
    private const int MaxResultsBytes = 4 * 1024 * 1024;
    private const int MaxPlaceBytes = 16 * 1024;
    private const string ResultsFile = "Results.json";
    private const string PlaceFile = "Place.json";
    private const string PlaybackQueueA = "PlaybackQueueA.json", PlaybackQueueB = "PlaybackQueueB.json";
    private const int MaxPlaybackQueueEntries = 2048;
    private const string FavouritesFile = "Favourites.json";
    private const string FavouriteLibraryFile = "FavouriteLibrary.json";
    private const int MaxGroupName = 128;
    private const int FavouriteBackupVersion = 1;
    internal const int FavouriteBackupLimit = 20;
    private const string FavouriteBackupPrefix = "StreamSift Favourites Backup ";
    private const string FavouriteBackupDate = "yyyy-MM-dd HHmmss.fffffff'Z'";
    private const string AlarmFile = "Alarm.json";
    private const int MaxFavourites = FavouritePlaylist.MaxEntries;
    private const string TrackPositionsFile = "TrackPositions.json";
    private const string PlayedPodcastsFile = "PlayedPodcasts.json";
    private const string SubscriptionsFile = "PodcastSubscriptions.json";
    private const int MaxSubscriptions = PodcastOpml.MaxSubscriptions, MaxSubscriptionBytes = 768 * 1024;
    private const int MaxTrackPositions = 100, MaxTrackPositionBytes = 16 * 1024;
    private const double MinimumTrackPosition = 1;
    private TrackPositionEntry[]? trackPositions;
    private HashSet<string>? playedPodcasts;
    private SavedPlace? writtenPlace;
    private bool placeRead;
    private (Station[] Source, Station[] Saved, int Slot)? writtenQueue;
    private FavouriteGroup[]? favouriteGroups;
    private bool favouriteLibraryUnreadable;
    internal event Action? FavouritesChanged;

    internal static bool CanSubscribe(PodcastShow? show) => PodcastOpml.CanSubscribe(show);

    private static bool SafePodcastFeed(Uri? address) =>
        address != null && CanSubscribe(new("Podcast", null, address));

    internal string ImportSubscriptions(PodcastImport imported)
    {
        var saved = Read(SubscriptionsFile, MaxSubscriptionBytes, SessionJson.Default.PodcastShowArray);
        if (saved == null && File.Exists(Path.Combine(directory, SubscriptionsFile)) ||
            saved != null && (saved.Length > MaxSubscriptions || saved.Any(show => !CanSubscribe(show))))
            throw new InvalidDataException("The existing subscriptions could not be read.");
        var merged = imported.Merge(saved ?? [], MaxSubscriptions);
        if (merged.Added > 0 && !Write(SubscriptionsFile, merged.Shows,
            MaxSubscriptionBytes, SessionJson.Default.PodcastShowArray))
            throw new IOException("Could not save podcast subscriptions.");
        return merged.Summary;
    }

    internal PodcastShow[] ReadSubscriptions() =>
        (Read(SubscriptionsFile, MaxSubscriptionBytes, SessionJson.Default.PodcastShowArray) ?? [])
        .Where(CanSubscribe).DistinctBy(show => show.Feed).Take(MaxSubscriptions)
        .OrderBy(show => show.Title, StringComparer.CurrentCultureIgnoreCase).ToArray();

    internal bool UpdateSubscription(PodcastShow show, bool subscribe)
    {
        if (!CanSubscribe(show)) return false;
        var others = ReadSubscriptions().Where(entry => entry.Feed != show.Feed).ToArray();
        if (subscribe && others.Length >= MaxSubscriptions) return false;
        return Write(SubscriptionsFile, subscribe ? [.. others, show] : others,
            MaxSubscriptionBytes, SessionJson.Default.PodcastShowArray);
    }
    internal event Action? FavouriteItemsRemoved;
    private Station[]? favourites;

    internal double TrackPosition(Station row)
    {
        var (key, legacy) = TrackKeys(row);
        if (key == null) return 0;
        var entries = ReadTrackPositions();
        return (entries.FirstOrDefault(entry => entry.Key == key) ??
            entries.FirstOrDefault(entry => entry.Key == legacy))?.Seconds ?? 0;
    }

    internal void SaveTrackPosition(Station? row, double seconds)
    {
        var (key, legacy) = TrackKeys(row);
        if (key == null || !double.IsFinite(seconds)) return;
        var entries = ReadTrackPositions();
        bool keep = seconds >= MinimumTrackPosition;
        if (keep ? entries.FirstOrDefault() == new TrackPositionEntry(key, seconds) :
            !entries.Any(entry => entry.Key == key || entry.Key == legacy))
            return;
        var remaining = entries.Where(entry => entry.Key != key && entry.Key != legacy);
        var updated = (keep ? remaining.Prepend(new TrackPositionEntry(key, seconds)) : remaining)
            .Take(MaxTrackPositions).ToArray();
        if (Write(TrackPositionsFile, updated, MaxTrackPositionBytes, SessionJson.Default.TrackPositionEntryArray))
            trackPositions = updated;
    }

    private TrackPositionEntry[] ReadTrackPositions() => trackPositions ??=
        (Read(TrackPositionsFile, MaxTrackPositionBytes, SessionJson.Default.TrackPositionEntryArray) ?? [])
        .Where(entry => entry is { Key.Length: 64 } && double.IsFinite(entry.Seconds) && entry.Seconds >= MinimumTrackPosition)
        .DistinctBy(entry => entry.Key).Take(MaxTrackPositions).ToArray();

    private static (string? Key, string? Legacy) TrackKeys(Station? row)
    {
        if (row is not { IsTrack: true, IsVideo: false, IsHls: false }) return default;
        string? urlKey = CanSave(row) || SharedTrack(row) != null ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(row.Url.AbsoluteUri))) : null;
        // Existing history used a hash of the enclosure URL. Keep it readable as episodes gain a feed identity.
        return row is { IsPodcastEpisode: true, PodcastEpisodeKey: { Length: 64 } key } && key.All(Uri.IsHexDigit)
            ? (key, urlKey) : (urlKey, null);
    }

    internal bool IsPodcastPlayed(Station row)
    {
        if (!row.IsPodcastEpisode) return false;
        var (key, legacy) = TrackKeys(row);
        if (key == null) return false;
        var played = ReadPlayedPodcasts();
        return played.Contains(key) || legacy != null && played.Contains(legacy);
    }

    internal bool MarkPodcastPlayed(Station? row)
    {
        if (row is not { IsPodcastEpisode: true }) return false;
        var (key, legacy) = TrackKeys(row);
        if (key == null) return false;
        var played = ReadPlayedPodcasts();
        if (!played.Add(key)) return false;
        if (Write(PlayedPodcastsFile, played, MaxResultsBytes, SessionJson.Default.HashSetString))
            return legacy == null || !played.Contains(legacy);
        played.Remove(key);
        return false;
    }

    private HashSet<string> ReadPlayedPodcasts() => playedPodcasts ??=
        (Read(PlayedPodcastsFile, MaxResultsBytes, SessionJson.Default.HashSetString) ?? [])
        .Where(key => key is { Length: 64 }).ToHashSet(StringComparer.Ordinal);

    internal RadioAlarm? ReadAlarm()
    {
        var alarm = Read(AlarmFile, MaxPlaceBytes, SessionJson.Default.RadioAlarm);
        return alarm is { Station.IsTrack: false } && alarm.Id != Guid.Empty && CanSave(alarm.Station)
            ? alarm with { Station = WithoutScanTitle(alarm.Station) } : null;
    }

    internal bool WriteAlarm(RadioAlarm alarm) => alarm is { Station.IsTrack: false } && alarm.Id != Guid.Empty &&
        CanSave(alarm.Station) && Write(AlarmFile, alarm with { Station = WithoutScanTitle(alarm.Station) },
            MaxPlaceBytes, SessionJson.Default.RadioAlarm);

    internal bool ClearAlarm()
    {
        try
        {
            File.Delete(Path.Combine(directory, AlarmFile));
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    internal FavouriteGroup[] ReadFavouriteGroups()
    {
        if (favouriteGroups != null) return favouriteGroups;

        var saved = Read(FavouriteLibraryFile, MaxResultsBytes, SessionJson.Default.FavouriteGroupArray);
        if (saved == null)
        {
            // Keep the old library available for rollback and convert it only on a successful edit.
            favouriteLibraryUnreadable = File.Exists(Path.Combine(directory, FavouriteLibraryFile));
            var legacy = Read(FavouritesFile, MaxResultsBytes, SessionJson.Default.StationArray) ?? [];
            saved = [new FavouriteGroup("", legacy)];
        }

        int remaining = MaxFavourites;
        var groups = new List<FavouriteGroup>();
        foreach (var group in saved.Where(group => group is { Key: not null, Stations: not null })
                     .GroupBy(group => group.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (group.Key.Length > 0 && !SafeText(group.Key, MaxGroupName)) continue;
            var entries = group.SelectMany(section => section.Stations).Where(CanSave)
                .DistinctBy(row => row.Url).Take(remaining).Select(WithoutScanTitle).ToArray();
            if (entries.Length > 0) groups.Add(new(group.Key, entries));
            remaining -= entries.Length;
            if (remaining == 0) break;
        }
        return favouriteGroups = groups.OrderBy(group => group.Key.Length != 0).ToArray();
    }

    internal Station[] ReadFavourites() => favourites ??= ReadFavouriteGroups()
        .SelectMany(group => group.Stations).DistinctBy(row => row.Url).ToArray();

    internal bool IsFavourite(Station row) => ReadFavourites().Any(item => item.Url == row.Url);

    internal static string FavouriteGroupFromFilename(string? filename)
    {
        string? key = Path.GetFileNameWithoutExtension(filename)?.Trim();
        return SafeText(key, MaxGroupName) && !string.Equals(key, FavouriteGroup.SavedTitle, StringComparison.OrdinalIgnoreCase)
            ? key! : "Imported Playlists";
    }

    internal bool SetFavourite(Station row, bool enabled)
    {
        if (!CanSave(row)) return false;
        bool exists = IsFavourite(row);
        if (exists == enabled) return !favouriteLibraryUnreadable;
        if (enabled)
        {
            try { return ImportFavourites([row]) == 1; }
            catch (IOException) { return false; }
        }
        return SaveFavouriteGroups(ReadFavouriteGroups().Select(group =>
            group with { Stations = group.Stations.Where(item => item.Url != row.Url).ToArray() }), removing: true);
    }

    internal int ImportFavourites(IEnumerable<Station> incoming, string groupKey = "")
    {
        if (groupKey.Length != 0 && !SafeText(groupKey, MaxGroupName))
            throw new ArgumentException("The playlist name is invalid.", nameof(groupKey));

        var current = ReadFavouriteGroups();
        if (favouriteLibraryUnreadable) throw new IOException("Favourites could not be read.");
        int groupIndex = Array.FindIndex(current, group => group.Key.Equals(groupKey, StringComparison.OrdinalIgnoreCase));
        var entries = groupIndex < 0 ? [] : current[groupIndex].Stations;
        int remaining = MaxFavourites - current.Sum(group => group.Stations.Length);
        var seen = entries.Select(row => row.Url).ToHashSet();
        var added = incoming.Where(row => CanSave(row) && seen.Add(row.Url)).Take(remaining).Select(WithoutScanTitle).ToArray();
        if (added.Length == 0) return 0;
        bool saved = groupIndex < 0
            ? SaveFavouriteGroups(current.Append(new FavouriteGroup(groupKey, added)))
            : ReplaceFavouriteGroup(groupIndex, [.. entries, .. added]);
        return saved ? added.Length : throw new IOException("Favourites could not be saved.");
    }

    internal bool RenameFavourite(FavouriteItem item, string? name)
    {
        name = name?.Trim();
        if (!SafeText(name, 512)) return false;
        var (group, index) = FindFavouriteItem(item);
        if (index < 0) return false;
        var updated = (Station[])ReadFavouriteGroups()[group].Stations.Clone();
        updated[index] = updated[index] with { Name = name! };
        return ReplaceFavouriteGroup(group, updated);
    }

    internal bool CanMoveFavourite(FavouriteItem item, int direction)
    {
        var (group, index) = FindFavouriteItem(item);
        return direction is -1 or 1 && index >= 0 &&
            (uint)(index + direction) < (uint)ReadFavouriteGroups()[group].Stations.Length;
    }

    internal bool MoveFavourite(FavouriteItem item, int direction)
    {
        if (direction is not (-1 or 1)) return false;
        var (_, index) = FindFavouriteItem(item);
        return MoveFavouriteTo(item, index + direction);
    }

    internal bool MoveFavouriteTo(FavouriteItem item, int destination)
    {
        var (group, index) = FindFavouriteItem(item);
        if (index < 0) return false;
        var stations = ReadFavouriteGroups()[group].Stations;
        if ((uint)destination >= (uint)stations.Length) return false;
        if (destination == index) return true;
        var updated = stations.ToList();
        var moving = updated[index];
        updated.RemoveAt(index);
        updated.Insert(destination, moving);
        return ReplaceFavouriteGroup(group, updated.ToArray());
    }

    internal bool RemoveFavouriteItems(IReadOnlySet<FavouriteItem> selected) => SaveFavouriteGroups(
        ReadFavouriteGroups().Select(group => group with
        {
            Stations = group.Stations.Where(row => !selected.Contains(new(group.Key, row.Url))).ToArray()
        }), removing: true);

    private (int Group, int Index) FindFavouriteItem(FavouriteItem item)
    {
        var groups = ReadFavouriteGroups();
        int group = Array.FindIndex(groups, value => value.Key == item.Group);
        return (group, group < 0 ? -1 : Array.FindIndex(groups[group].Stations, row => row.Url == item.Url));
    }

    private bool ReplaceFavouriteGroup(int index, Station[] stations)
    {
        var updated = (FavouriteGroup[])ReadFavouriteGroups().Clone();
        updated[index] = updated[index] with { Stations = stations };
        return SaveFavouriteGroups(updated);
    }

    private bool SaveFavouriteGroups(IEnumerable<FavouriteGroup> groups, bool restoring = false, bool removing = false)
    {
        var updated = groups.Where(group => group.Stations.Length > 0).OrderBy(group => group.Key.Length != 0).ToArray();
        if ((favouriteLibraryUnreadable && !restoring) ||
            !Write(FavouriteLibraryFile, updated, MaxResultsBytes, SessionJson.Default.FavouriteGroupArray))
            return false;
        favouriteLibraryUnreadable = false;
        favouriteGroups = updated;
        favourites = null;
        if (removing || restoring) FavouriteItemsRemoved?.Invoke();
        FavouritesChanged?.Invoke();
        return true;
    }

    internal bool BackupFavourites(string folder)
    {
        if (CaptureFavouriteBackup() is not { } data) return false;
        try
        {
            Directory.CreateDirectory(folder);
            var snapshots = Directory.EnumerateFiles(folder, $"{FavouriteBackupPrefix}*.json")
                .Where(path => IsFavouriteBackupName(Path.GetFileName(path)))
                .OrderByDescending(path => path, StringComparer.Ordinal).ToArray();
            bool unchanged = snapshots.FirstOrDefault() is { } latest && new FileInfo(latest).Length == data.Length &&
                File.ReadAllBytes(latest).AsSpan().SequenceEqual(data);

            if (!unchanged && !WriteAtomic(Path.Combine(folder, FavouriteBackupName()), data)) return false;
            foreach (var old in snapshots.Skip(unchanged ? FavouriteBackupLimit : FavouriteBackupLimit - 1))
            {
                try { File.Delete(old); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal byte[]? CaptureFavouriteBackup()
    {
        var groups = ReadFavouriteGroups();
        if (favouriteLibraryUnreadable) return null;
        var data = JsonSerializer.SerializeToUtf8Bytes(new FavouriteBackup(FavouriteBackupVersion, groups),
            SessionJson.Default.FavouriteBackup);
        return data.Length <= MaxResultsBytes ? data : null;
    }

    internal static string FavouriteBackupName() => FavouriteBackupPrefix +
        DateTime.UtcNow.ToString(FavouriteBackupDate, System.Globalization.CultureInfo.InvariantCulture) + ".json";

    internal static bool IsFavouriteBackupName(string name) => name.StartsWith(FavouriteBackupPrefix, StringComparison.Ordinal) &&
        name.EndsWith(".json", StringComparison.Ordinal) &&
        DateTime.TryParseExact(name.AsSpan(FavouriteBackupPrefix.Length, name.Length - FavouriteBackupPrefix.Length - 5),
            FavouriteBackupDate, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out _);

    internal static FavouriteBackup ReadFavouriteBackup(ReadOnlySpan<byte> data)
    {
        try
        {
            if (data.Length <= MaxResultsBytes &&
                JsonSerializer.Deserialize(data, SessionJson.Default.FavouriteBackup) is { } backup &&
                IsValidFavouriteBackup(backup)) return backup;
        }
        catch (JsonException) { }
        throw new InvalidDataException("This file is not a valid StreamSift favourites backup.");
    }

    internal static FavouriteBackup ReadFavouriteBackup(string path)
    {
        try
        {
            using var input = File.OpenRead(path);
            if (input.Length <= MaxResultsBytes &&
                JsonSerializer.Deserialize(input, SessionJson.Default.FavouriteBackup) is { } backup &&
                IsValidFavouriteBackup(backup)) return backup;
        }
        catch (JsonException) { }
        throw new InvalidDataException("This file is not a valid StreamSift favourites backup.");
    }

    private static bool IsValidFavouriteBackup(FavouriteBackup backup) =>
        backup is { Version: FavouriteBackupVersion, Groups: not null } &&
        backup.Groups.All(group => group is { Key: not null, Stations: { Length: > 0 } } &&
            (group.Key.Length == 0 || SafeText(group.Key, MaxGroupName) &&
                !group.Key.Equals(FavouriteGroup.SavedTitle, StringComparison.OrdinalIgnoreCase)) &&
            group.Stations.All(CanSave) &&
            group.Stations.DistinctBy(station => station.Url).Count() == group.Stations.Length) &&
        backup.Groups.DistinctBy(group => group.Key, StringComparer.OrdinalIgnoreCase).Count() == backup.Groups.Length &&
        backup.Groups.Sum(group => (long)group.Stations.Length) <= MaxFavourites;

    internal FavouriteGroup[] ReadFavouriteGroupsForSync()
    {
        var groups = ReadFavouriteGroups();
        if (favouriteLibraryUnreadable) throw new IOException("Favourites could not be read.");
        return groups;
    }

    internal bool ApplySharedFavourites(SharedFavouriteGroup[] shared)
    {
        var localOnly = ReadFavouriteGroups().Select(group => group with
        {
            Stations = group.Stations.Where(station => !SharedFavouriteFolder.CanShare(station)).ToArray()
        });
        var joined = shared.Select(group => new FavouriteGroup(group.Key, group.Stations)).Concat(localOnly)
            .GroupBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
            .Select(group => new FavouriteGroup(group.Key, group.SelectMany(row => row.Stations)
                .DistinctBy(station => station.Url).ToArray())).Where(group => group.Stations.Length > 0).ToArray();
        return RestoreFavouriteBackup(new FavouriteBackup(FavouriteBackupVersion, joined));
    }

    internal bool RestoreFavouriteBackup(FavouriteBackup backup) => IsValidFavouriteBackup(backup) &&
        SaveFavouriteGroups(backup.Groups.Select(group => group with
        {
            Stations = group.Stations.Select(WithoutScanTitle).ToArray()
        }), restoring: true);

    internal SavedResults? ReadResults()
    {
        var saved = Read(ResultsFile, MaxResultsBytes, SessionJson.Default.SavedResults);
        if (saved is not { Input: not null, Stations: not null }) return null;
        var restored = SavedResults.Capture(saved.Input, saved.Stations, saved.FileIndex, saved.Id, saved.Podcast, saved.PreferListedOrder);
        if (restored is not { Podcast: null, Stations: [var first, ..] } || !first.IsPodcastEpisode ||
            restored.Stations.Any(row => !row.IsPodcastEpisode || row.FoundOn != first.FoundOn))
            return restored;
        // Older snapshots can recover an exact feed match from the subscription library.
        var podcast = ReadSubscriptions().FirstOrDefault(show => show.Feed == first.FoundOn);
        return podcast == null ? restored : restored with { Podcast = podcast };
    }

    internal SavedPlace? ReadPlace()
    {
        placeRead = true;
        var saved = Read(PlaceFile, MaxPlaceBytes, SessionJson.Default.SavedPlace);
        return writtenPlace = saved == null ? null : Sanitize(saved);
    }

    internal Station[]? ReadPlaybackQueue(SavedPlace place)
    {
        if (place.Media is not { } media || place.FavouritesQueue || place.QueueSlot is not (1 or 2)) return null;
        var stored = Read(QueueFile(place.QueueSlot), MaxResultsBytes, SessionJson.Default.StationArray);
        if (stored == null) return null;
        var safe = SafeQueueEntries(stored).Take(MaxPlaybackQueueEntries).ToArray();
        if (!safe.Any(row => SameMedia(row, media))) return null;
        writtenQueue = (safe, safe, place.QueueSlot);
        return safe;
    }

    internal bool WriteResults(SavedResults data) => Write(ResultsFile, data, MaxResultsBytes, SessionJson.Default.SavedResults);

    internal void ClearResults()
    {
        try
        {
            File.Delete(Path.Combine(directory, ResultsFile));
            File.Delete(Path.Combine(directory, ResultsFile + ".tmp"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    internal void WritePlace(SavedPlace place, Station[]? playbackQueue = null)
    {
        // Keep the offset for a rediscovered episode whose enclosure cannot be stored in the last-played snapshot.
        if (place.Seconds >= MinimumTrackPosition && place.Media is { PodcastEpisodeKey: not null } episode && !CanSave(episode))
            SaveTrackPosition(episode, place.Seconds);
        if (!placeRead) ReadPlace();
        var safe = Sanitize(place with { QueueSlot = 0 });
        if (playbackQueue != null && !safe.FavouritesQueue && safe.Media is { } media && CanSave(media))
            safe = safe with { QueueSlot = WritePlaybackQueue(playbackQueue, media) };
        if (safe == writtenPlace || !Write(PlaceFile, safe, MaxPlaceBytes, SessionJson.Default.SavedPlace)) return;

        int oldSlot = writtenPlace?.QueueSlot ?? 0;
        writtenPlace = safe;
        if (oldSlot != 0 && oldSlot != safe.QueueSlot)
        {
            try { File.Delete(Path.Combine(directory, QueueFile(oldSlot))); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            if (writtenQueue?.Slot == oldSlot) writtenQueue = null;
        }
    }

    private int WritePlaybackQueue(Station[] queue, Station media)
    {
        if (writtenQueue is { } cached && ReferenceEquals(cached.Source, queue) && cached.Saved.Any(row => SameMedia(row, media)))
            return cached.Slot;

        var entries = SafeQueueEntries(queue).ToArray();
        int index = Array.FindIndex(entries, row => SameMedia(row, media));
        if (index < 0) return 0;
        if (entries.Length > MaxPlaybackQueueEntries)
        {
            int start = Math.Clamp(index - MaxPlaybackQueueEntries / 2, 0, entries.Length - MaxPlaybackQueueEntries);
            entries = entries[start..(start + MaxPlaybackQueueEntries)];
        }

        // Keep the last committed queue intact until Place.json points to the new snapshot.
        int slot = writtenPlace?.QueueSlot == 1 ? 2 : 1;
        if (!Write(QueueFile(slot), entries, MaxResultsBytes, SessionJson.Default.StationArray)) return 0;
        writtenQueue = (queue, entries, slot);
        return slot;
    }

    private static IEnumerable<Station> SafeQueueEntries(IEnumerable<Station> queue) =>
        queue.Where(CanSave).DistinctBy(row => (row.Url, row.IsTrack)).Select(WithoutScanTitle);

    private static bool SameMedia(Station first, Station second) => first.Url == second.Url && first.IsTrack == second.IsTrack;
    private static string QueueFile(int slot) => slot == 1 ? PlaybackQueueA : PlaybackQueueB;

    internal static bool CanSave(Station? row) => row != null && FavouritePlaylist.CanSave(row) &&
        (row.FileSizeLabel == null || SafeText(row.FileSizeLabel, 64)) &&
        (!row.IsTrack || row.Url.Scheme == Uri.UriSchemeHttps) &&
        (!row.IsTrack || StableAddress(row.FoundOn) ||
            row.IsPodcastEpisode && row.FoundOn is { IsAbsoluteUri: true, HostNameType: UriHostNameType.Dns } &&
                SafePodcastFeed(row.FoundOn));

    internal static Station WithoutScanTitle(Station row) => row.IsTrack ? row with { ScanTitle = null } : FavouritePlaylist.SafeSource(row);

    // Only the local playback checkpoint may keep these canonical share links.
    // Never store redirect destinations, extra parameters or a folder full of links.
    private static Station? SharedTrack(Station? row)
    {
        if (row is not { IsTrack: true, IsVideo: false, IsHls: false, LocalOnly: false,
                Url: { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, UserInfo: "", Fragment: "" } url } ||
            !SafeText(row.Name, 512) || !SafeText(row.Format, 64) || url.AbsoluteUri.Length > 2048 ||
            !PublicNetwork.TryUrl(url.AbsoluteUri, null, out _)) return null;

        Uri source;
        if (url.Host == "dl.dropboxusercontent.com" && url.AbsolutePath.StartsWith("/scl/fo/", StringComparison.Ordinal) &&
            url.Segments.Length >= 6 && System.Text.RegularExpressions.Regex.IsMatch(url.Query, @"\A\?rlkey=[a-zA-Z0-9_-]{1,128}&raw=1\z"))
        {
            source = new UriBuilder(new Uri(url, ".")) { Host = "www.dropbox.com",
                Query = url.Query[1..url.Query.IndexOf('&')] + "&dl=0" }.Uri;
        }
        else if (url.Host == "drive.usercontent.google.com" && url.AbsolutePath == "/uc" &&
            System.Text.RegularExpressions.Regex.IsMatch(url.Query, @"\A\?id=[a-zA-Z0-9_-]{10,128}&export=download\z"))
        {
            string id = url.Query[4..url.Query.IndexOf('&')];
            source = new Uri($"https://drive.google.com/file/d/{id}/view");
        }
        else return null;
        return new Station(row.Name, url, row.Format, null, source, false, IsTrack: true);
    }

    private static SavedPlace Sanitize(SavedPlace place)
    {
        var row = CanSave(place.Media) ? WithoutScanTitle(place.Media!) : SharedTrack(place.Media);
        return place with
        {
            Focus = StableAddress(place.Focus) ? place.Focus : null,
            Media = row,
            WasPlaying = row != null && place.WasPlaying,
            FavouritesQueue = row != null && place.FavouritesQueue,
            QueueSlot = row != null && !place.FavouritesQueue && place.QueueSlot is 1 or 2 ? place.QueueSlot : 0,
            Seconds = row?.IsTrack == true && double.IsFinite(place.Seconds) && place.Seconds > 0 ? place.Seconds : 0
        };
    }

    private static bool SafeText(string? text, int length) =>
        text is { Length: > 0 } && text.Length <= length && !text.Any(char.IsControl);

    private static bool StableAddress(Uri? url, bool allowHttp = false) => url is
        { IsAbsoluteUri: true, HostNameType: UriHostNameType.Dns } &&
        (url.Scheme == Uri.UriSchemeHttps || allowHttp && url.Scheme == Uri.UriSchemeHttp) &&
        url.AbsoluteUri.Length <= 2048 && url.Query.Length == 0 && url.Fragment.Length == 0 &&
        PublicNetwork.TryUrl(url.AbsoluteUri, null, out _);

    private T? Read<T>(string name, int limit, JsonTypeInfo<T> type) where T : class
    {
        try
        {
            using var file = File.OpenRead(Path.Combine(directory, name));
            return file.Length <= limit ? JsonSerializer.Deserialize(file, type) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    private bool Write<T>(string name, T value, int limit, JsonTypeInfo<T> type)
    {
        try
        {
            byte[] data = JsonSerializer.SerializeToUtf8Bytes(value, type);
            return data.Length <= limit && WriteAtomic(Path.Combine(directory, name), data);
        }
        catch (JsonException) { return false; }
    }

    private static bool WriteAtomic(string path, byte[] data)
    {
        string stage = path + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(stage, data);
            File.Move(stage, path, overwrite: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            try { File.Delete(stage); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}

[JsonSerializable(typeof(SavedResults))]
[JsonSerializable(typeof(SavedPlace))]
[JsonSerializable(typeof(TrackPositionEntry[]))]
[JsonSerializable(typeof(PodcastShow[]))]
[JsonSerializable(typeof(HashSet<string>))]
[JsonSerializable(typeof(Station[]))]
[JsonSerializable(typeof(FavouriteGroup[]))]
[JsonSerializable(typeof(FavouriteBackup))]
[JsonSerializable(typeof(RadioAlarm))]
internal sealed partial class SessionJson : JsonSerializerContext;
