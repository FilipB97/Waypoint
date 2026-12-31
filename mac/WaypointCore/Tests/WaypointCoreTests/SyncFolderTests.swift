import Foundation
import Testing
@testable import WaypointCore

@Suite struct SyncFolderTests {
    /// Dwa komputery z własnymi danymi i wspólnym folderem.
    private final class Computer {
        let sync: SyncFolder
        let data: URL
        var servers: [JSONObject]
        init(_ root: URL, _ name: String, _ servers: [JSONObject]) {
            data = root.appendingPathComponent(name)
            sync = SyncFolder(folder: root.appendingPathComponent("chmura"), dataDirectory: data)
            self.servers = servers
        }
        @discardableResult func run(now: Int64) throws -> ListSync.Result {
            let s = sync.read()
            let r = ListSync.merge(servers: servers, profiles: [], state: s.state, remote: s.remote, now: now)
            servers = r.servers
            try sync.write(r.document, after: s)
            return r
        }
        var names: [String] { servers.map { if case .string(let n)? = $0["Name"] { return n } else { return "?" } } }
    }

    private func server(_ id: String) -> JSONObject { ["Id": .string(id), "Name": .string(id.uppercased()), "Protocol": .string("Ssh")] }

    private func withRoot(_ body: (URL) throws -> Void) throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("wp-sync-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: root.appendingPathComponent("chmura"), withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: root) }
        try body(root)
    }

    @Test func zmianyPrzechodzaWObieStrony() throws {
        try withRoot { root in
            let a = Computer(root, "a", [server("x")]), b = Computer(root, "b", [server("y")])
            try a.run(now: 100)
            #expect(try b.run(now: 200).added == 1)
            try a.run(now: 300)
            #expect(a.names == ["X", "Y"] && b.names == ["X", "Y"])
            b.servers.removeFirst()
            try b.run(now: 400)
            #expect(try a.run(now: 500).removedServers == ["x"])
            #expect(a.names == ["Y"])
        }
    }

    @Test func bezZmianNiczegoNieZapisuje() throws {
        try withRoot { root in
            let a = Computer(root, "a", [server("x")])
            try a.run(now: 100)
            let before = a.sync.fingerprint()
            Thread.sleep(forTimeInterval: 0.05)
            try a.run(now: 200)
            #expect(a.sync.fingerprint() == before)   // inaczej komputery budziłyby się nawzajem bez końca
            #expect(!before.isEmpty)
        }
    }

    @Test func kopiaKonfliktowaJestWczytanaIUsunieta() throws {
        try withRoot { root in
            let a = Computer(root, "a", [server("x")])
            try a.run(now: 100)
            var copy = SyncDocument()
            copy.servers["z"] = SyncEntry(time: 150, data: ["Name": .string("Z")])
            let url = a.sync.folder.appendingPathComponent("waypoint-sync 2.json"), foreign = a.sync.folder.appendingPathComponent("waypoint-sync-notatki.json")
            try copy.serialized().write(to: url)
            try Data("{}".utf8).write(to: foreign)
            try a.run(now: 200)
            #expect(a.names == ["X", "Z"])
            #expect(!FileManager.default.fileExists(atPath: url.path))
            #expect(FileManager.default.fileExists(atPath: foreign.path))
        }
    }

    @Test func uszkodzonaListaNieKasujeSerwerowUInnych() throws {
        try withRoot { root in
            let a = Computer(root, "a", [server("x"), server("y")]), b = Computer(root, "b", [])
            func mark(_ c: Computer) -> String { ListSync.fingerprint(servers: c.servers, profiles: []) }
            try a.run(now: 100); a.sync.remember(mark(a))
            try b.run(now: 200)
            // Start po uszkodzeniu servers.json: lista pusta, a stan mówi, że serwery były.
            a.servers = []
            a.sync.forgetStateIfListChanged(mark(a))
            try a.run(now: 300); a.sync.remember(mark(a))
            #expect(a.names == ["X", "Y"])
            #expect(try !b.run(now: 400).localChanged)
            // Zwykły start: usunięcie przez użytkownika nadal działa.
            a.servers.removeFirst(); a.sync.remember(mark(a))
            a.sync.forgetStateIfListChanged(mark(a))
            try a.run(now: 500)
            #expect(try b.run(now: 600).removedServers == ["x"])
        }
    }

    @Test func zmianyZCzasuBezFolderuNieGina() throws {
        try withRoot { root in
            let a = Computer(root, "a", [server("x")]), b = Computer(root, "b", [])
            try a.run(now: 100)
            let away = root.appendingPathComponent("odlaczony")
            try FileManager.default.moveItem(at: a.sync.folder, to: away)
            a.servers.append(server("nowy"))
            #expect(throws: SyncFolder.Failure.folderMissing) { try a.run(now: 200) }
            try FileManager.default.moveItem(at: away, to: a.sync.folder)
            try a.run(now: 300)
            try b.run(now: 400)
            #expect(b.names == ["X", "NOWY"])
        }
    }

    @Test(arguments: [("{ uciety", SyncFolder.Failure.notOurs), (#"{"format":"waypoint-sync","version":9}"#, .newer)])
    func uszkodzonegoAniNowszegoPlikuNieNadpisuje(text: String, failure: SyncFolder.Failure) throws {
        try withRoot { root in
            let a = Computer(root, "a", [server("x")]), url = a.sync.folder.appendingPathComponent(SyncFolder.fileName)
            try Data(text.utf8).write(to: url)
            #expect(throws: failure) { try a.run(now: 100) }
            #expect(try String(contentsOf: url, encoding: .utf8) == text)
            #expect(a.names == ["X"])
        }
    }
}
