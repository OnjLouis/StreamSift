namespace StreamSift.Mobile;

internal sealed class MobileFavouriteImporter : IDisposable
{
    private const int RecentReportLimit = 6;
    private const int ConcurrentChecks = 4;
    private readonly SessionStore store;
    private readonly Action changed;
    private readonly Action<string> announce;
    private readonly Func<HttpClient> createClient;
    private readonly List<RepairJob> jobs = [];
    private readonly Queue<ImportReport> recent = new();
    private CancellationTokenSource pending = new();

    internal MobileFavouriteImporter(SessionStore store, Action changed, Action<string> announce,
        Func<HttpClient>? createClient = null)
    {
        this.store = store;
        this.changed = changed;
        this.announce = announce;
        this.createClient = createClient ?? (() => PublicNetwork.CreateClient(readStreamTitles: false));
        store.FavouriteItemsRemoved += StopChecking;
    }

    internal string RecentReports => recent.Count == 0 ? "There are no import results yet."
        : string.Join("\n\n", recent.Reverse().Select(report => report.Summary));

    internal string Import(FavouriteImport playlist, string? filename, bool announceInitial = false)
    {
        jobs.RemoveAll(job => job.Work.IsCompleted);
        var group = playlist.IsStreamSiftExport ? "" : SessionStore.FavouriteGroupFromFilename(filename);
        var report = new ImportReport(group, playlist);
        var ready = playlist.Stations.Where(station => station.Url.Scheme == Uri.UriSchemeHttps).ToArray();
        var insecure = playlist.Stations.Where(station => station.Url.Scheme == Uri.UriSchemeHttp).ToArray();
        // A saved export can contain the HTTPS counterpart of a mount that another import is still checking.
        var deferred = playlist.IsStreamSiftExport
            ? ready.Where(station => jobs.Any(job => job.Alternatives.Contains(station.Url))).ToArray()
            : [];
        Apply(report, ready.Except(deferred), upgraded: false);
        report.Checking = insecure.Length + deferred.Length;
        recent.Enqueue(report);
        if (recent.Count > RecentReportLimit) recent.Dequeue();
        string summary = report.Summary;
        if (announceInitial) announce(summary);
        if (report.Checking != 0)
        {
            var earlier = jobs.Select(job => job.Work).ToArray();
            var alternatives = insecure.SelectMany(FavouritePlaylist.HttpsAlternatives).ToHashSet();
            jobs.Add(new RepairJob(alternatives, CompleteAsync(report, earlier, insecure, deferred, pending.Token)));
        }
        return summary;
    }

    private void Apply(ImportReport report, IEnumerable<Station> incoming, bool upgraded)
    {
        IEnumerable<Station> existing = report.Playlist.IsStreamSiftExport ? store.ReadFavourites() :
            store.ReadFavouriteGroups().FirstOrDefault(group =>
                group.Key.Equals(report.Group, StringComparison.OrdinalIgnoreCase))?.Stations ?? [];
        var seen = existing.Select(station => station.Url).ToHashSet();
        var missing = new List<Station>();
        foreach (var station in incoming)
        {
            if (!SessionStore.CanSave(station)) report.OverLimit++;
            else if (seen.Add(station.Url)) missing.Add(station);
            else report.AlreadySaved++;
        }
        if (missing.Count == 0) return;
        int added = store.ImportFavourites(missing, report.Group);
        report.OverLimit += missing.Count - added;
        if (upgraded) report.Upgraded += added;
        else report.Added += added;
        if (added > 0) changed();
    }

    private async Task CompleteAsync(ImportReport report, Task[] earlier, Station[] insecure, Station[] deferred,
        CancellationToken token)
    {
        try
        {
            await Task.WhenAll(earlier).WaitAsync(token);
            token.ThrowIfCancellationRequested();
            if (deferred.Length != 0)
            {
                Apply(report, deferred, upgraded: false);
                report.Checking -= deferred.Length;
            }
            if (insecure.Length != 0)
            {
                using var client = createClient();
                foreach (var batch in insecure.Chunk(ConcurrentChecks))
                {
                    var verified = await Task.WhenAll(batch.Select(station =>
                        FavouritePlaylist.VerifyHttpsAlternativeAsync(station, client, token)));
                    token.ThrowIfCancellationRequested();
                    Apply(report, verified.OfType<Station>(), upgraded: true);
                    var fallback = batch.Where((station, index) => verified[index] == null).ToArray();
                    Apply(report, fallback.Where(PublicLiveRadio.CanUseHttp), upgraded: false);
                    report.NoHttps += fallback.Count(station => !PublicLiveRadio.CanUseHttp(station));
                    report.Checking -= batch.Length;
                }
            }
            announce(report.Summary);
        }
        catch (OperationCanceledException)
        {
            report.Stopped = report.Checking;
            report.Checking = 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or HttpRequestException)
        {
            report.Checking = 0;
            report.Error = "Could not finish updating this playlist.";
            announce(report.Summary);
        }
    }

    private void StopChecking()
    {
        pending.Cancel();
        pending.Dispose();
        pending = new CancellationTokenSource();
    }

    public void Dispose()
    {
        store.FavouriteItemsRemoved -= StopChecking;
        pending.Cancel();
        pending.Dispose();
    }

    private sealed record RepairJob(HashSet<Uri> Alternatives, Task Work);

    private sealed class ImportReport(string group, FavouriteImport playlist)
    {
        internal string Group => group;
        internal FavouriteImport Playlist => playlist;
        internal int Added, AlreadySaved, OverLimit, Checking, Upgraded, NoHttps, Stopped;
        internal string? Error;
        internal string Summary =>
            $"{(group.Length == 0 ? FavouriteGroup.SavedTitle : group)}. " +
            FavouritePlaylist.MobileImportSummary(playlist, Added, AlreadySaved, OverLimit, Checking, Upgraded, NoHttps, Stopped) +
            (Error == null ? "" : $" {Error}");
    }
}
