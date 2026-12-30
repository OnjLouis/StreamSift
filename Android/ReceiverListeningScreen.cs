using Android.App;
using Android.Content;
using Android.Views;
using Android.Widget;

namespace StreamSift.Mobile;

public sealed partial class MainActivity
{
    private static readonly TimeSpan ReceiverCommandLimit = TimeSpan.FromSeconds(5);
    private const int ListeningRefreshMilliseconds = 500;

    private static void SpeakReceiverSignal(View source, string reading) => source.AnnounceForAccessibility(reading);

    private void ChooseReceiverBand(Dialog dialog, Button choose, OpenWebRxAudio web,
        Func<ISessionReceiverAudio?> connected, Action<string> report, Action profileChanged)
    {
        var profiles = web.Controls.Profiles.ToArray();
        int active = Array.FindIndex(profiles, item => item.Id == web.Controls.ActiveProfile);
        int selected = active;
        var picker = new AlertDialog.Builder(this).SetTitle("Change band for everyone using this tuner?")!
            .SetSingleChoiceItems(profiles.Select(item => item.Name).ToArray(), active,
                (_, args) => selected = args.Which)!
            .SetNegativeButton("Cancel", (_, _) => { })!
            .SetPositiveButton("Change band", async (_, _) =>
            {
                if (selected < 0 || selected == active || !dialog.IsShowing) return;
                if (connected() != web) { report("Reconnect this receiver to change bands."); return; }
                choose.Enabled = false;
                try
                {
                    await web.SelectProfileAsync(profiles[selected].Id, CancellationToken.None);
                    if (dialog.IsShowing) { choose.Enabled = true; profileChanged(); }
                }
                catch (Exception error) when (error is InvalidDataException or IOException or OperationCanceledException
                    or ObjectDisposedException or System.Net.WebSockets.WebSocketException)
                {
                    if (dialog.IsShowing) { choose.Enabled = true; report("The receiver did not confirm the profile change."); }
                }
            })!.Show()!;
        picker.DismissEvent += (_, _) => RestorePanelFocus(choose);
        TrackTuning(picker);
    }

    private void ShowReceiverListening(FmdxReceiver receiver, ISessionReceiverAudio initial, View anchor, Action profileChanged)
    {
        ISessionReceiverAudio? Connected() => playback.ConnectedReceiver(receiver);
        bool Connecting() => playback.Current?.Url == receiver.Address &&
            playback.State is TransportState.Buffering or TransportState.Reconnecting;

        var body = PanelContent();
        var level = Text("Signal level unavailable.");
        body.AddView(level);
        bool appliedBandwidth = ReadBandwidth(initial);
        bool? requestedBandwidth = null;
        bool sendingBandwidth = false;
        bool waitingForBandwidth = false;
        var narrow = new Switch(this) { Text = "Narrow bandwidth", Checked = appliedBandwidth };
        narrow.SetMinHeight(Dp(48));
        if (initial is OpenWebRxAudio) body.AddView(narrow);

        var feedback = Text("");
        feedback.Visibility = ViewStates.Gone;
        var signal = Button("Signal", () => { });
        signal.ContentDescription = "Read Signal Level";
        signal.TooltipText = "Read Signal Level";
        Dialog dialog = null!;
        Java.Lang.Runnable refresh = null!;
        Action<bool>? refreshTranscript = null;
        if (initial is OpenWebRxAudio web)
        {
            var profiles = web.Controls.Profiles.ToArray();
            if (profiles.Length > 1)
            {
                int active = Array.FindIndex(profiles, item => item.Id == web.Controls.ActiveProfile);
                var choose = Button(active < 0 ? "Receiver profile" : $"Receiver profile · {profiles[active].Name}", () => { });
                choose.TooltipText = OpenWebRxSessionControls.ProfileWarning;
                body.AddView(choose);
                choose.Click += (_, _) =>
                {
                    ChooseReceiverBand(dialog, choose, web, Connected, Report, () => { dialog.Dismiss(); profileChanged(); });
                };
                body.AddView(Text(OpenWebRxSessionControls.ProfileWarning));
            }
            AddOpenWebRxListeningControls(body, web, Connected, Connecting, Report, out refreshTranscript);
        }
        else if (initial is KiwiAudio kiwi)
            AddKiwiListeningControls(body, kiwi, Connected, Connecting, Report);
        body.AddView(feedback);
        dialog = OpenFmPage("Listening Options", Scroll(body), anchor, out _, signal);
        TrackTuning(dialog);
        refresh = new Java.Lang.Runnable(Refresh);
        signal.Click += (_, _) => ReadSignal(true);
        narrow.Click += async (_, _) =>
        {
            requestedBandwidth = narrow.Checked;
            await UpdateBandwidthAsync();
        };
        dialog.DismissEvent += (_, _) =>
        {
            main.RemoveCallbacks(refresh);
            requestedBandwidth = null;
        };
        Refresh();

        void Refresh()
        {
            if (!dialog.IsShowing) return;
            if (!TouchExploration) ReadSignal(false);
            refreshTranscript?.Invoke(false);
            _ = UpdateBandwidthAsync();
            main.PostDelayed(refresh, ListeningRefreshMilliseconds);
        }

        void ReadSignal(bool announce)
        {
            string? value = Connected()?.SignalDbm is int dbm ? $"{(dbm < 0 ? "minus " : "")}{Math.Abs(dbm)} dBm" : null;
            string reading = value == null ? "Signal level unavailable." : $"Signal level {value}.";
            if (level.Text != reading) level.Text = reading;
            if (!announce) return;
            if (OperatingSystem.IsAndroidVersionAtLeast(30)) signal.StateDescription = value;
            SpeakReceiverSignal(signal, reading);
        }

        void Report(string text)
        {
            if (!dialog.IsShowing) return;
            feedback.Visibility = ViewStates.Visible;
            feedback.Text = text;
            SpeakReceiverSignal(feedback, text);
        }

        async Task UpdateBandwidthAsync()
        {
            if (sendingBandwidth) return;
            sendingBandwidth = true;
            try
            {
                while (dialog.IsShowing)
                {
                    var current = Connected();
                    if (current != null) appliedBandwidth = ReadBandwidth(current);
                    if (requestedBandwidth is not bool requested)
                    {
                        if (narrow.Checked != appliedBandwidth) narrow.Checked = appliedBandwidth;
                        return;
                    }
                    if (current == null)
                    {
                        if (!Connecting()) ResetBandwidth("Play this receiver to change its bandwidth.");
                        else if (!waitingForBandwidth)
                        {
                            waitingForBandwidth = true;
                            Report("Bandwidth will change when this receiver reconnects.");
                        }
                        return;
                    }
                    if (requested == appliedBandwidth)
                    {
                        requestedBandwidth = null;
                        if (waitingForBandwidth) Report("Bandwidth change applied.");
                        waitingForBandwidth = false;
                        return;
                    }

                    using var limit = new CancellationTokenSource(ReceiverCommandLimit);
                    switch (current)
                    {
                        case OpenWebRxAudio openWebRx:
                            await openWebRx.SetBandwidthAsync(requested, limit.Token);
                            break;
                        case KiwiAudio kiwi:
                            await kiwi.SetBandwidthAsync(requested, limit.Token);
                            break;
                        default:
                            ResetBandwidth("This receiver does not support changing its bandwidth.");
                            return;
                    }
                }
            }
            catch (InvalidDataException error) { ResetBandwidth(error.Message); }
            catch (Exception error) when (error is IOException or OperationCanceledException or
                ObjectDisposedException or System.Net.WebSockets.WebSocketException)
            {
                if (!Connecting()) ResetBandwidth("The bandwidth change could not be sent.");
            }
            finally { sendingBandwidth = false; }
        }

        void ResetBandwidth(string message)
        {
            requestedBandwidth = null;
            waitingForBandwidth = false;
            if (!dialog.IsShowing) return;
            narrow.Checked = appliedBandwidth;
            Report(message);
        }
    }

    private static bool ReadBandwidth(ISessionReceiverAudio receiver) => receiver switch
    {
        OpenWebRxAudio web => web.Controls.Options.NarrowFilter,
        KiwiAudio kiwi => kiwi.NarrowBandwidth,
        _ => false
    };

    private void AddKiwiListeningControls(LinearLayout body, KiwiAudio initial,
        Func<ISessionReceiverAudio?> connected, Func<bool> connecting, Action<string> report)
    {
        const int cutoffStep = 50;
        int limit = initial.CutoffLimitHz;
        var start = initial.Passband;
        string[] names = initial.AmPresets();
        bool selecting = false, reset = false;
        var preset = Button("Bandwidth preset · Current filter", () => { });
        body.AddView(preset);
        int Position(int hz) => (int)Math.Round((hz + limit) / (double)cutoffStep);
        int Cutoff(int position) => Math.Min(limit, position * cutoffStep - limit);
        string Format(int position) => $"{Cutoff(position)} Hz";
        var lower = AddListeningSlider(body, "Lower cutoff", Position(limit), Position(start.LowHz), Format);
        var upper = AddListeningSlider(body, "Upper cutoff", Position(limit), Position(start.HighHz), Format);

        preset.Click += (_, _) =>
        {
            var picker = new AlertDialog.Builder(this).SetTitle("Bandwidth preset")!
                .SetSingleChoiceItems(names, -1, (sender, args) =>
                {
                    selecting = true;
                    reset = args.Which == 0;
                    var range = KiwiPassband.Preset(args.Which) ?? (connected() as KiwiAudio ?? initial).DefaultPassband;
                    lower.Progress = Position(range.LowHz);
                    upper.Progress = Position(range.HighHz);
                    preset.Text = $"Bandwidth preset · {names[args.Which]}";
                    selecting = false;
                    (sender as IDialogInterface)?.Dismiss();
                })!.SetNegativeButton("Cancel", (_, _) => { })!.Show()!;
            picker.DismissEvent += (_, _) => RestorePanelFocus(preset);
            TrackTuning(picker);
        };
        lower.ProgressChanged += (_, _) => EditCutoff();
        upper.ProgressChanged += (_, _) => EditCutoff();

        var apply = Button("Apply Bandwidth", () => { });
        apply.Click += async (_, _) =>
        {
            if (connected() is not KiwiAudio receiver)
            {
                report(connecting() ? "Waiting for this receiver to reconnect." : "Play this receiver to change its bandwidth.");
                return;
            }
            var range = new KiwiPassband(Cutoff(lower.Progress), Cutoff(upper.Progress));
            if (!range.IsValid(receiver.CutoffLimitHz)) { report(KiwiPassband.RangeHelp(receiver.CutoffLimitHz)); return; }
            apply.Enabled = false;
            using var command = new CancellationTokenSource(ReceiverCommandLimit);
            try
            {
                await receiver.SetPassbandAsync(reset ? null : range, command.Token);
                report("Bandwidth change sent.");
            }
            catch (InvalidDataException error) { report(error.Message); }
            catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException or
                System.Net.WebSockets.WebSocketException) { report("The bandwidth change could not be sent."); }
            finally { if (apply.IsAttachedToWindow) apply.Enabled = true; }
        };
        body.AddView(apply);

        void EditCutoff()
        {
            if (selecting) return;
            reset = false;
            preset.Text = "Bandwidth preset · Custom";
        }
    }

    private void AddOpenWebRxListeningControls(LinearLayout body, OpenWebRxAudio initial,
        Func<ISessionReceiverAudio?> connected, Func<bool> connecting, Action<string> report, out Action<bool>? refresh)
    {
        var options = initial.Controls.Options;
        const int squelchStep = 5, toneStep = 25;
        int Squelch(int position) => ReceiverListeningOptions.OpenSquelch + position * squelchStep;
        int Tone(int position) => ReceiverListeningOptions.MinimumToneHz + position * toneStep;
        var squelch = AddListeningSlider(body, "Squelch threshold", -ReceiverListeningOptions.OpenSquelch / squelchStep,
            (options.SquelchDbm - ReceiverListeningOptions.OpenSquelch) / squelchStep,
            position => Squelch(position) == ReceiverListeningOptions.OpenSquelch ? "Open" : $"{Squelch(position)} dBm");

        var available = initial.Controls.Decoders.Where(decoder => decoder.Supports(initial.Mode)).ToArray();
        ReceiverDecoder? selection = available.FirstOrDefault(decoder => decoder.Key == options.Decoder);
        var chooseDecoder = Button("Decoder", () => { });
        var toneRow = Column();
        var tone = AddListeningSlider(toneRow, "Decoder tone",
            (ReceiverListeningOptions.MaximumToneHz - ReceiverListeningOptions.MinimumToneHz) / toneStep,
            (options.ToneHz - ReceiverListeningOptions.MinimumToneHz) / toneStep, position => $"{Tone(position)} Hz");
        if (available.Length > 0)
        {
            body.AddView(chooseDecoder);
            body.AddView(toneRow);
            SelectDecoder(selection);
            chooseDecoder.Click += (_, _) =>
            {
                var names = new[] { "Off" }.Concat(available.Select(decoder => decoder.Name)).ToArray();
                var picker = new AlertDialog.Builder(this).SetTitle("Decoder")!
                    .SetSingleChoiceItems(names, Array.IndexOf(available, selection) + 1, (sender, args) =>
                    {
                        SelectDecoder(args.Which == 0 ? null : available[args.Which - 1]);
                        (sender as IDialogInterface)?.Dismiss();
                    })!.SetNegativeButton("Cancel", (_, _) => { })!.Show()!;
                picker.DismissEvent += (_, _) => RestorePanelFocus(chooseDecoder);
                TrackTuning(picker);
            };
        }

        var apply = Button(available.Length == 0 ? "Apply Squelch" : "Apply Squelch and Decoder", () => { });
        apply.Click += async (_, _) =>
        {
            if (connected() is not OpenWebRxAudio current)
            {
                report(connecting() ? "Waiting for this receiver to reconnect." : "Play this receiver to change its listening options.");
                return;
            }
            apply.Enabled = false;
            using var cancellation = new CancellationTokenSource(ReceiverCommandLimit);
            try
            {
                await current.ConfigureListeningAsync(Squelch(squelch.Progress), selection?.Key, Tone(tone.Progress), cancellation.Token);
                report("Listening options sent.");
            }
            catch (InvalidDataException error) { report(error.Message); }
            catch (Exception error) when (error is IOException or OperationCanceledException or
                ObjectDisposedException or System.Net.WebSockets.WebSocketException)
            {
                report("The listening options could not be sent.");
            }
            finally { if (apply.IsAttachedToWindow) apply.Enabled = true; }
        };
        body.AddView(apply);

        refresh = null;
        if (available.Length == 0)
        {
            if (initial.Controls.Decoders.Count > 0) body.AddView(Text("Choose USB or LSB in Tune to see available decoders."));
            return;
        }

        AddHeading(body, "Decoded text");
        var transcript = Text("");
        transcript.SetMinLines(4);
        transcript.SetTextIsSelectable(true);
        body.AddView(transcript);
        var pause = new Switch(this) { Text = "Pause decoded text updates" };
        pause.SetMinHeight(Dp(48));
        int revision = -1;
        string? lastError = null;
        OpenWebRxAudio? transcriptSession = null;
        refresh = RefreshTranscript;
        body.AddView(Button("Read Latest", () => RefreshTranscript(true)));
        body.AddView(pause);
        body.AddView(Button("Copy Decoded Text", () =>
        {
            if (string.IsNullOrEmpty(transcript.Text)) report("No decoded text yet.");
            else CopyInfoText("Decoded text", transcript.Text, "Decoded text copied.");
        }));

        void SelectDecoder(ReceiverDecoder? value)
        {
            selection = value;
            chooseDecoder.Text = "Decoder · " + (value?.Name ?? "Off");
            toneRow.Visibility = value == null ? ViewStates.Gone : ViewStates.Visible;
        }

        void RefreshTranscript(bool requested)
        {
            if (!requested && (pause.Checked || TouchExploration)) return;
            if (connected() is not OpenWebRxAudio current)
            {
                if (requested) report("No decoded text is available while the receiver is disconnected.");
                return;
            }
            if (!ReferenceEquals(transcriptSession, current))
            {
                transcriptSession = current;
                revision = -1;
                transcript.Text = "";
            }
            var value = current.Controls.ReadTranscript(requested ? -1 : revision);
            revision = value.Revision;
            if (value.Text is string text && transcript.Text != text) transcript.Text = text;
            if (value.Error != lastError && value.Error is { } error) report(error);
            lastError = value.Error;
            if (!requested) return;
            if (string.IsNullOrEmpty(transcript.Text)) report(lastError ?? "No decoded text yet.");
            else
            {
                transcript.RequestRectangleOnScreen(new global::Android.Graphics.Rect(0, 0, transcript.Width, Math.Min(transcript.Height, Dp(180))));
                RestorePanelFocus(transcript);
            }
        }
    }

    private SeekBar AddListeningSlider(LinearLayout parent, string label, int maximum, int value, Func<int, string> format)
    {
        var text = Text("");
        text.ImportantForAccessibility = ImportantForAccessibility.No;
        parent.AddView(text);
        var slider = new SeekBar(this) { Max = maximum, Progress = value };
        slider.SetMinimumHeight(Dp(48));
        parent.AddView(slider);
        slider.ProgressChanged += (_, args) => UpdateLabel(args.Progress);
        UpdateLabel(value);
        return slider;

        void UpdateLabel(int position)
        {
            string display = format(position);
            text.Text = $"{label}: {display}";
            SliderText(slider, label, display);
        }
    }
}

