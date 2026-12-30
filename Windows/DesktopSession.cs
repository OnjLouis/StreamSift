using System.Text.Json;

namespace StreamSift;

internal sealed class DesktopSession
{
    private sealed record Snapshot(string Name, string Address, string Format, bool Track, bool Active, int Position,
        int? Duration = null, Guid? QueueId = null);
    private sealed record Entry(string Name, string Address, string Format, bool Track, int? Duration);
    private sealed record SavedQueue(Guid Id, Entry[] Items);
    private const int QueueLimit = 4 * 1024 * 1024;
    private readonly string? path;
    private readonly string? queuePath;
    private Guid? queueId;
    private Station[]? persisted;
    private Station[] queue = [];
    private int currentIndex = -1;
    internal Station? Current { get; private set; }
    internal int Position { get; private set; }
    internal bool WasPlaying { get; private set; }
    internal Station[] Queue => queue;
    internal bool HasNeighbours => queue.Length > 1;
    internal bool LegacySnapshot { get; }

    internal DesktopSession(string? directory)
    {
        if (directory == null) return;
        path = Path.Combine(directory, "Playback.json");
        queuePath = Path.Combine(directory, "PlaybackQueue.json");
        try
        {
            using var input = File.OpenRead(path);
            if (input.Length > 16384 || JsonSerializer.Deserialize<Snapshot>(input) is not { } saved ||
                !Uri.TryCreate(saved.Address, UriKind.Absolute, out var address)) return;
            var item = new Station(saved.Name, address, saved.Format, null, address, false, IsTrack: saved.Track) { EpisodeDurationSeconds = saved.Duration };
            if (!CanRestore(item)) return;
            Start(item, [], saved.Position);
            WasPlaying = saved.Active;
            LegacySnapshot = saved.QueueId == null;
            if (saved.QueueId is not Guid id || id == Guid.Empty) return;
            using var source = File.OpenRead(queuePath);
            if (source.Length > QueueLimit || JsonSerializer.Deserialize<SavedQueue>(source) is not { Items: not null } stored ||
                stored.Id != id) return;
            var rows = new List<Station>();
            foreach (var entry in stored.Items)
            {
                if (entry == null || !Uri.TryCreate(entry.Address, UriKind.Absolute, out var uri)) continue;
                var row = new Station(entry.Name, uri, entry.Format, null, uri, false, IsTrack: entry.Track)
                    { EpisodeDurationSeconds = entry.Duration };
                if (CanRestore(row)) rows.Add(row);
            }
            RestoreList(rows.ToArray(), item);
            persisted = queue;
            queueId = id;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or ArgumentException) { }
    }

    private static bool CanRestore(Station item) =>
        !item.IsHls && !item.Url.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(item.Format, "HLS", StringComparison.OrdinalIgnoreCase) &&
        item.Url.Query.Length == 0 && item.Url.Fragment.Length == 0 && item.Url.UserInfo.Length == 0 &&
        item.Url.AbsoluteUri.Length <= 2048 && FavouritePlaylist.CanSave(item) &&
        !FavouritePlaylist.IsPlaylist(item) && !PodcastOpml.IsFeed(item);

    internal void Start(Station item, IEnumerable<Station> items, int position)
    {
        Current = item;
        Position = item.IsTrack ? Math.Clamp(position, 0, 604800) : 0;
        WasPlaying = true;
        var rows = ReferenceEquals(items, queue) ? queue :
            items.Where(row => !row.IsVideo && !PodcastOpml.IsFeed(row) && !FavouritePlaylist.IsPlaylist(row))
            .DistinctBy(row => row.Url).ToArray();
        currentIndex = Array.FindIndex(rows, row => row.Url == item.Url);
        if (currentIndex >= 0)
        {
            queue = rows;
            return;
        }
        currentIndex = Array.FindIndex(queue, row => row.Url == item.Url);
        if (currentIndex >= 0) return;
        queue = [item];
        currentIndex = 0;
    }

    internal void RestoreList(Station[] rows, Station restored)
    {
        if (HasNeighbours) return;
        bool active = WasPlaying;
        Start(restored, rows, Position);
        WasPlaying = active;
    }

    internal static readonly int[] SkipIntervals = [5, 10, 15, 30, 60];
    internal int? Duration => Current is { IsTrack: true, EpisodeDurationSeconds: > 0 and <= 604800 } item
        ? item.EpisodeDurationSeconds : null;

    internal int? SeekTarget(int seconds) => Current?.IsTrack == true
        ? Math.Clamp(seconds, 0, (Duration ?? 604800) - 1) : null;

    internal Station? Move(int direction)
    {
        int target = currentIndex + direction;
        return currentIndex >= 0 && target >= 0 && target < queue.Length ? queue[target] : null;
    }

    internal void Remember(int seconds, bool active)
    {
        Position = Current?.IsTrack == true ? Math.Clamp(seconds, 0, 604800) : 0;
        WasPlaying = active;
        if (path == null || queuePath == null || Current == null) return;
        try
        {
            if (!CanRestore(Current))
            {
                persisted = null;
                File.Delete(path);
                File.Delete(queuePath);
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // Position checkpoints must not rewrite a whole receiver directory.
            if (!ReferenceEquals(persisted, queue))
            {
                var entries = queue.Where(CanRestore).Select(row =>
                    new Entry(row.Name, row.Url.AbsoluteUri, row.Format, row.IsTrack, row.EpisodeDurationSeconds)).ToArray();
                var id = Guid.NewGuid();
                var data = JsonSerializer.SerializeToUtf8Bytes(new SavedQueue(id, entries));
                if (entries.Length > 1 && data.Length <= QueueLimit)
                {
                    Write(queuePath, data);
                    queueId = id;
                }
                else
                {
                    File.Delete(queuePath);
                    queueId = Guid.Empty;
                }
                persisted = queue;
            }
            Write(path, JsonSerializer.SerializeToUtf8Bytes(new Snapshot(Current.Name, Current.Url.AbsoluteUri,
                Current.Format, Current.IsTrack, active, Position, Duration, queueId)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static void Write(string target, byte[] data)
    {
        string temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, data);
            File.Move(temp, target, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
