import Foundation

/// Hasła z pliku eksportu Proton Pass (ZIP bez szyfrowania, JSON z tego ZIP-a albo CSV) i ich dopasowanie do serwerów i profili.
/// Odpowiednik `ProtonPassExport` z Windows, wspólne przypadki: tests/shared/proton-pass-cases.json.
public enum ProtonPassExport {
    /// Plik zaszyfrowany (PGP) albo w ogóle nie z Proton Pass.
    public enum Failure: Error, Equatable { case encrypted, unrecognized }

    public struct Login: Equatable, Sendable {
        public var title, vault, user, email, password: String
        /// Adresy z wpisu sprowadzone do samej nazwy komputera.
        public var hosts: [String]
        public var name: String { user.isEmpty ? email : user }
    }

    /// Serwer albo profil („profile:id"), który może dostać hasło. `id` = konto w Pęku kluczy. Profil nie ma adresu.
    public struct Target: Equatable, Identifiable, Sendable {
        public var id, name, host, user, domain: String
        public init(id: String, name: String, host: String, user: String, domain: String) {
            self.id = id; self.name = name; self.host = host; self.user = user; self.domain = domain
        }
    }

    public struct Match: Equatable, Identifiable, Sendable {
        public var target: Target
        /// Pasujące wpisy, najlepsze pierwsze.
        public var logins: [Login]
        /// Wpis pewny na tyle, żeby go zaznaczyć; nil = decyduje użytkownik.
        public var selected: Int?
        public var id: String { target.id }
    }

    // MARK: Plik

    /// ZIP rozpakowuje systemowy `unzip` prosto do pamięci, więc jawne hasła nie lądują na dysku drugi raz.
    public static func read(path: String) throws -> [Login] {
        if path.lowercased().hasSuffix(".pgp") { throw Failure.encrypted }
        guard let data = FileManager.default.contents(atPath: path) else { throw Failure.unrecognized }
        guard data.starts(with: [0x50, 0x4B]) else { return try parse(String(decoding: data, as: UTF8.self)) }
        func unzip(_ args: [String]) -> SshExec.Result? {
            try? SshExec.run(executable: "/usr/bin/unzip", arguments: args, environment: ["LANG": "en_US.UTF-8", "PATH": "/usr/bin:/bin"])
        }
        let names = (unzip(["-Z1", path])?.stdoutText ?? "").split(whereSeparator: \.isNewline).map(String.init)
        let files = names.map { ($0, ($0.split(separator: "/").last ?? "").lowercased()) }
        guard let entry = files.first(where: { $0.1 == "data.json" }) ?? files.first(where: { $0.1.hasSuffix(".json") }) else {
            throw files.contains { $0.1.hasSuffix(".pgp") } ? Failure.encrypted : .unrecognized
        }
        // Nazwa pliku jest dla unzip wzorcem, a te znaki mają w nim znaczenie.
        let literal = entry.0.map { "*?[]\\".contains($0) ? "\\\($0)" : String($0) }.joined()
        guard let out = unzip(["-p", path, literal]), out.status == 0 else { throw Failure.unrecognized }
        return try parse(out.stdoutText)
    }

    public static func parse(_ text: String) throws -> [Login] {
        let t = String(text.unicodeScalars.drop { $0 == "\u{FEFF}" || CharacterSet.whitespacesAndNewlines.contains($0) })
        if t.hasPrefix("-----BEGIN PGP") { throw Failure.encrypted }
        return t.hasPrefix("{") ? try fromJson(t) : try fromCsv(t)
    }

    private static func fromJson(_ text: String) throws -> [Login] {
        guard let root = try? JSONDecoder().decode(JSONObject.self, from: Data(text.utf8)) else { throw Failure.unrecognized }
        guard case .object(let vaults)? = root["vaults"] else { throw root["encrypted"] == .bool(true) ? Failure.encrypted : .unrecognized }
        var list: [Login] = []
        for key in vaults.keys.sorted() {
            guard case .object(let vault)? = vaults[key], case .array(let items)? = vault["items"] else { continue }
            for case .object(let item) in items {
                guard case .object(let data)? = item["data"], string(data["type"]).lowercased() == "login", case .object(let c)? = data["content"] else { continue }
                if item["state"] == .number(2) { continue }   // kosz
                var urls: [String] = []
                if case .array(let a)? = c["urls"] { urls = a.map { string($0) } }
                var title = ""
                if case .object(let m)? = data["metadata"] { title = string(m["name"]) }
                let user = string(c["itemUsername"])
                add(&list, title, string(vault["name"]), user.isEmpty ? string(c["username"]) : user, string(c["itemEmail"]), string(c["password"]), urls)
            }
        }
        return list
    }

    private static func string(_ v: JSONValue?) -> String { if case .string(let s)? = v { return s } else { return "" } }

    private static func fromCsv(_ text: String) throws -> [Login] {
        let rows = csvRows(text)
        let head = (rows.first ?? []).map { $0.trimmingCharacters(in: .whitespaces).lowercased() }
        guard head.contains("name"), head.contains("password") else { throw Failure.unrecognized }
        var list: [Login] = []
        for row in rows.dropFirst() {
            func cell(_ name: String) -> String { head.firstIndex(of: name).flatMap { $0 < row.count ? row[$0] : nil } ?? "" }
            if head.contains("type") && cell("type").lowercased() != "login" { continue }
            add(&list, cell("name"), cell("vault"), cell("username"), cell("email"), cell("password"), cell("url").split(separator: ",").map(String.init))
        }
        return list
    }

    /// Po znakach Unicode, nie po `Character`: „\r\n" to w Swifcie jeden znak.
    private static func csvRows(_ text: String) -> [[String]] {
        let u = Array(text.unicodeScalars)
        var rows: [[String]] = [], row: [String] = [], cell = String.UnicodeScalarView(), quoted = false, i = 0
        func endRow() { row.append(String(cell)); cell.removeAll(); if row.count > 1 || !row[0].isEmpty { rows.append(row) }; row = [] }
        while i < u.count {
            let c = u[i]
            if quoted {
                if c != "\"" { cell.append(c) }
                else if i + 1 < u.count && u[i + 1] == "\"" { cell.append(c); i += 1 }
                else { quoted = false }
            }
            else if c == "\"" { quoted = true }
            else if c == "," { row.append(String(cell)); cell.removeAll() }
            else if c == "\n" { endRow() }
            else if c != "\r" { cell.append(c) }
            i += 1
        }
        endRow()
        return rows
    }

    private static func add(_ list: inout [Login], _ title: String, _ vault: String, _ user: String, _ email: String, _ password: String, _ urls: [String]) {
        if password.isEmpty { return }
        func trim(_ s: String) -> String { s.trimmingCharacters(in: .whitespacesAndNewlines) }
        var hosts: [String] = []
        for h in urls.map(hostOf) where !h.isEmpty && !hosts.contains(h) { hosts.append(h) }
        list.append(Login(title: trim(title), vault: trim(vault), user: trim(user), email: trim(email), password: password, hosts: hosts))
    }

    // MARK: Dopasowanie

    /// Kto może dostać hasło: serwery logujące się własnym hasłem i profile. Bez tych z kluczem SSH albo wpisem w menedżerze haseł.
    public static func targets(servers: [Server], profiles: [CredentialProfile]) -> [Target] {
        let own = servers.filter { s in
            s.offersPasswordManager && !([.ssh, .sftp].contains(s.proto) && !s.privateKeyPath.isEmpty)
                && !(s.proto == .rdp && s.extra["UseWindowsAccount"] == .bool(true)) && s.extra["SshAgent"] != .bool(true)
                && PasswordRef(s.passwordRef) == nil && !profiles.contains { $0.id == s.credentialProfileId }
        }
        return own.map { Target(id: $0.id, name: $0.name, host: $0.host, user: $0.username, domain: $0.domain) }
            + profiles.filter { PasswordRef($0.passwordRef) == nil }.map { Target(id: $0.keychainAccount, name: $0.name, host: "", user: $0.username, domain: $0.domain) }
    }

    public static func matches(_ targets: [Target], _ logins: [Login]) -> [Match] {
        targets.compactMap { t in
            let found = logins.enumerated().map { (index: $0.offset, login: $0.element, place: placeScore(t, $0.element), user: userScore(t, $0.element)) }
                .filter { $0.place > 0 && $0.user >= 0 }
                .sorted { ($0.place * 10 + $0.user, -$0.index) > ($1.place * 10 + $1.user, -$1.index) }
            guard let top = found.first else { return nil }
            let best = found.filter { $0.place == top.place && $0.user == top.user }
            // Sam fragment nazwy to za mało, żeby zaznaczyć; dwa równie dobre wpisy z różnymi hasłami też.
            let sure = top.place >= 2 && Set(best.map(\.login.password)).count == 1
            var list: [Login] = []
            for l in found.map(\.login) where !list.contains(where: { $0.title == l.title && $0.name == l.name && $0.password == l.password }) { list.append(l) }
            return Match(target: t, logins: list, selected: sure ? 0 : nil)
        }
    }

    /// 3 = ten sam adres, 2 = wpis nazywa się jak serwer, 1 = nazwa serwera jest częścią nazwy wpisu albo zgadza się krótka nazwa komputera.
    private static func placeScore(_ t: Target, _ l: Login) -> Int {
        let host = hostOf(t.host), name = t.name.trimmingCharacters(in: .whitespacesAndNewlines).lowercased(), title = l.title.lowercased()
        if !host.isEmpty && l.hosts.contains(host) { return 3 }
        if !title.isEmpty && (title == name || title == host) { return 2 }
        if hasWord(title, name) || hasWord(title, host) { return 1 }
        return !host.isEmpty && (l.hosts + [title]).contains { sameShortName($0, host) } ? 1 : 0
    }

    /// „srv01" i „srv01.firma.local" to zwykle ten sam komputer; dwie pełne nazwy albo adresy IP już niekoniecznie.
    private static func sameShortName(_ a: String, _ b: String) -> Bool {
        let x = a.prefix { $0 != "." }, y = b.prefix { $0 != "." }
        return a.contains(".") != b.contains(".") && !a.isEmpty && x == y && !x.allSatisfy(\.isNumber)
    }

    private static func hasWord(_ text: String, _ word: String) -> Bool {
        let t = Array(text), w = Array(word)
        guard w.count >= 3, t.count >= w.count else { return false }
        func part(_ c: Character) -> Bool { c.isLetter || c.isNumber }
        return (0...(t.count - w.count)).contains { i in
            t[i..<(i + w.count)].elementsEqual(w) && (i == 0 || !part(t[i - 1])) && (i + w.count == t.count || !part(t[i + w.count]))
        }
    }

    /// 2 = ten sam użytkownik, 1 = nie wiadomo (serwer albo wpis bez loginu, „jan" i „jan@firma.pl"), -1 = ktoś inny.
    private static func userScore(_ t: Target, _ l: Login) -> Int {
        var (domain, user) = splitUser(t.user)
        let own = t.domain.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        if !own.isEmpty { domain = own }
        let names = [l.user, l.email].filter { !$0.isEmpty }
        if user.isEmpty || names.isEmpty { return 1 }
        var best = -1
        for n in names {
            let (d, u) = splitUser(n)
            if !d.isEmpty && !domain.isEmpty && d.prefix(while: { $0 != "." }) != domain.prefix(while: { $0 != "." }) { continue }
            if u == user { return 2 }
            if u.contains("@") != user.contains("@") && u.prefix(while: { $0 != "@" }) == user.prefix(while: { $0 != "@" }) { best = 1 }
        }
        return best
    }

    private static func splitUser(_ s: String) -> (domain: String, user: String) {
        let t = s.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        guard let i = t.lastIndex(of: "\\") else { return ("", t) }
        return (String(t[..<i]), String(t[t.index(after: i)...]))
    }

    /// „ssh://jan@Serwer.pl:22/x" → „serwer.pl".
    static func hostOf(_ url: String) -> String {
        var s = url.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        if let r = s.range(of: "://") { s = String(s[r.upperBound...]) }
        s = String(s.prefix { !"/?#".contains($0) })
        if let i = s.lastIndex(of: "@") { s = String(s[s.index(after: i)...]) }
        if s.hasPrefix("[") { return s.firstIndex(of: "]").map { String(s[s.index(after: s.startIndex)..<$0]) } ?? "" }
        if s.filter({ $0 == ":" }).count == 1 { s = String(s.prefix { $0 != ":" }) }
        while s.hasSuffix(".") { s.removeLast() }
        return s
    }
}
