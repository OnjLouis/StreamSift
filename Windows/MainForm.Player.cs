namespace StreamSift;

internal sealed partial class MainForm
{
    private readonly PlayerKeys playerKeys = new();
    private PlayerWindow? playerView;
    private ToolStripMenuItem previousAudio = null!, nextAudio = null!;
    private void SetNowPlayingAvailability(bool available)
    {
        if (!available && nowPlaying.Focused) status.Focus();
        nowPlaying.TabStop = nowPlaying.Enabled = nowPlaying.Visible = available;
    }

    private void UpdatePlayerView()
    {
        SetNowPlayingAvailability(CanShowNowPlaying && (fmdxRelay == null || InternalPlayer != null));
        previousAudio.Enabled = playback.Move(-1) != null;
        nextAudio.Enabled = playback.Move(1) != null;
        playerView?.RefreshPlayer();
    }

    private ToolStripMenuItem PlayerMenu()
    {
        var player = new ToolStripMenuItem("&Playback");
        player.DropDownItems.AddRange([
            MenuCommand.Create("&Now Playing...", () => TogglePlayer(this), Keys.Control | Keys.P),
            MenuCommand.Create("&Play or pause", () => Transport(0), Keys.Control | Keys.Space),
            previousAudio = MenuCommand.Create("Pre&vious", () => Transport(-1), Keys.Control | Keys.PageUp),
            nextAudio = MenuCommand.Create("Ne&xt", () => Transport(1), Keys.Control | Keys.PageDown),
            new ToolStripSeparator(),
            MenuCommand.Create("Volume &up", () => ReceiverShortcut(this, Keys.Control | Keys.Up), Keys.Control | Keys.Up),
            MenuCommand.Create("Volume &down", () => ReceiverShortcut(this, Keys.Control | Keys.Down), Keys.Control | Keys.Down),
            MenuCommand.Create("Send to &external player", () => Play(SelectedStreams(), externalOnly: true), Keys.Control | Keys.E)
        ]);
        UpdatePlayerView();
        return player;
    }

    private void TogglePlayer(Form caller)
    {
        if (caller == openTuner && InternalPlayer != null) { OpenReceiverPlayer(caller); return; }
        if (playerView != null) { playerView.Close(); return; }
        ShowPlayer(caller);
    }

    private void ShowTrayPlayer()
    {
        if (playerView == null)
        {
            ShowPlayer(Visible && WindowState != FormWindowState.Minimized ? ActiveForm ?? this : null);
            return;
        }
        if (!Visible || WindowState == FormWindowState.Minimized) playerView.Owner = null;
        if (playerView.WindowState == FormWindowState.Minimized) playerView.WindowState = FormWindowState.Normal;
        playerView.Show();
        playerView.Activate();
    }

    private void ShowPlayer(Form? caller)
    {
        playerView = new PlayerWindow(this);
        if (!restoreLastResults) playerView.Opacity = 0;
        playerView.FormClosed += (_, _) => playerView = null;
        if (caller == null)
        {
            // An owned window disappears with its minimised owner.
            playerView.StartPosition = FormStartPosition.CenterScreen;
            playerView.Show();
        }
        else playerView.Show(caller);
    }

    private void GlobalTransport(int id)
    {
        int action = playerKeys.Action(id, preferences.PlayerHotkeys);
        if (action < 0) return;
        if (ActiveForm is PreferencesDialog dialog)
        {
            // Windows delivers a registered combination as WM_HOTKEY instead of a normal key press.
            dialog.CaptureShortcut(PlayerKeys.Read(preferences.PlayerHotkeys, action));
            return;
        }
        switch (action)
        {
            case 0: Transport(0); break;
            case 1: Transport(-1); break;
            case 2: Transport(1); break;
            case 3: ReceiverShortcut(this, Keys.Control | Keys.Down); break;
            case 4: ReceiverShortcut(this, Keys.Control | Keys.Up); break;
            case 5:
                if (!Visible || WindowState == FormWindowState.Minimized) RestoreFromTray();
                TogglePlayer(ActiveForm ?? this);
                break;
            case 6: ToggleMainWindow(GetForegroundWindow()); break;
        }
    }

    private sealed class SpectrumView : Control
    {
        internal byte[] Levels = [];
        internal SpectrumView()
        {
            DoubleBuffered = true;
            TabStop = false;
            AccessibleRole = AccessibleRole.None;
            Dock = DockStyle.Fill;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Color.FromArgb(13, 30, 55));
            if (Levels.Length == 0 || Height < 1 || Width < 1) return;
            using var brush = new System.Drawing.Drawing2D.LinearGradientBrush(ClientRectangle,
                Color.FromArgb(116, 244, 207), Color.FromArgb(60, 148, 240), 90f);
            float step = (float)Width / Levels.Length;
            for (int i = 0; i < Levels.Length; i++)
            {
                float height = Levels[i] * (Height - 4) / 100f;
                if (height > 0) e.Graphics.FillRectangle(brush, i * step + 2, Height - height, Math.Max(1, step - 4), height);
            }
        }
    }

    private sealed class PlayerWindow : AppearanceForm
    {
        private readonly MainForm main;
        internal MainForm PlayerOwner => main;
        private readonly TextBox title = new() { AccessibleName = "Playback status", ReadOnly = true, Multiline = true, Dock = DockStyle.Fill };
        private readonly Button toggle, previous, next, record, schedule, stop, tune;
        private readonly CheckBox advance = new() { Text = "&Auto-advance files", AutoSize = true };
        private readonly TrackBar volume = new() { AccessibleName = "Playback volume", Maximum = 100, TickStyle = TickStyle.None,
            SmallChange = 1, LargeChange = 5, Dock = DockStyle.Fill };
        private readonly TrackBar position = new() { AccessibleName = "Playback position in seconds", TickStyle = TickStyle.None, Dock = DockStyle.Fill };
        private readonly Label level = new() { AutoSize = true, Anchor = AnchorStyles.Left };
        private readonly Label time = new() { AutoSize = true, Anchor = AnchorStyles.Left };
        private bool updating;
        private readonly System.Windows.Forms.Timer timer = new() { Interval = 500 };

        internal PlayerWindow(MainForm main)
        {
            this.main = main;
            Text = "Now Playing";
            ClientSize = new(540, 390);
            MinimumSize = new(460, 390);
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            var layout = new TableLayoutPanel { ColumnCount = 1, RowCount = 6, Dock = DockStyle.Fill, Padding = new(10) };
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 96));
            for (int i = 1; i < 4; i++) layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.Controls.Add(new Label { Text = "Stat&us:", AutoSize = true });
            layout.Controls.Add(title);
            var spectrum = new SpectrumView();
            layout.Controls.Add(spectrum);
            var animation = new System.Windows.Forms.Timer { Interval = 50 };
            animation.Tick += (_, _) =>
            {
                if (!Visible || WindowState == FormWindowState.Minimized) return;
                spectrum.Levels = main.InternalPlayer?.Spectrum() ?? [];
                spectrum.Invalidate();
            };
            Disposed += (_, _) => animation.Dispose();
            float spectrumHeight = layout.RowStyles[2].Height;
            void UpdateSpectrum()
            {
                bool active = Visible && WindowState != FormWindowState.Minimized && main.InternalPlayer?.IsPlaying == true;
                animation.Enabled = active;
                if (spectrum.Visible == active) return;
                spectrum.Visible = active;
                layout.RowStyles[2].Height = active ? spectrumHeight : 0;
            }
            Shown += (_, _) => { spectrumHeight = layout.RowStyles[2].Height; UpdateSpectrum(); };
            timer.Tick += (_, _) => UpdateSpectrum();
            var transport = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
            var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
            Button Add(FlowLayoutPanel bar, string text, Action action, string? shortcut = null)
            {
                Button button = shortcut == null ? new Button() : new ShortcutButton { ShortcutText = shortcut };
                button.Text = text;
                button.AutoSize = true;
                button.Click += (_, _) => { action(); if (!IsDisposed) RefreshPlayer(); };
                bar.Controls.Add(button);
                return button;
            }
            previous = Add(transport, "Pre&vious", () => main.Transport(-1));
            toggle = Add(transport, "&Play", () => main.Transport(0));
            next = Add(transport, "&Next", () => main.Transport(1));
            stop = Add(transport, "&Stop", () => main.ReceiverControl(true));
            record = Add(actions, "&Record", () => main.ReceiverControl(false));
            schedule = Add(actions, "Schedule recording...", Schedule, "Ctrl+H");
            tune = Add(actions, "&Tune...", Tune, "Ctrl+T");
            advance.Checked = main.preferences.AutoAdvance;
            advance.CheckedChanged += (_, _) =>
            {
                main.preferences = main.preferences with { AutoAdvance = advance.Checked };
                if (main.restoreLastResults) _ = main.receiverVolumeSave.ScheduleAsync();
            };
            actions.Controls.Add(advance);
            var close = new ShortcutButton { Text = "Close", ShortcutText = "Esc", AutoSize = true };
            close.Click += (_, _) => Close();
            actions.Controls.Add(close);
            CancelButton = close;
            var sliders = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, ColumnCount = 2 };
            sliders.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            sliders.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            sliders.Controls.Add(time, 0, 0);
            sliders.Controls.Add(position, 1, 0);
            sliders.Controls.Add(level, 0, 1);
            sliders.Controls.Add(volume, 1, 1);
            layout.Controls.Add(sliders);
            volume.ValueChanged += (_, _) => { if (!updating) main.SetPlaybackVolume(volume.Value); };
            position.ValueChanged += (_, _) => { if (!updating) main.Seek(position.Value); };
            layout.Controls.Add(transport);
            layout.Controls.Add(actions);
            Controls.Add(layout);
            timer.Tick += (_, _) => RefreshPlayer();
            Disposed += (_, _) => timer.Dispose();
            timer.Start();
            RefreshPlayer();
        }

        internal void Tune()
        {
            if (main.openTuner is { Visible: true } tuner)
            {
                if (Owner == tuner) Close();
                tuner.Activate();
                return;
            }
            if (main.playingReceiver is { } receiver && main.CanTuneReceiver(receiver))
                _ = main.TuneFmReceiverAsync(this, receiver, message => main.SetStatus(message));
        }

        private void Schedule()
        {
            if (main.InternalPlayer is not { IsPlaying: true } player) return;
            using var form = new Form { Text = "Schedule recording", StartPosition = FormStartPosition.CenterParent,
                FormBorderStyle = FormBorderStyle.FixedDialog, MinimizeBox = false, MaximizeBox = false,
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ShowInTaskbar = false };
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new(12), AutoSize = true, ColumnCount = 1 };
            form.Controls.Add(layout);
            var start = new TextBox { AccessibleName = "Start time, blank for now", Dock = DockStyle.Fill, Enabled = !player.Recording };
            var end = new TextBox { AccessibleName = "End time or duration in minutes", Dock = DockStyle.Fill, Text = "120" };
            layout.Controls.Add(new Label { Text = "&Start time (HH:mm), blank for now:", AutoSize = true });
            layout.Controls.Add(start);
            layout.Controls.Add(new Label { Text = "&End time (HH:mm) or duration in minutes:", AutoSize = true });
            layout.Controls.Add(end);
            var buttons = new FlowLayoutPanel { AutoSize = true };
            var ok = new ShortcutButton { Text = "Schedule", ShortcutText = "Enter", AutoSize = true };
            var cancel = new ShortcutButton { Text = "Cancel", ShortcutText = "Esc", DialogResult = DialogResult.Cancel, AutoSize = true };
            buttons.Controls.AddRange([ok, cancel]);
            layout.Controls.Add(buttons);
            form.AcceptButton = ok;
            form.CancelButton = cancel;
            form.HelpRequested += (_, e) =>
            {
                using var help = new TextDialog("Recording schedule", RecordingWindow.Help, main.OpenManual, isHelp: true);
                help.ShowDialog(form);
                e.Handled = true;
            };
            ok.Click += (_, _) =>
            {
                if (!RecordingWindow.TryCreate(start.Text, end.Text, DateTimeOffset.Now, out var plan))
                {
                    MessageBox.Show(form, RecordingWindow.Invalid, form.Text);
                    return;
                }
                if (main.InternalPlayer != player || !player.IsPlaying) main.SetStatus("Playback changed. Schedule cancelled.");
                else main.SetStatus(player.ScheduleRecording(plan, main.preferences.RecordingFolder,
                    main.preferences.RecordingFormat, main.preferences.SkipSilenceDb));
                main.RefreshRecording();
                form.Close();
            };
            form.ShowDialog(this);
        }

        internal void RefreshPlayer()
        {
            if (IsDisposed) return;
            var player = main.InternalPlayer;
            bool playing = player?.IsPlaying == true;
            string text = main.PlayerStatus;
            if (player?.RecordingStatus is { Length: > 0 } status) text += Environment.NewLine + status;
            if (title.Text != text) title.Text = text;
            previous.Enabled = main.playback.Move(-1) != null;
            next.Enabled = main.playback.Move(1) != null;
            toggle.Text = playing ? "&Pause" : "&Play";
            schedule.Enabled = stop.Enabled = record.Enabled = playing;
            tune.Visible = playing && main.playingReceiver is { } receiver && main.CanTuneReceiver(receiver);
            tune.Enabled = main.fmdxTune == null || main.openTuner is { Visible: true };
            advance.Visible = main.CanSeek;
            record.Text = player?.Recording == true ? "Stop &recording" : player?.Scheduled == true ? "Cancel scheduled &recording" : "&Record";
            updating = true;
            volume.Value = main.preferences.ReceiverVolume;
            level.Text = $"Volume {volume.Value}%";
            time.Visible = main.CanSeek;
            time.Text = main.PlayheadText;
            position.Visible = main.CanSeek;
            position.Enabled = player?.Recording != true;
            if (main.CanSeek)
            {
                position.Maximum = main.SeekRange - 1;
                string description = ContextGuide.PlaybackPosition(main.preferences.SkipBack, main.preferences.SkipForward);
                if (position.AccessibleDescription != description) position.AccessibleDescription = description;
                position.Value = Math.Min(position.Maximum, main.Playhead);
            }
            updating = false;
        }

        internal string HelpFor(Control? focused)
        {
            var player = main.InternalPlayer;
            if (focused == title) return ContextGuide.PlaybackStatus;
            if (focused == position) return ContextGuide.PlaybackPosition(main.preferences.SkipBack, main.preferences.SkipForward);
            if (focused == volume) return ContextGuide.PlaybackVolume;
            if (focused == previous) return ContextGuide.PreviousItem;
            if (focused == toggle) return ContextGuide.PlayPause(player?.IsPlaying == true);
            if (focused == next) return ContextGuide.NextItem;
            if (focused == stop) return ContextGuide.StopPlayback;
            if (focused == record) return ContextGuide.Record(player?.Recording == true, player?.Scheduled == true);
            if (focused == schedule) return ContextGuide.Schedule(player?.Recording == true);
            if (focused == tune) return ContextGuide.TunePlaying;
            if (focused == advance) return ContextGuide.AdvanceFiles;
            if (focused == CancelButton) return ContextGuide.ClosePlayer;
            return ContextGuide.NowPlaying;
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData is Keys.Escape or (Keys.Control | Keys.P)) { Close(); return true; }
            if (keyData == (Keys.Control | Keys.T) && tune.Visible && tune.Enabled) { Tune(); return true; }
            if (keyData == (Keys.Control | Keys.H) && schedule.Enabled) { schedule.PerformClick(); return true; }
            if (keyData == (Keys.Alt | Keys.U)) { title.Focus(); title.SelectAll(); return true; }
            if (keyData == Keys.OemPeriod) keyData = Keys.Control | Keys.OemPeriod;
            if (volume.Focused && keyData is Keys.Up or Keys.Down)
            {
                volume.Value = Math.Clamp(volume.Value + (keyData == Keys.Up ? 1 : -1), 0, 100);
                return true;
            }
            if (main.CanSeek && !volume.Focused)
            {
                int? target = keyData switch
                {
                    Keys.Left => main.Playhead - main.preferences.SkipBack,
                    Keys.Right => main.Playhead + main.preferences.SkipForward,
                    Keys.Up when position.Focused => main.Playhead + 1,
                    Keys.Down when position.Focused => main.Playhead - 1,
                    Keys.PageUp => main.Playhead + 60,
                    Keys.PageDown => main.Playhead - 60,
                    Keys.Home => 0,
                    Keys.End => main.SeekRange - 1,
                    _ => null
                };
                if (target != null) { main.Seek(target.Value); return true; }
            }
            if (keyData == Keys.F1)
            {
                using var help = new TextDialog("Now Playing help", HelpFor(ActiveControl), main.OpenManual, isHelp: true);
                help.ShowDialog(this);
                return true;
            }
            return ReceiverShortcut(this, keyData) || base.ProcessCmdKey(ref msg, keyData);
        }
    }
}
