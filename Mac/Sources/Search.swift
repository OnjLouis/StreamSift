import Foundation

enum MediaPlayerChoice: String, CaseIterable {
    case automatic, vlc, fastPlay, custom
    var title: String {
        switch self {
        case .automatic: return "Automatic"
        case .vlc: return "VLC"
        case .fastPlay: return "FastPlay"
        case .custom: return "Custom"
        }
    }

    var bundleIdentifier: String? {
        switch self {
        case .automatic, .custom: return nil
        case .vlc: return "org.videolan.vlc"
        case .fastPlay: return "com.fastplay.macos"
        }
    }

    func displayName(customPath: String?) -> String {
        guard self == .custom, let customPath else { return title }
        return URL(fileURLWithPath: customPath).deletingPathExtension().lastPathComponent
    }

    static func choices(customPath: String?) -> [Self] {
        allCases.filter { $0 != .custom || customPath != nil }
    }
}

enum StreamPreview {
    static func target(choice: MediaPlayerChoice, customPath: String? = nil, associated: URL?, associatedIdentifier: String?,
                       installed: (String) -> URL?) -> (player: MediaPlayerChoice?, app: URL, needsPlaylist: Bool)? {
        if choice == .custom {
            guard let app = customApplication(customPath) else { return nil }
            return (.custom, app, true)
        }
        let supported = [MediaPlayerChoice.vlc, .fastPlay]
        if let associated, associated.isFileURL, associated.pathExtension == "app", associatedIdentifier != "me.onj.streamsift" {
            let preferred = supported.first { $0.bundleIdentifier == associatedIdentifier }
            if choice == .automatic || choice == preferred { return (preferred, associated, preferred != .vlc) }
        }
        for player in (choice == .automatic ? supported : [choice]) {
            if let id = player.bundleIdentifier, let path = installed(id) { return (player, path, player == .fastPlay) }
        }
        return nil
    }

    static func customApplication(_ path: String?) -> URL? {
        guard let path = customPlayerPath(path) else { return nil }
        let app = URL(fileURLWithPath: path, isDirectory: true)
        guard let bundle = Bundle(url: app), let identifier = bundle.bundleIdentifier,
              identifier != "me.onj.streamsift", let executable = bundle.executableURL,
              FileManager.default.isExecutableFile(atPath: executable.path) else { return nil }
        return app
    }

    static func customPlayerPath(_ path: String?) -> String? {
        guard let path, path.hasPrefix("/"),
              !path.unicodeScalars.contains(where: { CharacterSet.controlCharacters.contains($0) }) else { return nil }
        let app = URL(fileURLWithPath: path, isDirectory: true).standardizedFileURL
        return app.pathExtension.lowercased() == "app" ? app.path : nil
    }

    static func address(_ station: Station) -> URL? { address(station.url) }

    static func address(_ text: String) -> URL? {
        guard let parts = URLComponents(string: text), ["http", "https"].contains(parts.scheme ?? ""),
              let host = parts.host, !host.isEmpty, parts.user == nil, parts.password == nil else { return nil }
        return parts.url
    }
}

struct Station: Codable, Equatable {
    let name: String
    let url: String
    let format: String
    let bitrate: Int?
    var foundOn: String
    var listeners: Int?
    var isVideo: Bool?
    var isHls: Bool?
    var localOnly: Bool? = nil
    var isTrack: Bool?
    var dateModified: String?
    var dateModifiedLabel: String?
    var fileSizeBytes: Int64?
    var fileSizeLabel: String?
    var scanTitle: String?
    var isPodcastEpisode: Bool?
    var podcastEpisodeKey: String?
    var datePublished: String?
    var datePublishedLabel: String?
    var episodeDurationSeconds: Int?
    var episodeDurationLabel: String?
    var podcastComment: String?
    var receiverNotes: String?

    func listLabel(named displayName: String) -> String {
        if format == "Playlist" { return "Playlist: \(displayName)" }
        return [displayName, isTrack == true ? "Track" : nil, format, bitrate.map { "\($0) kbps" }, listeners.map(ResultView.listenerLabel),
         scanTitle.map { "Playing, \($0)" }]
            .compactMap { $0 }.joined(separator: ", ")
    }
}

struct PodcastShow: Decodable, Equatable {
    let title: String
    let publisher: String?
    let feed: String
    var label: String { publisher.map { "\(title), \($0)" } ?? title }
}

struct MediaFolder: Decodable {
    let name: String
    let url: String
    let up: Bool
}

struct SearchResult: Decodable {
    let folders: [MediaFolder]?
    let podcastShows: [PodcastShow]?
    let entryWasWebsite: Bool?
    let entryWasFileIndex: Bool?
    let preferListedOrder: Bool?
    let listingNotice: String?
    let stations: [Station]
    let requests: Int
    let unreachable: Int
    let limitReached: Bool
    let method: SearchMode?
    let attempts: Int?
    let failedMethods: Int?

    var summary: String {
        let count = stations.count
        let caption: String
        switch count {
        case 0 where folders?.isEmpty == false: caption = "Choose a folder."
        case 0 where entryWasFileIndex == true: caption = listingNotice ?? "No supported audio files listed."
        case 0: caption = listingNotice ?? "No playable streams or files found."
        case 1 where stations[0].isPodcastEpisode == true: caption = "1 episode listed."
        case 1 where entryWasFileIndex == true: caption = "1 track listed."
        case 1 where stations[0].isVideo == true: caption = "1 video found."
        case 1: caption = stations[0].isTrack == true ? "1 track found." : "1 stream found."
        case _ where stations.allSatisfy({ $0.isPodcastEpisode == true }): caption = "\(count) episodes listed."
        case _ where entryWasFileIndex == true: caption = "\(count) tracks listed."
        case _ where stations.allSatisfy({ $0.isTrack == true }): caption = "\(count) tracks found."
        case _ where stations.contains(where: { $0.isVideo == true || $0.isTrack == true }): caption = "\(count) results found."
        default: caption = "\(count) streams found."
        }
        return caption + " Checked \(requests) \(requests == 1 ? "address" : "addresses")." +
            (unreachable > 0 ? " \(unreachable) unavailable." : "") + (limitReached ? " " + (listingNotice ?? "Search limit reached.") : "") +
            ((attempts ?? 0) > 1 ? " Tried \(attempts ?? 0) methods." : "") +
            ((failedMethods ?? 0) > 0 ? " Methods that could not finish: \(failedMethods ?? 0)." : "")
    }
}

enum SearchCompletionCue {
    case success, failure

    static var failureData: Data? {
        Bundle.main.object(forInfoDictionaryKey: "StreamSiftFailureSound") as? Data
    }

    static func select(verifiedStreams: Int, enabled: Bool, cancelled: Bool) -> Self? {
        guard enabled, !cancelled else { return nil }
        return verifiedStreams > 0 ? .success : .failure
    }
}

enum StreamError: LocalizedError {
    case invalidAddress, browserAddress, search, browserRequired, browserSearch, directorySearch, playlist, tooManyNames, tooManyHandoffs

    var errorDescription: String? {
        switch self {
        case .invalidAddress: return "Enter a public HTTP or HTTPS address, station name, call sign or podcast title."
        case .browserAddress: return "Enter a public HTTP or HTTPS address."
        case .search: return "Search could not finish. Check the address or try again."
        case .browserRequired: return "Find with Browser requires Chrome or Microsoft Edge."
        case .browserSearch: return "Browser-assisted search could not finish."
        case .directorySearch: return "Radio directory lookup could not finish."
        case .playlist: return "The stream does not have a public HTTP or HTTPS address."
        case .tooManyNames: return "There are too many playlists with that name in the selected folder."
        case .tooManyHandoffs: return "Too many playlists were sent recently. Try again in two minutes."
        }
    }
}

enum SearchMode: String, Codable {
    case passive = "--json", browser = "--browser-json", directory = "--directory-json", podcast = "--podcast-json"

    var starting: String {
        switch self {
        case .passive: return "Checking the address..."
        case .browser: return "Searching with a temporary browser..."
        case .directory: return "Checking public radio directories..."
        case .podcast: return "Looking up podcasts..."
        }
    }

    var failure: StreamError {
        switch self {
        case .passive: return .search
        case .browser: return .browserSearch
        case .directory: return .directorySearch
        case .podcast: return .search
        }
    }

    var resultPrefix: String {
        switch self {
        case .passive: return ""
        case .browser: return "Browser-assisted search: "
        case .directory: return "Radio directory: "
        case .podcast: return "Podcast Index: "
        }
    }
}

struct ScannerOutput {
    private static let maxBytes = 8 * 1024 * 1024
    private static let maxProgressLines = 2
    private static let maxVerifiedRows = 600
    let fallback: Bool
    var progressive = false
    private(set) var payload = Data()
    private(set) var invalid = false
    private var progressCount = 0
    private var verifiedCount = 0

    mutating func receive(_ data: Data, onVerified: ((Station) -> Void)? = nil) -> [SearchMode] {
        guard !invalid, data.count <= Self.maxBytes - payload.count else { invalid = true; return [] }
        payload.append(data)
        guard fallback || progressive else { return [] }
        var progress: [SearchMode] = []
        while let newline = payload.firstIndex(of: 10) {
            let line = String(decoding: payload[..<newline], as: UTF8.self).trimmingCharacters(in: .newlines)
            if progressive, line.hasPrefix("row:"), verifiedCount < Self.maxVerifiedRows,
               let row = try? JSONDecoder().decode(Station.self, from: Data(line.dropFirst(4).utf8)) {
                verifiedCount += 1
                onVerified?(row)
            } else if fallback, progressCount < Self.maxProgressLines, let next = SearchMode(rawValue: line) {
                progressCount += 1
                progress.append(next)
            } else {
                invalid = true
                break
            }
            payload.removeSubrange(...newline)
        }
        return progress
    }
}

final class ScanJob {
    private let process = Process()

    func start(_ address: String, mode: SearchMode, fallback: Bool, recentSearches: [String],
               onVerified: ((Station) -> Void)? = nil, onFallback: @escaping (SearchMode) -> Void,
               completed: @escaping (Result<SearchResult, Error>) -> Void) throws {
        guard !address.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty,
              address.utf16.count <= 4096, !address.contains("\0"), !address.contains(where: \.isNewline)
        else { throw StreamError.invalidAddress }
        guard let scanner = Bundle.main.url(forAuxiliaryExecutable: "Scanner") else { throw StreamError.search }
        let output = Pipe()
        let input = Pipe()
        process.executableURL = scanner
        process.arguments = [mode.rawValue] + (fallback ? ["--fallback"] : []) + (onVerified == nil ? [] : ["--progress"])
        process.standardOutput = output
        process.standardError = FileHandle.nullDevice
        process.standardInput = input
        try process.run()
        let recent = mode == .passive ? recentSearches.filter { $0.utf16.count <= 1024 && !$0.contains(where: \.isNewline) }.prefix(10) : []
        let request = ([address] + recent).joined(separator: "\n")
        do {
            try input.fileHandleForWriting.write(contentsOf: Data(request.utf8))
            try input.fileHandleForWriting.close()
        } catch {
            try? input.fileHandleForWriting.close()
            cancel()
            throw error
        }
        DispatchQueue.global(qos: .userInitiated).async { [process] in
            var reply = ScannerOutput(fallback: fallback, progressive: onVerified != nil)
            while true {
                let data = output.fileHandleForReading.availableData
                if data.isEmpty { break }
                for next in reply.receive(data, onVerified: { row in
                    DispatchQueue.main.async { onVerified?(row) }
                }) { DispatchQueue.main.async { onFallback(next) } }
            }
            process.waitUntilExit()
            let result = Result {
                if process.terminationStatus == 3 {
                    if mode == .browser { throw StreamError.browserAddress }
                    throw StreamError.invalidAddress
                }
                if process.terminationStatus == 4 { throw StreamError.browserRequired }
                guard process.terminationStatus == 0, !reply.invalid else {
                    throw mode.failure
                }
                return try JSONDecoder().decode(SearchResult.self, from: reply.payload)
            }
            DispatchQueue.main.async { completed(result) }
        }
    }

    func cancel() { if process.isRunning { process.terminate() } }
}

enum Playlist {
    static func stem(_ name: String) -> String {
        let value = String(name.prefix(96).map { character in
            character == "/" || character == ":" || character == "\\" || character.unicodeScalars.contains {
                CharacterSet.controlCharacters.contains($0)
            } ? "_" : character
        }).trimmingCharacters(in: CharacterSet(charactersIn: " ."))
        return value.isEmpty ? "Stream" : value
    }

    static func stem(_ stations: [Station]) -> String {
        stations.count == 1 ? stem(stations[0].name) : "Streams"
    }

    static func data(_ stations: [Station]) throws -> Data {
        guard !stations.isEmpty else { throw StreamError.playlist }
        var text = "#EXTM3U\r\n"
        for station in stations {
            guard !station.url.contains(where: \.isNewline), let address = StreamPreview.address(station) else {
                throw StreamError.playlist
            }
            let name = String(station.name.prefix(160).map { character in
                character.isNewline || character.unicodeScalars.contains { CharacterSet.controlCharacters.contains($0) } ? " " : character
            }).trimmingCharacters(in: .whitespaces)
            text += "#EXTINF:-1,\(name)\r\n\(address.absoluteString)\r\n"
        }
        return Data(text.utf8)
    }

    static func saveNew(_ stations: [Station], in folder: URL) throws -> URL {
        let data = try data(stations)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        let name = stem(stations)
        for index in 1...100 {
            let file = folder.appendingPathComponent(index == 1 ? "\(name).m3u8" : "\(name) (\(index)).m3u8")
            do {
                try data.write(to: file, options: .withoutOverwriting)
                return file
            } catch let error as NSError where error.domain == NSCocoaErrorDomain &&
                error.code == CocoaError.fileWriteFileExists.rawValue { continue }
        }
        throw StreamError.tooManyNames
    }
}

enum AppearanceChoice: String, CaseIterable {
    case system, light, dark

    var title: String { rawValue.capitalized }
}

struct Preferences: Equatable {
    var appearance = AppearanceChoice.system
    var sounds = true
    var startupUpdates = true
    var installUpdatesSilently = false
    var builtInReceivers = false
    var internalAudio = false
    static let skipIntervals = [5, 10, 15, 30, 60]
    var skipBack = 15
    var skipForward = 30
    static let recordingFormats = ["WAV", "FLAC", "MP3", "Opus", "Auto"]
    var recordingFormat = "WAV"
    static let silenceLevels = [0, -70, -60, -50, -40, -30]
    var skipSilenceDb = 0
    var recordingFolder: String?
    var resumeAudio = false
    var playerHotkeys: [String] = []
    var receiverVolume = 100
    var receiverDevice = ""
    var closeToMenuBar = false
    var mediaPlayer = MediaPlayerChoice.automatic
    var customPlayerPath: String?
    var customFolder: String?

    static var defaultFolder: URL {
        let music = FileManager.default.urls(for: .musicDirectory, in: .userDomainMask).first ??
            FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent("Music")
        return music.appendingPathComponent("StreamSift", isDirectory: true)
    }

    var folder: URL {
        customFolder.map { URL(fileURLWithPath: $0, isDirectory: true) } ?? Self.defaultFolder
    }

    init() {}

    init(reading defaults: UserDefaults) {
        appearance = AppearanceChoice(rawValue: defaults.string(forKey: "Appearance") ?? "") ?? .system
        sounds = (defaults.object(forKey: "SearchSounds") as? Bool) ?? true
        startupUpdates = (defaults.object(forKey: "CheckUpdatesAtStartup") as? Bool) ?? true
        installUpdatesSilently = defaults.bool(forKey: "InstallUpdatesSilently")
        receiverVolume = max(0, min(100, defaults.object(forKey: "ReceiverVolume") as? Int ?? 100))
        receiverDevice = defaults.string(forKey: "ReceiverDevice") ?? ""
        internalAudio = defaults.bool(forKey: "InternalAudio")
        if let format = defaults.string(forKey: "RecordingFormat"), Self.recordingFormats.contains(format) { recordingFormat = format }
        let silence = defaults.integer(forKey: "SkipSilenceDb")
        skipSilenceDb = Self.silenceLevels.contains(silence) ? silence : 0
        recordingFolder = defaults.string(forKey: "RecordingFolder")
        let back = defaults.integer(forKey: "SkipBack")
        let forward = defaults.integer(forKey: "SkipForward")
        if Self.skipIntervals.contains(back) { skipBack = back }
        if Self.skipIntervals.contains(forward) { skipForward = forward }
        resumeAudio = defaults.bool(forKey: "ResumeAudio")
        playerHotkeys = defaults.stringArray(forKey: "PlayerHotkeys") ?? []
        builtInReceivers = defaults.bool(forKey: "BuiltInReceivers")
        closeToMenuBar = defaults.bool(forKey: "CloseToMenuBar")
        mediaPlayer = MediaPlayerChoice(rawValue: defaults.string(forKey: "MediaPlayer") ?? "") ?? .automatic
        customPlayerPath = StreamPreview.customPlayerPath(defaults.string(forKey: "CustomPlayerPath"))
        customFolder = Self.validFolder(defaults.string(forKey: "PlaylistFolder") ?? "")
    }

    func save(to defaults: UserDefaults) {
        defaults.set(appearance.rawValue, forKey: "Appearance")
        defaults.set(sounds, forKey: "SearchSounds")
        defaults.set(startupUpdates, forKey: "CheckUpdatesAtStartup")
        defaults.set(installUpdatesSilently, forKey: "InstallUpdatesSilently")
        defaults.set(receiverVolume, forKey: "ReceiverVolume")
        defaults.set(receiverDevice, forKey: "ReceiverDevice")
        defaults.set(internalAudio, forKey: "InternalAudio")
        defaults.set(recordingFormat, forKey: "RecordingFormat")
        defaults.set(skipSilenceDb, forKey: "SkipSilenceDb")
        defaults.set(recordingFolder, forKey: "RecordingFolder")
        defaults.set(skipBack, forKey: "SkipBack")
        defaults.set(skipForward, forKey: "SkipForward")
        defaults.set(resumeAudio, forKey: "ResumeAudio")
        defaults.set(playerHotkeys, forKey: "PlayerHotkeys")
        defaults.set(builtInReceivers, forKey: "BuiltInReceivers")
        defaults.set(closeToMenuBar, forKey: "CloseToMenuBar")
        defaults.set(mediaPlayer.rawValue, forKey: "MediaPlayer")
        defaults.set(customPlayerPath, forKey: "CustomPlayerPath")
        defaults.set(customFolder, forKey: "PlaylistFolder")
    }

    static func validFolder(_ value: String) -> String? {
        let path = (value.trimmingCharacters(in: .whitespacesAndNewlines) as NSString).expandingTildeInPath
        guard path.hasPrefix("/"), !path.unicodeScalars.contains(where: { CharacterSet.controlCharacters.contains($0) })
        else { return nil }
        let normalized = URL(fileURLWithPath: path, isDirectory: true).standardizedFileURL.path
        return normalized == defaultFolder.path ? nil : normalized
    }
}
