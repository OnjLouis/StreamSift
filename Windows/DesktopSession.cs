using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace StreamSift;

internal sealed class DesktopSession
{
    private sealed record Snapshot(string Name, string Address, string Format, bool Track, bool Active, int Position,
        int? Duration = null, Guid? QueueId = null, bool Podcast = false, string? EpisodeKey = null);
    private sealed record Entry(string Name, string Address, string Format, bool Track, int? Duration,
        bool Podcast = false, string? EpisodeKey = null);
    private sealed record Bookmark(string Key, int Seconds);
    private sealed record History(Bookmark[] Positions, string[] Played);
    private const int PositionLimit = 100;
    private const int PlayedLimit = 50000;
    private readonly List<Bookmark> positions = [];
    private readonly HashSet<string> played = new(StringComparer.Ordinal);
    private readonly string? historyPath;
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
        historyPath = Path.Combine(directory, "ListeningHistory.json");
        try
        {
            using var history = File.OpenRead(historyPath);
            if (history.Length <= QueueLimit && JsonSerializer.Deserialize<History>(history) is { Positions: not null, Played: not null } savedHistory)
            {
                positions.AddRange(savedHistory.Positions.Where(p => p is { Key.Length: 64, Seconds: > 0 and <= 604800 })
                    .DistinctBy(p => p.Key).Take(PositionLimit));
                played.UnionWith(savedHistory.Played.Where(key => key is { Length: 64 }).Take(PlayedLimit));
            }
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { }
        path = Path.Combine(directory, "Playback.json");
        queuePath = Path.Combine(directory, "PlaybackQueue.json");
        try
        {
            using var input = File.OpenRead(path);
            if (input.Length > 16384 || JsonSerializer.Deserialize<Snapshot>(input) is not { } saved ||
                !Uri.TryCreate(saved.Address, UriKind.Absolute, out var address)) return;
            var item = new Station(saved.Name, address, saved.Format, null, address, false, IsTrack: saved.Track) { EpisodeDurationSeconds = saved.Duration, IsPodcastEpisode = saved.Podcast, PodcastEpisodeKey = saved.EpisodeKey };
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
                    { EpisodeDurationSeconds = entry.Duration, IsPodcastEpisode = entry.Podcast, PodcastEpisodeKey = entry.EpisodeKey };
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

    internal void LearnDuration(int? duration)
    {
        if (Current is { IsTrack: true } item && duration is > 0 and <= 604800 && duration != Duration)
            Current = item with { EpisodeDurationSeconds = duration };
    }

    internal int? SeekTarget(int seconds) => Current?.IsTrack == true
        ? Math.Clamp(seconds, 0, (Duration ?? 604800) - 1) : null;

    internal Station? Move(int direction)
    {
        int target = currentIndex + direction;
        return currentIndex >= 0 && target >= 0 && target < queue.Length ? queue[target] : null;
    }

    private static string? Key(Station row)
    {
        if (!row.IsTrack || row.IsVideo || row.IsHls) return null;
        if (row.IsPodcastEpisode && row.PodcastEpisodeKey is { Length: 64 } key && key.All(Uri.IsHexDigit)) return key;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(row.Url.AbsoluteUri)));
    }

    internal int ResumeAt(Station row)
    {
        if (Key(row) is not { } key) return 0;
        int seconds = Current != null && Key(Current) == key ? Position : positions.Find(p => p.Key == key)?.Seconds ?? 0;
        return row.EpisodeDurationSeconds is > 0 && seconds >= row.EpisodeDurationSeconds ? 0 : seconds;
    }

    internal bool IsPlayed(Station row) => row.IsPodcastEpisode && Key(row) is { } key && played.Contains(key);

    internal Station? AfterCompletion(bool enabled) =>
        enabled && Current?.IsTrack == true && Move(1) is { IsTrack: true } next ? next : null;

    internal void Finish()
    {
        if (Current is { IsPodcastEpisode: true } && Key(Current) is { } key && played.Add(key) && played.Count > PlayedLimit)
            played.Remove(played.First());
        Remember(0, false);
    }

    internal void Remember(int seconds, bool active)
    {
        Position = Current?.IsTrack == true ? Math.Clamp(seconds, 0, 604800) : 0;
        WasPlaying = active;
        if (path == null || queuePath == null || Current == null) return;
        try
        {
            if (historyPath != null && Key(Current) is { } key)
            {
                positions.RemoveAll(p => p.Key == key);
                if (Position > 0) positions.Insert(0, new(key, Position));
                if (positions.Count > PositionLimit) positions.RemoveAt(PositionLimit);
                Directory.CreateDirectory(Path.GetDirectoryName(historyPath)!);
                Write(historyPath, JsonSerializer.SerializeToUtf8Bytes(new History(positions.ToArray(), played.ToArray())));
            }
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
                    new Entry(row.Name, row.Url.AbsoluteUri, row.Format, row.IsTrack, row.EpisodeDurationSeconds, row.IsPodcastEpisode, row.PodcastEpisodeKey)).ToArray();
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
                Current.Format, Current.IsTrack, active, Position, Duration, queueId, Current.IsPodcastEpisode, Current.PodcastEpisodeKey)));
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
