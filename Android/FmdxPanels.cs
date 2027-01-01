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
    private readonly List<Dialog> tuningDialogs = [];

    private void TrackTuning(Dialog dialog)
    {
        tuningDialogs.Add(dialog);
        dialog.DismissEvent += (_, _) => tuningDialogs.Remove(dialog);
    }

    private void CloseTuning()
    {
        foreach (var dialog in tuningDialogs.ToArray().Reverse())
            if (dialog.IsShowing) dialog.Dismiss();
    }

    private readonly ReceiverCatalogue fmCatalogue = new();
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
        receiver.IsDab ? FmdxGuestAccess.Denied : receiver.HasSessionTuning ? FmdxGuestAccess.Allowed :
        fmAccess.TryGetValue(receiver.Address, out var cached) && cached.Expires > DateTimeOffset.UtcNow
            ? cached.Access : FmdxGuestAccess.Unknown;

    private async Task CheckGuestAccess(FmdxReceiver receiver, CancellationToken token)
    {
        if (receiver.IsDab || receiver.HasSessionTuning || (fmAccess.TryGetValue(receiver.Address, out var cached) && cached.Expires > DateTimeOffset.UtcNow) ||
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
        homeTune.ContentDescription = "Tune Receiver";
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
        (row.LocalOnly ? LocalMedia.IsDabService(row) || FmdxReceiver.FromStation(row) != null :
            row.Url.Scheme == Uri.UriSchemeHttps || PublicLiveRadio.CanUseHttp(row));

    private Dialog OpenFmPage(string title, View body, View returnFocus, out TextView heading, params View[] actions)
    {
        var dialog = new Dialog(this);
        dialog.RequestWindowFeature((int)WindowFeatures.NoTitle);
        var page = Column();
        page.FocusableInTouchMode = true;
        page.ImportantForAccessibility = ImportantForAccessibility.No;
        var navigation = new LinearLayout(this);
        navigation.SetGravity(GravityFlags.CenterVertical);
        var back = ToolbarButton(Resource.Drawable.fm_back, "Back", dialog.Dismiss);
        navigation.AddView(back, new LinearLayout.LayoutParams(Dp(48), Dp(48)));
        heading = Text(title, 20);
        if (actions is [ImageButton]) heading.Gravity = GravityFlags.Center;
        Heading(heading);
        heading.SetMaxLines(2);
        heading.Ellipsize = global::Android.Text.TextUtils.TruncateAt.End;
        navigation.AddView(heading, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1));
        page.AddView(navigation);

        var metrics = Resources!.DisplayMetrics!;
        var toolbar = navigation;
        if (actions.Length > 1 && (metrics.WidthPixels / metrics.Density < 360 || Resources.Configuration!.FontScale > 1.25f))
        {
            toolbar = new LinearLayout(this);
            toolbar.SetGravity(GravityFlags.End | GravityFlags.CenterVertical);
            page.AddView(toolbar);
        }
        foreach (var action in actions)
            toolbar.AddView(action, new LinearLayout.LayoutParams(
                action is ImageButton ? Dp(48) : ViewGroup.LayoutParams.WrapContent, Dp(48)));

        page.AddView(body, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1));
        dialog.SetContentView(page);
        dialog.DismissEvent += (_, _) => RestorePanelFocus(returnFocus);
        dialog.Show();
        if (dialog.Window is { } window)
        {
            using var background = new global::Android.Util.TypedValue();
            if (Theme!.ResolveAttribute(global::Android.Resource.Attribute.ColorBackground, background, true))
            {
                if (background.ResourceId != 0) window.SetBackgroundDrawableResource(background.ResourceId);
                else window.SetBackgroundDrawable(new global::Android.Graphics.Drawables.ColorDrawable(new global::Android.Graphics.Color(background.Data)));
            }
            window.SetLayout(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent);
            window.SetSoftInputMode(SoftInput.AdjustResize | SoftInput.StateAlwaysHidden);
        }
        page.RequestFocus();
        return dialog;
    }

    private async void ShowFmReceivers(View? returnFocus = null)
    {
        if (search != null || IsFinishing || IsDestroyed) return;
        var content = PanelContent();
        var filter = new EditText(this) { Hint = "Name, location or type", ContentDescription = "Filter radio receivers" };
        filter.SetSingleLine(true);
        var state = Text("Loading public radio receivers…");
        var list = new ListView(this) { FastScrollEnabled = true, VerticalScrollBarEnabled = true };
        var options = ToolbarButton(Resource.Drawable.fm_filter, "Filter and Sort Receivers", () => { });
        var random = ToolbarButton(Resource.Drawable.fm_shuffle, "Play Random", () => { });
        var now = ToolbarButton(Resource.Drawable.fm_playing, "Now Playing", () => { });
        var tune = Button("Tune", () => { });
        tune.ContentDescription = "Tune Receiver";
        tune.SetMinWidth(Dp(48));
        tune.SetMinimumWidth(Dp(48));
        tune.SetPadding(Dp(8), 0, Dp(8), 0);
        tune.Enabled = random.Enabled = options.Enabled = false;
        filter.ImeOptions = ImeAction.Search;
        content.AddView(filter);
        content.AddView(state);
        content.AddView(list, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1));
        var dialog = OpenFmPage("Radio Receivers", content, returnFocus ?? genres, out _, options, random, now, tune);
        void DismissFilterKeyboard()
        {
            if (!filter.HasFocus) return;
            (GetSystemService(InputMethodService) as InputMethodManager)?.HideSoftInputFromWindow(filter.WindowToken, HideSoftInputFlags.None);
            filter.ClearFocus();
        }
        filter.EditorAction += (_, args) =>
        {
            if (args.ActionId != ImeAction.Search) return;
            DismissFilterKeyboard();
            args.Handled = true;
        };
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
            string? applied = fmView.ActiveDescription(catalogue);
            options.ContentDescription = applied == null ? "Filter and Sort Receivers" : $"Filter and Sort Receivers. {applied}";
            options.SetImageResource(applied == null ? Resource.Drawable.fm_filter : Resource.Drawable.fm_filter_active);
            options.TooltipText = options.ContentDescription;
            entries = rows.Select(receiver => receiver.ToStation()).ToArray();
            adapter.NotifyDataSetChanged();
            if (rows.Length > 0) list.SetSelection(Math.Clamp(previous, 0, rows.Length - 1));
            state.Text = "No matching radio receivers.";
            state.Visibility = rows.Length == 0 ? ViewStates.Visible : ViewStates.Gone;
            options.Enabled = catalogue.Length > 0;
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
            DismissFilterKeyboard();
            ShowReceiverOptions(options, catalogue, async () =>
            {
                if (checking || !showing) return;
                var candidates = fmView.MatchesLocation(catalogue, filter.Text ?? "")
                    .Where(receiver => !receiver.HasSessionTuning && (!fmAccess.TryGetValue(receiver.Address, out var record) ||
                        record.Expires <= DateTimeOffset.UtcNow))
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
            {
                DismissFilterKeyboard();
                ShowTuneReceiver(receiver, tune);
            }
        };
        now.Click += (_, _) =>
        {
            DismissFilterKeyboard();
            ShowNowPlaying(now);
        };
        random.Click += (_, _) =>
        {
            DismissFilterKeyboard();
            playback.PlayRandom(entries, station => Reveal(station.Url, focus: true));
        };
        UpdatePlaybackRow();
        try
        {
            using var client = PublicNetwork.CreateClient();
            var loaded = await fmCatalogue.GetAsync(client, load.Token);
            catalogue = loaded.Rows;
            if (showing)
            {
                Reload();
                if (catalogue.Length == 0) state.Text = loaded.Status;
                Reveal(lastPlayedReceiver, focus: true);
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or HttpRequestException or
            OperationCanceledException or System.Text.Json.JsonException)
        {
            if (showing) state.Text = "Could not load public radio receivers. Go back and try again.";
        }
    }

    private void ShowReceiverOptions(View anchor, FmdxReceiver[] catalogue, Func<Task> check, Action changed)
    {
        var body = PanelContent();
        var countries = FmReceiverView.Countries(catalogue);
        string CountryName() => countries.FirstOrDefault(item => item.Code == fmView.Country).Name ?? "All countries";
        var types = FmReceiverView.ProviderChoices;
        var reset = Button("Reset Filters and Sort", () => { });
        body.AddView(reset);
        AddHeading(body, "Receiver Type");
        AddOptions(types.Select(type => type.Label).ToArray(), Array.FindIndex(types, type => type.Value == fmView.Provider),
            selected => fmView = fmView with { Provider = types[selected].Value });
        var shared = new CheckBox(this) { Text = "Hide shared tuners", Checked = fmView.HideShared };
        shared.SetMinHeight(Dp(48));
        shared.CheckedChange += (_, _) => { fmView = fmView with { HideShared = shared.Checked }; changed(); };
        body.AddView(shared);
        var offline = new CheckBox(this) { Text = "Show offline receivers", Checked = fmView.ShowOffline };
        offline.SetMinHeight(Dp(48));
        offline.CheckedChange += (_, _) => { fmView = fmView with { ShowOffline = offline.Checked }; changed(); };
        body.AddView(offline);
        AddHeading(body, "Advertised band");
        AddOptions(FmReceiverView.Bands, Math.Max(0, Array.IndexOf(FmReceiverView.Bands, fmView.Band)),
            selected => fmView = fmView with { Band = selected == 0 ? null : FmReceiverView.Bands[selected] });
        AddHeading(body, "Country");
        var country = Button(CountryName(), () => { });
        country.Click += (_, _) => ShowReceiverCountries(country, countries, selected =>
        {
            fmView = fmView with { Country = selected };
            country.Text = CountryName();
            changed();
        });
        body.AddView(country);
        FmdxGuestAccess?[] accessValues = [null, FmdxGuestAccess.Allowed, FmdxGuestAccess.Denied, FmdxGuestAccess.Unknown];
        AddHeading(body, "Guest Tuning");
        AddOptions(["Any guest tuning status", "Allows guest tuning", "Does not allow guest tuning", "Tuning access unknown"],
            Array.IndexOf(accessValues, fmView.Access), selected => fmView = fmView with { Access = accessValues[selected] });
        AddHeading(body, "Sort");
        AddOptions(["Name A to Z", "Name Z to A", "Country A to Z", "City A to Z", "Guest tuning allowed first"],
            (int)fmView.Order, selected => fmView = fmView with { Order = (FmReceiverOrder)selected });
        AddHeading(body, "Tuning Access");
        var probe = Button("Check Tuning Access", () => { });
        probe.Click += async (_, _) =>
        {
            probe.Enabled = false;
            try { await check(); }
            finally { probe.Enabled = true; }
        };
        body.AddView(probe);
        body.AddView(Text($"Checks up to {GuestCheckBatch} receivers in the selected country and search results. Run again to check more."));
        var done = Button("Done", () => { });
        var dialog = OpenFmPage("Filter and Sort Receivers", Scroll(body), anchor, out _, done);
        reset.Click += (_, _) =>
        {
            fmView = default;
            changed();
            dialog.Dismiss();
        };
        done.Click += (_, _) => dialog.Dismiss();

        void AddOptions(string[] labels, int selected, Action<int> apply)
        {
            var group = new RadioGroup(this);
            for (int index = 0; index < labels.Length; index++)
            {
                var option = new RadioButton(this) { Id = View.GenerateViewId(), Text = labels[index] };
                option.SetMinHeight(Dp(48));
                group.AddView(option);
                if (index == selected) group.Check(option.Id);
            }
            group.CheckedChange += (_, args) =>
            {
                int index = group.IndexOfChild(group.FindViewById(args.CheckedId));
                if (index < 0) return;
                apply(index);
                changed();
            };
            body.AddView(group);
        }
    }

    private void ShowReceiverCountries(View anchor, (string Code, string Name)[] countries, Action<string?> selected)
    {
        var body = PanelContent();
        var filter = new EditText(this) { Hint = "Filter countries" };
        filter.SetSingleLine(true);
        var all = Button("All countries", () => { });
        var list = new ListView(this) { FastScrollEnabled = true, VerticalScrollBarEnabled = true };
        body.AddView(filter);
        body.AddView(all);
        body.AddView(list, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1));
        var dialog = OpenFmPage("Filter by Country", body, anchor, out _);
        all.Click += (_, _) => { selected(null); dialog.Dismiss(); };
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

    private bool RedirectTuner(Dialog dialog, FmdxReceiver opened, View anchor)
    {
        if (!dialog.IsShowing) return true;
        var current = FmdxReceiver.FromStation(playback.Current);
        if (current == null || GuestAccess(current) == FmdxGuestAccess.Denied)
        {
            dialog.Dismiss();
            return true;
        }
        if (opened.HasSessionTuning == current.HasSessionTuning &&
            (!current.HasSessionTuning || opened.Address == current.Address)) return false;

        // Wait for the replacement audio session before opening its controls.
        if (!CanTune(current) || (current.HasSessionTuning && playback.ConnectedReceiver(current) == null))
            return false;
        dialog.Dismiss();
        ShowTuneReceiver(current, anchor);
        return true;
    }

    private void ShowTuneReceiver(FmdxReceiver receiver, View tuneButton)
    {
        if (!CanTune(receiver)) return;
        if (receiver.HasSessionTuning)
        {
            ShowKiwiTuning(receiver, tuneButton);
            return;
        }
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
        var field = new TuningFrequencyEntry(this)
        {
            Hint = "Frequency in megahertz",
            ImeOptions = ImeAction.Done,
            InputType = global::Android.Text.InputTypes.ClassNumber | global::Android.Text.InputTypes.NumberFlagDecimal
        };
        field.SetSingleLine(true);
        field.SetSelectAllOnFocus(true);
        var apply = Button("Tune", () => { });
        apply.ContentDescription = "Apply Frequency";
        apply.Visibility = ViewStates.Gone;
        field.FocusChange += (_, args) => apply.Visibility = args.HasFocus ? ViewStates.Visible : ViewStates.Gone;
        var nowPlaying = ToolbarButton(Resource.Drawable.fm_playing, "Now Playing", () => { });
        var signal = Button("Signal", () => { });
        signal.ContentDescription = "Read Signal Level";
        signal.Visibility = ViewStates.Gone;
        var entry = new LinearLayout(this);
        entry.SetGravity(GravityFlags.CenterVertical);
        entry.AddView(field, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1));
        entry.AddView(apply);
        content.AddView(wheels);
        content.AddView(entry);
        var mono = new Switch(this) { Text = "Force mono", Visibility = ViewStates.Gone };
        var audioModeStatus = Text("");
        audioModeStatus.Visibility = ViewStates.Gone;
        content.AddView(mono);
        content.AddView(audioModeStatus);
        status.SetPadding(0, Dp(12), 0, Dp(8));
        content.AddView(status);
        content.AddView(rds);
        var notice = Text("Frequency changes affect everyone listening to this receiver.");
        notice.SetPadding(0, Dp(8), 0, 0);
        content.AddView(notice);
        View[] controls = [step, frequency, field, apply];
        SetAvailable(false);
        var dialog = OpenFmPage("Tune " + receiver.Name, Scroll(content), tuneButton, out var heading, signal, nowPlaying);
        TrackTuning(dialog);

        MobileReceiverTuning? tuning = null;
        signal.Click += (_, _) =>
        {
            string reading = tuning?.SignalLevel is decimal dbf
                ? $"Signal level {(dbf < 0 ? "minus " : "")}{Math.Abs(dbf):0.#} dBf."
                : "Signal level unavailable.";
            Report(reading, false);
            SpeakReceiverSignal(signal, reading);
        };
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
            return RedirectTuner(dialog, receiver, tuneButton);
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
        void TuneHaptic()
        {
            if (showing && !nowPlayingOpen && dialog.IsShowing && dialog.Window?.DecorView?.HasWindowFocus == true)
                frequency.PerformHapticFeedback(OperatingSystem.IsAndroidVersionAtLeast(30)
                    ? FeedbackConstants.Confirm : FeedbackConstants.ClockTick);
        }
        void ReportAudioMode(string message, bool announce)
        {
            mono.Checked = tuning?.ForcedMono == true;
            mono.Enabled = tuning?.ForcedMono != null;
            audioModeStatus.AccessibilityLiveRegion = announce ? AccessibilityLiveRegion.Polite : AccessibilityLiveRegion.None;
            audioModeStatus.Text = message;
        }
        mono.Click += async (_, _) =>
        {
            if (tuning is { } active) await active.ToggleAudioModeAsync();
        };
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
            wheels.Visibility = entry.Visibility = available ? ViewStates.Visible : ViewStates.Gone;
            if (!available) signal.Visibility = mono.Visibility = audioModeStatus.Visibility = ViewStates.Gone;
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
            field.ShowTunedValue(renderedFrequency = source.Frequency.ToString("0.###"));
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
            signal.Visibility = operation.SignalLevel != null ? ViewStates.Visible : ViewStates.Gone;
            mono.Visibility = audioModeStatus.Visibility = operation.SupportsAudioMode ? ViewStates.Visible : ViewStates.Gone;
            notice.Text = operation.SupportsAudioMode ? "Frequency and audio mode changes affect everyone listening." :
                "Frequency changes affect everyone listening to this receiver.";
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
                heading.Text = current == null ? "Tune FM Receiver" : "Tune " + current.Name;
            }
            if (current == null || current.HasSessionTuning || !CanTune(current))
            {
                if (tuning != null) StopTuning();
                Report(current != null && GuestAccess(current) == FmdxGuestAccess.Denied ? "This receiver does not allow guest tuning." :
                    current != null && playback.Active ? "Waiting for this receiver to start…" : "Play this receiver to tune it.", false);
                return;
            }
            if (tuning != null) return;
            Report("Reading frequency…", false);
            tuning = new MobileReceiverTuning(current, () => CanTune(current), Report, ReportAudioMode, TuneHaptic);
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

    private static bool IsEditorTextEvent(global::Android.Views.Accessibility.AccessibilityEvent? notification) =>
        notification?.EventType is global::Android.Views.Accessibility.EventTypes.ViewTextChanged or
            global::Android.Views.Accessibility.EventTypes.ViewTextSelectionChanged;

    private sealed class TuningFrequencyEntry(Android.Content.Context context) : EditText(context)
    {
        private bool showingTunedValue;

        internal void ShowTunedValue(string value)
        {
            if (Text == value) return;
            // This edit mirrors the wheel. The wheel already exposes the new value.
            showingTunedValue = true;
            try { Text = value; }
            finally { showingTunedValue = false; }
        }

        public override void SendAccessibilityEventUnchecked(global::Android.Views.Accessibility.AccessibilityEvent? notification)
        {
            if (!showingTunedValue || !IsEditorTextEvent(notification))
                base.SendAccessibilityEventUnchecked(notification);
        }
    }

    private sealed class TunePicker : NumberPicker
    {
        private readonly string label;
        private const int DragSpeechSettleMilliseconds = 150;
        private Java.Lang.Runnable? announceSelection;
        private EditText? formattedValue;
        private bool dragged;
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
            Scroll += (_, args) =>
            {
                if (args.ScrollState != NumberPickerScrollState.Idle)
                {
                    dragged = true;
                    if (announceSelection != null) RemoveCallbacks(announceSelection);
                    return;
                }
                if (!dragged) return;
                dragged = false;
                announceSelection ??= new Java.Lang.Runnable(() =>
                {
                    if (HasWindowFocus && Context?.GetSystemService(Android.Content.Context.AccessibilityService)
                        is global::Android.Views.Accessibility.AccessibilityManager { IsTouchExplorationEnabled: true })
                        AnnounceForAccessibility(FormatValue(Value));
                });
                PostDelayed(announceSelection, DragSpeechSettleMilliseconds);
            };
        }

        internal void FormatWheel()
        {
            SetFormatter(new WheelFormatter(this));
            if (formattedValue == null)
            {
                for (int index = 0; index < ChildCount; index++)
                {
                    if (GetChildAt(index) is not EditText input) continue;
                    // Keep the native centre label. NumberPicker's input filter otherwise strips units.
                    input.SetFilters([]);
                    formattedValue = input;
                    break;
                }
            }
            UpdateAccessibleValue();
        }

        private sealed class WheelFormatter(TunePicker picker) : Java.Lang.Object, IFormatter
        {
            public string Format(int value) => picker.FormatValue(value);
        }

        private string SpokenValue() => $"{FormatValue(Value)}, {Value - MinValue + 1} of {MaxValue - MinValue + 1}";

        // Expose the wheel as one adjustable control, including its name and the current value.
        public override AccessibilityNodeProvider? AccessibilityNodeProvider => null;
        public override void AddChildrenForAccessibility(IList<View>? children) { }

        protected override bool DispatchHoverEvent(MotionEvent? motion)
        {
            if (motion == null) return false;
            // NumberPicker's hover dispatcher assumes virtual children. This wheel exposes only the host view.
            OnHoverEvent(motion);
            return true;
        }

        public override bool OnRequestSendAccessibilityEvent(View? child, global::Android.Views.Accessibility.AccessibilityEvent? notification) =>
            !IsEditorTextEvent(notification) && base.OnRequestSendAccessibilityEvent(child, notification);

        internal void UpdateAccessibleValue()
        {
            if (formattedValue != null) formattedValue.Text = FormatValue(Value);
            string value = SpokenValue();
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
