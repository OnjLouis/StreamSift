using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace StreamSift;

public sealed record SharedFavouriteGroup(string Key, Station[] Stations)
{
    [JsonIgnore]
    public string DisplayName => Key.Length == 0 ? "Saved in StreamSift" : Key;
}

public sealed record SharedFavouriteCheckpoint(Guid Revision, string Digest);
public sealed record SharedFavouriteResult(SharedFavouriteGroup[] Groups, SharedFavouriteCheckpoint Checkpoint);

public sealed class SharedFavouriteConflictException() :
    InvalidOperationException("Favourites changed on more than one device. Merge the copies to keep entries from both.");

public static class SharedFavouriteFolder
{
    public const string FolderName = "StreamSift Shared Favourites";
    private const int CurrentVersion = 1;
    private const int MaxBytes = 4 * 1024 * 1024;

    public static SharedFavouriteResult Sync(string selectedFolder, SharedFavouriteGroup[] library,
        SharedFavouriteCheckpoint? previous, bool mergeConflicts = false)
    {
        bool direct = FolderName.Equals(Path.GetFileName(Path.TrimEndingDirectorySeparator(selectedFolder)), StringComparison.OrdinalIgnoreCase);
        string folder = direct ? selectedFolder : Path.Combine(selectedFolder, FolderName);
        if (!Directory.Exists(selectedFolder)) throw new DirectoryNotFoundException("The shared folder is unavailable.");
        return Sync(Directory.Exists(folder)
                ? Directory.EnumerateFiles(folder, "*.json").Select(path =>
                    (Path.GetFileName(path), (Func<Stream>)(() => File.OpenRead(path)))) : [],
            (name, content) => Publish(folder, name, content), library, previous, mergeConflicts);
    }

    public static SharedFavouriteResult Sync(IEnumerable<(string Name, Func<Stream> Open)> files,
        Action<string, byte[]> publish, SharedFavouriteGroup[] library,
        SharedFavouriteCheckpoint? previous, bool mergeConflicts = false)
    {
        var local = Portable(library);
        string localHash = Digest(local);
        var revisions = ReadRevisions(files);
        var parents = revisions.SelectMany(revision => revision.Parents).ToHashSet();
        var ids = revisions.Select(revision => revision.Id).ToHashSet();

        if (parents.Except(ids).Any() || ids.Count != revisions.Length)
            throw new IOException("The shared folder is still downloading its favourites history.");
        if (previous != null && !ids.Contains(previous.Revision))
            throw new IOException("The shared folder is missing the last synced revision.");

        RestoreHttpStations(revisions);
        var heads = revisions.Where(revision => !parents.Contains(revision.Id)).ToArray();
        var remote = heads.Length == 1 ? heads[0] : null;
        bool diverged = heads.Length > 1 || previous != null && remote != null &&
            previous.Revision != remote.Id && localHash != previous.Digest && localHash != Digest(remote.Groups);
        if (diverged && !mergeConflicts) throw new SharedFavouriteConflictException();

        var next = diverged ? Reconcile(revisions, heads, local, previous) : previous == null
            ? MergeNewDevice(remote?.Groups ?? [], local)
            : localHash == previous.Digest ? remote!.Groups : local;
        string digest = Digest(next);
        if (remote != null && digest == Digest(remote.Groups)) return new(next, new(remote.Id, digest));

        // Older clients validate every station in Groups as HTTPS. Keep that view readable.
        var https = Merge(next.Select(group => group with
        {
            Stations = group.Stations.Where(station => station.Url.Scheme == Uri.UriSchemeHttps).ToArray()
        }));
        var http = next.SelectMany((group, groupIndex) => group.Stations
            .Select((station, index) => new SharedHttpStation(group.Key, groupIndex, index, station))
            .Where(row => row.Station.Url.Scheme == Uri.UriSchemeHttp)).ToArray();
        var written = new SharedFavouriteRevision(CurrentVersion, Guid.NewGuid(),
            heads.Select(head => head.Id).ToArray(), https, http);
#if NET6_0
        byte[] content = JsonSerializer.SerializeToUtf8Bytes(written);
#else
        byte[] content = JsonSerializer.SerializeToUtf8Bytes(written, SharedFavouriteJson.Default.SharedFavouriteRevision);
#endif
        if (content.Length > MaxBytes) throw new InvalidDataException("The shared library is too large.");
        publish(written.Id.ToString("N") + ".json", content);
        return new(next, new(written.Id, digest));
    }

    private static void Publish(string folder, string name, byte[] content)
    {
        Directory.CreateDirectory(folder);
        string stage = Path.Combine(folder, Path.ChangeExtension(name, ".tmp"));
        try
        {
            using (var stream = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                stream.Write(content);
            File.Move(stage, Path.Combine(folder, name));
        }
        finally
        {
            if (File.Exists(stage)) File.Delete(stage);
        }
    }

    private static SharedFavouriteGroup[] Reconcile(SharedFavouriteRevision[] revisions,
        SharedFavouriteRevision[] heads, SharedFavouriteGroup[] local, SharedFavouriteCheckpoint? previous)
    {
        var history = revisions.ToDictionary(revision => revision.Id);
        var ordered = heads.OrderBy(revision => revision.Id).ToArray();
        var shared = ordered[0].Groups;
        if (ordered.Length > 1)
        {
            var basis = CommonBase(ordered, history);
            foreach (var head in ordered.Skip(1)) shared = MergeChanges(basis, shared, head.Groups);
        }
        return previous == null ? MergeNewDevice(shared, local) : Merge(MergeChanges(history[previous.Revision].Groups, local, shared));
    }

    private static SharedFavouriteGroup[] CommonBase(SharedFavouriteRevision[] heads,
        IReadOnlyDictionary<Guid, SharedFavouriteRevision> history)
    {
        HashSet<Guid> Ancestors(SharedFavouriteRevision revision)
        {
            var found = new HashSet<Guid>();
            var pending = new Stack<Guid>([revision.Id]);
            while (pending.TryPop(out var id))
            {
                if (!found.Add(id)) continue;
                foreach (var parent in history[id].Parents) pending.Push(parent);
            }
            return found;
        }
        var common = Ancestors(heads[0]);
        foreach (var head in heads.Skip(1)) common.IntersectWith(Ancestors(head));
        var inherited = common.SelectMany(id => history[id].Parents).ToHashSet();
        common.ExceptWith(inherited);
        // With multiple equally recent ancestors, keep surviving entries instead of inferring removals.
        return common.Count == 1 ? history[common.Single()].Groups : [];
    }

    private static SharedFavouriteGroup[] MergeChanges(SharedFavouriteGroup[] basis, SharedFavouriteGroup[] preferred,
        SharedFavouriteGroup[] other)
    {
        static ILookup<string, Station> Index(SharedFavouriteGroup[] groups) => groups
            .SelectMany(group => group.Stations.Select(station => (group.Key, Station: station)))
            .ToLookup(row => row.Key, row => row.Station, StringComparer.OrdinalIgnoreCase);
        static bool Reordered(ILookup<Uri, Station> original, ILookup<Uri, Station> current) =>
            !original.Select(row => row.Key).Where(current.Contains)
                .SequenceEqual(current.Select(row => row.Key).Where(original.Contains));

        var originalGroups = Index(basis);
        var preferredGroups = Index(preferred);
        var otherGroups = Index(other);
        var keys = preferred.Select(group => group.Key).Union(other.Select(group => group.Key), StringComparer.OrdinalIgnoreCase);
        var merged = new List<SharedFavouriteGroup>();
        foreach (string key in keys)
        {
            var original = originalGroups[key].ToLookup(station => station.Url);
            var first = preferredGroups[key].ToLookup(station => station.Url);
            var second = otherGroups[key].ToLookup(station => station.Url);
            var order = !Reordered(original, first) && Reordered(original, second) ? second.Concat(first) : first.Concat(second);
            var stations = new List<Station>();
            foreach (var address in order.Select(row => row.Key).Distinct())
            {
                var ancestor = original[address].FirstOrDefault();
                var preferredRow = first[address].FirstOrDefault();
                var otherRow = second[address].FirstOrDefault();
                // An unchanged copy does not override a deletion. Keep an independent edit of that same favourite.
                var resolved = preferredRow == ancestor ? otherRow : otherRow == ancestor ? preferredRow : preferredRow ?? otherRow;
                if (resolved != null) stations.Add(resolved);
            }
            if (stations.Count > 0) merged.Add(new SharedFavouriteGroup(key, stations.ToArray()));
        }
        return merged.ToArray();
    }

    private static SharedFavouriteGroup[] MergeNewDevice(SharedFavouriteGroup[] shared, SharedFavouriteGroup[] local)
    {
        // A new device may bring a flat copy of stations already organized in the shared library.
        var sharedAddresses = shared.SelectMany(group => group.Stations).Select(station => station.Url).ToHashSet();
        return Merge(shared.Concat(local.Select(group => group.Key.Length == 0
            ? group with { Stations = group.Stations.Where(station => !sharedAddresses.Contains(station.Url)).ToArray() }
            : group)));
    }

    public static bool CanShare(Station station) =>
        station != null && FavouritePlaylist.CanSave(station, httpsOnly: station.IsTrack);

    private static void RestoreHttpStations(SharedFavouriteRevision[] revisions)
    {
        // Missing extension means an older writer edited HTTPS only. An empty array is an explicit deletion.
        var pending = revisions.Select(r => r.Parents.Length).ToArray();
        var children = revisions.SelectMany((r, index) => r.Parents.Select(parent => (parent, index)))
            .ToLookup(pair => pair.parent, pair => pair.index);
        var ready = new Queue<int>(Enumerable.Range(0, pending.Length).Where(index => pending[index] == 0));
        var restored = new Dictionary<Guid, SharedHttpStation[]>();
        while (ready.TryDequeue(out int index))
        {
            var revision = revisions[index];
            var rows = revision.HttpStations ?? revision.Parents.SelectMany(id => restored[id])
                .DistinctBy(row => (row.Key, row.Station.Url)).ToArray();
            if (rows.Length > FavouritePlaylist.MaxEntries) throw new InvalidDataException("Too many shared stations.");
            if (rows.Length > 0)
            {
                var groups = revision.Groups.ToList();
                foreach (var row in rows)
                {
                    if (row is not { Key: not null, Station.FoundOn: not null } || row.Key.Length > 128 ||
                        row.Key.Any(char.IsControl) || row.GroupIndex is < 0 or >= FavouritePlaylist.MaxEntries ||
                        row.Index is < 0 or >= FavouritePlaylist.MaxEntries || !CanShare(row.Station) ||
                        row.Station.Url.Scheme != Uri.UriSchemeHttp)
                        throw new InvalidDataException("A shared HTTP station is invalid.");
                    int pos = groups.FindIndex(group => group.Key.Equals(row.Key, StringComparison.OrdinalIgnoreCase));
                    if (pos < 0)
                    {
                        pos = Math.Min(row.GroupIndex, groups.Count);
                        groups.Insert(pos, new SharedFavouriteGroup(row.Key, []));
                    }
                    var stations = groups[pos].Stations.ToList();
                    stations.Insert(Math.Min(row.Index, stations.Count), row.Station);
                    groups[pos] = groups[pos] with { Stations = stations.ToArray() };
                }
                revisions[index] = revision with { Groups = Merge(groups) };
            }
            restored.Add(revision.Id, rows);
            foreach (int child in children[revision.Id])
                if (--pending[child] == 0) ready.Enqueue(child);
        }
        if (restored.Count != revisions.Length) throw new InvalidDataException("Invalid shared favourites history.");
    }

    private static SharedFavouriteGroup[] Portable(IEnumerable<SharedFavouriteGroup> groups) =>
        Merge(groups.Select(group => group with
        {
            Stations = group.Stations.Where(station => CanShare(station))
                .Select(station => station with
                {
                    Url = new Uri(station.Url.AbsoluteUri),
                    FoundOn = station.FoundOn.Scheme == Uri.UriSchemeHttps && station.FoundOn.Query.Length == 0 &&
                        station.FoundOn.Fragment.Length == 0 && PublicNetwork.TryUrl(station.FoundOn.AbsoluteUri, null, out _)
                        ? new Uri(station.FoundOn.AbsoluteUri) : new Uri(station.Url.AbsoluteUri),
                    ScanTitle = null
                }).ToArray()
        }));

    public static bool Matches(SharedFavouriteGroup[] groups, SharedFavouriteCheckpoint checkpoint) =>
        Digest(Portable(groups)) == checkpoint.Digest;

    public static string SyncSummary(IEnumerable<SharedFavouriteGroup> groups)
    {
        int localOnly = groups.Sum(group => group.Stations.Count(station => !CanShare(station)));
        return localOnly switch
        {
            0 => "Favourites synced.",
            1 => "Favourites synced. One favourite stays on this device because its address cannot be shared.",
            _ => $"Favourites synced. {localOnly} favourites stay on this device because their addresses cannot be shared."
        };
    }

    public static SharedFavouriteCheckpoint? ReadCheckpoint(string? value) => value == null ? null :
#if NET6_0
        JsonSerializer.Deserialize<SharedFavouriteCheckpoint>(value);
#else
        JsonSerializer.Deserialize(value, SharedFavouriteJson.Default.SharedFavouriteCheckpoint);
#endif

    public static string WriteCheckpoint(SharedFavouriteCheckpoint value) =>
#if NET6_0
        JsonSerializer.Serialize(value);
#else
        JsonSerializer.Serialize(value, SharedFavouriteJson.Default.SharedFavouriteCheckpoint);
#endif

    private static SharedFavouriteGroup[] Merge(IEnumerable<SharedFavouriteGroup> rows)
    {
        var groups = rows.GroupBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
            .Select(group => new SharedFavouriteGroup(group.Key, group.SelectMany(row => row.Stations)
                .DistinctBy(station => station.Url).ToArray()))
            .Where(group => group.Stations.Length != 0).OrderBy(group => group.Key.Length != 0).ToArray();
        if (groups.Sum(group => (long)group.Stations.Length) > FavouritePlaylist.MaxEntries)
            throw new InvalidDataException("The combined favourites exceed the library limit.");
        return groups;
    }

    private static string Digest(SharedFavouriteGroup[] groups) =>
#if NET6_0
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(groups)));
#else
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(groups, SharedFavouriteJson.Default.SharedFavouriteGroupArray)));
#endif

    private static SharedFavouriteRevision[] ReadRevisions(IEnumerable<(string Name, Func<Stream> Open)> files)
    {
        var revisions = new List<SharedFavouriteRevision>();
        foreach (var file in files)
        {
            if (!file.Name.EndsWith(".json", StringComparison.Ordinal) ||
                !Guid.TryParseExact(Path.GetFileNameWithoutExtension(file.Name), "N", out var id)) continue;
            using var stream = file.Open();
            using var buffered = stream.CanSeek ? null : new MemoryStream();
            if (buffered != null)
            {
                var bytes = new byte[16384];
                int count;
                while ((count = stream.Read(bytes, 0, bytes.Length)) > 0)
                {
                    if (buffered.Length + count > MaxBytes) throw new InvalidDataException("A shared favourites revision is too large.");
                    buffered.Write(bytes, 0, count);
                }
                buffered.Position = 0;
            }
            var input = (Stream?)buffered ?? stream;
            if (input.Length > MaxBytes) throw new InvalidDataException("A shared favourites revision is too large.");
#if NET6_0
            var saved = JsonSerializer.Deserialize<SharedFavouriteRevision>(input);
#else
            var saved = JsonSerializer.Deserialize(input, SharedFavouriteJson.Default.SharedFavouriteRevision);
#endif
            if (saved is not
                { Version: CurrentVersion, Parents: not null, Groups: not null } revision || revision.Id != id ||
                revision.Parents.Contains(id) ||
                revision.Groups.Any(group => group is not { Key: not null, Stations: not null } ||
                    group.Key.Length > 128 || group.Key.Any(char.IsControl) ||
                    group.Stations.Any(station => !FavouritePlaylist.CanSave(station, httpsOnly: true) || station.FoundOn == null)))
                throw new InvalidDataException("A shared favourites revision is invalid.");
            revisions.Add(revision);
        }
        return revisions.ToArray();
    }
}

internal sealed record SharedFavouriteRevision(int Version, Guid Id, Guid[] Parents, SharedFavouriteGroup[] Groups,
    SharedHttpStation[]? HttpStations = null);
internal sealed record SharedHttpStation(string Key, int GroupIndex, int Index, Station Station);

#if !NET6_0
[JsonSerializable(typeof(SharedFavouriteRevision))]
[JsonSerializable(typeof(SharedFavouriteGroup[]))]
[JsonSerializable(typeof(SharedFavouriteCheckpoint))]
internal sealed partial class SharedFavouriteJson : JsonSerializerContext;
#endif
