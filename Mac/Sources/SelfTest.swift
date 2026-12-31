import AppKit
import Carbon.HIToolbox

func selfTest() throws {
    func require(_ passed: @autoclosure () -> Bool, _ label: String) throws {
        if !passed() { throw UpdateFailure.invalid(label) }
    }

    try require(RadioGenreCatalog.names.count >= 150 && Set(RadioGenreCatalog.names).count == RadioGenreCatalog.names.count &&
                RadioGenreCatalog.filtered(" afroBEATS ") == ["Afrobeats"] && RadioGenreCatalog.filtered("forro") == ["Forró"] &&
                RadioGenreCatalog.filtered("dub").contains("Dubstep") && RadioGenreCatalog.filtered("unknown genre").isEmpty,
                "The desktop picker filters the full bundled genre catalogue")

    let savedReceiver = Station(name: "Saved FM", url: "https://Radio.Example:443/subpath", format: FMReceiver.mediaFormat,
                                bitrate: nil, foundOn: "https://radio.example/")
    let receiver = FMReceiver(name: "Public FM", city: "", country: "", countryName: "",
                              address: URL(string: "https://radio.example/subpath/")!)
    let fallbackReceiver = FMReceiver(name: "Previous selection", city: "", country: "", countryName: "",
                                      address: URL(string: "https://other.example/")!)
    let temporaryQueueEntry = Station(name: "Short-lived", url: "https://example.com/audio?token=secret", format: "MP3",
                            bitrate: nil, foundOn: "https://example.com/")
    let queueData = DesktopQueue.encode([receiver.station, temporaryQueueEntry, fallbackReceiver.station])
    try require(DesktopQueue.restore(queueData, current: receiver.station).map(\.url) ==
                [receiver.station.url, fallbackReceiver.station.url] &&
                !String(decoding: queueData, as: UTF8.self).contains("secret"), "Restore safe receiver order")
    try require(DesktopQueue.restore(queueData, current: temporaryQueueEntry).isEmpty, "Ignore a stale playback queue")
    let restoredQueue = DesktopQueue.restore(queueData, current: receiver.station)
    try require(DesktopQueue.neighbour(restoredQueue, current: receiver.station, delta: -1) == nil &&
                DesktopQueue.neighbour(restoredQueue, current: receiver.station, delta: 1)?.url == fallbackReceiver.station.url &&
                DesktopQueue.neighbour(restoredQueue, current: fallbackReceiver.station, delta: 1) == nil,
                "Stop at the first and last playback items")
    for format in [FMReceiver.mediaFormat, "OpenWebRX receiver"] {
        let page = "http://167.248.204.133:8080/receiver/"
        let row = Station(name: "HTTP receiver", url: page, format: format, bitrate: nil, foundOn: page)
        try require(FMReceiver.from(row)?.address.absoluteString == page, "Public HTTP receivers keep their port and path")
    }
    let savedAddress = FMReceiver.from(savedReceiver)?.address
    try require(savedAddress == receiver.address &&
                FMReceiver.preferredIndex(in: [fallbackReceiver, receiver], playing: savedAddress, fallback: fallbackReceiver.address) == 1 &&
                FMReceiver.preferredIndex(in: [fallbackReceiver], playing: savedAddress, fallback: fallbackReceiver.address) == 0,
                "The FM picker reveals a playing favourite by its canonical address within the current filter")

    guard let failureData = SearchCompletionCue.failureData else { throw UpdateFailure.invalid("Missing failure cue") }
    try require(failureData.count == 18462 && NSSound(data: failureData) != nil, "Failure cue decodes as a sound")
    try require(SearchCompletionCue.select(verifiedStreams: 0, enabled: true, cancelled: false) == .failure &&
                SearchCompletionCue.select(verifiedStreams: 1, enabled: true, cancelled: false) == .success &&
                SearchCompletionCue.select(verifiedStreams: 0, enabled: true, cancelled: true) == nil &&
                SearchCompletionCue.select(verifiedStreams: 0, enabled: false, cancelled: false) == nil,
                "Different completion cues for success and failure; no cue for muted or cancelled scans")

    let root = FileManager.default.temporaryDirectory.appendingPathComponent("StreamSift-test-\(UUID().uuidString)")
    try FileManager.default.createDirectory(at: root, withIntermediateDirectories: false)
    defer { try? FileManager.default.removeItem(at: root) }
    let store = "me.onj.streamsift.test.\(UUID().uuidString)"
    let defaults = UserDefaults(suiteName: store)!
    defer { defaults.removePersistentDomain(forName: store) }
    var prefs = Preferences(reading: defaults)
    try require(prefs.appearance == .system && prefs.sounds && prefs.startupUpdates && prefs.mediaPlayer == .automatic &&
                prefs.folder == Preferences.defaultFolder, "Initial settings")
    try require(AppearanceChoice.system.appKitAppearance == nil && AppearanceChoice.light.appKitAppearance?.name == .aqua &&
                AppearanceChoice.dark.appKitAppearance?.name == .darkAqua, "System, Light and Dark map to native appearances")
    defaults.set("unknown", forKey: "Appearance")
    try require(Preferences(reading: defaults).appearance == .system, "An unknown appearance follows the system")
    defaults.set(false, forKey: "CheckUpdatesAtStartup")
    try require(!Preferences(reading: defaults).startupUpdates && !Preferences(reading: defaults).installUpdatesSilently,
                "A startup update opt-out stays off and older settings do not opt in to silent updates")
    defaults.set(true, forKey: "CheckUpdatesAtStartup")
    let savedPlayerPath = root.appendingPathComponent("Portable Player.app").path
    defaults.set("custom", forKey: "MediaPlayer")
    defaults.set(savedPlayerPath, forKey: "CustomPlayerPath")
    Preferences(reading: defaults).save(to: defaults)
    try require(defaults.string(forKey: "MediaPlayer") == "custom" &&
                defaults.string(forKey: "CustomPlayerPath") == savedPlayerPath,
                "A selected custom player survives saving even if the app is currently unavailable")
    try require(MediaPlayerChoice.choices(customPath: nil) == [.automatic, .vlc, .fastPlay] &&
                MediaPlayerChoice.choices(customPath: savedPlayerPath) == [.automatic, .vlc, .fastPlay, .custom],
                "The player list includes Custom only after a path is chosen")
    prefs.sounds = false
    prefs.startupUpdates = true
    prefs.installUpdatesSilently = true
    prefs.mediaPlayer = .vlc
    prefs.appearance = .dark
    prefs.recordingFolder = root.appendingPathComponent("Test recordings").path
    prefs.recordingFormat = "FLAC"
    prefs.skipSilenceDb = -60
    prefs.playerHotkeys = ["Command Shift Keypad Plus", "Option Shift Page Down", "Unassigned"]
    prefs.customFolder = root.path
    prefs.save(to: defaults)
    try require(prefs == Preferences(reading: defaults), "Settings round trip")
    try MainActor.assumeIsolated {
        _ = NSApplication.shared
        let settings = PreferencesWindow(current: prefs, currentFolder: root, manual: {},
            changeFolder: { _, _, _ in }, syncFavourites: { _ in }, apply: { _ in true })
        let window = settings.window
        guard let tabs = window.initialFirstResponder as? SettingsTabs else {
            throw UpdateFailure.invalid("Settings start on the tab control")
        }
        func key(_ code: Int, _ character: String, modifiers: NSEvent.ModifierFlags = []) -> NSEvent {
            NSEvent.keyEvent(with: .keyDown, location: .zero, modifierFlags: modifiers, timestamp: 0,
                windowNumber: window.windowNumber, context: nil, characters: character,
                charactersIgnoringModifiers: character, isARepeat: false, keyCode: UInt16(code))!
        }
        try require(window.makeFirstResponder(tabs), "The settings tab control takes keyboard focus")
        for item in tabs.tabViewItems {
            tabs.selectTabViewItem(item)
            for control in window.keyOrder?() ?? [] {
                try require(control.accessibilityHelp()?.isEmpty == false, "Missing Settings help on \(control)")
            }
        }
        tabs.selectTabViewItem(withIdentifier: "Global hotkeys")
        window.sendEvent(key(kVK_Tab, "\t"))
        guard let capture = window.focusedView as? NSTextField else {
            throw UpdateFailure.invalid("Global hotkeys must accept a shortcut directly instead of offering presets")
        }
        try require(capture.stringValue == prefs.playerHotkeys[0] && capture.accessibilityLabel() == "Play or pause" &&
                    window.helpControl === capture, "Saved hotkeys, names and F1 help follow keyboard focus")
        let presets = ((1...12).map { "F\($0)" } + ["Minus", "Equals", "Keypad Minus", "Keypad Plus"]).map { "Command Shift " + $0 }
            + ["Page Up", "Page Down", "Home", "End"].map { "Option Shift " + $0 }
        for saved in presets {
            try require(PlaybackShortcut(saved: saved)?.name == saved, "Keep the original shortcut \(saved)")
        }
        try require(PlaybackShortcut(saved: "Control Command F20")?.code == kVK_F20 &&
                    PlaybackShortcut(saved: "Control F12")?.modifiers == controlKey &&
                    PlaybackShortcut(saved: "Option Shift Keypad 4")?.code == kVK_ANSI_Keypad4 &&
                    PlaybackShortcut(saved: "Command W") == nil && PlaybackShortcut(saved: "Shift J") == nil,
                    "Parse custom shortcuts without capturing typing or common commands")
        try require(window.performKeyEquivalent(with: key(kVK_PageUp, "", modifiers: [.shift, .option, .function])) &&
                    capture.stringValue == "Option Shift Page Up", "Capture navigation keys before menu commands")
        window.sendEvent(key(kVK_ANSI_J, "j", modifiers: [.command, .shift]))
        try require(capture.stringValue == "Command Shift J" && capture.accessibilityValue() == capture.stringValue,
                    "Capture a custom global hotkey and expose its value to VoiceOver")
        window.sendEvent(key(kVK_UpArrow, ""))
        try require(capture.stringValue == "Command Shift J", "Plain arrows cannot replace a shortcut")
        window.sendEvent(key(kVK_Delete, ""))
        try require(capture.stringValue == "Unassigned", "Delete clears the shortcut")
        window.sendEvent(key(kVK_Tab, "\t", modifiers: .shift))
        try require(window.focusedView === tabs, "Shift+Tab leaves hotkey capture")
        for name in PlaybackKeys.names {
            window.sendEvent(key(kVK_Tab, "\t"))
            try require(window.focusedView is PlaybackKeyField && window.focusedView?.accessibilityLabel() == name,
                        "Tab reaches \(name)")
        }
        window.sendEvent(key(kVK_Tab, "\t"))
        try require((window.focusedView as? NSButton)?.title == "Cancel", "Tab leaves the last hotkey")
        window.makeFirstResponder(tabs)
        tabs.selectTabViewItem(at: 0)
        let right = String(UnicodeScalar(NSRightArrowFunctionKey)!)
        window.sendEvent(key(kVK_RightArrow, right))
        try require(tabs.selectedTabViewItem?.identifier as? String == "Playlists and Favourites",
                    "Right arrow selects Playlists and Favourites")
        window.sendEvent(key(kVK_Tab, "\t"))
        try require(window.focusedView?.accessibilityLabel() == "Choose Playlists and Favourites Folder",
                    "Tab enters Playlists and Favourites on the folder chooser")
        window.sendEvent(key(kVK_Tab, "\t", modifiers: .shift))
        try require(window.focusedView === tabs, "Shift+Tab returns to the tabs")
        window.sendEvent(key(kVK_RightArrow, right))
        try require(tabs.selectedTabViewItem?.identifier as? String == "Recording", "Right arrow selects Recording")
        window.sendEvent(key(kVK_Tab, "\t"))
        try require(window.focusedView?.accessibilityLabel() == "Recording format" &&
                    (window.focusedView as? NSPopUpButton)?.titleOfSelectedItem == "FLAC", "Tab reaches the saved recording format")
        window.sendEvent(key(kVK_Tab, "\t"))
        try require(window.focusedView?.accessibilityLabel() == "Choose Recording Folder", "Tab reaches the recording folder chooser")
        window.sendEvent(key(kVK_Tab, "\t"))
        window.sendEvent(key(kVK_Tab, "\t"))
        try require(window.focusedView?.accessibilityLabel() == "Skip silence" &&
                    (window.focusedView as? NSPopUpButton)?.titleOfSelectedItem == "-60 dBFS", "Tab reaches saved silence threshold")
        window.sendEvent(key(kVK_Tab, "\t", modifiers: .shift))
        window.sendEvent(key(kVK_Tab, "\t", modifiers: .shift))
        window.sendEvent(key(kVK_Tab, "\t", modifiers: .shift))
        window.sendEvent(key(kVK_Tab, "\t", modifiers: .shift))
        try require(window.focusedView === tabs, "Recording returns to the tabs")
        window.sendEvent(key(kVK_RightArrow, right))
        try require(tabs.selectedTabViewItem?.identifier as? String == "Updates",
                    "The tab strip retains arrow navigation after returning to it")
        try FMTuningSheet.checkKeyboardNavigation(receiver: receiver)
        var playerCommand = -1
        for (level, down, up) in [(0, 0, 1), (1, 0, 2), (10, 9, 11), (19, 18, 20),
                                  (20, 19, 25), (22, 20, 27), (25, 20, 30), (99, 94, 100), (100, 95, 100)] {
            try require(DesktopPlayerPanel.steppedVolume(level, up: false) == down &&
                        DesktopPlayerPanel.steppedVolume(level, up: true) == up, "Volume shortcut step at \(level)%")
        }
        let player = DesktopPlayerPanel(setVolume: { _ in }, seek: { _ in }, run: { playerCommand = $0 })
        player.update("No audio selected.", false, false, canGoBack: false, canGoForward: false, prefs, track: false, elapsed: 0, duration: nil)
        guard let order = player.window.keyOrder?(), let close = order.last,
              player.window.makeFirstResponder(close) else { throw UpdateFailure.invalid("Focus Now Playing Close") }
        for target in order {
            player.window.sendEvent(key(kVK_Tab, "\t"))
            try require(player.window.focusedView === target, "Now Playing Tab reaches every control after Close")
        }
        for target in order.reversed().dropFirst() + [close] {
            player.window.sendEvent(key(kVK_Tab, "\t", modifiers: .shift))
            try require(player.window.focusedView === target, "Now Playing Shift Tab reaches every control")
        }
        player.update("Playing: Example", true, false, canGoBack: true, canGoForward: true, prefs, track: true, elapsed: 3, duration: 180)
        let active = player.window.keyOrder?() ?? []
        try require(active.count == 11 && active.first?.accessibilityLabel() == "Playback status" &&
                    active.contains { ($0 as? NSButton)?.title == "Schedule Recording…" },
                    "Now Playing includes the track position and all transport buttons")
        var playerHints = Set<String>()
        for target in active {
            player.window.sendEvent(key(kVK_Tab, "\t"))
            try require(player.window.focusedView === target, "Now Playing Tab follows the active track controls")
            try require(playerHints.insert(player.focusedHelp()).inserted, "Each Now Playing control has distinct F1 help")
        }
        player.update("Playing: Last", true, false, canGoBack: true, canGoForward: false, prefs, track: true, elapsed: 3, duration: 180)
        let available = player.window.keyOrder?().compactMap { ($0 as? NSButton)?.title } ?? []
        try require(available.contains("Previous") && !available.contains("Next"), "Disable Next at end of queue")
        player.window.sendEvent(key(kVK_ANSI_U, "u", modifiers: .command))
        try require(player.window.focusedView === active.first, "Command U focuses playback status")
        try require(player.window.playerKey?(kVK_ANSI_T, .command) == false && playerCommand == -1, "Files cannot tune")
        player.update("Receiver", true, false, canGoBack: false, canGoForward: false, prefs, track: false, elapsed: 0, duration: nil, tunable: true)
        try require(player.window.playerKey?(kVK_ANSI_T, .command) == true && playerCommand == 5, "Command T tunes in Now Playing")
        try require(player.window.playerKey?(kVK_ANSI_H, .control) == true && playerCommand == 7 &&
                    player.window.playerKey?(kVK_ANSI_H, .command) == false, "Control H schedules and Command H stays available for Hide")
        if let tune = player.window.keyOrder?().first(where: { ($0 as? NSButton)?.title == "Tune…" }) {
            player.window.makeFirstResponder(tune)
            try require(player.focusedHelp().contains("Command+T"), "Tune has contextual keyboard help")
            player.window.sendEvent(key(kVK_ANSI_U, "u", modifiers: .command))
        }
        player.window.help?()
        guard let help = player.window.attachedSheet as? KeyboardWindow, let body = help.focusedView as? NSTextView else {
            throw UpdateFailure.invalid("F1 focuses the Now Playing help text")
        }
        let instructions = body.string.components(separatedBy: "\n")
        try require(ContextGuide.helpLines("Command T. Tune. F5 refreshes.\r\n\r\nTry 98.8 MHz. Escape closes.") ==
                    "Command T. Tune.\nF5 refreshes.\n\nTry 98.8 MHz.\nEscape closes.", "Help splits actions and preserves shortcuts")
        try require(instructions.count > 5 && instructions.contains { $0.hasPrefix("Command+Option+R") },
                    "Now Playing help gives each shortcut its own line")
        player.window.endSheet(help)
    }
    var history = SearchHistory(reading: defaults)
    try require(history.entries.isEmpty, "No default history")
    let failed = history.remember("radio.example/no-stream", verifiedStreams: 0, in: defaults)
    try require(!failed, "An unsuccessful search is not remembered")
    for address in ["radio.example/live?token=private", "radio.example/live#private", "https://user@radio.example/live"] {
        let saved = history.remember(address, verifiedStreams: 1, in: defaults)
        try require(!saved, "Sensitive addresses are not remembered")
    }
    for index in 0...SearchHistory.capacity {
        _ = history.remember("radio.example/\(index)", verifiedStreams: 1, in: defaults)
    }
    try require(history.entries.count == 10 && history.entries.first == "radio.example/10" &&
                history.entries.last == "radio.example/1", "Newest first and oldest evicted")
    _ = history.remember(" RADIO.EXAMPLE/5 ", verifiedStreams: 1, in: defaults)
    try require(history.entries.first == "RADIO.EXAMPLE/5" && !history.entries.contains("radio.example/5") &&
                SearchHistory(reading: defaults).entries == history.entries, "Deduplicated history survives relaunch")
    history.clear(in: defaults)
    try require(SearchHistory(reading: defaults).entries.isEmpty && Preferences(reading: defaults) == prefs,
                "Clear only search history")
    try require(Preferences.validFolder("path/to/folder") == nil &&
                Preferences.validFolder("/tmp/\nfolder") == nil, "Invalid paths")
    try require(Playlist.stem("...") == "Stream" && Playlist.stem("a/b:c") == "a_b_c", "Playlist filenames")
    let row = Station(name: "Lyd \u{e9}\nFM", url: "https://radio.example/stream", format: "MP3", bitrate: 320,
                      foundOn: "https://radio.example/")
    let quiet = Station(name: "Able", url: "https://radio.example/quiet", format: "AAC", bitrate: 48, foundOn: "")
    let savedRadio = Station(name: "Lyd é FM", url: row.url, format: row.format, bitrate: row.bitrate, foundOn: row.foundOn)
    var titledRadio = savedRadio
    titledRadio.foundOn += "?source=fixture"
    titledRadio.scanTitle = "Example song"
    try require(titledRadio.listLabel(named: titledRadio.name).hasSuffix("Playing, Example song") &&
                DetailRow.rows(for: titledRadio, selectedCount: 1).contains { $0.kind == .scanTitle && $0.label == "Playing" && $0.value == "Example song" } &&
                Favourites.merge([], with: [titledRadio]).first?.foundOn == titledRadio.url &&
                Favourites.merge([], with: [titledRadio]).first?.scanTitle == nil,
                "Title snapshots are readable and Favourites retain only safe station data")
    let savedTrack = Station(name: "Evening, café", url: "https://radio.example/test.mp2", format: "MP2", bitrate: nil,
                             foundOn: row.foundOn, isTrack: true)
    let savedFavourites = Favourites.merge([savedRadio], with: [row, savedRadio, savedTrack])
    try Favourites.save(savedFavourites, to: defaults)
    try require(Favourites.read(from: defaults) == [savedRadio, savedTrack] &&
                Favourites.random(in: savedFavourites, avoiding: savedRadio.url) == savedTrack,
                "Favourites persist and random avoids the previously played entry")
    let favouritesPlaylist = root.appendingPathComponent("Favourites.m3u8")
    try Favourites.exportPlaylist(savedFavourites, to: favouritesPlaylist)
    let favouriteImport = try Favourites.importPlaylist(favouritesPlaylist)
    try require(favouriteImport.skipped == 0 && favouriteImport.isStreamSiftExport &&
                favouriteImport.stations.map(\.name) == savedFavourites.map(\.name) &&
                favouriteImport.stations.map(\.url) == savedFavourites.map(\.url) &&
                favouriteImport.stations.map(\.format) == ["MP3", "MP2"] &&
                favouriteImport.stations.map { $0.isTrack == true } == [false, true],
                "Native scanner preserves names, URLs, formats and kinds across M3U8 transfer")
    let pls = root.appendingPathComponent("Radio Mix.pls")
    try "[playlist]\nFile1=\(savedRadio.url)\nTitle1=Radio Example\nLength1=-1\nFile2=\(savedTrack.url)\nLength2=42\n".write(to: pls, atomically: true, encoding: .utf8)
    let radioMix = try Favourites.importPlaylist(pls)
    let legacy = Favourites.readGroups(from: defaults)
    let memberships = [FavouriteGroup(key: "", stations: [savedRadio, savedTrack]),
                       FavouriteGroup(key: "Imported", stations: [savedRadio, savedTrack])]
    let removed = Favourites.removing([savedRadio.url, savedTrack.url], from: memberships, key: "")
    try require(removed == [memberships[1]], "Bulk removal keeps copies in the other playlist")
    try require(Favourites.removing([savedRadio.url, savedTrack.url], from: memberships, key: nil).isEmpty,
                "Bulk removal from All Favourites applies to every playlist")
    let added = Favourites.adding(radioMix.stations, to: legacy, key: Favourites.playlistKey(for: pls))
    try require(!radioMix.isStreamSiftExport && radioMix.stations.first?.name == "Radio Example" &&
                radioMix.stations.last?.isTrack == true && legacy.first?.key == "" &&
                added.added == 2 && added.groups.last?.name == "Radio Mix",
                "PLS imports keep group membership, titles, track type and migrated favourites")
    try Favourites.saveGroups(added.groups, to: defaults)
    let afterDeletion = Favourites.readGroups(from: defaults).filter { $0.key != "Radio Mix" }
    try Favourites.saveGroups(afterDeletion, to: defaults)
    try require(Favourites.readGroups(from: defaults).flatMap(\.stations) == savedFavourites,
                "Removing a playlist preserves matching entries from another group")
    let shared = root.appendingPathComponent("Shared")
    try FileManager.default.createDirectory(at: shared, withIntermediateDirectories: false)
    let remoteGroups = [FavouriteGroup(key: "Radio Mix", stations: [savedRadio, savedTrack])]
    let remote = try Favourites.sync(shared, groups: remoteGroups, checkpoint: nil, merge: false)
    let offline = Station(name: "HTTP Example", url: "http://radio.example/live", format: "MP3", bitrate: nil,
                          foundOn: "http://radio.example/")
    let macGroups = [FavouriteGroup(key: "", stations: [offline])]
    let joined = try Favourites.sync(shared, groups: macGroups, checkpoint: nil, merge: false)
    try require(joined.checkpoint != remote.checkpoint && joined.groups?.map(\.key) == ["", "Radio Mix"] &&
                joined.groups?.flatMap(\.stations).map(\.url) == [offline.url, savedRadio.url, savedTrack.url],
                "Shared sync includes public HTTP favourites alongside the other device's groups")
    let nextRemote = macGroups + [FavouriteGroup(key: "Radio Mix", stations: [savedTrack])]
    _ = try Favourites.sync(shared, groups: nextRemote, checkpoint: joined.checkpoint, merge: false)
    let updated = try Favourites.sync(shared, groups: joined.groups ?? [], checkpoint: joined.checkpoint, merge: false)
    try require(updated.groups?.flatMap(\.stations).map(\.url) == [offline.url, savedTrack.url],
                "Shared sync applies remote deletions without losing public HTTP favourites")
    let renamed = Station(name: "Local Name", url: savedTrack.url, format: savedTrack.format, bitrate: nil,
                          foundOn: savedTrack.foundOn, isTrack: true)
    let localEdit = [FavouriteGroup(key: "Radio Mix", stations: [renamed])]
    _ = try Favourites.sync(shared, groups: remoteGroups, checkpoint: updated.checkpoint, merge: false)
    do {
        _ = try Favourites.sync(shared, groups: localEdit, checkpoint: updated.checkpoint, merge: false)
        try require(false, "Divergent copies must require confirmation")
    } catch SharedFavouritesError.conflict {}
    let merged = try Favourites.sync(shared, groups: localEdit, checkpoint: updated.checkpoint, merge: true)
    try require(merged.groups?.flatMap(\.stations).map(\.name) == [renamed.name, savedRadio.name],
                "An explicit shared merge keeps the Mac name and includes favourites from the other device")
    let playlistRow = Station(name: "Station", url: "https://radio.example/live", format: "MP3", bitrate: nil,
                              foundOn: "https://radio.example/channels/playlist.m3u")
    let playlistDetails = DetailRow.rows(for: playlistRow, selectedCount: 1)
    try require(playlistDetails[0].sourcePlaylist == nil && playlistDetails[1].sourcePlaylist?.name == "channels" &&
                playlistDetails[1].sourcePlaylist?.url == playlistRow.foundOn, "playlist source favourite")
    let addressed = Station(name: "Example", url: "https://radio.example:9020/stream?token=fixture",
                            format: "MP3", bitrate: 128, foundOn: "https://radio.example/list", listeners: 0)
    let detail = DetailRow.rows(for: addressed, selectedCount: 2)
    try require(detail.first?.value == addressed.url && detail.first?.address?.absoluteString == addressed.url &&
                detail.first?.server?.absoluteString == "https://radio.example:9020/" &&
                detail[0].enterCommand == .search && detail[1].enterCommand == .search &&
                detail[1].address?.absoluteString == addressed.foundOn && detail[1].server == nil &&
                detail[2].address == nil && detail.contains { $0.kind == .listeners && $0.value == "0" } &&
                detail.last?.text == "Selection: Details for the first of 2 streams" &&
                DetailRow.rows(for: nil, selectedCount: 0).isEmpty, "Detail actions target the raw address and its exact server")
    let hls = try JSONDecoder().decode(Station.self, from: Data(#"{"name":"Live","url":"https://radio.example:9020/hls/live?token=fixture","format":"HLS","foundOn":"https://radio.example:9020/hls/live?token=fixture"}"#.utf8))
    let direct = DetailRow.rows(for: hls, selectedCount: 2)
    try require(LastResults.read(from: defaults) == nil, "No saved results on first launch")
    let safe = Station(name: "Able", url: "https://radio.example:9020/quiet", format: "AAC", bitrate: 48,
                       foundOn: "https://radio.example:9020/list", listeners: 0)
    let stable = Station(name: "Lyd FM", url: "https://radio.example/stream", format: "MP3", bitrate: 320,
                         foundOn: "https://radio.example/")
    let local = Station(name: "Local", url: "http://127.0.0.1/stream", format: "MP3", bitrate: 320, foundOn: stable.foundOn)
    let temporary = Station(name: "Live", url: "https://radio.example/opaque-session/playlist.m3u8", format: "HLS", bitrate: nil,
                            foundOn: stable.foundOn)
    let video = Station(name: "Video", url: "https://radio.example/opaque-session/video.mp4", format: "MP4 video", bitrate: nil,
                        foundOn: stable.foundOn, isVideo: true)
    let trackReply = try JSONDecoder().decode(SearchResult.self, from: Data(#"""
        {"stations":[{"name":"Theme","url":"https://radio.example/opaque-session/track.mp3","format":"MP3",
        "foundOn":"https://radio.example/opaque-session/track.mp3","isTrack":true}],"requests":1,"unreachable":0,"limitReached":false}
        """#.utf8))
    let (track, trackSummary) = (trackReply.stations[0], trackReply.summary)
    try require(track.listLabel(named: track.name) == "Theme, Track, MP3" && trackSummary == "1 track found. Checked 1 address." &&
                DetailRow.rows(for: track, selectedCount: 1).first?.label == "Track address", "Direct tracks have accessible track labels")
    var small = track
    small.fileSizeBytes = 100
    small.dateModified = "2025-01-01T00:00:00"
    var large = track
    large.fileSizeBytes = 9_000_000_000
    large.dateModified = "2020-01-01T00:00:00"
    let tracks = [track, small, large]
    let largest = ResultView(order: .fileSizeDescending)
    try require(ResultView.availableOrders(tracks) == [.search, .nameAscending, .nameDescending, .dateModifiedDescending,
                    .dateModifiedAscending, .fileSizeDescending, .fileSizeAscending] &&
                !ResultView.availableOrders([safe]).contains(.fileSizeAscending) && largest.retainingAvailable(in: [track]).order == .search,
                "Directory sort choices are limited to metadata present in the results")
    try require(largest.apply(tracks) == [large, small, track] && ResultView(order: .fileSizeAscending).apply(tracks) == [small, large, track] &&
                ResultView(order: .dateModifiedDescending).apply(tracks) == [small, large, track] &&
                ResultView(order: .dateModifiedAscending).apply(tracks) == [large, small, track], "Directory sorting puts missing values last")
    let fileTable = StreamTable()
    let nameColumn = NSTableColumn(identifier: NSUserInterfaceItemIdentifier(FileResultColumn.name.rawValue))
    nameColumn.title = "Stream"
    fileTable.addTableColumn(nameColumn)
    fileTable.setFileColumns(true)
    var recorded = track
    recorded.fileSizeLabel = "631 KiB"
    recorded.dateModifiedLabel = "5 December 2019, 13:38"
    try require(fileTable.tableColumns.map(\.title) == ["Name", "Format", "Size", "Date modified"] && fileTable.headerView != nil &&
                [FileResultColumn.name, .format, .size, .dateModified].map { $0.value(for: recorded, named: "Theme") } == ["Theme", "MP3", "631 KiB", "5 December 2019, 13:38"] &&
                FileResultColumn.size.value(for: track, named: "Theme") == "Not listed" &&
                FileResultColumn.reviewLine(for: recorded, named: "Theme") == "Theme, MP3, Size 631 KiB, Date modified 5 December 2019, 13:38",
                "Native directory columns and the full review line present the listed metadata")
    var episode = recorded
    episode.isPodcastEpisode = true
    episode.datePublished = "2026-11-25T15:30:00.0000000Z"
    episode.datePublishedLabel = "25 November 2026, 15:30"
    episode.episodeDurationSeconds = 3784
    episode.episodeDurationLabel = "1:03:04"
    episode.podcastComment = String(repeating: "x", count: 170) + "\nComplete notes."
    var laterEpisode = episode
    laterEpisode.datePublished = "2026-11-26T15:30:00.0000000Z"
    laterEpisode.episodeDurationSeconds = 60
    var bookmarks = ListeningHistory()
    var firstPodcast = episode
    firstPodcast.podcastEpisodeKey = String(repeating: "a", count: 64)
    laterEpisode.podcastEpisodeKey = String(repeating: "b", count: 64)
    bookmarks.save(firstPodcast, seconds: 78)
    bookmarks.save(laterEpisode, seconds: 12)
    let historyData = try JSONEncoder().encode(bookmarks)
    var restoredHistory = try JSONDecoder().decode(ListeningHistory.self, from: historyData)
    restoredHistory.save(laterEpisode, seconds: 0, finished: true)
    try require(restoredHistory.position(firstPodcast) == 78 && restoredHistory.position(laterEpisode) == 0 &&
                !restoredHistory.isPlayed(firstPodcast) && restoredHistory.isPlayed(laterEpisode) &&
                ResultView(order: .playedFirst).apply([firstPodcast, laterEpisode], isPlayed: restoredHistory.isPlayed).first == laterEpisode,
                "Independent episode positions, completion and played sorting")
    laterEpisode.podcastEpisodeKey = nil
    fileTable.setFileColumns(true, podcasts: true)
    let comment = DetailRow.rows(for: episode, selectedCount: 1).first { $0.kind == .comment }
    try require(fileTable.tableColumns.map(\.title) == ["Name", "Format", "Size", "Duration", "Date published"] &&
                ResultView(order: .datePublishedDescending).apply([track, episode, laterEpisode]) == [laterEpisode, episode, track] &&
                ResultView(order: .durationAscending).apply([track, episode, laterEpisode]) == [laterEpisode, episode, track] &&
                comment?.preview.hasSuffix("…") == true && comment?.text.hasSuffix("Complete notes.") == true &&
                FileResultColumn.reviewLine(for: episode, named: "Theme").contains("Duration 1:03:04, Date published "),
                "Podcast results expose and sort episode metadata while preserving full comments for F4")
    fileTable.setFileColumns(false)
    try require(fileTable.tableColumns.map(\.title) == ["Stream"], "Return to the original radio result column")
    let trackName = DetailRow.rows(for: recorded, selectedCount: 1).first { $0.kind == .station }!
    let stationName = DetailRow.rows(for: row, selectedCount: 1).first { $0.kind == .station }!
    try require(ContextGuide.detail(trackName, canSearch: true).hasPrefix("This is the track name shown in the results.") &&
                ContextGuide.detail(stationName, canSearch: true).hasPrefix("This is the station name shown in the results."),
                "Focused name help describes tracks and stations separately")
    let view = ResultView(format: "AAC", order: .listenersDescending)
    guard let saved = LastResults.capture(input: "radio.example:9020", mode: .passive,
                                         stations: [addressed, local, temporary, video, track, stable, safe, safe], view: view,
                                         selection: safe.url) else { throw UpdateFailure.invalid("No restorable streams") }
    try require(saved.stations == [stable, safe], "Only reusable streams are remembered")
    saved.save(to: defaults)
    let restored = LastResults.read(from: defaults)
    try require(restored?.input == "radio.example:9020" && restored?.mode == .passive &&
                restored?.view.format == "AAC" && restored?.view.order == .listenersDescending &&
                restored?.view.apply(restored?.stations ?? []) == [safe] && restored?.selection == safe.url,
                "Reopening preserves the query, method, format, sort and selection")
    try require(LastResults.capture(input: hls.url, mode: .passive, stations: [safe], view: view, selection: nil) == nil &&
                LastResults.capture(input: stable.foundOn, mode: .passive, stations: [], view: view, selection: nil) == nil &&
                LastResults.read(from: defaults)?.stations == [stable, safe], "Unsafe and empty scans leave the snapshot intact")
    LastResults.clear(in: defaults)
    try require(LastResults.read(from: defaults) == nil, "New Search forgets the snapshot")
    defaults.set(Data("{broken".utf8), forKey: "LastResults")
    try require(LastResults.read(from: defaults) == nil, "Malformed state is ignored")
    LastResults.clear(in: defaults)
    let serverRoot = "https://radio.example:9020/"
    let rooted = Station(name: "Root", url: serverRoot, format: "AAC", bitrate: nil, foundOn: serverRoot)
    let guides = detail + direct + DetailRow.rows(for: rooted, selectedCount: 1)
    for item in guides {
        let lines = ContextGuide.detail(item, canSearch: true).components(separatedBy: "\n")
        try require(lines.count > 3 && !lines[0].isEmpty && lines[1].isEmpty &&
                    lines.contains { $0.hasPrefix("Return:") } == (item.enterCommand != nil) &&
                    lines.contains { $0.hasPrefix("Shift+Return:") } == (item.kind == .streamAddress) &&
                    lines.contains("F4: Review the full line."), "F1 commands match the focused row")
    }
    try require(ContextGuide.detail(direct[0], canSearch: true).contains("Return: Open Save Playlist") &&
                ContextGuide.detail(direct[1], canSearch: true).contains("Return: Scan the server root") &&
                ContextGuide.detail(detail[1], canSearch: true).contains("Return: Search the source page.") &&
                !ContextGuide.detail(direct[0], canSearch: false).contains("\nReturn:") &&
                !ContextGuide.streams(selected: 2).contains("\nReturn:") && ContextGuide.streams(selected: 1).contains("\nReturn:") &&
                ContextGuide.reviewText.contains("Command+C: Copy the selection.") &&
                ContextGuide.reviewClose.hasPrefix("Close returns"), "Distinct help for HLS, source, Streams and review controls")
    try require(direct[0].enterCommand == .savePlaylist && direct[0].playlistStation == hls &&
                direct[1].enterCommand == .scanServer && direct[1].server?.absoluteString == serverRoot &&
                DetailRow.rows(for: rooted, selectedCount: 1)[1].enterCommand == nil,
                "Detail Return saves HLS or scans the repeated stream origin without looping")
    let hlsPlaylist = try Playlist.data(direct[0].playlistStation.map { [$0] } ?? [])
    try require(String(decoding: hlsPlaylist, as: UTF8.self) == "#EXTM3U\r\n#EXTINF:-1,Live\r\n\(hls.url)\r\n",
                "An HLS detail saves one link, not an HLS manifest")
    if let event = NSEvent.keyEvent(with: .keyDown, location: .zero, modifierFlags: .shift, timestamp: 0,
                                   windowNumber: 0, context: nil, characters: "\r", charactersIgnoringModifiers: "\r",
                                   isARepeat: false, keyCode: UInt16(kVK_Return)),
       let review = NSEvent.keyEvent(with: .keyDown, location: .zero, modifierFlags: [], timestamp: 0,
                                    windowNumber: 0, context: nil, characters: functionFour, charactersIgnoringModifiers: functionFour,
                                    isARepeat: false, keyCode: UInt16(kVK_F4)) {
        let detailTable = DetailTable()
        detailTable.configure()
        detailTable.showRows(direct)
        var scanned: [String] = []
        var reviewed: String?
        detailTable.onCommand = { command, row in
            if command == .scanServer, let server = row.server { scanned.append(server.absoluteString) }
            if command == .review { reviewed = row.text }
        }
        detailTable.keyDown(with: event)
        try require(scanned == [serverRoot], "Shift+Return scans an HLS Stream address, rather than saving it")
        detailTable.selectRowIndexes(IndexSet(integer: 1), byExtendingSelection: false)
        detailTable.keyDown(with: event)
        detailTable.selectRowIndexes(IndexSet(integer: 0), byExtendingSelection: false)
        detailTable.canSearch = false
        detailTable.keyDown(with: event)
        try require(scanned == [serverRoot], "Shift+Return does not scan Found on or interrupt a busy search")
        detailTable.keyDown(with: review)
        try require(reviewed == direct[0].text && reviewed?.contains(hls.url) == true,
                    "F4 reviews the full detail line, even when a new scan is unavailable")
        let streams = StreamTable()
        streams.addTableColumn(NSTableColumn(identifier: NSUserInterfaceItemIdentifier("Test stream")))
        streams.dataSource = detailTable
        streams.reloadData()
        streams.selectRowIndexes(IndexSet(integer: 0), byExtendingSelection: false)
        var opened = false
        var requestedReview = false
        streams.openPlayer = { opened = true }
        streams.reviewLine = { requestedReview = true }
        streams.keyDown(with: event)
        try require(opened, "Shift+Return in Streams still saves and opens the playlist")
        streams.keyDown(with: review)
        try require(requestedReview, "F4 on a stream requests line review")
    } else {
        throw UpdateFailure.invalid("Could not create the keyboard test events")
    }
    let unknown = Station(name: "Local", url: "https://radio.example/local", format: "MP3", bitrate: nil, foundOn: "")
    let mixed = [unknown, row, quiet]
    let mixedFileNames = ["Zebra", "Alpha 10", "alpha 2", "baker"].map {
        Station(name: $0, url: track.url, format: track.format, bitrate: nil, foundOn: track.foundOn, isTrack: true)
    }
    try require(ResultView(order: .nameAscending).apply(mixedFileNames).map(\.name) == ["alpha 2", "Alpha 10", "baker", "Zebra"],
                "Filename sorting mixes uppercase and lowercase and puts 2 before 10")
    try require(ResultView.forSearch(fileIndex: true).apply(mixedFileNames).map(\.name) == ["alpha 2", "Alpha 10", "baker", "Zebra"] &&
                ResultView.forSearch(fileIndex: false).apply(mixed) == mixed &&
                ResultView().retainingAvailable(in: mixedFileNames, fileIndex: true).apply(mixedFileNames) == mixedFileNames,
                "Directories default to filename order, radio uses search order, and refresh preserves explicit Listed order")
    try require(ResultView.formats(mixed) == ["AAC", "MP3"] && ResultView.formats([quiet]) == ["AAC"],
                "Format choices are derived from the current results")
    try require(ResultView(format: "AAC").apply(mixed) == [quiet] && ResultView().apply(mixed) == mixed &&
                ResultView(order: .bitrateDescending).apply(mixed) == [row, quiet, unknown] &&
                ResultView(order: .bitrateAscending).apply(mixed) == [quiet, row, unknown], "Filter and bitrate order")
    try require(ResultView.find(in: mixed, after: -1, query: "LYD E", backwards: false) == 1 &&
                ResultView.find(in: mixed, after: 1, query: "MP3", backwards: false) == 0 &&
                ResultView.find(in: mixed, after: 0, query: "MP3", backwards: true) == 1 &&
                ResultView.find(in: [quiet], after: -1, query: "MP3", backwards: false) == nil, "Find wraps within the visible set")
    let zero = try JSONDecoder().decode(Station.self, from: Data(#"{"name":"Zero","url":"https://radio.example/zero","format":"MP3","foundOn":"","listeners":0}"#.utf8))
    let busy = Station(name: "Busy", url: "https://radio.example/busy", format: "MP3", bitrate: nil, foundOn: "", listeners: 12)
    try require(zero.listLabel(named: "Zero") == "Zero, MP3, 0 listeners" &&
                ResultView(order: .listenersDescending).apply([row, zero, busy]) == [busy, zero, row] &&
                ResultView(order: .listenersAscending).apply([row, zero, busy]) == [zero, busy, row], "Listener counts including zero, with unknown last")
    let choice = ResultView(format: "MP3", order: .listenersDescending)
    let retained = choice.retainingAvailable(in: [zero, quiet])
    let dropped = choice.retainingAvailable(in: [quiet])
    try require(retained.format == "MP3" && retained.order == .listenersDescending &&
                dropped.format == nil && dropped.order == .search, "Refresh retains only available choices")
    let expected = "#EXTM3U\r\n#EXTINF:-1,Lyd \u{e9} FM\r\nhttps://radio.example/stream\r\n"
    let first = try Playlist.saveNew([row], in: root)
    let second = try Playlist.saveNew([row], in: root)
    let firstBytes = try Data(contentsOf: first)
    try require(first != second && firstBytes == Data(expected.utf8) && second.lastPathComponent.contains(" (2)."),
                "UTF-8 export without overwrite")
    let bad = Station(name: "Bad", url: "file:///tmp/private", format: "MP3", bitrate: nil, foundOn: "")
    try require(StreamPreview.address(row)?.absoluteString == row.url && StreamPreview.address(bad) == nil,
                "Preview passes only a network address and needs no playlist")
    do {
        _ = try Playlist.data([row, bad])
        throw UpdateFailure.invalid("Accepted a file URL")
    } catch StreamError.playlist {}
    let selection = (1...288).map { index in
        Station(name: "Station \(index)", url: "https://radio.example/\(index)", format: row.format,
                bitrate: row.bitrate, foundOn: row.foundOn)
    }
    let batch = try Playlist.saveNew(selection, in: root)
    let batchText = try String(contentsOf: batch, encoding: .utf8)
    try require(batch.lastPathComponent == "Streams.m3u8" &&
                batchText.components(separatedBy: "\r\n").filter { $0.hasPrefix("https://") } == selection.map(\.url),
                "One playlist contains all 288 selected results in their order")
    let fastPlay = root.appendingPathComponent("FastPlay.app")
    let vlc = root.appendingPathComponent("VLC.app")
    func installed(_ id: String) -> URL? {
        id == MediaPlayerChoice.fastPlay.bundleIdentifier ? fastPlay : id == MediaPlayerChoice.vlc.bundleIdentifier ? vlc : nil
    }
    try require(StreamPreview.target(choice: .automatic, associated: fastPlay,
                    associatedIdentifier: MediaPlayerChoice.fastPlay.bundleIdentifier, installed: installed)?.player == .fastPlay &&
                StreamPreview.target(choice: .vlc, associated: fastPlay,
                    associatedIdentifier: MediaPlayerChoice.fastPlay.bundleIdentifier, installed: installed)?.app == vlc,
                "FastPlay association and explicit VLC selection use different native targets")
    let otherPlayer = root.appendingPathComponent("Other Player.app")
    let fallback = StreamPreview.target(choice: .automatic, associated: otherPlayer, associatedIdentifier: "test.player", installed: installed)
    try require(fallback?.app == otherPlayer && fallback?.needsPlaylist == true,
                "Automatic gives the default playlist app a temporary file")
    try require(StreamPreview.target(choice: .vlc, associated: otherPlayer, associatedIdentifier: "test.player", installed: { _ in nil }) == nil &&
                StreamPreview.target(choice: .fastPlay, associated: vlc, associatedIdentifier: MediaPlayerChoice.vlc.bundleIdentifier, installed: { _ in nil }) == nil,
                "An unavailable preset never launches the registered default")
    try require(StreamPreview.target(choice: .custom, customPath: savedPlayerPath, associated: vlc,
                    associatedIdentifier: MediaPlayerChoice.vlc.bundleIdentifier, installed: installed) == nil,
                "An unavailable custom app never falls back to the system player")
    let customApp = URL(fileURLWithPath: savedPlayerPath, isDirectory: true)
    let contents = customApp.appendingPathComponent("Contents")
    let executable = contents.appendingPathComponent("MacOS/Player")
    try FileManager.default.createDirectory(at: executable.deletingLastPathComponent(), withIntermediateDirectories: true)
    let appMetadata = ["CFBundleIdentifier": "test.portable.player", "CFBundleExecutable": "Player", "CFBundlePackageType": "APPL"]
    try PropertyListSerialization.data(fromPropertyList: appMetadata, format: .xml, options: 0)
        .write(to: contents.appendingPathComponent("Info.plist"))
    try Data("#!/bin/sh\n".utf8).write(to: executable)
    try FileManager.default.setAttributes([.posixPermissions: 0o700], ofItemAtPath: executable.path)
    let custom = StreamPreview.target(choice: .custom, customPath: savedPlayerPath, associated: vlc,
                                      associatedIdentifier: MediaPlayerChoice.vlc.bundleIdentifier, installed: installed)
    try require(custom?.app == customApp && custom?.player == .custom && custom?.needsPlaylist == true &&
                StreamPreview.customApplication(Bundle.main.bundleURL.path) == nil,
                "A chosen app receives a playlist and StreamSift cannot select itself")
    let temp = root.appendingPathComponent("handoffs", isDirectory: true)
    let tempFirst = try PlaybackHandoff.stage([row], in: temp)
    let tempSecond = try PlaybackHandoff.stage([row, track], in: temp)
    let beforeCleanup = try Data(contentsOf: tempFirst)
    let batchData = try Data(contentsOf: tempSecond)
    let expectedBatch = try Playlist.data([row, track])
    try require(tempFirst != tempSecond && beforeCleanup == Data(expected.utf8) && batchData == expectedBatch,
                "Single and batch handoffs preserve the selected entries")
    let extra = temp.appendingPathComponent("unrelated.m3u8")
    try Data(expected.utf8).write(to: extra)
    let remaining = try PlaybackHandoff.prune(in: temp, now: Date().addingTimeInterval(PlaybackHandoff.retention + 5))
    try require(remaining == 0 && FileManager.default.fileExists(atPath: extra.path) &&
                !FileManager.default.fileExists(atPath: tempFirst.path) &&
                !FileManager.default.fileExists(atPath: tempSecond.path), "Expired handoffs are removed without touching unrelated playlists")
    try require(row.listLabel(named: "Test Station") == "Test Station, MP3, 320 kbps" &&
                bad.listLabel(named: "No Bitrate") == "No Bitrate, MP3", "Station, codec and available bitrate share one result")

    let json = #"{"tag_name":"v1.0.1","draft":false,"prerelease":false,"assets":[{"name":"StreamSift-1.0.1-macOS.zip","size":1000,"browser_download_url":"https://github.com/OnjLouis/StreamSift/releases/download/v1.0.1/StreamSift-1.0.1-macOS.zip"}]}"#
    let release = try JSONDecoder().decode(Updater.GitHubRelease.self, from: Data(json.utf8))
    let newer = try Updater.candidate(release, installed: "1.0.0")
    let stale = try Updater.candidate(release, installed: "1.0.1")
    try require(newer?.version == "1.0.1" && stale == nil, "Only a newer matching Mac update is offered")
    try require(Updater.isAssetHost(newer!.url) &&
                !Updater.isAssetHost(URL(string: "https://user@github.com/OnjLouis/StreamSift/releases/download/v1.0.1/file.zip")!) &&
                !Updater.isAssetHost(URL(string: "https://github.com/elsewhere/releases/download/v1.0/file.zip")!),
                "Update redirects stay on the release hosts")
    for listing in ["../escape", "StreamSift.app/Contents/MacOS/StreamSift"] {
        var rejected = false
        do { try Updater.validateEntries(listing, "") }
        catch { rejected = true }
        try require(rejected, "Rejected an unexpected or incomplete app archive")
    }
    let response = #"{"stations":[],"requests":5,"unreachable":3,"limitReached":true}"#
    let empty = try JSONDecoder().decode(SearchResult.self, from: Data(response.utf8))
    try require(empty.summary == "No playable streams or files found. Checked 5 addresses. 3 unavailable. Search limit reached.", "Scanner reply")
    var output = ScannerOutput(fallback: true)
    let prefix = output.receive(Data("--bro".utf8))
    let progress = output.receive(Data("wser-json\r\n--directory-json\n".utf8) + Data(response.utf8))
    try require(prefix.isEmpty && progress == [.browser, .directory] && !output.invalid && output.payload == Data(response.utf8),
                "Read split fallback progress without losing the final scanner reply")
    _ = output.receive(Data("\n".utf8))
    try require(output.invalid, "Reject an unexpected third progress line")
    var progressive = ScannerOutput(fallback: true, progressive: true)
    var preview: [Station] = []
    let progressiveRow = #"{"name":"First row","url":"https://radio.example/one","format":"MP3","foundOn":"https://radio.example/"}"#
    _ = progressive.receive(Data("ro".utf8)) { preview.append($0) }
    let next = progressive.receive(Data(("w:" + progressiveRow + "\n--directory-json\n" + response).utf8)) { preview.append($0) }
    try require(preview.map(\.name) == ["First row"] && next == [.directory] && !progressive.invalid &&
                progressive.payload == Data(response.utf8), "Read a verified row before the final scanner reply")
    let fallbackReply = #"{"stations":[],"requests":3,"unreachable":0,"limitReached":false,"method":"--directory-json","attempts":3,"failedMethods":1}"#
    let result = try JSONDecoder().decode(SearchResult.self, from: Data(fallbackReply.utf8))
    try require(result.method == .directory && result.summary.hasSuffix("Tried 3 methods. Methods that could not finish: 1."),
                "Fallback results identify the method and attempt counts")
}
