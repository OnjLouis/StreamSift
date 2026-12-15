namespace StreamSift;

/// <summary>Local checks run by Build.sh. They never use the network, a player or the user's settings.</summary>
internal static class SelfTest
{
    private static int failures;

    private static void Check(bool ok, string message)
    {
        if (ok) return;
        failures++;
        Console.Error.WriteLine("FAIL: " + message);
    }

    internal static int Run()
    {
        var scratch = Directory.CreateTempSubdirectory("streamsift-selftest-");
        try
        {
            Logic(scratch.FullName);
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")) &&
                string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
                Console.WriteLine("No display: skipped window checks.");
            else Window();
        }
        finally { scratch.Delete(recursive: true); }
        Console.WriteLine(failures == 0 ? "Linux self-test passed." : $"Linux self-test: {failures} failed.");
        return failures == 0 ? 0 : 1;
    }

    private static void Logic(string scratch)
    {
        var page = new Uri("https://example.com/");
        var a = new Station("Theme", new Uri(page, "fallback"), "MP3", 192, page, false);
        var b = a with { Url = new Uri(page, "themestream") };
        Check(MainWindow.DisplayNames([a, b]) is ["Theme (example.com/fallback)", "Theme (example.com/themestream)"] &&
            MainWindow.DisplayNames([a]) is ["Theme"], "Duplicate names show their address.");
        Check(MainWindow.ResultLine(a, a.Name) == "Theme, MP3, 192 kbps" &&
            MainWindow.ResultLine(a with { Bitrate = null }, a.Name) == "Theme, MP3" &&
            MainWindow.ResultLine(a with { Listeners = 1 }, a.Name) == "Theme, MP3, 192 kbps, 1 listener" &&
            MainWindow.ResultLine(a with { ScanTitle = "Song" }, a.Name).EndsWith("Playing, Song", StringComparison.Ordinal),
            "Stream rows read name, format, bitrate, listeners and title.");
        var track = a with { IsTrack = true, Bitrate = null, DateModified = new DateTime(2019, 12, 5, 13, 38, 0), FileSizeLabel = "631 KiB" };
        Check(MainWindow.ResultLine(track, track.Name) == "Theme, Track, MP3" &&
            MainWindow.ResultLine(track, track.Name, fileColumns: true) == "Theme, MP3, Size 631 KiB, Date modified 5 December 2019, 13:38" &&
            MainWindow.ResultLine(a, a.Name, fileColumns: true) == "Theme, Live stream, MP3, 192 kbps",
            "File index rows read size and date.");

        // Player resolution and command lines.
        string? Which(string name) => name is "vlc" or "mpv" or "xdg-open" ? "/usr/bin/" + name : null;
        Check(Players.Resolve(PlayerChoice.Automatic, null, () => "vlc.desktop", Which) is { ShellPlaylist: true, Executable: "/usr/bin/xdg-open" },
            "Automatic uses the default playlist app.");
        Check(Players.Resolve(PlayerChoice.Automatic, null, () => null, Which) is { Kind: PlayerChoice.Vlc, ShellPlaylist: false },
            "Automatic falls back to VLC without a default app.");
        Check(Players.Resolve(PlayerChoice.Automatic, null, () => null, name => name == "mpv" ? "/usr/bin/mpv" : null) is { Kind: PlayerChoice.Mpv },
            "Automatic falls back to mpv.");
        Check(Players.Resolve(PlayerChoice.Mpv, null, () => null, _ => null) == null &&
            Players.Resolve(PlayerChoice.Custom, "/nonexistent/player", () => null, Which) == null, "Missing players are reported.");
        var mpv = Players.Command(new Player("/usr/bin/mpv", PlayerChoice.Mpv), a);
        Check(mpv.ArgumentList.SequenceEqual(["--player-operation-mode=pseudo-gui", "--", a.Url.AbsoluteUri]) && !mpv.UseShellExecute,
            "mpv receives the address after an option terminator.");
        var mpvList = Players.Command(new Player("/usr/bin/mpv", PlayerChoice.Mpv), a, "/tmp/list.m3u8");
        Check(mpvList.ArgumentList.SequenceEqual(["--player-operation-mode=pseudo-gui", "--playlist=/tmp/list.m3u8"]), "mpv opens playlists.");
        Check(Players.Command(new Player("/usr/bin/vlc", PlayerChoice.Vlc), a).ArgumentList.SequenceEqual([a.Url.AbsoluteUri]), "VLC receives the address.");
        bool needsList = false;
        try { Players.Command(new Player("/opt/player", PlayerChoice.Custom), a); }
        catch (InvalidDataException) { needsList = true; }
        Check(needsList, "Custom players need a prepared playlist.");
        Check(Players.CustomPath("relative/player") == null && Players.CustomPath("/opt/StreamSift") == null &&
            Players.CustomPath("/opt/player") == "/opt/player", "Custom player paths must be absolute and not StreamSift.");

        // Temporary playlists.
        var handoffs = Path.Combine(scratch, "handoffs");
        var staged = Handoff.Stage(handoffs, [a, b]);
        var text = File.ReadAllText(staged);
        Check(text.StartsWith("#EXTM3U", StringComparison.Ordinal) && text.Contains(b.Url.AbsoluteUri, StringComparison.Ordinal),
            "Handoff playlists list the streams.");
        Check((File.GetUnixFileMode(handoffs) & (UnixFileMode.GroupRead | UnixFileMode.OtherRead)) == 0, "The handoff folder is private.");
        using (var relay = new FmdxRelay(_ => throw new InvalidOperationException("No audio is needed in this check."), () => { }))
        {
            var fastPlay = new Player("/opt/FastPlay", PlayerChoice.Custom);
            bool rejectedUrl = false;
            try { Players.ReceiverCommand(fastPlay, relay); }
            catch (InvalidDataException) { rejectedUrl = true; }
            string receiverList = Handoff.Stage(scratch, [relay.PlaylistEntry]);
            Check(rejectedUrl && Players.ReceiverCommand(fastPlay, relay, receiverList).ArgumentList.SequenceEqual([receiverList]) &&
                File.ReadAllLines(receiverList).SequenceEqual(["#EXTM3U", "#EXTINF:-1,FM receiver", relay.Address.AbsoluteUri]),
                "FastPlay receives a one-entry playlist containing the receiver relay.");
            Check(Players.ReceiverCommand(new Player("/usr/bin/vlc", PlayerChoice.Vlc), relay).ArgumentList.SequenceEqual([relay.Address.AbsoluteUri]),
                "VLC still receives the receiver relay directly.");
        }
        File.WriteAllText(Path.Combine(handoffs, "handoff-other.m3u8"), "");
        Check(Handoff.Prune(handoffs, DateTime.UtcNow) == 1 && File.Exists(staged), "Recent handoffs are kept.");
        Check(Handoff.Prune(handoffs, DateTime.UtcNow.AddMinutes(3)) == 0 && !File.Exists(staged) &&
            File.Exists(Path.Combine(handoffs, "handoff-other.m3u8")), "Old handoffs are removed and other files are left alone.");

        // Preferences.
        var settings = Path.Combine(scratch, "settings");
        var preferred = new Preferences(SearchSounds: false, PlaylistFolder: "/srv/lists",
            MediaPlayer: PlayerChoice.Mpv, Theme: Appearance.Dark, ShowToolbar: false, CheckForUpdates: false, SilentUpdates: true);
        preferred.Save(settings);
        Check(Preferences.Load(settings) == preferred, "Preferences, appearance and update choices round-trip.");
        File.WriteAllText(Path.Combine(settings, "Preferences.json"), "{\"SearchSounds\":false}");
        Check(Preferences.Load(settings) is
            { SearchSounds: false, Theme: Appearance.System, ShowToolbar: true, CheckForUpdates: true, SilentUpdates: false },
            "Older settings retain prior choices and adopt new defaults.");
        File.WriteAllText(Path.Combine(settings, "Preferences.json"), "{\"MediaPlayer\":99,\"CustomPlayerPath\":\"player\"}");
        Check(Preferences.Load(settings) is { MediaPlayer: PlayerChoice.Automatic, CustomPlayerPath: null }, "Invalid preferences are reset.");
        File.WriteAllText(Path.Combine(settings, "Preferences.json"), "not json");
        Check(Preferences.Load(settings) == new Preferences(), "Unreadable preferences fall back to defaults.");
        Check(Preferences.NormalizeFolder("~/Lists") == Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Lists") &&
            Preferences.NormalizeFolder(" ") == null, "Playlist folders accept ~ and blank.");
        bool rejected = false;
        try { Preferences.NormalizeFolder("relative"); } catch (ArgumentException) { rejected = true; }
        Check(rejected, "Relative playlist folders are rejected.");
        Check(LinuxPaths.UserDirectory.EndsWith("/StreamSift", StringComparison.Ordinal) &&
            LinuxPaths.DefaultPlaylistFolder.EndsWith("/StreamSift", StringComparison.Ordinal), "User folders are named StreamSift.");

        // Keys.
        var rows = DetailRow.Rows(a, 1);
        var enter = (uint)Gdk.Constants.KEY_Return;
        Check(MainWindow.DetailActionFor(enter, 0, rows[0], true) == DetailAction.Search &&
            MainWindow.DetailActionFor(enter, 0, rows[0], false) == null &&
            MainWindow.DetailActionFor(enter, Gdk.ModifierType.AltMask, rows[0], true) == DetailAction.OpenBrowser &&
            MainWindow.DetailActionFor(enter, Gdk.ModifierType.ShiftMask, rows[0], true) == DetailAction.ScanServer &&
            MainWindow.DetailActionFor(enter, Gdk.ModifierType.ShiftMask, rows[2], true) == null &&
            MainWindow.DetailActionFor((uint)Gdk.Constants.KEY_c, Gdk.ModifierType.ControlMask, rows[2], true) == DetailAction.Copy &&
            MainWindow.DetailActionFor((uint)Gdk.Constants.KEY_F4, 0, rows[3], false) == DetailAction.Review,
            "Detail keys match the Windows and Mac apps.");
        var accels = MainWindow.Accelerators.Select(item => item.Accel).ToArray();
        Check(accels.Length == accels.Distinct().Count(), "Shortcuts are unique.");
        Check(MainWindow.Accelerators.Contains(("check-updates", "<Shift>F1")), "Shift+F1 checks for Linux updates.");
        Check(!accels.Contains("<Control>c") && !accels.Contains("Return") && !accels.Contains("<Control>a"),
            "Copy, Enter and Select All are left to the focused control.");
    }

    private static void Window()
    {
        Gtk.Module.Initialize();
        var app = Gtk.Application.New(Program.ApplicationId + ".SelfTest", Gio.ApplicationFlags.NonUnique);
        app.OnActivate += (_, _) =>
        {
            var window = new MainWindow(app, persistent: false, currentPreferences: new Preferences(SearchSounds: false));
            try
            {
                var problems = window.CheckControls();
                foreach (var message in problems) Check(false, message);
                if (problems.Count == 0) Console.WriteLine("Main window checks passed.");
            }
            catch (Exception error)
            {
                Check(false, "Window checks threw " + error);
            }
            finally { window.Window.Destroy(); app.Quit(); }
        };
        app.RunWithSynchronizationContext([]);
    }
}
