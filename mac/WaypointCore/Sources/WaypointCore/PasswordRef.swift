import Foundation

public enum PasswordManagerKind: String, CaseIterable, Sendable {
    case onePassword, bitwarden, keePassXC, protonPass

    public var displayName: String {
        switch self {
        case .onePassword: return "1Password"
        case .bitwarden: return "Bitwarden"
        case .keePassXC: return "KeePassXC"
        case .protonPass: return "Proton Pass"
        }
    }

    /// Program, przez który czytamy hasło.
    public var tool: String {
        switch self {
        case .onePassword: return "op"
        case .bitwarden: return "bw"
        case .keePassXC: return "keepassxc-cli"
        case .protonPass: return "pass-cli"
        }
    }
}

/// Wskazanie hasła w menedżerze haseł, zapisywane przy serwerze zamiast hasła: „op://Praca/Serwer/password", „bitwarden://nazwa",
/// „keepassxc://Grupa/Wpis", „pass://Sejf/Wpis/password" (Proton Pass). Samo nie jest sekretem, więc może iść do wspólnej listy. Ten sam zapis co w Windows.
public struct PasswordRef: Equatable, Sendable {
    public var kind: PasswordManagerKind
    /// Dla 1Password i Proton Pass całe „op://…" i „pass://…", bo to ich własny zapis.
    public var entry: String

    private static let schemes: [(PasswordManagerKind, String)] = [(.bitwarden, "bitwarden://"), (.keePassXC, "keepassxc://")]

    public init(kind: PasswordManagerKind, entry: String) { self.kind = kind; self.entry = entry.trimmingCharacters(in: .whitespaces) }

    public init?(_ text: String) {
        let t = text.trimmingCharacters(in: .whitespacesAndNewlines)
        if t.lowercased().hasPrefix("op://") { self.init(kind: .onePassword, entry: t) }
        else if t.lowercased().hasPrefix("pass://") {
            // „pass://Sejf/Wpis" bez pola oddałoby cały wpis, a nam chodzi o hasło.
            let p = t.hasSuffix("/") ? String(t.dropLast()) : t
            self.init(kind: .protonPass, entry: p.range(of: "^pass://[^/]+/[^/]+$", options: [.regularExpression, .caseInsensitive]) != nil ? p + "/password" : p)
        }
        else if let (k, s) = Self.schemes.first(where: { t.lowercased().hasPrefix($0.1) }) { self.init(kind: k, entry: String(t.dropFirst(s.count))) }
        else { return nil }
        if !isValid { return nil }
    }

    /// Wpis trafia do argumentów programu, więc nie może wyglądać jak jego opcja.
    public var isValid: Bool {
        guard let first = entry.first, !entry.unicodeScalars.contains(where: { CharacterSet.controlCharacters.contains($0) }) else { return false }
        return kind == .onePassword || kind == .protonPass
            ? entry.range(of: "^(op|pass)://[^/]+/[^/]+/.+$", options: [.regularExpression, .caseInsensitive]) != nil : first != "-"
    }

    public var text: String {
        if kind == .protonPass { return entry.isEmpty || entry.lowercased().hasPrefix("pass://") ? entry : "pass://" + entry }
        return (Self.schemes.first { $0.0 == kind }?.1 ?? "") + entry
    }
}

extension Server {
    /// Skąd brać hasło zamiast z Pęku kluczy (pole Windows `PasswordRef`); puste = z Waypointa.
    public var passwordRef: String {
        get { if case .string(let s)? = extra["PasswordRef"] { return s } else { return "" } }
        set { if newValue.isEmpty { extra.removeValue(forKey: "PasswordRef") } else { extra["PasswordRef"] = .string(newValue) } }
    }
}

extension Server {
    /// Protokoły, przy których to Waypoint podaje hasło serwerowi. VNC na Macu otwiera Udostępnianie ekranu, a ono pyta samo.
    public var offersPasswordManager: Bool { [.ssh, .sftp, .rdp].contains(proto) || (proto == .ftp && !ftpAnonymous) }
}

extension CredentialProfile {
    public var passwordRef: String {
        get { if case .string(let s)? = extra["PasswordRef"] { return s } else { return "" } }
        set { if newValue.isEmpty { extra.removeValue(forKey: "PasswordRef") } else { extra["PasswordRef"] = .string(newValue) } }
    }
}

/// Czyta jedno hasło programem menedżera haseł. Hasło główne idzie wejściem albo zmienną procesu, nigdy argumentem (te widać w
/// Monitorze aktywności), i zostaje w pamięci do zamknięcia aplikacji. Odpowiednik `PasswordManagers` z Windows.
/// `read` blokuje (1Password może czekać na Touch ID), więc wołać z jednej, własnej kolejki.
public final class PasswordManagers: @unchecked Sendable {
    public enum Problem: String, CaseIterable, Sendable { case notInstalled, notSignedIn, cancelled, notFound, ambiguous, noDatabase, locked, failed }
    public struct Failure: Error, Equatable {
        public var problem: Problem
        public var kind: PasswordManagerKind
        /// Słowa samego programu (przy `.failed`).
        public var detail: String
        public init(problem: Problem, kind: PasswordManagerKind, detail: String = "") { self.problem = problem; self.kind = kind; self.detail = detail }
    }
    /// (program, argumenty, dodatkowe zmienne, wejście, limit czasu) → wynik; nil = nie wystartował albo przekroczył czas.
    public typealias Runner = (String, [String], [String: String], String?, TimeInterval) -> SshExec.Result?
    /// Pytanie o hasło główne; drugi argument = poprzednie było złe. nil = użytkownik zrezygnował.
    public typealias Ask = (PasswordManagerKind, Bool) -> String?

    private let find: (PasswordManagerKind) -> String?
    private let run: Runner
    private var bitwardenSession: String?
    private var keePass: (database: String, password: String)?

    public init(find: @escaping (PasswordManagerKind) -> String? = PasswordManagers.installed, run: @escaping Runner = PasswordManagers.exec) {
        self.find = find
        self.run = run
    }

    public static func installed(_ kind: PasswordManagerKind) -> String? {
        let homebrew = ["/opt/homebrew/bin/", "/usr/local/bin/"].map { $0 + kind.tool }
        let paths: [String]
        switch kind {
        case .keePassXC: paths = ["/Applications/KeePassXC.app/Contents/MacOS/keepassxc-cli"] + homebrew
        case .protonPass: paths = homebrew + [NSHomeDirectory() + "/.local/bin/pass-cli"]   // domyślny folder oficjalnego install.sh
        default: paths = homebrew
        }
        return paths.first { FileManager.default.isExecutableFile(atPath: $0) }
    }

    public static func exec(_ tool: String, _ args: [String], _ extra: [String: String], _ input: String?, _ timeout: TimeInterval) -> SshExec.Result? {
        var env = ProcessInfo.processInfo.environment
        env["PATH"] = "/opt/homebrew/bin:/usr/local/bin:/usr/bin:/bin"   // bw z Homebrew uruchamia node
        env.merge(extra) { $1 }
        let start = Date()
        guard let r = try? SshExec.run(executable: tool, arguments: args, environment: env, stdin: Data(((input ?? "") + (input == nil ? "" : "\n")).utf8), timeout: timeout) else { return nil }
        return r.status > 128 && Date().timeIntervalSince(start) >= timeout ? nil : r
    }

    /// `database`: baza KeePassXC wybrana na tym Macu.
    public func read(_ r: PasswordRef, database: String, ask: Ask) throws -> String {
        guard let tool = find(r.kind) else { throw Failure(problem: .notInstalled, kind: r.kind) }
        let password: String
        switch r.kind {
        case .onePassword: password = try onePassword(tool, r)
        case .bitwarden: password = try bitwarden(tool, r, ask)
        case .protonPass: password = try protonPass(tool, r)
        case .keePassXC: password = try keePassXC(tool, r, database, ask)
        }
        if password.isEmpty { throw Failure(problem: .notFound, kind: r.kind) }
        return password
    }

    // MARK: 1Password

    private func onePassword(_ tool: String, _ r: PasswordRef) throws -> String {
        let o = try start(r.kind, tool, ["read", "--no-newline", r.entry], timeout: 120)
        if o.status == 0 { return o.stdoutText }
        let e = o.stderrText.lowercased()
        if e.contains("no accounts configured") || e.contains("not currently signed in") { throw Failure(problem: .notSignedIn, kind: r.kind) }
        // „[ERROR] 2026/12/31 18:19:16 could not read secret…"
        throw Failure(problem: .failed, kind: r.kind, detail: Self.lastLine(o.stderrText).replacingOccurrences(of: #"^\[ERROR\]\s+\S+\s+\S+\s+"#, with: "", options: .regularExpression))
    }

    // MARK: Proton Pass

    /// Komunikaty według kodu programu (protonpass/pass-cli 2.8). Sesję trzyma sam program, po jednorazowym „pass-cli login".
    private func protonPass(_ tool: String, _ r: PasswordRef) throws -> String {
        let o = try start(r.kind, tool, ["item", "view", "--output", "human", "--", r.entry])
        if o.status == 0 { return Self.trimEnd(o.stdoutText) }
        let e = o.stderrText.lowercased()
        if e.contains("requires an authenticated client") { throw Failure(problem: .notSignedIn, kind: r.kind) }
        // Kod blokady program czyta tylko z terminala, więc nie da się go podać stąd.
        if e.contains("session is locked") || e.contains("sessionlocked") { throw Failure(problem: .locked, kind: r.kind) }
        if ["could not find vault", "could not find item", "item not found", "field does not exist"].contains(where: e.contains) { throw Failure(problem: .notFound, kind: r.kind) }
        // Ostatni wiersz to najgłębsza przyczyna: „    1: Could not perform operation…"
        throw Failure(problem: .failed, kind: r.kind, detail: Self.lastLine(o.stderrText).replacingOccurrences(of: #"^(\d+:|Error:)\s*"#, with: "", options: .regularExpression))
    }

    // MARK: Bitwarden

    private func bitwarden(_ tool: String, _ r: PasswordRef, _ ask: Ask) throws -> String {
        var synced = false
        for _ in 0..<4 {
            if bitwardenSession == nil { try unlockBitwarden(tool, ask) }
            // Pusta sesja = sejf odblokowany zmienną BW_SESSION użytkownika; wtedy niczego nie podstawiamy.
            let env = bitwardenSession.flatMap { $0.isEmpty ? nil : ["BW_SESSION": $0] } ?? [:]
            let o = try start(r.kind, tool, ["get", "password", r.entry, "--nointeraction"], env: env)
            if o.status == 0 { return Self.trimEnd(o.stdoutText) }
            let text = o.stderrText + o.stdoutText, e = text.lowercased()
            if e.contains("vault is locked") { bitwardenSession = nil; continue }
            if e.contains("not logged in") { bitwardenSession = nil; throw Failure(problem: .notSignedIn, kind: r.kind) }
            if e.contains("more than one result") { throw Failure(problem: .ambiguous, kind: r.kind) }
            if !e.contains("not found") { throw Failure(problem: .failed, kind: r.kind, detail: Self.lastLine(text)) }
            if synced { break }
            // Program trzyma własną kopię sejfu; wpis dodany przed chwilą w przeglądarce będzie w niej dopiero po synchronizacji.
            _ = try start(r.kind, tool, ["sync", "--nointeraction"], env: env)
            synced = true
        }
        throw Failure(problem: .notFound, kind: r.kind)
    }

    private func unlockBitwarden(_ tool: String, _ ask: Ask) throws {
        let kind = PasswordManagerKind.bitwarden
        let status = try start(kind, tool, ["status"])
        var state = ""
        if let o = try? JSONDecoder().decode(JSONObject.self, from: Data(Self.lastLine(status.stdoutText).utf8)), case .string(let s)? = o["status"] { state = s }
        if state == "unauthenticated" { throw Failure(problem: .notSignedIn, kind: kind) }
        if state == "unlocked" { bitwardenSession = ""; return }
        var wrong = false
        while true {
            guard let master = ask(kind, wrong) else { throw Failure(problem: .cancelled, kind: kind) }
            if master.isEmpty { wrong = true; continue }
            let o = try start(kind, tool, ["unlock", "--raw", "--nointeraction", "--passwordenv", "WAYPOINT_BW"], env: ["WAYPOINT_BW": master])
            let session = o.stdoutText.trimmingCharacters(in: .whitespacesAndNewlines)
            if o.status == 0 && !session.isEmpty { bitwardenSession = session; return }
            let text = o.stderrText + o.stdoutText
            // Zależnie od wersji i konta złe hasło to „Invalid master password." albo „Cryptography error, The decryption operation failed".
            if !text.lowercased().contains("invalid master password") && !text.lowercased().contains("decryption operation failed") { throw Failure(problem: .failed, kind: kind, detail: Self.lastLine(text)) }
            wrong = true
        }
    }

    // MARK: KeePassXC

    private func keePassXC(_ tool: String, _ r: PasswordRef, _ database: String, _ ask: Ask) throws -> String {
        guard !database.isEmpty, FileManager.default.fileExists(atPath: database) else { throw Failure(problem: .noDatabase, kind: r.kind) }
        var wrong = false
        while true {
            guard let master = keePass?.database == database ? keePass?.password : ask(r.kind, wrong) else { throw Failure(problem: .cancelled, kind: r.kind) }
            let o = try start(r.kind, tool, ["show", "-q", "-s", "-a", "Password", "--", database, r.entry], input: master)
            // Komunikaty programu są w języku systemu, więc złe hasło odróżniamy od brakującego wpisu drugim pytaniem.
            let opened = try o.status == 0 || start(r.kind, tool, ["ls", "-q", "--", database], input: master).status == 0
            keePass = opened ? (database, master) : nil
            if o.status == 0 { return Self.trimEnd(o.stdoutText) }
            if opened { throw Failure(problem: .notFound, kind: r.kind) }
            wrong = true
        }
    }

    // MARK: Wspólne

    private func start(_ kind: PasswordManagerKind, _ tool: String, _ args: [String], env: [String: String] = [:], input: String? = nil, timeout: TimeInterval = 45) throws -> SshExec.Result {
        guard let r = run(tool, args, env, input, timeout) else { throw Failure(problem: .failed, kind: kind, detail: "timeout") }
        return r
    }

    /// Tylko znak końca wiersza dopisany przez program: hasło może kończyć się spacją.
    private static func trimEnd(_ s: String) -> String { s.last?.isNewline == true ? String(s.dropLast()) : s }
    private static func lastLine(_ s: String) -> String {
        s.split(whereSeparator: \.isNewline).map { $0.trimmingCharacters(in: .whitespaces) }.last { !$0.isEmpty } ?? ""
    }
}
