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
    let window = KeyboardWindow(contentRect: NSRect(x: 0, y: 0, width: 540, height: 410),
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
    private var recording = false
    private var pending = false
    private var playing = false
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
            HelpPanel(title: "Now Playing Help", text: self.focusedHelp(), isHelp: true).present(on: self.window)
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
        let names = ["Previous", "Play", "Next", "Stop", "Record", "Tune…", "Auto-advance files", "Schedule Recording…", "Close"]
        let hints = ["Previous item in the playback list.", "Control Space. Play or pause.", "Next item in the playback list.",
                     "Command full stop. Stop playback.", "Command Option R. Start or stop recording.",
                     "Command T. Tune this receiver.", "Play the next file or episode when this one finishes.",
                     "Control H. Set a start time and either an end time or a duration in minutes.", "Escape. Keep listening and return."]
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
                                        NSStackView(views: [buttons[4], buttons[7]]),
                                        NSStackView(views: [buttons[5], buttons[6], buttons[8]])])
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
            return controls + [0,1,2,3,4,7,5,6,8].map { self.buttons[$0] }.filter { $0.isEnabled && !$0.isHidden }.map { $0 as NSView }
        }
        window.center()
    }

    static func steppedVolume(_ level: Int, up: Bool) -> Int {
        let fineLimit = 20
        let normalStep = 5
        if up { return min(100, level + (level < fineLimit ? 1 : normalStep)) }
        return level <= fineLimit ? max(0, level - 1) : max(fineLimit, level - normalStep)
    }

    func focusedHelp() -> String {
        let focus = window.focusedView
        if focus === volume {
            return "Change StreamSift’s volume without changing system volume.\nArrow keys: Adjust the level.\nCommand+Up and Command+Down use one percentage point below 20% and five above.\nGlobal volume shortcuts use the same steps. Both stop at 20% when crossing the boundary."
        }
        if focus === position {
            return "Move within this file or episode.\nUp or Down: Move one second.\nLeft: Back \(back) seconds.\nRight: Forward \(forward) seconds.\nPage Up or Page Down: Move one minute.\nHome or End: Jump to the start or last second."
        }
        guard let index = buttons.firstIndex(where: { $0 === focus }) else {
            return "Read the playback state, title and any recording times.\n\n" + ContextGuide.nowPlaying
        }
        switch index {
        case 0: return "Command+Page Up: Play the previous item in the playback list."
        case 1: return playing ? "Control+Space: Pause playback. Live radio resumes at the live point." :
            "Control+Space: Start or resume playback. Unfinished episodes resume at their saved position."
        case 2: return "Command+Page Down: Play the next item in the playback list."
        case 3: return "Command+full stop: Stop playback and end any recording or pending schedule."
        case 4 where recording: return "Command+Option+R: Finish and save the recording. Playback continues."
        case 4 where pending: return "Command+Option+R: Cancel the scheduled recording. Playback continues."
        case 4: return "Command+Option+R: Start recording now. Press again to save. Choose the folder and format in Recording settings."
        case 5: return "Command+T: Open or return to the tuner for the receiver you’re listening to."
        case 6: return "Space: Turn automatic playback of the next file or episode on or off."
        case 7: return recording ? "Control+H: Set an end time or the number of minutes left to record." : "Control+H: Schedule recording.\n" + ContextGuide.recordingSchedule
        default: return "Escape: Close Now Playing. Playback and recording continue."
        }
    }

    private func key(_ code: Int, _ flags: NSEvent.ModifierFlags) -> Bool {
        if flags == .control && code == kVK_ANSI_H && buttons[7].isEnabled && window.attachedSheet == nil {
            run(7)
            return true
        }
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
                track: Bool, elapsed: Int, duration: Int?, buffered: Int = 0, tunable: Bool = false, autoAdvance: Bool = false, pending: Bool = false) {
        self.recording = recording
        self.pending = pending
        self.playing = playing
        buttons[5].isHidden = !playing || !tunable
        buttons[6].isHidden = !track
        buttons[6].state = autoAdvance ? .on : .off
        let level = settings.receiverVolume
        back = settings.skipBack
        forward = settings.skipForward
        seconds = elapsed
        func time(_ value: Int) -> String { String(format: "%d:%02d:%02d", value / 3600, value / 60 % 60, value % 60) }
        clock.isHidden = !track
        let total = duration.map { " / " + time($0) } ?? (buffered > 0 ? " / buffered to " + time(buffered) : "")
        clock.stringValue = time(elapsed) + total
        position.isHidden = !track
        position.isEnabled = !recording
        if track {
            position.maxValue = Double(max(0, (duration ?? max(buffered, elapsed + 1)) - 1))
            if Int(position.doubleValue.rounded()) != elapsed { position.integerValue = elapsed }
            position.setAccessibilityValueDescription(clock.stringValue)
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
        buttons[7].isEnabled = playing
        buttons[4].title = playing && recording ? "Stop Recording" : playing && pending ? "Cancel Scheduled Recording" : "Record"
    }
}
