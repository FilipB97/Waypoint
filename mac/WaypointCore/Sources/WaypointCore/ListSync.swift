import Foundation

public typealias JSONObject = [String: JSONValue]

/// Wpis wspólnej listy: czas zmiany (ms, UTC) i treść; bez treści = usunięty.
public struct SyncEntry: Equatable, Sendable {
    public var time: Int64
    public var data: JSONObject?
    public var deleted: Bool { data == nil }

    public init(time: Int64, data: JSONObject?) { self.time = time; self.data = data }

    /// Zapis niezależny od kolejności pól; po nim poznajemy, czy coś się zmieniło.
    var canonical: String { data.map { ListSync.canonical(.object($0)) } ?? "" }
}

/// Zawartość pliku `waypoint-sync.json` i lokalnego stanu — odpowiednik `SyncDocument` z Windows (docs/specs/sync.md).
public struct SyncDocument: Equatable, Sendable {
    public static let format = "waypoint-sync"
    public static let version = 1

    public enum Problem: Error, Equatable {
        /// Uszkodzony plik albo z innego programu.
        case notOurs
        /// Zapisany przez nowszą wersję Waypointa.
        case newer
    }

    public var servers: [String: SyncEntry] = [:]
    public var profiles: [String: SyncEntry] = [:]
    public var orderTime: Int64 = 0
    public var order: [String] = []

    public init() {}

    public init(data: Data) throws {
        guard case .object(let root)? = try? JSONDecoder().decode(JSONValue.self, from: data), root["format"] == .string(Self.format),
              case .number(let v)? = root["version"] else { throw Problem.notOurs }
        if Int(v) > Self.version { throw Problem.newer }
        servers = try Self.read(root["servers"])
        profiles = try Self.read(root["profiles"])
        if case .object(let o)? = root["order"] {
            guard case .number(let t)? = o["t"] else { throw Problem.notOurs }
            orderTime = Int64(t)
            if case .array(let ids)? = o["ids"] { order = ids.compactMap { if case .string(let s) = $0 { return s } else { return nil } } }
        }
    }

    private static func read(_ value: JSONValue?) throws -> [String: SyncEntry] {
        guard case .object(let map)? = value else { return [:] }
        return try map.mapValues { v in
            guard case .object(let e) = v, case .number(let t)? = e["t"] else { throw Problem.notOurs }
            if case .object(let d)? = e["data"] { return SyncEntry(time: Int64(t), data: d) }
            guard e["deleted"] == .bool(true) else { throw Problem.notOurs }
            return SyncEntry(time: Int64(t), data: nil)
        }
    }

    var json: JSONValue {
        func write(_ m: [String: SyncEntry]) -> JSONValue {
            .object(m.mapValues { e in
                .object(e.data.map { ["t": .number(Double(e.time)), "data": .object($0)] } ?? ["t": .number(Double(e.time)), "deleted": .bool(true)])
            })
        }
        return .object(["format": .string(Self.format), "version": .number(Double(Self.version)), "servers": write(servers), "profiles": write(profiles),
                        "order": .object(["t": .number(Double(orderTime)), "ids": .array(order.map(JSONValue.string))])])
    }

    public func serialized() throws -> Data {
        let e = JSONEncoder()
        e.outputFormatting = [.prettyPrinted, .sortedKeys, .withoutEscapingSlashes]
        return try e.encode(json)
    }
}

/// Scalanie listy serwerów między komputerami: dla każdego wpisu wygrywa nowsza zmiana. Odpowiednik `ListSync` z Windows; oba
/// przechodzą te same przypadki z `tests/shared/sync-cases.json`.
public enum ListSync {
    public struct Result: Sendable {
        public var document: SyncDocument
        /// Lista po scaleniu, w kolejności do pokazania: pełne obiekty z polami lokalnymi.
        public var servers: [JSONObject]
        public var profiles: [JSONObject]
        /// Id usunięte przez inny komputer (do usunięcia haseł).
        public var removedServers: [String]
        public var removedProfiles: [String]
        /// Pierwsze dołączenie: lokalne Id zastąpione Id ze wspólnej listy (stare → nowe), do przeniesienia haseł.
        public var serverIds: [String: String]
        public var profileIds: [String: String]
        public var localChanged: Bool
        /// Ile serwerów doszło z innych komputerów.
        public var added: Int
    }

    private static let tombstoneMs: Int64 = 180 * 24 * 3600 * 1000

    /// Pola, które należą do komputera, a nie do listy.
    private static let localFields: Set<String> = ["Id", "SchemaVersion", "Status", "Initials", "PrivateKeyPath", "SavePassword"]
    private static let localProtocols: Set<String> = ["Rest", "Serial"]

    /// Wartości domyślne: Windows zapisuje je zawsze, Mac wcale, a znaczą to samo co brak pola.
    private static let defaults: [String: JSONValue] = [
        "UseWindowsAccount": .bool(false), "FtpEncryption": .number(0), "FtpAnonymous": .bool(false), "Pinned": .bool(false), "RedirectClipboard": .bool(true),
        "RedirectDrives": .bool(false), "RedirectPrinters": .bool(false), "AudioMode": .number(0), "KeyboardHookMode": .number(-1), "AuthenticationLevel": .number(2),
        "UseAllMonitors": .bool(false), "AdminSession": .bool(false), "GatewayUsageMethod": .number(0), "SshAgent": .bool(false),
    ]

    /// `state`: stan po ostatnim scaleniu, nil = pierwsze dołączenie. `remote`: wspólny plik i ewentualne kopie konfliktowe.
    /// `now`: czas w ms (UTC).
    public static func merge(servers original: [JSONObject], profiles originalProfiles: [JSONObject], state: SyncDocument?, remote: [SyncDocument], now: Int64) -> Result {
        var servers = original, profiles = originalProfiles
        var serverIds: [String: String] = [:], profileIds: [String: String] = [:]
        if state == nil && !remote.isEmpty {
            profileIds = matchIds(profiles, remote.map(\.profiles), ["Name", "Domain", "Username"])
            profiles = profiles.map { rename($0, ["Id": profileIds]) }
            serverIds = matchIds(servers.filter(isShared), remote.map(\.servers), ["Protocol", "Host", "Port", "Username", "Name"])
            servers = servers.map { rename($0, ["Id": serverIds, "SshServerId": serverIds, "CredentialProfileId": profileIds]) }
        }

        var doc = SyncDocument()
        let shared = servers.filter(isShared)
        doc.servers = mergeKind(shared, state?.servers, remote.map(\.servers), first: state == nil, now)
        doc.profiles = mergeKind(profiles, state?.profiles, remote.map(\.profiles), first: state == nil, now)
        mergeOrder(shared.map(id), state, remote, now, &doc)

        var newServers = apply(shared, doc.servers, doc.order)
        let position = Dictionary(profiles.enumerated().map { (id($1), $0) }, uniquingKeysWith: { a, _ in a })
        let profileOrder = doc.profiles.filter { !$0.value.deleted }.keys.sorted {
            let a = position[$0] ?? .max, b = position[$1] ?? .max
            return a != b ? a < b : less($0, $1)
        }
        let newProfiles = apply(profiles, doc.profiles, profileOrder)

        // Wpisy, które zostają na tym komputerze (REST, COM), wracają na swoje miejsca: za tym samym sąsiadem co dotąd.
        for (i, s) in servers.enumerated() where !isShared(s) {
            if i == 0 { newServers.insert(s, at: 0); continue }
            let before = id(servers[i - 1])
            let after = newServers.firstIndex { id($0) == before }
            newServers.insert(s, at: after.map { $0 + 1 } ?? newServers.count)
        }

        func same(_ a: [JSONObject], _ b: [JSONObject]) -> Bool {
            a.count == b.count && zip(a, b).allSatisfy { id($0) == id($1) && clean($0) == clean($1) }
        }
        let had = Set(servers.map(id))
        return Result(document: doc, servers: newServers, profiles: newProfiles,
                      removedServers: shared.map(id).filter { doc.servers[$0]?.deleted ?? true },
                      removedProfiles: profiles.map(id).filter { doc.profiles[$0]?.deleted ?? true },
                      serverIds: serverIds, profileIds: profileIds,
                      localChanged: !serverIds.isEmpty || !profileIds.isEmpty || !same(servers, newServers) || !same(profiles, newProfiles),
                      added: newServers.filter { !had.contains(id($0)) }.count)
    }

    /// Opis listy, którą aplikacja sama zapisała. Inny przy starcie = plik zmieniło coś z zewnątrz (uszkodzenie, odtworzenie kopii);
    /// brakujących serwerów nie wolno wtedy uznać za usunięte przez użytkownika.
    public static func fingerprint(servers: [JSONObject], profiles: [JSONObject]) -> String {
        [servers, profiles].map { list in list.map { id($0) + "=" + canonical(.object(clean($0))) + "\n" }.joined() + "--\n" }.joined()
    }

    private static func isShared(_ s: JSONObject) -> Bool { !localProtocols.contains(text(s, "Protocol")) }
    private static func id(_ o: JSONObject) -> String { text(o, "Id") }
    private static func text(_ o: JSONObject, _ key: String) -> String {
        switch o[key] {
        case .string(let s)?: return s
        case nil, .null?: return ""
        case let v?: return canonical(v)
        }
    }

    private static func mergeKind(_ local: [JSONObject], _ state: [String: SyncEntry]?, _ remotes: [[String: SyncEntry]], first: Bool, _ now: Int64) -> [String: SyncEntry] {
        var to: [String: SyncEntry] = [:]
        // 1. Co zmieniło się na tym komputerze od ostatniego scalenia.
        for item in local {
            let key = id(item), data = clean(item)
            if let known = state?[key] {
                to[key] = !known.deleted && known.data == data ? known : SyncEntry(time: max(now, known.time + 1), data: data)
            } else {
                // Przy dołączaniu ten sam serwer bierzemy ze wspólnego pliku, dlatego nasz dostaje najstarszy czas. Usunięty
                // tam, a obecny u nas, wraca: dołączenie nie może niczego skasować.
                let theirs = first && remotes.contains { $0[key].map { !$0.deleted } ?? false }
                to[key] = SyncEntry(time: theirs ? 1 : now, data: data)
            }
        }
        for (key, known) in state ?? [:] where to[key] == nil {
            to[key] = known.deleted ? known : SyncEntry(time: max(now, known.time + 1), data: nil)
        }
        // 2. Nowsza zmiana wygrywa.
        for remote in remotes {
            for (key, theirs) in remote where to[key].map({ newer(theirs, than: $0) }) ?? true { to[key] = theirs }
        }
        // Ślad po usunięciu trzymamy, dopóki jakiś komputer mógł go nie widzieć; ten, który dotyczy naszego wpisu, zawsze.
        let mine = Set(local.map(id))
        return to.filter { !($0.value.deleted && $0.value.time < now - tombstoneMs && !mine.contains($0.key)) }
    }

    private static func newer(_ a: SyncEntry, than b: SyncEntry) -> Bool {
        a.time != b.time ? a.time > b.time : a.deleted != b.deleted ? b.deleted : less(b.canonical, a.canonical)
    }

    /// Porządek po jednostkach UTF-16, taki sam jak `string.CompareOrdinal` w Windows.
    private static func less(_ a: String, _ b: String) -> Bool { a.utf16.lexicographicallyPrecedes(b.utf16) }

    private static func mergeOrder(_ local: [String], _ state: SyncDocument?, _ remote: [SyncDocument], _ now: Int64, _ doc: inout SyncDocument) {
        var ids = local, time = now
        if let state {
            // Dodanie albo usunięcie serwera to nie przestawienie: liczy się wzajemna kolejność tych, które były i są.
            let mine = Set(local), known = Set(state.order)
            let moved = state.order.filter(mine.contains) != local.filter(known.contains)
            time = moved ? max(now, state.orderTime + 1) : state.orderTime
            if !moved { ids = state.order }
        } else if !remote.isEmpty {
            time = 0   // dołączanie: kolejność wspólna
        }
        // Remis rozstrzygamy na listach sprowadzonych do tych samych, istniejących serwerów. Inaczej wynik zależałby od tego,
        // co dany komputer widział wcześniej, i komputery nie doszłyby do jednej kolejności.
        let entries = doc.servers
        let live = entries.filter { !$0.value.deleted }.sorted { $0.value.time != $1.value.time ? $0.value.time < $1.value.time : less($0.key, $1.key) }.map(\.key)
        func complete(_ list: [String]) -> [String] {
            var seen = Set<String>()
            let kept = list.filter { entries[$0].map { !$0.deleted } ?? false && seen.insert($0).inserted }
            return kept + live.filter { !seen.contains($0) }   // nowe na końcu, od najstarszego
        }
        ids = complete(ids)
        for r in remote where r.orderTime >= time {
            let theirs = complete(r.order)
            if r.orderTime > time || less(ids.joined(separator: "\n"), theirs.joined(separator: "\n")) { ids = theirs; time = r.orderTime }
        }
        doc.order = ids
        doc.orderTime = time
    }

    private static func apply(_ local: [JSONObject], _ merged: [String: SyncEntry], _ order: [String]) -> [JSONObject] {
        let mine = Dictionary(local.map { (id($0), $0) }, uniquingKeysWith: { a, _ in a })
        return order.compactMap { key in
            guard var o = merged[key]?.data else { return nil }
            o["Id"] = .string(key)
            for (k, v) in mine[key] ?? [:] where k != "Id" && localFields.contains(k) { o[k] = v }
            return o
        }
    }

    // MARK: Pierwsze dołączenie: ten sam serwer pod innym Id

    private static func matchIds(_ local: [JSONObject], _ remotes: [[String: SyncEntry]], _ fields: [String]) -> [String: String] {
        func key(_ o: JSONObject) -> String { fields.map { text(o, $0).trimmingCharacters(in: .whitespacesAndNewlines).lowercased() }.joined(separator: "\n") }
        let ids = Set(local.map(id)), taken = Set(remotes.flatMap(\.keys))
        var theirs: [String: String] = [:]
        for r in remotes {
            for (k, e) in r.sorted(by: { less($0.key, $1.key) }) where !ids.contains(k) {
                if let d = e.data, theirs[key(d)] == nil { theirs[key(d)] = k }
            }
        }
        var map: [String: String] = [:]
        // Serwer, którego Id jest już we wspólnym pliku, zostaje przy swoim.
        for o in local {
            if let found = theirs.removeValue(forKey: key(clean(o))), !taken.contains(id(o)) { map[id(o)] = found }
        }
        return map
    }

    private static func rename(_ o: JSONObject, _ maps: [String: [String: String]]) -> JSONObject {
        var c = o
        for (field, ids) in maps { if let new = ids[text(o, field)] { c[field] = .string(new) } }
        return c
    }

    // MARK: Postać kanoniczna

    /// Treść wpisu do wspólnego pliku: bez pól lokalnych, pustych i domyślnych.
    static func clean(_ o: JSONObject) -> JSONObject {
        o.filter { k, v in !localFields.contains(k) && v != .null && v != .string("") && v != .array([]) && defaults[k] != v }
    }

    static func canonical(_ v: JSONValue) -> String {
        switch v {
        case .null: return "null"
        case .bool(let b): return b ? "true" : "false"
        case .number(let n): return n.rounded(.down) == n && abs(n) < 1e15 ? String(Int64(n)) : String(n)
        case .string(let s): return quote(s)
        case .array(let a): return "[" + a.map(canonical).joined(separator: ",") + "]"
        case .object(let o): return "{" + o.sorted { less($0.key, $1.key) }.map { quote($0.key) + ":" + canonical($0.value) }.joined(separator: ",") + "}"
        }
    }

    private static func quote(_ s: String) -> String {
        var out = "\""
        for c in s.unicodeScalars {
            if c == "\"" || c == "\\" { out.unicodeScalars.append("\\"); out.unicodeScalars.append(c) }
            else if c.value < 0x20 { let h = String(c.value, radix: 16); out += "\\u" + String(repeating: "0", count: 4 - h.count) + h }
            else { out.unicodeScalars.append(c) }
        }
        return out + "\""
    }
}
