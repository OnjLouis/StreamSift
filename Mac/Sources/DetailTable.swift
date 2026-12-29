import AppKit
import Carbon.HIToolbox

struct DetailRow: Equatable {
    enum Kind { case streamAddress, foundOn, station, format, bitrate, listeners, selection, dateModified, fileSize, scanTitle, datePublished, duration, comment }
    let kind: Kind
    let label: String
    let value: String
    var playlistStation: Station? = nil
    var foundOnIsStream = false
    var text: String { label + ": " + value }

    var preview: String {
        guard kind == .comment else { return text }
        let line = value.split(whereSeparator: \.isNewline).joined(separator: " ")
        let limit = 160
        return label + ": " + String(line.prefix(limit)) + (line.count > limit ? "…" : "")
    }

    var sourcePlaylist: Station? {
        guard kind == .foundOn, !foundOnIsStream, let address,
              ["m3u", "m3u8", "pls", "xspf"].contains(address.pathExtension.lowercased()) else { return nil }
        var name = address.deletingPathExtension().lastPathComponent
        if name.isEmpty || ["playlist", "index"].contains(name.lowercased()) {
            name = address.deletingLastPathComponent().lastPathComponent
        }
        if name == "/" || !LastResults.safeText(name, limit: 512) { name = address.host ?? "Playlist" }
        let playlist = Station(name: name, url: address.absoluteString, format: "Playlist", bitrate: nil,
                               foundOn: address.absoluteString)
        return Favourites.canSave(playlist) ? playlist : nil
    }

    var address: URL? {
        switch kind {
        case .streamAddress, .foundOn: return StreamPreview.address(value)
        default: return nil
        }
    }

    var server: URL? {
        guard kind == .streamAddress || foundOnIsStream, let address,
              var parts = URLComponents(url: address, resolvingAgainstBaseURL: false) else { return nil }
        parts.user = nil
        parts.password = nil
        parts.path = "/"
        parts.query = nil
        parts.fragment = nil
        return parts.url
    }

    var enterCommand: DetailTable.Command? {
        guard let address else { return nil }
        if playlistStation != nil { return .savePlaylist }
        guard foundOnIsStream else { return .search }
        guard let server, server.absoluteString != address.absoluteString else { return nil }
        return .scanServer
    }

    static func rows(for station: Station?, selectedCount: Int) -> [DetailRow] {
        guard let station else { return [] }
        var rows = [
            DetailRow(kind: .streamAddress, label: station.isTrack == true ? "Track address" : "Stream address", value: station.url,
                      playlistStation: station.format == "HLS" ? station : nil),
            DetailRow(kind: .foundOn, label: "Found on", value: station.foundOn,
                      foundOnIsStream: station.foundOn == station.url),
            DetailRow(kind: .station, label: station.isTrack == true ? "Track" : "Station", value: station.name),
            DetailRow(kind: .format, label: "Format", value: station.format),
            DetailRow(kind: .bitrate, label: "Bitrate", value: station.bitrate.map { "\($0) kbps" } ?? "not reported")
        ]
        if let count = station.listeners {
            rows.append(DetailRow(kind: .listeners, label: "Listeners at scan", value: String(count)))
        }
        if let title = station.scanTitle { rows.append(DetailRow(kind: .scanTitle, label: "Playing", value: title)) }
        if let date = station.datePublishedLabel { rows.append(DetailRow(kind: .datePublished, label: "Date published", value: date)) }
        if let duration = station.episodeDurationLabel { rows.append(DetailRow(kind: .duration, label: "Duration", value: duration)) }
        if let notes = station.receiverNotes { rows.append(DetailRow(kind: .comment, label: "Receiver notes", value: notes)) }
        if let comment = station.podcastComment { rows.append(DetailRow(kind: .comment, label: "Comment", value: comment)) }
        if let date = station.dateModifiedLabel { rows.append(DetailRow(kind: .dateModified, label: "Date modified", value: date)) }
        if let size = station.fileSizeLabel { rows.append(DetailRow(kind: .fileSize, label: "File size", value: size)) }
        if selectedCount > 1 {
            let kind = station.isTrack == true ? "tracks" : "streams"
            rows.append(DetailRow(kind: .selection, label: "Selection", value: "Details for the first of \(selectedCount) \(kind)"))
        }
        return rows
    }
}

final class DetailTable: NSTableView, NSTableViewDataSource, NSTableViewDelegate {
    enum Command { case search, openBrowser, copy, scanServer, savePlaylist, review, addPlaylist }
    private(set) var rows: [DetailRow] = []
    var canSearch = true
    var onCommand: ((Command, DetailRow) -> Void)?
    var actionMenu: (() -> NSMenu?)?
    var selectedDetail: DetailRow? { rows.indices.contains(selectedRow) ? rows[selectedRow] : nil }
    override var acceptsFirstResponder: Bool { !rows.isEmpty && super.acceptsFirstResponder }

    func configure() {
        headerView = nil
        usesAlternatingRowBackgroundColors = true
        allowsMultipleSelection = false
        allowsEmptySelection = false
        columnAutoresizingStyle = .firstColumnOnlyAutoresizingStyle
        let column = NSTableColumn(identifier: NSUserInterfaceItemIdentifier("Detail"))
        column.title = "Detail"
        column.width = 630
        column.resizingMask = .autoresizingMask
        addTableColumn(column)
        dataSource = self
        delegate = self
        target = self
        doubleAction = #selector(activateSelected)
    }

    func showRows(_ next: [DetailRow]) {
        guard rows != next else { return }
        let previous = selectedDetail?.kind
        rows = next
        reloadData()
        if !rows.isEmpty {
            let index = rows.firstIndex { $0.kind == previous } ?? 0
            selectRowIndexes(IndexSet(integer: index), byExtendingSelection: false)
            scrollRowToVisible(index)
        }
    }

    func numberOfRows(in tableView: NSTableView) -> Int { rows.count }

    func tableView(_ tableView: NSTableView, viewFor tableColumn: NSTableColumn?, row: Int) -> NSView? {
        guard rows.indices.contains(row) else { return nil }
        let text = rows[row].preview
        let cell = NSTextField(labelWithString: text)
        cell.lineBreakMode = .byTruncatingMiddle
        cell.toolTip = text
        return cell
    }

    @objc func copy(_ sender: Any?) {
        if let selectedDetail { onCommand?(.copy, selectedDetail) }
    }

    @objc private func activateSelected() {
        if canSearch, let selectedDetail, let command = selectedDetail.enterCommand { onCommand?(command, selectedDetail) }
    }

    override func keyDown(with event: NSEvent) {
        let flags = event.modifierFlags.intersection([.control, .option, .shift, .command])
        if flags.isEmpty, event.keyCode == kVK_F4, let selectedDetail {
            onCommand?(.review, selectedDetail)
            return
        }
        if event.keyCode == kVK_Return || event.keyCode == kVK_ANSI_KeypadEnter {
            if flags.isEmpty { activateSelected(); return }
            if flags == [.option, .shift], let selectedDetail, selectedDetail.sourcePlaylist != nil {
                onCommand?(.addPlaylist, selectedDetail)
                return
            }
            if flags == .shift {
                if canSearch, let selectedDetail, selectedDetail.kind == .streamAddress, selectedDetail.server != nil {
                    onCommand?(.scanServer, selectedDetail)
                }
                return
            }
            if flags == .option, let selectedDetail, selectedDetail.address != nil {
                onCommand?(.openBrowser, selectedDetail)
                return
            }
        }
        super.keyDown(with: event)
    }

    override func menu(for event: NSEvent) -> NSMenu? {
        let index = row(at: convert(event.locationInWindow, from: nil))
        guard rows.indices.contains(index) else { return nil }
        if index != selectedRow { selectRowIndexes(IndexSet(integer: index), byExtendingSelection: false) }
        return actionMenu?()
    }

    override func accessibilityPerformShowMenu() -> Bool {
        guard selectedRow >= 0, let menu = actionMenu?() else { return false }
        let cell = rect(ofRow: selectedRow)
        menu.popUp(positioning: nil, at: NSPoint(x: cell.minX + 4, y: cell.maxY), in: self)
        return true
    }
}
