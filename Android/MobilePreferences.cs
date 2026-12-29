using Android.Content;

namespace StreamSift.Mobile;

internal enum MobileAppearance { System, Light, Dark }

internal sealed class MobilePreferences(Context context)
{
    private const string SearchHistory = "SearchHistory";
    private const string UnderscoresKey = "ShowUnderscoresAsSpaces";
    private const string LandscapeVisualiserKey = "LandscapeVisualiser";
    private readonly ISharedPreferences data = context.GetSharedPreferences("stream_sift", FileCreationMode.Private)!;

    internal bool ShowPodcasts
    {
        get => data.GetBoolean("SearchesAndPodcastsPage", false);
        set => data.Edit()!.PutBoolean("SearchesAndPodcastsPage", value)!.Apply();
    }

    private const string SkipKey = "PlaybackSkipSeconds";
    private const string ForwardKey = "PlaybackSkipForwardSeconds";
    private const string BackwardKey = "PlaybackSkipBackwardSeconds";
    private const string PodcastRemoteSkipKey = "PodcastRemoteSkip";
    private const int DefaultSkipSeconds = 10;
    internal static int[] SkipIntervals { get; } = [5, 10, 15, 30, 60];

    internal bool LandscapeVisualiser
    {
        get => data.GetBoolean(LandscapeVisualiserKey, false);
        set => data.Edit()!.PutBoolean(LandscapeVisualiserKey, value)!.Apply();
    }

    internal MobileAppearance Appearance
    {
        get => (MobileAppearance)data.GetInt("Appearance", 0) switch
        {
            MobileAppearance.Light => MobileAppearance.Light,
            MobileAppearance.Dark => MobileAppearance.Dark,
            _ => MobileAppearance.System
        };
        set => data.Edit()!.PutInt("Appearance", (int)value)!.Apply();
    }

    internal bool Sounds
    {
        get => data.GetBoolean("SearchSounds", false);
        set => data.Edit()!.PutBoolean("SearchSounds", value)!.Apply();
    }

    internal bool Haptics
    {
        get => data.GetBoolean("SearchHaptics", false);
        set => data.Edit()!.PutBoolean("SearchHaptics", value)!.Apply();
    }

    internal bool ResumeOnLaunch
    {
        get => data.GetBoolean("ResumePlaybackOnLaunch", false);
        set => data.Edit()!.PutBoolean("ResumePlaybackOnLaunch", value)!.Apply();
    }

    internal bool CheckForUpdatesAtStartup
    {
        get => data.GetBoolean("CheckForUpdatesAtStartup", false);
        set => data.Edit()!.PutBoolean("CheckForUpdatesAtStartup", value)!.Apply();
    }

    internal bool BufferNext
    {
        get => data.GetBoolean("BufferNextItem", true);
        set => data.Edit()!.PutBoolean("BufferNextItem", value)!.Apply();
    }

    internal bool UnderscoresAsSpaces
    {
        get => data.GetBoolean(UnderscoresKey, false);
        set => data.Edit()!.PutBoolean(UnderscoresKey, value)!.Apply();
    }

    internal string DisplayName(string original) => UnderscoresAsSpaces ? original.Replace('_', ' ') : original;

    internal bool RepeatFile
    {
        get => data.GetBoolean("RepeatCurrentFile", false);
        set => data.Edit()!.PutBoolean("RepeatCurrentFile", value)!.Apply();
    }

    internal bool AutoAdvance
    {
        get => data.GetBoolean("AutoAdvanceFiles", false);
        set => data.Edit()!.PutBoolean("AutoAdvanceFiles", value)!.Apply();
    }

    internal float Volume
    {
        get => Math.Clamp(data.GetFloat("PlaybackVolume", 1), 0, 1);
        set => data.Edit()!.PutFloat("PlaybackVolume", Math.Clamp(value, 0, 1))!.Apply();
    }

    internal float Speed
    {
        get => PlaybackSpeed.Normalize(data.GetFloat("PlaybackSpeed", PlaybackSpeed.Normal));
        set => data.Edit()!.PutFloat("PlaybackSpeed", PlaybackSpeed.Normalize(value))!.Apply();
    }

    internal int SkipForwardSeconds
    {
        get => ReadSkipSeconds(ForwardKey);
        set => SaveSkipSeconds(ForwardKey, value);
    }

    internal int SkipBackwardSeconds
    {
        get => ReadSkipSeconds(BackwardKey);
        set => SaveSkipSeconds(BackwardKey, value);
    }

    internal bool PodcastRemoteSkip
    {
        get => data.GetBoolean(PodcastRemoteSkipKey, false);
        set => data.Edit()!.PutBoolean(PodcastRemoteSkipKey, value)!.Apply();
    }

    private int ReadSkipSeconds(string key)
    {
        int selected = data.GetInt(key, 0);
        if (SkipIntervals.Contains(selected)) return selected;
        int legacy = data.GetInt(SkipKey, DefaultSkipSeconds);
        return SkipIntervals.Contains(legacy) ? legacy : DefaultSkipSeconds;
    }

    private void SaveSkipSeconds(string key, int value)
    {
        if (SkipIntervals.Contains(value)) data.Edit()!.PutInt(key, value)!.Apply();
    }

    internal string[] History() => (data.GetString(SearchHistory, "") ?? "")
        .Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(value => Key(value) != null).Take(10).ToArray();

    internal void ClearHistory() => data.Edit()!.Remove(SearchHistory)!.Apply();

    internal void Remember(string input)
    {
        input = input.Trim();
        if (Key(input) == null) return;
        var entries = History().Where(value => Key(value) != Key(input)).Prepend(input).Take(10);
        data.Edit()!.PutString(SearchHistory, string.Join('\n', entries))!.Apply();
    }

    internal static bool CanRemember(string input) => !input.Contains('?') && Key(input.Trim()) != null;

    private static string? Key(string value)
    {
        if (MediaFolder.IsShareSearch(value)) return "folder:" + value;
        if (value.Length is 0 or > 1024 || value.Any(c => char.IsControl(c) || c is '?' or '#' or '\\')) return null;
        if (SearchSequence.CanSearchStation(value)) return "name:" + value.ToUpperInvariant();
        return PublicNetwork.TryInput(value, out var url)
            ? "url:" + url.AbsoluteUri : null;
    }
}
