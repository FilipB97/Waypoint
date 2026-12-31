import Foundation
import Testing
@testable import WaypointCore

/// Pliki wspólne z testami Windows (tests/shared).
enum SharedFile {
    static func url(_ name: String) -> URL {
        URL(fileURLWithPath: #filePath).deletingLastPathComponent().appendingPathComponent("../../../../tests/shared/\(name)").standardized
    }
}

@Suite struct TailscaleTests {
    private func sample() throws -> TailscaleStatus { try #require(TailscaleStatus(json: Data(contentsOf: SharedFile.url("tailscale-status.json")))) }

    @Test func tylkoKomputeryDoKtorychMoznaSiePolaczyc() throws {
        let s = try sample()
        #expect(s.running)
        #expect(s.devices.map(\.name) == ["BIURO-PC", "Mac Studio", "nas-kolegi", "serwer"])
        #expect(s.devices.map(\.online) == [true, true, true, false])
    }

    @Test func adresCzasIProtokol() throws {
        let d = try #require(try sample().find("serwer.tail1234.ts.net"))
        #expect(d.host == "serwer.tail1234.ts.net" && d.ip == "100.64.0.3" && d.suggestedProtocol == .ssh)
        #expect(d.lastSeen == ISO8601DateFormatter().date(from: "2026-12-30T18:05:00Z"))
        #expect(try sample().find("100.64.0.4")?.suggestedProtocol == .rdp)
        #expect(try sample().find("mac-studio")?.lastSeen == nil)
    }

    @Test(arguments: [("mac-studio", true), ("MAC-STUDIO.tail1234.ts.net.", true), ("100.64.0.2", true),
                      ("https://mac-studio.tail1234.ts.net/?x=1", true), ("mac", false), ("", false)])
    func rozpoznajeSerwerZListy(host: String, found: Bool) throws {
        #expect((try sample().find(host)?.name == "Mac Studio") == found)
    }

    @Test(arguments: [("x.tail1234.ts.net", true), ("100.64.0.1", true), ("100.127.255.254", true), ("100.128.0.1", false),
                      ("fd7a:115c:a1e0::5", true), ("fd00::5", false), ("example.com", false)])
    func adresyTailscale(host: String, expected: Bool) { #expect(TailscaleStatus.isTailscaleHost(host) == expected) }

    @Test func podpowiedzi() throws {
        let s = try sample(), host = "serwer.tail1234.ts.net"
        #expect(TailscaleStatus.advise("example.com", s) == .none)
        #expect(TailscaleStatus.advise("example.com", nil) == .none)
        #expect(TailscaleStatus.advise(host, s) == .deviceOffline)
        #expect(TailscaleStatus.advise("100.64.0.4", s) == .deviceOnline)
        #expect(TailscaleStatus.advise("literowka.tail1234.ts.net", s) == .unknownDevice)
        #expect(TailscaleStatus.advise(host, nil) == .notInstalled)
        #expect(TailscaleStatus.advise(host, .stopped) == .turnedOff)
        #expect(TailscaleStatus.advise(host, TailscaleStatus(json: Data(#"{"BackendState":"NeedsLogin","Peer":null}"#.utf8))) == .needsLogin)
    }

    @Test(arguments: ["", "failed to connect to local tailscaled", "[]", #"{"BackendState":5}"#])
    func toNieJestOdpowiedzTailscale(text: String) { #expect(TailscaleStatus(json: Data(text.utf8)) == nil) }

    /// Podstawiony program: sprawdza uruchomienie, zmienną środowiskową i odpowiedź bez JSON-a.
    @Test func pytaZainstalowanyProgram() throws {
        let dir = FileManager.default.temporaryDirectory.appendingPathComponent("wp-ts-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: dir) }
        func tool(_ name: String, _ script: String) throws -> String {
            let url = dir.appendingPathComponent(name)
            try Data(("#!/bin/sh\n" + script).utf8).write(to: url)
            try FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: url.path)
            return url.path
        }
        let good = try tool("dobry", #"[ "$1 $2 $TAILSCALE_BE_CLI" = "status --json 1" ] && cat '\#(SharedFile.url("tailscale-status.json").path)'"#)
        let off = try tool("wylaczony", "echo 'failed to connect to local tailscaled' >&2; exit 1")
        let expected = try sample()
        #expect(TailscaleStatus.current(paths: ["/nie/ma", good]) == expected)
        #expect(TailscaleStatus.current(paths: [off]) == .stopped)
        #expect(TailscaleStatus.current(paths: ["/nie/ma"]) == nil)
    }
}
