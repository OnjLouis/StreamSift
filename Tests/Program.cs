using System.Net;
using System.Net.Http.Headers;
using System.Diagnostics.Tracing;
using System.IO.Compression;
using System.Text;
using StreamSift;

if (args is ["--folders"])
{
    using var client = PublicNetwork.CreateClient();
    var scanner = new SearchSequence(client);
    string? query = Console.ReadLine();
    while (query != null)
    {
        var result = (await scanner.FindAsync(query, SearchMethod.Passive, true, CancellationToken.None)).Result;
        Console.WriteLine($"{result.Folders.Count} folder actions, {result.Stations.Count} tracks, limited={result.LimitReached}, {result.ListingNotice}");
        var choice = Console.ReadLine();
        query = result.Folders.FirstOrDefault(f => f.Name == choice)?.Url.AbsoluteUri;
    }
    return;
}

if (args is ["--schedule", var manifestPath, var schedulePath])
{
    string signedIndex = File.ReadAllText(manifestPath);
    byte[] payload = File.ReadAllBytes(schedulePath);
    if (ScheduleUpdates.Validate(signedIndex, payload) == 0 ||
        ScheduleUpdates.Validate(signedIndex.Replace("StreamSift-1 2", "StreamSift-1 3"), payload) != 0)
        throw new InvalidDataException("Directory signature failure.");
    payload[^1] ^= 1;
    if (ScheduleUpdates.Validate(signedIndex, payload) != 0 ||
        FrequencyDirectory.Find(1, 30, ["USB"], "7.880000 Germany", 0, 0, false, false).Length == 0)
        throw new InvalidDataException("Damaged update or offline lookup failure.");
    if (!FrequencyDirectory.Find(1, 30, ["AM"], "3955 KBS", 0, 0, false, false).Any(row => row.Country == "United Kingdom"))
        throw new InvalidDataException("The UK relay of KBS must be listed under its transmitter country.");
    Console.WriteLine("Signed schedule, changed revision, damaged data and offline lookup passed.");
    return;
}

if (args.Length >= 3 && args[0] == "--directory-live")
{
    using var directoryClient = PublicNetwork.CreateClient();
    var mode = new DirectoryDiscovery(directoryClient, args[1]);
    foreach (var input in args[2..])
    {
        var found = SearchSequence.CanSearchStation(input) ? await mode.FindByNameAsync(input, CancellationToken.None) :
            PublicNetwork.TryInput(input, out var website) ? await mode.FindAsync(website, CancellationToken.None) :
            throw new ArgumentException("Invalid public address or station name.");
        Console.WriteLine($"{input}: {found.Stations.Count} verified directory match(es); {found.Unreachable} unavailable.");
        foreach (var station in found.Stations.Take(6))
            Console.WriteLine($"  {station.Name}, {station.Format}, {station.FoundOn.IdnHost}");
    }
    return;
}

if (args is ["--browser-self-test"])
{
    if (!BrowserDiscovery.IsAvailable) throw new InvalidOperationException("Browser test requires Chrome or Edge.");
    const string page = "https://browser-fixture.example/";
    const string mount = "https://audio-fixture.example/ephemeral";
    const string redirect = "https://audio-fixture.example/live";
    const string htmlOnly = "https://audio-fixture.example/not-a-stream";
    const string clip = "https://video-fixture.example/example.webm";
    var browserFixture = new Fixture();
    browserFixture.Text(page, """
        <title>Browser fixture</title>
        <button onclick="start()">Play</button>
        <script>
        fetch('http://127.0.0.1/scan').catch(() => {});
        fetch('/change',{method:'POST',body:'not allowed'}).catch(() => {});
        function start() {
            const media = new Audio('https://audio-fixture.example/ephemeral');
            media.play().catch(() => {});
            const htmlOnly = new Audio('https://audio-fixture.example/not-a-stream');
            htmlOnly.play().catch(() => {});
            const video = document.createElement('video');
            video.muted = true;
            video.src = 'https://video-fixture.example/example.webm';
            document.body.append(video);
            video.play().catch(() => {});
        }
        </script>
        """);
    browserFixture.Redirect(mount, redirect);
    var frame = new byte[900];
    foreach (var offset in new[] { 0, 417 }) new byte[] { 0xff, 0xfb, 0x90, 0x64 }.CopyTo(frame, offset);
    browserFixture.Audio(redirect, frame, "Browser fixture");
    browserFixture.Text(htmlOnly, """<audio src="https://audio-fixture.example/decoy.mp3"></audio>""");
    browserFixture.Audio("https://audio-fixture.example/decoy.mp3", frame);
    browserFixture.Audio(clip, [0x1a, 0x45, 0xdf, 0xa3, 0x80, 0x42, 0x86, 0x81, 1, 0, 0, 0],
        finite: true, type: "video/webm");
    using var browserClient = new HttpClient(browserFixture);
    var browserMode = new BrowserDiscovery(browserClient);
    var found = await browserMode.FindAsync(new Uri(page), CancellationToken.None);
    if (!found.EntryWasWebsite || found.Stations is not [{ Name: "Browser fixture", Format: "MP3" }, { Format: "WebM video", IsVideo: true }] ||
        found.Stations[0].Url.AbsoluteUri != mount ||
        found.Stations[1].Url.AbsoluteUri != clip ||
        browserFixture.Seen.Any(url => url.Contains("127.0.0.1") || url.Contains("/change") || url.Contains("/decoy.mp3")))
        throw new InvalidOperationException("Browser guard, standalone verification or redirect preservation failed.");
    using var cancelBrowser = new CancellationTokenSource(TimeSpan.FromSeconds(1));
    try
    {
        await browserMode.FindAsync(new Uri(page), cancelBrowser.Token);
        throw new InvalidOperationException("Browser cancellation was ignored.");
    }
    catch (OperationCanceledException) when (cancelBrowser.IsCancellationRequested) { }
    Console.WriteLine("Browser audio and video discovery, private requests, write blocking, redirects and cancellation passed.");
    return;
}

if (args.Length > 0)
{
    using var trace = args[0] == "--trace" ? new HttpTrace() : null;
    using var production = PublicNetwork.CreateClient();
    foreach (var input in trace == null ? args : args[1..])
    {
        if (!PublicNetwork.TryInput(input, out var address)) throw new ArgumentException("Invalid public address.");
        var live = (await new SearchSequence(production).FindAsync(input, SearchMethod.Passive, false, CancellationToken.None)).Result;
        Console.WriteLine($"{address.Host}: {live.Stations.Count} stream(s); {live.Requests} requests; {live.Unreachable} unavailable; limit {live.LimitReached}");
        foreach (var station in live.Stations) Console.WriteLine($"{station.Name} | {station.Format} | {station.Bitrate} | {station.Url} | {station.FoundOn}");
    }
    return;
}

var stationsToSave = FavouritePlaylist.Parse("""
    #EXTM3U
    #EXTINF:-1,BBC Radio 1
    https://as-hls-uk-live.akamaized.net/pool_01505109/live/uk/bbc_radio_one/bbc_radio_one.isml/bbc_radio_one-audio%3d320000.norewind.m3u8
    #EXTINF:0,Live playlist with unknown length
    https://radio.example/live.m3u8
    http://93.184.216.34:8000/live
    https://radio.example/get_link?url=https://music.example/live.mp3&lang=es&gdpr=0&gdpr_consent=null
    https://radio.example/list.m3u8?token=secret
    https://radio.example/opaque-session/playlist.m3u8
    https://radio.example/get_link?url=https%3A%2F%2Fmusic.example%2Flive%3Fsig%3Dx
    https://radio.example/chunk.ts
    https://radio.example/audio.m4s
    http://127.0.0.1/live
    """u8);
if (stationsToSave.Stations is not [{ IsHls: true, IsTrack: false }, { IsHls: true, IsTrack: false }, { IsHls: false }, { IsHls: false }] ||
    stationsToSave.Skipped != 6 || !FavouritePlaylist.Parse(FavouritePlaylist.Export(stationsToSave.Stations))
        .Stations.SequenceEqual(stationsToSave.Stations))
    throw new Exception("Stable public HLS, IP and parameterised radio links should round-trip without signed URLs or segments.");

var coverFeed = new Uri("https://example.org/podcast/feed.xml");
var coverTest = PodcastFeed.Read("""
    <rss xmlns:itunes="http://www.itunes.com/dtds/podcast-1.0.dtd"><channel>
    <image><url>show.jpg</url></image>
    <item><itunes:image href="/episode.png"/><enclosure url="one.mp3"/></item>
    <item><itunes:image href="https://127.0.0.1/hidden"/><enclosure url="two.mp3"/></item>
    </channel></rss>
    """u8.ToArray(), coverFeed, coverFeed, CancellationToken.None);
if (coverTest?.Tracks.Select(row => row.PodcastArtwork?.AbsoluteUri).SequenceEqual(
    ["https://example.org/episode.png", "https://example.org/podcast/show.jpg"]) != true)
    throw new Exception("Podcast episode covers override the show image and unsafe covers fall back.");

int checks = 2 + SharedFavouritesChecks.Run();
using (var opml = new MemoryStream(Encoding.UTF8.GetBytes("""
    <opml version="2.0"><body><outline text="News">
      <outline type="rss" text="A &amp; B — 日本語" xmlUrl="https://example.com/one.xml"/>
      <outline title="Duplicate" xmlUrl="https://EXAMPLE.com/one.xml"/>
      <outline type="atom" title="Second" xmlUrl="https://example.com/two.xml"/>
      <outline text="Private" xmlUrl="https://127.0.0.1/secret"/>
      <outline text="Secret" xmlUrl="https://example.com/feed?token=hidden"/>
    </outline></body></opml>
    """)))
{
    var imported = await PodcastOpml.ReadAsync(opml);
    Require(imported.Shows.Length == 2 && imported.Duplicates == 1 && imported.Invalid == 2 &&
        imported.Shows[0].Title == "A & B — 日本語", "Nested OPML imports public feeds and counts rejected entries.");
    var existing = imported.Shows[0] with { Title = "My saved title" };
    var merged = imported.Merge([existing], 256);
    Require(merged.Shows.Length == 2 && merged.Shows[0] == existing && merged.Added == 1 &&
        merged.Duplicates == 2, "OPML preserves existing subscriptions and skips duplicates.");
    using var exported = new MemoryStream(PodcastOpml.Export(merged.Shows));
    Require((await PodcastOpml.ReadAsync(exported)).Shows.SequenceEqual(merged.Shows),
        "OPML round trip preserves order, escaped text and Unicode.");
    Require(imported.Merge([existing], 1).OverLimit == 1, "OPML respects the subscription limit.");
    foreach (string bad in new[] { "<opml><body>", "<rss/>", "<!DOCTYPE opml><opml><body/></opml>" })
    {
        try
        {
            using var input = new MemoryStream(Encoding.UTF8.GetBytes(bad));
            await PodcastOpml.ReadAsync(input);
            throw new Exception("Accepted invalid OPML.");
        }
        catch (InvalidDataException) { checks++; }
    }
}
Require(SearchSequence.CanSearchStation("#ThePlaylist") && SearchSequence.CanSearchStation("#StroongeCast") &&
    SearchSequence.CanSearchStation("#The_Playlist") && !SearchSequence.CanSearchStation("#") &&
    SearchSequence.StationText("#StroongeCast") == "StroongeCast" &&
    SearchSequence.StationText("#The_Playlist") == "The Playlist" &&
    SearchSequence.StationText("https://radio.example/live#tag") == "https://radio.example/live#tag",
    "Hashtags become search terms without stripping URL fragments.");

Require(LocalMedia.TryInput("http://100.64.17.5:8073/", out var localReceiver) &&
    !PublicNetwork.TryInput(localReceiver.AbsoluteUri, out _) && LocalMedia.TryInput("https://radio.local/", out _) &&
    LocalMedia.TryInput("http://radio.lan:8073/", out _) && !PublicNetwork.TryInput("http://radio.lan:8073/", out _) &&
    !LocalMedia.TryInput("http://169.254.169.254/", out _) && !LocalMedia.TryInput("https://example.com/", out _) &&
    !LocalMedia.TryInput("http://user:password@192.168.1.1/radio", out _),
    "An explicit local URL uses the scoped path while public discovery still refuses private or metadata targets.");

DirectoryClient.Identify("Windows", "1.6.5.42");
if (DirectoryClient.UserAgent != "StreamSift/1.6.5 (Windows)") throw new Exception("Directory release format");
DirectoryClient.Identify("private-name", "1.6.5");
if (DirectoryClient.UserAgent != "StreamSift") throw new Exception("Unknown platform leaked");
DirectoryClient.Identify("Android", "invalid");
if (DirectoryClient.UserAgent != "StreamSift") throw new Exception("Invalid release leaked");

void Require(bool condition, string message)
{
    if (!condition) throw new Exception(message);
    checks++;
}

var fallbackUri = new Uri("https://radio.example/live");
var fallbackHit = new SearchResult([new Station("Verified", fallbackUri, "MP3", 128, fallbackUri, false)], 2, 0, false);
var fallbackMiss = new SearchResult([], 3, 1, true);
foreach (var first in new[] { SearchMethod.Passive, SearchMethod.Browser, SearchMethod.Directory })
{
    var order = new List<SearchMethod>();
    var result = await SearchSequence.RunAsync(first, true, (_, _) => Task.FromResult(order.Count == 3 ? fallbackHit : fallbackMiss),
        CancellationToken.None, (method, number) => { order.Add(method); Require(number == order.Count, "Attempt numbering."); });
    SearchMethod[] expected = first switch
    {
        SearchMethod.Passive => [SearchMethod.Passive, SearchMethod.Directory, SearchMethod.Browser],
        SearchMethod.Directory => [SearchMethod.Directory, SearchMethod.Passive, SearchMethod.Browser],
        _ => [SearchMethod.Browser, SearchMethod.Passive, SearchMethod.Directory]
    };
    Require(order.SequenceEqual(expected) &&
        result.Method == order[2] && result.Attempts == 3 && result.FailedMethods == 0 &&
        result.Result.Stations.Count == 1 && result.Result.Requests == 8 && result.Result.Unreachable == 2 && result.Result.LimitReached,
        "Automatic fallback tries both other methods in order and preserves the verified source and counts.");
}

int fallbackCalls = 0;
var manual = await SearchSequence.RunAsync(SearchMethod.Directory, false, (_, _) =>
    { fallbackCalls++; return Task.FromResult(fallbackMiss); }, CancellationToken.None);
Require(manual.Attempts == 1 && fallbackCalls == 1 && manual.Result.Stations.Count == 0, "Manual mode never falls back.");
var early = await SearchSequence.RunAsync(SearchMethod.Passive, true, (_, _) =>
    { fallbackCalls++; return Task.FromResult(fallbackHit); }, CancellationToken.None);
Require(early.Attempts == 1 && fallbackCalls == 2, "A first-method hit stops fallback.");
var mobileMethods = new List<SearchMethod>();
var mobileFallback = await SearchSequence.RunAsync(SearchMethod.Passive, true, (_, _) => Task.FromResult(fallbackMiss),
    CancellationToken.None, (method, _) => mobileMethods.Add(method), allowBrowser: false);
Require(mobileFallback.Attempts == 2 && mobileMethods.SequenceEqual([SearchMethod.Passive, SearchMethod.Directory]),
    "Website lookup on mobile tries the radio directory without starting a browser.");
var directoryHit = await SearchSequence.RunAsync(SearchMethod.Passive, true, (mode, _) => mode switch
{
    SearchMethod.Passive => Task.FromResult(fallbackMiss),
    SearchMethod.Directory => Task.FromResult(fallbackHit),
    _ => throw new Exception("Browser must not start when the directory finds a stream.")
}, CancellationToken.None);
Require(directoryHit.Method == SearchMethod.Directory && directoryHit.Attempts == 2,
    "A directory hit after website search avoids starting a browser.");
var recovered = await SearchSequence.RunAsync(SearchMethod.Browser, true, (mode, _) => mode switch
{
    SearchMethod.Browser => throw new InvalidOperationException("Browser not installed."),
    SearchMethod.Passive => throw new OperationCanceledException("Method deadline elapsed."),
    _ => Task.FromResult(fallbackHit)
}, CancellationToken.None);
Require(recovered.Attempts == 3 && recovered.FailedMethods == 2 && recovered.Method == SearchMethod.Directory &&
    recovered.Result.Stations.Count == 1, "Recover from unavailable browser or method timeout.");
var unavailable = await SearchSequence.RunAsync(SearchMethod.Passive, true, (_, _) => throw new HttpRequestException(), CancellationToken.None);
Require(unavailable.Result.Stations.Count == 0 && unavailable.FailedMethods == 3, "All failed methods are reported without claiming a verified result.");
using (var stop = new CancellationTokenSource())
{
    int attempts = 0;
    try
    {
        await SearchSequence.RunAsync(SearchMethod.Passive, true, (_, _) =>
            { attempts++; stop.Cancel(); return Task.FromResult(fallbackMiss); }, stop.Token);
        throw new Exception("Cancelled search returned a result.");
    }
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    Require(attempts == 1, "Cancelling prevents every further method.");
}
foreach (var text in new[] { "https://localhost/", "http://127.1/", "http://2130706433/", "http://[::ffff:127.0.0.1]/",
    "http://169.254.169.254/", "http://192.168.1.1/", "http://[fd01:234::1]/", "http://[2002:7f00:1::1]/",
    "http://100.100.100.100/", "file:///c:/secret", "https://user:pass@example.com", "http://mybox.local/",
    "https://example.com/a\\b", "https://example.com/a\r\nb" })
    Require(!PublicNetwork.TryInput(text, out _), "Accepted disallowed URL: " + text);
Require(PublicNetwork.TryInput("station.example/listen#player", out var bare) &&
    bare.AbsoluteUri == "https://station.example/listen", "Bare address/fragment.");
Require(PublicNetwork.IsPublic(IPAddress.Parse("1.1.1.1")), "Public IPv4.");
Require(PublicNetwork.IsPublic(IPAddress.Parse("2606:4700:4700::1111")), "Public IPv6.");
Require(!PublicNetwork.IsPublic(IPAddress.Parse("::ffff:10.0.0.3")), "Mapped private IPv4.");
Require(PublicNetwork.IsPublicDnsAddress(IPAddress.Parse("64:ff9b::101:101")),
    "DNS64 can translate a public IPv4 address on an IPv6-only network.");
Require(!PublicNetwork.IsPublicDnsAddress(IPAddress.Parse("64:ff9b::a00:3")) &&
    !PublicNetwork.IsPublicDnsAddress(IPAddress.Parse("64:ff9b::7f00:1")) &&
    !PublicNetwork.IsPublicDnsAddress(IPAddress.Parse("64:ff9b::a9fe:101")) &&
    !PublicNetwork.IsPublicDnsAddress(IPAddress.Parse("64:ff9b:1::101:101")),
    "DNS64 must reject private, loopback, link-local and locally scoped translation addresses.");
Require(!PublicNetwork.TryUrl("https://[64:ff9b::101:101]/stream", null, out _),
    "A NAT64 address literal is not a public media URL.");

var mp3 = new byte[900];
foreach (var i in new[] { 0, 417 }) new byte[] { 0xff, 0xfb, 0x90, 0x64 }.CopyTo(mp3, i);
var handler = new Fixture();
using var fixtureClient = new HttpClient(handler);
var titleFixture = new Fixture();
const string titleAddress = "https://metadata.example/live";
byte[] metadata = Encoding.UTF8.GetBytes("StreamTitle='Björk - Jóga';");
int metadataBlocks = (metadata.Length + 15) / 16;
var icy = new byte[mp3.Length + 1 + metadataBlocks * 16];
mp3.CopyTo(icy, 0);
icy[mp3.Length] = (byte)metadataBlocks;
metadata.CopyTo(icy, mp3.Length + 1);
titleFixture.Audio(titleAddress, icy, name: "Night radio", metaint: mp3.Length);
using (var titleClient = new HttpClient(titleFixture))
{
    titleClient.DefaultRequestHeaders.TryAddWithoutValidation("Icy-MetaData", "1");
    var titled = await new Discovery(titleClient).FindAsync(new Uri(titleAddress), CancellationToken.None);
    Require(titled.Stations is [{ Name: "Night radio", ScanTitle: "Björk - Jóga" }] && titled.Requests == 1,
        "Capture the ICY title without replacing the station name or opening another connection.");
    titleFixture.Audio(titleAddress, mp3, name: "Night radio", metaint: mp3.Length);
    var partial = await new Discovery(titleClient).FindAsync(new Uri(titleAddress), CancellationToken.None);
    Require(partial.Stations is [{ Name: "Night radio", ScanTitle: null }],
        "An absent title does not hide a verified live stream.");
}
var engine = new Discovery(fixtureClient);

const string receiverPage = "https://tuner.example/receiver/";
const string fixedRadioPage = "https://tuner.example/fixed/";
const string fixedRadioStream = "https://tuner.example/fixed/live.mp3";
const string fmPlayerMarkup = "<title>Community FM receiver</title><button class='playbutton'>Play</button><script src='./js/3las.js'></script>";
handler.Text(receiverPage, fmPlayerMarkup);
const string httpReceiverPage = "http://tuner.example:8080/receiver/";
handler.Text(httpReceiverPage, fmPlayerMarkup);
const string httpWebPage = "http://web.example:8073/";
handler.Text(httpWebPage, "<div id='openwebrx-frequency-container'></div><script src='/compiled/receiver.js'></script>");
var webHttp = await engine.FindAsync(new Uri(httpWebPage), CancellationToken.None);
Require(webHttp.Stations is [{ Format: "OpenWebRX receiver", LocalOnly: false }], "Direct HTTP OpenWebRX pages remain receivers.");
var publicHttpReceiver = await engine.FindAsync(new Uri(httpReceiverPage), CancellationToken.None);
Require(publicHttpReceiver.Stations is [{ Format: "FM receiver", LocalOnly: false } fmHttp] &&
    fmHttp.Url.AbsoluteUri == httpReceiverPage, "Direct public HTTP FM-DX pages remain tunable receivers.");
handler.Text(fixedRadioPage, fmPlayerMarkup.Replace("./js/3las.js", "https://elsewhere.example/js/3las.js") +
    $"<audio src='{fixedRadioStream}'></audio>");
handler.Audio(fixedRadioStream, mp3);
var directlyEnteredReceiver = await engine.FindAsync(new Uri(receiverPage), CancellationToken.None);
var fixedRadio = await engine.FindAsync(new Uri(fixedRadioPage), CancellationToken.None);
Require(directlyEnteredReceiver.Stations is [{ Name: "Community FM receiver", Format: "FM receiver" } receiver] &&
    receiver.Url.AbsoluteUri == receiverPage && !receiver.LocalOnly,
    "Direct FM-DX pages remain receivers so the player can tune them.");
Require(fixedRadio.Stations is [{ Format: "MP3" } ordinaryStream] && ordinaryStream.Url.AbsoluteUri == fixedRadioStream,
    "A normal stream with a third-party player script still uses normal audio playback.");

const string compatibilityPage = "https://harbourwaves.example/";
const string browserMount = "https://panel.example:2000/stream/harbourwaves";
const string playerMount = browserMount + "/stream.mp3";
const string publicPlayer = "https://panel.example:2000/public/harbourwaves";
handler.Text(compatibilityPage, $"<audio src='{browserMount}'></audio>");
handler.Audio(browserMount, mp3, "Harbour Waves", "320", publicPage: publicPlayer);
handler.Audio(playerMount, mp3, "Harbour Waves", "320", publicPage: publicPlayer);
int beforeCompatibility = handler.Seen.Count;
var compatible = await engine.FindAsync(new Uri(compatibilityPage), CancellationToken.None);
Require(compatible.Stations is [{ Name: "Harbour Waves", Format: "MP3", Bitrate: 320 }] &&
    compatible.Stations[0].Url.AbsoluteUri == playerMount && compatible.Stations[0].FoundOn.AbsoluteUri == compatibilityPage &&
    handler.Seen.Skip(beforeCompatibility).SequenceEqual([compatibilityPage, browserMount, playerMount]),
    "Verify and prefer the panel's equivalent media-player URL without a duplicate row.");

foreach (var alternate in new[] { "different station", "finite file", "redirect", "unavailable" })
{
    switch (alternate)
    {
        case "different station": handler.Audio(playerMount, mp3, "Not Harbour Waves", "320", publicPage: publicPlayer); break;
        case "finite file": handler.Audio(playerMount, mp3, "Harbour Waves", "320", finite: true, publicPage: publicPlayer); break;
        case "redirect": handler.Redirect(playerMount, "https://elsewhere.example/untrusted.mp3"); break;
        default: handler.Fail(playerMount, HttpStatusCode.NotFound); break;
    }
    int before = handler.Seen.Count;
    var original = await engine.FindAsync(new Uri(compatibilityPage), CancellationToken.None);
    Require(original.Stations.Count == 1 && original.Stations[0].Url.AbsoluteUri == browserMount && original.Unreachable == 0 &&
        handler.Seen.Skip(before).SequenceEqual([compatibilityPage, browserMount, playerMount]),
        $"Retain the verified original on an optional {alternate} response without following alternate redirects.");
}
handler.Audio(browserMount, mp3, "Harbour Waves", "320", publicPage: "https://other.example/public/harbourwaves");
int beforeUnrelatedPanel = handler.Seen.Count;
var unrelatedPanel = await engine.FindAsync(new Uri(compatibilityPage), CancellationToken.None);
Require(unrelatedPanel.Stations is [{ Format: "MP3" }] && unrelatedPanel.Stations[0].Url.AbsoluteUri == browserMount &&
    handler.Seen.Skip(beforeUnrelatedPanel).SequenceEqual([compatibilityPage, browserMount]),
    "Do not guess suffixes for a stream without matching same-origin public player metadata.");
Require(SearchSequence.CanSearchStation("HarbourWaves.mp3") && !SearchSequence.CanSearchStation("https://radio.example/a.mp3"),
    "Treat a bare audio filename as a station-name search, not a hostname or a full URL.");
handler.Audio(browserMount, mp3, "Harbour Waves", "320", publicPage: publicPlayer);
handler.Audio(playerMount, mp3, "Harbour Waves", "320", publicPage: publicPlayer);
foreach (var name in new[] { "harbourwaves", "Harbour Waves", "harbourwaves.mp3" })
{
    int before = handler.Seen.Count;
    var recentMatch = await new SearchSequence(fixtureClient).FindStationAsync(name, CancellationToken.None,
        ["https://harbourwaves.test/channel", "https://harbourwaves.test/?private-selector=1", compatibilityPage]);
    Require(recentMatch.Method == SearchMethod.Passive && recentMatch.Result.Stations.Single().Url.AbsoluteUri == playerMount &&
        handler.Seen.Skip(before).SequenceEqual([compatibilityPage, browserMount, playerMount]),
        "Reuse only an exact recent website match, and verify the stream again without a directory or guessed domain.");
}
handler.Seen.Clear();
handler.Text("https://radio.example/", """
    <title>Example FM</title><link rel="stylesheet" href="/style.css">
    <a href="/how-to-listen">Ways to listen</a>
    <iframe src="https://player.radio.co/s1eb3875b8/default"></iframe>
    <script src="/player.js"></script><script>let ignored = "https://irrelevant.example/metrics";</script>
    <audio src="https://station.example/oldshow.mp3"></audio>
    """);
handler.Text("https://radio.example/how-to-listen", """
    <title>Listen</title><a href="/live.pls">Player playlist</a>
    <audio><source src="/audio/master.m3u8"><source src="/audio/vod.m3u8"></audio>
    <div data-dt-stream="https://streams.example/standard?channel=two&amp;region=uk"></div>
    <a href="https://localhost/admin">Stream</a>
    <a href="/wrong.mp3">Station</a>
    <a href="/blocked.mp3">Private redirect</a>
    """);
handler.Text("https://radio.example/player.js", """
    const config = {streamUrl: "https:\/\/streams.example\/opus", audioUrl: "/xml.xspf"};
    """, "application/javascript");
handler.Text("https://radio.example/live.pls",
    "[playlist]\nNumberOfEntries=2\nTitle1=Named Station\nFile1=https://streams.example/one\nLength1=-1\nFile2=https://streams.example/one#duplicate",
    "audio/x-scpls");
handler.Text("https://radio.example/xml.xspf",
    """<playlist xmlns="http://xspf.org/ns/0/"><trackList><track><title>XML Radio</title><location>https://streams.example/two</location></track></trackList></playlist>""",
    "application/xspf+xml");
handler.Text("https://radio.example/audio/master.m3u8",
    "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=500000,CODECS=\"avc1.123,mp4a.40.2\"\nvideo.m3u8\n#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"audio\",URI=\"audio.m3u8\"\n",
    "application/vnd.apple.mpegurl");
handler.Text("https://radio.example/audio/audio.m3u8", "#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXTINF:6,\nseg.ts", "application/vnd.apple.mpegurl");
handler.Text("https://radio.example/audio/vod.m3u8", "#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXTINF:6,\nseg.aac\n#EXT-X-ENDLIST", "application/vnd.apple.mpegurl");
handler.Audio("https://streams.example/one", mp3);
handler.Audio("https://streams.example/two", mp3);
handler.Audio("https://streams.example/standard?channel=two&region=uk", mp3, "Example Live", "192");
handler.Audio("https://streams.example/opus", Encoding.ASCII.GetBytes("OggS    OpusHead test"), type: "audio/ogg");
handler.Audio("https://station.example/oldshow.mp3", mp3, finite: true);
handler.Audio("https://radio.example/wrong.mp3", "this is not audio"u8.ToArray());
handler.Redirect("https://radio.example/blocked.mp3", "http://127.0.0.1/");
handler.Redirect("https://streaming.radio.co/s1eb3875b8/listen", "https://s2.radio.co/s1eb3875b8/listen");
handler.Audio("https://s2.radio.co/s1eb3875b8/listen", mp3, "Double Tap", "192");
var results = await engine.FindAsync(new Uri("https://radio.example/"), CancellationToken.None);
Require(results.Stations.Count == 7 && results.Stations.Count(row => !row.IsTrack) == 6,
    $"Expected 6 distinct live results and one track, found {results.Stations.Count} results.");
Require(results.Stations.Any(x => x.Name == "Double Tap" && x.Bitrate == 192 && x.Format == "MP3"), "Provider redirect and metadata.");
Require(results.Stations.Any(x => x.Name == "Named Station"), "PLS title.");
Require(results.Stations.Any(x => x.Name == "XML Radio"), "XSPF title.");
Require(results.Stations.Any(x => x.Format == "Ogg Opus"), "Passive script and Opus.");
Require(results.Stations.Any(x => x.IsHls && x.Url.AbsolutePath.EndsWith("/audio.m3u8")), "Audio HLS rendition.");
Require(results.Stations.Any(x => x.Url.Query == "?channel=two&region=uk" && x.Name == "Example Live"), "HTML entity handling.");
Require(!handler.Seen.Any(x => x.Contains("seg.") || x.Contains("video.m3u8") || x.Contains("irrelevant") || x.Contains("localhost") ||
    x.Contains("127.0.0.1") || x.Contains("style.css")), "Fetched a segment, video, private URL or irrelevant resource.");
Require(results.Requests == handler.Seen.Count && !results.LimitReached, "Requests were not tracked correctly.");
Require(results.Stations.Single(row => row.IsTrack).Url.AbsolutePath == "/oldshow.mp3" &&
    results.Stations.All(x => !x.Url.AbsoluteUri.Contains("vod")), "Label the embedded recording as a track and skip video-on-demand manifests.");
Require(results.Unreachable == 1, "Blocked redirect not counted.");

const string directTrackUrl = "https://station.example/oldshow.mp3";
var directTrack = await engine.FindAsync(new Uri(directTrackUrl), CancellationToken.None);
Require(directTrack.Stations is [{ Format: "MP3", IsTrack: true, IsHls: false, IsVideo: false }] &&
    directTrack.Stations[0].Url.AbsoluteUri == directTrackUrl &&
    !directTrack.EntryWasWebsite && directTrack.Requests == 1,
    "A directly entered public audio file is a playable result.");
handler.Audio("https://station.example/audio?token=test", mp3, finite: true);
handler.Redirect("https://station.example/redirected.mp3", directTrackUrl);
handler.Audio("https://station.example/fixedlength.mp3", mp3, "ICY station", finite: true);
handler.Audio("https://station.example/directlive.mp3", mp3);
handler.Fail("https://station.example/permission.mp3", HttpStatusCode.Forbidden);
foreach (var path in new[] { "audio?token=test", "redirected.mp3", "fixedlength.mp3", "permission.mp3" })
{
    var excludedTrack = await engine.FindAsync(new Uri($"https://station.example/{path}"), CancellationToken.None);
    Require(excludedTrack.Stations.Count == 0, $"Do not treat {path} as a public direct track.");
}
var directLive = await engine.FindAsync(new Uri("https://station.example/directlive.mp3"), CancellationToken.None);
Require(directLive.Stations is [{ Format: "MP3", IsTrack: false }], "Direct live MP3 playback still works.");

const string directTransportPlaylist = "https://radio.example/bbc-radio-audio%3d96000.norewind.m3u8";
const string transportSegment = "https://radio.example/bbc-radio-audio=96000-100.ts";
handler.Text(directTransportPlaylist,
    "#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXTINF:6,\nbbc-radio-audio=96000-100.ts", "application/vnd.apple.mpegurl");
int beforeTransport = handler.Seen.Count;
handler.Audio(transportSegment, TransportSegment(), type: "video/mp2t", finite: true);
var directTransport = await engine.FindAsync(new Uri(directTransportPlaylist), CancellationToken.None);
Require(directTransport.Stations is [{ IsHls: true, IsVideo: false, IsTrack: false }] &&
        directTransport.Stations[0].Url.AbsoluteUri == directTransportPlaylist &&
        handler.Seen.Skip(beforeTransport).SequenceEqual([directTransportPlaylist, transportSegment]),
    "A pasted live HLS playlist with AAC in MPEG-TS is found after one bounded segment probe.");

handler.Audio(transportSegment, TransportSegment(includeVideo: true), type: "video/mp2t", finite: true);
var transportVideo = await engine.FindAsync(new Uri(directTransportPlaylist), CancellationToken.None);
Require(transportVideo.Stations.Count == 0, "A transport stream with a video track is not identified as radio.");

int beforeExternalTransport = handler.Seen.Count;
handler.Text(directTransportPlaylist,
    "#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXTINF:6,\nhttps://other.example/segment.ts", "application/vnd.apple.mpegurl");
var externalTransport = await engine.FindAsync(new Uri(directTransportPlaylist), CancellationToken.None);
Require(externalTransport.Stations.Count == 0 &&
        handler.Seen.Skip(beforeExternalTransport).SequenceEqual([directTransportPlaylist]),
    "Direct HLS probing stays on the same origin.");

static byte[] TransportSegment(bool includeVideo = false)
{
    byte[] segment = new byte[188 * 3];
    Array.Fill(segment, (byte)0xff);
    byte[] association = [0x47, 0x40, 0, 0x10, 0, 0, 0xb0, 13, 0, 1, 0xc1, 0, 0, 0, 1, 0xe0, 0x20, 0, 0, 0, 0];
    association.CopyTo(segment, 0);
    byte[] program = [0x47, 0x40, 0x20, 0x10, 0, 2, 0xb0, includeVideo ? (byte)23 : (byte)18,
        0, 1, 0xc1, 0, 0, 0xe0, 0x22, 0xf0, 0, 0x0f, 0xe0, 0x22, 0xf0, 0];
    program.CopyTo(segment, 188);
    if (includeVideo) new byte[] { 0x1b, 0xe0, 0x23, 0xf0, 0 }.CopyTo(segment, 188 + program.Length);
    new byte[] { 0x47, 0x1f, 0xff, 0x10 }.CopyTo(segment, 376);
    return segment;
}

const string interviewPage = "https://news.example/feature";
const string interviewUrl = "https://media.example/interview.mp3?source=site";
handler.Text(interviewPage, """
    <title>Public interview</title>
    <meta property="og:type" content="article">
    <link rel="alternate" type="application/rss+xml" href="/category.rss">
    <a href="https://media.example/interview.mp3?source=site">Listen</a>
    <audio src="clip"></audio><a href="permission.mp3">Restricted recording</a>
    """);
handler.Audio(interviewUrl, mp3, finite: true);
handler.Audio("https://news.example/clip", mp3, finite: true);
handler.Fail("https://news.example/permission.mp3", HttpStatusCode.Forbidden);
handler.Text("https://news.example/category.rss",
    """<rss><channel><item><enclosure url="other.mp3"/></item></channel></rss>""", "application/rss+xml");
var articleBefore = handler.Seen.Count;
var interview = await engine.FindAsync(new Uri(interviewPage), CancellationToken.None);
Require(interview.Stations.Count == 2 && interview.Stations.All(track => track.IsTrack && track.FoundOn.AbsoluteUri == interviewPage) &&
    interview.Stations.Any(track => track.Name == "Public interview" && track.Url.AbsoluteUri == interviewUrl) &&
    !handler.Seen.Skip(articleBefore).Contains("https://news.example/category.rss"),
    "Find verified audio links and audio elements on the page before choosing an unrelated RSS feed.");

const string soundCatalogue = "https://www.soundsofchanges.eu/sounds/?paged=2";
const string soundCataloguePage = "https://www.soundsofchanges.eu/sounds/page/2/";
const string compressorPage = "https://www.soundsofchanges.eu/sound/compressor/";
const string compressorWav = "https://www.soundsofchanges.eu/soundfiles/test/compressor.wav";
const string bellMp3 = "https://www.soundsofchanges.eu/soundfiles/test/bell.mp3";
const string compressorPlayer = """
    <div class="sound-player"><audio>
      <source src="/soundfiles/test/compressor.ogg" type="audio/ogg">
      <source src="/soundfiles/test/compressor.wav" type="audio/wav">
    </audio></div>
    """;
handler.Redirect(soundCatalogue, soundCataloguePage);
handler.Text(soundCataloguePage, "<title>Sound catalogue</title><!--" + new string(' ', 790000) + """
    --><div id="sound-filter-results">
      <article class="sound">
        <h3><a class="post-title-link" href="/sound/compressor/">Piston Compressor</a></h3>
    """ + compressorPlayer + """
      </article>
      <article class="sound">
        <h3><a class="post-title-link" href="/sound/bell/">Factory Bell</a></h3>
        <div class="sound-player"><audio>
          <source src="https://other.example/soundfiles/test/bell.mp3" type="audio/mpeg">
          <source src="/soundfiles/test/bell.wav" type="audio/wav">
          <source src="/soundfiles/test/bell.mp3" type="audio/mpeg">
        </audio></div>
      </article>
      <a href="/sounds/?paged=3">Next page</a>
    </div>
    """);
handler.Audio(compressorWav, "RIFFxxxxWAVE"u8.ToArray(), finite: true);
handler.Audio(bellMp3, mp3, finite: true);
var soundBefore = handler.Seen.Count;
var soundCatalogueResult = await engine.FindAsync(new Uri(soundCatalogue), CancellationToken.None);
Require(soundCatalogueResult.Stations is
    [{ Name: "Piston Compressor", IsTrack: true, Format: "WAV" } compressor,
     { Name: "Factory Bell", IsTrack: true, Format: "MP3" }] && compressor.FoundOn.AbsoluteUri == compressorPage &&
    handler.Seen.Skip(soundBefore).SequenceEqual([soundCatalogue, soundCataloguePage, compressorWav, bellMp3]),
    "Read a large Sounds of Changes results page and verify one named, player-compatible track per recording.");

handler.Text(compressorPage, """
    <main><div><h1 class="wp-block-post-title">Piston Compressor</h1>
    """ + compressorPlayer + """
    </div><aside><audio src="/soundfiles/test/bell.mp3"></audio></aside></main>
    """);
var soundBeforeDetail = handler.Seen.Count;
var soundDetail = await engine.FindAsync(new Uri(compressorPage), CancellationToken.None);
Require(soundDetail.Stations is [{ Name: "Piston Compressor", IsTrack: true, Format: "WAV" }] &&
    handler.Seen.Skip(soundBeforeDetail).SequenceEqual([compressorPage, compressorWav]),
    "Find the featured recording on its Sounds of Changes page without probing related recordings.");

const string sonicDemoPage = "https://www.soniccouture.com/en/products/test-demo/";
const string sonicPlaylist = "https://www.soniccouture.com/mp3player/ajax.php";
const string sonicDemo = "https://www.soniccouture.com/files/demos/Folder/Vibe%20%231.mp3";
handler.Text(sonicDemoPage, """<a class="play_demos" data-id="46">Play Audio</a>""");
handler.Text(sonicPlaylist, """
    {"playlist":[{"Name":"First vibraphone demo","MP3File":"Folder/Vibe #1.mp3"},
    {"Name":"Outside the demos folder","MP3File":"../escape.mp3"}]}
    """, "application/json");
handler.Audio(sonicDemo, mp3, finite: true);
var sonicBefore = handler.Seen.Count;
var sonic = await engine.FindAsync(new Uri(sonicDemoPage), CancellationToken.None);
Require(sonic.Stations is [{ Name: "First vibraphone demo", IsTrack: true, Format: "MP3" }] &&
    handler.Seen.Skip(sonicBefore).SequenceEqual([sonicDemoPage, sonicPlaylist, sonicDemo]) &&
    handler.Forms.TryGetValue(sonicPlaylist, out var sonicForm) && sonicForm == "id=46&mode=2",
    "Follow the public Soniccouture demo button and verify only safely resolved audio paths.");

const string niDemoPage = "https://www.native-instruments.com/pages/example-demos";
const string niPlaylist = "https://www.native-instruments.com/apps/awplayer/products/12345/tracks";
const string niDemo = "https://assets.awplayer.com/publictrack";
handler.Text(niDemoPage, """<title>Audio demos</title><!--""" + new string(' ', 790000) + """
    --><main><p>[play type=&quot;audio&quot; id=&quot;12345&quot; label=&quot;Demo&quot;]</p></main>
    """);
handler.Text(niPlaylist, """
    {"tracks":[
      {"title":"Full demo","url":"https://assets.awplayer.com/publictrack","duration":36,"previewDuration":36},
      {"title":"Limited preview","url":"https://assets.awplayer.com/limited","duration":90,"previewDuration":30},
      {"title":"Wrong host","url":"https://other.example/file.mp3","duration":12,"previewDuration":12}
    ]}
    """, "application/json");
handler.Audio(niDemo, mp3, finite: true);
var niBefore = handler.Seen.Count;
var ni = await engine.FindAsync(new Uri(niDemoPage), CancellationToken.None);
Require(ni.Stations is [{ Name: "Full demo", IsTrack: true, Format: "MP3" }] &&
    handler.Seen.Skip(niBefore).SequenceEqual([niDemoPage, niPlaylist, niDemo]),
    "Verify an advertised Native Instruments demo and skip media whose public player limits playback to a shorter preview.");

const string dataPlayerPage = "https://samples.example/preview";
const string dataPlayerAudio = "https://samples.example/public-preview.mp3";
handler.Text(dataPlayerPage, """<title>Sample Preview</title><div class="player" data-mp3="/public-preview.mp3"></div>""");
handler.Audio(dataPlayerAudio, mp3, finite: true);
var dataPlayer = await engine.FindAsync(new Uri(dataPlayerPage), CancellationToken.None);
Require(dataPlayer.Stations is [{ Name: "Sample Preview", IsTrack: true, Format: "MP3" }],
    "Verify a public MP3 advertised in a custom player element.");

const string musicPreviewPage = "https://magnatune.com/artists/albums/example-album/";
const string musicPreviewApi = "https://magnatune.com/api/albums/example-album";
const string musicPreviewAudio = "https://magnatune.com/music/Artist/Album/title_spoken.mp3";
handler.Text(musicPreviewApi, """
    {"ok":true,"album":{"sku":"example-album","tracks":[
      {"name":"Example song","preview_mp3":"https://magnatune.com/music/Artist/Album/title_spoken.mp3",
       "clean_url":"https://magnatune.com/api/albums/example-album/tracks/1/file?format=wav"},
      {"name":"Clean file","preview_mp3":"https://magnatune.com/music/Artist/Album/clean.mp3"},
      {"name":"Wrong host","preview_mp3":"https://other.example/song_spoken.mp3"}]}}
    """, "application/json");
handler.Audio(musicPreviewAudio, mp3, finite: true);
var musicBefore = handler.Seen.Count;
var musicPreview = await engine.FindAsync(new Uri(musicPreviewPage), CancellationToken.None);
Require(musicPreview.EntryWasWebsite &&
    musicPreview.Stations is [{ Name: "Example song preview", IsTrack: true, Format: "MP3" }] &&
    musicPreview.Stations[0].FoundOn.AbsoluteUri == musicPreviewPage &&
    handler.Seen.Skip(musicBefore).SequenceEqual([musicPreviewApi, musicPreviewAudio]),
    "Resolve only the public tagged MP3 preview from the documented Magnatune album response.");

const string fileIndex = "https://files.example/media/";
handler.Redirect(fileIndex.TrimEnd('/'), fileIndex);
handler.Text(fileIndex, """
    <title>Index of /media</title><h1>Index of /media</h1><table>
    <tr><th>Icon</th><th><a href="?C=N;O=D">Name</a></th><th>Last modified</th><th>Size</th></tr>
    <tr><td><a href="../">Parent Directory</a></td></tr>
    <tr><td><a href="?C=N;O=D">Name</a></td></tr>
    <tr><td></td><td><a href="%23Welcome%20Home.mp3">#Welcome Home.mp3</a></td><td>2020-10-15 11:42</td><td>631K</td></tr>
    <tr><td></td><td><a href="/media/Piano.M4A">Piano.M4A</a></td><td>2019-05-02 15:20</td><td>1.5M</td></tr>
    <tr><td><a href="https://files.example/media/Field%20Notes.flac">Field Notes.flac</a></td></tr>
    <tr><td><a href="%23Welcome%20Home.mp3">Duplicate</a></td></tr>
    <tr><td><a href="/elsewhere/other.mp3">Different directory</a></td></tr>
    <tr><td><a href="https://other.example/media/other.mp3">Different origin</a></td></tr>
    <tr><td><a href="sub%2Fescaped.mp3">Encoded nested path</a></td></tr>
    <tr><td><a href="sub/">Subfolder</a></td></tr>
    <tr><td><a href="archive.zip">Archive</a></td></tr>
    <tr><td><a href="signed.mp3?key=fixture">Signed URL</a></td></tr>
    </table>
    """ + string.Concat(Enumerable.Range(1, 30).Select(i => $"<a href='track{i}.wav'>Track {i}</a>")));
var indexBefore = handler.Seen.Count;
var indexed = await engine.FindAsync(new Uri(fileIndex.TrimEnd('/')), CancellationToken.None);
Require(indexed.Stations.Count == 33 && indexed.Stations.All(row => row.IsTrack && row.FoundOn.AbsoluteUri == fileIndex) &&
    indexed.Stations.Take(3).Select(row => (row.Name, row.Format)).SequenceEqual(
        [("#Welcome Home", "MP3"), ("Piano", "M4A"), ("Field Notes", "FLAC")]) &&
    handler.Seen.Skip(indexBefore).SequenceEqual([fileIndex.TrimEnd('/'), fileIndex]) && !indexed.LimitReached,
    "List only direct child audio from a public media index, in index order, without fetching the files.");
var trail = new FolderTrail();
var childFolder = new MediaFolder("Example", new Uri("https://example.org/media/Example/"));
var parentListing = new SearchResult([], 1, 0, false) { Folders = [childFolder] };
trail.Remember(parentListing);
trail.Open(childFolder);
Require(trail.Begin(true, false) == null, "Entering a new subfolder reads its listing.");
Require(trail.Remember(new SearchResult([], 1, 0, false)) is [{ Up: true }],
    "Even an empty child without a directory heading keeps the cached route back.");
trail.Open(new MediaFolder("Up one level", new Uri("https://example.org/media/"), true));
Require(trail.Begin(true, false) == parentListing && trail.ReturnTo == childFolder.Url &&
    trail.Begin(false, true) == null, "Going up restores the cached listing and child while refresh requests new data.");

using (var bundled = typeof(FrequencyDirectory).Assembly.GetManifestResourceStream("StreamSift.Frequencies.tsv")!)
    Require(FrequencyDirectory.Parse(bundled).Any(row => row.Country == "Switzerland" && row.Mode == "AM" &&
        row.Dial == 125.725m && row.Category == "Aviation"), "The offline directory includes Swiss airband before any download.");

Require(!ScheduleUpdates.CheckDue(TimeSpan.FromMilliseconds(11999), manual: true)
    && ScheduleUpdates.CheckDue(TimeSpan.FromSeconds(12), manual: true)
    && !ScheduleUpdates.CheckDue(TimeSpan.FromHours(23), manual: false)
    && ScheduleUpdates.CheckDue(TimeSpan.FromDays(1), manual: false)
    && ScheduleUpdates.CheckDue(TimeSpan.FromMinutes(-1), manual: false),
    "Manual frequency checks allow five per minute. Automatic checks remain daily and tolerate clock rollback.");
var filterTest = Directory.CreateTempSubdirectory("frequency-filters-").FullName;
try
{
    int broadcastType = Array.IndexOf(FrequencyDirectory.Categories, "Broadcast");
    Require(broadcastType > 0 && FrequencyDirectory.SaveFilters(broadcastType, 2, true, false, filterTest)
        && FrequencyDirectory.ReadFilters(filterTest) == (broadcastType, 2, true, false),
        "Reopening the directory restores Broadcast, country order and Scheduled now");
    File.WriteAllLines(Path.Combine(filterTest, "FrequencyFilters.txt"), ["Removed type", "Unknown order", "0", "1"]);
    Require(FrequencyDirectory.ReadFilters(filterTest) == (0, 0, false, true),
        "Obsolete schedule categories fall back safely without losing other filters");
}
finally
{
    File.Delete(Path.Combine(filterTest, "FrequencyFilters.txt"));
    Directory.Delete(filterTest);
}
Require(indexed.Folders.Any(folder => folder.Name == "sub" && folder.Url.AbsoluteUri == fileIndex + "sub/"),
    "Expose direct child folders separately from playback without crawling them.");
var midnight = new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero);
var scheduled = FrequencyDirectory.ScheduledTitle(0.04m, "CW", midnight);
Require(scheduled?.Contains("JJY") == true && FrequencyDirectory.ScheduledTitle(0.04m, "USB", midnight) == null &&
    FrequencyDirectory.ScheduledTitle(0.04m, "CW", midnight.AddYears(1)) == null,
    "Only identify active schedules for the tuned dial and mode.");
Require(indexed.EntryWasFileIndex && indexed.EntryWasWebsite, "Remember the public index and identify its track results.");
Require(indexed.Stations[0] is { FileSizeBytes: 646144, FileSizeLabel: "631 KiB" } &&
    indexed.Stations[0].DateModified == new DateTime(2020, 10, 15, 11, 42, 0) &&
    indexed.Stations[1] is { FileSizeBytes: 1572864, FileSizeLabel: "1.5 MiB" } &&
    indexed.Stations[2] is { FileSizeBytes: null, DateModified: null },
    "Read date and size from the index columns with no file requests.");
handler.Text("https://files.example/table/", """
    <title>Index of /table</title><h1>Index of /table</h1><table>
      <thead><tr><th scope="col">Name</th><th scope="col">Size</th><th scope="col">Last modified</th></tr></thead>
      <tbody><tr><td><a href="one.wav">One</a></td><td>5.5 MiB</td><td>15 October 2019, 11:42</td></tr>
      <tr><td><a href="unknown.mp3">Unknown</a></td><td>12345678901234567890 GiB</td><td>-</td></tr></tbody>
    </table>
    """);
var namedColumns = await engine.FindAsync(new Uri("https://files.example/table/"), CancellationToken.None);
Require(namedColumns.Stations is [{ FileSizeBytes: 5767168, FileSizeLabel: "5.5 MiB" }, { FileSizeBytes: null, DateModified: null }] &&
    namedColumns.Stations[0].DateModified == new DateTime(2019, 10, 15, 11, 42, 0),
    "Column labels allow size before date. Unusable metadata leaves a playable track with unknown values.");
handler.Text("https://files.example/large/", "<title>Index of /large/</title><h1>Index of /large/</h1>" +
    string.Concat(Enumerable.Range(1, 520).Select(i => $"<a href='track{i}.flac'>Track {i}</a>")));
var cappedIndex = await engine.FindAsync(new Uri("https://files.example/large/"), CancellationToken.None);
Require(cappedIndex.Stations.Count == 512 && cappedIndex.LimitReached && cappedIndex.Requests == 1,
    "Bound large index results without probing each file.");
handler.Text("https://files.example/empty/", "<title>Index of /empty</title><h1>Index of /empty</h1><a href='archive.zip'>Archive</a>");
var emptyIndex = await new SearchSequence(fixtureClient).FindAsync("https://files.example/empty/", SearchMethod.Passive, true, CancellationToken.None);
Require(emptyIndex.Result.EntryWasFileIndex && emptyIndex.Result.Stations.Count == 0 && emptyIndex.Attempts == 1,
    "An index with no supported files reports an empty track listing without other search methods.");

handler.Text("https://files.example/media/Multitracks/", """
    <title>Index of /media/Multitracks</title><pre>Information about these recordings</pre>
    <table><tr><th><a href="?C=N;O=D">Name</a></th><th><a href="?C=M;O=A">Modified</a></th></tr>
    <tr><td><a href="/media/">Parent Directory</a></td></tr>
    <tr><td><a href="Hardware/">Hardware/</a></td></tr></table>
    """);
var customIndex = await engine.FindAsync(new Uri("https://files.example/media/Multitracks/"), CancellationToken.None);
Require(customIndex.EntryWasFileIndex && customIndex.Folders.Count == 2 && customIndex.Folders[0].Up &&
    customIndex.Folders[1].Name == "Hardware", "Apache folder listings with a custom introduction retain their parent and children.");

const string driveRoot = "https://drive.google.com/drive/folders/root_123456789012345?usp=sharing";
const string driveView = "https://drive.google.com/file/d/track_12345678901234/view";
const string driveFile = "https://drive.usercontent.google.com/uc?id=track_12345678901234&export=download";
handler.Text(driveRoot, """
    <table aria-rowcount="6">
    <tr data-target="doc" data-id="child_12345678901234"><td><div aria-label="Effects Shared folder"><strong>Effects</strong></div></td></tr>
    <tr data-target="doc" data-id="track_12345678901234"><td><strong>Wind &amp; Rain.wav</strong><button aria-label="Download"></button></td></tr>
    <tr data-target="doc" data-id="locked_1234567890123"><td><strong>Locked.mp3</strong><button disabled aria-label="Download"></button></td></tr>
    <tr data-target="doc" data-id="hidden_1234567890123"><td><strong>Hidden.mp3</strong></td></tr>
    <tr data-target="doc" data-id="../bad?other=0123456"><td><strong>Invalid.wav</strong><button aria-label="Download"></button></td></tr>
    </table>
    """);
int beforeDrive = handler.Seen.Count;
var driveResult = await new SearchSequence(fixtureClient).FindAsync(driveRoot, SearchMethod.Passive, true, CancellationToken.None);
Require(driveResult.Result.Folders is [{ Name: "Effects" }] &&
    driveResult.Result.Folders[0].Url.AbsoluteUri == "https://drive.google.com/drive/folders/child_12345678901234" &&
    driveResult.Result.Stations is [{ Name: "Wind & Rain", IsTrack: true, Format: "WAV" }] &&
    driveResult.Result.Stations[0].Url.AbsoluteUri == driveFile && driveResult.Result.LimitReached &&
    handler.Seen.Skip(beforeDrive).SequenceEqual([driveRoot]), "Drive exposes public downloadable audio and folders without fetching children.");
var driveTrail = new FolderTrail();
driveTrail.Remember(driveResult.Result);
driveTrail.Open(driveResult.Result.Folders[0]);
driveTrail.Begin(true, false);
Require(driveTrail.Remember(new SearchResult([], 1, 0, false)) is [{ Up: true } up] &&
    up.Url.AbsoluteUri == driveRoot, "Drive Up must restore the actual parent ID, not truncate the child URL.");
handler.Text(driveView, """
    <meta property="og:title" content="Steps.wav"><script>var link="https://drive.usercontent.google.com/uc?id\u003dtrack_12345678901234\u0026export\u003ddownload";</script>
    """);
var driveSingle = await engine.FindAsync(new Uri(driveView), CancellationToken.None);
Require(driveSingle.Stations is [{ Name: "Steps", IsTrack: true }] && driveSingle.Stations[0].Url.AbsoluteUri == driveFile,
    "Use only a matching public Drive file link from the viewer.");
handler.Text(driveView, """<meta property="og:title" content="Private.wav"><a href="https://elsewhere.example/leak.mp3">Download</a>""");
var driveLocked = await new SearchSequence(fixtureClient).FindAsync(driveView, SearchMethod.Passive, true, CancellationToken.None);
Require(driveLocked.Attempts == 1 && driveLocked.Result.Stations.Count == 0 && driveLocked.Result.ListingNotice != null &&
    handler.Seen.Count == beforeDrive + 3, "Drive viewer with no public file stops without probing a fallback.");
handler.Redirect(driveRoot, "https://accounts.google.com/signin");
var driveLogin = await engine.FindAsync(new Uri(driveRoot), CancellationToken.None);
Require(driveLogin.EntryWasFileIndex && driveLogin.Stations.Count == 0 && handler.Seen.Count == beforeDrive + 4,
    "Do not follow sign-in redirects from Drive.");

const string mediaListing = "https://files.example/catalogue.html";
handler.Text(mediaListing, "<title>Music and videos</title>" +
    string.Concat(Enumerable.Range(1, 45).Select(i => $"<a href='songs/song{i}.mp3'>Song {i}</a>")) +
    "<a href='videos/listen-live.mp4'>First video</a><a href='https://other.example/song.mp3'>External</a>" +
    "<a href='songs/private.mp3?token=fixture'>Signed</a>");
var linkedMedia = await engine.FindAsync(new Uri(mediaListing), CancellationToken.None);
Require(linkedMedia is { EntryWasFileIndex: true, Requests: 1 } && linkedMedia.Stations.Count == 46 &&
    linkedMedia.Stations[44].Name == "Song 45" && linkedMedia.Stations[45] is { Name: "First video", IsVideo: true, IsTrack: true },
    "A large public media listing returns its same-origin audio and video files without probing every link.");

const string largeTagFile = "https://files.example/large-tag.mp3";
handler.LargeTagAudio(largeTagFile);
var largeTagResult = await engine.FindAsync(new Uri(largeTagFile), CancellationToken.None);
Require(largeTagResult.Stations is [{ Format: "MP3", IsTrack: true }] && largeTagResult.Requests == 2,
    "A direct MP3 with a large ID3 tag is verified with a small range after the tag.");

const string podcastPage = "https://podcast.example/show/";
const string podcastFeed = podcastPage + "index.php?xml_feed=y";
handler.Text(podcastPage, """
    <a href="preview.mp3">Preview</a>
    <a href="index.php?xml_feed=y">Click Here To Subscribe</a>
    """);
handler.Text(podcastFeed, """
    <?xml version="1.0"?>
    <rss version="2.0"><channel>
      <item><title>Zulu episode</title><enclosure url="z.mp3" length="1024" type="audio/mpeg"/></item>
      <item><title>Alpha episode</title><enclosure url="/episodes/2" length="2048" type="audio/mp4"/></item>
      <item><title>Private</title><enclosure url="http://127.0.0.1/audio.mp3" type="audio/mpeg"/></item>
      <item><title>Duplicate</title><enclosure url="z.mp3"/></item>
      <item><title>Video</title><enclosure url="clip.mp4" type="video/mp4"/></item>
    </channel></rss>
    """, "text/xml");
var podcastBefore = handler.Seen.Count;
var podcast = await engine.FindAsync(new Uri(podcastPage), CancellationToken.None);
Require(podcast.EntryWasFileIndex && podcast.PreferListedOrder && podcast.Stations is [
        { Name: "Zulu episode", Format: "MP3", IsTrack: true, FileSizeBytes: 1024 },
        { Name: "Alpha episode", Format: "M4A", IsTrack: true, FileSizeBytes: 2048 }] &&
    handler.Seen.Skip(podcastBefore).SequenceEqual([podcastPage, podcastFeed]),
    "Discover a podcast subscription link and list its audio enclosures in feed order without fetching episodes.");
var directPodcast = await engine.FindAsync(new Uri(podcastFeed), CancellationToken.None);
Require(directPodcast.PreferListedOrder && directPodcast.Stations.Select(track => track.Url)
    .SequenceEqual(podcast.Stations.Select(track => track.Url)),
    "A direct RSS feed lists the same episode links as its podcast page.");
Require(podcast.Stations.All(track => track.FoundOn.AbsoluteUri == podcastPage),
    "Episodes retain the public podcast page as their source.");

const string longPodcastFeed = podcastPage + "archive.rss";
const int episodeCount = 432;
var firstEpisodeDate = new DateTimeOffset(2016, 1, 9, 9, 8, 7, TimeSpan.Zero);
string datedEpisodes = string.Concat(Enumerable.Range(1, episodeCount).Reverse().Select(number =>
    $"""<item><title>Episode {number}</title><pubDate>{firstEpisodeDate.AddDays(number - 1):r}</pubDate><enclosure url="episode-{number}.mp3" type="audio/mpeg"/></item>"""));
handler.Text(longPodcastFeed, "<rss version='2.0'><channel>" + datedEpisodes +
    """<item><title>Undated trailer</title><enclosure url="trailer.mp3" type="audio/mpeg"/></item></channel></rss>""", "application/rss+xml");
var longPodcast = await engine.FindAsync(new Uri(longPodcastFeed), CancellationToken.None);
var oldestFirst = new ResultView(Order: ResultOrder.DatePublishedAscending).Apply(longPodcast.Stations);
var newestFirst = new ResultView(Order: ResultOrder.DatePublishedDescending).Apply(longPodcast.Stations);
Require(!longPodcast.LimitReached && oldestFirst.Length == episodeCount + 1 &&
    oldestFirst.Take(episodeCount).Select(row => row.DatePublished).SequenceEqual(
        Enumerable.Range(0, episodeCount).Select(days => (DateTimeOffset?)firstEpisodeDate.AddDays(days))) &&
    newestFirst.Take(episodeCount).SequenceEqual(oldestFirst.Take(episodeCount).Reverse()) &&
    oldestFirst[^1].DatePublished == null && newestFirst[^1].DatePublished == null,
    "The result sorter applies publication date in both directions on an entire long feed and leaves undated episodes last.");

handler.Text(podcastPage + "atom", """
    <feed xmlns="http://www.w3.org/2005/Atom"><entry><title>Field notes</title>
    <link rel="enclosure" href="recording.opus" length="800" type="audio/ogg"/>
    </entry></feed>
    """, "application/atom+xml");
var atom = await engine.FindAsync(new Uri(podcastPage + "atom"), CancellationToken.None);
Require(atom.Stations is [{ Name: "Field notes", Format: "Ogg Opus", FileSizeBytes: 800 }],
    "Recognize Atom audio enclosures.");
handler.Text(podcastPage + "unsafe.rss", """
    <!DOCTYPE rss SYSTEM "https://podcast.example/never-fetch.dtd"><rss><channel/></rss>
    """, "application/rss+xml");
var unsafeFeed = await engine.FindAsync(new Uri(podcastPage + "unsafe.rss"), CancellationToken.None);
Require(unsafeFeed is { EntryWasFileIndex: true, ListingNotice: not null, Stations.Count: 0 } &&
    !handler.Seen.Contains(podcastPage + "never-fetch.dtd"), "Reject a feed with a DOCTYPE without loading external XML.");

const string archiveItem = "https://archive.org/details/test_audio_item";
const string archiveMetadata = "https://archive.org/metadata/test_audio_item";
handler.Text(archiveMetadata, """
    {"metadata":{"identifier":"test_audio_item"},"files":[
     {"name":"folder/a # song.mp3","title":"An audio track","size":"500","mtime":"1700000000"},
     {"name":"hidden.mp3","private":1},{"name":"../escape.mp3"},{"name":"document.pdf"}]}
    """, "application/json");
var archiveBefore = handler.Seen.Count;
var archive = await engine.FindAsync(new Uri(archiveItem), CancellationToken.None);
Require(archive.EntryWasFileIndex && archive.Stations is [{ Name: "An audio track", IsTrack: true, FileSizeBytes: 500 }] &&
    archive.Stations[0].Url.AbsoluteUri == "https://archive.org/download/test_audio_item/folder/a%20%23%20song.mp3" &&
    archive.Stations[0].DateModified == DateTimeOffset.FromUnixTimeSeconds(1700000000).UtcDateTime &&
    handler.Seen.Skip(archiveBefore).SequenceEqual([archiveMetadata]),
    "Read only public audio from Internet Archive metadata and encode each file path segment.");
handler.Text(archiveMetadata, """
    {"metadata":{"identifier":"test_audio_item","access-restricted-item":"true"},"files":[{"name":"hidden.mp3"}]}
    """, "application/json");
var restricted = await engine.FindAsync(new Uri(archiveItem), CancellationToken.None);
Require(restricted is { EntryWasFileIndex: true, Stations.Count: 0, ListingNotice: not null },
    "Report an access-restricted Archive item without listing its audio.");

const string torrentPage = "https://files.example/audio.torrent";
static string TorrentString(string value) => $"{Encoding.UTF8.GetByteCount(value)}:{value}";
const string torrentPieces = "12:piece lengthi16384e6:pieces20:aaaaaaaaaaaaaaaaaaaa";
const string torrentFiles = "5:filesld6:lengthi600e4:pathl3:sub8:A #1.mp3eed6:lengthi70e4:pathl2:..10:escape.mp3eee";
var torrentInfo = "4:infod" + torrentFiles + "4:name5:Audio" + torrentPieces + "e";
var torrentBefore = handler.Seen.Count;
handler.Audio(torrentPage, Encoding.UTF8.GetBytes("d" + torrentInfo +
    "8:url-listl" + TorrentString("http://files.example/") + TorrentString("https://files.example/download/") + "ee"),
    type: "application/octet-stream", finite: true);
var torrent = await engine.FindAsync(new Uri(torrentPage), CancellationToken.None);
Require(torrent.EntryWasFileIndex && torrent.Stations is [{ Name: "A #1", IsTrack: true, FileSizeBytes: 600 }] &&
    torrent.Stations[0].Url.AbsoluteUri == "https://files.example/download/Audio/sub/A%20%231.mp3" &&
    handler.Seen.Skip(torrentBefore).SequenceEqual([torrentPage]),
    "Resolve a multi-file torrent through its HTTPS web seed without requesting audio or accepting traversal.");
handler.Audio(torrentPage, Encoding.UTF8.GetBytes("d4:infod6:lengthi300e4:name9:track.wav" + torrentPieces + "e" +
    "8:url-list" + TorrentString("https://files.example/static-track") + "e"), type: "application/x-bittorrent", finite: true);
var singleTorrent = await engine.FindAsync(new Uri(torrentPage), CancellationToken.None);
Require(singleTorrent.Stations is [{ Name: "track", Format: "WAV", FileSizeBytes: 300 }] &&
    singleTorrent.Stations[0].Url.AbsoluteUri == "https://files.example/static-track",
    "Use the exact HTTP web seed for a single-file torrent.");
handler.Audio(torrentPage, Encoding.UTF8.GetBytes("d" + torrentInfo + "e"), type: "application/x-bittorrent", finite: true);
var peerOnly = await engine.FindAsync(new Uri(torrentPage), CancellationToken.None);
Require(peerOnly is { EntryWasFileIndex: true, Stations.Count: 0, ListingNotice: not null } &&
    peerOnly.ListingNotice.Contains("web seed"), "Explain why a peer-only torrent cannot be played.");

handler.Text("https://tv.example/", """<title>Public TV</title><a href="/watch/">Watch live</a>""");
handler.Text("https://tv.example/watch/", """
    <title>Public TV</title>
    <div data-videos='[{"video":{"meta":{"mpx_is_livestream":"1","m3u8_url":"/master.m3u8"}}},
                       {"video":{"meta":{"mpx_is_livestream":"0","m3u8_url":"/replay.m3u8"}}}]'></div>
    <video src="/private.m3u8"></video>
    <video src="/encrypted.m3u8"></video><video src="/clip.mp4"></video>
    """);
handler.Text("https://tv.example/master.m3u8",
    "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=800000,CODECS=\"avc1.64001f,mp4a.40.2\"\n/channel.m3u8", "application/vnd.apple.mpegurl");
handler.Text("https://tv.example/channel.m3u8", "#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXTINF:6,\nnever-fetch.ts", "application/vnd.apple.mpegurl");
handler.Text("https://tv.example/private.m3u8", "#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXTINF:6,\nhttp://127.0.0.1/private.ts", "application/vnd.apple.mpegurl");
handler.Text("https://tv.example/encrypted.m3u8",
    "#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXT-X-KEY:METHOD=AES-128,URI=\"never-fetch.key\"\n#EXTINF:6,\nnever-fetch.ts", "application/vnd.apple.mpegurl");
handler.Audio("https://tv.example/clip.mp4", [0, 0, 0, 20, 102, 116, 121, 112, 105, 115, 111, 109],
    finite: true, type: "video/mp4");
var publicTv = await engine.FindAsync(new Uri("https://tv.example/"), CancellationToken.None);
Require(publicTv.Stations.Count == 2 &&
    publicTv.Stations.Any(s => s.IsVideo && s.Format == "HLS video" && s.Url.AbsolutePath == "/channel.m3u8" &&
        s.FoundOn.AbsoluteUri == "https://tv.example/watch/") &&
    publicTv.Stations.Any(s => s.Format == "MP4 video" && s.Url.AbsolutePath == "/clip.mp4"),
    "Find public video and return the checked rendition, not an unchecked master.");
var directVideo = await engine.FindAsync(new Uri("https://tv.example/clip.mp4"), CancellationToken.None);
var directPlaylist = await engine.FindAsync(new Uri("https://tv.example/master.m3u8"), CancellationToken.None);
Require(publicTv.EntryWasWebsite && !directVideo.EntryWasWebsite && !directPlaylist.EntryWasWebsite &&
    directVideo.Stations is [{ IsVideo: true }] && directPlaylist.Stations is [{ IsVideo: true }],
    "Remember the website that provided video, not a direct video URL or its master playlist.");
Require(handler.Seen.All(url => !url.Contains("never-fetch") && !url.Contains("private.ts") && !url.Contains("/replay.m3u8")),
    "Video search never fetches segment, key, private address or unrelated recorded video metadata.");

handler.Text("https://radio.example/m3u", "#EXTM3U\n#EXTINF:-1,Relative station\n/ownstream\n", "audio/x-mpegurl");
handler.Audio("https://radio.example/ownstream", mp3);
var m3u = await engine.FindAsync(new Uri("https://radio.example/m3u"), CancellationToken.None);
Require(m3u.Stations is [{ Name: "Relative station" }], "Relative playlist entry.");

handler.Text("https://player.example/public/station", """
    <title>Station player</title><div id="public-radio-player"></div>
    <script>
    window.vueComponent('#public-radio-player', {"componentProps":{
        "downloadPlaylistUri":"\/public\/station\/playlist.pls",
        "downloadPlaylistUrl":"station/listen.m3u",
        "playlistHref":"/local-only.fpl",
        "playlistArtworkUrl":"/station-artwork.png",
        "anotherUrl":"/unrelated.pls"
    }});
    </script>
    """);
handler.Text("https://player.example/public/station/playlist.pls",
    "[playlist]\nFile1=/listen/live\nTitle1=Station PLS\nLength1=-1\nNumberOfEntries=1\nVersion=2", "audio/x-scpls");
handler.Text("https://player.example/public/station/listen.m3u",
    "#EXTM3U\n#EXTINF:-1,Station M3U\n/listen/alternate", "application/octet-stream");
handler.Audio("https://player.example/listen/live", mp3);
handler.Audio("https://player.example/listen/alternate", mp3);
var beforeEmbeddedPlaylists = handler.Seen.Count;
var embeddedPlaylists = await engine.FindAsync(new Uri("https://player.example/public/station"), CancellationToken.None);
Require(embeddedPlaylists.Stations.Select(s => s.Name).Order().SequenceEqual(["Station M3U", "Station PLS"]),
    "Discover relative playlist addresses in player configuration without running the browser.");
Require(handler.Seen.Skip(beforeEmbeddedPlaylists).All(url =>
    !url.EndsWith("/local-only.fpl") && !url.EndsWith("/station-artwork.png") && !url.EndsWith("/unrelated.pls")),
    "Only recognised playlist fields with supported playlist extensions are followed.");

var mp2 = new byte[1300];
foreach (var i in new[] { 0, 626 }) new byte[] { 0xff, 0xfd, 0xa0, 0x04 }.CopyTo(mp2, i);
handler.Audio("https://radio.example/dab", mp2, "DAB radio", "192");
var dab = await engine.FindAsync(new Uri("https://radio.example/dab"), CancellationToken.None);
Require(dab.Stations is [{ Format: "MP2", Bitrate: 192 }], "MPEG Layer II audio.");

handler.Text("https://radio.example/mixed", """
    <audio src="/protected.m3u8"></audio>
    <audio src="/invalid.m3u8"></audio>
    """);
handler.Text("https://radio.example/protected.m3u8", "#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXT-X-KEY:METHOD=SAMPLE-AES,URI=\"https://key.example/key\"\n#EXTINF:6,\npart.aac", "application/vnd.apple.mpegurl");
handler.Text("https://radio.example/invalid.m3u8", "#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXTINF:6,\nhttp://127.0.0.1/part.aac", "application/vnd.apple.mpegurl");
var unsafeHls = await engine.FindAsync(new Uri("https://radio.example/mixed"), CancellationToken.None);
Require(unsafeHls.Stations.Count == 0 && handler.Seen.All(url => !url.Contains("key.example")), "Encrypted or non-public HLS.");

handler.Text("https://radio.example/popup", """<script>document.write('<script src="/js/audio.js?v=' + Date.now() + '"><\/script>');</script>""");
handler.Text("https://radio.example/js/audio.js", """
    // window.open('/obsolete/player.html');
    window.open('player/window.html?v=' + Date.now());
    """, "application/javascript");
handler.Text("https://radio.example/player/window.html", """<script>document.write('<script src="player.js?v=' + Date.now() + '"><\/script>');</script>""");
handler.Text("https://radio.example/player/player.js", """let tuned = {pinnedStreamURL: 'https://streams.example/port/;'};""", "application/javascript");
handler.Audio("https://streams.example/port/;", mp3);
var popup = await engine.FindAsync(new Uri("https://radio.example/popup"), CancellationToken.None);
Require(popup.Stations is [{ Url.AbsolutePath: "/port/;" }] && popup.Requests == 5, "Passive popup discovery and semicolon mount.");

handler.Text("https://www.example.fm/", """
    <a href="https://play.example.fm/radio-player/#main">Listen now</a>
    <a href="https://play.example.fm/radio-player/#rock">Listen to rock</a>
    <a href="https://play.example.fm.unrelated.example/radio-player/">Listen to an unrelated player</a>
    <a href="https://news.example.fm/radio-player/">Listen to an unrelated subdomain</a>
    <a href="https://play.example.fm/contact">Contact</a>
    """);
handler.Text("https://play.example.fm/radio-player/", """<script src="/assets/player.js?v=1"></script>""");
handler.Text("https://play.example.fm/assets/player.js?v=1",
    """window.Player = {streamUrl: "https:\/\/broadcast.example\/main.mp3"};""", "application/javascript");
handler.Audio("https://broadcast.example/main.mp3", mp3, "Main FM", "128");
var beforePlayer = handler.Seen.Count;
var separatePlayer = await engine.FindAsync(new Uri("https://www.example.fm/"), CancellationToken.None);
Require(separatePlayer.Stations is [{ Name: "Main FM", Format: "MP3", Bitrate: 128 }],
    "Player subdomain link did not discover its stream.");
Require(handler.Seen.Skip(beforePlayer).SequenceEqual(new[]
    {
        "https://www.example.fm/", "https://play.example.fm/radio-player/",
        "https://play.example.fm/assets/player.js?v=1", "https://broadcast.example/main.mp3"
    }), "Player subdomain navigation fetched a duplicate, non-player or unrelated page.");

handler.Text("https://multiplex.example/", """
    <aside id="player" class="audio-player"
        data-src="https://broadcast.example/live.m3u8, https://broadcast.example/high.aac,https://broadcast.example/main-live.mp3?regions=se,no">
    </aside>
    <div data-src="https://broadcast.example/unrelated.mp3,ffmpeg://ignored"></div>
    """);
handler.Text("https://broadcast.example/live.m3u8", "#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXTINF:6,\nchunk.aac", "application/vnd.apple.mpegurl");
handler.Audio("https://broadcast.example/high.aac", mp3);
handler.Audio("https://broadcast.example/main-live.mp3?regions=se,no", mp3);
var multiplex = await engine.FindAsync(new Uri("https://multiplex.example/"), CancellationToken.None);
Require(multiplex.Stations.Count == 3 && multiplex.Stations.Any(s => s.IsHls) &&
    multiplex.Stations.Any(s => s.Url.Query == "?regions=se,no") && multiplex.Requests == 4,
    "Audio player source list should be split without corrupting commas in URLs.");

handler.Text("https://broadcaster.example/", """
    <a href="/listen">Listen</a><a href="/help">Help</a><a href="/contact">Contact</a>
    """ + string.Concat(Enumerable.Range(0, 45).Select(i => $"<a href='/podcasts/episode{i}.mp3'>Podcast</a>")));
handler.Text("https://broadcaster.example/listen", """
    <a href="/streaming-urls/">Live streaming URLs</a>
    """);
handler.Text("https://broadcaster.example/help", "<p>Listener help</p>");
handler.Text("https://broadcaster.example/streaming-urls/", """
    <a href="https://broadcast.example/news.aac">AAC 128 kbps</a>
    """);
handler.Audio("https://broadcast.example/news.aac", mp3, "The News");
var beforeNews = handler.Seen.Count;
var news = await engine.FindAsync(new Uri("https://broadcaster.example/"), CancellationToken.None);
Require(news.Stations is [{ Name: "The News" }] &&
    handler.Seen.Skip(beforeNews).Take(5).Any(url => url.EndsWith("/news.aac", StringComparison.Ordinal)) &&
    !handler.Seen.Skip(beforeNews).Any(url => url.EndsWith("/contact", StringComparison.Ordinal)),
    "Explicit live and listener-help links should outrank incidental on-demand audio.");

handler.Text("https://entry.example/", """
    <script src="https://unrelated.example/main.js"></script>
    <script src="/assets/vendor.js"></script>
    <script src="/assets/main.682523bb5ef4cd39.js"></script>
    """);
handler.Text("https://entry.example/assets/main.682523bb5ef4cd39.js", """
    const first = 'https://broadcast.example/entry.aac';
    """, "application/javascript");
handler.Audio("https://broadcast.example/entry.aac", mp3, "The Entry");
var beforeEntry = handler.Seen.Count;
var entryScript = await engine.FindAsync(new Uri("https://entry.example/"), CancellationToken.None);
Require(entryScript.Stations is [{ Name: "The Entry" }] &&
    handler.Seen.Skip(beforeEntry).SequenceEqual(new[] { "https://entry.example/",
        "https://entry.example/assets/main.682523bb5ef4cd39.js", "https://broadcast.example/entry.aac" }),
    "Inspect a bounded same-site application entry script, not all JavaScript.");

const string rgPage = "https://radio.garden/listen/test-station/A1b2C3_D";
const string rgAudio = "https://radio.garden/api/ara/content/listen/A1b2C3_D/channel.mp3";
handler.Text(rgPage, "<title>Radio Garden station player</title>");
handler.Redirect(rgAudio, "https://broadcast.example/garden");
handler.Audio("https://broadcast.example/garden", mp3, "Test Station");
var beforeGarden = handler.Seen.Count;
var garden = await engine.FindAsync(new Uri(rgPage), CancellationToken.None);
Require(garden.Stations is [{ Name: "Test Station", Format: "MP3" }] &&
    handler.Seen.Skip(beforeGarden).SequenceEqual(new[] { rgAudio, "https://broadcast.example/garden" }),
    "A Radio Garden station link should use its verified public playback route.");
handler.Fail(rgAudio, HttpStatusCode.Forbidden);
var beforeGardenDenied = handler.Seen.Count;
var gardenDenied = await engine.FindAsync(new Uri(rgPage), CancellationToken.None);
Require(gardenDenied.Stations.Count == 0 &&
    handler.Seen.Skip(beforeGardenDenied).SequenceEqual(new[] { rgAudio, rgPage }),
    "A denied Radio Garden stream should not use a proxy or alternate playback route.");
var beforeLookalike = handler.Seen.Count;
var lookalike = await engine.FindAsync(new Uri("https://radio.garden.other.example/listen/test-station/A1b2C3_D"), CancellationToken.None);
Require(lookalike.Stations.Count == 0 && handler.Seen.Count == beforeLookalike + 1,
    "An unrelated host cannot trigger the Radio Garden provider.");

const string tunePage = "https://tunein.com/radio/Test-FM-s12345/";
const string tuneApi = "https://opml.radiotime.com/Tune.ashx?id=s12345&partnerId=RadioTime&formats=mp3,aac,ogg,hls";
const string tuneMount = "https://broadcast.example/tune-in?quality=high";
const string tuneEdge = "https://broadcast.example/tune-edge?quality=high";
handler.Text(tuneApi, """
    https://broadcast.example/tune-in?quality=high&lat=1&lon=2&ads.%73essionId=private
    https://broadcast.example/promoted?ads.stationId=s55555
    http://127.0.0.1:8000/internal
    """, "text/plain");
handler.Redirect(tuneMount, tuneEdge + "&listener_id=private");
handler.Audio(tuneEdge, mp3, "Broadcaster Test FM");
var beforeTuneIn = handler.Seen.Count;
var tuneIn = await engine.FindAsync(new Uri(tunePage + "?sessionId=private"), CancellationToken.None);
Require(tuneIn.Stations is [{ Name: "Broadcaster Test FM", Format: "MP3" }] &&
    tuneIn.Stations[0].Url.AbsoluteUri == tuneEdge && tuneIn.Stations[0].FoundOn.AbsoluteUri == tunePage &&
    handler.Seen.Skip(beforeTuneIn).SequenceEqual([tuneApi, tuneMount, tuneEdge]),
    "TuneIn verifies the actual station and strips listener data from requests, redirects, and results.");
handler.Text(tuneApi, """
    https://broadcast.example/tune-list.m3u?session-id=private
    https://broadcast.example/tune-promo
    """, "text/plain");
handler.Text("https://broadcast.example/tune-list.m3u", "#EXTM3U\n/tune-in?quality=high&latitude=0", "audio/x-mpegurl");
handler.Redirect("https://broadcast.example/tune-promo", "https://broadcast.example/promoted?ads.station_id=s55555");
beforeTuneIn = handler.Seen.Count;
tuneIn = await engine.FindAsync(new Uri(tunePage), CancellationToken.None);
Require(tuneIn.Stations is [{ Name: "Broadcaster Test FM" }] &&
    handler.Seen.Skip(beforeTuneIn).Contains("https://broadcast.example/tune-list.m3u") &&
    !handler.Seen.Skip(beforeTuneIn).Any(url => url.Contains("/promoted") || url.Contains("private") || url.Contains("latitude")),
    "TuneIn cleanup follows nested playlists and redirects without probing another station.");
foreach (var other in new[] { "https://tunein.com/show/Test-FM-s12345/",
        "https://tunein.com:8000/radio/Test-FM-s12345/", "https://tunein.com.other.example/radio/Test-FM-s12345/" })
{
    beforeTuneIn = handler.Seen.Count;
    await engine.FindAsync(new Uri(other), CancellationToken.None);
    Require(handler.Seen.Skip(beforeTuneIn).SequenceEqual([other]), "Unrelated pages do not activate the TuneIn route.");
}

handler.Text("https://stationhub.example/", """
    <a href="https://stream.stationhub.example/">Stream Endpoint List</a>
    <a href="https://stream.stationhub.example.unrelated.example/">Stream Endpoint List</a>
    """);
handler.Text("https://stream.stationhub.example/", """
    <a href="/1" title="Direct stream (original)">Original</a>
    <a href="/2" title="Direct stream (lossless, requires subscription)">Lossless</a>
    """);
handler.Audio("https://stream.stationhub.example/1", mp3, "Station Hub");
var beforeHub = handler.Seen.Count;
var hub = await engine.FindAsync(new Uri("https://stationhub.example/"), CancellationToken.None);
Require(hub.Stations is [{ Name: "Station Hub" }] &&
    handler.Seen.Skip(beforeHub).SequenceEqual(new[] { "https://stationhub.example/",
        "https://stream.stationhub.example/", "https://stream.stationhub.example/1" }),
    "Follow an advertised stream directory on the station's own subdomain and verify extensionless links.");

handler.Text("https://mixedsource.example/", """
    <a href="https://stream.mixedsource.example/stream">Live MP3</a>
    """ + string.Concat(Enumerable.Range(0, 45).Select(i => $"<script>let file='https://cdn.example/{i}/hls.m3u8'</script>")));
handler.Audio("https://stream.mixedsource.example/stream", mp3, "Main Radio");
var mixedSources = await engine.FindAsync(new Uri("https://mixedsource.example/"), CancellationToken.None);
Require(mixedSources.Stations is [{ Name: "Main Radio" }], "Large lists of speculative playlists must not starve direct live mounts.");

handler.Text("https://global-fixture.example/", """
    <a href="/radio/how-to-listen/getting-started/">How to listen</a>
    """);
handler.Text("https://global-fixture.example/radio/how-to-listen/getting-started/", """
    <a href="https://www.globalplayer.com/live/fixture/uk/">Listen Live</a>
    <a href="https://www.globalplayer.com/podcasts/123/">Podcasts</a>
    """);
handler.Text("https://www.globalplayer.com/live/fixture/uk/", """
    <title>Global fixture</title>
    <script type="application/json" id="__NEXT_DATA__">
    {"props":{"pageProps":{"playable":{"playback":[
        {"url":"https://restricted.example/premium.m3u8","canUse":"user.logged_in"},
        {"url":"https://open.example/fixture-live","canUse":"true"},
        {"url":"https://unrelated.example/recording.mp3"}
    ]}}}}
    </script>
    """);
handler.Audio("https://open.example/fixture-live", mp3, "Global fixture");
var beforeGlobal = handler.Seen.Count;
var global = await engine.FindAsync(new Uri("https://global-fixture.example/"), CancellationToken.None);
Require(global.Stations is [{ Name: "Global fixture" }] &&
    handler.Seen.Skip(beforeGlobal).SequenceEqual(new[] {"https://global-fixture.example/",
        "https://global-fixture.example/radio/how-to-listen/getting-started/", "https://www.globalplayer.com/live/fixture/uk/",
        "https://open.example/fixture-live"}),
    "Follow only the advertised Global Player live route and probe only its public streams.");

const string swedishListing = "https://www.radio-sveriges.se/nrj";
const string bauerStation = "https://radioplay.se/nrj";
const string nrjMp3 = "https://live-bauerse-fm.sharp-stream.com/nrj-fixture-mp3?direct=true";
handler.Text(swedishListing, """
    <script type="application/json" id="radio-streams-json">[{"cipher":"fixture"}]</script>
    <script type="application/ld+json">
    {"@context":"https://schema.org","@graph":[
      {"@type":"RadioStation","url":"https://www.radio-sveriges.se/nrj","name":"NRJ Sweden",
       "sameAs":["https://radioplay.se.unrelated.example/nrj","https://radioplay.se/nrj"]}
    ]}
    </script>
    """);
handler.Text(bauerStation, """
    <script id="__NEXT_DATA__" type="application/json">
    {"page":"/[stationId]","props":{"initialState":{"station":{"data":{
       "stationName":"NRJ","stationStreams":[
         {"streamUrl":"https://live-bauerse-fm.sharp-stream.com/nrj-fixture-mp3?direct=true","streamType":"mp3","streamPremium":false},
         {"streamUrl":"https://audio.example/premium.mp3","streamType":"mp3","streamPremium":true},
         {"streamUrl":"https://audio.example/unclassified.mp3","streamType":"mp3"}
       ]}},
       "stationList":{"stationsById":{"other":{"stationStreams":[
         {"streamUrl":"https://audio.example/unrelated.mp3","streamType":"mp3","streamPremium":false}
       ]}}}
    }}}
    </script>
    """);
handler.Audio(nrjMp3, mp3);
int beforeBauer = handler.Seen.Count;
var bauer = await engine.FindAsync(new Uri(swedishListing), CancellationToken.None);
Require(bauer.Stations is [{ Name: "NRJ Sweden", Format: "MP3" }] &&
    bauer.Stations[0].Url.AbsoluteUri == nrjMp3 && bauer.Stations[0].FoundOn.AbsoluteUri == swedishListing &&
    handler.Seen.Skip(beforeBauer).SequenceEqual([swedishListing, bauerStation, nrjMp3]),
    "Find the advertised RadioPlay station, keeping only the selected station's explicitly public audio.");

const string krclPage = "https://www.krcl.org/listen-live";
const string krclStream = "https://stream.xmission.com/krcl-high";
handler.Audio(krclStream, mp3);
int beforeKrcl = handler.Seen.Count;
var krcl = await engine.FindAsync(new Uri(krclPage), CancellationToken.None);
Require(krcl.Stations is [{ Name: "KRCL" }] && krcl.Stations[0].FoundOn.AbsoluteUri == krclPage &&
    handler.Seen.Skip(beforeKrcl).SequenceEqual([krclStream]),
    "Resolve the KRCL listening page to the station's public HTTPS stream.");

const string popupHome = "https://radio-fixture.example/";
const string popupSource = "https://audio.example/WQTXFM.mp3";
handler.Text(popupHome, """
    <title>Stacks fixture</title><script>
    var popupPlayerURL = '/player/?playerID=1959';
    SCPlayer.popupPlayerURL = '/player/?playerID=1959';
    SCPlayer.popupPlayerURL = 'https://outside.example/player/?playerID=13';
    </script>
    """);
handler.Text(popupHome + "player/?playerID=1959", "<script>PlayerData.streamObj.mp3 = 'https://audio.example/WQTXFM.mp3';</script>");
handler.Audio(popupSource, mp3);
var soCastPopup = await engine.FindAsync(new Uri(popupHome), CancellationToken.None);
Require(soCastPopup.Stations.Any(row => row.Url.AbsoluteUri == popupSource) &&
        !handler.Seen.Any(url => url.StartsWith("https://outside.example/player/")), "Follow a same-origin SoCast popup player.");

const string secureHome = "https://country-fixture.example/";
const string securePlayer = "https://streamdb9web.securenetsystems.net/cirruscontent/TESTFM";
const string secureStable = "https://ice42.securenetsystems.net/TESTFM";
handler.Text(secureHome, """
    <title>Country 99</title><a href="https://streamdb9web.securenetsystems.net/cirruscontent/TESTFM">Listen Live</a>
    <iframe src="https://streamdb9web.securenetsystems.net.evil.example/cirruscontent/TESTFM"></iframe>
    """);
handler.Text(securePlayer, """
    <script>
    var streamSRC = "https://ice42.securenetsystems.net/TESTFM?playSessionID=fixture";
    var streamSrcDB = 'https://ice42.securenetsystems.net/TESTFM';
    </script>
    """);
handler.Audio(secureStable, mp3, "Generic hosting service");
int beforeSecure = handler.Seen.Count;
var secure = await engine.FindAsync(new Uri(secureHome), CancellationToken.None);
Require(secure.Stations is [{ Name: "Country 99" }] && secure.Stations[0].Url.AbsoluteUri == secureStable &&
    handler.Seen.Skip(beforeSecure).SequenceEqual([secureHome, securePlayer, secureStable]),
    "Resolve an official SecureNet player to its verified stable stream, retaining the homepage station name.");

const string tritonPage = "https://player.listenlive.co/12345";
const string tritonApi = "https://playerservices.streamtheworld.com/api/livestream?version=1.9&station=TESTFM";
const string tritonRoot = "https://playerservices.streamtheworld.com/api/livestream-redirect/";
handler.Text(tritonPage, """<meta name="application-name" content="TESTFM"><title>TESTFM</title>""");
handler.Text(tritonApi, """
    <live_stream_config xmlns="http://provisioning.streamtheworld.com/player/livestream-1.9"><mountpoints>
      <mountpoint>
        <status><status-code>200</status-code></status><mount>TESTFM</mount>
        <media-format><audio codec="mp3"/></media-format><authentication>0</authentication>
        <servers><server><ip>unrelated.example</ip></server></servers>
      </mountpoint>
      <mountpoint>
        <status><status-code>200</status-code></status><mount>TESTFMAAC</mount>
        <media-format><audio codec="heaacv2"/></media-format><authentication>0</authentication>
      </mountpoint>
      <mountpoint>
        <status><status-code>200</status-code></status><mount>TESTPRIVATE</mount>
        <media-format><audio codec="mp3"/></media-format><authentication>1</authentication>
      </mountpoint>
    </mountpoints></live_stream_config>
    """, "application/xml");
handler.Redirect(tritonRoot + "TESTFM.mp3", "https://edge.live.streamtheworld.com/TESTFM.mp3");
handler.Audio("https://edge.live.streamtheworld.com/TESTFM.mp3", mp3);
handler.Fail(tritonRoot + "TESTFMAAC.aac", HttpStatusCode.Forbidden);
int beforeTriton = handler.Seen.Count;
var triton = await engine.FindAsync(new Uri(tritonPage), CancellationToken.None);
Require(triton.Stations is [{ Name: "TESTFM", Format: "MP3" }] &&
    triton.Stations[0].Url.AbsoluteUri == tritonRoot + "TESTFM.mp3" &&
    handler.Seen.Skip(beforeTriton).SequenceEqual([tritonPage, tritonApi, tritonRoot + "TESTFM.mp3",
        "https://edge.live.streamtheworld.com/TESTFM.mp3", tritonRoot + "TESTFMAAC.aac"]),
    "Only verify public advertised Triton mounts; keep the durable provider address, not a CDN edge.");

const string directoryApi = "https://de1.api.radio-browser.info/json/stations/search?hidebroken=true&order=votes&reverse=true&limit=70000";
const string iprdApi = "https://iprd-org.github.io/iprd/site_data/metadata/catalog.json";
const string directoryHome = "https://www.directory-fixture.example/news";
handler.Text(directoryApi, """
    [
      {"homepage":"http://directory-fixture.example/","name":"Other outlet on same site","url":"https://radio.example/other-live"},
      {"homepage":"http://directory-fixture.example/news/","name":"Named local news","url":"https://radio.example/main-mount"},
      {"homepage":"https://directory-fixture.example.evil.example/news","name":"Lookalike","url":"https://radio.example/wrong-live"},
      {"homepage":"https://directory-fixture.example/news","name":"Private","url":"http://127.0.0.1/stream"},
      {"homepage":"https://www.di.fm/trance","name":"Premium","url":"https://listen.di.fm/premium_high/trance.pls?listen_key=fixture"},
      {"homepage":"https://www.di.fm/trance","name":"Other broadcaster","url":"https://somewhere.example/trance"},
      {"homepage":"https://www.di.fm/trance","name":"Public candidate","url":"https://listen.di.fm/public3/trance.pls","url_resolved":"https://prem1.di.fm/trance?fixture"},
      {"homepage":"https://directory-fixture.example/wtest","name":"WTEST-FM Harbour","url":"https://radio.example/wtest-live"},
      {"homepage":"https://shared-radio.example:8124/stream","name":"Other tenant","url":"https://shared-radio.example:8124/stream"}
    ]
    """, "application/json");
handler.Redirect("https://radio.example/main-mount", "https://radio.example/current-edge");
handler.Audio("https://radio.example/current-edge", mp3);
handler.Audio("https://radio.example/other-live", mp3);
handler.Audio("https://radio.example/wtest-live", mp3);
handler.Audio("https://radio.example/wtest-extra", mp3);
handler.Audio("https://shared-radio.example:8124/stream", mp3);
handler.Text(iprdApi, """
    {"stations":[
      {"name":"WTEST","website":"https://harbour-fixture.example/","streams":[{"url":"https://radio.example/wtest-extra"}]},
      {"name":"AWTEST","website":"https://directory-fixture.example/","streams":[{"url":"https://radio.example/wrong-live"}]},
      {"name":"WTEST Plus","website":"https://harbour-fixture.example/","streams":[{"url":"https://radio.example/wtest-live"}]}
    ]}
    """, "application/json");
var directoryCache = Directory.CreateTempSubdirectory("streamsift-directory-test-");
try
{
    int mirrorLookups = 0;
    var lookup = new DirectoryDiscovery(fixtureClient, directoryCache.FullName)
    {
        FindMirrors = _ =>
        {
            mirrorLookups++;
            return Task.FromResult<IReadOnlyList<string?>>([]);
        }
    };
    int beforeWarmup = handler.Seen.Count;
    await lookup.WarmRadioBrowserAsync(CancellationToken.None);
    await lookup.WarmRadioBrowserAsync(CancellationToken.None);
    Require(handler.Seen.Skip(beforeWarmup).SequenceEqual([directoryApi]),
        "Startup downloads only the public directory once, without probing or playing any stations.");
    int beforeDirectory = handler.Seen.Count;
    var listed = await lookup.FindAsync(new Uri(directoryHome), CancellationToken.None);
    Require(listed.Stations is [{ Name: "Named local news", Format: "MP3" }] &&
        listed.Stations[0].Url.AbsolutePath == "/main-mount" &&
        handler.Seen.Skip(beforeDirectory).SequenceEqual(new[] {
            "https://radio.example/main-mount", "https://radio.example/current-edge"}),
        "Directory mode must confirm the exact host and channel, preserve the name and retain the playable redirect.");
    int beforeCached = handler.Seen.Count;
    var cachedDirectory = await lookup.FindAsync(new Uri(directoryHome), CancellationToken.None);
    Require(cachedDirectory.Stations is [{ Name: "Named local news" }] &&
        !handler.Seen.Skip(beforeCached).Contains(directoryApi) && mirrorLookups == 1,
        "A fresh public catalogue should be reused without a network request to the directory.");
    int beforeMissing = handler.Seen.Count;
    var missing = await lookup.FindAsync(new Uri("https://directory-fixture.example/unlisted-channel"), CancellationToken.None);
    Require(missing.Stations.Count == 0 && handler.Seen.Count == beforeMissing,
        "A missing channel must not offer another outlet from the same network.");
    var network = await lookup.FindAsync(new Uri("https://directory-fixture.example/"), CancellationToken.None);
    Require(network.Stations.Select(station => station.Name).ToHashSet().SetEquals(["Other outlet on same site", "Named local news", "WTEST-FM Harbour"]),
        "A network homepage can offer multiple named outlets.");
    int beforeSharedHost = handler.Seen.Count;
    foreach (var address in new[] { "https://shared-radio.example:2000/", "https://shared-radio.example/",
        "http://shared-radio.example:8124/" })
    {
        var unrelated = await lookup.FindAsync(new Uri(address), CancellationToken.None);
        Require(unrelated.Stations.Count == 0 && handler.Seen.Count == beforeSharedHost,
            "Directory fallback must not probe stations on another service at the same hostname.");
    }
    var samePort = await lookup.FindAsync(new Uri("https://shared-radio.example:8124/"), CancellationToken.None);
    Require(samePort.Stations is [{ Name: "Other tenant" }] &&
        handler.Seen.Skip(beforeSharedHost).SequenceEqual(["https://shared-radio.example:8124/stream"]),
        "A directory entry on the exact streaming server must still be verified normally.");
    handler.Fail("https://listen.di.fm/public3/trance.pls", HttpStatusCode.NotFound);
    int beforeDi = handler.Seen.Count;
    var di = await lookup.FindAsync(new Uri("https://www.di.fm/trance"), CancellationToken.None);
    Require(di.Stations.Count == 0 && handler.Seen.Skip(beforeDi).SequenceEqual(["https://listen.di.fm/public3/trance.pls"]),
        "Neither subscriber entries nor unrelated directory rows count as DI.FM streams, even from cache.");
    Require(!PublicNetwork.TryUrl("https://prem2.di.fm/trance?fixture", null, out _) &&
        !PublicNetwork.TryUrl("https://listen.di.fm/trance?%6cisten_key=fixture", null, out _) &&
        PublicNetwork.TryUrl("https://elsewhere.example/live?token=public-selector", null, out _),
        "Keep known DI.FM subscriber routes out of verification without stripping public stream parameters.");
    const string xiphExport = "https://dir.xiph.org/yp.xml";
    const string xiphMount = "https://radio.example/xiph-only";
    handler.Text(xiphExport, """
        <directory>
          <entry><server_name>Xiph only radio</server_name><listen_url>https://radio.example/xiph-only</listen_url></entry>
          <entry><server_name>Xiph only radio</server_name><listen_url>http://127.0.0.1/private</listen_url></entry>
          <entry><server_name>Xiph only radio</server_name><listen_url></listen_url></entry>
          <entry><server_name>WTEST from Xiph</server_name><listen_url>https://radio.example/xiph-wtest</listen_url></entry>
          <entry><server_name>Guitar Station</server_name><genre>Blues, Soul</genre><listen_url>https://radio.example/xiph-blues</listen_url></entry>
          <entry><server_name>Unrelated radio</server_name><listen_url>https://radio.example/unrelated</listen_url></entry>
        </directory>
        """, "application/xml");
    handler.Audio(xiphMount, mp3);
    handler.Audio("https://radio.example/xiph-wtest", mp3);
    handler.Audio("https://radio.example/xiph-blues", mp3);
    int beforeName = handler.Seen.Count;
    var byName = await lookup.FindByNameAsync("wtest", CancellationToken.None);
    Require(byName.Stations.Select(station => station.Name).ToHashSet().SetEquals(["WTEST", "WTEST-FM Harbour", "WTEST from Xiph"]) &&
        byName.Stations[0].FoundOn.IdnHost == "iprd-org.github.io" &&
        handler.Seen.Skip(beforeName).SequenceEqual([xiphExport, iprdApi, "https://radio.example/wtest-extra", "https://radio.example/wtest-live", "https://radio.example/xiph-wtest"]),
        "Search all three catalogues, rank exact matches first, preserve the source and do not resend duplicate streams.");
    int beforeWarmName = handler.Seen.Count;
    await lookup.FindByNameAsync("WTEST", CancellationToken.None);
    Require(!handler.Seen.Skip(beforeWarmName).Contains(iprdApi) &&
        SearchSequence.CanSearchStation("104.3") && SearchSequence.CanSearchStation("BBC Radio 4") &&
        !SearchSequence.CanSearchStation("https://127.0.0.1/path") && !SearchSequence.CanSearchStation("prem1.di.fm"),
        "Reuse the secondary catalogue and distinguish station names from addresses.");
    var byFilename = await lookup.FindByNameAsync("W TEST.mp3", CancellationToken.None);
    Require(byFilename.Stations is [{ Name: "WTEST" }], "Match compact names with an optional audio filename suffix.");

    const string jazzQuery = "https://de1.api.radio-browser.info/json/stations/search?tag=jazz&tagExact=true&hidebroken=true&order=votes&reverse=true&limit=24&is_https=true";
    const string bluesQuery = "https://de1.api.radio-browser.info/json/stations/search?tag=blues&tagExact=true&hidebroken=true&order=votes&reverse=true&limit=24&is_https=true";
    const string genreStation = "https://radio.example/blue-room-live";
    handler.Text(jazzQuery, """
        [
          {"name":"The Blue Room","homepage":"https://radio.example/","url":"https://radio.example/blue-room-live"},
          {"name":"Duplicate","homepage":"https://radio.example/","url":"https://radio.example/blue-room-live"},
          {"name":"Private","homepage":"https://radio.example/","url":"http://127.0.0.1/private"}
        ]
        """, "application/json");
    handler.Text(bluesQuery, "[]", "application/json");
    handler.Audio(genreStation, mp3);
    var genreSearch = new SearchSequence(fixtureClient, directoryCache.FullName);
    Require(RadioGenres.Names.Count >= 150 && RadioGenres.Match("DnB")?.Tag == "drum and bass" &&
        RadioGenres.Match("World Music")?.Tag == "world music" && RadioGenres.Match("Forro")?.Name == "Forró" &&
        RadioGenres.Match("Afrobeat")?.Tag == "afrobeat" && RadioGenres.Match("Afrobeats")?.Tag == "afrobeats",
        "Share the expanded genre list with the Watch and accept common spellings while keeping distinct genres separate.");
    int beforeGenre = handler.Seen.Count;
    var jazz = await genreSearch.FindStationAsync("  jAZZ  ", CancellationToken.None,
        preferHttpsPlayback: true, includePodcasts: true);
    Require(jazz.Method == SearchMethod.Directory && jazz.Result.Stations is [{ Name: "The Blue Room", IsTrack: false }] &&
        handler.Seen.Skip(beforeGenre).SequenceEqual([jazzQuery, genreStation]),
        "A typed genre must find verified stations tagged Jazz even when Jazz is absent from their names.");
    int beforeEmptyGenre = handler.Seen.Count;
    var blues = await genreSearch.FindStationAsync("Blues", CancellationToken.None,
        preferHttpsPlayback: true, includePodcasts: true);
    Require(blues.Method == SearchMethod.Directory && blues.Result.Stations is [{ Name: "Guitar Station" }] &&
        handler.Seen.Skip(beforeEmptyGenre).SequenceEqual([bluesQuery, "https://radio.example/xiph-blues"]),
        "Xiph genre tags supply a station when Radio Browser has no match, without starting a podcast lookup.");

    int beforeXiph = handler.Seen.Count;
    var xiph = await lookup.FindByNameAsync("Xiph only radio", CancellationToken.None);
    Require(xiph.Stations is [{ Name: "Xiph only radio", IsTrack: false }] &&
        xiph.Stations[0].FoundOn.AbsoluteUri == "https://dir.xiph.org/" &&
        handler.Seen.Skip(beforeXiph).SequenceEqual([xiphMount]),
        "Verify safe matching streams from the public Icecast catalogue even when no primary directory matches.");
    int beforeWarmXiph = handler.Seen.Count;
    var warmXiph = await lookup.FindByNameAsync("xiph only radio", CancellationToken.None);
    Require(warmXiph.Stations.Count == 1 && handler.Seen.Skip(beforeWarmXiph).SequenceEqual([xiphMount]),
        "Reuse the public Icecast catalogue cache and keep station queries local.");
    const string podcastSearch = "https://api.podcastindex.org/search?term=Stroonge%20Cast&limit=12";
    const string namedPodcastFeed = "https://podcast.example/stroongecast/feed.xml";
    handler.Text(podcastSearch, """
        {"resultCount":3,"results":[
          {"collectionName":"StroongeCast Trailer Show","kind":"podcast","feedUrl":"https://podcast.example/unrelated.xml"},
          {"collectionName":"StroongeCast","kind":"podcast","feedUrl":"http://127.0.0.1/private.xml"},
          {"collectionName":"STROONGECAST","kind":"podcast","feedUrl":"https://podcast.example/stroongecast/feed.xml"}
        ]}
        """, "application/json");
    handler.Text(namedPodcastFeed, """
        <rss version="2.0"><channel><title>StroongeCast</title>
          <item><title>Episode 2</title><enclosure url="second.mp3" type="audio/mpeg" length="220"/></item>
          <item><title>Episode 1</title><enclosure url="first.mp3" type="audio/mpeg" length="110"/></item>
        </channel></rss>
        """, "application/rss+xml");
    var names = new SearchSequence(fixtureClient, directoryCache.FullName);
    int beforePodcast = handler.Seen.Count;
    var namedPodcast = await names.FindStationAsync("Stroonge Cast", CancellationToken.None, preferHttpsPlayback: true, includePodcasts: true);
    Require(namedPodcast.Method == SearchMethod.Podcast && namedPodcast.Result is { EntryWasFileIndex: true, PreferListedOrder: true, Requests: 2 } &&
        namedPodcast.Result.Stations is [{ Name: "Episode 2", IsTrack: true }, { Name: "Episode 1", IsTrack: true }] &&
        namedPodcast.Result.Stations.All(episode => episode.FoundOn.AbsoluteUri == namedPodcastFeed) &&
        handler.Seen.Skip(beforePodcast).SequenceEqual([podcastSearch, namedPodcastFeed]),
        "When radio has no match, list episodes from the exact podcast title's public feed in feed order.");

    const string talesSearch = "https://api.podcastindex.org/search?term=Cautionary%20Tales&limit=12";
    const string talesMainFeed = "https://podcast.example/harford.xml";
    handler.Text(talesSearch, """
        {"results":[
          {"collectionName":"Cautionary Tales with Tim Harford","artistName":"Pushkin Industries","kind":"podcast","feedUrl":"https://podcast.example/harford.xml"},
          {"collectionName":"Cautionary Tales with Tim Harford","artistName":"Duplicate","kind":"podcast","feedUrl":"https://podcast.example/harford.xml"},
          {"collectionName":"Cautionary Talesmanship","kind":"podcast","feedUrl":"https://podcast.example/irrelevant.xml"},
          {"collectionName":"Cautionary Tales with Private Media","kind":"podcast","feedUrl":"https://127.0.0.1/private.xml"},
          {"collectionName":"Cautionary Tales","artistName":"Another publisher","kind":"podcast","feedUrl":"https://podcast.example/tales.xml"}
        ]}
        """, "application/json");
    handler.Text(talesMainFeed, """
        <rss version="2.0" xmlns:itunes="http://www.itunes.com/dtds/podcast-1.0.dtd">
        <channel><title>Cautionary Tales with Tim Harford</title>
          <item><title>Public episode</title><pubDate>Wed, 25 Nov 2026 15:30:00 GMT</pubDate>
            <itunes:duration>1:03:04</itunes:duration>
            <description><![CDATA[<p>Notes &amp; links</p><p>Second paragraph.</p><script>ignore()</script>]]></description>
            <enclosure url="public.mp3" type="audio/mpeg" length="200"/></item>
        </channel></rss>
        """, "application/rss+xml");
    int beforeTales = handler.Seen.Count;
    var picker = await names.FindStationAsync("Cautionary Tales", CancellationToken.None,
        includePodcasts: true, listPodcastShows: true);
    Require(picker.Method == SearchMethod.Podcast && picker.Result.Stations.Count == 0 &&
        picker.Result.PodcastShows is [{ Title: "Cautionary Tales with Tim Harford", Publisher: "Pushkin Industries" },
            { Title: "Cautionary Tales", Publisher: "Another publisher" }] &&
        handler.Seen.Skip(beforeTales).SequenceEqual([talesSearch]),
        "The picker keeps plausible title matches and publishers without contacting any feeds before a choice.");
    var chosenEpisodes = await names.FindPodcastEpisodesAsync(picker.Result.PodcastShows[0].Feed, CancellationToken.None);
    Require(chosenEpisodes is { EntryWasFileIndex: true, PreferListedOrder: true } &&
        chosenEpisodes.Stations is [{ Name: "Public episode", IsTrack: true, IsPodcastEpisode: true,
            PodcastComment: "Notes & links\nSecond paragraph.", DateModified: null, EpisodeDurationSeconds: 3784,
            EpisodeDurationLabel: "1:03:04" } episode] &&
        episode.DatePublished == new DateTimeOffset(2026, 11, 25, 15, 30, 0, TimeSpan.Zero) &&
        (episode with { EpisodeDurationSeconds = 25 * 3600 }).EpisodeDurationLabel == "25:00:00" &&
        handler.Seen.Skip(beforeTales).SequenceEqual([talesSearch, talesMainFeed]),
        "Choosing a show reads only its public feed and exposes its episodes as tracks.");

    const string partialPodcastSearch = "https://api.podcastindex.org/search?term=world%20history&limit=12";
    handler.Text(partialPodcastSearch, """
        {"results":[
          {"collectionName":"Empire: WORLD HISTORY","artistName":"Goalhanger","kind":"podcast","feedUrl":"https://podcast.example/empire.xml"},
          {"collectionName":"Otherworld History","kind":"podcast","feedUrl":"https://podcast.example/otherworld.xml"},
          {"collectionName":"World History Archive","kind":"podcast","feedUrl":"https://podcast.example/archive.xml"},
          {"collectionName":"The History of the World","kind":"podcast","feedUrl":"https://podcast.example/reordered.xml"},
          {"collectionName":"The World Historyish Show","kind":"podcast","feedUrl":"https://podcast.example/historyish.xml"},
          {"collectionName":"Tales of World—History Today","kind":"podcast","feedUrl":"https://podcast.example/today.xml"}
        ]}
        """, "application/json");
    int beforePartialPodcast = handler.Seen.Count;
    var partialPodcast = await names.FindStationAsync("world history", CancellationToken.None,
        preferHttpsPlayback: true, includePodcasts: true, listPodcastShows: true);
    Require(partialPodcast.Method == SearchMethod.Podcast &&
        partialPodcast.Result.PodcastShows is [{ Title: "World History Archive" },
            { Title: "Empire: WORLD HISTORY", Publisher: "Goalhanger" }, { Title: "Tales of World—History Today" }] &&
        handler.Seen.Skip(beforePartialPodcast).SequenceEqual([partialPodcastSearch]),
        "Match whole podcast title phrases anywhere, ordering title prefixes ahead of interior matches.");

    const string shortCrime = "https://api.podcastindex.org/search?term=True%20Crim&limit=12";
    const string appleShortCrime = "https://itunes.apple.com/search?term=True%20Crim&entity=podcast&limit=12";
    handler.Text(shortCrime, """{"results":[]}""", "application/json");
    handler.Text(appleShortCrime, """
        {"results":[
          {"collectionName":"True Crime Garage","kind":"podcast","feedUrl":"https://podcast.example/garage.xml"},
          {"collectionName":"Casefile True Crime","kind":"podcast","feedUrl":"https://podcast.example/casefile.xml"},
          {"collectionName":"True Criminal Justice Reform","kind":"podcast","feedUrl":"https://podcast.example/unrelated-title.xml"},
          {"collectionName":"True Crime Private","kind":"podcast","feedUrl":"https://127.0.0.1/feed.xml"}
        ]}
        """, "application/json");
    int beforeShortCrime = handler.Seen.Count;
    var shortCrimeResult = await names.FindStationAsync("True Crim", CancellationToken.None,
        preferHttpsPlayback: true, includePodcasts: true, listPodcastShows: true);
    Require(shortCrimeResult.Result.PodcastShows is [{ Title: "True Crime Garage" }, { Title: "Casefile True Crime" }] &&
        handler.Seen.Skip(beforeShortCrime).SequenceEqual([shortCrime, appleShortCrime]),
        "A four-letter partial word can find public podcast feeds through the fallback directory.");

    const string misspelling = "https://api.podcastindex.org/search?term=True%20Criem&limit=12";
    const string appleMisspelling = "https://itunes.apple.com/search?term=True%20Criem&entity=podcast&limit=12";
    handler.Text(misspelling, """{"results":[]}""", "application/json");
    handler.Text(appleMisspelling, """
        {"results":[
          {"collectionName":"True Crime Garage","kind":"podcast","feedUrl":"https://podcast.example/garage.xml"},
          {"collectionName":"Casefile True Crime","kind":"podcast","feedUrl":"https://podcast.example/casefile.xml"},
          {"collectionName":"Drew Crime","kind":"podcast","feedUrl":"https://podcast.example/two-errors.xml"}
        ]}
        """, "application/json");
    var spellingResult = await names.FindStationAsync("True Criem", CancellationToken.None,
        preferHttpsPlayback: true, includePodcasts: true, listPodcastShows: true);
    Require(spellingResult.Result.PodcastShows is [{ Title: "True Crime Garage" }, { Title: "Casefile True Crime" }],
        "Allow one adjacent transposition in a podcast phrase and keep unrelated titles out.");

    int beforeRadioOnly = handler.Seen.Count;
    var radioOnly = await names.FindStationAsync("Stroonge Cast", CancellationToken.None);
    Require(radioOnly.Method == SearchMethod.Directory && radioOnly.Result.Stations.Count == 0 &&
        handler.Seen.Count == beforeRadioOnly, "The dedicated radio lookup never sends a name to Podcast Index.");
    var radioFirst = await names.FindStationAsync("Xiph only radio", CancellationToken.None, includePodcasts: true);
    Require(radioFirst.Method == SearchMethod.Directory && radioFirst.Result.Stations is [{ Name: "Xiph only radio" }] &&
        handler.Seen.Skip(beforeRadioOnly).SequenceEqual([xiphMount]), "A verified radio match wins without an online podcast query.");
    using var lookupDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    var podcastStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var radioWithFailedFallback = await SearchSequence.RunNamedSourcesAsync(async (_, token) =>
    {
        await podcastStarted.Task.WaitAsync(token);
        return radioFirst.Result;
    }, async token =>
    {
        podcastStarted.SetResult();
        try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
        catch (OperationCanceledException) { throw new IOException("The podcast connection ended as it was cancelled."); }
        return new([], 0, 0, false);
    }, httpsOnly: false, verified: null, lookupDeadline.Token);
    Require(radioWithFailedFallback.Method == SearchMethod.Directory && radioWithFailedFallback.Result.Stations.Count == 1,
        "A connection error from the cancelled podcast lookup cannot discard a verified radio result.");

    handler.Redirect(namedPodcastFeed, "http://podcast.example/stroongecast/feed.xml");
    int beforeInsecurePodcast = handler.Seen.Count;
    var insecurePodcast = await names.FindStationAsync("Stroonge Cast", CancellationToken.None,
        preferHttpsPlayback: true, includePodcasts: true);
    Require(insecurePodcast.Result.Stations.Count == 0 && insecurePodcast.Result.Unreachable == 1 &&
        handler.Seen.Skip(beforeInsecurePodcast).SequenceEqual([podcastSearch, namedPodcastFeed]),
        "A mobile podcast search never follows an insecure feed redirect.");

    handler.Redirect(podcastSearch, "https://unrelated.example/collect");
    int beforeIndexRedirect = handler.Seen.Count;
    var redirectedIndex = await names.FindStationAsync("Stroonge Cast", CancellationToken.None, includePodcasts: true);
    Require(redirectedIndex.Result.Stations.Count == 0 && redirectedIndex.Result.Unreachable == 1 &&
        redirectedIndex.Result.ListingNotice == "Podcast Index lookup could not finish." &&
        handler.Seen.Skip(beforeIndexRedirect).SequenceEqual([podcastSearch]),
        "Do not forward a search term to an unexpected provider or treat a failed index response as a result.");
    Require(SearchSequence.CanSearchStation("Wait Wait... Don’t Tell Me!") &&
        !SearchSequence.CanSearchStation("https://127.0.0.1/path"),
        "Recognize a podcast title with ordinary punctuation without turning a private address into a name search.");

    var xiphCache = Path.Combine(directoryCache.FullName, "xiph-v2.json.gz");
    const string soma = "https://ice1.somafm.com/spacestation-128-mp3";
    handler.Audio(soma, mp3);
    int beforeOpenStations = handler.Seen.Count;
    var curated = await lookup.FindByNameAsync("Space Station Soma", CancellationToken.None);
    Require(curated.Stations is [{ Name: "Space Station Soma" }] &&
        curated.Stations[0].FoundOn.AbsoluteUri == "https://github.com/niftyopen/OpenStations" &&
        handler.Seen.Skip(beforeOpenStations).SequenceEqual([soma]),
        "OpenStations is searched locally and still requires a verified stream.");
    var publicRef = FavouritePlaylist.Parse("https://edge.iono.fm/xice/362_medium.aac?ref=https%3A%2F%2Fwww.pretoriafm.co.za%2F"u8);
    Require(publicRef.Stations.Length == 1 &&
        FavouritePlaylist.Parse("https://edge.iono.fm/live?ref=https%3A%2F%2Fexample.org%2F%3Ftoken%3Dsecret"u8).Stations.Length == 0 &&
        FavouritePlaylist.Parse("https://edge.iono.fm/live?ref=https%3A%2F%2Flocalhost%2F"u8).Stations.Length == 0 &&
        FavouritePlaylist.Parse("https://edge.iono.fm/live?ref=token"u8).Stations.Length == 0,
        "A public site origin can identify a radio stream, but ref must not become an arbitrary token field.");
    var previousXiph = File.ReadAllBytes(xiphCache);
    File.SetLastWriteTimeUtc(xiphCache, DateTime.UtcNow.AddDays(-2));
    handler.Text(xiphExport, "<directory></directory>", "application/xml");
    var emptyRefresh = await lookup.FindByNameAsync("Xiph only radio", CancellationToken.None);
    Require(emptyRefresh.Stations is [{ Name: "Xiph only radio" }] &&
        File.ReadAllBytes(xiphCache).SequenceEqual(previousXiph),
        "An empty directory refresh must not erase working stations from the last complete catalogue.");
    var stationCache = Path.Combine(directoryCache.FullName, "radio-browser-v1.json.gz");
    File.SetLastWriteTimeUtc(stationCache, DateTime.UtcNow.AddDays(-2));
    handler.Fail(directoryApi, HttpStatusCode.ServiceUnavailable);
    handler.Fail(new UriBuilder(directoryApi) { Host = "de2.api.radio-browser.info" }.Uri.AbsoluteUri, HttpStatusCode.BadGateway);
    int beforeOutage = handler.Seen.Count;
    var outage = await lookup.FindByNameAsync("Named local news", CancellationToken.None);
    Require(outage.Stations is [{ Name: "Named local news" }] &&
        handler.Seen.Skip(beforeOutage).Contains("https://radio.example/main-mount") &&
        File.GetLastWriteTimeUtc(stationCache) < DateTime.UtcNow.AddDays(-1),
        "Recheck a previously listed stream during a directory outage without marking the old catalogue fresh.");
    File.SetLastWriteTimeUtc(stationCache, DateTime.UtcNow.AddDays(-60));
    var tooOld = await lookup.FindByNameAsync("Named local news", CancellationToken.None);
    Require(tooOld.Stations.Count == 0, "An obsolete directory must not be reused indefinitely.");
    File.SetLastWriteTimeUtc(stationCache, DateTime.UtcNow);

    File.SetLastWriteTimeUtc(xiphCache, DateTime.UtcNow.AddDays(-2));
    handler.Text(xiphExport, """
        <!DOCTYPE directory SYSTEM "https://dir.xiph.org/never-fetch.dtd"><directory/>
        """, "application/xml");
    int beforeInvalidXiph = handler.Seen.Count;
    var invalidXiph = await lookup.FindByNameAsync("Xiph only radio", CancellationToken.None);
    Require(invalidXiph.Stations is [{ Name: "Xiph only radio" }] &&
        handler.Seen.Skip(beforeInvalidXiph).SequenceEqual([xiphExport, xiphMount]) &&
        File.ReadAllBytes(xiphCache).SequenceEqual(previousXiph),
        "Reject external XML declarations, preserve the last valid catalogue and verify only its cached match.");

    // Files from the released version may predate the new writer-side validation.
    handler.Text(directoryApi, """
        [{"homepage":"https://news.example/","name":"Matched before timeout","url":"https://radio.example/other-live"},
         {"homepage":"https://news.example/","name":"Matched before timeout","url":"http://127.0.0.1/private"},
        """ + new string(' ', 50000), "application/json");
    File.SetLastWriteTimeUtc(stationCache, DateTime.UtcNow.AddDays(-60));
    var beforeCutoff = File.ReadAllBytes(stationCache);
    var interrupted = await lookup.FindByNameAsync("Matched before timeout", CancellationToken.None);
    Require(interrupted.Stations is [{ Name: "Matched before timeout" }] &&
        File.ReadAllBytes(stationCache).SequenceEqual(beforeCutoff),
        "A truncated catalogue can still verify complete public matches without replacing the saved catalogue.");

    var oldCachePath = Path.Combine(directoryCache.FullName, "radio-browser-v1.json.gz");
    using (var file = File.Create(oldCachePath))
    using (var zip = new GZipStream(file, CompressionMode.Compress))
    using (var writer = new StreamWriter(zip))
        writer.Write("""
            [
              {"homepage":"https://www.di.fm/trance","name":"Old subscriber entry","url":"https://prem1.di.fm/trance?fixture"},
              {"homepage":"https://www.di.fm/trance","name":"Wrong broadcaster","url":"https://somewhere.example/live"},
              {"homepage":"https://www.di.fm/trance","name":"Old alternate","url":"https://listen.di.fm/public3/trance.pls","url_resolved":"https://prem2.di.fm/trance?fixture"}
            ]
            """);
    int beforeOldCache = handler.Seen.Count;
    var fromOldCache = await lookup.FindAsync(new Uri("https://www.di.fm/trance"), CancellationToken.None);
    Require(fromOldCache.Stations.Count == 0 &&
        handler.Seen.Skip(beforeOldCache).SequenceEqual(["https://listen.di.fm/public3/trance.pls"]),
        "Existing caches cannot reintroduce member feeds or mismatched station identities.");
}
finally { directoryCache.Delete(recursive: true); }

const string insecureMount = "http://radio.example/secure-mount";
const string secureMount = "https://radio.example/secure-mount";
const string insecureOnlyMount = "http://radio.example/without-tls";
handler.Audio(insecureMount, mp3, name: "HTTPS fixture");
handler.Audio(secureMount, mp3, name: "HTTPS fixture");
handler.Audio(insecureOnlyMount, mp3, name: "HTTP fixture");
handler.Redirect("https://radio.example/without-tls", insecureOnlyMount);
var publicDirectory = new Uri("https://directory.example");
Link[] schemes = [new(new Uri(insecureMount), publicDirectory, LinkKind.Audio),
    new(new Uri(insecureOnlyMount), publicDirectory, LinkKind.Audio)];
var schemeDiscovery = new Discovery(fixtureClient);
var desktopSchemes = await schemeDiscovery.VerifyListedAsync(publicDirectory, schemes, CancellationToken.None);
var mobileSchemes = await schemeDiscovery.VerifyListedAsync(publicDirectory, schemes, CancellationToken.None, preferHttpsPlayback: true);
Require(desktopSchemes.Stations.All(row => row.Url.Scheme == "http") &&
    mobileSchemes.Stations.Select(row => row.Url.AbsoluteUri).SequenceEqual([secureMount, insecureOnlyMount]) &&
    mobileSchemes.Requests == desktopSchemes.Requests + 2,
    "Mobile station lookup verifies a public TLS counterpart and keeps HTTP-only results identifiable without accepting a downgrade.");

handler.Fail(directoryApi, HttpStatusCode.BadGateway);
var directoryMirror = new UriBuilder(directoryApi) { Host = "de2.api.radio-browser.info" }.Uri.AbsoluteUri;
var discoveredMirror = new UriBuilder(directoryApi) { Host = "test1.api.radio-browser.info" }.Uri.AbsoluteUri;
handler.Fail(discoveredMirror, HttpStatusCode.TooManyRequests);
handler.Text(directoryMirror,
    """[{"homepage":"https://www.directory-fixture.example/news","name":"Mirror station","url":"https://radio.example/main-mount"}]""",
    "application/json");
var mirrorCache = Directory.CreateTempSubdirectory("streamsift-directory-test-");
try
{
    var lookup = new DirectoryDiscovery(fixtureClient, mirrorCache.FullName)
    {
        FindMirrors = _ => Task.FromResult<IReadOnlyList<string?>>(["TEST1.api.radio-browser.info.", "test1.api.radio-browser.info",
            "de2.api.radio-browser.info", "hostile.example", "a.b.api.radio-browser.info", "-invalid.api.radio-browser.info"])
    };
    var beforeMirror = handler.Seen.Count;
    var viaMirror = await lookup.FindAsync(new Uri(directoryHome), CancellationToken.None);
    Require(viaMirror.Stations is [{ Name: "Mirror station" }] &&
        handler.Seen.Skip(beforeMirror).Take(3).SequenceEqual([discoveredMirror, directoryApi, directoryMirror]),
        "Try an approved discovered mirror once, then ordered fallbacks if it is rate-limited.");
}
finally { mirrorCache.Delete(recursive: true); }

const string srPage = "https://www.sverigesradio.se/kanaler";
const string srCatalogue = "https://api.sr.se/api/v2/channels?format=json&pagination=false";
const string srP1 = "https://www.sverigesradio.se/topsy/direkt/srapi/132.mp3";
const string srP4 = "https://www.sverigesradio.se/topsy/direkt/srapi/221.mp3";
handler.Fail(srPage, HttpStatusCode.Forbidden);
handler.Text(srCatalogue, """
    {"channels":[
        {"name":"P1","channeltype":"Rikskanal","liveaudio":{"url":"https://www.sverigesradio.se/topsy/direkt/srapi/132.mp3"}},
        {"name":"P4 \u00d6rebro","channeltype":"Lokal kanal","liveaudio":{"url":"https://www.sverigesradio.se/topsy/direkt/srapi/221.mp3"}},
        {"name":"SR Extra01","channeltype":"Extrakanaler","liveaudio":{"url":"https://www.sverigesradio.se/topsy/direkt/srapi/2383.mp3"}},
        {"name":"Offline","liveaudio":null},
        {"name":"Unrelated","liveaudio":{"url":"https://www.sverigesradio.se.unrelated.example/track.mp3"}},
        {"name":"Private","liveaudio":{"url":"http://127.0.0.1/track.mp3"}}
    ]}
    """, "application/json");
handler.Redirect(srP1, "https://live1.sr.se/p1-mp3-96");
handler.Audio("https://live1.sr.se/p1-mp3-96", mp3, br: "96");
handler.Audio(srP4, mp3, br: "96");
var beforeSweden = handler.Seen.Count;
var sweden = await engine.FindAsync(new Uri(srPage), CancellationToken.None);
Require(sweden.Stations.Select(s => s.Name).SequenceEqual(new[] { "P1", "P4 \u00d6rebro" }),
    "Sveriges Radio directory should find named stations even when the website is unavailable.");
Require(handler.Seen.Skip(beforeSweden).SequenceEqual(new[] { srCatalogue, srP1, "https://live1.sr.se/p1-mp3-96", srP4 }),
    "Sveriges Radio directory requested an off-air slot, unrelated address or unnecessary web page.");
handler.Text(srCatalogue, """{"channels":[null],"invalid": """, "application/json");
handler.Text(srPage, """<audio src="https://live1.sr.se/p1-mp3-96"></audio>""");
var beforeBrokenDirectory = handler.Seen.Count;
var brokenDirectory = await engine.FindAsync(new Uri(srPage), CancellationToken.None);
Require(brokenDirectory.Stations is [{ Format: "MP3" }] &&
    handler.Seen.Skip(beforeBrokenDirectory).SequenceEqual(new[] { srCatalogue, srPage, "https://live1.sr.se/p1-mp3-96" }),
    "A malformed official directory should fall back to the original web page.");

handler.Text("https://radio.example/mirrors", """
    #EXTM3U
    http://ice1.somafm.com/test
    https://ice2.somafm.com/test
    https://ice3.somafm.com/test
    """, "audio/x-mpegurl");
handler.Audio("http://ice1.somafm.com/test", mp3);
handler.Audio("https://ice2.somafm.com/test", mp3);
var mirrors = await engine.FindAsync(new Uri("https://radio.example/mirrors"), CancellationToken.None);
Require(mirrors.Stations is [{ Url.Scheme: "https" }] && mirrors.Requests == 3, "SomaFM mirror coalescing and HTTPS preference.");

const int mountCount = 41;
handler.Text("https://icecast.example/", """
    <a href="guide.html">Programme guide</a>
    """ + string.Concat(Enumerable.Range(1, mountCount).Select(i => $"""
    <div class="roundbox"><div class="mounthead"><h3 class="mount">Mount Point /radio{i}</h3>
    <a href="/radio{i}.m3u">M3U</a><a href="/radio{i}.xspf">XSPF</a></div>
    <table><tr><td>Stream Name:</td><td>Unspecified name</td></tr></table></div>
    """)));
handler.Text("https://icecast.example/guide.html", """
    <a href="/stations.m3u">Open streams in media player (M3U)</a>
    <a data-mount="radio1" data-channel="Radio One" data-stream-url="/browser-stream/radio1" href="/browser-stream/radio1">Radio One</a>
    """);
handler.Text("https://icecast.example/stations.m3u", "#EXTM3U\n#EXTINF:-1,Radio One\n/radio1\n#EXTINF:-1,Radio Two\n/radio2\n", "audio/x-mpegurl");
for (int i = 1; i <= mountCount; i++)
    handler.Audio($"https://icecast.example/radio{i}", i == 2 ? "OggS    FLAC test"u8.ToArray() : mp3,
        name: "Generic fallback", type: i == 2 ? "application/ogg" : "audio/mpeg");
var directory = await engine.FindAsync(new Uri("https://icecast.example/"), CancellationToken.None);
Require(directory.Stations.Count == mountCount && !directory.LimitReached && directory.Requests == mountCount + 3,
    $"Icecast directory: {directory.Stations.Count} mounts over {directory.Requests} requests.");
Require(directory.Stations.Any(x => x.Url.AbsolutePath == "/radio1" && x.Name == "Radio One"), "Curated name over fallback metadata.");
Require(directory.Stations.Any(x => x.Name == "Radio Two" && x.Format == "Ogg FLAC"), "Ogg application MIME.");
Require(directory.Stations.Any(x => x.Url.AbsolutePath == "/radio3" && x.Name == "radio3"), "Unknown Icecast mount gets a distinct name.");
Require(!handler.Seen.Any(x => x.StartsWith("https://icecast.example/radio") && (x.EndsWith(".m3u") || x.EndsWith(".xspf"))) &&
    !handler.Seen.Any(x => x.Contains("/browser-stream/")), "Duplicated playlist wrappers or browser transcodes were fetched.");

var guide = await engine.FindAsync(new Uri("https://icecast.example/guide.html"), CancellationToken.None);
Require(guide.Stations.Count == 2 && !handler.Seen.Any(x => x.Contains("/browser-stream/")), "Opening the guide directly uses the published media-player playlist.");

handler.Text("https://proxy.example/", """
    <div class="roundbox"><div class="mounthead"><h3 class="mount">Mount Point /radio</h3>
    <a href="/radio.m3u">M3U</a><a href="/radio.xspf">XSPF</a></div>
    <table><tr><td>Stream Name:</td><td>Example Radio</td></tr></table></div>
    """);
handler.Text("https://proxy.example/radio.m3u", "http://relay.example:8000/radio\n", "audio/x-mpegurl");
handler.Audio("http://relay.example:8000/radio", mp3, "Unspecified name");
var proxy = await engine.FindAsync(new Uri("https://proxy.example/"), CancellationToken.None);
Require(proxy.Stations is [{ Name: "Example Radio", Url.Port: 8000 }] && proxy.Requests == 4,
    "Directory with unproxied mount falls back to one advertised playlist.");

const string customRoot = "https://stations.example/";
const int customCount = 288;
string Card(string path, string? title = null, string? direct = null, string? playlist = null) => $"""
    <div class="stream-container">
        <div><div class="stream-name">Mount Point {path}</div><a href="{playlist ?? path + ".m3u"}">M3U</a></div>
        <table class="stream"><tr><td>Stream Title:</td><td>{title ?? $"Named {path}"}</td></tr>
        <tr><td>Content Type:</td><td>audio/mpeg</td></tr>
        <tr><td>Stream URL:</td><td><a href="{direct ?? path}">Direct</a></td></tr></table>
    </div>
    """;
handler.Text(customRoot, string.Concat(Enumerable.Range(1, customCount).Select(i => Card($"/channel{i}"))) +
    Card("//not-the-listing.example/foreign") + Card("/admin/stats"));
for (int i = 1; i <= customCount; i++)
    handler.Audio(customRoot + $"channel{i}", mp3, name: "Generic metadata");
handler.Audio(customRoot + "channel29", mp3, finite: true);
int beforeCustom = handler.Seen.Count;
var custom = await engine.FindAsync(new Uri(customRoot), CancellationToken.None);
Require(custom.Stations.Count == customCount - 1 && custom.Requests == customCount + 1 && !custom.LimitReached &&
    custom.Stations.Any(station => station.Name == "Named /channel288") &&
    handler.Seen.Skip(beforeCustom).All(url => !url.EndsWith(".m3u") && !url.Contains("/admin") && url.StartsWith(customRoot)),
    "Recognize a large custom server listing, reject non-live entries, and skip wrappers and unrelated addresses.");
const string namesRoot = "https://named-listing.example/";
handler.Text(namesRoot, Card("/CapitalCymru", "Capital North Wales") + Card("/CapitalLondon", "Capital London") +
    Card("/CapitalNewcastle", "Capital North East"));
foreach (var mount in new[] { "CapitalCymru", "CapitalLondon", "CapitalNewcastle" })
    handler.Audio(namesRoot + mount, mp3, name: mount);
var namedListing = await engine.FindAsync(new Uri(namesRoot), CancellationToken.None);
Require(namedListing.Stations.Select(s => s.Name).SequenceEqual(["Capital London", "Capital North East", "Capital North Wales"]),
    "Server listing results sort by displayed station name, not mount order.");

var buttonListingPage = new Uri("https://radio-buttons.example/stations");
var buttonListing = Extraction.Read("""
    <title>Area stations</title>
    <button data-stream="https://audio.example/north.m3u" data-label="North Radio">Play</button>
    <button data-stream-url="https://audio.example/south" data-label="South &amp; Coast">Play</button>
    """, "text/html", buttonListingPage, new Link(buttonListingPage, buttonListingPage, LinkKind.Player),
    buttonListingPage, CancellationToken.None);
Require(buttonListing.Links.Single(link => link.Url.AbsolutePath == "/north.m3u") is
        { Kind: LinkKind.Playlist, Name: "North Radio" } &&
    buttonListing.Links.Single(link => link.Url.AbsolutePath == "/south") is
        { Kind: LinkKind.Audio, Name: "South & Coast" },
    "Keep the station names published on individual radio play buttons.");

const string globalTls = "https://media-ssl.musicradio.com/";
const string globalAdvertised = "https://media-ice.musicradio.com";
string GlobalCard(string path, string? title = null) =>
    Card(path, title, globalAdvertised + path, globalAdvertised + path + ".m3u");
var globalPaths = Enumerable.Range(1, 27).Select(i => $"/channel{i}").Append("/SmoothChillMP3").ToArray();
handler.Text(globalTls, string.Concat(globalPaths.Select(p => GlobalCard(p, p == "/SmoothChillMP3" ? "Smooth Chill" : null))) +
    Card("/wrong", direct: globalAdvertised + "/not-the-mount", playlist: globalAdvertised + "/wrong.m3u") +
    Card("/wrongport", direct: globalAdvertised + ":8443/wrongport", playlist: globalAdvertised + "/wrongport.m3u") +
    Card("/wrongplaylist", direct: globalAdvertised + "/wrongplaylist", playlist: "https://third-party.example/wrongplaylist.m3u"));
foreach (var mount in globalPaths)
    handler.Audio(globalTls + mount[1..], mp3);
int beforeGlobalAlias = handler.Seen.Count;
var globalListing = await engine.FindAsync(new Uri(globalTls), CancellationToken.None);
Require(globalListing.Stations.Count == globalPaths.Length && !globalListing.LimitReached &&
    globalListing.Stations.Any(s => s.Name == "Smooth Chill" && s.Url.AbsoluteUri == globalTls + "SmoothChillMP3") &&
    handler.Seen.Skip(beforeGlobalAlias).Order().SequenceEqual(globalPaths.Select(p => globalTls + p[1..]).Append(globalTls).Order()),
    "Global's HTTPS alias accepts the canonical listing links, but probes only exact mounts on the requested host.");

const string otherServer = "https://other-listing.example/";
var otherAddress = new Uri(otherServer);
var otherListing = Extraction.Read(GlobalCard("/SmoothChillMP3"), "text/html", otherAddress,
    new Link(otherAddress, otherAddress, LinkKind.Player), otherAddress, CancellationToken.None);
Require(otherListing.Server == null,
    "Global's advertised host does not relax server listing validation on unrelated websites.");

handler.Fail(customRoot + "channel1", HttpStatusCode.TooManyRequests);
var rateLimited = await engine.FindAsync(new Uri(customRoot), CancellationToken.None);
Require(rateLimited is { Requests: 5, LimitReached: true } && rateLimited.Stations.Count == 3,
    "A rate-limited server stops after the current batch and reports a partial search.");

const string jsonIce = "https://status-fixture.example:9443/";
handler.Fail(jsonIce, HttpStatusCode.NotFound, "Icecast 2.4.4");
handler.Text(jsonIce + "status-json.xsl", """
    {"icestats":{"source":[
      {"listenurl":"http://localhost:9001/farm.ogg","server_name":"Farm","title":"Current song","server_type":"application/ogg","listeners":0},
      {"listenurl":"http://status-fixture.example:9001/radio","server_name":"Local Radio","server_type":"audio/mpeg","bitrate":"128","listeners":"12"},
      {"listenurl":"https://unrelated.example/protected?key=hidden","server_type":"audio/mpeg"},
      {"listenurl":"http://localhost:9001/admin/stats","server_type":"audio/mpeg"},
      {"listenurl":"http://localhost:9001/video","server_type":"video/webm"}
    ]}}
    """, "application/json");
handler.Audio(jsonIce + "farm.ogg", "OggS    vorbis"u8.ToArray(), type: "application/ogg");
handler.Audio(jsonIce + "radio", mp3);
int beforeJsonIce = handler.Seen.Count;
var iceJson = await engine.FindAsync(new Uri(jsonIce), CancellationToken.None);
Require(iceJson.Stations is [{ Name: "Farm", Format: "Ogg Vorbis", Listeners: 0 }, { Name: "Local Radio", Bitrate: 128, Listeners: 12 }] &&
    handler.Seen.Skip(beforeJsonIce).SequenceEqual([jsonIce, jsonIce + "status-json.xsl", jsonIce + "farm.ogg", jsonIce + "radio"]),
    "Recognize Icecast even if its status homepage is missing, and use the public origin instead of a published backend.");
var singleStream = await engine.FindAsync(new Uri(jsonIce + "radio"), CancellationToken.None);
Require(singleStream is { Requests: 1 } && singleStream.Stations is [{ Listeners: null }],
    "An exact mount never enumerates its server's other streams.");

const string barePort = "port-fixture.example:8000";
const string plainPort = "http://port-fixture.example:8000/";
const string securePort = "https://port-fixture.example:8000/";
handler.NetworkFailure(securePort);
handler.Text(plainPort, """
    <title>Icecast Streaming Media Server</title>
    <div class="roundcont"><div class="newscontent">
      <div class="streamheader"><h3>Mount Point /jamulus: Unspecified name</h3><a href="/jamulus.m3u">Listen</a></div>
      <table><tr><td>Stream Title:</td><td>Unspecified name</td></tr>
      <tr><td>Content Type:</td><td>audio/mpeg</td></tr>
      <tr><td>Current Listeners:</td><td>4</td></tr><tr><td>Peak Listeners:</td><td>99</td></tr></table>
    </div></div>
    """);
handler.Audio(plainPort + "jamulus", mp3, "Jamulus fixture");
var sequence = new SearchSequence(fixtureClient);
int beforePlain = handler.Seen.Count;
var inferred = await sequence.FindAsync(barePort, SearchMethod.Passive, false, CancellationToken.None);
Require(inferred.Result.Stations is [{ Name: "Jamulus fixture", Url.Port: 8000, Listeners: 4 }] &&
    handler.Seen.Skip(beforePlain).SequenceEqual([securePort, plainPort, plainPort + "jamulus"]),
    "A bare nonstandard port can retry HTTP after TLS fails and read a legacy Icecast listing.");
int beforeExplicit = handler.Seen.Count;
var noDowngrade = await sequence.FindAsync(securePort, SearchMethod.Passive, false, CancellationToken.None);
Require(noDowngrade.Result.Stations.Count == 0 && handler.Seen.Skip(beforeExplicit).SequenceEqual([securePort]),
    "An explicitly HTTPS address must never be retried over HTTP.");
int beforeQuery = handler.Seen.Count;
handler.NetworkFailure(securePort + "?selector=fixture");
_ = await sequence.FindAsync(barePort + "?selector=fixture", SearchMethod.Passive, false, CancellationToken.None);
Require(handler.Seen.Skip(beforeQuery).SequenceEqual([securePort + "?selector=fixture"]),
    "Never send an entered query string to a lower-security scheme.");

const string shoutStatus = "https://shout-fixture.example:2530/statistics?json=1";
handler.Text(shoutStatus, """
    {"version":"2.6.1.777","streams":[
      {"streamstatus":1,"streampath":"/","servertitle":"Unique fixture","content":"audio/mpeg","bitrate":128,"currentlisteners":6,"peaklisteners":99},
      {"streamstatus":0,"streampath":"/offline","servertitle":"Off Air","content":"audio/mpeg"},
      {"streamstatus":1,"streampath":"//unrelated.example/stream","content":"audio/mpeg"}
    ]}
    """, "application/json");
handler.Audio("https://shout-fixture.example:2530/", mp3);
var shout = await engine.FindAsync(new Uri(shoutStatus), CancellationToken.None);
Require(shout.Stations is [{ Name: "Unique fixture", Bitrate: 128, Listeners: 6 }] && shout.Requests == 2,
    "SHOUTcast public status selects advertised active streams only.");

const string locusMap = "https://locusonus.org/soundmap/";
const string locusApi = "https://locusonus.org/soundmap/list/active/json/name";
handler.Text(locusApi, """
    [{"name":"Active microphone","url":"https://locus.creacast.com:9443/site.mp3","ext":"mp3"},
     {"name":"Invalid entry","url":"http://127.0.0.1/no.mp3","ext":"mp3"}]
    """, "application/json");
handler.Audio("https://locus.creacast.com:9443/site.mp3", mp3);
int beforeLocus = handler.Seen.Count;
var locus = await engine.FindAsync(new Uri(locusMap), CancellationToken.None);
Require(locus.Stations is [{ Name: "Active microphone" }] &&
    handler.Seen.Skip(beforeLocus).SequenceEqual([locusApi, "https://locus.creacast.com:9443/site.mp3"]),
    "Use the soundmap's own list, including off-site public streams, without requiring a browser.");

handler.Text("https://radio.example/large", "<title>Many links</title>" + string.Concat(Enumerable.Range(0, 150)
    .Select(i => $"<audio src='/stream{i}.mp3'></audio>")));
var bounded = await engine.FindAsync(new Uri("https://radio.example/large"), CancellationToken.None);
Require(bounded is { Requests: 36, LimitReached: true }, "Request budget.");

using var cancellation = new CancellationTokenSource();
handler.OnRequest = () => cancellation.Cancel();
try
{
    await engine.FindAsync(new Uri("https://radio.example/"), cancellation.Token);
    throw new Exception("Caller cancellation was not propagated.");
}
catch (OperationCanceledException) { checks++; }
Console.WriteLine($"{checks} functional checks passed.");

sealed class HttpTrace : EventListener
{
    protected override void OnEventSourceCreated(EventSource source)
    {
        if (source.Name == "System.Net.Http") EnableEvents(source, EventLevel.Informational);
    }

    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        if (e.EventName == "RequestStart" && e.Payload is { Count: > 3 } data)
            Console.Error.WriteLine($"{DateTime.UtcNow:HH:mm:ss} {data[0]}://{data[1]}:{data[2]}{data[3]?.ToString()?.Split('?')[0]}");
    }
}

sealed class Fixture : HttpMessageHandler
{
    private readonly Dictionary<string, Func<HttpResponseMessage>> fixtures = new(StringComparer.Ordinal);
    public List<string> Seen { get; } = [];
    public Dictionary<string, string> Forms { get; } = [];
    public Action? OnRequest { get; set; }
    private string? largeTagAudio;
    public void LargeTagAudio(string uri) => largeTagAudio = uri;
    public void Text(string uri, string text, string type = "text/html") => fixtures[uri] = () =>
        new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, type) };
    public void Audio(string uri, byte[] bytes, string? name = null, string? br = null,
        string type = "audio/mpeg", bool finite = false, string? publicPage = null, int? metaint = null) => fixtures[uri] = () =>
    {
        var r = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = finite ? new ByteArrayContent(bytes) : new StreamContent(new NetworkBody(bytes))
        };
        r.Content.Headers.ContentType = new MediaTypeHeaderValue(type);
        if (name != null) r.Headers.TryAddWithoutValidation("icy-name", name);
        if (br != null) r.Headers.TryAddWithoutValidation("icy-br", br);
        if (publicPage != null) r.Headers.TryAddWithoutValidation("icy-url", publicPage);
        if (metaint.HasValue) r.Headers.TryAddWithoutValidation("icy-metaint", metaint.Value.ToString());
        return r;
    };
    public void Redirect(string uri, string to) => fixtures[uri] = () =>
        new(HttpStatusCode.Redirect) { Headers = { Location = new Uri(to) } };
    public void Fail(string uri, HttpStatusCode status, string? server = null) => fixtures[uri] = () =>
    {
        var response = new HttpResponseMessage(status);
        if (server != null) response.Headers.TryAddWithoutValidation("Server", server);
        return response;
    };
    public void NetworkFailure(string uri) => fixtures[uri] = () =>
        throw new HttpRequestException(HttpRequestError.SecureConnectionError, "Fixture HTTPS handshake failed.");

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        OnRequest?.Invoke();
        token.ThrowIfCancellationRequested();
        var path = request.RequestUri!.AbsoluteUri;
        Seen.Add(path);
        if (request.Method == HttpMethod.Post && request.Content != null)
            Forms[path] = await request.Content.ReadAsStringAsync(token);
        var response = path == largeTagAudio ? LargeTagResponse(request) :
            fixtures.TryGetValue(path, out var create) ? create() : new(HttpStatusCode.NotFound);
        response.RequestMessage = request;
        return response;
    }

    private static HttpResponseMessage LargeTagResponse(HttpRequestMessage request)
    {
        const int offset = 1048586, size = offset + 4096;
        byte[] bytes = new byte[4096];
        var range = request.Headers.Range?.Ranges.Single();
        if (range == null)
        {
            "ID3"u8.CopyTo(bytes);
            bytes[3] = 4;
            bytes[7] = 64; // 1 MiB of tag content.
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes)
                { Headers = { ContentLength = size, ContentType = new("audio/mpeg") } } };
        }
        if (range.From != offset || range.To != size - 1) return new(HttpStatusCode.RequestedRangeNotSatisfiable);
        byte[] frame = [0xff, 0xfb, 0x90, 0x64];
        frame.CopyTo(bytes, 0);
        frame.CopyTo(bytes, 417);
        return new(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(bytes)
            { Headers = { ContentType = new("audio/mpeg"), ContentRange = new(offset, size - 1, size) } } };
    }

    private sealed class NetworkBody(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
    }
}
