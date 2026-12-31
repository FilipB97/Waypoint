import Foundation

/// Import serwerów z `~/.ssh/config`: Host, HostName, User, Port, IdentityFile, ProxyJump, LocalForward, Include, także z wzorcami
/// i zasadą, że wygrywa pierwsza znaleziona wartość. Odpowiednik `SshConfig` z Windows; oba przechodzą te same przypadki
/// z `tests/shared/ssh-config-cases.json`.
public struct SshConfig {
    /// Dostęp do plików, podstawiany w testach.
    public struct Files {
        public var home: String
        public var read: (String) -> String?
        public var exists: (String) -> Bool
        /// Pliki pasujące do wzorca z Include, alfabetycznie.
        public var glob: (String) -> [String]

        public init(home: String, read: @escaping (String) -> String?, exists: @escaping (String) -> Bool, glob: @escaping (String) -> [String]) {
            self.home = home; self.read = read; self.exists = exists; self.glob = glob
        }

        public static func disk(home: String = NSHomeDirectory()) -> Files {
            Files(home: home, read: { try? String(contentsOfFile: $0, encoding: .utf8) }, exists: { FileManager.default.fileExists(atPath: $0) }, glob: { pattern in
                let dir = (pattern as NSString).deletingLastPathComponent, name = (pattern as NSString).lastPathComponent
                let names = (try? FileManager.default.contentsOfDirectory(atPath: dir)) ?? []
                return names.filter { !$0.hasPrefix(".") && SshConfig.matches(pattern: name, $0) }.sorted().map { dir + "/" + $0 }
            })
        }
    }

    public struct Result: Sendable {
        /// Nowe serwery (bez tych, które już są na liście), pośrednie przed korzystającymi z nich.
        public var servers: [Server] = []
        public var alreadyOnList = 0
        /// Wpisy do Gita (User git): to nie są serwery do logowania.
        public var git = 0
        /// Wpisy z ProxyCommand, którego nie da się zamienić na serwer pośredni.
        public var proxyCommands: [String] = []
    }

    private typealias Condition = (String) -> Bool
    private struct Line { var when: [Condition]; var key: String; var args: [String]; var raw: String }

    private let files: Files
    private let defaultKeys: Bool
    private var lines: [Line] = []
    private var aliases: [String] = []

    private init(files: Files, defaultKeys: Bool) { self.files = files; self.defaultKeys = defaultKeys }

    /// `defaultKeys`: bez IdentityFile wskaż domyślny klucz; na Macu zbędne, bo robi to samo ssh. nil = pliku nie ma.
    public static func load(_ files: Files, path: String, existing: [Server], defaultKeys: Bool) -> Result? {
        guard let text = files.read(path) else { return nil }
        var c = SshConfig(files: files, defaultKeys: defaultKeys)
        c.parse(text, outer: [], depth: 0)
        var b = Builder(config: c, existing: existing)
        b.run()
        return b.result
    }

    // MARK: Czytanie

    private mutating func parse(_ text: String, outer: [Condition], depth: Int) {
        var when = outer
        for raw in text.split(whereSeparator: \.isNewline) {
            let line = raw.trimmingCharacters(in: .whitespaces)
            guard let first = line.first, first != "#", let end = line.firstIndex(where: { " \t=".contains($0) }), end > line.startIndex else { continue }
            let key = line[..<end].lowercased()
            var rest = line[end...].drop { $0 == " " || $0 == "\t" }
            if rest.first == "=" { rest = rest.dropFirst().drop { $0 == " " || $0 == "\t" } }
            let args = Self.split(rest)
            guard !args.isEmpty else { continue }
            switch key {
            case "host":
                when = outer + [{ Self.matches(args, $0) }]
                for a in args where !a.contains(where: { "*?!".contains($0) }) && !aliases.contains(a) && outer.allSatisfy({ $0(a) }) { aliases.append(a) }
            case "match":
                when = outer + [Self.matchCondition(args)]
            case "include":
                guard depth < 8 else { continue }
                for pattern in args {
                    for file in files.glob(rooted(pattern)) { if let t = files.read(file) { parse(t, outer: when, depth: depth + 1) } }
                }
            default:
                lines.append(Line(when: when, key: key, args: args, raw: String(rest)))
            }
        }
    }

    /// Podział na słowa z cudzysłowami; „#" zaczyna komentarz.
    private static func split(_ s: Substring) -> [String] {
        var out: [String] = [], word = "", quoted = false, any = false
        for c in s {
            if c == "\"" { quoted.toggle(); any = true; continue }
            if !quoted && (c == " " || c == "\t") {
                if any { out.append(word); word = ""; any = false }
                continue
            }
            if !quoted && !any && c == "#" { break }
            word.append(c)
            any = true
        }
        if any { out.append(word) }
        return out
    }

    private static func matches(_ patterns: [String], _ alias: String) -> Bool {
        var hit = false
        for p in patterns {
            let not = p.hasPrefix("!")
            guard matches(pattern: not ? String(p.dropFirst()) : p, alias) else { continue }
            if not { return false }
            hit = true
        }
        return hit
    }

    static func matches(pattern: String, _ text: String) -> Bool {
        let re = NSRegularExpression.escapedPattern(for: pattern).replacingOccurrences(of: "\\*", with: ".*").replacingOccurrences(of: "\\?", with: ".")
        return text.range(of: "^" + re + "$", options: [.regularExpression, .caseInsensitive]) != nil
    }

    /// Warunki inne niż nazwa (exec, user, final…) zależą od chwili łączenia, więc takie bloki pomijamy.
    private static func matchCondition(_ args: [String]) -> Condition {
        if args.count == 1 && args[0].lowercased() == "all" { return { _ in true } }
        if args.count == 2 && ["host", "originalhost"].contains(args[0].lowercased()) {
            let patterns = args[1].split(separator: ",").map(String.init)
            return { matches(patterns, $0) }
        }
        return { _ in false }
    }

    private func tilde(_ p: String) -> String { p == "~" ? files.home : p.hasPrefix("~/") ? files.home + p.dropFirst() : p }
    private func rooted(_ p: String) -> String { let t = tilde(p); return t.hasPrefix("/") ? t : files.home + "/.ssh/" + t }

    // MARK: Wartości dla jednego hosta

    private func all(_ alias: String, _ key: String) -> [Line] { lines.filter { $0.key == key && $0.when.allSatisfy { $0(alias) } } }
    private func first(_ alias: String, _ key: String) -> String { all(alias, key).first?.args[0] ?? "" }

    private func expand(_ text: String, host: String, user: String, alias: String) -> String {
        var out = "", it = text.makeIterator()
        while let c = it.next() {
            guard c == "%" else { out.append(c); continue }
            switch it.next() {
            case nil: out += "%"
            case "%"?: out += "%"
            case "h"?: out += host
            case "d"?: out += files.home
            case "r"?: out += user
            case "n"?: out += alias
            case let o?: out += "%" + String(o)
            }
        }
        return out
    }

    // MARK: Budowanie listy

    private struct Builder {
        let config: SshConfig
        let existingIds: Set<String>
        var result = Result()
        var servers: [String: Server] = [:]   // id → serwer (nowy albo z listy)
        var made: [String: String] = [:]      // „user@alias:port" → id
        var known: [String: String] = [:]     // klucz duplikatu → id

        init(config: SshConfig, existing: [Server]) {
            self.config = config
            existingIds = Set(existing.map(\.id))
            for s in existing where s.proto == .ssh {
                servers[s.id] = s
                let key = Self.duplicateKey(s)
                if known[key] == nil { known[key] = s.id }
            }
        }

        static func duplicateKey(_ s: Server) -> String { "\(s.host):\(s.port):\(s.username)|\(s.sshServerId)".lowercased() }

        mutating func run() {
            var order: [String] = []
            for alias in config.aliases {
                if config.first(alias, "user") == "git" { result.git += 1; continue }
                let before = order.count
                var path = Set<String>()
                let id = ensure(alias, user: "", port: 0, &path, &order)
                if let id, order.count == before, existingIds.contains(id) { result.alreadyOnList += 1 }
            }
            result.servers = order.compactMap { servers[$0] }
        }

        /// Serwer dla nazwy z konfiguracji: już zrobiony, istniejący na liście albo nowy. nil = nazwa prowadzi w kółko.
        mutating func ensure(_ alias: String, user: String, port: Int, _ path: inout Set<String>, _ order: inout [String]) -> String? {
            let key = "\(user)@\(alias):\(port)".lowercased()
            if let done = made[key] { return done }
            guard path.insert(alias.lowercased()).inserted else { return nil }

            let hostName = config.first(alias, "hostname")
            var s = Server(name: alias, host: hostName.isEmpty ? alias : config.expand(hostName, host: alias, user: "", alias: ""), proto: .ssh, group: "SSH")
            s.username = user.isEmpty ? config.first(alias, "user") : user
            s.port = port > 0 ? port : Int(config.first(alias, "port")).flatMap { (1...65535).contains($0) ? $0 : nil } ?? 22

            if let via = jump(alias, &path, &order) { s.sshServerId = via }
            path.remove(alias.lowercased())

            keys(&s, alias)
            for l in config.all(alias, "localforward") { if let t = Self.tunnel(l.args), !s.tunnels.contains(t) { s.tunnels.append(t) } }

            // Drugi alias tego samego serwera („Host web web.example.com") i serwer, który już jest na liście.
            if let same = known[Self.duplicateKey(s)] { made[key] = same; return same }
            known[Self.duplicateKey(s)] = s.id
            made[key] = s.id
            servers[s.id] = s
            order.append(s.id)
            return s.id
        }

        func keys(_ s: inout Server, _ alias: String) {
            let agent = config.first(alias, "identityagent").lowercased(), add = config.first(alias, "addkeystoagent").lowercased()
            var useAgent = (!agent.isEmpty && agent != "none") || ["yes", "ask", "confirm"].contains(add)
            let host = s.host, user = s.username
            var list = config.all(alias, "identityfile").map { $0.args[0] }.filter { $0.lowercased() != "none" }
                .map { config.expand(config.tilde($0), host: host, user: user, alias: alias) }
            // Klucz publiczny w IdentityFile (np. 1Password) znaczy: prywatny trzyma agent.
            let count = list.count
            list.removeAll { $0.lowercased().hasSuffix(".pub") }
            if list.count != count { useAgent = true }
            if list.isEmpty && config.defaultKeys && !useAgent {
                list = ["id_ed25519", "id_ecdsa", "id_rsa"].map { config.files.home + "/.ssh/" + $0 }.filter(config.files.exists)
            }
            s.privateKeyPath = list.first(where: config.files.exists) ?? list.first ?? ""
            // Mac i tak pyta agenta; pole jest dla Windows, gdy lista jest wspólna.
            if useAgent { s.extra["SshAgent"] = .bool(true) }
        }

        /// Dawny zapis ProxyJump: „ssh -W %h:%p brama" albo „ssh brama -W %h:%p", ewentualnie z „nc %h %p".
        static let oldJump = #"^\S*ssh(?:\.exe)?\s+(?:-q\s+)?(?:-W\s+\S+\s+([^\s-]\S*)|([^\s-]\S*)\s+(?:-W\s+\S+|(?:exec\s+)?nc\s+(?:-\S+\s+)*%h\s+%p))\s*$"#

        mutating func jump(_ alias: String, _ path: inout Set<String>, _ order: inout [String]) -> String? {
            // ProxyJump i ProxyCommand wykluczają się; liczy się to, co w pliku jest pierwsze.
            guard let line = config.lines.first(where: { ($0.key == "proxyjump" || $0.key == "proxycommand") && $0.when.allSatisfy { $0(alias) } }),
                  line.args[0].lowercased() != "none" else { return nil }
            var spec = line.args[0]
            if line.key == "proxycommand" {
                let raw = line.raw.trimmingCharacters(in: CharacterSet(charactersIn: " \t\""))
                guard let re = try? NSRegularExpression(pattern: Self.oldJump, options: .caseInsensitive),
                      let m = re.firstMatch(in: raw, range: NSRange(raw.startIndex..., in: raw)),
                      let r = Range(m.range(at: 1), in: raw) ?? Range(m.range(at: 2), in: raw) else {
                    if !result.proxyCommands.contains(alias) { result.proxyCommands.append(alias) }
                    return nil
                }
                spec = String(raw[r])
            }

            // „a,b": najpierw a, potem przez niego b, a cel przez b.
            var via: String?
            for hop in spec.split(separator: ",") {
                var h = hop.trimmingCharacters(in: .whitespaces), user = "", port = 0
                if h.lowercased().hasPrefix("ssh://") { h = String(h.dropFirst(6)); while h.hasSuffix("/") { h.removeLast() } }
                if let at = h.lastIndex(of: "@") { user = String(h[..<at]); h = String(h[h.index(after: at)...]) }
                if let colon = h.lastIndex(of: ":"), colon > h.startIndex, h.firstIndex(of: ":") == colon || h.hasPrefix("["), let p = Int(h[h.index(after: colon)...]) {
                    port = p
                    h = String(h[..<colon])
                }
                guard let id = ensure(h.trimmingCharacters(in: CharacterSet(charactersIn: "[]")), user: user, port: port, &path, &order) else { return via }
                if let via, id != via, order.contains(id), var s = servers[id], s.sshServerId.isEmpty {
                    known.removeValue(forKey: Self.duplicateKey(s))
                    s.sshServerId = via
                    known[Self.duplicateKey(s)] = id
                    servers[id] = s
                }
                via = id
            }
            return via
        }

        /// „8080 localhost:80" → „8080:localhost:80". Adres nasłuchu pomijamy: Waypoint słucha tylko na tym komputerze.
        static func tunnel(_ args: [String]) -> String? {
            guard args.count >= 2 else { return nil }
            let local = args[0].split(separator: ":", omittingEmptySubsequences: false).last.map(String.init) ?? ""
            let spec = local + ":" + args[1]
            // Tylko prosta postać port:host:port, wspólna z Windows.
            return SshCommand.isValidTunnel(spec) && spec.filter({ $0 == ":" }).count == 2 ? spec : nil
        }
    }
}
