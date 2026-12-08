import AppKit
import Carbon.HIToolbox

struct FMReceiver: Codable, Equatable, Sendable {
    let name: String
    let city: String
    let country: String
    let countryName: String
    let address: URL

    var description: String {
        [name, city, country].filter { !$0.isEmpty }.joined(separator: ", ")
    }

    func matches(_ query: String) -> Bool {
        let text = [name, city, country, countryName, address.host ?? ""].joined(separator: " ")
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

    init(_ receiver: FMReceiver) { self.receiver = receiver }

    private static var scanner: URL? { Bundle.main.url(forAuxiliaryExecutable: "Scanner") }

    static func receivers() async -> [FMReceiver]? {
        await withCheckedContinuation { continuation in
            DispatchQueue.global(qos: .userInitiated).async {
                guard let scanner else { continuation.resume(returning: nil); return }
                let process = Process()
                let output = Pipe()
                process.executableURL = scanner
                process.arguments = ["--fm-receivers"]
                process.standardOutput = output
                process.standardError = FileHandle.nullDevice
                do {
                    try process.run()
                    let data = output.fileHandleForReading.readDataToEndOfFile()
                    process.waitUntilExit()
                    let result = process.terminationStatus == 0 ? try? JSONDecoder().decode([FMReceiver].self, from: data) : nil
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
                        self.process.arguments = ["--fm-relay"]
                        self.process.standardInput = self.input
                        self.process.standardOutput = self.output
                        self.process.standardError = FileHandle.nullDevice
                        try self.process.run()
                        bytes = try JSONEncoder().encode(self.receiver)
                    }
                    try self.input.fileHandleForWriting.write(contentsOf: bytes + Data([10]))
                    var reply = Data()
                    // The scanner keeps this pipe open for subsequent commands, so read available bytes until the reply's newline.
                    while reply.count < 4096 {
                        let part = self.output.fileHandleForReading.availableData
                        if part.isEmpty { break }
                        reply.append(part)
                        if let end = reply.firstIndex(of: 10) {
                            guard end < 4096 else { break }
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

@MainActor final class FMReceiverPicker: NSObject, NSTableViewDataSource, NSTableViewDelegate, NSSearchFieldDelegate {
    private let panel = FMShortcutWindow(contentRect: NSRect(x: 0, y: 0, width: 560, height: 390),
        styleMask: [.titled], backing: .buffered, defer: false)
    private let filter = NSSearchField()
    private let list = NSTableView()
    private let play = NSButton()
    private let tune = NSButton()
    private let cancel = NSButton()
    private let random = NSButton()
    private let country = NSPopUpButton(frame: .zero, pullsDown: false)
    private let access = NSPopUpButton(frame: .zero, pullsDown: false)
    private let sort = NSPopUpButton(frame: .zero, pullsDown: false)
    private let check = NSButton()
    private let status = NSTextField(labelWithString: "Loading public FM receivers…")
    private var catalogue: [FMReceiver] = []
    private var rows: [FMReceiver] = []
    private let playReceiver: (FMReceiver) -> Void
    private let tuneReceiver: (FMReceiver, NSWindow) -> Void
    private let canTune: (FMReceiver) -> Bool
    private let playing: () -> URL?
    private let guestAccess: (FMReceiver) -> FMGuestAccess
    private let checkAccess: @MainActor @Sendable (FMReceiver) async -> Bool
    private var countries: [(code: String, name: String)] = []
    private var shownPlaying: URL?

    init(playReceiver: @escaping (FMReceiver) -> Void, tuneReceiver: @escaping (FMReceiver, NSWindow) -> Void,
         canTune: @escaping (FMReceiver) -> Bool, playing: @escaping () -> URL?,
         guestAccess: @escaping (FMReceiver) -> FMGuestAccess,
         checkAccess: @escaping @MainActor @Sendable (FMReceiver) async -> Bool) {
        self.playReceiver = playReceiver
        self.tuneReceiver = tuneReceiver
        self.canTune = canTune
        self.playing = playing
        self.guestAccess = guestAccess
        self.checkAccess = checkAccess
        super.init()
        panel.title = "FM Receivers"
        filter.placeholderString = "Filter FM receivers"
        label("Filter FM receivers", for: filter, hint: "Type a receiver name or location. Down Arrow moves to the list.")
        filter.delegate = self
        filter.sendsSearchStringImmediately = true
        let name = NSTableColumn(identifier: NSUserInterfaceItemIdentifier("receiver"))
        name.title = "FM receiver"
        name.width = 510
        list.addTableColumn(name)
        list.dataSource = self
        list.delegate = self
        list.target = self
        list.doubleAction = #selector(playSelected)
        label("FM receivers", for: list, hint: "Return plays this receiver. Shift+Return tunes the receiver you are listening to.")
        play.title = "Play"
        play.target = self
        play.action = #selector(playSelected)
        tune.title = "Tune"
        tune.target = self
        tune.action = #selector(tuneSelected)
        cancel.title = "Cancel"
        cancel.target = self
        cancel.action = #selector(dismiss)
        random.title = "Play Random"
        random.target = self
        random.action = #selector(playRandom)
        check.title = "Check Tuning Access"
        check.target = self
        check.action = #selector(probeAccess)
        for (menu, items, name) in [
            (country, ["All countries"], "Country"), (access, ["Any guest access", "Tuning allowed", "Tuning unavailable", "Tuning not verified"], "Guest tuning"),
            (sort, ["Name, A to Z", "Name, Z to A", "Country", "City", "Guest tuning"], "Sort order")
        ] {
            menu.addItems(withTitles: items)
            menu.target = self
            menu.action = #selector(reload)
            menu.setAccessibilityLabel(name)
        }
        let scroller = scroll(list)
        let options = NSStackView(views: [country, access, sort])
        let buttons = NSStackView(views: [play, tune, random, check, cancel])
        let stack = NSStackView(views: [filter, options, scroller, status, buttons])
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
            if self.tune.isEnabled { order.append(self.tune) }
            return order + [self.cancel, self.country, self.access, self.sort] +
                [self.random, self.check].filter { $0.isEnabled }
        }
        panel.enter = { [weak self] shifted in
            guard let self else { return false }
            if shifted { self.tuneSelected() }
            else if self.panel.focusedView === self.cancel { self.dismiss() }
            else if self.panel.focusedView === self.tune { self.tuneSelected() }
            else if self.panel.focusedView === self.random { self.playRandom() }
            else if self.panel.focusedView === self.check { self.probeAccess() }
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
        update()
    }

    func present(on parent: NSWindow, closed: @escaping () -> Void) {
        parent.beginSheet(panel) { [self] _ in
            accessProbe?.cancel()
            panel.orderOut(nil)
            closed()
        }
        panel.makeFirstResponder(filter)
        Task {
            let result = await FMReceiverSession.receivers()
            guard panel.sheetParent != nil else { return }
            if let result {
                catalogue = result
                countries = Dictionary(grouping: result, by: \.country).map { code, group in
                    let name = group.first?.countryName ?? ""
                    return (code, !name.isEmpty ? name : code.isEmpty ? "Country not listed" : code)
                }.sorted { $0.1.localizedStandardCompare($1.1) == .orderedAscending }
                country.addItems(withTitles: countries.map(\.name))
                reload()
            }
            else { status.stringValue = "Could not load public FM receivers." }
        }
    }

    func setStatus(_ message: String) { status.stringValue = message }

    func update() {
        let current = playing()
        if shownPlaying != current {
            let previous = shownPlaying
            shownPlaying = current
            let changed = rows.indices.filter { rows[$0].address == previous || rows[$0].address == current }
            if !changed.isEmpty {
                list.reloadData(forRowIndexes: IndexSet(changed), columnIndexes: IndexSet(integer: 0))
            }
        }
        play.isEnabled = selected != nil
        tune.isEnabled = selected.map(canTune) ?? false
        random.isEnabled = rows.contains { $0.address != current }
        check.isEnabled = !catalogue.isEmpty && accessProbe == nil
    }

    private var selected: FMReceiver? { rows.indices.contains(list.selectedRow) ? rows[list.selectedRow] : nil }

    private var accessProbe: Task<Void, Never>?

    private var locationMatches: [FMReceiver] {
        let code = country.indexOfSelectedItem > 0 ? countries[country.indexOfSelectedItem - 1].code : nil
        return catalogue.filter { (code == nil || $0.country == code) && $0.matches(filter.stringValue) }
    }

    @objc private func reload() {
        let previous = selected?.address ?? playing()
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
        if let index = rows.firstIndex(where: { $0.address == previous }) ?? rows.indices.first {
            list.selectRowIndexes(IndexSet(integer: index), byExtendingSelection: false)
            list.scrollRowToVisible(index)
        }
        status.stringValue = rows.isEmpty ? "No matching FM receivers." : "\(rows.count) FM receivers."
        update()
    }

    @objc private func playRandom() {
        let current = playing()
        guard let row = rows.indices.filter({ rows[$0].address != current }).randomElement() else { return }
        list.selectRowIndexes(IndexSet(integer: row), byExtendingSelection: false)
        list.scrollRowToVisible(row)
        panel.makeFirstResponder(list)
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
        NSTextField(labelWithString: (rows[row].address == shownPlaying ? "Playing " : "") + rows[row].description)
    }

    func tableViewSelectionDidChange(_ notification: Notification) { update() }

    @objc private func playSelected() { if let selected { playReceiver(selected) } }
    @objc private func tuneSelected() {
        if let selected, canTune(selected) { tuneReceiver(selected, panel) }
    }
    @objc private func dismiss() { panel.sheetParent?.endSheet(panel) }
}

@MainActor private final class FMShortcutWindow: KeyboardWindow {
    var enter: ((Bool) -> Bool)?
    var spin: ((Int) -> Bool)?
    var filter: (() -> Void)?

    override func sendEvent(_ event: NSEvent) {
        if event.type == .keyDown {
            let flags = event.modifierFlags.intersection([.shift, .control, .option, .command])
            switch Int(event.keyCode) {
            case kVK_Return, kVK_ANSI_KeypadEnter:
                if flags == [] || flags == .shift, enter?(flags == .shift) == true { return }
            case kVK_UpArrow, kVK_DownArrow:
                if flags == [], spin?(Int(event.keyCode) == kVK_UpArrow ? 1 : -1) == true { return }
            case kVK_F3:
                if flags == [], let filter { filter(); return }
            default: break
            }
        }
        super.sendEvent(event)
    }
}

@MainActor final class FMTuningSheet: NSObject, NSTextFieldDelegate {
    private let panel = FMShortcutWindow(contentRect: NSRect(x: 0, y: 0, width: 420, height: 185),
        styleMask: [.titled], backing: .buffered, defer: false)
    private let step = NSPopUpButton()
    private let field = NSTextField()
    private let tune = NSButton()
    private let close = NSButton()
    private let feedback = NSTextField(wrappingLabelWithString: "Reading current frequency…")
    private let session: FMReceiverSession
    private let steps = [10, 25, 50, 100, 200]
    private let saveStep: (Int) -> Void
    private var frequency = Decimal(0)
    private var pending: (Decimal, Bool)?
    private var tuning = false
    private var ready = false
    private var tuneRevision = 0
    private var renderedFrequency = ""
    private var stationName = ""
    private var frequencyMonitor: Task<Void, Never>?

    init(session: FMReceiverSession, stepIndex: Int, saveStep: @escaping (Int) -> Void) {
        self.session = session
        self.saveStep = saveStep
        super.init()
        panel.title = "Tune " + session.receiver.name
        step.addItems(withTitles: steps.map { "\($0) kHz" })
        step.selectItem(at: stepIndex)
        step.target = self
        step.action = #selector(stepChanged)
        label("Frequency step", for: step, hint: "Choose how far an arrow key changes the frequency.")
        field.delegate = self
        label("Frequency in megahertz", for: field, hint: "Up and Down tune immediately. Type a frequency and press Return to apply it. Shift+Tab moves to the step.")
        field.widthAnchor.constraint(greaterThanOrEqualToConstant: 150).isActive = true
        tune.title = "Tune"
        tune.target = self
        tune.action = #selector(apply)
        close.title = "Close"
        close.target = self
        close.action = #selector(dismiss)
        let notice = NSTextField(wrappingLabelWithString: "Frequency changes affect everyone listening to this receiver.")
        let row = NSStackView(views: [NSTextField(labelWithString: "Frequency (MHz)"), field])
        let buttons = NSStackView(views: [tune, close])
        let stack = NSStackView(views: [step, row, feedback, notice, buttons])
        stack.orientation = .vertical
        stack.alignment = .leading
        stack.spacing = 9
        stack.edgeInsets = NSEdgeInsets(top: 12, left: 12, bottom: 12, right: 12)
        panel.contentView = stack
        for view in [feedback, notice] { view.widthAnchor.constraint(lessThanOrEqualToConstant: 390).isActive = true }
        panel.keyOrder = { [weak self] in
            guard let self else { return [] }
            return self.ready ? [self.step, self.field, self.tune, self.close] : [self.close]
        }
        panel.spin = { [weak self] direction in
            guard let self, self.ready, self.panel.focusedView === self.field else { return false }
            let offset = Decimal(direction * self.steps[self.step.indexOfSelectedItem]) / 1000
            let target = min(108, max(64, self.frequency + offset))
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
            if self.panel.focusedView === self.close { self.dismiss() }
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
        Task {
            let reply = await session.request("current")
            guard panel.sheetParent != nil else { return }
            guard let reply, reply.hasPrefix("frequency "),
                  let current = Decimal(string: String(reply.dropFirst(10)), locale: Locale(identifier: "en_US_POSIX")) else {
                feedback.stringValue = reply?.hasPrefix("error ") == true ? String(reply!.dropFirst(6)) : "Could not read the current frequency."
                return
            }
            frequency = min(108, max(64, current))
            ready = true
            field.isEnabled = true
            tune.isEnabled = true
            step.isEnabled = true
            showFrequency()
            feedback.stringValue = "Receiver ready to tune."
            panel.makeFirstResponder(field)
            field.selectText(nil)
            followFrequency()
        }
    }

    func controlTextDidBeginEditing(_ note: Notification) { field.currentEditor()?.selectAll(nil) }

    @objc private func stepChanged() { saveStep(step.indexOfSelectedItem) }

    @objc private func apply() {
        guard ready else { return }
        let entered = field.stringValue.trimmingCharacters(in: .whitespacesAndNewlines).replacingOccurrences(of: ",", with: ".")
        guard entered.range(of: "^[0-9]{2,3}(\\.[0-9]{1,3})?$", options: .regularExpression) != nil,
              let value = Decimal(string: entered, locale: Locale(identifier: "en_US_POSIX")), value >= 64, value <= 108 else {
            showFeedback("Enter an FM frequency from 64 to 108 megahertz.", announce: true)
            return
        }
        frequency = value
        send(announce: true)
    }

    private func showFrequency() {
        renderedFrequency = NSDecimalNumber(decimal: frequency).stringValue
        field.stringValue = renderedFrequency
        field.currentEditor()?.string = renderedFrequency
    }

    private func followFrequency() {
        frequencyMonitor = Task { [weak self] in
            while !Task.isCancelled {
                do { try await Task.sleep(nanoseconds: 1_000_000_000) }
                catch { return }
                guard let self, panel.sheetParent != nil, !Task.isCancelled else { return }
                if tuning { continue }
                let revision = tuneRevision
                let reply = await session.request("frequency")
                guard !Task.isCancelled, panel.sheetParent != nil else { return }
                guard !tuning, revision == tuneRevision, let reply, reply.hasPrefix("frequency ") else { continue }
                let fields = reply.dropFirst(10).split(separator: "\t", maxSplits: 1, omittingEmptySubsequences: false)
                guard let first = fields.first,
                      let reported = Decimal(string: String(first), locale: Locale(identifier: "en_US_POSIX")) else { continue }
                let station = fields.count == 2 ? String(fields[1]) : ""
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

    private func send(announce: Bool) {
        tuneRevision += 1
        renderedFrequency = field.currentEditor()?.string ?? field.stringValue
        pending = (frequency, announce)
        guard !tuning else { return }
        tuning = true
        Task {
            defer { tuning = false }
            while let (target, spoken) = pending, panel.sheetParent != nil {
                pending = nil
                let text = NSDecimalNumber(decimal: target).stringValue
                let reply = await session.request("tune " + text)
                guard panel.sheetParent != nil, pending == nil else { continue }
                if reply?.hasPrefix("frequency ") == true {
                    showFeedback("Tuned to \(text) MHz.", announce: spoken)
                } else {
                    showFeedback(reply?.hasPrefix("error ") == true ? String(reply!.dropFirst(6)) :
                        "The receiver did not confirm tuning.", announce: true)
                }
            }
        }
    }

    private func showFeedback(_ message: String, announce: Bool, spoken: String? = nil) {
        feedback.stringValue = stationName.isEmpty ? message : "\(message) Station: \(stationName)."
        feedback.setAccessibilityLabel(spoken.map { stationName.isEmpty ? $0 : "\($0). Station: \(stationName)." })
        if announce {
            NSAccessibility.post(element: feedback, notification: .announcementRequested, userInfo: [
                .announcement: spoken ?? message, .priority: NSAccessibilityPriorityLevel.medium.rawValue
            ])
        }
    }

    @objc func dismiss() { panel.sheetParent?.endSheet(panel) }
}
