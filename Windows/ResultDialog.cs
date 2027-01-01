using System.Globalization;
using System.Windows.Forms.Automation;

namespace StreamSift;

internal sealed partial class ResultDialog : AppearanceForm
{
    private readonly Action openManual;
    private (Control Input, string Help)[] fields;
    private readonly Button primary;
    private Func<Task>? shiftEnterAction;
    private Action? favouriteAction;
    private Action? websiteAction;
    private Control? searchField;
    private Control? InitialFocus { get; set; }

    private ResultDialog(string title, string action, Action openManual,
        params (string Label, Control Input, string Help)[] rows) : this(title, action, openManual, 255, rows) { }

    private ResultDialog(string title, string action, Action openManual, int inputWidth,
        params (string Label, Control Input, string Help)[] rows) : this(title, action, openManual, inputWidth, null, rows) { }

    private ResultDialog(string title, string action, Action openManual, int inputWidth, string? inlineActionHelp,
        params (string Label, Control Input, string Help)[] rows)
    {
        this.openManual = openManual;
        fields = rows.Select(r => (r.Input, r.Help)).ToArray();
        Text = title;
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimizeBox = MaximizeBox = false;
        AutoScaleMode = AutoScaleMode.Font;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        bool inlineAction = inlineActionHelp != null;
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = inlineAction ? 3 : 2, AutoSize = true, Padding = new(10)
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, inputWidth));
        if (inlineAction) grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        for (int row = 0; row < rows.Length; row++)
        {
            var (caption, input, _) = rows[row];
            var label = new Label
            {
                Text = caption, Anchor = AnchorStyles.Left, AutoSize = true,
                TabIndex = 2 * row + (inlineAction && row > 0 ? 1 : 0)
            };
            input.TabIndex = label.TabIndex + 1;
            input.Dock = DockStyle.Fill;
            grid.Controls.Add(label, 0, row);
            grid.Controls.Add(input, 1, row);
            if (inlineAction && row > 0) grid.SetColumnSpan(input, 2);
        }
        primary = new ShortcutButton
        {
            Text = action, ShortcutText = "Enter", AutoSize = true, DialogResult = DialogResult.OK, TabIndex = 0
        };
        var cancel = new ShortcutButton
        {
            Text = "Cancel", ShortcutText = "Esc", AutoSize = true, DialogResult = DialogResult.Cancel, TabIndex = 1
        };
        var buttons = new FlowLayoutPanel
        {
            AutoSize = true, Dock = DockStyle.Fill, TabIndex = rows.Length * 2 + (inlineAction ? 1 : 0), WrapContents = false
        };
        if (inlineActionHelp != null)
        {
            primary.TabIndex = fields[0].Input.TabIndex + 1;
            grid.Controls.Add(primary, 2, 0);
            fields = [..fields, (primary, inlineActionHelp)];
        }
        else
        {
            buttons.Controls.Add(primary);
            fields = [.. fields, (primary, action switch
            {
                "Open episodes" => "Enter. Show episodes of the selected podcast.",
                "Play receiver" => "Enter. Play the selected receiver.",
                "Tune" => "Enter. Send the frequency and keep tuning.",
                "Change band" => "Enter. Switch to this profile for everyone using the tuner.",
                "Find" => "Enter. Find matching text in the results.",
                "Apply" when title == "Receiver listening options" => "Enter. Send the squelch and any selected decoder settings.",
                "Apply" when title == "Filter and Sort Receivers" => "Enter. Apply the receiver filters and sort order.",
                "Apply" => "Enter. Apply the format and sort order to the results.",
                _ => "Escape. Return to the previous window."
            })];
        }
        fields = [.. fields, (cancel, "Escape. Cancel and return to the previous window.")];
        buttons.Controls.Add(cancel);
        grid.Controls.Add(buttons, 0, rows.Length);
        grid.SetColumnSpan(buttons, grid.ColumnCount);
        Controls.Add(grid);
        AcceptButton = primary;
        CancelButton = cancel;
        Shown += (_, _) => (InitialFocus ?? fields[0].Input).Focus();
    }

    internal static ResultDialog PodcastPicker(IReadOnlyList<PodcastShow> shows, PodcastShow? selected, Action openManual,
        out Func<PodcastShow> read)
    {
        var list = new ListBox { AccessibleName = "Podcast shows", Height = 160, HorizontalScrollbar = true };
        list.Items.AddRange(shows.Select(show => show.Publisher == null ? show.Title : $"{show.Title}, {show.Publisher}").ToArray());
        list.SelectedIndex = Math.Max(0, Array.FindIndex(shows.ToArray(), show => show == selected));
        read = () => shows[list.SelectedIndex];
        var dialog = new ResultDialog("Choose a podcast", "Open episodes", openManual, 475,
            ("Podcast &shows:", list, "Use the arrow keys to choose a show. Enter opens its episodes. Escape closes the picker."));
        list.MouseDoubleClick += (_, e) =>
        {
            if (list.IndexFromPoint(e.Location) >= 0) dialog.primary.PerformClick();
        };
        return dialog;
    }

    internal static ResultDialog GenrePicker(string current, Action openManual, out Func<string> read)
    {
        var filter = new TextBox { AccessibleName = "Filter genres", MaxLength = 96 };
        var list = new TypeAheadListBox { AccessibleName = "Radio genres", Height = 200 };
        list.Items.AddRange(RadioGenres.Names.ToArray());
        list.SelectedIndex = Math.Max(0, list.FindStringExact(current.Trim()));
        read = () => (string)list.SelectedItem!;
        var dialog = new ResultDialog("Browse genres", "Search", openManual, 290,
            "Search for live stations in the selected genre. Press Enter to start the search and close the picker.",
            ("Filter genres (F3):", filter, "Type part of a genre name. F3 returns to this filter. Down Arrow moves to the first match. Enter searches for the selected genre. Escape closes the picker."),
            ("Radio &genres:", list, "Use the arrow keys or type the first few letters of a genre. Enter searches for live stations. Escape closes the picker."));
        dialog.searchField = filter;
        var receivers = new Button { Text = "Radio &receivers", AutoSize = true, DialogResult = DialogResult.Yes, TabIndex = 0 };
        var footer = ((Control)dialog.CancelButton!).Parent!;
        dialog.fields = [.. dialog.fields, (receivers, "Alt+R. Browse public radio receivers instead of genres.")];
        footer.Controls.Add(receivers);
        footer.Controls.SetChildIndex(receivers, 0);
        filter.TextChanged += (_, _) =>
        {
            var selected = list.SelectedItem as string;
            var term = filter.Text.Trim().Replace("&", " and ", StringComparison.Ordinal);
            const CompareOptions options = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace | CompareOptions.IgnoreSymbols;
            list.BeginUpdate();
            try
            {
                list.Items.Clear();
                list.Items.AddRange(RadioGenres.Names.Where(name => CultureInfo.InvariantCulture.CompareInfo.IndexOf(
                    name.Replace("&", " and ", StringComparison.Ordinal), term, options) >= 0).ToArray());
                if (list.Items.Count != 0)
                    list.SelectedIndex = selected == null ? 0 : Math.Max(0, list.FindStringExact(selected));
            }
            finally { list.EndUpdate(); }
            dialog.primary.Enabled = list.SelectedIndex >= 0;
        };
        filter.PreviewKeyDown += (_, e) =>
        {
            if (e.KeyData == Keys.Down) e.IsInputKey = true;
        };
        filter.KeyDown += (_, e) =>
        {
            if (e.KeyData != Keys.Down || list.Items.Count == 0) return;
            list.SelectedIndex = 0;
            list.Focus();
            e.SuppressKeyPress = true;
        };
        list.MouseDoubleClick += (_, e) =>
        {
            if (list.IndexFromPoint(e.Location) >= 0) dialog.primary.PerformClick();
        };
        return dialog;
    }

    internal Station[]? ReceiverQueue { get; private set; }

    internal Button AddNowPlaying(Action open)
    {
        var actions = primary.Parent!;
        var cancel = (Button)CancelButton!;
        var player = new ShortcutButton { Text = "Now Playing…", ShortcutText = "Ctrl+P",
            AutoSize = true, TabIndex = cancel.TabIndex };
        cancel.TabIndex++;
        player.Click += (_, _) => open();
        actions.Controls.Add(player);
        actions.Controls.SetChildIndex(cancel, actions.Controls.Count - 1);
        fields = [.. fields, (player, "Ctrl+P. Open playback and recording controls.")];
        return player;
    }

    internal static ResultDialog FmReceiverPicker(FmdxReceiver[] receivers, Action openManual,
        Action<ResultDialog, FmdxReceiver, Action<string>> play,
        Func<ResultDialog, FmdxReceiver, Action<string>, Task> tune,
        Predicate<FmdxReceiver> canTune, out Action refreshTuning,
        Func<FmdxReceiver, FmdxGuestAccess>? guestAccess = null,
        Func<IEnumerable<FmdxReceiver>, CancellationToken, Task<int>>? probe = null,
        Func<Uri?>? playing = null, FmPickerState? initial = null, Action<FmPickerState>? remember = null,
        Action<FmdxReceiver, Action<string>>? saveFavourite = null, string directoryStatus = "",
        Action<ResultDialog, FmdxReceiver, Action<string>>? openWebsite = null,
        Predicate<FmdxReceiver>? isFavourite = null)
    {
        var filter = new TextBox { AccessibleName = "Filter radio receivers", MaxLength = 120, Text = initial?.Query ?? "" };
        filter.Enter += (_, _) => filter.SelectAll();
        var list = new TypeAheadListBox { AccessibleName = "Radio receivers", Height = 220, HorizontalScrollbar = true };
        var resultCount = new Label { AutoSize = true };
        var feedback = new Label { AutoSize = true, MaximumSize = new(425, 0), Text = directoryStatus };
        var notes = new TextBox { AccessibleName = "Receiver notes", ReadOnly = true, Multiline = true,
            ScrollBars = ScrollBars.Vertical, Height = 54, TabStop = false };
        var dialog = new ResultDialog("Browse radio receivers", "Play receiver", openManual, 425,
            ("Filter radio receivers (F3):", filter, "Type a receiver name, location or provider such as KiwiSDR. F3 returns here. Down Arrow moves to the results."),
            ("Radio &receivers:", list, "Use the arrow keys or type a receiver name. Enter plays the receiver or opens tuning if it is already playing and can be tuned. Ctrl+T and Shift+Enter open tuning. Alt+Enter opens the receiver website. Escape closes the picker."),
            ("Matches:", resultCount, "The current number of matching public radio receivers."),
            ("Status:", feedback, "Shows playback and tuning status."),
            ("Receiver &notes:", notes, "Read the station owner's description, antenna or receiver information when supplied."));
        dialog.searchField = filter;
        void Report(string message)
        {
            if (dialog.IsDisposed) return;
            feedback.Text = message;
            if (dialog.ContainsFocus && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 16299))
                feedback.AccessibilityObject.RaiseAutomationNotification(AutomationNotificationKind.Other,
                    AutomationNotificationProcessing.MostRecent, message);
        }
        dialog.primary.DialogResult = DialogResult.None;
        Button? website = null;
        bool tuning = false;
        dialog.primary.Click += async (_, _) =>
        {
            if (list.SelectedItem is not FmdxReceiver selected) return;
            if (canTune(selected)) await TuneSelected();
            else play(dialog, selected, Report);
        };
        var actions = dialog.primary.Parent!;
        var cancel = (Button)dialog.CancelButton!;
        var random = new Button { Text = "Play ran&dom", AutoSize = true, TabIndex = 1 };
        var options = new Button { Text = "Filter and s&ort receivers…", AutoSize = true, TabIndex = 3 };
        cancel.TabIndex = 6;
        actions.Controls.Add(random);
        actions.Controls.Add(options);
        dialog.fields = [.. dialog.fields,
            (random, "Alt+D. Play a random receiver from the filtered list."),
            (options, "Alt+O. Filter by network, country or guest tuning access and choose the sort order.")];
        if (saveFavourite != null)
        {
            var favourite = new ShortcutButton { ShortcutText = "Ctrl+D", AutoSize = true, TabIndex = 4 };
            void UpdateFavourite()
            {
                var selected = list.SelectedItem as FmdxReceiver;
                favourite.Enabled = selected != null;
                favourite.Text = selected != null && isFavourite?.Invoke(selected) == true
                    ? "Remove from Favour&ites" : "Add to Favour&ites";
            }
            void SaveSelected()
            {
                if (list.SelectedItem is not FmdxReceiver selected) return;
                saveFavourite(selected, Report);
                UpdateFavourite();
            }
            favourite.Click += (_, _) => SaveSelected();
            list.SelectedIndexChanged += (_, _) => UpdateFavourite();
            UpdateFavourite();
            dialog.favouriteAction = SaveSelected;
            actions.Controls.Add(favourite);
            dialog.fields = [.. dialog.fields, (favourite, "Ctrl+D. Add or remove the selected receiver in Favourites.")];
        }
        if (openWebsite != null)
        {
            website = new ShortcutButton
            {
                Text = "Open receiver &website", ShortcutText = "Alt+Enter", AutoSize = true, TabIndex = 5
            };
            void OpenSelected() { if (list.SelectedItem is FmdxReceiver selected) openWebsite(dialog, selected, Report); }
            website.Click += (_, _) => OpenSelected();
            dialog.websiteAction = OpenSelected;
            dialog.fields = [.. dialog.fields, (website,
                "Alt+Enter. Open the selected receiver in your browser.")];
            actions.Controls.Add(website);
        }
        actions.Controls.SetChildIndex(cancel, actions.Controls.Count - 1);
        var view = initial?.View ?? default;
        FmdxReceiver[] matches = [];
        guestAccess ??= _ => FmdxGuestAccess.Unknown;
        dialog.shiftEnterAction = TuneSelected;
        void UpdateTuneButton()
        {
            var selected = list.SelectedItem as FmdxReceiver;
            string description = selected?.Notes ?? "No notes supplied.";
            if (selected != null && FmdxTuner.RecentReport(selected.Address) is { } report)
                description = $"Transmitter: {report}. {description}";
            if (notes.Text != description) notes.Text = description;
            notes.TabStop = description != "No notes supplied.";
            dialog.primary.Text = selected != null && canTune(selected) ? "Tune receiver" : "Play receiver";
            dialog.primary.Enabled = !tuning && selected != null;
            if (website != null) website.Enabled = selected != null;
        }
        var shownPlaying = playing?.Invoke();
        refreshTuning = () =>
        {
            var current = playing?.Invoke();
            if (shownPlaying != current)
            {
                shownPlaying = current;
                int index = FmPickerState.Selection(matches, current);
                if (index >= 0 && index != list.SelectedIndex)
                {
                    list.SelectedIndex = index;
                    if (dialog.ContainsFocus) list.Focus();
                }
            }
            UpdateTuneButton();
        };
        async Task TuneSelected()
        {
            if (tuning || list.SelectedItem is not FmdxReceiver selected || !canTune(selected)) return;
            tuning = true;
            UpdateTuneButton();
            try { await tune(dialog, selected, Report); }
            finally
            {
                tuning = false;
                if (!dialog.IsDisposed) UpdateTuneButton();
            }
        }
        int FilterResults()
        {
            var previous = (list.SelectedItem as FmdxReceiver)?.Address;
            matches = view.Apply(receivers, filter.Text, guestAccess);
            int index = previous != null ? FmPickerState.Selection(matches, previous) :
                FmPickerState.Selection(matches, playing?.Invoke(), initial?.Selected);
            list.BeginUpdate();
            try
            {
                list.Items.Clear();
                list.Items.AddRange(matches);
                dialog.ReceiverQueue = matches.Select(match => match.ToStation()).ToArray();
                if (matches.Length > 0)
                    list.SelectedIndex = Math.Max(0, index);
            }
            finally { list.EndUpdate(); }
            random.Enabled = matches.Length > 0;
            UpdateTuneButton();
            resultCount.Text = matches.Length switch
            {
                0 when view.Provider == OpenWebRxPage.Provider && !receivers.Any(receiver => receiver.OpenWebRx) =>
                    "Paste an OpenWebRX receiver page into Search. Find receivers through Receiverbook in Filter and Sort.",
                0 => "No matching receivers",
                1 => "1 receiver",
                _ => $"{matches.Length} receivers"
            };
            return index;
        }
        random.Click += (_, _) =>
        {
            var current = playing?.Invoke();
            var candidates = matches.Where(receiver => receiver.Address != current).ToArray();
            if (candidates.Length == 0) return;
            var selected = candidates[Random.Shared.Next(candidates.Length)];
            list.SelectedItem = selected;
            list.Focus();
            play(dialog, selected, Report);
        };
        options.Click += (_, _) =>
        {
            using var picker = ReceiverOptions(receivers, view, openManual, probe == null ? null :
                (state, token) => probe(state.MatchesLocation(receivers, filter.Text), token),
                out var read);
            if (picker.ShowDialog(dialog) == DialogResult.OK) view = read();
            if (!dialog.IsDisposed) FilterResults();
        };
        if (FilterResults() >= 0) dialog.InitialFocus = list;
        dialog.FormClosed += (_, _) => remember?.Invoke(new(filter.Text, view, (list.SelectedItem as FmdxReceiver)?.Address));
        filter.TextChanged += (_, _) => FilterResults();
        list.SelectedIndexChanged += (_, _) => UpdateTuneButton();
        filter.PreviewKeyDown += (_, e) => { if (e.KeyData == Keys.Down) e.IsInputKey = true; };
        filter.KeyDown += (_, e) =>
        {
            if (e.KeyData != Keys.Down || list.SelectedIndex < 0) return;
            list.Focus();
            e.SuppressKeyPress = true;
        };
        list.MouseDoubleClick += (_, e) =>
        {
            if (list.IndexFromPoint(e.Location) >= 0) dialog.primary.PerformClick();
        };
        return dialog;
    }

    private static ResultDialog ReceiverOptions(FmdxReceiver[] receivers, FmReceiverView view, Action openManual,
        Func<FmReceiverView, CancellationToken, Task<int>>? probe, out Func<FmReceiverView> read)
    {
        var countries = FmReceiverView.Countries(receivers);
        var providers = FmReceiverView.Providers(receivers);
        static ComboBox Choice(string name, string[] items, int selection)
        {
            var box = new ComboBox { AccessibleName = name, DropDownStyle = ComboBoxStyle.DropDownList };
            box.Items.AddRange(items);
            box.SelectedIndex = selection;
            return box;
        }
        FmdxGuestAccess?[] accessValues = [null, FmdxGuestAccess.Allowed, FmdxGuestAccess.Denied, FmdxGuestAccess.Unknown];
        var provider = Choice("Receiver type", ["All types", .. providers], Array.IndexOf(providers, view.Provider) + 1);
        var bands = Choice("Band", FmReceiverView.Bands, Math.Max(0, Array.IndexOf(FmReceiverView.Bands, view.Band)));
        var showOffline = new CheckBox { Text = "Show off&line receivers", AutoSize = true, Checked = view.ShowOffline };
        var hideShared = new CheckBox { Text = "&Hide shared tuners", AutoSize = true, Checked = view.HideShared };
        var country = Choice("Country", ["All countries", .. countries.Select(item => item.Name)],
            Array.FindIndex(countries, item => item.Code == view.Country) + 1);
        var access = Choice("Guest tuning", ["Any", "Tuning allowed", "Tuning unavailable", "Tuning not verified"],
            Array.IndexOf(accessValues, view.Access));
        var sort = Choice("Sort order", ["Name, A to Z", "Name, Z to A", "Country", "City", "Guest tuning"], (int)view.Order);
        var check = new Button { Text = "Check &tuning access", AutoSize = true, Enabled = probe != null };
        var status = new Label { AutoSize = true };
        var directory = new LinkLabel { Text = "Open Receiverbook", AutoSize = true, TabStop = true };
        directory.LinkClicked += (_, _) =>
        {
            try
            {
                using var browser = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                    OpenWebRxPage.DirectoryUrl) { UseShellExecute = true });
            }
            catch (System.ComponentModel.Win32Exception) { status.Text = "Could not open Receiverbook."; }
        };
        var dialog = new ResultDialog("Filter and Sort Receivers", "Apply", openManual, 400,
            ("Receiver t&ype:", provider, "Shows all receivers or only the selected receiver platform."),
            ("&Band:", bands, "Filters by advertised coverage. A different profile may be active."),
            ("", showOffline, "Include receivers that have stopped reporting to the directory."),
            ("", hideShared, "Hide FM-DX and OpenWebRX, where changing the tuning or profile can affect others."),
            ("&Country:", country, "Limits receivers to the selected country."),
            ("&Guest tuning:", access, "Filters by the last tuning access check."),
            ("&Sort order:", sort, "Changes the order of the receiver list."),
            ("Tuning access:", check, "Checks public tuning controls for receivers in this country and search."),
            ("OpenWebRX directory:", directory, "Opens Receiverbook in your browser. Paste a receiver page into StreamSift to listen."),
            ("Status:", status, "Shows the number of receivers checked."));
        FmReceiverView Read() => new(country.SelectedIndex == 0 ? null : countries[country.SelectedIndex - 1].Code,
            accessValues[access.SelectedIndex], (FmReceiverOrder)sort.SelectedIndex,
            provider.SelectedIndex == 0 ? null : providers[provider.SelectedIndex - 1],
            hideShared.Checked, bands.SelectedIndex <= 0 ? null : FmReceiverView.Bands[bands.SelectedIndex], showOffline.Checked);
        read = Read;
        var lifetime = new CancellationTokenSource();
        dialog.FormClosed += (_, _) => lifetime.Cancel();
        dialog.Disposed += (_, _) => lifetime.Dispose();
        check.Click += async (_, _) =>
        {
            if (probe == null) return;
            check.Enabled = false;
            status.Text = "Checking tuning access…";
            int count = await probe(Read(), lifetime.Token);
            if (dialog.IsDisposed || !dialog.Visible) return;
            status.Text = count == 0 ? "Tuning access is already checked." : $"Checked {count} receivers.";
            check.Enabled = true;
        };
        return dialog;
    }

    internal static ResultDialog TuneFmReceiver(FmdxReceiver receiver, decimal current, Action openManual,
        decimal stepKhz, Action<decimal> setStep, Func<decimal, Task<(string Message, bool Confirmed)>> apply,
        Func<CancellationToken, Task<FmdxLiveState?>>? readLive = null,
        Func<bool, Task<(string Message, bool Confirmed)>>? setForcedMono = null, bool? initialForcedMono = null,
        KiwiMode kiwiMode = KiwiMode.AM, Func<decimal, KiwiMode, Task<(string Message, bool Confirmed)>>? applyKiwiMode = null,
        KiwiBand? sessionBand = null, IReadOnlyList<KiwiMode>? supportedModes = null,
        Func<string?>? readSignal = null, Action<Form>? openListeningOptions = null,
        Func<decimal, KiwiMode, decimal>? automaticStep = null, OpenWebRxAudio? webSession = null,
        CancellationToken session = default)
    {
        var kiwi = sessionBand ?? receiver.Kiwi;
        var modes = (supportedModes ?? KiwiAudio.Modes).ToArray();
        decimal minimum = kiwi?.Minimum ?? FmdxTuner.MinimumFm, maximum = kiwi?.Maximum ?? FmdxTuner.MaximumFm;
        decimal[] steps = kiwi != null ? [0, 1, 5, 9, 10, 12.5m, 100] : [10, 25, 50, FmdxTuner.DefaultStepKHz, 200];
        var step = new ComboBox { AccessibleName = "Frequency step", DropDownStyle = ComboBoxStyle.DropDownList };
        step.Items.AddRange(steps.Select(value => value == 0 ? "Automatic" : $"{value} kHz").ToArray());
        int savedStep = Array.IndexOf(steps, stepKhz);
        step.SelectedIndex = savedStep >= 0 ? savedStep : kiwi != null ? 0 : Array.IndexOf(steps, (decimal)FmdxTuner.DefaultStepKHz);
        var frequency = new FrequencySpinBox
        {
            AccessibleName = "Frequency in megahertz",
            Minimum = minimum,
            Maximum = maximum,
            DecimalPlaces = kiwi == null ? 3 : 6,
            Value = Math.Clamp(current, minimum, maximum)
        };
        var mono = new CheckBox
        {
            Text = "Force &mono", AccessibleName = "Force mono", AutoSize = true, AutoCheck = false, ThreeState = true
        };
        var feedback = new TextBox
        {
            Name = "TunerStatus", AccessibleName = "Tuner status", ReadOnly = true, Multiline = true, Height = 38,
            Text = $"Frequency: {current:0.######} MHz."
        };
        var audioFeedback = new TextBox
        {
            Name = "AudioModeStatus", AccessibleName = "Audio mode status", ReadOnly = true, Multiline = true, Height = 38
        };
        string sharedWarning = kiwi != null ? $"Your listening range is {kiwi}." : setForcedMono == null ? "Changing frequency affects everyone listening to this receiver." :
            "Frequency and audio mode changes affect everyone listening.";
        var notice = new Label { AutoSize = true, MaximumSize = new(320, 0), Text = sharedWarning };
        var rows = new List<(string Label, Control Input, string Help)>
        {
            ("Frequency &step:", step, "Alt+S. Choose how far Up or Down tunes. Tab returns to the frequency."),
            ("&Frequency (MHz):", frequency, "Alt+F. Up or Down tunes one step. Page Up or Page Down tunes ten steps. Type MHz and press Enter. Shift+Tab moves to the step.")
        };
        ComboBox? mode = null;
        if (applyKiwiMode != null)
        {
            mode = new ComboBox { AccessibleName = "Demodulation mode", DropDownStyle = ComboBoxStyle.DropDownList };
            mode.Items.AddRange(modes.Select(value => value.ToString()).ToArray());
            mode.SelectedIndex = Math.Max(0, Array.IndexOf(modes, kiwiMode));
            rows.Add(("&Demodulation mode:", mode, "Alt+D. Change the demodulation mode for this listening session."));
        }
        frequency.ReadIncrement = value =>
        {
            var selected = steps[step.SelectedIndex];
            if (selected == 0)
                selected = automaticStep?.Invoke(value, mode == null ? kiwiMode : modes[mode.SelectedIndex]) ?? 1;
            return selected / 1000m;
        };
        frequency.Increment = frequency.ReadIncrement(frequency.Value);
        if (setForcedMono != null)
        {
            rows.Add(("Audio mode:", mono,
                "Alt+M. Switch between forced mono and automatic stereo for everyone listening."));
            rows.Add(("Audio mode status:", audioFeedback,
                "Shows the receiver's confirmed audio mode or the result of the latest request."));
        }
        else
        {
            mono.Dispose();
            audioFeedback.Dispose();
        }
        var applyingListing = false;
        Button? directory = null;
        if (kiwi != null && mode != null)
        {
            directory = new Button { Text = "Frequency di&rectory…", AutoSize = true };
            rows.Add(("Frequencies:", directory, "Alt+R. Browse schedules and tune by frequency and mode."));
            feedback.Text += FrequencyDirectory.Identify(current);
        }
        if (openListeningOptions != null)
        {
            var more = new Button { Text = "&More tuning options…", AutoSize = true };
            more.Click += (_, _) => openListeningOptions(more.FindForm()!);
            rows.Add(("Listening options:", more, "Alt+M. Adjust bandwidth, squelch and supported decoders."));
        }
        TextBox? signal = null;
        if (readSignal != null)
        {
            signal = new TextBox { AccessibleName = "Signal strength", ReadOnly = true };
            rows.Add(("Si&gnal strength:", signal, "Read the latest signal level. It stays steady while you review it."));
        }
        rows.Add(("Stat&us:", feedback, "Alt+U. Read the frequency, station name and tuning response."));
        rows.Add((kiwi == null ? "Shared receiver:" : "Tuning range:", notice, sharedWarning));
        var dialog = new ResultDialog($"Tune {receiver.Name}", "Tune", openManual, 320, rows.ToArray());
        if (signal != null)
        {
            void RefreshSignal()
            {
                if (signal.ContainsFocus) return;
                var text = readSignal!() ?? "Signal level unavailable.";
                if (signal.Text != text) signal.Text = text;
            }
            var signalTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            signalTimer.Tick += (_, _) => RefreshSignal();
            dialog.Shown += (_, _) => { RefreshSignal(); signalTimer.Start(); };
            dialog.Disposed += (_, _) => signalTimer.Dispose();
        }
        ((Button)dialog.CancelButton!).Text = "Close";
        dialog.primary.DialogResult = DialogResult.None;
        dialog.InitialFocus = frequency;
        var grid = (TableLayoutPanel)dialog.primary.Parent!.Parent!;
        int reviewTab = dialog.primary.Parent.TabIndex + 1;
        foreach (var status in setForcedMono != null ? new[] { audioFeedback, feedback } : new[] { feedback })
        {
            grid.GetControlFromPosition(0, grid.GetRow(status))!.TabIndex = reviewTab++;
            status.TabIndex = reviewTab++;
        }
        bool tuning = false;
        int tuneRevision = 0;
        int audioModeRevision = 0;
        bool changingMode = false;
        bool? forcedMono = null;
        decimal displayedFrequency = current;
        string? stationName = null;
        string renderedText = frequency.Text;
        (decimal Frequency, bool AnnounceSuccess, bool ModeOnly)? pendingTune = null;
        bool TryFrequency(out decimal value) => kiwi == null ? FmdxTuner.TryFrequency(frequency.Text, out value) :
            KiwiCatalogue.TryFrequency(frequency.Text, kiwi, out value);
        void Update() => dialog.primary.Enabled = TryFrequency(out _);
        void ReportAudioMode(string message, bool announce)
        {
            audioFeedback.Text = message;
            if (announce && dialog.ContainsFocus && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 16299))
                audioFeedback.AccessibilityObject.RaiseAutomationNotification(AutomationNotificationKind.Other,
                    AutomationNotificationProcessing.MostRecent, message);
        }
        void UpdateAudioMode(bool? reported)
        {
            if (forcedMono != reported || audioFeedback.Text.Length == 0)
                ReportAudioMode(reported switch
                {
                    true => "Forced mono.",
                    false => "Automatic stereo.",
                    _ => "The receiver has not reported its audio mode."
                }, announce: false);
            forcedMono = reported;
            mono.CheckState = reported switch
            {
                true => CheckState.Checked,
                false => CheckState.Unchecked,
                _ => CheckState.Indeterminate
            };
            mono.Enabled = reported != null;
        }
        if (setForcedMono != null)
        {
            UpdateAudioMode(initialForcedMono);
            mono.Click += async (_, _) =>
            {
                if (changingMode || forcedMono is not bool active) return;
                changingMode = true;
                audioModeRevision++;
                bool target = !active;
                ReportAudioMode(target ? "Requesting forced mono…" : "Requesting automatic stereo…", announce: true);
                try
                {
                    var (message, confirmed) = await setForcedMono(target);
                    if (dialog.IsDisposed || dialog.DialogResult != DialogResult.None) return;
                    if (confirmed) UpdateAudioMode(target);
                    ReportAudioMode(message, announce: true);
                }
                finally { changingMode = false; }
            };
        }
        async Task TuneAsync(decimal target, bool announceSuccess, bool modeOnly = false)
        {
            tuneRevision++;
            displayedFrequency = target;
            renderedText = frequency.Text;
            pendingTune = (target, announceSuccess, modeOnly);
            if (tuning) return;
            tuning = true;
            try
            {
                // While the receiver confirms one tune, keep only the latest requested frequency.
                while (pendingTune is { } next && !dialog.IsDisposed && dialog.DialogResult == DialogResult.None)
                {
                    pendingTune = null;
                    KiwiMode? selectedMode = mode == null ? null : modes[mode.SelectedIndex];
                    feedback.Text = next.ModeOnly ? $"Setting mode to {selectedMode}…" : $"Tuning to {next.Frequency:0.######} MHz…";
                    var (message, confirmed) = applyKiwiMode != null && selectedMode is { } requestedMode
                        ? await applyKiwiMode(next.Frequency, requestedMode) : await apply(next.Frequency);
                    if (dialog.IsDisposed || dialog.DialogResult != DialogResult.None || pendingTune.HasValue)
                        continue;

                    if (confirmed && next.ModeOnly) message = $"Mode set to {selectedMode}.";
                    feedback.Text = stationName is { } station ? $"{message} Station: {station}." : message;
                    if (kiwi != null && confirmed && !next.ModeOnly) feedback.Text += FrequencyDirectory.Identify(next.Frequency);
                    // The spin and mode controls already report their new values.
                    if ((!confirmed || next.AnnounceSuccess) && dialog.ContainsFocus &&
                        OperatingSystem.IsWindowsVersionAtLeast(10, 0, 16299))
                        feedback.AccessibilityObject.RaiseAutomationNotification(AutomationNotificationKind.Other,
                            AutomationNotificationProcessing.MostRecent, message);
                }
            }
            finally { tuning = false; }
        }
        if (readLive != null)
        {
            dialog.Shown += async (_, _) =>
            {
                using var lifetime = new CancellationTokenSource();
                using var timer = new PeriodicTimer(FmdxTuner.FrequencyRefreshInterval);
                void Closed(object? sender, FormClosedEventArgs args) => lifetime.Cancel();
                dialog.FormClosed += Closed;
                try
                {
                    while (await timer.WaitForNextTickAsync(lifetime.Token))
                    {
                        if (tuning || changingMode) continue;
                        int revision = tuneRevision;
                        int modeRevision = audioModeRevision;
                        var reported = await readLive(lifetime.Token);
                        if (lifetime.IsCancellationRequested || dialog.IsDisposed || reported is not { } value) continue;
                        if (setForcedMono != null && !changingMode && modeRevision == audioModeRevision)
                            UpdateAudioMode(value.ForcedMono);
                        if (tuning || changingMode || revision != tuneRevision) continue;
                        bool frequencyChanged = value.Frequency != displayedFrequency;
                        if (!frequencyChanged && value.StationName == stationName) continue;
                        displayedFrequency = value.Frequency;
                        stationName = value.StationName;
                        if (frequencyChanged && (!frequency.ContainsFocus || frequency.Text == renderedText))
                        {
                            frequency.Value = displayedFrequency;
                            renderedText = frequency.Text;
                            if (frequency.ContainsFocus) frequency.Select(0, frequency.Text.Length);
                        }
                        var station = stationName != null ? $" Station: {stationName}." : "";
                        var number = displayedFrequency.ToString("0.###");
                        feedback.Text = $"Frequency: {number} MHz.{station}";
                        if (frequencyChanged && dialog.ContainsFocus && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 16299))
                            feedback.AccessibilityObject.RaiseAutomationNotification(AutomationNotificationKind.Other,
                                AutomationNotificationProcessing.MostRecent, number);
                    }
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
                finally { dialog.FormClosed -= Closed; }
            };
        }
        step.SelectedIndexChanged += (_, _) =>
        {
            if (step.SelectedIndex < 0) return;
            frequency.Increment = frequency.ReadIncrement(frequency.Value);
            setStep(steps[step.SelectedIndex]);
        };
        dialog.primary.Click += async (_, _) =>
        {
            if (!TryFrequency(out var target)) return;
            if (dialog.primary.Focused) frequency.Focus();
            frequency.Select(0, frequency.Text.Length);
            await TuneAsync(target, announceSuccess: true);
        };
        if (directory != null && kiwi != null && mode != null)
        {
            directory.Click += (_, _) =>
            {
                using var browser = new FrequencyBrowser(kiwi, modes, async row =>
                {
                    applyingListing = true;
                    mode.SelectedIndex = Array.FindIndex(modes, m => m.ToString() == row.Mode);
                    frequency.Value = row.Dial;
                    applyingListing = false;
                    await TuneAsync(row.Dial, announceSuccess: false);
                    return feedback.Text;
                }, openManual, country: FrequencyDirectory.ReceiverCountry(receiver.CountryName, receiver.Country, receiver.City),
                    dial: displayedFrequency, mode: modes[mode.SelectedIndex].ToString(), web: webSession, session: session,
                    bandChanged: web =>
                    {
                        applyingListing = true;
                        kiwi = web.Band;
                        frequency.Minimum = kiwi.Minimum;
                        frequency.Maximum = kiwi.Maximum;
                        modes = web.SupportedModes.ToArray();
                        mode.Items.Clear();
                        mode.Items.AddRange(modes.Select(value => value.ToString()).ToArray());
                        mode.SelectedIndex = Math.Max(0, Array.IndexOf(modes, web.Mode));
                        frequency.Value = displayedFrequency = web.Frequency;
                        frequency.Increment = frequency.ReadIncrement(frequency.Value);
                        renderedText = frequency.Text;
                        notice.Text = $"Your listening range is {kiwi}.";
                        feedback.Text = $"Frequency: {displayedFrequency} MHz.";
                        applyingListing = false;
                        Update();
                    });
                browser.ShowDialog(dialog);
                if (dialog.DialogResult == DialogResult.None) frequency.Focus();
            };
        }
        frequency.Stepped += async value => await TuneAsync(value, announceSuccess: false);
        if (mode != null) mode.SelectedIndexChanged += async (_, _) =>
        {
            if (applyingListing || mode.SelectedIndex < 0 || !TryFrequency(out var target)) return;
            bool modeOnly = target == displayedFrequency;
            await TuneAsync(target, announceSuccess: !modeOnly, modeOnly: modeOnly);
        };
        Update();
        frequency.TextChanged += (_, _) => Update();
        return dialog;
    }

    private class SelectOnEntrySpinBox : NumericUpDown
    {
        protected override void OnEnter(EventArgs e)
        {
            base.OnEnter(e);
            Select(0, Text.Length);
        }
    }

    private sealed class FrequencySpinBox : SelectOnEntrySpinBox
    {
        private const int PageSteps = 10;
        internal event Action<decimal>? Stepped;
        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        internal Func<decimal, decimal>? ReadIncrement { get; set; }

        public override void UpButton() => Step(base.UpButton);

        public override void DownButton() => Step(base.DownButton);

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData is not (Keys.PageUp or Keys.PageDown)) return base.ProcessCmdKey(ref msg, keyData);
            Step(keyData == Keys.PageUp ? base.UpButton : base.DownButton, PageSteps);
            return true;
        }

        private void Step(Action change, int steps = 1)
        {
            decimal previous = Value;
            decimal single = ReadIncrement?.Invoke(previous) ?? Increment;
            Increment = single * steps;
            try { change(); }
            finally { Increment = single; }
            decimal current = Value;
            Select(0, Text.Length);
            if (current != previous) Stepped?.Invoke(current);
        }
    }

    internal static ResultDialog Filter(IReadOnlyList<Station> stations, ResultView current, Action openManual, out Func<ResultView> read)
    {
        var formats = ResultView.Formats(stations);
        var orders = ResultView.AvailableOrders(stations);
        bool tracks = stations.Any(s => s.IsTrack);
        var format = new ComboBox { AccessibleName = "Format", DropDownStyle = ComboBoxStyle.DropDownList };
        var sort = new ComboBox { AccessibleName = "Sort by", DropDownStyle = ComboBoxStyle.DropDownList };
        format.Items.Add("All formats");
        format.Items.AddRange(formats);
        sort.Items.AddRange(orders.Select(order => ResultView.OrderLabel(order, tracks)).ToArray());
        format.SelectedIndex = Array.IndexOf(formats, current.Format) + 1;
        sort.SelectedIndex = Math.Max(0, Array.IndexOf(orders, current.Order));
        read = () => new(format.SelectedIndex > 0 ? formats[format.SelectedIndex - 1] : null, orders[sort.SelectedIndex]);
        return new ResultDialog("Filter and sort", "Apply", openManual,
            ("Format:", format, "Show all formats or a format found in the current search."),
            ("&Sort by:", sort, tracks ? "Choose listed order, track name or available file and episode metadata. Missing values appear last."
                : "Choose search order, station name, bitrate or listeners where reported. Unknown counts and bitrates appear last."));
    }

    internal static ResultDialog Find(string current, Action openManual, out Func<string> read)
    {
        var input = new TextBox { AccessibleName = "Find what", Text = current, MaxLength = 256 };
        read = () => input.Text.Trim();
        var dialog = new ResultDialog("Find in results", "Find", openManual,
            ("Find &what:", input, "Find visible results by name, format, address, bitrate or listener count where available."));
        void Update() => dialog.primary.Enabled = !string.IsNullOrWhiteSpace(input.Text);
        input.TextChanged += (_, _) => Update();
        dialog.Shown += (_, _) => input.SelectAll();
        Update();
        return dialog;
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (MainForm.ReceiverShortcut(this, keyData)) return true;
        if (keyData == Keys.F3 && searchField is { } filter)
        {
            filter.Focus();
            if (filter is TextBoxBase text) text.SelectAll();
            return true;
        }
        if ((keyData == (Keys.Shift | Keys.Enter) || keyData == (Keys.Control | Keys.T)) && shiftEnterAction is { } secondary)
        {
            _ = secondary();
            return true;
        }
        if (keyData == (Keys.Control | Keys.D) && favouriteAction is { } saveFavourite)
        {
            saveFavourite();
            return true;
        }
        if (StreamList.OpensBrowser(keyData) && websiteAction is { } openWebsite)
        {
            openWebsite();
            return true;
        }
        if (keyData != Keys.F1) return base.ProcessCmdKey(ref msg, keyData);
        var control = fields.FirstOrDefault(f => f.Input.ContainsFocus).Input;
        using var help = new TextDialog(Text + " help", HelpFor(control), openManual, isHelp: true);
        help.ShowDialog(this);
        if (control?.CanFocus == true) control.Focus();
        return true;
    }

    internal string HelpFor(Control? control)
    {
        if (control == primary && primary.Text == "Tune receiver")
            return "Enter. Open tuning for the playing receiver. Ctrl+T or Shift+Enter from the list.";
        if (ReferenceEquals(control, CancelButton) && control?.Text == "Close")
            return "Escape. Close this window and keep listening.";
        return fields.FirstOrDefault(f => f.Input == control).Help ?? "Tab moves between controls. Escape closes this window.";
    }
}
