namespace StreamSift;

internal sealed partial class MainWindow
{
    private readonly ReceiverCatalogue fmCatalogue = new();
    private readonly FmdxGuestChecks fmAccess = new();
    private FmPickerState fmPickerState = FmPickerState.Empty;
    private IReceiverPlayback? fmRelay;
    private FmdxRelay? pendingFM;
    private FmdxReceiver? playingFM;
    private CancellationTokenSource? startingFM;
    private int fmStep = 3;
    private int kiwiStep;
    private event Action? FmPlaybackChanged;

    private bool CanTuneFM(FmdxReceiver receiver) => fmRelay is { IsPlaying: true } relay && playingFM?.Address == receiver.Address &&
        (receiver.HasSessionTuning ? relay.PlayingSession != null : fmAccess.CanTune(receiver));

    private bool ReceiverKey(uint key, Gdk.ModifierType modifiers)
    {
        if (modifiers == Gdk.ModifierType.ControlMask && key == Gdk.Constants.KEY_p) { TogglePlayer(); return true; }
        if (modifiers == Gdk.ModifierType.ControlMask && key == Gdk.Constants.KEY_space) { Transport(0); return true; }
        if (modifiers != Gdk.ModifierType.ControlMask) return false;
        if (key is Gdk.Constants.KEY_Page_Up or Gdk.Constants.KEY_Page_Down)
        {
            Transport(key == Gdk.Constants.KEY_Page_Up ? -1 : 1);
            return true;
        }
        if (key is Gdk.Constants.KEY_Left or Gdk.Constants.KEY_Right)
        {
            if (!CanSeek || Window.IsActive && HasFocus(url)) return false;
            Seek(Playhead + (key == Gdk.Constants.KEY_Left ? -preferences.SkipBack : preferences.SkipForward));
            return true;
        }
        if (fmRelay is not DirectReceiver { IsPlaying: true } direct) return false;
        if (key == Gdk.Constants.KEY_r)
        {
            SetStatus(direct.ToggleRecording(preferences.RecordingFolder, preferences.RecordingFormat, preferences.SkipSilenceDb));
            return true;
        }
        if (key == Gdk.Constants.KEY_period)
        {
            StopFM();
            SetStatus("Playback stopped.");
            return true;
        }
        if (key is not (Gdk.Constants.KEY_Up or Gdk.Constants.KEY_Down)) return false;
        int level = PlaybackVolume.Step(preferences.ReceiverVolume, key == Gdk.Constants.KEY_Up);
        if (level == preferences.ReceiverVolume) return true;
        SetPlaybackVolume(level);
        SetStatus($"Volume {level}%");
        return true;
    }

    private void SetPlaybackVolume(int level)
    {
        if (preferences.ReceiverVolume == level) return;
        preferences = preferences with { ReceiverVolume = level };
        InternalPlayer?.ConfigureOutput(level, preferences.ReceiverDevice);
        if (persist) _ = receiverVolumeSave.ScheduleAsync();
        UpdatePlayerView();
    }

    private void TunePlayingReceiver()
    {
        if (playingFM is { } receiver && CanTuneFM(receiver))
            _ = Modal(() => TuneFMAsync(Window, receiver));
    }

    private void NotifyFmPlayback()
    {
        if (!closing && playingFM is { } receiver && fmRelay is { IsPlaying: true })
            _ = fmAccess.CheckAsync(client, receiver, CancellationToken.None, NotifyFmPlayback);
        bool canTune = !closing && playingFM != null && CanTuneFM(playingFM);
        if (!canTune && HasFocus(tuneReceiver)) status.GrabFocus();
        tuneReceiver.Visible = tuneReceiver.Sensitive = canTune;
        Enable("tune-fm", canTune);
        bool direct = !closing && fmRelay is DirectReceiver { IsPlaying: true };
        Enable("record-receiver", direct);
        Enable("stop-receiver", direct);
        UpdatePlaybackCaption();
        if (!closing) UpdatePlayerView();
        FmPlaybackChanged?.Invoke();
    }

    private void StopFM()
    {
        seeking = null;
        mediaOpening?.Cancel();
        mediaOpening = null;
        startingFM?.Cancel();
        pendingFM?.Dispose();
        pendingFM = null;
        DisconnectOutput();
        fmRelay = null;
        playingFM = null;
        NotifyFmPlayback();
    }

    private void BrowseFM() => _ = Modal(async () =>
    {
        if (closing || scan != null) return;
        var dialog = new ModalDialog<bool>(Window, "Radio Receivers", 520);
        var filter = Gtk.Entry.New();
        filter.SetTooltipText("F3. Filter by receiver name, location or network.");
        filter.SetText(fmPickerState.Query);
        var filterFocus = Gtk.EventControllerFocus.New();
        filterFocus.OnEnter += (_, _) => filter.SelectRegion(0, -1);
        filter.AddController(filterFocus);
        var fmView = fmPickerState.View;
        var list = Gtk.ListBox.New();
        list.SelectionMode = Gtk.SelectionMode.Browse;
        var scroller = Gtk.ScrolledWindow.New();
        scroller.SetChild(list);
        scroller.SetSizeRequest(-1, 260);
        var feedback = Gtk.Label.New("Loading public radio receivers…");
        dialog.Content.Append(ModalDialog<bool>.Caption("_Filter radio receivers:", filter));
        dialog.Content.Append(filter);
        dialog.Content.Append(ModalDialog<bool>.Caption("Radio _receivers:", list));
        dialog.Content.Append(scroller);
        dialog.Content.Append(feedback);
        var notes = Gtk.Label.New("");
        notes.Wrap = true;
        list.SetTooltipText("Enter plays or tunes. Ctrl+T or Shift+Enter tunes the playing receiver. Alt+Enter opens its website.");
        notes.SetTooltipText("Read the owner’s description and antenna information.");
        notes.Selectable = true;
        notes.MaxWidthChars = 64;
        dialog.Content.Append(notes);

        FmdxReceiver[] all = [], matches = [];
        bool pickerOpen = true;
        string query = fmPickerState.Query;
        Uri? lastSelection = fmPickerState.Selected;
        FmdxReceiver? Selected() => list.GetSelectedRow() is { } row && row.GetIndex() is var index &&
            (uint)index < (uint)matches.Length ? matches[index] : null;
        void PlayReceiver(FmdxReceiver receiver)
        {
            _ = PlayFMAsync(receiver, message =>
            {
                if (pickerOpen) feedback.SetLabel(message);
            }, queue: matches.Select(match => match.ToStation()).ToArray());
        }
        void PlayOrTune()
        {
            if (Selected() is not { } receiver) return;
            if (CanTuneFM(receiver)) _ = TuneFMAsync(dialog.Window, receiver);
            else PlayReceiver(receiver);
        }
        Gtk.Button play = dialog.AddButton("_Play", PlayOrTune, isDefault: true);
        var random = dialog.AddButton("Play _Random", () =>
        {
            var candidates = matches.Where(receiver => receiver.Address != playingFM?.Address).ToArray();
            if (candidates.Length == 0) return;
            var receiver = candidates[Random.Shared.Next(candidates.Length)];
            if (list.GetRowAtIndex(Array.IndexOf(matches, receiver)) is { } row)
            {
                list.SelectRow(row);
                row.GrabFocus();
            }
            PlayReceiver(receiver);
        });
        Gtk.Button options = null!, player = null!;
        Gtk.Button favourite = null!;
        favourite = dialog.AddButton("Add to Favour_ites", ToggleFavouriteReceiver);
        favourite.SetTooltipText("Ctrl+D. Add or remove the selected receiver in Favourites.");
        void ToggleFavouriteReceiver()
        {
            if (Selected() is not { } receiver) return;
            var station = receiver.ToStation();
            SafeAction(() =>
            {
                bool added = favourites.Toggle(station);
                RefreshFavourites();
                favourite.Label = added ? "Remove from Favour_ites" : "Add to Favour_ites";
                feedback.SetLabel(added ? "Added to Favourites." : "Removed from Favourites.");
            });
        }
        void OpenReceiverWebsite()
        {
            if (Selected() is not { } receiver || !LocalMedia.TryPlaybackAddress(receiver.ToStation(), out var address)) return;
            SafeAction(() =>
            {
                Launch(Players.Open(address.AbsoluteUri));
                feedback.SetLabel("Opened receiver website in browser.");
            });
        }
        var website = dialog.AddButton("Open receiver _website", OpenReceiverWebsite);
        options = dialog.AddButton("Filter and _Sort", () => _ = OptionsAsync());
        receiverBrowser = dialog;
        player = dialog.AddButton("Now Playing…", OpenReceiverPlayer, hint: "Ctrl+P. Open playback and recording controls.");
        dialog.AddButton("_Cancel", () => dialog.Finish(false));
        async Task OptionsAsync()
        {
            var selected = await ReceiverOptionsAsync(dialog.Window, all, filter.GetText(), fmView);
            if (!pickerOpen) return;
            if (selected is { } view) fmView = view;
            Filter();
        }
        void Update()
        {
            var selection = Selected();
            var report = selection == null ? null : FmdxTuner.RecentReport(selection.Address);
            notes.Visible = selection?.Notes != null || report != null;
            notes.SetLabel((report != null ? $"Transmitter: {report}. " : "") +
                (selection?.Notes is { } text ? "Receiver notes: " + text : ""));
            play.Sensitive = Selected() != null;
            play.Label = Selected() is { } item && CanTuneFM(item) ? "_Tune" : "_Play";
            play.SetTooltipText(play.Label == "_Tune" ? "Enter. Tune the playing receiver." : "Enter. Play the selected receiver.");
            random.Sensitive = matches.Length > 0;
            player.Visible = InternalPlayer != null;
            options.Sensitive = all.Length > 0;
            favourite.Sensitive = Selected() != null;
            favourite.Label = Selected() is { } row && favourites.Contains(row.ToStation())
                ? "Remove from Favour_ites" : "Add to Favour_ites";
            website.Sensitive = Selected() != null;
        }
        bool FilterHasFocus()
        {
            for (var focus = dialog.Window.GetFocus(); focus != null; focus = focus.GetParent())
                if (Equals(focus, filter)) return true;
            return false;
        }
        void Filter(bool reopening = false, bool followPlaying = false)
        {
            var previous = Selected();
            matches = fmView.Apply(all, filter.GetText(), fmAccess.Access);
            list.RemoveAll();
            foreach (var row in matches) list.Append(Dialogs.TextRow(row.Address == playingFM?.Address ? "Playing " + row : row.ToString()));
            Uri? playing = fmRelay is { IsPlaying: true } ? playingFM?.Address : null;
            int playingIndex = followPlaying ? FmPickerState.Selection(matches, playing) : -1;
            int index = playingIndex >= 0 ? playingIndex : reopening ? FmPickerState.Selection(matches, playing, fmPickerState.Selected) :
                FmPickerState.Selection(matches, previous?.Address);
            if (list.GetRowAtIndex(Math.Max(0, index)) is { } selected)
            {
                list.SelectRow(selected);
                if (playingIndex >= 0 || (reopening && index >= 0 && FilterHasFocus() && filter.GetText() == fmPickerState.Query))
                    selected.GrabFocus();
            }
            feedback.SetLabel(matches.Length == 0 ? "No matching receivers." : $"{matches.Length} radio receivers.");
            Update();
        }
        Uri? shownPlaying = playingFM?.Address;
        void PlaybackChanged()
        {
            if (shownPlaying == playingFM?.Address) { Update(); return; }
            shownPlaying = playingFM?.Address;
            Filter(followPlaying: shownPlaying != null);
        }
        FmPlaybackChanged += PlaybackChanged;
        list.OnRowSelected += (_, _) =>
        {
            if (Selected() is { } selected) lastSelection = selected.Address;
            Update();
        };
        list.OnRowActivated += (_, _) => PlayOrTune();
        filter.OnChanged += (_, _) => { query = filter.GetText(); Filter(); };
        var keys = Gtk.EventControllerKey.New();
        keys.SetPropagationPhase(Gtk.PropagationPhase.Capture);
        keys.OnKeyPressed += (sender, args) =>
        {
            if (args.Keyval == Gdk.Constants.KEY_p && (args.State & Modifiers) == Gdk.ModifierType.ControlMask && InternalPlayer != null)
            {
                OpenReceiverPlayer();
                return true;
            }
            if (ReceiverKey(args.Keyval, args.State & Modifiers)) return true;
            if (args.Keyval == Gdk.Constants.KEY_F3)
            {
                filter.GrabFocus();
                filter.SelectRegion(0, -1);
                return true;
            }
            if (args.Keyval == Gdk.Constants.KEY_d && args.State == Gdk.ModifierType.ControlMask)
            {
                ToggleFavouriteReceiver();
                return true;
            }
            if ((args.Keyval == Gdk.Constants.KEY_Return && args.State == Gdk.ModifierType.ShiftMask) ||
                (args.Keyval == Gdk.Constants.KEY_t && args.State == Gdk.ModifierType.ControlMask))
            {
                if (Selected() is { } receiver && CanTuneFM(receiver)) _ = TuneFMAsync(dialog.Window, receiver);
                return true;
            }
            if ((args.Keyval == Gdk.Constants.KEY_Return || args.Keyval == Gdk.Constants.KEY_KP_Enter) &&
                args.State == Gdk.ModifierType.AltMask)
            {
                OpenReceiverWebsite();
                return true;
            }
            return false;
        };
        dialog.Window.AddController(keys);
        Update();
        using var operation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var shown = dialog.ShowAsync(filter);
        try
        {
            // The picker can be closed while the catalogue request is in flight.
            var fetching = fmCatalogue.GetAsync(client, operation.Token);
            if (await Task.WhenAny(shown, fetching) == shown)
            {
                operation.Cancel();
                try { await fetching; }
                catch (Exception error) when (FmFailure(error)) { }
                return;
            }
            try
            {
                var loaded = await fetching;
                all = loaded.Rows;
                if (!shown.IsCompleted)
                {
                    Filter(reopening: true);
                    feedback.SetLabel(loaded.Status);
                }
            }
            catch (Exception error) when (FmFailure(error))
            {
                if (!shown.IsCompleted) feedback.SetLabel("Could not load public radio receivers.");
            }
            await shown;
        }
        finally
        {
            fmPickerState = new(query, fmView, lastSelection);
            receiverBrowser = null;
            pickerOpen = false;
            FmPlaybackChanged -= PlaybackChanged;
        }
    });

    private async Task<FmReceiverView?> ReceiverOptionsAsync(Gtk.Window owner, FmdxReceiver[] all, string query, FmReceiverView fmView)
    {
        var dialog = new ModalDialog<FmReceiverView?>(owner, "Filter and Sort Receivers");
        var countries = FmReceiverView.Countries(all);
        var providers = FmReceiverView.Providers(all);
        var provider = Gtk.DropDown.NewFromStrings(["All types", .. providers]);
        provider.Selected = (uint)(Array.IndexOf(providers, fmView.Provider) + 1);
        var country = Gtk.DropDown.NewFromStrings(["All countries", .. countries.Select(item => item.Name)]);
        country.Selected = (uint)(Array.FindIndex(countries, item => item.Code == fmView.Country) + 1);
        FmdxGuestAccess?[] accessValues = [null, FmdxGuestAccess.Allowed, FmdxGuestAccess.Denied, FmdxGuestAccess.Unknown];
        var access = Gtk.DropDown.NewFromStrings(["Any", "Tuning allowed", "Tuning unavailable", "Tuning not verified"]);
        access.Selected = (uint)Array.IndexOf(accessValues, fmView.Access);
        var order = Gtk.DropDown.NewFromStrings(["Name, A to Z", "Name, Z to A", "Country", "City", "Guest tuning"]);
        order.Selected = (uint)fmView.Order;
        dialog.Content.Append(ModalDialog<FmReceiverView?>.Caption("Receiver t_ype:", provider));
        dialog.Content.Append(provider);
        var bands = Gtk.DropDown.NewFromStrings(FmReceiverView.Bands);
        bands.Selected = (uint)Math.Max(0, Array.IndexOf(FmReceiverView.Bands, fmView.Band));
        bands.SetTooltipText("Advertised coverage. Another profile may be active.");
        dialog.Content.Append(ModalDialog<FmReceiverView?>.Caption("_Band:", bands));
        dialog.Content.Append(bands);
        var hideShared = Gtk.CheckButton.NewWithMnemonic("_Hide shared tuners");
        hideShared.Active = fmView.HideShared;
        hideShared.SetTooltipText("Hide FM-DX and OpenWebRX, where changing tuning or profiles can affect others.");
        dialog.Content.Append(hideShared);
        var showOffline = Gtk.CheckButton.NewWithMnemonic("Show off_line receivers");
        showOffline.Active = fmView.ShowOffline;
        showOffline.SetTooltipText("Include receivers that have stopped reporting to the directory.");
        dialog.Content.Append(showOffline);
        dialog.Content.Append(ModalDialog<FmReceiverView?>.Caption("_Country:", country));
        dialog.Content.Append(country);
        dialog.Content.Append(ModalDialog<FmReceiverView?>.Caption("_Guest tuning:", access));
        dialog.Content.Append(access);
        dialog.Content.Append(ModalDialog<FmReceiverView?>.Caption("Sort _order:", order));
        dialog.Content.Append(order);
        var status = Gtk.Label.New("");
        dialog.Content.Append(status);
        provider.SetTooltipText("Limit the list to one receiver network.");
        country.SetTooltipText("Show receivers in the selected country.");
        access.SetTooltipText("Filter by the last guest tuning check.");
        order.SetTooltipText("Order by name, country, city or tuning access.");
        FmReceiverView Read() => new(country.Selected == 0 ? null : countries[country.Selected - 1].Code,
            accessValues[access.Selected], (FmReceiverOrder)order.Selected,
            provider.Selected == 0 ? null : providers[provider.Selected - 1],
            hideShared.Active, bands.Selected == 0 ? null : FmReceiverView.Bands[bands.Selected], showOffline.Active);
        using var lifetime = new CancellationTokenSource();
        bool checking = false;
        Gtk.Button check = null!;
        check = dialog.AddButton("Check _Tuning Access", () => _ = CheckAsync());
        async Task CheckAsync()
        {
            if (checking) return;
            checking = true;
            check.Sensitive = false;
            status.SetLabel("Checking tuning access…");
            int count = await fmAccess.CheckAsync(client, Read().MatchesLocation(all, query), lifetime.Token, NotifyFmPlayback);
            if (lifetime.IsCancellationRequested) return;
            status.SetLabel(count == 0 ? "Tuning access is already checked." : $"Checked {count} receivers.");
            checking = false;
            check.Sensitive = true;
        }
        dialog.AddButton("_Apply", () => dialog.Finish(Read()), isDefault: true);
        dialog.AddButton("_Cancel", () => dialog.Finish(null));
        try { return await dialog.ShowAsync(provider); }
        finally { lifetime.Cancel(); }
    }

    private async Task PlayFMAsync(FmdxReceiver receiver, Action<string> report, bool externalOnly = false, Station[]? queue = null)
    {
        if (receiver.IsDab)
        {
            if (!externalOnly && (preferences.InternalAudio || preferences.BuiltInReceivers))
                await StartMediaAsync(receiver.ToStation(), 0, queue);
            else Play([receiver.ToStation()], externalOnly: true);
            return;
        }
        mediaOpening?.Cancel();
        bool builtIn = !externalOnly && (preferences.BuiltInReceivers || preferences.InternalAudio);
        var external = builtIn ? null : Players.Find(preferences.MediaPlayer, preferences.CustomPlayerPath);
        if (!builtIn && external is not { ShellPlaylist: false })
        {
            report("Choose a media player in Preferences to play radio receivers.");
            return;
        }

        startingFM?.Cancel();
        pendingFM?.Dispose();
        pendingFM = null;
        using var request = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        startingFM = request;
        ReceiverAudioStream? audio = null;
        try
        {
            report($"Buffering {receiver.Name}…");
            audio = await FmdxAudio.OpenAsync(receiver, request.Token);
            if (builtIn)
            {
                DirectReceiver? direct = null;
                IProgress<bool> updates = new Progress<bool>(_ =>
                {
                    if (closing || direct == null || fmRelay != direct) return;
                    NotifyFmPlayback();
                    if ((direct.EndReason ?? direct.RecordingError ?? direct.OutputError) is { } error) SetStatus(error);
                });
                direct = new DirectReceiver(audio, () => updates.Report(true))
                { SourceName = receiver.Name, FmAddress = receiver.HasSessionTuning ? null : receiver.Address };
                audio = null;
                direct.ConfigureOutput(preferences.ReceiverVolume, preferences.ReceiverDevice);
                await direct.StartAsync(request.Token);
                if (closing || request.IsCancellationRequested || startingFM != request || !direct.IsPlaying)
                {
                    direct.Dispose();
                    return;
                }
                DisconnectOutput();
                fmRelay = direct;
                playingFM = receiver;
                lastPlayed = receiver.Address;
                Connected(direct, receiver.ToStation(), queue, receiver);
                NotifyFmPlayback();
                SetStatus($"Playing {receiver.Name}.");
                report($"Playing {receiver.Name}.");
                return;
            }
            var player = external!;
            await audio.PrimeAsync(request.Token);
            if (closing || request.IsCancellationRequested || startingFM != request) return;
            var firstAudio = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            IProgress<bool> changes = new Progress<bool>(playing =>
            {
                if (playing) firstAudio.TrySetResult();
                if (closing) return;
                NotifyFmPlayback();
                if (!playing && playingFM?.Address == receiver.Address && fmRelay?.EndReason is { } reason)
                    SetStatus(reason);
            });
            var relay = new FmdxRelay(token => FmdxAudio.OpenAsync(receiver, token), () => firstAudio.TrySetException(
                new IOException("The receiver did not start sending audio.")), receiver.Name,
                receiver.HasSessionTuning ? null : token => FmdxTuner.TitleAsync(client, receiver, token), audio, changes.Report,
                kiwi: receiver.HasSessionTuning);
            pendingFM = relay;
            audio = null;
            string? playlist = player.NeedsReceiverPlaylist ? Handoff.Stage(LinuxPaths.HandoffDirectory, [relay.PlaylistEntry]) : null;
            try { Launch(Players.ReceiverCommand(player, relay, playlist)); }
            catch
            {
                if (playlist != null) try { File.Delete(playlist); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                throw;
            }
            if (playlist != null) ScheduleHandoffCleanup();
            await firstAudio.Task.WaitAsync(request.Token);
            if (closing || startingFM != request || pendingFM != relay) return;
            DisconnectOutput();
            fmRelay = relay;
            pendingFM = null;
            playingFM = receiver;
            lastPlayed = receiver.Address;
            NotifyFmPlayback();
            SetStatus($"Playing {receiver.Name}.");
            report($"Playing {receiver.Name}.");
        }
        catch (Exception error) when (FmFailure(error) || error is System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            if (!closing && startingFM == request) report(error is InvalidDataException ? error.Message : $"Could not play {receiver.Name}.");
        }
        finally
        {
            audio?.Dispose();
            if (startingFM == request)
            {
                startingFM = null;
                pendingFM?.Dispose();
                pendingFM = null;
            }
        }
    }

    private static string lastFrequencyQuery = "";

    private async Task BrowseFrequencies(Gtk.Window parent, ISessionReceiverTuning receiver, FmdxReceiver site, Action<FrequencyEntry> tune, Action<OpenWebRxAudio> bandChanged)
    {
        FrequencyDirectory.CheckForUpdates();
        var dialog = new ModalDialog<bool>(parent, "Frequency Directory", 600);
        var query = Gtk.Entry.New();
        query.SetText(lastFrequencyQuery);
        dialog.Content.Append(ModalDialog<bool>.Caption("_Search station, country, language, MHz or kHz:", query));
        dialog.Content.Append(query);
        var type = Gtk.DropDown.NewFromStrings(FrequencyDirectory.Categories);
        var order = Gtk.DropDown.NewFromStrings(FrequencyDirectory.Orders);
        Accessibility.SetLabel(type, "Signal type");
        Accessibility.SetLabel(order, "Sort by");
        var now = Gtk.CheckButton.NewWithMnemonic("Scheduled _now");
        var stars = Gtk.CheckButton.NewWithMnemonic("Favourites onl_y");
        var filters = FrequencyDirectory.ReadFilters(LinuxPaths.UserDirectory);
        type.Selected = (uint)filters.Category;
        order.Selected = (uint)filters.Order;
        now.Active = filters.Scheduled;
        stars.Active = filters.Favourites;
        var preview = Gtk.CheckButton.NewWithMnemonic("Tune as I _browse");
        preview.Active = FrequencyDirectory.BrowseEnabled(LinuxPaths.UserDirectory);
        var options = Gtk.Box.New(Gtk.Orientation.Horizontal, 6);
        options.Append(type);
        options.Append(order);
        options.Append(now);
        options.Append(stars);
        dialog.Content.Append(options);
        var country = FrequencyDirectory.ReceiverCountry(site.CountryName, site.Country, site.City);
        var local = Gtk.CheckButton.NewWithMnemonic($"_Receiver country only ({country})");
        local.Active = country != null && FrequencyDirectory.LocalOnly(LinuxPaths.UserDirectory);
        if (country != null) dialog.Content.Append(local);
        var compact = Gtk.CheckButton.NewWithMnemonic("Co_mpact view");
        compact.Active = FrequencyDirectory.CompactEnabled(LinuxPaths.UserDirectory);
        var browsing = Gtk.Box.New(Gtk.Orientation.Horizontal, 6);
        browsing.Append(compact);
        browsing.Append(preview);
        dialog.Content.Append(browsing);
        var list = Gtk.ListBox.New();
        list.SelectionMode = Gtk.SelectionMode.Browse;
        Accessibility.SetLabel(list, "Frequencies");
        var scroll = Gtk.ScrolledWindow.New();
        scroll.SetChild(list);
        scroll.SetSizeRequest(-1, 245);
        dialog.Content.Append(scroll);
        var notes = Gtk.Label.New("");
        query.SetTooltipText("Filter by station, country, language, mode, MHz, kHz or a range such as 7-8.");
        type.SetTooltipText("Limit the list to one kind of transmission.");
        order.SetTooltipText("Order matches by frequency, station, country or mode.");
        now.SetTooltipText("Show transmissions scheduled now in UTC. Reception varies.");
        stars.SetTooltipText("Show only saved frequency and mode pairs.");
        local.SetTooltipText("Limit results to transmitters in the receiver’s country. Clear for worldwide results.");
        compact.SetTooltipText("Group stations on the same frequency and mode. Read individual listings in details.");
        preview.SetTooltipText("Tune after a short pause on each row. This choice is remembered.");
        list.SetTooltipText("Arrows browse. Enter tunes the selected frequency and mode. F5 checks for updated listings.");
        notes.SetTooltipText("Alt+D. Read or copy the selected schedule and listening notes. Shift+Tab returns to the list.");
        notes.Wrap = notes.Selectable = true;
        notes.MaxWidthChars = 64;
        dialog.Content.Append(notes);
        var count = Gtk.Label.New("");
        dialog.Content.Append(count);
        FrequencyEntry[] rows = [];
        int offset = 0;
        const int page = 120;
        int revision = 0;
        bool loading = false;
        FrequencyEntry? Selected() => list.GetSelectedRow() is { } selected && selected.GetIndex() >= 0 &&
            offset + selected.GetIndex() < rows.Length ? rows[offset + selected.GetIndex()] : null;
        void Play()
        {
            revision++;
            if (Selected() is { } row) tune(row);
        }
        dialog.AddButton("_Tune", Play, isDefault: true, hint: "Enter. Tune the selected frequency and mode and keep browsing.");
        Gtk.Button favourite = null!, previous = null!, next = null!;
        void ToggleFrequencyFavourite()
        {
            if (Selected() is not { } row) return;
            string message = "Could not save the frequency.";
            if (FrequencyDirectory.Toggle(row))
            {
                message = FrequencyDirectory.IsFavourite(row) ? "Added to Favourites." : "Removed from Favourites.";
                if (stars.Active) Filter();
                else Details();
            }
            count.SetLabel(message);
            try { count.Announce(message, Gtk.AccessibleAnnouncementPriority.Medium); }
            catch (EntryPointNotFoundException) { }
        }
        favourite = dialog.AddButton("_Favourite", ToggleFrequencyFavourite, hint: "Ctrl+D. Add or remove this frequency and mode.");
        previous = dialog.AddButton("_Previous", () => Page(offset - page));
        next = dialog.AddButton("Ne_xt", () => Page(offset + page));
        dialog.AddButton("_Close", () => dialog.Finish(false));
        void Details()
        {
            var row = Selected();
            notes.SetLabel(row?.Details ?? "");
            favourite.Sensitive = row != null;
            favourite.SetLabel(row != null && FrequencyDirectory.IsFavourite(row) ? "Remove _favourite" : "Add _favourite");
        }
        void Page(int start)
        {
            revision++;
            loading = true;
            offset = start;
            list.RemoveAll();
            foreach (var row in rows.Skip(start).Take(page)) list.Append(Dialogs.TextRow(row.Label));
            if (list.GetRowAtIndex(0) is { } first) list.SelectRow(first);
            previous.Sensitive = start > 0;
            next.Sensitive = start + page < rows.Length;
            count.SetLabel(rows.Length == 0 ? $"No matching listings within {receiver.Band}." :
                $"{start + 1} to {Math.Min(start + page, rows.Length)} of {rows.Length} within {receiver.Band}. {FrequencyDirectory.Source}.");
            Details();
            loading = false;
        }
        int generation = FrequencyDirectory.Generation;
        void Filter(bool opening = false, FrequencyEntry? keep = null)
        {
            bool focusList = opening;
            for (var focus = dialog.Window.GetFocus(); keep != null && focus != null; focus = focus.GetParent())
                if (focus == list) { focusList = true; break; }
            generation = FrequencyDirectory.Generation;
            rows = FrequencyDirectory.Find(receiver.Band.Minimum, receiver.Band.Maximum,
                receiver.SupportedModes.Select(m => m.ToString()), query.GetText(), (int)type.Selected, (int)order.Selected, now.Active, stars.Active, country: local.Active ? country : null, compact: compact.Active);
            int index = opening ? FrequencyDirectory.CurrentIndex(rows, receiver.Frequency, receiver.Mode.ToString()) : -1;
            if (keep != null)
            {
                index = Array.FindIndex(rows, r => r.Key == keep.Key && r.Name == keep.Name);
                if (index < 0) index = FrequencyDirectory.CurrentIndex(rows, keep.Dial, keep.Mode);
            }
            Page(index < 0 ? 0 : index / page * page);
            if (index >= 0 && list.GetRowAtIndex(index - offset) is { } current)
            {
                loading = true;
                list.SelectRow(current);
                if (focusList) current.GrabFocus();
                Details();
                loading = false;
            }
        }
        void SaveFilters()
        {
            FrequencyDirectory.SaveFilters((int)type.Selected, (int)order.Selected, now.Active, stars.Active, LinuxPaths.UserDirectory);
            Filter();
        }
        type.OnNotify += (_, args) => { if (args.Pspec.GetName() == "selected") SaveFilters(); };
        order.OnNotify += (_, args) => { if (args.Pspec.GetName() == "selected") SaveFilters(); };
        query.OnChanged += (_, _) => { lastFrequencyQuery = query.GetText(); Filter(); };
        now.OnToggled += (_, _) => SaveFilters();
        stars.OnToggled += (_, _) => SaveFilters();
        compact.OnToggled += (_, _) =>
        {
            Filter();
            if (!FrequencyDirectory.SaveCompact(LinuxPaths.UserDirectory, compact.Active))
                count.SetLabel("Could not save Compact view.");
        };
        local.OnToggled += (_, _) =>
        {
            Filter();
            if (!FrequencyDirectory.SaveLocalOnly(LinuxPaths.UserDirectory, local.Active))
                count.SetLabel("Could not save the receiver country filter.");
        };
        preview.OnToggled += (_, _) =>
        {
            revision++;
            if (!FrequencyDirectory.SaveBrowse(LinuxPaths.UserDirectory, preview.Active))
                count.SetLabel("Could not save Tune as I browse.");
        };
        string prefix = "";
        long lastKey = 0;
        AddKeys(list, (key, modifiers) =>
        {
            if ((modifiers & ~Gdk.ModifierType.ShiftMask) != 0) return false;
            long time = Environment.TickCount64;
            if (time - lastKey > 1200) prefix = "";
            if (key == Gdk.Constants.KEY_BackSpace && prefix.Length > 0) prefix = prefix[..^1];
            else if (key is >= 33 and <= 255 || key == 32 && prefix.Length > 0) prefix += (char)key;
            else return false;
            lastKey = time;
            if (prefix.Length == 0) return true;
            int match = Array.FindIndex(rows, row => row.Label.StartsWith(prefix, StringComparison.CurrentCultureIgnoreCase));
            if (match < 0) return true;
            if (match / page * page != offset) Page(match / page * page);
            if (list.GetRowAtIndex(match - offset) is { } target)
            {
                list.SelectRow(target);
                target.GrabFocus();
            }
            return true;
        });
        list.OnRowActivated += (_, _) => Play();
        list.OnRowSelected += async (_, _) =>
        {
            if (loading) return;
            Details();
            int request = ++revision;
            if (!preview.Active) return;
            await Task.Delay(150);
            if (request == revision && preview.Active) Play();
        };
        bool refreshing = false, closed = false;
        using var lifetime = new CancellationTokenSource();
        if (receiver is OpenWebRxAudio web && web.Controls.Profiles.Count > 1)
        {
            var change = Gtk.Button.NewWithMnemonic("Chan_ge band…");
            change.SetTooltipText("Alt+G. Choose a band without clearing filters. " + OpenWebRxSessionControls.ProfileWarning);
            browsing.Append(change);
            change.OnClicked += async (_, _) =>
            {
                revision++;
                var profiles = web.Controls.Profiles.ToArray();
                var picker = new ModalDialog<bool>(dialog.Window, "Change band", 420);
                var choice = Gtk.DropDown.NewFromStrings(profiles.Select(p => p.Name).ToArray());
                choice.Selected = (uint)Array.FindIndex(profiles, p => p.Id == web.Controls.ActiveProfile);
                picker.Content.Append(ModalDialog<bool>.Caption("Receiver pro_file:", choice));
                picker.Content.Append(choice);
                var warning = Gtk.Label.New(OpenWebRxSessionControls.ProfileWarning);
                warning.Wrap = true;
                picker.Content.Append(warning);
                picker.AddButton("Change _band", () => picker.Finish(true));
                picker.AddButton("_Cancel", () => picker.Finish(false), isDefault: true);
                if (!await picker.ShowAsync(choice) || closed || choice.Selected >= profiles.Length) return;
                var selected = profiles[choice.Selected];
                if (selected.Id == web.Controls.ActiveProfile) return;
                dialog.Content.Sensitive = false;
                try
                {
                    await web.SelectProfileAsync(selected.Id, lifetime.Token);
                    if (closed) return;
                    dialog.Content.Sensitive = true;
                    bandChanged(web);
                    Filter(opening: true);
                    if (rows.Length == 0) query.GrabFocus();
                    count.Announce($"{rows.Length} listings within {receiver.Band}.", Gtk.AccessibleAnnouncementPriority.Medium);
                }
                catch (Exception error) when (FmFailure(error) || error is InvalidDataException or ObjectDisposedException)
                {
                    if (!closed) count.SetLabel("The receiver did not confirm the profile change.");
                }
                finally { if (!closed) dialog.Content.Sensitive = true; }
            };
        }
        async Task RefreshDirectory()
        {
            if (refreshing) return;
            refreshing = true;
            count.SetLabel("Checking the Frequency Directory...");
            var message = await FrequencyDirectory.RefreshAsync();
            refreshing = false;
            if (closed) return;
            if (generation != FrequencyDirectory.Generation) Filter(keep: Selected());
            count.SetLabel($"{message} {rows.Length} listings.");
            try { count.Announce(message, Gtk.AccessibleAnnouncementPriority.Medium); }
            catch (EntryPointNotFoundException) { }
        }
        AddKeys(dialog.Window, (key, modifiers) =>
        {
            if (ReceiverKey(key, modifiers)) return true;
            if (key == Gdk.Constants.KEY_d && modifiers == Gdk.ModifierType.AltMask) { notes.GrabFocus(); return true; }
            if (key == Gdk.Constants.KEY_d && modifiers == Gdk.ModifierType.ControlMask) { ToggleFrequencyFavourite(); return true; }
            if (key != Gdk.Constants.KEY_F5 || modifiers != 0) return false;
            _ = RefreshDirectory();
            return true;
        });
        Filter(opening: true);
        await dialog.ShowAsync();
        closed = true;
        lifetime.Cancel();
        revision++;
    }

    private async Task TuneFMAsync(Gtk.Window owner, FmdxReceiver receiver)
    {
        if (receiverTuner != null) { receiverTuner.Window.Present(); return; }
        if (!CanTuneFM(receiver) || fmRelay is not { } relay) return;
        var kiwi = relay.PlayingSession;
        using var lifetime = new CancellationTokenSource();
        var dialog = new ModalDialog<bool>(owner, "Tune " + receiver.Name, 420);
        decimal[] steps = kiwi == null ? [10, 25, 50, 100, 200] : [0, 1, 5, 9, 10, 12.5m, 100];
        var step = Gtk.DropDown.NewFromStrings(steps.Select(value => value == 0 ? "Automatic" : $"{value} kHz").ToArray());
        step.Selected = (uint)(kiwi == null ? fmStep : kiwiStep);
        var field = Gtk.Entry.New();
        var mono = Gtk.CheckButton.NewWithMnemonic("Force _mono");
        mono.Visible = mono.Sensitive = false;
        var audioStatus = Gtk.Entry.New();
        audioStatus.Editable = false;
        Accessibility.SetLabel(audioStatus, "Audio mode status");
        var feedback = Gtk.Entry.New();
        feedback.Editable = false;
        feedback.SetText("Reading current frequency…");
        step.SetTooltipText("Choose how far Up or Down moves the frequency.");
        field.SetTooltipText("Up or Down tunes one step. Page Up or Page Down tunes ten steps. Type MHz and press Enter to tune.");
        mono.SetTooltipText("Switch this shared receiver between forced mono and automatic stereo.");
        audioStatus.SetTooltipText("Read the confirmed audio mode.");
        feedback.SetTooltipText("Alt+U. Read the frequency, station and tuning response.");
        Accessibility.SetLabel(feedback, "Tuner status");
        dialog.Content.Append(ModalDialog<bool>.Caption("Frequency _step:", step));
        dialog.Content.Append(step);
        dialog.Content.Append(ModalDialog<bool>.Caption("_Frequency in megahertz:", field));
        dialog.Content.Append(field);
        dialog.Content.Append(mono);
        Gtk.DropDown? modes = null;
        var supportedModes = kiwi?.SupportedModes.ToArray() ?? [];
        if (kiwi != null)
        {
            modes = Gtk.DropDown.NewFromStrings(supportedModes.Select(mode => mode.ToString()).ToArray());
            modes.SetTooltipText("Change the demodulation mode for this listening session.");
            modes.Selected = (uint)Math.Max(0, Array.IndexOf(supportedModes, kiwi.Mode));
            dialog.Content.Append(ModalDialog<bool>.Caption("_Demodulation mode:", modes));
            dialog.Content.Append(modes);
        }
        var notice = Gtk.Label.New(kiwi == null ? "Tuning affects everyone listening to this receiver." : $"Your listening range is {kiwi.Band}.");
        notice.Wrap = true;
        dialog.Content.Append(notice);
        var details = Gtk.Box.New(Gtk.Orientation.Vertical, 4);
        details.MarginStart = details.MarginEnd = details.MarginBottom = 12;
        var audioCaption = ModalDialog<bool>.Caption("Audio mode status:", audioStatus);
        audioCaption.Visible = audioStatus.Visible = false;
        details.Append(audioCaption);
        details.Append(audioStatus);
        details.Append(ModalDialog<bool>.Caption("Stat_us:", feedback));
        details.Append(feedback);
        ((Gtk.Box)dialog.Window.GetChild()!).Append(details);
        decimal frequency = 0;
        decimal? pending = null;
        bool sending = false;
        bool changingMode = false;
        bool updatingMode = false;
        bool? forcedMono = null;
        int modeRevision = 0;
        string? stationName = null;
        int tuneRevision = 0;
        string renderedFrequency = "";
        Task frequencyMonitor = Task.CompletedTask;
        void ShowFrequency()
        {
            renderedFrequency = frequency.ToString("0.######");
            field.SetText(renderedFrequency);
            if (field.IsFocus()) field.SelectRegion(0, -1);
        }
        void ReportAudioMode(string message, bool announce = false)
        {
            audioStatus.SetText(message);
            try { if (announce) audioStatus.Announce(message, Gtk.AccessibleAnnouncementPriority.Medium); }
            catch (EntryPointNotFoundException) { }
        }
        void UpdateAudioMode(bool? reported)
        {
            if (reported != forcedMono || audioStatus.GetText().Length == 0)
                ReportAudioMode(reported switch
                {
                    true => "Forced mono.",
                    false => "Automatic stereo.",
                    null => "The receiver has not reported its audio mode."
                });
            forcedMono = reported;
            updatingMode = true;
            mono.Active = reported == true;
            mono.Inconsistent = reported == null;
            mono.Sensitive = reported != null;
            updatingMode = false;
        }
        mono.OnToggled += async (_, _) =>
        {
            if (updatingMode || forcedMono is not bool active) return;
            UpdateAudioMode(active);
            if (changingMode || !CanTuneFM(receiver)) return;
            changingMode = true;
            modeRevision++;
            bool target = !active;
            ReportAudioMode(target ? "Requesting forced mono…" : "Requesting automatic stereo…");
            string message;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                bool confirmed = await FmdxTuner.SetForcedMonoAsync(client, receiver, target,
                    () => relay.IsPlaying, timeout.Token);
                if (lifetime.IsCancellationRequested) return;
                if (confirmed) UpdateAudioMode(target);
                message = confirmed ? target ? "Forced mono." : "Automatic stereo." :
                    "The receiver did not confirm the audio mode.";
            }
            catch (InvalidDataException error) { message = error.Message; }
            catch (Exception error) when (FmFailure(error)) { message = "The receiver did not confirm the audio mode."; }
            finally { changingMode = false; }
            if (!lifetime.IsCancellationRequested) ReportAudioMode(message, announce: true);
        };
        async Task SetFrequency(decimal value)
        {
            if (!CanTuneFM(receiver)) return;
            tuneRevision++;
            frequency = value;
            pending = value;
            if (sending) return;
            sending = true;
            try
            {
                while (pending is { } next && !lifetime.IsCancellationRequested)
                {
                    pending = null;
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(8));
                    string result;
                    try
                    {
                        if (kiwi != null && modes != null)
                        {
                            var mode = supportedModes[modes.Selected];
                            await kiwi.TuneAsync(next, mode, timeout.Token);
                            result = $"Tuning sent for {next:0.######} MHz, {mode}." + FrequencyDirectory.Identify(next);
                        }
                        else
                        {
                            bool confirmed = await FmdxTuner.TuneAsync(client, receiver, next, () => relay.IsPlaying, timeout.Token);
                            result = confirmed ? $"Tuned to {next:0.###} MHz." : "The receiver did not confirm tuning.";
                        }
                    }
                    catch (InvalidDataException error) { result = error.Message; }
                    catch (Exception error) when (FmFailure(error)) { result = "The receiver did not confirm tuning."; }
                    if (!lifetime.IsCancellationRequested && pending == null)
                        feedback.SetText(stationName is { } station ? $"{result} Station: {station}." : result);
                }
            }
            finally { sending = false; }
        }
        void Apply()
        {
            bool valid = kiwi == null ? FmdxTuner.TryFrequency(field.GetText(), out var next) :
                KiwiCatalogue.TryFrequency(field.GetText(), kiwi.Band, out next);
            if (valid)
            {
                renderedFrequency = field.GetText();
                field.SelectRegion(0, -1);
                _ = SetFrequency(next);
            }
            else feedback.SetText(kiwi == null ? "Enter a valid frequency from 64 to 108 MHz." : $"Enter a frequency from {kiwi.Band}.");
        }
        if (kiwi != null && modes != null)
            dialog.AddButton("Frequency di_rectory", () => _ = BrowseFrequencies(dialog.Window, kiwi, receiver, row =>
            {
                modes.Selected = (uint)Array.FindIndex(supportedModes, m => m.ToString() == row.Mode);
                frequency = row.Dial;
                ShowFrequency();
                _ = SetFrequency(row.Dial);
            }, BandChanged));
        void BandChanged(OpenWebRxAudio web)
        {
            frequency = web.Frequency;
            ShowFrequency();
            updatingMode = true;
            supportedModes = web.SupportedModes.ToArray();
            if (modes != null)
            {
                modes.SetModel(Gtk.StringList.New(supportedModes.Select(mode => mode.ToString()).ToArray()));
                modes.Selected = (uint)Math.Max(0, Array.IndexOf(supportedModes, web.Mode));
            }
            updatingMode = false;
            notice.SetLabel($"Your listening range is {web.Band}.");
            feedback.SetText($"Receiver profile changed. {web.Band}.");
        }
        decimal? signalLevel = null;
        Gtk.Button? signal = null;
        if (kiwi is { } listening)
            dialog.AddButton("_Listening Options", async () =>
            {
                var profile = (listening as OpenWebRxAudio)?.Controls.ActiveProfile;
                await ReceiverListeningAsync(dialog.Window, receiver, relay, listening);
                if (lifetime.IsCancellationRequested || listening is not OpenWebRxAudio web || profile == web.Controls.ActiveProfile) return;
                BandChanged(web);
            });
        var tune = dialog.AddButton("_Tune", Apply, isDefault: true, hint: "Enter. Send the frequency and keep tuning.");
        field.ActivatesDefault = true;
        if (kiwi == null)
        {
            signal = dialog.AddButton("Read Si_gnal Level", () =>
            {
                string reading = CanTuneFM(receiver) && signalLevel is decimal dbf
                    ? $"Signal level {(dbf < 0 ? "minus " : "")}{Math.Abs(dbf):0.#} dBf."
                    : "Signal level unavailable.";
                feedback.SetText(reading);
                try { feedback.Announce(reading, Gtk.AccessibleAnnouncementPriority.Medium); }
                catch (EntryPointNotFoundException) { }
            });
            signal.Visible = false;
        }
        if (InternalPlayer != null)
            dialog.AddButton("Now Playing…", OpenReceiverPlayer, hint: "Ctrl+P. Open playback and recording controls.");
        dialog.AddButton("_Close", () => dialog.Finish(false));
        tune.Sensitive = field.Sensitive = false;
        void LostPlayback()
        {
            if (fmRelay == relay && CanTuneFM(receiver)) return;
            lifetime.Cancel();
            dialog.Finish(false);
        }
        FmPlaybackChanged += LostPlayback;
        var keys = Gtk.EventControllerKey.New();
        keys.SetPropagationPhase(Gtk.PropagationPhase.Capture);
        keys.OnKeyPressed += (sender, args) =>
        {
            if (args.Keyval == Gdk.Constants.KEY_p && (args.State & Modifiers) == Gdk.ModifierType.ControlMask && InternalPlayer != null)
            {
                OpenReceiverPlayer();
                return true;
            }
            if (ReceiverKey(args.Keyval, args.State & Modifiers)) return true;
            if (!field.IsFocus() || !field.Sensitive || (args.State & Modifiers) != 0) return false;
            const int pageSteps = 10;
            int count = args.Keyval switch
            {
                Gdk.Constants.KEY_Up => 1,
                Gdk.Constants.KEY_Down => -1,
                Gdk.Constants.KEY_Page_Up => pageSteps,
                Gdk.Constants.KEY_Page_Down => -pageSteps,
                _ => 0
            };
            if (count == 0) return false;
            decimal selected = steps[step.Selected];
            if (selected == 0 && kiwi != null && modes != null)
                selected = kiwi.AutomaticStepKHz(frequency, supportedModes[modes.Selected]);
            decimal offset = count * selected / 1000m;
            decimal next = Math.Clamp(frequency + offset,
                kiwi?.Band.Minimum ?? FmdxTuner.MinimumFm, kiwi?.Band.Maximum ?? FmdxTuner.MaximumFm);
            if (next != frequency)
            {
                _ = SetFrequency(next);
                ShowFrequency();
            }
            return true;
        };
        dialog.Window.AddController(keys);
        receiverTuner = dialog;
        var shown = dialog.ShowAsync();
        async Task FollowFrequencyAsync()
        {
            using var timer = new PeriodicTimer(FmdxTuner.FrequencyRefreshInterval);
            try
            {
                while (await timer.WaitForNextTickAsync(lifetime.Token))
                {
                    if (sending || changingMode || shown.IsCompleted || !CanTuneFM(receiver)) continue;
                    int revision = tuneRevision;
                    int audioRevision = modeRevision;
                    var reported = await FmdxTuner.ReadLiveStateAsync(client, receiver, lifetime.Token);
                    if (!shown.IsCompleted && !lifetime.IsCancellationRequested && mono.Visible && !changingMode &&
                        audioRevision == modeRevision && CanTuneFM(receiver) && reported is { } mode)
                        UpdateAudioMode(mode.ForcedMono);
                    if (shown.IsCompleted || lifetime.IsCancellationRequested || sending || revision != tuneRevision ||
                        !CanTuneFM(receiver) || reported is not { } value) continue;
                    signalLevel = value.SignalLevel;
                    if (signal != null) signal.Visible = signalLevel != null;
                    bool frequencyChanged = value.Frequency != frequency;
                    if (!frequencyChanged && value.StationName == stationName) continue;
                    frequency = value.Frequency;
                    stationName = value.StationName;
                    if (frequencyChanged && (!field.IsFocus() || field.GetText() == renderedFrequency)) ShowFrequency();
                    var station = stationName != null ? $" Station: {stationName}." : "";
                    var number = frequency.ToString("0.###");
                    var message = $"Frequency: {number} MHz.{station}";
                    feedback.SetText(message);
                    try { if (frequencyChanged) feedback.Announce(number, Gtk.AccessibleAnnouncementPriority.Medium); }
                    catch (EntryPointNotFoundException) { }
                }
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        }
        try
        {
            using var initial = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            initial.CancelAfter(TimeSpan.FromSeconds(8));
            try
            {
                if (kiwi != null)
                {
                    frequency = kiwi.Frequency;
                    tune.Sensitive = field.Sensitive = true;
                    ShowFrequency();
                    field.GrabFocus();
                    field.SelectRegion(0, -1);
                    feedback.SetText($"Frequency: {frequency:0.######} MHz." + FrequencyDirectory.Identify(frequency));
                    await shown;
                    return;
                }
                bool supportsMono = await FmdxTuner.VerifyGuestControlsAsync(client, receiver, initial.Token);
                var state = await FmdxTuner.ReadLiveStateAsync(client, receiver, initial.Token) ??
                    throw new InvalidDataException("Could not read the receiver frequency.");
                frequency = state.Frequency;
                stationName = state.StationName;
                if (!shown.IsCompleted)
                {
                    signalLevel = state.SignalLevel;
                    if (signal != null) signal.Visible = signalLevel != null;
                    tune.Sensitive = field.Sensitive = true;
                    if (supportsMono)
                    {
                        mono.Visible = audioCaption.Visible = audioStatus.Visible = true;
                        notice.SetLabel("Frequency and audio mode changes affect everyone listening.");
                        UpdateAudioMode(state.ForcedMono);
                    }
                    ShowFrequency();
                    field.GrabFocus();
                    field.SelectRegion(0, -1);
                    feedback.SetText($"Frequency: {frequency:0.###} MHz." +
                        (stationName is { } station ? $" Station: {station}." : ""));
                    frequencyMonitor = FollowFrequencyAsync();
                }
            }
            catch (Exception error) when (FmFailure(error))
            {
                if (!shown.IsCompleted) feedback.SetText(error is InvalidDataException ? error.Message : "Could not read the receiver frequency.");
            }
            await shown;
        }
        finally
        {
            lifetime.Cancel();
            await frequencyMonitor;
            if (kiwi == null) fmStep = (int)step.Selected;
            else kiwiStep = (int)step.Selected;
            receiverTuner = null;
            FmPlaybackChanged -= LostPlayback;
        }
    }

    private static bool FmFailure(Exception error) => error is IOException or HttpRequestException or InvalidDataException or
        OperationCanceledException or System.Net.WebSockets.WebSocketException or System.Text.Json.JsonException;
}
