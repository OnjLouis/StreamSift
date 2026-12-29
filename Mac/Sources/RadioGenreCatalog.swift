import AppKit

enum RadioGenreCatalog {
    static let names = (Bundle.main.object(forInfoDictionaryKey: "StreamSiftRadioGenres") as? [String: String] ?? [:])
        .keys.sorted { $0.localizedStandardCompare($1) == .orderedAscending }

    static func filtered(_ input: String) -> [String] {
        let query = input.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !query.isEmpty else { return names }
        return names.filter { $0.range(of: query, options: [.caseInsensitive, .diacriticInsensitive]) != nil }
    }
}

@MainActor final class RadioGenreSheet: NSObject, NSTextFieldDelegate, NSTableViewDataSource, NSTableViewDelegate {
    private let panel = KeyboardWindow(contentRect: NSRect(x: 0, y: 0, width: 460, height: 350),
                                       styleMask: [.titled], backing: .buffered, defer: false)
    private let filter = NSTextField()
    private let list = NSTableView()
    private let confirm = NSButton(title: "Search", target: nil, action: nil)
    private let fmReceivers = NSButton(title: "Radio Receivers", target: nil, action: nil)
    private var matches = RadioGenreCatalog.names

    init(manual: @escaping () -> Void) {
        super.init()
        panel.title = "Browse Genres"
        panel.isReleasedWhenClosed = false
        label("Filter genres", for: filter, hint: "Type part or all of a genre name to narrow the list. Press Tab to move to Genres.")
        filter.delegate = self
        filter.target = self
        filter.action = #selector(search)
        label("Genres", for: list, hint: "Use the arrow keys to choose a genre. Search finds live radio in the selected genre.")
        list.dataSource = self
        list.delegate = self
        list.target = self
        list.doubleAction = #selector(search)
        list.headerView = nil
        list.allowsEmptySelection = false
        let column = NSTableColumn(identifier: NSUserInterfaceItemIdentifier("Genre"))
        column.width = 418
        column.resizingMask = .autoresizingMask
        list.addTableColumn(column)
        list.columnAutoresizingStyle = .firstColumnOnlyAutoresizingStyle
        selectFirst()

        confirm.target = self
        confirm.action = #selector(search)
        confirm.keyEquivalent = "\r"
        fmReceivers.target = self
        fmReceivers.action = #selector(openReceivers)
        label("Radio Receivers", for: fmReceivers, hint: "Browses public FM-DX, KiwiSDR, UberSDR and PhantomSDR receivers.")
        let cancel = NSButton(title: "Cancel", target: self, action: #selector(dismiss))
        cancel.keyEquivalent = "\u{1b}"
        let caption = NSTextField(labelWithString: "Filter genres:")
        caption.setAccessibilityServesAsTitleForUIElements([filter])
        let field = NSStackView(views: [caption, filter])
        field.alignment = .centerY
        field.spacing = 10
        let results = scroll(list)
        let buttons = NSStackView(views: [confirm, fmReceivers, cancel])
        let content = NSStackView(views: [field, results, buttons])
        content.orientation = .vertical
        content.alignment = .trailing
        content.spacing = 10
        content.edgeInsets = NSEdgeInsets(top: 12, left: 14, bottom: 12, right: 14)
        panel.contentView = content
        NSLayoutConstraint.activate([
            field.widthAnchor.constraint(equalTo: content.widthAnchor, constant: -28),
            results.widthAnchor.constraint(equalTo: content.widthAnchor, constant: -28)
        ])
        panel.keyOrder = { [weak self] in
            guard let self else { return [] }
            return matches.isEmpty ? [filter, fmReceivers, cancel] : [filter, list, confirm, fmReceivers, cancel]
        }
        panel.cancel = { [weak self] in self?.dismiss(); return true }
        panel.help = { [weak panel, weak filter] in
            guard let panel else { return }
            let focus = panel.focusedView
            let hint = focus?.accessibilityHelp() ?? filter?.accessibilityHelp() ?? ""
            HelpPanel(title: focus?.accessibilityLabel() ?? "Browse Genres", text: hint, manual: manual).present(on: panel)
        }
    }

    func present(on parent: NSWindow, browseReceivers: @escaping () -> Void, accepted: @escaping (String) -> Void) {
        parent.beginSheet(panel) { [self] response in
            panel.orderOut(nil)
            if response == .OK, matches.indices.contains(list.selectedRow) { accepted(matches[list.selectedRow]) }
            if response == .continue { browseReceivers() }
        }
        panel.makeFirstResponder(filter)
    }

    func controlTextDidChange(_ notification: Notification) {
        let next = RadioGenreCatalog.filtered(filter.stringValue)
        guard next != matches else { return }
        matches = next
        list.reloadData()
        selectFirst()
    }

    private func selectFirst() {
        confirm.isEnabled = !matches.isEmpty
        guard !matches.isEmpty else { return }
        list.selectRowIndexes(IndexSet(integer: 0), byExtendingSelection: false)
        list.scrollRowToVisible(0)
    }

    func numberOfRows(in tableView: NSTableView) -> Int { matches.count }

    func tableView(_ tableView: NSTableView, viewFor tableColumn: NSTableColumn?, row: Int) -> NSView? {
        NSTextField(labelWithString: matches[row])
    }

    @objc private func search() {
        if matches.indices.contains(list.selectedRow) { panel.sheetParent?.endSheet(panel, returnCode: .OK) }
    }

    @objc private func dismiss() { panel.sheetParent?.endSheet(panel, returnCode: .cancel) }
    @objc private func openReceivers() { panel.sheetParent?.endSheet(panel, returnCode: .continue) }
}
