using Android.App;
using Android.Content;
using Android.Views;
using Android.Widget;
using AndroidX.Core.Content.PM;
using RecyclerView = AndroidX.RecyclerView.Widget.RecyclerView;
using ViewPager2 = AndroidX.ViewPager2.Widget.ViewPager2;
using static Android.Views.ViewGroup;

namespace StreamSift.Mobile;

public sealed partial class MainActivity
{
    private ImageView? panelCover;
    private TextView? panelStatus;
    private Button? panelPrevious, panelNext;
    private ImageButton? panelPlay;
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
        var panel = PanelContent();
        var adapter = new LibraryPageAdapter(this);
        var tabs = new RadioGroup(this) { Orientation = Orientation.Horizontal };
        var searches = new RadioButton(this) { Text = "Searches", Id = View.GenerateViewId() };
        var podcasts = new RadioButton(this) { Text = "Podcasts", Id = View.GenerateViewId() };
        tabs.AddView(searches);
        tabs.AddView(podcasts);
        panel.AddView(tabs);
        var pager = new ViewPager2(this) { Adapter = adapter, OffscreenPageLimit = 1 };
        panel.AddView(pager, new LinearLayout.LayoutParams(LayoutParams.MatchParent, 0, 1));

        var searchesPage = adapter.Searches;
        var podcastsPage = adapter.Podcasts;
        var addFeed = Button("Add Feed", () => { });
        podcastsPage.InsertAction(addFeed);
        var unsubscribe = Button("Unsubscribe", () => { });
        podcastsPage.InsertAction(unsubscribe);
        var clear = Button("Clear Recent Searches", () => { });
        searchesPage.InsertAction(clear);

        string[] entries = [];
        PodcastShow[] subscribed = [];
        void Reload()
        {
            entries = preferences.History();
            subscribed = playback.Store.ReadSubscriptions();
            searchesPage.Load(entries);
            podcastsPage.Load(subscribed.Select(item =>
                item.Publisher is { } publisher ? $"{item.Title}, {publisher}" : item.Title).ToArray());
            clear.Enabled = entries.Length > 0;
            unsubscribe.Enabled = subscribed.Length > 0;
        }

        Reload();
        pager.SetCurrentItem(preferences.ShowPodcasts ? LibraryPageAdapter.PodcastsPage : LibraryPageAdapter.SearchesPage, false);
        tabs.Check(preferences.ShowPodcasts ? podcasts.Id : searches.Id);
        var listener = new LibraryPageChangeCallback(page =>
        {
            bool showPodcasts = page == LibraryPageAdapter.PodcastsPage;
            preferences.ShowPodcasts = showPodcasts;
            tabs.Check(showPodcasts ? podcasts.Id : searches.Id);
        });
        pager.RegisterOnPageChangeCallback(listener);
        tabs.CheckedChange += (_, _) =>
        {
            int page = tabs.CheckedRadioButtonId == podcasts.Id ? LibraryPageAdapter.PodcastsPage : LibraryPageAdapter.SearchesPage;
            if (pager.CurrentItem != page) pager.SetCurrentItem(page, true);
        };

        var dialog = OpenPanel("Searches and Podcasts", panel, recent, scroll: false);
        if (dialog.Window is { } window)
            window.SetLayout(LayoutParams.MatchParent, (int)(Resources!.DisplayMetrics!.HeightPixels * 0.8));
        dialog.DismissEvent += (_, _) =>
        {
            pager.UnregisterOnPageChangeCallback(listener);
            UpdateResultOptionsTitle();
        };
        searchesPage.Rows.ItemClick += (_, args) =>
        {
            dialog.Dismiss();
            _ = SearchFor(entries[args.Position]);
        };
        podcastsPage.Rows.ItemClick += (_, args) =>
        {
            dialog.Dismiss();
            OpenSubscribedPodcast(subscribed[args.Position]);
        };
        addFeed.Click += (_, _) => ShowAddPodcastFeed(Reload);
        unsubscribe.Click += (_, _) =>
        {
            var choices = subscribed;
            new AlertDialog.Builder(this).SetTitle("Unsubscribe from a Podcast")!
                .SetItems(choices.Select(item => item.Title).ToArray(), (_, args) =>
                {
                    var item = choices[args.Which];
                    new AlertDialog.Builder(this).SetTitle($"Unsubscribe from {item.Title}?")!
                        .SetNegativeButton("Cancel", (_, _) => { })!
                        .SetPositiveButton("Unsubscribe", (_, _) =>
                        {
                            bool changed = playback.Store.UpdateSubscription(item, false);
                            Reload();
                            Toast.MakeText(this, changed ? $"Unsubscribed from {item.Title}." : "Could not update subscriptions.",
                                ToastLength.Short)?.Show();
                        })!.Show();
                })!.SetNegativeButton("Cancel", (_, _) => { })!.Show();
        };
        clear.Click += (_, _) =>
        {
            new AlertDialog.Builder(this).SetTitle("Clear Recent Searches?")!
                .SetMessage("This removes saved searches from this phone.")!
                .SetNegativeButton("Cancel", (_, _) => { })!
                .SetPositiveButton("Clear", (_, _) =>
                {
                    preferences.ClearHistory();
                    playback.Store.ClearResults();
                    resultsId = Guid.Empty;
                    focused = null;
                    SaveBrowse();
                    Reload();
                })!.Show();
        };
    }

    private void ShowAddPodcastFeed(Action reload, string? previousAddress = null)
    {
        var fields = PanelContent();
        var field = new EditText(this)
        {
            Text = previousAddress,
            Hint = "Podcast Feed Address",
            InputType = global::Android.Text.InputTypes.ClassText | global::Android.Text.InputTypes.TextVariationUri
        };
        field.SetSingleLine(true);
        fields.AddView(field);
        new AlertDialog.Builder(this).SetTitle("Add Podcast Feed")!
            .SetMessage(PodcastFeedSubscription.AddressHelp)!
            .SetView(fields)!
            .SetNegativeButton("Cancel", (_, _) => { })!
            .SetPositiveButton("Subscribe", (sender, args) =>
            {
                if (PodcastFeedSubscription.TryAddress(field.Text, out var feed))
                    _ = AddPodcastFeedAsync(feed, reload);
                else
                    ShowPodcastFeedMessage(PodcastFeedSubscription.AddressHelp, reload, field.Text);
            })!.Show();
    }

    private async Task AddPodcastFeedAsync(Uri feed, Action reload)
    {
        using var check = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        bool cancelled = false;
        void Cancel()
        {
            cancelled = true;
            check.Cancel();
        }
        var spinner = new ProgressBar(this);
        var progress = new AlertDialog.Builder(this).SetTitle("Checking Podcast Feed")!
            .SetView(spinner)!
            .SetNegativeButton("Cancel", (_, _) => Cancel())!.Show()!;
        progress.CancelEvent += (_, _) => Cancel();
        PodcastShow? podcast = null;
        try { podcast = await PodcastFeedSubscription.ReadAsync(feed, check.Token); }
        catch (Exception error) when (error is OperationCanceledException or HttpRequestException or IOException) { }
        if (cancelled || IsFinishing || IsDestroyed) return;
        progress.Dismiss();
        if (podcast == null || check.IsCancellationRequested)
        {
            ShowPodcastFeedMessage(PodcastFeedSubscription.InvalidFeed, reload, feed.AbsoluteUri);
            return;
        }
        if (playback.Store.ReadSubscriptions().Any(entry => entry.Feed == feed))
        {
            ShowPodcastFeedMessage($"Already subscribed to {podcast.Title}.", reload);
            return;
        }
        if (!playback.Store.UpdateSubscription(podcast, true))
        {
            ShowPodcastFeedMessage("Could not update subscriptions.", reload);
            return;
        }
        reload();
        Toast.MakeText(this, $"Subscribed to {podcast.Title}.", ToastLength.Short)?.Show();
    }

    private void ShowPodcastFeedMessage(string message, Action reload, string? previousAddress = null)
    {
        var dialog = new AlertDialog.Builder(this).SetTitle("Add Podcast Feed")!
            .SetMessage(message)!
            .SetPositiveButton("OK", (_, _) => { })!;
        if (previousAddress != null)
            dialog.SetNeutralButton("Edit Address", (_, _) => ShowAddPodcastFeed(reload, previousAddress));
        dialog.Show();
    }

    private sealed class LibraryPageChangeCallback(Action<int> changed) : ViewPager2.OnPageChangeCallback
    {
        public override void OnPageSelected(int position) => changed(position);
    }

    private sealed class LibraryPageAdapter(MainActivity owner) : RecyclerView.Adapter
    {
        internal const int SearchesPage = 0;
        internal const int PodcastsPage = 1;
        internal LibraryPage Searches { get; } = new(owner, "No recent searches");
        internal LibraryPage Podcasts { get; } = new(owner, "No subscriptions. Use Add Feed or subscribe from podcast results.");
        public override int ItemCount => 2;

        public override RecyclerView.ViewHolder OnCreateViewHolder(ViewGroup parent, int viewType)
        {
            var container = new FrameLayout(owner)
                { LayoutParameters = new RecyclerView.LayoutParams(LayoutParams.MatchParent, LayoutParams.MatchParent) };
            return new PageHolder(container);
        }

        public override void OnBindViewHolder(RecyclerView.ViewHolder holder, int position)
        {
            var container = (ViewGroup)holder.ItemView;
            var page = position == PodcastsPage ? Podcasts : Searches;
            container.RemoveAllViews();
            if (page.Container.Parent is ViewGroup previous) previous.RemoveView(page.Container);
            container.AddView(page.Container, LayoutParams.MatchParent, LayoutParams.MatchParent);
        }

        private sealed class PageHolder(View container) : RecyclerView.ViewHolder(container);
    }

    private sealed class LibraryPage
    {
        private readonly MainActivity owner;
        private readonly LinearLayout actions;
        private readonly TextView empty;
        internal LinearLayout Container { get; }
        internal ListView Rows { get; }

        internal LibraryPage(MainActivity owner, string description)
        {
            this.owner = owner;
            Container = owner.Column();
            actions = new LinearLayout(owner) { Orientation = Orientation.Horizontal };
            Container.AddView(actions);
            empty = owner.Text(description);
            Container.AddView(empty);
            Rows = new ListView(owner) { FastScrollEnabled = true, VerticalScrollBarEnabled = true };
            Container.AddView(Rows, new LinearLayout.LayoutParams(LayoutParams.MatchParent, 0, 1));
        }

        internal void InsertAction(Button action) =>
            actions.AddView(action, new LinearLayout.LayoutParams(0, LayoutParams.WrapContent, 1));

        internal void Load(string[] labels)
        {
            Rows.Adapter = new ArrayAdapter<string>(owner, global::Android.Resource.Layout.SimpleListItem1, labels);
            Rows.Visibility = labels.Length > 0 ? ViewStates.Visible : ViewStates.Gone;
            empty.Visibility = labels.Length > 0 ? ViewStates.Gone : ViewStates.Visible;
        }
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
        if (podcastBrowse is { Shows.Count: > 1 })
            content.AddView(Button("Choose Another Podcast", () =>
            {
                dialog?.Dismiss();
                _ = ChooseAnotherPodcastAsync();
            }));
        if (SubscriptionAction() is { } subscription)
            content.AddView(Button(subscription.Title, () =>
            {
                dialog?.Dismiss();
                subscription.Apply();
            }));
        content.AddView(Button("Reset Filters and Sort", () =>
        {
            dialog?.Dismiss();
            ApplySelection(defaultView);
        }));
        dialog = new AlertDialog.Builder(this).SetTitle("Filter and Sort")!.SetView(Scroll(content))!
            .SetNeutralButton("Refresh Results", (_, _) => _ = RefreshResultsAsync())!
            .SetNegativeButton("Cancel", (_, _) => { })!
            .SetPositiveButton("Apply", (_, _) =>
                ApplySelection(new ResultView(formatIndex == 0 ? null : formats[formatIndex], orders[orderIndex])))!.Show();

        void ApplySelection(ResultView selected)
        {
            bool orderChanged = selected.Order != view.Order;
            view = selected;
            ApplyResults();
            var first = orderChanged ? rows.FirstOrDefault() : null;
            if (first != null)
                focused = SessionStore.CanSave(first) ? first.Url : null;
            else if (!rows.Any(row => row.Url == focused))
                focused = rows.FirstOrDefault(SessionStore.CanSave)?.Url;
            SaveBrowse();
            FocusResult(first?.Url ?? focused);
        }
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
#if !STREAMSIFT_GOOGLE_PLAY
        AddHeading(content, "App Updates");
        content.AddView(Switch("Check for updates at startup", preferences.CheckForUpdatesAtStartup,
            enabled => preferences.CheckForUpdatesAtStartup = enabled));
        content.AddView(Button("Check for Updates", () => _ = CheckForUpdateAsync()));
#endif
        AddHeading(content, "Support StreamSift");
        content.AddView(Button("Donate", () =>
            OpenWebPage("https://onj.me/donate")));
        AddHeading(content, "About");
        AddAbout(content);
        content.AddView(Button("Privacy", () => {
            var dialog = new AlertDialog.Builder(this).SetTitle("Privacy")!
                .SetMessage(PrivacyNotice.Text)!.SetPositiveButton("Back", (_, _) => { })!;
#if STREAMSIFT_GOOGLE_PLAY
            dialog.SetNeutralButton("Privacy Policy", (_, _) => OpenWebPage(PrivacyNotice.PolicyUrl));
#endif
            dialog.Show();
        }));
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

    private void ShowNowPlaying(View returnFocus, Func<bool>? returnFromTune = null)
    {
        if (panelStatus != null) return;
        var content = PanelContent();
        panelPrevious = Button("Previous", playback.Previous);
        panelPlay = PlaybackButton();
        panelNext = Button("Next", playback.Next);
        content.AddView(Bar(panelPrevious, panelPlay, panelNext));
        panelStatus = Text("");
        content.AddView(panelStatus);
        var castButton = Button("Cast", () => playback.ChooseCast(this));
        content.AddView(castButton);
        panelFavourite = Button("Add to Favourites", SaveNowPlayingFavourite);
        content.AddView(panelFavourite);
        var randomFromQueue = Button("Play Random", () =>
            playback.PlayRandomFromQueue(row => Announce($"Playing {preferences.DisplayName(row.Name)}")));
        content.AddView(randomFromQueue);
        panelCover = new ImageView(this) { ImportantForAccessibility = ImportantForAccessibility.No };
        panelCover.SetScaleType(ImageView.ScaleType.FitCenter);
        content.AddView(panelCover, new LinearLayout.LayoutParams(LayoutParams.MatchParent,
            (int)(132 * Resources!.DisplayMetrics!.Density)));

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
        var fileOptions = Column();
        fileOptions.AddView(Switch("Repeat current file", preferences.RepeatFile, value => preferences.RepeatFile = value));
        fileOptions.AddView(Switch("Auto-advance files", preferences.AutoAdvance, value => preferences.AutoAdvance = value));
        content.AddView(fileOptions);
        void RefreshQueueOptions()
        {
            castButton.Text = CastStation.ButtonLabel(playback.CastDeviceName);
            castButton.Visibility = playback.Casting || CastStation.ContentType(playback.Current) != null || CastStation.CanCheck(playback.Current) ? ViewStates.Visible : ViewStates.Gone;
            volume.Enabled = !playback.Casting;
            randomFromQueue.Visibility = playback.CanRandom ? ViewStates.Visible : ViewStates.Gone;
            fileOptions.Visibility = playback.Current?.IsTrack == true ? ViewStates.Visible : ViewStates.Gone;
        }

        var dialog = OpenPanel("Now Playing", content, returnFocus, handleDismiss: returnFromTune);
        if (tuningDialogs.Count > 0) TrackTuning(dialog);
        playback.Changed += RefreshQueueOptions;
        RefreshQueueOptions();
        dialog.DismissEvent += (_, _) =>
        {
            playback.Changed -= RefreshQueueOptions;
            if (refreshPanel != null) main.RemoveCallbacks(refreshPanel);
            refreshPanel = null;
            panelCover = null;
            panelStatus = null;
            panelFavourite = null;
            panelSpeed = panelCommentButton = null;
            panelComment = null;
            panelCommentTrack = null;
            panelPrevious = panelNext = null;
            panelPlay = null;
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
        if (panelCover != null)
        {
            panelCover.SetImageBitmap(playback.Cover);
            panelCover.Visibility = playback.Cover == null ? ViewStates.Gone : ViewStates.Visible;
        }
        if (panelStatus.Text != description) panelStatus.Text = description;
        panelPrevious.Enabled = playback.CanPrevious;
        panelPlay.Enabled = playback.Current != null;
        UpdatePlaybackButton(panelPlay);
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
        if (entry == null || !SessionStore.CanSave(entry)) return;
        bool add = !playback.Store.IsFavourite(entry);
        if (!playback.SetFavourite(entry, add))
            Toast.MakeText(this, "Favourites could not be saved.", ToastLength.Short)?.Show();
        else Announce(add ? "Added to Favourites." : "Removed from Favourites.");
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
        string label = saved ? "Remove from Favourites" : "Add to Favourites";
        if (panelFavourite.Text != label) panelFavourite.Text = label;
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
        string closeTitle = "Done", Func<bool>? handleDismiss = null)
    {
        var builder = new AlertDialog.Builder(this).SetTitle(title)!.SetView(scroll ? Scroll(contents) : contents)!;
        if (showDone) builder.SetPositiveButton(closeTitle, (_, _) => { });
        var dialog = builder.Show()!;
        dialog.DismissEvent += (_, _) =>
        {
            if (handleDismiss?.Invoke() != true) RestorePanelFocus(returnFocus);
        };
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
