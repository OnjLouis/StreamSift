namespace StreamSift;

internal sealed partial class MainForm
{
    private const string FavouriteImportFilter = "Playlists (*.m3u; *.m3u8; *.pls)|*.m3u;*.m3u8;*.pls";
    private const string FavouriteExportFilter = "M3U8 playlists (*.m3u8)|*.m3u8|M3U playlists (*.m3u)|*.m3u";
    private readonly FavouriteStore favourites;
    private ToolStripMenuItem showFavouritesCommand = null!, toggleFavouriteCommand = null!, randomCommand = null!;
    private ToolStripMenuItem importFavouritesCommand = null!, exportFavouritesCommand = null!;
    private ToolStripMenuItem deleteFavouritePlaylistCommand = null!, removeSelectedFavouritesCommand = null!;
    private bool showingFavourites;
    private bool syncingFavourites;
    private const int FavouriteSyncIntervalMilliseconds = 30_000;
    private readonly System.Windows.Forms.Timer favouriteSyncTimer = new() { Interval = FavouriteSyncIntervalMilliseconds };
    private enum FavouriteSyncFeedback { Automatic, Refresh, Settings }
    private readonly ListBox favouritePlaylists = new()
    {
        AccessibleName = "Favourite playlists", AccessibleRole = AccessibleRole.List,
        Dock = DockStyle.Fill, IntegralHeight = false, HorizontalScrollbar = true, Visible = false, TabIndex = 2,
        DisplayMember = nameof(PlaylistChoice.Label)
    };
    private readonly Label favouritePlaylistsLabel = new()
    {
        Text = "&Playlists:", AutoSize = true, Anchor = AnchorStyles.Left, Visible = false, TabIndex = 1
    };
    private bool settingPlaylist;
    private string? favouritePlaylist;
    private sealed record PlaylistChoice(string? Key, string Name, int Count)
    {
        internal string CountText => $"{Count} {(Count == 1 ? "favourite" : "favourites")}";
        public string Label => $"{Name} ({CountText})";
    }
    private ResultView favouriteView;
    private Uri? searchSelection, favouriteSelection, lastPlayed;
    private string searchStatus = "Ready.";
    private string searchResultQuery = "", favouriteResultQuery = "";

    private Station[] ActiveResults => showingFavourites ? favourites.InGroup(favouritePlaylist) : searchResults;
    private ResultView ActiveView => showingFavourites ? favouriteView : resultView;
    private bool FileColumns => showingFavourites ? ActiveResults.Any(row => row.IsTrack) : fileIndexResults;
    private Uri? FocusedResult => (results.FocusedItem?.Tag as Station)?.Url ?? Selected?.Url;

    private ToolStripMenuItem BuildFavouritesMenu()
    {
        var menu = new ToolStripMenuItem("Favour&ites");
        showFavouritesCommand = MenuCommand.Create("Show Favourites", SwitchFavourites, Keys.Control | Keys.Shift | Keys.B);
        toggleFavouriteCommand = MenuCommand.Create("Add to Favourites", ToggleFavourite, Keys.Control | Keys.D);
        importFavouritesCommand = MenuCommand.Create("Import Favourites...", () => _ = ImportFavourites(),
            Keys.Control | Keys.Shift | Keys.I);
        exportFavouritesCommand = MenuCommand.Create("Export Favourites...", ExportFavourites, Keys.Control | Keys.Shift | Keys.E);
        deleteFavouritePlaylistCommand = MenuCommand.Create("Delete Playlist...", DeleteFavouritePlaylist);
        removeSelectedFavouritesCommand = MenuCommand.Create("Remove Selected Favourites...", RemoveSelectedFavourites,
            display: "Delete");
        menu.DropDownItems.AddRange([showFavouritesCommand, toggleFavouriteCommand, removeSelectedFavouritesCommand,
            new ToolStripSeparator(), importFavouritesCommand, exportFavouritesCommand, deleteFavouritePlaylistCommand]);
        return menu;
    }

    private void ConfigureFavouritePlaylists(TableLayoutPanel grid)
    {
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 0));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.Controls.Add(favouritePlaylistsLabel, 0, 1);
        grid.Controls.Add(favouritePlaylists, 0, 2);
        streamsLabel.TabIndex = 3;
        results.TabIndex = 4;
        detailsLabel.TabIndex = 5;
        details.TabIndex = 6;
        statusLabel.TabIndex = 7;
        status.TabIndex = 8;

        var menu = new ContextMenuStrip();
        var delete = MenuCommand.Create("&Delete Playlist...", DeleteFavouritePlaylist, display: "Delete");
        var import = MenuCommand.Create("&Import Favourites...", () => _ = ImportFavourites(), display: "Ctrl+Shift+I");
        var export = MenuCommand.Create("&Export Favourites...", ExportFavourites, display: "Ctrl+Shift+E");
        menu.Items.AddRange([delete, new ToolStripSeparator(), import, export]);
        menu.Opening += (_, _) =>
        {
            delete.Enabled = CanDeleteFavouritePlaylist;
            import.Enabled = importFavouritesCommand.Enabled;
            export.Enabled = exportFavouritesCommand.Enabled;
        };
        favouritePlaylists.ContextMenuStrip = menu;
        favouritePlaylists.Disposed += (_, _) => menu.Dispose();
        favouritePlaylists.MouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Right) return;
            int index = favouritePlaylists.IndexFromPoint(e.Location);
            if (index == ListBox.NoMatches) return;
            favouritePlaylists.SelectedIndex = index;
            favouritePlaylists.Focus();
        };
        favouritePlaylists.KeyDown += (_, e) =>
        {
            if (e.KeyData is not (Keys.Delete or Keys.Left or Keys.Right)) return;
            e.SuppressKeyPress = true;
            if (e.KeyData == Keys.Delete) DeleteFavouritePlaylist();
        };
        favouritePlaylists.SelectedIndexChanged += (_, _) =>
        {
            if (settingPlaylist || !showingFavourites || favouritePlaylists.SelectedItem is not PlaylistChoice choice) return;
            favouritePlaylist = choice.Key;
            favouriteView = favouriteView.RetainAvailable(ActiveResults);
            RenderResults(preserveSelection: false);
            var message = visibleResults.Length == choice.Count
                ? $"{choice.CountText}."
                : $"Showing {visibleResults.Length} of {choice.CountText}.";
            SetStatus(message, announce: !favouritePlaylists.Focused);
        };
        help[favouritePlaylists] = "Use Up and Down to choose a playlist, then press Tab for its favourites. " +
            "Press Shift+F10 for the playlist menu or Delete to remove the selected playlist after confirmation.";
    }

    private void RefreshFavouritePlaylists()
    {
        favouritePlaylistsLabel.Visible = favouritePlaylists.Visible = showingFavourites;
        if (streamsLabel.Parent is TableLayoutPanel layout)
        {
            layout.SetColumnSpan(streamsLabel, 1);
            layout.SetColumn(streamsLabel, showingFavourites ? 1 : 0);
            if (!showingFavourites) layout.SetColumnSpan(streamsLabel, 2);
        }
        if (results.Parent is TableLayoutPanel grid) grid.ColumnStyles[0].Width = showingFavourites ? 240 : 0;
        if (!showingFavourites) return;
        PlaylistChoice[] choices = [new(null, "All Favourites", favourites.Items.Length),
            .. favourites.Groups.Select(group => new PlaylistChoice(group.Key, group.DisplayName, group.Stations.Length))];
        if (favouritePlaylists.Items.Cast<PlaylistChoice>().SequenceEqual(choices)) return;
        int index = Array.FindIndex(choices, choice => choice.Key == favouritePlaylist);
        if (index < 0) index = 0;
        settingPlaylist = true;
        favouritePlaylists.BeginUpdate();
        try
        {
            favouritePlaylists.Items.Clear();
            favouritePlaylists.Items.AddRange(choices);
            favouritePlaylists.SelectedIndex = index;
            favouritePlaylist = choices[index].Key;
        }
        finally
        {
            favouritePlaylists.EndUpdate();
            settingPlaylist = false;
        }
    }

    private void UpdateFavouritesCommands(Station? selected)
    {
        bool idle = scan == null && updateCheck == null;
        showFavouritesCommand.Enabled = importFavouritesCommand.Enabled = idle;
        exportFavouritesCommand.Enabled = idle && favourites.Items.Length > 0;
        deleteFavouritePlaylistCommand.Enabled = CanDeleteFavouritePlaylist;
        results.CanRemoveFavourites = removeSelectedFavouritesCommand.Enabled = CanRemoveSelectedFavourites;
        randomCommand.Enabled = idle && visibleResults.Length > 0;
        toggleFavouriteCommand.Enabled = idle && selected != null;
        toggleFavouriteCommand.Text = selected != null && favourites.Contains(selected, showingFavourites ? favouritePlaylist : null)
            ? "Remove from Favourites" : "Add to Favourites";
        results.FavouriteCaption = toggleFavouriteCommand.Enabled
            ? toggleFavouriteCommand.Text.Replace("Favourites", "&Favourites", StringComparison.Ordinal) : null;
    }

    private bool CanRemoveSelectedFavourites => showingFavourites && results.SelectedItems.Count > 0 &&
        scan == null && updateCheck == null && !syncingFavourites;

    private void RemoveSelectedFavourites()
    {
        if (!CanRemoveSelectedFavourites) return;
        var selected = SelectedStreams();
        var group = favouritePlaylist;
        var name = favourites.Groups.FirstOrDefault(playlist => playlist.Key == group)?.DisplayName;
        string scope = group == null ? "from all playlists" : $"from “{name}”";
        string count = $"{selected.Length} {(selected.Length == 1 ? "favourite" : "favourites")}";
        using var dialog = new TextDialog("Remove Selected Favourites", $"Remove {count} {scope}?" +
            (group == null ? "" : " Copies in other playlists will stay there."),
            primaryAction: "&Remove", closeCaption: "&Cancel");
        dialog.AcceptButton = dialog.CancelButton;
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        SafeAction(() =>
        {
            if (!favourites.Remove(selected.Select(station => station.Url), group)) return;
            RefreshFavourites();
            if (visibleResults.Length == 0) favouritePlaylists.Focus();
            else results.Focus();
            SetStatus($"Removed {count} {scope}.");
        });
    }

    private bool CanDeleteFavouritePlaylist => showingFavourites && favouritePlaylist != null &&
        scan == null && updateCheck == null && !syncingFavourites;

    private static TextDialog PlaylistDeletionConfirmation(string name, int count)
    {
        var dialog = new TextDialog("Delete Playlist",
            $"Delete “{name}” and its {count} {(count == 1 ? "favourite" : "favourites")}? Entries in other playlists will stay there.",
            primaryAction: "&Yes", closeCaption: "&No");
        dialog.AcceptButton = dialog.CancelButton;
        return dialog;
    }

    private void DeleteFavouritePlaylist()
    {
        if (!CanDeleteFavouritePlaylist || favouritePlaylists.SelectedItem is not PlaylistChoice { Key: { } key } choice)
            return;
        using var dialog = PlaylistDeletionConfirmation(choice.Name, choice.Count);
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        SafeAction(() =>
        {
            if (!favourites.RemoveGroup(key)) return;
            RefreshFavourites();
            favouritePlaylists.Focus();
            SetStatus($"Deleted playlist “{choice.Name}”.");
        });
    }

    private void SwitchFavourites()
    {
        if (scan != null) return;
        if (showingFavourites)
        {
            favouriteSelection = FocusedResult;
            favouriteResultQuery = resultQuery;
        }
        else
        {
            searchSelection = FocusedResult;
            searchResultQuery = resultQuery;
            searchStatus = status.Text;
        }
        showingFavourites = !showingFavourites;
        RefreshFavouritePlaylists();
        resultQuery = showingFavourites ? favouriteResultQuery : searchResultQuery;
        streamsLabel.Text = showingFavourites ? "Favourite&s:" : "Re&sults:";
        results.AccessibleName = showingFavourites ? "Favourites" : "Results";
        results.AccessibleDescription = showingFavourites ? "Press Escape or Ctrl+Shift+B to return to search results." : null;
        streamsCommand.Text = showingFavourites ? "Go to Favourites" : "Go to Results";
        showFavouritesCommand.Text = showingFavourites ? "Return to Search Results" : "Show Favourites";
        RenderResults(preserveSelection: false, restoredSelection: showingFavourites ? favouriteSelection : searchSelection);
        SetStatus(showingFavourites ? (favourites.Items.Length == 0 ? "No favourites." :
            $"Showing {visibleResults.Length} of {favourites.Items.Length} favourites.") +
            " Press Escape to return to search results." : searchStatus);
        if (visibleResults.Length > 0) results.Focus();
        else if (showingFavourites) favouritePlaylists.Focus();
        else status.Focus();
    }

    private void ToggleFavourite()
    {
        if (scan != null || results.SelectedItems.Count != 1 || Selected is not { } row) return;
        if (!FavouritePlaylist.CanSave(row))
        {
            ShowText("Add to Favourites", "Choose a station or track with a stable public audio address.");
            return;
        }
        SafeAction(() =>
        {
            bool added = favourites.Toggle(row, showingFavourites ? favouritePlaylist : null);
            RefreshFavourites();
            SetStatus(added ? "Added to Favourites." : "Removed from Favourites.");
        });
    }

    private void RefreshFavourites()
    {
        RefreshFavouritePlaylists();
        favouriteView = favouriteView.RetainAvailable(favourites.InGroup(favouritePlaylist));
        if (showingFavourites)
        {
            bool hadFocus = results.Focused || details.Focused;
            RenderResults(preserveSelection: true);
            if (hadFocus && visibleResults.Length == 0) status.Focus();
        }
        else UpdateSelection();
    }

    private void PlayRandom()
    {
        if (scan != null || visibleResults.Length == 0) return;
        var choices = visibleResults.Where(row => row.Url != lastPlayed).ToArray();
        if (choices.Length == 0) choices = visibleResults;
        Play([choices[Random.Shared.Next(choices.Length)]], random: true);
    }

    private async Task ImportFavourites()
    {
        using var dialog = new OpenFileDialog
        {
            Title = "Import Favourites", Filter = FavouriteImportFilter, InitialDirectory = PlaylistsAndFavouritesFolder
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            await using var file = File.OpenRead(dialog.FileName);
            var list = await FavouritePlaylist.ReadAsync(file);
            if (closing || IsDisposed) return;
            string? group = list.IsStreamSiftExport ? null : FavouriteStore.PlaylistName(dialog.FileName);
            int added = favourites.Merge(list.Stations, group, skipExisting: list.IsStreamSiftExport);
            if (added > 0) RefreshFavourites();
            SetStatus(FavouritePlaylist.ImportSummary(list, added));
        }
        catch (InvalidDataException error) { if (!closing) ShowText("Import Favourites", error.Message); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (!closing) ShowText("Import Favourites", "Could not read the playlist or save Favourites.");
        }
    }

    private string PlaylistsAndFavouritesFolder => favourites.FolderForPlaylistsAndFavourites(preferences.ExportFolder);

    private void StartFavouriteSync()
    {
        favouriteSyncTimer.Tick += (_, _) => CheckSharedFavourites();
        favouriteSyncTimer.Start();
        CheckSharedFavourites();
    }

    private void CheckSharedFavourites()
    {
        // Establish the first checkpoint explicitly before exchanging changes in the background.
        if (!closing && !syncingFavourites && favourites.SharedFolder?.Checkpoint != null)
            _ = SyncSharedFavourites(this, FavouriteSyncFeedback.Automatic);
    }

    private void ChangePlaylistsAndFavouritesFolder(Form parent, bool useDefault)
    {
        if (syncingFavourites) return;
        string folder = Preferences.DefaultPlaylistFolder;
        if (!useDefault)
        {
            using var picker = new FolderBrowserDialog
            {
                Description = "Choose Playlists and Favourites Folder",
                UseDescriptionForTitle = true,
                SelectedPath = Directory.Exists(PlaylistsAndFavouritesFolder) ? PlaylistsAndFavouritesFolder : ""
            };
            if (picker.ShowDialog(parent) != DialogResult.OK) return;
            folder = picker.SelectedPath;
        }
        try
        {
            if (!string.Equals(favourites.SharedFolder?.Folder, folder, StringComparison.OrdinalIgnoreCase))
            {
                favourites.SetSharedFolder(new(folder, null));
                if (showingFavourites) UpdateSelection();
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ReportSharedFavourites(parent, error.Message);
        }
    }

    private async Task SyncSharedFavourites(Form parent, FavouriteSyncFeedback feedback = FavouriteSyncFeedback.Settings,
        bool merge = false)
    {
        if (closing || IsDisposed) return;
        if (syncingFavourites)
        {
            if (feedback == FavouriteSyncFeedback.Refresh) SetStatus("Favourites are already syncing.");
            return;
        }
        var previous = favourites.SharedFolder;
        var settings = previous ?? new SharedFolderSettings(PlaylistsAndFavouritesFolder, null);
        syncingFavourites = true;
        if (feedback != FavouriteSyncFeedback.Automatic) SetStatus("Syncing favourites.");
        try
        {
            var groups = favourites.Groups;
            var synced = await Task.Run(() =>
            {
                if (settings.Folder == Preferences.DefaultPlaylistFolder) Directory.CreateDirectory(settings.Folder);
                return SharedFavouriteFolder.Sync(settings.Folder, groups, settings.Checkpoint, merge);
            });
            if (closing || IsDisposed || favourites.SharedFolder != previous) return;
            bool imported = !SharedFavouriteFolder.Matches(groups, synced.Checkpoint);
            if (imported && !ReferenceEquals(groups, favourites.Groups))
                throw new IOException("Favourites changed during sync. Run sync again to reconcile both copies.");
            if (imported)
            {
                favourites.ApplyShared(synced.Groups);
                RefreshFavourites();
            }
            var next = settings with { Checkpoint = synced.Checkpoint };
            if (next != previous) favourites.SetSharedFolder(next);
            string summary = SharedFavouriteFolder.SyncSummary(favourites.Groups);
            if (feedback != FavouriteSyncFeedback.Automatic || (imported && showingFavourites))
                SetStatus(summary);
            if (feedback == FavouriteSyncFeedback.Settings) ReportSharedFavourites(parent, summary);
        }
        catch (SharedFavouriteConflictException)
        {
            if (closing || IsDisposed) return;
            if (feedback == FavouriteSyncFeedback.Automatic)
            {
                const string notice = "Favourites changed on more than one device. Press F5 to review.";
                if (showingFavourites && status.Text != notice) SetStatus(notice);
                return;
            }
            var choice = MessageBox.Show(parent.Visible && !parent.IsDisposed ? parent : this,
                "Favourites changed on both devices. Merge the copies to keep entries from both? For entries in both copies, this PC’s names and order take priority. An entry deleted on only one device may return.",
                "Shared Favourites", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
            if (choice == DialogResult.Yes)
            {
                syncingFavourites = false;
                await SyncSharedFavourites(parent, feedback, merge: true);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            if (closing || IsDisposed || feedback == FavouriteSyncFeedback.Automatic) return;
            SetStatus(error.Message);
            if (feedback == FavouriteSyncFeedback.Settings) ReportSharedFavourites(parent, error.Message);
        }
        finally
        {
            syncingFavourites = false;
            if (!closing && !IsDisposed) UpdateSelection();
        }
    }

    private void ReportSharedFavourites(Form parent, string message)
    {
        using var report = new TextDialog("Shared Favourites", message);
        report.ShowDialog(parent.Visible && !parent.IsDisposed ? parent : this);
    }

    private void ExportFavourites() => SafeAction(() =>
    {
        using var dialog = new SaveFileDialog
        {
            Title = "Export Favourites", Filter = FavouriteExportFilter, DefaultExt = "m3u8",
            FileName = "StreamSift Favourites.m3u8", InitialDirectory = PlaylistsAndFavouritesFolder
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        FavouriteStore.WriteFile(dialog.FileName, FavouritePlaylist.Export(favourites.Items));
        SetStatus("Favourites exported.");
    });

    private bool CheckSharedFavouriteRefresh(Station sample)
    {
        string folder = Path.Combine(Path.GetTempPath(), "streamsift-favourite-refresh-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var initial = SharedFavouriteFolder.Sync(folder, favourites.Groups, null);
            favourites.SetSharedFolder(new(folder, initial.Checkpoint));
            var otherDevice = sample with { Name = "From the other device", Url = new Uri("https://example.org/remote") };
            var remote = SharedFavouriteFolder.Sync(folder, [.. initial.Groups, new("Remote playlist", [otherDevice])],
                initial.Checkpoint);
            showFavouritesCommand.PerformClick();
            refreshCommand.PerformClick();
            if (!FinishSync() || !favourites.Contains(otherDevice) || favourites.SharedFolder?.Checkpoint != remote.Checkpoint)
                return false;

            var local = sample with { Name = "Saved on this device", Url = new Uri("https://example.org/local") };
            favourites.Merge([local]);
            CheckSharedFavourites();
            if (!FinishSync()) return false;
            var updated = SharedFavouriteFolder.Sync(folder, remote.Groups, remote.Checkpoint);
            return updated.Groups.SelectMany(group => group.Stations).Any(station => station.Url == local.Url);
        }
        finally
        {
            if (!syncingFavourites) Directory.Delete(folder, recursive: true);
        }

        bool FinishSync()
        {
            long deadline = Environment.TickCount64 + 5000;
            while (syncingFavourites && Environment.TickCount64 < deadline)
            {
                Application.DoEvents();
                Thread.Sleep(10);
            }
            return !syncingFavourites;
        }
    }
}
