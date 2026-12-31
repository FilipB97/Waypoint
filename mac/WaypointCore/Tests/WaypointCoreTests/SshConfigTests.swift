import Foundation
import Testing
@testable import WaypointCore

/// Przypadki z tests/shared/ssh-config-cases.json, te same co w SshConfigTests.cs.
@Suite struct SshConfigTests {
    struct Case: Sendable, CustomTestStringConvertible {
        let json: JSONObject
        var testDescription: String { if case .string(let s)? = json["name"] { return s } else { return "?" } }
    }

    static let cases: [Case] = try! JSONDecoder().decode([JSONObject].self, from: Data(contentsOf: SharedFile.url("ssh-config-cases.json"))).map(Case.init)

    @Test(arguments: cases) func importZPliku(c: Case) throws {
        guard case .object(let f)? = c.json["files"], case .array(let k)? = c.json["keys"], case .array(let e)? = c.json["existing"] else { Issue.record("zły przypadek"); return }
        let texts = f.compactMapValues { if case .string(let s) = $0 { return s } else { return nil } }
        let keys = Set(k.compactMap { if case .string(let s) = $0 { return s } else { return nil } })
        let existing = try e.map { try JSONDecoder().decode(Server.self, from: JSONEncoder().encode($0)) }
        let files = SshConfig.Files(home: "/home/u", read: { texts[$0] }, exists: { keys.contains($0) || texts[$0] != nil },
                                    glob: { p in texts.keys.filter { SshConfig.matches(pattern: p, $0) }.sorted() })
        let r = try #require(SshConfig.load(files, path: "/home/u/.ssh/config", existing: existing, defaultKeys: true))
        let names = Dictionary(uniqueKeysWithValues: (existing + r.servers).map { ($0.id, $0.name) })
        let got: JSONValue = .object([
            "servers": .array(r.servers.map { s in
                .object(["name": .string(s.name), "host": .string(s.host), "port": .number(Double(s.port)), "user": .string(s.username), "key": .string(s.privateKeyPath),
                         "agent": .bool(s.extra["SshAgent"] == .bool(true)), "via": .string(names[s.sshServerId] ?? ""), "tunnels": .array(s.tunnels.map(JSONValue.string))])
            }),
            "alreadyOnList": .number(Double(r.alreadyOnList)), "git": .number(Double(r.git)), "proxyCommands": .array(r.proxyCommands.map(JSONValue.string)),
        ])
        let expected = try #require(c.json["expect"])
        #expect(ListSync.canonical(got) == ListSync.canonical(expected))
    }

    @Test func plikiNaDysku() throws {
        let home = FileManager.default.temporaryDirectory.appendingPathComponent("wp-cfg-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: home.appendingPathComponent(".ssh/conf.d"), withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: home) }
        try Data("Include conf.d/*\nHost b\n".utf8).write(to: home.appendingPathComponent(".ssh/config"))
        try Data("Host a\n".utf8).write(to: home.appendingPathComponent(".ssh/conf.d/x"))
        let files = SshConfig.Files.disk(home: home.path)
        #expect(SshConfig.load(files, path: home.path + "/.ssh/config", existing: [], defaultKeys: false)?.servers.map(\.name) == ["a", "b"])
        #expect(SshConfig.load(files, path: home.path + "/nie-ma", existing: [], defaultKeys: false) == nil)
    }
}
