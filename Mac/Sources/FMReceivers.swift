import AppKit
import Carbon.HIToolbox

struct KiwiBand: Codable, Equatable, Sendable {
    let minimum: Decimal
    let maximum: Decimal

    var description: String { "\(minimum) to \(maximum) MHz" }
}

struct FMReceiverDirectory: Decodable, Sendable {
    let rows: [FMReceiver]
    let status: String
}

struct FMReceiver: Codable, Equatable, Sendable {
    static let mediaFormat = "FM receiver"
    let name: String
    let city: String
    let country: String
    let countryName: String
    let address: URL
    var kiwi: KiwiBand? = nil
    var local: Bool = false
    var openWebRx: Bool? = nil
    var network: String? = nil
    var notes: String? = nil
    var offline: Bool? = nil
    var advertisedBands: String? = nil
    var coverage: String {
        if let advertisedBands { return advertisedBands }
        guard let kiwi else { return "" }
        func overlaps(_ low: Decimal, _ high: Decimal) -> Bool {
            kiwi.minimum < high && kiwi.maximum > low
        }
        var names: [String] = []
        if overlaps(118, 137) { names.append("Airband") }
        if overlaps(446, 446.2) { names.append("PMR446") }
        if overlaps(462.55, 462.725) || overlaps(467.55, 467.725) { names.append("GMRS") }
        return names.joined(separator: ", ")
    }

    var addressIdentity: URL { Self.canonicalAddress(address) ?? address }
    var hasSessionTuning: Bool { kiwi != nil || openWebRx == true }
    var isDAB: Bool { network == "DAB" || network == "DAB+" }
    var provider: String { if isDAB { return network ?? "DAB" }; return openWebRx == true ? "OpenWebRX" : kiwi == nil ? "FM-DX" : network ?? "KiwiSDR" }

    var station: Station {
        Station(name: name, url: address.absoluteString, format: isDAB ? "MP3" : hasSessionTuning ? (provider == "FlyDog" ? "KiwiSDR" : provider) + " receiver" : (local ? "Local FM receiver" : Self.mediaFormat),
                bitrate: nil, foundOn: address.absoluteString, localOnly: local ? true : nil, receiverNotes: notes)
    }

    static func from(_ station: Station) -> FMReceiver? {
        if station.format == "OpenWebRX receiver", station.isTrack != true, let url = URL(string: station.url),
           url.query == nil, let address = canonicalAddress(url),
           ["http", "https"].contains(address.scheme ?? ""), Favourites.canSave(station) || station.localOnly == true {
            return FMReceiver(name: station.name, city: "", country: "", countryName: "", address: address,
                              local: station.localOnly == true, openWebRx: true)
        }
        if station.localOnly == true, ["KiwiSDR receiver", "Web-888 receiver"].contains(station.format),
           station.url == station.foundOn, let url = URL(string: station.url), let address = canonicalAddress(url),
           address.path == "/", address.query == nil {
            return FMReceiver(name: station.name, city: "", country: "", countryName: "", address: address,
                              kiwi: KiwiBand(minimum: Decimal(1) / 1000, maximum: 30), local: true,
                              network: station.format == "Web-888 receiver" ? "Web-888" : nil)
        }
        if station.localOnly == true, station.format == "Local FM receiver", let url = URL(string: station.url),
           let address = canonicalAddress(url) {
            return FMReceiver(name: station.name, city: "", country: "", countryName: "", address: address, local: true)
        }
        guard station.isTrack != true, Favourites.canSave(station), let url = URL(string: station.url),
              let address = canonicalAddress(url) else { return nil }
        if ["KiwiSDR receiver", "UberSDR receiver", "PhantomSDR receiver", "Web-888 receiver"].contains(station.format), ["http", "https"].contains(address.scheme ?? ""),
           address.path == "/" {
            return FMReceiver(name: station.name, city: "", country: "", countryName: "", address: address,
                              kiwi: KiwiBand(minimum: Decimal(1) / 1000, maximum: 30),
                              network: station.format == "KiwiSDR receiver" ? nil : String(station.format.dropLast(" receiver".count)))
        }
        guard station.format == mediaFormat, url.query == nil, ["http", "https"].contains(url.scheme ?? "") else { return nil }
        return FMReceiver(name: station.name, city: "", country: "", countryName: "", address: address)
    }

    private static func canonicalAddress(_ url: URL) -> URL? {
        guard var parts = URLComponents(url: url, resolvingAgainstBaseURL: false) else { return nil }
        parts.host = parts.host?.lowercased()
        if (parts.scheme == "https" && parts.port == 443) || (parts.scheme == "http" && parts.port == 80) { parts.port = nil }
        parts.percentEncodedPath = parts.percentEncodedPath.replacingOccurrences(of: "/+$", with: "", options: .regularExpression) + "/"
        return parts.url
    }

    static func preferredIndex(in rows: [FMReceiver], playing: URL?, fallback: URL?) -> Int? {
        func index(_ address: URL?) -> Int? {
            guard let address = address.flatMap(canonicalAddress) else { return nil }
            return rows.firstIndex { $0.addressIdentity == address }
        }
        return index(playing) ?? index(fallback)
    }

    var description: String {
        [name, city, country, kiwi.map { provider + ", " + $0.description } ?? provider, coverage]
            .filter { !$0.isEmpty }.joined(separator: ", ")
    }

    func matches(_ query: String) -> Bool {
        let text = [name, city, country, countryName, provider, coverage, notes ?? "", kiwi?.description ?? "", address.host ?? ""].joined(separator: " ")
        return query.split(whereSeparator: \.isWhitespace).allSatisfy {
            text.range(of: String($0), options: [.caseInsensitive, .diacriticInsensitive]) != nil
        }
    }
}

enum FMGuestAccess: String, Sendable {
    case allowed, denied, unknown

    var order: Int {
        switch self {
        case .allowed: return 0
        case .denied: return 1
        case .unknown: return 2
        }
    }
}

// The queue serializes all Process and pipe access.
final class FMReceiverSession: @unchecked Sendable {
    private let process = Process()
    private let input = Pipe()
    private let output = Pipe()
    private let queue = DispatchQueue(label: "StreamSift.FMReceiver")
    let receiver: FMReceiver

    let builtIn: Bool

    private struct AudioRequest: Encodable {
        let name: String, address: String, format: String, hls: Bool, track: Bool, local: Bool, position: Int
    }
    let media: Station?
    private let position: Int
    private let initialVolume: Int
    private let initialDevice: String

    init(_ receiver: FMReceiver, builtIn: Bool = false, volume: Int = 100, device: String = "", media: Station? = nil, position: Int = 0) {
        self.media = media
        self.position = position
        self.initialVolume = volume
        self.initialDevice = device
        self.receiver = receiver
        self.builtIn = builtIn
    }

    private static var scanner: URL? { Bundle.main.url(forAuxiliaryExecutable: "Scanner") }

    static func receivers() async -> FMReceiverDirectory? {
        await withCheckedContinuation { continuation in
            DispatchQueue.global(qos: .userInitiated).async {
                guard let scanner else { continuation.resume(returning: nil); return }
                let process = Process()
                let output = Pipe()
                process.executableURL = scanner
                process.arguments = ["--radio-receivers"]
                if let version = Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String {
                    process.environment = ProcessInfo.processInfo.environment.merging(["STREAMSIFT_RELEASE": version]) { _, new in new }
                }
                process.standardOutput = output
                process.standardError = FileHandle.nullDevice
                do {
                    try process.run()
                    let data = output.fileHandleForReading.readDataToEndOfFile()
                    process.waitUntilExit()
                    let result = process.terminationStatus == 0 ? try? JSONDecoder().decode(FMReceiverDirectory.self, from: data) : nil
                    continuation.resume(returning: result)
                } catch { continuation.resume(returning: nil) }
            }
        }
    }

    static func guestAccess(_ receiver: FMReceiver) async -> FMGuestAccess {
        await withCheckedContinuation { continuation in
            DispatchQueue.global(qos: .utility).async {
                guard let scanner, let request = try? JSONEncoder().encode(receiver) else {
                    continuation.resume(returning: .unknown)
                    return
                }
                let process = Process()
                let input = Pipe()
                let output = Pipe()
                process.executableURL = scanner
                process.arguments = ["--fm-guest-access"]
                process.standardInput = input
                process.standardOutput = output
                process.standardError = FileHandle.nullDevice
                do {
                    try process.run()
                    try input.fileHandleForWriting.write(contentsOf: request + Data([10]))
                    try input.fileHandleForWriting.close()
                    let data = output.fileHandleForReading.readDataToEndOfFile()
                    process.waitUntilExit()
                    let reply = String(decoding: data, as: UTF8.self).trimmingCharacters(in: .whitespacesAndNewlines)
                    continuation.resume(returning: FMGuestAccess(rawValue: reply) ?? .unknown)
                } catch {
                    try? input.fileHandleForWriting.close()
                    continuation.resume(returning: .unknown)
                }
            }
        }
    }

    func start() async -> URL? {
        guard let line = await request(nil), let url = URL(string: line),
              url.scheme == "http", url.host == "127.0.0.1", url.port != nil else { return nil }
        return url
    }

    func request(_ command: String?) async -> String? {
        await withCheckedContinuation { continuation in
            queue.async {
                do {
                    let bytes: Data
                    if let command {
                        guard self.process.isRunning else { continuation.resume(returning: nil); return }
                        bytes = Data(command.utf8)
                    } else {
                        guard let scanner = Self.scanner else { continuation.resume(returning: nil); return }
                        self.process.executableURL = scanner
                        self.process.arguments = [self.media != nil ? "--audio-direct" : self.builtIn ? "--fm-direct" : "--fm-relay"]
                        if self.builtIn {
                            var environment = ProcessInfo.processInfo.environment
                            environment["STREAMSIFT_RECEIVER_VOLUME"] = String(self.initialVolume)
                            environment["STREAMSIFT_RECEIVER_OUTPUT"] = self.initialDevice
                            self.process.environment = environment
                        }
                        self.process.standardInput = self.input
                        self.process.standardOutput = self.output
                        self.process.standardError = FileHandle.nullDevice
                        try self.process.run()
                        if let item = self.media {
                            bytes = try JSONEncoder().encode(AudioRequest(name: item.name, address: item.url, format: item.format,
                                hls: item.isHls == true, track: item.isTrack == true, local: item.localOnly == true, position: self.position))
                        } else { bytes = try JSONEncoder().encode(self.receiver) }
                    }
                    try self.input.fileHandleForWriting.write(contentsOf: bytes + Data([10]))
                    var reply = Data()
                    // The scanner keeps this pipe open for subsequent commands, so read available bytes until the reply's newline.
                    let limit = command?.hasPrefix("listening ") == true ? 131072 : 4096
                    while reply.count < limit {
                        let part = self.output.fileHandleForReading.availableData
                        if part.isEmpty { break }
                        reply.append(part)
                        if let end = reply.firstIndex(of: 10) {
                            guard end < limit else { break }
                            continuation.resume(returning: String(data: reply[..<end], encoding: .utf8))
                            return
                        }
                    }
                    continuation.resume(returning: nil)
                } catch { continuation.resume(returning: nil) }
            }
        }
    }

    func close() {
        queue.async {
            try? self.input.fileHandleForWriting.close()
        }
    }
}

struct FMReceiverPickerState {
    var query = ""
    var country: String?
    var access = 0
    var sort = 0
    var selection: URL?
    var provider: String?
    var band = 0
    var showOffline = false
    var hideShared = false
}

@MainActor final class FMReceiverPicker: NSObject, NSTableViewDataSource, NSTableViewDelegate, NSSearchFieldDelegate {
    var playerAvailable: () -> Bool = { false }
    var openPlayer: (() -> Void)? { didSet { panel.openPlayer = openPlayer } }
    var window: NSWindow { panel }
    private let panel = FMShortcutWindow(contentRect: NSRect(x: 0, y: 0, width: 560, height: 420),
        styleMask: [.titled], backing: .buffered, defer: false)
    private let filter = NSSearchField()
    private let list = NSTableView()
    private let play = NSButton()
    private let cancel = NSButton()
    private let random = NSButton()
    private let country = NSPopUpButton(frame: .zero, pullsDown: false)
    private let band = NSPopUpButton(frame: .zero, pullsDown: false)
    private let showOffline = NSButton(checkboxWithTitle: "Show offline receivers", target: nil, action: nil)
    private let hideShared = NSButton(checkboxWithTitle: "Hide shared tuners", target: nil, action: nil)
    private let provider = NSPopUpButton(frame: .zero, pullsDown: false)
    private let access = NSPopUpButton(frame: .zero, pullsDown: false)
    private let sort = NSPopUpButton(frame: .zero, pullsDown: false)
    private let check = NSButton()
    private let favourite = NSButton()
    private let receiverNotes = NSTextField(wrappingLabelWithString: "")
    private let website = NSButton()
    private let status = NSTextField(labelWithString: "Loading public radio receivers…")
    private var catalogue: [FMReceiver] = []
    private var rows: [FMReceiver] = []
    var playbackQueue: [Station] { rows.map(\.station) }
    private let playReceiver: (FMReceiver) -> Void
    private let tuneReceiver: (FMReceiver, NSWindow) -> Void
    private let canTune: (FMReceiver) -> Bool
    private let playing: () -> URL?
    private let guestAccess: (FMReceiver) -> FMGuestAccess
    private let checkAccess: @MainActor @Sendable (FMReceiver) async -> Bool
    private let saveFavourite: (FMReceiver) -> Void
    private let isFavourite: (FMReceiver) -> Bool
    private var countries: [(code: String, name: String)] = []
    private var shownPlaying: URL?

    init(playReceiver: @escaping (FMReceiver) -> Void, tuneReceiver: @escaping (FMReceiver, NSWindow) -> Void,
         canTune: @escaping (FMReceiver) -> Bool, playing: @escaping () -> URL?,
         guestAccess: @escaping (FMReceiver) -> FMGuestAccess,
         checkAccess: @escaping @MainActor @Sendable (FMReceiver) async -> Bool,
         isFavourite: @escaping (FMReceiver) -> Bool, saveFavourite: @escaping (FMReceiver) -> Void) {
        self.playReceiver = playReceiver
        self.tuneReceiver = tuneReceiver
        self.canTune = canTune
        self.playing = playing
        self.guestAccess = guestAccess
        self.checkAccess = checkAccess
        self.saveFavourite = saveFavourite
        self.isFavourite = isFavourite
        super.init()
        panel.enableControlHelp()
        panel.title = "Radio Receivers"
        filter.placeholderString = "Filter radio receivers"
        label("Filter radio receivers", for: filter, hint: "F3. Filter by name, location or provider. Down Arrow enters the list.")
        filter.delegate = self
        filter.sendsSearchStringImmediately = true
        panel.selectOnFocus = filter
        let name = NSTableColumn(identifier: NSUserInterfaceItemIdentifier("receiver"))
        name.title = "Radio receiver"
        name.width = 510
        list.addTableColumn(name)
        list.dataSource = self
        list.delegate = self
        list.target = self
        list.doubleAction = #selector(playSelected)
        label("Radio receivers", for: list, hint: "Return plays this receiver or tunes it if you are already listening. Command+T and Shift+Return open tuning. Option+Return opens the receiver website.")
        play.title = "Play"
        play.setAccessibilityHelp("Return. Play the selected receiver.")
        play.target = self
        play.action = #selector(playSelected)
        cancel.title = "Cancel"
        cancel.target = self
        cancel.action = #selector(dismiss)
        random.title = "Play Random"
        random.target = self
        random.action = #selector(playRandom)
        check.title = "Check Tuning Access"
        check.target = self
        check.action = #selector(probeAccess)
        favourite.title = "Add to Favourites"
        favourite.target = self
        favourite.action = #selector(saveSelectedFavourite)
        favourite.keyEquivalent = "d"
        favourite.keyEquivalentModifierMask = .command
        website.title = "Open Receiver Website"
        website.target = self
        website.action = #selector(openSelectedWebsite)
        website.setAccessibilityHelp("Option+Return. Open the selected receiver in your browser.")
        for (menu, items, name) in [
            (provider, ["All types"], "Receiver type"),
            (band, ["All bands", "Airband", "PMR446", "GMRS"], "Advertised band"),
            (country, ["All countries"], "Country"), (access, ["Any guest access", "Tuning allowed", "Tuning unavailable", "Tuning not verified"], "Guest tuning"),
            (sort, ["Name, A to Z", "Name, Z to A", "Country", "City", "Guest tuning"], "Sort order")
        ] {
            menu.addItems(withTitles: items)
            menu.target = self
            menu.action = #selector(reload)
            menu.setAccessibilityLabel(name)
        }
        let scroller = scroll(list)
        let options = NSStackView(views: [provider, country])
        showOffline.target = self
        showOffline.action = #selector(reload)
        showOffline.setAccessibilityHelp("Include receivers that have stopped reporting to the directory.")
        hideShared.target = self
        hideShared.action = #selector(reload)
        hideShared.setAccessibilityHelp("Hide FM-DX and OpenWebRX. Tuning or profile changes can affect other listeners.")
        band.setAccessibilityHelp("Filter by advertised coverage. A different profile may be active.")
        let bandOptions = NSStackView(views: [band, hideShared, showOffline])
        let tuningOptions = NSStackView(views: [access, sort])
        let buttons = NSStackView(views: [play, random, check, favourite])
        receiverNotes.isSelectable = true
        label("Receiver notes", for: receiverNotes, hint: "Read the owner’s description and antenna information.")
        provider.setAccessibilityHelp("Limit the list to one receiver network.")
        country.setAccessibilityHelp("Show receivers in the selected country.")
        access.setAccessibilityHelp("Filter by the last guest tuning check.")
        sort.setAccessibilityHelp("Order receivers by name, country, city or tuning access.")
        random.setAccessibilityHelp("Play a random receiver from the filtered list.")
        check.setAccessibilityHelp("Check which matching receivers allow guest tuning.")
        favourite.setAccessibilityHelp("Command+D. Add or remove the selected receiver.")
        cancel.setAccessibilityHelp("Escape. Leave the receiver list without stopping playback.")
        status.setAccessibilityHelp("Read loading, playback and access messages.")
        receiverNotes.preferredMaxLayoutWidth = 420
        let footer = NSStackView(views: [panel.nowPlaying, cancel])
        let stack = NSStackView(views: [filter, options, bandOptions, tuningOptions, scroller, status, buttons, website, receiverNotes, footer])
        stack.orientation = .vertical
        stack.alignment = .leading
        stack.spacing = 10
        stack.edgeInsets = NSEdgeInsets(top: 12, left: 12, bottom: 12, right: 12)
        panel.contentView = stack
        for view in [filter as NSView, scroller] {
            view.widthAnchor.constraint(equalTo: stack.widthAnchor, constant: -24).isActive = true
        }
        scroller.heightAnchor.constraint(equalToConstant: 270).isActive = true
        panel.keyOrder = { [weak self] in
            guard let self else { return [] }
            var order: [NSView] = [self.filter, self.list]
            if self.play.isEnabled { order.append(self.play) }
            if self.random.isEnabled { order.append(self.random) }
            return order + [self.provider, self.country, self.band, self.hideShared, self.showOffline, self.access, self.sort] +
                [self.check, self.favourite, self.website, self.panel.nowPlaying].filter { $0.isEnabled && !$0.isHidden } + [self.cancel]
        }
        panel.enter = { [weak self] shifted in
            guard let self else { return false }
            if shifted { self.tuneSelected() }
            else if self.panel.focusedView === self.cancel { self.dismiss() }
            else if self.panel.focusedView === self.random { self.playRandom() }
            else if self.panel.focusedView === self.check { self.probeAccess() }
            else if self.panel.focusedView === self.favourite { self.saveSelectedFavourite() }
            else if self.panel.focusedView === self.website { self.openSelectedWebsite() }
            else if self.panel.focusedView is NSPopUpButton { return false }
            else { self.playSelected() }
            return true
        }
        panel.filter = { [weak self] in
            guard let self else { return }
            self.panel.makeFirstResponder(self.filter)
            self.filter.selectText(nil)
        }
        panel.cancel = { [weak self] in self?.dismiss(); return true }
        panel.openWebsite = { [weak self] in self?.openSelectedWebsite() }
        panel.tune = { [weak self] in self?.tuneSelected() }
        update()
    }

    var state: FMReceiverPickerState {
        let countryIndex = country.indexOfSelectedItem - 1
        return FMReceiverPickerState(query: filter.stringValue,
                                     country: countries.indices.contains(countryIndex) ? countries[countryIndex].code : nil,
                                     access: access.indexOfSelectedItem, sort: sort.indexOfSelectedItem,
                                     selection: selected?.address,
                                     provider: provider.indexOfSelectedItem > 0 ? provider.titleOfSelectedItem : nil,
                                     band: band.indexOfSelectedItem, showOffline: showOffline.state == .on, hideShared: hideShared.state == .on)
    }

    func present(on parent: NSWindow, restoring: FMReceiverPickerState, pending: @escaping () -> URL?,
                 discovered: [FMReceiver] = [],
                 closed: @escaping () -> Void) {
        filter.stringValue = restoring.query
        access.selectItem(at: restoring.access)
        sort.selectItem(at: restoring.sort)
        band.selectItem(at: restoring.band)
        showOffline.state = restoring.showOffline ? .on : .off
        hideShared.state = restoring.hideShared ? .on : .off
        panel.initialFirstResponder = filter
        parent.beginSheet(panel) { [self] _ in
            accessProbe?.cancel()
            panel.orderOut(nil)
            closed()
        }
        panel.makeFirstResponder(filter)
        Task {
            let result = await FMReceiverSession.receivers()
            guard panel.sheetParent != nil else { return }
            if result != nil || !discovered.isEmpty {
                var seen = Set<URL>()
                catalogue = ((result?.rows ?? []) + discovered).filter { seen.insert($0.addressIdentity).inserted }
                provider.addItems(withTitles: Set(catalogue.map(\.provider)).sorted())
                if let type = restoring.provider { provider.selectItem(withTitle: type) }
                countries = Dictionary(grouping: catalogue, by: \.country).map { code, group in
                    let name = group.first?.countryName ?? ""
                    return (code, !name.isEmpty ? name : code.isEmpty ? "Country not listed" : code)
                }.sorted { $0.1.localizedStandardCompare($1.1) == .orderedAscending }
                country.addItems(withTitles: countries.map(\.name))
                if let index = countries.firstIndex(where: { $0.code == restoring.country }) {
                    country.selectItem(at: index + 1)
                }
                rebuildRows(preferring: playing() ?? pending(), fallback: restoring.selection,
                            restoreFocus: filter.stringValue == restoring.query)
                if let result { status.stringValue = result.status }
            }
            else { status.stringValue = "Could not load public radio receivers." }
        }
    }

    func setStatus(_ message: String) { status.stringValue = message }

    func update() {
        panel.nowPlaying.isHidden = !playerAvailable()
        let current = playing()
        if shownPlaying != current {
            let previous = shownPlaying
            shownPlaying = current
            let changed = rows.indices.filter { rows[$0].addressIdentity == previous || rows[$0].addressIdentity == current }
            if !changed.isEmpty {
                list.reloadData(forRowIndexes: IndexSet(changed), columnIndexes: IndexSet(integer: 0))
            }
            if let current, let row = rows.firstIndex(where: { $0.addressIdentity == current }), list.selectedRow != row {
                selectReceiver(row)
            }
        }
        play.isEnabled = selected != nil
        favourite.isEnabled = selected != nil
        let title = selected.map(isFavourite) == true ? "Remove from Favourites" : "Add to Favourites"
        if favourite.title != title { favourite.title = title }
        website.isEnabled = selected != nil
        receiverNotes.isHidden = selected?.notes == nil
        receiverNotes.stringValue = selected?.notes ?? ""
        let tuning = selected.map(canTune) == true
        play.title = tuning ? "Tune" : "Play"
        play.setAccessibilityHelp(tuning ? "Return. Open tuning for the playing receiver." : "Return. Play the selected receiver.")
        random.isEnabled = rows.contains { $0.addressIdentity != current }
        check.isEnabled = !catalogue.isEmpty && accessProbe == nil
    }

    private var selected: FMReceiver? { rows.indices.contains(list.selectedRow) ? rows[list.selectedRow] : nil }

    private var accessProbe: Task<Void, Never>?

    private var locationMatches: [FMReceiver] {
        let code = country.indexOfSelectedItem > 0 ? countries[country.indexOfSelectedItem - 1].code : nil
        let type = provider.indexOfSelectedItem > 0 ? provider.titleOfSelectedItem : nil
        let requested = band.indexOfSelectedItem > 0 ? band.titleOfSelectedItem : nil
        return catalogue.filter { (code == nil || $0.country == code) &&
            (showOffline.state == .on || $0.offline != true) &&
            (hideShared.state != .on || $0.kiwi != nil) &&
            (requested == nil || $0.coverage.contains(requested ?? "")) &&
            (type == nil || $0.provider == type) && $0.matches(filter.stringValue) }
    }

    @objc private func reload() { rebuildRows(preferring: selected?.address) }

    private func rebuildRows(preferring previous: URL?, fallback: URL? = nil, restoreFocus: Bool = false) {
        let requested: [FMGuestAccess?] = [nil, .allowed, .denied, .unknown]
        let choice = requested[max(0, access.indexOfSelectedItem)]
        rows = locationMatches.filter { choice == nil || guestAccess($0) == choice }
        rows.sort { first, second in
            switch sort.indexOfSelectedItem {
            case 1: return first.name.localizedStandardCompare(second.name) == .orderedDescending
            case 2:
                let compare = first.countryName.localizedStandardCompare(second.countryName)
                if compare != .orderedSame { return compare == .orderedAscending }
            case 3:
                let compare = first.city.localizedStandardCompare(second.city)
                if compare != .orderedSame { return compare == .orderedAscending }
            case 4:
                let a = guestAccess(first).order, b = guestAccess(second).order
                if a != b { return a < b }
            default: break
            }
            return first.name.localizedStandardCompare(second.name) == .orderedAscending
        }
        list.reloadData()
        let restored = FMReceiver.preferredIndex(in: rows, playing: previous, fallback: fallback)
        if let index = restored ?? rows.indices.first {
            list.selectRowIndexes(IndexSet(integer: index), byExtendingSelection: false)
            list.scrollRowToVisible(index)
            if restoreFocus && restored != nil && (panel.focusedView === filter || panel.focusedView == nil) {
                panel.makeFirstResponder(list)
            }
        }
        status.stringValue = rows.isEmpty ? "No matching receivers." : "\(rows.count) radio receivers."
        update()
    }

    private func selectReceiver(_ row: Int) {
        list.selectRowIndexes(IndexSet(integer: row), byExtendingSelection: false)
        list.scrollRowToVisible(row)
        if panel.isKeyWindow { panel.makeFirstResponder(list) }
    }

    @objc private func playRandom() {
        let current = playing()
        guard let row = rows.indices.filter({ rows[$0].addressIdentity != current }).randomElement() else { return }
        selectReceiver(row)
        playReceiver(rows[row])
    }

    @objc private func probeAccess() {
        guard accessProbe == nil else { return }
        let targets = Array(locationMatches.filter { guestAccess($0) == .unknown }.prefix(36))
        status.stringValue = "Checking tuning access…"
        accessProbe = Task { [weak self] in
            guard let self else { return }
            let check = checkAccess
            var count = 0
            for start in stride(from: 0, to: targets.count, by: 4) {
                if Task.isCancelled { break }
                count += await withTaskGroup(of: Bool.self) { group in
                    for receiver in targets[start..<min(start + 4, targets.count)] {
                        group.addTask { @MainActor in await check(receiver) }
                    }
                    var read = 0
                    for await checked in group where checked { read += 1 }
                    return read
                }
            }
            accessProbe = nil
            guard panel.sheetParent != nil else { return }
            reload()
            status.stringValue = count > 0 ? "Checked \(count) receivers." : "Tuning access is already checked."
        }
        update()
    }

    func controlTextDidChange(_ note: Notification) { reload() }

    func control(_ control: NSControl, textView: NSTextView, doCommandBy selector: Selector) -> Bool {
        if selector == #selector(NSResponder.moveDown(_:)), !rows.isEmpty {
            panel.makeFirstResponder(list)
            return true
        }
        return false
    }

    func numberOfRows(in tableView: NSTableView) -> Int { rows.count }

    func tableView(_ tableView: NSTableView, viewFor column: NSTableColumn?, row: Int) -> NSView? {
        NSTextField(labelWithString: (rows[row].addressIdentity == shownPlaying ? "Playing " : "") + rows[row].description)
    }

    func tableViewSelectionDidChange(_ notification: Notification) { update() }

    @objc private func playSelected() {
        guard let selected else { return }
        if canTune(selected) { tuneReceiver(selected, panel) }
        else { playReceiver(selected) }
    }
    @objc private func saveSelectedFavourite() {
        guard let selected else { return }
        saveFavourite(selected)
        update()
    }
    @objc private func openSelectedWebsite() {
        guard let selected else { return }
        status.stringValue = NSWorkspace.shared.open(selected.address)
            ? "Opened receiver website in browser." : "Could not open the receiver website."
    }
    @objc private func tuneSelected() {
        if let selected, canTune(selected) { tuneReceiver(selected, panel) }
    }
    @objc private func dismiss() { panel.sheetParent?.endSheet(panel) }
}

@MainActor private final class FMShortcutWindow: KeyboardWindow {
    var openPlayer: (() -> Void)? { didSet { nowPlaying.isHidden = openPlayer == nil } }
    lazy var nowPlaying: NSButton = {
        let button = NSButton(title: "Now Playing", target: self, action: #selector(showPlayer))
        button.isHidden = true
        button.setAccessibilityHelp("Command+P. Open playback and recording controls.")
        return button
    }()
    @objc private func showPlayer() { openPlayer?() }
    var enter: ((Bool) -> Bool)?
    var openWebsite: (() -> Void)?
    var tune: (() -> Void)?
    var spin: ((Int) -> Bool)?
    var filter: (() -> Void)?
    weak var selectOnFocus: NSSearchField?

    @discardableResult override func makeFirstResponder(_ responder: NSResponder?) -> Bool {
        let focused = super.makeFirstResponder(responder)
        if focused, let field = selectOnFocus, responder === field {
            field.currentEditor()?.selectAll(nil)
        }
        return focused
    }

    override func sendEvent(_ event: NSEvent) {
        if event.type == .keyDown {
            let flags = event.modifierFlags.intersection([.shift, .control, .option, .command])
            switch Int(event.keyCode) {
            case kVK_ANSI_P:
                if flags == .command, !nowPlaying.isHidden { showPlayer(); return }
            case kVK_Return, kVK_ANSI_KeypadEnter:
                if flags == [], focusedView === nowPlaying { showPlayer(); return }
                if flags == .option, let openWebsite { openWebsite(); return }
                if flags == [] || flags == .shift, enter?(flags == .shift) == true { return }
            case kVK_UpArrow, kVK_DownArrow:
                if flags == [], spin?(Int(event.keyCode) == kVK_UpArrow ? 1 : -1) == true { return }
            case kVK_PageUp, kVK_PageDown:
                let pageSteps = 10
                if flags == [], spin?(Int(event.keyCode) == kVK_PageUp ? pageSteps : -pageSteps) == true { return }
            case kVK_F3:
                if flags == [], let filter { filter(); return }
            case kVK_ANSI_T:
                if flags == .command, let tune { tune(); return }
            default: break
            }
        }
        super.sendEvent(event)
    }
}

@MainActor final class FMTuningSheet: NSObject, NSTextFieldDelegate {
    var openPlayer: (() -> Void)? { didSet { panel.openPlayer = openPlayer } }
    func bringForward() { (panel.attachedSheet ?? panel).makeKeyAndOrderFront(nil) }
    private let panel = FMShortcutWindow(contentRect: NSRect(x: 0, y: 0, width: 420, height: 290),
        styleMask: [.titled], backing: .buffered, defer: false)
    private let step = NSPopUpButton()
    private let field = NSTextField()
    private let mono = NSButton(checkboxWithTitle: "Force mono", target: nil, action: nil)
    private let tune = NSButton()
    private let close = NSButton()
    private let directory = NSButton()
    private let listening = NSButton()
    private let feedback = readOnlyText("Tuner status", hint: "Read the frequency, station name and tuning messages.")
    private let audioStatus = readOnlyText("Audio mode status", hint: "Read the confirmed audio mode.")
    private lazy var audioStatusView = scroll(audioStatus)
    private let session: FMReceiverSession
    private let steps: [Decimal]
    private var automaticStepKHz: Decimal = 1
    private let mode = NSPopUpButton()
    private var kiwiBand: KiwiBand?
    private let saveStep: (Int) -> Void
    private var frequency = Decimal(0)
    private var pending: (frequency: Decimal, announce: Bool, modeOnly: Bool)?
    private var tuning = false
    private var changingMode = false
    private var forcedMono: Bool?
    private var modeRevision = 0
    private var ready = false
    private var tuneRevision = 0
    private var renderedFrequency = ""
    private var stationName = ""
    private var frequencyMonitor: Task<Void, Never>?

    init(session: FMReceiverSession, stepIndex: Int, saveStep: @escaping (Int) -> Void) {
        self.session = session
        self.kiwiBand = session.receiver.kiwi
        steps = session.receiver.hasSessionTuning ? [0, 1, 5, 9, 10, Decimal(125) / 10, 100] : [10, 25, 50, 100, 200]
        self.saveStep = saveStep
        super.init()
        panel.enableControlHelp()
        tune.setAccessibilityHelp("Return. Send the entered frequency and keep tuning.")
        close.setAccessibilityHelp("Escape. Close tuning and keep listening.")
        directory.setAccessibilityHelp("Browse schedules and tune by frequency and mode.")
        listening.setAccessibilityHelp(session.receiver.hasSessionTuning
            ? "Adjust reception and read the signal level."
            : "Read the latest signal strength.")
        panel.title = "Tune " + session.receiver.name
        step.addItems(withTitles: steps.map { $0 == 0 ? "Automatic" : "\($0) kHz" })
        step.selectItem(at: stepIndex)
        step.target = self
        step.action = #selector(stepChanged)
        label("Frequency step", for: step, hint: "Choose how far an arrow key changes the frequency.")
        field.delegate = self
        label("Frequency in megahertz", for: field, hint: "Up or Down tunes one step. Page Up or Page Down tunes ten steps. Type MHz and press Return. Shift+Tab moves to the step.")
        field.widthAnchor.constraint(greaterThanOrEqualToConstant: 150).isActive = true
        tune.title = "Tune"
        tune.target = self
        tune.action = #selector(apply)
        close.title = "Close"
        close.target = self
        close.action = #selector(dismiss)
        mono.target = self
        mono.action = #selector(changeAudioMode)
        mono.isHidden = true
        label("Force mono", for: mono, hint: "Switches this shared receiver between forced mono and automatic stereo.")
        feedback.string = "Reading current frequency…"
        let feedbackView = scroll(feedback)
        audioStatusView.isHidden = true
        for (view, height) in [(feedbackView, CGFloat(53)), (audioStatusView, CGFloat(37))] {
            view.borderType = .noBorder
            view.widthAnchor.constraint(equalToConstant: 390).isActive = true
            view.heightAnchor.constraint(equalToConstant: height).isActive = true
        }
        let notice = NSTextField(wrappingLabelWithString: session.receiver.hasSessionTuning
            ? "Tuning applies to your listening session."
            : "Frequency and audio mode changes affect everyone listening to this receiver.")
        mode.addItems(withTitles: ["AM", "LSB", "USB", "CW"])
        mode.isHidden = !session.receiver.hasSessionTuning
        mode.target = self
        mode.action = #selector(modeChanged)
        label("Demodulation mode", for: mode, hint: "Choose one of the modes supported by this receiver.")
        let row = NSStackView(views: [NSTextField(labelWithString: "Frequency (MHz)"), field])
        listening.title = session.receiver.hasSessionTuning ? "Listening Options" : "Read Signal Level"
        listening.target = self
        listening.action = #selector(openListeningOptions)
        listening.isEnabled = false
        directory.title = "Frequency Directory"
        directory.isHidden = !session.receiver.hasSessionTuning
        directory.target = self
        directory.action = #selector(openDirectory)
        let options = NSStackView(views: [directory])
        let buttons = NSStackView(views: [tune])
        if session.receiver.hasSessionTuning { options.addArrangedSubview(listening) }
        else { buttons.addArrangedSubview(listening); options.isHidden = true }
        buttons.addArrangedSubview(panel.nowPlaying)
        buttons.addArrangedSubview(close)
        let stack = NSStackView(views: [step, row, mode, mono, options, notice, buttons, audioStatusView, feedbackView])
        stack.orientation = .vertical
        stack.alignment = .leading
        stack.spacing = 9
        stack.edgeInsets = NSEdgeInsets(top: 12, left: 12, bottom: 12, right: 12)
        panel.contentView = stack
        notice.widthAnchor.constraint(lessThanOrEqualToConstant: 390).isActive = true
        panel.keyOrder = { [weak self] in
            guard let self else { return [] }
            var order: [NSView] = self.ready ? [self.step, self.field] : []
            if self.ready && !self.mode.isHidden { order.append(self.mode) }
            if !self.mono.isHidden && self.mono.isEnabled { order.append(self.mono) }
            if self.ready {
                if self.directory.isHidden { order += [self.tune, self.listening] }
                else { order += [self.directory, self.listening, self.tune] }
            }
            if !self.panel.nowPlaying.isHidden { order.append(self.panel.nowPlaying) }
            order.append(self.close)
            if !self.audioStatusView.isHidden { order.append(self.audioStatus) }
            order.append(self.feedback)
            return order
        }
        panel.spin = { [weak self] direction in
            guard let self, self.ready, self.panel.focusedView === self.field else { return false }
            let selected = self.steps[self.step.indexOfSelectedItem]
            let offset = Decimal(direction) * (selected == 0 ? self.automaticStepKHz : selected) / 1000
            let target = min(self.kiwiBand?.maximum ?? 108, max(self.kiwiBand?.minimum ?? 64, self.frequency + offset))
            if target != self.frequency {
                self.frequency = target
                self.showFrequency()
                self.field.selectText(nil)
                self.send(announce: false)
            }
            return true
        }
        panel.enter = { [weak self] shifted in
            guard let self, !shifted else { return false }
            if self.panel.focusedView === self.feedback || self.panel.focusedView === self.audioStatus ||
                self.panel.focusedView === self.mode { return false }
            if self.panel.focusedView === self.close { self.dismiss() }
            else if self.panel.focusedView === self.directory { self.openDirectory() }
            else if self.panel.focusedView === self.listening { self.openListeningOptions() }
            else if self.panel.focusedView === self.mono { self.changeAudioMode() }
            else { self.apply() }
            return true
        }
        panel.cancel = { [weak self] in self?.dismiss(); return true }
        field.isEnabled = false
        tune.isEnabled = false
        step.isEnabled = false
    }

    func present(on parent: NSWindow, closed: @escaping () -> Void) {
        parent.beginSheet(panel) { [self] _ in
            frequencyMonitor?.cancel()
            frequencyMonitor = nil
            panel.orderOut(nil)
            closed()
        }
        readCurrent()
    }

    private func readCurrent(refreshing directory: FrequencySheet? = nil) {
        Task {
            let reply = await session.request("current")
            guard panel.sheetParent != nil else { return }
            let state: (frequency: Decimal, station: String, hasMode: Bool, mono: Bool?)?
            if let reply, reply.hasPrefix("kiwi ") {
                let fields = reply.dropFirst(5).split(separator: "\t")
                let locale = Locale(identifier: "en_US_POSIX")
                if fields.count == 5, let current = Decimal(string: String(fields[0]), locale: locale),
                   let minimum = Decimal(string: String(fields[1]), locale: locale),
                   let maximum = Decimal(string: String(fields[2]), locale: locale) {
                    kiwiBand = KiwiBand(minimum: minimum, maximum: maximum)
                    let modes = fields[4].split(separator: ",").map(String.init)
                    if !modes.isEmpty {
                        mode.removeAllItems()
                        mode.addItems(withTitles: modes)
                    }
                    mode.selectItem(withTitle: String(fields[3]))
                    state = (current, "", false, nil)
                } else { state = nil }
            } else { state = Self.readState(reply) }
            guard let state else {
                feedback.string = reply?.hasPrefix("error ") == true ? String(reply!.dropFirst(6)) : "Could not read the current frequency."
                return
            }
            frequency = state.frequency
            if kiwiBand != nil { await readAutomaticStep() }
            guard panel.sheetParent != nil else { return }
            stationName = state.station
            if state.hasMode {
                mono.isHidden = false
                audioStatusView.isHidden = false
                updateAudioMode(state.mono)
            }
            ready = true
            listening.isEnabled = true
            field.isEnabled = true
            tune.isEnabled = true
            step.isEnabled = true
            showFrequency()
            showFeedback("Frequency: \(renderedFrequency) MHz.", announce: false)
            if let directory, let kiwiBand {
                directory.updateBand(kiwiBand, mode.itemTitles, frequency, mode.titleOfSelectedItem ?? "")
                return
            }
            panel.makeFirstResponder(field)
            field.selectText(nil)
            if kiwiBand == nil { followFrequency() }
        }
    }

    func controlTextDidBeginEditing(_ note: Notification) { field.currentEditor()?.selectAll(nil) }

    @objc private func stepChanged() { saveStep(step.indexOfSelectedItem) }

    private func readAutomaticStep() async {
        guard let reply = await session.request("step"), reply.hasPrefix("step "),
              let spacing = Decimal(string: String(reply.dropFirst(5)), locale: Locale(identifier: "en_US_POSIX")),
              spacing > 0 else { return }
        automaticStepKHz = spacing
    }

    @objc private func modeChanged() { applyEntry(modeChanged: true) }

    @objc private func openListeningOptions() {
        guard ready, panel.sheetParent != nil, panel.attachedSheet == nil else { return }
        if session.receiver.hasSessionTuning {
            let options = FMListeningSheet(session: session)
            options.onProfileChange = { [weak self] in self?.readCurrent() }
            options.present(on: panel)
            return
        }
        Task {
            let reading = await session.request("signal")
            if panel.sheetParent != nil {
                showFeedback(reading?.hasPrefix("Signal level") == true ? reading! : "Signal level unavailable.",
                    announce: true)
            }
        }
    }

    @objc private func apply() { applyEntry(modeChanged: false) }

    private func applyEntry(modeChanged: Bool) {
        guard ready else { return }
        let entered = field.stringValue.trimmingCharacters(in: .whitespacesAndNewlines).replacingOccurrences(of: ",", with: ".")
        let pattern = kiwiBand == nil ? "^[0-9]{2,3}(\\.[0-9]{1,3})?$" : "^[0-9]{1,4}(\\.[0-9]{1,6})?$"
        guard entered.range(of: pattern, options: .regularExpression) != nil,
              let value = Decimal(string: entered, locale: Locale(identifier: "en_US_POSIX")),
              value >= (kiwiBand?.minimum ?? 64), value <= (kiwiBand?.maximum ?? 108) else {
            showFeedback(kiwiBand.map { "Enter a frequency from " + $0.description + "." } ??
                         "Enter an FM frequency from 64 to 108 megahertz.", announce: true)
            return
        }
        let modeOnly = modeChanged && value == frequency
        frequency = value
        field.currentEditor()?.selectAll(nil)
        send(announce: !modeOnly, modeOnly: modeOnly)
    }

    private func showFrequency() {
        renderedFrequency = NSDecimalNumber(decimal: frequency).stringValue
        field.stringValue = renderedFrequency
        field.currentEditor()?.string = renderedFrequency
        field.currentEditor()?.selectAll(nil)
    }

    private static func readState(_ reply: String?) -> (frequency: Decimal, station: String, hasMode: Bool, mono: Bool?)? {
        guard let reply, reply.hasPrefix("frequency ") else { return nil }
        let fields = reply.dropFirst(10).split(separator: "\t", maxSplits: 2, omittingEmptySubsequences: false)
        guard let first = fields.first,
              let frequency = Decimal(string: String(first), locale: Locale(identifier: "en_US_POSIX")) else { return nil }
        let mode = fields.count == 3 ? fields[2] : ""
        return (frequency, fields.count >= 2 ? String(fields[1]) : "", !mode.isEmpty,
                mode == "1" ? true : mode == "0" ? false : nil)
    }

    private func updateAudioMode(_ reported: Bool?) {
        if forcedMono != reported || audioStatus.string.isEmpty {
            audioStatus.string = reported.map { $0 ? "Forced mono." : "Automatic stereo." } ??
                "The receiver has not reported its audio mode."
        }
        forcedMono = reported
        mono.allowsMixedState = reported == nil
        mono.state = reported.map { $0 ? .on : .off } ?? .mixed
        mono.isEnabled = reported != nil
    }

    @objc private func changeAudioMode() {
        guard let active = forcedMono else { return }
        updateAudioMode(active)
        guard !changingMode, panel.sheetParent != nil else { return }
        changingMode = true
        modeRevision += 1
        let target = !active
        let command = target ? "mono 1" : "mono 0"
        audioStatus.string = target ? "Requesting forced mono…" : "Requesting automatic stereo…"
        Task {
            defer { changingMode = false }
            let reply = await session.request(command)
            guard panel.sheetParent != nil else { return }
            let message: String
            if reply == command {
                updateAudioMode(target)
                message = target ? "Forced mono." : "Automatic stereo."
            } else {
                message = reply?.hasPrefix("error ") == true ? String(reply!.dropFirst(6)) :
                    "The receiver did not confirm the audio mode."
            }
            audioStatus.string = message
            announce(message, from: audioStatus)
        }
    }

    private func followFrequency() {
        frequencyMonitor = Task { [weak self] in
            while !Task.isCancelled {
                do { try await Task.sleep(nanoseconds: 1_000_000_000) }
                catch { return }
                guard let self, panel.sheetParent != nil, !Task.isCancelled else { return }
                if tuning || changingMode { continue }
                let revision = tuneRevision
                let audioRevision = modeRevision
                let reply = await session.request("frequency")
                guard !Task.isCancelled, panel.sheetParent != nil else { return }
                guard let state = Self.readState(reply) else { continue }
                if !mono.isHidden, !changingMode, audioRevision == modeRevision { updateAudioMode(state.mono) }
                guard !tuning, revision == tuneRevision else { continue }
                let reported = state.frequency
                let station = state.station
                let frequencyChanged = reported != frequency
                if !frequencyChanged && station == stationName { continue }
                let draft = field.currentEditor()?.string
                frequency = reported
                stationName = station
                if frequencyChanged && (draft == nil || draft == renderedFrequency) { showFrequency() }
                let number = NSDecimalNumber(decimal: reported).stringValue
                showFeedback("Frequency: \(number) MHz.",
                             announce: frequencyChanged && panel.isKeyWindow, spoken: number)
            }
        }
    }

    @objc private func openDirectory() {
        guard ready, let kiwiBand else { return }
        let sheet = FrequencySheet()
        sheet.profileChanged = { [weak self, weak sheet] in self?.readCurrent(refreshing: sheet) }
        sheet.present(panel, band: kiwiBand, supported: mode.itemTitles, receiver: session.receiver, session: session,
                                 dial: frequency, mode: mode.titleOfSelectedItem ?? "") { [weak self] row in
            guard let self else { return }
            frequency = Decimal(row.dial) / 1000000
            mode.selectItem(withTitle: row.mode)
            showFrequency()
            send(announce: false)
        }
    }

    private func send(announce: Bool, modeOnly: Bool = false) {
        tuneRevision += 1
        renderedFrequency = field.currentEditor()?.string ?? field.stringValue
        pending = (frequency, announce, modeOnly)
        guard !tuning else { return }
        tuning = true
        Task {
            defer { tuning = false }
            while let (target, spoken, modeOnly) = pending, panel.sheetParent != nil {
                pending = nil
                let text = NSDecimalNumber(decimal: target).stringValue
                let selectedMode = mode.titleOfSelectedItem ?? "AM"
                let reply = await session.request("tune " + text + (kiwiBand == nil ? "" : " " + selectedMode))
                guard panel.sheetParent != nil, pending == nil else { continue }
                if reply?.hasPrefix("sent ") == true {
                    if kiwiBand != nil { await readAutomaticStep() }
                    guard panel.sheetParent != nil, pending == nil else { continue }
                    let message = modeOnly ? "Mode set to \(selectedMode)." : "Tuning sent for \(text) MHz, \(selectedMode)."
                    showFeedback(message, announce: spoken)
                } else if reply?.hasPrefix("frequency ") == true {
                    showFeedback("Tuned to \(text) MHz.", announce: spoken)
                } else {
                    showFeedback(reply?.hasPrefix("error ") == true ? String(reply!.dropFirst(6)) :
                        "The receiver did not confirm tuning.", announce: true)
                }
            }
        }
    }

    private func showFeedback(_ message: String, announce: Bool, spoken: String? = nil) {
        let message = kiwiBand == nil ? message : message + ListeningSlot.identify(NSDecimalNumber(decimal: frequency * 1000000).intValue)
        feedback.string = stationName.isEmpty ? message : "\(message) Station: \(stationName)."
        if announce { self.announce(spoken ?? message, from: feedback) }
    }

    private func announce(_ message: String, from control: NSView) {
        NSAccessibility.post(element: control, notification: .announcementRequested, userInfo: [
            .announcement: message, .priority: NSAccessibilityPriorityLevel.medium.rawValue
        ])
    }

    @objc func dismiss() {
        if let child = panel.attachedSheet { panel.endSheet(child) }
        panel.sheetParent?.endSheet(panel)
    }
}

extension FMTuningSheet {
    static func checkKeyboardNavigation(receiver: FMReceiver) throws {
        let sample = Data(#"{"name":"Test","city":"","country":"","countryName":"","address":"https://example.org/","local":false,"openWebRx":true,"advertisedBands":"Airband, PMR446"}"#.utf8)
        let listed = try JSONDecoder().decode(FMReceiver.self, from: sample)
        guard listed.matches("PMR446"), listed.description.contains("Airband") else {
            throw UpdateFailure.invalid("Advertised receiver bands missing")
        }
        let web = FMTuningSheet(session: FMReceiverSession(listed), stepIndex: 0, saveStep: { _ in })
        web.ready = true
        guard let order = web.panel.keyOrder?(), let index = order.firstIndex(of: web.directory),
              order.dropFirst(index + 1).first === web.listening, web.directory.superview === web.listening.superview
            else { throw UpdateFailure.invalid("Keep Frequency Directory and Listening Options together") }
        try FMListeningSheet.checkControls(receiver: receiver)
        let sheet = FMTuningSheet(session: FMReceiverSession(receiver), stepIndex: 0, saveStep: { _ in })
        sheet.ready = true
        for control in [sheet.step, sheet.field, sheet.tune] as [NSControl] { control.isEnabled = true }
        sheet.mono.isHidden = false
        sheet.audioStatusView.isHidden = false
        sheet.updateAudioMode(true)
        sheet.stationName = "Test station"
        let frequency = "Frequency: 91.5 MHz."
        sheet.showFeedback(frequency, announce: false)

        let originalSpin = sheet.panel.spin
        var jumps: [Int] = []
        sheet.panel.spin = { jumps.append($0); return true }
        for code in [kVK_PageUp, kVK_PageDown, kVK_UpArrow, kVK_DownArrow] {
            let event = NSEvent.keyEvent(with: .keyDown, location: .zero, modifierFlags: .function,
                timestamp: 0, windowNumber: sheet.panel.windowNumber, context: nil, characters: "",
                charactersIgnoringModifiers: "", isARepeat: false, keyCode: UInt16(code))!
            sheet.panel.sendEvent(event)
        }
        sheet.panel.spin = originalSpin
        guard jumps == [10, -10, 1, -1] else { throw UpdateFailure.invalid("Page and arrow tuning steps") }
        func pressTab(reverse: Bool = false) {
            let event = NSEvent.keyEvent(with: .keyDown, location: .zero, modifierFlags: reverse ? .shift : [],
                timestamp: 0, windowNumber: sheet.panel.windowNumber, context: nil, characters: "\t",
                charactersIgnoringModifiers: "\t", isARepeat: false, keyCode: UInt16(kVK_Tab))!
            sheet.panel.sendEvent(event)
        }
        guard sheet.panel.makeFirstResponder(sheet.close) else { throw UpdateFailure.invalid("Cannot focus Close in Tune") }
        for (control, label, message) in [
            (sheet.audioStatus, "Audio mode status", "Forced mono."),
            (sheet.feedback, "Tuner status", frequency + " Station: Test station.")
        ] {
            pressTab()
            guard sheet.panel.focusedView === control else { throw UpdateFailure.invalid("Tab did not reach \(label)") }
            guard control.accessibilityLabel() == label, control.accessibilityValue() == message else {
                throw UpdateFailure.invalid("\(label) did not expose its label and text to VoiceOver")
            }
        }
        pressTab()
        guard sheet.panel.focusedView === sheet.step else { throw UpdateFailure.invalid("Tab did not wrap to Frequency step") }
        for (control, label) in [(sheet.feedback as NSView, "Tuner status"), (sheet.audioStatus, "Audio mode status"), (sheet.close, "Close")] {
            pressTab(reverse: true)
            guard sheet.panel.focusedView === control else { throw UpdateFailure.invalid("Shift+Tab did not reach \(label)") }
        }
    }
}

@MainActor private final class FMListeningSheet: NSObject, NSTextFieldDelegate {
    private struct State: Decodable {
        struct Profile: Decodable { let id: String; let name: String }
        let profiles: [Profile]?
        let activeProfile: String?
        struct Decoder: Decodable { let key: String; let name: String }
        let signalDbm: Int?
        struct Passband: Decodable {
            let lowHz: Int
            let highHz: Int
        }

        let narrowBandwidth: Bool
        let passband: Passband?
        let cutoffLimitHz: Int?
        let bandwidthPresets: [String]?
        let presetPassbands: [Passband]?
        let squelchDbm: Int?
        let decoder: String?
        let toneHz: Int?
        let decoders: [Decoder]
        let revision: Int
        let transcript: String?
        let error: String?
    }

    private let panel = FMShortcutWindow(contentRect: NSRect(x: 0, y: 0, width: 500, height: 415),
        styleMask: [.titled], backing: .buffered, defer: false)
    private let session: FMReceiverSession
    private let narrow = NSButton(checkboxWithTitle: "Narrow bandwidth", target: nil, action: nil)
    private let signal = NSButton(title: "Read Signal Level", target: nil, action: nil)
    private let close = NSButton(title: "Close", target: nil, action: nil)
    private let squelch = NSSlider(value: -150, minValue: -150, maxValue: 0, target: nil, action: nil)
    private let decoder = NSPopUpButton()
    private let tone = NSSlider(value: 1000, minValue: 400, maxValue: 2300, target: nil, action: nil)
    private let apply = NSButton(title: "Apply Squelch and Decoder", target: nil, action: nil)
    private let pause = NSButton(checkboxWithTitle: "Pause decoded text updates", target: nil, action: nil)
    private let latest = NSButton(title: "Read Latest", target: nil, action: nil)
    private let copy = NSButton(title: "Copy Decoded Text", target: nil, action: nil)
    private let transcript = readOnlyText("Decoded text", hint: "Review the receiver’s decoded text.")
    private let status = readOnlyText("Listening status", hint: "Read the latest signal level and messages.")
    private let squelchCaption = NSTextField(labelWithString: "Squelch threshold (dBm)")
    private let toneCaption = NSTextField(labelWithString: "Decoder tone (Hz)")
    private let webControls = NSStackView()
    private let kiwiControls = NSStackView()
    private let bandwidthPreset = NSPopUpButton()
    private let lowerCutoff = NSTextField()
    private let upperCutoff = NSTextField()
    private let applyBandwidth = NSButton(title: "Apply Bandwidth", target: nil, action: nil)
    private var presetPassbands: [State.Passband] = []
    private var cutoffLimitHz = 0
    private let decoderControls = NSStackView()
    private var profiles: [State.Profile] = []
    private let profile = NSPopUpButton(frame: .zero, pullsDown: false)
    private let changeBand = NSButton(title: "Change Band…", target: nil, action: nil)
    var onProfileChange: (() -> Void)?
    private var decoders: [State.Decoder] = []
    private var appliedBandwidth = false
    private var sendingBandwidth = false
    private var revision = -1
    private var monitor: Task<Void, Never>?

    init(session: FMReceiverSession) {
        self.session = session
        super.init()
        panel.enableControlHelp()
        signal.setAccessibilityHelp("Read the latest signal strength.")
        close.setAccessibilityHelp("Escape. Return to the tuner.")
        applyBandwidth.setAccessibilityHelp("Apply both cutoff values to this audio mode.")
        apply.setAccessibilityHelp("Send the squelch and any selected decoder settings.")
        pause.setAccessibilityHelp("Freeze the text for review while audio continues.")
        latest.setAccessibilityHelp("Announce the latest decoded message.")
        copy.setAccessibilityHelp("Copy the decoded text to the clipboard.")
        panel.title = "Listening Options"
        signal.target = self
        signal.action = #selector(readSignal)
        narrow.target = self
        narrow.action = #selector(changeBandwidth)
        narrow.isEnabled = false
        label("Narrow bandwidth", for: narrow,
            hint: "Changes bandwidth immediately. OpenWebRX keeps the full filter while decoding.")
        close.target = self
        close.action = #selector(dismiss)
        close.keyEquivalent = "\u{1b}"
        apply.target = self
        apply.action = #selector(applyOptions)
        decoder.target = self
        decoder.action = #selector(updateTone)
        label("Squelch threshold", for: squelch, hint: "Minus 150 dBm keeps the squelch open.")
        label("Decoder", for: decoder, hint: "Choose a decoder the receiver offers for this audio mode.")
        label("Decoder tone", for: tone, hint: "Sets the audio frequency followed by the decoder.")
        latest.target = self
        latest.action = #selector(readLatest)
        copy.target = self
        copy.action = #selector(copyText)

        let transcriptView = scroll(transcript)
        transcriptView.heightAnchor.constraint(equalToConstant: 95).isActive = true
        transcriptView.widthAnchor.constraint(equalToConstant: 450).isActive = true
        let statusView = scroll(status)
        statusView.borderType = .noBorder
        statusView.heightAnchor.constraint(equalToConstant: 40).isActive = true
        statusView.widthAnchor.constraint(equalToConstant: 450).isActive = true
        for control in [squelch, tone] { control.widthAnchor.constraint(equalToConstant: 300).isActive = true }
        let textButtons = NSStackView(views: [latest, copy])
        for view in [decoder, toneCaption, tone, transcriptView, pause, textButtons] { decoderControls.addArrangedSubview(view) }
        label("Receiver profile", for: profile, hint: "Choose a profile, then use Change Band to switch.")
        profile.widthAnchor.constraint(lessThanOrEqualToConstant: 440).isActive = true
        changeBand.target = self
        changeBand.action = #selector(switchProfile)
        changeBand.setAccessibilityHelp("Changing this profile can switch bands for everyone using the same tuner.")
        changeBand.isHidden = true
        profile.isHidden = true
        for view in [profile, changeBand, squelchCaption, squelch, decoderControls, apply] { webControls.addArrangedSubview(view) }
        for stack in [webControls, decoderControls] { stack.orientation = .vertical; stack.alignment = .leading }
        webControls.isHidden = true
        bandwidthPreset.target = self
        bandwidthPreset.action = #selector(selectBandwidthPreset)
        lowerCutoff.delegate = self
        upperCutoff.delegate = self
        applyBandwidth.target = self
        applyBandwidth.action = #selector(applyPassband)
        label("Bandwidth preset", for: bandwidthPreset, hint: "Fill both cutoffs. Choose Apply Bandwidth to send them.")
        label("Lower cutoff in hertz", for: lowerCutoff, hint: "Enter a signed offset from the tuned frequency.")
        label("Upper cutoff in hertz", for: upperCutoff, hint: "Enter a signed offset from the tuned frequency.")
        for field in [lowerCutoff, upperCutoff] {
            field.widthAnchor.constraint(equalToConstant: 120).isActive = true
        }
        for view in [NSTextField(labelWithString: "Bandwidth preset"), bandwidthPreset,
                     NSTextField(labelWithString: "Lower cutoff (Hz)"), lowerCutoff,
                     NSTextField(labelWithString: "Upper cutoff (Hz)"), upperCutoff, applyBandwidth] {
            kiwiControls.addArrangedSubview(view)
        }
        kiwiControls.orientation = .vertical
        kiwiControls.alignment = .leading
        kiwiControls.isHidden = true
        let stack = NSStackView(views: [signal, narrow, kiwiControls, webControls, close, statusView])
        stack.orientation = .vertical
        stack.alignment = .leading
        stack.spacing = 8
        stack.edgeInsets = NSEdgeInsets(top: 12, left: 12, bottom: 12, right: 12)
        panel.contentView = stack
        panel.keyOrder = { [weak self] in
            guard let self else { return [] }
            var order: [NSView] = [self.signal]
            if self.narrow.isEnabled && !self.narrow.isHidden { order.append(self.narrow) }
            if !self.kiwiControls.isHidden {
                order += [self.bandwidthPreset, self.lowerCutoff, self.upperCutoff]
                if self.applyBandwidth.isEnabled { order.append(self.applyBandwidth) }
            }
            if !self.webControls.isHidden {
                if !self.profile.isHidden { order += [self.profile, self.changeBand] }
                order.append(self.squelch)
                if !self.decoderControls.isHidden {
                    order.append(self.decoder)
                    if !self.tone.isHidden { order.append(self.tone) }
                    order += [self.transcript, self.pause, self.latest, self.copy]
                }
                if self.apply.isEnabled { order.append(self.apply) }
            }
            return order + [self.close, self.status]
        }
        panel.cancel = { [weak self] in self?.dismiss(); return true }
    }

    func present(on parent: NSWindow) {
        parent.beginSheet(panel) { [self] _ in
            monitor?.cancel()
            monitor = nil
            panel.orderOut(nil)
        }
        Task {
            guard let state = await readState(revision: -1), panel.sheetParent != nil else {
                if panel.sheetParent != nil { report("Play this receiver to use listening options.") }
                return
            }
            appliedBandwidth = state.narrowBandwidth
            narrow.state = appliedBandwidth ? .on : .off
            narrow.isEnabled = true
            if let range = state.passband, let limit = state.cutoffLimitHz {
                cutoffLimitHz = limit
                presetPassbands = state.presetPassbands ?? []
                bandwidthPreset.addItems(withTitles: ["Custom"] + (state.bandwidthPresets ?? []))
                showPassband(range)
                narrow.isHidden = true
                kiwiControls.isHidden = false
            }
            if let threshold = state.squelchDbm {
                webControls.isHidden = false
                profiles = state.profiles ?? []
                if profiles.count > 1 {
                    for item in profiles { profile.menu?.addItem(withTitle: item.name, action: nil, keyEquivalent: "") }
                    profile.selectItem(at: profiles.firstIndex { $0.id == state.activeProfile } ?? -1)
                    profile.isHidden = false
                    changeBand.isHidden = false
                }
                squelch.integerValue = threshold
                tone.integerValue = state.toneHz ?? 1000
                decoders = state.decoders
                decoder.addItems(withTitles: ["Off"] + decoders.map(\.name))
                decoder.selectItem(at: decoders.firstIndex { $0.key == state.decoder }.map { $0 + 1 } ?? 0)
                decoderControls.isHidden = decoders.isEmpty
                apply.title = decoders.isEmpty ? "Apply Squelch" : "Apply Squelch and Decoder"
                updateTone()
                if !decoders.isEmpty { followTranscript() }
            }
            report(signalReading(state), announce: false)
        }
    }

    private func readState(revision: Int) async -> State? {
        guard let result = await session.request("listening \(revision)") else { return nil }
        return try? JSONDecoder().decode(State.self, from: Data(result.utf8))
    }

    private func signalReading(_ value: State?) -> String {
        guard let dbm = value?.signalDbm else { return "Signal level unavailable." }
        return "Signal level \(dbm < 0 ? "minus " : "")\(abs(dbm)) dBm."
    }

    @objc private func readSignal() {
        Task {
            let value = await readState(revision: revision)
            if panel.sheetParent != nil { report(signalReading(value)) }
        }
    }

    @objc private func changeBandwidth() {
        guard !sendingBandwidth else { return }
        sendingBandwidth = true
        Task {
            defer { sendingBandwidth = false }
            while panel.sheetParent != nil && (narrow.state == .on) != appliedBandwidth {
                let requested = narrow.state == .on
                let command = requested ? "bandwidth 1" : "bandwidth 0"
                let result = await session.request(command)
                guard panel.sheetParent != nil else { return }
                if result == command { appliedBandwidth = requested }
                else {
                    narrow.state = appliedBandwidth ? .on : .off
                    report("The bandwidth change could not be sent.")
                    return
                }
            }
        }
    }

    private func showPassband(_ range: State.Passband) {
        lowerCutoff.integerValue = range.lowHz
        upperCutoff.integerValue = range.highHz
    }

    @objc private func selectBandwidthPreset() {
        let index = bandwidthPreset.indexOfSelectedItem - 1
        if presetPassbands.indices.contains(index) { showPassband(presetPassbands[index]) }
    }

    func controlTextDidChange(_ note: Notification) { bandwidthPreset.selectItem(at: 0) }

    @objc private func applyPassband() {
        guard let low = Int(lowerCutoff.stringValue.trimmingCharacters(in: .whitespaces)),
              let high = Int(upperCutoff.stringValue.trimmingCharacters(in: .whitespaces)),
              low >= -cutoffLimitHz, high <= cutoffLimitHz, low < high else {
            report("Enter whole hertz from minus \(cutoffLimitHz) to \(cutoffLimitHz). The lower cutoff must be below the upper cutoff.")
            return
        }
        let command = bandwidthPreset.indexOfSelectedItem == 1 ? "passband default" : "passband \(low) \(high)"
        applyBandwidth.isEnabled = false
        Task {
            let result = await session.request(command)
            guard panel.sheetParent != nil else { return }
            applyBandwidth.isEnabled = true
            report(result.map { $0.hasPrefix("error ") ? String($0.dropFirst(6)) : $0 } ?? "The bandwidth change could not be sent.")
        }
    }

    @objc private func updateTone() { tone.isHidden = decoder.indexOfSelectedItem < 1; toneCaption.isHidden = tone.isHidden }

    @objc private func switchProfile() {
        let index = profile.indexOfSelectedItem
        guard profiles.indices.contains(index) else { return }
        let item = profiles[index]
        let alert = NSAlert()
        alert.messageText = "Switch to \(item.name)?"
        alert.informativeText = "Changing this profile can switch bands for everyone using the same tuner."
        alert.addButton(withTitle: "Cancel")
        alert.addButton(withTitle: "Change Band")
        alert.beginSheetModal(for: panel) { [weak self] response in
            guard let self, response == .alertSecondButtonReturn, self.panel.sheetParent != nil else { return }
            self.changeBand.isEnabled = false
            Task { @MainActor [self] in
                let reply = await self.session.request("profile " + Data(item.id.utf8).base64EncodedString())
                guard self.panel.sheetParent != nil else { return }
                self.changeBand.isEnabled = true
                if reply == "Profile changed." {
                    self.dismiss()
                    self.onProfileChange?()
                } else { self.report("The receiver did not confirm the profile change.") }
            }
        }
    }

    @objc private func applyOptions() {
        let index = decoder.indexOfSelectedItem - 1
        let selection = decoders.indices.contains(index) ? decoders[index].key : "off"
        apply.isEnabled = false
        Task {
            let result = await session.request("configure \(squelch.integerValue) \(selection) \(tone.integerValue)")
            guard panel.sheetParent != nil else { return }
            apply.isEnabled = true
            report(result.map { $0.hasPrefix("error ") ? String($0.dropFirst(6)) : $0 } ?? "The listening options could not be sent.")
        }
    }

    private func followTranscript() {
        monitor = Task {
            while !Task.isCancelled && panel.sheetParent != nil {
                try? await Task.sleep(nanoseconds: 1_000_000_000)
                if Task.isCancelled || panel.sheetParent == nil { return }
                if pause.state != .on && panel.focusedView !== transcript { await updateTranscript(requested: false) }
            }
        }
    }

    private func updateTranscript(requested: Bool) async {
        let state = await readState(revision: requested ? -1 : revision)
        guard panel.sheetParent != nil else { return }
        if let state {
            revision = state.revision
            if let text = state.transcript, transcript.string != text { transcript.string = text }
        }
        if requested {
            if transcript.string.isEmpty { report(state?.error ?? "No decoded text yet.") }
            else {
                panel.makeFirstResponder(transcript)
                transcript.scrollToEndOfDocument(nil)
            }
        }
    }

    @objc private func readLatest() { Task { await updateTranscript(requested: true) } }

    @objc private func copyText() {
        guard !transcript.string.isEmpty else { report("No decoded text yet."); return }
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(transcript.string, forType: .string)
        report("Decoded text copied.")
    }

    private func report(_ text: String, announce: Bool = true) {
        status.string = text
        if announce { NSAccessibility.post(element: status, notification: .announcementRequested,
            userInfo: [.announcement: text, .priority: NSAccessibilityPriorityLevel.medium.rawValue]) }
    }

    static func checkControls(receiver: FMReceiver) throws {
        let sheet = FMListeningSheet(session: FMReceiverSession(receiver))
        sheet.narrow.isEnabled = true
        sheet.report("Signal level minus 84 dBm.", announce: false)
        guard let ordered = sheet.panel.keyOrder?(), ordered.count == 4,
              ordered[0] === sheet.signal, ordered[1] === sheet.narrow,
              ordered[2] === sheet.close, ordered[3] === sheet.status,
              sheet.narrow.accessibilityLabel() == "Narrow bandwidth",
              sheet.signal.title == "Read Signal Level",
              sheet.status.accessibilityValue() == "Signal level minus 84 dBm." else {
            throw UpdateFailure.invalid("Listening Options controls or accessibility order are incorrect")
        }
    }

    @objc private func dismiss() { panel.sheetParent?.endSheet(panel) }
}
