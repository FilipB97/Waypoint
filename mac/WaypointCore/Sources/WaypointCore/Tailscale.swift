import Foundation

/// Komputer w sieci Tailscale użytkownika — odpowiednik `TailscaleDevice` z Windows.
public struct TailscaleDevice: Equatable, Identifiable, Sendable {
    public var name: String
    /// Pełna nazwa MagicDNS bez kropki na końcu, np. „mac-studio.tail1234.ts.net".
    public var host: String
    /// Adres IPv4 w Tailscale; działa także bez MagicDNS.
    public var ip: String
    public var os: String
    public var online: Bool
    public var lastSeen: Date?
    public var id: String { host }

    /// Najczęstszy sposób łączenia z takim systemem; użytkownik może go zmienić przy dodawaniu.
    public var suggestedProtocol: RemoteProtocol {
        switch os.lowercased() {
        case "windows": return .rdp
        case "macos": return .vnc
        default: return .ssh
        }
    }

    /// Czy wpis z listy serwerów prowadzi do tego komputera (pełna nazwa, krótka nazwa albo adres).
    public func matches(_ value: String) -> Bool {
        var h = value.trimmingCharacters(in: .whitespaces)
        if let u = URL(string: h), u.scheme != nil, let inside = u.host { h = inside }   // Glass i WWW mają pełny adres
        while h.hasSuffix(".") { h.removeLast() }
        guard !h.isEmpty else { return false }
        let short = host.split(separator: ".").first.map(String.init) ?? host
        return h.caseInsensitiveCompare(host) == .orderedSame || h.caseInsensitiveCompare(short) == .orderedSame || h == ip
    }
}

/// Podpowiedź do „Sprawdź połączenie", gdy adres należy do Tailscale.
public enum TailscaleAdvice: String, CaseIterable, Sendable { case none, notInstalled, needsLogin, turnedOff, unknownDevice, deviceOffline, deviceOnline }

/// Stan Tailscale na tym komputerze z polecenia `tailscale status --json` — bez konta i klucza API. Tailscale zastrzega, że format
/// może się zmienić, więc brakujące pola nie są błędem. Odpowiednik `TailscaleStatus` z Windows.
public struct TailscaleStatus: Equatable, Sendable {
    public var running = false
    /// Trzeba się zalogować w programie Tailscale.
    public var needsLogin = false
    public var devices: [TailscaleDevice] = []

    /// Program jest, ale nie działa albo nie odpowiada.
    public static let stopped = TailscaleStatus()

    /// Telefony i telewizory są w sieci, ale nie ma się do nich czym połączyć.
    private static let noRemoteAccess: Set<String> = ["ios", "android", "tvos", "watchos"]

    /// Program w pakiecie z App Store ma w sobie także wersję poleceniową, włączaną zmienną środowiskową.
    public static let toolPaths = ["/Applications/Tailscale.app/Contents/MacOS/Tailscale", "/usr/local/bin/tailscale", "/opt/homebrew/bin/tailscale"]
    public static let toolEnvironment = ["TAILSCALE_BE_CLI": "1"]

    private init() {}

    /// nil = to nie jest odpowiedź Tailscale.
    public init?(json: Data) {
        guard let root = try? JSONDecoder().decode(JSONObject.self, from: json), case .string(let state)? = root["BackendState"], !state.isEmpty else { return nil }
        running = state == "Running"
        needsLogin = state == "NeedsLogin" || state == "NeedsMachineAuth"
        guard case .object(let peers)? = root["Peer"] else { return }
        for case .object(let p) in peers.values {
            func text(_ k: String) -> String { if case .string(let s)? = p[k] { return s } else { return "" } }
            var dns = text("DNSName")
            while dns.hasSuffix(".") { dns.removeLast() }
            // Bez nazwy: węzły techniczne Tailscale. Mullvad: wyjścia VPN. Sharee: cudze komputery, którym tylko coś udostępniliśmy.
            if dns.isEmpty || dns.lowercased().hasSuffix(".mullvad.ts.net") || p["ShareeNode"] == .bool(true) || Self.noRemoteAccess.contains(text("OS").lowercased()) { continue }
            var ips: [String] = []
            if case .array(let a)? = p["TailscaleIPs"] { ips = a.compactMap { if case .string(let s) = $0 { return s } else { return nil } } }
            // Nazwa nadana komputerowi ładniej wygląda („Mac Studio"), ale bywa ogólna, wtedy zostaje ta z Tailscale.
            let hostName = text("HostName"), label = dns.split(separator: ".").first.map(String.init) ?? dns
            devices.append(TailscaleDevice(name: hostName.isEmpty || hostName.lowercased() == "localhost" ? label : hostName, host: dns,
                                           ip: ips.first { $0.contains(".") } ?? ips.first ?? "", os: text("OS"), online: p["Online"] == .bool(true),
                                           lastSeen: Self.date(text("LastSeen"))))
        }
        devices.sort { $0.online != $1.online ? $0.online : $0.name.lowercased() < $1.name.lowercased() }
    }

    private static func date(_ s: String) -> Date? {
        // Go zapisuje różną liczbę cyfr po przecinku; sekundy wystarczą. Rok 1 = „nie dotyczy" (włączony).
        guard s.count >= 19, let d = ISO8601DateFormatter().date(from: String(s.prefix(19)) + "Z"), d.timeIntervalSince1970 > 946_684_800 else { return nil }
        return d
    }

    public func find(_ host: String) -> TailscaleDevice? { devices.first { $0.matches(host) } }

    /// Czy adres działa tylko przez Tailscale: nazwa *.ts.net albo adres z jego puli.
    public static func isTailscaleHost(_ host: String) -> Bool {
        var h = host.trimmingCharacters(in: CharacterSet(charactersIn: "[] \t")).lowercased()
        while h.hasSuffix(".") { h.removeLast() }
        if h.hasSuffix(".ts.net") || h.hasPrefix("fd7a:115c:a1e0:") { return true }
        let parts = h.split(separator: ".", omittingEmptySubsequences: false).map { Int($0) }
        guard parts.count == 4, let a = parts[0], let b = parts[1], parts.allSatisfy({ $0.map { (0...255).contains($0) } ?? false }) else { return false }
        return a == 100 && (64...127).contains(b)
    }

    /// Co podpowiedzieć, gdy komputer z tym adresem nie odpowiada. `status` nil = Tailscale nie jest tu zainstalowany.
    public static func advise(_ host: String, _ status: TailscaleStatus?) -> TailscaleAdvice {
        let device = status?.find(host)
        if device == nil && !isTailscaleHost(host) { return .none }
        guard let status else { return .notInstalled }
        if status.needsLogin { return .needsLogin }
        if !status.running { return .turnedOff }
        guard let device else { return .unknownDevice }
        return device.online ? .deviceOnline : .deviceOffline
    }

    /// Pyta zainstalowany program; blokuje najwyżej ok. 5 s, więc wołać poza głównym wątkiem. nil = nie zainstalowano.
    public static func current(paths: [String] = toolPaths) -> TailscaleStatus? {
        guard let tool = paths.first(where: { FileManager.default.isExecutableFile(atPath: $0) }) else { return nil }
        let env = ["HOME": NSHomeDirectory(), "PATH": "/usr/bin:/bin"].merging(toolEnvironment) { $1 }
        guard let r = try? SshExec.run(executable: tool, arguments: ["status", "--json"], environment: env, timeout: 5) else { return .stopped }
        return TailscaleStatus(json: r.stdout) ?? .stopped   // zatrzymany odpowiada zwykłym tekstem
    }
}
