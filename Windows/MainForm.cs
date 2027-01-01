using System.Diagnostics;
using System.Windows.Forms.Automation;
using Onj.SignedUpdater;

namespace StreamSift;

internal sealed partial class MainForm : AppearanceForm
{
    private const int MinimumWindowHeight = 370;
    private const int MinimumListTextLines = 8;
    private readonly HttpClient client = PublicNetwork.CreateClient(readStreamTitles: true);
    private readonly ComboBox url = new() { AccessibleName = "Web address, station or podcast", Dock = DockStyle.Fill,
        DropDownStyle = ComboBoxStyle.DropDown, MaxLength = 4096, MaxDropDownItems = SearchHistory.Capacity };
    private readonly ShortcutButton find = new() { Text = "Find streams and files", ShortcutText = "Ctrl+Enter", AutoSize = true, TabIndex = 1 };
    private readonly ShortcutButton browseReceivers = new() { Text = "Radio Receivers", ShortcutText = "Ctrl+M", AutoSize = true };
    private readonly ShortcutButton upFolder = new()
    {
        Text = "↑  Up one level", AccessibleName = "Up one level", ShortcutText = "Backspace",
        AutoSize = true, Visible = false, TabIndex = 3
    };
    private readonly TypeAheadListBox browseFolders = new()
    {
        Dock = DockStyle.Fill, Visible = false, TabIndex = 4, AccessibleName = "Folders (Ctrl+Shift+B)",
        DrawMode = DrawMode.OwnerDrawFixed, IntegralHeight = false
    };
    private readonly FolderTrail folderTrail = new();
    private IReadOnlyList<MediaFolder> folders = [];
    private readonly ShortcutButton browseGenres = new() { Text = "Browse genres...", ShortcutText = "Ctrl+G", AutoSize = true };
    private readonly ShortcutButton cancel = new() { Text = "Cancel", ShortcutText = "Esc", AutoSize = true, Enabled = false, TabIndex = 2 };
    private readonly StreamList results = new()
    {
        AccessibleName = "Results", View = View.Details, FullRowSelect = true, HideSelection = false,
        Dock = DockStyle.Fill, TabIndex = 2
    };
    private readonly DetailList details = new() { Dock = DockStyle.Fill, TabIndex = 4 };
    private readonly TextBox status = new() { AccessibleName = "Status", ReadOnly = true, Dock = DockStyle.Fill, TabIndex = 6 };
    private readonly ShortcutButton nowPlaying = new() { Text = "&Now Playing...", AccessibleName = "Now Playing",
        ShortcutText = "Ctrl+P", AutoSize = true, Visible = false, Enabled = false, TabStop = false, TabIndex = 10 };
    private readonly ShortcutButton tuneReceiver = new() { Text = "&Tune receiver...", AccessibleName = "Tune receiver",
        ShortcutText = "Ctrl+T", AutoSize = true, Visible = false, Enabled = false, TabStop = false, TabIndex = 9 };
    private readonly Label streamsLabel = new() { Text = "&Results:", AutoSize = true, Anchor = AnchorStyles.Left, TabIndex = 1 };
    private readonly Label detailsLabel = new() { Text = "&Details:", AutoSize = true, Anchor = AnchorStyles.Left, TabIndex = 3 };
    private readonly Label statusLabel = new() { Text = "&Status:", AutoSize = true, Anchor = AnchorStyles.Left, TabIndex = 5 };
    private readonly Dictionary<Control, string> help = new();
    private readonly ToolStripMenuItem copyCommand, saveCommand, openFolderCommand, foobarCommand, openPlayerCommand, previewCommand, preferencesCommand, updateCommand;
    private readonly ToolStripMenuItem browserCommand, directoryCommand, streamsCommand, detailsCommand, statusCommand, refreshCommand, choosePodcastCommand;
    private readonly ToolStripMenuItem genresCommand;
    private readonly ToolStripMenuItem filterCommand, findResultCommand, nextResultCommand, previousResultCommand, openBrowserCommand;
    private readonly ToolStripMenuItem clearHistoryCommand;
    private readonly SearchSounds sounds = new();
    private readonly System.Windows.Forms.Timer handoffs = new() { Interval = 30000 };
    private Preferences preferences;
    private string[] history;
    private readonly bool restoreLastResults;
    private Station[] searchResults = [], visibleResults = [];
    private bool fileIndexResults;
    private ResultView resultView;
    private string resultQuery = "";
    private (string Input, SearchMethod Method)? lastSearch;
    private (string Query, IReadOnlyList<PodcastShow> Shows, PodcastShow Selected)? podcastBrowse;
    private CancellationTokenSource? scan;
    private CancellationTokenSource? updateCheck;
    private CancellationTokenSource? startupUpdate;
    private UpdateOffer? pendingStartupOffer;
    private readonly ReceiverVolumeSave receiverVolumeSave;
    private bool closing;
    private bool waitForScanOnClose;
    private bool closeAfterScan;

    internal MainForm(bool readHistory = true, Preferences? currentPreferences = null)
    {
        preferences = currentPreferences ?? Preferences.Load(Preferences.UserDirectory);
        playback = new DesktopSession(readHistory ? Preferences.UserDirectory : null);
        receiverVolumeSave = new(() => preferences.Save(Preferences.UserDirectory),
            () => SetStatus("Volume changed, but the setting could not be saved."));
        history = readHistory ? SearchHistory.Load(Preferences.UserDirectory) : [];
        restoreLastResults = readHistory;
        favourites = new FavouriteStore(readHistory ? Preferences.UserDirectory : null);
        Text = Program.Name;
        Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        ClientSize = new(720, 480);
        MinimumSize = new(540, MinimumWindowHeight);
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Font;
        sounds.Enabled = preferences.SearchSounds;
        handoffs.Tick += (_, _) => CleanHandoffs();

        var menus = new MenuStrip();
        var file = new ToolStripMenuItem("&File");
        file.DropDownItems.Add(MenuCommand.Create("&New search", ResetSearch, Keys.Control | Keys.N));
        saveCommand = MenuCommand.Create("&Save playlist...", Export, Keys.Control | Keys.S);
        file.DropDownItems.Add(saveCommand);
        openFolderCommand = MenuCommand.Create("&Open playlist folder", OpenPlaylistFolder, Keys.Control | Keys.Shift | Keys.O);
        file.DropDownItems.Add(openFolderCommand);
        file.DropDownItems.Add(MenuCommand.Create("Open &recordings folder", OpenRecordingsFolder, Keys.Control | Keys.Shift | Keys.N));
        clearHistoryCommand = MenuCommand.Create("Clear search &history", ClearHistory);
        file.DropDownItems.Add(clearHistoryCommand);
        file.DropDownItems.Add(new ToolStripSeparator());
        file.DropDownItems.Add(MenuCommand.Create("E&xit", QuitApplication));
        var actions = new ToolStripMenuItem("&Actions");
        browserCommand = MenuCommand.Create("&Find with browser", () => _ = FindAsync(SearchMethod.Browser),
            Keys.Control | Keys.Shift | Keys.Enter);
        directoryCommand = MenuCommand.Create("&Look up in radio directory", () => _ = FindAsync(SearchMethod.Directory),
            Keys.Control | Keys.Shift | Keys.D);
        genresCommand = MenuCommand.Create("Browse &genres...", BrowseGenres, Keys.Control | Keys.G);
        refreshCommand = MenuCommand.Create("R&efresh results", RefreshResults, Keys.F5);
        choosePodcastCommand = MenuCommand.Create("C&hoose another podcast...", ChooseAnotherPodcast);
        copyCommand = MenuCommand.Create("&Copy address", Copy, display: "Ctrl+C");
        foobarCommand = MenuCommand.Create("&Add to Foobar2000", AddToFoobar, Keys.Control | Keys.Shift | Keys.F);
        previewCommand = MenuCommand.Create("Pla&y result", Preview, display: "Enter");
        openBrowserCommand = MenuCommand.Create("&" + StreamList.BrowserLabel, OpenInBrowser, display: "Alt+Enter");
        openPlayerCommand = MenuCommand.Create("Save and o&pen in default player", OpenInDefaultPlayer, display: "Shift+Enter");
        streamsCommand = MenuCommand.Create("Go to &Results", results.Select, Keys.Alt | Keys.R);
        detailsCommand = MenuCommand.Create("Go to &Details", details.Select, Keys.Alt | Keys.D);
        statusCommand = MenuCommand.Create("Go to &Status", status.Select, Keys.Alt | Keys.S);
        filterCommand = MenuCommand.Create("Filter a&nd sort...", ShowResultFilter, Keys.Control | Keys.L);
        findResultCommand = MenuCommand.Create("Find &in results...", () => ShowResultFind(), Keys.Control | Keys.F);
        nextResultCommand = MenuCommand.Create("Find ne&xt", () => FindResult(false), Keys.F3);
        previousResultCommand = MenuCommand.Create("Find pre&vious", () => FindResult(true), Keys.Shift | Keys.F3);
        randomCommand = MenuCommand.Create("Play random res&ult", PlayRandom, Keys.Control | Keys.Shift | Keys.R);
        actions.DropDownItems.AddRange([directoryCommand, genresCommand, browserCommand, refreshCommand, choosePodcastCommand, new ToolStripSeparator(),
            previewCommand, randomCommand, openBrowserCommand, copyCommand, foobarCommand, openPlayerCommand, new ToolStripSeparator(),
            streamsCommand, detailsCommand, statusCommand, filterCommand, findResultCommand, nextResultCommand, previousResultCommand]);
        actions.DropDownItems.Insert(2, new ToolStripMenuItem("Browse re&mote receivers...", null,
            (_, _) => _ = BrowseFmReceiversAsync(), Keys.Control | Keys.M));
        tuneFmCommand = MenuCommand.Create("&Tune receiver...", () => _ = TuneFmReceiverAsync(), Keys.Control | Keys.T);
        tuneFmCommand.Enabled = false;
        actions.DropDownItems.Insert(3, tuneFmCommand);
        recordReceiver = MenuCommand.Create("Record audio no&w", () => ReceiverControl(false), Keys.Control | Keys.R);
        stopReceiver = MenuCommand.Create("Stop playbac&k", () => ReceiverControl(true), Keys.Control | Keys.OemPeriod);
        stopReceiver.ShortcutKeyDisplayString = "Ctrl+.";
        recordReceiver.Enabled = stopReceiver.Enabled = false;
        actions.DropDownItems.Insert(4, recordReceiver);
        actions.DropDownItems.Insert(5, stopReceiver);
        var options = new ToolStripMenuItem("&Options");
        preferencesCommand = MenuCommand.Create("&Preferences...", ShowPreferences, Keys.Control | Keys.Oemcomma, "Ctrl+,");
        showToolbarCommand = MenuCommand.Create("Show &Toolbar", ToggleToolbar);
        options.DropDownItems.AddRange([preferencesCommand, showToolbarCommand]);
        var support = new ToolStripMenuItem("&Help");
        support.DropDownItems.Add(MenuCommand.Create("&Context help", ShowHelp, display: "F1"));
        support.DropDownItems.Add(MenuCommand.Create("Open &manual", OpenManual));
        updateCommand = MenuCommand.Create("Check for &updates...", () => _ = CheckForUpdatesAsync(), Keys.Shift | Keys.F1);
        support.DropDownItems.Add(updateCommand);
        var historyCommand = new ToolStripMenuItem("&Version history...");
        historyCommand.Click += async (_, _) => await ShowVersionHistoryAsync(historyCommand);
        support.DropDownItems.Add(historyCommand);
        support.DropDownItems.Add(MenuCommand.Create("&GitHub project", () => SafeAction(() => Open("https://github.com/OnjLouis/StreamSift")), Keys.Control | Keys.F1));
        support.DropDownItems.Add(MenuCommand.Create("&Donate", () => SafeAction(() => Open("https://onj.me/donate"))));
        support.DropDownItems.Add(MenuCommand.Create("&About", () =>
        {
            using var dialog = new TextDialog("About StreamSift", Program.AboutText,
                () => SafeAction(() => Open("https://onj.me/software/")), linkCaption: "Andre's software c&atalogue");
            dialog.ShowDialog(this);
        }));
        menus.Items.AddRange([file, actions, PlayerMenu(), BuildFavouritesMenu(), options, support]);
        BuildToolbar();
        MainMenuStrip = menus;
#if STREAMSIFT_WINDOWS7
        browserCommand.Available = false;
#endif

        var entry = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2, RowCount = 4, Margin = new(0), TabIndex = 0
        };
        entry.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        entry.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        entry.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        entry.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var urlLabel = new Label { Text = "&Web address, station or podcast:", Anchor = AnchorStyles.Left, AutoSize = true, TabIndex = 0 };
        url.TabIndex = 1;
        find.TabIndex = 0;
        browseReceivers.TabIndex = 1;
        browseGenres.TabIndex = 2;
        cancel.TabIndex = 3;
        var buttons = new FlowLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Fill, Margin = new(0), TabIndex = 2
        };
        buttons.Controls.AddRange([find, browseReceivers, browseGenres, cancel]);
        entry.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        entry.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        entry.Controls.Add(upFolder, 0, 2);
        entry.SetColumnSpan(upFolder, 2);
        entry.Controls.Add(browseFolders, 0, 3);
        entry.SetColumnSpan(browseFolders, 2);
        entry.Controls.Add(urlLabel, 0, 0);
        entry.Controls.Add(url, 1, 0);
        entry.Controls.Add(buttons, 0, 1);
        entry.SetColumnSpan(buttons, 2);

        results.SelectedIndexChanged += (_, _) => UpdateSelection();
        results.Command += command =>
        {
            switch (command)
            {
                case StreamAction.Copy: Copy(); break;
                case StreamAction.Save: Export(); break;
                case StreamAction.Foobar: AddToFoobar(); break;
                case StreamAction.OpenDefault: OpenInDefaultPlayer(); break;
                case StreamAction.Preview: Preview(); break;
                case StreamAction.SelectAll: SelectAllStreams(); break;
                case StreamAction.OpenBrowser: OpenInBrowser(); break;
                case StreamAction.Favourite: ToggleFavourite(); break;
                case StreamAction.RemoveFavourites: RemoveSelectedFavourites(); break;
                case StreamAction.Review when results.CurrentLine is string line: ReviewLine(results, line); break;
            }
        };
        details.Command += RunDetailAction;

        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 8, Padding = new(12) };
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 70));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 30));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.Controls.Add(entry, 0, 0);
        grid.Controls.Add(streamsLabel, 0, 1);
        ConfigureFavouritePlaylists(grid);
        grid.Controls.Add(results, 1, 2);
        grid.Controls.Add(detailsLabel, 0, 3);
        grid.Controls.Add(details, 0, 4);
        grid.Controls.Add(statusLabel, 0, 5);
        grid.Controls.Add(status, 0, 6);
        var playbackButtons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, TabIndex = 9,
            Margin = Padding.Empty, AutoSizeMode = AutoSizeMode.GrowAndShrink };
        playbackButtons.Controls.AddRange([tuneReceiver, nowPlaying]);
        grid.Controls.Add(playbackButtons, 0, 7);
        foreach (var control in new Control[] { entry, streamsLabel, detailsLabel, details, statusLabel, status, playbackButtons })
            grid.SetColumnSpan(control, 2);
        Controls.Add(grid);
        Controls.Add(toolbar);
        Controls.Add(menus);

        help[url] = "Enter a public website, stream, file or folder address, station name, call sign, genre or podcast title. Alt+Down Arrow opens recent successful searches. Select an entry and press Enter to search.";
        help[find] = "Ctrl+Enter. Search for streams, files or podcasts.";
        help[browseReceivers] = "Ctrl+M. Browse and play public radio receivers.";
        help[browseGenres] = "Ctrl+G. Find radio stations by genre.";
        help[cancel] = "Escape. Stop the search.";
        help[results] = ContextGuide.Streams(0);
        help[details] = "Select a row in Details to read its available commands.";
        help[status] = "Alt+S. Read the latest search or playback result.";
        help[nowPlaying] = "Ctrl+P. Open playback controls and read the current title.";
        help[tuneReceiver] = "Ctrl+T. Tune the playing receiver.";
        find.Click += async (_, _) => await FindAsync();
        browseReceivers.Click += async (_, _) => await BrowseFmReceiversAsync();
        help[browseFolders] = "Ctrl+Shift+B focuses folders. Type the first few letters or use the arrows. Enter opens a folder. Backspace goes up one level.";
        help[upFolder] = "Backspace. Return to the parent folder.";
        upFolder.Click += (_, _) =>
        {
            if (folders.FirstOrDefault() is { Up: true } parent)
                _ = FindAsync(newInput: parent.Url.AbsoluteUri, navigation: parent);
        };
        browseFolders.DrawItem += DrawFolder;
        browseFolders.DoubleClick += (_, _) => OpenFolder();
        browseGenres.Click += (_, _) => BrowseGenres();
        cancel.Click += (_, _) => scan?.Cancel();
        nowPlaying.Click += (_, _) => ShowTrayPlayer();
        tuneReceiver.Click += async (_, _) => await TuneFmReceiverAsync();
        Shown += async (_, _) =>
        {
            if (restoreLastResults && LastResults.Load(Preferences.UserDirectory) is LastResults saved)
                ApplyLastResults(saved);
            else url.Focus();
            UpdateTrayIcon();
            if (restoreLastResults && !playerKeys.Register(Handle, preferences.PlayerHotkeys, out var error)) SetStatus(error!);
            CleanHandoffs();
            StartFavouriteSync();
            if (restoreLastResults)
            {
                _ = DirectoryDiscovery.PrepareRadioBrowserAsync(Path.Combine(Preferences.UserDirectory, "Cache"));
                _ = Task.Run(FrequencyDirectory.CheckForUpdates);
                RestorePlayer();
            }
            await CheckAtStartupAsync();
        };
        Activated += (_, _) => PresentStartupOffer();
        Resize += (_, _) => UpdateTrayWindowState();
        HandleCreated += (_, _) => UpdateTrayIcon();
        HandleDestroyed += (_, _) => DisposeTrayIcon();
        FormClosing += (_, e) =>
        {
            if (updateCheck != null) { updateCheck.Cancel(); e.Cancel = true; return; }
            if (waitForScanOnClose && scan != null)
            {
                closeAfterScan = true;
                scan.Cancel();
                e.Cancel = true;
                return;
            }
            closing = true;
            playerView?.Close();
            playerKeys.Clear(Handle);
            SavePlayback();
            mediaOpening?.Cancel();
            receiverVolumeSave.Flush();
            RememberLastResults();
            scan?.Cancel();
            startupUpdate?.Cancel();
        };
        Disposed += (_, _) => { DisposeTrayIcon(); sounds.Dispose(); client.Dispose(); handoffs.Dispose(); favouriteSyncTimer.Dispose(); };
        Disposed += (_, _) =>
        {
            fmdxLoad?.Cancel();
            fmdxTune?.Cancel();
            fmdxPlay?.Cancel();
            pendingFmRelay?.Dispose();
            fmdxRelay?.Dispose();
        };
        RefreshHistory();
        UpdateSelection();
        SetStatus("Ready.");
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        if (results.Parent is not TableLayoutPanel grid) return;

        var heights = grid.GetRowHeights();
        if (heights.Length != grid.RowCount) return;

        // Leave useful space for both lists after the search controls and status have been laid out.
        int fixedHeight = Height - heights[grid.GetRow(results)] - heights[grid.GetRow(details)];
        int minimumHeight = Math.Max(MinimumWindowHeight, fixedHeight + Font.Height * MinimumListTextLines);
        if (MinimumSize.Height != minimumHeight) MinimumSize = new(MinimumSize.Width, minimumHeight);
    }

    private Station? Selected => results.SelectedItems.Count == 0 ? null : results.SelectedItems[0].Tag as Station;

    private Station[] SelectedStreams() =>
        results.SelectedItems.Cast<ListViewItem>().OrderBy(row => row.Index).Select(row => (Station)row.Tag!).ToArray();

    private void ApplyLastResults(LastResults saved)
    {
        lastSearch = (saved.Input, saved.Method);
        url.Text = saved.Input;
        searchResults = saved.Stations;
        fileIndexResults = false;
        resultView = saved.View;
        RenderResults(preserveSelection: false, restoredSelection: saved.Selection);
        SetStatus($"Restored {visibleResults.Length} {(visibleResults.Length == 1 ? "stream" : "streams")} from a saved search. Press F5 to refresh.");
        results.Focus();
    }

    private void RememberLastResults()
    {
        if (!restoreLastResults || searchResults.Length == 0 || lastSearch is not { } last) return;
        var selection = showingFavourites ? searchSelection : FocusedResult;
        try { LastResults.Capture(last.Input, last.Method, searchResults, resultView, selection)?.Save(Preferences.UserDirectory); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private void SelectAllStreams()
    {
        results.SelectAllRows();
        var count = results.SelectedItems.Count;
        var kind = results.TracksSelected ? "track" : "stream";
        SetStatus($"{count} {kind}{(count == 1 ? "" : "s")} selected.");
    }

    private void ShowFolders()
    {
        browseFolders.BeginUpdate();
        browseFolders.Items.Clear();
        browseFolders.ItemHeight = Math.Max(Font.Height + 6, LogicalToDeviceUnits(22));
        foreach (var folder in folders)
            if (!folder.Up) browseFolders.Items.Add(folder);
        browseFolders.Height = browseFolders.ItemHeight * Math.Min(browseFolders.Items.Count, 5) + 4;
        if (browseFolders.Items.Count != 0)
            browseFolders.SelectedIndex = Math.Max(0, folderTrail.Selection(folders) - (folders[0].Up ? 1 : 0));
        browseFolders.EndUpdate();
    }

    private void DrawFolder(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= browseFolders.Items.Count) return;
        var folder = (MediaFolder)browseFolders.Items[e.Index]!;
        e.DrawBackground();
        int size = e.Bounds.Height - 6, x = e.Bounds.Left + 4, y = e.Bounds.Top + 3;
        var brush = SystemInformation.HighContrast ? SystemBrushes.WindowText : Brushes.Goldenrod;
        e.Graphics.FillRectangle(brush, x, y, size / 2, size / 3);
        e.Graphics.FillRectangle(brush, x, y + size / 5, size, size * 4 / 5);
        var text = e.Bounds;
        text.X += size + 10;
        text.Width -= size + 10;
        TextRenderer.DrawText(e.Graphics, folder.Name, Font, text, e.ForeColor,
            TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        e.DrawFocusRectangle();
    }

    private void OpenFolder()
    {
        if (browseFolders.SelectedItem is MediaFolder folder && browseFolders.Enabled)
            _ = FindAsync(newInput: folder.Url.AbsoluteUri, navigation: folder);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (MainForm.ReceiverShortcut(this, keyData)) return true;
        if (IsSearchKey(keyData, url.ContainsFocus && !url.DroppedDown))
        {
            if (find.Enabled)
            {
                if (url.ContainsFocus) url.DroppedDown = false;
                find.PerformClick();
            }
            return true;
        }
        if (browseFolders.Focused && keyData == Keys.Enter) { OpenFolder(); return true; }
        if (browseFolders.Focused && keyData == Keys.Down && browseFolders.SelectedIndex == browseFolders.Items.Count - 1 && results.Items.Count > 0)
        {
            results.Focus();
            return true;
        }
        if (results.Focused && keyData == Keys.Up && results.FocusedItem?.Index == 0 && browseFolders.Visible)
        {
            browseFolders.SelectedIndex = browseFolders.Items.Count - 1;
            browseFolders.Focus();
            return true;
        }
        if (upFolder.Visible && upFolder.Enabled && (keyData == Keys.Back &&
            (results.ContainsFocus || details.ContainsFocus || browseFolders.Focused || upFolder.Focused) ||
            keyData == Keys.Up && (browseFolders.Focused && browseFolders.SelectedIndex == 0 ||
                results.Focused && results.FocusedItem?.Index == 0 && !browseFolders.Visible)))
        {
            if (keyData == Keys.Back) upFolder.PerformClick();
            else upFolder.Focus();
            return true;
        }
        if (upFolder.Focused && keyData == Keys.Down)
        {
            if (browseFolders.Visible) browseFolders.Focus();
            else if (results.Items.Count > 0) results.Focus();
            return true;
        }
        if (keyData == (Keys.Control | Keys.Shift | Keys.B) && (browseFolders.Visible || upFolder.Visible) && browseFolders.Enabled)
        {
            if (browseFolders.Visible) browseFolders.Focus();
            else upFolder.Focus();
            return true;
        }
        if (favouritePlaylists.Focused && keyData is Keys.Left or Keys.Right) return true;
        if (keyData == Keys.Escape && EscapeMainWindow()) return true;
        if (keyData == Keys.F1) { ShowHelp(); return true; }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private bool EscapeMainWindow()
    {
        if (scan != null) { scan.Cancel(); return true; }
        if (url.DroppedDown || updateCheck != null) return false;
        if (showingFavourites)
        {
            SwitchFavourites();
            return true;
        }
        if (podcastBrowse == null || !(results.ContainsFocus || details.ContainsFocus)) return false;
        ChooseAnotherPodcast();
        return true;
    }

    private static bool IsSearchKey(Keys key, bool inAddress) =>
        key == (Keys.Control | Keys.Enter) || (inAddress && key == Keys.Enter);

    private static string StartingSearch(SearchMethod method) => method switch
    {
        SearchMethod.Browser => "Searching with a temporary browser...",
        SearchMethod.Directory => "Checking public radio directories...",
        _ => "Checking the address..."
    };

    private void RefreshResults()
    {
        if (showingFavourites && favourites.SharedFolder != null)
            _ = SyncSharedFavourites(this, FavouriteSyncFeedback.Refresh);
        else if (!showingFavourites && lastSearch is { } request)
            _ = FindAsync(request.Method, request.Input, selectedPodcast: podcastBrowse?.Selected);
    }

    private PodcastShow? PickPodcast(IReadOnlyList<PodcastShow> shows, PodcastShow? current)
    {
        using var picker = ResultDialog.PodcastPicker(shows, current, OpenManual, out var read);
        return picker.ShowDialog(this) == DialogResult.OK ? read() : null;
    }

    private void ChooseAnotherPodcast()
    {
        if (showingFavourites || scan != null || updateCheck != null || podcastBrowse is not { } browse) return;
        if (PickPodcast(browse.Shows, browse.Selected) is { } choice && choice != browse.Selected)
            _ = FindAsync(newInput: browse.Query, selectedPodcast: choice);
    }

    private void BrowseGenres()
    {
        if (scan != null || updateCheck != null) return;
        using var picker = ResultDialog.GenrePicker(url.Text, OpenManual, out var read);
        var choice = picker.ShowDialog(this);
        if (choice == DialogResult.OK)
            _ = FindAsync(SearchMethod.Directory, newInput: read());
        else if (choice == DialogResult.Yes)
            _ = BrowseFmReceiversAsync();
    }

    private async Task FindAsync(SearchMethod mode = SearchMethod.Passive, string? refreshInput = null, string? newInput = null,
        PodcastShow? selectedPodcast = null, MediaFolder? navigation = null)
    {
        if (scan != null || updateCheck != null) return;
        bool refreshing = refreshInput != null;
        bool openingPodcast = selectedPodcast != null;
        bool keepResults = refreshing || openingPodcast;
        var searchText = refreshInput ?? newInput ?? url.Text;
        if (!refreshing && !openingPodcast && mode == SearchMethod.Passive &&
            PublicNetwork.TryInput(searchText, out var fmdxAddress) &&
            fmdxAddress.IdnHost is "fmdx.org" or "www.fmdx.org" or "servers.fmdx.org" or "kiwisdr.com" or "www.kiwisdr.com" or "rx.kiwisdr.com")
        {
            await BrowseFmReceiversAsync();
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
                "Enter a public HTTP or HTTPS address, station name, call sign, genre or podcast title.");
            status.Focus();
            return;
        }
        if (stationSearch) mode = SearchMethod.Directory;
        var fallback = selectedPodcast == null && mode == SearchMethod.Passive;
        if (mode == SearchMethod.Browser && !BrowserDiscovery.IsAvailable)
        {
            SetStatus("Find with browser requires Chrome or Microsoft Edge.");
            status.Focus();
            return;
        }
        if (showingFavourites) SwitchFavourites();
        RememberLastResults();
        var operation = new CancellationTokenSource();
        scan = operation;
        waitForScanOnClose = fallback || mode != SearchMethod.Passive;
        bool focusCancel = newInput != null && !openingPodcast || url.ContainsFocus || find.Focused ||
            browseReceivers.Focused || browseGenres.Focused || results.Focused || details.Focused;
        cancel.Enabled = true;
        if (focusCancel) cancel.Focus();
        if (refreshing || newInput != null) url.Text = searchText;
        if (!keepResults) ClearResults();
        lastSearch = (searchText, requestedMethod);
        UpdateSelection();
        SetStatus(refreshing ? "Refreshing results..." : selectedPodcast != null
            ? $"Reading episodes for {selectedPodcast.Title}..." : stationSearch && requestedMethod == SearchMethod.Passive
                ? "Finding radio or podcasts..." : StartingSearch(mode));
        sounds.SearchStarted(operation.Token);
        url.Enabled = false;
        clearHistoryCommand.Enabled = false;
        find.Enabled = browseReceivers.Enabled = browseGenres.Enabled = false;
        browserCommand.Enabled = false;
        directoryCommand.Enabled = genresCommand.Enabled = false;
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
                showingFavourites || results.Focused || details.Focused || searchResults.Any(row => row.Url == station.Url)) return;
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
            var sequence = new SearchSequence(client, Path.Combine(Preferences.UserDirectory, "Cache"));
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
                selectedPodcast = PickPodcast(found.PodcastShows, null);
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
                var episodes = await Task.Run(() => sequence.FindPodcastEpisodesAsync(selectedPodcast.Feed, operation.Token));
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
                try { SearchHistory.Save(Preferences.UserDirectory, history); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { historyNotSaved = true; }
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
            var refreshed = refreshing ? "Refresh finished. " : "";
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
            SetStatus(refreshed + sourceLabel + summary +
                (cached == null ? $" Checked {found.Requests} {(found.Requests == 1 ? "address" : "addresses")}." : " Returned to folder.") +
                (found.Unreachable > 0 ? $" {found.Unreachable} unavailable." : "") +
                (found.LimitReached ? " " + (found.ListingNotice ?? "Search limit reached.") : "") +
                (run.Attempts > 1 ? $" Tried {run.Attempts} methods." : "") +
                (run.FailedMethods > 0 ? $" Methods that could not finish: {run.FailedMethods}." : "") +
                (refreshing && resultView.Format != null
                    ? $" Showing {visibleResults.Length} {resultView.Format} results." : "") +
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
            if (!closing)
            {
                // Remember the next focus inside this window even when the app is in the background.
                var focus = IsSearchControl(ActiveControl) || url.ContainsFocus || cancel.Focused || find.Focused ||
                    browseReceivers.Focused || browseGenres.Focused;
                url.Enabled = true;
                clearHistoryCommand.Enabled = history.Length != 0;
                find.Enabled = browseReceivers.Enabled = browseGenres.Enabled = true;
                browserCommand.Enabled = true;
                directoryCommand.Enabled = genresCommand.Enabled = true;
                UpdateSelection();
                if (focus || focusSearch || navigation != null && ActiveControl == null)
                {
                    Control destination = focusSearch ? url :
                        browseFolders.Visible && (folderTrail.ReturnTo != null || !focusResults) ? browseFolders :
                        focusResults ? results : upFolder.Visible ? upFolder : status;
                    ActiveControl = destination;
                    if (ContainsFocus) destination.Focus();
                }
                cancel.Enabled = false;
                if (closeAfterScan) BeginInvoke(new Action(Close));
                else PresentStartupOffer();
            }
        }
    }

    private bool IsSearchControl(Control? control) =>
        control == url || control == cancel || control == find || control == browseReceivers || control == browseGenres;

    private void RefreshHistory()
    {
        string input = url.Text;
        url.BeginUpdate();
        try
        {
            url.Items.Clear();
            url.Items.AddRange(history);
            url.Text = input;
        }
        finally { url.EndUpdate(); }
        clearHistoryCommand.Enabled = scan == null && history.Length != 0;
    }

    private void ClearHistory() => SafeAction(() =>
    {
        SearchHistory.Save(Preferences.UserDirectory, []);
        history = [];
        RefreshHistory();
        SetStatus("Search history cleared.");
    });

    private async Task ShowVersionHistoryAsync(ToolStripMenuItem command)
    {
        command.Enabled = false;
        try
        {
            Onj.SignedUpdater.UpdateOffer? release = null;
            using var operation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var client = AppUpdate.Client();
            try { release = await AppUpdate.ReadLatestReleaseAsync(client, operation.Token); }
            catch (Exception error) when (error is OperationCanceledException or IOException or InvalidDataException or
                HttpRequestException or System.Runtime.Serialization.SerializationException or System.Xml.XmlException) { }
            if (closing || IsDisposed) return;

            var version = release?.Version.ToString(3);
            var notes = release == null ? "Version history could not be loaded. You can open all releases in your browser." :
                $"Latest published release: {version}\r\n\r\n" + FormatReleaseNotes(release.Notes, "No release notes were provided.");
            using var dialog = new TextDialog("Version history", notes,
                () => SafeAction(() => Open(AppUpdate.ReleasesUrl)), version == null ? null : "Open &release page",
                linkCaption: "Open &all releases");
            if (dialog.ShowDialog(this) == DialogResult.OK && version != null)
                SafeAction(() => Open(AppUpdate.ReleasesUrl + "/tag/v" + version));
        }
        finally
        {
            if (!closing && !IsDisposed) command.Enabled = true;
        }
    }

    private static string FormatReleaseNotes(string? notes, string fallback) =>
        string.IsNullOrWhiteSpace(notes) ? fallback :
            new string(notes.Take(12000).Where(c => !char.IsControl(c) || c is '\r' or '\n' or '\t').ToArray()).ReplaceLineEndings("\r\n");

    private async Task CheckForUpdatesAsync(bool automatic = false)
    {
        if (updateCheck != null || closing || IsDisposed) return;
        if (automatic && (pendingStartupOffer == null || !preferences.CheckUpdatesAtStartup ||
            !Enabled || ActiveForm != this || scan != null)) return;
        if (scan != null) { ShowText("Check for updates", "Finish or cancel the search before checking for updates."); return; }
        var key = AppUpdate.VerificationKey();
        if (key == null) { ShowText("Check for updates", "There is no public update channel for this build of StreamSift."); return; }
        if (!automatic) startupUpdate?.Cancel();
        var offer = pendingStartupOffer;
        pendingStartupOffer = null;
        using var operation = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        updateCheck = operation;
        updateCommand.Enabled = false;
        find.Enabled = browseReceivers.Enabled = browseGenres.Enabled = false;
        browserCommand.Enabled = false;
        directoryCommand.Enabled = genresCommand.Enabled = false;
        bool installing = false;
        try
        {
            var policy = AppUpdate.Policy(key);
            using var client = AppUpdate.Client();
            SetStatus("Checking for updates...");
            offer ??= await AppUpdate.CheckAsync(client, operation.Token);
            if (offer == null)
            {
                SetStatus("No newer update found.");
                ShowText("Check for updates", "StreamSift is up to date. Version " + Program.Version + ".");
                return;
            }
            AppUpdate.CheckOfferAddresses(offer);
            if (!automatic || !preferences.InstallUpdatesSilently)
            {
                var notes = string.IsNullOrWhiteSpace(offer.Notes) ? "" : "\r\n\r\n" + FormatReleaseNotes(offer.Notes, "");
                using var dialog = new TextDialog("Update available",
                    $"StreamSift {offer.Version.ToString(3)} is available. Install to close and reopen StreamSift." + notes,
                    primaryAction: "Install &update", closeCaption: "Later");
                if (dialog.ShowDialog(this) != DialogResult.OK) { SetStatus("Update postponed."); return; }
            }
            SetStatus("Downloading and verifying the update...");
            await AppUpdate.StageAndStartAsync(client, offer, policy, operation.Token);
            installing = true;
        }
        catch (OperationCanceledException) { SetStatus("Update check ended without changes."); }
        catch (Exception error) when (error is IOException or InvalidDataException or HttpRequestException or System.Security.Cryptography.CryptographicException or
            System.ComponentModel.Win32Exception or InvalidOperationException or UnauthorizedAccessException or
            System.Xml.XmlException or System.Runtime.Serialization.SerializationException)
        {
            SetStatus("Update could not finish.");
            ShowText("Check for updates", error.Message);
        }
        finally
        {
            updateCheck = null;
            if (installing) QuitApplication();
            else
            {
                updateCommand.Enabled = true;
                find.Enabled = browseReceivers.Enabled = browseGenres.Enabled = true;
                browserCommand.Enabled = true;
                directoryCommand.Enabled = genresCommand.Enabled = true;
            }
        }
    }

    private async Task CheckAtStartupAsync()
    {
        if (!preferences.CheckUpdatesAtStartup || AppUpdate.VerificationKey() == null) return;
        using var operation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        startupUpdate = operation;
        try
        {
            using var updates = AppUpdate.Client();
            var offer = await AppUpdate.CheckAsync(updates, operation.Token);
            if (offer != null && !operation.IsCancellationRequested && !closing && preferences.CheckUpdatesAtStartup)
            {
                AppUpdate.CheckOfferAddresses(offer);
                pendingStartupOffer = offer;
                PresentStartupOffer();
            }
        }
        catch (Exception e) when (e is OperationCanceledException or HttpRequestException or IOException or
            InvalidDataException or System.Runtime.Serialization.SerializationException or UriFormatException) { }
        finally { startupUpdate = null; }
    }

    private void PresentStartupOffer()
    {
        if (pendingStartupOffer != null && !closing)
            BeginInvoke(new Action(() => _ = CheckForUpdatesAsync(automatic: true)));
    }

    private void ShowPreferences()
    {
        using var dialog = new PreferencesDialog(preferences, OpenManual, () => PlaylistsAndFavouritesFolder,
            ChangePlaylistsAndFavouritesFolder,
            parent => SyncSharedFavourites(parent));
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        SafeAction(() =>
        {
            if (!playerKeys.Register(Handle, dialog.Value.PlayerHotkeys, out var error))
            {
                ShowText("Global hotkeys", error! + " Preferences have not changed.");
                return;
            }
            try { dialog.Value.Save(Preferences.UserDirectory); }
            catch { playerKeys.Register(Handle, preferences.PlayerHotkeys, out _); throw; }
            bool appearanceChanged = preferences.Appearance != dialog.Value.Appearance;
            preferences = dialog.Value;
            if (fmdxRelay is DirectReceiver direct)
                direct.ConfigureOutput(preferences.ReceiverVolume, preferences.ReceiverDevice);
            UpdateTrayIcon();
            UpdatePlaybackCaption();
            UpdatePlayerView();
            sounds.Enabled = preferences.SearchSounds;
            if (!preferences.CheckUpdatesAtStartup)
            {
                startupUpdate?.Cancel();
                pendingStartupOffer = null;
            }
            SetStatus(appearanceChanged ? "Preferences saved. Reopen StreamSift to apply its appearance." : "Preferences saved.");
        });
    }

    private static string[] DisplayNames(IReadOnlyList<Station> stations)
    {
        var duplicates = stations.GroupBy(s => (s.Name, s.Format, s.Bitrate))
            .Where(g => g.Skip(1).Any()).Select(g => g.Key).ToHashSet();
        return stations.Select(s => duplicates.Contains((s.Name, s.Format, s.Bitrate))
            ? $"{s.Name} ({s.Url.IdnHost}{s.Url.AbsolutePath})" : s.Name).ToArray();
    }

    private static ListViewItem ResultRow(Station station, string name, bool fileColumns = false, bool podcasts = false)
    {
        if (fileColumns)
            return new FileResultItem(station, name, podcasts);
        if (FavouritePlaylist.IsPlaylist(station)) return new ListViewItem($"Playlist: {name}") { Tag = station };
        return new ListViewItem(name + (station.IsTrack ? ", Track, " : ", ") + station.Format +
            (station.Bitrate is int bitrate ? $", {bitrate} kbps" : "") +
            (station.Listeners is int count ? ", " + ResultView.ListenerLabel(count) : "") +
            (station.ScanTitle is string title ? ", Playing, " + title : "")) { Tag = station };
    }

    private void RenderResults(bool preserveSelection, Uri? restoredSelection = null, bool playedChanged = false)
    {
        bool fileColumns = FileColumns;
        var next = showingFavourites ? favouriteView.ApplyFavourites(ActiveResults, playback.IsPlayed) : resultView.Apply(ActiveResults, isPlayed: playback.IsPlayed);
        bool podcasts = fileColumns && ActiveResults.Length != 0 && ActiveResults.All(row => row.IsPodcastEpisode);
        if (playedChanged || !preserveSelection || results.ShowsFileColumns != fileColumns ||
            results.ShowsPodcastColumns != podcasts || !visibleResults.SequenceEqual(next))
        {
            HashSet<Uri> selected = preserveSelection ? SelectedStreams().Select(s => s.Url).ToHashSet() :
                restoredSelection != null ? [restoredSelection] : [];
            var focused = (results.FocusedItem?.Tag as Station)?.Url;
            visibleResults = next;
            var names = DisplayNames(next);
            for (int i = 0; i < names.Length; i++) if (playback.IsPlayed(next[i])) names[i] += ", Played";
            results.BeginUpdate();
            try
            {
                results.Items.Clear();
                results.SetFileColumns(fileColumns, podcasts);
                for (int i = 0; i < next.Length; i++)
                {
                    var row = results.Items.Add(ResultRow(next[i], names[i], fileColumns, podcasts));
                    row.Selected = selected.Contains(next[i].Url);
                    if (row.Selected && next[i].Url == focused) row.Focused = true;
                }
                if (next.Length != 0 && results.SelectedItems.Count == 0) results.Items[0].Selected = true;
                if (results.SelectedItems.Count != 0)
                {
                    if (results.FocusedItem is not { Selected: true }) results.SelectedItems[0].Focused = true;
                    results.FocusedItem?.EnsureVisible();
                }
            }
            finally { results.EndUpdate(); }
        }
        UpdateSelection();
    }

    private void ShowResultFilter()
    {
        var source = ActiveResults;
        if (source.Length == 0) return;
        using var dialog = ResultDialog.Filter(source, ActiveView, OpenManual, out var read);
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        if (showingFavourites) favouriteView = read();
        else resultView = read();
        RenderResults(preserveSelection: true);
        var kind = showingFavourites ? "favourites" : source[0].IsTrack ? "tracks" : "streams";
        SetStatus($"Showing {visibleResults.Length} of {source.Length} {kind}.");
        results.Select();
    }

    private void ShowResultFind(bool backwards = false)
    {
        if (visibleResults.Length == 0) return;
        using var dialog = ResultDialog.Find(resultQuery, OpenManual, out var read);
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        resultQuery = read();
        FindResult(backwards, fromStart: true);
    }

    private void FindResult(bool backwards, bool fromStart = false)
    {
        if (visibleResults.Length == 0) return;
        if (resultQuery.Length == 0) { ShowResultFind(backwards); return; }
        int anchor = fromStart ? -1 : results.FocusedItem?.Index ?? -1;
        int index = ResultView.Find(visibleResults, anchor, resultQuery, backwards);
        if (index < 0) { SetStatus("No match in the visible results."); return; }
        var row = results.Items[index];
        if (results.SelectedItems.Count != 1 || !row.Selected) results.SelectedIndices.Clear();
        row.Selected = true;
        row.Focused = true;
        row.EnsureVisible();
        results.Select();
        if (index == anchor) SetStatus("Only one match in the visible results.");
    }

    private void UpdateSelection()
    {
        var count = results.SelectedItems.Count;
        var selected = Selected;
        streamsLabel.Enabled = streamsCommand.Enabled = results.TabStop = results.Items.Count != 0;
        detailsLabel.Enabled = detailsCommand.Enabled = details.TabStop = selected != null;
        refreshCommand.Text = showingFavourites ? "R&efresh Favourites" : "R&efresh results";
        refreshCommand.Enabled = scan == null && updateCheck == null &&
            (showingFavourites ? favourites.SharedFolder != null : lastSearch.HasValue);
        upFolder.Visible = !showingFavourites && folders.FirstOrDefault() is { Up: true };
        upFolder.Enabled = scan == null && updateCheck == null;
        browseFolders.Visible = !showingFavourites && folders.Any(folder => !folder.Up);
        browseFolders.Enabled = scan == null && updateCheck == null;

        choosePodcastCommand.Enabled = !showingFavourites && scan == null && updateCheck == null && podcastBrowse != null;
        filterCommand.Enabled = scan == null && ActiveResults.Length != 0;
        findResultCommand.Enabled = nextResultCommand.Enabled = previousResultCommand.Enabled = scan == null && visibleResults.Length != 0;
        copyCommand.Enabled = foobarCommand.Enabled = saveCommand.Enabled = openPlayerCommand.Enabled = selected != null;
        var tracks = results.TracksSelected;
        openBrowserCommand.Enabled = count == 1;
        previewCommand.Enabled = count == 1 || tracks;
        previewCommand.Text = tracks ? count == 1 ? "Pla&y track" : "Pla&y selected tracks" : "Pla&y result";
        copyCommand.Text = count > 1 ? "&Copy addresses" : "&Copy address";
        details.CanSearch = scan == null && updateCheck == null;
        details.ShowRows(DetailRow.Rows(selected, count));
        UpdateFavouritesCommands(count == 1 ? selected : null);
    }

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
                SafeAction(() =>
                {
                    Clipboard.SetText(row.Value);
                    SetStatus(row.Label + " copied.");
                });
                break;
            case DetailAction.Review:
                ReviewLine(details, row.Text.ReplaceLineEndings("\r\n"), wordWrap: row.Kind == DetailKind.Comment);
                break;
        }
    }

    private void ClearResults()
    {
        folders = [];
        searchResults = visibleResults = [];
        podcastBrowse = null;
        fileIndexResults = false;
        resultView = default;
        resultQuery = "";
        results.Items.Clear();
        results.SetFileColumns(false);
        UpdateSelection();
    }

    private void ResetSearch()
    {
        if (scan != null) return;
        if (restoreLastResults)
        {
            try { LastResults.Clear(Preferences.UserDirectory); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                SetStatus("The saved results could not be cleared. Try New Search again.");
                status.Focus();
                return;
            }
        }
        if (showingFavourites) SwitchFavourites();
        lastSearch = null;
        url.SelectedIndex = -1;
        url.Text = "";
        url.Focus();
        ClearResults();
        SetStatus("Ready.");
    }

    private void SetStatus(string message, bool announce = true)
    {
        if (status.Text == message) return;
        status.Text = message;
        status.Select(0, 0);
        if (announce && ContainsFocus && !status.Focused && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 16299))
            status.AccessibilityObject.RaiseAutomationNotification(AutomationNotificationKind.Other,
                AutomationNotificationProcessing.MostRecent, message);
    }

    private void Copy()
    {
        var stations = SelectedStreams();
        if (stations.Length == 0) return;
        SafeAction(() =>
        {
            Clipboard.SetText(string.Join("\r\n", stations.Select(station => station.Url.AbsoluteUri)));
            SetStatus(stations.Length == 1 ? "Address copied." : $"{stations.Length} addresses copied.");
        });
    }

    private void Export() => Export(SelectedStreams());

    private void Export(Station[] stations)
    {
        if (stations.Length == 0) return;
        SafeAction(() =>
        {
            Directory.CreateDirectory(PlaylistsAndFavouritesFolder);
            using var dialog = new SaveFileDialog
            {
                Title = "Save playlist", Filter = "M3U playlist (*.m3u8)|*.m3u8",
                AddExtension = true, DefaultExt = "m3u8", InitialDirectory = PlaylistsAndFavouritesFolder,
                FileName = PlaylistFile.SuggestedName(stations)
            };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            PlaylistFile.Write(dialog.FileName, stations, replace: true);
            ReportSavedPlaylist(dialog.FileName, stations.Length);
        });
    }

    private void OpenPlaylistFolder() => OpenStorageFolder(PlaylistsAndFavouritesFolder);

    private void OpenRecordingsFolder() => OpenStorageFolder(preferences.RecordingFolder ?? AudioRecording.DefaultFolder);

    private void OpenStorageFolder(string folder) => SafeAction(() =>
    {
        Directory.CreateDirectory(folder);
        Open(folder);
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
            OpenReceiver(this, receiver, _ => { }, externalOnly);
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
        var player = StreamPreview.FindPlayer(preferences.MediaPlayer, preferences.CustomPlayerPath);
        if (player == null)
        {
            var message = preferences.MediaPlayer switch
            {
                PlayerChoice.Automatic => "No playlist player was found. Use Choose Player in Preferences or set a default app for .m3u8 files.",
                PlayerChoice.Custom => "The custom player could not be found. Use Choose Player in Preferences.",
                PlayerChoice.WindowsMediaPlayer => "Windows Media Player (Legacy) could not be found. Enable it in Windows Optional Features or choose another media player in Preferences.",
                var choice => $"StreamSift could not find {StreamPreview.DisplayName(choice)}. Use Choose Player in Preferences to locate it, or select Automatic."
            };
            ShowText(StreamList.PlayLabel, message);
            return;
        }
        SafeAction(() =>
        {
            var playlist = player.NeedsPlaylist || selection.Length > 1
                ? FoobarHandoff.Stage(FoobarHandoff.Folder, selection, player.UsesAsx) : null;
            try
            {
                using var process = Process.Start(StreamPreview.Command(player, selection[0], playlist));
                if (process == null && !player.ShellPlaylist) throw new IOException(player.Name + " could not start.");
            }
            catch
            {
                if (playlist != null) try { File.Delete(playlist); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                throw;
            }
            if (playlist != null) handoffs.Start();
            StopFmReceiver();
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
            try { Open(path); }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                ShowText("Could not open the playlist", "The playlist was saved at:\r\n" + path +
                    "\r\n\r\nWindows could not open it. Check the app associated with .m3u8 files.");
            }
        });
    }

    private void OpenInBrowser()
    {
        if (results.SelectedItems.Count != 1 || Selected is not Station item) return;
        OpenAddressInBrowser(item.Url);
    }

    private void OpenAddressInBrowser(Uri target)
    {
        SafeAction(() =>
        {
            if (!PublicNetwork.TryUrl(target.AbsoluteUri, null, out var address))
                throw new InvalidDataException("This is not a public HTTP or HTTPS address.");
            Open(address.AbsoluteUri);
            SetStatus("Opened in browser.");
        });
    }

    private void ReportSavedPlaylist(string path, int count) =>
        SetStatus("Playlist saved: " + Path.GetFileName(path) + (count > 1 ? $". {count} items." : ""));

    private void AddToFoobar()
    {
        var stations = SelectedStreams();
        if (stations.Length == 0) return;
        var executable = new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }
            .Select(root => Path.Combine(Environment.GetFolderPath(root), "foobar2000", "foobar2000.exe"))
            .FirstOrDefault(File.Exists);
        if (executable == null)
        {
            ShowText("Foobar2000", "Foobar2000 was not found in Program Files. Copy the address or save the playlist to open it in your player.");
            return;
        }
        SafeAction(() =>
        {
            var path = FoobarHandoff.Stage(FoobarHandoff.Folder, stations);
            try
            {
                using var process = Process.Start(FoobarHandoff.Command(executable, path));
                if (process == null) throw new IOException("Foobar2000 could not start.");
            }
            catch
            {
                try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                throw;
            }
            handoffs.Start();
            SetStatus((stations.Length == 1 ? stations[0].Name : $"{stations.Length} streams") + " sent to Foobar2000.");
        });
    }

    private void CleanHandoffs()
    {
        try { handoffs.Enabled = FoobarHandoff.Prune(FoobarHandoff.Folder, DateTime.UtcNow) > 0; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { handoffs.Stop(); }
    }

    private void ShowHelp()
    {
        var focused = help.Keys.FirstOrDefault(c => c.ContainsFocus);
        var (title, text) = focused == details && details.SelectedDetail is DetailRow row
            ? (row.Label + " help", ContextGuide.Detail(row, details.CanSearch))
            : focused == results ? ("Results help", ContextGuide.Streams(results.SelectedItems.Count, results.TracksSelected, FileColumns, results.ShowsPodcastColumns) +
                "\r\nControl+D adds or removes a favourite. Control+B switches views. Control+Shift+R plays a random visible result." +
                (showingFavourites ? "\r\nEscape returns to search results." : podcastBrowse != null
                    ? "\r\nEscape returns to the podcast picker." : ""))
            : ("Context help", focused == null ? help[url] : help[focused]);
        using var dialog = new TextDialog(title, text, OpenManual, isHelp: true);
        dialog.ShowDialog(this);
        if (focused?.CanFocus == true) focused.Focus();
    }

    private void ShowText(string title, string body, IWin32Window? owner = null)
    {
        using var dialog = new TextDialog(title, body);
        dialog.ShowDialog(owner ?? this);
    }

    private void ReviewLine(Control source, string line, bool wordWrap = false)
    {
        using var dialog = new TextDialog("Review text", line, wordWrap: wordWrap, reviewHelpManual: OpenManual);
        dialog.ShowDialog(this);
        if (source.CanFocus) source.Focus();
    }

    private void OpenManual() => SafeAction(() => Open(Path.Combine(AppContext.BaseDirectory, "Manual.html")));
    private static void Open(string path) { using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }

    private void SafeAction(Action work, IWin32Window? owner = null)
    {
        try { work(); }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or
            System.Runtime.InteropServices.ExternalException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            ShowText("Action could not finish", e.Message, owner);
        }
    }

    internal int CheckControls()
    {
        using (var findDialog = ResultDialog.Find("test", () => { }, out _))
        {
            var confirm = findDialog.HelpFor((Control)findDialog.AcceptButton!);
            var cancelHelp = findDialog.HelpFor((Control)findDialog.CancelButton!);
            if (confirm == cancelHelp || !cancelHelp.Contains("Escape"))
            {
                Console.Error.WriteLine("Find and Cancel must have their own F1 help.");
                return 1;
            }
        }
        using (var typeAhead = new TypeAheadListBox())
        {
            typeAhead.Items.AddRange(["Canberra", "Cheltenham", "Cluj"]);
            typeAhead.SelectByTyping('c', 0);
            if (typeAhead.SelectedIndex != 0) return 1;
            typeAhead.SelectByTyping('h', 200);
            typeAhead.SelectByTyping('e', 400);
            if (typeAhead.SelectedIndex != 1) return 1;
            typeAhead.SelectByTyping('c', 1700);
            typeAhead.SelectByTyping('l', 1900);
            if (typeAhead.SelectedIndex != 2) return 1;
        }
        FmdxReceiver sample = new("Example receiver", "Example city", "GB", "United Kingdom", new Uri("https://dx.example.org/"), Notes: "Rooftop aerial");
        decimal tuningStep = FmdxTuner.DefaultStepKHz;
        var sentFrequencies = new List<decimal>();
        using (var tuning = ResultDialog.TuneFmReceiver(sample, 92.9m, () => { }, tuningStep,
            value => tuningStep = value, value =>
            {
                sentFrequencies.Add(value);
                return Task.FromResult(("Tuned.", true));
            }, setForcedMono: _ => Task.FromResult(("Forced mono.", true)), initialForcedMono: true))
        {
            var grid = tuning.Controls.OfType<TableLayoutPanel>().Single();
            var step = grid.Controls.OfType<ComboBox>().SingleOrDefault();
            var frequency = grid.Controls.OfType<NumericUpDown>().SingleOrDefault();
            var mono = grid.Controls.OfType<CheckBox>().SingleOrDefault();
            var audioStatus = grid.Controls.OfType<TextBox>().SingleOrDefault(field => field.Name == "AudioModeStatus");
            var tunerStatus = grid.Controls.OfType<TextBox>().SingleOrDefault(field => field.Name == "TunerStatus");
            var statusLabel = grid.Controls.OfType<Label>().SingleOrDefault(label => label.Text == "Stat&us:");
            if (step == null || frequency == null || step.TabIndex >= frequency.TabIndex ||
                mono == null || !mono.Checked || !mono.Enabled || mono.AutoCheck ||
                mono.AccessibilityObject.Name != "Force mono" || mono.TabIndex <= frequency.TabIndex ||
                audioStatus is not { ReadOnly: true, TabStop: true, Text: "Forced mono." } ||
                tunerStatus is not { ReadOnly: true, TabStop: true } ||
                tunerStatus.AccessibilityObject.Name != "Tuner status" ||
                statusLabel == null || tunerStatus.TabIndex != statusLabel.TabIndex + 1 ||
                tunerStatus.TabIndex != grid.Controls.Cast<Control>().Max(control => control.TabIndex) ||
                tuning.CancelButton is not Control close || close.Parent == null || close.Parent.TabIndex >= audioStatus.TabIndex ||
                step.AccessibilityObject.Name != "Frequency step" ||
                frequency.AccessibilityObject.Name != "Frequency in megahertz" ||
                frequency.Increment != 0.1m ||
                tuning.AcceptButton is not Button { DialogResult: DialogResult.None } ||
                tuning.CancelButton is not Button { Text: "Close", DialogResult: DialogResult.Cancel })
            {
                Console.Error.WriteLine("Receiver tuning must offer an accessible frequency spin and a preceding step selector.");
                return 1;
            }
            frequency.UpButton();
            if (frequency.Value != 93.0m) return 1;
            frequency.DownButton();
            if (frequency.Value != 92.9m) return 1;
            step.SelectedIndex = step.FindStringExact("25 kHz");
            frequency.UpButton();
            if (frequency.Value != 92.925m || tuningStep != 25) return 1;
            var frequencyEdit = frequency.Controls.OfType<TextBox>().Single();
            // PreProcessMessage adds modifier keys held on the host during the test.
            var processFrequencyKey = frequencyEdit.GetType().GetMethod("ProcessCmdKey",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            bool PageTune(Keys key) => (bool)processFrequencyKey.Invoke(frequencyEdit, [new Message(), key])!;
            if (!PageTune(Keys.PageUp) || frequency.Value != 93.175m ||
                !PageTune(Keys.PageDown) || frequency.Value != 92.925m || frequency.Increment != 0.025m)
                return 56;
            tuning.ActiveControl = step;
            frequencyEdit.SelectionStart = frequencyEdit.TextLength;
            frequencyEdit.SelectionLength = 0;
            tuning.ActiveControl = frequency;
            if (frequencyEdit.SelectionLength != frequencyEdit.TextLength)
            {
                Console.Error.WriteLine("Returning to the frequency field must select its existing value.");
                return 1;
            }
            frequencyEdit.SelectedText = 98.25m.ToString(System.Globalization.CultureInfo.CurrentCulture);
            if (frequency.Value != 98.25m) return 1;
            if (!sentFrequencies.SequenceEqual(new[] { 93.0m, 92.9m, 92.925m, 93.175m, 92.925m }))
            {
                Console.Error.WriteLine("Each spin action must tune immediately. Typing or selecting a step must wait for an explicit tune.");
                return 1;
            }
            frequencyEdit.SelectionStart = frequencyEdit.TextLength;
            frequencyEdit.SelectionLength = 0;
            frequency.Value = frequency.Maximum - 0.01m;
            if (!PageTune(Keys.PageUp) || frequency.Value != frequency.Maximum ||
                !PageTune(Keys.PageUp) || sentFrequencies.Count != 6) return 57;
            if (frequencyEdit.SelectionLength != frequencyEdit.TextLength) return 59;
            frequency.Value = frequency.Minimum + 0.01m;
            if (!PageTune(Keys.PageDown) || frequency.Value != frequency.Minimum ||
                !PageTune(Keys.PageDown) || sentFrequencies.Count != 7) return 58;
            frequencyEdit.SelectedText = "98";
            // A hidden form cannot PerformClick, so invoke the same click handler directly.
            typeof(Button).GetMethod("OnClick", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(tuning.AcceptButton, [EventArgs.Empty]);
            if (sentFrequencies.Last() != 98m) return 62;
            if (frequencyEdit.SelectionLength != frequencyEdit.TextLength) return 60;
            frequency.UpButton();
            frequencyEdit.SelectedText = "101";
            if (frequency.Value != 101m) return 61;
        }
        using (var stream = new MemoryStream())
        using (var kiwi = new KiwiAudio(new FmdxConnection(
            System.Net.WebSockets.WebSocket.CreateFromStream(stream, false, null, TimeSpan.Zero), stream),
            new KiwiBand(0.001m, 30m), sample.Address))
        using (var options = ResultDialog.KiwiBandwidth(kiwi, () => { }, CancellationToken.None))
        {
            var labels = options.Controls.OfType<TableLayoutPanel>().Single().Controls.OfType<Label>().ToArray();
            if (!labels.Any(label => label.Text == "&Status:") || labels.Count(label => Control.IsMnemonic('u', label.Text)) != 1)
            {
                Console.Error.WriteLine("Listening status and Upper cutoff need distinct access keys.");
                return 1;
            }
            if (options.AcceptButton is not Button { Text: "&Apply Bandwidth", DialogResult: DialogResult.None } apply ||
                apply.AccessibilityObject.KeyboardShortcut != "Enter" ||
                options.CancelButton is not Button { Text: "Close", DialogResult: DialogResult.Cancel } close ||
                close.AccessibilityObject.KeyboardShortcut != "Esc")
            {
                Console.Error.WriteLine("Kiwi listening options must expose Enter for Apply Bandwidth and Escape for Close.");
                return 1;
            }
            var cutoffs = options.Controls.OfType<TableLayoutPanel>().Single().Controls.OfType<NumericUpDown>().ToArray();
            if (cutoffs.Length != 2) return 1;
            foreach (var (cutoff, index) in cutoffs.Select((field, index) => (field, index)))
            {
                cutoff.Minimum = -KiwiPassband.MaximumCutoffHz;
                cutoff.Maximum = KiwiPassband.MaximumCutoffHz;
                cutoff.Value = index == 0 ? -3500 : 3500;
                var edit = cutoff.Controls.OfType<TextBox>().Single();
                edit.SelectionStart = edit.TextLength;
                edit.SelectionLength = 0;
                options.ActiveControl = cutoff;
                if (edit.SelectionLength != edit.TextLength)
                {
                    Console.Error.WriteLine("Entering a Kiwi cutoff field must select its existing value for replacement.");
                    return 1;
                }
                edit.SelectedText = index == 0 ? "-2200" : "2200";
                if (cutoff.Value != (index == 0 ? -2200 : 2200))
                {
                    Console.Error.WriteLine("Typing a new Kiwi cutoff must replace the old value.");
                    return 1;
                }
            }
        }
        FmdxReceiver other = new("Other receiver", "Other city", "US", "United States",
            new Uri("http://kiwi.example.org:8073/"), new KiwiBand(0.001m, 30m));
        using (var tuning = ResultDialog.TuneFmReceiver(other, 0.531m, () => { }, 0, _ => { },
            value => Task.FromResult(("Tuned.", true)), automaticStep: (_, _) => 9))
        {
            var grid = tuning.Controls.OfType<TableLayoutPanel>().Single();
            var step = grid.Controls.OfType<ComboBox>().Single();
            var frequency = grid.Controls.OfType<NumericUpDown>().Single();
            if (step.SelectedItem is not "Automatic" || step.FindStringExact("9 kHz") < 0) return 1;
            frequency.UpButton();
            if (frequency.Value != 0.540m) return 1;
            step.SelectedIndex = step.FindStringExact($"{12.5m} kHz");
            if (step.SelectedIndex < 0) return 1;
            frequency.UpButton();
            if (frequency.Value != 0.5525m) return 1;
        }
        using (var tuning = ResultDialog.TuneFmReceiver(other, 5m, () => { }, 0, _ => { },
            value => Task.FromResult(("Tuned.", true))))
        using (var nested = new FrequencyBrowser(new KiwiBand(0.001m, 30m), [KiwiMode.AM, KiwiMode.USB],
            _ => Task.FromResult("Tuned."), () => { }, checkUpdates: false))
        {
            bool orphaned = false;
            bool switched = true;
            var showPlayer = tuning.AddNowPlaying(() => OpenReceiverPlayer(tuning));
            using var deadline = new System.Windows.Forms.Timer { Interval = 500 };
            deadline.Tick += (_, _) =>
            {
                deadline.Stop();
                orphaned = true;
                nested.Close();
            };
            tuning.Opacity = nested.Opacity = 0;
            tuning.Shown += (_, _) => tuning.BeginInvoke(() =>
            {
                openTuner = tuning;
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    showPlayer.PerformClick();
                    var current = playerView;
                    showPlayer.PerformClick();
                    switched &= current != null && current == playerView && current.Owner == tuning;
                    current?.Tune();
                    switched &= playerView == null && tuning.Visible;
                }
                openTuner = null;
                nested.Shown += (_, _) => nested.BeginInvoke(() =>
                {
                    deadline.Start();
                    CloseTuning(tuning);
                });
                nested.ShowDialog(tuning);
                deadline.Stop();
            });
            tuning.ShowDialog();
            if (orphaned) return 51;
            if (!switched) return 53;
        }
        var browseFolder = Path.Combine(Path.GetTempPath(), "StreamSift-frequency-" + Guid.NewGuid().ToString("N"));
        try
        {
            for (int pass = 0; pass < 3; pass++)
            {
                using var sampleBrowser = new FrequencyBrowser(new KiwiBand(0.001m, 30m), [KiwiMode.AM, KiwiMode.USB],
                    _ => Task.FromResult("Test"), () => { }, checkUpdates: false, settingsFolder: browseFolder, country: "Germany", dial: 7.8781m, mode: "USB");
                var local = sampleBrowser.Controls.OfType<TableLayoutPanel>().Single().Controls.OfType<FlowLayoutPanel>()
                    .SelectMany(panel => panel.Controls.OfType<CheckBox>()).Single(box => Control.IsMnemonic('r', box.Text));
                var frequencyRows = sampleBrowser.Controls.OfType<TableLayoutPanel>().Single().Controls.OfType<ListBox>().Single().Items.Cast<FrequencyEntry>();
                if (sampleBrowser.ActiveControl is not ListBox { SelectedItem: FrequencyEntry { Dial: 7.8781m } }) return 49;
                if (local.Checked != (pass != 1) || !frequencyRows.Any() || frequencyRows.All(row => row.Country == "Germany") != local.Checked) return 48;
                if (pass != 2) local.Checked = !local.Checked;
                var preview = sampleBrowser.Controls.OfType<TableLayoutPanel>().Single().Controls.OfType<FlowLayoutPanel>()
                    .SelectMany(panel => panel.Controls.OfType<CheckBox>()).Single(box => Control.IsMnemonic('b', box.Text));
                if (preview.Checked != (pass == 1)) return 47;
                if (pass != 2) preview.Checked = !preview.Checked;
            }
        }
        finally
        {
            if (Directory.Exists(browseFolder))
            {
                File.Delete(Path.Combine(browseFolder, "TuneAsIBrowse.txt"));
                File.Delete(Path.Combine(browseFolder, "ReceiverCountryOnly.txt"));
                Directory.Delete(browseFolder);
            }
        }
        FrequencyEntry? requested = null;
        int directoryChecks = 0;
        using (var browser = new FrequencyBrowser(new KiwiBand(0.001m, 30m), [KiwiMode.AM, KiwiMode.USB],
            row => { requested = row; return Task.FromResult("Test"); }, () => { }, checkUpdates: false,
            manualCheck: () => { directoryChecks++; return Task.FromResult("Up to date."); }))
        {
            var grid = browser.Controls.OfType<TableLayoutPanel>().Single();
            var search = grid.Controls.OfType<TextBox>().Single(field => !field.ReadOnly);
            var list = grid.Controls.OfType<ListBox>().Single();
            search.Text = "7880 Germany";
            if (list.Items.Count == 0 || !grid.Controls.OfType<Label>().Any(label => Control.IsMnemonic('l', label.Text))) return 41;
            browser.Show();
            if (((Button)browser.CancelButton!).AccessibilityObject.KeyboardShortcut != "Esc") return 173;
            var command = typeof(FrequencyBrowser).GetMethod("ProcessCmdKey",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            command.Invoke(browser, [new Message(), Keys.Alt | Keys.L]);
            if (browser.ActiveControl != list) return 42;
            var priorFrequency = list.SelectedItem;
            command.Invoke(browser, [new Message(), Keys.Alt | Keys.D]);
            if (browser.ActiveControl is not TextBox { ReadOnly: true, AccessibleName: "Frequency details" } ||
                list.SelectedItem != priorFrequency || requested != null) return 174;
            command.Invoke(browser, [new Message(), Keys.Alt | Keys.L]);
            command.Invoke(browser, [new Message(), Keys.F5]);
            command.Invoke(browser, [new Message { LParam = new IntPtr(1 << 30) }, Keys.F5]);
            if (directoryChecks != 1 || requested != null || browser.ActiveControl != list ||
                list.SelectedItem != priorFrequency || search.Text != "7880 Germany") return 172;
            browser.AcceptButton!.PerformClick();
            command.Invoke(browser, [new Message(), Keys.F3]);
            if (browser.ActiveControl != search) return 43;
            if (search.SelectedText != "7880 Germany") return 44;
            if (requested?.Dial != 7.8781m || requested.Mode != "USB") return 45;
            browser.Close();
        }
        var sentModes = new List<(decimal Frequency, KiwiMode Mode)>();
        using (var tuning = ResultDialog.TuneFmReceiver(other, 7.173m, () => { }, 0, _ => { },
            value => Task.FromResult(($"Tuned to {value} MHz.", true)),
            kiwiMode: KiwiMode.AM, applyKiwiMode: (value, mode) =>
            {
                sentModes.Add((value, mode));
                return Task.FromResult(mode == KiwiMode.LSB ? ("Mode request failed.", false) :
                    ($"Tuning sent for {value:0.######} MHz, {mode}.", true));
            }, readSignal: () => null, openListeningOptions: _ => { }))
        {
            var grid = tuning.Controls.OfType<TableLayoutPanel>().Single();
            var mode = grid.Controls.OfType<ComboBox>().Single(field => field.AccessibleName == "Demodulation mode");
            var more = grid.Controls.OfType<Button>().Single(button => Control.IsMnemonic('m', button.Text));
            var directory = grid.Controls.OfType<Button>().Single(button => Control.IsMnemonic('r', button.Text));
            if (grid.GetRow(more) != grid.GetRow(directory) + 1 || more.TabIndex != directory.TabIndex + 2)
            {
                Console.Error.WriteLine("Frequency Directory and More tuning options must be adjacent in visual and Tab order.");
                return 46;
            }
            if (!Control.IsMnemonic('m', more.Text) || !tuning.HelpFor(more).Contains("Alt+M", StringComparison.Ordinal))
                return 32;
            var status = grid.Controls.OfType<TextBox>().Single(field => field.Name == "TunerStatus");
            mode.SelectedItem = nameof(KiwiMode.QAM);
            if (status.Text != "Mode set to QAM.")
            {
                Console.Error.WriteLine("A mode-only tune must not report the unchanged frequency.");
                return 32;
            }
            mode.SelectedItem = nameof(KiwiMode.LSB);
            if (status.Text != "Mode request failed.")
            {
                Console.Error.WriteLine($"A failed mode request must remain visible. Got: {status.Text}");
                return 32;
            }
            var frequency = grid.Controls.OfType<NumericUpDown>().Single();
            frequency.Text = 7.2m.ToString(System.Globalization.CultureInfo.CurrentCulture);
            mode.SelectedItem = nameof(KiwiMode.USB);
            if (!sentModes.SequenceEqual(new[] { (7.173m, KiwiMode.QAM), (7.173m, KiwiMode.LSB), (7.2m, KiwiMode.USB) }) ||
                !status.Text.StartsWith($"Tuning sent for {7.2m:0.######} MHz, USB.", StringComparison.Ordinal))
            {
                Console.Error.WriteLine($"A changed frequency must still be sent and reported. Got: {status.Text}");
                return 32;
            }
        }
        FmdxReceiver? playing = null;
        var savedReceivers = new HashSet<Uri> { other.Address };
        Uri? websiteOpened = null;
        int tuneRequests = 0;
        using (var picker = ResultDialog.FmReceiverPicker([sample, other], () => { }, (_, _, _) => { },
            (_, _, _) => { tuneRequests++; return Task.CompletedTask; }, receiver => receiver == playing, out Action refreshTuning,
            playing: () => playing?.Address, initial: new("receiver", new(null, null, FmReceiverOrder.NameDescending), sample.Address),
            saveFavourite: (receiver, _) => { if (!savedReceivers.Add(receiver.Address)) savedReceivers.Remove(receiver.Address); },
            isFavourite: receiver => savedReceivers.Contains(receiver.Address),
            openWebsite: (_, receiver, _) => websiteOpened = receiver.Address))
        {
            var grid = picker.Controls.OfType<TableLayoutPanel>().Single();
            var filter = grid.Controls.OfType<TextBox>().Single(field => !field.ReadOnly);
            var notes = grid.Controls.OfType<TextBox>().Single(field => field.ReadOnly);
            if (notes.Text != sample.Notes || !notes.TabStop || notes.AccessibleName != "Receiver notes") return 1;
            var receiverList = grid.Controls.OfType<ListBox>().Single();
            var playReceiver = (Button)picker.AcceptButton!;
            var receiverButtons = playReceiver.Parent!;
            if (receiverButtons.Controls.OfType<Button>().Any(button =>
                picker.HelpFor(button) == picker.HelpFor(filter) || picker.HelpFor(button).StartsWith("Tab moves")))
            {
                Console.Error.WriteLine("Each receiver action needs its own F1 help.");
                return 1;
            }
            var website = receiverButtons.Controls.OfType<Button>().SingleOrDefault(button => button.Text == "Open receiver &website");
            if (website == null || !website.Enabled || !picker.HelpFor(website).Contains("Alt+Enter", StringComparison.Ordinal))
            {
                Console.Error.WriteLine("The receiver picker must offer Open Receiver Website and document its keyboard shortcut.");
                return 1;
            }
            var randomReceiver = receiverButtons.Controls.OfType<Button>().Single(button => button.Text == "Play ran&dom");
            var playerAction = picker.AddNowPlaying(() => { });
            if (playerAction.AccessibilityObject.KeyboardShortcut != "Ctrl+P" ||
                !picker.HelpFor(playerAction).Contains("Ctrl+P", StringComparison.Ordinal)) return 52;
            var cancelAction = (Button)picker.CancelButton!;
            if (receiverButtons.GetNextControl(playReceiver, true) != randomReceiver ||
                receiverButtons.Controls.OfType<Button>().Any(button => button != cancelAction && button.TabIndex >= cancelAction.TabIndex) ||
                receiverButtons.Controls.GetChildIndex(cancelAction) != receiverButtons.Controls.Count - 1)
            {
                Console.Error.WriteLine("The receiver picker must place Play Random after Play and Cancel last in both Tab order and layout.");
                return 31;
            }
            if (filter.Text != "receiver" || receiverList.Items[0] as FmdxReceiver != other ||
                receiverList.SelectedItem as FmdxReceiver != sample) return 1;
            var mnemonicLabels = grid.Controls.OfType<Label>().Select(label => label.Text)
                .Concat(playReceiver.Parent!.Controls.OfType<Button>().Select(button => button.Text));
            if ("ABCDEFGHIJKLMNOPQRSTUVWXYZ".Any(key => mnemonicLabels.Count(label => Control.IsMnemonic(key, label)) > 1))
            {
                Console.Error.WriteLine("FM receiver picker access keys must be unique.");
                return 1;
            }
            _ = filter.Handle;
            _ = receiverList.Handle;
            var processKey = typeof(ResultDialog).GetMethod("ProcessCmdKey",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            bool Press(Keys keys) => (bool)processKey.Invoke(picker, [new Message(), keys])!;
            var favouriteButton = receiverButtons.Controls.OfType<Button>().Single(button => button.Text == "Add to Favour&ites");
            if (favouriteButton.AccessibilityObject.KeyboardShortcut != "Ctrl+D" ||
                !Press(Keys.Control | Keys.D) || favouriteButton.Text != "Remove from Favour&ites" ||
                !Press(Keys.Control | Keys.D) || favouriteButton.Text != "Add to Favour&ites" ||
                !savedReceivers.SetEquals([other.Address]))
            {
                Console.Error.WriteLine("The receiver favourite command must toggle and preserve other receivers.");
                return 1;
            }
            filter.Select(filter.TextLength, 0);
            if (!Press(Keys.F3) || filter.SelectionLength != filter.TextLength) return 1;
            if (!Press(Keys.Control | Keys.T) || tuneRequests != 0) return 1;
            if (playReceiver.Text != "Play receiver")
            {
                Console.Error.WriteLine("Tune must be disabled before a receiver starts playing.");
                return 1;
            }
            playing = sample;
            refreshTuning();
            if (playReceiver.Text != "Tune receiver")
            {
                Console.Error.WriteLine("Tune must become available when the selected receiver starts playing.");
                return 1;
            }
            if (!Press(Keys.Control | Keys.T) || tuneRequests != 1) return 1;
            receiverList.SelectedItem = other;
            if (favouriteButton.Text != "Remove from Favour&ites") return 1;
            refreshTuning();
            if (receiverList.SelectedItem as FmdxReceiver != other) return 1;
            playing = other;
            refreshTuning();
            playing = sample;
            refreshTuning();
            if (receiverList.SelectedItem as FmdxReceiver != sample)
            {
                Console.Error.WriteLine("Receiver selection must follow a new playing address.");
                return 1;
            }
            receiverList.SelectedItem = other;
            if (notes.TabStop || notes.Text != "No notes supplied.") return 1;
            if (playReceiver.Text != "Play receiver") return 1;
            if (!Press(Keys.Control | Keys.T) || tuneRequests != 1) return 1;
            typeof(Button).GetMethod("OnClick", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(website, [EventArgs.Empty]);
            if (websiteOpened != other.Address)
            {
                Console.Error.WriteLine("Open Receiver Website must open the highlighted receiver's page.");
                return 1;
            }
            receiverList.SelectedItem = sample;
            if (playReceiver.Text != "Tune receiver") return 1;
            playing = null;
            refreshTuning();
            if (playReceiver.Text != "Play receiver") return 1;
            filter.Text = "hidden result";
            if (receiverList.Items.Count != 0 || playReceiver.Enabled || website.Enabled)
            {
                Console.Error.WriteLine("The FM receiver picker must disable Play and Open Receiver Website when there are no matches.");
                return 1;
            }
            filter.Text = "United Kingdom";
            if (receiverList.Items.Count != 1 || !playReceiver.Enabled || receiverList.SelectedItem as FmdxReceiver != sample ||
                filter.AccessibilityObject.Name != "Filter radio receivers" ||
                receiverList.AccessibilityObject.Name != "Radio receivers" ||
                receiverList.AccessibilityObject.Role != AccessibleRole.List ||
                playReceiver.Text != "Play receiver" || playReceiver.AccessibilityObject.KeyboardShortcut != "Enter" ||
                playReceiver.DialogResult != DialogResult.None ||
                picker.CancelButton is not Button { Text: "Cancel", DialogResult: DialogResult.Cancel } cancelReceiver ||
                cancelReceiver.AccessibilityObject.KeyboardShortcut != "Esc" ||
                playReceiver.Parent != cancelReceiver.Parent || playReceiver.TabIndex >= cancelReceiver.TabIndex ||
                receiverList.TabIndex >= playReceiver.Parent!.TabIndex ||
                !picker.HelpFor(filter).Contains("Down Arrow", StringComparison.Ordinal))
            {
                Console.Error.WriteLine($"FM receiver picker: {receiverList.Items.Count} matches, " +
                    $"Play enabled: {playReceiver.Enabled}, filter name: '{filter.AccessibilityObject.Name}', " +
                    $"list name: '{receiverList.AccessibilityObject.Name}', role: {receiverList.AccessibilityObject.Role}.");
                return 1;
            }
        }
        var helpItems = MainMenuStrip!.Items.OfType<ToolStripMenuItem>().Single(menu => menu.Text == "&Help")
            .DropDownItems.OfType<ToolStripMenuItem>().ToArray();
        bool duplicateHelpMnemonic = "ABCDEFGHIJKLMNOPQRSTUVWXYZ".Any(key =>
            helpItems.Count(item => Control.IsMnemonic(key, item.Text ?? "")) > 1);
        if (!helpItems.Any(item => item.Text == "&About" && item.ShortcutKeys == Keys.None) ||
            !helpItems.Any(item => item.Text == "&Version history..." && item.ShortcutKeys == Keys.None) ||
            duplicateHelpMnemonic)
        {
            Console.Error.WriteLine("Help menu must have unique mnemonics, with A for About and V for Version history.");
            return 2;
        }
        if (!string.Equals(results.AccessibilityObject.KeyboardShortcut, "Alt+R", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(details.AccessibilityObject.KeyboardShortcut, "Alt+D", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(status.AccessibilityObject.KeyboardShortcut, "Alt+S", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine($"Mnemonic bindings: website '{url.AccessibilityObject.KeyboardShortcut}', streams '{results.AccessibilityObject.KeyboardShortcut}', details '{details.AccessibilityObject.KeyboardShortcut}', status '{status.AccessibilityObject.KeyboardShortcut}'.");
            return 2;
        }
        var page = url.Parent!;
        var panel = page.Parent!;
        var buttons = find.Parent!;
        bool ok = buttons.Parent == page && browseReceivers.Parent == buttons && browseGenres.Parent == buttons && cancel.Parent == buttons &&
            page.Controls.GetChildIndex(url) < page.Controls.GetChildIndex(buttons) &&
            url.TabIndex < buttons.TabIndex && find.TabIndex < browseReceivers.TabIndex &&
            browseReceivers.TabIndex < browseGenres.TabIndex && browseGenres.TabIndex < cancel.TabIndex &&
            page.TabIndex < results.TabIndex && results.TabIndex < details.TabIndex && details.TabIndex < status.TabIndex &&
            results.Parent == panel && details.Parent == panel && !details.MultiSelect && status.ReadOnly &&
            results.AccessibilityObject.Name == "Results" && url.AccessibilityObject.Name == "Web address, station or podcast" &&
            url.DropDownStyle == ComboBoxStyle.DropDown && url.MaxDropDownItems == SearchHistory.Capacity &&
            !clearHistoryCommand.Enabled && url.Items.Count == 0 &&
            find.AccessibilityObject.KeyboardShortcut == "Ctrl+Enter" && cancel.AccessibilityObject.KeyboardShortcut == "Esc" &&
            browseReceivers.AccessibilityObject.Name == "Radio Receivers" && browseReceivers.AccessibilityObject.KeyboardShortcut == "Ctrl+M" &&
            browseGenres.AccessibilityObject.Name == "Browse genres..." && browseGenres.AccessibilityObject.KeyboardShortcut == "Ctrl+G" &&
            IsSearchKey(Keys.Enter, true) && !IsSearchKey(Keys.Enter, false) &&
            IsSearchKey(Keys.Control | Keys.Enter, false) && StreamList.PreviewsStream(Keys.Enter) && !StreamList.OpensMenu(Keys.Enter) &&
            StreamList.OpensMenu(Keys.Apps) && StreamList.OpensMenu(Keys.Shift | Keys.F10) &&
            StreamList.CopiesStream(Keys.Control | Keys.C) && !StreamList.CopiesStream(Keys.Control | Keys.Shift | Keys.C) &&
            StreamList.SelectsAll(Keys.Control | Keys.A) && !StreamList.SelectsAll(Keys.Alt | Keys.A) &&
            copyCommand.ShortcutKeys == Keys.None && updateCommand.ShortcutKeys == (Keys.Shift | Keys.F1) &&
            preferencesCommand.ShortcutKeys == (Keys.Control | Keys.Oemcomma) &&
            browserCommand.ShortcutKeys == (Keys.Control | Keys.Shift | Keys.Enter) &&
            directoryCommand.ShortcutKeys == (Keys.Control | Keys.Shift | Keys.D) &&
            genresCommand.ShortcutKeys == (Keys.Control | Keys.G) && genresCommand.OwnerItem?.Text == "&Actions" &&
            streamsCommand.ShortcutKeys == (Keys.Alt | Keys.R) && streamsCommand.ShortcutKeyDisplayString == "Alt+R" &&
            detailsCommand.ShortcutKeys == (Keys.Alt | Keys.D) && detailsCommand.ShortcutKeyDisplayString == "Alt+D" &&
            statusCommand.ShortcutKeys == (Keys.Alt | Keys.S) && statusCommand.ShortcutKeyDisplayString == "Alt+S" &&
            filterCommand.ShortcutKeys == (Keys.Control | Keys.L) && findResultCommand.ShortcutKeys == (Keys.Control | Keys.F) &&
            nextResultCommand.ShortcutKeys == Keys.F3 && previousResultCommand.ShortcutKeys == (Keys.Shift | Keys.F3) &&
            refreshCommand.ShortcutKeys == Keys.F5 && !refreshCommand.Enabled &&
            StreamList.OpensBrowser(Keys.Alt | Keys.Enter) && openBrowserCommand.ShortcutKeyDisplayString == "Alt+Enter" &&
            openFolderCommand.Enabled && openFolderCommand.ShortcutKeys == (Keys.Control | Keys.Shift | Keys.O) &&
            openFolderCommand.Owner!.Items.OfType<ToolStripMenuItem>().Any(item =>
                item.Text == "Open &recordings folder" && item.ShortcutKeys == (Keys.Control | Keys.Shift | Keys.N)) &&
            foobarCommand.ShortcutKeys == (Keys.Control | Keys.Shift | Keys.F) &&
            StreamList.OpensDefaultPlayer(Keys.Shift | Keys.Enter) && !StreamList.OpensMenu(Keys.Shift | Keys.Enter) &&
            !StreamList.PreviewsStream(Keys.Shift | Keys.Enter) && previewCommand.Text == "Pla&y result" &&
            previewCommand.ShortcutKeyDisplayString == "Enter";
        using var playerFixture = new PlayerWindow(this);
        playerFixture.RefreshPlayer();
        var playerActions = playerFixture.Controls.OfType<TableLayoutPanel>().Single()
            .Controls.OfType<FlowLayoutPanel>().SelectMany(row => row.Controls.OfType<Button>()).ToArray();
        foreach (var (label, shortcut) in new[] { ("Schedule recording...", "Ctrl+H"), ("&Tune...", "Ctrl+T") })
        {
            var action = playerActions.Single(button => button.Text == label);
            if (!string.IsNullOrEmpty(action.AccessibilityObject.Description) ||
                action.AccessibilityObject.KeyboardShortcut != shortcut || !ContextGuide.NowPlaying.Contains(shortcut)) return 54;
        }
        var playerControls = playerFixture.Controls.OfType<TableLayoutPanel>().Single().Controls.OfType<FlowLayoutPanel>()
            .SelectMany(row => row.Controls.Cast<Control>()).Concat(playerFixture.Controls.OfType<TableLayoutPanel>().Single()
            .Controls.OfType<TableLayoutPanel>().Single().Controls.OfType<TrackBar>()).ToArray();
        var playerHelp = playerControls.Select(playerFixture.HelpFor).ToArray();
        if (playerHelp.Length != 11 || playerHelp.Any(text => string.IsNullOrWhiteSpace(text) || text == ContextGuide.NowPlaying) ||
            playerHelp.Distinct().Count() != playerHelp.Length) return 55;
        ok &= ((Button)playerFixture.CancelButton!).AccessibilityObject.KeyboardShortcut == "Esc" &&
            playerFixture.Controls.OfType<TableLayoutPanel>().Single().Controls.OfType<TableLayoutPanel>().Single()
                .Controls.OfType<TrackBar>().Any(bar => bar.AccessibleName == "Playback volume" && bar.Maximum == 100);
        using var preferencesFixture = new PreferencesDialog(new Preferences(MediaPlayer: PlayerChoice.Foobar2000), () => { },
            () => PlaylistsAndFavouritesFolder, ChangePlaylistsAndFavouritesFolder, parent => SyncSharedFavourites(parent));
        ok &= preferencesFixture.CheckControls();
        using var customPreferences = new PreferencesDialog(new Preferences(MediaPlayer: PlayerChoice.Custom,
            CustomPlayerPath: Path.Combine(AppContext.BaseDirectory, "Portable Player", "Player.exe")), () => { },
            () => PlaylistsAndFavouritesFolder, ChangePlaylistsAndFavouritesFolder, parent => SyncSharedFavourites(parent));
        ok &= customPreferences.CheckControls();
        var origin = new Uri("https://example.com/");
        using (var genres = ResultDialog.GenrePicker("  Afrobeats  ", OpenManual, out var readGenre))
        {
            var grid = (TableLayoutPanel)genres.Controls[0];
            var list = grid.Controls.OfType<ListBox>().Single();
            var filter = grid.Controls.OfType<TextBox>().Single();
            var search = (Button)genres.AcceptButton!;
            _ = list.Handle;
            var original = readGenre();
            var rejected = RadioGenres.Names.Where(name => !SearchSequence.CanSearchStation(name)).ToArray();
            bool inlineSearch = search.Parent == grid && grid.GetRow(search) == grid.GetRow(filter) &&
                grid.GetColumn(search) == grid.GetColumn(filter) + 1 &&
                filter.TabIndex < search.TabIndex && search.TabIndex < list.TabIndex;
            if (!inlineSearch) Console.Error.WriteLine("Genre Search must follow the filter on the same row and precede the list.");
            bool searchHelp = genres.HelpFor(search).StartsWith("Search for live stations in the selected genre.", StringComparison.Ordinal) &&
                genres.HelpFor(filter).StartsWith("Type part of a genre name.", StringComparison.Ordinal) &&
                genres.HelpFor(list).StartsWith("Use the arrow keys or type the first few letters", StringComparison.Ordinal);
            if (!searchHelp) Console.Error.WriteLine("Genre Search, the filter and the list need separate F1 help.");
            bool genreControls = genres.Text == "Browse genres" && list.AccessibilityObject.Name == "Radio genres" &&
                list.AccessibilityObject.Role == AccessibleRole.List && list.Items.Cast<string>().SequenceEqual(RadioGenres.Names) &&
                filter.AccessibilityObject.Name == "Filter genres" && inlineSearch && searchHelp &&
                list.TabIndex < grid.Controls.OfType<FlowLayoutPanel>().Single().TabIndex &&
                genres.AcceptButton is ShortcutButton { Text: "Search", ShortcutText: "Enter", DialogResult: DialogResult.OK } &&
                genres.CancelButton is ShortcutButton { Text: "Cancel", ShortcutText: "Esc", DialogResult: DialogResult.Cancel } &&
                original == "Afrobeats" && rejected.Length == 0;
            var footer = grid.Controls.OfType<FlowLayoutPanel>().Single();
            var receiverButton = footer.Controls.OfType<Button>().FirstOrDefault(control => control.DialogResult == DialogResult.Yes);
            bool receiverRoute = receiverButton is { Text: "Radio &receivers" } && genres.CancelButton is Control cancel &&
                footer.Controls.GetChildIndex(receiverButton) < footer.Controls.GetChildIndex(cancel) &&
                receiverButton.TabIndex < cancel.TabIndex;
            if (!receiverRoute) Console.Error.WriteLine("Radio receivers must follow the genre list and precede Cancel.");
            genreControls &= receiverRoute;
            list.SelectedIndex = list.FindStringExact("Afrobeat");
            genreControls &= readGenre() == "Afrobeat";
            filter.Text = "AFROBEATS";
            genreControls &= list.Items.Cast<string>().SequenceEqual(["Afrobeats"]) && readGenre() == "Afrobeats";
            filter.Text = "forro";
            genreControls &= list.Items.Cast<string>().SequenceEqual(["Forró"]) && readGenre() == "Forró";
            filter.Text = "Drum & Bass";
            genreControls &= list.Items.Cast<string>().SequenceEqual(["Drum and Bass"]);
            filter.Text = "no matching genre";
            genreControls &= list.Items.Count == 0 && genres.AcceptButton is Button { Enabled: false };
            filter.Clear();
            genreControls &= list.Items.Count == RadioGenres.Names.Count && genres.AcceptButton is Button { Enabled: true };
            if (!genreControls) Console.Error.WriteLine($"Genre picker role {list.AccessibilityObject.Role}, " +
                $"name '{list.AccessibilityObject.Name}', count {list.Items.Count}, initial '{original}', " +
                $"selection '{readGenre()}', rejected genres [{string.Join(", ", rejected)}].");
            ok &= genreControls;
        }
        var radioFilter = new Station("Filter fixture", origin, "MP3", 192, origin, false);
        using var filterFixture = ResultDialog.Filter([radioFilter, radioFilter with { Format = "AAC", Listeners = 0 }],
            new ResultView("MP3"), () => { }, out var readFilter);
        var filterFields = filterFixture.Controls[0].Controls.OfType<ComboBox>().ToArray();
        ok &= filterFields.Length == 2 && filterFields[0].AccessibilityObject.Name == "Format" &&
            filterFields[0].Items.Cast<string>().SequenceEqual(["All formats", "AAC", "MP3"]) &&
            filterFields[1].AccessibilityObject.Name == "Sort by" && filterFields[1].Items.Contains("Listeners, most first") &&
            readFilter() == new ResultView("MP3") && filterFixture.AcceptButton is ShortcutButton { Text: "Apply", ShortcutText: "Enter" } &&
            filterFixture.CancelButton is ShortcutButton { Text: "Cancel", ShortcutText: "Esc" };
        using var uncounted = ResultDialog.Filter([radioFilter], default, () => { }, out _);
        ok &= !uncounted.Controls[0].Controls.OfType<ComboBox>().Last().Items.Contains("Listeners, most first");
        var dated = radioFilter with { IsTrack = true, DateModified = new DateTime(2020, 1, 1), FileSizeBytes = 100 };
        using var trackFilter = ResultDialog.Filter([dated], new ResultView(Order: ResultOrder.FileSizeAscending), () => { }, out var readTrackFilter);
        var trackSort = trackFilter.Controls[0].Controls.OfType<ComboBox>().Last();
        ok &= trackSort.Items.Cast<string>().SequenceEqual(["Listed order", "Track name, A to Z", "Track name, Z to A",
            "Date modified, newest first", "Date modified, oldest first", "File size, largest first", "File size, smallest first"]) &&
            readTrackFilter().Order == ResultOrder.FileSizeAscending;
        using var findFixture = ResultDialog.Find("", () => { }, out var readFind);
        var findField = findFixture.Controls[0].Controls.OfType<TextBox>().Single();
        ok &= findField.AccessibilityObject.Name == "Find what" && !((Button)findFixture.AcceptButton!).Enabled;
        findField.Text = "  Chill ";
        ok &= readFind() == "Chill" && ((Button)findFixture.AcceptButton!).Enabled;
        var shortcuts = MainMenuStrip!.Items.OfType<ToolStripMenuItem>()
            .SelectMany(item => item.DropDownItems.OfType<ToolStripMenuItem>())
            .Select(item => item.ShortcutKeys).Where(keys => keys != Keys.None).ToArray();
        var fmMenuItems = genresCommand.OwnerItem is ToolStripMenuItem actionsMenu
            ? actionsMenu.DropDownItems.OfType<ToolStripMenuItem>().ToArray()
            : [];
        var browseFm = fmMenuItems.Single(item => item.Text?.Replace("&", "", StringComparison.Ordinal) == "Browse remote receivers...");
        bool fmMenuShortcut = browseFm.ShortcutKeys == (Keys.Control | Keys.M) &&
            Control.IsMnemonic('M', browseFm.Text!) && fmMenuItems.Count(item => Control.IsMnemonic('M', item.Text ?? "")) == 1;
        if (!fmMenuShortcut) Console.Error.WriteLine("Browse remote receivers needs a unique Actions mnemonic and Ctrl+M.");
        ok &= fmMenuShortcut;
        bool playerInitiallyHidden = !nowPlaying.Enabled && !nowPlaying.TabStop;
        SetNowPlayingAvailability(true);
        ok &= playerInitiallyHidden && nowPlaying.TabStop && nowPlaying.Enabled &&
            nowPlaying.AccessibilityObject.KeyboardShortcut == "Ctrl+P" &&
            nowPlaying.Parent!.GetNextControl(tuneReceiver, true) == nowPlaying && help[nowPlaying].Contains("Ctrl+P");
        SetNowPlayingAvailability(false);
        ok &= !nowPlaying.Enabled && !nowPlaying.TabStop;
        bool tuneInitiallyUnavailable = !tuneReceiver.Enabled && !tuneReceiver.TabStop && !tuneFmCommand.Enabled;
        SetTuneAvailability(true);
        bool tuneKeyboard = tuneReceiver.Enabled && tuneReceiver.TabStop && tuneFmCommand.Enabled &&
            panel.GetNextControl(status, true) == tuneReceiver.Parent && tuneReceiver.Parent!.GetNextControl(null, true) == tuneReceiver &&
            tuneReceiver.AccessibilityObject.Name == "Tune receiver" &&
            tuneReceiver.AccessibilityObject.KeyboardShortcut == "Ctrl+T" &&
            tuneFmCommand.ShortcutKeys == (Keys.Control | Keys.T) && Control.IsMnemonic('T', tuneReceiver.Text);
        if (!tuneKeyboard)
            Console.Error.WriteLine($"Tune button enabled {tuneReceiver.Enabled}, menu enabled {tuneFmCommand.Enabled}, " +
                $"tab {tuneReceiver.TabIndex} after status {status.TabIndex}, accessible name '{tuneReceiver.AccessibilityObject.Name}', " +
                $"shortcut '{tuneReceiver.AccessibilityObject.KeyboardShortcut}', menu shortcut {tuneFmCommand.ShortcutKeys}.");
        SetTuneAvailability(false);
        if (!tuneInitiallyUnavailable || !tuneKeyboard || tuneReceiver.Enabled || tuneReceiver.TabStop || tuneFmCommand.Enabled)
        {
            Console.Error.WriteLine("Main-window Tune needs Ctrl+T, an accessible name, and a Tab stop after Status only during tunable playback.");
            return 30;
        }
        ok &= shortcuts.Length == shortcuts.Distinct().Count();
        ok &= importFavouritesCommand.ShortcutKeys == (Keys.Control | Keys.Shift | Keys.I) &&
            exportFavouritesCommand.ShortcutKeys == (Keys.Control | Keys.Shift | Keys.E) &&
            randomCommand.OwnerItem?.Text == "&Actions" && !favouriteTool.Enabled && !toolbar.TabStop &&
            toolbar.Parent == this && favouriteTool.ToolTipText?.EndsWith("(Ctrl+D)", StringComparison.OrdinalIgnoreCase) == true;
        bool toolbarWasVisible = showToolbarCommand.Checked;
        var topMenus = MainMenuStrip!.Items.OfType<ToolStripMenuItem>().ToArray();
        ok &= Control.IsMnemonic('I', showFavouritesCommand.OwnerItem?.Text ?? "") &&
            topMenus.Count(item => Control.IsMnemonic('I', item.Text ?? "")) == 1 &&
            !topMenus.Any(item => item.Text?.Replace("&", "", StringComparison.Ordinal) == "View") &&
            showToolbarCommand.OwnerItem == preferencesCommand.OwnerItem &&
            showToolbarCommand.OwnerItem?.Text == "&Options";
        showToolbarCommand.PerformClick();
        ok &= showToolbarCommand.Checked != toolbarWasVisible && preferences.ShowToolbar == showToolbarCommand.Checked;
        showToolbarCommand.PerformClick();
        ok &= showToolbarCommand.Checked == toolbarWasVisible && preferences.ShowToolbar == toolbarWasVisible;
        bool CheckToolStripMenus(ToolStripItemCollection items, string menuName)
        {
            var entries = items.OfType<ToolStripMenuItem>().ToArray();
            bool valid = UniqueMnemonics(entries.Select(item => item.Text ?? ""), menuName);
            foreach (var item in entries)
            {
                if (!string.IsNullOrEmpty(item.ShortcutKeyDisplayString))
                {
                    string caption = (item.Text ?? "").Replace("&", "", StringComparison.Ordinal);
                    if (!string.Equals(item.AccessibilityObject.Name, caption, StringComparison.Ordinal))
                    {
                        Console.Error.WriteLine($"{menuName}: '{caption}' must expose its caption separately from its shortcut.");
                        valid = false;
                    }
                }
                if (item.HasDropDownItems) valid &= CheckToolStripMenus(item.DropDownItems, item.Text ?? "");
            }
            return valid;
        }
        ok &= CheckToolStripMenus(MainMenuStrip.Items, "Menu bar") &&
            CheckToolStripMenus(favouritePlaylists.ContextMenuStrip!.Items, "Favourite playlists context menu");
        var pageUrl = new Uri("https://example.com/");
        var a = new Station("Theme", new Uri(pageUrl, "fallback"), "MP3", 192, pageUrl, false);
        var b = a with { Url = new Uri(pageUrl, "themestream") };
        ok &= DisplayNames([a, b]) is ["Theme (example.com/fallback)", "Theme (example.com/themestream)"] &&
            DisplayNames([a]) is ["Theme"];
        var track = a with { IsTrack = true, Bitrate = null };
        ok &= ResultRow(track, track.Name).Text == "Theme, Track, MP3" &&
            DetailRow.Rows(track, 1)[0].Label == "Track address" &&
            StreamList.MenuItems(false, tracks: true).Any(item => item.Enabled && item.Id == (int)StreamAction.Preview &&
                item.Caption == "&Play selected tracks\tEnter") &&
            !StreamList.MenuItems(false).Any(item => item.Enabled && item.Id == (int)StreamAction.Preview);
        ok &= !results.TabStop && !details.TabStop && status.TabStop && !streamsCommand.Enabled && !detailsCommand.Enabled;
        statusCommand.PerformClick();
        ok &= statusCommand.Enabled && ActiveControl == status && panel.GetNextControl(statusLabel, true) == status;
        _ = results.Handle;
        _ = details.Handle;
        var row = results.Items.Add(ResultRow(a, a.Name));
        ok &= results.Columns.Count == 1 && row.SubItems.Count == 1 && row.Text == "Theme, MP3, 192 kbps" &&
            ResultRow(a with { Bitrate = null }, a.Name).Text == "Theme, MP3" &&
            ResultRow(a with { Listeners = 0 }, a.Name).Text == "Theme, MP3, 192 kbps, 0 listeners" &&
            ResultRow(a with { Listeners = 1 }, a.Name).Text == "Theme, MP3, 192 kbps, 1 listener";
        row.Selected = true;
        UpdateSelection();
        ok &= results.TabStop && details.TabStop && streamsCommand.Enabled && detailsCommand.Enabled;
        detailsCommand.PerformClick();
        ok &= ActiveControl == details && row.Selected && details.SelectedDetail is { Kind: DetailKind.StreamAddress } detail &&
            detail.Value == a.Url.AbsoluteUri && DetailList.ActionFor(Keys.Enter, detail, true) == DetailAction.Search &&
            DetailList.ActionFor(Keys.Alt | Keys.Enter, detail, true) == DetailAction.OpenBrowser &&
            DetailList.ActionFor(Keys.Control | Keys.C, detail, true) == DetailAction.Copy &&
            DetailList.ActionFor(Keys.Enter, detail, false) == null &&
            (details.Items[1].Tag as DetailRow)?.Address == a.FoundOn &&
            DetailList.ActionFor(Keys.Enter, (DetailRow)details.Items[2].Tag!, true) == null;
        streamsCommand.PerformClick();
        ok &= ActiveControl == results && row.Selected;
        row.Selected = false;
        UpdateSelection();
        ok &= results.TabStop && !details.TabStop && streamsCommand.Enabled && !detailsCommand.Enabled;
        var secondRow = results.Items.Add(ResultRow(b, b.Name));
        secondRow.Selected = true;
        SelectAllStreams();
        ok &= results.SelectedItems.Count == 2 && SelectedStreams().SequenceEqual([a, b]) &&
            saveCommand.Enabled && !previewCommand.Enabled && copyCommand.Text == "&Copy addresses" &&
            details.Items.Cast<ListViewItem>().Any(item => item.Text == "Selection: Details for the first of 2 streams");
        secondRow.Focused = true;
        ok &= results.CurrentLine == secondRow.Text;
        var testOrigin = new Uri("https://example.com:9020/song?token=fixture");
        var rows = DetailRow.Rows(a with { Url = testOrigin }, 1);
        ok &= rows[0].Value == testOrigin.AbsoluteUri && rows[0].Server?.AbsoluteUri == "https://example.com:9020/" &&
            rows[1].Server == null && DetailRow.Rows(null, 0).Length == 0;
        var hls = a with { Url = testOrigin, FoundOn = testOrigin, Format = "HLS", IsHls = true };
        var direct = DetailRow.Rows(hls, 2);
        var root = new Uri("https://example.com:9020/");
        var rootRows = DetailRow.Rows(a with { Url = root, FoundOn = root }, 1);
        var playlistDetail = new DetailRow(DetailKind.FoundOn, "Found on", "https://radio.example/list.m3u",
            new Uri("https://radio.example/list.m3u"));
        var saveSource = Keys.Alt | Keys.Shift | Keys.Enter;
        if (DetailList.ActionFor(saveSource, playlistDetail, true) != DetailAction.AddPlaylist ||
            DetailList.ActionFor(saveSource, direct[1], true) != null ||
            DetailList.MenuItems(playlistDetail, true).Count(item => item.Id == (int)DetailAction.AddPlaylist) != 1)
            return 1;
        bool detailDefaults = DetailList.ActionFor(Keys.Enter, direct[0], true) == DetailAction.SavePlaylist &&
            direct[0].PlaylistStation == hls &&
            DetailList.ActionFor(Keys.Enter, direct[1], true) == DetailAction.ScanServer &&
            direct[1].Server == root && DetailList.ActionFor(Keys.Enter, rootRows[1], true) == null &&
            DetailList.ActionFor(Keys.Enter, rows[1], true) == DetailAction.Search;
        if (!detailDefaults) Console.Error.WriteLine("Details must save HLS, scan a repeated stream origin, and search a distinct source.");
        ok &= detailDefaults;
        var scanKey = Keys.Shift | Keys.Enter;
        bool scanShortcut = DetailList.ActionFor(scanKey, direct[0], true) == DetailAction.ScanServer &&
            DetailList.ActionFor(scanKey, rows[0], true) == DetailAction.ScanServer &&
            DetailList.ActionFor(scanKey, direct[0], false) == null &&
            DetailList.ActionFor(scanKey, direct[1], true) == null &&
            DetailList.ActionFor(scanKey, rows[2], true) == null &&
            DetailList.MenuItems(direct[0], true).Any(item => item.Id == (int)DetailAction.ScanServer &&
                item.Enabled && item.Caption.EndsWith("\tShift+Enter", StringComparison.Ordinal));
        if (!scanShortcut) Console.Error.WriteLine("Shift+Enter must scan only the selected Stream address row and appear in its menu.");
        ok &= scanShortcut;
        bool reviewShortcut = StreamList.MenuItems(true).Any(item => item.Enabled &&
                item.Caption.EndsWith("\tF4", StringComparison.Ordinal)) &&
            StreamList.MenuItems(false).Any(item => item.Enabled &&
                item.Caption.EndsWith("\tF4", StringComparison.Ordinal)) &&
            Enum.GetValues<DetailKind>().All(kind =>
            {
                var detail = new DetailRow(kind, "Label", "Value");
                return DetailList.ActionFor(Keys.F4, detail, false) == DetailAction.Review &&
                    DetailList.MenuItems(detail, false).Any(item => item.Enabled && item.Id == (int)DetailAction.Review &&
                        item.Caption.EndsWith("\tF4", StringComparison.Ordinal));
            });
        if (!reviewShortcut) Console.Error.WriteLine("F4 review must be available in both row menus.");
        ok &= reviewShortcut;
        var guides = rows.Concat(direct).Concat(rootRows).ToArray();
        bool focusedGuides = guides.All(item =>
        {
            var lines = ContextGuide.Detail(item, true).Split("\r\n");
            return lines.Length > 3 && lines[0].Length > 0 && lines[1].Length == 0 &&
                lines.Any(line => line.StartsWith("Enter:", StringComparison.Ordinal)) == (item.EnterAction != null) &&
                lines.Any(line => line.StartsWith("Shift+Enter:", StringComparison.Ordinal)) == (item.Kind == DetailKind.StreamAddress) &&
                lines.Contains("F4: Review the full line.");
        }) && ContextGuide.Detail(direct[0], true).Contains("Enter: Open Save Playlist") &&
            ContextGuide.Detail(direct[1], true).Contains("Enter: Scan the server root") &&
            ContextGuide.Detail(rows[1], true).Contains("Enter: Search the source page.") &&
            !ContextGuide.Detail(direct[0], false).Contains("\r\nEnter:") &&
            !ContextGuide.Streams(2).Contains("\r\nEnter:") && ContextGuide.Streams(1).Contains("\r\nEnter:") &&
            ContextGuide.ReviewText.Contains("Ctrl+C: Copy the selection.") && ContextGuide.ReviewClose.StartsWith("Close returns", StringComparison.Ordinal);
        if (!focusedGuides) Console.Error.WriteLine("F1 guidance does not match the focused row or control.");
        ok &= focusedGuides;
        using (var review = new TextDialog("Review text", direct[0].Text, wordWrap: false))
        {
            ok &= !review.ShowInTaskbar && review.CancelButton is Button &&
                review.Controls[0].Controls.OfType<TextBox>().Single() is { ReadOnly: true, WordWrap: false } text &&
                text.Text == direct[0].Text && text.TabIndex == 0;
        }
        static bool UniqueMnemonics(IEnumerable<string> captions, string menuName)
        {
            var used = new Dictionary<char, string>();
            bool valid = true;
            foreach (var caption in captions)
            {
                var keys = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789".Where(key => Control.IsMnemonic(key, caption)).ToArray();
                if (keys.Length != 1)
                {
                    Console.Error.WriteLine($"{menuName}: '{caption}' needs one mnemonic.");
                    valid = false;
                }
                else if (!used.TryAdd(keys[0], caption))
                {
                    Console.Error.WriteLine($"{menuName}: '{used[keys[0]]}' and '{caption}' share {keys[0]}.");
                    valid = false;
                }
            }
            return valid;
        }
        static bool CheckRowMenu(IEnumerable<(int Id, string Caption, bool Enabled)> menu, string name) =>
            UniqueMnemonics(menu.Select(item => item.Caption.Split('\t')[0]), name);
        ok &= CheckRowMenu(StreamList.MenuItems(true, favouriteCaption: "Add to &Favourites"), "Single result context menu") &&
            CheckRowMenu(StreamList.MenuItems(true, tracks: true, favouriteCaption: "Remove from &Favourites",
                canRemoveFavourites: true), "Single favourite context menu") &&
            CheckRowMenu(StreamList.MenuItems(false, tracks: true, canRemoveFavourites: true), "Multiple favourites context menu") &&
            CheckRowMenu(StreamList.MenuItems(false), "Multiple results context menu") &&
            rows.Concat(direct).Concat(rootRows).All(item =>
            {
                var menu = DetailList.MenuItems(item, true);
                var defaults = menu.Where(command => command.Caption.EndsWith("\tEnter", StringComparison.Ordinal)).ToArray();
                return CheckRowMenu(menu, "Details context menu") && defaults.Length == (item.EnterAction == null ? 0 : 1) &&
                    (defaults.Length == 0 || defaults[0].Id == (int)item.EnterAction!.Value) &&
                    menu.Select(command => command.Id).Distinct().Count() == menu.Count;
            });
        history = ["second.example", "first.example"];
        url.Text = "current.example";
        RefreshHistory();
        ok &= clearHistoryCommand.Enabled && url.Text == "current.example" &&
            url.Items.Cast<string>().SequenceEqual(["second.example", "first.example"]);
        ResetSearch();
        ok &= url.Text == "" && url.Items.Count == 2;
        var episode = track with
        {
            IsPodcastEpisode = true, EpisodeDurationSeconds = 3784,
            DatePublished = new DateTimeOffset(2026, 11, 25, 15, 30, 0, TimeSpan.Zero),
            PodcastComment = new string('x', 175) + "\nFull episode notes."
        };
        fileIndexResults = true;
        var later = episode with
        {
            Url = b.Url, DatePublished = episode.DatePublished!.Value.AddDays(1), EpisodeDurationSeconds = 60
        };
        var unknown = episode with { Url = a.Url, DatePublished = null, EpisodeDurationSeconds = null };
        searchResults = [episode, unknown, later];
        resultView = new ResultView(Order: ResultOrder.DurationAscending);
        RenderResults(preserveSelection: false);
        ok &= results.Columns.Cast<ColumnHeader>().Select(col => col.Text)
            .SequenceEqual(["Name", "Format", "Size", "Duration", "Date published"]) &&
            visibleResults.SequenceEqual([later, episode, unknown]) &&
            new ResultView(Order: ResultOrder.DatePublishedAscending).Apply(searchResults).SequenceEqual([episode, later, unknown]) &&
            results.Items[1].Text.Contains("Duration 1:03:04, Date published ", StringComparison.Ordinal);
        var comment = DetailRow.Rows(episode, 1).Single(row => row.Kind == DetailKind.Comment);
        ok &= comment.Preview.EndsWith("…", StringComparison.Ordinal) && !comment.Preview.Contains("Full episode notes.") &&
            comment.Text.EndsWith("Full episode notes.", StringComparison.Ordinal) &&
            DetailList.ActionFor(Keys.F4, comment, true) == DetailAction.Review;
        var show = new PodcastShow("Cautionary Tales with Tim Harford", "Pushkin Industries", a.Url);
        var otherShow = new PodcastShow("Cautionary Tales", null, b.Url);
        using (var picker = ResultDialog.PodcastPicker([show, otherShow], show, OpenManual, out var selectedShow))
        {
            var list = picker.Controls[0].Controls.OfType<ListBox>().Single();
            ok &= picker.Text == "Choose a podcast" && picker.AcceptButton is Button && picker.CancelButton is Button &&
                list.AccessibleName == "Podcast shows" && list.Items[0].ToString() == "Cautionary Tales with Tim Harford, Pushkin Industries" &&
                selectedShow() == show;
            list.SelectedIndex = 1;
            ok &= selectedShow() == otherShow;
        }
        var directoryTrack = track with { FileSizeLabel = "631 KiB", DateModified = new DateTime(2019, 12, 5, 13, 38, 0) };
        var unreportedTrack = track with { Name = "Another track", Url = b.Url };
        fileIndexResults = true;
        searchResults = [directoryTrack, unreportedTrack];
        RenderResults(preserveSelection: false);
        if (!results.Columns.Cast<ColumnHeader>().Select(column => column.Text).SequenceEqual(["Name", "Format", "Size", "Date modified"]) ||
            !results.OwnerDraw || results.Items[0] is not FileResultItem { DisplayName: "Theme" } ||
            !results.Items[0].SubItems.Cast<ListViewItem.ListViewSubItem>().Skip(1).Select(cell => cell.Text)
                .SequenceEqual(["MP3", "631 KiB", "5 December 2019, 13:38"])) return 19;
        if (results.AccessibilityObject.GetChild(0)?.Name != "Theme, MP3, Size 631 KiB, Date modified 5 December 2019, 13:38") return 20;
        ok &= results.CurrentLine == "Theme, MP3, Size 631 KiB, Date modified 5 December 2019, 13:38" &&
            results.Items[1].SubItems[2].Text == "Not listed" && results.Items[1].SubItems[3].Text == "Not listed";
        folders = [new MediaFolder("Up one level", new Uri("https://example.org/media/"), true)];
        ShowFolders();
        UpdateSelection();
        if (browseFolders.Items.Count != 0 || browseFolders.Parent!.Controls.OfType<ShortcutButton>()
            .All(button => button.AccessibilityObject.KeyboardShortcut != "Backspace")) return 171;
        folders = [];
        ShowFolders();
        UpdateSelection();
        var originalRow = results.Items[0];
        var originalRowName = results.AccessibilityObject.GetChild(0)?.Name;
        WindowsAppearance.ApplyCustom(this, true);
        ok &= BackColor == WindowsAppearance.DarkSurface && results.BackColor == WindowsAppearance.DarkField &&
            results.ForeColor == WindowsAppearance.DarkText && details.OwnerDraw && results.OwnerDraw &&
            ReferenceEquals(originalRow, results.Items[0]) && originalRowName == results.AccessibilityObject.GetChild(0)?.Name;
        WindowsAppearance.ApplyCustom(this, false);
        ok &= !details.OwnerDraw && results.OwnerDraw && ReferenceEquals(originalRow, results.Items[0]) &&
            originalRowName == results.AccessibilityObject.GetChild(0)?.Name;
        ok &= ContextGuide.Detail(DetailRow.Rows(directoryTrack, 1).Single(detail => detail.Kind == DetailKind.Station), true)
            .StartsWith("This is the track name shown in the results.", StringComparison.Ordinal) &&
            ContextGuide.Detail(DetailRow.Rows(a, 1).Single(detail => detail.Kind == DetailKind.Station), true)
            .StartsWith("This is the station name shown in the results.", StringComparison.Ordinal);
        resultView = ResultView.ForSearch(fileIndex: true);
        RenderResults(preserveSelection: true);
        ok &= Equals(results.FocusedItem?.Tag, directoryTrack) && results.FocusedItem?.Index == 1;
        fileIndexResults = false;
        resultView = default;
        searchResults = [a, b with { Format = "AAC" }];
        RenderResults(preserveSelection: false);
        ok &= filterCommand.Enabled && findResultCommand.Enabled && results.Items.Count == 2 &&
            results.Columns.Count == 1 && results.Columns[0].Text == "Stream" && !results.OwnerDraw;
        resultView = new ResultView("AAC");
        RenderResults(preserveSelection: true);
        ok &= results.Items.Count == 1 && Selected?.Format == "AAC" && openBrowserCommand.Enabled;
        lastSearch = ("https://example.org/", SearchMethod.Passive);
        searchResults = [a, b with { Format = "AAC", Listeners = 7 }];
        resultView = resultView.RetainAvailable(searchResults);
        RenderResults(preserveSelection: true);
        ok &= refreshCommand.Enabled && resultView.Format == "AAC" && Selected?.Listeners == 7;
        resultQuery = "Theme";
        ResetSearch();
        ok &= resultView == default && resultQuery.Length == 0 && !filterCommand.Enabled && !findResultCommand.Enabled && !refreshCommand.Enabled;
        ApplyLastResults(new LastResults("example.com", SearchMethod.Passive, [a, b],
            new ResultView(Order: ResultOrder.NameAscending), b.Url));
        ok &= url.Text == "example.com" && status.Text.StartsWith("Restored 2 streams", StringComparison.Ordinal) &&
            refreshCommand.Enabled && Selected?.Url == b.Url && ActiveControl == results &&
            details.SelectedDetail?.Address == b.Url;
        ToggleFavourite();
        ok &= favourites.Items.Select(row => row.Url).SequenceEqual([b.Url]) &&
            toggleFavouriteCommand.Text == "Remove from &Favourites" && favouriteTool.Enabled &&
            favouriteTool.Text == "Remove from Favourites" && favouriteTool.Owner == toolbar;
        // The control check runs before showing the window, when WinForms cannot select a visible control.
        Control? TabStopAfter(Control current, bool forward)
        {
            var next = GetNextControl(current, forward);
            while (next != null && (!next.TabStop || !next.Enabled)) next = GetNextControl(next, forward);
            return next;
        }
        if (TabStopAfter(results, forward: true) != details || TabStopAfter(details, forward: false) != results)
            return 21;
        showFavouritesCommand.PerformClick();
        ok &= results.AccessibleName == "Favourites" && Selected?.Url == b.Url && !refreshCommand.Enabled &&
            exportFavouritesCommand.Enabled && randomCommand.Enabled &&
            status.Text.EndsWith("Press Escape to return to search results.", StringComparison.Ordinal) &&
            showFavouritesCommand.ShortcutKeys == (Keys.Control | Keys.B);
        favourites.SetSharedFolder(new(Path.GetTempPath(), null, Automatic: false));
        UpdateSelection();
        if (!refreshCommand.Enabled || refreshCommand.Text != "R&efresh Favourites") return 25;
        ok &= CheckToolStripMenus(MainMenuStrip.Items, "Favourites view");
        var escapeMessage = new Message();
        if (!ProcessCmdKey(ref escapeMessage, Keys.Escape) || results.AccessibleName != "Results" ||
            Selected?.Url != b.Url || ActiveControl != results || EscapeMainWindow()) return 22;
        showFavouritesCommand.PerformClick();
        ToggleFavourite();
        ok &= favourites.Items.Length == 0 && !exportFavouritesCommand.Enabled && !randomCommand.Enabled;
        favourites.Merge([a], "Playlist example");
        favourites.Merge([a, b], "Another playlist");
        RefreshFavourites();
        string[] playlistLabels = ["All Favourites (2 favourites)", "Playlist example (1 favourite)",
            "Another playlist (2 favourites)"];
        if (!favouritePlaylists.Items.Cast<object>().Select(favouritePlaylists.GetItemText).SequenceEqual(playlistLabels))
            return 26;
        favouritePlaylists.SelectedIndex = 1;
        if (!removeSelectedFavouritesCommand.Enabled || !results.CanRemoveFavourites) return 27;
        if (!(favouritePlaylists.AccessibilityObject.Role == AccessibleRole.List &&
            TabStopAfter(favouritePlaylists, forward: true) == results &&
            Selected?.Url == a.Url &&
            favouritePlaylists.ContextMenuStrip?.Items.OfType<ToolStripMenuItem>()
                .Any(item => item.Text?.Replace("&", "").StartsWith("Delete Playlist", StringComparison.Ordinal) == true) == true &&
            deleteFavouritePlaylistCommand.Enabled))
        {
            Console.Error.WriteLine($"Playlist list role {favouritePlaylists.AccessibilityObject.Role}, " +
                $"next control {TabStopAfter(favouritePlaylists, forward: true)?.AccessibleName}, " +
                $"selected expected result {Selected?.Url == a.Url}, delete enabled {deleteFavouritePlaylistCommand.Enabled}.");
            return 23;
        }
        using (var confirmation = PlaylistDeletionConfirmation("Playlist example", 1))
        {
            ok &= confirmation.CancelButton is ShortcutButton { Text: "No", ShortcutText: "Esc", DialogResult: DialogResult.Cancel } &&
                ReferenceEquals(confirmation.AcceptButton, confirmation.CancelButton);
        }
        ok &= favourites.RemoveGroup("Playlist example");
        RefreshFavourites();
        if (favouritePlaylists.SelectedIndex != 0 || deleteFavouritePlaylistCommand.Enabled ||
            favourites.InGroup("Another playlist").Length != 2) return 24;
        favouritePlaylists.SelectedIndex = 0;
        showFavouritesCommand.PerformClick();
        ok &= results.AccessibleName == "Results" && Selected?.Url == b.Url && refreshCommand.Enabled;
        var titled = b with { ScanTitle = "Example song" };
        ok &= ResultRow(titled, titled.Name).Text.EndsWith("Playing, Example song", StringComparison.Ordinal) &&
            DetailRow.Rows(titled, 1).Any(row => row is { Label: "Playing", Value: "Example song" });
        ResetSearch();
        ok &= url.Text.Length == 0 && results.Items.Count == 0 && !refreshCommand.Enabled;
        ok &= !results.TabStop && !details.TabStop && status.TabStop && !streamsCommand.Enabled && !detailsCommand.Enabled;
        if (!CheckSharedFavouriteRefresh(b)) return 26;
        return ok ? 0 : 1;
    }
}
