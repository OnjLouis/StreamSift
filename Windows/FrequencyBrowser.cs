using System.Windows.Forms.Automation;

namespace StreamSift;

internal sealed class FrequencyBrowser : AppearanceForm
{
    private static string lastQuery = "";
    private readonly TextBox search = new() { AccessibleName = "Search frequencies (F3)", Dock = DockStyle.Top };
    private readonly TextBox info = new() { Dock = DockStyle.Top, AccessibleName = "Frequency details", Multiline = true, Height = 64, ReadOnly = true, ScrollBars = ScrollBars.Vertical };
    private readonly ShortcutButton favourite = new() { Text = "Add to Favourites", ShortcutText = "Ctrl+D", AutoSize = true };
    private readonly TypeAheadListBox list = new() { Dock = DockStyle.Fill, AccessibleName = "Frequency list", HorizontalScrollbar = true, IntegralHeight = false };
    private readonly Dictionary<Control, string> help = new();
    private readonly Action manual;
    private readonly Func<Task>? refresh;

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (MainForm.ReceiverShortcut(this, keyData)) return true;
        if (keyData == Keys.F5 && refresh != null)
        {
            const long previousKeyState = 1L << 30;
            if ((msg.LParam.ToInt64() & previousKeyState) == 0) _ = refresh();
            return true;
        }
        if (keyData == Keys.F3)
        {
            ActiveControl = search;
            search.SelectAll();
            return true;
        }
        if (keyData == (Keys.Alt | Keys.L)) { ActiveControl = list; return true; }
        if (keyData == (Keys.Alt | Keys.D)) { ActiveControl = info; return true; }
        if (keyData == (Keys.Control | Keys.D)) { favourite.PerformClick(); return true; }
        if (keyData != Keys.F1) return base.ProcessCmdKey(ref msg, keyData);
        string explanation = help.FirstOrDefault(item => item.Key.ContainsFocus).Value ?? FrequencyDirectory.Hint;
        using var dialog = new TextDialog("Frequency Directory help", explanation +
            "\r\n\r\nF3 returns to Search. F5 checks for updated listings. Alt+L moves to the frequency list. Alt+D reads details. Alt+F toggles Favourites only. Ctrl+D adds or removes a favourite. Escape returns to Tune.", manual, isHelp: true);
        dialog.ShowDialog(this);
        return true;
    }

    internal FrequencyBrowser(KiwiBand band, KiwiMode[] modes, Func<FrequencyEntry, Task<string>> tune, Action openManual,
        bool checkUpdates = true, string? settingsFolder = null, string? country = null, decimal dial = 0, string mode = "",
        Func<Task<string>>? manualCheck = null, OpenWebRxAudio? web = null, Action<OpenWebRxAudio>? bandChanged = null,
        CancellationToken session = default)
    {
        manual = openManual;
        if (checkUpdates) FrequencyDirectory.CheckForUpdates();
        Text = "Frequency Directory";
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        MinimumSize = new Size(470, 380);
        ClientSize = new Size(760, 540);
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(10), ColumnCount = 1, RowCount = 10 };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int i = 0; i < panel.RowCount; i++)
            panel.RowStyles.Add(i == 5 ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));
        Controls.Add(panel);
        var type = Choice("Type", FrequencyDirectory.Categories);
        var sort = Choice("Sort by", FrequencyDirectory.Orders);
        var now = new CheckBox { Text = "Scheduled &now", AutoSize = true };
        var stars = new CheckBox { Text = "&Favourites only", AutoSize = true };
        settingsFolder ??= Preferences.UserDirectory;
        (type.SelectedIndex, sort.SelectedIndex, now.Checked, stars.Checked) = FrequencyDirectory.ReadFilters(settingsFolder);
        search.Text = lastQuery;
        var local = new CheckBox
        {
            Text = country == null ? "&Receiver country unknown" : $"&Receiver country only ({country})",
            Enabled = country != null, Checked = country != null && FrequencyDirectory.LocalOnly(settingsFolder), AutoSize = true
        };
        var compact = new CheckBox { Text = "&Compact view", Checked = FrequencyDirectory.CompactEnabled(settingsFolder), AutoSize = true };
        var preview = new CheckBox { Text = "Tune as I &browse", Checked = FrequencyDirectory.BrowseEnabled(settingsFolder), AutoSize = true };
        var feedback = new Label { AutoSize = true, UseMnemonic = false, MaximumSize = new Size(660, 0) };
        var play = new Button { Text = "Tune", AutoSize = true };
        var close = new ShortcutButton { Text = "Close", ShortcutText = "Esc", AutoSize = true, DialogResult = DialogResult.Cancel };
        panel.Controls.Add(new Label { Text = "Search (F3):", AutoSize = true });
        panel.Controls.Add(search);
        panel.Controls.Add(Line(new Label { Text = "&Type", AutoSize = true }, type,
            new Label { Text = "&Sort by", AutoSize = true }, sort, compact));
        panel.Controls.Add(Line(now, stars, local, preview));
        panel.Controls.Add(new Label { Text = "Frequency &list:", AutoSize = true });
        panel.Controls.Add(list);
        panel.Controls.Add(new Label { Text = "Frequency &details:", AutoSize = true });
        panel.Controls.Add(info);
        var change = new Button { Text = "Chan&ge band…", AutoSize = true };
        bool multiple = web?.Controls.Profiles.Count > 1;
        panel.Controls.Add(multiple ? Line(play, favourite, change, close) : Line(play, favourite, close));
        if (!multiple) change.Dispose();
        else help[change] = "Alt+G. Choose a receiver profile. " + OpenWebRxSessionControls.ProfileWarning;
        panel.Controls.Add(feedback);
        help[search] = FrequencyDirectory.Hint + " Type one or more words, such as BBC English or 7880. The list filters as you type. Down Arrow moves to the results.";
        help[type] = "Alt+T. Choose a signal type such as Weather fax, Time signals or Amateur. All types removes this filter.";
        help[sort] = "Alt+S. Order the matches by frequency, station, country or mode.";
        help[now] = "Alt+N. Limit the list to transmissions scheduled at the current UTC time. Reception is not guaranteed. Unscheduled signals are hidden.";
        help[stars] = "Alt+F. Show only frequency and mode pairs you saved on this device. Clear this box to return to all matching listings.";
        help[local] = "Alt+R. Show only signals transmitted from the receiver’s country, including relays. This choice follows you between receivers. Clear it to search worldwide.";
        help[compact] = "Alt+C. Combine matching listings on the same frequency and mode. Tab from the list to read the individual stations and times. Clear this to browse each listing separately.";
        help[preview] = "Alt+B. When checked, moving through the list tunes after a short pause. This choice applies to all personal receivers and is remembered when you restart. Leave unchecked to browse quietly and press Enter to tune.";
        help[list] = "Type the first few letters of a listing or use Up and Down to browse. Press Enter to tune the selected frequency and mode and keep browsing. Only settings supported by this receiver are listed. Tab to read the details.";
        help[info] = "Alt+D. Review the schedule, other frequencies, and listening notes. Shift+Tab returns to the list. A weather fax dial can differ from the published frequency.";
        help[play] = "Enter. Send the selected dial frequency and mode together. The directory stays open.";
        help[favourite] = "Ctrl+D. Save or remove this frequency and mode on this device. This does not change your saved receivers.";
        help[close] = "Escape. Close the directory and return to the tuning controls. The receiver stays tuned.";
        AcceptButton = play;
        CancelButton = close;
        var delay = new System.Windows.Forms.Timer { Interval = 150 };
        FormClosing += (_, _) => delay.Stop();
        FormClosed += (_, _) => delay.Dispose();
        bool filtering = false;
        int revision = 0;
        void UpdateSelection()
        {
            delay.Stop();
            revision++;
            var row = list.SelectedItem as FrequencyEntry;
            play.Enabled = favourite.Enabled = row != null;
            info.Text = row?.Details ?? "";
            favourite.Text = row != null && FrequencyDirectory.IsFavourite(row) ? "Remove from Favourites" : "Add to Favourites";
            if (!filtering && row != null && preview.Checked && list.Focused) delay.Start();
        }
        int initial = -1;
        int generation = FrequencyDirectory.Generation;
        void RefreshRows(bool opening = false, FrequencyEntry? keep = null)
        {
            filtering = true;
            generation = FrequencyDirectory.Generation;
            var rows = FrequencyDirectory.Find(band.Minimum, band.Maximum, modes.Select(m => m.ToString()),
                search.Text, type.SelectedIndex, sort.SelectedIndex, now.Checked, stars.Checked, country: local.Checked ? country : null, compact: compact.Checked);
            list.BeginUpdate();
            list.Items.Clear();
            list.Items.AddRange(rows);
            if (opening) initial = FrequencyDirectory.CurrentIndex(rows, dial, mode);
            int index = keep == null ? (opening ? initial : -1) : Array.FindIndex(rows, r => r.Key == keep.Key && r.Name == keep.Name);
            if (keep != null && index < 0) index = FrequencyDirectory.CurrentIndex(rows, keep.Dial, keep.Mode);
            if (rows.Length != 0) list.SelectedIndex = Math.Max(0, index);
            list.EndUpdate();
            UpdateSelection();
            filtering = false;
            feedback.Text = $"{rows.Length} listings within {band}. {FrequencyDirectory.Source}. Reception varies.";
        }
        if (multiple)
        {
            help[list] += " Alt+G changes the receiver band without clearing filters.";
            change.Click += (_, _) =>
            {
                delay.Stop();
                revision++;
                if (web == null || !ResultDialog.ChangeBand(this, web, manual, session) || IsDisposed || !Visible) return;
                band = web.Band;
                modes = web.SupportedModes.ToArray();
                dial = web.Frequency;
                mode = web.Mode.ToString();
                bandChanged?.Invoke(web);
                RefreshRows(opening: true);
                if (list.Items.Count == 0) search.Focus(); else list.Focus();
                Announce($"{list.Items.Count} listings within {band}.");
            };
        }
        bool refreshing = false;
        if (checkUpdates || manualCheck != null) refresh = async () =>
        {
            if (refreshing) return;
            refreshing = true;
            feedback.Text = "Checking the Frequency Directory...";
            var message = await (manualCheck?.Invoke() ?? FrequencyDirectory.RefreshAsync());
            refreshing = false;
            if (IsDisposed || !Visible) return;
            if (generation != FrequencyDirectory.Generation) RefreshRows(keep: list.SelectedItem as FrequencyEntry);
            feedback.Text = $"{message} {list.Items.Count} listings within {band}.";
            Announce(message);
        };
        void Announce(string message)
        {
            if (ContainsFocus && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 16299))
                feedback.AccessibilityObject.RaiseAutomationNotification(AutomationNotificationKind.Other,
                    AutomationNotificationProcessing.MostRecent, message);
        }
        async Task Tune()
        {
            delay.Stop();
            if (list.SelectedItem is not FrequencyEntry row) return;
            int request = ++revision;
            var message = await tune(row);
            if (request == revision && !IsDisposed) feedback.Text = message;
        }
        void SaveFilters(object? sender, EventArgs args)
        {
            FrequencyDirectory.SaveFilters(type.SelectedIndex, sort.SelectedIndex, now.Checked, stars.Checked, settingsFolder);
            RefreshRows();
        }
        search.TextChanged += (_, _) => { lastQuery = search.Text; RefreshRows(); };
        search.KeyDown += (_, e) => { if (e.KeyCode == Keys.Down) { list.Focus(); e.SuppressKeyPress = true; } };
        type.SelectedIndexChanged += SaveFilters;
        sort.SelectedIndexChanged += SaveFilters;
        now.CheckedChanged += SaveFilters;
        stars.CheckedChanged += SaveFilters;
        compact.CheckedChanged += (_, _) =>
        {
            RefreshRows();
            if (!FrequencyDirectory.SaveCompact(settingsFolder, compact.Checked))
                feedback.Text = "Could not save Compact view.";
        };
        local.CheckedChanged += (_, _) =>
        {
            RefreshRows();
            if (!FrequencyDirectory.SaveLocalOnly(settingsFolder, local.Checked))
                feedback.Text = "Could not save the receiver country filter.";
        };
        preview.CheckedChanged += (_, _) =>
        {
            delay.Stop();
            if (!FrequencyDirectory.SaveBrowse(settingsFolder, preview.Checked))
                feedback.Text = "Could not save Tune as I browse.";
        };
        list.SelectedIndexChanged += (_, _) => UpdateSelection();
        list.DoubleClick += async (_, _) => await Tune();
        delay.Tick += async (_, _) => await Tune();
        play.Click += async (_, _) => await Tune();
        favourite.Click += (_, _) =>
        {
            if (list.SelectedItem is not FrequencyEntry row) return;
            string message = "Could not save the frequency.";
            if (FrequencyDirectory.Toggle(row))
            {
                message = FrequencyDirectory.IsFavourite(row) ? "Added to Favourites." : "Removed from Favourites.";
                if (stars.Checked) RefreshRows();
                else
                {
                    filtering = true;
                    UpdateSelection();
                    filtering = false;
                }
            }
            feedback.Text = message;
            Announce(message);
        };
        RefreshRows(opening: true);
        ActiveControl = initial >= 0 ? list : search;
        Shown += (_, _) =>
        {
            if (initial >= 0) list.TopIndex = Math.Max(0, initial - list.ClientSize.Height / list.ItemHeight / 2);
        };

        static ComboBox Choice(string name, string[] items)
        {
            var box = new ComboBox { AccessibleName = name, Width = 185, DropDownStyle = ComboBoxStyle.DropDownList };
            box.Items.AddRange(items);
            box.SelectedIndex = 0;
            return box;
        }

        static FlowLayoutPanel Line(params Control[] controls)
        {
            var row = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true };
            row.Controls.AddRange(controls);
            return row;
        }
    }
}
