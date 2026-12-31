import Foundation
import Testing
@testable import WaypointCore

@Suite struct JumpHostTests {
    private func ssh(_ id: String, host: String? = nil, port: Int = 22, user: String = "u", via: String = "", key: String = "") -> Server {
        var s = Server(id: id, name: id.uppercased(), host: host ?? id + ".example.com", port: port, username: user, proto: .ssh, privateKeyPath: key)
        s.sshServerId = via
        return s
    }

    @Test func lancuchOdNajblizszegoCelu() throws {
        let list = [ssh("cel", via: "b"), ssh("b", via: "a"), ssh("a")]
        #expect(try JumpHosts.chain(for: list[0], in: list).map(\.id) == ["b", "a"])
        #expect(try JumpHosts.chain(for: list[2], in: list).isEmpty)
    }

    @Test func usunietySerwerIPetlaToOdmowa() {
        #expect(throws: JumpHosts.Problem.missing) { try JumpHosts.chain(for: ssh("cel", via: "x"), in: []) }
        let a = ssh("a", via: "b"), b = ssh("b", via: "a")
        #expect(throws: JumpHosts.Problem.loop("A")) { try JumpHosts.chain(for: a, in: [a, b]) }
    }

    @Test func rdpNieUzywaSerweraPosredniego() throws {
        var s = Server(host: "h", proto: .rdp)
        s.sshServerId = "nieistniejacy"
        #expect(!s.isOverSsh)
        #expect(s.probeable)
        #expect(try JumpHosts.chain(for: s, in: []).isEmpty)
        #expect(!ssh("cel", via: "a").probeable)
    }

    @Test func polecenieZWlasnymKluczemIPortem() {
        let cel = ssh("cel", host: "10.0.0.5", port: 2222), a = ssh("a", port: 2200, user: "jump", key: "/k/id")
        let l = SshCommand.build(cel, via: [a], homeDirectory: "/h", fileExists: { _ in true })
        let proxy = l.arguments.first { $0.hasPrefix("ProxyCommand=") }
        #expect(proxy == "ProxyCommand=exec '/usr/bin/ssh' '-o' 'ServerAliveInterval=30' '-o' 'ServerAliveCountMax=4' '-i' '/k/id' "
            + "'-p' '2200' '-l' 'jump' '-W' '10.0.0.5:2222' '--' 'a.example.com'")
        #expect(l.arguments.suffix(4) == ["-l", "u", "--", "10.0.0.5"])
    }

    @Test func znakiSpecjalneNieUciekajaDoPowloki() {
        let cel = ssh("cel", host: "h'; touch /tmp/x; '"), a = ssh("a", host: "50%h", user: "u")
        let proxy = SshCommand.build(cel, via: [a], homeDirectory: "/h", fileExists: { _ in true }).arguments.first { $0.hasPrefix("ProxyCommand=") }!
        #expect(proxy.contains(#"'h'\''; touch /tmp/x; '\'':22'"#))
        #expect(proxy.hasSuffix("'50%%h'"))
    }

    @Test func adresIPv6WNawiasach() {
        let l = SshCommand.build(ssh("cel", host: "fd00::5"), via: [ssh("a")], homeDirectory: "/h", fileExists: { _ in true })
        #expect(l.arguments.contains { $0.contains("'[fd00::5]:22'") })
    }

    @Test func ktoPytaOHaslo() {
        let cel = ssh("cel", host: "10.0.0.5", user: "root"), a = ssh("a", user: "jump")
        let route = [a, cel]
        #expect(Askpass.server(for: "jump@a.example.com's password: ", route: route, asked: [])?.id == "a")
        #expect(Askpass.server(for: "(root@10.0.0.5) Password: ", route: route, asked: ["a"])?.id == "cel")
        #expect(Askpass.server(for: "root@inny's password: ", route: route, asked: []) == nil)
        #expect(Askpass.server(for: "Password: ", route: route, asked: []) == nil)
        // Bez serwera pośredniego pytać może tylko cel, choćby ssh_config zmieniał jego nazwę.
        #expect(Askpass.server(for: "root@inny's password: ", route: [cel], asked: [])?.id == "cel")
    }

    @Test func tenSamAdresNaRoznychPortachWKolejnosciLaczenia() {
        let a = ssh("a", host: "gw", port: 22), cel = ssh("cel", host: "gw", port: 2222)
        #expect(Askpass.server(for: "u@gw's password: ", route: [a, cel], asked: [])?.id == "a")
        #expect(Askpass.server(for: "u@gw's password: ", route: [a, cel], asked: ["a"])?.id == "cel")
    }
}
