using Android.App;
using Android.Content;
using Android.Views;
using Android.Widget;
using AndroidX.Core.Content.PM;
using static Android.Views.ViewGroup;

namespace StreamSift.Mobile;

public sealed partial class MainActivity
{
    private TextView? panelStatus;
    private Button? panelPrevious, panelPlay, panelNext;
    private Button? panelFavourite;
    private LinearLayout? seekControls;
    private SeekBar? position;
    private bool trackingPosition;
    private Action? refreshPanel;
    private Button? panelSpeed, panelCommentButton;
    private TextView? panelComment;
    private Uri? panelCommentTrack;

    private void ShowHistory()
    {
        var entries = preferences.History();
        var dialog = new AlertDialog.Builder(this).SetTitle("Recent Searches")!
            .SetNegativeButton("Close", (_, _) => { })!;
        if (entries.Length == 0)
            dialog.SetMessage("No recent searches");
        else
        {
            dialog.SetItems(entries, (_, args) => _ = SearchFor(entries[args.Which]));
            dialog.SetNeutralButton("Clear", (_, _) => new AlertDialog.Builder(this).SetTitle("Clear Recent Searches?")!
                .SetMessage("This removes saved searches from this phone.")!
                .SetNegativeButton("Cancel", (_, _) => { })!
                .SetPositiveButton("Clear", (_, _) =>
                {
                    preferences.ClearHistory();
                    playback.Store.ClearResults();
                    resultsId = Guid.Empty;
                    focused = null;
                    SaveBrowse();
                })!.Show());
        }
        dialog.Show();
    }

    private void ShowOptions()
    {
        var content = PanelContent();
        var formats = ResultView.Formats(found).Prepend("All formats").ToArray();
        var orders = ResultView.AvailableOrders(found, podcastHistory: true);
        bool hasFiles = found.Any(row => row.IsTrack);
        string[] orderNames = orders.Select(order => ResultView.OrderLabel(order, hasFiles)).ToArray();
        int formatIndex = Math.Max(0, Array.IndexOf(formats, view.Format));
        int orderIndex = Math.Max(0, Array.IndexOf(orders, view.Order));
        var format = Button($"Format, {formats[formatIndex]}", () => { });
        var sort = Button($"Sort by, {orderNames[orderIndex]}", () => { });
        format.Click += (_, _) => Choose("Format", formats, formatIndex, chosen =>
        {
            formatIndex = chosen;
            format.Text = $"Format, {formats[chosen]}";
        });
        sort.Click += (_, _) => Choose("Sort by", orderNames, orderIndex, chosen =>
        {
            orderIndex = chosen;
            sort.Text = $"Sort by, {orderNames[chosen]}";
        });
        content.AddView(format);
        content.AddView(sort);
        AlertDialog? dialog = null;
        if (podcastBrowse != null)
            content.AddView(Button("Choose Another Podcast", () =>
            {
                dialog?.Dismiss();
                _ = ChooseAnotherPodcastAsync();
            }));
        dialog = new AlertDialog.Builder(this).SetTitle("Filter and Sort")!.SetView(Scroll(content))!
            .SetNeutralButton("Refresh Results", (_, _) => _ = RefreshResultsAsync())!
            .SetNegativeButton("Cancel", (_, _) => { })!
            .SetPositiveButton("Apply", (_, _) =>
            {
                var order = orders[orderIndex];
                bool orderChanged = order != view.Order;
                view = new ResultView(formatIndex == 0 ? null : formats[formatIndex], order);
                ApplyResults();
                var first = orderChanged ? rows.FirstOrDefault() : null;
                if (first != null)
                    focused = SessionStore.CanSave(first) ? first.Url : null;
                else if (!rows.Any(row => row.Url == focused))
                    focused = rows.FirstOrDefault(SessionStore.CanSave)?.Url;
                SaveBrowse();
                FocusResult(first?.Url ?? focused);
            })!.Show();
    }

    private void Choose(string title, string[] choices, int selected, Action<int> apply)
    {
        var dialog = new AlertDialog.Builder(this).SetTitle(title)!
            .SetSingleChoiceItems(choices, selected, (Android.Content.IDialogInterfaceOnClickListener?)null)!
            .SetNegativeButton("Cancel", (_, _) => { })!
            .Create()!;
        dialog.Show();
        dialog.ListView!.ItemClick += (_, args) =>
        {
            apply(args.Position);
            dialog.Dismiss();
        };
    }

    private void ShowSettings()
    {
        var content = PanelContent();
        content.AddView(Button("Open Manual", () => OpenWebPage(MobileAbout.ManualUrl)));
        AddHeading(content, "Search Feedback");
        content.AddView(Text("Choose how StreamSift signals search progress and results."));
        content.AddView(Switch("Search sounds", preferences.Sounds, enabled =>
        {
            preferences.Sounds = enabled;
            if (enabled) PlayCue(Resource.Raw.done);
        }));
        content.AddView(Switch("Search haptics", preferences.Haptics, enabled =>
        {
            preferences.Haptics = enabled;
            if (enabled) Pulse();
        }));
        AddHeading(content, "Playback");
        content.AddView(Switch("Resume playback on launch", preferences.ResumeOnLaunch, value => preferences.ResumeOnLaunch = value));
        content.AddView(Text("Resume picks up a file at its saved position or rejoins a live stream."));
        content.AddView(Switch("Buffer next item", preferences.BufferNext, value => preferences.BufferNext = value));
        content.AddView(Text("Keeps current audio playing while Previous, Next, or Play Random prepares another item."));
        content.AddView(Switch("Headphone skip for podcasts", preferences.PodcastRemoteSkip, playback.SetPodcastRemoteSkip));
        content.AddView(Text("Makes headphone and system Previous and Next controls seek within the episode."));
        AddSkipInterval(content, "Skip forward", preferences.SkipForwardSeconds, value => preferences.SkipForwardSeconds = value);
        AddSkipInterval(content, "Skip back", preferences.SkipBackwardSeconds, value => preferences.SkipBackwardSeconds = value);
        AddHeading(content, "Display");
        content.AddView(Switch("Landscape visualiser", preferences.LandscapeVisualiser, enabled =>
        {
            preferences.LandscapeVisualiser = enabled;
            UpdateHomePresentation();
        }));
        content.AddView(Text("Turn your phone sideways while listening to show the audio spectrum."));
        string[] appearanceNames = ["System", "Light", "Dark"];
        var appearance = preferences.Appearance;
        content.AddView(Button($"Appearance, {appearanceNames[(int)appearance]}", () =>
            Choose("Appearance", appearanceNames, (int)appearance, chosen =>
            {
                if ((MobileAppearance)chosen == appearance) return;
                preferences.Appearance = (MobileAppearance)chosen;
                main.Post(Recreate);
            })));
        content.AddView(Switch("Show underscores as spaces", preferences.UnderscoresAsSpaces, enabled =>
        {
            playback.SetUnderscoresAsSpaces(enabled);
            adapter.NotifyDataSetChanged();
        }));
        AddHeading(content, "Playlists and Favourites");
        content.AddView(Switch("Automatic favourites backups", FilesPreferences.AutomaticBackups, enabled =>
        {
            FilesPreferences.AutomaticBackups = enabled;
            if (!enabled) return;
            if (FilesPreferences.FilesLocation == null) ChooseFavouriteFolder();
            else FilesPreferences.QueueBackup(playback.Store);
        }));
        content.AddView(Button("Choose Playlists and Favourites Folder", () => ChooseFavouriteFolder()));
        content.AddView(Button("Sync Favourites Now", () => _ = SyncFavouriteFolder()));
        content.AddView(Text("In your chosen folder, drop playlists in Import and find automatic backups in Backups. Choose the same shared folder on each device, then use Sync Favourites Now once. StreamSift checks when you return to the app or open Favourites. Pull down in Favourites to check again."));
        AddHeading(content, "App Updates");
        content.AddView(Switch("Check for updates at startup", preferences.CheckForUpdatesAtStartup,
            enabled => preferences.CheckForUpdatesAtStartup = enabled));
        content.AddView(Button("Check for Updates", () => _ = CheckForUpdateAsync()));
        AddHeading(content, "Support StreamSift");
        content.AddView(Button("Donate", () =>
            OpenWebPage("https://onj.me/donate")));
        AddHeading(content, "About");
        AddAbout(content);
        content.AddView(Button("Privacy", () => new AlertDialog.Builder(this).SetTitle("Privacy")!
            .SetMessage(PrivacyNotice.Text)!.SetPositiveButton("Back", (_, _) => { })!.Show()));
        var panel = OpenPanel("Settings", content, settings, showDone: false);
        settingsOpen = true;
        panel.DismissEvent += (_, _) => settingsOpen = false;
    }

    private void OpenWebPage(string url)
    {
        try { StartActivity(new Intent(Intent.ActionView, global::Android.Net.Uri.Parse(url))); }
        catch (ActivityNotFoundException) { Toast.MakeText(this, "No browser is available.", ToastLength.Short)?.Show(); }
    }

    private void AddAbout(LinearLayout content)
    {
        const string title = "About StreamSift";
        using var package = PackageManager?.GetPackageInfo(PackageName!, global::Android.Content.PM.PackageInfoFlags.MetaData);
        var details = Column();
        details.AddView(Text(MobileAbout.Credit));
        details.AddView(Text($"Version {package?.VersionName ?? "Unknown"}"));
        details.AddView(Text($"Build {(package == null ? "Unknown" : PackageInfoCompat.GetLongVersionCode(package).ToString())}"));
        details.AddView(Button(MobileAbout.CatalogueLabel, () => OpenWebPage(MobileAbout.CatalogueUrl)));
        details.Visibility = ViewStates.Gone;

        var toggle = Button(title, () => details.Visibility =
            details.Visibility == ViewStates.Visible ? ViewStates.Gone : ViewStates.Visible);
        void SetDisclosureState()
        {
            string state = details.Visibility == ViewStates.Visible ? "Expanded" : "Collapsed";
            if (OperatingSystem.IsAndroidVersionAtLeast(30)) toggle.StateDescription = state;
            else toggle.ContentDescription = $"{title}, {state}";
        }
        toggle.Click += (_, _) => SetDisclosureState();
        SetDisclosureState();
        content.AddView(toggle);
        content.AddView(details);
    }

    private void AddSkipInterval(LinearLayout content, string name, int seconds, Action<int> select)
    {
        var label = Text("");
        label.ImportantForAccessibility = ImportantForAccessibility.No;
        var slider = new SeekBar(this)
        {
            Max = MobilePreferences.SkipIntervals.Length - 1,
            Progress = Array.IndexOf(MobilePreferences.SkipIntervals, seconds),
            KeyProgressIncrement = 1
        };
        void UpdateLabel()
        {
            string value = $"{MobilePreferences.SkipIntervals[slider.Progress]} seconds";
            label.Text = $"{name}, {value}";
            SliderText(slider, name, value);
        }
        UpdateLabel();
        slider.ProgressChanged += (_, args) =>
        {
            if (args.FromUser) select(MobilePreferences.SkipIntervals[args.Progress]);
            UpdateLabel();
        };
        content.AddView(label);
        content.AddView(slider);
    }

    private void ShowNowPlaying() => ShowNowPlaying(nowPlaying);

    private void ShowNowPlaying(View returnFocus)
    {
        if (panelStatus != null) return;
        var content = PanelContent();
        panelPrevious = Button("Previous", playback.Previous);
        panelPlay = Button("Play", playback.Toggle);
        panelNext = Button("Next", playback.Next);
        content.AddView(Bar(panelPrevious, panelPlay, panelNext));
        panelStatus = Text("");
        content.AddView(panelStatus);
        panelFavourite = Button("Add to Favourites", SaveNowPlayingFavourite);
        content.AddView(panelFavourite);

        seekControls = Column();
        position = new SeekBar(this) { ContentDescription = "Playback position" };
        position.StartTrackingTouch += (_, _) => trackingPosition = true;
        position.StopTrackingTouch += (_, _) =>
        {
            trackingPosition = false;
            if (position != null) playback.Seek(position.Progress);
        };
        position.ProgressChanged += (_, args) =>
        {
            if (args.FromUser && !trackingPosition) playback.Seek(args.Progress);
        };
        seekControls.AddView(position);
        int backward = preferences.SkipBackwardSeconds;
        int forwardSeconds = preferences.SkipForwardSeconds;
        var back = Button($"Back {backward}s", () => playback.Skip(-backward));
        back.ContentDescription = $"Skip back {backward} seconds";
        var forward = Button($"Forward {forwardSeconds}s", () => playback.Skip(forwardSeconds));
        forward.ContentDescription = $"Skip forward {forwardSeconds} seconds";
        seekControls.AddView(Bar(back, forward));
        content.AddView(seekControls);
        panelSpeed = Button("Playback Speed", ChooseSpeed);
        content.AddView(panelSpeed);
        var comment = Text("");
        panelComment = comment;
        panelCommentButton = Button("Comment", () =>
        {
            comment.Visibility = comment.Visibility == ViewStates.Visible ? ViewStates.Gone : ViewStates.Visible;
            UpdateCommentDisclosure();
        });
        content.AddView(panelCommentButton);
        content.AddView(comment);
        comment.Visibility = ViewStates.Gone;

        var volume = new SeekBar(this) { Max = 100, Progress = (int)Math.Round(preferences.Volume * 100) };
        SliderText(volume, "Playback volume", $"{volume.Progress} percent");
        volume.ProgressChanged += (_, args) =>
        {
            if (args.FromUser) playback.SetVolume(args.Progress / 100f);
            SliderText(volume, "Playback volume", $"{args.Progress} percent");
        };
        var label = Text("Playback Volume");
        label.ImportantForAccessibility = ImportantForAccessibility.No;
        content.AddView(label);
        content.AddView(volume);
        content.AddView(Switch("Repeat current file", preferences.RepeatFile, value => preferences.RepeatFile = value));
        content.AddView(Switch("Auto-advance files", preferences.AutoAdvance, value => preferences.AutoAdvance = value));

        var dialog = OpenPanel("Now Playing", content, returnFocus);
        dialog.DismissEvent += (_, _) =>
        {
            if (refreshPanel != null) main.RemoveCallbacks(refreshPanel);
            refreshPanel = null;
            panelStatus = null;
            panelFavourite = null;
            panelSpeed = panelCommentButton = null;
            panelComment = null;
            panelCommentTrack = null;
            panelPrevious = panelPlay = panelNext = null;
            seekControls = null;
            position = null;
            trackingPosition = false;
        };
        refreshPanel = () =>
        {
            UpdatePanel();
            if (refreshPanel != null) main.PostDelayed(refreshPanel, 500);
        };
        UpdatePanel();
        main.PostDelayed(refreshPanel, 500);
    }

    private void UpdatePanel()
    {
        if (panelStatus == null || panelPrevious == null || panelPlay == null || panelNext == null ||
            seekControls == null || position == null) return;
        string description = playback.DisplayTitle is { } title
            ? $"{playback.State} {title}" : "Nothing playing";
        if (playback.TrackInfo?.Details is { } details) description += $"\n{details}";
        if (panelStatus.Text != description) panelStatus.Text = description;
        panelPrevious.Enabled = playback.CanPrevious;
        panelPlay.Enabled = playback.Current != null;
        panelPlay.Text = playback.Active ? "Pause" : "Play";
        panelNext.Enabled = playback.CanNext;
        UpdateNowPlayingFavourite();
        UpdateTrackOptions();
        int duration = playback.Duration;
        seekControls.Visibility = duration > 0 ? ViewStates.Visible : ViewStates.Gone;
        if (duration <= 0 || trackingPosition) return;
        position.Max = duration;
        position.Progress = Math.Min(playback.Position, duration);
        SliderText(position, "Playback position", $"{TimeLabel(position.Progress)} of {TimeLabel(duration)}");
    }

    private void SaveNowPlayingFavourite()
    {
        var entry = playback.Current;
        if (entry == null || !SessionStore.CanSave(entry) || playback.Store.IsFavourite(entry)) return;
        if (!playback.SetFavourite(entry, true))
            Toast.MakeText(this, "Favourites could not be saved.", ToastLength.Short)?.Show();
        UpdateNowPlayingFavourite();
    }

    private void UpdateNowPlayingFavourite()
    {
        if (panelFavourite == null) return;
        var entry = playback.Current;
        bool available = entry != null && SessionStore.CanSave(entry);
        panelFavourite.Visibility = available ? ViewStates.Visible : ViewStates.Gone;
        if (entry == null || !available) return;
        bool saved = playback.Store.IsFavourite(entry);
        string label = saved ? "In Favourites" : "Add to Favourites";
        if (panelFavourite.Text != label) panelFavourite.Text = label;
        if (panelFavourite.Enabled != !saved) panelFavourite.Enabled = !saved;
    }

    private void ChooseSpeed()
    {
        if (playback.Current?.IsTrack != true) return;
        var values = PlaybackSpeed.Options.ToArray();
        float current = playback.State == TransportState.Playing ? playback.EffectiveSpeed : preferences.Speed;
        Choose("Playback Speed", values.Select(PlaybackSpeed.Label).ToArray(), Array.IndexOf(values, current), chosen =>
        {
            if (!playback.SetSpeed(values[chosen]))
                Toast.MakeText(this, "This playback speed is unavailable.", ToastLength.Short)?.Show();
            UpdatePanel();
        });
    }

    private void UpdateTrackOptions()
    {
        if (panelSpeed == null || panelCommentButton == null || panelComment == null) return;
        var item = playback.Current;
        panelSpeed.Visibility = item?.IsTrack == true ? ViewStates.Visible : ViewStates.Gone;
        float rate = playback.State == TransportState.Playing ? playback.EffectiveSpeed : preferences.Speed;
        string title = $"Playback Speed · {PlaybackSpeed.Label(rate)}";
        if (panelSpeed.Text != title) panelSpeed.Text = title;
        var comment = playback.TrackInfo?.Comment;
        panelCommentButton.Visibility = comment == null ? ViewStates.Gone : ViewStates.Visible;
        if (panelCommentTrack != item?.Url || panelComment.Text != (comment ?? ""))
        {
            panelCommentTrack = item?.Url;
            panelComment.Text = comment ?? "";
            panelComment.Visibility = ViewStates.Gone;
            UpdateCommentDisclosure();
        }
    }

    private void UpdateCommentDisclosure()
    {
        if (panelCommentButton == null || panelComment == null) return;
        string state = panelComment.Visibility == ViewStates.Visible ? "Expanded" : "Collapsed";
        if (OperatingSystem.IsAndroidVersionAtLeast(30)) panelCommentButton.StateDescription = state;
        else panelCommentButton.ContentDescription = $"Comment, {state}";
    }

    private static string TimeLabel(int milliseconds)
    {
        var time = TimeSpan.FromMilliseconds(milliseconds);
        return time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss") : time.ToString(@"m\:ss");
    }

    private static void SliderText(SeekBar slider, string label, string value)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            slider.ContentDescription = label;
            if (slider.StateDescription != value) slider.StateDescription = value;
        }
        else
            slider.ContentDescription = $"{label}, {value}";
    }

    private AlertDialog OpenPanel(string title, View contents, View returnFocus, bool showDone = true, bool scroll = true,
        string closeTitle = "Done")
    {
        var builder = new AlertDialog.Builder(this).SetTitle(title)!.SetView(scroll ? Scroll(contents) : contents)!;
        if (showDone) builder.SetPositiveButton(closeTitle, (_, _) => { });
        var dialog = builder.Show()!;
        dialog.DismissEvent += (_, _) => RestorePanelFocus(returnFocus);
        return dialog;
    }

    private void RestorePanelFocus(View control) => control.Post(() =>
    {
        if (!control.HasWindowFocus) return;
        if (TouchExploration)
            control.PerformAccessibilityAction((Android.Views.Accessibility.Action)AccessibilityFocus, null);
        else
            control.RequestFocus();
    });

    private LinearLayout PanelContent()
    {
        var result = Column();
        result.SetPadding(Dp(18), Dp(6), Dp(18), Dp(10));
        return result;
    }

    private ScrollView Scroll(View child)
    {
        var scroll = new ScrollView(this);
        scroll.AddView(child, new LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));
        return scroll;
    }

    private void AddHeading(LinearLayout panel, string label)
    {
        var heading = Text(label, 18);
        heading.SetPadding(0, Dp(10), 0, Dp(4));
        Heading(heading);
        panel.AddView(heading);
    }

    private Switch Switch(string label, bool value, Action<bool> changed)
    {
        var toggle = new Switch(this) { Text = label, Checked = value };
        toggle.SetMinHeight(Dp(48));
        toggle.CheckedChange += (_, args) => changed(args.IsChecked);
        return toggle;
    }
}
