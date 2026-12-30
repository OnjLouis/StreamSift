using System.Text.Json;

namespace StreamSift;

internal sealed record Preferences(bool SearchSounds = true, bool CheckUpdatesAtStartup = true,
    string? PlaylistFolder = null, PlayerChoice MediaPlayer = PlayerChoice.Automatic,
    string? CustomPlayerPath = null, bool ShowToolbar = true, AppearanceMode Appearance = AppearanceMode.System, bool InstallUpdatesSilently = false,
    bool CloseToTray = false, bool BuiltInReceivers = false, int ReceiverVolume = 100, string ReceiverDevice = "",
    bool InternalAudio = false, bool ResumeAudio = false, string[]? PlayerHotkeys = null, int SkipBack = 15, int SkipForward = 30,
    string? RecordingFolder = null, string RecordingFormat = "WAV", int SkipSilenceDb = 0, bool AutoAdvance = false)
{
    internal static string UserDirectory => Path.Combine(AppContext.BaseDirectory, "User");
    internal static string DefaultPlaylistFolder => Path.Combine(UserDirectory, "Playlists");
    internal string ExportFolder => PlaylistFolder ?? DefaultPlaylistFolder;

    internal static Preferences Load(string directory)
    {
        var fallback = new Preferences(SearchSounds: !File.Exists(Path.Combine(directory, "SearchSounds.off")));
        try
        {
            var path = Path.Combine(directory, "Preferences.json");
            if (!File.Exists(path)) return fallback;
            using var file = File.OpenRead(path);
            if (file.Length > 16384) return fallback;
            var saved = JsonSerializer.Deserialize<Preferences>(file);
            return saved == null ? fallback : saved with
            {
                ReceiverVolume = Math.Clamp(saved.ReceiverVolume, 0, 100),
                SkipSilenceDb = AudioRecording.SilenceLevels.Contains(saved.SkipSilenceDb) ? saved.SkipSilenceDb : 0,
                RecordingFormat = AudioRecording.Formats.Contains(saved.RecordingFormat) ? saved.RecordingFormat : "WAV",
                SkipBack = DesktopSession.SkipIntervals.Contains(saved.SkipBack) ? saved.SkipBack : 15,
                SkipForward = DesktopSession.SkipIntervals.Contains(saved.SkipForward) ? saved.SkipForward : 30,
                ReceiverDevice = saved.ReceiverDevice ?? "",
                PlaylistFolder = NormalizeFolder(saved.PlaylistFolder),
                MediaPlayer = Enum.IsDefined(typeof(PlayerChoice), saved.MediaPlayer) ? saved.MediaPlayer : PlayerChoice.Automatic,
                CustomPlayerPath = StreamPreview.CustomPath(saved.CustomPlayerPath),
                Appearance = Enum.IsDefined(typeof(AppearanceMode), saved.Appearance) ? saved.Appearance : AppearanceMode.System
            };
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return fallback;
        }
    }

    internal static string? NormalizeFolder(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return null;
        folder = folder.Trim();
        if (!Path.IsPathFullyQualified(folder) || folder.Any(char.IsControl) ||
            folder.StartsWith(@"\\?\", StringComparison.Ordinal) || folder.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new ArgumentException("Enter a full playlist folder path or choose Browse.");
        return Path.GetFullPath(folder);
    }

    internal void Save(string directory)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "Preferences.json");
        var stage = Path.Combine(directory, ".preferences-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var output = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(output, this);
            File.Move(stage, path, overwrite: true);
        }
        finally { if (File.Exists(stage)) File.Delete(stage); }
    }
}
