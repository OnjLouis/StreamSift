namespace StreamSift;

internal sealed class PreferencesDialog : AppearanceForm
{
    private readonly TabControl tabs = new() { Dock = DockStyle.Fill, TabIndex = 0 };
    private readonly CheckBox sounds = new() { Text = "&Search sounds", AutoSize = true };
    private readonly CheckBox closeToTray = new() { Text = "Minimise to the system &tray", AutoSize = true, TabIndex = 15 };
    private readonly ComboBox builtIn = new() { AccessibleName = "Playback", TabIndex = 6,
        DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
    private readonly CheckBox resume = new() { Text = "&Resume playback when StreamSift starts", TabIndex = 11, AutoSize = true };
    private readonly ComboBox recordingFormat = new() { AccessibleName = "Recording format", TabIndex = 0,
        DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
    private readonly ComboBox silence = new() { AccessibleName = "Skip silence", TabIndex = 4,
        DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
    private readonly TextBox recordingFolder = new() { AccessibleName = "Recording folder", ReadOnly = true, TabIndex = 1, Dock = DockStyle.Fill };
    private readonly Button chooseRecording = new() { Text = "&Choose Recording Folder...", TabIndex = 2, AutoSize = true };
    private readonly Button defaultRecording = new() { Text = "Use &Default Recording Folder", TabIndex = 3, AutoSize = true };
    private readonly PlayerKeyField[] keyFields;
    private const string HotkeyHelp = "Hold at least two of Ctrl, Alt and Shift with a letter, number, punctuation, keypad or function key. For Page Up, Page Down, Home or End, use Alt+Shift. Delete clears a shortcut. Press OK to use it in other apps while StreamSift is running.";
    private readonly ComboBox skipBack = SkipChoice("Skip back");
    private readonly ComboBox skipForward = SkipChoice("Skip forward");

    private static ComboBox SkipChoice(string name)
    {
        var choice = new ComboBox { AccessibleName = name, DropDownStyle = ComboBoxStyle.DropDownList };
        choice.Items.AddRange(DesktopSession.SkipIntervals.Select(n => $"{n} seconds").ToArray());
        return choice;
    }

    private readonly ComboBox output = new() { AccessibleName = "Playback output device", TabIndex = 8,
        DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
    private readonly TrackBar volume = new() { AccessibleName = "Playback volume", TabIndex = 10, Dock = DockStyle.Fill,
        Maximum = 100, LargeChange = 5, TickFrequency = 10 };
    private readonly ComboBox player = new() { AccessibleName = "Media player", DropDownStyle = ComboBoxStyle.DropDownList,
        Dock = DockStyle.Fill };
    private readonly Button choosePlayer = new() { Text = "Choose Pla&yer...", AccessibleName = "Choose Player", AutoSize = true };
    private static readonly PlayerChoice[] PlayerChoices =
        [PlayerChoice.Automatic, PlayerChoice.Vlc, PlayerChoice.Foobar2000, PlayerChoice.FastPlay,
         PlayerChoice.WindowsMediaPlayer, PlayerChoice.Custom];
    private readonly TextBox folder = new() { AccessibleName = "Playlists and favourites folder", Dock = DockStyle.Fill, ReadOnly = true };
    private readonly Button browse = new() { Text = "Choose P&laylists and Favourites Folder...", AutoSize = true };
    private readonly Button defaults = new() { Text = "Use &default folder", AutoSize = true };
    private readonly Button sync = new() { Text = "&Sync favourites now", AutoSize = true };
    private readonly ComboBox appearance = new() { AccessibleName = "Appearance", DropDownStyle = ComboBoxStyle.DropDownList,
        Dock = DockStyle.Fill };
    private static readonly AppearanceMode[] AppearanceChoices = Enum.GetValues<AppearanceMode>();
    private readonly CheckBox updates = new() { Text = "Check for &updates at startup", AutoSize = true, TabIndex = 0 };
    private readonly CheckBox silentUpdates = new() { Text = "Install updates &silently", AutoSize = true, TabIndex = 1 };
    private readonly Action openManual;
    private string? customPlayerPath;
    internal Preferences Value { get; private set; }

    internal PreferencesDialog(Preferences current, Action openManual, Func<string> currentFolder,
        Action<Form, bool> changeFolder, Func<Form, Task> syncFavourites)
    {
        Value = current;
        this.openManual = openManual;
        Text = "StreamSift Preferences";
        ClientSize = new(645, 490);
        MinimumSize = new(480, 345);
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimizeBox = false;
        MaximizeBox = false;
        AutoScaleMode = AutoScaleMode.Font;
        sounds.Checked = current.SearchSounds;
        builtIn.Items.AddRange(["External player", "StreamSift for radio receivers only", "StreamSift for all audio"]);
        builtIn.SelectedIndex = current.InternalAudio ? 2 : current.BuiltInReceivers ? 1 : 0;
        resume.Checked = current.ResumeAudio;
        closeToTray.Checked = current.CloseToTray;
        updates.Checked = current.CheckUpdatesAtStartup;
        silentUpdates.Checked = current.InstallUpdatesSilently;
        silentUpdates.Enabled = updates.Checked;
        updates.CheckedChanged += (_, _) => silentUpdates.Enabled = updates.Checked;
        folder.Text = currentFolder();
        customPlayerPath = current.CustomPlayerPath;
        player.Items.AddRange(PlayerChoices.Where(choice => choice != PlayerChoice.Custom || customPlayerPath != null)
            .Select(PlayerLabel).ToArray());
        int selectedIndex = Array.IndexOf(PlayerChoices, current.MediaPlayer);
        player.SelectedIndex = selectedIndex >= 0 && selectedIndex < player.Items.Count ? selectedIndex : 0;
        appearance.Items.AddRange(AppearanceChoices.Select(choice => choice.ToString()).ToArray());
        appearance.SelectedIndex = Math.Max(0, Array.IndexOf(AppearanceChoices, current.Appearance));

        var general = new TableLayoutPanel { RowCount = 10, ColumnCount = 3, Dock = DockStyle.Top, AutoSize = true, Padding = new(8) };
        general.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        general.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        general.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var playerLabel = new Label { Text = "&Media player:", AutoSize = true, Anchor = AnchorStyles.Left, TabIndex = 2 };
        var label = new Label { Text = "Folder:", AutoSize = true, Anchor = AnchorStyles.Left, TabIndex = 0 };
        sounds.TabIndex = 0;
        player.TabIndex = 3;
        choosePlayer.TabIndex = 4;
        folder.TabIndex = 1;
        browse.TabIndex = 2;
        defaults.TabIndex = 3;
        sync.TabIndex = 4;
        var appearanceLabel = new Label { Text = "&Appearance:", AutoSize = true, Anchor = AnchorStyles.Left, TabIndex = 12 };
        appearance.TabIndex = 13;
        general.Controls.Add(sounds, 0, 0);
        general.SetColumnSpan(sounds, 3);
        general.Controls.Add(playerLabel, 0, 1);
        general.Controls.Add(player, 1, 1);
        general.Controls.Add(choosePlayer, 2, 1);
        general.Controls.Add(new Label { Text = "Play&back:", TabIndex = 5, AutoSize = true, Anchor = AnchorStyles.Left }, 0, 2);
        general.Controls.Add(builtIn, 1, 2);
        general.SetColumnSpan(builtIn, 2);
        var devices = ReceiverDevices.List();
        if (!devices.Any(device => device.Id == current.ReceiverDevice))
            devices.Add(new(current.ReceiverDevice, "Saved device (unavailable)"));
        output.Items.AddRange(devices.ToArray());
        output.SelectedIndex = devices.FindIndex(device => device.Id == current.ReceiverDevice);
        general.Controls.Add(new Label { Text = "&Output device:", Anchor = AnchorStyles.Left, AutoSize = true, TabIndex = 7 }, 0, 3);
        general.Controls.Add(output, 1, 3);
        general.SetColumnSpan(output, 2);
        volume.Value = current.ReceiverVolume;
        var percent = new Label { Text = $"{volume.Value}%", Anchor = AnchorStyles.Left, AutoSize = true, TabIndex = 10 };
        volume.ValueChanged += (_, _) => percent.Text = $"{volume.Value}%";
        general.Controls.Add(new Label { Text = "Playback &volume:", Anchor = AnchorStyles.Left, AutoSize = true, TabIndex = 9 }, 0, 4);
        general.Controls.Add(volume, 1, 4);
        general.Controls.Add(percent, 2, 4);
        output.Enabled = volume.Enabled = resume.Enabled = builtIn.SelectedIndex > 0;
        builtIn.SelectedIndexChanged += (_, _) => output.Enabled = volume.Enabled = resume.Enabled = builtIn.SelectedIndex > 0;
        general.Controls.Add(resume, 0, 5);
        general.SetColumnSpan(resume, 3);
        general.Controls.Add(appearanceLabel, 0, 6);
        general.Controls.Add(appearance, 1, 6);
        general.SetColumnSpan(appearance, 2);
        var appearanceNote = new Label { Text = "Reopen StreamSift to apply an appearance change.", AutoSize = true, TabIndex = 14 };
        general.Controls.Add(appearanceNote, 1, 7);
        general.SetColumnSpan(appearanceNote, 2);
        general.Controls.Add(closeToTray, 0, 8);
        general.SetColumnSpan(closeToTray, 3);
        var skips = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, TabIndex = 17 };
        skipBack.SelectedIndex = Array.IndexOf(DesktopSession.SkipIntervals, current.SkipBack);
        skipForward.SelectedIndex = Array.IndexOf(DesktopSession.SkipIntervals, current.SkipForward);
        skips.Controls.AddRange([new Label { Text = "Skip back:", AutoSize = true, Anchor = AnchorStyles.Left }, skipBack,
            new Label { Text = "Skip forward:", AutoSize = true, Anchor = AnchorStyles.Left }, skipForward]);
        general.Controls.Add(skips, 0, 9);
        general.SetColumnSpan(skips, 3);
        var generalTab = new TabPage("General") { AutoScroll = true };
        generalTab.Controls.Add(general);
        var playlists = new TableLayoutPanel { RowCount = 4, ColumnCount = 2, Dock = DockStyle.Top, AutoSize = true, Padding = new(8) };
        playlists.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        playlists.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        sync.Click += async (_, _) => await syncFavourites(this);
        playlists.Controls.Add(label, 0, 0);
        playlists.Controls.Add(folder, 1, 0);
        playlists.Controls.Add(browse, 1, 1);
        playlists.Controls.Add(defaults, 1, 2);
        playlists.Controls.Add(sync, 1, 3);
        var playlistsTab = new TabPage("Playlists and Favourites");
        playlistsTab.Controls.Add(playlists);
        var updateTab = new TabPage("Updates") { Padding = new(8) };
        var updateOptions = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new(8)
        };
        var updateNote = new Label
        {
            Text = "Available updates open a dialog. Silent installs reopen StreamSift automatically.",
            AutoSize = true, MaximumSize = new Size(390, 0), TabStop = false
        };
        updateOptions.Controls.AddRange([updates, silentUpdates, updateNote]);
        updateTab.Controls.Add(updateOptions);
        var keysTab = new TabPage("Global hotkeys") { AutoScroll = true };
        var keys = new TableLayoutPanel { ColumnCount = 2, Dock = DockStyle.Top, Padding = new(8), AutoSize = true };
        keys.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        keys.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var hint = new Label { AutoSize = true, Text = HotkeyHelp, MaximumSize = new(440, 0) };
        keys.Controls.Add(hint, 0, 0);
        keys.SetColumnSpan(hint, 2);
        keyFields = PlayerKeys.Names.Select((_, i) => new PlayerKeyField(i, current.PlayerHotkeys)).ToArray();
        for (int i = 0; i < keyFields.Length; i++)
        {
            keys.Controls.Add(new Label { Text = PlayerKeys.Names[i], AutoSize = true, Anchor = AnchorStyles.Left }, 0, i + 1);
            keys.Controls.Add(keyFields[i], 1, i + 1);
        }
        keysTab.Controls.Add(keys);
        var recordingTab = new TabPage("Recording") { AutoScroll = true };
        var recording = new TableLayoutPanel { ColumnCount = 2, Dock = DockStyle.Top, AutoSize = true, Padding = new(8) };
        recording.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        recording.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        recordingFormat.Items.AddRange(AudioRecording.Formats);
        recordingFormat.SelectedIndex = Math.Max(0, Array.IndexOf(AudioRecording.Formats, current.RecordingFormat));
        recordingFolder.Text = current.RecordingFolder ?? AudioRecording.DefaultFolder;
        chooseRecording.Click += (_, _) =>
        {
            using var dialog = new FolderBrowserDialog { Description = "Choose Recording Folder", SelectedPath = recordingFolder.Text };
            if (dialog.ShowDialog(this) == DialogResult.OK) recordingFolder.Text = dialog.SelectedPath;
        };
        defaultRecording.Click += (_, _) => recordingFolder.Text = AudioRecording.DefaultFolder;
        recording.Controls.Add(new Label { Text = "&Format:", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 0);
        recording.Controls.Add(recordingFormat, 1, 0);
        recording.Controls.Add(new Label { Text = "Folder:", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 1);
        recording.Controls.Add(recordingFolder, 1, 1);
        recording.Controls.Add(chooseRecording, 1, 2);
        recording.Controls.Add(defaultRecording, 1, 3);
        silence.Items.AddRange(AudioRecording.SilenceChoices);
        silence.SelectedIndex = Math.Max(0, Array.IndexOf(AudioRecording.SilenceLevels, current.SkipSilenceDb));
        recording.Controls.Add(new Label { Text = "&Skip silence:", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 4);
        recording.Controls.Add(silence, 1, 4);
        recording.Controls.Add(new Label { AutoSize = true, MaximumSize = new(390, 0),
            Text = "Changes apply to your next recording. WAV works on its own. FLAC, MP3 and Opus need FFmpeg." }, 1, 5);
        recordingTab.Controls.Add(recording);
        tabs.TabPages.AddRange([generalTab, playlistsTab, recordingTab, updateTab, keysTab]);

        var ok = new ShortcutButton { Text = "OK", ShortcutText = "Enter", AutoSize = true, TabIndex = 0 };
        var cancel = new ShortcutButton
        {
            Text = "Cancel", ShortcutText = "Esc", AutoSize = true, TabIndex = 1, DialogResult = DialogResult.Cancel
        };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, TabIndex = 1, WrapContents = false };
        buttons.Controls.AddRange([ok, cancel]);
        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 1, Padding = new(10) };
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.Controls.Add(tabs, 0, 0);
        grid.Controls.Add(buttons, 0, 1);
        Controls.Add(grid);
        AcceptButton = ok;
        CancelButton = cancel;
        Shown += (_, _) => tabs.Focus();
        ok.Click += (_, _) => Commit();
        choosePlayer.Click += (_, _) => BrowsePlayer();
        browse.Click += (_, _) =>
        {
            changeFolder(this, false);
            folder.Text = currentFolder();
        };
        defaults.Click += (_, _) =>
        {
            changeFolder(this, true);
            folder.Text = currentFolder();
        };
    }

    private string PlayerLabel(PlayerChoice choice) => choice == PlayerChoice.Custom && customPlayerPath != null
        ? $"Custom ({Path.GetFileNameWithoutExtension(customPlayerPath)})" : StreamPreview.DisplayName(choice);

    private void BrowsePlayer()
    {
        using var picker = new OpenFileDialog
        {
            Title = "Choose Player", Filter = "Applications (*.exe)|*.exe", CheckFileExists = true,
            FileName = File.Exists(customPlayerPath) ? customPlayerPath : ""
        };
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        if (StreamPreview.CustomPath(picker.FileName) is not string path)
        {
            using var message = new TextDialog("Choose Player", "Choose a media player executable.");
            message.ShowDialog(this);
            return;
        }
        SelectCustomPlayer(path);
        player.Focus();
    }

    private void SelectCustomPlayer(string path)
    {
        customPlayerPath = path;
        var custom = Array.IndexOf(PlayerChoices, PlayerChoice.Custom);
        var label = PlayerLabel(PlayerChoice.Custom);
        if (custom == player.Items.Count) player.Items.Add(label);
        else player.Items[custom] = label;
        player.SelectedIndex = custom;
    }

    internal void CaptureShortcut(Keys key) => keyFields.FirstOrDefault(field => field.Focused)?.CaptureShortcut(key);

    private void Commit()
    {
        var selected = player.SelectedIndex >= 0 ? PlayerChoices[player.SelectedIndex] : PlayerChoice.Automatic;
        var assignments = keyFields.Select(field => field.Binding).ToArray();
        for (int i = 0; i < assignments.Length; i++)
        {
            if (assignments[i] == Keys.None || Array.IndexOf(assignments, assignments[i]) == i) continue;
            tabs.SelectedIndex = tabs.TabPages.Count - 1;
            keyFields[i].Focus();
            MessageBox.Show(this, "Each global hotkey must be unique.", Text);
            return;
        }
        Value = Value with
        {
            SearchSounds = sounds.Checked, CheckUpdatesAtStartup = updates.Checked,
            InstallUpdatesSilently = silentUpdates.Checked,
            CloseToTray = closeToTray.Checked, BuiltInReceivers = builtIn.SelectedIndex > 0,
            InternalAudio = builtIn.SelectedIndex == 2, ResumeAudio = resume.Checked,
            RecordingFolder = recordingFolder.Text == AudioRecording.DefaultFolder ? null : recordingFolder.Text,
            SkipSilenceDb = AudioRecording.SilenceLevels[silence.SelectedIndex],
            RecordingFormat = AudioRecording.Formats[recordingFormat.SelectedIndex],
            SkipBack = DesktopSession.SkipIntervals[skipBack.SelectedIndex],
            SkipForward = DesktopSession.SkipIntervals[skipForward.SelectedIndex],
            PlayerHotkeys = assignments.Select(key => key.ToString()).ToArray(),
            ReceiverVolume = volume.Value, ReceiverDevice = ((ReceiverDevice)output.SelectedItem!).Id,
            MediaPlayer = selected, CustomPlayerPath = customPlayerPath,
            Appearance = AppearanceChoices[Math.Max(0, appearance.SelectedIndex)]
        };
        DialogResult = DialogResult.OK;
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData != Keys.F1) return base.ProcessCmdKey(ref msg, keyData);
        string text = ((Control)AcceptButton!).Focused ? "Enter. Save preferences and close." :
            ((Control)CancelButton!).Focused ? "Escape. Close without saving pending changes." :
            tabs.Focused ? "Left and Right switch preferences pages. Tab enters the page." :
            sounds.Focused ? "Alt+S. Play sounds while searching and when the search finishes." :
            player.Focused ? "Choose which player opens the result when you press Enter. Windows Media Player (Legacy) uses the classic Windows player when installed. Automatic uses your default playlist app when available. Use Choose Player to find an application manually." :
            choosePlayer.Focused ? "Alt+Y. Choose a player for StreamSift only." :
            silence.Focused ? "Alt+S. " + AudioRecording.SilenceHelp :
            recordingFormat.Focused ? "WAV and FLAC keep the original quality. MP3 and Opus save space. Only WAV works without FFmpeg." :
            recordingFolder.Focused ? "Where the next recording will be saved. This is separate from playlists and favourites." :
            chooseRecording.Focused ? "Alt+C. Choose a folder for new recordings." :
            defaultRecording.Focused ? "Alt+D. Save new recordings in the StreamSift folder inside Music." :
            folder.Focused ? "Read the current folder for playlists and favourites." :
            browse.Focused ? "Alt+L. Choose a shared folder for playlists and automatic favourites sync." :
            defaults.Focused ? "Alt+D. Restore the default folder and turn off automatic sync." :
            sync.Focused ?
                "Alt+S. Exchange changes with other devices using the shared folder." :
            appearance.Focused ? "Choose System to follow Windows, or choose Light or Dark. Reopen StreamSift to apply your choice. Windows high contrast always takes precedence." :
            output.Focused ? "Alt+O. Choose a sound card for the built-in player. System default follows Windows when playback starts." :
            volume.Focused ? "Alt+V. Set the playback volume from 0 to 100 percent. Ctrl+Up and Ctrl+Down adjust it during playback. Recordings keep the original level." :
            skipBack.Focused || skipForward.Focused ? "Choose how far Left and Right skip in a podcast or file in Now Playing. Page Up and Page Down jump further." :
            keyFields.Any(field => field.Focused) ? HotkeyHelp :
            resume.Focused ? "Alt+R. Automatically resume the last playing item on startup. Live stations reconnect live." :
            builtIn.Focused ? "Alt+B. Choose which audio plays inside StreamSift. Ctrl+P opens Now Playing. Ctrl+R records. Ctrl+full stop stops playback." :
            closeToTray.Focused ? "Alt+T. Minimise to the tray and keep listening. Alt+F4 quits." :
            silentUpdates.Focused ?
                "Install a verified update without asking after a startup check. StreamSift reopens automatically. This requires startup checks." :
            updates.Focused ?
                "Check at startup. Shift+F1 checks now." :
                "Set up search options, playback, playlist files, appearance and update checks.";
        using var help = new TextDialog("Preferences help", text, openManual, isHelp: true);
        help.ShowDialog(this);
        return true;
    }

    internal bool CheckControls() => tabs.TabCount == 5 && tabs.TabPages[0].Text == "General" &&
        tabs.TabPages[1].Text == "Playlists and Favourites" && tabs.TabPages[2].Text == "Recording" &&
        tabs.TabPages[3].Text == "Updates" && recordingFolder.ReadOnly && recordingFormat.SelectedIndex >= 0 &&
        silence.SelectedIndex == Array.IndexOf(AudioRecording.SilenceLevels, Value.SkipSilenceDb) &&
        recordingFolder.Text == (Value.RecordingFolder ?? AudioRecording.DefaultFolder) &&
        folder.AccessibleName == "Playlists and favourites folder" && folder.ReadOnly && sync.Parent == folder.Parent &&
        updates.TabIndex < silentUpdates.TabIndex && silentUpdates.AccessibilityObject.Name == "Install updates silently" &&
        silentUpdates.Checked == Value.InstallUpdatesSilently && silentUpdates.Enabled == updates.Checked &&
        choosePlayer.TabIndex < builtIn.TabIndex && builtIn.TabIndex < output.TabIndex && output.TabIndex < volume.TabIndex &&
        volume.TabIndex < appearance.TabIndex && volume.Value == Value.ReceiverVolume && volume.Enabled == (builtIn.SelectedIndex > 0) &&
        output.Enabled == (builtIn.SelectedIndex > 0) && output.SelectedItem is ReceiverDevice device && device.Id == Value.ReceiverDevice &&
        (builtIn.SelectedIndex > 0) == Value.BuiltInReceivers && closeToTray.Checked == Value.CloseToTray && appearance.TabIndex < closeToTray.TabIndex &&
        player.AccessibilityObject.Name == "Media player" && player.DropDownStyle == ComboBoxStyle.DropDownList &&
        player.Items.Cast<string>().SequenceEqual(Value.CustomPlayerPath == null
            ? ["Automatic", "VLC", "Foobar2000", "FastPlay", "Windows Media Player (Legacy)"]
            : ["Automatic", "VLC", "Foobar2000", "FastPlay", "Windows Media Player (Legacy)", PlayerLabel(PlayerChoice.Custom)]) &&
        player.SelectedItem as string == PlayerLabel(Value.MediaPlayer) &&
        choosePlayer.AccessibilityObject.Name == "Choose Player" &&
        player.Parent?.GetNextControl(player.Parent.Controls.Cast<Control>().Single(c => c.Text == "&Media player:"), true) == player &&
        !folder.AcceptsTab && sounds.TabIndex < player.TabIndex &&
        player.TabIndex < choosePlayer.TabIndex && choosePlayer.TabIndex < appearance.TabIndex &&
        folder.TabIndex < browse.TabIndex && browse.TabIndex < defaults.TabIndex && defaults.TabIndex < sync.TabIndex &&
        appearance.AccessibilityObject.Name == "Appearance" && appearance.DropDownStyle == ComboBoxStyle.DropDownList &&
        appearance.Items.Cast<string>().SequenceEqual(["System", "Light", "Dark"]) &&
        appearance.SelectedItem as string == Value.Appearance.ToString() &&
        appearance.Parent?.GetNextControl(appearance.Parent.Controls.Cast<Control>().Single(c => c.Text == "&Appearance:"), true) == appearance &&
        AcceptButton is ShortcutButton { Text: "OK", ShortcutText: "Enter" } &&
        CancelButton is ShortcutButton { Text: "Cancel", ShortcutText: "Esc" } && CheckCustomSelection();

    private bool CheckCustomSelection()
    {
        SelectCustomPlayer(Path.Combine(AppContext.BaseDirectory, "Portable Player", "Test Player.exe"));
        if (player.Items.Count != PlayerChoices.Length || player.SelectedItem as string != "Custom (Test Player)")
            return false;
        SelectCustomPlayer(Path.Combine(AppContext.BaseDirectory, "Another Player.exe"));
        return player.Items.Count == PlayerChoices.Length && player.SelectedItem as string == "Custom (Another Player)";
    }
}
