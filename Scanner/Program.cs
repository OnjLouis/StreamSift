using System.Text.Json;
using System.Text.Json.Serialization;
using System.Runtime.InteropServices;
using StreamSift;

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
    row.EpisodeDurationSeconds, row.EpisodeDurationLabel, row.PodcastComment, row.LocalOnly);

static string FmStateReply(FmdxLiveState state, bool supportsMono = true)
{
    string mode = supportsMono ? state.ForcedMono switch { true => "1", false => "0", _ => "?" } : "";
    return FormattableString.Invariant($"frequency {state.Frequency:0.###}\t{state.StationName}\t{mode}");
}

if (args is ["--refresh-radio"])
{
    await DirectoryDiscovery.PrepareRadioBrowserAsync();
    return 0;
}

if (args is ["--fm-receivers"] or ["--radio-receivers"] or ["--fm-relay"] or ["--fm-guest-access"])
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
        var receiver = JsonSerializer.Deserialize(await Console.In.ReadLineAsync(deadline.Token) ?? "", ScannerJson.Default.FmdxReceiver);
        if (receiver == null || receiver.Name.Length is < 1 or > 180 || receiver.Address.Query.Length != 0 ||
            (receiver.Local ? receiver.Kiwi != null || !LocalMedia.TryInput(receiver.Address.AbsoluteUri, out _) :
             receiver.Kiwi == null ? !PublicNetwork.TryUrl(receiver.Address.AbsoluteUri, null, out var receiverURL) ||
                receiverURL.Scheme != Uri.UriSchemeHttps : !KiwiCatalogue.TryAddress(receiver.Address.AbsoluteUri, out _)))
            return 2;
        if (args[0] == "--fm-guest-access")
        {
            var access = receiver.HasSessionTuning ? FmdxGuestAccess.Allowed :
                await FmdxTuner.ReadGuestAccessAsync(fmClient, receiver, deadline.Token);
            Console.WriteLine(access.ToString().ToLowerInvariant());
            return 0;
        }
        using var buffered = await FmdxAudio.OpenAsync(receiver, deadline.Token);
        await buffered.PrimeAsync(deadline.Token);
        using var relay = new FmdxRelay(token => FmdxAudio.OpenAsync(receiver, token), () => { }, receiver.Name,
            receiver.HasSessionTuning ? null : token => FmdxTuner.TitleAsync(fmClient, receiver, token),
            buffered, kiwi: receiver.HasSessionTuning);
        Console.WriteLine(relay.Address.AbsoluteUri);
        while (await Console.In.ReadLineAsync() is { } command)
        {
            if (command == "playing")
            {
                Console.WriteLine(relay.IsPlaying ? "yes" : relay.EndReason ?? "no");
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
                                transcript.Revision, transcript.Text, transcript.Error);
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
                    Console.WriteLine(state is { } current ? FmStateReply(current, supportsMono) : "error Frequency unavailable.");
                }
                else if (command == "frequency")
                {
                    var state = await FmdxTuner.ReadLiveStateAsync(fmClient, receiver, tuningDeadline.Token);
                    Console.WriteLine(state is { } reported ? FmStateReply(reported) : "error Frequency unavailable.");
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
        OperationCanceledException or JsonException or System.Net.WebSockets.WebSocketException)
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
    int? EpisodeDurationSeconds, string? EpisodeDurationLabel, string? PodcastComment, bool LocalOnly = false);
internal sealed record FavouriteReply(ResultRow[] Stations, int Skipped, bool IsStreamSiftExport);
internal sealed record SharedSyncRequest(SharedFavouriteGroup[] Groups, string? Checkpoint, bool Merge);
internal sealed record SharedSyncGroup(string Key, ResultRow[] Stations);
internal sealed record SharedSyncReply(SharedSyncGroup[]? Groups, string? Checkpoint, string? Error = null,
    bool Conflict = false, string? Summary = null);
internal sealed record ReceiverList(FmdxReceiver[] Rows, string Status);
internal sealed record ReceiverListeningReply(int? SignalDbm, bool NarrowBandwidth, int? SquelchDbm,
    string? Decoder, int? ToneHz, ReceiverDecoder[] Decoders, int Revision, string? Transcript, string? Error)
{
    public KiwiPassband? Passband { get; init; }
    public KiwiPassband? DefaultPassband { get; init; }
    public int? CutoffLimitHz { get; init; }
    public string[]? BandwidthPresets { get; init; }
    public KiwiPassband[]? PresetPassbands { get; init; }
}
internal sealed record Reply(ResultRow[] Stations, int Requests, int Unreachable, bool LimitReached, string Method, int Attempts, int FailedMethods,
    bool EntryWasWebsite, bool EntryWasFileIndex, bool PreferListedOrder, string? ListingNotice, PodcastShow[] PodcastShows, MediaFolder[] Folders);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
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
