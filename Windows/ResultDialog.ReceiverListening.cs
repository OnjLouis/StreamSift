namespace StreamSift;

internal sealed partial class ResultDialog
{
    private const string BandwidthHelp = "Changes bandwidth immediately to reduce nearby interference.";

    internal static ResultDialog KiwiBandwidth(KiwiAudio receiver, Action openManual, CancellationToken lifetime)
    {
        var current = receiver.Passband;
        int limit = receiver.CutoffLimitHz;
        var presets = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "Bandwidth preset" };
        presets.Items.AddRange(receiver.AmPresets());
        presets.SelectedIndex = -1;
        var low = new SelectOnEntrySpinBox { Minimum = -limit, Maximum = limit, Value = current.LowHz, AccessibleName = "Lower cutoff in hertz" };
        var high = new SelectOnEntrySpinBox { Minimum = -limit, Maximum = limit, Value = current.HighHz, AccessibleName = "Upper cutoff in hertz" };
        var apply = new ShortcutButton { Text = "&Apply Bandwidth", ShortcutText = "Enter", AutoSize = true };
        var feedback = new TextBox { AccessibleName = "Listening options status", ReadOnly = true };
        var dialog = new ResultDialog("Receiver listening options", "Close", openManual,
            ("&Preset:", presets, "Select a preset or edit the cutoffs independently. Apply Bandwidth sends both cutoffs."),
            ("&Lower cutoff (Hz):", low, KiwiPassband.RangeHelp(limit)),
            ("&Upper cutoff (Hz):", high, KiwiPassband.RangeHelp(limit)),
            ("", apply, "Enter. Send both filter cutoffs without restarting playback."),
            ("&Status:", feedback, "Alt+S. Reports whether StreamSift sent the change."));
        dialog.primary.Visible = false;
        ((Button)dialog.CancelButton!).Text = "Close";
        dialog.AcceptButton = apply;
        bool loading = false;
        void ShowBand(KiwiPassband passband)
        {
            loading = true;
            low.Value = passband.LowHz;
            high.Value = passband.HighHz;
            loading = false;
        }
        presets.SelectionChangeCommitted += (_, _) =>
        {
            if (presets.SelectedIndex >= 0) ShowBand(KiwiPassband.Preset(presets.SelectedIndex) ?? receiver.DefaultPassband);
        };
        low.ValueChanged += (_, _) => { if (!loading) presets.SelectedIndex = -1; };
        high.ValueChanged += (_, _) => { if (!loading) presets.SelectedIndex = -1; };
        apply.Click += async (_, _) =>
        {
            var passband = new KiwiPassband((int)low.Value, (int)high.Value);
            if (!passband.IsValid(limit)) { feedback.Text = KiwiPassband.RangeHelp(limit); return; }
            apply.Enabled = false;
            try
            {
                using var command = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
                command.CancelAfter(TimeSpan.FromSeconds(5));
                await receiver.SetPassbandAsync(presets.SelectedIndex == 0 ? null : passband, command.Token);
                if (!dialog.IsDisposed) feedback.Text = "Bandwidth change sent.";
            }
            catch (Exception error) when (error is InvalidDataException or IOException or OperationCanceledException or
                ObjectDisposedException or System.Net.WebSockets.WebSocketException)
            {
                if (!dialog.IsDisposed) feedback.Text = "The bandwidth change could not be sent.";
            }
            finally { if (!dialog.IsDisposed) apply.Enabled = true; }
        };
        return dialog;
    }

    private static void WireBandwidth(ResultDialog window, CheckBox filter, TextBox feedback,
        Func<bool> read, Func<bool, CancellationToken, Task> send, CancellationToken lifetime)
    {
        bool sending = false;
        filter.CheckedChanged += async (_, _) =>
        {
            if (sending) return;
            sending = true;
            try
            {
                // Use the latest switch position if it changes during a pending request.
                while (!window.IsDisposed && filter.Checked != read())
                {
                    using var command = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
                    command.CancelAfter(TimeSpan.FromSeconds(5));
                    await send(filter.Checked, command.Token);
                    if (!window.IsDisposed) feedback.Text = "Bandwidth change sent.";
                }
            }
            catch (Exception error) when (error is InvalidDataException or IOException or OperationCanceledException or ObjectDisposedException or
                System.Net.WebSockets.WebSocketException)
            {
                if (window.IsDisposed) return;
                filter.Checked = read();
                feedback.Text = "The bandwidth change could not be sent.";
            }
            finally { sending = false; }
        };
    }

    internal static bool ChangeBand(Form owner, OpenWebRxAudio receiver, Action manual, CancellationToken session)
    {
        var profiles = receiver.Controls.Profiles.ToArray();
        var profile = new ComboBox { AccessibleName = "Receiver profile", DropDownStyle = ComboBoxStyle.DropDownList };
        profile.Items.AddRange(profiles.Select(item => item.Name).ToArray());
        profile.SelectedIndex = Array.FindIndex(profiles, item => item.Id == receiver.Controls.ActiveProfile);
        var warning = new Label { AutoSize = true, MaximumSize = new(350, 0), Text = OpenWebRxSessionControls.ProfileWarning };
        using var dialog = new ResultDialog("Change band", "Change band", manual, 360,
            ("Receiver pro&file:", profile, "Choose a band, then press Enter. " + warning.Text),
            ("", warning, warning.Text));
        dialog.primary.Enabled = false;
        dialog.primary.DialogResult = DialogResult.None;
        profile.SelectedIndexChanged += (_, _) => dialog.primary.Enabled =
            profile.SelectedIndex >= 0 && profiles[profile.SelectedIndex].Id != receiver.Controls.ActiveProfile;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(session);
        dialog.FormClosing += (_, args) =>
        {
            if (!profile.Enabled && dialog.DialogResult != DialogResult.OK && args.CloseReason == CloseReason.UserClosing &&
                !session.IsCancellationRequested) args.Cancel = true;
        };
        dialog.FormClosed += (_, _) => lifetime.Cancel();
        dialog.primary.Click += async (_, _) =>
        {
            if (!profile.Enabled || profile.SelectedIndex < 0) return;
            dialog.primary.Enabled = profile.Enabled = false;
            try
            {
                await receiver.SelectProfileAsync(profiles[profile.SelectedIndex].Id, lifetime.Token);
                if (!lifetime.IsCancellationRequested) dialog.DialogResult = DialogResult.OK;
            }
            catch (Exception error) when (error is InvalidDataException or IOException or OperationCanceledException
                or ObjectDisposedException or System.Net.WebSockets.WebSocketException)
            {
                if (lifetime.IsCancellationRequested) return;
                dialog.primary.Enabled = profile.Enabled = true;
                MessageBox.Show(dialog, "The receiver did not confirm the profile change.", "Change band");
                profile.Focus();
            }
        };
        return dialog.ShowDialog(owner) == DialogResult.OK;
    }

    internal static ResultDialog ReceiverListening(OpenWebRxAudio receiver, Action openManual, CancellationToken lifetime)
    {
        var controls = receiver.Controls;
        var current = controls.Options;
        var decoders = controls.Decoders.Where(decoder => decoder.Supports(receiver.Mode)).ToArray();
        var filter = new CheckBox { Text = "&Narrow bandwidth", Checked = current.NarrowFilter, AutoSize = true };
        var squelch = new SelectOnEntrySpinBox
        {
            AccessibleName = "Squelch threshold in dBm", Minimum = ReceiverListeningOptions.OpenSquelch,
            Maximum = 0, Value = current.SquelchDbm, Increment = 5
        };
        var rows = new List<(string Label, Control Input, string Help)>
        {
            ("", filter, BandwidthHelp + " OpenWebRX keeps the full filter while a decoder is active."),
            ("S&quelch threshold:", squelch, "Set a threshold in dBm. Minus 150 keeps squelch open.")
        };
        var feedback = new TextBox { AccessibleName = "Listening options status", ReadOnly = true };
        var profiles = controls.Profiles.ToArray();
        if (profiles.Length > 1)
        {
            var profile = new ComboBox { AccessibleName = "Receiver profile", DropDownStyle = ComboBoxStyle.DropDownList };
            profile.Items.AddRange(profiles.Select(item => item.Name).ToArray());
            profile.SelectedIndex = Array.FindIndex(profiles, item => item.Id == controls.ActiveProfile);
            var change = new Button { Text = "Change &band...", AutoSize = true };
            rows.Add(("Receiver pro&file:", profile, "Choose a profile, then use Change band to switch."));
            rows.Add(("", change, OpenWebRxSessionControls.ProfileWarning));
            change.Click += async (_, _) =>
            {
                if (profile.SelectedIndex < 0 || change.FindForm() is not { } owner) return;
                var selected = profiles[profile.SelectedIndex];
                if (selected.Id == controls.ActiveProfile) { feedback.Text = "Already on this profile."; return; }
                if (MessageBox.Show(owner, $"Switch to {selected.Name}? {OpenWebRxSessionControls.ProfileWarning}",
                    "Change band", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2)
                    != DialogResult.Yes || lifetime.IsCancellationRequested) return;
                change.Enabled = false;
                try
                {
                    await receiver.SelectProfileAsync(selected.Id, lifetime);
                    if (!owner.IsDisposed) owner.Close();
                }
                catch (Exception error) when (error is InvalidDataException or IOException or OperationCanceledException
                    or ObjectDisposedException or System.Net.WebSockets.WebSocketException)
                {
                    if (!owner.IsDisposed) feedback.Text = "The receiver did not confirm the profile change.";
                }
                finally { if (!change.IsDisposed) change.Enabled = true; }
            };
        }
        if (decoders.Length == 0)
        {
            if (controls.Decoders.Count > 0)
                feedback.Text = "Choose USB or LSB in Tune to see available decoders.";
            rows.Add(("&Status:", feedback, "Alt+S. Reports whether the receiver accepted the listening options."));
            var basic = new ResultDialog("Receiver listening options", "Apply", openManual, 360, rows.ToArray());
            WireApply(basic, () => ((int)squelch.Value, current.Decoder, current.ToneHz));
            return basic;
        }

        var choice = new ComboBox { AccessibleName = "Decoder", DropDownStyle = ComboBoxStyle.DropDownList };
        choice.Items.AddRange(["Off", .. decoders.Select(item => item.Name)]);
        choice.SelectedIndex = Array.FindIndex(decoders, item => item.Key == current.Decoder) + 1;
        var tone = new SelectOnEntrySpinBox
        {
            AccessibleName = "Decoder audio frequency in Hertz", Minimum = ReceiverListeningOptions.MinimumToneHz,
            Maximum = ReceiverListeningOptions.MaximumToneHz, Value = current.ToneHz, Increment = 50
        };
        var decoded = new TextBox
        {
            AccessibleName = "Decoded text", Multiline = true, ReadOnly = true, Height = 112, ScrollBars = ScrollBars.Vertical
        };
        var pause = new CheckBox { Text = "&Pause updates", AutoSize = true };
        var latest = new Button { Text = "&Read latest", AutoSize = true };
        var copy = new Button { Text = "&Copy decoded text", AutoSize = true };
        rows.Add(("D&ecoder:", choice, "Choose a decoder advertised by this receiver. Apply starts or stops decoding."));
        rows.Add(("Decoder &tone (Hz):", tone, "Match the tone the decoder should follow inside the audio passband."));
        rows.Add(("&Decoded text:", decoded, "Review decoded text with arrow keys. Incoming text does not move the cursor while you read."));
        rows.Add(("", latest, "Fetch the latest text and move to the newest line."));
        rows.Add(("", pause, "Freeze the displayed text while listening continues."));
        rows.Add(("", copy, "Copy the currently displayed text."));
        rows.Add(("&Status:", feedback, "Alt+S. Reports the latest listening option or decoder result."));

        var dialog = new ResultDialog("Receiver listening options", "Apply", openManual, 360, rows.ToArray());
        WireApply(dialog, () => ((int)squelch.Value,
            choice.SelectedIndex > 0 ? decoders[choice.SelectedIndex - 1].Key : null, (int)tone.Value));
        int revision = -1;
        void Refresh(bool force = false)
        {
            if (!force && (pause.Checked || decoded.ContainsFocus)) return;
            var snapshot = controls.ReadTranscript(force ? -1 : revision);
            revision = snapshot.Revision;
            if (snapshot.Text is { } text)
            {
                text = text.Replace("\n", Environment.NewLine, StringComparison.Ordinal);
                if (decoded.Text != text) decoded.Text = text;
                copy.Enabled = text.Length != 0;
            }
            if (snapshot.Error is { } error && !feedback.ContainsFocus && feedback.Text != error)
                feedback.Text = error;
        }
        latest.Click += (_, _) =>
        {
            Refresh(force: true);
            if (decoded.TextLength == 0) { feedback.Text = "No decoded text yet."; return; }
            string text = decoded.Text.TrimEnd('\r', '\n');
            decoded.Select(text.LastIndexOf('\n') + 1, 0);
            decoded.ScrollToCaret();
            decoded.Focus();
        };
        copy.Click += (_, _) =>
        {
            try { Clipboard.SetText(decoded.Text); feedback.Text = "Decoded text copied."; }
            catch (System.Runtime.InteropServices.ExternalException) { feedback.Text = "Could not copy decoded text."; }
        };
        var timer = new System.Windows.Forms.Timer { Interval = 1000 };
        timer.Tick += (_, _) => Refresh();
        dialog.Shown += (_, _) => { Refresh(); timer.Start(); };
        dialog.Disposed += (_, _) => timer.Dispose();
        return dialog;

        void WireApply(ResultDialog window, Func<(int Squelch, string? Decoder, int Tone)> read)
        {
            WireBandwidth(window, filter, feedback, () => controls.Options.NarrowFilter, receiver.SetBandwidthAsync, lifetime);
            ((Button)window.CancelButton!).Text = "Close";
            window.primary.DialogResult = DialogResult.None;
            window.primary.Click += async (_, _) =>
            {
                window.primary.Enabled = false;
                using var command = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
                command.CancelAfter(TimeSpan.FromSeconds(5));
                string result;
                try
                {
                    var settings = read();
                    await receiver.ConfigureListeningAsync(settings.Squelch, settings.Decoder, settings.Tone, command.Token);
                    result = "Listening options sent.";
                }
                catch (InvalidDataException error) { result = error.Message; }
                catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException or
                    System.Net.WebSockets.WebSocketException)
                { result = "The listening options could not be sent."; }
                if (!window.IsDisposed)
                {
                    feedback.Text = result;
                    window.primary.Enabled = true;
                }
            };
        }
    }
}
