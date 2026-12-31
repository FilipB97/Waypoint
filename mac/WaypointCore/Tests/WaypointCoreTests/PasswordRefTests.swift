import Foundation
import Testing
@testable import WaypointCore

@Suite struct PasswordRefTests {
    @Test(arguments: [("op://Praca/Serwer/password", PasswordManagerKind.onePassword, "op://Praca/Serwer/password"),
                      (" bitwarden://Serwer web ", .bitwarden, "Serwer web"), ("keepassxc://Serwery/web 01", .keePassXC, "Serwery/web 01"),
                      ("pass://Praca/Serwer web/password", .protonPass, "pass://Praca/Serwer web/password"),
                      ("pass://Praca/Serwer web/", .protonPass, "pass://Praca/Serwer web/password"),   // samo „pass://sejf/wpis" oddaje cały wpis
                      ("pass://Praca/Serwer/Baza.hasło", .protonPass, "pass://Praca/Serwer/Baza.hasło")])
    func wskazanie(text: String, kind: PasswordManagerKind, entry: String) throws {
        let r = try #require(PasswordRef(text))
        #expect(r.kind == kind && r.entry == entry)
        #expect(PasswordRef(r.text) == r)
    }

    @Test(arguments: ["", "moje hasło", "op://Praca", "pass://Praca", "bitwarden://", "bitwarden://--session=x", "keepassxc://-a", "keepassxc://a\nb"])
    func niepoprawneWskazanie(text: String) { #expect(PasswordRef(text) == nil) }

    @Test func zProfiluPrzyLaczeniu() {
        var p = CredentialProfile(name: "P", username: "jan"), s = Server(host: "h", proto: .ssh)
        p.passwordRef = "bitwarden://wspolny"
        s.passwordRef = "bitwarden://wlasny"
        #expect(Credentials.resolve(s, profiles: [p]).passwordRef == "bitwarden://wlasny")
        s.credentialProfileId = p.id
        #expect(Credentials.resolve(s, profiles: [p]).passwordRef == "bitwarden://wspolny")
        p.passwordRef = ""
        #expect(Credentials.resolve(s, profiles: [p]).passwordRef == "")   // hasło profilu jest w Pęku kluczy
        #expect(Credentials.connectAs(s, user: "x", domain: "").passwordRef == "")
    }

    private final class Fake {
        var calls: [String] = []
        var master: [String] = []
        var asked: [Bool] = []
        var answer: ([String], [String: String], String?) -> (Int32, String, String)
        lazy var managers = PasswordManagers(find: { "/" + $0.tool }, run: { [unowned self] _, args, env, input, _ in
            calls.append(args.joined(separator: " "))
            let (code, out, err) = answer(args, env, input)
            return SshExec.Result(status: code, stdout: Data(out.utf8), stderr: Data(err.utf8))
        })
        init(_ answer: @escaping ([String], [String: String], String?) -> (Int32, String, String)) { self.answer = answer }
        func read(_ ref: String, database: String = "") throws -> String {
            try managers.read(PasswordRef(ref)!, database: database) { _, wrong in asked.append(wrong); return master.isEmpty ? nil : master.removeFirst() }
        }
        func problem(_ ref: String, database: String = "") -> PasswordManagers.Problem? {
            do { _ = try read(ref, database: database); return nil } catch let f as PasswordManagers.Failure { return f.problem } catch { return nil }
        }
    }

    @Test func onePassword() throws {
        let f = Fake { _, _, _ in (0, "tajne ", "") }
        #expect(try f.read("op://v/i/p") == "tajne ")
        #expect(f.calls == ["read --no-newline op://v/i/p"])
        f.answer = { _, _, _ in (1, "", "No accounts configured for use with 1Password CLI.\n") }
        #expect(f.problem("op://v/i/p") == .notSignedIn)
        f.answer = { _, _, _ in (1, "", "[ERROR] 2026/12/31 18:19:16 could not read secret\n") }
        #expect(throws: PasswordManagers.Failure(problem: .failed, kind: .onePassword, detail: "could not read secret")) { try f.read("op://v/i/p") }
    }

    @Test func protonPass() throws {
        #expect(PasswordRef(PasswordRef(kind: .protonPass, entry: "Praca/Serwer").text)?.text == "pass://Praca/Serwer/password")
        let f = Fake { _, _, _ in (0, "tajne \n", "") }
        #expect(try f.read("pass://Praca/Serwer web") == "tajne ")
        #expect(f.calls == ["item view --output human -- pass://Praca/Serwer web/password"])
        for (error, problem) in [
            ("ERROR main.rs:378: no session\nError: This operation requires an authenticated client\n", PasswordManagers.Problem.notSignedIn),
            ("Session is locked. Please unlock your session and try again.\nError: Error retrieving item\n\nCaused by:\n    1: Could not perform operation. Reason: SessionLocked\n", .locked),
            ("Error: Error retrieving item\n\nCaused by:\n    0: Error finding vault by name\n    1: Could not find vault Praca\n", .notFound),
            ("Error: Field does not exist: password\n", .notFound),
        ] {
            f.answer = { _, _, _ in (1, "", error) }
            #expect(f.problem("pass://Praca/Serwer") == problem)
        }
        f.answer = { _, _, _ in (1, "", "Error: x\n\nCaused by:\n    1: Invalid status code: 503\n") }
        #expect(throws: PasswordManagers.Failure(problem: .failed, kind: .protonPass, detail: "Invalid status code: 503")) { try f.read("pass://a/b") }
    }

    /// Prawdziwy pass-cli bez zalogowanego konta: WAYPOINT_PROTONPASS = ścieżka programu.
    @Test(.enabled(if: ProcessInfo.processInfo.environment["WAYPOINT_PROTONPASS"] != nil)) func prawdziwyProtonPassBezKonta() {
        let m = PasswordManagers(find: { _ in ProcessInfo.processInfo.environment["WAYPOINT_PROTONPASS"] })
        #expect(throws: PasswordManagers.Failure(problem: .notSignedIn, kind: .protonPass)) { try m.read(PasswordRef("pass://Praca/Serwer")!, database: "") { _, _ in nil } }
    }

    private func bitwardenVault() -> Fake {
        Fake { a, env, _ in
            switch a[0] {
            case "status": return (0, #"{"serverUrl":null,"status":"locked"}"#, "")
            case "unlock": return env["WAYPOINT_BW"] == "glowne" ? (0, "SESJA", "")
                : (1, "", env["WAYPOINT_BW"] == "stare" ? "Invalid master password." : "ERROR bitwarden_core: error=x\n\nCryptography error, The decryption operation failed")
            case "get" where env["BW_SESSION"] != "SESJA": return (1, "", "Vault is locked.")
            case "get" where a[2] == "web": return (0, "tajne\n", "")
            case "get" where a[2] == "dwa": return (1, "", "More than one result was found. Try getting a specific object by `id` instead.")
            case "get": return (1, "", "Not found.")
            default: return (0, "Syncing complete.", "")
            }
        }
    }

    @Test func bitwardenPytaRazOHasloGlowne() throws {
        let f = bitwardenVault()
        f.master = ["stare", "zle", "", "glowne"]
        #expect(try f.read("bitwarden://web") == "tajne")
        #expect(try f.read("bitwarden://web") == "tajne")
        #expect(f.asked == [false, true, true, true])
        #expect(!f.calls.contains { $0.contains("glowne") })   // hasło główne nie idzie argumentem
    }

    @Test func bitwardenBledy() {
        let f = bitwardenVault()
        #expect(f.problem("bitwarden://web") == .cancelled)
        f.master = ["glowne"]
        #expect(f.problem("bitwarden://dwa") == .ambiguous)
        #expect(f.problem("bitwarden://nowy") == .notFound)
        #expect(f.calls.filter { $0.hasPrefix("sync") }.count == 1)
        #expect(Fake { _, _, _ in (0, #"{"status":"unauthenticated"}"#, "") }.problem("bitwarden://web") == .notSignedIn)
    }

    @Test func keePassXC() throws {
        let db = FileManager.default.temporaryDirectory.appendingPathComponent("wp-\(UUID().uuidString).kdbx")
        try Data().write(to: db)
        defer { try? FileManager.default.removeItem(at: db) }
        let f = Fake { a, _, input in input != "glowne" ? (1, "", "") : a[0] == "ls" ? (0, "Serwery/", "") : a.last == "Serwery/web" ? (0, "tajne\n", "") : (1, "", "Nie ma") }
        f.master = ["zle", "glowne"]
        #expect(try f.read("keepassxc://Serwery/web", database: db.path) == "tajne")
        #expect(f.problem("keepassxc://nie/ma", database: db.path) == .notFound)
        #expect(f.asked == [false, true])
        #expect(f.problem("keepassxc://Serwery/web", database: db.path + ".nie-ma") == .noDatabase)
    }

    /// Prawdziwy bw z kontem na serwerze testowym: WAYPOINT_BITWARDEN = „program|hasło główne|wpis|hasło|nazwa pasująca do dwóch wpisów".
    @Test(.enabled(if: ProcessInfo.processInfo.environment["WAYPOINT_BITWARDEN"] != nil)) func prawdziwyBitwarden() throws {
        let p = ProcessInfo.processInfo.environment["WAYPOINT_BITWARDEN"]!.split(separator: "|").map(String.init)
        let m = PasswordManagers(find: { _ in p[0] })
        var answers = ["zle", p[1]]
        #expect(try m.read(PasswordRef("bitwarden://" + p[2])!, database: "") { _, _ in answers.removeFirst() } == p[3])
        #expect(throws: PasswordManagers.Failure(problem: .ambiguous, kind: .bitwarden)) { try m.read(PasswordRef("bitwarden://" + p[4])!, database: "") { _, _ in nil } }
        #expect(throws: PasswordManagers.Failure(problem: .notFound, kind: .bitwarden)) { try m.read(PasswordRef("bitwarden://nie-ma-takiego")!, database: "") { _, _ in nil } }
    }

    /// Prawdziwy keepassxc-cli: WAYPOINT_KEEPASSXC = „program|baza|hasło główne|wpis|hasło".
    @Test(.enabled(if: ProcessInfo.processInfo.environment["WAYPOINT_KEEPASSXC"] != nil)) func prawdziwyKeePassXC() throws {
        let p = ProcessInfo.processInfo.environment["WAYPOINT_KEEPASSXC"]!.split(separator: "|").map(String.init)
        let m = PasswordManagers(find: { _ in p[0] })
        var answers = ["zle", p[2]]
        #expect(try m.read(PasswordRef("keepassxc://" + p[3])!, database: p[1]) { _, _ in answers.removeFirst() } == p[4])
        #expect(throws: PasswordManagers.Failure(problem: .notFound, kind: .keePassXC)) { try m.read(PasswordRef("keepassxc://nie/ma")!, database: p[1]) { _, _ in nil } }
    }
}
