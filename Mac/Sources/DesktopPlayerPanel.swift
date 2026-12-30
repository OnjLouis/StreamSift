import AppKit
import Carbon.HIToolbox

@MainActor private final class SpectrumView: NSView {
    var levels = Data()
    var source: (() -> FMReceiverSession?)?
    private var animation: Task<Void, Never>?

    func start() {
        animation?.cancel()
        animation = Task { [weak self] in
            while !Task.isCancelled, let self, let window, window.isVisible {
                if !window.isMiniaturized, window.occlusionState.contains(.visible),
                   !NSWorkspace.shared.accessibilityDisplayShouldReduceMotion,
                   let session = source?(), session.builtIn, let reply = await session.request("spectrum"),
                   let data = Data(base64Encoded: reply), !Task.isCancelled {
                    levels = data
                } else { levels = Data() }
                needsDisplay = true
                try? await Task.sleep(for: .milliseconds(60))
            }
        }
    }

    override func draw(_ dirtyRect: NSRect) {
        NSColor(srgbRed: 0.05, green: 0.12, blue: 0.22, alpha: 1).setFill()
        bounds.fill()
        guard !levels.isEmpty else { return }
        let step = bounds.width / CGFloat(levels.count)
        let bars = NSBezierPath()
        for (i, level) in levels.enumerated() {
            bars.append(NSBezierPath(rect: NSRect(x: CGFloat(i) * step + 2, y: 0, width: max(1, step - 4), height: CGFloat(level) * (bounds.height - 4) / 100)))
        }
        NSGraphicsContext.saveGraphicsState()
        bars.addClip()
        NSGradient(starting: .systemBlue, ending: .systemMint)?.draw(in: bounds, angle: 90)
        NSGraphicsContext.restoreGraphicsState()
    }
}

@MainActor final class DesktopPlayerPanel: NSObject {
    let window = KeyboardWindow(contentRect: NSRect(x: 0, y: 0, width: 500, height: 357),
                                styleMask: [.titled, .closable, .resizable], backing: .buffered, defer: false)
    private let spectrum = SpectrumView()
    func animate(_ source: @escaping () -> FMReceiverSession?) {
        spectrum.source = source
        spectrum.start()
    }
    private let title = readOnlyText("Playback status", hint: "Command U. Playback state, station or file and available title.")
    private let position = NSSlider()
    private let clock = NSTextField(labelWithString: "")
    private let seek: (Int) -> Void
    private var seconds = 0
    private var back = 15
    private var forward = 30
    private let volume = NSSlider()
    private let percent = NSTextField(labelWithString: "")
    private let setVolume: (Int) -> Void
    private var buttons: [NSButton] = []
    private let run: (Int) -> Void

    init(setVolume: @escaping (Int) -> Void, seek: @escaping (Int) -> Void, run: @escaping (Int) -> Void) {
        self.setVolume = setVolume
        self.seek = seek
        self.run = run
        super.init()
        window.isReleasedWhenClosed = false
        window.title = "Now Playing"
        window.cancel = { [weak self] in self?.window.close(); return true }
        window.help = { [weak self] in
            guard let self, self.window.attachedSheet == nil else { return }
            HelpPanel(title: "Now Playing Help", text: ContextGuide.nowPlaying, isHelp: true).present(on: self.window)
        }
        let titleView = scroll(title)
        titleView.borderType = .noBorder
        titleView.autohidesScrollers = true
        titleView.heightAnchor.constraint(equalToConstant: 60).isActive = true
        volume.minValue = 0
        volume.maxValue = 100
        volume.isContinuous = true
        volume.target = self
        volume.action = #selector(volumeChanged)
        volume.setAccessibilityLabel("Playback volume")
        volume.setAccessibilityHelp("Adjust with the arrow keys. Command Up or Down also works during playback.")
        let level = NSStackView(views: [NSTextField(labelWithString: "Volume"), volume, percent])
        percent.widthAnchor.constraint(greaterThanOrEqualToConstant: 46).isActive = true
        position.minValue = 0
        position.isContinuous = true
        position.target = self
        position.action = #selector(positionChanged)
        label("Playback position", for: position, hint: "Up and Down move one second. Left and Right skip by your chosen intervals. Page Up and Down move one minute. Home and End jump to the first or last second.")
        window.playerKey = { [weak self] code, flags in self?.key(code, flags) ?? false }
        let names = ["Previous", "Play", "Next", "Stop", "Record", "Tune…", "Auto-advance files", "Close"]
        let hints = ["Previous item in the playback list.", "Control Space. Play or pause.", "Next item in the playback list.",
                     "Command full stop. Stop playback.", "Command Option R. Start or stop recording.",
                     "Command T. Tune this receiver.", "Play the next file or episode when this one finishes.",
                     "Escape. Keep listening and return."]
        for (index, name) in names.enumerated() {
            let button = NSButton(title: name, target: self, action: #selector(pressed(_:)))
            button.tag = index
            button.setAccessibilityHelp(hints[index])
            buttons.append(button)
        }
        buttons[6].setButtonType(.switch)
        buttons.last?.keyEquivalent = "\u{1b}"
        spectrum.setAccessibilityElement(false)
        spectrum.heightAnchor.constraint(equalToConstant: 90).isActive = true
        let stack = NSStackView(views: [titleView, spectrum, clock, position, level, NSStackView(views: Array(buttons.prefix(4))),
                                        NSStackView(views: Array(buttons.suffix(4)))])
        stack.orientation = .vertical
        stack.alignment = .leading
        stack.edgeInsets = NSEdgeInsets(top: 16, left: 16, bottom: 16, right: 16)
        titleView.widthAnchor.constraint(equalTo: stack.widthAnchor, constant: -32).isActive = true
        position.widthAnchor.constraint(equalTo: titleView.widthAnchor).isActive = true
        level.widthAnchor.constraint(equalTo: titleView.widthAnchor).isActive = true
        spectrum.widthAnchor.constraint(equalTo: titleView.widthAnchor).isActive = true
        window.contentView = stack
        window.keyOrder = { [weak self] in
            guard let self else { return [] }
            var controls: [NSView] = [title]
            if !position.isHidden && position.isEnabled { controls.append(position) }
            controls.append(volume)
            return controls + buttons.filter { $0.isEnabled && !$0.isHidden }.map { $0 as NSView }
        }
        window.center()
    }

    private func key(_ code: Int, _ flags: NSEvent.ModifierFlags) -> Bool {
        if flags == .command && code == kVK_ANSI_T {
            guard !buttons[5].isHidden && window.attachedSheet == nil else { return false }
            run(5)
            return true
        }
        if flags == .command && code == kVK_ANSI_U {
            window.makeFirstResponder(title)
            title.selectAll(nil)
            return true
        }
        if flags == .command && [kVK_LeftArrow, kVK_RightArrow].contains(code) {
            guard !clock.isHidden && position.isEnabled else { return false }
            seek(seconds + (code == kVK_LeftArrow ? -back : forward))
            return true
        }
        guard flags.isEmpty, window.firstResponder !== volume, !clock.isHidden, position.isEnabled else { return false }
        switch code {
        case kVK_LeftArrow: seek(seconds - back)
        case kVK_RightArrow: seek(seconds + forward)
        case kVK_UpArrow where window.firstResponder === position: seek(seconds + 1)
        case kVK_DownArrow where window.firstResponder === position: seek(seconds - 1)
        case kVK_PageUp: seek(seconds + 60)
        case kVK_PageDown: seek(seconds - 60)
        case kVK_Home: seek(0)
        case kVK_End where !position.isHidden: seek(Int(position.maxValue))
        default: return false
        }
        return true
    }

    @objc private func positionChanged() { seek(Int(position.doubleValue.rounded())) }

    @objc private func volumeChanged() { setVolume(Int(volume.doubleValue.rounded())) }

    @objc private func pressed(_ sender: NSButton) {
        if sender === buttons.last { window.close() } else { run(sender.tag) }
    }

    func update(_ text: String, _ playing: Bool, _ recording: Bool, canGoBack: Bool, canGoForward: Bool, _ settings: Preferences,
                track: Bool, elapsed: Int, duration: Int?, tunable: Bool = false, autoAdvance: Bool = false) {
        buttons[5].isHidden = !playing || !tunable
        buttons[6].isHidden = !track
        buttons[6].state = autoAdvance ? .on : .off
        let level = settings.receiverVolume
        back = settings.skipBack
        forward = settings.skipForward
        seconds = elapsed
        func time(_ value: Int) -> String { String(format: "%d:%02d:%02d", value / 3600, value / 60 % 60, value % 60) }
        clock.isHidden = !track
        clock.stringValue = time(elapsed) + (duration.map { " / " + time($0) } ?? "")
        position.isHidden = !track || duration == nil
        position.isEnabled = !recording
        if let duration {
            position.maxValue = Double(max(0, duration - 1))
            if Int(position.doubleValue.rounded()) != elapsed { position.integerValue = elapsed }
            position.setAccessibilityValueDescription(time(elapsed))
        }
        if title.string != text { title.string = text }
        if Int(volume.doubleValue.rounded()) != level { volume.integerValue = level }
        percent.stringValue = "\(level)%"
        volume.setAccessibilityValueDescription(percent.stringValue)
        buttons[0].isEnabled = canGoBack
        buttons[2].isEnabled = canGoForward
        buttons[1].title = playing ? "Pause" : "Play"
        buttons[3].isEnabled = playing
        buttons[4].isEnabled = playing
        buttons[4].title = playing && recording ? "Stop Recording" : "Record"
    }
}
