namespace StreamSift;

internal sealed partial class MainWindow
{
    /// <summary>Checks the window's state machine without showing it. Returns the failures.</summary>
    internal List<string> CheckControls()
    {
        var problems = new List<string>();
        void Check(bool ok, string message) { if (!ok) problems.Add(message); }

        Check(!IsEnabled("go-results") && !IsEnabled("go-details") && !IsEnabled("refresh") && !IsEnabled("filter") &&
            !IsEnabled("copy") && !IsEnabled("toggle-favourite") && !IsEnabled("clear-history") && IsEnabled("find"),
            "An empty window offers only search commands.");
        Check(StatusText == "Ready.", "Status starts at Ready.");
        var sample = new ModalDialog<bool>(Window, "Receiver test");
        var close = sample.AddButton("_Close", () => sample.Finish(false));
        Check(close.GetTooltipText()?.Contains("Escape") == true, "Dialog buttons describe how to close with the keyboard.");
        var listForHelp = Gtk.ListBox.New();
        listForHelp.SetTooltipText("Receiver list help");
        var rowForHelp = Dialogs.TextRow("A receiver");
        listForHelp.Append(rowForHelp);
        sample.Content.Append(listForHelp);
        Check(ModalDialog<bool>.HelpFor(rowForHelp) == "Receiver list help", "F1 on a list row reaches its parent control.");
        sample.Window.Destroy();
        Check(IsEnabled("browse-genres") && browseGenres.Sensitive && RadioGenres.Names.Count >= 150 &&
            RadioGenres.Names.Contains("Afrobeats") && RadioGenres.Names.Contains("Drum and Bass"),
            "The window offers genre discovery from the shared catalogue.");
        Check(toolbar.Visible && !favouriteTool.Focusable && !favouriteTool.Sensitive, "The toolbar follows action state without entering the Tab order.");
        ToggleToolbar();
        Check(!toolbar.Visible && menuSignature.Contains("_Show Toolbar", StringComparison.Ordinal), "The menu can show the hidden toolbar.");
        ToggleToolbar();
        Check(toolbar.Visible, "The toolbar can be restored.");

        var page = new Uri("https://example.com/");
        var a = new Station("Theme", new Uri(page, "fallback"), "MP3", 192, page, false);
        var b = a with { Url = new Uri(page, "themestream"), Format = "AAC" };
        lastSearch = ("https://example.org/", SearchMethod.Passive);
        searchResults = [a, b];
        RenderResults(preserveSelection: false);
        // Focus tracking compares wrappers, so GirCore must return the same object for a widget.
        Check(ReferenceEquals(resultRows[0].GetParent(), results), "GTK widgets keep one managed wrapper.");
        Check(resultRows.Count == 2 && resultLines[0] == "Theme, MP3, 192 kbps" && resultRows[0].IsSelected() && !resultRows[1].IsSelected(),
            "Rendering selects the first result.");
        Check(IsEnabled("play") && IsEnabled("open-browser") && IsEnabled("copy") && IsEnabled("toggle-favourite") &&
            IsEnabled("refresh") && IsEnabled("filter") && IsEnabled("go-details"), "One selected result enables its commands.");
        Check(detailRows.Length > 0 && SelectedDetail is { Kind: DetailKind.StreamAddress } detail && detail.Value == a.Url.AbsoluteUri,
            "Details follow the selected result.");

        SelectAllStreams();
        Check(SelectedStreams().SequenceEqual([a, b]) && !IsEnabled("play") && !IsEnabled("open-browser") && IsEnabled("save-playlist") &&
            StatusText == "2 streams selected." && detailRows.Any(row => row.Text == "Selection: Details for the first of 2 streams") &&
            menuSignature.Contains("_Copy addresses", StringComparison.Ordinal), "Selecting both streams updates commands, details and menus.");

        resultView = new ResultView("AAC");
        RenderResults(preserveSelection: true);
        Check(visibleResults.SequenceEqual([b]) && Selected == b, "A format filter keeps the matching selection.");
        resultView = new ResultView(Order: ResultOrder.NameDescending);
        RenderResults(preserveSelection: false);
        resultQuery = "themestream";
        FindResult(backwards: false, fromStart: true);
        Check(Selected == b, "Find in results selects the match.");
        resultQuery = "nothing here";
        FindResult(backwards: false);
        Check(StatusText == "No match in the visible results.", "A failed find is reported.");

        results.UnselectAll();
        results.SelectRow(resultRows[Array.IndexOf(visibleResults, a)]);
        ToggleFavourite();
        Check(favourites.Items.Select(row => row.Url).SequenceEqual([a.Url]) && StatusText == "Added to Favourites." &&
            menuSignature.Contains("_Remove from Favourites", StringComparison.Ordinal) &&
            favouriteTool.GetLabel() == "Remove from Favourites", "The menu and toolbar both reflect a saved favourite.");
        SwitchFavourites();
        Check(showingFavourites && visibleResults.SequenceEqual([a]) && !IsEnabled("refresh") && IsEnabled("export-favourites") &&
            StatusText.EndsWith("Press Escape to return to search results.", StringComparison.Ordinal) &&
            resultsLabel.GetLabel() == "Favou_rites:", "Favourites replace the results.");
        favourites.SetSharedFolder(new(Path.GetTempPath(), null, Automatic: false));
        UpdateSelection();
        Check(IsEnabled("refresh") && menuSignature.Contains("R_efresh Favourites", StringComparison.Ordinal),
            "F5 is available in Favourites when a shared folder is configured.");
        Check(EscapeMainWindow() && !showingFavourites && visibleResults.Length == 2 && IsEnabled("refresh"),
            "Escape returns from Favourites to the results.");
        SwitchFavourites();
        ToggleFavourite();
        Check(favourites.Items.Length == 0 && visibleResults.Length == 0 && !IsEnabled("export-favourites") && !IsEnabled("random"),
            "Removing the last favourite empties the view.");
        favourites.Merge([a], "First Playlist");
        favourites.Merge([a, b], "Second Playlist");
        RefreshFavourites();
        favouritePlaylists.SelectRow(favouritePlaylists.GetRowAtIndex(1));
        Check(playlistPanel.Visible && visibleResults.SequenceEqual([a]) && IsEnabled("delete-favourite-playlist"),
            "Selecting a playlist shows its entries and enables Delete Playlist.");
        favourites.RemoveGroup("First Playlist");
        RefreshFavourites();
        Check(favouritePlaylists.GetSelectedRow()?.GetIndex() == 0 && !IsEnabled("delete-favourite-playlist") &&
            favourites.InGroup("Second Playlist").Length == 2, "Removing the playlist leaves copies in other groups.");
        SwitchFavourites();

        history = ["second.example", "first.example"];
        urlEntry.SetText("current.example");
        RefreshHistory();
        Check(IsEnabled("clear-history") && urlEntry.GetText() == "current.example", "Recent searches keep the typed text.");
        ResetSearch();
        Check(urlEntry.GetText() == "" && resultRows.Count == 0 && detailRows.Length == 0 && !IsEnabled("refresh") &&
            !IsEnabled("filter") && resultView == default && StatusText == "Ready.", "New search clears the results.");

        var track = a with { IsTrack = true, Bitrate = null };
        searchResults = [track, track with { Url = b.Url, Name = "Another" }];
        fileIndexResults = true;
        resultView = ResultView.ForSearch(fileIndex: true);
        RenderResults(preserveSelection: false);
        SelectAllStreams();
        Check(IsEnabled("play") && StatusText == "2 tracks selected." && menuSignature.Contains("_Play selected tracks", StringComparison.Ordinal),
            "Several tracks can be played together.");

        ApplyLastResults(new LastResults("example.com", SearchMethod.Passive, [a, b], new ResultView(Order: ResultOrder.NameAscending), b.Url));
        Check(urlEntry.GetText() == "example.com" && StatusText.StartsWith("Restored 2 streams", StringComparison.Ordinal) &&
            Selected?.Url == b.Url && IsEnabled("refresh"), "Saved results are restored with their selection.");
        return problems;
    }
}
