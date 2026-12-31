namespace StreamSift;

internal sealed partial class MainWindow
{
    internal static readonly (string Name, string Label)[] GlobalCommands =
    [
        ("play-pause", "Play or pause"), ("previous-audio", "Previous"), ("next-audio", "Next"),
        ("volume-down", "Volume down"), ("volume-up", "Volume up"), ("now-playing", "Now Playing"),
        ("show-hide", "Show or hide StreamSift")
    ];
    private Gtk.Window? playerWindow;
    private Action? updatePlayer;
    private void UpdatePlayerView()
    {
        bool available = CanShowNowPlaying && (fmRelay == null || InternalPlayer != null);
        if (!available && HasFocus(nowPlaying)) status.GrabFocus();
        nowPlaying.Visible = available;
        Enable("previous-audio", playback.Move(-1) != null);
        Enable("next-audio", playback.Move(1) != null);
        updatePlayer?.Invoke();
    }

    private void RunTransport(string name)
    {
        switch (name)
        {
            case "play-pause": Transport(0); break;
            case "previous-audio": Transport(-1); break;
            case "next-audio": Transport(1); break;
            case "volume-down": ReceiverKey(Gdk.Constants.KEY_Down, Gdk.ModifierType.ControlMask); break;
            case "volume-up": ReceiverKey(Gdk.Constants.KEY_Up, Gdk.ModifierType.ControlMask); break;
            case "now-playing": TogglePlayer(); break;
            case "show-hide":
                if (!Window.IsActive || !Window.Visible) Window.Present();
                else if (preferences.CloseToTray && trayIcon?.IsAvailable == true)
                {
                    RememberLastResults();
                    Window.SetVisible(false);
                }
                else Window.Minimize();
                break;
        }
    }

    private ModalDialog<bool>? receiverBrowser, receiverTuner;

    private void OpenReceiverPlayer()
    {
        if (playerWindow != null && receiverTuner?.Window.GetTransientFor() == playerWindow)
        {
            receiverTuner.Finish(false);
            playerWindow.Present();
            return;
        }
        if (playerWindow == null) TogglePlayer();
        else
        {
            playerWindow.SetTransientFor(receiverTuner?.Window ?? receiverBrowser?.Window ?? Window);
            playerWindow.SetModal(true);
            playerWindow.Present();
        }
    }

    private void TogglePlayer()
    {
        if (playerWindow != null) { playerWindow.Close(); return; }
        var panel = playerWindow = Gtk.Window.New();
        panel.SetTitle("Now Playing");
        panel.SetTransientFor(receiverTuner?.Window ?? receiverBrowser?.Window ?? Window);
        panel.SetModal(receiverTuner != null || receiverBrowser != null);
        panel.SetDefaultSize(460, 190);
        var content = Gtk.Box.New(Gtk.Orientation.Vertical, 12);
        content.MarginStart = content.MarginEnd = content.MarginTop = content.MarginBottom = 16;
        var title = Gtk.Label.New(PlayerStatus);
        title.Selectable = title.Wrap = true;
        title.MaxWidthChars = 58;
        content.Append(title);
        var spectrum = Gtk.DrawingArea.New();
        spectrum.SetContentHeight(90);
        spectrum.Focusable = false;
        spectrum.CanTarget = false;
        byte[] levels = [];
        spectrum.SetDrawFunc((_, context, width, height) =>
        {
            context.SetSourceRgb(0.05, 0.12, 0.22);
            context.Paint();
            if (levels.Length == 0) return;
            double step = (double)width / levels.Length;
            for (int i = 0; i < levels.Length; i++)
            {
                double level = levels[i] / 100.0;
                double size = level * (height - 4);
                context.SetSourceRgb(0.23, 0.58 + 0.38 * level, 0.94 - 0.12 * level);
                context.Rectangle(i * step + 2, height - size, Math.Max(1, step - 4), size);
                context.Fill();
            }
        });
        content.Append(spectrum);
        bool updating = false;
        var position = Gtk.Scale.NewWithRange(Gtk.Orientation.Horizontal, 0, 1, 1);
        var time = ModalDialog<bool>.Caption("Playback position", position);
        position.SetDrawValue(false);
        position.OnValueChanged += (_, _) => { if (!updating) Seek((int)Math.Round(position.GetValue())); };
        content.Append(time);
        content.Append(position);
        var volume = Gtk.Scale.NewWithRange(Gtk.Orientation.Horizontal, 0, 100, 1);
        volume.SetDrawValue(true);
        volume.SetDigits(0);
        volume.OnValueChanged += (_, _) => { if (!updating) SetPlaybackVolume((int)Math.Round(volume.GetValue())); };
        content.Append(ModalDialog<bool>.Caption("Playback volume", volume));
        content.Append(volume);
        var transport = Gtk.Box.New(Gtk.Orientation.Horizontal, 6);
        var actions = Gtk.Box.New(Gtk.Orientation.Horizontal, 6);
        Gtk.Button Add(Gtk.Box bar, string text, Action run)
        {
            var button = Gtk.Button.NewWithMnemonic(text);
            button.OnClicked += (_, _) => { run(); UpdatePlayerView(); };
            bar.Append(button);
            return button;
        }
        var prev = Add(transport, "Pre_vious", () => Transport(-1));
        var toggle = Add(transport, "_Play", () => Transport(0));
        var next = Add(transport, "_Next", () => Transport(1));
        var stop = Add(transport, "_Stop", StopFM);
        var record = Add(actions, "_Record", () => { if (InternalPlayer is { IsPlaying: true } direct) SetStatus(direct.ToggleRecording(preferences.RecordingFolder, preferences.RecordingFormat, preferences.SkipSilenceDb)); });
        async Task Schedule()
        {
            if (InternalPlayer is not { IsPlaying: true } player) return;
            var dialog = new ModalDialog<RecordingWindow?>(panel, "Schedule recording");
            var start = Gtk.Entry.New();
            var end = Gtk.Entry.New();
            start.Sensitive = !player.Recording;
            start.ActivatesDefault = end.ActivatesDefault = true;
            end.SetText("120");
            dialog.HelpText = RecordingWindow.Help;
            dialog.Content.Append(ModalDialog<bool>.Caption("_Start time (HH:mm), blank for now:", start));
            dialog.Content.Append(start);
            dialog.Content.Append(ModalDialog<bool>.Caption("_End time (HH:mm) or duration in minutes:", end));
            dialog.Content.Append(end);
            var error = Gtk.Label.New(RecordingWindow.Invalid);
            error.Wrap = true;
            error.Visible = false;
            dialog.Content.Append(error);
            dialog.AddButton("Sc_hedule", () =>
            {
                if (RecordingWindow.TryCreate(start.GetText(), end.GetText(), DateTimeOffset.Now, out var plan))
                    dialog.Finish(plan);
                else
                {
                    error.Visible = true;
                    end.GrabFocus();
                }
            }, isDefault: true);
            dialog.AddButton("_Cancel", () => dialog.Finish(null));
            if (await dialog.ShowAsync(start.Sensitive ? start : end) is not { } selected) return;
            SetStatus(InternalPlayer == player && player.IsPlaying
                ? player.ScheduleRecording(selected, preferences.RecordingFolder, preferences.RecordingFormat, preferences.SkipSilenceDb)
                : "Playback changed. Schedule cancelled.");
            UpdatePlayerView();
        }
        void OpenSchedule() => _ = dialogOpen ? Schedule() : Modal(Schedule);
        var schedule = Add(actions, "Schedule recording…", OpenSchedule);
        void Tune()
        {
            if (receiverTuner != null)
            {
                panel.Close();
                receiverTuner.Window.Present();
                return;
            }
            if (playingFM is not { } receiver || !CanTuneFM(receiver)) return;
            if (receiverBrowser != null)
            {
                panel.Close();
                _ = TuneFMAsync(receiverBrowser.Window, receiver);
            }
            else _ = Modal(() => TuneFMAsync(panel, receiver));
        }
        var tune = Add(actions, "_Tune…", Tune);
        var advance = Gtk.CheckButton.NewWithMnemonic("_Auto-advance files");
        advance.Active = preferences.AutoAdvance;
        advance.OnToggled += (_, _) =>
        {
            preferences = preferences with { AutoAdvance = advance.Active };
            _ = receiverVolumeSave.ScheduleAsync();
        };
        actions.Append(advance);
        var close = Add(actions, "Close", panel.Close);
        string FocusedHelp()
        {
            var player = InternalPlayer;
            for (var focus = panel.GetFocus(); focus != null; focus = focus.GetParent())
            {
                if (focus == title) return ContextGuide.PlaybackStatus;
                if (focus == position) return ContextGuide.PlaybackPosition(preferences.SkipBack, preferences.SkipForward);
                if (focus == volume) return ContextGuide.PlaybackVolume;
                if (focus == prev) return ContextGuide.PreviousItem;
                if (focus == toggle) return ContextGuide.PlayPause(player?.IsPlaying == true);
                if (focus == next) return ContextGuide.NextItem;
                if (focus == stop) return ContextGuide.StopPlayback;
                if (focus == record) return ContextGuide.Record(player?.Recording == true, player?.Scheduled == true);
                if (focus == schedule) return ContextGuide.Schedule(player?.Recording == true);
                if (focus == tune) return ContextGuide.TunePlaying;
                if (focus == advance) return ContextGuide.AdvanceFiles;
                if (focus == close) return ContextGuide.ClosePlayer;
            }
            return ContextGuide.NowPlaying;
        }
        content.Append(transport);
        content.Append(actions);
        panel.SetChild(content);
        AddKeys(panel, (key, modifiers) =>
        {
            if (modifiers == 0 && key == Gdk.Constants.KEY_F1)
            {
                _ = Dialogs.TextAsync(panel, "Now Playing help", FocusedHelp(), manual: OpenManual, isHelp: true);
                return true;
            }
            if (modifiers == Gdk.ModifierType.ControlMask && key == Gdk.Constants.KEY_h && schedule.Sensitive)
            {
                OpenSchedule();
                return true;
            }
            if (modifiers == Gdk.ModifierType.ControlMask && key == Gdk.Constants.KEY_t && tune.Visible)
            {
                Tune();
                return true;
            }
            if (modifiers == Gdk.ModifierType.AltMask && key == Gdk.Constants.KEY_u)
            {
                title.GrabFocus();
                title.SelectRegion(0, -1);
                return true;
            }
            if (key == Gdk.Constants.KEY_Escape) { panel.Close(); return true; }
            if (modifiers == 0 && key == Gdk.Constants.KEY_period)
                return ReceiverKey(key, Gdk.ModifierType.ControlMask);
            if (modifiers == 0 && CanSeek && panel.GetFocus() != volume)
            {
                int? target = key switch
                {
                    Gdk.Constants.KEY_Left => Playhead - preferences.SkipBack,
                    Gdk.Constants.KEY_Right => Playhead + preferences.SkipForward,
                    Gdk.Constants.KEY_Up when panel.GetFocus() == position => Playhead + 1,
                    Gdk.Constants.KEY_Down when panel.GetFocus() == position => Playhead - 1,
                    Gdk.Constants.KEY_Page_Up => Playhead + 60,
                    Gdk.Constants.KEY_Page_Down => Playhead - 60,
                    Gdk.Constants.KEY_Home => 0,
                    Gdk.Constants.KEY_End => playback.Duration,
                    _ => null
                };
                if (target != null) { Seek(target.Value); return true; }
            }
            return ReceiverKey(key, modifiers);
        });
        updatePlayer = () =>
        {
            bool playing = InternalPlayer?.IsPlaying == true;
            var status = PlayerStatus;
            if (InternalPlayer?.RecordingStatus is { Length: > 0 } info) status += "\n" + info;
            if (title.GetText() != status) title.SetLabel(status);
            updating = true;
            volume.SetValue(preferences.ReceiverVolume);
            time.Visible = CanSeek;
            time.SetLabel("Playback position " + PlayheadText);
            position.Visible = CanSeek && playback.Duration != null;
            position.Sensitive = InternalPlayer?.Recording != true;
            if (playback.Duration is int duration)
            {
                position.SetRange(0, Math.Max(1, duration - 1));
                position.SetValue(Playhead);
            }
            updating = false;
            toggle.SetLabel(playing ? "_Pause" : "_Play");
            record.SetLabel(InternalPlayer?.Recording == true ? "Stop _recording" :
                InternalPlayer?.Scheduled == true ? "Cancel scheduled _recording" : "_Record");
            schedule.Sensitive = record.Sensitive = stop.Sensitive = playing;
            tune.Visible = playing && playingFM != null && CanTuneFM(playingFM);
            advance.Visible = CanSeek;
            prev.Sensitive = playback.Move(-1) != null;
            next.Sensitive = playback.Move(1) != null;
        };
        panel.OnCloseRequest += (_, _) => { playerWindow = null; updatePlayer = null; return false; };
        panel.Present();
        _ = RefreshAsync();
        async Task RefreshAsync()
        {
            while (playerWindow == panel && !closing)
            {
                UpdatePlayerView();
                spectrum.Visible = InternalPlayer?.IsPlaying == true && Gtk.Settings.GetDefault()?.GtkEnableAnimations != false;
                for (int i = 0; i < 15 && playerWindow == panel && !closing; i++)
                {
                    if (spectrum.Visible && panel.GetMapped())
                    {
                        levels = InternalPlayer?.Spectrum() ?? [];
                        spectrum.QueueDraw();
                    }
                    await Task.Delay(50);
                }
            }
        }
    }
}
