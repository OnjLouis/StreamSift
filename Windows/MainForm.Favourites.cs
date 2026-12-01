namespace StreamSift;

internal sealed partial class MainForm
{
    private const string FavouriteImportFilter = "Playlists (*.m3u; *.m3u8; *.pls)|*.m3u;*.m3u8;*.pls";
    private const string FavouriteExportFilter = "M3U8 playlists (*.m3u8)|*.m3u8|M3U playlists (*.m3u)|*.m3u";
    private readonly FavouriteStore favourites;
    private ToolStripMenuItem showFavouritesCommand = null!, toggleFavouriteCommand = null!, randomCommand = null!;
    private ToolStripMenuItem importFavouritesCommand = null!, exportFavouritesCommand = null!;
    private ToolStripMenuItem deleteFavouritePlaylistCommand = null!;
    private bool showingFavourites;
    private bool syncingFavourites;
    private readonly ListBox favouritePlaylists = new()
    {
        AccessibleName = "Favourite playlists", AccessibleRole = AccessibleRole.List,
        Dock = DockStyle.Fill, IntegralHeight = false, Visible = false, TabIndex = 2,
        DisplayMember = nameof(PlaylistChoice.Label)
    };
    private readonly Label favouritePlaylistsLabel = new()
    {
        Text = "&Playlists:", AutoSize = true, Anchor = AnchorStyles.Left, Visible = false, TabIndex = 1
    };
    private bool settingPlaylist;
    private string? favouritePlaylist;
    private sealed record PlaylistChoice(string? Key, string Label);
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
        menu.DropDownItems.AddRange([showFavouritesCommand, toggleFavouriteCommand,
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
            SetStatus($"{choice.Label}. {visibleResults.Length} favourites.");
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
        if (results.Parent is TableLayoutPanel grid) grid.ColumnStyles[0].Width = showingFavourites ? 185 : 0;
        if (!showingFavourites) return;
        PlaylistChoice[] choices = [new(null, "All Favourites"),
            .. favourites.Groups.Select(group => new PlaylistChoice(group.Key, group.DisplayName))];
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
        randomCommand.Enabled = idle && visibleResults.Length > 0;
        toggleFavouriteCommand.Enabled = idle && selected != null;
        toggleFavouriteCommand.Text = selected != null && favourites.Contains(selected, showingFavourites ? favouritePlaylist : null)
            ? "Remove from Favourites" : "Add to Favourites";
        results.FavouriteCaption = toggleFavouriteCommand.Enabled
            ? toggleFavouriteCommand.Text.Replace("Favourites", "&Favourites", StringComparison.Ordinal) : null;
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
        using var dialog = PlaylistDeletionConfirmation(choice.Label, favourites.InGroup(key).Length);
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        SafeAction(() =>
        {
            if (!favourites.RemoveGroup(key)) return;
            RefreshFavourites();
            favouritePlaylists.Focus();
            SetStatus($"Deleted playlist “{choice.Label}”.");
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
                favourites.SetSharedFolder(new(folder, null));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ReportSharedFavourites(parent, error.Message);
        }
    }

    private async Task SyncSharedFavourites(Form parent, bool merge = false)
    {
        if (syncingFavourites) return;
        var settings = favourites.SharedFolder ?? new SharedFolderSettings(PlaylistsAndFavouritesFolder, null);
        syncingFavourites = true;
        try
        {
            var groups = favourites.Groups;
            if (settings.Folder == Preferences.DefaultPlaylistFolder) Directory.CreateDirectory(settings.Folder);
            var synced = await Task.Run(() => SharedFavouriteFolder.Sync(settings.Folder, groups, settings.Checkpoint, merge));
            if (closing || IsDisposed) return;
            if (!ReferenceEquals(groups, favourites.Groups))
                throw new IOException("Favourites changed during sync. Run sync again to reconcile both copies.");
            if (!SharedFavouriteFolder.Matches(groups, synced.Checkpoint))
            {
                favourites.ApplyShared(synced.Groups);
                RefreshFavourites();
            }
            favourites.SetSharedFolder(settings with { Checkpoint = synced.Checkpoint });
            SetStatus("Favourites synced.");
            ReportSharedFavourites(parent, "Favourites synced.");
        }
        catch (SharedFavouriteConflictException)
        {
            if (closing || IsDisposed) return;
            var choice = MessageBox.Show(parent.Visible && !parent.IsDisposed ? parent : this,
                "Favourites changed on both devices. Merge the copies to keep entries from both? For entries in both copies, this PC’s names and order take priority. An entry deleted on only one device may return.",
                "Shared Favourites", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
            if (choice == DialogResult.Yes)
            {
                syncingFavourites = false;
                await SyncSharedFavourites(parent, merge: true);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            if (!closing && !IsDisposed) ReportSharedFavourites(parent, error.Message);
        }
        finally { syncingFavourites = false; }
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
}
