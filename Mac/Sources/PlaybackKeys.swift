import AppKit
import Carbon.HIToolbox

struct PlaybackShortcut: Hashable {
    static let unassigned = "Unassigned"
    private static let flags: [(NSEvent.ModifierFlags, String, Int)] = [
        (.control, "Control", controlKey), (.option, "Option", optionKey),
        (.command, "Command", cmdKey), (.shift, "Shift", shiftKey)
    ]
    private static let functions = [
        kVK_F1, kVK_F2, kVK_F3, kVK_F4, kVK_F5, kVK_F6, kVK_F7, kVK_F8, kVK_F9, kVK_F10,
        kVK_F11, kVK_F12, kVK_F13, kVK_F14, kVK_F15, kVK_F16, kVK_F17, kVK_F18, kVK_F19, kVK_F20
    ]
    private static let names: [Int: String] = {
        var keys = [
            kVK_Home: "Home", kVK_End: "End", kVK_PageUp: "Page Up", kVK_PageDown: "Page Down",
            kVK_UpArrow: "Up", kVK_DownArrow: "Down", kVK_LeftArrow: "Left", kVK_RightArrow: "Right",
            kVK_Space: "Space", kVK_ANSI_Minus: "Minus", kVK_ANSI_Equal: "Equals",
            kVK_ANSI_Comma: "Comma", kVK_ANSI_Period: "Period", kVK_ANSI_Slash: "Slash",
            kVK_ANSI_Semicolon: "Semicolon", kVK_ANSI_Quote: "Apostrophe", kVK_ANSI_Grave: "Grave",
            kVK_ANSI_LeftBracket: "Left bracket", kVK_ANSI_RightBracket: "Right bracket",
            kVK_ANSI_Backslash: "Backslash", kVK_ISO_Section: "ISO section",
            kVK_ANSI_KeypadMinus: "Keypad Minus", kVK_ANSI_KeypadPlus: "Keypad Plus",
            kVK_ANSI_KeypadMultiply: "Keypad Multiply", kVK_ANSI_KeypadDivide: "Keypad Divide",
            kVK_ANSI_KeypadDecimal: "Keypad Decimal", kVK_ANSI_KeypadEquals: "Keypad Equals"
        ]
        let letters = [
            kVK_ANSI_A, kVK_ANSI_B, kVK_ANSI_C, kVK_ANSI_D, kVK_ANSI_E, kVK_ANSI_F, kVK_ANSI_G,
            kVK_ANSI_H, kVK_ANSI_I, kVK_ANSI_J, kVK_ANSI_K, kVK_ANSI_L, kVK_ANSI_M, kVK_ANSI_N,
            kVK_ANSI_O, kVK_ANSI_P, kVK_ANSI_Q, kVK_ANSI_R, kVK_ANSI_S, kVK_ANSI_T, kVK_ANSI_U,
            kVK_ANSI_V, kVK_ANSI_W, kVK_ANSI_X, kVK_ANSI_Y, kVK_ANSI_Z
        ]
        for (code, letter) in zip(letters, "ABCDEFGHIJKLMNOPQRSTUVWXYZ") { keys[code] = String(letter) }
        let digits = [kVK_ANSI_0, kVK_ANSI_1, kVK_ANSI_2, kVK_ANSI_3, kVK_ANSI_4,
                      kVK_ANSI_5, kVK_ANSI_6, kVK_ANSI_7, kVK_ANSI_8, kVK_ANSI_9]
        let keypad = [kVK_ANSI_Keypad0, kVK_ANSI_Keypad1, kVK_ANSI_Keypad2, kVK_ANSI_Keypad3, kVK_ANSI_Keypad4,
                      kVK_ANSI_Keypad5, kVK_ANSI_Keypad6, kVK_ANSI_Keypad7, kVK_ANSI_Keypad8, kVK_ANSI_Keypad9]
        for i in digits.indices {
            keys[digits[i]] = String(i)
            keys[keypad[i]] = "Keypad \(i)"
        }
        for (i, code) in functions.enumerated() { keys[code] = "F\(i + 1)" }
        return keys
    }()

    let code: Int
    let modifiers: Int
    let name: String

    init?(code: Int, flags: NSEvent.ModifierFlags) {
        guard let key = Self.names[code] else { return nil }
        let held = Self.flags.filter { flags.contains($0.0) }
        if held.count < 2 {
            guard let modifier = held.first?.0 else { return nil }
            if !Self.functions.contains(code) {
                guard modifier != .shift, [kVK_ANSI_Grave, kVK_ANSI_Backslash, kVK_ISO_Section].contains(code),
                      !(modifier == .command && code == kVK_ANSI_Grave) else { return nil }
            }
        }
        self.code = code
        modifiers = held.reduce(0) { $0 | $1.2 }
        name = (held.map { $0.1 } + [key]).joined(separator: " ")
    }

    // Retain the names saved by the original preset menus, including multiword keys.
    init?(saved: String) {
        var key = saved[...]
        var flags: NSEvent.ModifierFlags = []
        for (flag, name, _) in Self.flags where key.hasPrefix(name + " ") {
            flags.insert(flag)
            key = key.dropFirst(name.count + 1)
        }
        guard let code = Self.names.first(where: { $0.value == key })?.key else { return nil }
        self.init(code: code, flags: flags)
    }
}

@MainActor final class PlaybackKeyField: NSTextField {
    override var acceptsFirstResponder: Bool { true }

    override func mouseDown(with event: NSEvent) { window?.makeFirstResponder(self) }
    override func accessibilityPerformPress() -> Bool { window?.makeFirstResponder(self) ?? false }

    func capture(_ event: NSEvent) -> Bool {
        let code = Int(event.keyCode)
        let flags = event.modifierFlags.intersection([.control, .option, .command, .shift])
        if [kVK_Tab, kVK_Escape, kVK_Return, kVK_ANSI_KeypadEnter].contains(code) ||
            (code == kVK_F1 && flags.isEmpty) ||
            (flags == .command && [kVK_ANSI_W, kVK_ANSI_Q, kVK_ANSI_H].contains(code)) { return false }
        if event.isARepeat { return true }
        if [kVK_Delete, kVK_ForwardDelete].contains(code) && flags.isEmpty {
            assign(PlaybackShortcut.unassigned)
        } else if let shortcut = PlaybackShortcut(code: code, flags: flags) {
            assign(shortcut.name)
        } else {
            NSSound.beep()
            announce("Use two modifiers and a key, or a modifier and a function key.")
        }
        return true
    }

    func assign(_ name: String) {
        stringValue = name
        announce(name)
    }

    private func announce(_ text: String) {
        NSAccessibility.post(element: self, notification: .announcementRequested, userInfo: [
            .announcement: text, .priority: NSAccessibilityPriorityLevel.medium.rawValue
        ])
    }
}

@MainActor final class PlaybackKeys {
    static let names = ["Play or pause", "Previous", "Next", "Volume down", "Volume up", "Now Playing", "Show or hide StreamSift"]
    private(set) var failedAction: Int?
    private var registered: [EventHotKeyRef] = []
    private var handler: EventHandlerRef?
    private var callback: ((Int) -> Void)?
    private static let signature: OSType = 0x5353504c

    func clear() {
        for item in registered { UnregisterEventHotKey(item) }
        registered.removeAll()
        if let handler { RemoveEventHandler(handler) }
        handler = nil
        callback = nil
    }

    func configure(_ bindings: [String], perform: @escaping (Int) -> Void) -> Bool {
        clear()
        failedAction = nil
        let active = bindings.prefix(Self.names.count).enumerated().filter { $0.element != PlaybackShortcut.unassigned }
        guard let first = active.first else { return true }
        callback = perform
        var kind = EventTypeSpec(eventClass: OSType(kEventClassKeyboard), eventKind: UInt32(kEventHotKeyPressed))
        let result = InstallEventHandler(GetApplicationEventTarget(), { _, event, context in
            guard let event, let context else { return OSStatus(eventNotHandledErr) }
            var hotkey = EventHotKeyID()
            guard GetEventParameter(event, EventParamName(kEventParamDirectObject), EventParamType(typeEventHotKeyID),
                                    nil, MemoryLayout<EventHotKeyID>.size, nil, &hotkey) == noErr,
                  hotkey.signature == 0x5353504c else { return OSStatus(eventNotHandledErr) }
            let keys = Unmanaged<PlaybackKeys>.fromOpaque(context).takeUnretainedValue()
            let action = Int(hotkey.id)
            Task { @MainActor in keys.callback?(action) }
            return noErr
        }, 1, &kind, Unmanaged.passUnretained(self).toOpaque(), &handler)
        guard result == noErr else { failedAction = first.offset; clear(); return false }
        var used = Set<PlaybackShortcut>()
        for (action, choice) in active {
            failedAction = action
            guard let key = PlaybackShortcut(saved: choice), used.insert(key).inserted else { clear(); return false }
            var ref: EventHotKeyRef?
            let id = EventHotKeyID(signature: Self.signature, id: UInt32(action))
            guard RegisterEventHotKey(UInt32(key.code), UInt32(key.modifiers), id, GetApplicationEventTarget(), 0, &ref) == noErr,
                  let ref else { clear(); return false }
            registered.append(ref)
        }
        failedAction = nil
        return true
    }
}
