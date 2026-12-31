import Foundation
#if canImport(Darwin)
import Darwin
#elseif canImport(Glibc)
import Glibc
#endif

/// Sprawdzenie połączenia krok po kroku (nazwa w DNS, ping, port, odpowiedź usługi) — odpowiednik `ConnectionCheck` z Windows.
/// Nie loguje się i nie wysyła żadnych haseł. `run` blokuje wątek, więc wołać poza głównym.
public struct ConnectionCheck: Sendable, Equatable {
    public enum Step: String, CaseIterable, Sendable { case name, ping, port, service }
    public enum State: Sendable { case waiting, running, ok, note, failed, skipped }
    public enum PortResult: String, Sendable { case open, refused, noAnswer, unreachable }
    public enum Service: String, Sendable {
        case expected
        /// Usługa milczy z natury (Telnet bez powitania).
        case silent
        /// Odpowiada coś innego, niż szukamy.
        case different
        /// Połączenie przyjęte i od razu zamknięte: blokada adresu, limit połączeń.
        case closed
        case noReply
    }
    public enum Verdict: String, CaseIterable, Sendable {
        case works, nameUnknown, hostSilent, portFiltered, portClosed, unreachable, otherService, serviceClosed, serviceSilent
    }

    public let host: String
    public let port: Int
    public let proto: RemoteProtocol
    public let hostIsIp: Bool
    public private(set) var addresses: [String] = []
    public private(set) var nameMs = 0
    /// nil = brak odpowiedzi na ping (zapory często go blokują, więc sam nic nie przesądza).
    public private(set) var pingMs: Int?
    public private(set) var portState = PortResult.noAnswer
    public private(set) var portMs = 0
    public private(set) var service = Service.noReply
    /// Jak przedstawiła się usługa, np. „SSH-2.0-OpenSSH_9.6"; bez znaków sterujących.
    public private(set) var banner = ""
    public private(set) var verdict: Verdict?
    private var states: [Step: State] = [:]
    private let implicitTls: Bool
    private let timeout: TimeInterval

    public init(host: String, port: Int, proto: RemoteProtocol, implicitTls: Bool = false, timeout: TimeInterval = 5) {
        self.host = host.trimmingCharacters(in: CharacterSet(charactersIn: "[] \t"))
        self.port = port
        self.proto = proto
        self.implicitTls = implicitTls
        self.timeout = timeout
        hostIsIp = Self.isIp(self.host)
        if hostIsIp { addresses = [self.host] }
    }

    public func state(_ step: Step) -> State { states[step] ?? .waiting }

    /// Wykonuje kroki po kolei i po każdym oddaje bieżący stan. `ping` można podmienić w testach.
    public mutating func run(ping: (String) -> Int? = ConnectionCheck.ping, onChange: (ConnectionCheck) -> Void = { _ in },
                             cancelled: () -> Bool = { false }) {
        states[.name] = .running
        onChange(self)
        if !hostIsIp {
            let start = Date()
            addresses = Self.resolve(host)
            nameMs = Self.ms(since: start)
            if addresses.isEmpty {
                verdict = .nameUnknown
                states = [.name: .failed, .ping: .skipped, .port: .skipped, .service: .skipped]
                onChange(self)
                return
            }
        }
        states[.name] = .ok
        states[.ping] = .running
        onChange(self)
        if cancelled() { return }
        pingMs = ping(addresses[0])
        states[.ping] = pingMs == nil ? .note : .ok
        states[.port] = .running
        onChange(self)
        if cancelled() { return }

        let start = Date()
        var error: Int32 = 0
        let fd = TcpProbe.connect(host: host, port: port, timeout: timeout, error: &error)
        portMs = Self.ms(since: start)
        guard let fd else {
            switch error {
            case ECONNREFUSED: portState = .refused; verdict = .portClosed
            case EHOSTUNREACH, ENETUNREACH, ENETDOWN, EHOSTDOWN: portState = .unreachable; verdict = .unreachable
            default: portState = .noAnswer; verdict = pingMs == nil ? .hostSilent : .portFiltered
            }
            states[.port] = .failed
            states[.service] = .skipped
            onChange(self)
            return
        }
        defer { close(fd) }
        portState = .open
        states[.port] = .ok
        states[.service] = .running
        onChange(self)
        if cancelled() { return }

        (service, banner) = askService(fd)
        switch service {
        case .expected: verdict = .works; states[.service] = .ok
        case .silent: verdict = .works; states[.service] = .note
        case .different: verdict = .otherService; states[.service] = .failed
        case .closed: verdict = .serviceClosed; states[.service] = .failed
        case .noReply: verdict = .serviceSilent; states[.service] = .failed
        }
        onChange(self)
    }

    // MARK: Odpowiedź usługi

    /// Prośba o połączenie RDP z listą zabezpieczeń, które znamy (TLS, NLA); serwer odpowiada, którego chce.
    static let rdpHello: [UInt8] = [3, 0, 0, 19, 14, 0xE0, 0, 0, 0, 0, 0, 1, 0, 8, 0, 0x0B, 0, 0, 0]

    private func askService(_ fd: Int32) -> (Service, String) {
        // Niejawne FTPS zaczyna od TLS, którego tu nie zestawiamy: otwarty port wystarcza za odpowiedź.
        if proto == .ftp && implicitTls { return (.expected, "TLS") }
        if proto == .rdp {
            let sent = Self.rdpHello.withUnsafeBytes { write(fd, $0.baseAddress, $0.count) }
            if sent != Self.rdpHello.count { return (.closed, "") }
        }
        var data: [UInt8] = []
        let deadline = Date().addingTimeInterval(timeout)
        while data.count < 1024 {
            let left = deadline.timeIntervalSinceNow
            var p = pollfd(fd: fd, events: Int16(POLLIN), revents: 0)
            guard left > 0, poll(&p, 1, Int32(left * 1000)) == 1 else {
                if !data.isEmpty { break }
                return (proto == .telnet ? .silent : .noReply, "")
            }
            var buf = [UInt8](repeating: 0, count: 1024)
            let n = read(fd, &buf, buf.count)
            if n <= 0 { break }
            data += buf[0..<n]
            if Self.isComplete(proto, data) { break }
        }
        return data.isEmpty ? (.closed, "") : Self.recognize(proto, data)
    }

    /// SSH może przed swoim „SSH-2.0-…" wysłać dowolne linie; reszta przedstawia się od razu.
    private static func isComplete(_ proto: RemoteProtocol, _ data: [UInt8]) -> Bool {
        guard proto == .ssh || proto == .sftp else { return true }
        let text = String(decoding: data, as: UTF8.self)
        if text.hasPrefix("HTTP/") || text.hasPrefix("220") || text.hasPrefix("RFB ") { return true }
        return lines(text).dropLast().contains { $0.hasPrefix("SSH-") }
    }

    /// Podział po znakach nowej linii. Dla Swifta „\r\n" to jeden znak, więc szukanie samego „\n" by go nie znalazło.
    private static func lines(_ text: String) -> [String] {
        text.split(omittingEmptySubsequences: false, whereSeparator: \.isNewline).map(String.init)
    }

    /// Rozpoznaje usługę po pierwszych bajtach.
    static func recognize(_ proto: RemoteProtocol, _ data: [UInt8]) -> (Service, String) {
        let text = String(decoding: data, as: UTF8.self)
        let lines = lines(text)
        let first = clean(lines.first { !$0.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty } ?? "")
        switch proto {
        case .ssh, .sftp:
            if let line = lines.first(where: { $0.hasPrefix("SSH-") }) { return (.expected, clean(line)) }
            return (.different, first)
        case .vnc: return (text.hasPrefix("RFB ") ? .expected : .different, first)
        case .ftp: return (text.hasPrefix("220") ? .expected : .different, first)
        case .rdp:
            // TPKT (3, 0, długość) i potwierdzenie połączenia X.224 (0xD0); dalej wybrane zabezpieczenie.
            guard data.count >= 7, data[0] == 3, data[5] & 0xF0 == 0xD0 else { return (.different, first) }
            guard data.count >= 19, data[11] == 2 else { return (.expected, "RDP") }
            return (.expected, data[15] & 0x0A != 0 ? "RDP, NLA" : data[15] & 1 != 0 ? "RDP, TLS" : "RDP")
        default: return (.expected, first)
        }
    }

    private static func clean(_ s: String) -> String {
        let scalars = s.unicodeScalars.filter { !CharacterSet.controlCharacters.contains($0) && $0 != "\u{FFFD}" }
        let t = String(String.UnicodeScalarView(scalars)).trimmingCharacters(in: .whitespaces)
        return t.count > 100 ? String(t.prefix(100)) + "…" : t
    }

    // MARK: DNS i ping

    private static func ms(since start: Date) -> Int { max(0, Int((Date().timeIntervalSince(start) * 1000).rounded())) }

    private static func isIp(_ host: String) -> Bool {
        var v4 = in_addr(), v6 = in6_addr()
        let bare = host.split(separator: "%", maxSplits: 1).first.map(String.init) ?? host   // fe80::1%en0
        return inet_pton(AF_INET, host, &v4) == 1 || inet_pton(AF_INET6, bare, &v6) == 1
    }

    static func resolve(_ host: String) -> [String] {
        var hints = addrinfo()
        hints.ai_family = AF_UNSPEC
        #if canImport(Glibc)
        hints.ai_socktype = Int32(SOCK_STREAM.rawValue)
        #else
        hints.ai_socktype = SOCK_STREAM
        #endif
        var res: UnsafeMutablePointer<addrinfo>?
        guard !host.isEmpty, getaddrinfo(host, nil, &hints, &res) == 0 else { return [] }
        defer { freeaddrinfo(res) }
        var out: [String] = [], ai = res
        while let a = ai {
            var buf = [CChar](repeating: 0, count: Int(NI_MAXHOST))
            if getnameinfo(a.pointee.ai_addr, a.pointee.ai_addrlen, &buf, socklen_t(buf.count), nil, 0, NI_NUMERICHOST) == 0 {
                let text = String(decoding: buf.prefix { $0 != 0 }.map { UInt8(bitPattern: $0) }, as: UTF8.self)
                if !out.contains(text) { out.append(text) }
            }
            ai = a.pointee.ai_next
        }
        return out
    }

    /// Systemowy `ping` (własne pakiety ICMP wymagałyby uprawnień). Dwa pakiety, najwyżej ok. 2 s. nil = brak odpowiedzi.
    public static func ping(_ address: String) -> Int? {
        let v6 = address.contains(":")
        let p = Process(), out = Pipe()
        p.executableURL = URL(fileURLWithPath: v6 ? "/sbin/ping6" : "/sbin/ping")
        p.arguments = v6 ? ["-c", "2", "-i", "0.3", address] : ["-c", "2", "-i", "0.3", "-t", "2", address]
        p.standardOutput = out
        p.standardError = FileHandle.nullDevice
        guard (try? p.run()) != nil else { return nil }
        // ping6 nie ma limitu czasu całości.
        DispatchQueue.global(qos: .utility).asyncAfter(deadline: .now() + 2.5) { if p.isRunning { p.terminate() } }
        let data = out.fileHandleForReading.readDataToEndOfFile()
        p.waitUntilExit()
        return pingTime(String(decoding: data, as: UTF8.self))
    }

    /// Najkrótszy czas z wyjścia programu ping („time=12.345 ms").
    static func pingTime(_ output: String) -> Int? {
        let times = output.components(separatedBy: "time=").dropFirst().compactMap { Double($0.prefix { "0123456789.".contains($0) }) }
        return times.min().map { max(1, Int($0.rounded())) }
    }
}
