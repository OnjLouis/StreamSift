using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace StreamSift;

internal enum PlayerChoice { Automatic, Vlc, Foobar2000, FastPlay, Custom }

internal static class StreamPreview
{
    internal sealed record Player(string Executable, PlayerChoice Kind, bool ShellPlaylist = false)
    {
        internal string Name => ShellPlaylist ? "your default playlist player" :
            Kind == PlayerChoice.Custom ? Path.GetFileNameWithoutExtension(Executable) : DisplayName(Kind);
        internal bool NeedsPlaylist => ShellPlaylist || Kind is PlayerChoice.FastPlay or PlayerChoice.Custom;
    }

    internal static string DisplayName(PlayerChoice choice) => choice switch
    {
        PlayerChoice.Vlc => "VLC",
        PlayerChoice.Foobar2000 => "Foobar2000",
        PlayerChoice.FastPlay => "FastPlay",
        PlayerChoice.Custom => "Custom",
        _ => "Automatic"
    };

    internal static Player? FindPlayer(PlayerChoice choice, string? customPath = null)
    {
        if (choice == PlayerChoice.Custom) return CustomPlayer(customPath);
        const uint associatedExecutable = 2, ignoreUnknown = 0x400;
        var associated = new StringBuilder(4096);
        uint length = (uint)associated.Capacity;
        string? association = AssocQueryString(ignoreUnknown, associatedExecutable, ".m3u8", null, associated, ref length) == 0
            ? associated.ToString() : null;
        var roots = new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) }.Where(root => root.Length != 0).Distinct();
        return ResolvePlayer(choice, association, roots);
    }

    internal static string? CustomPath(string? path) =>
        path != null && Path.IsPathFullyQualified(path) && !path.Any(char.IsControl) &&
        !path.StartsWith(@"\\?\", StringComparison.Ordinal) && !path.StartsWith(@"\\.\", StringComparison.Ordinal) &&
        Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase) &&
        !Path.GetFileName(path).Equals("StreamSift.exe", StringComparison.OrdinalIgnoreCase) ? path : null;

    private static Player? CustomPlayer(string? path) =>
        CustomPath(path) is string executable && File.Exists(executable) ? new Player(executable, PlayerChoice.Custom) : null;

    internal static Player? ResolvePlayer(PlayerChoice choice, string? association, IEnumerable<string> roots)
    {
        bool Matches(PlayerChoice kind) => choice == PlayerChoice.Automatic || choice == kind;
        Player? preferred = association != null && Path.IsPathFullyQualified(association) && File.Exists(association) &&
            !Path.GetFileName(association).Equals("StreamSift.exe", StringComparison.OrdinalIgnoreCase)
            ? Supported(association) ?? new Player(association, PlayerChoice.Automatic, ShellPlaylist: true) : null;
        if (preferred != null && Matches(preferred.Kind)) return preferred;

        (PlayerChoice Kind, string Relative)[] candidates =
            [(PlayerChoice.Vlc, Path.Combine("VideoLAN", "VLC", "vlc.exe")),
             (PlayerChoice.Foobar2000, Path.Combine("foobar2000", "foobar2000.exe")),
             (PlayerChoice.FastPlay, Path.Combine("FastPlay", "FastPlay.exe"))];
        foreach (var (kind, relative) in candidates)
        {
            if (!Matches(kind)) continue;
            foreach (var root in roots)
            {
                string path = Path.Combine(root, relative);
                if (Supported(path) is Player installed) return installed;
            }
        }
        return null;
    }

    private static Player? Supported(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path)) return null;
        return Path.GetFileName(path).ToLowerInvariant() switch
        {
            "vlc.exe" => new Player(path, PlayerChoice.Vlc),
            "foobar2000.exe" => new Player(path, PlayerChoice.Foobar2000),
            "fastplay.exe" => new Player(path, PlayerChoice.FastPlay),
            _ => null
        };
    }

    internal static ProcessStartInfo Command(Player player, Station station, string? preparedPlaylist = null)
    {
        if (!PublicNetwork.TryUrl(station.Url.AbsoluteUri, null, out var address))
            throw new InvalidDataException("The stream does not have a public HTTP or HTTPS address.");
        if (player.NeedsPlaylist || preparedPlaylist != null)
        {
            if (preparedPlaylist == null || !Path.IsPathFullyQualified(preparedPlaylist) ||
                !Path.GetExtension(preparedPlaylist).Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("A temporary playlist is required for this player.");
            if (player.ShellPlaylist) return new ProcessStartInfo(preparedPlaylist) { UseShellExecute = true };
        }
        var start = new ProcessStartInfo(player.Executable) { UseShellExecute = false };
        if (player.Kind == PlayerChoice.Custom) start.WorkingDirectory = Path.GetDirectoryName(player.Executable)!;
        if (player.Kind == PlayerChoice.Foobar2000 ||
            player.Kind == PlayerChoice.Custom && Supported(player.Executable)?.Kind == PlayerChoice.Foobar2000)
            start.ArgumentList.Add("/immediate");
        start.ArgumentList.Add(preparedPlaylist ?? address.AbsoluteUri);
        return start;
    }

    [DllImport("shlwapi.dll", EntryPoint = "AssocQueryStringW", CharSet = CharSet.Unicode)]
    private static extern int AssocQueryString(uint flags, uint query, string association, string? verb,
        StringBuilder output, ref uint characters);
}

internal static class FoobarHandoff
{
    private static readonly TimeSpan Retention = TimeSpan.FromMinutes(2);
    private const int MaxPending = 24;
    internal static string Folder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Program.Name, "FoobarHandoffs");

    internal static string Stage(string folder, IReadOnlyList<Station> stations)
    {
        if (Prune(folder, DateTime.UtcNow) >= MaxPending)
            throw new IOException("Too many playlists were sent recently. Try again in two minutes.");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "handoff-" + Guid.NewGuid().ToString("N") + ".m3u8");
        PlaylistFile.Write(path, stations, replace: false);
        return path;
    }

    internal static ProcessStartInfo Command(string executable, string playlistPath)
    {
        var launch = new ProcessStartInfo(executable) { UseShellExecute = false };
        launch.ArgumentList.Add("/add");
        launch.ArgumentList.Add(playlistPath);
        return launch;
    }

    internal static int Prune(string folder, DateTime now)
    {
        for (string? parent = Path.GetFullPath(folder); parent != null; parent = Path.GetDirectoryName(parent))
            if (Directory.Exists(parent) && (File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("The temporary playlist folder is redirected.");
        if (!Directory.Exists(folder)) return 0;
        int remaining = 0;
        foreach (var path in Directory.EnumerateFiles(folder, "handoff-*.m3u8").Take(MaxPending * 3))
        {
            var name = Path.GetFileNameWithoutExtension(path);
            if (name.Length != 40 || !Guid.TryParseExact(name[8..], "N", out _)) continue;
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) continue;
            // Foobar's command-line relay can exit before the existing instance reads the file.
            if (File.GetLastWriteTimeUtc(path) <= now - Retention)
            {
                try { File.Delete(path); continue; }
                catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            remaining++;
        }
        return remaining;
    }
}
