using Android.App;
using Android.Content;
using Android.OS;
using Android.Views;
using Android.Views.Accessibility;
using Android.Widget;
#if !STREAMSIFT_GOOGLE_PLAY
using OperationCanceledException = System.OperationCanceledException;
#endif

namespace StreamSift.Mobile;

public sealed partial class MainActivity
{
    private const int ImportFavouritesDocument = 602, ExportFavouritesDocument = 603;
    private const int ExportPodcastDocument = 604;
#if !STREAMSIFT_GOOGLE_PLAY
    private const int SaveDocument = 601;
    private string? pendingFile;
    private CancellationTokenSource? transfer;
#endif
    private ImageButton favouritesButton = null!;
    private System.Action? refreshFavourites;
    private MobileFavouriteImporter? favouriteImporter;
    private MobileFavouriteImporter FavouriteImporter => favouriteImporter ??=
        new MobileFavouriteImporter(playback.Store, playback.NotifyFavouriteEdits, Announce);
    private static readonly (int Id, string Label)[] LinkActions =
    [
        (Resource.Id.copy_result_url, "Copy URL"),
        (Resource.Id.open_result_website, "Open in Browser"),
        (Resource.Id.share_result_url, "Share URL")
    ];
#if !STREAMSIFT_GOOGLE_PLAY
    private static readonly (int Id, string Label)[] FileActions = [.. LinkActions, (Resource.Id.download_result, "Download")];
#endif

    private (int Id, string Label)[] Actions(Station row, bool includeFavourite = true)
    {
#if STREAMSIFT_GOOGLE_PLAY
        var actions = LinkActions;
#else
        var actions = row.IsTrack ? FileActions : LinkActions;
#endif
        if (row.IsPodcastEpisode) actions = [.. actions, (Resource.Id.episode_details, "Episode Details")];
        actions = [.. actions, (Resource.Id.result_info, "Info")];
        return includeFavourite && SessionStore.CanSave(row) ? [.. actions, (Resource.Id.favourite_result,
            playback.Store.IsFavourite(row) ? "Remove from Favourites" : "Add to Favourites")] : actions;
    }

    private void ShowResultActions(Station row, bool includeFavourite = true, View? returnFocus = null)
    {
        var actions = Actions(row, includeFavourite);
        new AlertDialog.Builder(this).SetTitle(preferences.DisplayName(row.Name))!
            .SetItems(actions.Select(action => action.Label).ToArray(), (_, args) => ResultAction(row, actions[args.Which].Id, returnFocus))!
            .SetNegativeButton("Cancel", (_, _) => { })!.Show();
    }

    private bool ResultAction(Station row, int action, View? returnFocus = null)
    {
        if (action == Resource.Id.result_info)
        {
            ShowResultInformation(row, returnFocus ?? list);
            return true;
        }

        if (action == Resource.Id.favourite_result && SessionStore.CanSave(row))
        {
            bool add = !playback.Store.IsFavourite(row);
            bool saved = playback.SetFavourite(row, add);
            Toast.MakeText(this, saved ? add ? "Added to Favourites." : "Removed from Favourites."
                : "Could not update Favourites.", ToastLength.Short)?.Show();
            return true;
        }
        if (action == Resource.Id.copy_result_url)
        {
            return CopyInfoText("Media URL", row.Url.AbsoluteUri, "URL copied.");
        }
        if (action == Resource.Id.open_result_website && ResultWebsite.Address(row) is { } address)
        {
            OpenWebPage(address.AbsoluteUri);
            return true;
        }
        if (action == Resource.Id.episode_details && row.IsPodcastEpisode)
        {
            ShowEpisodeDetails(row);
            return true;
        }
        if (action == Resource.Id.share_result_url)
        {
            var share = new Intent(Intent.ActionSend).SetType("text/plain")!;
            share.PutExtra(Intent.ExtraText, row.Url.AbsoluteUri);
            StartActivity(Intent.CreateChooser(share, "Share URL"));
            return true;
        }
#if !STREAMSIFT_GOOGLE_PLAY
        if (action == Resource.Id.download_result && row.IsTrack && pendingFile == null && transfer == null)
        {
            _ = Download(row);
            return true;
        }
#endif
        return false;
    }

    private void ShowResultInformation(Station row, View returnFocus)
    {
        var content = PanelContent();
        var currentTitle = playback.Current?.Url == row.Url ? playback.StreamTitle ?? playback.TrackInfo?.Title : null;
        var fields = ResultInformation.Fields(row, currentTitle);
        AddHeading(content, "Details");
        foreach (var field in fields.Where(field => field.Link == null))
        {
            if (field.IsTitle)
            {
                var titleButton = Button($"{field.Label}\n{field.Value}", () => CopyInfoText("Media title", field.Value, "Title copied."));
                titleButton.ContentDescription = $"{field.Label}, {field.Value}. Copy title.";
                content.AddView(titleButton);
                continue;
            }
            var label = Text($"{field.Label}\n{field.Value}");
            label.ImportantForAccessibility = ImportantForAccessibility.Yes;
            if (OperatingSystem.IsAndroidVersionAtLeast(28)) label.ScreenReaderFocusable = true;
            label.SetPadding(0, Dp(9), 0, Dp(9));
            content.AddView(label);
        }
        AddHeading(content, "Links");
        foreach (var field in fields.Where(field => field.Link != null))
        {
            var link = Button($"{field.Label}\n{field.Value}", () => OpenWebPage(field.Link!.AbsoluteUri));
            link.ContentDescription = $"{field.Label}, {field.Value}";
            content.AddView(link);
            if (field.Link == row.FoundOn && row.Url != row.FoundOn &&
                FavouritePlaylist.SourcePlaylist(row.FoundOn) is { } playlist)
            {
                content.AddView(Button("Add Playlist to Favourites", () =>
                {
                    if (playback.Store.IsFavourite(playlist))
                        Toast.MakeText(this, "This playlist is already in Favourites.", ToastLength.Short)?.Show();
                    else ResultAction(playlist, Resource.Id.favourite_result);
                }));
            }
        }
        content.AddView(Button("Copy Address", () => ResultAction(row, Resource.Id.copy_result_url)));
        OpenPanel(preferences.DisplayName(row.Name), content, returnFocus);
    }

    private bool CopyInfoText(string label, string value, string confirmation)
    {
        if (GetSystemService(ClipboardService) is not Android.Content.ClipboardManager clipboard) return false;
        clipboard.PrimaryClip = ClipData.NewPlainText(label, value)!;
        Toast.MakeText(this, confirmation, ToastLength.Short)?.Show();
        return true;
    }

#if !STREAMSIFT_GOOGLE_PLAY
    private async Task Download(Station row)
    {
        using var operation = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        transfer = operation;
        var dialog = new AlertDialog.Builder(this).SetTitle("Downloading")!.SetMessage(preferences.DisplayName(row.Name))!
            .SetNegativeButton("Cancel Download", (_, _) => operation.Cancel())!.Create()!;
        dialog.CancelEvent += (_, _) => operation.Cancel();
        dialog.Show();
        string directory = Path.Combine(CacheDir!.AbsolutePath, "download-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(directory);
            pendingFile = await TrackDownload.SaveAsync(row, directory, operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            dialog.Dismiss();
            var save = new Intent(Intent.ActionCreateDocument).SetType("application/octet-stream")!
                .AddCategory(Intent.CategoryOpenable)!;
            save.PutExtra(Intent.ExtraTitle, Path.GetFileName(pendingFile));
            StartActivityForResult(save, SaveDocument);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            pendingFile = null;
            RemoveDownload(directory);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or HttpRequestException or
            UnauthorizedAccessException or ArgumentException or Java.Lang.Exception)
        {
            pendingFile = null;
            RemoveDownload(directory);
            Announce(error is InvalidDataException
                ? "Download failed. " + error.Message
                : "Download failed. Check the connection and available storage, then try again.");
        }
        finally
        {
            transfer = null;
            dialog.Dismiss();
        }
    }

#endif

    protected override async void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode is FavouriteFolderPick or SyncFolderPick or FavouriteBackupDocument)
        {
            if (resultCode == Result.Ok) await UseFavouriteFolder(requestCode, data);
            return;
        }
        if (requestCode is ImportFavouritesDocument or ExportFavouritesDocument or ExportPodcastDocument)
        {
            if (resultCode == Result.Ok && data?.Data is { } document)
                await TransferFavourites(document, requestCode != ImportFavouritesDocument, requestCode == ExportPodcastDocument);
            return;
        }
#if !STREAMSIFT_GOOGLE_PLAY
        if (requestCode != SaveDocument || pendingFile is not { } file) return;
        try
        {
            if (resultCode != Result.Ok || data?.Data is not { } uri) return;
            await using var target = ContentResolver!.OpenOutputStream(uri)
                ?? throw new IOException("The selected location is unavailable.");
            await using var source = File.OpenRead(file);
            await source.CopyToAsync(target);
            Toast.MakeText(this, "Download saved.", ToastLength.Short)?.Show();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Java.Lang.Exception)
        {
            Announce("Could not save the download to that location.");
        }
        finally
        {
            pendingFile = null;
            RemoveDownload(Path.GetDirectoryName(file)!);
        }
#endif
    }

    private void ChooseFavouriteDocument(bool export)
    {
        if (export && playback.Store.ReadSubscriptions().Length != 0)
        {
            if (playback.Store.ReadFavourites().Length == 0) PickFavouriteDocument(true, podcasts: true);
            else new AlertDialog.Builder(this).SetTitle("Export Favourites")!
                .SetItems(["Favourites (.m3u8)", "Podcast subscriptions (.opml)"],
                    (_, args) => PickFavouriteDocument(true, podcasts: args.Which == 1))!
                .SetNegativeButton("Cancel", (_, _) => { })!.Show();
            return;
        }
        PickFavouriteDocument(export, podcasts: false);
    }

    private void PickFavouriteDocument(bool export, bool podcasts)
    {
        using var intent = new Intent(export ? Intent.ActionCreateDocument : Intent.ActionOpenDocument);
        intent.AddCategory(Intent.CategoryOpenable);
        // Match the provider's type for this extension so it preserves the filename.
        var playlistType = Android.Webkit.MimeTypeMap.Singleton?.GetMimeTypeFromExtension("m3u8") ?? "application/octet-stream";
        intent.SetType(podcasts ? "application/octet-stream" : export ? playlistType : "*/*");
        if (export) intent.PutExtra(Intent.ExtraTitle, podcasts ? PodcastOpml.Filename : SessionStore.FavouritesExportFilename);
        try { StartActivityForResult(intent, podcasts ? ExportPodcastDocument : export ? ExportFavouritesDocument : ImportFavouritesDocument); }
        catch (ActivityNotFoundException) { ReportFavouriteTransfer("The file picker is unavailable."); }
    }

    private void RefreshOpenedFavourites() => refreshFavourites?.Invoke();

    private string? FavouriteDocumentName(Android.Net.Uri document)
    {
        try
        {
            using var cursor = ContentResolver!.Query(document, [Android.Provider.IOpenableColumns.DisplayName],
                null, null, null);
            if (cursor != null && cursor.MoveToFirst() && cursor.GetString(0) is { Length: > 0 } name)
                return name;
        }
        catch (Java.Lang.Exception) { }
        var segment = document.LastPathSegment;
        return Path.GetExtension(segment)?.ToLowerInvariant() is ".m3u" or ".m3u8" or ".pls" or ".opml" ? segment : null;
    }

    private void OfferSharedFavouritePlaylist(Intent intent)
    {
        bool podcasts = intent.Type is "text/x-opml" or "application/x-opml+xml" or "application/opml+xml";
        if (!podcasts && intent.Type is not ("audio/x-mpegurl" or "audio/mpegurl" or "application/x-mpegurl"
            or "application/vnd.apple.mpegurl" or "audio/x-scpls")) return;
        var shared = OperatingSystem.IsAndroidVersionAtLeast(33)
            ? intent.GetParcelableExtra(Intent.ExtraStream, Java.Lang.Class.FromType(typeof(Android.Net.Uri))) as Android.Net.Uri
            : intent.GetParcelableExtra(Intent.ExtraStream) as Android.Net.Uri;
        if (shared?.Scheme != "content") return;
        new AlertDialog.Builder(this).SetTitle(podcasts ? "Import Podcasts" : "Import Favourites")!
            .SetMessage(podcasts ? "Add these feeds to your podcast subscriptions?" : "Add the entries in this playlist to Favourites?")!
            .SetNegativeButton("Cancel", (_, _) => { })!
            .SetPositiveButton("Import", (_, _) => _ = TransferFavourites(shared, export: false, podcasts))!.Show();
    }

    private async Task TransferFavourites(Android.Net.Uri document, bool export, bool podcasts = false)
    {
        try
        {
            if (export)
            {
                byte[] playlist = podcasts ? PodcastOpml.Export(playback.Store.ReadSubscriptions()) :
                    FavouritePlaylist.Export(playback.Store.ReadFavourites());
                await using (var output = ContentResolver!.OpenOutputStream(document, "wt") ?? throw new IOException())
                    await output.WriteAsync(playlist);
                ReportFavouriteTransfer(podcasts ? "Podcast subscriptions exported." : "Favourites exported.");
                return;
            }

            await using var input = ContentResolver!.OpenInputStream(document) ?? throw new IOException();
            var name = FavouriteDocumentName(document);
            if (podcasts || PodcastOpml.IsFile(name))
            {
                var feeds = await PodcastOpml.ReadAsync(input);
                if (!IsDestroyed) ShowFavouriteImportReport("Import Podcasts", playback.Store.ImportSubscriptions(feeds));
                return;
            }
            var list = await FavouritePlaylist.ReadAsync(input);
            if (!IsDestroyed) ShowFavouriteImportReport("Import Favourites", FavouriteImporter.Import(list, name));
        }
        catch (InvalidDataException error) { ShowFavouriteImportReport("Import Favourites", error.Message); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Java.Lang.Exception)
        {
            ReportFavouriteTransfer(export ? "Could not export Favourites." : "Could not import Favourites.");
        }
    }

    private void ShowFavouriteImportReport(string title, string message)
    {
        if (IsDestroyed) return;
        new AlertDialog.Builder(this).SetTitle(title)!.SetMessage(message)!
            .SetPositiveButton("OK", (_, _) => { })!.Show();
    }

    private void ReportFavouriteTransfer(string message) =>
        Toast.MakeText(this, message, ToastLength.Long)?.Show();

#if !STREAMSIFT_GOOGLE_PLAY
    private static void RemoveDownload(string directory)
    {
        try { Directory.Delete(directory, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
#endif

    private sealed class ResultAdapter(MainActivity activity, Func<Station[]> entries, Action<int> select,
        Action<int>? remember = null, Func<int, string>? location = null) : BaseAdapter<Station>
    {
        public override int Count => entries().Length;
        public override Station this[int position] => entries()[position];
        public override long GetItemId(int position) => position;
        public override View GetView(int position, View? convertView, ViewGroup? parent)
        {
            var view = convertView as ResultRow ?? new ResultRow(activity,
                (row, index) =>
                {
                    var current = entries();
                    if (index < current.Length && current[index] == row) select(index);
                }, remember);
            view.Bind(this[position], position, location?.Invoke(position));
            return view;
        }
    }

    private sealed class ResultRow : LinearLayout
    {
        private readonly MainActivity activity;
        private readonly Action<int>? remember;
        private readonly TextView name;
        private readonly TextView info;
        private Station? item;
        private int index;
        private bool markedPlaying;
        private readonly bool includeFavourite;

        internal ResultRow(MainActivity activity, Action<Station, int> select, Action<int>? remember, bool includeFavourite = true) : base(activity)
        {
            this.activity = activity;
            this.remember = remember;
            this.includeFavourite = includeFavourite;
            Orientation = Orientation.Vertical;
            Clickable = Focusable = LongClickable = true;
            ImportantForAccessibility = ImportantForAccessibility.Yes;
            SetPadding(activity.Dp(8), activity.Dp(9), activity.Dp(8), activity.Dp(9));
            name = activity.Text("");
            info = activity.Text("", 14);
            name.ImportantForAccessibility = info.ImportantForAccessibility = ImportantForAccessibility.No;
            AddView(name);
            AddView(info);
            Click += (_, _) =>
            {
                if (item != null) select(item, index);
            };
            LongClick += (_, args) =>
            {
                if (item == null) return;
                args.Handled = true;
                activity.ShowResultActions(item, includeFavourite, this);
            };
        }

        internal bool Matches(Uri url) => item?.Url == url;

        internal void Bind(Station station, int position, string? location = null)
        {
            item = station;
            index = position;
            markedPlaying = activity.playingResult == (station.Url, station.IsTrack);
            string details = string.Join(", ", new string?[]
            {
                location ?? (station.IsTrack ? "Track" : "Live stream"),
                location != null && station.Format == FmdxReceiver.MediaFormat ? "FM-DX" : station.Format,
                station.Bitrate is int bitrate ? $"{bitrate} kbps" : null,
                station.Listeners is int listeners ? ResultView.ListenerLabel(listeners) : null,
                station.FileSizeLabel is string size ? $"Size {size}" : null,
                station.DateModifiedLabel is string date ? $"Date modified {date}" : null,
                station.EpisodeDurationLabel is string duration ? $"Duration {duration}" : null,
                station.DatePublishedLabel is string published ? $"Date published {published}" : null,
                station.ScanTitle is string title ? $"Scan title: {title}" : null
            }.OfType<string>());
            info.Text = FavouritePlaylist.IsPlaylist(station) ? "Opens in search results" : details;
            UpdateTitle(station);
        }

        internal void RefreshPlaying()
        {
            if (item is not { } station) return;
            bool playing = activity.playingResult == (station.Url, station.IsTrack);
            if (playing == markedPlaying) return;
            markedPlaying = playing;
            UpdateTitle(station);
        }

        internal void RefreshPlayed()
        {
            if (item is { } station) UpdateTitle(station);
        }

        private void UpdateTitle(Station station)
        {
            string nameText = activity.preferences.DisplayName(station.Name);
            if (FavouritePlaylist.IsPlaylist(station)) nameText = $"Playlist: {nameText}";
            string title = markedPlaying ? $"Playing {nameText}" : nameText;
            bool played = activity.playback.Store.IsPodcastPlayed(station);
            name.Text = played ? $"✓  {title}" : title;
            ContentDescription = played ? $"{title}, Played, {info.Text}" : $"{title}, {info.Text}";
        }

        public override void OnInitializeAccessibilityNodeInfo(AccessibilityNodeInfo? node)
        {
            base.OnInitializeAccessibilityNodeInfo(node);
            if (node == null || item == null) return;
            node.ClassName = "android.widget.Button";
            foreach (var action in activity.Actions(item, includeFavourite))
                node.AddAction(new AccessibilityNodeInfo.AccessibilityAction(action.Id,
                    new Java.Lang.String(action.Label)));
        }

        public override bool PerformAccessibilityAction(Android.Views.Accessibility.Action action, Bundle? arguments)
        {
            if (item is { } station && activity.ResultAction(station, (int)action, this))
            {
                if ((int)action == Resource.Id.favourite_result) SendAccessibilityEvent(EventTypes.WindowContentChanged);
                return true;
            }
            bool handled = base.PerformAccessibilityAction(action, arguments);
            if (handled && (int)action == AccessibilityFocus) remember?.Invoke(index);
            return handled;
        }
    }
}
