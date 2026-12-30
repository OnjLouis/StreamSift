import AppKit
import Carbon.HIToolbox
import UniformTypeIdentifiers

let functionOne = String(UnicodeScalar(NSF1FunctionKey)!)
let functionFour = String(UnicodeScalar(NSF4FunctionKey)!)

extension AppearanceChoice {
    var appKitAppearance: NSAppearance? {
        switch self {
        case .system: return nil
        case .light: return NSAppearance(named: .aqua)
        case .dark: return NSAppearance(named: .darkAqua)
        }
    }
}

func label(_ title: String, for view: NSView, hint: String) {
    view.setAccessibilityLabel(title)
    view.setAccessibilityHelp(hint)
}

func scroll(_ document: NSView) -> NSScrollView {
    let view = NSScrollView()
    view.borderType = .bezelBorder
    view.hasVerticalScroller = true
    view.documentView = document
    return view
}

func readOnlyText(_ title: String, hint: String) -> NSTextView {
    let view = NSTextView(frame: NSRect(x: 0, y: 0, width: 400, height: 100))
    view.isEditable = false
    view.isSelectable = true
    view.isHorizontallyResizable = false
    view.isVerticallyResizable = true
    view.autoresizingMask = [.width]
    view.textContainer?.widthTracksTextView = true
    view.textContainerInset = NSSize(width: 6, height: 5)
    view.font = .systemFont(ofSize: NSFont.systemFontSize)
    label(title, for: view, hint: hint)
    return view
}

class KeyboardWindow: NSWindow {
    var help: (() -> Void)?
    var updates: (() -> Void)?
    var project: (() -> Void)?
    var goUp: (() -> Bool)?
    var cancel: (() -> Bool)?
    var findResult: ((Bool) -> Bool)?
    var refresh: (() -> Void)?
    var focusDetails: (() -> Void)?
    var playerKey: ((Int, NSEvent.ModifierFlags) -> Bool)?
    var keyOrder: (() -> [NSView])?

    // A menu key equivalent can arrive before sendEvent, especially in sheets.
    override func performKeyEquivalent(with event: NSEvent) -> Bool {
        if attachedSheet == nil, (firstResponder as? PlaybackKeyField)?.capture(event) == true { return true }
        if event.modifierFlags.intersection([.control, .option, .shift, .command]) == .command,
           event.charactersIgnoringModifiers == "3", let focusDetails, attachedSheet == nil {
            focusDetails()
            return true
        }
        if event.modifierFlags.intersection([.control, .option, .shift, .command]) == .command,
           event.charactersIgnoringModifiers == "r", let refresh, sheetParent != nil {
            if !event.isARepeat && attachedSheet == nil { refresh() }
            return true
        }
        if Int(event.keyCode) == kVK_F1,
           event.modifierFlags.intersection([.control, .option, .shift, .command]).isEmpty,
           let help {
            if attachedSheet == nil { help() }
            return true
        }
        return super.performKeyEquivalent(with: event)
    }

    func enableControlHelp(manual: (() -> Void)? = nil) {
        help = { [weak self] in
            guard let self, self.attachedSheet == nil, let control = self.helpControl,
                  let text = control.accessibilityHelp(), !text.isEmpty else { return }
            let title = control.accessibilityLabel() ?? (control as? NSButton)?.title ?? self.title
            HelpPanel(title: title + " Help", text: text, manual: manual, isHelp: true).present(on: self)
        }
    }

    var helpControl: NSView? {
        func owner(_ candidate: NSView?) -> NSView? {
            var view = candidate
            while let current = view, current.window === self {
                if current.accessibilityHelp()?.isEmpty == false { return current }
                view = current.superview
            }
            return nil
        }
        return owner(focusedView) ?? owner(NSApp.accessibilityFocusedUIElement as? NSView)
    }

    override func sendEvent(_ event: NSEvent) {
        if event.type == .keyDown {
            if attachedSheet == nil, (firstResponder as? PlaybackKeyField)?.capture(event) == true { return }
            let flags = event.modifierFlags.intersection([.control, .option, .shift, .command])
            if playerKey?(Int(event.keyCode), flags) == true { return }
            switch (Int(event.keyCode), flags) {
            case (kVK_F1, []): if let help { help(); return }
            case (kVK_F1, .shift): if let updates { updates(); return }
            case (kVK_F1, .command), (kVK_F1, .control): if let project { project(); return }
            case (kVK_Delete, []): if goUp?() == true { return }
            case (kVK_Escape, []): if cancel?() == true { return }
            case (kVK_F3, []), (kVK_F3, .shift): if findResult?(flags == .shift) == true { return }
            case (kVK_F5, []):
                if let refresh {
                    if !event.isARepeat { refresh() }
                    return
                }
            case (kVK_Tab, []), (kVK_Tab, .shift):
                if let controls = keyOrder?(), !controls.isEmpty {
                    let reverse = flags == .shift
                    let index = controls.firstIndex { $0 === focusedView }
                    let next = index.map { ($0 + (reverse ? controls.count - 1 : 1)) % controls.count } ??
                        (reverse ? controls.count - 1 : 0)
                    makeFirstResponder(controls[next])
                    return
                }
            default: break
            }
        }
        super.sendEvent(event)
    }

    var focusedView: NSView? {
        if let fieldEditor = firstResponder as? NSTextView, fieldEditor.isFieldEditor {
            return fieldEditor.delegate as? NSView
        }
        return firstResponder as? NSView
    }
}

final class SettingsTabs: NSTabView {
    override var acceptsFirstResponder: Bool { true }

    override func keyDown(with event: NSEvent) {
        let flags = event.modifierFlags.intersection([.control, .option, .shift, .command])
        guard flags.isEmpty, event.keyCode == kVK_LeftArrow || event.keyCode == kVK_RightArrow else {
            super.keyDown(with: event)
            return
        }
        let current = selectedTabViewItem.map(indexOfTabViewItem) ?? 0
        let step = event.keyCode == kVK_LeftArrow ? -1 : 1
        selectTabViewItem(at: (current + numberOfTabViewItems + step) % numberOfTabViewItems)
    }
}

enum FileResultColumn: String, CaseIterable {
    case name = "Stream", format, size, dateModified, duration, datePublished

    var title: String {
        switch self {
        case .name: return "Name"
        case .format: return "Format"
        case .size: return "Size"
        case .dateModified: return "Date modified"
        case .duration: return "Duration"
        case .datePublished: return "Date published"
        }
    }

    var width: CGFloat {
        switch self {
        case .name: return 630
        case .format: return 86
        case .size: return 94
        case .dateModified, .datePublished: return 183
        case .duration: return 76
        }
    }

    func value(for station: Station, named name: String) -> String {
        switch self {
        case .name: return name
        case .format: return station.format
        case .size: return station.isTrack == true ? station.fileSizeLabel ?? "Not listed" : ""
        case .dateModified: return station.isTrack == true ? station.dateModifiedLabel ?? "Not listed" : ""
        case .duration: return station.episodeDurationLabel ?? "Not listed"
        case .datePublished: return station.datePublishedLabel ?? "Not listed"
        }
    }

    static func reviewLine(for station: Station, named name: String) -> String {
        if station.format == "Playlist" { return "Playlist: \(name)" }
        let size = Self.size.value(for: station, named: name)
        if station.isPodcastEpisode == true {
            let duration = Self.duration.value(for: station, named: name)
            let published = Self.datePublished.value(for: station, named: name)
            return "\(name), \(station.format), Size \(size), Duration \(duration), Date published \(published)"
        }
        let modified = Self.dateModified.value(for: station, named: name)
        return "\(name), \(station.format), Size \(size), Date modified \(modified)"
    }
}

final class FavouritePlaylistTable: NSTableView {
    var deletePlaylist: (() -> Void)?
    var actionMenu: (() -> NSMenu)?

    override func keyDown(with event: NSEvent) {
        let flags = event.modifierFlags.intersection([.control, .option, .shift, .command])
        if flags.isEmpty && [kVK_Delete, kVK_ForwardDelete].contains(Int(event.keyCode)) {
            deletePlaylist?()
            return
        }
        super.keyDown(with: event)
    }

    override func menu(for event: NSEvent) -> NSMenu? {
        let index = row(at: convert(event.locationInWindow, from: nil))
        if index >= 0 { selectRowIndexes(IndexSet(integer: index), byExtendingSelection: false) }
        return actionMenu?()
    }

    override func accessibilityPerformShowMenu() -> Bool {
        guard selectedRow >= 0, let menu = actionMenu?() else { return false }
        let cell = rect(ofRow: selectedRow)
        menu.popUp(positioning: nil, at: NSPoint(x: cell.minX + 4, y: cell.maxY), in: self)
        return true
    }
}

@MainActor final class FolderTable: NSTableView, NSTableViewDataSource, NSTableViewDelegate {
    var entries: [MediaFolder] = []
    var open: ((Int) -> Void)?
    func configure() {
        headerView = nil
        addTableColumn(NSTableColumn(identifier: NSUserInterfaceItemIdentifier("Folder")))
        columnAutoresizingStyle = .lastColumnOnlyAutoresizingStyle
        rowHeight = 24
        dataSource = self
        delegate = self
        target = self
        doubleAction = #selector(enter)
        setAccessibilityLabel("Folders")
        setAccessibilityHelp("Command+Shift+B focuses folders. Return opens a folder and Delete goes up one level.")
    }
    @objc private func enter() { if entries.indices.contains(selectedRow) { open?(selectedRow) } }
    override func keyDown(with event: NSEvent) {
        if [kVK_Return, kVK_ANSI_KeypadEnter].contains(Int(event.keyCode)) { enter(); return }
        super.keyDown(with: event)
    }
    func numberOfRows(in tableView: NSTableView) -> Int { entries.count }
    func tableView(_ tableView: NSTableView, typeSelectStringFor column: NSTableColumn?, row: Int) -> String? { entries[row].name }
    func tableView(_ tableView: NSTableView, viewFor column: NSTableColumn?, row: Int) -> NSView? {
        let folder = entries[row]
        let view = NSTableCellView()
        let icon = NSImageView(image: NSImage(systemSymbolName: folder.up ? "arrow.up" : "folder.fill", accessibilityDescription: nil) ?? NSImage())
        icon.contentTintColor = .controlAccentColor
        let label = NSTextField(labelWithString: folder.name)
        label.lineBreakMode = .byTruncatingMiddle
        view.imageView = icon
        view.textField = label
        view.addSubview(icon)
        view.addSubview(label)
        icon.translatesAutoresizingMaskIntoConstraints = false
        label.translatesAutoresizingMaskIntoConstraints = false
        NSLayoutConstraint.activate([icon.leadingAnchor.constraint(equalTo: view.leadingAnchor, constant: 3),
            icon.centerYAnchor.constraint(equalTo: view.centerYAnchor), icon.widthAnchor.constraint(equalToConstant: 20),
            label.leadingAnchor.constraint(equalTo: icon.trailingAnchor, constant: 6),
            label.centerYAnchor.constraint(equalTo: view.centerYAnchor), label.trailingAnchor.constraint(equalTo: view.trailingAnchor)])
        view.setAccessibilityLabel(folder.up ? folder.name : folder.name + ", folder")
        return view
    }
}

final class StreamTable: NSTableView {
    var copyAddress: (() -> Void)?
    var openPlayer: (() -> Void)?
    var previewStream: (() -> Void)?
    var openBrowser: (() -> Void)?
    var reviewLine: (() -> Void)?
    var actionMenu: (() -> NSMenu?)?
    var didSelectAll: (() -> Void)?
    var removeFavourites: (() -> Bool)?
    var hasStreams = false
    private(set) var showsFileColumns = false

    private(set) var showsPodcastColumns = false

    func setFileColumns(_ show: Bool, podcasts: Bool = false) {
        guard show != showsFileColumns || podcasts != showsPodcastColumns,
              let name = tableColumns.first else { return }
        showsFileColumns = show
        showsPodcastColumns = podcasts
        name.title = show ? FileResultColumn.name.title : "Stream"
        for column in tableColumns.dropFirst() { removeTableColumn(column) }
        if show {
            let fields: [FileResultColumn] = podcasts ? [.format, .size, .duration, .datePublished] : [.format, .size, .dateModified]
            for field in fields {
                let column = NSTableColumn(identifier: NSUserInterfaceItemIdentifier(field.rawValue))
                column.title = field.title
                column.width = field.width
                column.resizingMask = .userResizingMask
                addTableColumn(column)
            }
        }
        if let scroll = enclosingScrollView {
            scroll.hasHorizontalScroller = show
            let metadataWidth = tableColumns.dropFirst().reduce(CGFloat.zero) { $0 + $1.width }
            name.width = max(name.minWidth, scroll.contentSize.width - metadataWidth - intercellSpacing.width * CGFloat(numberOfColumns))
        }
    }

    override var acceptsFirstResponder: Bool { hasStreams && super.acceptsFirstResponder }

    @objc func copy(_ sender: Any?) { if selectedRow >= 0 { copyAddress?() } }

    override func selectAll(_ sender: Any?) {
        super.selectAll(sender)
        if selectedRow >= 0 { didSelectAll?() }
    }

    override func keyDown(with event: NSEvent) {
        let flags = event.modifierFlags.intersection([.control, .option, .shift, .command])
        if flags.isEmpty, selectedRow >= 0,
           [kVK_Delete, kVK_ForwardDelete].contains(Int(event.keyCode)),
           removeFavourites?() == true { return }
        if flags.isEmpty, event.keyCode == kVK_F4, selectedRow >= 0 {
            reviewLine?()
            return
        }
        if selectedRow >= 0 && (event.keyCode == kVK_Return || event.keyCode == kVK_ANSI_KeypadEnter) {
            if flags == .shift { openPlayer?(); return }
            if flags == .option { openBrowser?(); return }
            if flags.isEmpty { previewStream?(); return }
        }
        super.keyDown(with: event)
    }

    override func menu(for event: NSEvent) -> NSMenu? {
        let index = row(at: convert(event.locationInWindow, from: nil))
        if index >= 0, !selectedRowIndexes.contains(index) {
            selectRowIndexes(IndexSet(integer: index), byExtendingSelection: false)
        }
        return selectedRow >= 0 ? actionMenu?() : nil
    }

    // VoiceOver's Show Menu action should open the native result menu.
    override func accessibilityPerformShowMenu() -> Bool {
        guard selectedRow >= 0, let menu = actionMenu?() else { return false }
        let cell = rect(ofRow: selectedRow)
        menu.popUp(positioning: nil, at: NSPoint(x: cell.minX + 4, y: cell.maxY), in: self)
        return true
    }
}

@MainActor final class HelpPanel: NSObject {
    private let panel: KeyboardWindow
    private let body: NSTextView
    private let manual: (() -> Void)?
    private var reviewHelpManual: (() -> Void)?

    init(title: String, text: String, bodyLabel: String = "Help text", manual: (() -> Void)? = nil, isHelp: Bool = false) {
        self.manual = manual
        panel = KeyboardWindow(contentRect: NSRect(x: 0, y: 0, width: isHelp ? 620 : 480, height: isHelp ? 320 : 205),
                               styleMask: [.titled, .resizable], backing: .buffered, defer: false)
        body = readOnlyText(bodyLabel, hint: "Read or copy this text. Escape closes.")
        super.init()
        panel.title = title
        body.string = isHelp ? ContextGuide.helpLines(text) : text
        panel.initialFirstResponder = body
        let open = NSButton(title: "Open Manual", target: self, action: #selector(openManual))
        let close = NSButton(title: "Close", target: self, action: #selector(closePanel))
        open.setAccessibilityHelp("Open the full StreamSift manual.")
        close.setAccessibilityHelp("Escape. Return to the previous control.")
        panel.cancel = { [weak self] in self?.closePanel(); return true }
        let box = scroll(body)
        let buttons = NSStackView(views: manual == nil ? [close] : [open, close])
        let content = NSStackView(views: [box, buttons])
        content.orientation = .vertical
        content.alignment = .trailing
        content.edgeInsets = NSEdgeInsets(top: 14, left: 14, bottom: 14, right: 14)
        panel.contentView = content
        box.widthAnchor.constraint(equalTo: content.widthAnchor, constant: -28).isActive = true
        box.setContentHuggingPriority(.defaultLow, for: .vertical)
        body.nextKeyView = manual == nil ? close : open
        open.nextKeyView = close
        close.nextKeyView = body
        let order = manual == nil ? [body, close] as [NSView] : [body, open, close]
        panel.keyOrder = { order }
    }

    func present(on parent: NSWindow, over review: NSWindow? = nil) {
        let focusOwner = review ?? parent
        let old = (focusOwner as? KeyboardWindow)?.focusedView ?? focusOwner.firstResponder
        let completion: (NSApplication.ModalResponse) -> Void = { [self] response in
            if let old, focusOwner.firstResponder !== old { focusOwner.makeFirstResponder(old) }
            if response == .OK { manual?() }
        }
        if review != nil { parent.beginCriticalSheet(panel, completionHandler: completion) }
        else { parent.beginSheet(panel, completionHandler: completion) }
        panel.makeFirstResponder(body)
        body.setSelectedRange(NSRange(location: 0, length: 0))
    }

    func enableReviewHelp(manual: @escaping () -> Void) {
        reviewHelpManual = manual
        body.setAccessibilityHelp(ContextGuide.reviewText)
        panel.help = { [weak self] in self?.showReviewHelp() }
    }

    func showReviewHelp() {
        guard panel.isKeyWindow, let parent = panel.sheetParent, let manual = reviewHelpManual else { return }
        let reading = panel.firstResponder === body
        HelpPanel(title: reading ? "Review Text Help" : "Close Help",
                  text: reading ? ContextGuide.reviewText : ContextGuide.reviewClose, manual: manual, isHelp: true)
            .present(on: parent, over: panel)
    }

    @objc private func closePanel() { panel.sheetParent?.endSheet(panel, returnCode: .cancel) }
    @objc private func openManual() { panel.sheetParent?.endSheet(panel, returnCode: .OK) }
}

@MainActor final class PreferencesWindow: NSObject, NSWindowDelegate {
    let window: KeyboardWindow
    private let tabs = SettingsTabs()
    private let appearance = NSPopUpButton()
    private let sounds = NSButton(checkboxWithTitle: "Search sounds", target: nil, action: nil)
    private let output = NSPopUpButton()
    private let skipBack = NSPopUpButton()
    private let skipForward = NSPopUpButton()
    private let volume = NSSlider()
    private let percent = NSTextField(labelWithString: "")
    private var outputs = ReceiverDevice.outputs()
    private let builtIn = NSPopUpButton()
    private let resume = NSButton(checkboxWithTitle: "Resume playback when StreamSift starts", target: nil, action: nil)
    private var keyFields: [PlaybackKeyField] = []
    private let closeToMenuBar = NSButton(checkboxWithTitle: "Keep running in the menu bar when closed", target: nil, action: nil)
    private let mediaPlayer = NSPopUpButton()
    private let choosePlayer = NSButton(title: "Choose Player...", target: nil, action: nil)
    private var customPlayerPath: String?
    private let updates = NSButton(checkboxWithTitle: "Check for updates at startup", target: nil, action: nil)
    private let silentUpdates = NSButton(checkboxWithTitle: "Install updates silently", target: nil, action: nil)
    private let recordingFormat = NSPopUpButton()
    private let silence = NSPopUpButton()
    private let recordingFolder = NSTextField()
    private let folder = NSTextField()
    private let current: Preferences
    private let changeFolder: (NSWindow, Bool, @escaping (URL) -> Void) -> Void
    private let syncFavourites: (NSWindow) -> Void
    private let apply: (Preferences) -> Bool
    private let manual: () -> Void
    private let soundsHint = "Play sounds when a search starts, succeeds or fails."
    private let folderHint = "Choose a shared folder for saved playlists and automatic favourites sync."
    private let playerHint = "Choose what plays a result when you press Return. Automatic uses your default playlist app when available. Use Choose Player to find an application manually."
    private let updateHint = "Check at startup. Shift+F1 checks now."
    private let silentUpdateHint = "Install a verified update without asking after a startup check. StreamSift reopens automatically. This requires startup checks."

    init(current: Preferences, currentFolder: URL, manual: @escaping () -> Void,
         changeFolder: @escaping (NSWindow, Bool, @escaping (URL) -> Void) -> Void, syncFavourites: @escaping (NSWindow) -> Void,
         apply: @escaping (Preferences) -> Bool) {
        self.current = current
        self.manual = manual
        self.apply = apply
        self.changeFolder = changeFolder
        self.syncFavourites = syncFavourites
        window = KeyboardWindow(contentRect: NSRect(x: 0, y: 0, width: 600, height: 415),
                                styleMask: [.titled, .closable], backing: .buffered, defer: false)
        super.init()
        window.title = "StreamSift Settings"
        window.isReleasedWhenClosed = false
        window.cancel = { [weak self] in self?.window.performClose(nil); return true }
        window.help = { [weak self] in self?.showHelp() }
        for choice in AppearanceChoice.allCases {
            appearance.addItem(withTitle: choice.title)
            appearance.item(withTitle: choice.title)?.representedObject = choice.rawValue
        }
        appearance.selectItem(withTitle: current.appearance.title)
        label("Appearance", for: appearance, hint: "System follows your Mac's appearance. Light and Dark use that appearance in StreamSift.")
        sounds.state = current.sounds ? .on : .off
        builtIn.addItems(withTitles: ["External player", "StreamSift for radio receivers only", "StreamSift for all audio"])
        builtIn.selectItem(at: current.internalAudio ? 2 : current.builtInReceivers ? 1 : 0)
        label("Playback", for: builtIn, hint: "Choose what plays in StreamSift. Command P opens Now Playing.")
        resume.state = current.resumeAudio ? .on : .off
        label("Resume playback when StreamSift starts", for: resume, hint: "Reconnect live or resume the last file if you quit during playback.")
        if !outputs.contains(where: { $0.id == current.receiverDevice }) {
            outputs.append(ReceiverDevice(id: current.receiverDevice, name: "Saved device (unavailable)"))
        }
        for device in outputs {
            let name = output.itemTitles.contains(device.name) ? "\(device.name) (\(output.numberOfItems + 1))" : device.name
            output.addItem(withTitle: name)
        }
        output.selectItem(at: outputs.firstIndex(where: { $0.id == current.receiverDevice }) ?? 0)
        output.widthAnchor.constraint(lessThanOrEqualToConstant: 380).isActive = true
        output.setContentCompressionResistancePriority(.defaultLow, for: .horizontal)
        label("Playback output device", for: output, hint: "Choose a sound card for the built-in player.")
        volume.minValue = 0
        volume.maxValue = 100
        volume.integerValue = current.receiverVolume
        volume.widthAnchor.constraint(equalToConstant: 240).isActive = true
        volume.target = self
        volume.action = #selector(volumeChanged)
        volumeChanged()
        label("Playback volume", for: volume, hint: "Command Up or Down during playback. Recordings keep their original level.")
        builtIn.target = self
        builtIn.action = #selector(playerChanged)
        playerChanged()
        closeToMenuBar.state = current.closeToMenuBar ? .on : .off
        label("Keep running in the menu bar when closed", for: closeToMenuBar,
              hint: "Command+W keeps playback running in the menu bar. Command+Q quits.")
        customPlayerPath = current.customPlayerPath
        let choices = MediaPlayerChoice.choices(customPath: customPlayerPath)
        mediaPlayer.addItems(withTitles: choices.map(playerLabel))
        mediaPlayer.selectItem(at: choices.firstIndex(of: current.mediaPlayer) ?? 0)
        updates.state = current.startupUpdates ? .on : .off
        updates.target = self
        updates.action = #selector(updateStartupOptions)
        silentUpdates.state = current.installUpdatesSilently ? .on : .off
        updateStartupOptions()
        folder.stringValue = currentFolder.path
        folder.isBezeled = true
        folder.isEditable = false
        folder.isSelectable = true
        folder.setContentCompressionResistancePriority(.defaultLow, for: .horizontal)
        label("Search sounds", for: sounds, hint: soundsHint)
        label("Check for updates at startup", for: updates, hint: updateHint)
        label("Install updates silently", for: silentUpdates, hint: silentUpdateHint)
        label("Playlists and Favourites Folder", for: folder, hint: "Read the current folder for playlists and favourites.")
        label("Media player", for: mediaPlayer, hint: playerHint)
        choosePlayer.target = self
        choosePlayer.action = #selector(browsePlayer)
        label("Choose Player", for: choosePlayer, hint: "Select an application that can open an M3U8 playlist. This choice is used only by StreamSift.")
        let playerLabel = NSTextField(labelWithString: "Media player:")
        playerLabel.setAccessibilityServesAsTitleForUIElements([mediaPlayer])
        let playerRow = NSStackView(views: [playerLabel, mediaPlayer, choosePlayer])
        playerRow.alignment = .centerY
        let browse = NSButton(title: "Choose Playlists and Favourites Folder...", target: self, action: #selector(browseFolder))
        let reset = NSButton(title: "Use Default Folder", target: self, action: #selector(defaultFolder))
        label("Choose Playlists and Favourites Folder", for: browse, hint: folderHint)
        label("Use Default Folder", for: reset, hint: "Use the StreamSift folder inside Music and turn off automatic favourites sync.")
        let folderLabel = NSTextField(labelWithString: "Folder:")
        folderLabel.setAccessibilityServesAsTitleForUIElements([folder])
        let row = NSStackView(views: [folderLabel, folder])
        let sync = NSButton(title: "Sync Favourites Now", target: self, action: #selector(startSync))
        label("Sync Favourites Now", for: sync, hint: "Exchange changes with other devices using the shared folder.")
        let appearanceLabel = NSTextField(labelWithString: "Appearance:")
        appearanceLabel.setAccessibilityServesAsTitleForUIElements([appearance])
        let appearanceRow = NSStackView(views: [appearanceLabel, appearance])
        appearanceRow.alignment = .centerY
        let outputRow = NSStackView(views: [NSTextField(labelWithString: "Output device:"), output])
        let volumeRow = NSStackView(views: [NSTextField(labelWithString: "Playback volume:"), volume, percent])
        let playbackRow = NSStackView(views: [NSTextField(labelWithString: "Playback:"), builtIn])
        for (menu, name, value) in [(skipBack, "Skip back", current.skipBack), (skipForward, "Skip forward", current.skipForward)] {
            menu.addItems(withTitles: Preferences.skipIntervals.map { "\($0) seconds" })
            menu.selectItem(at: Preferences.skipIntervals.firstIndex(of: value)!)
            label(name, for: menu, hint: "Choose the skip interval for files and podcasts in Now Playing.")
        }
        let skips = NSStackView(views: [NSTextField(labelWithString: "Skip back:"), skipBack,
                                        NSTextField(labelWithString: "Skip forward:"), skipForward])
        let general = NSStackView(views: [sounds, playerRow, playbackRow, outputRow, volumeRow, resume, appearanceRow, closeToMenuBar, skips])
        general.orientation = .vertical
        general.alignment = .leading
        general.edgeInsets = NSEdgeInsets(top: 15, left: 15, bottom: 15, right: 15)
        recordingFormat.addItems(withTitles: Preferences.recordingFormats)
        recordingFormat.selectItem(withTitle: current.recordingFormat)
        label("Recording format", for: recordingFormat, hint: "WAV and FLAC keep the original quality. MP3 and Opus save space.")
        recordingFolder.stringValue = current.recordingFolder ?? Preferences.defaultFolder.path
        recordingFolder.isEditable = false
        recordingFolder.isSelectable = true
        recordingFolder.setContentCompressionResistancePriority(.defaultLow, for: .horizontal)
        label("Recording folder", for: recordingFolder, hint: "Where new recordings are saved, independently of playlists and favourites.")
        let chooseRecording = NSButton(title: "Choose Recording Folder...", target: self, action: #selector(browseRecording))
        let resetRecording = NSButton(title: "Use Default Recording Folder", target: self, action: #selector(defaultRecording))
        label("Choose Recording Folder", for: chooseRecording, hint: "Choose a folder for new recordings.")
        label("Use Default Recording Folder", for: resetRecording, hint: "Save new recordings in the StreamSift folder inside Music.")
        let recordingRow = NSStackView(views: [NSTextField(labelWithString: "Folder:"), recordingFolder])
        let formatRow = NSStackView(views: [NSTextField(labelWithString: "Format:"), recordingFormat])
        let note = NSTextField(wrappingLabelWithString: "Changes apply to your next recording. WAV works on its own. FLAC, MP3 and Opus need FFmpeg.")
        silence.addItems(withTitles: Preferences.silenceLevels.map { $0 == 0 ? "Off" : "\($0) dBFS" })
        silence.selectItem(at: Preferences.silenceLevels.firstIndex(of: current.skipSilenceDb) ?? 0)
        label("Skip silence", for: silence, hint: "Off records continuously. Try minus 60 dBFS with squelch. A level closer to zero cuts more sound, including quiet speech. Playback volume has no effect.")
        let silenceRow = NSStackView(views: [NSTextField(labelWithString: "Skip silence:"), silence])
        let recording = NSStackView(views: [formatRow, recordingRow, chooseRecording, resetRecording, silenceRow, note])
        recording.orientation = .vertical
        recording.alignment = .leading
        recording.edgeInsets = general.edgeInsets
        recordingRow.widthAnchor.constraint(equalTo: recording.widthAnchor, constant: -30).isActive = true
        note.widthAnchor.constraint(equalTo: recordingRow.widthAnchor).isActive = true
        let playlists = NSStackView(views: [row, browse, reset, sync])
        playlists.orientation = .vertical
        playlists.alignment = .leading
        playlists.edgeInsets = general.edgeInsets
        row.widthAnchor.constraint(equalTo: playlists.widthAnchor, constant: -30).isActive = true
        let updateNote = NSTextField(wrappingLabelWithString: "Available updates open a dialog. Silent installs reopen StreamSift automatically.")
        let updateStack = NSStackView(views: [updates, silentUpdates, updateNote])
        updateStack.orientation = .vertical
        updateStack.alignment = .leading
        updateStack.edgeInsets = general.edgeInsets
        let hotkeys = NSStackView()
        hotkeys.orientation = .vertical
        hotkeys.alignment = .leading
        hotkeys.edgeInsets = general.edgeInsets
        hotkeys.addArrangedSubview(NSTextField(labelWithString: "Press a shortcut in a field. Delete clears it."))
        for (index, name) in PlaybackKeys.names.enumerated() {
            let field = PlaybackKeyField()
            field.isEditable = false
            field.isSelectable = false
            field.focusRingType = .default
            field.setAccessibilityRole(.textField)
            field.stringValue = current.playerHotkeys.indices.contains(index) ? current.playerHotkeys[index] : PlaybackShortcut.unassigned
            label(name, for: field, hint: "Press a shortcut for use in any app. Use two modifiers with a key, or one with a function key. Delete clears. Tab moves on. Return saves. Escape cancels.")
            field.widthAnchor.constraint(equalToConstant: 340).isActive = true
            let caption = NSTextField(labelWithString: name)
            caption.widthAnchor.constraint(equalToConstant: 172).isActive = true
            caption.setAccessibilityElement(false)
            keyFields.append(field)
            hotkeys.addArrangedSubview(NSStackView(views: [caption, field]))
        }
        for (name, content) in [("General", general), ("Playlists and Favourites", playlists), ("Recording", recording), ("Updates", updateStack), ("Global hotkeys", hotkeys)] {
            let tab = NSTabViewItem(identifier: name)
            tab.label = name
            tab.view = content
            tabs.addTabViewItem(tab)
        }
        let ok = NSButton(title: "OK", target: self, action: #selector(accept))
        ok.keyEquivalent = "\r"
        let cancel = NSButton(title: "Cancel", target: self, action: #selector(dismiss))
        tabs.setAccessibilityHelp("Left and Right switch settings pages. Tab enters the page.")
        ok.setAccessibilityHelp("Return. Save settings and close.")
        cancel.setAccessibilityHelp("Escape. Close without saving pending changes.")
        let actions = NSStackView(views: [cancel, ok])
        let content = NSStackView(views: [tabs, actions])
        content.orientation = .vertical
        content.alignment = .trailing
        content.edgeInsets = NSEdgeInsets(top: 14, left: 14, bottom: 14, right: 14)
        tabs.widthAnchor.constraint(equalTo: content.widthAnchor, constant: -28).isActive = true
        window.contentView = content
        window.keyOrder = { [weak self, weak browse, weak reset, weak sync, weak chooseRecording, weak resetRecording, weak ok, weak cancel] in
            guard let self, let ok, let cancel else { return [] }
            switch tabs.selectedTabViewItem?.identifier as? String {
            case "Recording":
                let controls: [NSView?] = [tabs, recordingFormat, chooseRecording, resetRecording, silence, cancel, ok]
                return controls.compactMap { $0 }
            case "Global hotkeys": return [tabs] + keyFields.map { $0 as NSView } + [cancel, ok]
            case "Updates": return [tabs, updates] + (silentUpdates.isEnabled ? [silentUpdates] : []) + [cancel, ok]
            case "Playlists and Favourites":
                let controls: [NSView?] = [tabs, browse, reset, sync, cancel, ok]
                return controls.compactMap { $0 }
            default:
                var order: [NSView] = [tabs, sounds, mediaPlayer, choosePlayer, builtIn]
                if output.isEnabled { order += [output, volume, resume] }
                return order + [appearance, closeToMenuBar, skipBack, skipForward, cancel, ok]
            }
        }
        window.initialFirstResponder = tabs
        window.center()
    }

    @objc private func dismiss() { window.performClose(nil) }
    @objc private func volumeChanged() { percent.stringValue = "\(volume.integerValue)%" }
    @objc private func playerChanged() {
        output.isEnabled = builtIn.indexOfSelectedItem > 0
        resume.isEnabled = output.isEnabled
        volume.isEnabled = output.isEnabled
    }

    private func playerLabel(_ choice: MediaPlayerChoice) -> String {
        guard choice == .custom, let customPlayerPath else { return choice.title }
        return "Custom (\(choice.displayName(customPath: customPlayerPath)))"
    }

    @objc private func browsePlayer() {
        let panel = NSOpenPanel()
        panel.title = "Choose Player"
        panel.prompt = "Choose"
        panel.canChooseDirectories = false
        panel.allowedContentTypes = [.applicationBundle]
        panel.directoryURL = customPlayerPath.map { URL(fileURLWithPath: $0).deletingLastPathComponent() }
            ?? URL(fileURLWithPath: "/Applications", isDirectory: true)
        panel.beginSheetModal(for: window) { [weak self] response in
            guard let self, response == .OK else { return }
            guard let app = StreamPreview.customApplication(panel.url?.path) else {
                HelpPanel(title: "Choose Player", text: "Choose a media player application.", manual: manual).present(on: window)
                return
            }
            customPlayerPath = app.path
            let choices = MediaPlayerChoice.choices(customPath: customPlayerPath)
            let index = choices.firstIndex(of: .custom)!
            let title = playerLabel(.custom)
            if let item = mediaPlayer.item(at: index) { item.title = title }
            else { mediaPlayer.addItem(withTitle: title) }
            mediaPlayer.selectItem(at: index)
            window.makeFirstResponder(mediaPlayer)
        }
    }

    @objc private func browseRecording() {
        let panel = NSOpenPanel()
        panel.title = "Choose Recording Folder"
        panel.canChooseDirectories = true
        panel.canChooseFiles = false
        panel.canCreateDirectories = true
        panel.directoryURL = URL(fileURLWithPath: recordingFolder.stringValue, isDirectory: true)
        panel.beginSheetModal(for: window) { [weak self] result in
            if result == .OK, let url = panel.url { self?.recordingFolder.stringValue = url.path }
        }
    }

    @objc private func defaultRecording() {
        recordingFolder.stringValue = Preferences.defaultFolder.path
    }

    @objc private func browseFolder() {
        changeFolder(window, false) { [weak self] in self?.folder.stringValue = $0.path }
    }

    @objc private func defaultFolder() {
        changeFolder(window, true) { [weak self] in self?.folder.stringValue = $0.path }
    }

    @objc private func startSync() { syncFavourites(window) }

    @objc private func updateStartupOptions() { silentUpdates.isEnabled = updates.state == .on }

    func showKeyConflict(_ index: Int) {
        guard keyFields.indices.contains(index) else { return }
        tabs.selectTabViewItem(withIdentifier: "Global hotkeys")
        let field = keyFields[index]
        window.makeFirstResponder(field)
        let other = keyFields[..<index].firstIndex { $0.stringValue == field.stringValue }
        let reason = other.map { "is already assigned to \(PlaybackKeys.names[$0])" } ?? "is unavailable"
        HelpPanel(title: "Global Hotkeys", text: "\(field.stringValue) \(reason). Choose another shortcut for \(PlaybackKeys.names[index]) or press Delete to clear it.").present(on: window)
    }

    @objc private func accept() {
        let choices = MediaPlayerChoice.choices(customPath: customPlayerPath)
        let selected = choices.indices.contains(mediaPlayer.indexOfSelectedItem)
            ? choices[mediaPlayer.indexOfSelectedItem] : .automatic
        var chosen = current
        chosen.appearance = AppearanceChoice(rawValue: appearance.selectedItem?.representedObject as? String ?? "") ?? .system
        chosen.sounds = sounds.state == .on
        chosen.skipSilenceDb = Preferences.silenceLevels[silence.indexOfSelectedItem]
        chosen.recordingFormat = Preferences.recordingFormats[recordingFormat.indexOfSelectedItem]
        chosen.recordingFolder = recordingFolder.stringValue == Preferences.defaultFolder.path ? nil : recordingFolder.stringValue
        chosen.skipBack = Preferences.skipIntervals[skipBack.indexOfSelectedItem]
        chosen.skipForward = Preferences.skipIntervals[skipForward.indexOfSelectedItem]
        chosen.receiverVolume = volume.integerValue
        chosen.receiverDevice = outputs[output.indexOfSelectedItem].id
        chosen.builtInReceivers = builtIn.indexOfSelectedItem > 0
        chosen.internalAudio = builtIn.indexOfSelectedItem == 2
        chosen.resumeAudio = resume.state == .on
        chosen.playerHotkeys = keyFields.map(\.stringValue)
        chosen.closeToMenuBar = closeToMenuBar.state == .on
        chosen.startupUpdates = updates.state == .on
        chosen.installUpdatesSilently = silentUpdates.state == .on
        chosen.mediaPlayer = selected
        chosen.customPlayerPath = customPlayerPath
        if apply(chosen) { dismiss() }
    }

    func showHelp() {
        guard window.attachedSheet == nil else { return }
        let focused = window.helpControl
        let contents = focused?.accessibilityHelp().flatMap { $0.isEmpty ? nil : $0 } ??
            "Set up search options, playback, the playlist folder and update checks."
        HelpPanel(title: focused?.accessibilityLabel() ?? "Settings Help", text: contents, manual: manual, isHelp: true).present(on: window)
    }
}
