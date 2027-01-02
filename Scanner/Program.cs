using System.Text.Json;
using System.Text.Json.Serialization;
using System.Runtime.InteropServices;
using StreamSift;

if (OperatingSystem.IsMacOS())
    DirectoryClient.Identify("macOS", Environment.GetEnvironmentVariable("STREAMSIFT_RELEASE"));

static string Argument(SearchMethod method) => method switch
{
    SearchMethod.Browser => "--browser-json",
    SearchMethod.Directory => "--directory-json",
    SearchMethod.Podcast => "--podcast-json",
    _ => "--json"
};

static ResultRow ScannerRow(Station row) => new(row.Name, row.Url.AbsoluteUri, row.Format, row.Bitrate,
    row.FoundOn.AbsoluteUri, row.Listeners, row.IsVideo, row.IsHls, row.IsTrack, row.DateModified, row.DateModifiedLabel,
    row.FileSizeBytes, row.FileSizeLabel, row.ScanTitle,
    row.IsPodcastEpisode, row.DatePublished?.UtcDateTime.ToString("O"), row.DatePublishedLabel,
    row.EpisodeDurationSeconds, row.EpisodeDurationLabel, row.PodcastComment, row.LocalOnly, row.PodcastEpisodeKey);

static string FmStateReply(FmdxLiveState state, bool supportsMono, Uri address)
{
    string mode = supportsMono ? state.ForcedMono switch { true => "1", false => "0", _ => "?" } : "";
    var details = FmdxTuner.RecentReport(address) is { } report ? $" Transmitter: {report}" : "";
    return FormattableString.Invariant($"frequency {state.Frequency:0.###}\t{state.StationName}{details}\t{mode}");
}

if (args is ["--refresh-radio"])
{
    await DirectoryDiscovery.PrepareRadioBrowserAsync();
    return 0;
}

if (args is ["--fm-receivers"] or ["--radio-receivers"] or ["--fm-relay"] or ["--fm-direct"] or ["--audio-direct"] or ["--fm-guest-access"])
{
    try
    {
        using var fmClient = PublicNetwork.CreateClient();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        if (args[0] == "--radio-receivers")
        {
            var (rows, status) = await new ReceiverCatalogue().GetAsync(fmClient, deadline.Token);
            await JsonSerializer.SerializeAsync(Console.OpenStandardOutput(), new ReceiverList(rows, status), ScannerJson.Default.ReceiverList);
            return 0;
        }
        if (args[0] == "--fm-receivers")
        {
            var receivers = await new FmdxCatalogue().GetAsync(fmClient, deadline.Token);
            await JsonSerializer.SerializeAsync(Console.OpenStandardOutput(), receivers, ScannerJson.Default.FmdxReceiverArray);
            return 0;
        }
        var line = await Console.In.ReadLineAsync(deadline.Token) ?? "";
        var media = args[0] == "--audio-direct" ? JsonSerializer.Deserialize(line, ScannerJson.Default.AudioRequest) : null;
        if (args[0] == "--audio-direct" && (media == null || media.Address == null || !media.Address.IsAbsoluteUri ||
            media.Name == null || media.Format == null)) return 2;
        var receiver = media == null ? JsonSerializer.Deserialize(line, ScannerJson.Default.FmdxReceiver) :
            new FmdxReceiver(media.Name, "", "", "", media.Address);
        if (receiver == null || media == null && (receiver.Address == null || receiver.Name.Length is < 1 or > 180 || receiver.Address.Query.Length != 0 ||
            (receiver.Local ? !LocalMedia.TryInput(receiver.Address.AbsoluteUri, out _) :
             receiver.Kiwi == null ? !PublicNetwork.TryUrl(receiver.Address.AbsoluteUri, null, out _) :
                !KiwiCatalogue.TryAddress(receiver.Address.AbsoluteUri, out _))))
            return 2;
        if (args[0] == "--fm-guest-access")
        {
            var access = receiver.HasSessionTuning ? FmdxGuestAccess.Allowed :
                await FmdxTuner.ReadGuestAccessAsync(fmClient, receiver, deadline.Token);
            Console.WriteLine(access.ToString().ToLowerInvariant());
            return 0;
        }
        if (media != null) deadline.CancelAfter(TimeSpan.FromSeconds(media.Position > 0 ? 90 : 25));
        using var buffered = media == null ? await FmdxAudio.OpenAsync(receiver, deadline.Token) :
            await MediaInput.OpenAsync(new Station(media.Name, media.Address, media.Format, null, media.Address, media.Hls,
                IsTrack: media.Track) { LocalOnly = media.Local }, deadline.Token);
        bool builtIn = args[0] == "--fm-direct" || media != null;
        if (!builtIn) await buffered.PrimeAsync(deadline.Token);
        using IReceiverPlayback relay = builtIn ? new DirectReceiver(buffered, () => { }) { SourceName = receiver.Name,
            FmAddress = media == null && !receiver.HasSessionTuning ? receiver.Address : null,
            StartPosition = Math.Clamp(media?.Position ?? 0, 0, 604800) } :
            new FmdxRelay(token => FmdxAudio.OpenAsync(receiver, token), () => { }, receiver.Name,
                receiver.HasSessionTuning ? null : token => FmdxTuner.TitleAsync(fmClient, receiver, token),
                buffered, kiwi: receiver.HasSessionTuning);
        if (relay is DirectReceiver direct)
        {
            direct.ConfigureOutput(int.TryParse(Environment.GetEnvironmentVariable("STREAMSIFT_RECEIVER_VOLUME"), out int volume)
                ? volume : 100, Environment.GetEnvironmentVariable("STREAMSIFT_RECEIVER_OUTPUT"));
            await direct.StartAsync(deadline.Token);
            Console.WriteLine("ready");
        }
        else Console.WriteLine(((FmdxRelay)relay).Address.AbsoluteUri);
        Task<string?>? fmMetadata = null;
        string? rds = null;
        long nextMetadata = 0;
        async Task<string?> ReadRds()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            try { return await FmdxTuner.TitleAsync(fmClient, receiver, timeout.Token); }
            catch (Exception e) when (e is IOException or JsonException or HttpRequestException or
                OperationCanceledException or InvalidDataException or InvalidOperationException) { return null; }
        }
        while (await Console.In.ReadLineAsync() is { } command)
        {
            if (relay is DirectReceiver audioPlayer && command.StartsWith("seek ", StringComparison.Ordinal) &&
                int.TryParse(command[5..], out int seekSeconds))
            {
                Console.WriteLine(audioPlayer.TrySeek(seekSeconds) ? "ok" : "unavailable");
                continue;
            }
            if (command == "spectrum")
            {
                Console.WriteLine(relay is DirectReceiver playing ? Convert.ToBase64String(playing.Spectrum()) : "");
                continue;
            }
            if (relay is DirectReceiver player && command.Split(' ', 3) is ["output", var volumeText, var device] &&
                int.TryParse(volumeText, out int percent))
            {
                try
                {
                    player.ConfigureOutput(percent, System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(device)));
                    Console.WriteLine("ok");
                }
                catch (FormatException) { Console.WriteLine("error Invalid audio output."); }
                continue;
            }
            if (relay is DirectReceiver recorder && command.Split(' ', 3) is ["record", var recordingFormat, var recordingFolder])
            {
                try
                {
                    string path = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(recordingFolder));
                    var fields = recordingFormat.Split(':', 3);
                    int threshold = fields.Length >= 2 && int.TryParse(fields[1], out int level) ? level : 0;
                    string result;
                    if (fields.Length == 3)
                    {
                        string times = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(fields[2]));
                        result = times.Split('|') is [var from, var until] &&
                            RecordingWindow.TryCreate(from, until, DateTimeOffset.Now, out var plan)
                            ? recorder.ScheduleRecording(plan, path, fields[0], threshold) : RecordingWindow.Invalid;
                    }
                    else result = recorder.ToggleRecording(path, fields[0], threshold);
                    Console.WriteLine(result.ReplaceLineEndings(" "));
                }
                catch (FormatException) { Console.WriteLine("Invalid recording folder."); }
                continue;
            }
            if (command == "status" && relay is DirectReceiver monitor)
            {
                if (media == null && !receiver.HasSessionTuning)
                {
                    if (fmMetadata is { IsCompletedSuccessfully: true }) rds = fmMetadata.Result;
                    if (Environment.TickCount64 >= nextMetadata)
                    {
                        nextMetadata = Environment.TickCount64 + 10000;
                        fmMetadata = ReadRds();
                    }
                }
                string title = monitor.Title ?? rds ?? "";
                Console.WriteLine($"{monitor.Position}\t{(monitor.Recording ? 1 : monitor.Scheduled ? 2 : 0)}\t{monitor.RecordingStatus}\t{monitor.Duration ?? 0}\t{monitor.BufferedSeconds}\t{title.ReplaceLineEndings(" ")}");
                continue;
            }
            if (command == "playing")
            {
                Console.WriteLine(relay.IsPlaying ? "yes" : relay is DirectReceiver { Completed: true } ? "finished" : relay.EndReason ?? "no");
                continue;
            }
            if (!relay.IsPlaying)
            {
                Console.WriteLine("error Play this receiver to tune it.");
                continue;
            }
            using var tuningDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            try
            {
                if (relay.PlayingSession is { } session)
                {
                    if (command == "current")
                        Console.WriteLine(FormattableString.Invariant($"kiwi {session.Frequency:0.######}\t{session.Band.Minimum:0.######}\t{session.Band.Maximum:0.######}\t{session.Mode}\t{string.Join(',', session.SupportedModes)}"));
                    else if (command == "step")
                        Console.WriteLine(FormattableString.Invariant($"step {session.AutomaticStepKHz(session.Frequency, session.Mode)}"));
                    else if (command.Split(' ') is ["listening", var previous] &&
                        int.TryParse(previous, out var revision) && revision >= -1)
                    {
                        if (session is OpenWebRxAudio web)
                        {
                            var listeningOptions = web.Controls.Options;
                            var transcript = web.Controls.ReadTranscript(revision);
                            var decoders = web.Controls.Decoders.Where(value => value.Supports(web.Mode)).ToArray();
                            var state = new ReceiverListeningReply(session.SignalDbm, listeningOptions.NarrowFilter,
                                listeningOptions.SquelchDbm, listeningOptions.Decoder, listeningOptions.ToneHz, decoders,
                                transcript.Revision, transcript.Text, transcript.Error)
                            {
                                Profiles = web.Controls.Profiles.ToArray(), ActiveProfile = web.Controls.ActiveProfile
                            };
                            Console.WriteLine(JsonSerializer.Serialize(state, ScannerJson.Default.ReceiverListeningReply));
                        }
                        else
                        {
                            var state = new ReceiverListeningReply(session.SignalDbm,
                                false, null, null, null, [], 0, null, null);
                            if (session is KiwiAudio kiwi)
                            {
                                state = state with
                                {
                                    Passband = kiwi.Passband, DefaultPassband = kiwi.DefaultPassband,
                                    CutoffLimitHz = kiwi.CutoffLimitHz, BandwidthPresets = kiwi.AmPresets(),
                                    PresetPassbands = kiwi.AmPresets().Select((_, index) =>
                                        KiwiPassband.Preset(index) ?? kiwi.DefaultPassband).ToArray()
                                };
                            }
                            Console.WriteLine(JsonSerializer.Serialize(state, ScannerJson.Default.ReceiverListeningReply));
                        }
                    }
                    else if (command is "bandwidth 0" or "bandwidth 1")
                    {
                        bool narrow = command == "bandwidth 1";
                        if (session is OpenWebRxAudio web) await web.SetBandwidthAsync(narrow, tuningDeadline.Token);
                        else if (session is KiwiAudio kiwi) await kiwi.SetBandwidthAsync(narrow, tuningDeadline.Token);
                        else { Console.WriteLine("error This receiver does not support changing bandwidth."); continue; }
                        Console.WriteLine(command);
                    }
                    else if (session is KiwiAudio kiwiFilter && command.StartsWith("passband ", StringComparison.Ordinal))
                    {
                        KiwiPassband? range = null;
                        if (command != "passband default")
                        {
                            if (command.Split(' ') is not [_, var low, var high] ||
                                !KiwiPassband.TryParse(low, high, kiwiFilter.CutoffLimitHz, out range))
                                throw new InvalidDataException(KiwiPassband.RangeHelp(kiwiFilter.CutoffLimitHz));
                        }
                        await kiwiFilter.SetPassbandAsync(range, tuningDeadline.Token);
                        Console.WriteLine("Bandwidth change sent.");
                    }
                    else if (session is OpenWebRxAudio live && command.Split(' ') is ["profile", var encoded])
                    {
                        var id = live.Controls.Profiles.FirstOrDefault(item =>
                            Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(item.Id)) == encoded)?.Id;
                        if (id == null) throw new InvalidDataException("That profile is no longer available.");
                        await live.SelectProfileAsync(id, tuningDeadline.Token);
                        Console.WriteLine("Profile changed.");
                    }
                    else if (session is OpenWebRxAudio filter &&
                        command.Split(' ') is ["configure", var squelch, var decoder, var tone] &&
                        int.TryParse(squelch, out var threshold) && int.TryParse(tone, out var offset))
                    {
                        await filter.ConfigureListeningAsync(threshold, decoder == "off" ? null : decoder, offset, tuningDeadline.Token);
                        Console.WriteLine("Listening options sent.");
                    }
                    else if (command.Split(' ') is ["tune", var frequency, var mode] &&
                        KiwiCatalogue.TryFrequency(frequency, session.Band, out var target) &&
                        Enum.TryParse<KiwiMode>(mode, out var selectedMode) && session.SupportedModes.Contains(selectedMode))
                    {
                        await session.TuneAsync(target, selectedMode, tuningDeadline.Token);
                        Console.WriteLine(FormattableString.Invariant($"sent {target:0.######}"));
                    }
                    else Console.WriteLine("error Enter a frequency in the active receiver range.");
                }
                else if (command == "signal")
                {
                    var state = await FmdxTuner.ReadLiveStateAsync(fmClient, receiver, tuningDeadline.Token);
                    Console.WriteLine(state?.SignalLevel is { } level
                        ? FormattableString.Invariant($"Signal level {(level < 0 ? "minus " : "")}{Math.Abs(level):0.#} dBf.")
                        : "Signal level unavailable.");
                }
                else if (command == "current")
                {
                    bool supportsMono = await FmdxTuner.VerifyGuestControlsAsync(fmClient, receiver, tuningDeadline.Token);
                    var state = await FmdxTuner.ReadLiveStateAsync(fmClient, receiver, tuningDeadline.Token);
                    Console.WriteLine(state is { } current ? FmStateReply(current, supportsMono, receiver.Address) : "error Frequency unavailable.");
                }
                else if (command == "frequency")
                {
                    var state = await FmdxTuner.ReadLiveStateAsync(fmClient, receiver, tuningDeadline.Token);
                    Console.WriteLine(state is { } reported ? FmStateReply(reported, true, receiver.Address) : "error Frequency unavailable.");
                }
                else if (command is "mono 0" or "mono 1")
                {
                    bool confirmed = await FmdxTuner.SetForcedMonoAsync(fmClient, receiver, command == "mono 1",
                        () => relay.IsPlaying, tuningDeadline.Token);
                    Console.WriteLine(confirmed ? command : "error The receiver did not confirm the audio mode.");
                }
                else if (command.StartsWith("tune ", StringComparison.Ordinal) &&
                    FmdxTuner.TryFrequency(command[5..], out var mhz) &&
                    await FmdxTuner.TuneAsync(fmClient, receiver, mhz, () => relay.IsPlaying, tuningDeadline.Token))
                    Console.WriteLine(FormattableString.Invariant($"frequency {mhz:0.###}"));
                else
                    Console.WriteLine("error The receiver did not confirm tuning.");
            }
            catch (InvalidDataException error) { Console.WriteLine("error " + error.Message); }
            catch (Exception error) when (error is IOException or HttpRequestException or OperationCanceledException or
                System.Net.WebSockets.WebSocketException or JsonException)
            {
                Console.WriteLine(command.Split(' ', 2)[0] switch
                {
                    "mono" => "error The receiver did not confirm the audio mode.",
                    "signal" => "Signal level unavailable.",
                    "bandwidth" or "passband" => "error The bandwidth change could not be sent.",
                    "listening" or "configure" => "error The receiver's listening options are unavailable.",
                    _ => "error The receiver did not confirm tuning."
                });
            }
        }
        return 0;
    }
    catch (Exception error) when (error is IOException or InvalidDataException or HttpRequestException or
        OperationCanceledException or JsonException or System.Net.WebSockets.WebSocketException or System.ComponentModel.Win32Exception)
    {
        Console.Error.WriteLine("The public radio receiver did not respond.");
        return 9;
    }
}

if (args is ["--sync-favourites", var folder])
{
    SharedSyncReply reply;
    try
    {
        using var syncInput = Console.OpenStandardInput();
        var data = await FavouritePlaylist.ReadDocumentAsync(syncInput);
        var request = JsonSerializer.Deserialize(data, ScannerJson.Default.SharedSyncRequest) ??
            throw new InvalidDataException("No favourites library was supplied.");
        var previous = SharedFavouriteFolder.ReadCheckpoint(request.Checkpoint);
        var synced = SharedFavouriteFolder.Sync(folder, request.Groups, previous, request.Merge);
        var changed = !SharedFavouriteFolder.Matches(request.Groups, synced.Checkpoint);
        var localOnly = request.Groups.Select(group => group with
        {
            Stations = group.Stations.Where(station => !SharedFavouriteFolder.CanShare(station)).ToArray()
        });
        var groups = changed ? synced.Groups.Concat(localOnly)
            .GroupBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
            .Select(group => new SharedSyncGroup(group.Key, group.SelectMany(row => row.Stations)
                .DistinctBy(station => station.Url).Select(station => ScannerRow(station) with
                {
                    DatePublished = station.DatePublished?.ToString("O")
                }).ToArray()))
            .Where(group => group.Stations.Length != 0).OrderBy(group => group.Key.Length != 0).ToArray() : null;
        reply = new(groups, SharedFavouriteFolder.WriteCheckpoint(synced.Checkpoint),
            Summary: SharedFavouriteFolder.SyncSummary(request.Groups));
    }
    catch (SharedFavouriteConflictException)
    {
        reply = new(null, null, Conflict: true);
    }
    catch (InvalidDataException error)
    {
        reply = new(null, null, error.Message);
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
    {
        reply = new(null, null, "The shared favourites could not be read or saved. Check that the folder is available offline and let your cloud provider finish syncing before trying again.");
    }
    await JsonSerializer.SerializeAsync(Console.OpenStandardOutput(), reply, ScannerJson.Default.SharedSyncReply);
    return 0;
}

if (args is ["--import-favourites"] or ["--export-favourites"] or ["--import-opml"] or ["--export-opml"])
{
    try
    {
        using var playlistInput = Console.OpenStandardInput();
        using var playlistOutput = Console.OpenStandardOutput();
        if (args[0] == "--import-opml")
        {
            var imported = await PodcastOpml.ReadAsync(playlistInput);
            var reply = new FavouriteReply(imported.Shows.Select(PodcastOpml.AsFavourite).Select(ScannerRow).ToArray(),
                imported.Duplicates + imported.Invalid, false);
            await JsonSerializer.SerializeAsync(playlistOutput, reply, ScannerJson.Default.FavouriteReply);
        }
        else if (args[0] == "--import-favourites")
        {
            var imported = await FavouritePlaylist.ReadAsync(playlistInput);
            var reply = new FavouriteReply(imported.Stations.Select(ScannerRow).ToArray(), imported.Skipped,
                imported.IsStreamSiftExport);
            await JsonSerializer.SerializeAsync(playlistOutput, reply, ScannerJson.Default.FavouriteReply);
        }
        else
        {
            var data = await FavouritePlaylist.ReadDocumentAsync(playlistInput);
            var entries = JsonSerializer.Deserialize(data, ScannerJson.Default.StationArray) ??
                throw new InvalidDataException("No favourites were supplied.");
            await playlistOutput.WriteAsync(args[0] == "--export-opml"
                ? PodcastOpml.Export(PodcastOpml.FromFavourites(entries)) : FavouritePlaylist.Export(entries));
        }
        return 0;
    }
    catch (Exception error) when (error is IOException or InvalidDataException or JsonException or ArgumentException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine("The favourites playlist could not be read or written.");
        return 8;
    }
}

SearchMethod? selected = args.FirstOrDefault() switch
{
    "--json" => SearchMethod.Passive,
    "--browser-json" => SearchMethod.Browser,
    "--directory-json" => SearchMethod.Directory,
    "--podcast-json" => SearchMethod.Podcast,
    _ => null
};
var options = args.Skip(1).ToArray();
bool fallback = options.Contains("--fallback");
bool progressive = options.Contains("--progress");
if (selected is not SearchMethod method || options.Length != (fallback ? 1 : 0) + (progressive ? 1 : 0))
{
    Console.Error.WriteLine("Usage: Scanner (--json | --browser-json | --directory-json | --podcast-json) [--fallback] [--progress] (one website address on standard input)");
    return 2;
}

// Use stdin for the search and optional recent websites, never command-line arguments.
const int SearchLength = 4096, HistoryEntries = 10, HistoryEntryLength = 1024;
char[] input = new char[SearchLength + 2 + HistoryEntries * (HistoryEntryLength + 2) + 1];
int length = await Console.In.ReadBlockAsync(input);
if (length == input.Length) return 3;
var lines = new string(input, 0, length).TrimEnd('\r', '\n').Split('\n');
var searchText = lines[0].TrimEnd('\r');
if (searchText.Length > SearchLength || lines.Length > HistoryEntries + 1 ||
    lines.Skip(1).Any(line => line.TrimEnd('\r').Length > HistoryEntryLength)) return 3;
bool includePodcasts = method == SearchMethod.Passive;
var recentSites = includePodcasts ? lines.Skip(1).Select(line => line.TrimEnd('\r')) : null;
bool nameInput = SearchSequence.CanSearchStation(searchText);
bool hasAddress = (PublicNetwork.TryInput(searchText, out var address) || method == SearchMethod.Passive &&
    LocalMedia.TryInput(searchText, out address)) && !nameInput;
bool stationSearch = nameInput && method is SearchMethod.Passive or SearchMethod.Directory;
if (!hasAddress && !stationSearch) return 3;
if (stationSearch) method = SearchMethod.Directory;

using var client = PublicNetwork.CreateClient(readStreamTitles: true);
if (method == SearchMethod.Browser && !fallback && !BrowserDiscovery.IsAvailable) return 4;
using var cancellation = new CancellationTokenSource();
using var termination = OperatingSystem.IsMacOS()
    ? PosixSignalRegistration.Create(PosixSignal.SIGTERM, context => { context.Cancel = true; cancellation.Cancel(); })
    : null;
Action<Station>? verified = progressive ? row =>
{
    Console.Out.WriteLine("row:" + JsonSerializer.Serialize(ScannerRow(row), ScannerJson.Default.ResultRow));
    Console.Out.Flush();
} : null;
SearchRun run;
try
{
    var sequence = new SearchSequence(client);
    run = method == SearchMethod.Podcast
        ? new SearchRun(await sequence.FindPodcastEpisodesAsync(address, cancellation.Token), method, 1, 0)
        : stationSearch ? await sequence.FindStationAsync(searchText, cancellation.Token, recentSites,
            includePodcasts: includePodcasts, listPodcastShows: true, verified: verified) :
        await sequence.FindAsync(searchText, method, fallback, cancellation.Token, (next, number) =>
    {
        if (number > 1)
        {
            // Fallback emits short progress lines before the final compact JSON reply.
            Console.Out.WriteLine(Argument(next));
            Console.Out.Flush();
        }
    }, verified);
}
catch (OperationCanceledException)
{
    return 5;
}
catch (Exception error) when (method == SearchMethod.Browser && (error is IOException or HttpRequestException or InvalidOperationException or
    System.ComponentModel.Win32Exception or System.Net.WebSockets.WebSocketException or JsonException or UnauthorizedAccessException))
{
    Console.Error.WriteLine("Browser-assisted search could not finish.");
    return 6;
}
catch (Exception error) when (method is SearchMethod.Directory or SearchMethod.Podcast && (error is IOException or HttpRequestException or JsonException or UnauthorizedAccessException))
{
    Console.Error.WriteLine("Public directory lookup could not finish.");
    return 7;
}
var found = run.Result;
var output = new Reply(found.Stations.Select(ScannerRow).ToArray(), found.Requests, found.Unreachable, found.LimitReached,
    Argument(run.Method), run.Attempts, run.FailedMethods, found.EntryWasWebsite, found.EntryWasFileIndex,
    found.PreferListedOrder, found.ListingNotice, found.PodcastShows.ToArray(), found.Folders.ToArray());
await JsonSerializer.SerializeAsync(Console.OpenStandardOutput(), output, ScannerJson.Default.Reply);
return 0;

internal sealed record ResultRow(string Name, string Url, string Format, int? Bitrate, string FoundOn, int? Listeners,
    bool IsVideo, bool IsHls, bool IsTrack, DateTime? DateModified, string? DateModifiedLabel, long? FileSizeBytes,
    string? FileSizeLabel, string? ScanTitle, bool IsPodcastEpisode, string? DatePublished, string? DatePublishedLabel,
    int? EpisodeDurationSeconds, string? EpisodeDurationLabel, string? PodcastComment, bool LocalOnly = false, string? PodcastEpisodeKey = null);
internal sealed record FavouriteReply(ResultRow[] Stations, int Skipped, bool IsStreamSiftExport);
internal sealed record SharedSyncRequest(SharedFavouriteGroup[] Groups, string? Checkpoint, bool Merge);
internal sealed record SharedSyncGroup(string Key, ResultRow[] Stations);
internal sealed record SharedSyncReply(SharedSyncGroup[]? Groups, string? Checkpoint, string? Error = null,
    bool Conflict = false, string? Summary = null);
internal sealed record AudioRequest(string Name, Uri Address, string Format, bool Hls, bool Track, bool Local, int Position);
internal sealed record ReceiverList(FmdxReceiver[] Rows, string Status);
internal sealed record ReceiverListeningReply(int? SignalDbm, bool NarrowBandwidth, int? SquelchDbm,
    string? Decoder, int? ToneHz, ReceiverDecoder[] Decoders, int Revision, string? Transcript, string? Error)
{
    public ReceiverProfile[]? Profiles { get; init; }
    public string? ActiveProfile { get; init; }
    public KiwiPassband? Passband { get; init; }
    public KiwiPassband? DefaultPassband { get; init; }
    public int? CutoffLimitHz { get; init; }
    public string[]? BandwidthPresets { get; init; }
    public KiwiPassband[]? PresetPassbands { get; init; }
}
internal sealed record Reply(ResultRow[] Stations, int Requests, int Unreachable, bool LimitReached, string Method, int Attempts, int FailedMethods,
    bool EntryWasWebsite, bool EntryWasFileIndex, bool PreferListedOrder, string? ListingNotice, PodcastShow[] PodcastShows, MediaFolder[] Folders);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AudioRequest))]
[JsonSerializable(typeof(Reply))]
[JsonSerializable(typeof(ResultRow))]
[JsonSerializable(typeof(FavouriteReply))]
[JsonSerializable(typeof(SharedSyncRequest))]
[JsonSerializable(typeof(SharedSyncReply))]
[JsonSerializable(typeof(Station[]))]
[JsonSerializable(typeof(FmdxReceiver))]
[JsonSerializable(typeof(FmdxReceiver[]))]
[JsonSerializable(typeof(ReceiverList))]
[JsonSerializable(typeof(ReceiverListeningReply))]
internal sealed partial class ScannerJson : JsonSerializerContext;
