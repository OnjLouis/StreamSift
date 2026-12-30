namespace StreamSift;

internal sealed partial class MainWindow
{
    internal static readonly (string Action, string Accel)[] Accelerators =
    [
        ("new-search", "<Control>n"), ("save-playlist", "<Control>s"), ("open-folder", "<Control><Shift>o"),
        ("open-recordings", "<Control><Shift>n"), ("quit", "<Control>q"),
        ("find", "<Control>Return"), ("find-browser", "<Control><Shift>Return"), ("find-directory", "<Control><Shift>d"),
        ("browse-folders", "<Control><Shift>b"), ("browse-genres", "<Control>g"), ("browse-fm", "<Control>m"), ("tune-fm", "<Control>t"),
        ("now-playing", "<Control>p"), ("external-player", "<Control>e"), ("play-pause", "<Control>space"),
        ("previous-audio", "<Control>Page_Up"), ("next-audio", "<Control>Page_Down"),
        ("record-receiver", "<Control>r"), ("stop-receiver", "<Control>period"),
        ("refresh", "F5"), ("random", "<Control><Shift>r"),
        ("go-results", "<Alt>r"), ("go-details", "<Alt>d"), ("go-status", "<Alt>s"),
        ("filter", "<Control>l"), ("find-in-results", "<Control>f"), ("find-next", "F3"), ("find-previous", "<Shift>F3"),
        ("show-favourites", "<Control>b"), ("toggle-favourite", "<Control>d"),
        ("import-favourites", "<Control><Shift>i"), ("export-favourites", "<Control><Shift>e"),
        ("go-playlists", "<Alt>p"),
        ("preferences", "<Control>comma"), ("help", "F1"), ("check-updates", "<Shift>F1"), ("github", "<Control>F1")
    ];

    private void CreateActions()
    {
        void Add(string name, Action run)
        {
            var action = Gio.SimpleAction.New(name, null);
            action.OnActivate += (_, _) => run();
            Window.AddAction(action);
            actions[name] = action;
        }
        Add("new-search", ResetSearch);
        Add("save-playlist", Export);
        Add("open-folder", OpenPlaylistFolder);
        Add("open-recordings", () => OpenStorageFolder(preferences.RecordingFolder ?? AudioRecording.DefaultFolder));
        Add("clear-history", ClearHistory);
        Add("quit", QuitApplication);
        Add("find", () => _ = FindAsync());
        Add("find-browser", () => _ = FindAsync(SearchMethod.Browser));
        Add("find-directory", () => _ = FindAsync(SearchMethod.Directory));
        Add("browse-folders", FocusFolder);
        Add("browse-genres", ShowGenres);
        Add("browse-fm", BrowseFM);
        Add("tune-fm", TunePlayingReceiver);
        Enable("tune-fm", false);
        Add("now-playing", TogglePlayer);
        Add("external-player", () => Play(SelectedStreams(), externalOnly: true));
        Add("play-pause", () => Transport(0));
        Add("previous-audio", () => Transport(-1));
        Add("next-audio", () => Transport(1));
        foreach (var item in GlobalCommands)
        {
            var command = Gio.SimpleAction.New(item.Name, null);
            command.OnActivate += (_, _) => RunTransport(item.Name);
            app.AddAction(command);
        }
        Add("record-receiver", () =>
        {
            if (fmRelay is DirectReceiver { IsPlaying: true } direct) SetStatus(direct.ToggleRecording(preferences.RecordingFolder, preferences.RecordingFormat, preferences.SkipSilenceDb));
        });
        Add("stop-receiver", () => { StopFM(); SetStatus("Playback stopped."); });
        Enable("record-receiver", false);
        Enable("stop-receiver", false);
        Add("refresh", RefreshResults);
        Add("choose-podcast", ChooseAnotherPodcast);
        Add("play", Preview);
        Add("random", PlayRandom);
        Add("open-browser", OpenInBrowser);
        Add("copy", Copy);
        Add("review", () => { if (CurrentLine is string line) ReviewLine(results, line); });
        Add("open-default", OpenInDefaultPlayer);
        Add("go-results", FocusResults);
        Add("go-details", () => (details.GetSelectedRow() ?? details.GetRowAtIndex(0))?.GrabFocus());
        Add("go-status", () => status.GrabFocus());
        Add("filter", ShowResultFilter);
        Add("find-in-results", () => ShowResultFind());
        Add("find-next", () => FindResult(false));
        Add("find-previous", () => FindResult(true));
        Add("show-favourites", SwitchFavourites);
        Add("toggle-favourite", ToggleFavourite);
        Add("import-favourites", () => _ = ImportFavourites());
        Add("export-favourites", ExportFavourites);
        Add("go-playlists", FocusFavouritePlaylists);
        Add("delete-favourite-playlist", DeleteFavouritePlaylist);
        Add("remove-selected-favourites", RemoveSelectedFavourites);
        Add("preferences", ShowPreferences);
        Add("toggle-toolbar", ToggleToolbar);
        Add("help", ShowHelp);
        Add("manual", OpenManual);
        Add("check-updates", () => _ = CheckForUpdatesAsync(manual: true));
        Add("version-history", () => OpenAddress(ReleasesUrl));
        Add("github", () => OpenAddress(ProjectUrl));
        Add("donate", () => OpenAddress("https://onj.me/donate"));
        Add("about", ShowAbout);
        Add("detail-enter", () => { if (SelectedDetail is { EnterAction: { } action } row && CanSearch) RunDetailAction(action, row); });
        Add("detail-browser", () => { if (SelectedDetail is { } row) RunDetailAction(DetailAction.OpenBrowser, row); });
        Add("detail-copy", () => { if (SelectedDetail is { } row) RunDetailAction(DetailAction.Copy, row); });
        Add("detail-review", () => { if (SelectedDetail is { } row) RunDetailAction(DetailAction.Review, row); });
        Add("detail-add-playlist", () => { if (SelectedDetail is { } row) RunDetailAction(DetailAction.AddPlaylist, row); });
        Add("detail-scan", () => { if (SelectedDetail is { } row && CanSearch) RunDetailAction(DetailAction.ScanServer, row); });
        foreach (var (action, accel) in Accelerators) app.SetAccelsForAction("win." + action, [accel]);
    }

    private void Enable(string name, bool enabled)
    {
        if (actions.TryGetValue(name, out var action) && action.GetEnabled() != enabled) action.SetEnabled(enabled);
    }

    internal bool IsEnabled(string name) => actions[name].GetEnabled();

    private (string Play, string Copy, string Favourite, string Switch, string Go, string Toolbar, string Refresh) MenuLabels(int count, bool tracks) => (
        tracks ? count == 1 ? "_Play track" : "_Play selected tracks" : "_" + PlayLabel,
        count > 1 ? "_Copy addresses" : "_Copy address",
        SelectedStreams() is [var one] && favourites.Contains(one, showingFavourites ? favouritePlaylist : null)
            ? "_Remove from Favourites" : "_Add to Favourites",
        showingFavourites ? "Return to _Search Results" : "_Show Favourites",
        showingFavourites ? "Go to Favou_rites" : "Go to _Results",
        preferences.ShowToolbar ? "_Hide Toolbar" : "_Show Toolbar",
        showingFavourites ? "R_efresh Favourites" : "R_efresh results");

    private void RefreshMenu(int count, bool tracks)
    {
        var labels = MenuLabels(count, tracks);
        string favouriteLabel = labels.Favourite.Replace("_", "", StringComparison.Ordinal);
        if (favouriteTool.GetLabel() != favouriteLabel) favouriteTool.SetLabel(favouriteLabel);
        var signature = labels.ToString();
        if (signature == menuSignature) return;
        menuSignature = signature;
        menubar?.SetMenuModel(BuildMenu());
    }

    private void BuildToolbar()
    {
        toolbar.MarginTop = 6;
        toolbar.MarginStart = toolbar.MarginEnd = 12;
        void AddTool(Gtk.Button button, string action, string hint)
        {
            button.Focusable = false;
            button.SetActionName("win." + action);
            button.SetTooltipText(hint);
            toolbar.Append(button);
        }
        AddTool(Gtk.Button.NewWithLabel("Play"), "play", "Enter. Play the selected result.");
        AddTool(Gtk.Button.NewWithLabel("Play Random"), "random", "Ctrl+Shift+R. Play one of the visible results.");
        AddTool(favouriteTool, "toggle-favourite", "Ctrl+D. Add or remove the selected favourite.");
        AddTool(Gtk.Button.NewWithLabel("Save Playlist"), "save-playlist", "Ctrl+S. Save a playlist.");
        toolbar.Visible = preferences.ShowToolbar;
    }

    private void ToggleToolbar() => SafeAction(() =>
    {
        var chosen = preferences with { ShowToolbar = !preferences.ShowToolbar };
        if (persist) chosen.Save(LinuxPaths.UserDirectory);
        preferences = chosen;
        toolbar.Visible = chosen.ShowToolbar;
        UpdateSelection();
    });

    private Gio.Menu BuildMenu()
    {
        var selection = SelectedStreams();
        var labels = MenuLabels(selection.Length, selection.Length > 0 && selection.All(row => row.IsTrack));
        menuSignature = labels.ToString();
        static Gio.Menu Section(params Gio.MenuItem[] items)
        {
            var section = Gio.Menu.New();
            foreach (var item in items) section.AppendItem(item);
            return section;
        }
        static Gio.Menu Submenu(params Gio.Menu[] sections)
        {
            var menu = Gio.Menu.New();
            foreach (var section in sections) menu.AppendSection(null, section);
            return menu;
        }
        var file = Submenu(
            Section(MenuItem("_New search", "new-search", null), MenuItem("_Save playlist...", "save-playlist", null),
                MenuItem("_Open playlist folder", "open-folder", null), MenuItem("Open _recordings folder", "open-recordings", null),
                MenuItem("Clear search _history", "clear-history", null)),
            Section(MenuItem("E_xit", "quit", null)));
        var search = Submenu(
            Section(MenuItem("_Find streams and files", "find", null), MenuItem("_Look up in radio directory", "find-directory", null),
                MenuItem("Browse _genres...", "browse-genres", null),
                MenuItem("Browse re_mote receivers...", "browse-fm", "<Control>m"), MenuItem("_Tune receiver...", "tune-fm", null),
                MenuItem("Find with _browser", "find-browser", null), MenuItem(labels.Refresh, "refresh", null),
                MenuItem("C_hoose another podcast...", "choose-podcast", null)),
            Section(MenuItem(labels.Play, "play", "Return"), MenuItem("Play Ra_ndom", "random", null),
                MenuItem("Open address in bro_wser", "open-browser", "<Alt>Return"), MenuItem(labels.Copy, "copy", "<Control>c"),
                MenuItem("Save and open in defa_ult player", "open-default", "<Shift>Return")),
            Section(MenuItem(labels.Go, "go-results", null), MenuItem("Go to _Details", "go-details", null),
                MenuItem("Go to _Status", "go-status", null), MenuItem("Filter and s_ort...", "filter", null),
                MenuItem("Find _in results...", "find-in-results", null), MenuItem("Find ne_xt", "find-next", null),
                MenuItem("Find pre_vious", "find-previous", null)));
        var favouritesMenu = Submenu(
            Section(MenuItem(labels.Switch, "show-favourites", null), MenuItem(labels.Favourite, "toggle-favourite", null),
                MenuItem("Remove _Selected Favourites...", "remove-selected-favourites", "Delete")),
            Section(MenuItem("_Import Favourites...", "import-favourites", null), MenuItem("_Export Favourites...", "export-favourites", null),
                MenuItem("Go to _Playlists", "go-playlists", null),
                MenuItem("_Delete Playlist...", "delete-favourite-playlist", null)));
        var options = Submenu(Section(MenuItem("_Preferences...", "preferences", null), MenuItem(labels.Toolbar, "toggle-toolbar", null)));
        var support = Submenu(Section(MenuItem("Context _help", "help", null), MenuItem("Open _manual", "manual", null),
            MenuItem("Check for _updates", "check-updates", null),
            MenuItem("_Version history", "version-history", null), MenuItem("_GitHub project", "github", null),
            MenuItem("_Donate", "donate", null), MenuItem("_About", "about", null)));
        var bar = Gio.Menu.New();
        bar.AppendSubmenu("_File", file);
        bar.AppendSubmenu("_Actions", search);
        bar.AppendSubmenu("_Playback", Submenu(Section(
            MenuItem("_Now Playing...", "now-playing", null), MenuItem("_Play or pause", "play-pause", null),
            MenuItem("Pre_vious", "previous-audio", null), MenuItem("Ne_xt", "next-audio", null),
            MenuItem("Send to _external player", "external-player", null),
            MenuItem("Start or stop _recording", "record-receiver", null),
            MenuItem("_Stop playback", "stop-receiver", null))));
        bar.AppendSubmenu("Favour_ites", favouritesMenu);
        bar.AppendSubmenu("_Options", options);
        bar.AppendSubmenu("_Help", support);
        return bar;
    }
}
