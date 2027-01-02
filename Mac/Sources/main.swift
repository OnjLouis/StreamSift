import AppKit
import CryptoKit
import Darwin
import Carbon.HIToolbox
import UniformTypeIdentifiers

struct ListeningHistory: Codable {
    private struct Bookmark: Codable {
        let id: String
        let seconds: Int
    }
    private var positions: [Bookmark] = []
    private var played = Set<String>()
    private static let positionLimit = 100
    private static let playedLimit = 50000

    private func key(_ item: Station) -> String? {
        guard item.isTrack == true, item.isHls != true, item.isVideo != true else { return nil }
        if item.isPodcastEpisode == true, let id = item.podcastEpisodeKey, id.count == 64, id.allSatisfy(\.isHexDigit) { return id }
        return SHA256.hash(data: Data(item.url.utf8)).map { String(format: "%02X", $0) }.joined()
    }

    func isPlayed(_ item: Station) -> Bool {
        item.isPodcastEpisode == true && key(item).map(played.contains) == true
    }

    func position(_ item: Station) -> Int {
        guard let id = key(item), let seconds = positions.first(where: { $0.id == id })?.seconds,
              seconds > 0, seconds < (item.episodeDurationSeconds ?? 604800) else { return 0 }
        return seconds
    }

    mutating func save(_ item: Station, seconds: Int, finished: Bool = false) {
        guard let id = key(item) else { return }
        positions.removeAll { $0.id == id }
        if finished && item.isPodcastEpisode == true {
            if !played.contains(id) && played.count >= Self.playedLimit { played.removeFirst() }
            played.insert(id)
        } else if !finished && seconds > 0 {
            positions.insert(Bookmark(id: id, seconds: seconds), at: 0)
            if positions.count > Self.positionLimit { positions.removeLast() }
        }
    }
}

enum DesktopQueue {
    static func neighbour(_ queue: [Station], current: Station?, delta: Int) -> Station? {
        guard let current, let index = queue.firstIndex(where: { $0.url == current.url }),
              queue.indices.contains(index + delta) else { return nil }
        return queue[index + delta]
    }

    private static let limit = 4 * 1024 * 1024

    static func reusable(_ item: Station) -> Bool {
        guard item.localOnly != true, item.isHls != true, !["Playlist", "Podcast feed"].contains(item.format),
              item.format.uppercased() != "HLS", let url = URL(string: item.url), url.query == nil,
              url.fragment == nil, url.user == nil, url.password == nil,
              url.pathExtension.lowercased() != "m3u8" else { return false }
        return Favourites.canSave(item)
    }

    private static func compact(_ items: [Station]) -> [Station] {
        var seen = Set<String>()
        return items.compactMap { item in
            guard reusable(item), seen.insert(item.url).inserted else { return nil }
            return Station(name: item.name, url: item.url, format: item.format, bitrate: nil, foundOn: item.url,
                           isTrack: item.isTrack, isPodcastEpisode: item.isPodcastEpisode, podcastEpisodeKey: item.podcastEpisodeKey,
                           episodeDurationSeconds: item.episodeDurationSeconds)
        }
    }

    static func encode(_ items: [Station]) -> Data {
        guard items.count > 1, let data = try? JSONEncoder().encode(compact(items)), data.count <= limit else { return Data() }
        return data
    }

    static func restore(_ data: Data?, current: Station) -> [Station] {
        guard let data, !data.isEmpty, data.count <= limit,
              let entries = try? JSONDecoder().decode([Station].self, from: data) else { return [] }
        let safe = compact(entries)
        return safe.contains { $0.url == current.url } ? safe : []
    }
}

@MainActor final class StreamSiftApp: NSObject, NSApplicationDelegate, NSWindowDelegate, NSComboBoxDelegate,
                                     NSTableViewDataSource, NSTableViewDelegate, NSMenuItemValidation, NSToolbarDelegate,
                                     NSToolbarItemValidation {
    private let projectURL = URL(string: "https://github.com/OnjLouis/StreamSift")!
    private let window = KeyboardWindow(contentRect: NSRect(x: 0, y: 0, width: 730, height: 505),
                                        styleMask: [.titled, .closable, .miniaturizable, .resizable],
                                        backing: .buffered, defer: false)
    private let address = NSComboBox()
    private let find = NSButton(title: "Find Streams and Files", target: nil, action: nil)
    private let browseReceivers = NSButton(title: "Radio Receivers", target: nil, action: nil)
    private let browseFolders = FolderTable()
    private let folderPane = NSScrollView()
    private var parentFolders: [(String, SearchResult, String)] = []
    private var folderListing: SearchResult?
    private var navigatingFolder = false
    private var returningFolder: String?
    private var folders: [MediaFolder] = []
    private let browseGenres = NSButton(title: "Browse Genres", target: nil, action: nil)
    private let cancel = NSButton(title: "Cancel", target: nil, action: nil)
    private let table = StreamTable()
    private let playlistTable = FavouritePlaylistTable()
    private var playlistScroll: NSScrollView!
    private let actionsToolbar = NSToolbar(identifier: "StreamSift.Actions")
    private let toolbarVisibilityKey = "ShowToolbar"
    private let details = DetailTable()
    private let status = readOnlyText("Status", hint: "Command+4. Read the latest search or action result.")
    private let nowPlaying = NSButton(title: "Now Playing…", target: nil, action: nil)
    private let tuneReceiver = NSButton(title: "Tune Receiver…", target: nil, action: nil)
    private let defaults = UserDefaults.standard
    private lazy var listening = defaults.data(forKey: "ListeningHistory").flatMap {
        try? JSONDecoder().decode(ListeningHistory.self, from: $0)
    } ?? ListeningHistory()
    private var autoAdvance: Bool { defaults.bool(forKey: "AutoAdvanceFiles") }
    private lazy var history = SearchHistory(reading: defaults)
    private var historyOpen = false
    private var settings: PreferencesWindow?
    private weak var reviewPanel: HelpPanel?
    private var preferences = Preferences()
    private var statusItem: NSStatusItem?
    private var startSound: NSSound?
    private var searchPulseTimer: Timer?
    private var doneSound: NSSound?
    private var failureSound: NSSound?
    private var stations: [Station] = []
    private var allStations: [Station] = []
    private var fileIndexResults = false
    private var resultView = ResultView()
    private var resultQuery = ""
    private lazy var favouriteGroups = Favourites.readGroups(from: defaults)
    private lazy var readableFavouriteLibrary = (try? Favourites.requireReadableLibrary(in: defaults)) != nil
    private var favouritePlaylist: String?
    private var rebuildingPlaylists = false
    private var showingFavourites = false
    private var favouriteView = ResultView()
    private var searchSelection = Set<String>()
    private var favouriteSelection = Set<String>()
    private var searchStatus = "Ready."
    private var searchResultQuery = ""
    private var favouriteResultQuery = ""
    private var lastPlayed: String?
    private var fmPicker: FMReceiverPicker?
    private var fmPickerState = FMReceiverPickerState()
    private var fmGuestAccess: [URL: (value: FMGuestAccess, until: Date)] = [:]
    private var fmGuestChecks: Set<URL> = []
    private var playerPanel: DesktopPlayerPanel?
    private let playbackKeys = PlaybackKeys()
    private var playingItem: Station?
    private var playingQueue: [Station] = []
    private var elapsed = 0
    private var bufferedSeconds = 0
    private var seekTask: Task<Void, Never>?
    private var seeking: Int?
    private var paused = false
    private var recording = false
    private var recordingPending = false
    private var recordingStatus = ""
    private var streamTitle = ""
    private var fmSession: FMReceiverSession?
    private var pendingFM: FMReceiverSession?
    private var fmMonitor: Task<Void, Never>?
    private var fmPlaying = false
    private var fmTuning: FMTuningSheet?
    private var fmStep = 3
    private var kiwiStep = 0
    private var transferringFavourites = false
    private var syncingFavourites = false
    private enum FavouriteSyncFeedback { case automatic, refresh, settings }
    private let favouriteSyncInterval: TimeInterval = 30
    private var favouriteSyncTimer: Timer?
    private let sharedFolderBookmarkKey = "SharedFavouritesFolderBookmark"
    private let sharedFolderPathKey = "SharedFavouritesFolderPath"
    private let sharedFolderCheckpointKey = "SharedFavouritesFolderCheckpoint"
    private let automaticFavouriteSyncKey = "AutomaticFavouriteSync"
    private var lastSearch: (input: String, mode: SearchMode)?
    private var podcastBrowse: (shows: [PodcastShow], selected: PodcastShow?, query: String)?
    private var names: [String] = []
    private var radioRefresh: Process?
    private var job: ScanJob?
    private var isCancelling = false
    private var checkingUpdate = false
    private var installingUpdate = false
    private var pendingUpdate: (release: Updater.Release, automatic: Bool)?

    func applicationDidFinishLaunching(_ notification: Notification) {
        preferences = Preferences(reading: defaults)
        NSApp.appearance = preferences.appearance.appKitAppearance
        _ = try? PlaybackHandoff.prune()
        startSound = sound(named: "search")
        doneSound = sound(named: "done")
        failureSound = SearchCompletionCue.failureData.flatMap { NSSound(data: $0) }
        buildMenus()
        buildWindow()
        let restored = restoreLastResults()
        updateMenuBarItem()
        showMainWindow()
        window.makeFirstResponder(restored ? table : address)
        if !registerPlayerKeys(preferences.playerHotkeys) { setStatus("A global hotkey is unavailable. Review Settings.") }
        restoreAudio()
        favouriteSyncTimer = Timer.scheduledTimer(timeInterval: favouriteSyncInterval, target: self,
            selector: #selector(checkSharedFavourites), userInfo: nil, repeats: true)
        checkSharedFavourites()
        ListeningSlot.update()
        if let scanner = Bundle.main.url(forAuxiliaryExecutable: "Scanner") {
            let refresh = Process()
            refresh.executableURL = scanner
            refresh.arguments = ["--refresh-radio"]
            refresh.standardOutput = FileHandle.nullDevice
            refresh.standardError = FileHandle.nullDevice
            if (try? refresh.run()) != nil { radioRefresh = refresh }
        }
        if preferences.startupUpdates { checkForUpdates(automatic: true) }
    }

    func windowShouldClose(_ sender: NSWindow) -> Bool {
        guard sender === window, statusItem != nil else { return true }
        guard window.attachedSheet == nil else { return false }
        if let settingsWindow = settings?.window, settingsWindow.isVisible {
            settingsWindow.makeKeyAndOrderFront(nil)
            return false
        }
        rememberLastResults()
        window.orderOut(nil)
        NSApp.setActivationPolicy(.accessory)
        if NSApp.isActive { NSApp.deactivate() }
        return false
    }

    private func updateMenuBarItem() {
        if !preferences.closeToMenuBar {
            if let statusItem { NSStatusBar.system.removeStatusItem(statusItem) }
            statusItem = nil
            return
        }
        guard statusItem == nil else { return }
        let status = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
        if let button = status.button {
            if let image = NSImage(systemSymbolName: "dot.radiowaves.left.and.right", accessibilityDescription: "StreamSift") {
                image.isTemplate = true
                button.image = image
            } else {
                button.title = "StreamSift"
            }
            button.setAccessibilityLabel("StreamSift")
            button.setAccessibilityHelp("Open StreamSift, show Now Playing or quit.")
            button.toolTip = "StreamSift"
        }
        let menu = NSMenu()
        menu.addItem(item("Open StreamSift", #selector(showMainWindow)))
        menu.addItem(item("Now Playing...", #selector(showMenuPlayer)))
        menu.addItem(.separator())
        let quit = NSMenuItem(title: "Quit StreamSift", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "")
        quit.target = NSApp
        menu.addItem(quit)
        status.menu = menu
        statusItem = status
        updatePlayerPanel()
    }

    @objc private func showMenuPlayer() {
        if NSApp.isHidden { NSApp.unhide(nil) }
        if let panel = playerPanel?.window, panel.isVisible || panel.isMiniaturized {
            if panel.isMiniaturized { panel.deminiaturize(nil) }
            NSApp.activate(ignoringOtherApps: true)
            panel.makeKeyAndOrderFront(nil)
        } else { togglePlayer() }
    }

    @objc private func showMainWindow() {
        if NSApp.activationPolicy() != .regular { NSApp.setActivationPolicy(.regular) }
        if NSApp.isHidden { NSApp.unhide(nil) }
        NSApp.activate(ignoringOtherApps: true)
        if window.isMiniaturized { window.deminiaturize(nil) }
        window.makeKeyAndOrderFront(nil)
    }

    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool { statusItem == nil }
    func applicationWillTerminate(_ notification: Notification) {
        if let radioRefresh, radioRefresh.isRunning { radioRefresh.terminate() }
        stopSearchPulse()
        favouriteSyncTimer?.invalidate()
        if fmPlaying, fmSession?.builtIn == true { saveAudio(active: true) }
        playbackKeys.clear()
        rememberLastResults()
        job?.cancel()
        stopFMPlayback()
    }
    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        showMainWindow()
        return true
    }

    func windowDidBecomeKey(_ notification: Notification) {
        Task { presentPendingUpdate() }
    }

    func windowDidEndSheet(_ notification: Notification) {
        Task { presentPendingUpdate() }
    }

    private func sound(named name: String) -> NSSound? {
        Bundle.main.url(forResource: name, withExtension: "wav").flatMap { NSSound(contentsOf: $0, byReference: true) }
    }

    private func buildWindow() {
        window.title = "StreamSift"
        window.playerKey = { [weak self] code, flags in
            guard let self, flags == .command, !(window.firstResponder is NSTextView),
                  playingItem?.isTrack == true, [kVK_LeftArrow, kVK_RightArrow].contains(code) else { return false }
            seek((seeking ?? elapsed) + (code == kVK_LeftArrow ? -preferences.skipBack : preferences.skipForward))
            return true
        }
        window.delegate = self
        window.minSize = NSSize(width: 530, height: 385)
        window.isReleasedWhenClosed = false
        window.help = { [weak self] in self?.focusedHelp() }
        window.updates = { [weak self] in self?.checkUpdates() }
        window.project = { [weak self] in self?.openProject() }
        window.refresh = { [weak self] in self?.refreshResults() }
        window.findResult = { [weak self] backwards in
            guard let self, job == nil, !stations.isEmpty, window.attachedSheet == nil else { return false }
            findResult(backwards: backwards)
            return true
        }
        window.keyOrder = { [weak self] in self?.mainKeyOrder ?? [] }
        window.cancel = { [weak self] in
            self?.escapeMainWindow() ?? false
        }
        let caption = NSTextField(labelWithString: "Web address, station or podcast:")
        caption.setAccessibilityServesAsTitleForUIElements([address])
        address.isBezeled = true
        address.target = self
        address.action = #selector(findStreams)
        address.delegate = self
        address.numberOfVisibleItems = SearchHistory.capacity
        address.completes = false
        refreshHistory()
        address.setContentCompressionResistancePriority(.defaultLow, for: .horizontal)
        label("Web address, station or podcast", for: address,
              hint: "Command+1. Enter an address, station, genre or podcast, or choose a recent search.")
        find.target = self
        find.action = #selector(findStreams)
        browseReceivers.target = self
        browseReceivers.action = #selector(browseFMReceivers)
        browseFolders.configure()
        browseFolders.open = { [weak self] row in self?.openFolder(row) }
        folderPane.hasVerticalScroller = true
        folderPane.documentView = browseFolders
        folderPane.heightAnchor.constraint(equalToConstant: 96).isActive = true
        window.goUp = { [weak self] in
            guard let self, !folderPane.isHidden, folders.first?.up == true,
                  [table, details, browseFolders].contains(where: { self.window.focusedView === $0 }) else { return false }
            openFolder(0)
            return true
        }
        browseGenres.target = self
        browseGenres.action = #selector(showGenres)
        cancel.target = self
        cancel.action = #selector(cancelSearch)
        label("Find Streams and Files", for: find, hint: "Command+Return. Search for streams, files or podcasts.")
        label("Radio Receivers", for: browseReceivers, hint: "Command+Shift+M. Browse and play public receivers.")
        label("Browse Genres", for: browseGenres, hint: "Command+Option+G. Find radio stations by genre.")
        label("Cancel", for: cancel, hint: "Escape. Stop the search.")
        let entry = NSStackView(views: [caption, address])
        entry.alignment = .centerY
        let searchButtons = NSStackView(views: [find, browseReceivers, browseGenres, cancel])
        searchButtons.alignment = .centerY

        label("Results", for: table, hint: "Command+2. Return plays the selection. F4 reviews the current line.")
        table.usesAlternatingRowBackgroundColors = true
        table.allowsMultipleSelection = true
        table.allowsEmptySelection = false
        table.columnAutoresizingStyle = .firstColumnOnlyAutoresizingStyle
        let streamColumn = NSTableColumn(identifier: NSUserInterfaceItemIdentifier(FileResultColumn.name.rawValue))
        streamColumn.title = "Stream"
        streamColumn.width = FileResultColumn.name.width
        streamColumn.minWidth = 140
        streamColumn.resizingMask = [.autoresizingMask, .userResizingMask]
        table.addTableColumn(streamColumn)
        table.target = self
        table.doubleAction = #selector(previewStream)
        table.copyAddress = { [weak self] in self?.copyAddress() }
        table.openPlayer = { [weak self] in self?.openDefaultPlayer() }
        table.previewStream = { [weak self] in self?.previewStream() }
        table.openBrowser = { [weak self] in self?.openStreamInBrowser() }
        table.reviewLine = { [weak self] in self?.reviewStreamLine() }
        table.removeFavourites = { [weak self] in
            guard let self, canRemoveSelectedFavourites else { return false }
            removeSelectedFavourites()
            return true
        }
        table.didSelectAll = { [weak self] in
            guard let self else { return }
            let count = table.selectedRowIndexes.count
            let kind = tracksSelected ? "track" : "stream"
            setStatus("\(count) \(kind)\(count == 1 ? "" : "s") selected.")
        }
        table.actionMenu = { [weak self] in self?.resultMenu() }
        table.dataSource = self
        table.delegate = self
        label("Favourite playlists", for: playlistTable,
              hint: "Command+5. Choose a playlist. Tab for entries. Delete removes the playlist.")
        let playlistColumn = NSTableColumn(identifier: NSUserInterfaceItemIdentifier("Playlist"))
        playlistColumn.title = "Playlists"
        playlistColumn.width = 208
        playlistTable.addTableColumn(playlistColumn)
        playlistTable.allowsEmptySelection = false
        playlistTable.usesAlternatingRowBackgroundColors = true
        playlistTable.dataSource = self
        playlistTable.delegate = self
        playlistTable.deletePlaylist = { [weak self] in self?.deleteFavouritePlaylist() }
        playlistTable.actionMenu = { [weak self] in self?.playlistMenu() ?? NSMenu() }
        details.configure()
        label("Details", for: details,
              hint: "Command+3. F4 reviews a line. Return opens its action.")
        details.onCommand = { [weak self] command, row in self?.runDetailAction(command, row: row) }
        details.actionMenu = { [weak self] in self?.detailMenu() }
        let listView = scroll(table)
        playlistScroll = scroll(playlistTable)
        playlistScroll.isHidden = true
        playlistScroll.widthAnchor.constraint(equalToConstant: 220).isActive = true
        let lists = NSStackView(views: [playlistScroll, listView])
        lists.alignment = .top
        let detailView = scroll(details)
        let statusView = scroll(status)
        nowPlaying.target = self
        nowPlaying.action = #selector(openNowPlaying)
        nowPlaying.isHidden = true
        label("Now Playing", for: nowPlaying, hint: "Command+P. Open playback controls and read the current title.")
        tuneReceiver.target = self
        tuneReceiver.action = #selector(tuneFMReceiver)
        tuneReceiver.isEnabled = false
        tuneReceiver.isHidden = true
        label("Tune Receiver", for: tuneReceiver,
              hint: "Command+T. Tune the playing receiver.")
        let playbackButtons = NSStackView(views: [tuneReceiver, nowPlaying])
        let content = NSStackView(views: [entry, searchButtons, folderPane, lists, detailView, statusView, playbackButtons])
        content.orientation = .vertical
        content.alignment = .leading
        content.spacing = 10
        content.edgeInsets = NSEdgeInsets(top: 14, left: 14, bottom: 14, right: 14)
        window.contentView = content
        actionsToolbar.delegate = self
        actionsToolbar.displayMode = .iconAndLabel
        window.toolbarStyle = .unifiedCompact
        window.toolbar = actionsToolbar
        actionsToolbar.isVisible = defaults.object(forKey: toolbarVisibilityKey) == nil || defaults.bool(forKey: toolbarVisibilityKey)
        for view in [entry, folderPane, lists, detailView, statusView] {
            view.widthAnchor.constraint(equalTo: content.widthAnchor, constant: -28).isActive = true
        }
        searchButtons.widthAnchor.constraint(lessThanOrEqualTo: content.widthAnchor, constant: -28).isActive = true
        let preferredDetailHeight = detailView.heightAnchor.constraint(equalToConstant: 118)
        preferredDetailHeight.priority = .defaultLow
        NSLayoutConstraint.activate([
            listView.heightAnchor.constraint(greaterThanOrEqualToConstant: 112),
            playlistScroll.heightAnchor.constraint(equalTo: listView.heightAnchor),
            detailView.heightAnchor.constraint(greaterThanOrEqualToConstant: 60),
            preferredDetailHeight
        ])
        statusView.heightAnchor.constraint(equalToConstant: 53).isActive = true
        listView.setContentHuggingPriority(.defaultLow, for: .vertical)
        window.initialFirstResponder = address
        window.center()
        refreshNavigation()
        setStatus("Ready.")
    }

    private func item(_ title: String, _ action: Selector, _ key: String = "",
                      modifiers: NSEvent.ModifierFlags = .command) -> NSMenuItem {
        let result = NSMenuItem(title: title, action: action, keyEquivalent: key)
        result.target = self
        result.keyEquivalentModifierMask = modifiers
        return result
    }

    private func buildMenus() {
        let main = NSMenu()
        func section(_ name: String, _ items: [NSMenuItem]) -> NSMenu {
            let menu = NSMenu(title: name)
            for child in items { menu.addItem(child) }
            let root = NSMenuItem(title: name, action: nil, keyEquivalent: "")
            root.submenu = menu
            main.addItem(root)
            return menu
        }
        _ = section("StreamSift", [
            item("About StreamSift", #selector(about)), .separator(),
            item("Settings...", #selector(showSettings), ","),
            item("Check for Updates...", #selector(checkUpdates), functionOne, modifiers: .shift), .separator(),
            NSMenuItem(title: "Hide StreamSift", action: #selector(NSApplication.hide(_:)), keyEquivalent: "h"),
            NSMenuItem(title: "Hide Others", action: #selector(NSApplication.hideOtherApplications(_:)), keyEquivalent: "h"),
            NSMenuItem(title: "Show All", action: #selector(NSApplication.unhideAllApplications(_:)), keyEquivalent: ""), .separator(),
            NSMenuItem(title: "Quit StreamSift", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q")
        ])
        main.items[0].submenu?.item(withTitle: "Hide Others")?.keyEquivalentModifierMask = [.command, .option]
        _ = section("File", [
            item("New Search", #selector(reset), "n"),
            item("Save Playlist...", #selector(savePlaylist), "s"),
            item("Open Playlist Folder", #selector(openPlaylistFolder), "o", modifiers: [.command, .shift]),
            item("Open Recordings Folder", #selector(openRecordingsFolder), "n", modifiers: [.command, .shift]),
            item("Clear Search History", #selector(clearHistory)),
            .separator(),
            NSMenuItem(title: "Close", action: #selector(NSWindow.performClose(_:)), keyEquivalent: "w")
        ])
        _ = section("Edit", [
            NSMenuItem(title: "Undo", action: Selector(("undo:")), keyEquivalent: "z"),
            NSMenuItem(title: "Redo", action: Selector(("redo:")), keyEquivalent: "Z"), .separator(),
            NSMenuItem(title: "Cut", action: #selector(NSText.cut(_:)), keyEquivalent: "x"),
            NSMenuItem(title: "Copy", action: #selector(NSText.copy(_:)), keyEquivalent: "c"),
            NSMenuItem(title: "Paste", action: #selector(NSText.paste(_:)), keyEquivalent: "v"),
            NSMenuItem(title: "Select All", action: #selector(NSText.selectAll(_:)), keyEquivalent: "a")
        ])
        _ = section("Playback", [
            item("Now Playing...", #selector(togglePlayer), "p"),
            item("Play or Pause", #selector(playPause), " ", modifiers: .control),
            item("Previous", #selector(previousItem), "\u{f72c}"), item("Next", #selector(nextItem), "\u{f72d}"),
            item("Stop", #selector(stopReceiver), "."),
            item("Send to External Player", #selector(sendExternal), "e")
        ])
        _ = section("Actions", [
            item("Find Streams and Files", #selector(findStreams), "\r"),
            item("Look Up in Radio Directory", #selector(findInDirectory), "d", modifiers: [.command, .shift]),
            item("Browse Folders...", #selector(chooseFolder), "b", modifiers: [.command, .shift]),
            item("Browse Genres...", #selector(showGenres), "g", modifiers: [.command, .option]),
            item("Browse Radio Receivers...", #selector(browseFMReceivers), "m", modifiers: [.command, .shift]),
            item("Tune Receiver...", #selector(tuneFMReceiver), "t"),
            item("Start or Stop Recording", #selector(recordReceiver), "r", modifiers: [.command, .option]),
            item("Volume Up", #selector(receiverVolumeUp), "\u{f700}"),
            item("Volume Down", #selector(receiverVolumeDown), "\u{f701}"),
            item("Find with Browser", #selector(findWithBrowser), "\r", modifiers: [.command, .shift]),
            item("Refresh Results", #selector(refreshResults), "r"),
            item("Choose Another Podcast...", #selector(chooseAnotherPodcast)), .separator(),
            item("Copy Addresses", #selector(copyAddress)),
            item("Play Result", #selector(previewStream)),
            item("Play Random", #selector(playRandom), "r", modifiers: [.command, .shift]),
            item("Open in Browser", #selector(openFocusedAddressInBrowser), "\r", modifiers: .option),
            item("Save and Open in Default Player", #selector(openDefaultPlayer)), .separator(),
            item("Go to Address", #selector(focusAddress), "1"),
            item("Go to Results", #selector(focusStreams), "2"),
            item("Go to Details", #selector(focusDetails), "3"),
            item("Go to Status", #selector(focusStatus), "4"), .separator(),
            item("Filter and Sort...", #selector(showResultFilter), "l"),
            item("Find in Results...", #selector(showResultFind), "f"),
            item("Find Next", #selector(findNextResult), "g"),
            item("Find Previous", #selector(findPreviousResult), "g", modifiers: [.command, .shift])
        ])
        _ = section("Favourites", [
            item("Show Favourites", #selector(toggleFavourites), "b"),
            item("Add to Favourites", #selector(toggleFavourite), "d"),
            item("Remove Selected Favourites...", #selector(removeSelectedFavourites)),
            .separator(),
            item("Import Favourites...", #selector(importFavourites), "i", modifiers: [.command, .shift]),
            item("Export Favourites...", #selector(exportFavourites), "e", modifiers: [.command, .shift]),
            item("Go to Playlists", #selector(focusFavouritePlaylists), "5"),
            item("Delete Playlist...", #selector(deleteFavouritePlaylist))
        ])
        _ = section("View", [item("Show Toolbar", #selector(toggleToolbar))])
        NSApp.windowsMenu = section("Window", [
            NSMenuItem(title: "Minimize", action: #selector(NSWindow.performMiniaturize(_:)), keyEquivalent: "m"),
            NSMenuItem(title: "Zoom", action: #selector(NSWindow.performZoom(_:)), keyEquivalent: "")
        ])
        NSApp.helpMenu = section("Help", [
            item("Context Help", #selector(focusedHelp), functionOne, modifiers: []),
            item("Open Manual", #selector(openManual)),
            item("Version History…", #selector(openVersionHistory)),
            item("GitHub Project", #selector(openProject), functionOne),
            item("Donate", #selector(donate))
        ])
        NSApp.mainMenu = main
    }

    private var selectedStations: [Station] {
        table.selectedRowIndexes.compactMap { stations.indices.contains($0) ? stations[$0] : nil }
    }
    private var selected: Station? {
        guard let row = table.selectedRowIndexes.first, stations.indices.contains(row) else { return nil }
        return stations[row]
    }

    @objc private func focusAddress() { if job == nil { window.makeFirstResponder(address) } }
    @objc private func focusStreams() { if !stations.isEmpty { window.makeFirstResponder(table) } }
    @objc private func focusDetails() { if selected != nil { window.makeFirstResponder(details) } }
    @objc private func focusStatus() { window.makeFirstResponder(status) }

    private var tracksSelected: Bool {
        let selection = selectedStations
        return !selection.isEmpty && selection.allSatisfy { $0.isTrack == true }
    }

    func validateMenuItem(_ menuItem: NSMenuItem) -> Bool {
        if let command = ToolbarAction.allCases.first(where: { $0.selector == menuItem.action }) {
            let state = toolbarState(command)
            menuItem.title = state.title
            return state.enabled
        }
        switch menuItem.action {
        case #selector(toggleToolbar):
            menuItem.state = actionsToolbar.isVisible ? .on : .off
            return window.isKeyWindow && window.attachedSheet == nil
        case #selector(savePlaylist), #selector(copyAddress), #selector(openDefaultPlayer), #selector(focusDetails):
            return selected != nil && window.isKeyWindow && window.attachedSheet == nil
        case #selector(openFocusedAddressInBrowser):
            return (window.focusedView === details ? details.selectedDetail?.address != nil : table.selectedRowIndexes.count == 1) &&
                window.isKeyWindow && window.attachedSheet == nil
        case #selector(openStreamInBrowser):
            return table.selectedRowIndexes.count == 1 && window.isKeyWindow && window.attachedSheet == nil
        case #selector(activateDetail):
            return details.canSearch && details.selectedDetail?.enterCommand != nil && window.attachedSheet == nil
        case #selector(scanDetailServer):
            return details.canSearch && details.selectedDetail?.server != nil && window.attachedSheet == nil
        case #selector(reviewStreamLine):
            return stations.indices.contains(table.selectedRow) && window.attachedSheet == nil
        case #selector(openDetail), #selector(copyDetail), #selector(reviewDetailLine):
            return details.selectedDetail != nil && window.attachedSheet == nil
        case #selector(focusAddress):
            return job == nil && window.isKeyWindow && window.attachedSheet == nil
        case #selector(focusStatus):
            return window.isKeyWindow && window.attachedSheet == nil
        case #selector(focusStreams):
            menuItem.title = showingFavourites ? "Go to Favourites" : "Go to Results"
            return !stations.isEmpty && window.isKeyWindow && window.attachedSheet == nil
        case #selector(showResultFind), #selector(findNextResult), #selector(findPreviousResult):
            return job == nil && !stations.isEmpty && window.isKeyWindow && window.attachedSheet == nil
        case #selector(chooseAnotherPodcast):
            return !showingFavourites && job == nil && podcastBrowse != nil &&
                window.isKeyWindow && window.attachedSheet == nil && !historyOpen
        case #selector(chooseFolder):
            return !folderPane.isHidden && browseFolders.isEnabled && window.isKeyWindow && window.attachedSheet == nil && !historyOpen
        case #selector(showGenres):
            return browseGenres.isEnabled && window.isKeyWindow && window.attachedSheet == nil && !historyOpen
        case #selector(browseFMReceivers):
            return job == nil && window.isKeyWindow && window.attachedSheet == nil && !historyOpen
        case #selector(togglePlayer): return true
        case #selector(playPause): return playingItem != nil || !selectedStations.isEmpty
        case #selector(previousItem): return neighbour(-1) != nil
        case #selector(nextItem): return neighbour(1) != nil
        case #selector(sendExternal): return !selectedStations.isEmpty && window.attachedSheet == nil
        case #selector(recordReceiver), #selector(stopReceiver), #selector(receiverVolumeUp), #selector(receiverVolumeDown):
            return fmPlaying && fmSession?.builtIn == true
        case #selector(tuneFMReceiver):
            return tuneReceiver.isEnabled && window.isKeyWindow && window.attachedSheet == nil
        case #selector(refreshResults):
            menuItem.title = showingFavourites ? "Refresh Favourites" : "Refresh Results"
            return canRefresh
        case #selector(importFavourites):
            return favouritesCommandsAvailable && !transferringFavourites && !syncingFavourites
        case #selector(exportFavourites):
            return favouritesCommandsAvailable && !transferringFavourites && !favourites.isEmpty
        case #selector(focusFavouritePlaylists):
            return favouritesCommandsAvailable && showingFavourites
        case #selector(removeSelectedFavourites):
            return canRemoveSelectedFavourites
        case #selector(deleteFavouritePlaylist):
            return favouritesCommandsAvailable && !syncingFavourites && showingFavourites && favouritePlaylist != nil
        case #selector(openPlaylistFolder):
            return window.isKeyWindow && window.attachedSheet == nil
        case #selector(clearHistory):
            return job == nil && !history.entries.isEmpty && window.isKeyWindow && window.attachedSheet == nil
        case #selector(reset), #selector(findStreams), #selector(findWithBrowser), #selector(findInDirectory):
            return job == nil && window.isKeyWindow && window.attachedSheet == nil
        case #selector(checkUpdates): return !checkingUpdate
        default: return true
        }
    }

    func control(_ control: NSControl, textView: NSTextView, doCommandBy commandSelector: Selector) -> Bool {
        if commandSelector == #selector(NSResponder.insertNewline(_:)), control === address {
            if historyOpen { return false }
            findStreams()
            return true
        }
        return false
    }

    func comboBoxWillPopUp(_ notification: Notification) { historyOpen = true }
    func comboBoxWillDismiss(_ notification: Notification) { historyOpen = false }

    func numberOfRows(in tableView: NSTableView) -> Int {
        tableView === playlistTable ? favouriteGroups.count + 1 : stations.count
    }

    private func streamLine(at row: Int) -> String? {
        guard stations.indices.contains(row) else { return nil }
        if visibleFileColumns && stations[row].isTrack == true {
            return FileResultColumn.reviewLine(for: stations[row], named: names[row])
        }
        return stations[row].listLabel(named: names[row])
    }

    func tableView(_ tableView: NSTableView, viewFor tableColumn: NSTableColumn?, row: Int) -> NSView? {
        if tableView === playlistTable {
            let name = row == 0 ? "All Favourites" : favouriteGroups[row - 1].name
            let count = row == 0 ? favourites.count : favouriteGroups[row - 1].stations.count
            let text = "\(name), \(count) \(count == 1 ? "favourite" : "favourites")"
            let cell = NSTextField(labelWithString: text)
            cell.lineBreakMode = .byTruncatingMiddle
            cell.toolTip = text
            return cell
        }
        guard stations.indices.contains(row) else { return nil }
        let column = tableColumn.flatMap { FileResultColumn(rawValue: $0.identifier.rawValue) }
        let text = visibleFileColumns ? (column ?? .name).value(for: stations[row], named: names[row])
            : stations[row].listLabel(named: names[row])
        let cell = NSTextField(labelWithString: text)
        cell.lineBreakMode = .byTruncatingMiddle
        cell.toolTip = text
        if visibleFileColumns && column == .size { cell.alignment = .right }
        return cell
    }

    func tableViewSelectionDidChange(_ notification: Notification) {
        if notification.object as? NSTableView === playlistTable {
            guard showingFavourites, !rebuildingPlaylists, playlistTable.selectedRow >= 0 else { return }
            let row = playlistTable.selectedRow
            favouritePlaylist = row == 0 ? nil : favouriteGroups[row - 1].key
            showFavouritePlaylist()
            return
        }
        details.showRows(DetailRow.rows(for: selected, selectedCount: table.selectedRowIndexes.count))
        refreshNavigation()
    }

    private func refreshNavigation() {
        table.hasStreams = !stations.isEmpty
        table.setAccessibilityElement(table.hasStreams)
        details.setAccessibilityElement(selected != nil)
        let canSearch = job == nil && !installingUpdate
        details.canSearch = canSearch
        address.isEnabled = canSearch
        find.isEnabled = canSearch
        browseReceivers.isEnabled = canSearch
        browseGenres.isEnabled = canSearch
        folderPane.isHidden = showingFavourites || folders.isEmpty
        browseFolders.isEnabled = canSearch
        cancel.isEnabled = job != nil
        actionsToolbar.validateVisibleItems()
        let controls = mainKeyOrder
        for (index, view) in controls.enumerated() { view.nextKeyView = controls[(index + 1) % controls.count] }
    }

    private var mainKeyOrder: [NSView] {
        let searchControls: [NSView] = installingUpdate ? [] : job == nil ? [address, find, browseReceivers, browseGenres] + (folderPane.isHidden ? [] : [browseFolders]) : [cancel]
        return searchControls + (showingFavourites ? [playlistTable] : []) +
            (stations.isEmpty ? [] : [table]) + (selected == nil ? [] : [details]) + [status] +
            (tuneReceiver.isHidden ? [] : [tuneReceiver]) + (nowPlaying.isHidden ? [] : [nowPlaying])
    }

    private func restoreLastResults() -> Bool {
        guard let saved = LastResults.read(from: defaults) else { return false }
        lastSearch = (saved.input, saved.mode)
        address.stringValue = saved.input
        allStations = saved.stations
        resultView = saved.view
        render(resultView.apply(allStations, isPlayed: listening.isPlayed), preserving: Set(saved.selection.map { [$0] } ?? []))
        setStatus("Restored \(stations.count) \(stations.count == 1 ? "stream" : "streams") from a saved search. Press Command+R to refresh.")
        return true
    }

    private func rememberLastResults() {
        guard !allStations.isEmpty, let lastSearch else { return }
        let row = table.selectedRow
        let selection = showingFavourites ? searchSelection.first : stations.indices.contains(row) ? stations[row].url : nil
        LastResults.capture(input: lastSearch.input, mode: lastSearch.mode, stations: allStations,
                            view: resultView, selection: selection)?
            .save(to: defaults)
    }

    private func load(_ found: [Station], fileIndex: Bool = false, preferListedOrder: Bool = false) {
        allStations = found
        fileIndexResults = fileIndex
        resultView = ResultView.forSearch(fileIndex: fileIndex, preferListedOrder: preferListedOrder)
        resultQuery = ""
        render(resultView.apply(found, isPlayed: listening.isPlayed), preserving: [])
    }

    private func render(_ results: [Station], preserving selection: Set<String>, switching: Bool = false) {
        let found = showingFavourites ? results.filter { $0.format == "Playlist" } + results.filter { $0.format != "Playlist" } : results
        let podcasts = visibleFileColumns && !activeResults.isEmpty && activeResults.allSatisfy { $0.isPodcastEpisode == true }
        guard switching || stations != found || table.showsFileColumns != visibleFileColumns ||
            table.showsPodcastColumns != podcasts else { refreshNavigation(); return }
        stations = found
        func group(_ row: Station) -> [String] { [row.name, row.format, String(row.bitrate ?? -1)] }
        let counts = Dictionary(grouping: found, by: group)
        names = found.map { row in
            guard counts[group(row), default: []].count > 1, let url = URL(string: row.url) else { return row.name }
            return "\(row.name) (\(url.host ?? "")\(url.path))"
        }
        for i in found.indices where listening.isPlayed(found[i]) { names[i] += ", Played" }
        table.setFileColumns(visibleFileColumns, podcasts: podcasts)
        table.reloadData()
        if !found.isEmpty {
            let kept = IndexSet(found.indices.filter { selection.contains(found[$0].url) })
            table.selectRowIndexes(kept.isEmpty ? IndexSet(integer: 0) : kept, byExtendingSelection: false)
            table.scrollRowToVisible(kept.first ?? 0)
        }
        tableViewSelectionDidChange(Notification(name: NSTableView.selectionDidChangeNotification))
    }

    @objc private func showResultFilter() {
        let source = activeResults
        let view = activeView
        guard !source.isEmpty, window.attachedSheet == nil else { return }
        let formats = ResultView.formats(source)
        let format = NSPopUpButton()
        format.addItems(withTitles: ["All formats"] + formats)
        format.selectItem(at: view.format.flatMap { formats.firstIndex(of: $0) }.map { $0 + 1 } ?? 0)
        let sort = NSPopUpButton()
        let tracks = source.contains { $0.isTrack == true }
        let orders = ResultView.availableOrders(source)
        sort.addItems(withTitles: orders.map { $0.label(tracks: tracks) })
        sort.selectItem(at: orders.firstIndex(of: view.order) ?? 0)
        let sheet = ResultCommandSheet(title: "Filter and Sort", action: "Apply", fields: [
            ("Format", format, "Show all formats or a format found in the current search."),
            ("Sort by", sort, tracks ? "Choose listed order, track name or available file and episode metadata. Missing values appear last."
                : "Choose search order, station name, bitrate or listeners where reported. Unknown counts and bitrates appear last.")
        ], manual: { [weak self] in self?.openManual() })
        sheet.present(on: window) { [weak self] in
            guard let self else { return }
            let index = format.indexOfSelectedItem - 1
            let sortIndex = sort.indexOfSelectedItem
            let changed = ResultView(format: formats.indices.contains(index) ? formats[index] : nil,
                                    order: orders.indices.contains(sortIndex) ? orders[sortIndex] : .search)
            if showingFavourites { favouriteView = changed } else { resultView = changed }
            render(changed.apply(activeResults, isPlayed: listening.isPlayed), preserving: Set(selectedStations.map(\.url)))
            setStatus("Showing \(stations.count) of \(activeResults.count) \(showingFavourites ? "favourites" : tracks ? "tracks" : "streams").")
            window.makeFirstResponder(table)
        }
    }

    @objc private func showResultFind() { promptFind(backwards: false) }
    @objc private func findNextResult() { findResult(backwards: false) }
    @objc private func findPreviousResult() { findResult(backwards: true) }

    private func promptFind(backwards: Bool) {
        guard !stations.isEmpty, window.attachedSheet == nil else { return }
        let input = NSTextField(string: resultQuery)
        let sheet = ResultCommandSheet(title: "Find in Results", action: "Find", fields: [
            ("Find what", input, "Find visible results by name, format, address, bitrate or listener count where available.")
        ], manual: { [weak self] in self?.openManual() })
        sheet.present(on: window) { [weak self] in
            guard let self else { return }
            let text = input.stringValue.trimmingCharacters(in: .whitespacesAndNewlines)
            guard !text.isEmpty else { return }
            resultQuery = String(text.prefix(256))
            findResult(backwards: backwards, fromStart: true)
        }
    }

    private func findResult(backwards: Bool, fromStart: Bool = false) {
        guard !stations.isEmpty else { return }
        if resultQuery.isEmpty { promptFind(backwards: backwards); return }
        let anchor = fromStart ? -1 : table.selectedRow
        guard let index = ResultView.find(in: stations, after: anchor,
                                          query: resultQuery, backwards: backwards) else {
            setStatus("No match in the visible streams.")
            return
        }
        table.selectRowIndexes(IndexSet(integer: index), byExtendingSelection: false)
        table.scrollRowToVisible(index)
        window.makeFirstResponder(table)
        if index == anchor { setStatus("Only one match in the visible streams.") }
    }

    private func setStatus(_ message: String) {
        status.string = message
        status.setSelectedRange(NSRange(location: 0, length: 0))
        if window.isKeyWindow && window.firstResponder !== status {
            NSAccessibility.post(element: window, notification: .announcementRequested, userInfo: [
                .announcement: message, .priority: NSAccessibilityPriorityLevel.medium.rawValue
            ])
        }
    }

    @objc private func chooseFolder() {
        window.makeFirstResponder(browseFolders)
        if browseFolders.selectedRow >= 0 { browseFolders.scrollRowToVisible(browseFolders.selectedRow) }
    }

    private func openFolder(_ index: Int) {
        guard folders.indices.contains(index), job == nil else { return }
        let item = folders[index]
        if item.up, let (input, found, child) = parentFolders.popLast() {
            navigatingFolder = true
            returningFolder = child
            address.stringValue = input
            lastSearch = (input, .passive)
            finished(.success(found), mode: .passive, input: input, refreshing: false, podcast: nil)
            chooseFolder()
            return
        }
        if !item.up, let found = folderListing, let input = lastSearch?.input {
            if parentFolders.count >= 12 { parentFolders.removeFirst() }
            parentFolders.append((input, found, item.url))
        }
        startSearch(mode: .passive, newInput: item.url, navigating: true)
    }

    @objc private func findStreams() { if !historyOpen { startSearch(mode: .passive) } }

    @objc private func findWithBrowser() { startSearch(mode: .browser) }

    @objc private func findInDirectory() { startSearch(mode: .directory) }

    @objc private func showGenres() {
        guard browseGenres.isEnabled, !historyOpen, window.attachedSheet == nil else { return }
        let sheet = RadioGenreSheet(manual: { [weak self] in self?.openManual() })
        sheet.present(on: window, browseReceivers: { [weak self] in self?.browseFMReceivers() }) { [weak self] genre in
            self?.startSearch(mode: .directory, newInput: genre)
        }
    }

    private var canRefresh: Bool {
        guard job == nil, !historyOpen, window.isKeyWindow, window.attachedSheet == nil else { return false }
        return showingFavourites ? defaults.string(forKey: sharedFolderPathKey) != nil && !transferringFavourites
            : lastSearch != nil
    }

    @objc private func refreshResults() {
        guard canRefresh else { return }
        if showingFavourites {
            syncSharedFavourites(on: window, feedback: .refresh)
        } else if let lastSearch {
            startSearch(mode: lastSearch.mode, refreshInput: lastSearch.input, podcast: podcastBrowse?.selected)
        }
    }

    @objc private func chooseAnotherPodcast() {
        guard !showingFavourites, job == nil, !historyOpen, window.attachedSheet == nil,
              let browse = podcastBrowse else { return }
        let shows = NSPopUpButton()
        let counts = Dictionary(grouping: browse.shows, by: \.label)
        shows.addItems(withTitles: browse.shows.enumerated().map { index, show in
            counts[show.label, default: []].count == 1 ? show.label : "\(show.label) (\(index + 1))"
        })
        shows.selectItem(at: browse.selected.flatMap { browse.shows.firstIndex(of: $0) } ?? 0)
        let sheet = ResultCommandSheet(title: "Choose a Podcast", action: "Open Episodes", fields: [
            ("Podcast shows", shows, "Choose a title and publisher. Open Episodes loads the public feed. Escape closes the picker.")
        ], manual: { [weak self] in self?.openManual() })
        sheet.present(on: window) { [weak self] in
            guard let self, browse.shows.indices.contains(shows.indexOfSelectedItem) else { return }
            let choice = browse.shows[shows.indexOfSelectedItem]
            if choice == browse.selected && !stations.isEmpty { return }
            startSearch(mode: .passive, newInput: browse.query, podcast: choice)
        }
    }

    private func startSearch(mode: SearchMode, refreshInput: String? = nil, newInput: String? = nil, podcast: PodcastShow? = nil, navigating: Bool = false) {
        guard job == nil, !installingUpdate else { return }
        let refreshing = refreshInput != nil
        navigatingFolder = navigating || refreshing
        if !navigatingFolder { parentFolders.removeAll() }
        let input = refreshInput ?? newInput ?? address.currentEditor()?.string ?? address.stringValue
        if podcast == nil {
            let raw = input.trimmingCharacters(in: .whitespacesAndNewlines)
            let url = URL(string: raw.contains("://") ? raw : "https://" + raw)
            if let url, let host = url.host?.lowercased(),
               ["fmdx.org", "www.fmdx.org", "servers.fmdx.org"].contains(host) && ["", "/"].contains(url.path) && url.query == nil ||
               ["kiwisdr.com", "www.kiwisdr.com", "rx.kiwisdr.com"].contains(host) {
                browseFMReceivers()
                return
            }
        }
        let running = ScanJob()
        rememberLastResults()
        let onVerified: ((Station) -> Void)? = refreshing || podcast != nil ? nil : { [weak self, weak running] row in
            guard let self, job === running, !isCancelling, !showingFavourites,
                  window.focusedView !== table, window.focusedView !== details,
                  !allStations.contains(where: { $0.url == row.url }) else { return }
            let firstResult = allStations.isEmpty
            allStations.append(row)
            render(resultView.apply(allStations, isPlayed: listening.isPlayed), preserving: Set(selectedStations.map(\.url)))
            if firstResult { setStatus("Results are ready. Still searching...") }
        }
        do {
            try running.start(podcast?.feed ?? input, mode: podcast == nil ? mode : .podcast,
                              fallback: podcast == nil && mode == .passive, recentSearches: history.entries,
                              onVerified: onVerified,
                              onFallback: { [weak self, weak running] next in
                guard let self, job === running, !isCancelling else { return }
                setStatus("Trying another method. " + next.starting)
            }) { [weak self] result in self?.finished(result, mode: mode, input: input, refreshing: refreshing, podcast: podcast) }
            if showingFavourites { toggleFavourites() }
            isCancelling = false
            job = running
            lastSearch = (input, mode)
            if !refreshing && podcast == nil {
                podcastBrowse = nil
                folders = []
                load([])
            }
            refreshNavigation()
            window.makeFirstResponder(cancel)
            if refreshing || newInput != nil { address.stringValue = input }
            setStatus(refreshing ? "Refreshing results..." : podcast.map { "Reading episodes for \($0.title)..." } ?? mode.starting)
            if preferences.sounds, startSound != nil {
                playSearchPulse()
                searchPulseTimer = Timer.scheduledTimer(timeInterval: 2, target: self,
                    selector: #selector(playSearchPulse), userInfo: nil, repeats: true)
            }
        } catch {
            setStatus(error.localizedDescription)
            window.makeFirstResponder(address)
        }
    }

    @objc private func cancelSearch() {
        guard let job, !isCancelling else { return }
        isCancelling = true
        stopSearchPulse()
        job.cancel()
    }

    private func escapeMainWindow() -> Bool {
        guard !historyOpen, window.attachedSheet == nil else { return false }
        if job != nil { cancelSearch(); return true }
        if showingFavourites {
            toggleFavourites()
            return true
        }
        guard podcastBrowse != nil, window.focusedView === table || window.focusedView === details else { return false }
        chooseAnotherPodcast()
        return true
    }

    @objc private func playSearchPulse() {
        guard preferences.sounds, job != nil, !isCancelling else { return }
        startSound?.stop()
        startSound?.play()
    }

    private func stopSearchPulse() {
        searchPulseTimer?.invalidate()
        searchPulseTimer = nil
        startSound?.stop()
    }

    private func finished(_ result: Result<SearchResult, Error>, mode: SearchMode, input: String,
                          refreshing: Bool, podcast: PodcastShow?) {
        stopSearchPulse()
        let focused = window.focusedView
        let moveFocus = focused === cancel || focused === address || focused === find || focused === browseReceivers || focused === browseGenres
        job = nil
        let keepResults = (refreshing || podcast != nil) && !stations.isEmpty
        if !isCancelling, case .success(let found) = result, let shows = found.podcastShows, !shows.isEmpty {
            podcastBrowse = (shows, nil, input)
            refreshNavigation()
            setStatus("\(shows.count) podcasts found.")
            window.makeFirstResponder(address)
            chooseAnotherPodcast()
            return
        }
        var message: String
        if isCancelling {
            message = keepResults ? "Refresh cancelled. Previous results kept." : "Search cancelled."
        } else {
            switch result {
            case .success(let found):
                if podcast != nil && keepResults && found.stations.isEmpty {
                    message = (found.listingNotice ?? "No playable episodes found.") + " Previous results kept."
                    break
                }
                if let podcast, let browse = podcastBrowse { podcastBrowse = (browse.shows, podcast, browse.query) }
                folders = found.folders ?? []
                if folders.first?.up != true, let (address, _, _) = parentFolders.last {
                    folders.insert(MediaFolder(name: "Up one level", url: address, up: true), at: 0)
                }
                folderListing = folders.isEmpty ? nil : found
                browseFolders.entries = folders
                browseFolders.reloadData()
                if !folders.isEmpty {
                    let index = folders.firstIndex { $0.url == returningFolder } ?? (folders.count > 1 && folders[0].up ? 1 : 0)
                    browseFolders.selectRowIndexes(IndexSet(integer: index), byExtendingSelection: false)
                    browseFolders.scrollRowToVisible(index)
                }
                returningFolder = nil
                let rememberable = found.entryWasWebsite == true ? found.stations.count :
                    found.stations.filter { $0.isVideo != true && $0.isTrack != true }.count
                if !navigatingFolder && history.remember(input, verifiedStreams: folders.contains(where: { !$0.up }) ? 1 : rememberable, in: defaults) { refreshHistory() }
                let previousFormat = resultView.format
                if refreshing {
                    allStations = found.stations
                    let sameResultType = fileIndexResults == (found.entryWasFileIndex == true)
                    fileIndexResults = found.entryWasFileIndex == true
                    resultView = sameResultType ? resultView.retainingAvailable(in: allStations, fileIndex: fileIndexResults)
                        : ResultView.forSearch(fileIndex: fileIndexResults, preferListedOrder: found.preferListedOrder == true)
                    render(resultView.apply(allStations, isPlayed: listening.isPlayed), preserving: Set(selectedStations.map(\.url)))
                } else if !stations.isEmpty && podcast == nil {
                    allStations = found.stations
                    fileIndexResults = found.entryWasFileIndex == true
                    resultView = ResultView.forSearch(fileIndex: fileIndexResults, preferListedOrder: found.preferListedOrder == true)
                    render(resultView.apply(allStations, isPlayed: listening.isPlayed), preserving: Set(selectedStations.map(\.url)))
                } else {
                    load(found.stations, fileIndex: found.entryWasFileIndex == true, preferListedOrder: found.preferListedOrder == true)
                }
                rememberLastResults()
                let prefix = podcast.map { $0.title + ". " } ??
                    (found.stations.isEmpty && (found.attempts ?? 0) > 1 ? "Automatic search: " : (found.method ?? mode).resultPrefix)
                message = (refreshing ? "Refresh finished. " : "") + prefix + found.summary
                if refreshing, let format = resultView.format {
                    let kind = found.entryWasFileIndex == true ? "tracks" : "streams"
                    message += " Showing \(stations.count) \(format) \(kind)."
                } else if refreshing, let previousFormat, !allStations.isEmpty {
                    message += " \(previousFormat) is no longer available. Showing all formats."
                }
            case .failure(let error):
                message = keepResults ? "Search could not finish. Previous results kept." :
                    ((error as? StreamError)?.errorDescription ?? StreamError.search.errorDescription ?? "Search failed.")
            }
        }
        refreshNavigation()
        setStatus(message)
        presentPendingUpdate()
        if let cue = SearchCompletionCue.select(verifiedStreams: (try? result.get().stations.count + (result.get().folders?.count ?? 0)) ?? 0,
                                                enabled: preferences.sounds, cancelled: isCancelling) {
            let sound = cue == .success ? doneSound : failureSound
            sound?.stop()
            sound?.play()
        }
        if moveFocus {
            if !folderPane.isHidden && stations.isEmpty { chooseFolder() }
            else { window.makeFirstResponder(stations.isEmpty ? status : table) }
        }
    }

    private func refreshHistory() {
        let input = address.stringValue
        address.removeAllItems()
        address.addItems(withObjectValues: history.entries)
        address.stringValue = input
    }

    @objc private func clearHistory() {
        guard job == nil else { return }
        history.clear(in: defaults)
        refreshHistory()
        setStatus("Search history cleared.")
    }

    @objc private func reset() {
        guard job == nil else { return }
        if showingFavourites { toggleFavourites() }
        LastResults.clear(in: defaults)
        lastSearch = nil
        podcastBrowse = nil
        folders = []
        if address.indexOfSelectedItem >= 0 { address.deselectItem(at: address.indexOfSelectedItem) }
        address.stringValue = ""
        load([])
        setStatus("Ready.")
        window.makeFirstResponder(address)
    }

    private func resultMenu() -> NSMenu {
        let menu = NSMenu()
        menu.addItem(item("Play Result", #selector(previewStream), "\r", modifiers: []))
        menu.addItem(item("Open Address in Browser", #selector(openStreamInBrowser), "\r", modifiers: .option))
        menu.addItem(item(table.selectedRowIndexes.count == 1 ? "Copy Address" : "Copy Addresses", #selector(copyAddress), "c"))
        menu.addItem(item("Review Text...", #selector(reviewStreamLine), functionFour, modifiers: []))
        menu.addItem(item("Save Playlist...", #selector(savePlaylist), "s"))
        menu.addItem(item("Save and Open in Default Player", #selector(openDefaultPlayer), "\r", modifiers: .shift))
        if table.selectedRowIndexes.count == 1 {
            menu.addItem(item(favouriteActionTitle, #selector(toggleFavourite), "d"))
        }
        if canRemoveSelectedFavourites {
            menu.addItem(item("Remove Selected Favourites...", #selector(removeSelectedFavourites)))
        }
        return menu
    }

    private func detailMenu() -> NSMenu? {
        guard let row = details.selectedDetail else { return nil }
        let menu = NSMenu()
        if let command = row.enterCommand {
            let title: String
            switch command {
            case .savePlaylist: title = "Save Playlist..."
            case .scanServer: title = "Scan Stream Server"
            default: title = "Search This Address"
            }
            menu.addItem(item(title, #selector(activateDetail), "\r", modifiers: []))
        }
        if row.sourcePlaylist != nil {
            menu.addItem(item("Add Playlist to Favourites", #selector(addSourcePlaylist), "\r", modifiers: [.option, .shift]))
        }
        if row.address != nil {
            menu.addItem(item("Open in Browser", #selector(openDetail), "\r", modifiers: .option))
        }
        menu.addItem(item(row.address == nil ? "Copy Value" : "Copy Address", #selector(copyDetail), "c"))
        menu.addItem(item("Review Text...", #selector(reviewDetailLine), functionFour, modifiers: []))
        if row.kind == .streamAddress, row.server != nil {
            menu.addItem(item("Scan Stream Server", #selector(scanDetailServer), "\r", modifiers: .shift))
        }
        return menu
    }

    @objc private func activateDetail() {
        if let row = details.selectedDetail, let command = row.enterCommand { runDetailAction(command, row: row) }
    }

    @objc private func openDetail() {
        if let row = details.selectedDetail { runDetailAction(.openBrowser, row: row) }
    }

    @objc private func copyDetail() {
        if let row = details.selectedDetail { runDetailAction(.copy, row: row) }
    }

    @objc private func reviewStreamLine() {
        if let text = streamLine(at: table.selectedRow) { reviewLine(text) }
    }

    @objc private func reviewDetailLine() {
        if let row = details.selectedDetail { runDetailAction(.review, row: row) }
    }

    private func reviewLine(_ text: String) {
        guard window.attachedSheet == nil else { return }
        let review = HelpPanel(title: "Review Text", text: text, bodyLabel: "Text")
        review.enableReviewHelp { [weak self] in self?.openManual() }
        reviewPanel = review
        review.present(on: window)
    }

    @objc private func scanDetailServer() {
        if let row = details.selectedDetail { runDetailAction(.scanServer, row: row) }
    }

    @objc private func addSourcePlaylist() {
        if let row = details.selectedDetail { runDetailAction(.addPlaylist, row: row) }
    }

    private func runDetailAction(_ command: DetailTable.Command, row: DetailRow) {
        switch command {
        case .search:
            if details.canSearch, let target = row.address { startSearch(mode: .passive, newInput: target.absoluteString) }
        case .addPlaylist:
            guard let playlist = row.sourcePlaylist else { return }
            if syncingFavourites { setStatus("Favourites are syncing. Try again in a moment."); return }
            if favourites.contains(where: { $0.url == playlist.url }) {
                setStatus("This playlist is already in Favourites.")
                return
            }
            let addition = Favourites.adding([playlist], to: favouriteGroups, key: "")
            guard addition.added > 0 else { setStatus("Could not save this playlist."); return }
            do {
                try saveFavourites(addition.groups)
                setStatus("Added " + playlist.name + " to Favourites.")
            } catch { setStatus("Could not save Favourites.") }
        case .scanServer:
            if details.canSearch, let server = row.server { startSearch(mode: .passive, newInput: server.absoluteString) }
        case .savePlaylist:
            if details.canSearch, let station = row.playlistStation { exportPlaylist([station]) }
        case .openBrowser:
            if let target = row.address { openAddressInBrowser(target) }
        case .copy:
            copyText(row.value, confirmation: row.label + " copied.")
        case .review:
            reviewLine(row.text)
        }
    }

    @objc private func copyAddress() {
        let selection = selectedStations
        guard !selection.isEmpty else { return }
        copyText(selection.map(\.url).joined(separator: "\n"),
                 confirmation: selection.count == 1 ? "Address copied." : "\(selection.count) addresses copied.")
    }

    private func copyText(_ text: String, confirmation: String) {
        NSPasteboard.general.clearContents()
        if NSPasteboard.general.setString(text, forType: .string) { setStatus(confirmation) }
        else { showMessage("Copy Could Not Finish", "The clipboard is unavailable. Try again.") }
    }

    @objc private func savePlaylist() {
        exportPlaylist(selectedStations)
    }

    private func exportPlaylist(_ selection: [Station]) {
        guard !selection.isEmpty, window.attachedSheet == nil else { return }
        do { try FileManager.default.createDirectory(at: playlistsAndFavouritesFolder, withIntermediateDirectories: true) }
        catch { showMessage("Could Not Open Playlist Folder", error.localizedDescription); return }
        let save = NSSavePanel()
        save.title = "Save Playlist"
        save.directoryURL = playlistsAndFavouritesFolder
        save.allowedContentTypes = [UTType(filenameExtension: "m3u8") ?? .data]
        save.nameFieldStringValue = Playlist.stem(selection) + ".m3u8"
        save.beginSheetModal(for: window) { [weak self] response in
            guard response == .OK, let file = save.url else { return }
            do {
                try Playlist.data(selection).write(to: file, options: .atomic)
                self?.reportSaved(file, count: selection.count)
            } catch { self?.showMessage("Playlist Could Not Be Saved", error.localizedDescription) }
        }
    }

    @objc private func openPlaylistFolder() {
        openStorageFolder(playlistsAndFavouritesFolder, name: "Playlist")
    }

    @objc private func openRecordingsFolder() {
        let path = preferences.recordingFolder ?? Preferences.defaultFolder.path
        openStorageFolder(URL(fileURLWithPath: path, isDirectory: true), name: "Recordings")
    }

    private func openStorageFolder(_ folder: URL, name: String) {
        do {
            try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
            if !NSWorkspace.shared.open(folder) {
                showMessage("Could Not Open \(name) Folder", "Finder could not open the \(name.lowercased()) folder.")
            }
        } catch { showMessage("Could Not Open \(name) Folder", error.localizedDescription) }
    }

    private func registerPlayerKeys(_ keys: [String]) -> Bool {
        playbackKeys.configure(keys) { [weak self] action in
            guard let self else { return }
            // Carbon delivers an already registered shortcut instead of a keyDown.
            if let panel = settings?.window, panel.isKeyWindow, panel.attachedSheet == nil,
               let field = panel.firstResponder as? PlaybackKeyField, keys.indices.contains(action) {
                field.assign(keys[action])
                return
            }
            switch action {
            case 0: playPause()
            case 1: previousItem()
            case 2: nextItem()
            case 3: receiverVolumeDown()
            case 4: receiverVolumeUp()
            case 5: togglePlayer()
            case 6:
                if NSApp.isActive && window.isKeyWindow && window.isVisible && !window.isMiniaturized {
                    if statusItem != nil { window.performClose(nil) }
                    else { NSApp.hide(nil) }
                } else { showMainWindow() }
            default: break
            }
        }
    }

    private func saveAudio(active: Bool, finished: Bool = false) {
        if let item = playingItem, item.isTrack == true {
            listening.save(item, seconds: elapsed, finished: finished)
            if let data = try? JSONEncoder().encode(listening) { defaults.set(data, forKey: "ListeningHistory") }
        }
        guard let item = playingItem, DesktopQueue.reusable(item) else {
            defaults.removeObject(forKey: "LastAudio")
            defaults.removeObject(forKey: "LastAudioQueue")
            return
        }
        defaults.set(["name": item.name, "url": item.url, "format": item.format, "track": item.isTrack == true,
                      "podcast": item.isPodcastEpisode == true, "episodeKey": item.podcastEpisodeKey ?? "",
                      "duration": item.episodeDurationSeconds ?? 0,
                      "position": item.isTrack == true ? elapsed : 0, "active": active], forKey: "LastAudio")
    }

    private func restoreAudio() {
        guard let saved = defaults.dictionary(forKey: "LastAudio"), let url = saved["url"] as? String,
              let name = saved["name"] as? String, let format = saved["format"] as? String else { return }
        var item = Station(name: name, url: url, format: format, bitrate: nil, foundOn: url, isTrack: saved["track"] as? Bool)
        item.isPodcastEpisode = saved["podcast"] as? Bool
        item.podcastEpisodeKey = saved["episodeKey"] as? String
        if let duration = saved["duration"] as? Int, duration > 0 { item.episodeDurationSeconds = duration }
        guard DesktopQueue.reusable(item) else { return }
        playingItem = item
        let data = defaults.data(forKey: "LastAudioQueue")
        playingQueue = DesktopQueue.restore(data, current: item)
        if playingQueue.isEmpty {
            playingQueue = data == nil && stations.contains { $0.url == url } ? stations : [item]
        }
        elapsed = max(0, min(604800, saved["position"] as? Int ?? 0))
        paused = true
        updatePlayerPanel()
        if preferences.resumeAudio && saved["active"] as? Bool == true {
            playPause()
            if data == nil, playingQueue.count == 1, FMReceiver.from(item) != nil {
                Task {
                    guard let directory = await FMReceiverSession.receivers(), playingItem?.url == url,
                          playingQueue.count == 1, directory.rows.contains(where: { $0.station.url == url }) else { return }
                    playingQueue = directory.rows.map(\.station)
                    defaults.set(DesktopQueue.encode(playingQueue), forKey: "LastAudioQueue")
                    updatePlayerPanel()
                }
            }
        }
    }

    private func started(_ item: Station, queue: [Station], seconds: Int) {
        let valid = queue.filter { !["Playlist", "Podcast feed"].contains($0.format) && $0.isVideo != true }
        if valid.contains(where: { $0.url == item.url }) { playingQueue = valid }
        else if !playingQueue.contains(where: { $0.url == item.url }) { playingQueue = [item] }
        playingItem = item
        lastPlayed = item.url
        streamTitle = ""
        paused = false
        recording = false
        recordingPending = false
        recordingStatus = ""
        elapsed = seconds
        bufferedSeconds = 0
        defaults.set(DesktopQueue.encode(playingQueue), forKey: "LastAudioQueue")
        saveAudio(active: true)
        updatePlayerPanel()
    }

    private func cancelSeek() {
        seekTask?.cancel()
        seekTask = nil
        seeking = nil
    }

    private func seek(_ seconds: Int) {
        guard preferences.internalAudio, let item = playingItem, item.isTrack == true, !recording else { return }
        let target = min(max(0, seconds), max(0, (item.episodeDurationSeconds ?? 604800) - 1))
        cancelSeek()
        if fmPlaying && fmSession?.builtIn == true {
            pendingFM?.close()
            pendingFM = nil
            seeking = target
            seekTask = Task {
                try? await Task.sleep(for: .milliseconds(60))
                guard !Task.isCancelled, fmPlaying, !recording, playingItem?.url == item.url, let session = fmSession else { return }
                let reply = await session.request("seek \(target)")
                guard !Task.isCancelled, fmSession === session, fmPlaying, !recording else { return }
                if reply == "ok" {
                    elapsed = target
                    seeking = nil
                    updatePlayerPanel()
                } else {
                    startMedia(item, seconds: target, queue: playingQueue, seek: true)
                }
            }
        } else {
            elapsed = target
            paused = true
            saveAudio(active: false)
        }
        updatePlayerPanel()
    }

    private func startMedia(_ item: Station, seconds: Int, queue: [Station], seek: Bool = false) {
        if !seek { cancelSeek() }
        guard preferences.internalAudio, let address = StreamPreview.address(item) else { return }
        let source = FMReceiver(name: item.name, city: "", country: "", countryName: "", address: address)
        pendingFM?.close()
        let candidate = FMReceiverSession(source, builtIn: true, volume: preferences.receiverVolume,
                                          device: preferences.receiverDevice, media: item, position: seconds)
        pendingFM = candidate
        setStatus("Buffering \(item.name)…")
        Task {
            let reply = await candidate.request(nil)
            guard pendingFM === candidate else { return }
            cancelSeek()
            guard reply == "ready" else { failFM(candidate); updatePlayerPanel(); return }
            fmTuning?.dismiss()
            if fmPlaying && fmSession?.builtIn == true { saveAudio(active: false) }
            fmSession?.close()
            fmSession = candidate
            pendingFM = nil
            fmPlaying = true
            started(item, queue: queue, seconds: seconds)
            setStatus("Playing \(item.name).")
            refreshTuneReceiver()
            fmPicker?.update()
            monitorFMPlayback(candidate)
        }
    }

    private func playInternal(_ item: Station, seconds: Int) {
        if let receiver = FMReceiver.from(item), preferences.builtInReceivers { startFMPlayback(receiver, keepQueue: true) }
        else if preferences.internalAudio { startMedia(item, seconds: seconds, queue: playingQueue) }
        else { setStatus("Choose the built-in player in Settings to resume.") }
    }

    @objc private func sendExternal() { play(selectedStations, external: true) }
    @objc private func previousItem() { movePlayback(-1) }
    @objc private func nextItem() { movePlayback(1) }
    private func neighbour(_ delta: Int) -> Station? {
        DesktopQueue.neighbour(playingQueue, current: playingItem, delta: delta)
    }
    private func movePlayback(_ delta: Int) {
        guard let item = neighbour(delta) else { return }
        playInternal(item, seconds: listening.position(item))
    }

    @objc private func playPause() {
        if fmPlaying && fmSession?.builtIn == true {
            paused = true
            saveAudio(active: false)
            stopFMPlayback()
            setStatus("Paused.")
            updatePlayerPanel()
        } else if let playingItem { playInternal(playingItem, seconds: elapsed) }
        else { previewStream() }
    }

    @objc private func openNowPlaying() {
        if let playerPanel, playerPanel.window.isVisible { playerPanel.window.makeKeyAndOrderFront(nil) }
        else { togglePlayer() }
    }

    @objc private func togglePlayer() {
        if let playerPanel, playerPanel.window.isVisible { playerPanel.window.close(); return }
        if playerPanel == nil {
            playerPanel = DesktopPlayerPanel(setVolume: { [weak self] in self?.setPlaybackVolume($0) }, seek: { [weak self] in self?.seek($0) }) { [weak self] index in
                guard let self else { return }
                switch index {
                case 0: previousItem()
                case 1: playPause()
                case 2: nextItem()
                case 3: stopReceiver()
                case 4: recordReceiver()
                case 7: scheduleRecording()
                case 5:
                    if let fmTuning { fmTuning.bringForward() }
                    else if let session = fmSession, session.builtIn && session.media == nil {
                        showFMTuning(session.receiver, parent: fmPicker?.window ?? window)
                    }
                case 6: defaults.set(!autoAdvance, forKey: "AutoAdvanceFiles")
                default: break
                }
                updatePlayerPanel()
            }
        }
        updatePlayerPanel()
        NSApp.activate(ignoringOtherApps: true)
        playerPanel?.window.makeKeyAndOrderFront(nil)
        playerPanel?.animate { [weak self] in self?.fmSession }
    }

    private func updatePlayerPanel() {
        let active = fmPlaying && fmSession?.builtIn == true
        let canResume = paused && fmSession == nil && playingItem.map {
            FMReceiver.from($0) == nil ? preferences.internalAudio : preferences.builtInReceivers
        } == true
        let available = active || canResume
        if nowPlaying.isHidden == available {
            if !available && window.focusedView === nowPlaying { window.makeFirstResponder(status) }
            nowPlaying.isHidden = !available
            refreshNavigation()
        }
        let state = active ? "Playing" : paused ? "Paused" : "Stopped"
        let title = playingItem.map { "\(state): \($0.name)" } ?? "No audio selected."
        let detail = active && !recordingStatus.isEmpty ? "\n" + recordingStatus : ""
        playerPanel?.update(title + (streamTitle.isEmpty ? "" : "\n" + streamTitle) + detail, active, recording,
                            canGoBack: neighbour(-1) != nil, canGoForward: neighbour(1) != nil,
                            preferences, track: preferences.internalAudio && playingItem?.isTrack == true,
                            elapsed: seeking ?? elapsed, duration: playingItem?.episodeDurationSeconds, buffered: bufferedSeconds,
                            tunable: fmSession.map { canTuneFM($0.receiver) } ?? false, autoAdvance: autoAdvance, pending: recordingPending)
        var caption = "StreamSift"
        if active, let item = playingItem {
            caption += " - " + (streamTitle.isEmpty || streamTitle == item.name ? item.name : streamTitle + " - " + item.name)
        } else if preferences.builtInReceivers || preferences.internalAudio {
            caption += paused ? " - Paused: " + (playingItem?.name ?? "") : " - Stopped"
        }
        if window.title != caption { window.title = caption }
        if let button = statusItem?.button, button.toolTip != caption {
            button.toolTip = caption
            button.setAccessibilityLabel(caption)
        }
    }

    @objc private func previewStream() { play(selectedStations) }

    private func play(_ selection: [Station], random: Bool = false, external: Bool = false, fromReceiverPicker: Bool = false) {
        guard let first = selection.first, window.attachedSheet == nil || fromReceiverPicker else { return }
        if selection.count == 1, first.format == "Playlist" {
            startSearch(mode: .passive, newInput: first.url)
            return
        }
        if selection.count == 1, first.format == "Podcast feed" {
            startSearch(mode: .passive, newInput: first.url,
                        podcast: PodcastShow(title: first.name, publisher: nil, feed: first.url))
            return
        }
        if selection.count == 1, let receiver = FMReceiver.from(first) {
            startFMPlayback(receiver, external: external)
            return
        }
        if selection.count > 1 && !selection.allSatisfy({ $0.isTrack == true }) {
            setStatus("Select one result to play it, or press Shift+Return to save and open the selection.")
            return
        }
        if preferences.internalAudio && !external {
            startMedia(first, seconds: paused && playingItem?.url == first.url ? elapsed : listening.position(first),
                       queue: selection.count > 1 ? selection : stations)
            return
        }
        guard let address = StreamPreview.address(first) else {
            showMessage("Could Not Play Result", "The result does not have a public HTTP or HTTPS address.")
            return
        }
        let workspace = NSWorkspace.shared
        let associated = UTType(filenameExtension: "m3u8").flatMap { workspace.urlForApplication(toOpen: $0) }
        guard let target = StreamPreview.target(choice: preferences.mediaPlayer, customPath: preferences.customPlayerPath, associated: associated,
            associatedIdentifier: associated.flatMap { Bundle(url: $0)?.bundleIdentifier },
            installed: { workspace.urlForApplication(withBundleIdentifier: $0) }) else {
            let message: String
            switch preferences.mediaPlayer {
            case .automatic: message = "No playlist player was found. Use Choose Player in Settings or set a default app for .m3u8 files."
            case .custom: message = "The custom player could not be found. Use Choose Player in Settings."
            default: message = "StreamSift could not find \(preferences.mediaPlayer.title). Use Choose Player in Settings to locate it, or select Automatic."
            }
            showMessage("Play Result", message)
            return
        }
        let playback: URL
        let usesPlaylist = target.needsPlaylist || selection.count > 1
        do { playback = try usesPlaylist ? PlaybackHandoff.stage(selection) : address }
        catch { showMessage("Could Not Play Result", error.localizedDescription); return }
        // An explicit app target keeps an HTTP address out of the browser.
        workspace.open([playback], withApplicationAt: target.app, configuration: NSWorkspace.OpenConfiguration()) { [weak self] app, error in
            DispatchQueue.main.async {
                if error != nil || app == nil {
                    if usesPlaylist { try? FileManager.default.removeItem(at: playback) }
                    self?.showMessage("Could Not Play Result", "The player could not open the selection. Choose another player in Settings.")
                } else {
                    self?.stopFMPlayback()
                    let player = target.player?.displayName(customPath: target.app.path) ?? "your default playlist player"
                    if selection.count == 1 { self?.lastPlayed = first.url }
                    self?.setStatus(random ? "Sent \(first.name) to \(player)." :
                        selection.count == 1 ? "Sent to \(player)." : "Sent \(selection.count) tracks to \(player).")
                    if usesPlaylist {
                        DispatchQueue.main.asyncAfter(deadline: .now() + PlaybackHandoff.retention + 1) {
                            _ = try? PlaybackHandoff.prune()
                        }
                    }
                }
            }
        }
    }

    @objc private func browseFMReceivers() {
        guard job == nil, window.attachedSheet == nil, fmPicker == nil else { return }
        let picker = FMReceiverPicker(playReceiver: { [weak self] in self?.startFMPlayback($0) },
            tuneReceiver: { [weak self] in self?.showFMTuning($0, parent: $1) },
            canTune: { [weak self] in self?.canTuneFM($0) == true },
            playing: { [weak self] in self?.playingFMAddress },
            guestAccess: { [weak self] in self?.currentFMGuestAccess($0) ?? .unknown },
            checkAccess: { [weak self] in await self?.checkFMGuestAccess($0) == true },
            isFavourite: { [weak self] in self?.isFMFavourite($0) == true },
            saveFavourite: { [weak self] in self?.toggleFMFavourite($0) })
        picker.openPlayer = { [weak self] in self?.openNowPlaying() }
        picker.playerAvailable = { [weak self] in self?.fmSession?.builtIn == true && self?.fmPlaying == true }
        fmPicker = picker
        let discovered = (allStations + favourites).compactMap(FMReceiver.from).filter { $0.openWebRx == true } +
            [fmSession?.receiver, pendingFM?.receiver].compactMap { $0 }.filter { $0.openWebRx == true }
        picker.present(on: window, restoring: fmPickerState,
                       pending: { [weak self] in self?.pendingFM?.receiver.address }, discovered: discovered) { [weak self, weak picker] in
            guard let self else { return }
            if let picker { fmPickerState = picker.state }
            fmPicker = nil
        }
    }

    private func isFMFavourite(_ receiver: FMReceiver) -> Bool {
        let url = receiver.station.url
        return favouriteGroups.contains { $0.stations.contains { $0.url == url } }
    }

    private func toggleFMFavourite(_ receiver: FMReceiver) {
        let station = receiver.station
        let remove = isFMFavourite(receiver)
        let next: [FavouriteGroup]
        if remove {
            next = Favourites.removing([station.url], from: favouriteGroups, key: nil)
        } else {
            let addition = Favourites.adding([station], to: favouriteGroups, key: "")
            guard addition.added > 0 else { fmPicker?.setStatus("Could not add this receiver to Favourites."); return }
            next = addition.groups
        }
        do {
            try saveFavourites(next)
            fmPicker?.setStatus(remove ? "Removed from Favourites." : "Added to Favourites.")
        } catch { fmPicker?.setStatus("Could not save Favourites.") }
    }

    private func currentFMGuestAccess(_ receiver: FMReceiver) -> FMGuestAccess {
        if receiver.isDAB { return .denied }
        if receiver.hasSessionTuning { return .allowed }
        guard let cached = fmGuestAccess[receiver.addressIdentity], cached.until > Date() else { return .unknown }
        return cached.value
    }

    private func checkFMGuestAccess(_ receiver: FMReceiver) async -> Bool {
        if receiver.isDAB || receiver.hasSessionTuning { return false }
        let address = receiver.addressIdentity
        if let cached = fmGuestAccess[address], cached.until > Date() { return false }
        guard fmGuestChecks.insert(address).inserted else { return false }
        fmPicker?.update()
        refreshTuneReceiver()
        let result = await FMReceiverSession.guestAccess(receiver)
        fmGuestAccess[address] = (result, Date().addingTimeInterval(result == .unknown ? 60 : 900))
        fmGuestChecks.remove(address)
        fmPicker?.update()
        refreshTuneReceiver()
        return true
    }

    private var playingFMAddress: URL? { fmPlaying && fmSession?.media == nil ? fmSession?.receiver.addressIdentity : nil }

    private func canTuneFM(_ receiver: FMReceiver) -> Bool {
        playingFMAddress == receiver.addressIdentity &&
            !fmGuestChecks.contains(receiver.addressIdentity) && currentFMGuestAccess(receiver) != .denied
    }

    private func refreshTuneReceiver() {
        let available = fmSession.map { canTuneFM($0.receiver) } ?? false
        tuneReceiver.isEnabled = available
        guard tuneReceiver.isHidden == available else { return }
        if !available, window.focusedView === tuneReceiver { window.makeFirstResponder(status) }
        tuneReceiver.isHidden = !available
        refreshNavigation()
    }

    @objc private func receiverVolumeUp() { adjustReceiverVolume(up: true) }
    @objc private func receiverVolumeDown() { adjustReceiverVolume(up: false) }

    private func adjustReceiverVolume(up: Bool) {
        guard fmSession?.builtIn == true, fmPlaying else { return }
        let level = DesktopPlayerPanel.steppedVolume(preferences.receiverVolume, up: up)
        guard level != preferences.receiverVolume else { return }
        setPlaybackVolume(level)
        let message = "Volume \(level)%"
        setStatus(message)
        fmPicker?.setStatus(message)
    }

    private func setPlaybackVolume(_ level: Int) {
        guard level != preferences.receiverVolume else { return }
        preferences.receiverVolume = level
        defaults.set(preferences.receiverVolume, forKey: "ReceiverVolume")
        applyReceiverOutput()
        updatePlayerPanel()
    }

    private func applyReceiverOutput() {
        let command = "output \(preferences.receiverVolume) \(Data(preferences.receiverDevice.utf8).base64EncodedString())"
        for session in [fmSession, pendingFM].compactMap({ $0 }) where session.builtIn {
            Task { _ = await session.request(command) }
        }
    }

    @objc private func recordReceiver() {
        sendRecording("")
    }

    private func scheduleRecording() {
        guard let panel = playerPanel, let session = fmSession, session.builtIn, fmPlaying else { return }
        let alert = NSAlert()
        alert.messageText = "Schedule Recording"
        let start = NSTextField(string: "")
        let end = NSTextField(string: "120")
        start.isEnabled = !recording
        let startText = "Start time (HH:mm), blank for now"
        let endText = "End time (HH:mm) or duration in minutes"
        start.setAccessibilityLabel(startText)
        end.setAccessibilityLabel(endText)
        let box = NSStackView(views: [NSTextField(labelWithString: startText), start,
                                      NSTextField(labelWithString: endText), end])
        box.orientation = .vertical
        box.alignment = .leading
        box.frame = NSRect(x: 0, y: 0, width: 320, height: 120)
        for field in [start, end] { field.widthAnchor.constraint(equalToConstant: 310).isActive = true }
        alert.accessoryView = box
        alert.addButton(withTitle: "Schedule")
        alert.addButton(withTitle: "Cancel")
        alert.window.initialFirstResponder = recording ? end : start
        let monitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { event in
            guard event.window === alert.window, event.charactersIgnoringModifiers == functionOne,
                  alert.window.attachedSheet == nil else { return event }
            HelpPanel(title: "Schedule Recording Help", text: ContextGuide.recordingSchedule, isHelp: true)
                .present(on: alert.window)
            return nil
        }
        alert.beginSheetModal(for: panel.window) { [weak self] response in
            if let monitor { NSEvent.removeMonitor(monitor) }
            guard let self, response == .alertFirstButtonReturn else { return }
            guard fmSession === session, fmPlaying else { setStatus("Playback changed. Schedule cancelled."); return }
            sendRecording(":" + Data((start.stringValue + "|" + end.stringValue).utf8).base64EncodedString())
        }
    }

    private func sendRecording(_ schedule: String) {
        guard let session = fmSession, session.builtIn, fmPlaying else { return }
        Task {
            let folder = preferences.recordingFolder ?? Preferences.defaultFolder.path
            let command = "record \(preferences.recordingFormat):\(preferences.skipSilenceDb)\(schedule) \(Data(folder.utf8).base64EncodedString())"
            guard let message = await session.request(command), fmSession === session else { return }
            setStatus(message)
            fmPicker?.setStatus(message)
        }
    }

    @objc private func stopReceiver() {
        guard fmSession?.builtIn == true else { return }
        paused = false
        saveAudio(active: false)
        stopFMPlayback()
        updatePlayerPanel()
        setStatus("Playback stopped.")
        fmPicker?.setStatus("Receiver stopped.")
    }

    @objc private func tuneFMReceiver() {
        guard let session = fmSession, window.attachedSheet == nil else { return }
        showFMTuning(session.receiver, parent: window)
    }

    private func showFMTuning(_ receiver: FMReceiver, parent: NSWindow) {
        guard fmTuning == nil, canTuneFM(receiver), let session = fmSession else { return }
        let tuning = FMTuningSheet(session: session, stepIndex: receiver.hasSessionTuning ? kiwiStep : fmStep) { [weak self] value in
            if !receiver.hasSessionTuning { self?.fmStep = value }
            else { self?.kiwiStep = value }
        }
        if session.builtIn { tuning.openPlayer = { [weak self] in self?.openNowPlaying() } }
        fmTuning = tuning
        tuning.present(on: parent) { [weak self] in self?.fmTuning = nil }
    }

    private func startFMPlayback(_ receiver: FMReceiver, external: Bool = false, keepQueue: Bool = false) {
        if receiver.isDAB {
            if !external && (preferences.internalAudio || preferences.builtInReceivers) {
                startMedia(receiver.station, seconds: 0, queue: keepQueue ? playingQueue : (fmPicker?.playbackQueue ?? stations))
            } else {
                play([receiver.station], external: true, fromReceiverPicker: true)
            }
            return
        }
        cancelSeek()
        let internalPlayer = !external && preferences.builtInReceivers
        let workspace = NSWorkspace.shared
        let associated = UTType(filenameExtension: "m3u8").flatMap { workspace.urlForApplication(toOpen: $0) }
        let target = StreamPreview.target(choice: preferences.mediaPlayer, customPath: preferences.customPlayerPath,
            associated: associated, associatedIdentifier: associated.flatMap { Bundle(url: $0)?.bundleIdentifier },
            installed: { workspace.urlForApplication(withBundleIdentifier: $0) })
        guard internalPlayer || target != nil else {
            fmPicker?.setStatus("Choose a media player in Settings.")
            return
        }
        pendingFM?.close()
        let candidate = FMReceiverSession(receiver, builtIn: internalPlayer,
                                          volume: preferences.receiverVolume, device: preferences.receiverDevice)
        pendingFM = candidate
        fmPicker?.setStatus("Buffering \(receiver.name)…")
        Task {
            if candidate.builtIn {
                guard await candidate.request(nil) == "ready", pendingFM === candidate else {
                    if pendingFM === candidate { failFM(candidate) }
                    return
                }
            } else {
                guard let target, let url = await candidate.start(), pendingFM === candidate else {
                    if pendingFM === candidate { failFM(candidate) }
                    return
                }
                let playback: URL
                do { playback = try target.needsPlaylist ? PlaybackHandoff.stageReceiver(receiver.name, address: url) : url }
                catch { failFM(candidate); return }
                let opened: Bool = await withCheckedContinuation { continuation in
                    workspace.open([playback], withApplicationAt: target.app, configuration: NSWorkspace.OpenConfiguration()) { app, error in
                        continuation.resume(returning: app != nil && error == nil)
                    }
                }
                guard pendingFM === candidate else { return }
                guard opened else { failFM(candidate); return }
            }
            for _ in 0..<30 {
                let playing = await candidate.request("playing")
                guard pendingFM === candidate else { return }
                if playing == "yes" {
                    if fmPlaying && fmSession?.builtIn == true { saveAudio(active: false) }
                    fmSession?.close()
                    fmSession = candidate
                    pendingFM = nil
                    fmPlaying = true
                    if candidate.builtIn {
                        started(receiver.station, queue: keepQueue ? playingQueue : (fmPicker?.playbackQueue ?? stations), seconds: 0)
                    } else { saveAudio(active: false) }
                    Task { _ = await checkFMGuestAccess(receiver) }
                    setStatus("Playing \(receiver.name).")
                    fmPicker?.setStatus("Playing \(receiver.name).")
                    refreshTuneReceiver()
                    fmPicker?.update()
                    monitorFMPlayback(candidate)
                    return
                }
                if playing == nil { break }
                try? await Task.sleep(for: .milliseconds(400))
            }
            failFM(candidate)
        }
    }

    private func failFM(_ session: FMReceiverSession) {
        guard pendingFM === session else { return }
        pendingFM = nil
        session.close()
        setStatus("Could not play \(session.receiver.name). Try Send to External Player.")
        fmPicker?.setStatus("Could not play \(session.receiver.name).")
    }

    private func monitorFMPlayback(_ session: FMReceiverSession) {
        fmMonitor?.cancel()
        fmMonitor = Task {
            while !Task.isCancelled, fmSession === session {
                try? await Task.sleep(for: .milliseconds(750))
                guard !Task.isCancelled, fmSession === session else { return }
                let reply = await session.request("playing")
                guard !Task.isCancelled, fmSession === session else { return }
                fmPlaying = reply == "yes"
                if fmPlaying && session.builtIn, let state = await session.request("status"), fmSession === session {
                    let parts = state.split(separator: "\t", maxSplits: 5, omittingEmptySubsequences: false)
                    if parts.count == 6 {
                        let before = elapsed
                        elapsed = playingItem?.isTrack == true ? (Int(parts[0]) ?? elapsed) : 0
                        recording = parts[1] == "1"
                        recordingPending = parts[1] == "2"
                        recordingStatus = String(parts[2])
                        if playingItem?.isTrack == true {
                            if let length = Int(parts[3]), length > 0 { playingItem?.episodeDurationSeconds = length }
                            bufferedSeconds = Int(parts[4]) ?? 0
                        }
                        streamTitle = String(parts[5])
                        if before / 10 != elapsed / 10 { saveAudio(active: true) }
                        updatePlayerPanel()
                    }
                }
                guard !Task.isCancelled, fmSession === session else { return }
                if !fmPlaying {
                    if session.builtIn {
                        let finished = reply == "finished"
                        if finished { elapsed = 0 }
                        saveAudio(active: false, finished: finished)
                        updatePlayerPanel()
                        if finished {
                            if let item = playingItem, item.isPodcastEpisode == true, stations.contains(where: { $0.url == item.url }) {
                                render(activeView.apply(activeResults, isPlayed: listening.isPlayed),
                                       preserving: Set(selectedStations.map(\.url)), switching: true)
                            }
                            setStatus("Playback finished.")
                            if autoAdvance && pendingFM == nil && playingItem?.isTrack == true,
                               let next = neighbour(1), next.isTrack == true { movePlayback(1) }
                            break
                        }
                    }
                    fmTuning?.dismiss()
                    if let reply, reply != "no" {
                        setStatus(reply)
                        fmPicker?.setStatus(reply)
                        refreshTuneReceiver()
                        fmPicker?.update()
                        break
                    }
                }
                refreshTuneReceiver()
                fmPicker?.update()
                if reply == nil { break }
            }
        }
    }

    private func stopFMPlayback() {
        cancelSeek()
        fmMonitor?.cancel()
        fmMonitor = nil
        pendingFM?.close()
        pendingFM = nil
        fmSession?.close()
        fmSession = nil
        fmPlaying = false
        fmTuning?.dismiss()
        refreshTuneReceiver()
        fmPicker?.update()
    }

    @objc private func openFocusedAddressInBrowser() {
        if window.focusedView === details { openDetail(); return }
        openStreamInBrowser()
    }

    @objc private func openStreamInBrowser() {
        guard table.selectedRowIndexes.count == 1, let selected, window.attachedSheet == nil else { return }
        if let address = StreamPreview.address(selected) { openAddressInBrowser(address) }
    }

    private func openAddressInBrowser(_ address: URL) {
        guard NSWorkspace.shared.open(address) else {
            showMessage("Could Not Open Address", "The address could not be opened in your browser.")
            return
        }
        setStatus("Opened in browser.")
    }

    @objc private func openDefaultPlayer() {
        let selection = selectedStations
        guard !selection.isEmpty, window.attachedSheet == nil else { return }
        do {
            let file = try Playlist.saveNew(selection, in: playlistsAndFavouritesFolder)
            reportSaved(file, count: selection.count)
            if !NSWorkspace.shared.open(file) {
                showMessage("Could Not Open the Playlist", "The playlist was saved at:\n\(file.path)\n\nChoose a default app for .m3u8 files in Finder.")
            }
        } catch { showMessage("Playlist Could Not Be Saved", error.localizedDescription) }
    }

    private func reportSaved(_ file: URL, count: Int) {
        setStatus("Playlist saved: \(file.lastPathComponent)" + (count > 1 ? ". \(count) items." : ""))
    }

    @objc private func showSettings() {
        if let settings, settings.window.isVisible {
            settings.window.makeKeyAndOrderFront(nil)
            return
        }
        let dialog = PreferencesWindow(current: preferences, currentFolder: playlistsAndFavouritesFolder,
            manual: { [weak self] in self?.openManual() },
            changeFolder: { [weak self] parent, useDefault, changed in
                self?.changePlaylistsAndFavouritesFolder(on: parent, useDefault: useDefault, changed: changed)
            },
            syncFavourites: { [weak self] in self?.syncSharedFavouritesNow(on: $0) }) { [weak self] choice in
            guard let self else { return false }
            guard registerPlayerKeys(choice.playerHotkeys) else {
                let conflict = playbackKeys.failedAction ?? 0
                _ = registerPlayerKeys(preferences.playerHotkeys)
                settings?.showKeyConflict(conflict)
                return false
            }
            choice.save(to: defaults)
            preferences = choice
            applyReceiverOutput()
            updateMenuBarItem()
            NSApp.appearance = choice.appearance.appKitAppearance
            if !choice.startupUpdates, pendingUpdate?.automatic == true { pendingUpdate = nil }
            setStatus("Settings saved.")
            return true
        }
        settings = dialog
        dialog.window.makeKeyAndOrderFront(nil)
    }

    @objc private func openProject() { NSWorkspace.shared.open(projectURL) }
    @objc private func openVersionHistory() { NSWorkspace.shared.open(projectURL.appendingPathComponent("releases")) }
    @objc private func donate() { NSWorkspace.shared.open(URL(string: "https://onj.me/donate")!) }
    @objc private func about() {
        guard window.attachedSheet == nil else { return }
        let alert = NSAlert()
        alert.messageText = "About StreamSift"
        let version = Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "Unknown"
        let build = Bundle.main.object(forInfoDictionaryKey: "CFBundleVersion") as? String ?? "Unknown"
        alert.informativeText = "Developed by Andre Louis with help from GPT Codex.\nArtwork by Alice Louis\nVersion \(version), build \(build)"
        let close = alert.addButton(withTitle: "Close")
        close.keyEquivalent = "\u{1b}"
        close.setAccessibilityHelp("Escape. Return to StreamSift.")
        alert.addButton(withTitle: "Andre's software catalogue").setAccessibilityHelp("Open the software catalogue in your browser.")
        alert.beginSheetModal(for: window) { response in
            if response == .alertSecondButtonReturn {
                NSWorkspace.shared.open(URL(string: "https://onj.me/software/")!)
            }
        }
    }
    @objc private func openManual() {
        if let manual = Bundle.main.url(forResource: "Manual", withExtension: "html") { NSWorkspace.shared.open(manual) }
    }

    @objc private func focusedHelp() {
        if let sheet = NSApp.keyWindow as? KeyboardWindow, sheet !== window {
            sheet.help?()
            return
        }
        guard window.attachedSheet == nil else { reviewPanel?.showReviewHelp(); return }
        let focus = window.helpControl ?? window.focusedView
        let help: (String, String)
        if focus === details, let row = details.selectedDetail {
            help = (row.label + " Help", ContextGuide.detail(row, canSearch: details.canSearch))
        } else if focus === table {
            help = ("Results Help", ContextGuide.streams(selected: table.selectedRowIndexes.count, tracks: tracksSelected,
                                                        fileColumns: visibleFileColumns, podcasts: table.showsPodcastColumns) +
                "\nCommand+D adds or removes a favourite. Command+B switches views. Command+Shift+R plays a random visible result." +
                (showingFavourites ? "\nEscape returns to search results." : ""))
        } else {
            let text = focus?.accessibilityHelp().flatMap { $0.isEmpty ? nil : $0 } ??
                "Enter a website address and press Return. When streams are found, use the results table to copy or save a stream."
            help = (focus?.accessibilityLabel() ?? "StreamSift Help", text)
        }
        HelpPanel(title: help.0, text: help.1, manual: { [weak self] in self?.openManual() }, isHelp: true)
            .present(on: window)
    }

    private func showMessage(_ title: String, _ message: String) {
        guard window.attachedSheet == nil else { setStatus(message); return }
        HelpPanel(title: title, text: message, manual: { [weak self] in self?.openManual() }).present(on: window)
    }

    @objc private func checkUpdates() {
        guard !checkingUpdate else { return }
        guard job == nil else {
            showMessage("Check for Updates", "Finish or cancel the search before checking for updates.")
            return
        }
        if let pendingUpdate {
            self.pendingUpdate = (pendingUpdate.release, false)
            presentPendingUpdate()
        } else {
            checkForUpdates(automatic: false)
        }
    }

    private func checkForUpdates(automatic: Bool) {
        guard !checkingUpdate else { return }
        checkingUpdate = true
        Task {
            defer {
                checkingUpdate = false
                presentPendingUpdate()
            }
            do {
                guard let release = try await Updater.latest() else {
                    if !automatic { showMessage("Check for Updates", "StreamSift is up to date.") }
                    return
                }
                if !automatic || preferences.startupUpdates { pendingUpdate = (release, automatic) }
            } catch {
                if !automatic { showMessage("Check for Updates", error.localizedDescription) }
            }
        }
    }

    private func presentPendingUpdate() {
        guard let offer = pendingUpdate, !checkingUpdate, job == nil, window.isKeyWindow,
              window.attachedSheet == nil, settings?.window.isVisible != true else { return }
        pendingUpdate = nil
        guard !offer.automatic || preferences.startupUpdates else { return }
        checkingUpdate = true
        Task {
            defer {
                checkingUpdate = false
                if installingUpdate {
                    installingUpdate = false
                    refreshNavigation()
                }
            }
            if !offer.automatic || !preferences.installUpdatesSilently {
                let alert = NSAlert()
                alert.messageText = "StreamSift \(offer.release.version) is available"
                let notes = String(offer.release.notes.prefix(2000))
                alert.informativeText = "Install to close and reopen StreamSift." + (notes.isEmpty ? "" : "\n\n" + notes)
                let install = alert.addButton(withTitle: "Install Update")
                install.keyEquivalent = ""
                install.setAccessibilityHelp("Install the verified update and reopen StreamSift.")
                let later = alert.addButton(withTitle: "Later")
                later.setAccessibilityHelp("Escape. Postpone this update.")
                later.keyEquivalent = "\u{1b}"
                alert.window.defaultButtonCell = later.cell as? NSButtonCell
                guard await alert.beginSheetModal(for: window) == .alertFirstButtonReturn else {
                    setStatus("Update postponed.")
                    return
                }
            }
            installingUpdate = true
            refreshNavigation()
            setStatus("Downloading and verifying the update...")
            do {
                try await Updater.install(offer.release)
            } catch {
                setStatus("Update could not finish.")
                showMessage("Update could not finish", error.localizedDescription)
            }
        }
    }
}

extension StreamSiftApp {
    private enum ToolbarAction: String, CaseIterable {
        case play, random, filter, favourites, saveFavourite

        var identifier: NSToolbarItem.Identifier { NSToolbarItem.Identifier(rawValue) }

        var selector: Selector {
            switch self {
            case .play: return #selector(StreamSiftApp.previewStream)
            case .random: return #selector(StreamSiftApp.playRandom)
            case .filter: return #selector(StreamSiftApp.showResultFilter)
            case .favourites: return #selector(StreamSiftApp.toggleFavourites)
            case .saveFavourite: return #selector(StreamSiftApp.toggleFavourite)
            }
        }

        var shortcut: String {
            switch self {
            case .play: return "Return"
            case .random: return "Command+Shift+R"
            case .filter: return "Command+L"
            case .favourites: return "Command+B"
            case .saveFavourite: return "Command+D"
            }
        }

        var symbol: String {
            switch self {
            case .play: return "play.fill"
            case .random: return "shuffle"
            case .filter: return "line.3.horizontal.decrease.circle"
            case .favourites: return "star"
            case .saveFavourite: return "plus.circle"
            }
        }
    }

    private func toolbarState(_ action: ToolbarAction) -> (title: String, enabled: Bool) {
        let single = table.selectedRowIndexes.count == 1
        let available = window.isKeyWindow && window.attachedSheet == nil
        switch action {
        case .play:
            let tracks = tracksSelected
            return (tracks ? (single ? "Play Track" : "Play Selected Tracks") : "Play Result", available && (single || tracks))
        case .random:
            return ("Play Random", favouritesCommandsAvailable && !stations.isEmpty)
        case .filter:
            return ("Filter and Sort...", available && job == nil && !activeResults.isEmpty)
        case .favourites:
            return (showingFavourites ? "Return to Search Results" : "Show Favourites", favouritesCommandsAvailable)
        case .saveFavourite:
            return (favouriteActionTitle, favouritesCommandsAvailable && !syncingFavourites && single)
        }
    }

    @objc private func toggleToolbar() {
        actionsToolbar.isVisible.toggle()
        defaults.set(actionsToolbar.isVisible, forKey: toolbarVisibilityKey)
        actionsToolbar.validateVisibleItems()
    }

    func toolbarAllowedItemIdentifiers(_ toolbar: NSToolbar) -> [NSToolbarItem.Identifier] {
        ToolbarAction.allCases.map(\.identifier) + [.space]
    }

    func toolbarDefaultItemIdentifiers(_ toolbar: NSToolbar) -> [NSToolbarItem.Identifier] {
        [ToolbarAction.play.identifier, ToolbarAction.random.identifier, ToolbarAction.filter.identifier,
         .space, ToolbarAction.favourites.identifier, ToolbarAction.saveFavourite.identifier]
    }

    func toolbar(_ toolbar: NSToolbar, itemForItemIdentifier identifier: NSToolbarItem.Identifier,
                 willBeInsertedIntoToolbar willBeInserted: Bool) -> NSToolbarItem? {
        guard let action = ToolbarAction(rawValue: identifier.rawValue) else { return nil }
        let item = NSToolbarItem(itemIdentifier: identifier)
        item.image = NSImage(systemSymbolName: action.symbol, accessibilityDescription: nil)
        item.target = self
        item.action = action.selector
        item.isEnabled = validateToolbarItem(item)
        return item
    }

    func validateToolbarItem(_ item: NSToolbarItem) -> Bool {
        guard let action = ToolbarAction(rawValue: item.itemIdentifier.rawValue) else { return false }
        let state = toolbarState(action)
        if action == .saveFavourite && item.label != state.title {
            item.image = NSImage(systemSymbolName: selectedIsFavourite ? "minus.circle" : action.symbol,
                                 accessibilityDescription: nil)
        }
        item.label = state.title
        item.toolTip = "\(state.title) (\(action.shortcut))"
        return state.enabled
    }
}

extension StreamSiftApp {
    private var favourites: [Station] {
        var seen = Set<String>()
        return favouriteGroups.flatMap(\.stations).filter { seen.insert($0.url).inserted }
    }
    private var playlistEntries: [Station] {
        guard let favouritePlaylist else { return favourites }
        return favouriteGroups.first { $0.key == favouritePlaylist }?.stations ?? []
    }
    private var activeResults: [Station] { showingFavourites ? playlistEntries : allStations }
    private var activeView: ResultView { showingFavourites ? favouriteView : resultView }
    private var visibleFileColumns: Bool {
        showingFavourites ? playlistEntries.contains { $0.isTrack == true } : fileIndexResults
    }
    private var favouritesCommandsAvailable: Bool {
        job == nil && !historyOpen && window.isKeyWindow && window.attachedSheet == nil
    }
    private var selectedIsFavourite: Bool {
        selected.map { row in (showingFavourites ? playlistEntries : favourites).contains { $0.url == row.url } } == true
    }

    private var favouriteActionTitle: String { selectedIsFavourite ? "Remove from Favourites" : "Add to Favourites" }

    @objc private func toggleFavourites() {
        guard job == nil else { return }
        let selection = Set(selectedStations.map(\.url))
        if showingFavourites {
            favouriteSelection = selection
            favouriteResultQuery = resultQuery
        } else {
            searchSelection = selection
            searchResultQuery = resultQuery
            searchStatus = status.string
        }
        showingFavourites.toggle()
        playlistScroll.isHidden = !showingFavourites
        if showingFavourites { refreshFavouritePlaylists() }
        resultQuery = showingFavourites ? favouriteResultQuery : searchResultQuery
        table.setAccessibilityLabel(showingFavourites ? "Favourites" : "Results")
        render(activeView.apply(activeResults, isPlayed: listening.isPlayed), preserving: showingFavourites ? favouriteSelection : searchSelection, switching: true)
        let favouriteStatus = playlistEntries.isEmpty ? "No favourites." : "Showing \(stations.count) of \(playlistEntries.count) favourites."
        setStatus(showingFavourites ? favouriteStatus + " Press Escape to return to search results." : searchStatus)
        window.makeFirstResponder(stations.isEmpty ? showingFavourites ? playlistTable : status : table)
        if showingFavourites { checkSharedFavourites() }
    }

    private func refreshFavouritePlaylists() {
        let index = favouriteGroups.firstIndex { $0.key == favouritePlaylist }
        if index == nil { favouritePlaylist = nil }
        rebuildingPlaylists = true
        playlistTable.reloadData()
        playlistTable.selectRowIndexes(IndexSet(integer: index.map { $0 + 1 } ?? 0), byExtendingSelection: false)
        rebuildingPlaylists = false
    }

    private func showFavouritePlaylist() {
        favouriteView = favouriteView.retainingAvailable(in: playlistEntries)
        render(favouriteView.apply(playlistEntries, isPlayed: listening.isPlayed), preserving: [], switching: true)
        setStatus("\(stations.count) \(stations.count == 1 ? "favourite" : "favourites").")
    }

    @objc private func focusFavouritePlaylists() {
        if showingFavourites { window.makeFirstResponder(playlistTable) }
    }

    private func playlistMenu() -> NSMenu {
        let menu = NSMenu()
        menu.addItem(item("Delete Playlist...", #selector(deleteFavouritePlaylist)))
        menu.addItem(.separator())
        menu.addItem(item("Import Favourites...", #selector(importFavourites)))
        menu.addItem(item("Export Favourites...", #selector(exportFavourites)))
        return menu
    }

    private var playlistsAndFavouritesFolder: URL {
        if let bookmark = defaults.data(forKey: sharedFolderBookmarkKey) {
            var stale = false
            if let folder = try? URL(resolvingBookmarkData: bookmark, options: .withoutUI, bookmarkDataIsStale: &stale) {
                return folder
            }
        }
        return defaults.string(forKey: sharedFolderPathKey).map { URL(fileURLWithPath: $0, isDirectory: true) } ?? preferences.folder
    }

    private func changePlaylistsAndFavouritesFolder(on parent: NSWindow, useDefault: Bool, changed: @escaping (URL) -> Void) {
        guard parent.attachedSheet == nil, !transferringFavourites, !syncingFavourites else { return }
        if useDefault {
            let folder = Preferences.defaultFolder
            if folder != playlistsAndFavouritesFolder {
                defaults.removeObject(forKey: sharedFolderCheckpointKey)
            }
            defaults.removeObject(forKey: sharedFolderBookmarkKey)
            defaults.set(folder.path, forKey: sharedFolderPathKey)
            defaults.set(false, forKey: automaticFavouriteSyncKey)
            changed(folder)
            return
        }
        let panel = NSOpenPanel()
        panel.title = "Choose Playlists and Favourites Folder"
        panel.prompt = "Choose Folder"
        panel.canChooseFiles = false
        panel.canChooseDirectories = true
        panel.canCreateDirectories = true
        panel.directoryURL = playlistsAndFavouritesFolder
        panel.beginSheetModal(for: parent) { [weak self] response in
            guard let self, response == .OK, let folder = panel.url else { return }
            do {
                let bookmark = try folder.bookmarkData(options: .minimalBookmark)
                let path = folder.standardizedFileURL.path
                if path != self.playlistsAndFavouritesFolder.standardizedFileURL.path {
                    self.defaults.removeObject(forKey: self.sharedFolderCheckpointKey)
                }
                self.defaults.set(path, forKey: self.sharedFolderPathKey)
                self.defaults.set(bookmark, forKey: self.sharedFolderBookmarkKey)
                self.defaults.set(true, forKey: self.automaticFavouriteSyncKey)
                changed(folder)
                DispatchQueue.main.async { self.checkSharedFavourites() }
            } catch { self.reportSharedFavourites(error.localizedDescription, on: parent) }
        }
    }

    private func syncSharedFavouritesNow(on parent: NSWindow) {
        guard parent.attachedSheet == nil, !transferringFavourites, !syncingFavourites else { return }
        syncSharedFavourites(on: parent, feedback: .settings)
    }

    @objc private func checkSharedFavourites() {
        guard !transferringFavourites, !syncingFavourites, window.attachedSheet == nil,
              settings?.window.attachedSheet == nil,
              let selectedPath = defaults.string(forKey: sharedFolderPathKey) else { return }
        let automatic = defaults.object(forKey: automaticFavouriteSyncKey) as? Bool ??
            (defaults.string(forKey: sharedFolderCheckpointKey) != nil ||
             selectedPath != Preferences.defaultFolder.standardizedFileURL.path)
        guard automatic else { return }
        syncSharedFavourites(on: window, feedback: .automatic)
    }

    private func syncSharedFavourites(on parent: NSWindow, feedback: FavouriteSyncFeedback) {
        guard !syncingFavourites else {
            if feedback == .refresh { setStatus("Favourites are already syncing.") }
            return
        }
        guard readableFavouriteLibrary else {
            let message = FavouriteError.unreadableLibrary.localizedDescription
            if feedback != .automatic { setStatus(message) }
            if feedback == .settings { reportSharedFavourites(message, on: parent) }
            return
        }
        let bookmark = defaults.data(forKey: sharedFolderBookmarkKey)
        let savedPath = defaults.string(forKey: sharedFolderPathKey)
        let folder = playlistsAndFavouritesFolder
        syncingFavourites = true
        let local = favouriteGroups
        let checkpoint = defaults.string(forKey: sharedFolderCheckpointKey)
        if feedback != .automatic { setStatus("Syncing favourites.") }
        DispatchQueue.global(qos: feedback == .automatic ? .utility : .userInitiated).async {
            let result = Result {
                if let bookmark {
                    var stale = false
                    let resolved = try URL(resolvingBookmarkData: bookmark, options: .withoutUI, bookmarkDataIsStale: &stale)
                    if stale {
                        throw SharedFavouritesError.unavailable("Choose the folder again to renew access.")
                    }
                    return try Favourites.sync(resolved, groups: local, checkpoint: checkpoint, merge: true)
                }
                if folder == Preferences.defaultFolder { try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true) }
                return try Favourites.sync(folder, groups: local, checkpoint: checkpoint, merge: true)
            }
            DispatchQueue.main.async {
                self.syncingFavourites = false
                guard savedPath == self.defaults.string(forKey: self.sharedFolderPathKey),
                      bookmark == self.defaults.data(forKey: self.sharedFolderBookmarkKey) else { return }
                do {
                    let synced = try result.get()
                    guard let savedCheckpoint = synced.checkpoint, synced.groups == nil || local == self.favouriteGroups else {
                        throw SharedFavouritesError.unavailable("Favourites could not be saved. Run sync again.")
                    }
                    if let groups = synced.groups { try self.saveFavourites(groups) }
                    if savedCheckpoint != checkpoint { self.defaults.set(savedCheckpoint, forKey: self.sharedFolderCheckpointKey) }
                    let summary = synced.summary ?? "Favourites synced."
                    if feedback != .automatic { self.setStatus(summary) }
                    if feedback == .settings { self.reportSharedFavourites(summary, on: parent) }
                } catch {
                    if feedback != .automatic { self.setStatus(error.localizedDescription) }
                    if feedback == .settings { self.reportSharedFavourites(error.localizedDescription, on: parent) }
                }
            }
        }
    }

    private func reportSharedFavourites(_ message: String, on parent: NSWindow) {
        let target = parent.isVisible ? parent : window
        guard target.attachedSheet == nil else { setStatus(message); return }
        HelpPanel(title: "Shared Favourites", text: message).present(on: target)
    }

    private var canRemoveSelectedFavourites: Bool {
        favouritesCommandsAvailable && !syncingFavourites && showingFavourites && !selectedStations.isEmpty
    }

    @objc private func removeSelectedFavourites() {
        guard canRemoveSelectedFavourites else { return }
        let addresses = Set(selectedStations.map(\.url))
        let group = favouritePlaylist
        let name = favouriteGroups.first(where: { $0.key == group })?.name ?? ""
        let scope = group == nil ? "from all playlists" : "from “\(name)”"
        let count = "\(addresses.count) \(addresses.count == 1 ? "favourite" : "favourites")"
        let alert = NSAlert()
        alert.messageText = "Remove Selected Favourites"
        alert.informativeText = "Remove \(count) \(scope)?" + (group == nil ? "" : " Copies in other playlists will stay there.")
        alert.addButton(withTitle: "Cancel").setAccessibilityHelp("Keep your favourites unchanged.")
        let confirm = alert.addButton(withTitle: "Remove")
        confirm.setAccessibilityHelp("Remove selected entries from this list.")
        confirm.hasDestructiveAction = true
        alert.beginSheetModal(for: window) { [weak self] answer in
            guard let self, answer == .alertSecondButtonReturn else { return }
            do {
                try saveFavourites(Favourites.removing(addresses, from: favouriteGroups, key: group))
                window.makeFirstResponder(stations.isEmpty ? playlistTable : table)
                setStatus("Removed \(count) \(scope).")
            } catch { showMessage("Remove Selected Favourites", error.localizedDescription) }
        }
    }

    @objc private func deleteFavouritePlaylist() {
        guard favouritesCommandsAvailable, !syncingFavourites, showingFavourites, let key = favouritePlaylist,
              let group = favouriteGroups.first(where: { $0.key == key }) else { return }
        let alert = NSAlert()
        alert.messageText = "Delete Playlist"
        alert.informativeText = "Delete “\(group.name)” and all its entries? Copies in other playlists will stay there."
        alert.addButton(withTitle: "Cancel").setAccessibilityHelp("Keep your favourites unchanged.")
        let confirm = alert.addButton(withTitle: "Delete")
        confirm.setAccessibilityHelp("Delete this playlist and its entries. Copies in other playlists stay.")
        confirm.hasDestructiveAction = true
        alert.beginSheetModal(for: window) { [weak self] answer in
            guard let self, answer == .alertSecondButtonReturn else { return }
            do {
                try saveFavourites(favouriteGroups.filter { $0.key != key })
                window.makeFirstResponder(playlistTable)
                setStatus("Deleted playlist “\(group.name)”.")
            } catch { showMessage("Delete Playlist", error.localizedDescription) }
        }
    }

    @objc private func toggleFavourite() {
        guard favouritesCommandsAvailable, !syncingFavourites,
              table.selectedRowIndexes.count == 1, let row = selected else { return }
        guard Favourites.canSave(row) else {
            showMessage("Add to Favourites", "Choose a station or track with a stable public audio address.")
            return
        }
        let group = showingFavourites ? favouritePlaylist : nil
        let remove = selectedIsFavourite
        let next: [FavouriteGroup]
        if remove {
            next = Favourites.removing([row.url], from: favouriteGroups, key: group)
        } else {
            let addition = Favourites.adding([row], to: favouriteGroups, key: group ?? "")
            guard addition.added > 0 else { showMessage("Favourites", FavouriteError.full.localizedDescription); return }
            next = addition.groups
        }
        do {
            try saveFavourites(next)
            setStatus(remove ? "Removed from Favourites." : "Added to Favourites.")
        } catch { showMessage("Favourites", error.localizedDescription) }
    }

    private func saveFavourites(_ next: [FavouriteGroup]) throws {
        try Favourites.saveGroups(next, to: defaults)
        let previous = favouriteGroups
        let previousTotal = showingFavourites ? favourites.count : 0
        favouriteGroups = next
        if previous.map(\.key) != next.map(\.key) {
            refreshFavouritePlaylists()
        } else if showingFavourites {
            var changedCounts = IndexSet(next.indices.filter { previous[$0].stations.count != next[$0].stations.count }.map { $0 + 1 })
            if previousTotal != favourites.count { changedCounts.insert(0) }
            if !changedCounts.isEmpty {
                playlistTable.reloadData(forRowIndexes: changedCounts, columnIndexes: IndexSet(integer: 0))
            }
        }
        favouriteView = favouriteView.retainingAvailable(in: playlistEntries)
        if showingFavourites {
            let hadFocus = window.focusedView === table || window.focusedView === details
            render(favouriteView.apply(playlistEntries, isPlayed: listening.isPlayed), preserving: Set(selectedStations.map(\.url)))
            if stations.isEmpty && hadFocus { window.makeFirstResponder(playlistTable) }
        } else { refreshNavigation() }
    }

    @objc private func playRandom() {
        guard favouritesCommandsAvailable, let row = Favourites.random(in: stations, avoiding: lastPlayed) else { return }
        play([row], random: true)
    }

    @objc private func importFavourites() {
        guard favouritesCommandsAvailable, !transferringFavourites, !syncingFavourites else { return }
        let panel = NSOpenPanel()
        panel.title = "Import Favourites"
        panel.directoryURL = playlistsAndFavouritesFolder
        panel.allowedContentTypes = ["m3u", "m3u8", "pls", "opml"].compactMap { UTType(filenameExtension: $0, conformingTo: .data) }
        panel.beginSheetModal(for: window) { [weak self] response in
            guard let self, response == .OK, let url = panel.url else { return }
            transferringFavourites = true
            DispatchQueue.global(qos: .userInitiated).async {
                let converted = Result { try Favourites.importPlaylist(url) }
                DispatchQueue.main.async {
                    self.transferringFavourites = false
                    do {
                        let list = try converted.get()
                        let podcasts = url.pathExtension.lowercased() == "opml"
                        let key = podcasts ? "Podcasts" : list.isStreamSiftExport ? "" : Favourites.playlistKey(for: url)
                        let updated = Favourites.adding(list.stations, to: self.favouriteGroups, key: key,
                                                       skipExisting: podcasts || list.isStreamSiftExport)
                        if updated.added > 0 { try self.saveFavourites(updated.groups) }
                        if podcasts {
                            let missed = list.skipped + list.stations.count - updated.added
                            self.setStatus("Added \(updated.added) podcast subscriptions. Skipped \(missed) entries.")
                        } else { self.setStatus(list.summary(added: updated.added)) }
                    } catch { self.showMessage("Import Favourites", error.localizedDescription) }
                }
            }
        }
    }

    @objc private func exportFavourites() {
        guard favouritesCommandsAvailable, !transferringFavourites, !favourites.isEmpty else { return }
        let panel = NSSavePanel()
        panel.title = "Export Favourites"
        panel.directoryURL = playlistsAndFavouritesFolder
        let feeds = favourites.filter { $0.format == "Podcast feed" }
        let onlyPodcasts = feeds.count == favourites.count
        panel.nameFieldStringValue = onlyPodcasts ? "StreamSift Podcasts.opml" : "StreamSift Favourites.m3u8"
        let types = onlyPodcasts ? ["opml"] : feeds.isEmpty ? ["m3u8"] : ["m3u8", "opml"]
        panel.allowedContentTypes = types.compactMap { UTType(filenameExtension: $0, conformingTo: .data) }
        panel.beginSheetModal(for: window) { [weak self] response in
            guard let self, response == .OK, let url = panel.url else { return }
            transferringFavourites = true
            let entries = favourites
            DispatchQueue.global(qos: .userInitiated).async {
                let written = Result { try Favourites.exportPlaylist(entries, to: url) }
                DispatchQueue.main.async {
                    self.transferringFavourites = false
                    switch written {
                    case .success: self.setStatus(url.pathExtension.lowercased() == "opml" ?
                                                  "Podcast subscriptions exported." : "Favourites exported.")
                    case .failure(let error): self.showMessage("Export Favourites", error.localizedDescription)
                    }
                }
            }
        }
    }
}

if CommandLine.arguments.dropFirst().first == "--self-test" {
    do { try selfTest(); print("StreamSift Mac checks passed.") }
    catch { fputs("Mac self-test failed: \(error)\n", stderr); exit(1) }
} else {
    signal(SIGPIPE, SIG_IGN)
    MainActor.assumeIsolated {
        let application = NSApplication.shared
        if let artwork = Bundle.main.object(forInfoDictionaryKey: "StreamSiftArtwork") as? Data,
           let icon = NSImage(data: artwork) {
            application.applicationIconImage = icon
        }
        application.setActivationPolicy(.regular)
        let app = StreamSiftApp()
        application.delegate = app
        application.run()
    }
}
