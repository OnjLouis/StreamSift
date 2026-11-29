namespace StreamSift;

internal sealed partial class MainWindow
{
    private readonly FavouriteStore favourites;
    private bool showingFavourites;
    private ResultView favouriteView;
    private Uri? searchSelection, favouriteSelection, lastPlayed;
    private string searchStatus = "Ready.";
    private string searchResultQuery = "", favouriteResultQuery = "";

    private Station[] ActiveResults => showingFavourites ? favourites.Items : searchResults;
    private ResultView ActiveView => showingFavourites ? favouriteView : resultView;
    private bool FileColumns => showingFavourites ? favourites.Items.Any(row => row.IsTrack) : fileIndexResults;
    internal bool ShowingFavourites => showingFavourites;

    private void UpdateFavouritesCommands(Station? selected)
    {
        bool idle = scan == null;
        Enable("show-favourites", idle);
        Enable("import-favourites", idle);
        Enable("export-favourites", idle && favourites.Items.Length > 0);
        Enable("random", idle && visibleResults.Length > 0);
        Enable("toggle-favourite", idle && selected != null);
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
            searchStatus = StatusText;
        }
        showingFavourites = !showingFavourites;
        resultQuery = showingFavourites ? favouriteResultQuery : searchResultQuery;
        resultsLabel.SetTextWithMnemonic(showingFavourites ? "Favourite_s:" : "Re_sults:");
        results.SetTooltipText(showingFavourites ? "Press Escape or Ctrl+Shift+B to return to search results." : null);
        RenderResults(preserveSelection: false, restoredSelection: showingFavourites ? favouriteSelection : searchSelection);
        SetStatus(showingFavourites ? (favourites.Items.Length == 0 ? "No favourites." :
            $"Showing {visibleResults.Length} of {favourites.Items.Length} favourites.") +
            " Press Escape to return to search results." : searchStatus);
        if (visibleResults.Length > 0) FocusResults();
        else status.GrabFocus();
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
            bool added = favourites.Toggle(row);
            RefreshFavourites();
            SetStatus(added ? "Added to Favourites." : "Removed from Favourites.");
        });
    }

    private void RefreshFavourites()
    {
        favouriteView = favouriteView.RetainAvailable(favourites.Items);
        menuSignature = "";
        if (showingFavourites)
        {
            bool hadFocus = HasFocus(results) || HasFocus(details);
            RenderResults(preserveSelection: true);
            if (hadFocus && visibleResults.Length == 0) status.GrabFocus();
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

    private Task ImportFavourites() => Modal(async () =>
    {
        var path = await Files.OpenAsync(Window, "Import Favourites", null, Files.PlaylistFilters(includeM3u: true));
        if (path == null) return;
        try
        {
            await using var file = File.OpenRead(path);
            var list = await FavouritePlaylist.ReadAsync(file);
            if (closing) return;
            int added = favourites.Merge(list.Stations);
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
        var path = await Files.SaveAsync(Window, "Export Favourites", null, "Favourites.m3u8", Files.PlaylistFilters(includeM3u: true));
        if (path == null) return;
        await SafeActionAsync(() =>
        {
            FavouriteStore.WriteFile(path, FavouritePlaylist.Export(favourites.Items));
            SetStatus("Favourites exported.");
        });
    });
}
