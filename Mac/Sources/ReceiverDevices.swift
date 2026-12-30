import CoreAudio
import Foundation

struct ReceiverDevice {
    let id: String
    let name: String

    static func outputs() -> [ReceiverDevice] {
        var devices = [ReceiverDevice(id: "", name: "System default")]
        let system = AudioObjectID(kAudioObjectSystemObject)
        var address = AudioObjectPropertyAddress(mSelector: kAudioHardwarePropertyDevices,
                                                 mScope: kAudioObjectPropertyScopeGlobal, mElement: kAudioObjectPropertyElementMain)
        var size: UInt32 = 0
        guard AudioObjectGetPropertyDataSize(system, &address, 0, nil, &size) == noErr, size > 0 else { return devices }
        var ids = [AudioDeviceID](repeating: 0, count: Int(size) / MemoryLayout<AudioDeviceID>.stride)
        guard AudioObjectGetPropertyData(system, &address, 0, nil, &size, &ids) == noErr else { return devices }
        for device in ids where device != kAudioObjectUnknown {
            address.mSelector = kAudioDevicePropertyStreams
            address.mScope = kAudioDevicePropertyScopeOutput
            guard AudioObjectGetPropertyDataSize(device, &address, 0, nil, &size) == noErr, size > 0 else { continue }
            func text(_ selector: AudioObjectPropertySelector) -> String? {
                var key = AudioObjectPropertyAddress(mSelector: selector, mScope: kAudioObjectPropertyScopeGlobal,
                                                     mElement: kAudioObjectPropertyElementMain)
                var value: Unmanaged<CFString>?
                var length = UInt32(MemoryLayout.size(ofValue: value))
                guard AudioObjectGetPropertyData(device, &key, 0, nil, &length, &value) == noErr,
                      let value else { return nil }
                return value.takeRetainedValue() as String
            }
            if let uid = text(kAudioDevicePropertyDeviceUID), let name = text(kAudioObjectPropertyName) {
                devices.append(ReceiverDevice(id: uid, name: name))
            }
        }
        return devices
    }
}
