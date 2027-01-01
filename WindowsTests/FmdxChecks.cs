using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using StreamSift;

internal static class FmdxChecks
{
    private sealed class TestDial : ReceiverAudioStream, ISessionReceiverTuning
    {
        public KiwiBand Band { get; } = new(0.001m, 30m);
        public decimal Frequency { get; private set; } = 0.04m;
        public KiwiMode Mode => KiwiMode.CW;
        public int? SignalDbm => null;
        public IReadOnlyList<KiwiMode> SupportedModes => [KiwiMode.CW];
        public Task TuneAsync(decimal frequency, KiwiMode mode, CancellationToken token) => Task.CompletedTask;
        private int remaining = FmdxRelay.MetadataInterval * 2 + 16;
        protected override ValueTask<int> ReadAudioAsync(Memory<byte> buffer, CancellationToken token)
        {
            if (remaining <= FmdxRelay.MetadataInterval + 16) Frequency = 0.040001m;
            int count = Math.Min(remaining, buffer.Length);
            buffer.Span[..count].Fill(42);
            remaining -= count;
            return ValueTask.FromResult(count);
        }
        public override void Dispose() { }
    }

    // .NET 6 TcpListener lacks IDisposable.
    private sealed class TestListener : TcpListener, IDisposable
    {
        internal TestListener() : base(IPAddress.Loopback, 0) { }
        void IDisposable.Dispose() => Stop();
    }

    private static void CheckFrequencyFilters(Action<bool, string> check, string folder)
    {
        FrequencyBrowser Open() => new(new KiwiBand(0.001m, 30m), [KiwiMode.AM, KiwiMode.USB],
            _ => Task.FromResult("Test"), () => { }, checkUpdates: false, settingsFolder: folder);
        static Control[] Fields(Form form) => form.Controls.OfType<TableLayoutPanel>().Single().Controls
            .OfType<FlowLayoutPanel>().SelectMany(row => row.Controls.Cast<Control>()).ToArray();
        using (var first = Open())
        {
            check(!first.ShowInTaskbar, "Frequency Directory shares the tuner's taskbar and Alt+Tab entry.");
            var controls = Fields(first);
            check(controls.Single(c => Control.IsMnemonic('f', c.Text)) is CheckBox { Text: "&Favourites only" }
                && controls.Any(c => c is ShortcutButton { ShortcutText: "Ctrl+D" }),
                "Alt+F filters favourites and Ctrl+D changes the selected frequency's favourite status.");
            var list = first.Controls.OfType<TableLayoutPanel>().Single().Controls.OfType<ListBox>().Single();
            check(list is TypeAheadListBox, "Frequencies accept multi-letter navigation.");
            var jump = (TypeAheadListBox)list;
            jump.Items.Clear();
            jump.Items.AddRange(["Bayer", "BBC World", "Broadcast"]);
            jump.SelectByTyping('b', 0);
            jump.SelectByTyping('b', 100);
            check(jump.SelectedIndex == 1, "Repeated initials jump to BBC in the directory.");
            var type = controls.OfType<ComboBox>().Single(box => box.AccessibleName == "Type");
            check(controls.Any(c => c is Label && c.Text == "&Type") &&
                controls.Any(c => c is Label && c.Text == "&Sort by") &&
                controls.Count(c => Control.IsMnemonic('t', c.Text)) == 1 && first.AcceptButton is Button { Text: "Tune" },
                "Type and Sort by labels match their names and shortcuts. Enter tunes.");
            type.SelectedItem = "Broadcast";
            controls.OfType<CheckBox>().Single(c => c.Text.StartsWith("Scheduled")).Checked = true;
        }
        using var second = Open();
        var restored = Fields(second);
        check(restored.OfType<ComboBox>().Single(box => box.AccessibleName == "Type").Text == "Broadcast"
            && restored.OfType<CheckBox>().Single(c => c.Text.StartsWith("Scheduled")).Checked,
            "Leaving and reopening Frequencies preserves Broadcast and Scheduled now.");
    }

    internal static async Task Run(Action<bool, string> check, string testDirectory)
    {
        var listing = Convert.FromBase64String("ZittSmE4Vm1OOUR5OS9JS2JaQjFpaitERkp5ZmFORGJEYnM5SzZJWDFHSVF0cUxSdUNOdWJEV2kvTkNuOXl4c0ExMG5YYWlmVENzcExPTXFtMnpsL2c9PQpTdHJlYW1TaWZ0LVJlY2VpdmVycy0xIDE3OTg4NDM5NDgKT3BlbldlYlJYCU9sZGhhbSBBbWF0ZXVyIFJhZGlvIENsdWIJT2xkaGFtCUdCCVVuaXRlZCBLaW5nZG9tCWh0dHBzOi8vc2RyLmc4Y2FwLnVrLwlBaXJiYW5kLCBQTVI0NDYsIEZNLCBIRiwgVkhGLCBVSEYJU2hhcmVkIHByb2ZpbGVzIGluY2x1ZGUgRk0gYnJvYWRjYXN0IGFuZCBhbWF0ZXVyIGJhbmRzLgkwCTAKT3BlbldlYlJYCVJBREFSQyBXZWJTRFIgTm9kZSBaZXJvCUJpbmZpZWxkCUdCCVVuaXRlZCBLaW5nZG9tCWh0dHBzOi8vc2RyLnJhZGFyYy5vcmcvCTZtLCA0bSwgMm0sIDcwY20JUmVhZGluZyBhbmQgRGlzdHJpY3QgQW1hdGV1ciBSYWRpbyBDbHViLgkwCTAK");
        var issued = DateTimeOffset.FromUnixTimeSeconds(1798843948);
        var additions = ReceiverCatalogue.VerifyDirectory(listing, issued);
        check(additions.Length == 2 && additions.All(row => row.OpenWebRx), "Read verified supplemental receivers");
        check(ReceiverCatalogue.VerifyDirectory(listing, issued.AddDays(4)).Length == 0 &&
            ReceiverCatalogue.VerifyDirectory(listing, issued.AddMinutes(-10)).Length == 0, "Reject old or future receiver lists");
        listing[^2] ^= 1;
        check(ReceiverCatalogue.VerifyDirectory(listing, issued).Length == 0, "Reject invalid directory signature");
        string Entry(string type, string url) => $"{type}\tTest\tLondon\tGB\tUnited Kingdom\t{url}\t12C\tTest ensemble\t1000\t30000000";
        var dab = ReceiverCatalogue.DirectoryRow(Entry("DAB+", "https://example.org/radio.mp3"));
        check(dab is { Provider: "DAB+" } && dab.ToStation().Format == "MP3" &&
            FmdxReceiver.FromStation(dab.ToStation()) == null && !new FmdxGuestChecks().CanTune(dab),
            "Digital services play directly without FM tuning");
        check(ReceiverCatalogue.DirectoryRow(Entry("DAB", "https://127.0.0.1/radio.mp3")) == null &&
            ReceiverCatalogue.DirectoryRow(Entry("FM-DX", "http://100.64.1.2/")) == null &&
            ReceiverCatalogue.DirectoryRow(Entry("unknown", "https://example.org/")) == null &&
            ReceiverCatalogue.DirectoryRow(Entry("KiwiSDR", "https://example.org/"))?.Kiwi != null,
            "Allow only known protocols and public addresses");
        var signedStatus = Encoding.ASCII.GetBytes("P64LA81MO1Q9pvh5EcSzMRUDt1lvGLopIEMrMK4OGw6w6FfWgi6Vgzc2Do2bQeTwS3Xy7AjwmO2O8Q7z6TBeiw==\nStreamSift-Availability-1 1798834517\nmellesdr.rqhk191saz25euus.myfritz.net:80\nnovasdr.rigiremote.ch:80\n");
        var at = DateTimeOffset.FromUnixTimeSeconds(1798834517);
        check(ReceiverCatalogue.VerifyAvailability(signedStatus, at).Count == 2, "Accept signed receiver status");
        check(ReceiverCatalogue.VerifyAvailability(signedStatus, at.AddHours(1)).Count == 0, "Ignore stale receiver status");
        signedStatus[^2] ^= 1;
        check(ReceiverCatalogue.VerifyAvailability(signedStatus, at).Count == 0, "Ignore altered receiver status");
        using (var rds = System.Text.Json.JsonDocument.Parse("""{"ps":"WSTB-FM","rt_flag":1,"rt0":"Old","rt1":"The Alternation!","txInfo":{"tx":"WSTB","city":"Streetsboro","dist":25,"azi":66,"erp":"0.68","pol":"M"}}"""))
        {
            check(FmdxTuner.RadioTitle(rds.RootElement) == "WSTB-FM — The Alternation!", "Use active RDS RadioText");
            check(FmdxTuner.Transmitter(rds.RootElement)?.Contains("25 km") == true, "Transmitter details");
        }

        Exception? uiError = null;
        var ui = new Thread(() =>
        {
            try { CheckFrequencyFilters(check, Path.Combine(testDirectory, "FrequencyFilters")); }
            catch (Exception e) { uiError = e; }
        });
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        ui.Join();
        if (uiError != null) throw uiError;
        TuningMemory.Folder = Path.Combine(testDirectory, "Tunings");
        TuningMemory.Save(0.549m, KiwiMode.AM);
        check(TuningMemory.Read(new KiwiBand(0.001m, 30m), [KiwiMode.AM]) == (0.549m, KiwiMode.AM)
            && TuningMemory.Read(new KiwiBand(0.001m, 30m), [KiwiMode.USB]) == null,
            "Web-888 carries 549 kHz AM to a Kiwi but never requests an unsupported mode.");
        TuningMemory.Folder = Path.Combine(testDirectory, "SessionChecks");
        var uk = FrequencyDirectory.ReceiverCountry("", "Chichester UK");
        var ukRelay = FrequencyDirectory.Find(1, 30, ["AM"], "3955 KBS", 0, 0, false, false, country: uk);
        check(uk == "United Kingdom" && ukRelay.Length > 0 && ukRelay.All(row => row.Country == uk) &&
            FrequencyDirectory.Find(1, 30, ["AM"], "3955 KBS", 0, 0, false, false, country: "Germany").Length == 0,
            "Country matches the relay transmitter, even when the broadcaster is abroad.");
        check(FrequencyDirectory.ReceiverCountry("Wellington, New Zealand") == "New Zealand" &&
            FrequencyDirectory.ReceiverCountry("Bonn, Germany") == "Germany" &&
            FrequencyDirectory.ReceiverCountry("Unknown") == null, "Only recognised receiver locations filter the directory.");
        var aviation = Array.IndexOf(FrequencyDirectory.Categories, "Aviation");
        var compact = FrequencyDirectory.Find(1, 30, ["USB"], "17.919", aviation, 0, false, false, compact: true).Single();
        check(compact.Label.StartsWith("Multiple listings") && compact.Details.Contains("Barrow") && compact.Details.Contains("Agana") &&
            FrequencyDirectory.Find(1, 30, ["USB"], "17.919 Barrow", aviation, 0, false, false, compact: true).Single().Label.StartsWith("Barrow"),
            "Group after filtering while retaining individual transmitter details.");
        var signals = FrequencyDirectory.Find(1, 30, ["AM","USB","CW","LSB"], "", 0, 0, false, false, compact: true);
        check(signals.Select(x => x.Key).Distinct().Count() == signals.Length && signals.Select(x => x.Dial).Distinct().Count() < signals.Length,
            "Compact view keeps distinct modes on the same dial.");
        var fax = FrequencyDirectory.Find(1, 30, ["AM", "USB"], "7880 Germany", 0, 0, true, false,
            new DateTimeOffset(2026, 12, 29, 7, 30, 0, TimeSpan.Zero));
        check(FrequencyDirectory.CurrentIndex(fax, 7.8781m, "USB") == 0 &&
            FrequencyDirectory.CurrentIndex(fax, 7.88m, "AM") == 0 &&
            FrequencyDirectory.CurrentIndex(fax, 7.878101m, "USB") == -1, "Match the dial or assigned frequency exactly, never the nearest row.");
        check(fax.Length == 1 && fax[0].Mode == "USB" && fax[0].Dial == 7.8781m && fax[0].Details.Contains("1.9"),
            "Assigned frequency lookup uses the USB dial and the UTC schedule.");
        check(!fax[0].Scheduled(new DateTimeOffset(2026, 12, 29, 11, 55, 0, TimeSpan.Zero)) &&
            FrequencyDirectory.Find(1, 30, ["AM"], "DDK3", 0, 0, false, false).Length == 0,
            "Schedule end is exclusive and unsupported modes are filtered.");
        check(FrequencyDirectory.Find(1, 30, ["USB"], "4-5 Buzzer", 0, 0, false, false).Single().Dial == 4.625m,
            "Range plus text narrows down a signal.");
        var web888 = SdrDirectory.Read("""{"devices":[{"name":"Shortwave","url":"http://rx.example.org:8073","status":"active","bands":"0-64000000"}]}"""u8.ToArray(), "Web-888").Single();
        check(FmdxReceiver.FromStation(web888.ToStation())?.Provider == "Web-888", "Web-888 favourite retains its provider.");
        var shared = new FmdxReceiver("Local", "", "", "", new Uri("https://fm.example/"));
        check(shared.ToString().Contains("FM-DX") && !shared.HasSessionTuning, "FM-DX is named on receiver rows");
        var uber = SdrDirectory.Read("""
            {"instances":[{"name":"Radio","public_url":"https://radio.example","is_online":true,"human_check":false,
             "country_code":"gb","tuning_range":{"min_frequency":10000,"max_frequency":32000000}},
             {"name":"Local","public_url":"http://127.0.0.1:8000","is_online":true,"human_check":false},
             {"name":"Offline","public_url":"https://offline.example","is_online":false,"human_check":false},
             {"name":"Check","public_url":"https://check.example","is_online":true,"human_check":true}]}
            """u8.ToArray(), SdrDirectory.Uber).Single();
        check(uber.Kiwi?.Maximum == 32 && uber.Country == "GB" && uber.Matches("uber") &&
              FmdxReceiver.FromStation(uber.ToStation())?.Provider == "UberSDR", "UberSDR public receivers and favourites");
        var mixed = SdrDirectory.Read("""
            [{"name":"Air","software":"OpenWebRX+","hostname":"rx.example.org","port":8073},
             {"name":"Local","software":"OpenWebRX","hostname":"127.0.0.1","port":8073},
             {"name":"Other","software":"Other","hostname":"unknown.example.org","port":80},
             {"name":"FlyDog","software":"FlyDog-SDR","hostname":"dog.example.org","port":80,
              "center_frequency":15000000,"bandwidth":30000000}]
            """u8.ToArray(), SdrDirectory.Phantom);
        check(mixed.Length == 2 && mixed[0].OpenWebRx && mixed[0].Kiwi == null && mixed[1].Provider == "FlyDog",
            "Keep supported OpenWebRX and FlyDog entries in mixed listings");
        var phantom = SdrDirectory.Read("""
            [{"name":"Test","software":"PhantomSDR+","hostname":"sdr.example","port":443,
              "center_frequency":14175000,"bandwidth":768000,"location_country":"Switzerland"},
             {"name":"Wrong","software":"Other","hostname":"other.example","port":443,"center_frequency":500000,"bandwidth":100000},
             {"name":"Local","software":"PhantomSDR+","hostname":"localhost","port":80,"center_frequency":500000,"bandwidth":100000}]
            """u8.ToArray(), SdrDirectory.Phantom).Single();
        check(phantom.Kiwi?.Minimum == 13.791m && phantom.Kiwi.Maximum == 14.559m &&
              phantom.Address.Scheme == "https" && FmdxReceiver.FromStation(phantom.ToStation())?.Provider == "PhantomSDR",
              "PhantomSDR bands, filtering and favourites");
        using (var opus = new UberAudio())
        {
            // Version 2 header and a 20 ms Opus silence packet.
            byte[] packet = new byte[24];
            packet[8] = 0xc0;
            packet[9] = 0x5d;
            packet[12] = 1;
            packet[21] = 0xf8;
            packet[22] = packet[23] = 0xff;
            check(opus.Decode(packet, new byte[4096]) == 480 * 4, "UberSDR Opus on the installed Windows runtime");
            check(UberAudio.Tune(7.125m, KiwiMode.CW, 400, 1000).Contains("\"frequency\":7125000,\"mode\":\"cwu\""),
                "UberSDR tuning uses whole hertz and the receiver mode name");
        }
        CheckKiwi(check);
        await CheckKiwiReconnectAsync(check);
        await CheckHomeReceiverAsync(check);
        await CheckOpenWebRxAsync(check);
        TuningMemory.Save(121.975m, KiwiMode.AM);
        await CheckOpenWebRxAsync(check, invalidDefault: true);
        var countries = FmdxCatalogue.Read("""
            {"dataset":[
                {"status":1,"name":"Bangor","country":"ie","countryName":"United Kingdom of Great Britain and Northern Ireland","url":"https://bangor.example.org/"},
                {"status":1,"name":"Cheltenham","desc":"Rooftop aerial","country":"gb","countryName":"United Kingdom of Great Britain and Northern Ireland (the)","url":"https://cheltenham.example.org/"},
                {"status":1,"name":"Dublin","country":"ie","countryName":"Ireland","url":"https://dublin.example.org/"}
            ]}
            """u8.ToArray());
        var aerial = countries.Single(r => r.Name == "Cheltenham");
        check(aerial.Matches("rooftop") && aerial.ToStation().ReceiverNotes == "Rooftop aerial",
            "Receiver notes are searchable and available on the station.");
        check(FmReceiverView.Countries(countries).SequenceEqual(new[] { ("IE", "Ireland"), ("GB", "United Kingdom") }) &&
            new FmReceiverView("GB", null, FmReceiverOrder.Name).MatchesLocation(countries, "").Count() == 2,
            "The long United Kingdom label and conflicting upstream country code yield one country filter.");
        var receivers = FmdxCatalogue.Read("""
            {"dataset":[
              {"status":1,"name":" Hörne Receiver ","city":"Winchester","country":"gb","countryName":"United Kingdom","url":"https://dx.example.org/receiver"},
              {"status":1,"name":"Duplicate","url":"https://dx.example.org/receiver/"},
              {"status":2,"name":"Locked","url":"https://locked.example.org/"},
              {"status":0,"name":"Offline","url":"https://offline.example.org/"},
              {"status":1,"name":"Unsafe","url":"https://192.168.1.5/"},
              {"status":1,"name":"Miami","url":"http://167.248.204.133:8080/radio"},
              {"status":1,"name":"Private","url":"http://192.168.1.5/"},
              {"status":1,"name":"Credentials","url":"http://user:pass@dx.example.org/"},
              {"status":1,"name":"Query","url":"http://dx.example.org/?key=value"},
              {"status":1,"name":"Token","url":"https://dx.example.org/?key=value"},
              {"status":1,"name":"Bad","url":"https://bad.example.org/","city":7}
            ]}
            """u8.ToArray());
        check(receivers.Length == 3, "FM-DX keeps public HTTP and HTTPS receivers and rejects locked, offline and unsafe entries.");
        var miami = receivers.Single(receiver => receiver.Name == "Miami");
        var saved = FavouritePlaylist.Parse(FavouritePlaylist.Export([miami.ToStation()])).Stations.Single();
        check(!miami.Local && FmdxReceiver.FromStation(saved)?.Address == miami.Address &&
            FmdxAudio.SocketAddress(miami, "audio") == new Uri("ws://167.248.204.133:8080/radio/audio") &&
            FmdxAudio.SocketAddress(miami, "text") == new Uri("ws://167.248.204.133:8080/radio/text"),
            "Public HTTP FM-DX favourites preserve port, subpath, audio and tuning.");
        check(LocalMedia.TryInput("http://192.168.1.5:8080/", out var localUrl) &&
            FmdxReceiver.FromStation(new FmdxReceiver("Home", "", "", "", localUrl, Local: true).ToStation()) is { Local: true } home &&
            FmdxAudio.SocketAddress(home, "audio").Scheme == "ws" &&
            FmdxReceiver.FromStation(saved with { Url = localUrl }) == null,
            "Only explicitly local receivers may use a private address.");
        var localKiwi = saved with { Format = "KiwiSDR receiver", Url = localUrl, FoundOn = localUrl, LocalOnly = true };
        check(FmdxReceiver.FromStation(localKiwi) is { Local: true, Kiwi: not null } homeKiwi &&
            homeKiwi.ToStation().Format == localKiwi.Format &&
            FmdxReceiver.FromStation(localKiwi with { LocalOnly = false }) == null &&
            FmdxReceiver.FromStation(localKiwi with { FoundOn = saved.Url }) == null &&
            FmdxReceiver.FromStation(localKiwi with { Format = "UberSDR receiver" }) == null,
            "Explicit home KiwiSDRs stay on their own origin and cannot be injected through public listings.");
        var chosen = receivers.Single(receiver => receiver.City == "Winchester");
        var imported = FavouritePlaylist.Parse(FavouritePlaylist.Export([chosen.ToStation()])).Stations.Single();
        check(FmdxReceiver.FromStation(imported) is { } restored && restored.Address == chosen.Address &&
            restored.Name == chosen.Name && FmdxReceiver.FromStation(imported with { IsTrack = true }) == null,
            "An FM favourite round-trips through a playlist as a receiver rather than a direct audio address.");
        check(FmdxAudio.SocketAddress(chosen, "audio").Scheme == "wss" && chosen.ToString() == "Hörne Receiver, Winchester, GB, FM-DX" &&
            chosen.Address.AbsolutePath == "/receiver/" && chosen.Matches("horne gb") &&
            chosen.Matches("United Kingdom") && !chosen.Matches("London"),
            "FMDX receiver text, subpath and accent-insensitive search.");
        check(FmdxTuner.TryFrequency("99.95", out var frequency) && FmdxTuner.TuneCommand(frequency) == "T99950" &&
            !FmdxTuner.TryFrequency("99.9999", out _) && !FmdxTuner.TryFrequency("109.9", out _) &&
            !FmdxTuner.TryFrequency("99.9\nwL0", out _),
            "FMDX tuning uses a single bounded FM frequency in integer kilohertz.");
        using var open = new HttpClient(new ReceiverPage(locked: false));
        check(!await FmdxTuner.VerifyGuestControlsAsync(open, chosen, CancellationToken.None),
            "An ordinary guest tune control does not imply support for forced mono.");
        using var locked = new HttpClient(new ReceiverPage(locked: true));
        var rejected = false;
        try { await FmdxTuner.VerifyGuestControlsAsync(locked, chosen, CancellationToken.None); }
        catch (InvalidDataException) { rejected = true; }
        check(rejected, "FMDX tuning honours a receiver's visible lock.");
        bool inactiveTuneRejected = false;
        try { await FmdxTuner.TuneAsync(locked, chosen, 99.9m, () => false, CancellationToken.None); }
        catch (InvalidDataException error) { inactiveTuneRejected = error.Message == FmdxTuner.PlayToTune; }
        check(inactiveTuneRejected, "FMDX tuning rejects an inactive relay before checking the receiver.");

        await CheckForcedMonoAsync(check, chosen);

        int opened = 0;
        byte[] audio = [0xff, 0xfb, 0x90, 0x64];
        using var relay = new FmdxRelay(_ =>
        {
            Interlocked.Increment(ref opened);
            byte[] frames = [0x82, 0x04, .. audio, 0x88, 0x02, 0x03, 0xe8];
            return Task.FromResult<ReceiverAudioStream>(new FmdxAudioStream(WebSocket.CreateFromStream(new MemoryStream(frames),
                isServer: false, subProtocol: null, keepAliveInterval: TimeSpan.Zero)));
        }, () => throw new InvalidOperationException("The synthetic audio source should open."),
            initialPlayerWait: TimeSpan.FromSeconds(1));
        using var player = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(5) };
        using var head = await player.SendAsync(new HttpRequestMessage(HttpMethod.Head, relay.Address));
        using var invalid = await player.GetAsync(new Uri(relay.Address, "/other.mp3"));
        check(head.Content.Headers.ContentType?.MediaType == "audio/mpeg" && invalid.StatusCode == HttpStatusCode.NotFound &&
            Volatile.Read(ref opened) == 0, "Receiver relay authenticates the path and HEAD does not open audio.");
        var downloaded = await player.GetByteArrayAsync(relay.Address);
        check(downloaded.SequenceEqual(audio) && Volatile.Read(ref opened) == 1, "Receiver relay writes WebSocket binary data as HTTP audio.");
        var launch = StreamPreview.ReceiverCommand(new StreamPreview.Player("foobar2000.exe", PlayerChoice.Foobar2000), relay);
        check(relay.Address.IsLoopback && !launch.UseShellExecute &&
            launch.ArgumentList.SequenceEqual(new[] { "/immediate", relay.Address.AbsoluteUri }),
            "Foobar receives the temporary loopback stream through the standard argument list.");
        string handoff = FoobarHandoff.Stage(Path.Combine(testDirectory, "receiver-handoffs"), [relay.PlaylistEntry]);
        check(File.ReadAllLines(handoff).SequenceEqual(["#EXTM3U", "#EXTINF:-1,FM receiver", relay.Address.AbsoluteUri]),
            "The receiver playlist contains the named StreamSift relay and no upstream address.");
        foreach (var choice in new[] { PlayerChoice.FastPlay, PlayerChoice.Custom })
        {
            var fastPlay = new StreamPreview.Player(Path.Combine(testDirectory, "FastPlay.exe"), choice);
            bool rawUrlRejected = false;
            try { StreamPreview.ReceiverCommand(fastPlay, relay); }
            catch (InvalidDataException) { rawUrlRejected = true; }
            check(rawUrlRejected && StreamPreview.ReceiverCommand(fastPlay, relay, handoff).ArgumentList.SequenceEqual([handoff]),
                "FastPlay receives a playlist for receiver playback, including when chosen as a custom player.");
        }
        await Task.Delay(TimeSpan.FromSeconds(1.3));
        byte[] resumed;
        try { resumed = await player.GetByteArrayAsync(relay.Address); }
        catch (HttpRequestException) { resumed = []; }
        check(resumed.SequenceEqual(audio) && Volatile.Read(ref opened) == 2,
            "A player can resume an established receiver after the initial startup timeout has elapsed.");

        const int startupBytes = 2048;
        byte[] shortBurst = [0x82, 0x7e, 8, 0, .. new byte[startupBytes], 0x88, 0x02, 0x03, 0xe8];
        using (var burst = new FmdxAudioStream(WebSocket.CreateFromStream(new MemoryStream(shortBurst),
            isServer: false, subProtocol: null, keepAliveInterval: TimeSpan.Zero)))
        {
            await burst.PrimeAsync(CancellationToken.None);
            check(await burst.ReadAsync(new byte[startupBytes], CancellationToken.None) == startupBytes,
                "FM relay starts with a 2 KiB burst and keeps every byte.");
        }

        int length = FmdxRelay.MetadataInterval + 16;
        byte[] incoming = [0x82, 0x7e, (byte)(length >> 8), (byte)(length & 255),
            .. new byte[length], 0x88, 0x02, 0x03, 0xe8];
        var buffered = new FmdxAudioStream(WebSocket.CreateFromStream(new MemoryStream(incoming),
            isServer: false, subProtocol: null, keepAliveInterval: TimeSpan.Zero));
        await buffered.PrimeAsync(CancellationToken.None);
        var playback = new System.Collections.Concurrent.ConcurrentQueue<bool>();
        using var titledRelay = new FmdxRelay(_ => throw new InvalidOperationException("A primed socket should be reused."),
            () => throw new InvalidOperationException("The synthetic audio source should open."),
            "Cheltenham FM", _ => Task.FromResult<string?>("Radio name — Current title"), buffered, playback.Enqueue);
        check(!titledRelay.IsPlaying && playback.IsEmpty, "Buffering does not report playback before the player requests audio.");
        using var wantsMetadata = new HttpRequestMessage(HttpMethod.Get, titledRelay.Address);
        wantsMetadata.Headers.TryAddWithoutValidation("Icy-MetaData", "1");
        using var named = await player.SendAsync(wantsMetadata);
        var frames = await named.Content.ReadAsByteArrayAsync();
        int start = FmdxRelay.MetadataInterval;
        int titleLength = frames[start] * 16;
        var title = System.Text.Encoding.UTF8.GetString(frames, start + 1, titleLength).TrimEnd('\0');
        check(named.Headers.GetValues("icy-name").Single() == "Cheltenham FM" &&
            named.Headers.GetValues("icy-metaint").Single() == FmdxRelay.MetadataInterval.ToString() &&
            title == "StreamTitle='Radio name — Current title';" &&
            frames.Length == start + 1 + titleLength + 16,
            "FMDX delivers the primed audio, receiver name and negotiated ICY title without losing audio bytes.");
        check(playback.SequenceEqual(new[] { true, false }) && !titledRelay.IsPlaying,
            "FMDX enables tuning only between the first audio write and the end of delivery.");

        foreach (bool metadata in new[] { true, false })
        {
            using var personal = new FmdxRelay(_ => Task.FromResult<ReceiverAudioStream>(new TestDial()),
                () => throw new InvalidOperationException("Relay failed."), "Test SDR", kiwi: true);
            using var get = new HttpRequestMessage(HttpMethod.Get, personal.Address);
            if (metadata) get.Headers.TryAddWithoutValidation("Icy-MetaData", "1");
            using var response = await player.SendAsync(get);
            byte[] data = await response.Content.ReadAsByteArrayAsync();
            check(response.Headers.Contains("icy-metaint") == metadata, "FLAC metadata must be opt-in.");
            int cursor = 0;
            foreach (var dial in new[] { 0.04m, 0.040001m })
            {
                check(data.AsSpan(cursor, start).ToArray().All(b => b == 42), "Metadata must not overwrite FLAC audio.");
                cursor += start;
                if (!metadata) continue;
                int size = data[cursor++] * 16;
                var expected = FrequencyDirectory.ScheduledTitle(dial, "CW", DateTimeOffset.UtcNow) ?? "Test SDR";
                check(Encoding.UTF8.GetString(data, cursor, size).TrimEnd('\0') == $"StreamTitle='{expected}';",
                    "FLAC scheduled title follows tuning and clears on a miss.");
                cursor += size;
            }
            check(data.Length == cursor + 16, "Keep remaining FLAC bytes unmodified.");
        }
        foreach (var method in new[] { HttpMethod.Head, HttpMethod.Get })
        {
            using var personal = new FmdxRelay(_ => Task.FromResult<ReceiverAudioStream>(new TestDial()),
                () => { }, "Test SDR", kiwi: true);
            using var get = new HttpRequestMessage(method, personal.Address);
            get.Headers.UserAgent.ParseAdd("foobar2000/2.26.5");
            get.Headers.TryAddWithoutValidation("Icy-MetaData", "1");
            using var response = await player.SendAsync(get);
            check(response.Content.Headers.ContentType?.MediaType == "audio/flac" && !response.Headers.Contains("icy-metaint"),
                "Foobar needs native SDR FLAC even when it requests titles.");
            var bytes = await response.Content.ReadAsByteArrayAsync();
            check(method == HttpMethod.Head ? bytes.Length == 0 : bytes.Length == 2 * start + 16 && bytes.All(b => b == 42),
                "Foobar receives unmodified audio across retuning.");
        }
        await CheckHttpsUpgradeAsync(check);
    }

    private static async Task CheckKiwiReconnectAsync(Action<bool, string> check)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var token = deadline.Token;
        var receiver = new Uri("http://kiwi.example.org:8073/");
        var other = new Uri("http://other-kiwi.example.org:8073/");
        var band = new KiwiBand(0.001m, 30m);
        const string defaultTune = "SET mod=am low_cut=-3500 high_cut=3500 freq=5000.000";
        const string savedTune = "SET mod=usb low_cut=350 high_cut=5350 freq=7173.125";

        TuningMemory.Save(0.549m, KiwiMode.AM);
        check(await StartSessionAsync(receiver, band, changeTuning: true) == "SET mod=am low_cut=-3500 high_cut=3500 freq=549.000",
            "A Kiwi starts on the shared personal SDR dial before its first audio frame.");
        check(await StartSessionAsync(other, band) == "SET mod=usb low_cut=300 high_cut=2700 freq=7173.125",
            "Another Kiwi starts with the same dial and mode but its own passband.");
        check(await StartSessionAsync(receiver, band) == savedTune,
            "A new audio connection to the same Kiwi starts with its last frequency, mode and passband.");
        check(await StartSessionAsync(receiver, new KiwiBand(1m, 6m)) == defaultTune,
            "Kiwi reconnect falls back to the default when the remembered frequency is outside the new band.");
        check(await StartSessionAsync(receiver, band, rate: 8000) == "SET mod=usb low_cut=300 high_cut=2700 freq=7173.125",
            "Kiwi retains frequency and mode when a lower sample rate rules out its remembered passband.");

        var converted = KiwiAudio.ReadStatus("status=active\noffline=no\next_api=4\nbands=50000000-52000000\nfreq_offset=45066.565");
        var convertedAddress = new Uri("http://converted-kiwi.example.org:8073/");
        check(converted.Minimum == 50m && converted.Maximum == 52m &&
            await StartSessionAsync(convertedAddress, converted, target: 50.250125m) ==
            "SET mod=am low_cut=-3500 high_cut=3500 freq=4933.435",
            "Converted Kiwi validates RF in MHz and sends the baseband frequency on first play.");
        check(await StartSessionAsync(convertedAddress, converted) ==
            "SET mod=usb low_cut=350 high_cut=5350 freq=5183.560",
            "Converted Kiwi applies its offset once when restoring the last RF frequency and filter.");

        async Task<string> StartSessionAsync(Uri address, KiwiBand range, bool changeTuning = false, int rate = 12000,
            decimal? target = null)
        {
            using var listener = new TestListener();
            listener.Start();
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, token);
            using var peer = await listener.AcceptTcpClientAsync(token);
            using var socket = WebSocket.CreateFromStream(peer.GetStream(), isServer: true, subProtocol: null,
                keepAliveInterval: TimeSpan.Zero);
            using var audio = new KiwiAudio(new FmdxConnection(WebSocket.CreateFromStream(client.GetStream(),
                isServer: false, subProtocol: null, keepAliveInterval: TimeSpan.Zero), client), range, address);
            await socket.SendAsync(Encoding.ASCII.GetBytes($"MSG badp=0 audio_rate={rate}").AsMemory(),
                WebSocketMessageType.Binary, true, token);
            var samples = new byte[10 + KiwiFlac.BlockBytes];
            "SND"u8.CopyTo(samples);
            await socket.SendAsync(samples.AsMemory(), WebSocketMessageType.Binary, true, token);
            await audio.PrimeAsync(token);
            int received = await audio.ReadAsync(new byte[4096], token);
            check(received > 0, "Kiwi sends audio on the new listening connection.");
            var command = new byte[256];
            await socket.ReceiveAsync(command.AsMemory(), token); // Sample rate acknowledgement.
            await socket.ReceiveAsync(command.AsMemory(), token); // Automatic gain control.
            var tune = await socket.ReceiveAsync(command.AsMemory(), token);
            string startingTune = Encoding.ASCII.GetString(command, 0, tune.Count);
            if (target.HasValue || changeTuning)
            {
                await audio.TuneAsync(target ?? 7.173125m, KiwiMode.USB, token);
                await audio.SetPassbandAsync(new KiwiPassband(350, 5350), token);
                check(target == null || audio.Frequency == target, "The tuner reports the RF frequency after tuning.");
            }
            if (changeTuning)
            {
                await socket.SendAsync("MSG too_busy=1"u8.ToArray().AsMemory(), WebSocketMessageType.Binary, true, token);
                try
                {
                    while (await audio.ReadAsync(new byte[4096], token) != 0) { }
                    check(false, "A busy response must end the listening session.");
                }
                catch (InvalidDataException error)
                {
                    check(error.Message == KiwiAudio.BusyMessage, "A busy Kiwi gives an actionable capacity message.");
                }
            }
            return startingTune;
        }
    }

    private static async Task CheckHomeReceiverAsync(Action<bool, string> check)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var token = timeout.Token;
        using var listener = new TestListener();
        listener.Start();
        var address = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");
        using var client = PublicNetwork.CreateClient();
        foreach (var kind in new[] { "KiwiSDR", "Web-888" })
        {
            var page = ReplyAsync("/", "text/html", $"<title>Home {kind}</title>");
            var search = await new SearchSequence(client).FindAsync(address.AbsoluteUri, SearchMethod.Passive, true, token);
            await page;
            var receiver = FmdxReceiver.FromStation(search.Result.Stations.Single());
            check(receiver is { Local: true, Kiwi: not null } && receiver.Provider == kind,
                $"A directly entered local {kind} stays on the local route.");
            var status = ReplyAsync("/status", "text/plain", "status=active\noffline=no\next_api=0\n");
            try
            {
                using var audio = await FmdxAudio.OpenAsync(receiver!, token);
                check(false, "The home receiver declined external playback.");
            }
            catch (InvalidDataException error)
            {
                check(error.Message.Contains("public app playback"), "Home receivers still control app access.");
            }
            await status;
        }

        async Task ReplyAsync(string path, string mime, string body)
        {
            using var peer = await listener.AcceptTcpClientAsync(token);
            using var stream = peer.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            check(await reader.ReadLineAsync().WaitAsync(token) == $"GET {path} HTTP/1.1", "Expected home receiver route.");
            while (!string.IsNullOrEmpty(await reader.ReadLineAsync().WaitAsync(token))) { }
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                $"HTTP/1.1 200 OK\r\nContent-Type: {mime}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"), token);
        }
    }

    private static async Task CheckOpenWebRxAsync(Action<bool, string> check, bool invalidDefault = false)
    {
        bool longPause = Environment.GetEnvironmentVariable("STREAMSIFT_TEST_LONG_SQUELCH") == "1";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(longPause ? 30 : 8));
        var token = timeout.Token;
        using var listener = new TestListener();
        listener.Start();
        var address = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/rx/");
        Task server = ServeAsync();
        using var searchClient = PublicNetwork.CreateClient();
        var results = await new SearchSequence(searchClient).FindAsync(address.AbsoluteUri, SearchMethod.Passive, false, token);
        var receiver = FmdxReceiver.FromStation(results.Result.Stations.Single());
        check(receiver is { OpenWebRx: true, Local: true, HasSessionTuning: true } && receiver.Address == address,
            "An explicit local OpenWebRX page is recognised as a receiver.");
        using var audio = await FmdxAudio.OpenAsync(receiver!, token);
        var tuning = (OpenWebRxAudio)audio;
        if (invalidDefault)
        {
            check(tuning.Frequency == 21.4m && tuning.Mode == KiwiMode.USB,
                "Use the active band centre when both the remembered frequency and the receiver default are out of range.");
            check(TuningMemory.Read(new KiwiBand(118, 137), [KiwiMode.AM]) == (121.975m, KiwiMode.AM),
                "The safe start leaves the previous personal tuning intact.");
            await server;
            return;
        }
        check(tuning.Band == new KiwiBand(99.5m, 100.5m) && tuning.Frequency == 100m &&
            tuning.Mode == KiwiMode.WFM && tuning.SupportedModes.Contains(KiwiMode.NFM),
            "OpenWebRX uses the receiver's active band, frequency and mode.");
        check(tuning.SignalDbm == -83 &&
            tuning.Controls.Decoders is [{ Key: "rtty170", Usb: true, Lsb: false }],
            "OpenWebRX reads signal strength and exposes only advertised, supported text decoders.");
        check(tuning.SupportedModes.Any(mode => mode.ToString() == "DRM"),
            "OpenWebRX exposes advertised DRM as an audio mode.");
        byte[] output = new byte[4096];
        int header = await audio.ReadAsync(output, token);
        int frame = await audio.ReadAsync(output.AsMemory(header), token);
        check(output.AsSpan(0, 4).SequenceEqual("fLaC"u8) && frame > 1024 && output[header] == 0xff &&
            output.AsSpan(header + 7, 4).SequenceEqual(new byte[] { 0, 101, 0, 102 }),
            "The receiver's compressed audio becomes a playable FLAC stream.");
        await tuning.TuneAsync(100.1m, KiwiMode.NFM, token);
        await tuning.SetBandwidthAsync(true, token);
        check(tuning.Controls.Options.NarrowFilter && tuning.Frequency == 100.1m && tuning.Mode == KiwiMode.NFM,
            "Narrowing immediately changes the filter while retaining the selected frequency and mode.");
        try
        {
            await tuning.TuneAsync(100.6m, KiwiMode.AM, token);
            check(false, "OpenWebRX rejects frequencies outside the active band.");
        }
        catch (InvalidDataException)
        {
            check(tuning.Frequency == 100.1m, "OpenWebRX rejects frequencies outside the active band.");
        }
        await tuning.TuneAsync(100.1m, KiwiMode.USB, token);
        await tuning.ConfigureListeningAsync(-100, "rtty170", 1200, token);
        for (int i = 0; i < 6 && tuning.Controls.ReadTranscript(-1).Text != "CQ TEST\n"; i++)
            await audio.ReadAsync(output, token);
        check(tuning.Controls.ReadTranscript(-1).Text == "CQ TEST\n",
            "Receive plain text alongside audio, ignoring structured data and terminal control characters.");
        await tuning.ConfigureListeningAsync(-100, null, 1200, token);
        check(tuning.Controls.Options.NarrowFilter, "Applying other listening options preserves the live bandwidth selection.");
        await tuning.SetBandwidthAsync(false, token);
        check(tuning.Controls.Options is { NarrowFilter: false, SquelchDbm: -100, Decoder: null, ToneHz: 1200 },
            "Restoring standard bandwidth preserves the applied listening settings.");
        byte[] quiet = new byte[8192];
        check(await tuning.ReadPcmAsync(quiet, token) == quiet.Length && quiet.Skip(4096).All(sample => sample == 0),
            "OpenWebRX keeps the audio clock running while squelch leaves only control messages.");
        byte[] resumed = new byte[8192];
        long lastBlock = Environment.TickCount64;
        do
        {
            int size = await tuning.ReadPcmAsync(resumed, token);
            long now = Environment.TickCount64;
            check(size == resumed.Length && now - lastBlock < 12000, "Squelch never starves the player watchdog.");
            lastBlock = now;
        } while (longPause && resumed.All(sample => sample == 0));
        check(resumed.Any(sample => sample != 0), "Audio resumes when the squelch opens.");
        TuningMemory.Save(100.1m, KiwiMode.USB);
        var reconnection = ServeAsync(reopen: true);
        using var again = await OpenWebRxAudio.OpenAsync(receiver!, token);
        check(((OpenWebRxAudio)again).Controls.Options.SquelchDbm == -100, "Reopening the previous band restores its squelch.");
        await reconnection;

        var drm = tuning.SupportedModes.Single(mode => mode.ToString() == "DRM");
        await tuning.TuneAsync(100.2m, drm, token);
        check(tuning.Mode == drm && tuning.Frequency == 100.2m, "OpenWebRX switches the current listening session to DRM.");
        check(tuning.Controls.Profiles.Count == 2 && tuning.Controls.ActiveProfile == "rx|fm",
            "OpenWebRX accepts valid profile choices once");
        try { await tuning.SelectProfileAsync("other|test", token); check(false, "Reject unknown profile"); }
        catch (InvalidDataException) { }
        var select = tuning.SelectProfileAsync("rx|air", token);
        while (!select.IsCompleted && await audio.ReadAsync(output, token) > 0) { }
        await select;
        check(tuning.Frequency == 123.45m && tuning.Mode == KiwiMode.AM &&
            tuning.Band == new KiwiBand(122, 124), "Confirmed profile replaces the tuning scale and mode");
        check(tuning.Controls.Options.SquelchDbm == -150, "A new receiver band starts with open squelch.");
        await server;
        check(!File.Exists(Path.Combine(TuningMemory.Folder, "LastSquelch")), "Changing bands forgets the old threshold.");

        async Task ServeAsync(bool reopen = false)
        {
            const string html = """
                <title>Fixture receiver</title><div id="openwebrx-frequency-container"></div>
                <script src="compiled/receiver.js"></script>
                """;
            for (int request = reopen ? 1 : 0; request < 3; request++)
            {
                using var peer = await listener.AcceptTcpClientAsync(token);
                using var stream = peer.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                string? first = await reader.ReadLineAsync().WaitAsync(token);
                string? key = null;
                for (string? line; !string.IsNullOrEmpty(line = await reader.ReadLineAsync().WaitAsync(token));)
                    if (line.StartsWith("Sec-WebSocket-Key: ", StringComparison.OrdinalIgnoreCase))
                        key = line.Split(':', 2)[1].Trim();
                if (request < 2)
                {
                    check(first == "GET /rx/ HTTP/1.1", "OpenWebRX preserves the receiver's subpath.");
                    await WriteAsync($"HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: {html.Length}\r\nConnection: close\r\n\r\n" + html);
                    continue;
                }
                check(first == "GET /rx/ws/ HTTP/1.1" && key != null, "OpenWebRX upgrades the receiver's own WebSocket.");
                string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
                await WriteAsync("HTTP/1.1 101 Switching Protocols\r\nConnection: Upgrade\r\nUpgrade: websocket\r\n" +
                    $"Sec-WebSocket-Accept: {accept}\r\n\r\n");
                using var socket = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.Zero);
                byte[] command = new byte[1024];
                check((await ReceiveAsync()).StartsWith("SERVER DE CLIENT", StringComparison.Ordinal) &&
                    (await ReceiveAsync()).Contains("\"type\":\"connectionproperties\"", StringComparison.Ordinal),
                    "OpenWebRX starts an ordinary guest listening session.");
                await SendAsync("CLIENT DE SERVER server=openwebrx");
                await SendAsync("""{"type":"config","value":{"audio_compression":"adpcm"}}""");
                if (invalidDefault)
                {
                    await SendAsync("""{"type":"config","value":{"center_freq":21400000,"samp_rate":1000000,"start_mod":"usb","start_offset_freq":-1326000}}""");
                    string dial = await ReceiveAsync();
                    check(dial.Contains("\"offset_freq\":0,") && dial.Contains("\"mod\":\"usb\"") &&
                        (await ReceiveAsync()).Contains("\"action\":\"start\""), "Start the private dial at centre without switching profiles.");
                    await socket.SendAsync(new byte[] { 2, 83, 89, 78, 67, 0, 0, 0, 0, 0x11 }.AsMemory(), WebSocketMessageType.Binary, true, token);
                    return;
                }
                await SendAsync("""{"type":"profiles","value":[{"id":"rx|fm","name":"FM"},{"id":"rx|air","name":"Airband"},{"id":"rx|air","name":"Duplicate"},{"id":"bad","name":"Invalid"}]}""");
                await SendAsync("""{"type":"config","value":{"sdr_id":"rx","profile_id":"fm","center_freq":100000000,"samp_rate":1000000,"start_mod":"wfm","start_offset_freq":0}}""");
                await SendAsync("""
                    {"type":"modes","value":[
                        {"type":"analog","modulation":"drm"},
                        {"type":"digimode","modulation":"rtty170","underlying":["usb"]},
                        {"type":"digimode","modulation":"ft8","underlying":["usb"]},
                        {"type":"analog","modulation":"cwdecoder","underlying":["usb"]}
                    ]}
                    """);
                await SendAsync("""{"type":"smeter","value":-82.7}""");
                if (reopen)
                {
                    string settings = await ReceiveAsync();
                    await ReceiveAsync();
                    await socket.SendAsync(new byte[] { 2, 83, 89, 78, 67, 0, 0, 0, 0, 0x11 }.AsMemory(), WebSocketMessageType.Binary, true, token);
                    check(settings.Contains("\"squelch_level\":-100,"), "The first command restores the saved squelch.");
                    return;
                }
                check((await ReceiveAsync()).Contains("\"mod\":\"wfm\"", StringComparison.Ordinal) &&
                    (await ReceiveAsync()).Contains("\"action\":\"start\"", StringComparison.Ordinal),
                    "OpenWebRX starts the active profile's audio without changing the SDR or its profile.");
                byte[] packet = [4, .. "SYNC"u8.ToArray(), 0, 0, 100, 0, .. Enumerable.Repeat((byte)0x11, 1001)];
                await socket.SendAsync(packet.AsMemory(), WebSocketMessageType.Binary, true, token);
                string tune = await ReceiveAsync();
                check(tune.Contains("\"type\":\"dspcontrol\"", StringComparison.Ordinal) &&
                    tune.Contains("\"offset_freq\":100000", StringComparison.Ordinal) &&
                    tune.Contains("\"mod\":\"nfm\"", StringComparison.Ordinal),
                    "OpenWebRX tuning changes only the listening session's offset and demodulation.");
                string narrow = await ReceiveAsync();
                check(narrow.Contains("\"low_cut\":-3000", StringComparison.Ordinal) &&
                    narrow.Contains("\"high_cut\":3000", StringComparison.Ordinal),
                    "The live bandwidth toggle sends a narrower passband immediately.");
                check((await ReceiveAsync()).Contains("\"mod\":\"usb\"", StringComparison.Ordinal),
                    "OpenWebRX uses USB for the fixture's advertised RTTY decoder.");
                string decoder = await ReceiveAsync();
                check(decoder.Contains("\"secondary_mod\":\"rtty170\"", StringComparison.Ordinal) &&
                    decoder.Contains("\"secondary_offset_freq\":1200", StringComparison.Ordinal),
                    "OpenWebRX sends the advertised decoder ID and audio tone to the active session.");
                await SendAsync("""{"type":"secondary_demod","value":{"mode":"FT8","message":"ignore"}}""");
                await SendAsync("""{"type":"secondary_demod","value":"CQ \u001bTEST\n"}""");
                await socket.SendAsync(packet.AsMemory(), WebSocketMessageType.Binary, true, token);
                check((await ReceiveAsync()).Contains("\"secondary_mod\":false", StringComparison.Ordinal),
                    "OpenWebRX turns the secondary decoder off while retaining audio.");
                string standard = await ReceiveAsync();
                check(standard.Contains("\"low_cut\":300", StringComparison.Ordinal) &&
                    standard.Contains("\"high_cut\":2700", StringComparison.Ordinal) &&
                    standard.Contains("\"squelch_level\":-100", StringComparison.Ordinal),
                    "Restoring the standard passband retains the applied squelch level.");
                for (int i = 0; i < (longPause ? 75 : 1); i++)
                {
                    await Task.Delay(180, token);
                    await SendAsync("""{"type":"smeter","value":0.000000000001}""");
                }
                for (int i = 0; i < 9; i++)
                    await socket.SendAsync(packet.AsMemory(), WebSocketMessageType.Binary, true, token);
                using var drm = System.Text.Json.JsonDocument.Parse(await ReceiveAsync());
                var tuning = drm.RootElement.GetProperty("params");
                check(tuning.GetProperty("mod").GetString() == "drm" &&
                    tuning.GetProperty("offset_freq").GetInt32() == 200000 &&
                    tuning.GetProperty("low_cut").GetInt32() == -5000 &&
                    tuning.GetProperty("high_cut").GetInt32() == 5000 &&
                    tuning.GetProperty("squelch_level").GetInt32() == -150 &&
                    !tuning.GetProperty("secondary_mod").GetBoolean(),
                    "DRM uses the receiver's audio decoder with the full passband and open squelch.");
                using var change = System.Text.Json.JsonDocument.Parse(await ReceiveAsync());
                check(change.RootElement.GetProperty("type").GetString() == "selectprofile" &&
                    change.RootElement.GetProperty("params").GetProperty("profile").GetString() == "rx|air",
                    "Only the explicit selection sends a shared profile change");
                await SendAsync("""{"type":"config","value":{"center_freq":123000000,"samp_rate":2000000,"start_mod":"am","start_offset_freq":450000}}""");
                await SendAsync("""{"type":"config","value":{"profile_id":"air"}}""");
                await socket.SendAsync(packet.AsMemory(), WebSocketMessageType.Binary, true, token);
                check((await ReceiveAsync()).Contains("\"offset_freq\":450000"), "Set the new profile's private dial");
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", token);

                async Task<string> ReceiveAsync() => Encoding.UTF8.GetString(command, 0,
                    (await socket.ReceiveAsync(command.AsMemory(), token)).Count);
                ValueTask SendAsync(string message) =>
                    socket.SendAsync(Encoding.UTF8.GetBytes(message).AsMemory(), WebSocketMessageType.Text, true, token);
                ValueTask WriteAsync(string message) => stream.WriteAsync(Encoding.ASCII.GetBytes(message).AsMemory(), token);
            }
        }
    }

    private static void CheckKiwi(Action<bool, string> check)
    {
        var plan = KiwiStepPlan.Default;
        check(plan.StepFor(.531m, KiwiMode.AM) == 9m &&
            plan.StepFor(6.070m, KiwiMode.AM) == 5m &&
            plan.StepFor(7.100m, KiwiMode.LSB) == 1m,
            "Automatic KiwiSDR tuning follows the broadcast band and demodulation mode.");
        plan = plan.WithMessage("load_cfg", Uri.EscapeDataString("""{"init":{"ITU_region":1,"AM_BCB_chan":1}}"""));
        check(plan.StepFor(.531m, KiwiMode.AM) == 10m &&
            ReferenceEquals(plan, plan.WithMessage("load_dxcfg", "invalid")),
            "Receiver spacing overrides the fallback, and malformed metadata preserves it.");
        plan = plan.WithMessage("load_dxcfg", Uri.EscapeDataString("""
            {"bands":[{"min":5330,"max":5410,"itu":1,"chan":3},
                      {"min":5330,"max":5410,"itu":2,"chan":2.8}]}
            """));
        check(plan.StepFor(5.350m, KiwiMode.USB) == 2.8m,
            "Automatic tuning uses the receiver's band plan for its ITU region.");
        var receivers = KiwiCatalogue.Read("""
            {"schema":1,"receivers":[
                {"status":"active","url":"http://sdr.example.org:8073","name":"Test Kiwi","loc":"Lincoln, UK","bands":[0,30000000],"ext_api":3,"offline":false,"flagged":false},
                {"status":"active","url":"http://denied.example.org","name":"Denied","bands":[0,30000000],"ext_api":0,"offline":false,"flagged":false},
                {"status":"active","url":"http://unknown.example.org","name":"Unknown","bands":[0,30000000],"offline":false,"flagged":false},
                {"status":"active","url":"http://flagged.example.org","name":"Flagged","bands":[0,30000000],"ext_api":2,"offline":false,"flagged":true},
                {"status":"active","url":"http://127.0.0.1:8073","name":"Local","bands":[0,30000000],"ext_api":2,"offline":false,"flagged":false},
                {"status":"active","url":"http://offline.example.org","name":"Offline","bands":[0,30000000],"ext_api":2,"offline":true,"flagged":false}
            ]}
            """u8.ToArray());
        var kiwi = receivers.Single();
        FmdxReceiver fm = new("Test FM", "Lincoln", "GB", "United Kingdom", new Uri("https://fm.example.org/"));
        var web = new FmdxReceiver("Test OpenWebRX", "", "", "", new Uri("https://web.example.org/"), OpenWebRx: true);
        FmdxReceiver[] combined = [fm, kiwi, web];
        check(new FmReceiverView(null, null, default, HideShared: true).MatchesLocation(combined, "").SequenceEqual([kiwi]),
            "Hide shared dials and shared OpenWebRX profiles without hiding private SDR sessions");
        var advertised = ReceiverCatalogue.OpenWebReceivers;
        check(new FmReceiverView("GB", null, default, Band: "PMR446").MatchesLocation(advertised, "airband").Any() &&
            new FmReceiverView(null, null, default, Band: "GMRS").MatchesLocation(advertised, "").All(row => row.Country == "US"),
            "Band, country and receiver search intersect");
        check(FmReceiverView.Providers(combined).SequenceEqual(new[] { "FM-DX", "KiwiSDR", OpenWebRxPage.Provider }) &&
            new FmReceiverView(null, null, FmReceiverOrder.Name, OpenWebRxPage.Provider)
                .Apply(combined, "", _ => FmdxGuestAccess.Allowed).SequenceEqual(new[] { web }) &&
            new FmReceiverView(null, null, FmReceiverOrder.Name, "KiwiSDR").Apply(combined, "Lincoln", _ => FmdxGuestAccess.Allowed)
                .SequenceEqual(new[] { kiwi }) &&
            new FmReceiverView("GB", null, FmReceiverOrder.Name, "FM-DX").Apply(combined, "Lincoln", _ => FmdxGuestAccess.Allowed)
                .SequenceEqual(new[] { fm }), "Receiver type composes with the query and country filters.");
        check(kiwi.Provider == "KiwiSDR" && kiwi.Matches("kiwisdr lincoln") && kiwi.Kiwi == new KiwiBand(0.001m, 30m),
            "The catalogue offers only safe, available, API-permitted KiwiSDRs and exposes their name, location and band to the shared search.");
        var wider = KiwiCatalogue.Read("""
            {"schema":1,"receivers":[
                {"status":"active","url":"https://wide.example.org/","name":"Wide HF","bands":[0,32000000],"ext_api":4,"offline":false,"flagged":false},
                {"status":"active","url":"https://converted.example.org/","name":"Converted VHF","bands":[50000000,52000000],"freq_offset":45066.565,"ext_api":4,"offline":false,"flagged":false},
                {"status":"active","url":"https://bad-offset.example.org/","name":"Bad offset","bands":[50000000,52000000],"freq_offset":"unknown","ext_api":4,"offline":false,"flagged":false},
                {"status":"active","url":"https://negative-baseband.example.org/","name":"Negative baseband","bands":[50000000,52000000],"freq_offset":55000,"ext_api":4,"offline":false,"flagged":false}
            ]}
            """u8.ToArray());
        check(wider.Select(row => row.Name).SequenceEqual(new[] { "Wide HF", "Converted VHF" }) &&
            wider[0].Kiwi?.Maximum == 32m && wider[1].Kiwi?.Minimum == 50m && wider[1].Kiwi?.Maximum == 52m,
            "Kiwi discovery preserves RF coverage and excludes invalid frequency offsets.");
        var labelled = KiwiCatalogue.Read("""
            {"schema":1,"receivers":[
                {"status":"active","url":"http://napier.example.org","name":"\\u26f0\\ufe0f Приём! \\ud83d\\udc11 | Napier, New Zealand \\ud83c\\uddf3\\ud83c\\uddff","loc":"Napier, New Zealand 🇳🇿","bands":[0,30000000],"ext_api":3,"offline":false,"flagged":false},
                {"status":"active","url":"http://another.example.org","name":"Café SDR | Headless","loc":"Napier","bands":[0,30000000],"ext_api":3,"offline":false,"flagged":false},
                {"status":"active","url":"http://literal.example.org","name":"Test \\u000a \\ud800","loc":"Napier","bands":[0,30000000],"ext_api":3,"offline":false,"flagged":false}
            ]}
            """u8.ToArray());
        check(labelled[0].ToString() == "⛰️ Приём! 🐑, Napier, New Zealand 🇳🇿, KiwiSDR, 0.001 to 30 MHz" &&
            labelled[0].Matches("приём napier"), "KiwiSDR decodes escaped receiver labels and shows the location once.");
        check(labelled[1].Name == "Café SDR | Headless" && labelled[2].Name == """Test \u000a \ud800""",
            "KiwiSDR preserves distinct title text and does not turn invalid Unicode escapes into controls.");
        var saved = FavouritePlaylist.Parse(FavouritePlaylist.Export([kiwi.ToStation()])).Stations.Single();
        check(FmdxReceiver.FromStation(saved)?.Address == kiwi.Address, "KiwiSDR favourites preserve receiver identity.");
        var status = "status=active\noffline=no\next_api=2\nusers=1\nusers_max=4\nbands=150000-29000000";
        var band = KiwiAudio.ReadStatus(status);
        bool refused = false;
        try { KiwiAudio.ReadStatus(status.Replace("ext_api=2", "ext_api=0")); }
        catch (InvalidDataException) { refused = true; }
        check(refused && band == new KiwiBand(0.150m, 29m) && KiwiCatalogue.TryFrequency("7.100012", band, out var mhz) &&
            KiwiAudio.TuneCommand(mhz, KiwiMode.LSB) == "SET mod=lsb low_cut=-2700 high_cut=-300 freq=7100.012" &&
            !KiwiCatalogue.TryFrequency("95.8", band, out _), "The live native policy and HF range gate tuning.");
        Uri statusUrl = new("http://sdr.example.org/status");
        check(KiwiAudio.TryStatusRedirect(statusUrl, new Uri("http://sdr.example.org:8073/status"), 307, out var next) &&
            next.Port == 8073 && !KiwiAudio.TryStatusRedirect(statusUrl, new Uri("http://example.org:8073/status"), 307, out _) &&
            !KiwiAudio.TryStatusRedirect(statusUrl, new Uri("http://sdr.example.org:8080/status"), 307, out _),
            "KiwiSDR follows the standard same-host proxy redirect and rejects other hosts and unknown ports.");
        byte[] streamInfo = KiwiFlac.StreamInfo(12000);
        ulong streamSpec = System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(streamInfo.AsSpan(18));
        check(streamInfo.Length == 42 && streamInfo.AsSpan(0, 4).SequenceEqual("fLaC"u8) &&
            streamSpec == (12000UL << 44 | 15UL << 36), "KiwiSDR announces 12 kHz, 16-bit mono FLAC with no fixed length.");
        var flac = new KiwiFlac();
        var pcm = new byte[KiwiFlac.BlockBytes];
        pcm[0] = 0x12;
        pcm[1] = 0x34;
        byte[] audioFrame = new byte[KiwiFlac.MaximumFrameBytes];
        int length = flac.WriteFrame(pcm, audioFrame);
        check(length == pcm.Length + 9 && audioFrame.AsSpan(0, 5).SequenceEqual(new byte[] { 0xff, 0xf8, 0x90, 0x08, 0 }) &&
            audioFrame[6] == 2 && audioFrame.AsSpan(7, pcm.Length).SequenceEqual(pcm),
            "KiwiSDR FLAC frames carry the original big-endian PCM samples.");
        for (int frame = 1; frame < 128; frame++) flac.WriteFrame(pcm, audioFrame);
        length = flac.WriteFrame(pcm, audioFrame);
        check(length == pcm.Length + 10 && audioFrame[4] == 0xc2 && audioFrame[5] == 0x80,
            "KiwiSDR FLAC frames continue beyond the first 128 blocks.");
        check(KiwiAudio.Modes.Select(mode => mode.ToString()).SequenceEqual(new[]
            { "AM", "AMN", "AMW", "SAM", "SAL", "SAU", "SAS", "QAM", "LSB", "LSN", "USB", "USN", "CW", "CWN", "NBFM", "NNFM" }),
            "The KiwiSDR wheel offers the full set of analog audio modes.");
        check(KiwiAudio.TuneCommand(1m, KiwiMode.SAS) == "SET mod=sas low_cut=-4900 high_cut=4900 freq=1000.000" &&
            KiwiAudio.TuneCommand(1m, KiwiMode.QAM) == "SET mod=qam low_cut=-4900 high_cut=4900 freq=1000.000" &&
            KiwiAudio.TuneCommand(1m, KiwiMode.SAL) == "SET mod=sal low_cut=-4900 high_cut=0 freq=1000.000" &&
            KiwiAudio.TuneCommand(1m, KiwiMode.NBFM) == "SET mod=nbfm low_cut=-6000 high_cut=6000 freq=1000.000",
            "Each requested KiwiSDR mode uses the corresponding server command and filter.");

        var asymmetric = new KiwiPassband(-1250, 4100);
        check(KiwiPassband.TryParse("-1250", "4100", 6000, out var parsed) && parsed == asymmetric &&
              KiwiAudio.TuneCommand(1m, KiwiMode.AM, passband: parsed) == "SET mod=am low_cut=-1250 high_cut=4100 freq=1000.000",
              "KiwiSDR sends the separate signed cutoffs to the receiver.");
        check(!KiwiPassband.TryParse("4000", "-3000", 6000, out _) &&
              !KiwiPassband.TryParse("0", "6001", 6000, out _) &&
              !KiwiPassband.TryParse("0", "0", 6000, out _) &&
              KiwiPassband.TryParse("300", "2200", 6000, out _),
              "KiwiSDR rejects inverted, empty and out-of-range filters while allowing one-sided filters.");
        check(KiwiPassband.Preset(0) == null &&
              KiwiPassband.Preset(1) == new KiwiPassband(-5000, 5000) &&
              KiwiPassband.Preset(2) == new KiwiPassband(-4000, 4000) &&
              KiwiPassband.Preset(3) == new KiwiPassband(-2000, 2000),
              "KiwiSDR presets use the displayed lower and upper cutoffs.");

        var stereo = new byte[24];
        "SND"u8.CopyTo(stereo);
        stereo[3] = 0x88; // Stereo with little-endian samples.
        stereo[8] = 0x01;
        stereo[9] = 0xae;
        stereo.AsSpan(10, 10).Fill(0xff); // Timing bytes are not audio.
        byte[] interleaved = [0x12, 0x34, 0x56, 0x78];
        byte[] wireSamples = [0x34, 0x12, 0x78, 0x56];
        wireSamples.CopyTo(stereo, 20);
        var output = new byte[8];
        check(KiwiAudio.DecodeSound(stereo, output, out int signal) == 4 && signal == -84 &&
            output.AsSpan(0, 4).SequenceEqual(interleaved),
            "KiwiSDR stereo keeps both channels, skips the timing header and decodes the sample order.");
        check(KiwiAudio.DecodeSound(stereo.AsSpan(0, 23), output, out _) == 0,
            "KiwiSDR drops a truncated stereo frame.");
        byte[] mono = [0x53, 0x4e, 0x44, 0, 0, 0, 0, 0, 1, 0xae, 0x12, 0x34];
        check(KiwiAudio.DecodeSound(mono, output, out _) == 4 &&
            output.AsSpan(0, 4).SequenceEqual(new byte[] { 0x12, 0x34, 0x12, 0x34 }),
            "Returning to mono keeps the fixed two-channel output and duplicates a single audio sample.");
        var stereoFlac = new KiwiFlac(2);
        var stereoBlock = new byte[KiwiFlac.BlockBytes * 2];
        interleaved.CopyTo(stereoBlock, 0);
        var stereoFrame = new byte[KiwiFlac.MaximumStereoFrameBytes];
        ushort channels = (ushort)((System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(
            KiwiFlac.StreamInfo(12000, 2).AsSpan(18)) >> 41) & 7);
        length = stereoFlac.WriteFrame(stereoBlock, stereoFrame);
        int right = 8 + KiwiFlac.BlockBytes;
        check(channels == 1 && length == stereoBlock.Length + 10 && stereoFrame[3] == 0x18 &&
            stereoFrame[7] == 0x12 && stereoFrame[8] == 0x34 &&
            stereoFrame[right] == 0x56 && stereoFrame[right + 1] == 0x78,
            "The public relay advertises stereo and encodes distinct FLAC subframes for left and right.");
    }

    private static async Task CheckForcedMonoAsync(Action<bool, string> check, FmdxReceiver receiver)
    {
        using var handler = new ReceiverPage(locked: false, monoControl: true);
        using var client = new HttpClient(handler, disposeHandler: false);
        var sent = new List<string>();
        Task Set(string command, CancellationToken token)
        {
            sent.Add(command);
            handler.Mode = command == "B1" ? "true" : "0";
            return Task.CompletedTask;
        }
        handler.Mode = "false";
        bool before = (await FmdxTuner.ReadLiveStateAsync(client, receiver, CancellationToken.None))?.ForcedMono == false;
        bool mono = await FmdxTuner.SetForcedMonoAsync(client, receiver, true, () => true, CancellationToken.None, Set);
        bool again = await FmdxTuner.SetForcedMonoAsync(client, receiver, true, () => true, CancellationToken.None, Set);
        bool stereo = await FmdxTuner.SetForcedMonoAsync(client, receiver, false, () => true, CancellationToken.None, Set);
        check(before && mono && again && stereo && sent.SequenceEqual(["B1", "B0"]),
            "Receiver mono acknowledges B1, skips a redundant command and returns to automatic stereo with B0.");

        using var locked = new HttpClient(new ReceiverPage(locked: true, monoControl: true));
        using var unsupported = new HttpClient(new ReceiverPage(locked: false));
        sent.Clear();
        check(await Refuses(locked, playing: true) && await Refuses(unsupported, playing: true) &&
              await Refuses(client, playing: false),
            "Locked, unsupported and inactive receivers never receive a mono command.");
        handler.Mode = "null";
        check(await Refuses(client, playing: true), "An unknown receiver mode is not guessed.");

        handler.Mode = "false";
        bool unconfirmed = await FmdxTuner.SetForcedMonoAsync(client, receiver, true, () => true, CancellationToken.None,
            (command, _) => { sent.Add(command); return Task.CompletedTask; });
        check(!unconfirmed && sent.SequenceEqual(["B1"]), "An unacknowledged mode change sends one command and reports failure.");

        async Task<bool> Refuses(HttpClient source, bool playing)
        {
            try { await FmdxTuner.SetForcedMonoAsync(source, receiver, true, () => playing, CancellationToken.None, Set); }
            catch (InvalidDataException) { return sent.Count == 0; }
            return false;
        }
    }

    private static async Task CheckHttpsUpgradeAsync(Action<bool, string> check)
    {
        using var key = RSA.Create(2048);
        var certificateRequest = new CertificateRequest("CN=receiver.example.org", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var generated = certificateRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(10));
        // Schannel needs an imported private key for a server certificate.
        byte[] pkcs12 = generated.Export(X509ContentType.Pkcs12);
#if NET9_0_OR_GREATER
        using var certificate = X509CertificateLoader.LoadPkcs12(pkcs12, null, X509KeyStorageFlags.UserKeySet);
#else
        using var certificate = new X509Certificate2(pkcs12, (string?)null, X509KeyStorageFlags.UserKeySet);
#endif
        // The test socket stays on loopback and trusts only the certificate generated for this test.
        const string origin = "https://receiver.example.org";
        var endpoint = new Uri("wss://receiver.example.org/audio");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        foreach (bool correctAccept in new[] { true, false })
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var server = ServeUpgradeAsync(listener, certificate, origin, correctAccept, token);
                using var client = new HttpClient(new SocketsHttpHandler
                {
                    AllowAutoRedirect = false,
                    UseProxy = false,
                    SslOptions = new SslClientAuthenticationOptions
                    {
                        EnabledSslProtocols = SslProtocols.Tls12,
                        RemoteCertificateValidationCallback = (_, actual, _, _) =>
                            actual?.GetCertHashString() == certificate.Thumbprint
                    },
                    ConnectCallback = async (_, cancellation) =>
                    {
                        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                        try
                        {
                            await socket.ConnectAsync((IPEndPoint)listener.LocalEndpoint, cancellation);
                            return new NetworkStream(socket, ownsSocket: true);
                        }
                        catch { socket.Dispose(); throw; }
                    }
                });
                try
                {
                    using var connection = await FmdxConnection.UpgradeAsync(client, endpoint, origin, token);
                    var payload = new byte[4];
                    var frame = await connection.Socket.ReceiveAsync(payload.AsMemory(), token);
                    check(correctAccept && frame.MessageType == WebSocketMessageType.Binary &&
                        frame.Count == 4 && payload.SequenceEqual("test"u8.ToArray()),
                        "The TLS 1.2 upgrade exposes binary frames from the real HTTP response stream.");
                }
                catch (WebSocketException error) when (!correctAccept && error.WebSocketErrorCode == WebSocketError.HeaderError)
                {
                    check(true, "An incorrect WebSocket accept header is rejected.");
                }
                catch (HttpRequestException) when (server.IsFaulted)
                {
                    await server;
                    throw;
                }
                await server;
            }
            finally { listener.Stop(); }
        }
    }

    private static async Task ServeUpgradeAsync(TcpListener listener, X509Certificate2 certificate, string origin,
        bool correctAccept, CancellationToken token)
    {
        using var connection = await listener.AcceptTcpClientAsync(token);
        using var tls = new SslStream(connection.GetStream());
        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificate = certificate,
            EnabledSslProtocols = SslProtocols.Tls12
        }, token);
        using var reader = new StreamReader(tls, Encoding.ASCII, leaveOpen: true);
        string? request = await reader.ReadLineAsync().WaitAsync(token);
        string? key = null;
        bool originMatches = false;
        for (string? line; !string.IsNullOrEmpty(line = await reader.ReadLineAsync().WaitAsync(token));)
        {
            if (line.StartsWith("Sec-WebSocket-Key: ", StringComparison.OrdinalIgnoreCase)) key = line.Split(':', 2)[1].Trim();
            if (line == $"Origin: {origin}") originMatches = true;
        }
        if (request != "GET /audio HTTP/1.1" || key == null || !originMatches)
            throw new InvalidDataException("The test receiver did not get the expected HTTP upgrade request.");
        string accept = correctAccept
            ? Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")))
            : Convert.ToBase64String(new byte[20]);
        await tls.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 101 Switching Protocols\r\nConnection: Upgrade\r\n" +
            $"Upgrade: websocket\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"), token);
        if (correctAccept) await tls.WriteAsync(new byte[] { 0x82, 4, (byte)'t', (byte)'e', (byte)'s', (byte)'t' }, token);
    }

    private sealed class ReceiverPage(bool locked, bool monoControl = false) : HttpMessageHandler
    {
        internal string Mode { get; set; } = "false";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = request.RequestUri!.AbsolutePath.EndsWith("/api", StringComparison.Ordinal) ?
                    new StringContent($"{{\"freq\":99.9,\"stForced\":{Mode}}}", Encoding.UTF8, "application/json") :
                    new StringContent("""
                    <script src="js/3las/3las.js"></script>
                    <button class="playbutton">Play</button>
                    <input id="commandinput">
                    """ + (locked ? """<div class="tuner-status">Locked</div>""" : "") +
                    (monoControl ? """<span class="stereo-container" role="button">Mono</span>""" : ""),
                    System.Text.Encoding.UTF8, "text/html")
            });
    }
}
