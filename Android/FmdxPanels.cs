using Android.App;
using Android.Views;
using Android.Views.InputMethods;
using Android.Widget;
using AccessibilityNodeInfo = Android.Views.Accessibility.AccessibilityNodeInfo;
using AccessibilityNodeProvider = Android.Views.Accessibility.AccessibilityNodeProvider;
using RangeType = Android.Views.Accessibility.RangeType;

namespace StreamSift.Mobile;

public sealed partial class MainActivity
{
    private readonly FmdxCatalogue fmCatalogue = new();
    private readonly Dictionary<Uri, (FmdxGuestAccess Access, DateTimeOffset Expires)> fmAccess = [];
    private readonly HashSet<Uri> fmChecks = [];
    private event Action? FmAccessChanged;
    private FmReceiverView fmView;
    private Button homeTune = null!;
    private Uri? lastPlayedReceiver;
    private int fmStep = Array.IndexOf(MobileReceiverTuning.Steps, FmdxTuner.DefaultStepKHz);
    private const int GuestCheckBatch = 36, GuestCheckConcurrency = 4;
    private const int FrequencyWheelSettleMilliseconds = 120;

    private FmdxGuestAccess GuestAccess(FmdxReceiver receiver) =>
        fmAccess.TryGetValue(receiver.Address, out var cached) && cached.Expires > DateTimeOffset.UtcNow
            ? cached.Access : FmdxGuestAccess.Unknown;

    private async Task CheckGuestAccess(FmdxReceiver receiver, CancellationToken token)
    {
        if ((fmAccess.TryGetValue(receiver.Address, out var cached) && cached.Expires > DateTimeOffset.UtcNow) ||
            !fmChecks.Add(receiver.Address)) return;
        try
        {
            using var client = PublicNetwork.CreateClient();
            var access = await FmdxTuner.ReadGuestAccessAsync(client, receiver, token);
            fmAccess[receiver.Address] = (access, DateTimeOffset.UtcNow.AddMinutes(access == FmdxGuestAccess.Unknown ? 1 : 15));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            fmChecks.Remove(receiver.Address);
            FmAccessChanged?.Invoke();
        }
    }

    private bool CanTune(FmdxReceiver receiver) => GuestAccess(receiver) != FmdxGuestAccess.Denied &&
        !fmChecks.Contains(receiver.Address) && playback.CanTuneFm(receiver);

    private Button CreateHomeTuneButton()
    {
        homeTune = Button("Tune", () =>
        {
            if (FmdxReceiver.FromStation(playback.Current) is { } current && CanTune(current))
                ShowTuneReceiver(current, homeTune);
        });
        homeTune.ContentDescription = "Tune FM Receiver";
        homeTune.Visibility = ViewStates.Gone;
        FmAccessChanged += RefreshHomeTuneButton;
        return homeTune;
    }

    private void UpdateHomeTuneButton()
    {
        if (FmdxReceiver.FromStation(playback.Current) is { } receiver && playback.CanTuneFm(receiver))
        {
            lastPlayedReceiver = receiver.Address;
            _ = CheckGuestAccess(receiver, CancellationToken.None);
        }
        RefreshHomeTuneButton();
    }

    private void RefreshHomeTuneButton()
    {
        var receiver = FmdxReceiver.FromStation(playback.Current);
        homeTune.Visibility = receiver == null ? ViewStates.Gone : ViewStates.Visible;
        homeTune.Enabled = receiver != null && CanTune(receiver);
    }

    private static bool CanPlayAudio(Station row) => !row.IsVideo &&
        (row.Url.Scheme == Uri.UriSchemeHttps || PublicLiveRadio.CanUseHttp(row));

    private async void ShowFmReceivers()
    {
        if (search != null || IsFinishing || IsDestroyed) return;
        var content = PanelContent();
        var filter = new EditText(this) { Hint = "Filter FM receivers" };
        filter.SetSingleLine(true);
        var state = Text("Loading public FM receivers…");
        var list = new ListView(this);
        var tune = Button("Tune Receiver", () => { });
        var options = Button("Filter and Sort Receivers", () => { });
        var random = Button("Play Random", () => { });
        var now = Button("Now Playing", () => { });
        tune.Enabled = false;
        content.AddView(filter);
        content.AddView(options);
        content.AddView(state);
        content.AddView(list, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1));
        content.AddView(Bar(random, tune, now));
        var dialog = OpenPanel("FM Receivers", content, genres, scroll: false);
        if (dialog.Window is { } window)
        {
            window.SetSoftInputMode(SoftInput.AdjustResize | SoftInput.StateAlwaysHidden);
            window.SetLayout(ViewGroup.LayoutParams.MatchParent, (int)(Resources!.DisplayMetrics!.HeightPixels * 0.85));
        }
        using var load = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var lifetime = new CancellationTokenSource();
        FmdxReceiver[] catalogue = [], rows = [];
        Station[] entries = [];
        bool showing = true;
        bool checking = false;
        Uri? playing = null;
        void Play(int rowIndex)
        {
            if ((uint)rowIndex < (uint)rows.Length && !playback.CanTuneFm(rows[rowIndex]))
                playback.Select(entries, rowIndex);
        }
        var adapter = new ResultAdapter(this, () => entries, Play,
            location: rowIndex => string.Join(", ", new[] { rows[rowIndex].City, rows[rowIndex].CountryName }
                .Where(part => part.Length > 0)));
        list.Adapter = adapter;
        void UpdateTune() => tune.Enabled = FmdxReceiver.FromStation(playback.Current) is { } receiver && CanTune(receiver);
        void Reveal(Uri? target, bool focus)
        {
            int row = Array.FindIndex(rows, receiver => receiver.Address == target);
            if (row < 0) return;
            list.SetSelection(row);
            if (focus) list.Post(() =>
            {
                if (dialog.IsShowing && list.GetChildAt(row - list.FirstVisiblePosition) is { } item) RestorePanelFocus(item);
            });
        }
        void Reload()
        {
            int previous = list.FirstVisiblePosition;
            rows = fmView.Apply(catalogue, filter.Text ?? "", GuestAccess);
            entries = rows.Select(receiver => receiver.ToStation()).ToArray();
            adapter.NotifyDataSetChanged();
            if (rows.Length > 0) list.SetSelection(Math.Clamp(previous, 0, rows.Length - 1));
            state.Text = rows.Length == 0 ? "No matching FM receivers" : $"{rows.Length} FM receivers";
            random.Enabled = rows.Length > 0;
            now.Enabled = playback.Current != null;
            UpdateTune();
        }
        void UpdatePlaybackRow()
        {
            var address = playback.State == TransportState.Playing ? playback.Current?.Url : null;
            if (playing != address)
            {
                playing = address;
                if (catalogue.Length > 0) Reload();
            }
            now.Enabled = playback.Current != null;
            UpdateTune();
        }
        playback.Changed += UpdatePlaybackRow;
        FmAccessChanged += Reload;
        dialog.DismissEvent += (_, _) =>
        {
            showing = false;
            playback.Changed -= UpdatePlaybackRow;
            FmAccessChanged -= Reload;
            lifetime.Cancel();
            lifetime.Dispose();
            if (catalogue.Length == 0 && !load.IsCancellationRequested)
            {
                try { load.Cancel(); }
                catch (ObjectDisposedException) { }
            }
        };
        filter.TextChanged += (_, _) => Reload();
        options.Click += (_, _) =>
        {
            if (catalogue.Length == 0) return;
            ShowReceiverOptions(options, catalogue, async () =>
            {
                if (checking || !showing) return;
                var candidates = fmView.MatchesLocation(catalogue, filter.Text ?? "")
                    .Where(receiver => !fmAccess.TryGetValue(receiver.Address, out var record) ||
                        record.Expires <= DateTimeOffset.UtcNow)
                    .Take(GuestCheckBatch).ToArray();
                if (candidates.Length == 0) { Announce("Tuning access is already checked for these receivers."); return; }
                checking = true;
                var token = lifetime.Token;
                try
                {
                    foreach (var group in candidates.Chunk(GuestCheckConcurrency))
                    {
                        if (token.IsCancellationRequested) return;
                        await Task.WhenAll(group.Select(receiver => CheckGuestAccess(receiver, token)));
                    }
                    if (showing) Announce($"Checked tuning access for {candidates.Length} receivers.");
                }
                finally { checking = false; }
            }, Reload);
        };
        list.ItemClick += (_, args) => Play(args.Position);
        tune.Click += (_, _) =>
        {
            if (FmdxReceiver.FromStation(playback.Current) is { } receiver && CanTune(receiver))
                ShowTuneReceiver(receiver, tune);
        };
        now.Click += (_, _) => ShowNowPlaying(now);
        random.Click += (_, _) => playback.PlayRandom(entries,
            station => Reveal(station.Url, focus: true));
        UpdatePlaybackRow();
        try
        {
            using var client = PublicNetwork.CreateClient();
            catalogue = await fmCatalogue.GetAsync(client, load.Token);
            if (showing)
            {
                Reload();
                Reveal(lastPlayedReceiver, focus: true);
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or HttpRequestException or
            OperationCanceledException or System.Text.Json.JsonException)
        {
            if (showing) state.Text = "Could not load public FM receivers. Close and try again.";
        }
    }

    private void ShowReceiverOptions(View anchor, FmdxReceiver[] catalogue, Func<Task> check, Action changed)
    {
        var body = PanelContent();
        var countries = FmReceiverView.Countries(catalogue);
        var country = Button("Country", () => { });
        var access = Button("Guest tuning", () => { });
        var sort = Button("Sort by", () => { });
        string[] accessNames = ["Any", "Tuning allowed", "Tuning unavailable", "Tuning not verified"];
        FmdxGuestAccess?[] accessValues = [null, FmdxGuestAccess.Allowed, FmdxGuestAccess.Denied, FmdxGuestAccess.Unknown];
        string[] orders = ["Name, A to Z", "Name, Z to A", "Country", "City", "Guest tuning"];
        void UpdateLabels()
        {
            var selected = countries.FirstOrDefault(item => item.Code == fmView.Country).Name ?? "All countries";
            country.Text = $"Country · {selected}";
            access.Text = $"Guest tuning · {accessNames[Array.IndexOf(accessValues, fmView.Access)]}";
            sort.Text = $"Sort by · {orders[(int)fmView.Order]}";
            changed();
        }
        country.Click += (_, _) => ShowReceiverCountries(country, countries, selected =>
        {
            fmView = fmView with { Country = selected };
            UpdateLabels();
        });
        access.Click += (_, _) => Choose("Guest Tuning", accessNames, Array.IndexOf(accessValues, fmView.Access), selected =>
        {
            fmView = fmView with { Access = accessValues[selected] };
            UpdateLabels();
        });
        sort.Click += (_, _) => Choose("Sort FM Receivers", orders, (int)fmView.Order, selected =>
        {
            fmView = fmView with { Order = (FmReceiverOrder)selected };
            UpdateLabels();
        });
        body.AddView(country);
        body.AddView(access);
        body.AddView(sort);
        var probe = Button("Check Tuning Access", () => { });
        probe.Click += async (_, _) =>
        {
            probe.Enabled = false;
            try { await check(); }
            finally { probe.Enabled = true; }
        };
        body.AddView(probe);
        UpdateLabels();
        OpenPanel("Filter and Sort Receivers", body, anchor);
    }

    private void ShowReceiverCountries(View anchor, (string Code, string Name)[] countries, Action<string?> selected)
    {
        var body = PanelContent();
        var filter = new EditText(this) { Hint = "Filter countries" };
        filter.SetSingleLine(true);
        var list = new ListView(this);
        body.AddView(Button("All countries", () => { }));
        body.AddView(filter);
        body.AddView(list, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1));
        var dialog = OpenPanel("Filter by Country", body, anchor, scroll: false);
        dialog.Window?.SetLayout(ViewGroup.LayoutParams.MatchParent, (int)(Resources!.DisplayMetrics!.HeightPixels * 0.75));
        if (body.GetChildAt(0) is Button all) all.Click += (_, _) => { selected(null); dialog.Dismiss(); };
        var matches = countries;
        void Reload()
        {
            matches = countries.Where(country => country.Name.Contains(filter.Text ?? "", StringComparison.CurrentCultureIgnoreCase)).ToArray();
            list.Adapter = new ArrayAdapter<string>(this, global::Android.Resource.Layout.SimpleListItem1,
                matches.Select(country => country.Name).ToArray());
        }
        filter.TextChanged += (_, _) => Reload();
        list.ItemClick += (_, args) =>
        {
            if (args.Position < 0 || args.Position >= matches.Length) return;
            selected(matches[args.Position].Code);
            dialog.Dismiss();
        };
        Reload();
    }

    private void ShowTuneReceiver(FmdxReceiver receiver, View tuneButton)
    {
        if (!CanTune(receiver)) return;
        var content = PanelContent();
        var status = Text("Reading frequency…");
        var rds = Text("");
        rds.Visibility = ViewStates.Gone;
        var steps = MobileReceiverTuning.Steps;
        var step = new TunePicker(this, "Frequency step");
        step.MaxValue = steps.Length - 1;
        var stepNames = steps.Select(value => $"{value} kHz").ToArray();
        step.SetDisplayedValues(stepNames);
        step.FormatValue = row => stepNames[row];
        step.Value = fmStep;
        step.UpdateAccessibleValue();
        var frequency = new TunePicker(this, "Frequency");
        var wheels = new LinearLayout(this) { Orientation = Orientation.Horizontal, BaselineAligned = false };
        foreach (var (label, wheel) in new[] { ("Frequency step", step), ("Frequency", frequency) })
        {
            var column = Column();
            var caption = Text(label);
            caption.Gravity = GravityFlags.Center;
            caption.ImportantForAccessibility = ImportantForAccessibility.No;
            column.AddView(caption);
            column.AddView(wheel, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(138)));
            wheels.AddView(column, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1)
            {
                MarginStart = Dp(3),
                MarginEnd = Dp(3)
            });
        }
        var field = new EditText(this)
        {
            Hint = "Frequency in megahertz",
            ImeOptions = ImeAction.Done,
            InputType = global::Android.Text.InputTypes.ClassNumber | global::Android.Text.InputTypes.NumberFlagDecimal
        };
        field.SetSingleLine(true);
        field.SetSelectAllOnFocus(true);
        var apply = Button("Tune", () => { });
        var nowPlaying = Button("Now Playing", () => { });
        content.AddView(nowPlaying);
        content.AddView(wheels);
        content.AddView(field);
        content.AddView(apply);
        content.AddView(status);
        content.AddView(rds);
        content.AddView(Text("Frequency changes affect everyone listening to this receiver."));
        View[] controls = [step, frequency, field, apply];
        SetAvailable(false);
        var dialog = OpenPanel("Tune " + receiver.Name, content, tuneButton);
        dialog.Window?.SetSoftInputMode(SoftInput.AdjustResize | SoftInput.StateAlwaysHidden);

        MobileReceiverTuning? tuning = null;
        FmdxReceiver? activeReceiver = receiver;
        ReceiverFrequencyGrid frequencies = new(FmdxTuner.MinimumFm, steps[fmStep]);
        frequency.FormatValue = row => $"{frequencies.FrequencyAt(row):0.###} MHz";
        string renderedFrequency = "";
        bool showing = true;
        bool nowPlayingOpen = false;
        bool frequencyScrolling = false;
        bool wheelPending = false;
        Action commitWheel = () =>
        {
            wheelPending = false;
            TuneToWheel();
        };
        bool ReturnIfUnavailable()
        {
            if (!showing || nowPlayingOpen) return false;
            if (FmdxReceiver.FromStation(playback.Current) is { } current && GuestAccess(current) != FmdxGuestAccess.Denied)
                return false;
            dialog.Dismiss();
            return true;
        }
        nowPlaying.Click += (_, _) =>
        {
            nowPlayingOpen = true;
            ShowNowPlaying(nowPlaying, () =>
            {
                nowPlayingOpen = false;
                return ReturnIfUnavailable();
            });
        };
        void Report(string message, bool announce)
        {
            status.AccessibilityLiveRegion = announce ? AccessibilityLiveRegion.Polite : AccessibilityLiveRegion.None;
            status.ContentDescription = null;
            status.Text = message;
        }
        void StopTuning()
        {
            CancelWheelSelection();
            tuning?.Dispose();
            tuning = null;
            SetAvailable(false);
            frequencyScrolling = false;
            field.ClearFocus();
            field.Text = renderedFrequency = "";
            rds.Visibility = ViewStates.Gone;
        }
        void SetAvailable(bool available)
        {
            wheels.Visibility = field.Visibility = apply.Visibility = available ? ViewStates.Visible : ViewStates.Gone;
            foreach (var view in controls) view.Enabled = available;
        }
        void ResetFrequencyWheel(decimal selected)
        {
            var updated = new ReceiverFrequencyGrid(selected, steps[fmStep]);
            if (frequency.MaxValue != updated.Count - 1 || frequencies.FrequencyAt(1) != updated.FrequencyAt(1))
            {
                // Displayed values also populate the centre cell, which would otherwise filter out units.
                frequency.SetDisplayedValues(null);
                frequency.MaxValue = updated.Count - 1;
                frequency.SetDisplayedValues(Enumerable.Range(0, updated.Count)
                    .Select(row => $"{updated.FrequencyAt(row):0.###} MHz").ToArray());
            }
            frequencies = updated;
            frequency.Value = frequencies.SelectedRow;
            frequency.UpdateAccessibleValue();
        }
        void UpdateFrequency(MobileReceiverTuning source)
        {
            field.Text = renderedFrequency = source.Frequency.ToString("0.###");
        }
        void ReportFrequency(decimal frequency, bool announce)
        {
            var number = frequency.ToString("0.###");
            status.AccessibilityLiveRegion = announce ? AccessibilityLiveRegion.Polite : AccessibilityLiveRegion.None;
            status.ContentDescription = number;
            status.Text = $"Frequency: {number} MHz.";
        }
        async Task LoadAsync(MobileReceiverTuning operation)
        {
            if (!await operation.LoadAsync() || tuning != operation || !showing) return;
            ResetFrequencyWheel(operation.Frequency);
            UpdateFrequency(operation);
            ReportFrequency(operation.Frequency, false);
            SetAvailable(true);
            await operation.FollowFrequencyAsync(frequencyChanged =>
            {
                if (frequencyChanged)
                {
                    ResetFrequencyWheel(operation.Frequency);
                    if (!field.HasFocus || field.Text == renderedFrequency) UpdateFrequency(operation);
                }
                ReportFrequency(operation.Frequency, frequencyChanged);
                rds.Text = operation.StationName is { } name ? $"Station: {name}" : "";
                rds.Visibility = operation.StationName == null ? ViewStates.Gone : ViewStates.Visible;
            }, () => !frequencyScrolling && !wheelPending && dialog.IsShowing && dialog.Window?.DecorView?.HasWindowFocus == true);
        }
        void PlaybackChanged()
        {
            if (ReturnIfUnavailable()) return;
            var current = FmdxReceiver.FromStation(playback.Current);
            if (current?.Address != activeReceiver?.Address)
            {
                StopTuning();
                activeReceiver = current;
                dialog.SetTitle(current == null ? "Tune FM Receiver" : "Tune " + current.Name);
            }
            if (current == null || !CanTune(current))
            {
                if (tuning != null) StopTuning();
                Report(current != null && GuestAccess(current) == FmdxGuestAccess.Denied ? "This receiver does not allow guest tuning." :
                    current != null && playback.Active ? "Waiting for this receiver to start…" : "Play this receiver to tune it.", false);
                return;
            }
            if (tuning != null) return;
            Report("Reading frequency…", false);
            tuning = new MobileReceiverTuning(current, () => CanTune(current), Report);
            _ = LoadAsync(tuning);
        }
        dialog.DismissEvent += (_, _) =>
        {
            showing = false;
            CancelWheelSelection();
            playback.Changed -= PlaybackChanged;
            FmAccessChanged -= PlaybackChanged;
            tuning?.Dispose();
            tuning = null;
        };
        playback.Changed += PlaybackChanged;
        FmAccessChanged += PlaybackChanged;
        step.SelectionChanged += row =>
        {
            if (tuning is not { } active) return;
            CancelWheelSelection();
            fmStep = row;
            ResetFrequencyWheel(active.Frequency);
        };
        frequency.SelectionChanged += _ =>
        {
            if (!frequencyScrolling) QueueWheelSelection();
        };
        frequency.Scroll += (_, args) =>
        {
            // The wheel can keep snapping to a row briefly after it reports Idle.
            frequencyScrolling = args.ScrollState != NumberPickerScrollState.Idle;
            if (frequencyScrolling) CancelWheelSelection();
            else QueueWheelSelection();
        };
        void CancelWheelSelection()
        {
            wheelPending = false;
            main.RemoveCallbacks(commitWheel);
        }
        void QueueWheelSelection()
        {
            main.RemoveCallbacks(commitWheel);
            wheelPending = true;
            main.PostDelayed(commitWheel, FrequencyWheelSettleMilliseconds);
        }
        void TuneToWheel()
        {
            if (tuning is not { } active || !frequency.Enabled) return;
            var selected = frequencies.FrequencyAt(frequency.Value);
            if (selected == active.Frequency) return;
            active.SelectFrequency(selected);
            UpdateFrequency(active);
            ReportFrequency(active.Frequency, false);
        }
        void ApplyFrequency()
        {
            if (tuning is not { } active || !active.Type(field.Text ?? ""))
            {
                Report("Enter an FM frequency from 64 to 108 megahertz.", true);
                return;
            }
            CancelWheelSelection();
            ResetFrequencyWheel(active.Frequency);
            UpdateFrequency(active);
            (GetSystemService(InputMethodService) as InputMethodManager)?.HideSoftInputFromWindow(field.WindowToken, HideSoftInputFlags.None);
            field.ClearFocus();
        }
        apply.Click += (_, _) => ApplyFrequency();
        field.EditorAction += (_, args) =>
        {
            if (args.ActionId != ImeAction.Done) return;
            ApplyFrequency();
            args.Handled = true;
        };
        PlaybackChanged();
    }

    private sealed class TunePicker : NumberPicker
    {
        private readonly string label;
        internal Func<int, string> FormatValue { get; set; } = _ => "";
        internal event Action<int>? SelectionChanged;

        internal TunePicker(Android.Content.Context context, string label) : base(context)
        {
            this.label = label;
            Focusable = true;
            ImportantForAccessibility = ImportantForAccessibility.Yes;
            DescendantFocusability = DescendantFocusability.BlockDescendants;
            WrapSelectorWheel = false;
            ValueChanged += (_, args) => SelectionUpdated(args.NewVal);
        }

        // Expose the wheel as one adjustable control, including its name and the current value.
        public override AccessibilityNodeProvider? AccessibilityNodeProvider => null;
        public override void AddChildrenForAccessibility(IList<View>? children) { }

        internal void UpdateAccessibleValue()
        {
            string value = FormatValue(Value);
            if (OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                ContentDescription = label;
                StateDescription = value;
            }
            else ContentDescription = $"{label}, {value}";
        }

        public override void OnInitializeAccessibilityNodeInfo(AccessibilityNodeInfo? node)
        {
            base.OnInitializeAccessibilityNodeInfo(node);
            if (node == null) return;
            node.ClassName = "android.widget.SeekBar";
            node.Scrollable = Enabled && MinValue < MaxValue;
            using var range = OperatingSystem.IsAndroidVersionAtLeast(33)
                ? new AccessibilityNodeInfo.RangeInfo((int)RangeType.Int, MinValue, MaxValue, Value)
                : AccessibilityNodeInfo.RangeInfo.Obtain(RangeType.Int, MinValue, MaxValue, Value);
            node.SetRangeInfo(range);
            if (!Enabled) return;
            if (Value < MaxValue) node.AddAction(AccessibilityNodeInfo.AccessibilityAction.ActionScrollForward);
            if (Value > MinValue) node.AddAction(AccessibilityNodeInfo.AccessibilityAction.ActionScrollBackward);
            node.AddAction(AccessibilityNodeInfo.AccessibilityAction.ActionSetProgress);
        }

        public override bool PerformAccessibilityAction(Android.Views.Accessibility.Action action, Bundle? arguments)
        {
            int next = action switch
            {
                Android.Views.Accessibility.Action.ScrollForward => Value + 1,
                Android.Views.Accessibility.Action.ScrollBackward => Value - 1,
                _ when (int)action == AccessibilityNodeInfo.AccessibilityAction.ActionSetProgress?.Id && arguments != null =>
                    (int)MathF.Round(arguments.GetFloat(AccessibilityNodeInfo.ActionArgumentProgressValue, Value)),
                _ => Value
            };
            if (!Enabled || next == Value || next < MinValue || next > MaxValue)
                return base.PerformAccessibilityAction(action, arguments);
            Value = next;
            SelectionUpdated(next);
            return true;
        }

        private void SelectionUpdated(int value)
        {
            UpdateAccessibleValue();
            SelectionChanged?.Invoke(value);
        }
    }

}
