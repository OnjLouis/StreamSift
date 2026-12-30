using Gtk;

namespace StreamSift;

internal sealed partial class MainWindow
{
    private async Task ReceiverListeningAsync(Gtk.Window owner, FmdxReceiver receiver, IReceiverPlayback relay,
        ISessionReceiverTuning session)
    {
        using var lifetime = new CancellationTokenSource();
        var dialog = new ModalDialog<bool>(owner, "Listening Options", 510);
        var status = Gtk.Entry.New();
        status.Editable = false;
        Accessibility.SetLabel(status, "Listening status");
        status.SetTooltipText("Alt+S. Read the latest signal level and receiver messages.");
        void Report(string message, bool announce = true)
        {
            if (lifetime.IsCancellationRequested) return;
            status.SetText(message);
            try { if (announce) status.Announce(message, Gtk.AccessibleAnnouncementPriority.Medium); }
            catch (EntryPointNotFoundException) { }
        }

        bool IsCurrent() => fmRelay == relay && CanTuneFM(receiver) && ReferenceEquals(relay.PlayingSession, session);
        void ReadSignal(bool speak)
        {
            Report(IsCurrent() && session.SignalDbm is int dbm
                ? $"Signal level {(dbm < 0 ? "minus " : "")}{Math.Abs(dbm)} dBm."
                : "Signal level unavailable.", speak);
        }

        var signal = Gtk.Button.NewWithMnemonic("Read Si_gnal Level");
        signal.SetTooltipText("Read the latest signal strength.");
        signal.OnClicked += (_, _) => ReadSignal(true);
        dialog.Content.Append(signal);
        var narrow = Gtk.CheckButton.NewWithMnemonic("_Narrow bandwidth");
        Accessibility.SetLabel(narrow, "Narrow bandwidth");
        narrow.SetTooltipText("Changes bandwidth immediately. OpenWebRX keeps the full filter while a decoder is active.");
        if (session is KiwiAudio kiwiSession)
        {
            int limit = kiwiSession.CutoffLimitHz;
            var initial = kiwiSession.Passband;
            var presets = Gtk.DropDown.NewFromStrings(kiwiSession.AmPresets().Prepend("Custom").ToArray());
            var low = Gtk.SpinButton.NewWithRange(-limit, limit, 1);
            var high = Gtk.SpinButton.NewWithRange(-limit, limit, 1);
            low.Value = initial.LowHz;
            high.Value = initial.HighHz;
            dialog.Content.Append(ModalDialog<bool>.Caption("_Bandwidth preset:", presets));
            dialog.Content.Append(presets);
            dialog.Content.Append(ModalDialog<bool>.Caption("_Lower cutoff (Hz):", low));
            dialog.Content.Append(low);
            dialog.Content.Append(ModalDialog<bool>.Caption("_Upper cutoff (Hz):", high));
            dialog.Content.Append(high);
            bool loading = false;
            presets.OnNotify += (_, args) =>
            {
                if (args.Pspec.GetName() != "selected" || presets.Selected == 0) return;
                var band = KiwiPassband.Preset((int)presets.Selected - 1) ?? kiwiSession.DefaultPassband;
                loading = true;
                low.Value = band.LowHz;
                high.Value = band.HighHz;
                loading = false;
            };
            low.OnValueChanged += (_, _) => { if (!loading) presets.Selected = 0; };
            high.OnValueChanged += (_, _) => { if (!loading) presets.Selected = 0; };
            var apply = Gtk.Button.NewWithMnemonic("_Apply Bandwidth");
            presets.SetTooltipText("Fill both cutoffs. Choose Apply Bandwidth to send them.");
            low.SetTooltipText("Enter the lower offset in hertz from the tuned frequency.");
            high.SetTooltipText("Enter the upper offset in hertz from the tuned frequency.");
            apply.SetTooltipText("Send both filter cutoffs without restarting playback.");
            dialog.Content.Append(apply);
            apply.OnClicked += async (_, _) =>
            {
                if (!IsCurrent()) { Report("Play this receiver to change its bandwidth."); return; }
                var band = new KiwiPassband(low.GetValueAsInt(), high.GetValueAsInt());
                if (!band.IsValid(limit)) { Report(KiwiPassband.RangeHelp(limit)); return; }
                apply.Sensitive = false;
                try
                {
                    using var command = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                    command.CancelAfter(TimeSpan.FromSeconds(5));
                    await kiwiSession.SetPassbandAsync(presets.Selected == 1 ? null : band, command.Token);
                    Report("Bandwidth change sent.");
                }
                catch (InvalidDataException error) { Report(error.Message); }
                catch (Exception error) when (FmFailure(error) || error is ObjectDisposedException)
                {
                    Report("The bandwidth change could not be sent.");
                }
                finally { if (!lifetime.IsCancellationRequested) apply.Sensitive = true; }
            };
        }
        else dialog.Content.Append(narrow);
        bool IsNarrow() => session is KiwiAudio { NarrowBandwidth: true } ||
            session is OpenWebRxAudio { Controls.Options.NarrowFilter: true };
        narrow.Active = IsNarrow();

        bool changing = false;
        narrow.OnToggled += async (_, _) =>
        {
            if (changing) return;
            changing = true;
            try
            {
                while (!lifetime.IsCancellationRequested && narrow.Active != IsNarrow())
                {
                    if (!IsCurrent()) { Report("Play this receiver to change its bandwidth."); break; }
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                    limit.CancelAfter(TimeSpan.FromSeconds(5));
                    if (session is OpenWebRxAudio web) await web.SetBandwidthAsync(narrow.Active, limit.Token);
                    else if (session is KiwiAudio kiwi) await kiwi.SetBandwidthAsync(narrow.Active, limit.Token);
                    else break;
                }
            }
            catch (InvalidDataException error) { Report(error.Message); }
            catch (Exception error) when (FmFailure(error) || error is ObjectDisposedException)
            {
                Report("The bandwidth change could not be sent.");
            }
            finally
            {
                if (!lifetime.IsCancellationRequested) narrow.Active = IsNarrow();
                changing = false;
            }
        };

        Action? refreshTranscript = null;
        if (session is OpenWebRxAudio webReceiver)
        {
            var profiles = webReceiver.Controls.Profiles.ToArray();
            if (profiles.Length > 1)
            {
                var choice = Gtk.DropDown.NewFromStrings(profiles.Select(item => item.Name).ToArray());
                choice.Selected = (uint)Array.FindIndex(profiles, item => item.Id == webReceiver.Controls.ActiveProfile);
                dialog.Content.Append(ModalDialog<bool>.Caption("Receiver pro_file:", choice));
                dialog.Content.Append(choice);
                var change = Gtk.Button.NewWithMnemonic("Change _band...");
                change.SetTooltipText(OpenWebRxSessionControls.ProfileWarning);
                dialog.Content.Append(change);
                change.OnClicked += async (_, _) =>
                {
                    if (choice.Selected >= profiles.Length || !IsCurrent()) return;
                    var selected = profiles[choice.Selected];
                    if (selected.Id == webReceiver.Controls.ActiveProfile) { Report("Already on this profile."); return; }
                    var confirm = new ModalDialog<bool>(dialog.Window, "Change band", 450);
                    var label = Gtk.Label.New($"Switch to {selected.Name}? {OpenWebRxSessionControls.ProfileWarning}");
                    label.Wrap = true;
                    confirm.Content.Append(label);
                    var cancel = confirm.AddButton("_Cancel", () => confirm.Finish(false), isDefault: true);
                    confirm.AddButton("Change _band", () => confirm.Finish(true));
                    if (!await confirm.ShowAsync(cancel) || lifetime.IsCancellationRequested || !IsCurrent()) return;
                    change.Sensitive = false;
                    try
                    {
                        await webReceiver.SelectProfileAsync(selected.Id, lifetime.Token);
                        if (!lifetime.IsCancellationRequested) dialog.Finish(true);
                    }
                    catch (Exception error) when (FmFailure(error) || error is InvalidDataException or ObjectDisposedException)
                    {
                        Report("The receiver did not confirm the profile change.");
                        if (!lifetime.IsCancellationRequested) change.Sensitive = true;
                    }
                };
            }
            var options = webReceiver.Controls.Options;
            var decoders = webReceiver.Controls.Decoders.Where(decoder => decoder.Supports(webReceiver.Mode)).ToArray();
            var squelch = Gtk.SpinButton.NewWithRange(ReceiverListeningOptions.OpenSquelch, 0, 5);
            squelch.Value = options.SquelchDbm;
            dialog.Content.Append(ModalDialog<bool>.Caption("S_quelch threshold (dBm):", squelch));
            dialog.Content.Append(squelch);
            var tone = Gtk.SpinButton.NewWithRange(ReceiverListeningOptions.MinimumToneHz,
                ReceiverListeningOptions.MaximumToneHz, 25);
            tone.Value = options.ToneHz;
            var decoder = Gtk.DropDown.NewFromStrings(decoders.Select(value => value.Name).Prepend("Off").ToArray());
            decoder.Selected = (uint)(Array.FindIndex(decoders, value => value.Key == options.Decoder) + 1);
            if (decoders.Length != 0)
            {
                dialog.Content.Append(ModalDialog<bool>.Caption("_Decoder:", decoder));
                dialog.Content.Append(decoder);
                var toneCaption = ModalDialog<bool>.Caption("Decoder _tone (Hz):", tone);
                void ShowTone() => tone.Visible = toneCaption.Visible = decoder.Selected != 0;
                decoder.OnNotify += (_, args) => { if (args.Pspec.GetName() == "selected") ShowTone(); };
                dialog.Content.Append(toneCaption);
                dialog.Content.Append(tone);
                ShowTone();
            }

            var apply = Gtk.Button.NewWithMnemonic(decoders.Length == 0 ? "_Apply Squelch" : "_Apply Squelch and Decoder");
            squelch.SetTooltipText("Mute signals below this threshold. Minus 150 dBm keeps squelch open.");
            tone.SetTooltipText("Choose the audio frequency the decoder follows.");
            decoder.SetTooltipText("Choose a decoder supported by this mode or Off to stop decoding.");
            apply.SetTooltipText("Send the squelch and any selected decoder settings.");
            apply.OnClicked += async (_, _) =>
            {
                if (!IsCurrent()) { Report("Play this receiver to change its listening options."); return; }
                apply.Sensitive = false;
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                limit.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    int index = (int)decoder.Selected - 1;
                    await webReceiver.ConfigureListeningAsync((int)squelch.Value,
                        index >= 0 && index < decoders.Length ? decoders[index].Key : null, (int)tone.Value, limit.Token);
                    Report("Listening options sent.");
                }
                catch (InvalidDataException error) { Report(error.Message); }
                catch (Exception error) when (FmFailure(error) || error is ObjectDisposedException)
                {
                    Report("The listening options could not be sent.");
                }
                finally { if (!lifetime.IsCancellationRequested) apply.Sensitive = true; }
            };
            dialog.Content.Append(apply);

            if (decoders.Length > 0)
            {
                var transcript = Dialogs.ReadOnlyText("", wrap: true);
                Accessibility.SetLabel(transcript, "Decoded text");
                transcript.SetTooltipText("Read or select the receiver’s decoded text.");
                var scroller = Gtk.ScrolledWindow.New();
                scroller.SetChild(transcript);
                scroller.SetSizeRequest(-1, 135);
                dialog.Content.Append(scroller);
                var pause = Gtk.CheckButton.NewWithMnemonic("_Pause decoded text updates");
                Accessibility.SetLabel(pause, "Pause decoded text updates");
                pause.SetTooltipText("Freeze the displayed text while listening continues.");
                string text = "";
                int revision = -1;
                void ReadTranscript(bool requested)
                {
                    if (!requested && (pause.Active || transcript.IsFocus())) return;
                    var snapshot = webReceiver.Controls.ReadTranscript(requested ? -1 : revision);
                    revision = snapshot.Revision;
                    if (snapshot.Text is { } result && result != text)
                    {
                        text = result;
                        transcript.GetBuffer().SetText(text, -1);
                    }
                    if (!requested) return;
                    if (text.Length == 0) Report(snapshot.Error ?? "No decoded text yet.");
                    else
                    {
                        transcript.GrabFocus();
                        transcript.GetBuffer().GetEndIter(out var end);
                        transcript.GetBuffer().PlaceCursor(end);
                        transcript.ScrollToIter(end, 0.05, false, 0, 0);
                    }
                }

                var latest = Gtk.Button.NewWithMnemonic("Read _Latest");
                latest.SetTooltipText("Read the latest decoded message.");
                latest.OnClicked += (_, _) => ReadTranscript(true);
                dialog.Content.Append(latest);
                dialog.Content.Append(pause);
                var copy = Gtk.Button.NewWithMnemonic("Cop_y Decoded Text");
                copy.SetTooltipText("Copy decoded text to the clipboard.");
                copy.OnClicked += (_, _) =>
                {
                    if (text.Length == 0) Report("No decoded text yet.");
                    else { dialog.Window.GetClipboard().SetText(text); Report("Decoded text copied."); }
                };
                dialog.Content.Append(copy);
                refreshTranscript = () => ReadTranscript(false);
            }
            else if (webReceiver.Controls.Decoders.Count > 0)
                dialog.Content.Append(Gtk.Label.New("Choose USB or LSB in Tune to see available decoders."));
        }

        dialog.Content.Append(ModalDialog<bool>.Caption("_Status:", status));
        dialog.Content.Append(status);
        dialog.AddButton("_Close", () => dialog.Finish(false));
        void PlaybackChanged()
        {
            if (!IsCurrent()) dialog.Finish(false);
        }
        ReadSignal(false);
        FmPlaybackChanged += PlaybackChanged;
        var refresh = RefreshAsync();
        try { await dialog.ShowAsync(signal); }
        finally
        {
            lifetime.Cancel();
            FmPlaybackChanged -= PlaybackChanged;
            await refresh;
        }

        async Task RefreshAsync()
        {
            if (refreshTranscript == null) return;
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            try
            {
                while (await timer.WaitForNextTickAsync(lifetime.Token)) refreshTranscript();
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        }
    }
}
