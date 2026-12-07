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
        string folder = Path.Combine(selectedFolder, FolderName);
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
        var heads = revisions.Where(revision => !parents.Contains(revision.Id)).ToArray();
        if (parents.Except(ids).Any() || ids.Count != revisions.Length || (revisions.Length != 0 && heads.Length == 0))
            throw new IOException("The shared folder is still downloading its favourites history.");
        if (previous != null && !ids.Contains(previous.Revision))
            throw new IOException("The shared folder is missing the last synced revision.");

        var remote = heads.Length == 1 ? heads[0] : null;
        bool diverged = heads.Length > 1 || previous != null && remote != null &&
            previous.Revision != remote.Id && localHash != previous.Digest && localHash != Digest(remote.Groups);
        if (diverged && !mergeConflicts) throw new SharedFavouriteConflictException();

        var shared = heads.OrderBy(revision => revision.Id).SelectMany(revision => revision.Groups);
        var next = diverged ? Merge(local.Concat(shared)) : remote == null || previous == null
            ? MergeNewDevice(remote?.Groups ?? [], local)
            : localHash == previous!.Digest ? remote.Groups : local;
        string digest = Digest(next);
        if (remote != null && digest == Digest(remote.Groups)) return new(next, new(remote.Id, digest));

        var written = new SharedFavouriteRevision(CurrentVersion, Guid.NewGuid(),
            heads.Select(head => head.Id).ToArray(), next);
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

    private static SharedFavouriteGroup[] MergeNewDevice(SharedFavouriteGroup[] shared, SharedFavouriteGroup[] local)
    {
        // A new device may bring a flat copy of stations already organized in the shared library.
        var sharedAddresses = shared.SelectMany(group => group.Stations).Select(station => station.Url).ToHashSet();
        return Merge(shared.Concat(local.Select(group => group.Key.Length == 0
            ? group with { Stations = group.Stations.Where(station => !sharedAddresses.Contains(station.Url)).ToArray() }
            : group)));
    }

    private static SharedFavouriteGroup[] Portable(IEnumerable<SharedFavouriteGroup> groups) =>
        Merge(groups.Select(group => group with
        {
            Stations = group.Stations.Where(station => FavouritePlaylist.CanSave(station, httpsOnly: true))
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
        int localOnly = groups.Sum(group => group.Stations.Count(station => !FavouritePlaylist.CanSave(station, httpsOnly: true)));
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

internal sealed record SharedFavouriteRevision(int Version, Guid Id, Guid[] Parents, SharedFavouriteGroup[] Groups);

#if !NET6_0
[JsonSerializable(typeof(SharedFavouriteRevision))]
[JsonSerializable(typeof(SharedFavouriteGroup[]))]
[JsonSerializable(typeof(SharedFavouriteCheckpoint))]
internal sealed partial class SharedFavouriteJson : JsonSerializerContext;
#endif
