using StreamSift.Mobile;

namespace StreamSift;

internal static class MobilePlaybackChecks
{
    internal static int Run()
    {
        using var response = new MemoryStream();
        WriteAudio("123");
        WriteTitle("StreamTitle='Artist - Track';");
        WriteAudio("456");
        response.WriteByte(0);
        WriteAudio("789");
        WriteTitle("StreamTitle='';");
        WriteAudio("0");
        response.Position = 0;
        var titles = new List<string?>();
        using var audio = new LiveAudioStream(response, CancellationToken.None, 3, titles.Add);
        using var decoded = new MemoryStream();
        audio.CopyTo(decoded);
        Require(System.Text.Encoding.ASCII.GetString(decoded.ToArray()) == "1234567890" &&
            audio.Position == 10, "ICY blocks must never reach the audio decoder");
        Require(titles.SequenceEqual(["Artist - Track", null]), "ICY title changes and explicit clears must be delivered");
        using var truncated = new MemoryStream([1, 2, 1, 3]);
        using var shortAudio = new LiveAudioStream(truncated, CancellationToken.None, 2,
            _ => throw new InvalidOperationException("Incomplete metadata must be ignored"));
        Require(shortAudio.ReadByte() == 1 && shortAudio.ReadByte() == 2 && shortAudio.ReadByte() == -1,
            "A truncated ICY block must end the audio stream cleanly");

        var retry = new LiveRetry();
        Require(retry.NextDelay() == TimeSpan.FromSeconds(1) &&
            retry.NextDelay() == TimeSpan.FromSeconds(2) &&
            retry.NextDelay() == TimeSpan.FromSeconds(4) &&
            retry.NextDelay() == TimeSpan.FromSeconds(8) &&
            retry.NextDelay() == TimeSpan.FromSeconds(16) &&
            retry.NextDelay() == null, "Live retries must back off and stop");
        retry.Reset();
        Require(retry.NextDelay() == TimeSpan.FromSeconds(1), "A new playback choice must reset retry backoff");

        var clock = new TimerClock();
        var timers = new PlaybackTimers(clock);
        timers.StartSleep(TimeSpan.FromMinutes(2));
        Require(timers.Sample(true) is { Gain: 1, SleepExpired: false }, "Sleep must keep the saved level before fading");
        clock.Advance(TimeSpan.FromSeconds(105));
        Require(timers.Sample(true) is { Gain: 0.5f, SleepExpired: false }, "Sleep fades over its final 30 seconds");
        clock.Advance(TimeSpan.FromSeconds(15));
        Require(timers.Sample(true) is { Gain: 0, SleepExpired: true }, "Sleep reaches silence before stopping");
        Require(timers.Sample(false) is { Gain: 1, SleepExpired: false }, "The next playback uses the normal level");
        timers.ArmWake();
        clock.Advance(TimeSpan.FromMinutes(2));
        Require(timers.Sample(false).Gain == 0 && timers.Sample(true).Gain == 0,
            "Wake fade starts when sound is ready rather than when buffering begins");
        clock.Advance(TimeSpan.FromSeconds(10));
        Require(timers.Sample(true).Gain == 0.5f, "Wake fades to the saved level");
        clock.Advance(TimeSpan.FromSeconds(10));
        Require(timers.Sample(true) is { Gain: 1, NextCheck: null }, "Wake completes and stops ticking");
        var now = new DateTimeOffset(2026, 11, 25, 8, 30, 0, TimeSpan.Zero);
        Require(PlaybackTimers.NextAlarm(new TimeOnly(8, 0), now, TimeZoneInfo.Utc) == now.AddHours(23.5),
            "An earlier alarm time schedules tomorrow");

        string directory = Path.Combine(Path.GetTempPath(), $"streamsift-favourites-{Guid.NewGuid():N}");
        try
        {
            var row = new Station("Test radio", new Uri("https://audio.example/live"), "MP3", 128,
                new Uri("https://audio.example/"), false);
            Directory.CreateDirectory(directory);
            var store = new SessionStore(directory);
            var titled = row with { ScanTitle = "Song heard during the scan" };
            var saved = SavedResults.Capture("Test radio", [titled], false);
            Require(saved?.Stations is [{ ScanTitle: null }] && titled.ScanTitle != null,
                "The current scan title is visible in results without being saved as current on relaunch");
            Require(store.SetFavourite(titled, true) && store.ReadFavourites().SequenceEqual([row]),
                "Adding a favourite drops the temporary scan title");
            var other = row with { Url = new Uri("https://audio.example/other") };
            Require(PlaybackTimers.RandomIndex([row, other], row.Url) == 1 &&
                PlaybackTimers.RandomIndex([row], row.Url) == 0 && PlaybackTimers.RandomIndex([], null) == -1,
                "Random playback uses the available list and avoids the current station when possible");
            Require(store.SetFavourite(row, true) && store.SetFavourite(row, true) &&
                new SessionStore(directory).ReadFavourites().SequenceEqual([row]), "Favourites must persist without duplicates");
            var place = new SavedPlace(Guid.Empty, default, null, row, 0, WasPlaying: true, FavouritesQueue: true);
            store.WritePlace(place with { Media = titled });
            Require(new SessionStore(directory).ReadPlace() == place, "The current Favourites queue must survive relaunch");
            var alarm = new RadioAlarm(Guid.NewGuid(), now.AddHours(1), row);
            Require(store.WriteAlarm(alarm with { Station = titled }) && new SessionStore(directory).ReadAlarm() == alarm &&
                !store.WriteAlarm(alarm with { Station = row with { IsTrack = true } }),
                "A one-shot alarm persists and requires a live favourite");
            Require(store.ClearAlarm() && new SessionStore(directory).ReadAlarm() == null, "A cancelled alarm stays cancelled");
            var track = row with { Name = "Café, evening mix", IsTrack = true, Format = "MP2", Url = new Uri("https://audio.example/track.mp2") };
            var second = track with { Url = new Uri("https://audio.example/second.mp2") };
            foreach (var link in new[] {
                "https://dl.dropboxusercontent.com/scl/fo/example123/h/Test%20Files/one.mp2?rlkey=share_123&raw=1",
                "https://drive.usercontent.google.com/uc?id=example12345&export=download" })
            {
                var shared = track with { Url = new Uri(link), ScanTitle = "transient" };
                store.SaveTrackPosition(shared, 125);
                store.WritePlace(new SavedPlace(Guid.Empty, default, null, shared, 125, true), [shared, second]);
                var restored = new SessionStore(directory);
                Require(restored.ReadPlace() is { Media.ScanTitle: null, Seconds: 125, WasPlaying: true, QueueSlot: 0 } cloudPlace &&
                    cloudPlace.Media.Url == shared.Url && restored.TrackPosition(shared) == 125 && !SessionStore.CanSave(shared),
                    "A stable shared file resumes locally without enabling playlist export or retaining a cloud queue.");
                store.WritePlace(new SavedPlace(Guid.Empty, default, null, shared, 130, false));
                Require(new SessionStore(directory).ReadPlace() is { Media: not null, Seconds: 130, WasPlaying: false },
                    "Paused shared files must remain paused.");
                foreach (string invalid in new[] { link + "&token=secret", link + "#fragment", link.Replace("https:", "http:"),
                    link.Replace(".com/", ".com.example/"), link.Replace("https://", "https://user@") })
                {
                    var temporary = shared with { Url = new Uri(invalid) };
                    store.SaveTrackPosition(temporary, 78);
                    store.WritePlace(new SavedPlace(Guid.Empty, default, null, temporary, 78, true));
                    Require(new SessionStore(directory).ReadPlace() is { Media: null, WasPlaying: false } &&
                        store.TrackPosition(temporary) == 0, "Temporary or untrusted links cannot be restored.");
                }
                store.SaveTrackPosition(shared, 0);
            }
            store.SaveTrackPosition(track, 72.5);
            store.SaveTrackPosition(second, 140);
            store.SaveTrackPosition(row, 900);
            var expiring = track with { Url = new Uri("https://audio.example/track.mp2?token=secret") };
            store.SaveTrackPosition(expiring, 90);
            var reopened = new SessionStore(directory);
            Require(reopened.TrackPosition(track) == 72.5 && reopened.TrackPosition(second) == 140 &&
                reopened.TrackPosition(row) == 0 && reopened.TrackPosition(expiring) == 0 &&
                !File.ReadAllText(Path.Combine(directory, "TrackPositions.json")).Contains("audio.example"),
                "Mobile remembers distinct finite tracks without storing their addresses or positions for live radio.");
            store.SaveTrackPosition(track, 0);
            Require(new SessionStore(directory).TrackPosition(track) == 0 &&
                new SessionStore(directory).TrackPosition(second) == 140,
                "Restarting or finishing a track clears only that track's saved position.");
            var episode = track with { IsPodcastEpisode = true };
            var unplayed = second with { IsPodcastEpisode = true };
            Require(!reopened.IsPodcastPlayed(episode) && !reopened.IsPodcastPlayed(unplayed),
                "Existing positions do not imply an episode was played.");
            Require(store.MarkPodcastPlayed(episode) && !store.MarkPodcastPlayed(episode) &&
                !store.MarkPodcastPlayed(row) && !store.MarkPodcastPlayed(track) &&
                !store.MarkPodcastPlayed(expiring with { IsPodcastEpisode = true }),
                "Completing a podcast is recorded once, and never records live, ordinary or expiring tracks.");
            var history = new SessionStore(directory);
            Require(history.IsPodcastPlayed(episode with { Name = "Renamed episode" }) &&
                !history.IsPodcastPlayed(unplayed) && !history.IsPodcastPlayed(track) &&
                history.TrackPosition(second) == 140 && !File.ReadAllText(Path.Combine(directory, "PlayedPodcasts.json")).Contains("audio.example"),
                "Playing history uses stable private keys and survives relaunch separately from resume positions.");
            var keyedEpisode = expiring with { IsPodcastEpisode = true, PodcastEpisodeKey = new string('A', 64) };
            var refreshedEpisode = keyedEpisode with { Url = new Uri("https://audio.example/episode.mp3?token=replacement") };
            store.SaveTrackPosition(keyedEpisode, 95);
            Require(new SessionStore(directory).TrackPosition(refreshedEpisode) == 95,
                "A podcast with a stable feed identity resumes after its enclosure URL changes.");
            Require(store.MarkPodcastPlayed(keyedEpisode) && new SessionStore(directory).IsPodcastPlayed(refreshedEpisode) &&
                !File.ReadAllText(Path.Combine(directory, "TrackPositions.json")).Contains("token=") &&
                !File.ReadAllText(Path.Combine(directory, "PlayedPodcasts.json")).Contains("token="),
                "Played follows the episode without retaining an expiring enclosure URL.");
            var migratedEpisode = episode with { PodcastEpisodeKey = new string('B', 64) };
            Require(new SessionStore(directory).IsPodcastPlayed(migratedEpisode),
                "The new feed identity still recognizes existing Played history.");
            Require(ResultView.AvailableOrders([episode, unplayed], podcastHistory: true).Contains(ResultOrder.UnplayedFirst) &&
                !ResultView.AvailableOrders([episode, unplayed]).Contains(ResultOrder.PlayedFirst) &&
                !ResultView.AvailableOrders([track], podcastHistory: true).Contains(ResultOrder.PlayedFirst),
                "Played sorting is offered only on mobile episode results.");
            var mixed = new[] { row, unplayed, episode, track };
            Require(new ResultView(Order: ResultOrder.PlayedFirst).Apply(mixed, isPlayed: history.IsPodcastPlayed)
                .SequenceEqual([episode, unplayed, row, track]) &&
                new ResultView(Order: ResultOrder.UnplayedFirst).Apply(mixed, isPlayed: history.IsPodcastPlayed)
                .SequenceEqual([unplayed, episode, row, track]),
                "Played and unplayed sorts keep unrelated rows last and preserve order within each group.");
            Require(RadioGenres.FilterNames("jAz").Contains("Jazz") &&
                RadioGenres.FilterNames("bass").Contains("Drum and Bass") &&
                RadioGenres.FilterNames("notagenre123").Length == 0 &&
                RadioGenres.FilterNames(" ").SequenceEqual(RadioGenres.Names),
                "Genre filtering matches partial text immediately and clearing restores the catalogue.");
            for (int i = 0; i < 100; i++)
                store.SaveTrackPosition(track with { Url = new Uri($"https://audio.example/{i}.mp2") }, i + 10);
            var bounded = new SessionStore(directory);
            Require(bounded.TrackPosition(second) == 0 &&
                bounded.TrackPosition(track with { Url = new Uri("https://audio.example/99.mp2") }) == 109,
                "Only the most recent 100 unfinished tracks are retained.");
            var insecure = row with { Url = new Uri("http://audio.example/saved-station") };
            var signed = row with { Url = new Uri("https://audio.example/live?token=fixture") };
            var roundTrip = FavouritePlaylist.Parse(FavouritePlaylist.Export([row, track, insecure, signed]));
            Require(roundTrip.Stations.Select(item => (item.Url, item.Name, item.Format, item.IsTrack))
                .SequenceEqual(new[] { row, track, insecure }.Select(item => (item.Url, item.Name, item.Format, item.IsTrack))),
                "Favourites playlists preserve item order, format, type, and Unicode names without saving signed links");
            var mobileImport = FavouritePlaylist.Parse(FavouritePlaylist.Export([insecure, track]), httpsOnly: true);
            Require(mobileImport.Stations is [{ IsTrack: true, Format: "MP2" }] && mobileImport.Skipped == 1,
                "Mobile import excludes HTTP-only entries");
            var plsImport = FavouritePlaylist.Parse("""
                [playlist]
                Title2=Episode Two
                File2=https://audio.example/episode.mp3
                Length2=300
                Title1=Radio One
                File1=https://audio.example/live
                Length1=-1
                File3=https://audio.example/live
                File4=http://audio.example/http-only
                File5=https://audio.example/live?token=fixture
                NumberOfEntries=5
                Version=2
                """u8, httpsOnly: true);
            Require(plsImport.Stations is [{ Name: "Radio One", IsTrack: false }, { Name: "Episode Two", IsTrack: true }]
                && plsImport.Skipped == 3, "PLS import preserves order, names and track types and applies the same mobile URL rules");
            Require(store.ImportFavourites([track, track]) == 1 &&
                new SessionStore(directory).ReadFavourites().SequenceEqual([row, track]), "Mobile favourites import merges duplicates and persists once");
            bool refusedHls = false;
            try { FavouritePlaylist.Parse("#EXTM3U\n#EXT-X-TARGETDURATION:10\nhttps://audio.example/segment.mp3\n"u8); }
            catch (InvalidDataException) { refusedHls = true; }
            Require(refusedHls, "An HLS segment manifest is not a favourites playlist");
            Require(!store.SetFavourite(row with { Url = new Uri("https://audio.example/live?signature=test") }, true),
                "Expiring media URLs must stay out of favourites");
            Require(store.SetFavourite(row, false) && new SessionStore(directory).ReadFavourites().SequenceEqual([track]),
                "Removed favourites must stay removed");
        }
        finally
        {
            File.Delete(Path.Combine(directory, "Favourites.json"));
            File.Delete(Path.Combine(directory, "FavouriteLibrary.json"));
            File.Delete(Path.Combine(directory, "Place.json"));
            File.Delete(Path.Combine(directory, "Alarm.json"));
            File.Delete(Path.Combine(directory, "TrackPositions.json"));
            File.Delete(Path.Combine(directory, "PlayedPodcasts.json"));
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
        return 32;

        void WriteAudio(string value) => response.Write(System.Text.Encoding.ASCII.GetBytes(value));

        void WriteTitle(string value)
        {
            int blocks = (value.Length + 15) / 16;
            response.WriteByte((byte)blocks);
            WriteAudio(value.PadRight(blocks * 16, '\0'));
        }
    }

    private static void Require(bool passed, string message)
    {
        if (!passed) throw new InvalidOperationException(message);
    }

    internal static async Task<int> CheckSearchHeartbeatAsync()
    {
        using var cancelledQuickly = new CancellationTokenSource();
        int shortSearchPulses = 0;
        var shortSearch = SearchHeartbeat.RunAsync(() => shortSearchPulses++, cancelledQuickly.Token);
        cancelledQuickly.Cancel();
        await shortSearch;
        Require(shortSearchPulses == 0, "A short search must not emit a progress pulse");

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var first = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        int pulseCount = 0;
        var running = SearchHeartbeat.RunAsync(() =>
        {
            if (++pulseCount == 1) first.SetResult(clock.Elapsed);
            if (pulseCount == 2)
            {
                second.SetResult(clock.Elapsed);
                stop.Cancel();
            }
        }, stop.Token);
        var firstPulse = await first.Task.WaitAsync(stop.Token);
        var secondPulse = await second.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await running;
        Require(firstPulse >= TimeSpan.FromMilliseconds(1900) && secondPulse >= TimeSpan.FromMilliseconds(3900),
            "Search progress pulses should begin and recur at two-second intervals");
        Require(pulseCount == 2, "A cancelled heartbeat must stop emitting progress pulses");
        return 3;
    }

    private sealed class TimerClock : TimeProvider
    {
        private long elapsed;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => elapsed;
        internal void Advance(TimeSpan duration) => elapsed += duration.Ticks;
    }
}
