import Foundation
import Testing
@testable import WaypointCore

/// Przypadki z tests/shared/sync-cases.json, te same co w ListSyncTests.cs: Windows i Mac muszą liczyć identycznie.
@Suite struct ListSyncTests {
    struct Case: Sendable, CustomTestStringConvertible {
        let json: JSONObject
        var testDescription: String { if case .string(let s)? = json["name"] { return s } else { return "?" } }
    }

    static let cases: [Case] = {
        let url = URL(fileURLWithPath: #filePath).deletingLastPathComponent().appendingPathComponent("../../../../tests/shared/sync-cases.json").standardized
        let list = try! JSONDecoder().decode([JSONObject].self, from: Data(contentsOf: url))
        return list.map(Case.init)
    }()

    private func objects(_ v: JSONValue?) -> [JSONObject] {
        guard case .array(let a)? = v else { return [] }
        return a.compactMap { if case .object(let o) = $0 { return o } else { return nil } }
    }
    private func doc(_ v: JSONValue?) throws -> SyncDocument? {
        guard let v, v != .null else { return nil }
        return try SyncDocument(data: JSONEncoder().encode(v))
    }
    private func run(_ c: Case) throws -> (ListSync.Result, Int64) {
        guard case .number(let now)? = c.json["now"] else { throw SyncDocument.Problem.notOurs }
        let remote = try objects(c.json["remote"]).compactMap { try doc(.object($0)) }
        return (ListSync.merge(servers: objects(c.json["servers"]), profiles: objects(c.json["profiles"]), state: try doc(c.json["state"]), remote: remote, now: Int64(now)), Int64(now))
    }

    @Test(arguments: cases) func scalanie(c: Case) throws {
        let r = try run(c).0
        let got: JSONValue = .object([
            "document": r.document.json, "servers": .array(r.servers.map(JSONValue.object)), "profiles": .array(r.profiles.map(JSONValue.object)),
            "removedServers": .array(r.removedServers.map(JSONValue.string)), "removedProfiles": .array(r.removedProfiles.map(JSONValue.string)),
            "serverIds": .object(r.serverIds.mapValues(JSONValue.string)), "profileIds": .object(r.profileIds.mapValues(JSONValue.string)),
            "localChanged": .bool(r.localChanged), "added": .number(Double(r.added)),
        ])
        let expected = try #require(c.json["expect"])
        #expect(ListSync.canonical(got) == ListSync.canonical(expected))
    }

    @Test(arguments: cases) func drugieScalenieNicNieZmienia(c: Case) throws {
        let (r, now) = try run(c)
        let saved = try SyncDocument(data: r.document.serialized())
        #expect(saved == r.document)
        let again = ListSync.merge(servers: r.servers, profiles: r.profiles, state: saved, remote: [saved], now: now + 5000)
        #expect(!again.localChanged)
        #expect(again.document == r.document)
    }

    /// Lista przechodzi przez model Maca (`Server`) bez pozornych zmian: inaczej Mac nadpisywałby zmiany z Windows.
    @Test(arguments: cases) func modelMacaNiczegoNieZmienia(c: Case) throws {
        let (r, now) = try run(c)
        let servers = try r.servers.map { try JSONDecoder().decode(JSONObject.self, from: JSONEncoder().encode(JSONDecoder().decode(Server.self, from: JSONEncoder().encode($0)))) }
        let again = ListSync.merge(servers: servers, profiles: r.profiles, state: r.document, remote: [r.document], now: now + 5000)
        #expect(!again.localChanged)
        #expect(again.document == r.document)
    }

    @Test(arguments: ["", "[]", #"{"format":"inny","version":1}"#, #"{"format":"waypoint-sync","version":1,"servers":{"a":{"t":1}}}"#,
                      #"{"format":"waypoint-sync","version":1,"servers":{"a":{"da"#])
    func uszkodzonyPlikToOdmowa(json: String) {
        #expect(throws: SyncDocument.Problem.notOurs) { try SyncDocument(data: Data(json.utf8)) }
    }

    @Test func nowszaWersjaToOdmowa() {
        #expect(throws: SyncDocument.Problem.newer) { try SyncDocument(data: Data(#"{"format":"waypoint-sync","version":2}"#.utf8)) }
    }
}
