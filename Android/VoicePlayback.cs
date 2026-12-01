namespace StreamSift.Mobile;

internal sealed partial class AndroidPlayback
{
    private static readonly TimeSpan VoiceLookupLimit = TimeSpan.FromSeconds(9);
    private CancellationTokenSource? voiceLookup;

    internal event Action? FavouritesChanged;
    internal Station? FavouriteStation => Current is { IsTrack: false, IsVideo: false } station &&
        SessionStore.CanSave(station) ? station : null;

    internal bool SetFavourite(Station station, bool saved)
    {
        bool changed = Store.IsFavourite(station) != saved;
        if (!Store.SetFavourite(station, saved)) return false;
        if (changed) FavouritesChanged?.Invoke();
        return true;
    }

    internal int ImportFavourites(IEnumerable<Station> stations, string group)
    {
        int added = Store.ImportFavourites(stations, group);
        if (added != 0) FavouritesChanged?.Invoke();
        return added;
    }

    internal void NotifyFavouriteEdits() => FavouritesChanged?.Invoke();

    internal void SetCurrentFavourite(bool saved)
    {
        if (FavouriteStation is { } station && !SetFavourite(station, saved))
            Failed?.Invoke("Favourites could not be saved.");
    }

    internal void PlayFromVoice(string? requestedName)
    {
        CancelVoiceLookup();
        launchResume = false;
        string query = requestedName?.Trim() ?? "";
        if (query.Length == 0)
        {
            if (Current == null) Failed?.Invoke("There's nothing to resume in StreamSift yet.");
            else Play();
            return;
        }

        var saved = Store.ReadFavourites();
        if (IsFavouriteVoiceRequest(query))
        {
            var eligible = saved.Where(IsVoiceRadio).ToArray();
            int choice = PlaybackTimers.RandomIndex(eligible, Current?.Url);
            if (choice < 0) Failed?.Invoke("You haven't saved any radio stations to Favourites yet.");
            else PlayVoiceStation(eligible[choice], saved);
            return;
        }

        string key = VoiceStationKey(query);
        if (saved.FirstOrDefault(row => IsVoiceRadio(row) && VoiceStationKey(row.Name) == key) is { } favourite)
        {
            PlayVoiceStation(favourite, saved);
            return;
        }

        var letters = query.Split([' ', '.', '-'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (letters.Length is >= 2 and <= 5 && letters.All(word => word.Length == 1 && char.IsLetter(word[0])))
            query = string.Concat(letters);
        if (!SearchSequence.CanSearchStation(query))
        {
            Failed?.Invoke("Say a radio station name or call sign.");
            return;
        }

        var lookup = voiceLookup = new CancellationTokenSource(VoiceLookupLimit);
        _ = FindVoiceStationAsync(query, key, lookup);
    }

    private async Task FindVoiceStationAsync(string query, string key, CancellationTokenSource lookup)
    {
        try
        {
            using var client = PublicNetwork.CreateClient();
            var quick = await new DirectoryDiscovery(client).FindQuickByNameAsync(query, lookup.Token);
            Station? station = quick.FirstOrDefault();
            if (station == null)
            {
                var search = new SearchSequence(client, Path.Combine(context.CacheDir!.AbsolutePath, "voice-directory"));
                var result = await search.FindStationAsync(query, lookup.Token, preferHttpsPlayback: true);
                var candidates = result.Result.Stations.Where(IsVoiceRadio).ToArray();
                station = candidates.FirstOrDefault(row => VoiceStationKey(row.Name) == key);
                if (station == null && candidates.Length == 1) station = candidates[0];
            }

            if (voiceLookup != lookup) return;
            if (station == null) Failed?.Invoke("Couldn't find that station. Try its full name.");
            else PlayVoiceStation(station, Store.ReadFavourites());
        }
        catch (Exception error) when (error is IOException or HttpRequestException or OperationCanceledException or ArgumentException)
        {
            if (voiceLookup == lookup) Failed?.Invoke("Couldn't find a playable station with that name.");
        }
        finally
        {
            if (voiceLookup == lookup) voiceLookup = null;
            lookup.Dispose();
        }
    }

    private void PlayVoiceStation(Station station, Station[] saved)
    {
        int favourite = Array.FindIndex(saved, row => IsVoiceRadio(row) && row.Url == station.Url);
        if (Current is { IsTrack: false } current && current.Url == station.Url)
        {
            if (favourite >= 0)
            {
                queue = saved;
                index = favourite;
                favouritesQueue = true;
                Checkpoint();
                Changed?.Invoke();
            }
            Play();
            return;
        }
        if (favourite >= 0) SwitchItem(saved, favourite, fromFavourites: true);
        else SwitchItem([station], 0, fromFavourites: false);
    }

    private void CancelVoiceLookup()
    {
        var previous = voiceLookup;
        voiceLookup = null;
        previous?.Cancel();
    }

    private static bool IsVoiceRadio(Station station) =>
        !station.IsTrack && !station.IsVideo && station.Url.Scheme == Uri.UriSchemeHttps;

    private static string VoiceStationKey(string query) =>
        string.Concat(query.Where(char.IsLetterOrDigit)).ToUpperInvariant();

    private static bool IsFavouriteVoiceRequest(string query)
    {
        var words = query.ToLowerInvariant().Split([' ', '.', ',', '!', '?', '(', ')', '"', '“', '”'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        bool favourite = false;
        foreach (var word in words)
        {
            if (word is "favourite" or "favourites" or "favorite" or "favorites") favourite = true;
            else if (word is not ("a" or "an" or "the" or "one" or "of" or "my" or "from" or "play" or "pick"
                or "random" or "radio" or "station" or "stations" or "channel" or "channels")) return false;
        }
        return favourite;
    }
}
