using System.Text.Json;

namespace StreamSift;

internal enum PlayerChoice { Automatic, Vlc, Mpv, Custom }
internal enum Appearance { System, Light, Dark }

internal sealed record Preferences(bool SearchSounds = true, string? PlaylistFolder = null,
    PlayerChoice MediaPlayer = PlayerChoice.Automatic, string? CustomPlayerPath = null,
    Appearance Theme = Appearance.System, bool ShowToolbar = true, bool CheckForUpdates = true, bool SilentUpdates = false,
    bool CloseToTray = false, bool BuiltInReceivers = false, int ReceiverVolume = 100, string ReceiverDevice = "",
    bool InternalAudio = false, bool ResumeAudio = false, string[]? PlayerHotkeys = null, int SkipBack = 15, int SkipForward = 30,
    string? RecordingFolder = null, string RecordingFormat = "WAV", int SkipSilenceDb = 0, bool AutoAdvance = false)
{
    private const string FileName = "Preferences.json";
    internal string ExportFolder => PlaylistFolder ?? LinuxPaths.DefaultPlaylistFolder;

    internal static Preferences Load(string directory)
    {
        try
        {
            var path = Path.Combine(directory, FileName);
            if (!File.Exists(path)) return new();
            using var file = File.OpenRead(path);
            if (file.Length > 16384) return new();
            var saved = JsonSerializer.Deserialize<Preferences>(file);
            return saved == null ? new() : saved with
            {
                ReceiverVolume = Math.Clamp(saved.ReceiverVolume, 0, 100),
                SkipSilenceDb = AudioRecording.SilenceLevels.Contains(saved.SkipSilenceDb) ? saved.SkipSilenceDb : 0,
                RecordingFormat = AudioRecording.Formats.Contains(saved.RecordingFormat) ? saved.RecordingFormat : "WAV",
                SkipBack = DesktopSession.SkipIntervals.Contains(saved.SkipBack) ? saved.SkipBack : 15,
                SkipForward = DesktopSession.SkipIntervals.Contains(saved.SkipForward) ? saved.SkipForward : 30,
                ReceiverDevice = saved.ReceiverDevice ?? "",
                PlaylistFolder = NormalizeFolder(saved.PlaylistFolder),
                MediaPlayer = Enum.IsDefined(saved.MediaPlayer) ? saved.MediaPlayer : PlayerChoice.Automatic,
                CustomPlayerPath = Players.CustomPath(saved.CustomPlayerPath),
                Theme = Enum.IsDefined(saved.Theme) ? saved.Theme : Appearance.System
            };
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new();
        }
    }

    internal static string? NormalizeFolder(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return null;
        folder = folder.Trim();
        if (folder.StartsWith("~/", StringComparison.Ordinal))
            folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), folder[2..]);
        if (!Path.IsPathFullyQualified(folder) || folder.Any(char.IsControl))
            throw new ArgumentException("Enter a full playlist folder path or choose Browse.");
        return Path.GetFullPath(folder);
    }

    internal void Save(string directory)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, FileName);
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
