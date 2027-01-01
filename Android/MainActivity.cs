using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Content.Res;
using Android.Media;
using Android.OS;
using Android.Views;
using Android.Views.Accessibility;
using Android.Views.InputMethods;
using Android.Widget;
using OperationCanceledException = System.OperationCanceledException;
using Orientation = Android.Widget.Orientation;
using AndroidX.SwipeRefreshLayout.Widget;
using static Android.Views.ViewGroup;

namespace StreamSift.Mobile;

[Activity(Name = "me.onj.streamsift.MainActivity", Label = "StreamSift", MainLauncher = true,
    Exported = true, LaunchMode = LaunchMode.SingleTop, ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize)]
[IntentFilter(new[] { MainActivity.MediaPlayFromSearch }, Categories = new[] { Intent.CategoryDefault })]
[IntentFilter(new[] { Intent.ActionSend }, Categories = new[] { Intent.CategoryDefault },
    DataMimeTypes = new[] { "audio/x-mpegurl", "audio/mpegurl", "application/x-mpegurl",
        "application/vnd.apple.mpegurl", "audio/x-scpls", "text/x-opml", "application/x-opml+xml", "application/opml+xml" })]
public sealed partial class MainActivity : Activity
{
    internal const string MediaPlayFromSearch = "android.media.action.MEDIA_PLAY_FROM_SEARCH";
    private const int AccessibilityFocus = 64;
    private const int SearchHeartbeatPulseMilliseconds = 22;
    private readonly Handler main = new(Looper.MainLooper!);
    private AndroidPlayback playback = null!;
    private MobilePreferences preferences = null!;
    private EditText address = null!;
    private TextView status = null!;
    private ProgressBar searchIndicator = null!;
    private Button cancel = null!, filter = null!;
    private ImageButton recent = null!, genres = null!, radioReceivers = null!, settings = null!, clearSearch = null!;
    private LinearLayout resultActions = null!;
    private Button previous = null!, next = null!, nowPlaying = null!;
    private ImageButton playPause = null!;
    private ListView list = null!;
    private SwipeRefreshLayout refreshLayout = null!;
    private string? lastSearchInput;
    private (string Query, IReadOnlyList<PodcastShow> Shows, PodcastShow? Selected)? podcastBrowse;
    private ListView? favouritesList;
    private (Uri Url, bool IsTrack)? playingResult;
    private ResultAdapter adapter = null!;
    private Station[] found = [], rows = [];
    private ResultView view, defaultView;
    private Android.Content.Res.ColorStateList? filterBackground, filterText;
    private Guid resultsId;
    private Uri? focused;
    private ImageButton upFolder = null!;
    private ScrollView browseFolders = null!;
    private FolderTrail folderTrail = new();
    private Button? selectedFolder;
    private IReadOnlyList<MediaFolder> folders = [];
    private bool fileIndex;
    private bool firstResume = true;
    private string summary = "";
    private CancellationTokenSource? search;
    private MediaPlayer? cue;
    private bool settingsOpen;

    protected override void AttachBaseContext(Context? context)
    {
        base.AttachBaseContext(context);
        if (context == null) return;
        var mode = new MobilePreferences(context).Appearance;
        if (mode == MobileAppearance.System) return;

        using var configuration = new Configuration
        {
            UiMode = mode == MobileAppearance.Dark ? UiMode.NightYes : UiMode.NightNo
        };
        ApplyOverrideConfiguration(configuration);
    }

    public override Java.Lang.Object? OnRetainNonConfigurationInstance() => new RetainedScreen(this);

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        playback = PlaybackService.For(this);
        preferences = playback.Preferences;
        BuildHome();
        if (savedInstanceState == null)
        {
            _ = DirectoryDiscovery.PrepareRadioBrowserAsync(Path.Combine(CacheDir!.AbsolutePath, "stations"));
            _ = Task.Run(FrequencyDirectory.CheckForUpdates);
        }
        if (LastNonConfigurationInstance is RetainedScreen retained)
        {
            address.Text = retained.Query;
            found = retained.Found;
            view = retained.View;
            defaultView = retained.DefaultView;
            resultsId = retained.ResultsId;
            focused = retained.Focused;
            folderTrail = retained.Trail;
            folders = retained.Folders;
            ShowFolders();
            fileIndex = retained.FileIndex;
            summary = retained.Summary;
            ApplyResults();
            firstResume = false;
            if (retained.SettingsOpen) settings.Post(ShowSettings);
            else if (focused != null) list.Post(() => FocusResult(focused));
        }
        else RestoreResults();
        playback.Changed += UpdatePlayback;
        playback.Paused += CloseTuning;
        playback.PodcastCompleted += UpdatePlayedEpisode;
        playback.FavouritesChanged += RefreshOpenedFavourites;
        playback.RevealRelativeItem += ScrollToPlayingRow;
        playback.Failed += Announce;
        playback.CastConnected += Announce;
        _ = playback.RestoreLegacyFmQueueAsync(fmCatalogue);
        UpdatePlayback();
        if (savedInstanceState == null && LastNonConfigurationInstance == null) HandleIncomingMedia(Intent);
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        HandleIncomingMedia(intent);
    }

    private void HandleIncomingMedia(Intent? intent)
    {
        if (intent?.Action == MediaPlayFromSearch)
        {
            string? query = intent.GetStringExtra(SearchManager.Query);
            main.Post(() => playback.PlayFromVoice(query));
        }
        else if (intent?.Action == Intent.ActionSend)
            OfferSharedFavouritePlaylist(intent);
    }

    // Theme changes recreate the activity. Keep transient queries and results in memory.
    private sealed class RetainedScreen(MainActivity activity) : Java.Lang.Object
    {
        internal readonly string? Query = activity.address.Text;
        internal readonly Station[] Found = activity.found;
        internal readonly ResultView View = activity.view;
        internal readonly ResultView DefaultView = activity.defaultView;
        internal readonly Guid ResultsId = activity.resultsId;
        internal readonly Uri? Focused = activity.focused;
        internal readonly FolderTrail Trail = activity.folderTrail;
        internal readonly IReadOnlyList<MediaFolder> Folders = activity.folders;
        internal readonly bool FileIndex = activity.fileIndex;
        internal readonly string Summary = activity.summary;
        internal readonly bool SettingsOpen = activity.settingsOpen;
    }

    protected override void OnResume()
    {
        base.OnResume();
        homeVisible = true;
        UpdateHomePresentation();
        UpdatePlaybackTools();
        if (FilesPreferences.TakeBackupFailure()) Announce("Could not save a favourites backup. Check your Files folder.");
        _ = RefreshFavouriteFiles();
        if (!firstResume) return;
        firstResume = false;
        list.Post(() =>
        {
            if (focused != null) FocusResult(focused);
            playback.ResumeOnLaunch();
#if !STREAMSIFT_GOOGLE_PLAY
            if (preferences.CheckForUpdatesAtStartup) _ = CheckForUpdateAsync(automatic: true);
#endif
        });
    }

    protected override void OnPause()
    {
        homeVisible = false;
        RefreshSpectrumCapture();
#if !STREAMSIFT_GOOGLE_PLAY
        startupUpdateOperation?.Cancel();
        updateOperation?.Cancel();
#endif
        playback.Checkpoint();
        base.OnPause();
    }

    protected override void OnDestroy()
    {
        SetFolderBack(false);
        favouriteImporter?.Dispose();
        search?.Cancel();
#if !STREAMSIFT_GOOGLE_PLAY
        transfer?.Cancel();
        startupUpdateOperation?.Cancel();
        updateOperation?.Cancel();
        if (pendingFile is { } file) RemoveDownload(Path.GetDirectoryName(file)!);
#endif
        if (refreshPanel != null) main.RemoveCallbacks(refreshPanel);
        refreshPanel = null;
        playback.Changed -= UpdatePlayback;
        playback.Paused -= CloseTuning;
        playback.PodcastCompleted -= UpdatePlayedEpisode;
        playback.FavouritesChanged -= RefreshOpenedFavourites;
        playback.RevealRelativeItem -= ScrollToPlayingRow;
        playback.Failed -= Announce;
        playback.CastConnected -= Announce;
        cue?.Release();
        cue?.Dispose();
        base.OnDestroy();
    }

    private void BuildHome()
    {
        var root = Column();
        root.SetPadding(Dp(12), 0, Dp(12), Dp(4));
        var title = Text("StreamSift", 22);
        Heading(title);
        title.SetSingleLine(true);
        title.SetAutoSizeTextTypeUniformWithConfiguration(12, 20, 1, (int)Android.Util.ComplexUnitType.Sp);
        title.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        var toolbar = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        toolbar.SetGravity(GravityFlags.CenterVertical);
        // Fit all six actions at their full touch size on compact phones.
        if (Resources!.Configuration!.ScreenWidthDp >= 380)
            toolbar.AddView(title, new LinearLayout.LayoutParams(0, LayoutParams.WrapContent, 1));
        else toolbar.SetGravity(GravityFlags.Center);
        recent = ToolbarButton(Resource.Drawable.toolbar_history, "Searches and Podcasts", ShowHistory);
        genres = ToolbarButton(Resource.Drawable.toolbar_genres, "Genres", ShowGenres);
        radioReceivers = ToolbarButton(Resource.Drawable.toolbar_receivers, "Radio Receivers", () => ShowFmReceivers(radioReceivers));
        settings = ToolbarButton(Resource.Drawable.toolbar_settings, "Settings", ShowSettings);
        favouritesButton = ToolbarButton(Resource.Drawable.toolbar_favourites, "Favourites", ShowFavourites);
        foreach (var control in new[] { recent, favouritesButton, genres, radioReceivers, BuildTimersButton(), settings })
            toolbar.AddView(control, new LinearLayout.LayoutParams(Dp(48), Dp(48)));
        root.AddView(toolbar);
        homeContent = Column();
        resultColumn = Column();
        controlsColumn = Column();
        controlsScroller = new ScrollView(this) { VerticalScrollBarEnabled = false };
        controlsScroller.AddView(controlsColumn);
        homeContent.AddView(resultColumn, new LinearLayout.LayoutParams(LayoutParams.MatchParent, 0, 1));
        homeContent.AddView(controlsScroller, new LinearLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));
        root.AddView(homeContent, new LinearLayout.LayoutParams(LayoutParams.MatchParent, 0, 1));

        address = new EditText(this)
        {
            Hint = "Web address, station, genre or podcast",
            InputType = Android.Text.InputTypes.ClassText | Android.Text.InputTypes.TextVariationUri,
            ImeOptions = ImeAction.Search,
            Text = preferences.History().FirstOrDefault()
        };
        address.SetSingleLine(true);
        address.FocusChange += (_, _) => UpdateHomePresentation();
        address.EditorAction += (_, args) =>
        {
            if (args.ActionId != ImeAction.Search && args.Event?.KeyCode != Keycode.Enter) return;
            args.Handled = true;
            _ = Find();
        };
        cancel = Button("Cancel", () => search?.Cancel());
        cancel.ContentDescription = "Cancel Search";
        clearSearch = ToolbarButton(Resource.Drawable.search_clear, "Clear search", ClearSearchText);
        address.TextChanged += (_, _) => UpdateSearchButtons();
        UpdateSearchButtons();
        filter = Button("Filter and Sort", ShowOptions);
        filterBackground = filter.BackgroundTintList;
        filterText = filter.TextColors;
        random = Button("Play Random", () => playback.PlayRandom(rows, row =>
        {
            if (search == null)
                FocusPlayingRow(list, rows, row, remember: true);
        }));
        var clearResults = Button("Clear", ClearDisplayedResults);
        clearResults.ContentDescription = "Clear Results";
        clearResults.TooltipText = "Clears the displayed and saved results.";
        resultActions = Bar(equalHeights: true, filter, random, clearResults);
        upFolder = ToolbarButton(Resource.Drawable.ic_folder_up, "Up one level", () =>
        {
            if (folders.FirstOrDefault() is { Up: true } parent) OpenFolder(parent);
        });
        upFolder.Visibility = ViewStates.Gone;
        resultActions.AddView(upFolder, 2, new LinearLayout.LayoutParams(Dp(48), Dp(48)) { Gravity = GravityFlags.CenterVertical });
        resultActions.Visibility = ViewStates.Gone;
        resultColumn.AddView(resultActions);
        status = Text("Ready to search");
        status.AccessibilityLiveRegion = AccessibilityLiveRegion.Polite;
        searchIndicator = new ProgressBar(this)
        {
            Indeterminate = true,
            ImportantForAccessibility = ImportantForAccessibility.No,
            Visibility = ViewStates.Gone
        };
        searchStatus = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        searchStatus.SetGravity(GravityFlags.CenterVertical);
        searchStatus.AddView(searchIndicator, new LinearLayout.LayoutParams(Dp(24), Dp(24)) { MarginEnd = Dp(8) });
        searchStatus.AddView(status, new LinearLayout.LayoutParams(0, LayoutParams.WrapContent, 1));
        resultColumn.AddView(searchStatus);
        browseFolders = new ScrollView(this);
        browseFolders.Visibility = ViewStates.Gone;
        resultColumn.AddView(browseFolders);
        list = new ListView(this) { FastScrollEnabled = true, ContentDescription = "Results", ItemsCanFocus = true };
        list.ScrollStateChanged += (_, args) =>
        {
            if (!TouchExploration && args.ScrollState == ScrollState.Idle)
                RememberRow(list.FirstVisiblePosition);
        };
        adapter = new ResultAdapter(this, () => rows, index =>
        {
            RememberRow(index);
            playback.Select(rows, index);
        }, RememberRow);
        list.Adapter = adapter;
        refreshLayout = new SwipeRefreshLayout(this) { Enabled = false };
        refreshLayout.AddView(list, new LayoutParams(LayoutParams.MatchParent, LayoutParams.MatchParent));
        refreshLayout.Refresh += (_, _) => _ = RefreshResultsAsync();
        resultColumn.AddView(refreshLayout, new LinearLayout.LayoutParams(LayoutParams.MatchParent, 0, 1));
        spectrumPanel = new SpectrumPanel(this) { Visibility = ViewStates.Gone };
        resultColumn.AddView(spectrumPanel, new LinearLayout.LayoutParams(LayoutParams.MatchParent, 0, 1));
        searchBar = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        searchBar.SetGravity(GravityFlags.CenterVertical);
        searchBar.AddView(address, new LinearLayout.LayoutParams(0, Dp(52), 1));
        searchBar.AddView(clearSearch, new LinearLayout.LayoutParams(Dp(48), Dp(48)));
        searchBar.AddView(cancel);
        controlsColumn.AddView(searchBar);
        previous = Button("Previous", playback.Previous);
        playPause = PlaybackButton();
        next = Button("Next", playback.Next);
        var playerBar = Column();
        playerBar.SetBackgroundColor(new Android.Graphics.Color(GetColor(Resource.Color.player_surface)));
        playerBar.AddView(Bar(previous, playPause, next));
        nowPlaying = Button("Now Playing", ShowNowPlaying);
        nowPlaying.SetSingleLine(true);
        nowPlaying.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        spectrumSwitch = Button("Show Results", ToggleSpectrumResults);
        spectrumSwitch.Visibility = ViewStates.Gone;
        playerBar.AddView(Bar(nowPlaying, spectrumSwitch, CreateHomeTuneButton()));
        controlsColumn.AddView(playerBar);
        root.FocusableInTouchMode = true;
        var surface = new FrameLayout(this);
        surface.SetFitsSystemWindows(true);
        surface.AddView(root, new FrameLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.MatchParent));
        SetContentView(surface);
        root.RequestFocus();
        Window?.SetSoftInputMode(SoftInput.AdjustResize);
    }

    private void UpdateSearchButtons()
    {
        bool searching = search != null;
        clearSearch.Visibility = !searching && address.Text?.Length > 0 ? ViewStates.Visible : ViewStates.Gone;
        cancel.Visibility = searching ? ViewStates.Visible : ViewStates.Gone;
        genres.Enabled = radioReceivers.Enabled = !searching;
    }

    private void ClearSearchText()
    {
        if (search != null) return;
        address.RequestFocus();
        address.Text = "";
        address.Post(() =>
        {
            if (!address.HasFocus || !address.HasWindowFocus) return;
            if (TouchExploration)
                address.PerformAccessibilityAction((Android.Views.Accessibility.Action)AccessibilityFocus, null);
            (GetSystemService(InputMethodService) as InputMethodManager)?.ShowSoftInput(address, ShowFlags.Implicit);
        });
    }

    private FolderBack? folderBack;

    private sealed class FolderBack(MainActivity owner) : Java.Lang.Object, Android.Window.IOnBackInvokedCallback
    {
        public void OnBackInvoked() => owner.upFolder.PerformClick();
    }

    private void SetFolderBack(bool enabled)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(33) || enabled == (folderBack != null)) return;
        if (enabled)
        {
            folderBack = new FolderBack(this);
            OnBackInvokedDispatcher.RegisterOnBackInvokedCallback(Android.Window.IOnBackInvokedDispatcher.PriorityDefault, folderBack);
        }
        else
        {
            OnBackInvokedDispatcher.UnregisterOnBackInvokedCallback(folderBack!);
            folderBack = null;
        }
    }

    [Obsolete("For Android versions before 13.")]
    public override void OnBackPressed()
    {
        if (upFolder.IsShown) upFolder.PerformClick();
        else base.OnBackPressed();
    }

    private void OpenFolder(MediaFolder folder)
    {
        if (search != null) return;
        address.Text = folder.Url.AbsoluteUri;
        _ = Find(navigation: folder);
    }

    private void ShowFolders()
    {
        browseFolders.RemoveAllViews();
        selectedFolder = null;
        int first = folders.FirstOrDefault()?.Up == true ? 1 : 0;
        if (folders.Count == first) return;
        var items = Column();
        int selected = folderTrail.Selection(folders);
        browseFolders.LayoutParameters = found.Length == 0
            ? new LinearLayout.LayoutParams(LayoutParams.MatchParent, 0, 1)
            : new LinearLayout.LayoutParams(LayoutParams.MatchParent, Dp(Math.Min(3, folders.Count - first) * 48));
        for (int i = first; i < folders.Count; i++)
        {
            var folder = folders[i];
            var item = Button(folder.Name, () => OpenFolder(folder));
            item.ContentDescription = folder.ToString();
            item.SetCompoundDrawablesRelativeWithIntrinsicBounds(Resource.Drawable.ic_folder, 0, 0, 0);
            item.Gravity = GravityFlags.Start | GravityFlags.CenterVertical;
            item.CompoundDrawablePadding = Dp(10);
            if (i == selected) selectedFolder = item;
            items.AddView(item);
        }
        browseFolders.AddView(items);
    }

    private void ClearDisplayedResults()
    {
        if (search != null) return;
        found = rows = [];
        podcastBrowse = null;
        displayedPodcast = null;
        lastSearchInput = null;
        folders = [];
        browseFolders.Visibility = ViewStates.Gone;
        view = defaultView = default;
        resultsId = Guid.Empty;
        focused = null;
        fileIndex = false;
        summary = "";
        refreshLayout.Enabled = false;
        resultActions.Visibility = ViewStates.Gone;
        adapter.NotifyDataSetChanged();
        playback.Store.ClearResults();
        SaveBrowse();
        Announce("Results cleared.");
        RestorePanelFocus(address);
    }

    private void RestoreResults()
    {
        if (playback.Store.ReadResults() is not { } saved || !MobilePreferences.CanRemember(saved.Input)) return;
        address.Text = saved.Input;
        lastSearchInput = saved.Input;
        podcastBrowse = saved.Podcast is { } show ? (saved.Input, [show], show) : null;
        displayedPodcast = saved.Podcast;
        refreshLayout.Enabled = true;
        resultsId = saved.Id;
        found = saved.Stations;
        fileIndex = saved.FileIndex;
        var place = playback.Place;
        defaultView = ResultView.ForSearch(fileIndex, saved.PreferListedOrder || found.All(row => row.IsPodcastEpisode));
        view = place?.ResultsId == saved.Id ? place.View.RetainAvailable(found, fileIndex, podcastHistory: true) : defaultView;
        focused = place?.ResultsId == saved.Id ? place.Focus : null;
        summary = ResultSummary();
        ApplyResults();
        UpdateResultOptionsTitle();
        playback.RestoreQueue(rows);
    }

    private async Task SearchFor(string input)
    {
        if (search != null) return;
        address.Text = input;
        await Find();
    }

    private async Task RefreshResultsAsync()
    {
        if (search != null || lastSearchInput is not { } input)
        {
            refreshLayout.Refreshing = false;
            return;
        }
        refreshLayout.Refreshing = true;
        try { await Find(input, podcastBrowse?.Selected); }
        finally { refreshLayout.Refreshing = false; }
    }

    private async Task Find(string? refreshInput = null, PodcastShow? selectedPodcast = null, MediaFolder? navigation = null)
    {
        if (search != null) return;
        bool refreshing = refreshInput != null && selectedPodcast == podcastBrowse?.Selected;
        bool keepResults = refreshing || selectedPodcast != null;
        string input = refreshInput ?? address.Text?.Trim() ?? "";
        bool byName = SearchSequence.CanSearchStation(input);
        if (selectedPodcast == null && FmdxCatalogue.IsCatalogueAddress(input))
        {
            ShowFmReceivers();
            return;
        }
        bool localReceiver = LocalMedia.TryInput(input, out var local);
        bool byUrl = PublicNetwork.TryInput(input, out var url) || localReceiver;
        if (!byName && !byUrl)
        {
            status.Text = "Enter a public address, station name, call sign or podcast title.";
            return;
        }

        if (!keepResults)
        {
            folders = [];
            podcastBrowse = null;
            displayedPodcast = null;
        }
        if (LandscapeVisualiserAvailable) browseLandscape = true;
        lastSearchInput = input;
        refreshLayout.Enabled = true;
        if (!refreshing)
        {
            (GetSystemService(InputMethodService) as InputMethodManager)?.HideSoftInputFromWindow(address.WindowToken, HideSoftInputFlags.None);
            address.ClearFocus();
        }
        using var operation = new CancellationTokenSource();
        search = operation;
        recent.Enabled = filter.Enabled = random.Enabled = false;
        UpdateSearchButtons();
        UpdateHomePresentation();
        status.Text = refreshing ? "Refreshing results…" : "Searching…";
        searchIndicator.Visibility = ViewStates.Visible;
        Feedback(Resource.Raw.search);
        using var heartbeat = CancellationTokenSource.CreateLinkedTokenSource(operation.Token);
        var heartbeatToken = heartbeat.Token;
        var pulses = SearchHeartbeat.RunAsync(() => main.Post(() =>
        {
            if (!heartbeatToken.IsCancellationRequested && HasWindowFocus && preferences.Haptics)
                Pulse(SearchHeartbeatPulseMilliseconds);
        }), heartbeatToken);
        bool acceptingResults = true;
        bool showedResults = false;
        Action<Station>? verified = keepResults ? null : station => main.Post(() =>
        {
            if (!acceptingResults || search != operation || operation.IsCancellationRequested || station.IsVideo ||
                !CanPlayAudio(station)) return;
            if (showedResults && (list.HasFocus || rows.Any(row => row.Url == station.Url))) return;
            if (!showedResults)
            {
                found = rows = [];
                focused = null;
                resultsId = Guid.Empty;
                fileIndex = false;
                view = ResultView.ForSearch(false);
                status.Text = "Results are ready. Still searching…";
                showedResults = true;
            }
            found = rows = [.. rows, station];
            adapter.NotifyDataSetChanged();
        });
        try
        {
            using var client = PublicNetwork.CreateClient(readStreamTitles: true);
            var sequence = new SearchSequence(client, Path.Combine(CacheDir!.AbsolutePath, "stations"));
            if (navigation != null) folderTrail.Open(navigation);
            var cached = folderTrail.Begin(navigation != null, refreshing);
            var result = cached ?? await Task.Run(async () => selectedPodcast is { } currentShow
                ? await sequence.FindPodcastEpisodesAsync(currentShow.Feed, operation.Token, preferHttpsPlayback: true)
                : byName
                    ? (await sequence.FindStationAsync(input, operation.Token, preferHttpsPlayback: true,
                        includePodcasts: true, listPodcastShows: true, verified: verified, allowHttpRadio: true)).Result
                    : localReceiver
                        ? (await sequence.FindAsync(local.AbsoluteUri, SearchMethod.Passive, fallback: false, operation.Token)).Result
                        : (await sequence.FindAsync(url.AbsoluteUri, SearchMethod.Passive, fallback: true, operation.Token,
                            verified: verified, allowBrowser: false)).Result, operation.Token);
            acceptingResults = false;
            operation.Token.ThrowIfCancellationRequested();
            if (result.PodcastShows.Count != 0)
            {
                heartbeat.Cancel();
                searchIndicator.Visibility = ViewStates.Gone;
                podcastBrowse = (input, result.PodcastShows, null);
                selectedPodcast = await PickPodcastAsync(result.PodcastShows, null, operation.Token);
                operation.Token.ThrowIfCancellationRequested();
                if (selectedPodcast == null)
                {
                    status.Text = "Podcast selection cancelled. Previous results kept.";
                    return;
                }
                status.Text = $"Reading episodes for {selectedPodcast.Title}…";
                searchIndicator.Visibility = ViewStates.Visible;
                var selectedFeed = selectedPodcast.Feed;
                result = await Task.Run(() => sequence.FindPodcastEpisodesAsync(selectedFeed, operation.Token,
                    preferHttpsPlayback: true), operation.Token);
                operation.Token.ThrowIfCancellationRequested();
            }
            var audio = result.Stations.Where(CanPlayAudio).ToArray();
            if (keepResults && audio.Length == 0 && (selectedPodcast != null || result.Unreachable > 0 || result.LimitReached))
                throw new HttpRequestException("Refresh returned no results from an incomplete search.");
            if (selectedPodcast != null && podcastBrowse is { } browse)
                podcastBrowse = (browse.Query, browse.Shows, selectedPodcast);
            displayedPodcast = result.Podcast ?? selectedPodcast;
            found = audio;
            folders = folderTrail.Remember(result);
            ShowFolders();
            fileIndex = result.EntryWasFileIndex;
            defaultView = ResultView.ForSearch(fileIndex, result.PreferListedOrder);
            view = refreshing ? view.RetainAvailable(found, fileIndex, podcastHistory: true) : defaultView;
            var keepFocus = refreshing ? focused : null;
            summary = found.Length == 0 && folders.Count == 1 && folders[0].Up && result.ListingNotice != null ?
                result.ListingNotice : found.Length == 0 && folders.Count > 0 ? MediaFolder.Caption(folders) + "." : found.Length == 0
                ? result.ListingNotice ?? "No playable streams or files found."
                : ResultSummary();
            if (selectedPodcast != null) summary = selectedPodcast.Title + ". " + summary;
            if (cached == null) summary += $" Checked {result.Requests} {(result.Requests == 1 ? "address" : "addresses")}.";
            if (result.LimitReached) summary += " " + (result.ListingNotice ?? "Search limit reached.");
            if (navigation == null && !refreshing && (found.Length > 0 || folders.Any(item => !item.Up))) preferences.Remember(input);
            var saved = MobilePreferences.CanRemember(input)
                ? SavedResults.Capture(input, found, fileIndex, podcast: displayedPodcast, preferListedOrder: result.PreferListedOrder)
                : null;
            resultsId = saved != null && playback.Store.WriteResults(saved) ? saved.Id : Guid.Empty;
            if (saved == null) playback.Store.ClearResults();
            ApplyResults(preserveUnchanged: refreshing || showedResults);
            focused = rows.FirstOrDefault(row => row.Url == keepFocus && SessionStore.CanSave(row))?.Url ??
                rows.FirstOrDefault(SessionStore.CanSave)?.Url;
            SaveBrowse();
            if (refreshing) status.Text = "Refresh finished. " + status.Text;
            else if ((rows.Length == 0 || folderTrail.ReturnTo != null) && folders.Count > 0 && selectedFolder is { } targetFolder)
                browseFolders.Post(() =>
                {
                    browseFolders.ScrollTo(0, targetFolder.Top);
                    targetFolder.RequestFocus();
                    if (TouchExploration) targetFolder.PerformAccessibilityAction((Android.Views.Accessibility.Action)AccessibilityFocus, null);
                });
            else if (rows.Length == 0 && folders.FirstOrDefault()?.Up == true) upFolder.Post(() => RestorePanelFocus(upFolder));
            else if (!showedResults) FocusResult(rows.FirstOrDefault()?.Url);
            Feedback(rows.Length > 0 || folders.Count > 0 ? Resource.Raw.done : Resource.Raw.error);
        }
        catch (OperationCanceledException)
        {
            status.Text = refreshing ? (operation.IsCancellationRequested
                ? "Refresh cancelled. Previous results kept." : "Refresh timed out. Previous results kept.")
                : keepResults ? "Could not switch podcasts. Previous results kept."
                : operation.IsCancellationRequested ? "Search cancelled." : "The search timed out.";
        }
        catch (Exception error) when (error is IOException or HttpRequestException or ArgumentException)
        {
            status.Text = refreshing ? "Refresh could not finish. Previous results kept."
                : keepResults ? "Could not switch podcasts. Previous results kept."
                : "The search could not finish. Check the address and try again.";
        }
        finally
        {
            acceptingResults = false;
            heartbeat.Cancel();
            searchIndicator.Visibility = ViewStates.Gone;
            await pulses;
            search = null;
            recent.Enabled = filter.Enabled = true;
            UpdateResultOptionsTitle();
            random.Enabled = rows.Length > 0;
            UpdateSearchButtons();
            UpdateHomePresentation();
        }
    }

    private string ResultSummary()
    {
        int count = found.Length;
        if (count != 0 && found.All(row => row.IsPodcastEpisode))
            return $"{count} {(count == 1 ? "episode" : "episodes")} listed.";
        if (fileIndex || found.All(row => row.IsTrack))
            return $"{count} {(count == 1 ? "track" : "tracks")} {(fileIndex ? "listed" : "found")}.";
        return $"{count} {(count == 1 ? "result" : "results")} found.";
    }

    private void ApplyResults(bool preserveUnchanged = false)
    {
        UpdateResultOptionsTitle();
        var nextRows = view.Apply(found, isPlayed: playback.Store.IsPodcastPlayed);
        bool changed = !preserveUnchanged || !rows.SequenceEqual(nextRows);
        rows = nextRows;
        random.Enabled = rows.Length > 0;
        if (changed) adapter.NotifyDataSetChanged();
        UpdateResultActions();
        status.Text = rows.Length == found.Length ? summary : $"{rows.Length} of {found.Length} results shown.";
    }

    private void SaveBrowse() => playback.SaveBrowse(resultsId, view, focused);

    private void RememberRow(int index)
    {
        if (search != null || resultsId == Guid.Empty || index < 0 || index >= rows.Length) return;
        var row = rows[index];
        if (!SessionStore.CanSave(row) || row.Url == focused) return;
        focused = row.Url;
        SaveBrowse();
    }

    private void FocusResult(Uri? url)
    {
        if (url == null) return;
        int index = Array.FindIndex(rows, row => row.Url == url);
        if (index < 0) return;
        FocusListRow(list, index, url, () => index < rows.Length && rows[index].Url == url);
    }

    private void ScrollToPlayingRow(Station playing)
    {
        if (search != null || !list.HasWindowFocus) return;
        int index = Array.FindIndex(rows, row => row.Url == playing.Url && row.IsTrack == playing.IsTrack);
        if (index < 0) return;
        var child = list.GetChildAt(index - list.FirstVisiblePosition);
        if (child == null)
            list.SmoothScrollToPosition(index);
        else if (child.Top < list.PaddingTop)
            list.SmoothScrollBy(child.Top - list.PaddingTop, 150);
        else if (child.Bottom > list.Height - list.PaddingBottom)
            list.SmoothScrollBy(child.Bottom - list.Height + list.PaddingBottom, 150);
    }

    private void FocusPlayingRow(ListView target, Station[] entries, Station row, bool remember = false)
    {
        bool Current() => target.HasWindowFocus && playingResult == (row.Url, row.IsTrack) &&
            (remember ? ReferenceEquals(entries, rows) && search == null : target == favouritesList);
        if (!Current()) return;
        int index = Array.FindIndex(entries, item => item.Url == row.Url && item.IsTrack == row.IsTrack);
        if (index < 0) return;
        if (remember) RememberRow(index);
        FocusListRow(target, index, row.Url, Current, focusKeyboard: true);
    }

    private void FocusListRow(ListView target, int index, Uri url, Func<bool> current, bool focusKeyboard = false)
    {
        target.SetSelectionFromTop(index, Dp(12));
        if (!TouchExploration && (!focusKeyboard || target.IsInTouchMode)) return;
        int tries = 0;
        void FocusVisibleRow()
        {
            if (IsDestroyed || !current()) return;
            if (target.GetChildAt(index - target.FirstVisiblePosition) is ResultRow row && row.Matches(url))
            {
                bool focusedRow = TouchExploration
                    ? row.PerformAccessibilityAction((Android.Views.Accessibility.Action)AccessibilityFocus, null)
                    : row.RequestFocus();
                if (focusedRow) return;
            }
            if (++tries < 8) target.PostDelayed(FocusVisibleRow, 50);
        }
        target.Post(FocusVisibleRow);
    }

    private bool TouchExploration => (GetSystemService(AccessibilityService) as AccessibilityManager)?.IsTouchExplorationEnabled == true;

    private void UpdatePlayback()
    {
        UpdateHomeTuneButton();
        UpdatePlaybackTools();
        previous.Enabled = playback.CanPrevious;
        next.Enabled = playback.CanNext;
        playPause.Enabled = playback.Current != null;
        UpdatePlaybackButton(playPause);
        string? title = playback.DisplayTitle;
        nowPlaying.Text = title == null ? "Now Playing" : $"{playback.State}: {title}";
        nowPlaying.ContentDescription = title == null ? "Now Playing, nothing playing" : nowPlaying.Text;
        UpdateHomePresentation();
        UpdatePanel();
        var playing = playback.State == TransportState.Playing ? playback.Current : null;
        var key = playing == null ? ((Uri Url, bool IsTrack)?)null : (playing.Url, playing.IsTrack);
        if (key == playingResult) return;
        playingResult = key;
        RefreshPlayingRows(list);
        if (favouritesList != null) RefreshPlayingRows(favouritesList);
    }

    private void UpdatePlayedEpisode(Station episode)
    {
        if (view.Order is ResultOrder.PlayedFirst or ResultOrder.UnplayedFirst)
            ApplyResults(preserveUnchanged: true);
        RefreshPlayedRows(list, episode.Url);
        if (favouritesList != null) RefreshPlayedRows(favouritesList, episode.Url);
    }

    private static void RefreshPlayedRows(ListView target, Uri episode)
    {
        for (int i = 0; i < target.ChildCount; i++)
            if (target.GetChildAt(i) is ResultRow row && row.Matches(episode)) row.RefreshPlayed();
    }

    private static void RefreshPlayingRows(ListView target)
    {
        for (int i = 0; i < target.ChildCount; i++)
            if (target.GetChildAt(i) is ResultRow row) row.RefreshPlaying();
    }

    private void Feedback(int sound)
    {
        if (preferences.Sounds) PlayCue(sound);
        if (preferences.Haptics) Pulse();
    }

    private void PlayCue(int sound)
    {
        cue?.Release();
        cue?.Dispose();
        cue = MediaPlayer.Create(this, sound);
        cue?.SetVolume(.55f, .55f);
        cue?.Start();
    }

    private void Pulse(int duration = 45)
    {
        var motor = OperatingSystem.IsAndroidVersionAtLeast(31)
            ? (GetSystemService(VibratorManagerService) as VibratorManager)?.DefaultVibrator
            : GetSystemService(VibratorService) as Vibrator;
        motor?.Vibrate(VibrationEffect.CreateOneShot(duration, VibrationEffect.DefaultAmplitude)!);
    }

    private void Announce(string message)
    {
        status.Text = message;
        Toast.MakeText(this, message, ToastLength.Short)?.Show();
    }

    private int Dp(float v) => (int)(v * (Resources!.DisplayMetrics!.Density) + 0.5f);

    private ImageButton ToolbarButton(int icon, string label, System.Action press)
    {
        var button = new ImageButton(this)
        {
            ContentDescription = label,
            TooltipText = label,
            Focusable = true
        };
        button.SetImageResource(icon);
        using var background = new Android.Util.TypedValue();
        if (Theme!.ResolveAttribute(Android.Resource.Attribute.SelectableItemBackground, background, true))
            button.SetBackgroundResource(background.ResourceId);
        button.Click += (_, _) => press();
        return button;
    }

    private ImageButton PlaybackButton()
    {
        var button = new ImageButton(this, null, Android.Resource.Attribute.ButtonStyle)
        {
            BackgroundTintList = GetColorStateList(Resource.Color.transport_fill),
            ImageTintList = GetColorStateList(Resource.Color.transport_text),
            Focusable = true
        };
        button.SetMinimumHeight(Dp(48));
        button.Click += (_, _) => playback.Toggle();
        UpdatePlaybackButton(button);
        return button;
    }

    private void UpdatePlaybackButton(ImageButton button)
    {
        bool canPause = playback.Active;
        string action = canPause ? "Pause" : "Play";
        if (button.ContentDescription == action) return;
        button.SetImageResource(canPause ? Android.Resource.Drawable.IcMediaPause : Android.Resource.Drawable.IcMediaPlay);
        button.ContentDescription = button.TooltipText = action;
    }

    private Button Button(string label, System.Action press)
    {
        var button = new Button(this) { Text = label };
        button.SetAllCaps(false);
        button.SetMinHeight(Dp(48));
        button.Click += (_, _) => press();
        return button;
    }

    private TextView Text(string label, float size = 16) => new(this) { Text = label, TextSize = size };

    private LinearLayout Column() => new(this) { Orientation = Orientation.Vertical };

    private LinearLayout Bar(params View[] buttons) => Bar(false, buttons);

    private LinearLayout Bar(bool equalHeights, params View[] buttons)
    {
        var bar = new LinearLayout(this) { Orientation = Orientation.Horizontal, BaselineAligned = !equalHeights };
        var height = equalHeights ? LayoutParams.MatchParent : LayoutParams.WrapContent;
        foreach (var button in buttons)
            bar.AddView(button, new LinearLayout.LayoutParams(0, height, 1));
        return bar;
    }

    private static void Heading(TextView text)
    {
        text.SetTypeface(null, Android.Graphics.TypefaceStyle.Bold);
        if (OperatingSystem.IsAndroidVersionAtLeast(28)) text.AccessibilityHeading = true;
    }
}
