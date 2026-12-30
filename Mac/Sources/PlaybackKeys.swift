import AppKit
import Carbon.HIToolbox

@MainActor final class PlaybackKeys {
    static let names = ["Play or pause", "Previous", "Next", "Volume down", "Volume up", "Now Playing", "Show or hide StreamSift"]
    private static let shortcuts: [(String, Int)] = [
        ("F1", kVK_F1), ("F2", kVK_F2), ("F3", kVK_F3), ("F4", kVK_F4),
        ("F5", kVK_F5), ("F6", kVK_F6), ("F7", kVK_F7), ("F8", kVK_F8),
        ("F9", kVK_F9), ("F10", kVK_F10), ("F11", kVK_F11), ("F12", kVK_F12),
        ("Minus", kVK_ANSI_Minus), ("Equals", kVK_ANSI_Equal),
        ("Keypad Minus", kVK_ANSI_KeypadMinus), ("Keypad Plus", kVK_ANSI_KeypadPlus)
    ]
    private static let navigation: [(String, Int)] = [
        ("Page Up", kVK_PageUp), ("Page Down", kVK_PageDown), ("Home", kVK_Home), ("End", kVK_End)
    ]
    private static let bindings = shortcuts.map { ("Command Shift " + $0.0, $0.1, cmdKey | shiftKey) }
        + navigation.map { ("Option Shift " + $0.0, $0.1, optionKey | shiftKey) }
    static let choices = ["Unassigned"] + bindings.map { $0.0 }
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
        let active = bindings.filter { $0 != Self.choices[0] }
        guard Set(active).count == active.count else { return false }
        if !bindings.contains(where: { $0 != Self.choices[0] }) { return true }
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
        guard result == noErr else { return false }
        for (action, choice) in bindings.prefix(Self.names.count).enumerated() {
            guard let (_, code, modifiers) = Self.bindings.first(where: { $0.0 == choice }) else { continue }
            var ref: EventHotKeyRef?
            let id = EventHotKeyID(signature: Self.signature, id: UInt32(action))
            guard RegisterEventHotKey(UInt32(code), UInt32(modifiers), id, GetApplicationEventTarget(), 0, &ref) == noErr,
                  let ref else { clear(); return false }
            registered.append(ref)
        }
        return true
    }
}
