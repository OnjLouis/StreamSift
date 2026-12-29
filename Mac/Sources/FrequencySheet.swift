import AppKit

@MainActor final class FrequencySheet: NSObject, NSTableViewDataSource, NSTableViewDelegate, NSSearchFieldDelegate {
    private let panel = KeyboardWindow(contentRect: NSRect(x: 0, y: 0, width: 720, height: 510),
                                styleMask: [.titled, .resizable], backing: .buffered, defer: false)
    private let table = NSTableView()
    private static var lastQuery = ""
    private let search = NSSearchField()
    private let type = NSPopUpButton(), sort = NSPopUpButton()
    private let now = NSButton(checkboxWithTitle: "Scheduled now", target: nil, action: nil)
    private let stars = NSButton(checkboxWithTitle: "Favourites only", target: nil, action: nil)
    private let preview = NSButton(checkboxWithTitle: "Tune as I browse", target: nil, action: nil)
    private let local = NSButton(checkboxWithTitle: "Receiver country only", target: nil, action: nil)
    private let compact = NSButton(checkboxWithTitle: "Compact view", target: nil, action: nil)
    private var country: String?
    private var initialDial = 0
    private var initialMode = ""
    private let star = NSButton()
    private let start = NSButton()
    private let info = NSTextView()
    private let status = NSTextField(labelWithString: "")
    private var rows = [ListeningSlot]()
    private var loading = false
    private var delayed: Task<Void, Never>?
    private var range = 0...0
    private var modes = Set<String>()
    private var apply: ((ListeningSlot) -> Void)?
    private var selected: ListeningSlot? { rows.indices.contains(table.selectedRow) ? rows[table.selectedRow] : nil }

    func present(_ parent: NSWindow, band: KiwiBand, supported: [String], receiver: FMReceiver, dial: Decimal, mode: String, tune: @escaping (ListeningSlot) -> Void) {
        range = NSDecimalNumber(decimal: band.minimum * 1000000).intValue...NSDecimalNumber(decimal: band.maximum * 1000000).intValue
        modes = Set(supported)
        initialDial = NSDecimalNumber(decimal: dial * 1000000).intValue
        initialMode = mode
        country = ListeningSlot.receiverCountry(receiver.countryName, receiver.country, receiver.city)
        local.title = country.map { "Receiver country only (\($0))" } ?? "Receiver country unknown"
        local.isEnabled = country != nil
        local.state = country != nil && UserDefaults.standard.object(forKey: "ReceiverCountryOnly") as? Bool != false ? .on : .off
        compact.state = UserDefaults.standard.object(forKey: "CompactFrequencies") as? Bool != false ? .on : .off
        for option in [local, compact] { option.target = self; option.action = #selector(rememberFilter(_:)) }
        apply = tune
        preview.state = UserDefaults.standard.bool(forKey: "TuneAsIBrowse") ? .on : .off
        preview.target = self
        preview.action = #selector(rememberPreview)
        ListeningSlot.update()
        panel.title = "Frequency Directory"
        panel.enableControlHelp()
        panel.cancel = { [weak self] in self?.dismiss(); return true }
        search.placeholderString = "Station, country, language, mode, MHz, kHz or range such as 7-8"
        label("Search frequencies", for: search, hint: "Filter by station, country, language, mode or frequency. Down Arrow enters the list.")
        search.delegate = self
        type.addItems(withTitles: ListeningSlot.categories)
        sort.addItems(withTitles: ListeningSlot.sorts)
        let prefs = UserDefaults.standard
        search.stringValue = Self.lastQuery
        if let name = prefs.string(forKey: "frequencyCategory"), ListeningSlot.categories.contains(name) {
            type.selectItem(withTitle: name)
        }
        if let name = prefs.string(forKey: "frequencyOrder"), ListeningSlot.sorts.contains(name) {
            sort.selectItem(withTitle: name)
        }
        now.state = prefs.bool(forKey: "frequencyScheduled") ? .on : .off
        stars.state = prefs.bool(forKey: "frequencySaved") ? .on : .off
        label("Signal type", for: type, hint: "Limit the list to one kind of transmission.")
        label("Sort by", for: sort, hint: "Order matches by frequency, station, country or mode.")
        for control in [type, sort, now, stars] as [NSControl] { control.target = self; control.action = #selector(reload) }
        let column = NSTableColumn(identifier: .init("Frequency"))
        column.title = "Frequencies and schedules"
        column.resizingMask = .autoresizingMask
        table.addTableColumn(column)
        label("Frequencies", for: table, hint: "Arrows browse. Return tunes. Tab reads the selected listing.")
        table.allowsTypeSelect = true
        table.dataSource = self
        table.delegate = self
        table.target = self
        table.doubleAction = #selector(play)
        let scroll = NSScrollView()
        scroll.documentView = table
        scroll.hasVerticalScroller = true
        scroll.heightAnchor.constraint(greaterThanOrEqualToConstant: 240).isActive = true
        start.title = "Tune"
        start.target = self
        start.action = #selector(play)
        start.keyEquivalent = "\r"
        star.target = self
        star.action = #selector(toggle)
        let close = NSButton(title: "Close", target: self, action: #selector(dismiss))
        close.keyEquivalent = "\u{1b}"
        now.setAccessibilityHelp("Show transmissions scheduled now in UTC. Reception varies.")
        stars.setAccessibilityHelp("Show only saved frequency and mode pairs.")
        compact.setAccessibilityHelp("Group listings with the same frequency and mode. Tab from the list for details.")
        local.setAccessibilityHelp("Limit results to transmitters in the receiver’s country. Clear for worldwide results.")
        preview.setAccessibilityHelp("Tune after a short pause on each row. This choice is remembered.")
        start.setAccessibilityHelp("Return. Tune the selected frequency and mode and keep browsing.")
        star.setAccessibilityHelp("Save or remove this frequency and mode on this Mac.")
        close.setAccessibilityHelp("Escape. Return to tuning without changing the station.")
        status.setAccessibilityHelp("Read match counts and tuning messages.")
        let controls = NSStackView(views: [type, sort, now, stars])
        let browsing = NSStackView(views: [compact, local, preview])
        let buttons = NSStackView(views: [start, star, close])
        let notes = NSScrollView()
        notes.hasVerticalScroller = true
        notes.borderType = .bezelBorder
        notes.heightAnchor.constraint(equalToConstant: 90).isActive = true
        info.isEditable = false
        info.isSelectable = true
        info.isVerticallyResizable = true
        info.autoresizingMask = [.width]
        info.textContainer?.widthTracksTextView = true
        label("Frequency details", for: info, hint: "Read or copy schedules and notes. Shift+Tab returns to the list.")
        notes.documentView = info
        let content = NSStackView(views: [search, controls, browsing, scroll, notes, status, buttons])
        content.orientation = .vertical
        content.spacing = 10
        content.edgeInsets = NSEdgeInsets(top: 14, left: 14, bottom: 14, right: 14)
        panel.contentView = content
        for view in [search, scroll, notes] as [NSView] {
            view.widthAnchor.constraint(equalTo: content.widthAnchor, constant: -28).isActive = true
        }
        panel.keyOrder = { [weak self] in
            guard let self else { return [] }
            var order: [NSView] = [self.search, self.type, self.sort, self.now, self.stars, self.compact]
            if self.local.isEnabled { order.append(self.local) }
            order += [self.preview, self.table, self.info]
            if self.selected != nil { order += [self.start, self.star] }
            return order + [close]
        }
        reload()
        parent.beginSheet(panel) { [self] _ in delayed?.cancel(); panel.orderOut(nil) }
        if let index = ListeningSlot.current(rows, initialDial, initialMode) {
            loading = true
            table.selectRowIndexes(IndexSet(integer: index), byExtendingSelection: false)
            table.scrollRowToVisible(index)
            panel.makeFirstResponder(table)
            loading = false
            details()
        } else { panel.makeFirstResponder(search) }
    }
    func numberOfRows(in tableView: NSTableView) -> Int { rows.count }
    func tableView(_ tableView: NSTableView, typeSelectStringFor column: NSTableColumn?, row: Int) -> String? {
        rows.indices.contains(row) ? rows[row].label : nil
    }
    func tableView(_ tableView: NSTableView, objectValueFor column: NSTableColumn?, row: Int) -> Any? { rows[row].label }
    func tableViewSelectionDidChange(_ notification: Notification) {
        delayed?.cancel()
        guard !loading else { return }
        details()
        if preview.state == .on && panel.firstResponder === table {
            delayed = Task { [weak self] in
                try? await Task.sleep(nanoseconds: 150_000_000)
                if !Task.isCancelled && self?.preview.state == .on { self?.play() }
            }
        }
    }
    func controlTextDidChange(_ notification: Notification) { reload() }
    func control(_ control: NSControl, textView: NSTextView, doCommandBy selector: Selector) -> Bool {
        if selector == #selector(NSResponder.moveDown(_:)) { panel.makeFirstResponder(table); return true }
        if selector == #selector(NSResponder.insertNewline(_:)) { play(); return true }
        if selector == #selector(NSResponder.cancelOperation(_:)) { dismiss(); return true }
        return false
    }
    @objc private func reload() {
        Self.lastQuery = search.stringValue
        let prefs = UserDefaults.standard
        prefs.set(type.titleOfSelectedItem, forKey: "frequencyCategory")
        prefs.set(sort.titleOfSelectedItem, forKey: "frequencyOrder")
        prefs.set(now.state == .on, forKey: "frequencyScheduled")
        prefs.set(stars.state == .on, forKey: "frequencySaved")
        delayed?.cancel()
        loading = true
        rows = ListeningSlot.find(range, modes, search.stringValue, type.indexOfSelectedItem, sort.indexOfSelectedItem,
                                  now.state == .on, stars.state == .on, country: local.state == .on ? country : nil, compact: compact.state == .on)
        table.reloadData()
        if !rows.isEmpty { table.selectRowIndexes(IndexSet(integer: 0), byExtendingSelection: false); table.scrollRowToVisible(0) }
        loading = false
        details()
        status.stringValue = "\(rows.count) listings. \(ListeningSlot.source). Reception varies."
    }
    private func details() {
        info.string = selected?.details ?? ""
        info.scrollRangeToVisible(NSRange(location: 0, length: 0))
        star.title = selected?.starred == true ? "Remove from Favourites" : "Add to Favourites"
        start.isEnabled = selected != nil
        star.isEnabled = selected != nil
    }
    @objc private func rememberFilter(_ sender: NSButton) {
        UserDefaults.standard.set(sender.state == .on, forKey: sender === local ? "ReceiverCountryOnly" : "CompactFrequencies")
        reload()
    }
    @objc private func rememberPreview() {
        delayed?.cancel()
        UserDefaults.standard.set(preview.state == .on, forKey: "TuneAsIBrowse")
    }
    @objc private func toggle() { selected?.toggle(); if stars.state == .on { reload() } else { details() } }
    @objc private func play() {
        delayed?.cancel()
        if let row = selected { apply?(row); status.stringValue = "Requested \(ListeningSlot.mhz(row.dial)) MHz \(row.mode)" }
    }
    @objc private func dismiss() { panel.sheetParent?.endSheet(panel) }
}
