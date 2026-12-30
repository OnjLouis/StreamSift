using System.Diagnostics;

namespace StreamSift;

internal sealed partial class MainWindow
{
    internal const string PlayLabel = "Play result";
    internal const string BrowserLabel = "Open address in browser";
    internal const string ProjectUrl = "https://github.com/OnjLouis/StreamSift";
    internal const string ReleasesUrl = ProjectUrl + "/releases";
    private readonly Gtk.Application app;
    internal readonly Gtk.ApplicationWindow Window;
    private readonly HttpClient client = PublicNetwork.CreateClient(readStreamTitles: true);
    private readonly Gtk.ComboBoxText url = Gtk.ComboBoxText.NewWithEntry();
    private readonly Gtk.Entry urlEntry;
    private readonly Gtk.Button find = Gtk.Button.NewWithLabel("Find streams and files");
    private readonly Gtk.Button browseReceivers = Gtk.Button.NewWithLabel("Radio Receivers");
    private readonly Gtk.ListBox browseFolders = Gtk.ListBox.New();
    private readonly Gtk.ScrolledWindow folderPane = Gtk.ScrolledWindow.New();
    private readonly FolderTrail folderTrail = new();
    private IReadOnlyList<MediaFolder> folders = [];
    private readonly Gtk.Button browseGenres = Gtk.Button.NewWithLabel("Browse Genres");
    private readonly Gtk.Button cancel = Gtk.Button.NewWithLabel("Cancel");
    private readonly Gtk.ListBox results = Gtk.ListBox.New();
    private readonly Gtk.ListBox details = Gtk.ListBox.New();
    private readonly Gtk.Entry status = Gtk.Entry.New();
    private readonly Gtk.Button nowPlaying = Gtk.Button.NewWithMnemonic("_Now Playing…");
    private readonly Gtk.Button tuneReceiver = Gtk.Button.NewWithMnemonic("_Tune receiver...");
    private readonly Gtk.Label resultsLabel = Gtk.Label.NewWithMnemonic("_Results:");
    private readonly Gtk.Label detailsLabel = Gtk.Label.NewWithMnemonic("_Details:");
    private readonly Gtk.Label statusLabel = Gtk.Label.NewWithMnemonic("_Status:");
    private readonly Gtk.PopoverMenuBar menubar;
    private readonly Gtk.Box toolbar = Gtk.Box.New(Gtk.Orientation.Horizontal, 6);
    private readonly Gtk.Button favouriteTool = Gtk.Button.NewWithLabel("Add to Favourites");
    private readonly Dictionary<string, Gio.SimpleAction> actions = new();
    private readonly Dictionary<Gtk.Widget, string> help = new();
    private readonly SearchSounds sounds = new();
    private readonly List<Gtk.ListBoxRow> resultRows = new();
    private string[] resultLines = [];
    private DetailRow[] detailRows = [];
    private string menuSignature = "";
    private Preferences preferences;
    private string[] history;
    private readonly bool persist;
    private Station[] searchResults = [], visibleResults = [];
    private bool fileIndexResults;
    private ResultView resultView;
    private string resultQuery = "";
    private (string Input, SearchMethod Method)? lastSearch;
    private (string Query, IReadOnlyList<PodcastShow> Shows, PodcastShow Selected)? podcastBrowse;
    private CancellationTokenSource? scan;
    private readonly ReceiverVolumeSave receiverVolumeSave;
    private bool closing, waitForScanOnClose, closeAfterScan, dialogOpen;
    private uint handoffTimer;
    private bool rebuilding;

    internal MainWindow(Gtk.Application application, bool persistent = true, Preferences? currentPreferences = null)
    {
        app = application;
        persist = persistent;
        preferences = currentPreferences ?? Preferences.Load(LinuxPaths.UserDirectory);
        playback = new DesktopSession(persist ? LinuxPaths.UserDirectory : null);
        receiverVolumeSave = new(() => preferences.Save(LinuxPaths.UserDirectory),
            () => SetStatus("Volume changed, but the setting could not be saved."));
        history = persist ? SearchHistory.Load(LinuxPaths.UserDirectory) : [];
        favourites = new FavouriteStore(persist ? LinuxPaths.UserDirectory : null);
        sounds.Enabled = preferences.SearchSounds;

        Window = Gtk.ApplicationWindow.New(app);
        Window.SetTitle(Program.Name);
        Window.SetIconName(Program.IconName);
        Window.SetDefaultSize(760, 560);
        Window.SetSizeRequest(540, 400);

        CreateActions();
        menubar = Gtk.PopoverMenuBar.NewFromModel(BuildMenu());
        BuildToolbar();

        urlEntry = (Gtk.Entry)url.GetChild()!;
        urlEntry.MaxLength = 4096;
        urlEntry.Hexpand = true;
        url.Hexpand = true;
        var urlLabel = Gtk.Label.NewWithMnemonic("_Web address, station or podcast:");
        urlLabel.SetMnemonicWidget(urlEntry);
        urlEntry.OnActivate += (_, _) => _ = FindAsync();
        cancel.Sensitive = false;
        find.OnClicked += (_, _) => _ = FindAsync();
        browseReceivers.OnClicked += (_, _) => BrowseFM();
        browseGenres.OnClicked += (_, _) => ShowGenres();
        cancel.OnClicked += (_, _) => scan?.Cancel();
        nowPlaying.Visible = false;
        nowPlaying.OnClicked += (_, _) =>
        {
            if (playerWindow != null) playerWindow.Present(); else TogglePlayer();
        };
        tuneReceiver.Visible = false;
        tuneReceiver.Sensitive = false;
        tuneReceiver.OnClicked += (_, _) => TunePlayingReceiver();

        var entryRow = Gtk.Box.New(Gtk.Orientation.Horizontal, 8);
        entryRow.Append(urlLabel);
        entryRow.Append(url);
        var buttons = Gtk.Box.New(Gtk.Orientation.Horizontal, 8);
        buttons.Append(find);
        buttons.Append(browseReceivers);
        buttons.Append(browseGenres);
        browseFolders.SelectionMode = Gtk.SelectionMode.Browse;
        browseFolders.ActivateOnSingleClick = false;
        Accessibility.SetLabel(browseFolders, "Folders (Ctrl+Shift+B)");
        help[browseFolders] = "Ctrl+Shift+B. Enter opens a folder. Backspace goes up one level.";
        browseFolders.OnRowActivated += (_, args) => OpenFolder(args.Row.GetIndex());
        folderPane.SetChild(browseFolders);
        folderPane.Visible = false;
        buttons.Append(cancel);

        results.SelectionMode = Gtk.SelectionMode.Multiple;
        results.ActivateOnSingleClick = false;
        details.SelectionMode = Gtk.SelectionMode.Browse;
        details.ActivateOnSingleClick = false;
        resultsLabel.SetMnemonicWidget(results);
        detailsLabel.SetMnemonicWidget(details);
        statusLabel.SetMnemonicWidget(status);
        foreach (var label in new[] { resultsLabel, detailsLabel, statusLabel }) label.Xalign = 0;
        status.Editable = false;
        status.Hexpand = true;

        results.OnSelectedRowsChanged += (_, _) => { if (!rebuilding) UpdateSelection(); };
        results.OnRowActivated += (_, _) => Preview();
        details.OnRowActivated += (_, _) =>
        {
            if (CanSearch && SelectedDetail is { EnterAction: { } action } row) RunDetailAction(action, row);
        };
        AddKeys(results, ResultKey);
        AddKeys(details, DetailKey);
        AddRightClick(results, ShowResultMenu);
        AddRightClick(details, ShowDetailMenu);

        var layout = Gtk.Box.New(Gtk.Orientation.Vertical, 6);
        layout.MarginTop = layout.MarginBottom = layout.MarginStart = layout.MarginEnd = 12;
        layout.Append(entryRow);
        layout.Append(buttons);
        layout.Append(folderPane);
        var resultsPanel = Gtk.Box.New(Gtk.Orientation.Vertical, 6);
        resultsPanel.Hexpand = true;
        resultsPanel.Append(resultsLabel);
        resultsPanel.Append(Scrolled(results, 7));
        var resultPanes = Gtk.Box.New(Gtk.Orientation.Horizontal, 8);
        resultPanes.Append(BuildFavouritePlaylists());
        resultPanes.Append(resultsPanel);
        layout.Append(resultPanes);
        layout.Append(detailsLabel);
        layout.Append(Scrolled(details, 3));
        layout.Append(statusLabel);
        layout.Append(status);
        var playbackButtons = Gtk.Box.New(Gtk.Orientation.Horizontal, 8);
        playbackButtons.Append(tuneReceiver);
        playbackButtons.Append(nowPlaying);
        layout.Append(playbackButtons);
        var root = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
        root.Append(menubar);
        root.Append(toolbar);
        root.Append(layout);
        Window.SetChild(root);

        var windowKeys = Gtk.EventControllerKey.New();
        windowKeys.SetPropagationPhase(Gtk.PropagationPhase.Capture);
        windowKeys.OnKeyPressed += (_, args) =>
        {
            if (ReceiverKey(args.Keyval, args.State & Modifiers)) return true;
            if ((args.State & Modifiers) != 0) return false;
            if (args.Keyval == Gdk.Constants.KEY_BackSpace && folderPane.Visible && folders[0].Up &&
                (HasFocus(browseFolders) || HasFocus(results) || HasFocus(details)))
            {
                OpenFolder(0);
                return true;
            }
            return args.Keyval == Gdk.Constants.KEY_Escape && EscapeMainWindow();
        };
        Window.AddController(windowKeys);

        help[urlEntry] = "Enter a public website, stream, file or folder address, station name, genre, call sign or podcast title. Alt+Down Arrow opens recent successful searches. Select an entry and press Enter to search.";
        help[find] = "Ctrl+Enter. Search for streams, files or podcasts.";
        help[browseReceivers] = "Ctrl+M. Browse and play public radio receivers.";
        help[browseGenres] = "Ctrl+G. Find radio stations by genre.";
        help[cancel] = "Escape. Stop the search.";
        help[status] = "Alt+S. Read the latest search or playback result, including unavailable addresses and search limits.";
        help[nowPlaying] = "Ctrl+P. Open playback controls and read the current title.";
        help[tuneReceiver] = "Ctrl+T. Tune the playing receiver.";
        foreach (var (widget, hint) in help) widget.SetTooltipText(hint);

        Window.OnCloseRequest += (_, _) => OnCloseRequest();
        Window.OnNotify += (_, args) =>
        {
            if (args.Pspec.GetName() == "is-active") PresentPendingUpdate();
        };
        RefreshHistory();
        UpdateSelection();
        SetStatus("Ready.");
    }

    internal void Show()
    {
        Window.Present();
        if (persist && LastResults.Load(LinuxPaths.UserDirectory) is LastResults saved) ApplyLastResults(saved);
        else urlEntry.GrabFocus();
        CleanHandoffs();
        StartFavouriteSync();
        if (persist)
        {
            _ = DirectoryDiscovery.PrepareRadioBrowserAsync();
            _ = Task.Run(FrequencyDirectory.CheckForUpdates);
            RestorePlayer();
        }
    }

    private static Gtk.ScrolledWindow Scrolled(Gtk.Widget child, int weight)
    {
        var scroller = Gtk.ScrolledWindow.New();
        scroller.SetChild(child);
        scroller.Vexpand = true;
        scroller.SetSizeRequest(-1, weight * 22);
        scroller.HscrollbarPolicy = Gtk.PolicyType.Never;
        return scroller;
    }

    private const Gdk.ModifierType Modifiers = Gdk.ModifierType.ShiftMask | Gdk.ModifierType.ControlMask | Gdk.ModifierType.AltMask;

    private static void AddKeys(Gtk.Widget widget, Func<uint, Gdk.ModifierType, bool> handler)
    {
        var keys = Gtk.EventControllerKey.New();
        keys.SetPropagationPhase(Gtk.PropagationPhase.Capture);
        keys.OnKeyPressed += (_, args) => handler(args.Keyval, args.State & Modifiers);
        widget.AddController(keys);
    }

    private static void AddRightClick(Gtk.ListBox list, Action<Gtk.ListBoxRow?, double, double> show)
    {
        var click = Gtk.GestureClick.New();
        click.SetButton(3);
        click.OnPressed += (_, args) => show(list.GetRowAtY((int)args.Y), args.X, args.Y);
        list.AddController(click);
    }

    private bool OnCloseRequest()
    {
        if (!exitRequested && preferences.CloseToTray)
        {
            RememberLastResults();
            if (trayIcon?.IsAvailable == true) Window.SetVisible(false);
            else Window.Minimize();
            return true;
        }
        if (waitForScanOnClose && scan != null)
        {
            // Wait for a temporary browser to stop before leaving.
            closeAfterScan = true;
            scan.Cancel();
            return true;
        }
        closing = true;
        playerWindow?.Close();
        SavePlayback();
        mediaOpening?.Cancel();
        receiverVolumeSave.Flush();
        StopFM();
        DisposeTrayIcon();
        updateOperation?.Cancel();
        RememberLastResults();
        scan?.Cancel();
        if (handoffTimer != 0) GLib.Functions.SourceRemove(handoffTimer);
        if (favouriteSyncTimer != 0) GLib.Functions.SourceRemove(favouriteSyncTimer);
        sounds.Dispose();
        client.Dispose();
        return false;
    }

    // ---- Selection helpers ----

    private Station[] SelectedStreams()
    {
        var selected = new List<Station>();
        for (int i = 0; i < resultRows.Count && i < visibleResults.Length; i++)
            if (resultRows[i].IsSelected()) selected.Add(visibleResults[i]);
        return selected.ToArray();
    }

    private Station? Selected => SelectedStreams().FirstOrDefault();

    private int FocusedIndex
    {
        get
        {
            if (results.GetFocusChild() is Gtk.ListBoxRow row && row.GetIndex() is var index && index >= 0 && index < visibleResults.Length)
                return index;
            for (int i = 0; i < resultRows.Count; i++) if (resultRows[i].IsSelected()) return i;
            return -1;
        }
    }

    private Uri? FocusedResult => FocusedIndex is var index and >= 0 ? visibleResults[index].Url : null;

    private string? CurrentLine => FocusedIndex is var index and >= 0 ? resultLines[index] : null;

    private bool TracksSelected => SelectedStreams() is { Length: > 0 } rows && rows.All(row => row.IsTrack);

    private DetailRow? SelectedDetail =>
        details.GetSelectedRow() is { } row && row.GetIndex() is var i && i >= 0 && i < detailRows.Length ? detailRows[i] : null;

    private bool CanSearch => scan == null && !installingUpdate;

    private bool HasFocus(Gtk.Widget widget)
    {
        for (var focus = Window.GetFocus(); focus != null; focus = focus.GetParent())
            if (Equals(focus, widget)) return true;
        return false;
    }

    private void FocusRow(int index, bool select)
    {
        if (index < 0 || index >= resultRows.Count) return;
        var row = resultRows[index];
        if (select) results.SelectRow(row);
        row.GrabFocus();
    }

    private void FocusResults()
    {
        if (resultRows.Count == 0) return;
        int index = FocusedIndex;
        resultRows[index < 0 ? 0 : index].GrabFocus();
    }

    // ---- Results ----

    private void ApplyLastResults(LastResults saved)
    {
        lastSearch = (saved.Input, saved.Method);
        urlEntry.SetText(saved.Input);
        searchResults = saved.Stations;
        fileIndexResults = false;
        resultView = saved.View;
        RenderResults(preserveSelection: false, restoredSelection: saved.Selection);
        SetStatus($"Restored {visibleResults.Length} {(visibleResults.Length == 1 ? "stream" : "streams")} from a saved search. Press F5 to refresh.");
        FocusResults();
    }

    private void RememberLastResults()
    {
        if (!persist || searchResults.Length == 0 || lastSearch is not { } last) return;
        var selection = showingFavourites ? searchSelection : FocusedResult;
        try { LastResults.Capture(last.Input, last.Method, searchResults, resultView, selection)?.Save(LinuxPaths.UserDirectory); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    internal static string[] DisplayNames(IReadOnlyList<Station> stations)
    {
        var duplicates = stations.GroupBy(s => (s.Name, s.Format, s.Bitrate))
            .Where(g => g.Skip(1).Any()).Select(g => g.Key).ToHashSet();
        return stations.Select(s => duplicates.Contains((s.Name, s.Format, s.Bitrate))
            ? $"{s.Name} ({s.Url.IdnHost}{s.Url.AbsolutePath})" : s.Name).ToArray();
    }

    /// <summary>The full text of a result row, as read by a screen reader.</summary>
    internal static string ResultLine(Station station, string name, bool fileColumns = false, bool podcasts = false)
    {
        if (FavouritePlaylist.IsPlaylist(station)) return $"Playlist: {name}";
        if (!fileColumns)
            return name + (station.IsTrack ? ", Track, " : ", ") + station.Format +
                (station.Bitrate is int bitrate ? $", {bitrate} kbps" : "") +
                (station.Listeners is int count ? ", " + ResultView.ListenerLabel(count) : "") +
                (station.ScanTitle is string title ? ", Playing, " + title : "");
        if (!station.IsTrack)
            return name + ", Live stream, " + station.Format +
                (station.Bitrate is int rate ? $", {rate} kbps" : "") +
                (station.Listeners is int listeners ? ", " + ResultView.ListenerLabel(listeners) : "");
        var size = station.FileSizeLabel ?? "Not listed";
        if (podcasts)
            return $"{name}, {station.Format}, Size {size}, Duration {station.EpisodeDurationLabel ?? "Not listed"}, " +
                $"Date published {station.DatePublishedLabel ?? "Not listed"}";
        return $"{name}, {station.Format}, Size {size}, Date modified {station.DateModifiedLabel ?? "Not listed"}";
    }

    private static Gtk.ListBoxRow TextRow(string text) => Dialogs.TextRow(text);

    private void RenderResults(bool preserveSelection, Uri? restoredSelection = null)
    {
        bool fileColumns = FileColumns;
        var next = showingFavourites ? favouriteView.ApplyFavourites(ActiveResults, playback.IsPlayed) : resultView.Apply(ActiveResults, isPlayed: playback.IsPlayed);
        bool podcasts = fileColumns && ActiveResults.Length != 0 && ActiveResults.All(row => row.IsPodcastEpisode);
        var names = DisplayNames(next);
        for (int i = 0; i < names.Length; i++) if (playback.IsPlayed(next[i])) names[i] += ", Played";
        var lines = next.Select((station, i) => ResultLine(station, names[i], fileColumns, podcasts)).ToArray();
        if (!preserveSelection || !visibleResults.SequenceEqual(next) || !resultLines.SequenceEqual(lines))
        {
            HashSet<Uri> selected = preserveSelection ? SelectedStreams().Select(s => s.Url).ToHashSet() :
                restoredSelection != null ? [restoredSelection] : [];
            var focused = FocusedResult;
            bool hadFocus = HasFocus(results);
            rebuilding = true;
            try { RebuildRows(next, lines, selected, focused, hadFocus); }
            finally { rebuilding = false; }
        }
        UpdateSelection();
    }

    private void RebuildRows(Station[] next, string[] lines, HashSet<Uri> selected, Uri? focused, bool hadFocus)
    {
        results.RemoveAll();
        resultRows.Clear();
        visibleResults = next;
        resultLines = lines;
        foreach (var line in lines)
        {
            var row = TextRow(line);
            resultRows.Add(row);
            results.Append(row);
        }
        int focusIndex = -1;
        for (int i = 0; i < next.Length; i++)
        {
            if (!selected.Contains(next[i].Url)) continue;
            results.SelectRow(resultRows[i]);
            if (focusIndex < 0 || next[i].Url == focused) focusIndex = i;
        }
        if (next.Length != 0 && focusIndex < 0)
        {
            results.SelectRow(resultRows[0]);
            focusIndex = 0;
        }
        if (focusIndex < 0) return;
        // Keep the list cursor on the selected row so Tab and Alt+R land there.
        results.SetFocusChild(resultRows[focusIndex]);
        if (hadFocus) resultRows[focusIndex].GrabFocus();
    }

    private void SelectAllStreams()
    {
        results.SelectAll();
        var count = SelectedStreams().Length;
        SetStatus($"{count} {(TracksSelected ? "track" : "stream")}{(count == 1 ? "" : "s")} selected.");
    }

    private void ClearResults()
    {
        folders = [];
        searchResults = visibleResults = [];
        resultLines = [];
        podcastBrowse = null;
        fileIndexResults = false;
        resultView = default;
        resultQuery = "";
        rebuilding = true;
        try
        {
            results.RemoveAll();
            resultRows.Clear();
        }
        finally { rebuilding = false; }
        UpdateSelection();
    }

    private void ShowDetails(DetailRow[] next)
    {
        if (detailRows.SequenceEqual(next)) return;
        var previous = SelectedDetail?.Kind;
        bool hadFocus = HasFocus(details);
        detailRows = next;
        details.RemoveAll();
        foreach (var row in next) details.Append(TextRow(row.Preview));
        if (next.Length == 0) return;
        var index = Math.Max(0, Array.FindIndex(next, row => row.Kind == previous));
        if (details.GetRowAtIndex(index) is { } selected)
        {
            details.SelectRow(selected);
            details.SetFocusChild(selected);
            if (hadFocus) selected.GrabFocus();
        }
    }

    private void UpdateSelection()
    {
        var selection = SelectedStreams();
        var count = selection.Length;
        var selected = selection.FirstOrDefault();
        bool idle = CanSearch;
        resultsLabel.Sensitive = results.Sensitive = resultRows.Count != 0;
        detailsLabel.Sensitive = details.Sensitive = selected != null;
        Enable("go-results", resultRows.Count != 0);
        Enable("go-details", selected != null);
        Enable("refresh", idle && (showingFavourites ? favourites.SharedFolder != null : lastSearch.HasValue));
        Enable("choose-podcast", !showingFavourites && idle && podcastBrowse != null);
        Enable("filter", idle && ActiveResults.Length != 0);
        Enable("find-in-results", idle && visibleResults.Length != 0);
        Enable("find-next", idle && visibleResults.Length != 0);
        Enable("find-previous", idle && visibleResults.Length != 0);
        Enable("copy", selected != null);
        Enable("save-playlist", selected != null);
        Enable("open-default", selected != null);
        Enable("review", selected != null);
        bool tracks = count > 0 && selection.All(row => row.IsTrack);
        Enable("open-browser", count == 1);
        Enable("play", count == 1 || tracks);
        Enable("new-search", idle);
        Enable("find", idle);
        Enable("find-directory", idle);
        Enable("browse-genres", idle);
        Enable("browse-fm", idle);
        browseGenres.Sensitive = idle;
        folderPane.Visible = !showingFavourites && folders.Count != 0;
        browseFolders.Sensitive = idle;
        Enable("browse-folders", idle && folderPane.Visible);
        Enable("find-browser", idle);
        Enable("clear-history", idle && history.Length != 0);
        ShowDetails(DetailRow.Rows(selected, count));
        UpdateFavouritesCommands(count == 1 ? selected : null);
        RefreshMenu(count, tracks);
    }

    private void ShowResultFilter() => _ = Modal(async () =>
    {
        var source = ActiveResults;
        if (source.Length == 0) return;
        if (await Dialogs.FilterAsync(Window, source, ActiveView) is not ResultView view) { FocusResults(); return; }
        if (showingFavourites) favouriteView = view;
        else resultView = view;
        RenderResults(preserveSelection: true);
        var kind = showingFavourites ? "favourites" : source[0].IsTrack ? "tracks" : "streams";
        SetStatus($"Showing {visibleResults.Length} of {source.Length} {kind}.");
        FocusResults();
    });

    private void ShowResultFind(bool backwards = false) => _ = Modal(async () =>
    {
        if (visibleResults.Length == 0) return;
        if (await Dialogs.FindAsync(Window, resultQuery) is not string query) { FocusResults(); return; }
        resultQuery = query;
        FindResult(backwards, fromStart: true);
    });

    private void FindResult(bool backwards, bool fromStart = false)
    {
        if (visibleResults.Length == 0) return;
        if (resultQuery.Length == 0) { ShowResultFind(backwards); return; }
        int anchor = fromStart ? -1 : FocusedIndex;
        int index = ResultView.Find(visibleResults, anchor, resultQuery, backwards);
        if (index < 0) { SetStatus("No match in the visible results."); return; }
        var selection = SelectedStreams();
        if (selection.Length != 1 || !resultRows[index].IsSelected()) results.UnselectAll();
        FocusRow(index, select: true);
        if (index == anchor) SetStatus("Only one match in the visible results.");
    }

    // ---- Search ----

    private static string StartingSearch(SearchMethod method) => method switch
    {
        SearchMethod.Browser => "Searching with a temporary browser...",
        SearchMethod.Directory => "Checking public radio directories...",
        _ => "Checking the address..."
    };

    private void RefreshResults()
    {
        if (showingFavourites && favourites.SharedFolder != null)
            _ = SyncSharedFavourites(Window, FavouriteSyncFeedback.Refresh);
        else if (!showingFavourites && lastSearch is { } request)
            _ = FindAsync(request.Method, request.Input, selectedPodcast: podcastBrowse?.Selected);
    }

    private void ShowFolders()
    {
        browseFolders.RemoveAll();
        folderPane.SetSizeRequest(-1, 32 * Math.Min(folders.Count, 4));
        foreach (var folder in folders)
        {
            var row = Gtk.Box.New(Gtk.Orientation.Horizontal, 6);
            row.Append(Gtk.Image.NewFromIconName(folder.Up ? "go-up-symbolic" : "folder-symbolic"));
            row.Append(Gtk.Label.New(folder.Name));
            Accessibility.SetLabel(row, folder.ToString());
            browseFolders.Append(row);
        }
        if (browseFolders.GetRowAtIndex(folderTrail.Selection(folders)) is { } selected)
            browseFolders.SelectRow(selected);
    }

    private void FocusFolder() => browseFolders.GetSelectedRow()?.GrabFocus();

    private void OpenFolder(int index)
    {
        if (!folderPane.Visible || !browseFolders.Sensitive || (uint)index >= folders.Count) return;
        var folder = folders[index];
        _ = FindAsync(newInput: folder.Url.AbsoluteUri, navigation: folder);
    }

    private void ShowGenres() => _ = ShowGenresAsync();

    private async Task ShowGenresAsync()
    {
        (string? Genre, bool BrowseReceivers)? choice = null;
        await Modal(async () =>
        {
            if (!CanSearch || closing) return;
            var focused = Window.GetFocus();
            choice = await Dialogs.BrowseGenresAsync(Window, OpenManual);
            if (choice != null) browseGenres.GrabFocus();
            else focused?.GrabFocus();
        });
        if (choice is { BrowseReceivers: true }) BrowseFM();
        else if (choice?.Genre is { } genre) _ = FindAsync(SearchMethod.Directory, newInput: genre);
    }

    private async Task<PodcastShow?> PickPodcast(IReadOnlyList<PodcastShow> shows, PodcastShow? current)
    {
        dialogOpen = true;
        try { return await Dialogs.PodcastAsync(Window, shows, current); }
        finally { dialogOpen = false; }
    }

    private void ChooseAnotherPodcast() => _ = Modal(async () =>
    {
        if (showingFavourites || scan != null || podcastBrowse is not { } browse) return;
        if (await Dialogs.PodcastAsync(Window, browse.Shows, browse.Selected) is { } choice && choice != browse.Selected)
            _ = FindAsync(newInput: browse.Query, selectedPodcast: choice);
        else FocusResults();
    });

    private async Task FindAsync(SearchMethod mode = SearchMethod.Passive, string? refreshInput = null, string? newInput = null,
        PodcastShow? selectedPodcast = null, MediaFolder? navigation = null)
    {
        if (!CanSearch || closing) return;
        bool refreshing = refreshInput != null;
        bool keepResults = refreshing || selectedPodcast != null;
        var searchText = refreshInput ?? newInput ?? urlEntry.GetText();
        if (selectedPodcast == null && PublicNetwork.TryInput(searchText, out var fmAddress) &&
            (fmAddress.IdnHost is "fmdx.org" or "www.fmdx.org" or "servers.fmdx.org" &&
             fmAddress.AbsolutePath == "/" && fmAddress.Query.Length == 0 ||
             fmAddress.IdnHost is "kiwisdr.com" or "www.kiwisdr.com" or "rx.kiwisdr.com"))
        {
            BrowseFM();
            return;
        }
        var requestedMethod = mode;
        bool nameInput = SearchSequence.CanSearchStation(searchText);
        bool hasAddress = (PublicNetwork.TryInput(searchText, out _) || mode == SearchMethod.Passive &&
            LocalMedia.TryInput(searchText, out _)) && !nameInput;
        bool stationSearch = nameInput && mode != SearchMethod.Browser;
        if (!hasAddress && !stationSearch)
        {
            SetStatus(mode == SearchMethod.Browser ? "Enter a public HTTP or HTTPS address." :
                "Enter a public HTTP or HTTPS address, station name, call sign or podcast title.");
            status.GrabFocus();
            return;
        }
        if (stationSearch) mode = SearchMethod.Directory;
        var fallback = selectedPodcast == null && mode == SearchMethod.Passive;
        if (mode == SearchMethod.Browser && !BrowserDiscovery.IsAvailable)
        {
            SetStatus("Find with browser requires Chrome, Chromium or Microsoft Edge.");
            status.GrabFocus();
            return;
        }
        if (showingFavourites) SwitchFavourites();
        RememberLastResults();
        var operation = new CancellationTokenSource();
        scan = operation;
        waitForScanOnClose = fallback || mode != SearchMethod.Passive;
        bool focusCancel = HasFocus(url) || HasFocus(find) || HasFocus(browseReceivers) || HasFocus(browseGenres) || HasFocus(results) || HasFocus(details);
        cancel.Sensitive = true;
        if (focusCancel) cancel.GrabFocus();
        if (refreshing || newInput != null) urlEntry.SetText(searchText);
        if (!keepResults) ClearResults();
        lastSearch = (searchText, requestedMethod);
        url.Sensitive = find.Sensitive = browseReceivers.Sensitive = false;
        UpdateSelection();
        SetStatus(refreshing ? "Refreshing results..." : selectedPodcast != null
            ? $"Reading episodes for {selectedPodcast.Title}..." : stationSearch && requestedMethod == SearchMethod.Passive
                ? "Finding radio or podcasts..." : StartingSearch(mode));
        sounds.SearchStarted(operation.Token);
        IProgress<SearchMethod> progress = new Progress<SearchMethod>(method =>
        {
            if (scan == operation && !operation.IsCancellationRequested)
                SetStatus("Trying another method. " + StartingSearch(method));
        });
        var focusResults = keepResults && visibleResults.Length != 0;
        bool acceptingResults = true;
        IProgress<Station>? preview = keepResults ? null : new Progress<Station>(station =>
        {
            if (!acceptingResults || closing || scan != operation || operation.IsCancellationRequested ||
                showingFavourites || HasFocus(results) || HasFocus(details) || searchResults.Any(row => row.Url == station.Url)) return;
            bool firstResult = searchResults.Length == 0;
            searchResults = [.. searchResults, station];
            if (firstResult) resultView = ResultView.ForSearch(false);
            RenderResults(preserveSelection: true);
            focusResults = visibleResults.Length > 0;
            if (firstResult) SetStatus("Results are ready. Still searching...");
        });
        Action<Station>? verified = preview == null ? null : preview.Report;
        bool focusSearch = false;
        var historyNotSaved = false;
        try
        {
            var sequence = new SearchSequence(client);
            var recentSearches = requestedMethod == SearchMethod.Passive ? history : null;
            if (navigation != null) folderTrail.Open(navigation);
            var cached = folderTrail.Begin(navigation != null, refreshing);
            var run = cached != null ? new SearchRun(cached, SearchMethod.Passive, 0, 0) : selectedPodcast != null
                ? new SearchRun(await Task.Run(() => sequence.FindPodcastEpisodesAsync(selectedPodcast.Feed, operation.Token)),
                    SearchMethod.Podcast, 1, 0)
                : await Task.Run(() => stationSearch ? sequence.FindStationAsync(searchText, operation.Token, recentSearches,
                        includePodcasts: requestedMethod == SearchMethod.Passive, listPodcastShows: true, verified: verified) :
                    sequence.FindAsync(searchText, mode, fallback, operation.Token,
                    (method, number) => { if (number > 1) progress.Report(method); }, verified));
            acceptingResults = false;
            if (closing) return;
            operation.Token.ThrowIfCancellationRequested();
            var found = run.Result;
            if (found.PodcastShows.Count != 0)
            {
                sounds.SearchStopped();
                SetStatus($"{found.PodcastShows.Count} podcasts found.");
                selectedPodcast = await PickPodcast(found.PodcastShows, null);
                if (closing) return;
                if (selectedPodcast == null)
                {
                    focusSearch = true;
                    SetStatus("Podcast selection cancelled.");
                    return;
                }
                podcastBrowse = (searchText, found.PodcastShows, selectedPodcast);
                operation.Token.ThrowIfCancellationRequested();
                SetStatus($"Reading episodes for {selectedPodcast.Title}...");
                sounds.SearchStarted(operation.Token);
                var podcast = selectedPodcast;
                var episodes = await Task.Run(() => sequence.FindPodcastEpisodesAsync(podcast.Feed, operation.Token));
                operation.Token.ThrowIfCancellationRequested();
                found = episodes with
                {
                    Requests = found.Requests + episodes.Requests,
                    Unreachable = found.Unreachable + episodes.Unreachable,
                    LimitReached = found.LimitReached || episodes.LimitReached
                };
            }
            if (selectedPodcast != null && found.Stations.Count == 0 && focusResults)
            {
                SetStatus((found.ListingNotice ?? "No playable episodes found.") + " Previous results kept.");
                sounds.SearchCompleted(0);
                return;
            }
            if (selectedPodcast != null && podcastBrowse is { } browse)
                podcastBrowse = (browse.Query, browse.Shows, selectedPodcast);
            var recent = navigation != null || refreshing ? history : SearchHistory.Remember(history, searchText,
                found.Folders.Any(folder => !folder.Up) ? 1 : found.EntryWasWebsite ? found.Stations.Count : found.Stations.Count(s => !s.IsVideo && !s.IsTrack));
            if (!ReferenceEquals(recent, history))
            {
                history = recent;
                if (persist)
                {
                    try { SearchHistory.Save(LinuxPaths.UserDirectory, history); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { historyNotSaved = true; }
                }
                RefreshHistory();
            }
            folders = folderTrail.Remember(found);
            ShowFolders();
            searchResults = found.Stations.ToArray();
            bool sameResultType = fileIndexResults == found.EntryWasFileIndex;
            fileIndexResults = found.EntryWasFileIndex;
            var previousFormat = resultView.Format;
            resultView = refreshing && sameResultType ? resultView.RetainAvailable(searchResults, fileIndexResults)
                : ResultView.ForSearch(fileIndexResults, found.PreferListedOrder);
            RenderResults(preserveSelection: refreshing || focusResults);
            RememberLastResults();
            focusResults = visibleResults.Length != 0;
            var sourceLabel = found.Stations.Count == 0 && run.Attempts > 1 ? "Automatic search: " : run.Method switch
            {
                SearchMethod.Browser => "Browser-assisted search: ",
                SearchMethod.Directory => "Radio directory: ",
                SearchMethod.Podcast => selectedPodcast == null ? "Podcast Index: " : selectedPodcast.Title + ". ",
                _ => ""
            };
            var summary = found.Stations switch
            {
                [] when folders.Count == 1 && folders[0].Up => found.ListingNotice ?? "No playable files. Up one level returns to the parent folder.",
                [] when folders.Count > 0 => MediaFolder.Caption(folders) + ".",
                [] when found.EntryWasFileIndex => found.ListingNotice ?? "No supported audio files listed.",
                [] => found.ListingNotice ?? "No playable streams or files found.",
                [{ IsPodcastEpisode: true }] => "1 episode listed.",
                [{ IsTrack: true }] => found.EntryWasFileIndex ? "1 track listed." : "1 track found.",
                [{ IsVideo: true }] => "1 video found.",
                [_] => "1 stream found.",
                _ when found.Stations.All(s => s.IsPodcastEpisode) => $"{found.Stations.Count} episodes listed.",
                _ when found.EntryWasFileIndex => $"{found.Stations.Count} tracks listed.",
                _ when found.Stations.All(s => s.IsTrack) => $"{found.Stations.Count} tracks found.",
                _ when found.Stations.Any(s => s.IsVideo || s.IsTrack) => $"{found.Stations.Count} results found.",
                _ => $"{found.Stations.Count} streams found."
            };
            SetStatus((refreshing ? "Refresh finished. " : "") + sourceLabel + summary +
                (cached == null ? $" Checked {found.Requests} {(found.Requests == 1 ? "address" : "addresses")}." : " Returned to folder.") +
                (found.Unreachable > 0 ? $" {found.Unreachable} unavailable." : "") +
                (found.LimitReached ? " " + (found.ListingNotice ?? "Search limit reached.") : "") +
                (run.Attempts > 1 ? $" Tried {run.Attempts} methods." : "") +
                (run.FailedMethods > 0 ? $" Methods that could not finish: {run.FailedMethods}." : "") +
                (refreshing && resultView.Format != null ? $" Showing {visibleResults.Length} {resultView.Format} results." : "") +
                (refreshing && previousFormat != null && resultView.Format == null && found.Stations.Count != 0
                    ? $" {previousFormat} is no longer available. Showing all formats." : "") +
                (historyNotSaved ? " Recent searches could not be saved." : ""));
            sounds.SearchCompleted(found.Stations.Count + folders.Count);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            if (!closing) SetStatus(focusResults ? (refreshing ? "Refresh cancelled. Previous results kept." : "Search cancelled. Previous results kept.") : "Search cancelled.");
        }
        catch (Exception e) when (e is OperationCanceledException or HttpRequestException or IOException or InvalidOperationException or
            System.ComponentModel.Win32Exception or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            if (!closing)
            {
                SetStatus(focusResults ? (refreshing ? "Refresh could not finish. Previous results kept." : "Search could not finish. Previous results kept.") :
                    selectedPodcast != null ? "Could not read episodes for " + selectedPodcast.Title + "." : mode switch
                    {
                        SearchMethod.Browser => "Browser-assisted search could not finish.",
                        SearchMethod.Directory => "Radio directory lookup could not finish.",
                        _ => "Search could not finish. Check the address or try again."
                    });
                if (!operation.IsCancellationRequested) sounds.SearchCompleted(0);
            }
        }
        finally
        {
            acceptingResults = false;
            sounds.SearchStopped();
            scan = null;
            waitForScanOnClose = false;
            operation.Dispose();
            if (closeAfterScan) Window.Close();
            else if (!closing)
            {
                // Return focus from the search controls; leave it alone if the user moved elsewhere.
                var focus = HasFocus(url) || HasFocus(cancel) || HasFocus(find) || HasFocus(browseReceivers) || HasFocus(browseGenres) || Window.GetFocus() == null;
                url.Sensitive = find.Sensitive = browseReceivers.Sensitive = true;
                cancel.Sensitive = false;
                UpdateSelection();
                if (focus || focusSearch)
                {
                    if (focusSearch) urlEntry.GrabFocus();
                    else if (folderPane.Visible && (!focusResults || folderTrail.ReturnTo != null)) FocusFolder();
                    else if (focusResults) FocusResults();
                    else status.GrabFocus();
                }
                PresentPendingUpdate();
            }
        }
    }

    private void RefreshHistory()
    {
        var input = urlEntry.GetText();
        url.RemoveAll();
        foreach (var entry in history) url.AppendText(entry);
        urlEntry.SetText(input);
        Enable("clear-history", scan == null && history.Length != 0);
    }

    private void ClearHistory() => SafeAction(() =>
    {
        if (persist) SearchHistory.Save(LinuxPaths.UserDirectory, []);
        history = [];
        RefreshHistory();
        SetStatus("Search history cleared.");
    });

    private void ResetSearch()
    {
        if (scan != null) return;
        if (persist)
        {
            try { LastResults.Clear(LinuxPaths.UserDirectory); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                SetStatus("The saved results could not be cleared. Try New Search again.");
                status.GrabFocus();
                return;
            }
        }
        if (showingFavourites) SwitchFavourites();
        lastSearch = null;
        urlEntry.SetText("");
        urlEntry.GrabFocus();
        ClearResults();
        SetStatus("Ready.");
    }

    private bool EscapeMainWindow()
    {
        if (scan != null) { scan.Cancel(); return true; }
        if (dialogOpen) return false;
        if (showingFavourites) { SwitchFavourites(); return true; }
        if (podcastBrowse == null || !(HasFocus(results) || HasFocus(details))) return false;
        ChooseAnotherPodcast();
        return true;
    }

    // ---- Status ----

    internal string StatusText => status.GetText();

    private void SetStatus(string message)
    {
        if (status.GetText() == message) return;
        status.SetText(message);
        // Read the new status without moving focus.
        if (!Window.IsActive || HasFocus(status)) return;
        try { status.Announce(message, Gtk.AccessibleAnnouncementPriority.Medium); }
        catch (EntryPointNotFoundException) { } // GTK before 4.14 cannot announce.
    }

    // ---- Detail commands ----

    private void RunDetailAction(DetailAction action, DetailRow row)
    {
        switch (action)
        {
            case DetailAction.AddPlaylist when row.SourcePlaylist is { } playlist:
                SafeAction(() =>
                {
                    if (syncingFavourites) { SetStatus("Favourites are syncing. Try again in a moment."); return; }
                    if (favourites.Contains(playlist)) { SetStatus("This playlist is already in Favourites."); return; }
                    if (favourites.Merge([playlist]) == 0) { SetStatus("Favourites is full."); return; }
                    RefreshFavourites();
                    SetStatus($"Added {playlist.Name} to Favourites as a playlist.");
                });
                break;
            case DetailAction.Search when row.Address is Uri address:
                _ = FindAsync(newInput: address.AbsoluteUri);
                break;
            case DetailAction.ScanServer when row.Server is Uri server:
                _ = FindAsync(newInput: server.AbsoluteUri);
                break;
            case DetailAction.SavePlaylist when row.PlaylistStation is Station station:
                Export([station]);
                break;
            case DetailAction.OpenBrowser when row.Address is Uri address:
                OpenAddressInBrowser(address);
                break;
            case DetailAction.Copy:
                Window.GetClipboard().SetText(row.Value);
                SetStatus(row.Label + " copied.");
                break;
            case DetailAction.Review:
                ReviewLine(details, row.Text, wrap: row.Kind == DetailKind.Comment);
                break;
        }
    }

    internal static DetailAction? DetailActionFor(uint key, Gdk.ModifierType modifiers, DetailRow row, bool canSearch)
    {
        bool enter = key is Gdk.Constants.KEY_Return or Gdk.Constants.KEY_KP_Enter;
        if (enter && modifiers == 0 && canSearch) return row.EnterAction;
        if (enter && modifiers == Gdk.ModifierType.ShiftMask && canSearch && row.Kind == DetailKind.StreamAddress && row.Server != null)
            return DetailAction.ScanServer;
        if (enter && modifiers == (Gdk.ModifierType.AltMask | Gdk.ModifierType.ShiftMask) && row.SourcePlaylist != null)
            return DetailAction.AddPlaylist;
        if (enter && modifiers == Gdk.ModifierType.AltMask && row.Address != null) return DetailAction.OpenBrowser;
        if (key is Gdk.Constants.KEY_c or Gdk.Constants.KEY_C && modifiers == Gdk.ModifierType.ControlMask) return DetailAction.Copy;
        if (key == Gdk.Constants.KEY_F4 && modifiers == 0) return DetailAction.Review;
        return null;
    }

    private static bool OpensMenu(uint key, Gdk.ModifierType modifiers) =>
        key == Gdk.Constants.KEY_Menu && modifiers == 0 || key == Gdk.Constants.KEY_F10 && modifiers == Gdk.ModifierType.ShiftMask;

    private bool DetailKey(uint key, Gdk.ModifierType modifiers)
    {
        if (SelectedDetail is not DetailRow row) return false;
        if (OpensMenu(key, modifiers)) { ShowDetailMenu(null, 0, 0); return true; }
        if (DetailActionFor(key, modifiers, row, CanSearch) is DetailAction action)
        {
            RunDetailAction(action, row);
            return true;
        }
        // Enter without a command should not fall through to activation.
        return key is Gdk.Constants.KEY_Return or Gdk.Constants.KEY_KP_Enter && modifiers is 0 or Gdk.ModifierType.ShiftMask;
    }

    private bool ResultKey(uint key, Gdk.ModifierType modifiers)
    {
        int count = SelectedStreams().Length;
        bool enter = key is Gdk.Constants.KEY_Return or Gdk.Constants.KEY_KP_Enter;
        if (key == Gdk.Constants.KEY_F4 && modifiers == 0 && CurrentLine is string line) { ReviewLine(results, line); return true; }
        if (key is Gdk.Constants.KEY_a or Gdk.Constants.KEY_A && modifiers == Gdk.ModifierType.ControlMask && resultRows.Count > 0)
        {
            SelectAllStreams();
            return true;
        }
        if (key == Gdk.Constants.KEY_space && modifiers == 0)
        {
            // Space selects the current row, as in the Windows list, instead of activating it.
            if (results.GetFocusChild() is Gtk.ListBoxRow current)
            {
                results.UnselectAll();
                results.SelectRow(current);
            }
            return true;
        }
        if (count == 0) return false;
        if (key == Gdk.Constants.KEY_Delete && modifiers == 0 && CanRemoveSelectedFavourites)
        {
            RemoveSelectedFavourites();
            return true;
        }
        if (enter && modifiers == 0) { Preview(); return true; }
        if (enter && modifiers == Gdk.ModifierType.ShiftMask) { OpenInDefaultPlayer(); return true; }
        if (enter && modifiers == Gdk.ModifierType.AltMask) { if (count == 1) OpenInBrowser(); return true; }
        if (key is Gdk.Constants.KEY_c or Gdk.Constants.KEY_C && modifiers == Gdk.ModifierType.ControlMask) { Copy(); return true; }
        if (OpensMenu(key, modifiers)) { ShowResultMenu(null, 0, 0); return true; }
        return false;
    }

    // ---- Context menus ----

    private void ShowResultMenu(Gtk.ListBoxRow? clicked, double x, double y)
    {
        if (clicked != null && !clicked.IsSelected())
        {
            results.UnselectAll();
            results.SelectRow(clicked);
        }
        clicked?.GrabFocus();
        var selection = SelectedStreams();
        if (selection.Length == 0) return;
        bool single = selection.Length == 1, tracks = selection.All(row => row.IsTrack);
        var menu = Gio.Menu.New();
        menu.AppendItem(MenuItem(tracks ? single ? "_Play track" : "_Play selected tracks" : "_" + PlayLabel, "play", "Return"));
        menu.AppendItem(MenuItem("_" + BrowserLabel, "open-browser", "<Alt>Return"));
        menu.AppendItem(MenuItem(single ? "_Copy address" : "_Copy addresses", "copy", "<Control>c"));
        menu.AppendItem(MenuItem("Re_view text...", "review", "F4"));
        menu.AppendItem(MenuItem("_Save playlist...", "save-playlist", null));
        menu.AppendItem(MenuItem("Save and open in _default player", "open-default", "<Shift>Return"));
        if (single && actions["toggle-favourite"].GetEnabled())
            menu.AppendItem(MenuItem(favourites.Contains(selection[0]) ? "Remove from _Favourites" : "Add to _Favourites", "toggle-favourite", null));
        if (CanRemoveSelectedFavourites)
            menu.AppendItem(MenuItem("Remove _Selected Favourites...", "remove-selected-favourites", "Delete"));
        Popup(results, menu, clicked ?? (FocusedIndex >= 0 ? resultRows[FocusedIndex] : null), x, y);
    }

    private void ShowDetailMenu(Gtk.ListBoxRow? clicked, double x, double y)
    {
        if (clicked != null) { details.SelectRow(clicked); clicked.GrabFocus(); }
        if (SelectedDetail is not DetailRow row) return;
        var menu = Gio.Menu.New();
        if (row.EnterAction is { } action)
            menu.AppendItem(MenuItem(action switch
            {
                DetailAction.SavePlaylist => "_Save playlist...",
                DetailAction.ScanServer => "Scan strea_m server",
                _ => "_Search this address"
            }, "detail-enter", "Return"));
        if (row.SourcePlaylist != null)
            menu.AppendItem(MenuItem("Add playlist to _Favourites", "detail-add-playlist", "<Alt><Shift>Return"));
        if (row.Address != null) menu.AppendItem(MenuItem("_Open in browser", "detail-browser", "<Alt>Return"));
        menu.AppendItem(MenuItem(row.Address == null ? "_Copy value" : "_Copy address", "detail-copy", "<Control>c"));
        menu.AppendItem(MenuItem("Re_view text...", "detail-review", "F4"));
        if (row.Kind == DetailKind.StreamAddress && row.Server != null)
            menu.AppendItem(MenuItem("Scan strea_m server", "detail-scan", "<Shift>Return"));
        Enable("detail-enter", CanSearch && row.EnterAction != null);
        Enable("detail-scan", CanSearch);
        Popup(details, menu, clicked ?? details.GetSelectedRow(), x, y);
    }

    private static Gio.MenuItem MenuItem(string label, string action, string? accel)
    {
        var item = Gio.MenuItem.New(label, "win." + action);
        // The accel attribute only labels the item; the keys are handled by the list.
        if (accel != null) item.SetAttributeValue("accel", GLib.Variant.NewString(accel));
        return item;
    }

    private void Popup(Gtk.Widget parent, Gio.Menu menu, Gtk.ListBoxRow? row, double x, double y)
    {
        var popover = Gtk.PopoverMenu.NewFromModel(menu);
        popover.SetParent(parent);
        popover.HasArrow = false;
        popover.Halign = Gtk.Align.Start;
        int px = (int)x, py = (int)y;
        if (row != null && x == 0 && y == 0 && row.ComputeBounds(parent, out var bounds))
        {
            px = (int)bounds.GetX() + 10;
            py = (int)(bounds.GetY() + bounds.GetHeight());
        }
        var rect = new Gdk.Rectangle { X = px, Y = py, Width = 1, Height = 1 };
        popover.SetPointingTo(rect);
        popover.OnClosed += (_, _) => GLib.Functions.IdleAdd(GLib.Constants.PRIORITY_DEFAULT_IDLE, () =>
        {
            popover.Unparent();
            return false;
        });
        popover.Popup();
    }

    // ---- Playback and files ----

    private void Copy()
    {
        var stations = SelectedStreams();
        if (stations.Length == 0) return;
        Window.GetClipboard().SetText(string.Join("\n", stations.Select(station => station.Url.AbsoluteUri)));
        SetStatus(stations.Length == 1 ? "Address copied." : $"{stations.Length} addresses copied.");
    }

    private void Export() => Export(SelectedStreams());

    private void Export(Station[] stations) => _ = Modal(async () =>
    {
        if (stations.Length == 0) return;
        try { Directory.CreateDirectory(PlaylistsAndFavouritesFolder); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        var path = await Files.SaveAsync(Window, "Save playlist", PlaylistsAndFavouritesFolder,
            PlaylistFile.SuggestedName(stations) + ".m3u8", Files.PlaylistFilters(includeM3u: false));
        if (path == null) return;
        if (!Path.HasExtension(path)) path += ".m3u8";
        await SafeActionAsync(() =>
        {
            PlaylistFile.Write(path, stations, replace: true);
            ReportSavedPlaylist(path, stations.Length);
        });
    });

    private void OpenPlaylistFolder() => OpenStorageFolder(PlaylistsAndFavouritesFolder);

    private void OpenStorageFolder(string folder) => SafeAction(() =>
    {
        Directory.CreateDirectory(folder);
        Launch(Players.Open(folder));
    });

    private void Preview() => Play(SelectedStreams());

    private void Play(Station[] selection, bool random = false, bool externalOnly = false)
    {
        if (selection.Length == 0) return;
        if (selection is [var playlist] && FavouritePlaylist.IsPlaylist(playlist))
        {
            _ = FindAsync(newInput: playlist.Url.AbsoluteUri);
            return;
        }
        if (selection is [var feed] && PodcastOpml.IsFeed(feed))
        {
            _ = FindAsync(newInput: feed.Url.AbsoluteUri, selectedPodcast: new(feed.Name, null, feed.Url));
            return;
        }
        if (selection is [var station] && FmdxReceiver.FromStation(station) is { } receiver)
        {
            _ = PlayFMAsync(receiver, SetStatus, externalOnly);
            return;
        }
        if (selection.Length > 1 && !selection.All(row => row.IsTrack))
        {
            SetStatus("Select one result to play it, or press Shift+Enter to save and open the selection.");
            return;
        }
        if (!externalOnly && preferences.InternalAudio)
        {
            var selected = selection[0];
            int position = playback.ResumeAt(selected);
            PlayInternal(selected, position, selection.Length > 1 ? selection : visibleResults);
            return;
        }
        var player = Players.Find(preferences.MediaPlayer, preferences.CustomPlayerPath);
        if (player == null)
        {
            ShowText(PlayLabel, preferences.MediaPlayer switch
            {
                PlayerChoice.Automatic => "No playlist player was found. Install VLC or mpv, choose a player in Preferences, or set a default app for .m3u8 playlists.",
                PlayerChoice.Custom => "The custom player could not be found. Choose it again in Preferences.",
                var choice => $"StreamSift could not find {Players.DisplayName(choice)}. Install it, or select Automatic in Preferences."
            });
            return;
        }
        SafeAction(() =>
        {
            var playlist = player.NeedsPlaylist || selection.Length > 1 ? Handoff.Stage(LinuxPaths.HandoffDirectory, selection) : null;
            try { Launch(player.ShellPlaylist ? Players.Open(playlist!) : Players.Command(player, selection[0], playlist)); }
            catch
            {
                if (playlist != null) try { File.Delete(playlist); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                throw;
            }
            if (playlist != null) ScheduleHandoffCleanup();
            StopFM();
            if (selection.Length == 1) lastPlayed = selection[0].Url;
            SetStatus(random ? $"Sent {selection[0].Name} to {player.Name}." :
                selection.Length == 1 ? "Sent to " + player.Name + "." : $"Sent {selection.Length} tracks to {player.Name}.");
        });
    }

    private void OpenInDefaultPlayer()
    {
        var stations = SelectedStreams();
        if (stations.Length == 0) return;
        SafeAction(() =>
        {
            var path = PlaylistFile.SaveNew(PlaylistsAndFavouritesFolder, stations);
            ReportSavedPlaylist(path, stations.Length);
            try { Launch(Players.Open(path)); }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
            {
                ShowText("Could not open the playlist", "The playlist was saved at:\n" + path +
                    "\n\nIt could not be opened. Check the default app for .m3u8 playlists.");
            }
        });
    }

    private void OpenInBrowser()
    {
        var selection = SelectedStreams();
        if (selection.Length == 1) OpenAddressInBrowser(selection[0].Url);
    }

    private void OpenAddressInBrowser(Uri target) => SafeAction(() =>
    {
        if (!PublicNetwork.TryUrl(target.AbsoluteUri, null, out var address))
            throw new InvalidDataException("This is not a public HTTP or HTTPS address.");
        Launch(Players.Open(address.AbsoluteUri));
        SetStatus("Opened in browser.");
    });

    private void ReportSavedPlaylist(string path, int count) =>
        SetStatus("Playlist saved: " + Path.GetFileName(path) + (count > 1 ? $". {count} items." : ""));

    private static void Launch(ProcessStartInfo start)
    {
        using var process = Process.Start(start) ?? throw new IOException(Path.GetFileName(start.FileName) + " could not start.");
    }

    private void ScheduleHandoffCleanup()
    {
        if (handoffTimer != 0) return;
        handoffTimer = GLib.Functions.TimeoutAddSeconds(GLib.Constants.PRIORITY_DEFAULT_IDLE, 30, () =>
        {
            bool more = CleanHandoffs();
            if (!more) handoffTimer = 0;
            return more;
        });
    }

    private bool CleanHandoffs()
    {
        try
        {
            bool pending = Handoff.Prune(LinuxPaths.HandoffDirectory, DateTime.UtcNow) > 0;
            if (pending) ScheduleHandoffCleanup();
            return pending;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    // ---- Help and dialogs ----

    private void ShowHelp()
    {
        Gtk.Widget? focused = HasFocus(details) ? details : HasFocus(results) ? results : help.Keys.FirstOrDefault(HasFocus);
        var (title, text) = Equals(focused, details) && SelectedDetail is DetailRow row
            ? (row.Label + " help", ContextGuide.Detail(row, CanSearch))
            : Equals(focused, results) ? ("Results help", ContextGuide.Streams(SelectedStreams().Length, TracksSelected, FileColumns,
                    FileColumns && ActiveResults.Length != 0 && ActiveResults.All(r => r.IsPodcastEpisode)) +
                "\nCtrl+D adds or removes a favourite. Ctrl+B switches views. Ctrl+Shift+R plays a random visible result." +
                (showingFavourites ? "\nEscape returns to search results." : podcastBrowse != null
                    ? "\nEscape returns to the podcast picker." : ""))
            : Equals(focused, details) ? ("Details help", "Select a row in Details to read its available commands.")
            : ("Context help", focused == null ? help[urlEntry] : help[focused]);
        _ = Modal(async () =>
        {
            await Dialogs.TextAsync(Window, title, text, manual: OpenManual, isHelp: true);
            focused?.GrabFocus();
        });
    }

    private void ShowText(string title, string body) => _ = Modal(() => Dialogs.TextAsync(Window, title, body));

    private void ReviewLine(Gtk.Widget source, string line, bool wrap = false) => _ = Modal(async () =>
    {
        await Dialogs.TextAsync(Window, "Review text", line, wrap: wrap, review: true);
        if (Equals(source, results)) FocusResults();
        else source.GrabFocus();
    });

    private void ShowPreferences() => _ = Modal(async () =>
    {
        if (await Dialogs.PreferencesAsync(Window, preferences, () => PlaylistsAndFavouritesFolder,
                ChangePlaylistsAndFavouritesFolder, parent => SyncSharedFavourites(parent)) is not Preferences chosen) return;
        await SafeActionAsync(() =>
        {
            if (persist) chosen.Save(LinuxPaths.UserDirectory);
            preferences = chosen;
            if (fmRelay is DirectReceiver direct)
                direct.ConfigureOutput(chosen.ReceiverVolume, chosen.ReceiverDevice);
            UpdateTrayIcon();
            UpdatePlaybackCaption();
            UpdatePlayerView();
            sounds.Enabled = preferences.SearchSounds;
            SetStatus("Preferences saved.");
        });
    });

    private void ShowAbout() => _ = Modal(() => Dialogs.TextAsync(Window, "About StreamSift", Program.AboutText,
        link: ("Andre's software c_atalogue", () => OpenAddress("https://onj.me/software/"))));

    private void OpenManual() => SafeAction(() => Launch(Players.Open(Path.Combine(AppContext.BaseDirectory, "Manual.html"))));

    private void OpenAddress(string address) => SafeAction(() => Launch(Players.Open(address)));

    private async Task Modal(Func<Task> work)
    {
        if (dialogOpen) return;
        dialogOpen = true;
        try { await work(); }
        finally
        {
            dialogOpen = false;
            PresentPendingUpdate();
        }
    }

    private void SafeAction(Action work)
    {
        try { work(); }
        catch (Exception e) when (IsActionFailure(e)) { ShowText("Action could not finish", e.Message); }
    }

    private Task SafeActionAsync(Action work)
    {
        try { work(); return Task.CompletedTask; }
        catch (Exception e) when (IsActionFailure(e))
        {
            dialogOpen = false;
            return Dialogs.TextAsync(Window, "Action could not finish", e.Message);
        }
    }

    private static bool IsActionFailure(Exception e) => e is IOException or InvalidDataException or UnauthorizedAccessException or
        System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException or NotSupportedException;
}
