namespace StreamSift;

internal sealed class PreferencesDialog : AppearanceForm
{
    private readonly TabControl tabs = new() { AccessibleName = "Preference categories", Dock = DockStyle.Fill, TabIndex = 0 };
    private readonly CheckBox sounds = new() { Text = "&Search sounds", AutoSize = true };
    private readonly CheckBox fallback = new() { Text = "&Automatically try other search methods", AutoSize = true };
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
        ClientSize = new(630, 320);
        MinimumSize = new(480, 315);
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimizeBox = false;
        MaximizeBox = false;
        AutoScaleMode = AutoScaleMode.Font;
        sounds.Checked = current.SearchSounds;
        fallback.Checked = current.AutomaticFallback;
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

        var general = new TableLayoutPanel { RowCount = 5, ColumnCount = 3, Dock = DockStyle.Top, AutoSize = true, Padding = new(8) };
        general.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        general.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        general.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var playerLabel = new Label { Text = "&Media player:", AutoSize = true, Anchor = AnchorStyles.Left, TabIndex = 2 };
        var label = new Label { Text = "Folder:", AutoSize = true, Anchor = AnchorStyles.Left, TabIndex = 0 };
        sounds.TabIndex = 0;
        fallback.TabIndex = 1;
        player.TabIndex = 3;
        choosePlayer.TabIndex = 4;
        folder.TabIndex = 1;
        browse.TabIndex = 2;
        defaults.TabIndex = 3;
        sync.TabIndex = 4;
        var appearanceLabel = new Label { Text = "&Appearance:", AutoSize = true, Anchor = AnchorStyles.Left, TabIndex = 5 };
        appearance.TabIndex = 6;
        general.Controls.Add(sounds, 0, 0);
        general.SetColumnSpan(sounds, 3);
        general.Controls.Add(fallback, 0, 1);
        general.SetColumnSpan(fallback, 3);
        general.Controls.Add(playerLabel, 0, 2);
        general.Controls.Add(player, 1, 2);
        general.Controls.Add(choosePlayer, 2, 2);
        general.Controls.Add(appearanceLabel, 0, 3);
        general.Controls.Add(appearance, 1, 3);
        general.SetColumnSpan(appearance, 2);
        var appearanceNote = new Label { Text = "Reopen StreamSift to apply an appearance change.", AutoSize = true, TabIndex = 11 };
        general.Controls.Add(appearanceNote, 1, 4);
        general.SetColumnSpan(appearanceNote, 2);
        var generalTab = new TabPage("General");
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
        tabs.TabPages.AddRange([generalTab, playlistsTab, updateTab]);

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

    private void Commit()
    {
        var selected = player.SelectedIndex >= 0 ? PlayerChoices[player.SelectedIndex] : PlayerChoice.Automatic;
        Value = Value with
        {
            SearchSounds = sounds.Checked, CheckUpdatesAtStartup = updates.Checked,
            InstallUpdatesSilently = silentUpdates.Checked,
            AutomaticFallback = fallback.Checked, MediaPlayer = selected, CustomPlayerPath = customPlayerPath,
            Appearance = AppearanceChoices[Math.Max(0, appearance.SelectedIndex)]
        };
        DialogResult = DialogResult.OK;
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData != Keys.F1) return base.ProcessCmdKey(ref msg, keyData);
        string text = sounds.Focused ? "Play sounds when a search starts, succeeds or fails." :
            fallback.Focused ? "If the chosen method finds no playable stream or cannot finish, try the other methods. This can start a temporary browser and check the public directory. Escape cancels the whole search." :
            player.Focused ? "Choose which player opens the result when you press Enter. Windows Media Player (Legacy) uses the classic Windows player when installed. Automatic uses your default playlist app when available. Use Choose Player to find an application manually." :
            choosePlayer.Focused ? "Select an application that can open an M3U8 playlist. This choice is used only by StreamSift." :
            folder.Focused || browse.Focused || defaults.Focused ?
                "Choose a shared folder for saved playlists and automatic favourites sync. Use Default Folder turns off automatic sync." :
            sync.Focused || tabs.SelectedIndex == 1 ?
                "Use the same shared folder on each device. Sync Favourites Now exchanges changes immediately." :
            appearance.Focused ? "Choose System to follow Windows, or choose Light or Dark. Reopen StreamSift to apply your choice. Windows high contrast always takes precedence." :
            silentUpdates.Focused ?
                "Install a verified update without asking after a startup check. StreamSift reopens automatically. This requires startup checks." :
            updates.Focused || tabs.SelectedIndex == 2 ?
                "Check for a newer signed release when StreamSift opens. An available update opens a dialog unless you enable silent installation. Press Shift+F1 to check whenever you want." :
                "Set up search options, playback, playlist files, appearance and update checks.";
        using var help = new TextDialog("Preferences help", text, openManual);
        help.ShowDialog(this);
        return true;
    }

    internal bool CheckControls() => tabs.TabCount == 3 && tabs.TabPages[0].Text == "General" &&
        tabs.TabPages[1].Text == "Playlists and Favourites" && tabs.TabPages[2].Text == "Updates" &&
        folder.AccessibleName == "Playlists and favourites folder" && folder.ReadOnly && sync.Parent == folder.Parent &&
        updates.TabIndex < silentUpdates.TabIndex && silentUpdates.AccessibilityObject.Name == "Install updates silently" &&
        silentUpdates.Checked == Value.InstallUpdatesSilently && silentUpdates.Enabled == updates.Checked &&
        fallback.Text == "&Automatically try other search methods" && fallback.Checked == Value.AutomaticFallback &&
        player.AccessibilityObject.Name == "Media player" && player.DropDownStyle == ComboBoxStyle.DropDownList &&
        player.Items.Cast<string>().SequenceEqual(Value.CustomPlayerPath == null
            ? ["Automatic", "VLC", "Foobar2000", "FastPlay", "Windows Media Player (Legacy)"]
            : ["Automatic", "VLC", "Foobar2000", "FastPlay", "Windows Media Player (Legacy)", PlayerLabel(PlayerChoice.Custom)]) &&
        player.SelectedItem as string == PlayerLabel(Value.MediaPlayer) &&
        choosePlayer.AccessibilityObject.Name == "Choose Player" &&
        player.Parent?.GetNextControl(player.Parent.Controls.Cast<Control>().Single(c => c.Text == "&Media player:"), true) == player &&
        !folder.AcceptsTab && sounds.TabIndex < fallback.TabIndex && fallback.TabIndex < player.TabIndex &&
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
