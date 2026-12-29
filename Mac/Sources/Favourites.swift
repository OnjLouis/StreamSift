import Network
import Foundation

struct FavouriteImport: Decodable {
    let stations: [Station]
    let skipped: Int
    let isStreamSiftExport: Bool

    func summary(added: Int) -> String {
        let missed = skipped + stations.count - added
        return "Added \(added) \(added == 1 ? "favourite" : "favourites")." +
            (missed > 0 ? " Skipped \(missed) \(missed == 1 ? "entry" : "entries")." : "")
    }
}

enum FavouriteError: LocalizedError {
    case full, invalidPlaylist, unreadableLibrary

    var errorDescription: String? {
        switch self {
        case .full: return "Favourites is full."
        case .invalidPlaylist: return "Choose an M3U, M3U8 or PLS playlist, or an OPML file with podcast feeds."
        case .unreadableLibrary: return "The existing favourites library could not be read."
        }
    }
}

struct FavouriteGroup: Codable, Equatable {
    let key: String
    var stations: [Station]
    var name: String { key.isEmpty ? "Saved in StreamSift" : key }
}

enum SharedFavouritesError: LocalizedError {
    case conflict
    case unavailable(String)

    var errorDescription: String? {
        switch self {
        case .conflict: return "Favourites changed on more than one device."
        case .unavailable(let message): return message
        }
    }
}

private struct SharedFavouritesRequest: Encodable {
    let groups: [FavouriteGroup]
    let checkpoint: String?
    let merge: Bool
}

struct SharedFavouritesReply: Decodable {
    let groups: [FavouriteGroup]?
    let checkpoint: String?
    let error: String?
    let conflict: Bool
    let summary: String?
}

enum Favourites {
    private static let key = "Favourites"
    private static let groupKey = "FavouriteGroups"
    private static let maxEntries = 512
    private static let maxBytes = 2 * 1024 * 1024

    static func canSave(_ station: Station) -> Bool {
        if station.format == "Podcast feed" {
            return station.url == station.foundOn && station.url.hasPrefix("https://") &&
                LastResults.safeText(station.name, limit: 512) && StreamPreview.address(station) != nil
        }
        guard station.isVideo != true, LastResults.safeText(station.name, limit: 512),
              LastResults.safeText(station.format, limit: 32) else { return false }
        if station.isTrack == true {
            return station.isHls != true && station.format.uppercased() != "HLS" &&
                LastResults.stableAddress(station.url) && URL(string: station.url)?.pathExtension.lowercased() != "m3u8"
        }
        return publicRadioAddress(station.url)
    }

    private static func publicRadioAddress(_ address: String) -> Bool {
        guard LastResults.safeText(address, limit: 2048), let url = StreamPreview.address(address),
              url.fragment == nil, let host = url.host, !address.contains("\\"),
              !["ts", "m4s", "cmfa", "cmfv", "key"].contains(url.pathExtension.lowercased()) else { return false }
        if let ip = IPv4Address(host) {
            let b = Array(ip.rawValue)
            guard ![0, 10, 127].contains(b[0]), b[0] < 224,
                  !(b[0] == 100 && (64...127).contains(b[1])), !(b[0] == 169 && b[1] == 254),
                  !(b[0] == 172 && (16...31).contains(b[1])), !(b[0] == 192 && [0, 168].contains(b[1])),
                  !(b[0] == 198 && [18, 19, 51].contains(b[1])), !(b[0] == 203 && b[1] == 0 && b[2] == 113)
            else { return false }
        } else if let ip = IPv6Address(host.trimmingCharacters(in: CharacterSet(charactersIn: "[]"))) {
            guard ip.rawValue.first.map({ (0x20...0x3f).contains($0) }) == true else { return false }
        } else if !LastResults.stableAddress("https://" + host) { return false }
        let privateKeys = ["token","session","sessionid","signature","sig","expires","hdnts","hdnea","auth","access_token","policy","key-pair-id"]
        let path = url.path.removingPercentEncoding ?? url.path
        for part in path.lowercased().components(separatedBy: CharacterSet(charactersIn: "/;~")) {
            if part.hasSuffix("-session") || privateKeys.contains(part.components(separatedBy: "=")[0]) { return false }
        }
        for item in URLComponents(string: address)?.queryItems ?? [] {
            guard let value = item.value else { return false }
            switch item.name.lowercased() {
            case "ref":
                guard let origin = StreamPreview.address(value), origin.query == nil, origin.port == nil,
                      origin.path.isEmpty || origin.path == "/", publicRadioAddress(value) else { return false }
            case "url":
                guard StreamPreview.address(value)?.query == nil, publicRadioAddress(value) else { return false }
            case "gdpr_consent": guard value.isEmpty || value == "null" else { return false }
            case "lang", "gdpr", "direct", "station", "channel", "id", "stream", "mount", "quality", "format", "bitrate":
                guard (1...64).contains(value.count), value.allSatisfy({ $0.isASCII && ($0.isLetter || $0.isNumber || "-_.".contains($0)) }) else { return false }
            default: return false
            }
        }
        return true
    }

    static func merge(_ existing: [Station], with incoming: [Station]) -> [Station] {
        var seen = Set<URL>()
        var merged: [Station] = []
        for var row in existing + incoming {
            guard canSave(row), let url = StreamPreview.address(row), seen.insert(url).inserted else { continue }
            if !LastResults.stableAddress(row.foundOn) { row.foundOn = row.url }
            row.scanTitle = nil
            row.podcastComment = nil
            merged.append(row)
            if merged.count == maxEntries { break }
        }
        return merged
    }

    static func read(from defaults: UserDefaults) -> [Station] {
        guard let data = defaults.data(forKey: key), data.count <= maxBytes,
              let saved = try? JSONDecoder().decode([Station].self, from: data) else { return [] }
        return merge([], with: saved)
    }

    static func save(_ stations: [Station], to defaults: UserDefaults) throws {
        let data = try JSONEncoder().encode(stations)
        guard data.count <= maxBytes else { throw FavouriteError.full }
        defaults.set(data, forKey: key)
    }

    static func readGroups(from defaults: UserDefaults) -> [FavouriteGroup] {
        if let data = defaults.data(forKey: groupKey),
           let groups = try? decodeGroups(data) { return groups }
        let previous = read(from: defaults)
        return previous.isEmpty ? [] : [FavouriteGroup(key: "", stations: previous)]
    }

    static func requireReadableLibrary(in defaults: UserDefaults) throws {
        if let groups = defaults.object(forKey: groupKey) {
            guard let data = groups as? Data else { throw FavouriteError.unreadableLibrary }
            _ = try decodeGroups(data)
        } else if let legacy = defaults.object(forKey: key) {
            guard let data = legacy as? Data, data.count <= maxBytes,
                  (try? JSONDecoder().decode([Station].self, from: data)) != nil else {
                throw FavouriteError.unreadableLibrary
            }
        }
    }

    static func saveGroups(_ groups: [FavouriteGroup], to defaults: UserDefaults) throws {
        if let data = defaults.data(forKey: groupKey) { _ = try decodeGroups(data) }
        let data = try JSONEncoder().encode(groups)
        guard data.count <= maxBytes, groups.reduce(0, { $0 + $1.stations.count }) <= maxEntries else {
            throw FavouriteError.full
        }
        defaults.set(data, forKey: groupKey)
    }

    private static func decodeGroups(_ data: Data) throws -> [FavouriteGroup] {
        guard data.count <= maxBytes, let groups = try? JSONDecoder().decode([FavouriteGroup].self, from: data) else {
            throw FavouriteError.unreadableLibrary
        }
        return groups.compactMap { group in
            let rows = merge([], with: group.stations)
            return rows.isEmpty ? nil : FavouriteGroup(key: group.key, stations: rows)
        }
    }

    static func playlistKey(for file: URL) -> String {
        let name = file.deletingPathExtension().lastPathComponent.trimmingCharacters(in: .whitespacesAndNewlines)
        guard LastResults.safeText(name, limit: 128), name.caseInsensitiveCompare("Saved in StreamSift") != .orderedSame else {
            return "Imported Playlists"
        }
        return name
    }

    static func adding(_ incoming: [Station], to groups: [FavouriteGroup], key: String,
                       skipExisting: Bool = false) -> (groups: [FavouriteGroup], added: Int) {
        var next = groups
        let index = next.firstIndex { $0.key.caseInsensitiveCompare(key) == .orderedSame }
        let existing = index.map { next[$0].stations } ?? []
        let seen = Set((skipExisting ? groups.flatMap(\.stations) : existing).map(\.url))
        let room = max(0, maxEntries - groups.reduce(0, { $0 + $1.stations.count }))
        let additions = Array(merge([], with: incoming.filter { !seen.contains($0.url) }).prefix(room))
        if !additions.isEmpty {
            if let index { next[index].stations.append(contentsOf: additions) }
            else if key.isEmpty { next.insert(FavouriteGroup(key: key, stations: additions), at: 0) }
            else { next.append(FavouriteGroup(key: key, stations: additions)) }
        }
        return (next, additions.count)
    }

    static func removing(_ addresses: Set<String>, from groups: [FavouriteGroup], key: String?) -> [FavouriteGroup] {
        groups.compactMap { group in
            guard key == nil || group.key == key else { return group }
            let remaining = group.stations.filter { !addresses.contains($0.url) }
            return remaining.isEmpty ? nil : FavouriteGroup(key: group.key, stations: remaining)
        }
    }

    static func random(in stations: [Station], avoiding last: String?) -> Station? {
        let playable = stations.filter { $0.format != "Podcast feed" && $0.format != "Playlist" }
        let alternatives = playable.filter { $0.url != last }
        return (alternatives.isEmpty ? playable : alternatives).randomElement()
    }

    static func importPlaylist(_ url: URL) throws -> FavouriteImport {
        let input = try FileHandle(forReadingFrom: url)
        defer { try? input.close() }
        let command = url.pathExtension.lowercased() == "opml" ? "--import-opml" : "--import-favourites"
        let data = try convert([command], input: input)
        return try JSONDecoder().decode(FavouriteImport.self, from: data)
    }

    static func exportPlaylist(_ stations: [Station], to url: URL) throws {
        let command = url.pathExtension.lowercased() == "opml" ? "--export-opml" : "--export-favourites"
        let playlist = try convert([command], encoding: stations)
        try playlist.write(to: url, options: .atomic)
    }

    static func sync(_ folder: URL, groups: [FavouriteGroup], checkpoint: String?, merge: Bool) throws -> SharedFavouritesReply {
        let request = SharedFavouritesRequest(groups: groups, checkpoint: checkpoint, merge: merge)
        var coordinationError: NSError?
        var result: Result<SharedFavouritesReply, Error>?
        NSFileCoordinator().coordinate(writingItemAt: folder, options: [], error: &coordinationError) { url in
            result = Result {
                let data = try convert(["--sync-favourites", url.path], encoding: request)
                let reply = try JSONDecoder().decode(SharedFavouritesReply.self, from: data)
                if reply.conflict { throw SharedFavouritesError.conflict }
                if let error = reply.error { throw SharedFavouritesError.unavailable(error) }
                return reply
            }
        }
        if let result { return try result.get() }
        throw SharedFavouritesError.unavailable(coordinationError?.localizedDescription ?? "The shared folder could not be opened.")
    }

    private static func convert<T: Encodable>(_ arguments: [String], encoding value: T) throws -> Data {
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent("StreamSift-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: false,
                                                attributes: [.posixPermissions: 0o700])
        defer { try? FileManager.default.removeItem(at: directory) }
        let source = directory.appendingPathComponent("favourites.json")
        try JSONEncoder().encode(value).write(to: source)
        let input = try FileHandle(forReadingFrom: source)
        defer { try? input.close() }
        return try convert(arguments, input: input)
    }

    private static func convert(_ arguments: [String], input: FileHandle) throws -> Data {
        guard let scanner = Bundle.main.url(forAuxiliaryExecutable: "Scanner") else { throw FavouriteError.invalidPlaylist }
        let output = Pipe()
        let process = Process()
        process.executableURL = scanner
        process.arguments = arguments
        process.standardInput = input
        process.standardOutput = output
        process.standardError = FileHandle.nullDevice
        try process.run()
        let data = output.fileHandleForReading.readDataToEndOfFile()
        process.waitUntilExit()
        guard process.terminationStatus == 0 else { throw FavouriteError.invalidPlaylist }
        return data
    }
}
