import Foundation
import Testing
@testable import WaypointCore
#if canImport(Darwin)
import Darwin
#elseif canImport(Glibc)
import Glibc
#endif

@Suite struct ConnectionCheckTests {
    @Test(arguments: [
        (RemoteProtocol.ssh, "SSH-2.0-OpenSSH_9.6\r\n", ConnectionCheck.Service.expected, "SSH-2.0-OpenSSH_9.6"),
        (.sftp, "Uwaga: monitorowane\r\nSSH-2.0-X\r\n", .expected, "SSH-2.0-X"),
        (.ssh, "HTTP/1.1 400 Bad Request\r\n", .different, "HTTP/1.1 400 Bad Request"),
        (.vnc, "RFB 003.008\n", .expected, "RFB 003.008"),
        (.ftp, "220 ProFTPD\r\n", .expected, "220 ProFTPD"),
        (.telnet, "\u{1B}[2JRouter\u{07} login:", .expected, "[2JRouter login:"),
    ])
    func rozpoznajeUsluge(proto: RemoteProtocol, reply: String, service: ConnectionCheck.Service, banner: String) {
        let r = ConnectionCheck.recognize(proto, Array(reply.utf8))
        #expect(r.0 == service)
        #expect(r.1 == banner)
    }

    @Test(arguments: [(UInt8(2), "RDP, NLA"), (8, "RDP, NLA"), (1, "RDP, TLS"), (0, "RDP")])
    func rdpMowiJakieMaZabezpieczenie(selected: UInt8, banner: String) {
        let reply: [UInt8] = [3, 0, 0, 19, 14, 0xD0, 0, 0, 0x34, 0x12, 0, 2, 0, 8, 0, selected, 0, 0, 0]
        #expect(ConnectionCheck.recognize(.rdp, reply).1 == banner)
    }

    @Test func czasZWyjsciaPing() {
        #expect(ConnectionCheck.pingTime("64 bytes from 10.0.0.1: icmp_seq=0 ttl=64 time=12.345 ms\n64 bytes: time=8.2 ms\n") == 8)
        #expect(ConnectionCheck.pingTime("64 bytes from ::1, icmp_seq=0 hlim=64 time=0.071 ms") == 1)
        #expect(ConnectionCheck.pingTime("2 packets transmitted, 0 packets received, 100.0% packet loss") == nil)
    }

    /// Serwer na jedno połączenie: wysyła podane bajty, czeka i zamyka. Zwraca port.
    private func serve(_ bytes: String, hold: TimeInterval) throws -> Int {
        #if canImport(Glibc)
        let fd = socket(AF_INET, Int32(SOCK_STREAM.rawValue), 0)
        #else
        let fd = socket(AF_INET, SOCK_STREAM, 0)
        #endif
        var addr = sockaddr_in()
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_addr.s_addr = inet_addr("127.0.0.1")
        var len = socklen_t(MemoryLayout<sockaddr_in>.size)
        let ok = withUnsafeMutablePointer(to: &addr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { bind(fd, $0, len) == 0 && listen(fd, 1) == 0 && getsockname(fd, $0, &len) == 0 }
        }
        try #require(ok)
        Thread {
            let c = accept(fd, nil, nil)
            if !bytes.isEmpty { _ = Array(bytes.utf8).withUnsafeBytes { write(c, $0.baseAddress, $0.count) } }
            Thread.sleep(forTimeInterval: hold)
            close(c)
            close(fd)
        }.start()
        return Int(UInt16(bigEndian: addr.sin_port))
    }

    // Krótki limit czasu tylko tam, gdzie serwer ma milczeć: obciążona maszyna CI potrafi się spóźnić.
    private func check(_ proto: RemoteProtocol, port: Int, ping: Int? = nil, timeout: TimeInterval = 20) -> ConnectionCheck {
        var c = ConnectionCheck(host: "127.0.0.1", port: port, proto: proto, timeout: timeout)
        c.run(ping: { _ in ping })
        return c
    }

    @Test func dzialajacySerwer() throws {
        let c = check(.ssh, port: try serve("SSH-2.0-Test\r\n", hold: 0.2), ping: 3)
        #expect(c.verdict == .works)
        #expect(c.banner == "SSH-2.0-Test")
        #expect(c.hostIsIp && c.state(.service) == .ok && c.state(.ping) == .ok)
    }

    @Test func zamykaAlboMilczy() throws {
        #expect(check(.ssh, port: try serve("", hold: 0)).verdict == .serviceClosed)
        #expect(check(.ssh, port: try serve("", hold: 5), timeout: 0.6).verdict == .serviceSilent)
        #expect(check(.telnet, port: try serve("", hold: 5), timeout: 0.6).verdict == .works)
    }

    @Test func zamknietyPortINieznanaNazwa() throws {
        let port = try serve("", hold: 0)
        _ = check(.ssh, port: port)   // zużywa jedyne połączenie
        Thread.sleep(forTimeInterval: 0.2)
        let c = check(.rdp, port: port)
        #expect(c.verdict == .portClosed)
        #expect(c.state(.service) == .skipped && c.state(.ping) == .note)

        var n = ConnectionCheck(host: "nie-ma-takiego.invalid", port: 22, proto: .ssh)
        n.run(ping: { _ in nil })
        #expect(n.verdict == .nameUnknown)
        #expect(n.state(.port) == .skipped)
    }
}
