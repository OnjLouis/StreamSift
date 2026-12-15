using System.Diagnostics;

namespace StreamSift;

internal sealed record Player(string Executable, PlayerChoice Kind, bool ShellPlaylist = false)
{
    internal string Name => ShellPlaylist ? "your default playlist player" :
        Kind == PlayerChoice.Custom ? Path.GetFileName(Executable) : Players.DisplayName(Kind);
    internal bool NeedsPlaylist => ShellPlaylist || Kind == PlayerChoice.Custom;
    internal bool NeedsReceiverPlaylist => Kind == PlayerChoice.Custom &&
        Path.GetFileName(Executable).Equals("FastPlay", StringComparison.OrdinalIgnoreCase);
}

internal static class Players
{
    // Freedesktop types for .m3u8 and .m3u playlists.
    private static readonly string[] PlaylistTypes = ["application/vnd.apple.mpegurl", "audio/x-mpegurl", "audio/mpegurl"];

    internal static string DisplayName(PlayerChoice choice) => choice switch
    {
        PlayerChoice.Vlc => "VLC",
        PlayerChoice.Mpv => "mpv",
        PlayerChoice.Custom => "Custom",
        _ => "Automatic"
    };

    internal static string? CustomPath(string? path) =>
        path != null && Path.IsPathFullyQualified(path) && !path.Any(char.IsControl) &&
        !Path.GetFileName(path).Equals("StreamSift", StringComparison.Ordinal) ? path : null;

    internal static Player? Find(PlayerChoice choice, string? customPath = null) =>
        Resolve(choice, customPath, DefaultPlaylistApp, LinuxPaths.FindExecutable);

    internal static Player? Resolve(PlayerChoice choice, string? customPath, Func<string?> defaultApp, Func<string, string?> which)
    {
        switch (choice)
        {
            case PlayerChoice.Custom:
                return CustomPath(customPath) is string custom && LinuxPaths.IsExecutable(custom)
                    ? new Player(custom, PlayerChoice.Custom) : null;
            case PlayerChoice.Vlc:
                return which("vlc") is string vlc ? new Player(vlc, PlayerChoice.Vlc) : null;
            case PlayerChoice.Mpv:
                return which("mpv") is string mpv ? new Player(mpv, PlayerChoice.Mpv) : null;
        }
        if (defaultApp() != null && which("xdg-open") is string opener)
            return new Player(opener, PlayerChoice.Automatic, ShellPlaylist: true);
        if (which("vlc") is string fallbackVlc) return new Player(fallbackVlc, PlayerChoice.Vlc);
        if (which("mpv") is string fallbackMpv) return new Player(fallbackMpv, PlayerChoice.Mpv);
        return null;
    }

    /// <summary>The desktop entry that opens .m3u8 playlists, or null when none is set.</summary>
    private static string? DefaultPlaylistApp()
    {
        if (LinuxPaths.FindExecutable("xdg-mime") is not string mime) return null;
        foreach (var type in PlaylistTypes)
        {
            try
            {
                var query = new ProcessStartInfo(mime) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
                foreach (var arg in new[] { "query", "default", type }) query.ArgumentList.Add(arg);
                using var process = Process.Start(query);
                if (process == null) continue;
                var output = process.StandardOutput.ReadToEnd().Trim();
                if (!process.WaitForExit(3000)) { try { process.Kill(); } catch (InvalidOperationException) { } continue; }
                if (process.ExitCode == 0 && output.EndsWith(".desktop", StringComparison.Ordinal)) return output;
            }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or InvalidOperationException) { }
        }
        return null;
    }

    internal static ProcessStartInfo Command(Player player, Station station, string? preparedPlaylist = null)
    {
        if (!LocalMedia.TryPlaybackAddress(station, out var address))
            throw new InvalidDataException("The stream does not have a public HTTP or HTTPS address.");
        if ((player.NeedsPlaylist || preparedPlaylist != null) && (preparedPlaylist == null ||
            !Path.IsPathFullyQualified(preparedPlaylist) ||
            !Path.GetExtension(preparedPlaylist).Equals(".m3u8", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("A temporary playlist is required for this player.");
        var start = new ProcessStartInfo(player.Executable) { UseShellExecute = false };
        if (player.Kind == PlayerChoice.Custom) start.WorkingDirectory = Path.GetDirectoryName(player.Executable)!;
        if (player.Kind == PlayerChoice.Mpv)
        {
            // Show a player window for audio as well, as when mpv is opened from a desktop launcher.
            start.ArgumentList.Add("--player-operation-mode=pseudo-gui");
            if (preparedPlaylist != null) { start.ArgumentList.Add("--playlist=" + preparedPlaylist); return start; }
            start.ArgumentList.Add("--");
        }
        start.ArgumentList.Add(preparedPlaylist ?? address.AbsoluteUri);
        return start;
    }

    internal static ProcessStartInfo Open(string target)
    {
        var opener = LinuxPaths.FindExecutable("xdg-open") ??
            throw new IOException("xdg-open was not found. Install xdg-utils to open files and addresses.");
        var start = new ProcessStartInfo(opener) { UseShellExecute = false };
        start.ArgumentList.Add(target);
        return start;
    }

    internal static ProcessStartInfo ReceiverCommand(Player player, FmdxRelay relay, string? preparedPlaylist = null)
    {
        if (player.NeedsReceiverPlaylist) return Command(player, relay.PlaylistEntry, preparedPlaylist);
        var start = new ProcessStartInfo(player.Executable) { UseShellExecute = false };
        if (player.Kind == PlayerChoice.Custom) start.WorkingDirectory = Path.GetDirectoryName(player.Executable)!;
        if (player.Kind == PlayerChoice.Mpv)
        {
            start.ArgumentList.Add("--player-operation-mode=pseudo-gui");
            start.ArgumentList.Add("--");
        }
        start.ArgumentList.Add(relay.Address.AbsoluteUri);
        return start;
    }
}

internal static class Handoff
{
    private static readonly TimeSpan Retention = TimeSpan.FromMinutes(2);
    private const int MaxPending = 24;

    internal static string Stage(string folder, IReadOnlyList<Station> stations)
    {
        if (Prune(folder, DateTime.UtcNow) >= MaxPending)
            throw new IOException("Too many playlists were sent recently. Try again in two minutes.");
        LinuxPaths.CreatePrivateDirectory(folder);
        var path = Path.Combine(folder, "handoff-" + Guid.NewGuid().ToString("N") + ".m3u8");
        PlaylistFile.Write(path, stations, replace: false);
        return path;
    }

    internal static int Prune(string folder, DateTime now)
    {
        if (!Directory.Exists(folder)) return 0;
        if (new DirectoryInfo(folder).LinkTarget != null) throw new IOException("The temporary playlist folder is redirected.");
        int remaining = 0;
        foreach (var path in Directory.EnumerateFiles(folder, "handoff-*.m3u8").Take(MaxPending * 3))
        {
            var name = Path.GetFileNameWithoutExtension(path);
            if (name.Length != 40 || !Guid.TryParseExact(name[8..], "N", out _)) continue;
            if (new FileInfo(path).LinkTarget != null) continue;
            // A player launched through xdg-open may read the file some time after StreamSift starts it.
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
