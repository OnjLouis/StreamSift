using Android.OS;
using Android.Views;
using Android.Views.InputMethods;
using Android.Widget;

namespace StreamSift.Mobile;

public sealed partial class MainActivity
{
    private static string lastFrequencyQuery = "";

    private sealed class FrequencyRows(MainActivity owner, int resource, string[] rows)
        : ArrayAdapter<string>(owner, resource, rows)
    {
        public override View GetView(int position, View? convertView, ViewGroup? parent)
        {
            var item = base.GetView(position, convertView, parent)!;
            item.SetPaddingRelative(item.PaddingStart, owner.Dp(10), item.PaddingEnd, owner.Dp(10));
            if (item.LayoutParameters is { } layout) layout.Height = ViewGroup.LayoutParams.WrapContent;
            item.SetMinimumHeight(owner.Dp(48));
            return item;
        }
    }

    private void ShowFrequencyDirectory(KiwiTuning tuning, FmdxReceiver receiver, View anchor)
    {
        var body = PanelContent();
        FrequencyDirectory.CheckForUpdates();
        var filter = new EditText(this) { Hint = "Station, country, language, mode or frequency" };
        filter.SetSingleLine(true);
        var options = Button("Filter and sort", () => { });
        var summary = Text("");
        var list = new ListView(this) { FastScrollEnabled = true, VerticalScrollBarEnabled = true };
        body.AddView(filter);
        var band = Button("Change band", () => { });
        band.TooltipText = OpenWebRxSessionControls.ProfileWarning;
        body.AddView(band);
        body.AddView(summary);
        body.AddView(list, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1));
        int selected = -1;
        FrequencyEntry[] rows = [];
        var previousFrequency = Button("Previous", () => { });
        var randomFrequency = Button("Random", () => { });
        var nextFrequency = Button("Next", () => { });
        previousFrequency.ContentDescription = "Previous frequency";
        randomFrequency.ContentDescription = "Random frequency";
        nextFrequency.ContentDescription = "Next frequency";
        body.AddView(Bar(previousFrequency, randomFrequency, nextFrequency));
        var page = OpenFmPage("Frequency Directory", body, anchor, out _, options);
        TrackTuning(page);
        ISessionReceiverAudio? Connected() => playback.ConnectedReceiver(receiver);
        previousFrequency.Click += (_, _) => Browse(-1);
        randomFrequency.Click += (_, _) => Browse(0);
        nextFrequency.Click += (_, _) => Browse(1);
        var (type, order, now, stars) = FrequencyDirectory.ReadFilters();
        var country = FrequencyDirectory.ReceiverCountry(receiver.CountryName, receiver.Country, receiver.City);
        bool local = country != null && FrequencyDirectory.ReceiverCountryOnly;
        list.ChoiceMode = ChoiceMode.Single;
        band.Click += (_, _) =>
        {
            if (Connected() is not OpenWebRxAudio web) return;
            ChooseReceiverBand(page, band, web, Connected, message => summary.Text = message, () =>
            {
                tuning.Refresh();
                Reload(opening: true);
                summary.AnnounceForAccessibility(summary.Text);
            });
        };
        void UpdateButtons()
        {
            previousFrequency.Enabled = randomFrequency.Enabled = nextFrequency.Enabled =
                KiwiTuning.Browse(rows, selected, 1) >= 0;
        }
        void Reveal(bool focus)
        {
            int index = selected;
            if (index < 0) return;
            var snapshot = rows;
            list.Post(() =>
            {
                if (!page.IsShowing || rows != snapshot || selected != index) return;
                var sample = list.Adapter!.GetView(index, null, list)!;
                sample.Measure(View.MeasureSpec.MakeMeasureSpec(list.Width, MeasureSpecMode.Exactly), 0);
                list.SetSelectionFromTop(index, Math.Max(0, (list.Height - sample.MeasuredHeight) / 2));
                if (focus) list.PostOnAnimation(new Java.Lang.Runnable(() =>
                {
                    if (page.IsShowing && rows == snapshot && selected == index &&
                        list.GetChildAt(index - list.FirstVisiblePosition) is { } item)
                        RestorePanelFocus(item);
                }));
            });
        }
        void Browse(int direction)
        {
            int index = KiwiTuning.Browse(rows, selected, direction);
            if (index >= 0 && Tune(index)) Reveal(direction == 0);
        }
        bool Tune(int index)
        {
            var row = rows[index];
            if (!tuning.TuneListing(row))
            {
                summary.Text = "Reconnect this receiver to tune.";
                list.ClearChoices();
                if (selected >= 0) list.SetItemChecked(selected, true);
                return false;
            }
            summary.Text = $"{row.Dial:0.######} MHz {row.Mode}";
            selected = index;
            list.SetItemChecked(index, true);
            UpdateButtons();
            return true;
        }
        void Reload(bool opening = false)
        {
            rows = tuning.Find(filter.Text ?? "", type, order, now, stars, local ? country : null);
            var web = Connected() as OpenWebRxAudio;
            band.Visibility = web?.Controls.Profiles.Count > 1 ? ViewStates.Visible : ViewStates.Gone;
            var range = web == null ? "" : $"{web.Band} · ";
            summary.Text = $"{range}{rows.Length} · {FrequencyDirectory.Categories[type]} · {(local ? country : FrequencyDirectory.Source)} · UTC";
            list.Adapter = new FrequencyRows(this, global::Android.Resource.Layout.SimpleListItemSingleChoice,
                rows.Select(row => row.Label).ToArray());
            selected = FrequencyDirectory.CurrentIndex(rows, tuning.Frequency, tuning.Mode.ToString());
            UpdateButtons();
            if (selected < 0) return;
            list.SetItemChecked(selected, true);
            if (opening) Reveal(true);
        }
        filter.Text = lastFrequencyQuery;
        filter.TextChanged += (_, _) => { lastFrequencyQuery = filter.Text ?? ""; Reload(); };
        options.Click += (_, _) =>
        {
            var controls = PanelContent();
            var live = new CheckBox(this) { Text = "Scheduled now", Checked = now };
            var saved = new CheckBox(this) { Text = "Favourites only", Checked = stars };
            var nearby = new CheckBox(this)
            {
                Text = country == null ? "Receiver country unknown" : $"Receiver country only ({country})",
                Enabled = country != null, Checked = local
            };
            var compact = new CheckBox(this) { Text = "Compact view", Checked = FrequencyDirectory.CompactView };
            controls.AddView(compact);
            controls.AddView(nearby);
            controls.AddView(live);
            controls.AddView(saved);
            Spinner Choice(string name, string[] values, int selected)
            {
                AddHeading(controls, name);
                var choice = new Spinner(this) { ContentDescription = name };
                var adapter = new ArrayAdapter<string>(this, global::Android.Resource.Layout.SimpleSpinnerItem, values);
                adapter.SetDropDownViewResource(global::Android.Resource.Layout.SimpleSpinnerDropDownItem);
                choice.Adapter = adapter;
                choice.SetSelection(selected);
                controls.AddView(choice);
                return choice;
            }
            var types = Choice("Signal type", FrequencyDirectory.Categories, type);
            var orders = Choice("Sort by", FrequencyDirectory.Orders, order);
            controls.AddView(Text(FrequencyDirectory.Hint));
            var done = Button("Done", () => { });
            var settings = OpenFmPage("Filter frequencies", Scroll(controls), options, out _, done);
            TrackTuning(settings);
            done.Click += (_, _) =>
            {
                FrequencyDirectory.CompactView = compact.Checked;
                if (country != null) FrequencyDirectory.ReceiverCountryOnly = local = nearby.Checked;
                now = live.Checked;
                stars = saved.Checked;
                type = Math.Max(0, types.SelectedItemPosition);
                order = Math.Max(0, orders.SelectedItemPosition);
                FrequencyDirectory.SaveFilters(type, order, now, stars);
                Reload();
                settings.Dismiss();
            };
        };
        list.ItemClick += (_, args) =>
        {
            if ((uint)args.Position >= rows.Length) return;
            Tune(args.Position);
        };
        list.ItemLongClick += (_, args) =>
        {
            if ((uint)args.Position >= rows.Length) return;
            args.Handled = true;
            var row = rows[args.Position];
            var lines = row.DetailLines;
            var info = PanelContent();
            info.AddView(Text("Tap a line to copy"));
            var detailsList = new ListView(this)
            {
                FastScrollEnabled = true, Adapter = new FrequencyRows(this, global::Android.Resource.Layout.SimpleListItem1, lines)
            };
            detailsList.ItemClick += (_, tap) =>
            {
                if ((uint)tap.Position < lines.Length && !CopyInfoText("Frequency listing", lines[tap.Position], "Copied."))
                    Toast.MakeText(this, "Clipboard unavailable.", ToastLength.Short)?.Show();
            };
            info.AddView(detailsList, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1));
            var star = ToolbarButton(Resource.Drawable.favourite_outline, "Add to frequency favourites", () => { });
            var details = OpenFmPage("Frequency details", info, list, out var heading, star);
            TrackTuning(details);
            star.ImageTintList = heading.TextColors;
            void UpdateStar()
            {
                bool saved = FrequencyDirectory.IsFavourite(row);
                star.SetImageResource(saved ? Resource.Drawable.favourite_filled : Resource.Drawable.favourite_outline);
                star.TooltipText = star.ContentDescription = saved ? "Remove from frequency favourites" : "Add to frequency favourites";
            }
            UpdateStar();
            star.Click += (_, _) =>
            {
                bool changed = FrequencyDirectory.Toggle(row);
                UpdateStar();
                string text = !changed ? "Could not save favourites." :
                    FrequencyDirectory.IsFavourite(row) ? "Added to favourites." : "Removed from favourites.";
                Toast.MakeText(this, text, ToastLength.Short)?.Show();
            };
            int previous = args.Position;
            details.DismissEvent += (_, _) =>
            {
                if (stars) Reload();
                if (rows.Length == 0) return;
                int index = Math.Min(previous, rows.Length - 1);
                if (index < list.FirstVisiblePosition || index > list.LastVisiblePosition) list.SetSelection(index);
                list.Post(() =>
                {
                    if (page.IsShowing && list.GetChildAt(index - list.FirstVisiblePosition) is { } item) RestorePanelFocus(item);
                });
            };
        };
        Reload(opening: true);
    }

    private void ShowKiwiTuning(FmdxReceiver receiver, View anchor)
    {
        ISessionReceiverAudio? Listening() => playback.ConnectedReceiver(receiver);
        if (Listening() == null) return;
        var body = PanelContent();
        var status = Text("");
        System.Action? render = null;
        System.Action? haptic = null;
        var tuning = new KiwiTuning(Listening, () => render?.Invoke(), Report, () => haptic?.Invoke());
        var step = new TunePicker(this, "Frequency step")
        {
            MaxValue = KiwiTuning.StepsKHz.Length - 1, FormatValue = tuning.StepAt
        };
        var frequency = new TunePicker(this, "Frequency")
        {
            FormatValue = index => tuning.Available ? tuning.FrequencyAt(index) : "Unavailable"
        };
        var mode = new TunePicker(this, "Mode")
        {
            FormatValue = tuning.ModeAt
        };
        UpdateStepLabels();
        frequency.FormatWheel();
        var wheels = new LinearLayout(this) { Orientation = Orientation.Horizontal, BaselineAligned = false };
        AddWheel(wheels, step, "Frequency step");
        AddWheel(wheels, frequency, "Frequency");
        body.AddView(wheels);
        var field = new TuningFrequencyEntry(this)
        {
            Hint = "Frequency in megahertz",
            ImeOptions = ImeAction.Done,
            InputType = global::Android.Text.InputTypes.ClassNumber | global::Android.Text.InputTypes.NumberFlagDecimal
        };
        field.SetSingleLine(true);
        field.SetSelectAllOnFocus(true);
        body.AddView(field);
        var modeColumn = AddWheel(body, mode, "Mode");
        var directory = ToolbarButton(Resource.Drawable.fm_directory, "Frequency Directory", () => { });
        directory.Click += (_, _) => ShowFrequencyDirectory(tuning, receiver, directory);
        body.AddView(status);
        var now = ToolbarButton(Resource.Drawable.fm_playing, "Now Playing", () => { });
        var more = ToolbarButton(Resource.Drawable.toolbar_more, "More Tuning Options", () => { });
        more.Click += (_, _) =>
        {
            if (Listening() is { } current) ShowReceiverListening(receiver, current, more, tuning.Refresh);
        };
        var dialog = OpenFmPage("Tune", Scroll(body), anchor, out _, now, directory, more);
        TrackTuning(dialog);
        string lastFrequency = "";
        int gridRevision = -1;
        string[] modes = [];
        bool movingFrequency = false;
        bool movingMode = false;
        var commitFrequency = new Java.Lang.Runnable(() => tuning.SelectFrequency(frequency.Value));
        var commitMode = new Java.Lang.Runnable(() => tuning.SelectMode(mode.Value));
        step.SelectionChanged += value =>
        {
            main.RemoveCallbacks(commitFrequency);
            tuning.SelectStep(value);
        };
        CommitWhenSettled(frequency, commitFrequency, value => movingFrequency = value, () => movingFrequency);
        CommitWhenSettled(mode, commitMode, value => movingMode = value, () => movingMode);
        bool nowPlayingOpen = false;
        now.Click += (_, _) =>
        {
            nowPlayingOpen = true;
            ShowNowPlaying(now, () =>
            {
                nowPlayingOpen = false;
                return RedirectTuner(dialog, receiver, anchor);
            });
        };
        void PlaybackChanged()
        {
            if (nowPlayingOpen || !RedirectTuner(dialog, receiver, anchor)) tuning.Refresh();
        }
        playback.Changed += PlaybackChanged;
        FmAccessChanged += PlaybackChanged;
        dialog.DismissEvent += (_, _) =>
        {
            playback.Changed -= PlaybackChanged;
            FmAccessChanged -= PlaybackChanged;
            main.RemoveCallbacks(commitFrequency);
            main.RemoveCallbacks(commitMode);
            tuning.Detach();
        };
        field.EditorAction += (_, args) =>
        {
            if (args.ActionId != ImeAction.Done) return;
            args.Handled = true;
            if (!tuning.EnterFrequency(field.Text ?? "")) return;
            main.RemoveCallbacks(commitFrequency);
            (GetSystemService(InputMethodService) as InputMethodManager)?.HideSoftInputFromWindow(field.WindowToken, HideSoftInputFlags.None);
            field.ClearFocus();
            field.ShowTunedValue(tuning.FrequencyText);
        };
        render = Render;
        haptic = () =>
        {
            if (dialog.IsShowing && dialog.Window?.DecorView?.HasWindowFocus == true)
                frequency.PerformHapticFeedback(OperatingSystem.IsAndroidVersionAtLeast(30)
                    ? FeedbackConstants.Confirm : FeedbackConstants.ClockTick);
        };
        tuning.Attach();

        void UpdateStepLabels() => step.SetDisplayedValues(
            Enumerable.Range(0, KiwiTuning.StepsKHz.Length).Select(tuning.StepAt).ToArray());

        LinearLayout AddWheel(LinearLayout parent, TunePicker wheel, string title)
        {
            var column = Column();
            var caption = Text(title);
            caption.Gravity = GravityFlags.Center;
            caption.ImportantForAccessibility = ImportantForAccessibility.No;
            column.AddView(caption);
            column.AddView(wheel, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(138)));
            parent.AddView(column, parent.Orientation == Orientation.Horizontal
                ? new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1)
                    { MarginStart = Dp(3), MarginEnd = Dp(3) }
                : new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
            return column;
        }

        void CommitWhenSettled(TunePicker wheel, Java.Lang.Runnable commit, System.Action<bool> setMoving, Func<bool> moving)
        {
            void Queue()
            {
                main.RemoveCallbacks(commit);
                main.PostDelayed(commit, FrequencyWheelSettleMilliseconds);
            }
            wheel.SelectionChanged += _ =>
            {
                if (!moving()) Queue();
            };
            wheel.Scroll += (_, args) =>
            {
                bool active = args.ScrollState != NumberPickerScrollState.Idle;
                setMoving(active);
                if (active) main.RemoveCallbacks(commit);
                else Queue();
            };
        }

        void Render()
        {
            status.Text = $"{receiver.Name}\n{tuning.ReceiverStatus}" + FrequencyDirectory.Identify(tuning.Frequency);
            directory.Enabled = tuning.Available;
            more.Enabled = tuning.Available;
            var names = Enumerable.Range(0, tuning.ModeCount).Select(tuning.ModeAt).ToArray();
            if (!modes.SequenceEqual(names))
            {
                modes = names;
                mode.SetDisplayedValues(null);
                mode.MaxValue = modes.Length - 1;
                mode.SetDisplayedValues(modes);
            }
            wheels.Visibility = modeColumn.Visibility = field.Visibility = tuning.Available ? ViewStates.Visible : ViewStates.Gone;
            if (gridRevision != tuning.GridRevision)
            {
                gridRevision = tuning.GridRevision;
                UpdateStepLabels();
                frequency.MaxValue = tuning.FrequencyPositions - 1;
                frequency.FormatWheel();
            }
            step.Value = tuning.Step;
            if (!movingFrequency) frequency.Value = tuning.FrequencyPosition;
            if (!movingMode) mode.Value = tuning.ModePosition;
            step.UpdateAccessibleValue();
            frequency.UpdateAccessibleValue();
            mode.UpdateAccessibleValue();
            field.Enabled = tuning.Available;
            if (lastFrequency != tuning.FrequencyText && !field.HasFocus) field.ShowTunedValue(tuning.FrequencyText);
            lastFrequency = tuning.FrequencyText;
        }

        void Report(string text)
        {
            status.Text = text;
            Announce(text);
        }
    }
}
