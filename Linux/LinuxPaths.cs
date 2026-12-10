namespace StreamSift;

internal static class LinuxPaths
{
    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static string Xdg(string variable, string fallback)
    {
        var value = Environment.GetEnvironmentVariable(variable);
        return !string.IsNullOrEmpty(value) && Path.IsPathRooted(value) ? value : Path.Combine(Home, fallback);
    }

    /// <summary>Preferences, favourites, recent searches and saved results.</summary>
    internal static string UserDirectory => Path.Combine(Xdg("XDG_CONFIG_HOME", ".config"), "StreamSift");

    internal static string CacheDirectory => Path.Combine(Xdg("XDG_CACHE_HOME", ".cache"), "StreamSift");
    internal static string InstallDirectory => Path.Combine(Xdg("XDG_DATA_HOME", ".local/share"), "StreamSift");

    /// <summary>The StreamSift folder inside the XDG music folder, as on the Mac.</summary>
    internal static string DefaultPlaylistFolder
    {
        get
        {
            // .NET reads XDG_MUSIC_DIR from user-dirs.dirs.
            var music = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);
            if (string.IsNullOrEmpty(music) || music == Home) music = Path.Combine(Home, "Music");
            return Path.Combine(music, "StreamSift");
        }
    }

    /// <summary>Temporary playlists handed to a player. The runtime directory is private to the user.</summary>
    internal static string HandoffDirectory
    {
        get
        {
            var runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
            return !string.IsNullOrEmpty(runtime) && Path.IsPathRooted(runtime) && Directory.Exists(runtime)
                ? Path.Combine(runtime, "StreamSift-handoffs")
                : Path.Combine(CacheDirectory, "Handoffs");
        }
    }

    internal static void CreatePrivateDirectory(string path)
    {
        if (Directory.Exists(path)) return;
        Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    internal static bool HasExecutable(string name) => FindExecutable(name) != null;

    internal static string? FindExecutable(string name)
    {
        if (name.Contains('/')) return IsExecutable(name) ? name : null;
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!Path.IsPathRooted(folder)) continue;
            var candidate = Path.Combine(folder, name);
            if (IsExecutable(candidate)) return candidate;
        }
        return null;
    }

    internal static bool IsExecutable(string path)
    {
        try
        {
            return File.Exists(path) && (File.GetUnixFileMode(path) &
                (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }
}
