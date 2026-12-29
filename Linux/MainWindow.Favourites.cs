namespace StreamSift;

internal sealed partial class MainWindow
{
    private readonly FavouriteStore favourites;
    private bool syncingFavourites;
    private readonly Gtk.ListBox favouritePlaylists = Gtk.ListBox.New();
    private readonly Gtk.MenuButton playlistActions = Gtk.MenuButton.New();
    private Gtk.Box playlistPanel = null!;
    private string?[] playlistKeys = [];
    private string? favouritePlaylist;
    private bool rebuildingPlaylists;
    private bool showingFavourites;
    private ResultView favouriteView;
    private Uri? searchSelection, favouriteSelection, lastPlayed;
    private string searchStatus = "Ready.";
    private string searchResultQuery = "", favouriteResultQuery = "";

    private Station[] ActiveResults => showingFavourites ? favourites.InGroup(favouritePlaylist) : searchResults;
    private ResultView ActiveView => showingFavourites ? favouriteView : resultView;
    private bool FileColumns => showingFavourites ? ActiveResults.Any(row => row.IsTrack) : fileIndexResults;
    internal bool ShowingFavourites => showingFavourites;

    private void UpdateFavouritesCommands(Station? selected)
    {
        bool idle = scan == null;
        Enable("show-favourites", idle);
        Enable("import-favourites", idle);
        Enable("export-favourites", idle && favourites.Items.Length > 0);
        Enable("go-playlists", idle && showingFavourites);
        Enable("delete-favourite-playlist", idle && showingFavourites && favouritePlaylist != null);
        Enable("remove-selected-favourites", CanRemoveSelectedFavourites);
        Enable("random", idle && visibleResults.Any(row => !PodcastOpml.IsFeed(row) && !FavouritePlaylist.IsPlaylist(row)));
        Enable("toggle-favourite", idle && selected != null);
    }

    private Gtk.Box BuildFavouritePlaylists()
    {
        playlistPanel = Gtk.Box.New(Gtk.Orientation.Vertical, 6);
        playlistPanel.Visible = false;
        var caption = Gtk.Label.New("Playlists:");
        caption.Xalign = 0;
        caption.Hexpand = true;
        var header = Gtk.Box.New(Gtk.Orientation.Horizontal, 4);
        header.Append(caption);
        var popover = Gtk.Popover.New();
        var commands = Gtk.Box.New(Gtk.Orientation.Vertical, 2);
        void AddCommand(string label, string action)
        {
            var button = Gtk.Button.NewWithLabel(label);
            Accessibility.SetLabel(button, label);
            button.SetActionName("win." + action);
            button.OnClicked += (_, _) => popover.Popdown();
            commands.Append(button);
        }
        AddCommand("Delete Playlist...", "delete-favourite-playlist");
        AddCommand("Import Favourites...", "import-favourites");
        AddCommand("Export Favourites...", "export-favourites");
        popover.SetChild(commands);
        Accessibility.SetLabel(popover, "Playlist actions");
        playlistActions.SetLabel("Actions");
        Accessibility.SetLabel(playlistActions, "Playlist actions");
        playlistActions.SetPopover(popover);
        header.Append(playlistActions);
        playlistPanel.Append(header);
        var scroller = Scrolled(favouritePlaylists, 7);
        scroller.SetSizeRequest(165, -1);
        playlistPanel.Append(scroller);
        favouritePlaylists.SelectionMode = Gtk.SelectionMode.Browse;
        Accessibility.SetLabel(favouritePlaylists, "Favourite playlists");
        favouritePlaylists.OnSelectedRowsChanged += (_, _) =>
        {
            if (!showingFavourites || rebuildingPlaylists || favouritePlaylists.GetSelectedRow() is not { } row) return;
            favouritePlaylist = playlistKeys[row.GetIndex()];
            favouriteView = favouriteView.RetainAvailable(ActiveResults);
            RenderResults(preserveSelection: false);
            SetStatus($"{visibleResults.Length} favourites.");
        };
        AddKeys(favouritePlaylists, (key, modifiers) =>
        {
            if (OpensMenu(key, modifiers)) { playlistActions.Popup(); return true; }
            if (modifiers == 0 && key == Gdk.Constants.KEY_Delete) { DeleteFavouritePlaylist(); return true; }
            return false;
        });
        AddRightClick(favouritePlaylists, (clicked, _, _) =>
        {
            if (clicked != null) favouritePlaylists.SelectRow(clicked);
            playlistActions.Popup();
        });
        help[favouritePlaylists] = "Use Up and Down to choose a playlist, then Tab for its entries. " +
            "Press Shift+F10 for the playlist menu or Delete to remove a playlist after confirmation.";
        return playlistPanel;
    }

    private void FocusFavouritePlaylists() => favouritePlaylists.GetSelectedRow()?.GrabFocus();

    private void RefreshFavouritePlaylists()
    {
        playlistPanel.Visible = showingFavourites;
        if (!showingFavourites) return;
        string?[] keys = [null, .. favourites.Groups.Select(group => group.Key)];
        if (playlistKeys.SequenceEqual(keys)) return;
        rebuildingPlaylists = true;
        try
        {
            while (favouritePlaylists.GetFirstChild() is { } child) favouritePlaylists.Remove(child);
            playlistKeys = keys;
            favouritePlaylists.Append(Dialogs.TextRow("All Favourites"));
            foreach (var group in favourites.Groups) favouritePlaylists.Append(Dialogs.TextRow(group.DisplayName));
            int index = Math.Max(0, Array.IndexOf(keys, favouritePlaylist));
            favouritePlaylist = keys[index];
            favouritePlaylists.SelectRow(favouritePlaylists.GetRowAtIndex(index));
        }
        finally { rebuildingPlaylists = false; }
    }

    private bool CanRemoveSelectedFavourites => showingFavourites && scan == null && !syncingFavourites &&
        SelectedStreams().Length > 0;

    private void RemoveSelectedFavourites() => _ = Modal(async () =>
    {
        if (!CanRemoveSelectedFavourites) return;
        var selected = SelectedStreams();
        var group = favouritePlaylist;
        var name = favourites.Groups.FirstOrDefault(playlist => playlist.Key == group)?.DisplayName;
        string scope = group == null ? "from all playlists" : $"from “{name}”";
        string count = $"{selected.Length} {(selected.Length == 1 ? "favourite" : "favourites")}";
        if (!await Dialogs.TextAsync(Window, "Remove Selected Favourites", $"Remove {count} {scope}?" +
            (group == null ? "" : " Copies in other playlists will stay there."),
            primaryAction: "_Remove", cancelByDefault: true)) return;
        await SafeActionAsync(() =>
        {
            if (!favourites.Remove(selected.Select(station => station.Url), group)) return;
            RefreshFavourites();
            if (visibleResults.Length == 0) FocusFavouritePlaylists();
            else FocusResults();
            SetStatus($"Removed {count} {scope}.");
        });
    });

    private void DeleteFavouritePlaylist() => _ = Modal(async () =>
    {
        if (!showingFavourites || scan != null || favouritePlaylist is not string key) return;
        var group = favourites.Groups.Single(group => group.Key == key);
        if (!await Dialogs.TextAsync(Window, "Delete Playlist",
            $"Delete “{group.DisplayName}” and all its entries? Copies in other playlists will stay there.",
            primaryAction: "_Delete", cancelByDefault: true)) return;
        await SafeActionAsync(() =>
        {
            if (!favourites.RemoveGroup(key)) return;
            RefreshFavourites();
            favouritePlaylists.GetSelectedRow()?.GrabFocus();
            SetStatus($"Deleted playlist “{group.DisplayName}”.");
        });
    });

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
            searchStatus = StatusText;
        }
        showingFavourites = !showingFavourites;
        RefreshFavouritePlaylists();
        resultQuery = showingFavourites ? favouriteResultQuery : searchResultQuery;
        resultsLabel.SetTextWithMnemonic(showingFavourites ? "Favourite_s:" : "Re_sults:");
        results.SetTooltipText(showingFavourites ? "Press Escape or Ctrl+Shift+B to return to search results." : null);
        RenderResults(preserveSelection: false, restoredSelection: showingFavourites ? favouriteSelection : searchSelection);
        SetStatus(showingFavourites ? (favourites.Items.Length == 0 ? "No favourites." :
            $"Showing {visibleResults.Length} of {favourites.Items.Length} favourites.") +
            " Press Escape to return to search results." : searchStatus);
        if (visibleResults.Length > 0) FocusResults();
        else if (showingFavourites) favouritePlaylists.GetSelectedRow()?.GrabFocus();
        else status.GrabFocus();
        if (showingFavourites) CheckSharedFavourites();
    }

    private void ToggleFavourite()
    {
        if (scan != null || SelectedStreams() is not [var row]) return;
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
        menuSignature = "";
        if (showingFavourites)
        {
            bool hadFocus = HasFocus(results) || HasFocus(details);
            RenderResults(preserveSelection: true);
            if (hadFocus && visibleResults.Length == 0) status.GrabFocus();
        }
        else UpdateSelection();
    }

    private string PlaylistsAndFavouritesFolder => favourites.FolderForPlaylistsAndFavourites(preferences.ExportFolder);

    private const uint FavouriteSyncIntervalSeconds = 30;
    private uint favouriteSyncTimer;
    private enum FavouriteSyncFeedback { Automatic, Refresh, Settings }

    private void StartFavouriteSync()
    {
        favouriteSyncTimer = GLib.Functions.TimeoutAddSeconds(GLib.Constants.PRIORITY_DEFAULT_IDLE, FavouriteSyncIntervalSeconds, () =>
        {
            CheckSharedFavourites();
            return true;
        });
        CheckSharedFavourites();
    }

    private void CheckSharedFavourites()
    {
        if (!closing && !syncingFavourites && favourites.SharedFolder?.IsAutomatic(LinuxPaths.DefaultPlaylistFolder) == true)
            _ = SyncSharedFavourites(Window, FavouriteSyncFeedback.Automatic);
    }

    private async Task ChangePlaylistsAndFavouritesFolder(Gtk.Window parent, bool useDefault)
    {
        if (syncingFavourites) return;
        syncingFavourites = true;
        try
        {
            var folder = useDefault ? LinuxPaths.DefaultPlaylistFolder :
                await Files.FolderAsync(parent, "Choose Playlists and Favourites Folder", PlaylistsAndFavouritesFolder);
            if (folder != null && !closing)
            {
                var previous = favourites.SharedFolder;
                var checkpoint = folder == previous?.Folder ? previous?.Checkpoint : null;
                var next = new SharedFolderSettings(folder, checkpoint, Automatic: !useDefault);
                if (next != previous)
                {
                    favourites.SetSharedFolder(next);
                    if (showingFavourites) UpdateSelection();
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (!closing) await Dialogs.TextAsync(parent.Visible ? parent : Window, "Playlists and Favourites", error.Message);
        }
        finally { syncingFavourites = false; }
        CheckSharedFavourites();
    }

    private async Task SyncSharedFavourites(Gtk.Window parent, FavouriteSyncFeedback feedback = FavouriteSyncFeedback.Settings)
    {
        if (closing) return;
        if (syncingFavourites)
        {
            if (feedback == FavouriteSyncFeedback.Refresh) SetStatus("Favourites are already syncing.");
            return;
        }
        syncingFavourites = true;
        if (feedback != FavouriteSyncFeedback.Automatic) SetStatus("Syncing favourites.");
        try
        {
            var previous = favourites.SharedFolder;
            var location = previous ?? new SharedFolderSettings(PlaylistsAndFavouritesFolder, null);
            var groups = favourites.ReadGroupsForSync();
            var synced = await Task.Run(() =>
            {
                if (location.Folder == LinuxPaths.DefaultPlaylistFolder) Directory.CreateDirectory(location.Folder);
                return SharedFavouriteFolder.Sync(location.Folder, groups, location.Checkpoint, mergeConflicts: true);
            });
            if (closing || favourites.SharedFolder != previous) return;
            bool imported = !SharedFavouriteFolder.Matches(groups, synced.Checkpoint);
            if (imported && !ReferenceEquals(groups, favourites.Groups))
                throw new IOException("Favourites changed during sync. Run sync again to reconcile both copies.");
            if (imported)
            {
                favourites.ApplyShared(synced.Groups);
                RefreshFavourites();
            }
            var next = location with { Checkpoint = synced.Checkpoint };
            if (next != previous) favourites.SetSharedFolder(next);
            string summary = SharedFavouriteFolder.SyncSummary(favourites.Groups);
            if (feedback != FavouriteSyncFeedback.Automatic) SetStatus(summary);
            if (feedback == FavouriteSyncFeedback.Settings)
                await Dialogs.TextAsync(parent.Visible ? parent : Window, "Shared Favourites", summary);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            if (closing || feedback == FavouriteSyncFeedback.Automatic) return;
            SetStatus(error.Message);
            if (feedback == FavouriteSyncFeedback.Settings)
                await Dialogs.TextAsync(parent.Visible ? parent : Window, "Shared Favourites", error.Message);
        }
        finally
        {
            syncingFavourites = false;
            if (!closing) UpdateSelection();
        }
    }

    private void PlayRandom()
    {
        if (scan != null || visibleResults.Length == 0) return;
        var playable = visibleResults.Where(row => !PodcastOpml.IsFeed(row) && !FavouritePlaylist.IsPlaylist(row)).ToArray();
        if (playable.Length == 0) return;
        var choices = playable.Where(row => row.Url != lastPlayed).ToArray();
        if (choices.Length == 0) choices = playable;
        Play([choices[Random.Shared.Next(choices.Length)]], random: true);
    }

    private Task ImportFavourites() => Modal(async () =>
    {
        var path = await Files.OpenAsync(Window, "Import Favourites", PlaylistsAndFavouritesFolder, Files.FavouriteImportFilters());
        if (path == null) return;
        try
        {
            await using var file = File.OpenRead(path);
            if (PodcastOpml.IsFile(path))
            {
                var feeds = await PodcastOpml.ReadAsync(file);
                if (closing) return;
                string summary = favourites.ImportPodcasts(feeds);
                RefreshFavourites();
                SetStatus(summary);
                return;
            }
            var list = await FavouritePlaylist.ReadAsync(file);
            if (closing) return;
            int added = favourites.Merge(list.Stations, list.IsStreamSiftExport ? null : FavouriteStore.PlaylistName(path),
                skipExisting: list.IsStreamSiftExport);
            if (added > 0) RefreshFavourites();
            SetStatus(FavouritePlaylist.ImportSummary(list, added));
        }
        catch (InvalidDataException error) { if (!closing) await Dialogs.TextAsync(Window, "Import Favourites", error.Message); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (!closing) await Dialogs.TextAsync(Window, "Import Favourites", "Could not read the playlist or save Favourites.");
        }
    });

    private void ExportFavourites() => _ = Modal(async () =>
    {
        var podcasts = PodcastOpml.FromFavourites(favourites.Items);
        var name = podcasts.Length == favourites.Items.Length ? PodcastOpml.Filename : "StreamSift Favourites.m3u8";
        var path = await Files.SaveAsync(Window, "Export Favourites", PlaylistsAndFavouritesFolder, name,
            Files.PlaylistFilters(includeM3u: true));
        if (path == null) return;
        await SafeActionAsync(() =>
        {
            if (PodcastOpml.IsFile(path))
            {
                FavouriteStore.WriteFile(path, PodcastOpml.Export(podcasts));
                SetStatus("Podcast subscriptions exported.");
                return;
            }
            FavouriteStore.WriteFile(path, FavouritePlaylist.Export(favourites.Items));
            SetStatus("Favourites exported.");
        });
    });
}
