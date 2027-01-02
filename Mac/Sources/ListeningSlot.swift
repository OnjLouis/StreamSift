import Foundation

struct ListeningSlot {
    let data: [String]
    let dial, assigned, start, end, first, last: Int
    let search: String
    private(set) var label: String
    private var listings: [ListeningSlot]?
    var name: String { data[4] }
    var mode: String { data[2] }
    var key: String { "\(dial)-\(mode)" }
    var type: String { data[3] }

    static func mhz(_ hz: Int) -> String { String(describing: Decimal(hz) / 1000000) }

    init?(_ line: Substring) {
        let fields = line.split(separator: "\t", omittingEmptySubsequences: false).map(String.init)
        guard fields.count == 15, let hz = Int(fields[0]), let carrier = Int(fields[1]) else { return nil }
        dial = hz
        assigned = carrier
        data = fields
        start = Int(fields[7].prefix(4)) ?? 0
        end = Int(fields[7].suffix(4)) ?? 0
        first = Int(fields[9]) ?? 0
        last = Int(fields[10]) ?? 0
        let when = fields[7].isEmpty ? fields[11] : "\(fields[11]) \(fields[7]) UTC"
        label = [fields[4], Self.mhz(hz) + " MHz " + fields[2], fields[5], fields[6], when]
            .filter { !$0.isEmpty }.joined(separator: ", ")
        search = ["", label, fields[3], fields[12], fields[13], fields[14], Self.mhz(carrier),
                  String(describing: Decimal(hz)/1000), String(describing: Decimal(carrier)/1000)].joined(separator: " ").lowercased()
    }

    struct Clock {
        var today, yesterday: Int
        var day, previous: String
        var time: Int
        init(_ date: Date = Date()) {
            var cal = Calendar(identifier: .gregorian)
            cal.timeZone = TimeZone(secondsFromGMT: 0)!
            func stamp(_ instant: Date) -> Int {
                cal.component(.year, from: instant) * 10000 + cal.component(.month, from: instant) * 100 + cal.component(.day, from: instant)
            }
            today = stamp(date)
            yesterday = stamp(date.addingTimeInterval(-86400))
            let weekday = cal.component(.weekday, from: date)
            day = String((weekday + 5) % 7 + 1)
            previous = String((weekday + 4) % 7 + 1)
            time = cal.component(.hour, from: date) * 100 + cal.component(.minute, from: date)
        }
    }

    func scheduled(_ clock: Clock) -> Bool {
        let previous = end < start && clock.time < end
        if !previous && (clock.time < start || (start <= end && clock.time >= end)) { return false }
        let date = previous ? clock.yesterday : clock.today
        return first <= date && date <= last && data[8].contains(previous ? clock.previous : clock.day)
    }

    @MainActor static var source = "EiBi"
    static func credit(_ text: String) -> String {
        let fields = text.prefix(100).split(separator: "|")
        return fields.count > 1 ? fields[1].trimmingCharacters(in: .whitespaces) : "EiBi"
    }
    @MainActor static var entries: [ListeningSlot] = {
        let content: String
        if let cache = ScheduleUpdates.saved() {
            content = cache.1
        } else {
            #if os(macOS)
            content = bundledSchedule()
            #else
            guard let path = Bundle.main.url(forResource: "Frequencies", withExtension: "tsv"),
                  let text = try? String(contentsOf: path, encoding: .utf8) else { return [] }
            content = text
            #endif
        }
        source = credit(content)
        return content.split(whereSeparator: \.isNewline).compactMap(ListeningSlot.init)
    }()
    @MainActor static private(set) var generation = 0
    static func update() { Task { await ScheduleUpdates.shared.check() } }
    static func refresh() async -> String { await ScheduleUpdates.shared.check(manual: true) }
    @MainActor static func replace(_ rows: [ListeningSlot], source: String) {
        entries = rows
        self.source = credit(source)
        generation += 1
    }
    @MainActor static let categories = ["All types"] + Set(entries.map(\.type)).sorted()
    static let sorts = ["Frequency", "Station", "Country", "Mode"]
    static var stars: Set<String> { Set(UserDefaults.standard.stringArray(forKey: "FrequencyFavourites") ?? []) }
    var starred: Bool { Self.stars.contains(key) }
    func toggle() {
        var set = Self.stars
        if !set.insert(key).inserted { set.remove(key) }
        UserDefaults.standard.set(Array(set), forKey: "FrequencyFavourites")
    }
    @MainActor var details: String {
        if let listings {
            return listings.map { $0.label + ". " + $0.type + ". " + $0.data[12] }.joined(separator: "\n\n")
        }
        let others = Set(Self.entries.filter { $0.name == name && $0.dial != dial }.map(\.dial)).sorted()
        let state = scheduled(Clock()) ? "Scheduled now." : (data[8].isEmpty ? "Activity varies." : "Outside the listed schedule.")
        let other = others.isEmpty ? "" : "Also on " + others.prefix(6).map(Self.mhz).joined(separator: ", ") + " MHz."
        return [type, state, data[12], dial == assigned ? "" : "Assigned \(Self.mhz(assigned)) MHz.", other,
                first == 0 ? "" : "\(Self.source) \(first) to \(last)"].filter { !$0.isEmpty }.joined(separator: " ")
    }
    @MainActor static func identify(_ hz: Int) -> String {
        let clock = Clock()
        var hits = [String]()
        for entry in entries where (entry.dial == hz || entry.assigned == hz) && entry.scheduled(clock) {
            let name = "\(entry.name) (\(Self.mhz(entry.dial)) \(entry.mode))"
            if !hits.contains(name) { hits.append(name) }
            if hits.count == 3 { break }
        }
        return hits.isEmpty ? "" : " Scheduled here: " + hits.joined(separator: ", ") + "."
    }

    @MainActor static func receiverCountry(_ locations: String...) -> String? {
        let names = Set(entries.map { $0.data[5] }).filter { !$0.isEmpty }.sorted { $0.count > $1.count }
        let aliases = ["GB":"United Kingdom", "UK":"United Kingdom", "ENGLAND":"United Kingdom",
                       "SCOTLAND":"United Kingdom", "WALES":"United Kingdom", "USA":"United States", "US":"United States",
                       "DE":"Germany", "DEUTSCHLAND":"Germany", "NL":"The Netherlands", "NETHERLANDS":"The Netherlands",
                       "NEDERLAND":"The Netherlands", "BR":"Brasil", "BRAZIL":"Brasil", "TAIWAN":"Taiwan *",
                       "CZ":"Czech Republic", "CZECHIA":"Czech Republic", "NZ":"New Zealand", "AU":"Australia"]
        for location in locations {
            let words = location.uppercased().split { !$0.isLetter && !$0.isNumber }
            guard let last = words.last else { continue }
            let place = words.joined(separator: " ")
            if let country = names.first(where: { place == $0.uppercased() || place.hasSuffix(" " + $0.uppercased()) }) { return country }
            if let country = aliases[String(last)], names.contains(country) { return country }
        }
        return nil
    }

    static func current(_ rows: [ListeningSlot], _ hz: Int, _ mode: String) -> Int? {
        let clock = Clock()
        var best: Int?, score = -1
        for (index, row) in rows.enumerated() where row.dial == hz || row.assigned == hz {
            let rank = (row.dial == hz ? 4 : 0) + (row.mode == mode ? 2 : 0) + (row.scheduled(clock) ? 1 : 0)
            if rank > score { best = index; score = rank }
        }
        return best
    }

    @MainActor static func find(_ range: ClosedRange<Int>, _ modes: Set<String>, _ query: String, _ type: Int,
                     _ sort: Int, _ now: Bool, _ saved: Bool, country: String? = nil, compact: Bool = false) -> [ListeningSlot] {
        let clock = Clock(), favourites = stars
        var terms = [String](), lower = 0.0, upper = Double.greatestFiniteMagnitude
        for word in query.lowercased().replacingOccurrences(of: ",", with: ".").split(separator: " ") {
            let parts = word.split(separator: "-")
            if parts.count == 2, let a = Double(parts[0]), let b = Double(parts[1]) { lower = a * 1e6; upper = b * 1e6 }
            else if word.contains("."), let value = Decimal(string: String(word), locale: Locale(identifier: "en_US_POSIX")) { terms.append(" " + String(describing: value)) }
            else { terms.append((word.allSatisfy { $0.isNumber } ? " " : "") + String(word)) }
        }
        func inside(_ hz: Int) -> Bool { Double(hz) >= lower && Double(hz) <= upper }
        let rows = entries.filter { row in
            (country == nil || row.data[5] == country) && range.contains(row.dial) && modes.contains(row.mode) && (inside(row.dial) || inside(row.assigned))
            && (type == 0 || row.type == categories[type]) && (!now || row.scheduled(clock))
            && (!saved || favourites.contains(row.key)) && terms.allSatisfy { row.search.contains($0) }
        }
        let index = [0, 4, 5, 2][sort]
        let ordered = sort == 0 ? rows : rows.sorted { $0.data[index] < $1.data[index] }
        guard compact else { return ordered }
        var groups = Dictionary(grouping: ordered, by: \.key)
        return ordered.compactMap { row in
            guard let group = groups.removeValue(forKey: row.key) else { return nil }
            if group.count == 1 { return row }
            var item = row
            item.listings = group
            item.label = "Multiple listings (\(group.count)), \(mhz(row.dial)) MHz \(row.mode)"
            return item
        }
    }
}
import CryptoKit

private actor ScheduleUpdates {
    static let shared = ScheduleUpdates()
    static let bundled = 2026123001
    private static let key = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEaNQ96Miia5tln8k1rPT5SYHKG0Fz4MFA/IAcEyqumnVdffXQohPzn4ncGGZgMv92r5y5QtA8NT/5ENUsthIwxw=="
    private static let limit = 10_000_000
    private static let maximumRows = 100_000
    static let file = FileManager.default.urls(for: .cachesDirectory, in: .userDomainMask)[0]
        .appendingPathComponent("StreamSiftSchedule.dat")

    static func revision(_ header: Data, payload: Data? = nil) -> Int? {
        guard header.count < 256, let manifest = String(data: header, encoding: .ascii) else { return nil }
        let pieces = manifest.split(separator: " ")
        guard pieces.count == 4, pieces[0] == "StreamSift-1", pieces[1].count == 10,
              let number = Int(pieces[1]), number >= bundled, pieces[2].count == 64,
              let bytes = Data(base64Encoded: key), let verifier = try? P256.Signing.PublicKey(derRepresentation: bytes),
              let raw = Data(base64Encoded: String(pieces[3])), let signature = try? P256.Signing.ECDSASignature(rawRepresentation: raw),
              verifier.isValidSignature(signature, for: Data(pieces.prefix(3).joined(separator: " ").utf8)) else { return nil }
        if let payload {
            let hash = SHA256.hash(data: payload).map { String(format: "%02X", $0) }.joined()
            if hash != pieces[2] { return nil }
        }
        return number
    }

    static func saved() -> (Int, String)? {
        guard let data = try? Data(contentsOf: file, options: .mappedIfSafe), data.count < limit + 256,
              let split = data.firstIndex(of: 10), split < 256 else { return nil }
        let body = data.suffix(from: split + 1)
        guard let version = revision(data.prefix(split), payload: body), version > bundled,
              let text = String(data: body, encoding: .utf8) else { return nil }
        return (version, text)
    }

    private func download(_ suffix: String, maximum: Int) async throws -> Data {
        let url = URL(string: "https://onj.me/streamsift/frequencies." + suffix)!
        var request = URLRequest(url: url, cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: 45)
        if let version = Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String {
            request.setValue("StreamSift/\(version) (macOS)", forHTTPHeaderField: "User-Agent")
        }
        request.httpShouldHandleCookies = false
        let (bytes, response) = try await URLSession.shared.bytes(for: request)
        guard (response as? HTTPURLResponse)?.statusCode == 200, response.url == url,
              response.expectedContentLength <= maximum else { throw URLError(.badServerResponse) }
        var result = Data()
        for try await byte in bytes {
            guard result.count < maximum else { throw URLError(.dataLengthExceedsMaximum) }
            result.append(byte)
        }
        return result
    }

    private static let manualInterval: TimeInterval = 12
    private static let automaticInterval: TimeInterval = 86_400
    private var pending: Task<String, Never>?

    func check(manual: Bool = false) async -> String {
        if let pending { return await pending.value }
        let defaults = UserDefaults.standard
        let now = Date().timeIntervalSince1970
        let age = now - defaults.double(forKey: "FrequencyScheduleCheck")
        if age >= 0 && age < (manual ? Self.manualInterval : Self.automaticInterval) {
            return "Please allow 12 seconds between directory checks."
        }
        defaults.set(now, forKey: "FrequencyScheduleCheck")
        let task = Task { await fetch() }
        pending = task
        defer { pending = nil }
        return await task.value
    }

    private func fetch() async -> String {
        do {
            var header = try await download("txt", maximum: 256)
            let current = Self.saved()?.0 ?? Self.bundled
            guard let revision = Self.revision(header), revision >= current else { throw URLError(.badServerResponse) }
            if revision == current { return "Frequency Directory is up to date." }
            let data = try await download("tsv", maximum: Self.limit)
            guard Self.revision(header, payload: data) == revision, let source = String(data: data, encoding: .utf8),
                  source.hasPrefix("# StreamSift 1 | EiBi ") else { throw URLError(.badServerResponse) }
            let rows = source.split(separator: "\n").compactMap(ListeningSlot.init)
            guard (1000...Self.maximumRows).contains(rows.count) else { throw URLError(.badServerResponse) }
            header.append(10)
            header.append(data)
            try header.write(to: Self.file, options: .atomic)
            await ListeningSlot.replace(rows, source: source)
            return "Frequency Directory updated."
        } catch {
            return "Could not update the Frequency Directory. Your existing listings are still available."
        }
    }
}
