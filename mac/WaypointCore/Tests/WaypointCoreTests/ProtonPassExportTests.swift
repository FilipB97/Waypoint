import Foundation
import Testing
@testable import WaypointCore

/// Te same przypadki sprawdza Windows (ProtonPassExportTests.cs).
@Suite struct ProtonPassExportTests {
    struct Case: Decodable {
        struct Target: Decodable { var id, name, host, user, domain: String }
        struct Expect: Decodable { var id: String; var logins: [String]; var selected: Int? }
        var name: String
        var text: String
        var error: String?
        var targets: [Target]?
        var logins: Int?
        var expect: [Expect]?
    }

    static func all() throws -> [Case] { try JSONDecoder().decode([Case].self, from: Data(contentsOf: SharedFile.url("proton-pass-cases.json"))) }

    @Test func wspolnePrzypadki() throws {
        for c in try Self.all() {
            if let error = c.error {
                #expect(throws: error == "encrypted" ? ProtonPassExport.Failure.encrypted : .unrecognized, "\(c.name)") { try ProtonPassExport.parse(c.text) }
                continue
            }
            let logins = try ProtonPassExport.parse(c.text)
            #expect(logins.count == c.logins, "\(c.name)")
            let targets = (c.targets ?? []).map { ProtonPassExport.Target(id: $0.id, name: $0.name, host: $0.host, user: $0.user, domain: $0.domain) }
            func show(_ id: String, _ list: [String], _ selected: Int?) -> String { "\(id): \(list.joined(separator: " ; ")) → \(selected ?? -1)" }
            #expect(ProtonPassExport.matches(targets, logins).map { m in show(m.id, m.logins.map { "\($0.title)|\($0.name)|\($0.password)" }, m.selected) }
                == (c.expect ?? []).map { show($0.id, $0.logins, $0.selected) }, "\(c.name)")
        }
    }

    @Test func pliki() throws {
        let dir = FileManager.default.temporaryDirectory.appendingPathComponent("wp-proton-\(UUID().uuidString)")
        let inner = dir.appendingPathComponent("Proton Pass [1]")
        try FileManager.default.createDirectory(at: inner, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: dir) }
        let json = try Self.all()[0].text
        func zip(_ name: String, _ file: String, _ text: String) throws -> String {
            try text.write(to: inner.appendingPathComponent(file), atomically: true, encoding: .utf8)
            let out = dir.appendingPathComponent(name).path
            let p = Process()
            p.executableURL = URL(fileURLWithPath: "/usr/bin/zip")
            p.currentDirectoryURL = dir
            p.arguments = ["-q", out, "Proton Pass [1]/\(file)"]
            try p.run()
            p.waitUntilExit()
            return out
        }
        #expect(try ProtonPassExport.read(path: zip("ą eksport.zip", "data.json", json)).count == 2)
        #expect(throws: ProtonPassExport.Failure.encrypted) { try ProtonPassExport.read(path: zip("b.zip", "data.pgp", "x")) }
        #expect(throws: ProtonPassExport.Failure.unrecognized) { try ProtonPassExport.read(path: zip("c.zip", "zdjecie.png", "x")) }
        #expect(throws: ProtonPassExport.Failure.encrypted) { try ProtonPassExport.read(path: "/nie/ma/data.PGP") }
        #expect(try ProtonPassExport.read(path: inner.appendingPathComponent("data.json").path).count == 2)
        let broken = dir.appendingPathComponent("d.zip")
        try Data("PK uszkodzony".utf8).write(to: broken)
        #expect(throws: ProtonPassExport.Failure.unrecognized) { try ProtonPassExport.read(path: broken.path) }
    }

    @Test(arguments: [("ssh://jan@Serwer.pl:22/x", "serwer.pl"), ("https://[fe80::1]:8443", "fe80::1"), ("fe80::1", "fe80::1"),
                      (" 10.0.0.1:3389 ", "10.0.0.1"), ("srv.firma.local.", "srv.firma.local"), ("", "")])
    func samAdres(url: String, host: String) { #expect(ProtonPassExport.hostOf(url) == host) }

    @Test func ktoMozeDostacHaslo() {
        let profile = CredentialProfile(name: "P", username: "jan")
        var manager = CredentialProfile(name: "M", username: "ola")
        manager.passwordRef = "bitwarden://x"
        func s(_ name: String, _ proto: RemoteProtocol, _ set: (inout Server) -> Void = { _ in }) -> Server {
            var s = Server(host: "h", proto: proto)
            s.id = name
            s.name = name
            set(&s)
            return s
        }
        let list = ProtonPassExport.targets(servers: [
            s("rdp", .rdp), s("windows", .rdp) { $0.extra["UseWindowsAccount"] = .bool(true) }, s("ssh", .ssh), s("klucz", .ssh) { $0.privateKeyPath = "k" },
            s("agent", .sftp) { $0.extra["SshAgent"] = .bool(true) }, s("ftp", .ftp), s("anonim", .ftp) { $0.ftpAnonymous = true }, s("vnc", .vnc), s("www", .http),
            s("wpis", .ssh) { $0.passwordRef = "op://a/b/c" }, s("z-profilem", .ssh) { $0.credentialProfileId = profile.id }, s("profil-zniknal", .ssh) { $0.credentialProfileId = "nie-ma" },
        ], profiles: [profile, manager])
        // VNC na Macu otwiera Udostępnianie ekranu, które pyta samo, więc go tu nie ma.
        #expect(list.map(\.id) == ["rdp", "ssh", "ftp", "profil-zniknal", profile.keychainAccount])
    }
}
