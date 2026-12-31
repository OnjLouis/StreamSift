using System.Globalization;

namespace StreamSift;

/// <summary>A modal window that completes once with a value, then closes.</summary>
internal sealed class ModalDialog<T>
{
    private readonly TaskCompletionSource<T?> result = new();
    internal Gtk.Window Window { get; }
    internal Gtk.Box Content { get; }
    internal Gtk.Box Buttons { get; }
    internal Action? OpenManual { get; set; }
    internal bool IsHelp { get; set; }
    internal string? HelpTitle { get; set; }
    internal string? HelpText { get; set; }

    internal ModalDialog(Gtk.Window owner, string title, int width = 460)
    {
        Window = Gtk.Window.New();
        Window.SetTitle(title);
        Window.SetTransientFor(owner);
        Window.SetModal(true);
        Window.SetDestroyWithParent(true);
        Window.SetDefaultSize(width, -1);
        Content = Gtk.Box.New(Gtk.Orientation.Vertical, 8);
        Content.MarginTop = Content.MarginBottom = Content.MarginStart = Content.MarginEnd = 12;
        Buttons = Gtk.Box.New(Gtk.Orientation.Horizontal, 8);
        Buttons.Halign = Gtk.Align.End;
        Buttons.MarginTop = 4;
        var outer = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
        outer.Append(Content);
        var footer = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
        footer.MarginStart = footer.MarginEnd = footer.MarginBottom = 12;
        footer.Append(Buttons);
        outer.Append(footer);
        Window.SetChild(outer);
        var help = Gtk.EventControllerKey.New();
        help.SetPropagationPhase(Gtk.PropagationPhase.Capture);
        help.OnKeyPressed += (sender, args) =>
        {
            if (args.Keyval != Gdk.Constants.KEY_F1 ||
                (args.State & (Gdk.ModifierType.ControlMask | Gdk.ModifierType.AltMask | Gdk.ModifierType.ShiftMask)) != 0)
                return false;
            if (!IsHelp) _ = ShowHelpAsync(title);
            return true;
        };
        Window.AddController(help);
        var keys = Gtk.EventControllerKey.New();
        keys.OnKeyPressed += (_, args) =>
        {
            if (args.Keyval != Gdk.Constants.KEY_Escape) return false;
            Finish(default);
            return true;
        };
        Window.AddController(keys);
        Window.OnCloseRequest += (_, _) =>
        {
            result.TrySetResult(default);
            return false;
        };
    }

    // Entries, lists and drop-downs delegate focus to child widgets.
    internal static string? HelpFor(Gtk.Widget? widget)
    {
        for (var current = widget; current != null; current = current.GetParent())
            if (current.GetTooltipText() is { Length: > 0 } hint) return hint;
        return null;
    }

    private async Task ShowHelpAsync(string title)
    {
        var focused = Window.GetFocus();
        string hint = HelpText ?? HelpFor(focused) ?? "Tab moves through the controls. Escape closes this window.";
        await Dialogs.TextAsync(Window, HelpTitle ?? title + " help", hint, manual: OpenManual, isHelp: true);
        if (Window.Visible && focused?.GetRoot() == Window) focused.GrabFocus();
    }

    internal Gtk.Button AddButton(string mnemonic, Action click, bool isDefault = false, string? hint = null)
    {
        var button = Gtk.Button.NewWithMnemonic(mnemonic);
        button.SetTooltipText(hint ?? mnemonic switch
        {
            "_Close" => "Escape. Close this window and return to the previous control.",
            "_Cancel" => "Escape. Return without applying pending changes.",
            "_Delete" => "Delete this playlist and its entries. Copies in other playlists stay.",
            "_Remove" => "Remove the selected entries from this list.",
            "_Later" => "Escape. Postpone the update.",
            "_Install Update" => "Install the verified update and reopen StreamSift.",
            "Open _releases" => "Open the release history in your browser.",
            "Andre's software c_atalogue" => "Open the software catalogue in your browser.",
            "_OK" => "Enter. Save preferences and close.",
            "_Apply" => "Enter. Apply the selected filters and sort order.",
            "_Find" => "Enter. Find matching text in the results.",
            "_Open" => "Enter. Show episodes of the selected podcast.",
            "_Search" => "Enter. Find stations in the selected genre.",
            "Radio _Receivers" => "Browse public receivers instead of genres.",
            "Open _manual" => "Open the StreamSift manual.",
            "_Play" => "Enter. Play the selected receiver.",
            "Play _Random" => "Play a random receiver from the filtered list.",
            "Add to Fa_vourites" => "Ctrl+D. Save the selected receiver in Favourites.",
            "Open receiver _website" => "Alt+Enter. Open the selected receiver in your browser.",
            "Filter and _Sort" => "Filter receivers by type, country or tuning access and choose their order.",
            "Check _Tuning Access" => "Check which matching receivers allow guest tuning.",
            "Frequency di_rectory" => "Browse schedules and tune by frequency and mode.",
            "_Listening Options" => "Adjust reception and read the signal level.",
            "Read _Signal Level" => "Read the latest signal strength.",
            "_Favourite" => "Save or remove the selected frequency and mode on this device.",
            "_Previous" => "Show the previous page of frequencies.",
            "Ne_xt" => "Show the next page of frequencies.",
            _ => $"Choose {mnemonic.Replace("_", "")} in this dialog."
        });
        button.OnClicked += (_, _) => click();
        Buttons.Append(button);
        if (isDefault) Window.SetDefaultWidget(button);
        return button;
    }

    internal void Finish(T? value)
    {
        if (!result.TrySetResult(value)) return;
        Window.Close();
    }

    internal Task<T?> ShowAsync(Gtk.Widget? focus = null)
    {
        Window.Present();
        focus?.GrabFocus();
        return result.Task;
    }

    internal static Gtk.Label Caption(string mnemonic, Gtk.Widget target)
    {
        var label = Gtk.Label.NewWithMnemonic(mnemonic);
        label.SetMnemonicWidget(target);
        label.Xalign = 0;
        return label;
    }
}

internal static class Dialogs
{
    /// <summary>A list row whose accessible name is its full text.</summary>
    internal static Gtk.ListBoxRow TextRow(string text)
    {
        var label = Gtk.Label.New(text);
        label.Xalign = 0;
        label.Ellipsize = Pango.EllipsizeMode.End;
        label.MarginTop = label.MarginBottom = 3;
        label.MarginStart = label.MarginEnd = 6;
        var row = Gtk.ListBoxRow.New();
        // No tooltip: GTK exposes it as a description, so screen readers would read the row twice.
        row.SetChild(label);
        Accessibility.SetLabel(row, text);
        return row;
    }

    internal const string ReviewHelpTitle = "Review text help";

    internal static Gtk.TextView ReadOnlyText(string body, bool wrap)
    {
        var buffer = Gtk.TextBuffer.New(null);
        buffer.SetText(body.ReplaceLineEndings("\n"), -1);
        var text = Gtk.TextView.NewWithBuffer(buffer);
        text.Editable = false;
        // A visible caret lets screen readers and keyboard users move through the text.
        text.CursorVisible = true;
        text.WrapMode = wrap ? Gtk.WrapMode.WordChar : Gtk.WrapMode.None;
        text.LeftMargin = text.RightMargin = text.TopMargin = text.BottomMargin = 6;
        return text;
    }

    /// <summary>Shows read-only text. Returns true when the primary action is chosen.</summary>
    internal static async Task<bool> TextAsync(Gtk.Window owner, string title, string body, bool wrap = true,
        string? primaryAction = null, (string Caption, Action Run)? link = null, Action? manual = null, bool review = false,
        string cancelAction = "_Cancel", bool cancelByDefault = false, bool isHelp = false)
    {
        var dialog = new ModalDialog<bool?>(owner, title, 560);
        var text = ReadOnlyText(isHelp ? ContextGuide.HelpLines(body) : body, wrap);
        if (isHelp)
        {
            Accessibility.SetLabel(text, "Help text");
            var buffer = text.GetBuffer();
            buffer.GetStartIter(out var start);
            buffer.PlaceCursor(start);
        }
        dialog.IsHelp = isHelp;
        if (review) dialog.HelpTitle = ReviewHelpTitle;
        text.SetTooltipText(review ? ContextGuide.ReviewText : "Read or copy the text. Escape closes.");
        var scroller = Gtk.ScrolledWindow.New();
        scroller.SetChild(text);
        scroller.SetSizeRequest(-1, 220);
        scroller.Vexpand = true;
        dialog.Content.Append(scroller);
        if (primaryAction != null) dialog.AddButton(primaryAction, () => dialog.Finish(true), isDefault: !cancelByDefault);
        if (link is { } extra) dialog.AddButton(extra.Caption, extra.Run);
        if (manual != null) dialog.AddButton("Open _manual", manual);
        dialog.AddButton(primaryAction == null ? "_Close" : cancelAction, () => dialog.Finish(false),
            isDefault: primaryAction == null || cancelByDefault);

        return await dialog.ShowAsync(text) == true;
    }

    internal static Task<ResultView?> FilterAsync(Gtk.Window owner, IReadOnlyList<Station> stations, ResultView current)
    {
        var dialog = new ModalDialog<ResultView?>(owner, "Filter and sort");
        var formats = ResultView.Formats(stations);
        var formatNames = formats.Prepend("All formats").ToArray();
        var format = Gtk.DropDown.NewFromStrings(formatNames);
        int formatIndex = current.Format == null ? 0 : Array.FindIndex(formats, f => string.Equals(f, current.Format, StringComparison.OrdinalIgnoreCase)) + 1;
        format.Selected = (uint)Math.Max(0, formatIndex);
        bool tracks = stations.Any(s => s.IsTrack);
        var orders = ResultView.AvailableOrders(stations);
        var sort = Gtk.DropDown.NewFromStrings(orders.Select(order => ResultView.OrderLabel(order, tracks)).ToArray());
        sort.Selected = (uint)Math.Max(0, Array.IndexOf(orders, current.Order));
        var grid = Gtk.Grid.New();
        grid.RowSpacing = 8;
        grid.ColumnSpacing = 12;
        grid.Attach(ModalDialog<ResultView?>.Caption("_Format:", format), 0, 0, 1, 1);
        grid.Attach(format, 1, 0, 1, 1);
        grid.Attach(ModalDialog<ResultView?>.Caption("Sort _by:", sort), 0, 1, 1, 1);
        grid.Attach(sort, 1, 1, 1, 1);
        format.SetTooltipText("Limit results to one format. All formats removes the filter.");
        sort.SetTooltipText("Choose how to order matching results. Missing values appear last.");
        format.Hexpand = sort.Hexpand = true;
        dialog.Content.Append(grid);
        dialog.AddButton("_Apply", () => dialog.Finish(new ResultView(
            format.Selected == 0 || format.Selected > formats.Length ? null : formats[format.Selected - 1],
            sort.Selected < orders.Length ? orders[sort.Selected] : ResultOrder.Search)), isDefault: true);
        dialog.AddButton("_Cancel", () => dialog.Finish(null));
        return dialog.ShowAsync(format);
    }

    internal static Task<string?> FindAsync(Gtk.Window owner, string current)
    {
        var dialog = new ModalDialog<string?>(owner, "Find in results");
        var field = Gtk.Entry.New();
        field.SetTooltipText("Find visible results by name, format or address.");
        field.SetText(current);
        field.ActivatesDefault = true;
        field.Hexpand = true;
        var row = Gtk.Box.New(Gtk.Orientation.Horizontal, 12);
        row.Append(ModalDialog<string?>.Caption("Find _what:", field));
        row.Append(field);
        dialog.Content.Append(row);
        var find = dialog.AddButton("_Find", () =>
        {
            var query = field.GetText().Trim();
            if (query.Length != 0) dialog.Finish(query);
        }, isDefault: true);
        find.Sensitive = current.Trim().Length != 0;
        field.OnChanged += (_, _) => find.Sensitive = field.GetText().Trim().Length != 0;
        dialog.AddButton("_Cancel", () => dialog.Finish(null));
        return dialog.ShowAsync(field);
    }

    internal static string ShowLabel(PodcastShow show) =>
        show.Publisher is { Length: > 0 } publisher ? $"{show.Title}, {publisher}" : show.Title;

    internal static Task<(string? Genre, bool BrowseReceivers)?> BrowseGenresAsync(Gtk.Window owner, Action openManual)
    {
        const string hint = "Type to filter genres. Tab enters the list.";
        var dialog = new ModalDialog<(string?, bool)?>(owner, "Browse Genres", 480);
        var filter = Gtk.Entry.New();
        filter.SetTooltipText(hint);
        filter.ActivatesDefault = true;
        var list = Gtk.ListBox.New();
        list.SelectionMode = Gtk.SelectionMode.Browse;
        var scroller = Gtk.ScrolledWindow.New();
        scroller.SetChild(list);
        scroller.SetSizeRequest(-1, 240);
        scroller.Vexpand = true;
        dialog.Content.Append(ModalDialog<(string?, bool)?>.Caption("_Filter genres:", filter));
        dialog.Content.Append(filter);
        list.SetTooltipText("Arrows choose a genre. Enter searches for live radio.");
        dialog.Content.Append(ModalDialog<(string?, bool)?>.Caption("_Genres:", list));
        dialog.Content.Append(scroller);
        string[] matches = [];
        void Search()
        {
            if (list.GetSelectedRow() is { } row && row.GetIndex() is var index && index >= 0 && index < matches.Length)
                dialog.Finish((matches[index], false));
        }
        list.OnRowActivated += (_, _) => Search();
        var search = dialog.AddButton("_Search", Search, isDefault: true);
        dialog.AddButton("Radio _Receivers", () => dialog.Finish((null, true)));
        void Filter()
        {
            var input = filter.GetText().Trim();
            var comparer = CultureInfo.CurrentCulture.CompareInfo;
            const CompareOptions options = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace;
            var next = RadioGenres.Names.Where(genre => comparer.IndexOf(genre, input, options) >= 0).ToArray();
            if (matches.SequenceEqual(next)) return;
            matches = next;
            list.RemoveAll();
            foreach (var genre in matches) list.Append(TextRow(genre));
            if (list.GetRowAtIndex(0) is { } first) list.SelectRow(first);
            search.Sensitive = matches.Length != 0;
        }
        Filter();
        filter.OnChanged += (_, _) => Filter();
        dialog.AddButton("_Cancel", () => dialog.Finish(null));
        dialog.OpenManual = openManual;
        return dialog.ShowAsync(filter);
    }

    internal static Task<PodcastShow?> PodcastAsync(Gtk.Window owner, IReadOnlyList<PodcastShow> shows, PodcastShow? current) =>
        PickItem(owner, "Choose a podcast", "_Podcast shows:", shows, current, ShowLabel);

    private static Task<T?> PickItem<T>(Gtk.Window owner, string title, string caption,
        IReadOnlyList<T> shows, T? current, Func<T, string> label) where T : class
    {
        var dialog = new ModalDialog<T?>(owner, title, 520);
        var list = Gtk.ListBox.New();
        list.SelectionMode = Gtk.SelectionMode.Browse;
        foreach (var show in shows) list.Append(TextRow(label(show)));
        int index = current == null ? 0 : Math.Max(0, shows.ToList().IndexOf(current));
        var selectedRow = list.GetRowAtIndex(index);
        if (selectedRow != null) list.SelectRow(selectedRow);
        var scroller = Gtk.ScrolledWindow.New();
        scroller.SetChild(list);
        scroller.SetSizeRequest(-1, 260);
        scroller.Vexpand = true;
        list.SetTooltipText("Choose a podcast with the arrows. Enter opens its episodes.");
        dialog.Content.Append(ModalDialog<T?>.Caption(caption, list));
        dialog.Content.Append(scroller);
        T? Chosen() => list.GetSelectedRow() is { } row && row.GetIndex() is var i && i >= 0 && i < shows.Count ? shows[i] : null;
        list.OnRowActivated += (_, _) => { if (Chosen() is { } show) dialog.Finish(show); };
        dialog.AddButton("_Open", () => { if (Chosen() is { } show) dialog.Finish(show); }, isDefault: true);
        dialog.AddButton("_Cancel", () => dialog.Finish(null));
        return dialog.ShowAsync(selectedRow ?? (Gtk.Widget)list);
    }

    internal static Task<Preferences?> PreferencesAsync(Gtk.Window owner, Preferences current,
        Func<string> currentFolder, Func<Gtk.Window, bool, Task> changeFolder, Func<Gtk.Window, Task> syncFavourites)
    {
        var dialog = new ModalDialog<Preferences?>(owner, "StreamSift Preferences", 520);
        var sounds = Gtk.CheckButton.NewWithMnemonic("_Search sounds");
        sounds.Active = current.SearchSounds;
        var builtIn = Gtk.DropDown.NewFromStrings(["External player", "StreamSift for radio receivers only", "StreamSift for all audio"]);
        builtIn.Selected = current.InternalAudio ? 2u : current.BuiltInReceivers ? 1u : 0u;
        builtIn.SetTooltipText("Choose which audio to play internally. Ctrl+P opens Now Playing. Ctrl+full stop stops playback. Ctrl+R records.");
        var resume = Gtk.CheckButton.NewWithMnemonic("_Resume playback when StreamSift starts");
        resume.Active = current.ResumeAudio;
        resume.SetTooltipText("Automatically resume the last playing item. Live stations reconnect live.");
        var devices = ReceiverDevices.List();
        if (!devices.Any(device => device.Id == current.ReceiverDevice))
            devices.Add(new(current.ReceiverDevice, "Saved device (unavailable)"));
        var output = Gtk.DropDown.NewFromStrings(devices.Select(device => device.Name).ToArray());
        output.Selected = (uint)devices.FindIndex(device => device.Id == current.ReceiverDevice);
        output.SetTooltipText("Choose a sound card for the built-in player.");
        var volume = Gtk.Scale.NewWithRange(Gtk.Orientation.Horizontal, 0, 100, 1);
        volume.SetValue(current.ReceiverVolume);
        volume.SetDigits(0);
        volume.SetDrawValue(true);
        volume.SetTooltipText("Ctrl+Up and Ctrl+Down adjust playback volume during playback. Recordings keep their original level.");
        output.Sensitive = volume.Sensitive = resume.Sensitive = builtIn.Selected > 0;
        builtIn.OnNotify += (_, args) =>
        {
            if (args.Pspec.GetName() == "selected")
                output.Sensitive = volume.Sensitive = resume.Sensitive = builtIn.Selected > 0;
        };
        var closeToTray = Gtk.CheckButton.NewWithMnemonic("Keep running in the system _tray when closed");
        closeToTray.Active = current.CloseToTray;
        closeToTray.SetTooltipText("Keep receiver playback connected when you close the window. StreamSift minimises if there is no system tray. Use File, Quit to exit.");
        var theme = Gtk.DropDown.NewFromStrings(["System", "Light", "Dark"]);
        theme.Selected = (uint)current.Theme;
        theme.SetTooltipText("Choose System, Light or Dark. Reopen StreamSift to apply.");
        var choices = Enum.GetValues<PlayerChoice>();
        var player = Gtk.DropDown.NewFromStrings(choices.Select(Players.DisplayName).ToArray());
        player.Selected = (uint)Array.IndexOf(choices, current.MediaPlayer);
        var customPath = Gtk.Entry.New();
        customPath.SetText(current.CustomPlayerPath ?? "");
        customPath.Hexpand = true;
        var choosePlayer = Gtk.Button.NewWithMnemonic("Choose pla_yer...");
        var folder = Gtk.Entry.New();
        folder.SetText(currentFolder());
        folder.Editable = false;
        folder.Hexpand = true;
        var browse = Gtk.Button.NewWithMnemonic("Choose P_laylists and Favourites Folder...");
        var defaults = Gtk.Button.NewWithMnemonic("Use _default folder");
        var error = Gtk.Label.New("");
        error.Xalign = 0;
        error.Wrap = true;
        error.Selectable = true;

        var grid = Gtk.Grid.New();
        grid.RowSpacing = 8;
        grid.ColumnSpacing = 12;
        grid.Attach(sounds, 0, 0, 3, 1);
        grid.Attach(ModalDialog<Preferences?>.Caption("_Media player:", player), 0, 1, 1, 1);
        grid.Attach(player, 1, 1, 2, 1);
        grid.Attach(ModalDialog<Preferences?>.Caption("C_ustom player:", customPath), 0, 2, 1, 1);
        grid.Attach(customPath, 1, 2, 1, 1);
        grid.Attach(choosePlayer, 2, 2, 1, 1);
        grid.Attach(ModalDialog<Preferences?>.Caption("Play_back:", builtIn), 0, 3, 1, 1);
        grid.Attach(builtIn, 1, 3, 2, 1);
        grid.Attach(ModalDialog<Preferences?>.Caption("_Output device:", output), 0, 4, 1, 1);
        grid.Attach(output, 1, 4, 2, 1);
        grid.Attach(ModalDialog<Preferences?>.Caption("Playback _volume:", volume), 0, 5, 1, 1);
        grid.Attach(volume, 1, 5, 2, 1);
        grid.Attach(ModalDialog<Preferences?>.Caption("App_earance:", theme), 0, 6, 1, 1);
        grid.Attach(theme, 1, 6, 2, 1);
        grid.Attach(resume, 0, 7, 3, 1);
        grid.Attach(closeToTray, 0, 8, 3, 1);
        var intervals = DesktopSession.SkipIntervals.Select(n => $"{n} seconds").ToArray();
        var back = Gtk.DropDown.NewFromStrings(intervals);
        var forward = Gtk.DropDown.NewFromStrings(intervals);
        back.Selected = (uint)Array.IndexOf(DesktopSession.SkipIntervals, current.SkipBack);
        forward.Selected = (uint)Array.IndexOf(DesktopSession.SkipIntervals, current.SkipForward);
        back.SetTooltipText("How far Left skips back in Now Playing.");
        forward.SetTooltipText("How far Right skips forward in Now Playing.");
        grid.Attach(ModalDialog<Preferences?>.Caption("Skip back:", back), 0, 9, 1, 1);
        grid.Attach(back, 1, 9, 2, 1);
        grid.Attach(ModalDialog<Preferences?>.Caption("Skip forward:", forward), 0, 10, 1, 1);
        grid.Attach(forward, 1, 10, 2, 1);
        var tabs = Gtk.Notebook.New();
        tabs.AppendPage(grid, Gtk.Label.New("General"));
        var playlists = Gtk.Grid.New();
        playlists.RowSpacing = grid.RowSpacing;
        playlists.ColumnSpacing = grid.ColumnSpacing;
        playlists.Attach(ModalDialog<Preferences?>.Caption("Playlists and favourites _folder:", folder), 0, 0, 1, 1);
        playlists.Attach(folder, 1, 0, 1, 1);
        playlists.Attach(browse, 1, 1, 1, 1);
        playlists.Attach(defaults, 1, 2, 1, 1);
        var sync = Gtk.Button.NewWithMnemonic("_Sync Favourites Now");
        browse.SetTooltipText("Choose a shared folder for saved playlists and automatic favourites sync.");
        defaults.SetTooltipText("Use the default folder and turn off automatic favourites sync.");
        sync.SetTooltipText("Exchange changes with other devices using the shared folder.");
        playlists.Attach(sync, 1, 3, 1, 1);
        tabs.AppendPage(playlists, Gtk.Label.New("Playlists and Favourites"));
        sync.OnClicked += async (_, _) => await syncFavourites(dialog.Window);
        var recording = Gtk.Grid.New();
        recording.RowSpacing = grid.RowSpacing;
        recording.ColumnSpacing = grid.ColumnSpacing;
        var format = Gtk.DropDown.NewFromStrings(AudioRecording.Formats);
        format.Selected = (uint)Math.Max(0, Array.IndexOf(AudioRecording.Formats, current.RecordingFormat));
        format.SetTooltipText("WAV and FLAC keep the original quality. MP3 and Opus save space.");
        var recordings = Gtk.Entry.New();
        recordings.Editable = false;
        recordings.Hexpand = true;
        recordings.SetText(current.RecordingFolder ?? AudioRecording.DefaultFolder);
        recordings.SetTooltipText("New recordings go here independently of playlists and favourites.");
        var chooseRecording = Gtk.Button.NewWithMnemonic("_Choose Recording Folder...");
        chooseRecording.SetTooltipText("Choose a folder for new recordings.");
        chooseRecording.OnClicked += async (_, _) =>
        {
            if (await Files.FolderAsync(dialog.Window, "Choose Recording Folder", recordings.GetText()) is { } selected)
                recordings.SetText(selected);
        };
        var resetRecording = Gtk.Button.NewWithMnemonic("Use _default recording folder");
        resetRecording.SetTooltipText("Save new recordings in the StreamSift folder inside Music.");
        resetRecording.OnClicked += (_, _) => recordings.SetText(AudioRecording.DefaultFolder);
        recording.Attach(ModalDialog<Preferences?>.Caption("Recording _format:", format), 0, 0, 1, 1);
        recording.Attach(format, 1, 0, 1, 1);
        recording.Attach(ModalDialog<Preferences?>.Caption("Recording folder:", recordings), 0, 1, 1, 1);
        recording.Attach(recordings, 1, 1, 1, 1);
        recording.Attach(chooseRecording, 1, 2, 1, 1);
        recording.Attach(resetRecording, 1, 3, 1, 1);
        var note = Gtk.Label.New("Changes apply to your next recording. WAV works on its own. FLAC, MP3 and Opus need FFmpeg.");
        note.Wrap = true;
        var silence = Gtk.DropDown.NewFromStrings(AudioRecording.SilenceChoices);
        silence.Selected = (uint)Math.Max(0, Array.IndexOf(AudioRecording.SilenceLevels, current.SkipSilenceDb));
        silence.SetTooltipText(AudioRecording.SilenceHelp);
        recording.Attach(ModalDialog<Preferences?>.Caption("_Skip silence:", silence), 0, 4, 1, 1);
        recording.Attach(silence, 1, 4, 1, 1);
        recording.Attach(note, 0, 5, 2, 1);
        tabs.AppendPage(recording, Gtk.Label.New("Recording"));
        var updates = Gtk.Box.New(Gtk.Orientation.Vertical, 8);
        var check = Gtk.CheckButton.NewWithMnemonic("Check for updates at _startup");
        check.Active = current.CheckForUpdates;
        var silent = Gtk.CheckButton.NewWithMnemonic("_Install updates silently");
        silent.Active = current.SilentUpdates;
        silent.Sensitive = check.Active;
        check.OnToggled += (_, _) => silent.Sensitive = check.Active;
        updates.Append(check);
        updates.Append(silent);
        tabs.AppendPage(updates, Gtk.Label.New("Updates"));
        var hotkeys = Gtk.Box.New(Gtk.Orientation.Vertical, 6);
        var instructions = Gtk.Label.New("In your desktop’s keyboard settings, assign each command to a custom shortcut. StreamSift must be running. Choose modified keys that leave typing and navigation available.");
        instructions.Wrap = true;
        hotkeys.Append(instructions);
        foreach (var action in MainWindow.GlobalCommands)
        {
            var command = Gtk.Entry.New();
            command.Editable = false;
            command.SetText($"gapplication action {Program.ApplicationId} {action.Name}");
            hotkeys.Append(ModalDialog<Preferences?>.Caption(action.Label, command));
            hotkeys.Append(command);
        }
        tabs.AppendPage(hotkeys, Gtk.Label.New("Global hotkeys"));
        tabs.SetTooltipText("Left and Right switch pages. Tab enters the selected page.");
        sounds.SetTooltipText("Play sounds while searching and when the search finishes.");
        player.SetTooltipText("Choose the player that opens a result on Enter.");
        customPath.SetTooltipText("Enter the path to the custom player executable.");
        choosePlayer.SetTooltipText("Browse for a custom player executable.");
        folder.SetTooltipText("Read the current folder for playlists and favourites.");
        check.SetTooltipText("Check at startup. Shift+F1 checks now.");
        silent.SetTooltipText("Install verified updates without prompting after a startup check.");
        dialog.Content.Append(tabs);
        dialog.Content.Append(error);
        void UpdateCustom() => customPath.Sensitive = choosePlayer.Sensitive = choices[player.Selected] == PlayerChoice.Custom;
        player.OnNotify += (_, args) => { if (args.Pspec.GetName() == "selected") UpdateCustom(); };
        UpdateCustom();
        choosePlayer.OnClicked += async (_, _) =>
        {
            if (await Files.OpenAsync(dialog.Window, "Choose player", "/usr/bin") is string path) customPath.SetText(path);
        };
        browse.OnClicked += async (_, _) =>
        {
            await changeFolder(dialog.Window, false);
            folder.SetText(currentFolder());
        };
        defaults.OnClicked += async (_, _) =>
        {
            await changeFolder(dialog.Window, true);
            folder.SetText(currentFolder());
        };
        dialog.AddButton("_OK", () =>
        {
            try
            {
                var choice = choices[player.Selected];
                var custom = customPath.GetText().Trim();
                string? customValue = null;
                if (choice == PlayerChoice.Custom)
                {
                    customValue = Players.CustomPath(custom);
                    if (customValue == null || !LinuxPaths.IsExecutable(customValue))
                        throw new ArgumentException("Choose an executable program for the custom player.");
                }
                else if (custom.Length != 0) customValue = Players.CustomPath(custom);
                dialog.Finish(current with
                {
                    SearchSounds = sounds.Active,
                    MediaPlayer = choice,
                    CustomPlayerPath = customValue,
                    Theme = (Appearance)theme.Selected,
                    CheckForUpdates = check.Active,
                    SilentUpdates = silent.Active,
                    CloseToTray = closeToTray.Active, BuiltInReceivers = builtIn.Selected > 0,
                    SkipSilenceDb = AudioRecording.SilenceLevels[silence.Selected],
                    RecordingFormat = AudioRecording.Formats[format.Selected],
                    RecordingFolder = recordings.GetText() == AudioRecording.DefaultFolder ? null : recordings.GetText(),
                    SkipBack = DesktopSession.SkipIntervals[back.Selected],
                    SkipForward = DesktopSession.SkipIntervals[forward.Selected],
                    InternalAudio = builtIn.Selected == 2, ResumeAudio = resume.Active,
                    ReceiverVolume = (int)volume.GetValue(), ReceiverDevice = devices[(int)output.Selected].Id
                });
            }
            catch (ArgumentException problem)
            {
                error.SetText(problem.Message);
                try { dialog.Window.Announce(problem.Message, Gtk.AccessibleAnnouncementPriority.High); }
                catch (EntryPointNotFoundException) { error.GrabFocus(); }
            }
        }, isDefault: true);
        dialog.AddButton("_Cancel", () => dialog.Finish(null));
        return dialog.ShowAsync(sounds);
    }
}

internal static class Files
{
    private static Gio.ListStore Filters(params (string Name, string Pattern)[] filters)
    {
        var store = Gio.ListStore.New(Gtk.FileFilter.GetGType());
        foreach (var (name, pattern) in filters)
        {
            var filter = Gtk.FileFilter.New();
            filter.SetName(name);
            filter.AddPattern(pattern);
            store.Append(filter);
        }
        return store;
    }

    internal static Gio.ListStore PlaylistFilters(bool includeM3u) => includeM3u
        ? Filters(("M3U8 playlists (*.m3u8)", "*.m3u8"), ("M3U playlists (*.m3u)", "*.m3u"),
            ("Podcast subscriptions (*.opml)", "*.opml"))
        : Filters(("M3U playlist (*.m3u8)", "*.m3u8"));

    internal static Gio.ListStore FavouriteImportFilters()
    {
        var store = Gio.ListStore.New(Gtk.FileFilter.GetGType());
        var filter = Gtk.FileFilter.New();
        filter.SetName("Playlists and podcasts (*.m3u, *.m3u8, *.pls, *.opml)");
        foreach (string pattern in new[] { "*.[mM]3[uU]", "*.[mM]3[uU]8", "*.[pP][lL][sS]", "*.[oO][pP][mM][lL]" }) filter.AddPattern(pattern);
        store.Append(filter);
        return store;
    }

    private static async Task<string?> RunAsync(Func<Task<Gio.File?>> show)
    {
        try { return (await show())?.GetPath(); }
        catch (GLib.GException) { return null; }
    }

    private static Gtk.FileDialog Dialog(string title, string? folder, Gio.ListStore? filters = null)
    {
        var dialog = Gtk.FileDialog.New();
        dialog.SetTitle(title);
        dialog.SetModal(true);
        if (folder != null && Directory.Exists(folder)) dialog.SetInitialFolder(Gio.FileHelper.NewForPath(folder));
        if (filters != null) dialog.SetFilters(filters);
        return dialog;
    }

    internal static Task<string?> SaveAsync(Gtk.Window owner, string title, string? folder, string name, Gio.ListStore filters)
    {
        var dialog = Dialog(title, folder, filters);
        dialog.SetInitialName(name);
        return RunAsync(() => dialog.SaveAsync(owner));
    }

    internal static Task<string?> OpenAsync(Gtk.Window owner, string title, string? folder, Gio.ListStore? filters = null) =>
        RunAsync(() => Dialog(title, folder, filters).OpenAsync(owner));

    internal static Task<string?> FolderAsync(Gtk.Window owner, string title, string? folder) =>
        RunAsync(() => Dialog(title, folder).SelectFolderAsync(owner));
}
