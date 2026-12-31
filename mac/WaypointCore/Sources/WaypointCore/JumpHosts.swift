import Foundation

extension Server {
    /// Id zapisanego serwera SSH, przez który idzie połączenie (pole Windows `SshServerId`); pusty = bezpośrednio.
    public var sshServerId: String {
        get { if case .string(let s)? = extra["SshServerId"] { return s } else { return "" } }
        set { if newValue.isEmpty { extra.removeValue(forKey: "SshServerId") } else { extra["SshServerId"] = .string(newValue) } }
    }

    /// Połączenie idzie przez inny serwer SSH, więc adres może być stąd nieosiągalny.
    public var isOverSsh: Bool { (proto == .ssh || proto == .sftp || proto == .vnc) && !sshServerId.isEmpty }

    /// Czy sonda TCP ma sens dla tego serwera.
    public var probeable: Bool { (proto?.probeable ?? false) && !isOverSsh }
}

/// Serwery pośrednie (jump host) — odpowiednik `TryBuildJump` z Windows.
public enum JumpHosts {
    public enum Problem: Error, Equatable {
        /// Wskazany serwer SSH usunięto. To odmowa: łącząc bezpośrednio, wysłalibyśmy hasło pod zły adres.
        case missing
        /// Serwery prowadzą w kółko (nazwa tego, który wraca).
        case loop(String)
    }

    /// Serwery pośrednie od najbliższego celu do najdalszego (z nim łączymy się jako pierwszym).
    public static func chain(for server: Server, in servers: [Server]) throws -> [Server] {
        var out: [Server] = [], visited: Set<String> = [server.id], current = server
        while current.isOverSsh {
            guard let next = servers.first(where: { $0.id == current.sshServerId && $0.proto == .ssh }) else { throw Problem.missing }
            guard visited.insert(next.id).inserted else { throw Problem.loop(next.displayName) }
            out.append(next)
            current = next
        }
        return out
    }
}

extension SshCommand {
    /// `ProxyCommand` dla połączenia z `target` przez `chain` (od najbliższego celu). Zamiast `-J`, bo tam nie da się podać
    /// osobnego klucza dla serwera pośredniego.
    static func proxyCommand(to target: Server, through chain: [Server], homeDirectory: String,
                             fileExists: (String) -> Bool, warnings: inout [String]) -> String? {
        guard var hop = chain.first else { return nil }
        hop.tunnels = []   // tunele serwera pośredniego otwiera tylko jego własna karta
        var l = build(hop, via: Array(chain.dropFirst()), homeDirectory: homeDirectory, fileExists: fileExists)
        warnings += l.warnings
        let tail = l.arguments.suffix(2)
        l.arguments.removeLast(2)
        let host = target.host.contains(":") ? "[\(target.host)]" : target.host
        l.arguments += ["-W", "\(host):\(target.port)"] + tail
        // Bez „exec" na początku: ssh dodaje je sam.
        let line = ([executable] + l.arguments).map(shellQuote).joined(separator: " ")
        return line.replacingOccurrences(of: "%", with: "%%")   // ssh rozwija w ProxyCommand znaki typu %h
    }

    static func shellQuote(_ s: String) -> String {
        "'" + s.replacingOccurrences(of: "'", with: "'\\''") + "'"
    }
}

extension Askpass {
    /// Komu ssh chce się przedstawić: „user@host's password:" albo „(user@host) Password:". nil = nie wiadomo.
    public static func account(in prompt: String) -> (user: String, host: String)? {
        let line = prompt.split(whereSeparator: \.isNewline).last.map(String.init) ?? prompt
        let patterns = [#"^\(([^@\s]+)@([^)\s]+)\)"#, #"^([^@\s]+)@(\S+)'s password"#]
        for p in patterns {
            guard let re = try? NSRegularExpression(pattern: p),
                  let m = re.firstMatch(in: line, range: NSRange(line.startIndex..., in: line)),
                  let u = Range(m.range(at: 1), in: line), let h = Range(m.range(at: 2), in: line) else { continue }
            return (String(line[u]), String(line[h]))
        }
        return nil
    }

    /// Którego serwera dotyczy pytanie o hasło, gdy połączenie idzie przez inne. Kolejność `route`: jak łączy ssh (najpierw
    /// najdalszy pośredni, na końcu cel). `asked` = serwery, dla których hasło już podano. nil = nie wiadomo, więc nie
    /// wolno wysłać żadnego zapisanego hasła.
    public static func server(for prompt: String, route: [Server], asked: Set<String>) -> Server? {
        guard route.count > 1 else { return route.first }
        guard let (user, host) = account(in: prompt) else { return nil }
        let matching = route.filter {
            $0.host.caseInsensitiveCompare(host) == .orderedSame
                && ($0.username.isEmpty || $0.username.prefix(30) == user.prefix(30))   // ssh skraca login w pytaniu
        }
        return matching.first { !asked.contains($0.id) } ?? matching.last
    }
}
