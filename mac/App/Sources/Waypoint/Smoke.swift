import AppKit
import Security
import SwiftTerm
import WaypointCore
import WaypointRDP

/// Test dymny dla CI (runner macOS nie ma człowieka, który by kliknął): przy WAYPOINT_SMOKE_DIR
/// aplikacja sama przechodzi przez główne ekrany, łączy się z lokalnym sshd i zapisuje zrzuty okna,
/// zawartość terminala oraz wynik. Bez tej zmiennej nic się nie dzieje.
///
/// Scenariusz (serwery z WAYPOINT_DATA_DIR, przygotowane przez workflow):
///  1. lista + szczegóły, arkusz edycji;
///  2. serwer z hasłem w Pęku kluczy → logowanie bez pytania (askpass + Keychain), komenda w powłoce;
///  3. serwer bez zapisanego hasła → karta z pytaniem o hasło (zrzut), odpowiedź, logowanie.
@MainActor
enum Smoke {
    static func startIfRequested() {
        guard let dir = ProcessInfo.processInfo.environment["WAYPOINT_SMOKE_DIR"] else { return }
        let out = URL(fileURLWithPath: dir, isDirectory: true)
        try? FileManager.default.createDirectory(at: out, withIntermediateDirectories: true)
        Task { await run(out) }
    }

    private static var log: [String] = []

    private static func note(_ s: String, _ out: URL) {
        log.append(s)
        try? log.joined(separator: "\n").write(to: out.appendingPathComponent("smoke.log"), atomically: true, encoding: .utf8)
    }

    private static func run(_ out: URL) async {
        let model = AppModel.shared
        let env = ProcessInfo.processInfo.environment
        var ok = true

        guard let window = await waitFor(10, { AppModel.mainWindow }) else {
            note("FAIL: brak okna", out); finish(out, ok: false); return
        }
        window.setContentSize(NSSize(width: 980, height: 640))   // ekran runnera ma 1024×768
        window.center()
        NSApp.activate(ignoringOtherApps: true)
        note("okno: \(window.frame.size), serwery: \(model.servers.count)", out)

        // 1. Lista + szczegóły + edytor
        model.selection = model.servers.first?.id
        try? await Task.sleep(for: .seconds(1.5))
        snapshot(window, out.appendingPathComponent("01-lista.png"))
        if let s = model.servers.first {
            model.beginEdit(s)
            try? await Task.sleep(for: .seconds(1.5))
            if let sheet = window.attachedSheet { snapshot(sheet, out.appendingPathComponent("02-edytor.png")) }
            else { note("uwaga: brak arkusza edycji", out) }
            model.editing = nil
            try? await Task.sleep(for: .seconds(1))
        }

        // 2. Logowanie hasłem z Pęku kluczy. Hasło zapisuje sama aplikacja (jak po „Zapisz w Pęku kluczy")
        //    — wpis dodany innym programem (np. `security`) wywołałby systemowe pytanie o dostęp.
        if let id = env["WAYPOINT_SMOKE_KEYCHAIN_SERVER"], let s = model.servers.first(where: { $0.id == id }),
           let password = env["WAYPOINT_SMOKE_PASSWORD"] {
            keychainServerID = id
            note(Keychain.save(password, for: id, label: "Waypoint — smoke") ? "hasło zapisane w Pęku kluczy" : "FAIL: zapis do Pęku kluczy", out)
            model.connect(s)
            let session = model.activeSession!.terminal!
            let prompted = await waitFor(15, { session.auth.prompt != nil ? true : (bufferText(session).contains("$ ") || bufferText(session).contains("% ") ? true : nil) })
            if session.auth.prompt != nil {
                note("FAIL: pytanie o hasło mimo hasła w Pęku kluczy: \(session.auth.prompt!.text)", out)
                snapshot(window, out.appendingPathComponent("03-nieoczekiwane-pytanie.png"))
                session.auth.prompt?.answer(nil, false)
                ok = false
            } else if prompted == nil {
                note("FAIL: brak znaku zachęty powłoki po 15 s", out); ok = false
            }
            session.view.send(txt: "echo WAYPOINT_SMOKE_$((40+2)); uname -sm\r")
            let done = await waitFor(8, { bufferText(session).contains("WAYPOINT_SMOKE_42") ? true : nil })
            try? await Task.sleep(for: .seconds(0.7))   // ostatnie wiersze muszą zdążyć się narysować
            let t = session.view.getTerminal()
            note("terminal: \(t.cols)×\(t.rows), widok \(Int(session.view.frame.width))×\(Int(session.view.frame.height))", out)
            if t.rows < 10 || t.cols < 40 { note("FAIL: terminal za mały", out); ok = false }
            snapshot(window, out.appendingPathComponent("03-terminal.png"))
            try? bufferText(session).write(to: out.appendingPathComponent("terminal-keychain.txt"), atomically: true, encoding: .utf8)
            note(done == true ? "OK: logowanie z Pęku kluczy i komenda" : "FAIL: komenda nie wykonała się", out)
            ok = ok && done == true
        }

        // 3. Pytanie o hasło w karcie
        if let id = env["WAYPOINT_SMOKE_PROMPT_SERVER"], let s = model.servers.first(where: { $0.id == id }),
           let password = env["WAYPOINT_SMOKE_PASSWORD"] {
            model.connect(s)
            let session = model.activeSession!.terminal!
            let p = await waitFor(15, { session.auth.prompt })
            if let p {
                try? await Task.sleep(for: .seconds(0.8))
                snapshot(window, out.appendingPathComponent("04-pytanie-o-haslo.png"))
                note("pytanie: \(p.kind) — \(p.text.trimmingCharacters(in: .whitespacesAndNewlines))", out)
                p.answer(password, false)
                session.view.send(txt: "echo WAYPOINT_PROMPT_$((40+2))\r")
                let done = await waitFor(10, { bufferText(session).contains("WAYPOINT_PROMPT_42") ? true : nil })
                try? await Task.sleep(for: .seconds(0.7))
                snapshot(window, out.appendingPathComponent("05-po-zalogowaniu.png"))
                try? bufferText(session).write(to: out.appendingPathComponent("terminal-prompt.txt"), atomically: true, encoding: .utf8)
                note(done == true ? "OK: logowanie hasłem wpisanym w karcie" : "FAIL: brak logowania po podaniu hasła", out)
                ok = ok && done == true
            } else {
                note("FAIL: nie pojawiło się pytanie o hasło", out)
                snapshot(window, out.appendingPathComponent("04-brak-pytania.png"))
                try? bufferText(session).write(to: out.appendingPathComponent("terminal-prompt.txt"), atomically: true, encoding: .utf8)
                ok = false
            }
        }

        // 4b. Snippety, paleta, czcionka: snippet ze zmiennymi serwera idzie do terminala A.
        if model.sessions.count >= 1, let term = model.sessions.first?.terminal {
            model.activateTab(0)
            model.saveSnippets([CommandSnippet(name: "Kto i gdzie", command: "echo SNIP_{user}_{port}_$((40+2))")] + model.snippets)
            try? await Task.sleep(for: .seconds(0.5))
            model.sendSnippet(at: 0)
            let got = await waitFor(8, { bufferText(term).contains("SNIP_\(term.server.username)_\(term.server.port)_42") ? true : nil })
            note(got == true ? "OK: snippet ze zmiennymi wysłany do terminala" : "FAIL: snippet nie dotarł", out)
            ok = ok && got == true
            let before = term.view.getTerminal().cols
            model.zoomTerminal(2)
            try? await Task.sleep(for: .seconds(0.8))
            let after = term.view.getTerminal().cols
            note(after < before ? "OK: powiększenie czcionki (\(before) → \(after) kolumn)" : "FAIL: czcionka bez zmian (\(before) → \(after))", out)
            ok = ok && after < before
            model.zoomTerminal(0)
            model.openPalette(seed: "root@db.example")
            try? await Task.sleep(for: .seconds(1.2))
            if let sheet = window.attachedSheet { snapshot(sheet, out.appendingPathComponent("14-paleta.png")) }
            model.paletteOpen = false
            try? await Task.sleep(for: .seconds(0.8))
            model.snippetPickerOpen = true
            try? await Task.sleep(for: .seconds(1.2))
            if let sheet = window.attachedSheet { snapshot(sheet, out.appendingPathComponent("15-snippety.png")) }
            model.snippetPickerOpen = false
            try? await Task.sleep(for: .seconds(0.8))
            snapshot(window, out.appendingPathComponent("16-terminal-snippet.png"))
        }

        // 5. Panel plików SFTP (ten sam serwer, hasło z Pęku kluczy): wysłanie, lista, pobranie z porównaniem.
        if let id = keychainServerID, let s = model.servers.first(where: { $0.id == id }) {
            model.openFiles(s)
            let fs = model.activeSession!.files!
            let ready = await waitFor(20, { fs.state == .ready ? true : (fs.auth.prompt != nil ? false : nil) })
            if ready != true {
                note("FAIL: panel plików — \(fs.auth.prompt.map { "pytanie: \($0.text)" } ?? "\(fs.state)")", out)
                snapshot(window, out.appendingPathComponent("10-pliki-blad.png"))
                ok = false
            } else {
                let tmp = FileManager.default.temporaryDirectory.appendingPathComponent("wp-smoke-\(UUID().uuidString.prefix(6))")
                try? FileManager.default.createDirectory(at: tmp.appendingPathComponent("folder z plikami"), withIntermediateDirectories: true)
                let name = "waypoint-smoke.txt"
                let payload = "WAYPOINT_SFTP_OK zażółć gęślą jaźń\n" + String(repeating: "x", count: 300_000)
                try? payload.write(to: tmp.appendingPathComponent(name), atomically: true, encoding: .utf8)
                try? "w folderze".write(to: tmp.appendingPathComponent("folder z plikami/a.txt"), atomically: true, encoding: .utf8)
                fs.upload([tmp.appendingPathComponent(name), tmp.appendingPathComponent("folder z plikami")])
                let listed = await waitFor(20, { !fs.busy && fs.entries.contains { $0.name == name } && fs.entries.contains { $0.name == "folder z plikami" } ? true : nil })
                fs.selection = Set(fs.entries.filter { $0.name == name }.map(\.id))
                fs.local.navigate(tmp)   // lewy panel: katalog z wysłanymi plikami
                try? await Task.sleep(for: .seconds(0.8))
                snapshot(window, out.appendingPathComponent("10-pliki.png"))
                var downloaded = false
                if listed == true, let e = fs.entries.first(where: { $0.name == name }) {
                    // Dwa panele: „Pobierz do panelu lokalnego" — plik ląduje w katalogu lewego panelu,
                    // a ten się odświeża.
                    let back = tmp.appendingPathComponent("pobrane")
                    try? FileManager.default.createDirectory(at: back, withIntermediateDirectories: true)
                    fs.local.navigate(back)
                    fs.download([e], to: fs.local.dir, reveal: false)
                    _ = await waitFor(20, { fs.busy ? nil : true })
                    downloaded = (try? String(contentsOf: back.appendingPathComponent(name), encoding: .utf8)) == payload
                        && fs.local.entries.contains { $0.name == name }
                    try? await Task.sleep(for: .seconds(0.5))
                    snapshot(window, out.appendingPathComponent("10b-dwa-panele.png"))
                }
                note(listed == true && downloaded ? "OK: SFTP — wysłanie pliku i folderu, lista, pobranie do panelu lokalnego (treść zgodna)"
                                                  : "FAIL: SFTP lista=\(listed == true) pobranie=\(downloaded) komunikat=\(fs.message ?? "-")", out)
                ok = ok && listed == true && downloaded
                // 6. Edytor: plik z CRLF → Monaco w WKWebView → dopisana linia → bezpieczny zapis → CRLF zostaje.
                let conf = "konfig.conf"
                try? "a=1\r\nb=2\r\n".write(to: tmp.appendingPathComponent(conf), atomically: true, encoding: .utf8)
                fs.upload([tmp.appendingPathComponent(conf)])
                _ = await waitFor(10, { !fs.busy && fs.entries.contains { $0.name == conf } ? true : nil })
                if let e = fs.entries.first(where: { $0.name == conf }) {
                    var opened = false
                    fs.readForEdit(e) { payload in
                        EditorWindowController.show(server: s, jumps: [], entry: e, payload: payload)
                        opened = true
                    }
                    _ = await waitFor(10, { opened ? true : nil })
                    if let wc = EditorWindowController.open.last {
                        let doc = wc.doc
                        let monaco = await waitFor(20, { doc.ready ? true : nil })
                        note(monaco == true ? "Monaco wczytane (\(doc.language), \(doc.format.encodingName), \(doc.format.eolLabel))"
                                            : "FAIL: Monaco nie wstało w WKWebView", out)
                        _ = try? await doc.bridge.webView.evaluateJavaScript(
                            "var m = monaco.editor.getEditors()[0].getModel(); m.setValue(m.getValue() + 'c=3\\n'); 1")
                        let dirty = await waitFor(5, { doc.dirty ? true : nil })
                        try? await Task.sleep(for: .seconds(0.8))
                        if let w = wc.window { snapshot(w, out.appendingPathComponent("11-edytor.png")) }
                        doc.saveFromButton()
                        _ = await waitFor(15, { !doc.saving && !doc.dirty ? true : nil })
                        var content: Data?
                        fs.perform({ c in try c.readFile(e.path) }) { r in content = (try? r.get()) ?? Data() }
                        _ = await waitFor(10, { content })
                        let expected = Data("a=1\r\nb=2\r\nc=3\r\n".utf8)
                        let saved = content == expected
                        note(saved && dirty == true ? "OK: edytor — zapis na serwer, CRLF zachowane (\(doc.status ?? ""))"
                                                    : "FAIL: edytor dirty=\(dirty == true) treść=\(content.map { String(decoding: $0, as: UTF8.self).debugDescription } ?? "-") status=\(doc.status ?? "-")", out)
                        ok = ok && monaco == true && saved
                        wc.window?.close()
                    } else {
                        note("FAIL: okno edytora się nie otworzyło (\(fs.message ?? "-"))", out); ok = false
                    }
                }

                // 7. sudo: plik roota → edytor tylko do odczytu → „Edytuj i zapisuj przez sudo" → zapis
                //    (hasło sudo = hasło logowania z Pęku kluczy) → właściciel root zostaje.
                if let e = fs.entries.first(where: { $0.name == "root-owned.conf" }) {
                    var opened = false
                    fs.readForEdit(e) { payload in
                        EditorWindowController.show(server: s, jumps: [], entry: e, payload: payload)
                        opened = true
                    }
                    _ = await waitFor(10, { opened ? true : nil })
                    if let wc = EditorWindowController.open.last {
                        let doc = wc.doc
                        _ = await waitFor(20, { doc.ready ? true : nil })
                        let wasReadOnly = doc.readOnly
                        try? await Task.sleep(for: .seconds(0.6))
                        if let w = wc.window { snapshot(w, out.appendingPathComponent("12-edytor-root.png")) }
                        doc.editWithSudo()
                        _ = try? await doc.bridge.webView.evaluateJavaScript(
                            "var m = monaco.editor.getEditors()[0].getModel(); m.setValue(m.getValue() + 'server_name smoke;\\n'); 1")
                        _ = await waitFor(5, { doc.dirty ? true : nil })
                        doc.saveFromButton()
                        _ = await waitFor(30, { (!doc.saving && !doc.dirty) || doc.connection.auth.prompt != nil ? true : nil })
                        if let p = doc.connection.auth.prompt { note("pytanie sudo: \(p.text)", out); p.answer(nil, false) }
                        var info: SftpAttributes?
                        var content: Data?
                        fs.perform({ c in (try c.stat(e.path), try c.readFile(e.path)) }) { r in
                            if let v = try? r.get() { info = v.0; content = v.1 }
                        }
                        _ = await waitFor(10, { content })
                        let ok7 = content == Data("listen 80;\nserver_name smoke;\n".utf8) && info?.uid == 0
                        note(ok7 && wasReadOnly ? "OK: sudo — plik roota zapisany, właściciel root (\(doc.status ?? ""))"
                                                : "FAIL: sudo ro=\(wasReadOnly) uid=\(info?.uid.map(String.init) ?? "-") treść=\(content.map { String(decoding: $0, as: UTF8.self).debugDescription } ?? "-") status=\(doc.status ?? "-")", out)
                        ok = ok && ok7 && wasReadOnly
                        if let w = wc.window { snapshot(w, out.appendingPathComponent("13-edytor-sudo.png")) }
                        wc.window?.close()
                    }
                } else {
                    note("FAIL: brak root-owned.conf na liście", out); ok = false
                }

                // Sprzątanie na serwerze testowym.
                let toDelete = fs.entries.filter { $0.name == name || $0.name == "folder z plikami" || $0.name == conf }
                fs.delete(toDelete)
                _ = await waitFor(10, { fs.busy ? nil : true })
            }
        }

        // 4. RDP przez Windows App (ustawienie serwera): plik .rdp powstaje, a bez Windows App (runner
        //    jej nie ma) — komunikat z App Store. Potem wbudowany klient: karta, pytanie o hasło, błąd połączenia.
        if let rdp = model.servers.first(where: { $0.proto == .rdp }) {
            model.activeSessionID = nil
            model.selection = rdp.id
            try? await Task.sleep(for: .seconds(0.8))
            snapshot(window, out.appendingPathComponent("07-rdp-szczegoly.png"))
            var viaApp = rdp
            viaApp.rdpUsesWindowsApp = true
            model.connect(viaApp)
            let shown = await waitFor(5, { model.alert != nil || model.toast != nil ? true : nil })
            try? await Task.sleep(for: .seconds(0.8))
            snapshot(window, out.appendingPathComponent("08-rdp-polacz.png"))
            let file = RdpLauncher.directory.appendingPathComponent(RdpFile.fileName(for: rdp))
            let content = (try? String(contentsOf: file, encoding: .utf8)) ?? ""
            try? content.write(to: out.appendingPathComponent("rdp-plik.rdp"), atomically: true, encoding: .utf8)
            let fileOK = content.contains("full address:s:\(rdp.host)")
            note(fileOK && shown == true ? "OK: RDP — plik .rdp i komunikat (\(RdpLauncher.isWindowsAppInstalled ? "Windows App" : "brak Windows App"))"
                                         : "FAIL: RDP plik=\(fileOK) komunikat=\(shown == true)", out)
            ok = ok && fileOK && shown == true
            model.alert = nil

            // Wbudowany klient (FreeRDP): nikt nie słucha na porcie 1 — karta, pytanie o hasło, potem błąd.
            var local = rdp
            local.host = "127.0.0.1"
            local.port = 1
            if RdpConnection.isAvailable {
                model.connect(local)
                let tab = await waitFor(5, { model.sessions.last?.rdp })
                let asked = await waitFor(8, { tab?.prompt })
                try? await Task.sleep(for: .seconds(0.6))
                snapshot(window, out.appendingPathComponent("08b-rdp-haslo.png"))
                asked?.answer("nie-to-haslo", false)
                // Na macOS WinPR nie widzi od razu odrzuconego połączenia — każda próba (NLA/TLS/RDP)
                // czeka na limit 15 s, więc koniec przychodzi po kilkudziesięciu sekundach.
                let ended = await waitFor(90, { () -> String? in
                    if case .ended(let m)? = tab?.state { return m ?? "" }
                    return nil
                })
                try? await Task.sleep(for: .seconds(0.6))
                snapshot(window, out.appendingPathComponent("08c-rdp-blad.png"))
                let rdpOK = tab != nil && asked != nil && ended?.isEmpty == false
                note(rdpOK ? "OK: RDP wbudowany — karta, pytanie o hasło, błąd: \(ended ?? "")"
                           : "FAIL: RDP wbudowany karta=\(tab != nil) hasło=\(asked != nil) koniec=\(ended ?? "brak") stan=\(String(describing: tab?.state))", out)
                ok = ok && rdpOK
                if let t = model.sessions.last, t.rdp != nil { model.close(t, confirm: false) }
            } else {
                note("FAIL: RDP — aplikacja zbudowana bez FreeRDP (WAYPOINT_FREERDP)", out)
                ok = false
            }

            if let s = model.servers.first(where: { $0.proto == .rdp }) {
                model.beginEdit(s)
                try? await Task.sleep(for: .seconds(1.2))
                if let sheet = window.attachedSheet { snapshot(sheet, out.appendingPathComponent("09-rdp-edytor.png")) }
                model.editing = nil
                try? await Task.sleep(for: .seconds(0.8))
            }
        }

        // Kilka kart (terminale i pliki): zrzut paska kart z aktywną pierwszą.
        model.activateTab(0)
        try? await Task.sleep(for: .seconds(1))
        snapshot(window, out.appendingPathComponent("06-karty.png"))

        // 8. Lista serwerów: kropki osiągalności (sshd na 2222 osiągalny), dziennik połączeń, grupy, pulpit.
        model.settings.showLatency = true
        let online = await waitFor(20, { () -> Bool? in
            guard let id = keychainServerID, case .online? = model.reach[id] else { return nil }
            return true
        })
        note(online == true ? "OK: osiągalność — lokalny sshd online (\(model.onlineCount)/\(model.reach.count) osiągalnych)"
                            : "FAIL: brak kropki osiągalności dla lokalnego sshd (\(model.reach))", out)
        ok = ok && online == true
        let logLines = ConnectionLog.readLines(dir: model.dataDirectory)
        try? logLines.joined(separator: "\n").write(to: out.appendingPathComponent("connections.log"), atomically: true, encoding: .utf8)
        let connects = logLines.filter { $0.contains("  CONNECTED ") }.count
        note(connects >= 3 ? "OK: dziennik połączeń — \(connects)× CONNECTED, \(logLines.count) linii"
                           : "FAIL: dziennik połączeń — \(connects)× CONNECTED", out)
        ok = ok && connects >= 3
        model.renameGroup("Klienci", to: "Klienci 2026")
        model.setCollapsed("Produkcja", true)
        let renamed = model.servers.contains { $0.group == "Klienci 2026" } && !model.servers.contains { $0.group == "Klienci" }
        note(renamed ? "OK: zmiana nazwy grupy" : "FAIL: zmiana nazwy grupy", out)
        ok = ok && renamed
        // Podstawiony tailscale (smoke-test.sh) oddaje tę samą odpowiedź, którą sprawdzają testy jednostkowe.
        if env["WAYPOINT_SMOKE_TAILSCALE"] != nil {
            let names = await model.tailscale.refresh(force: true)?.devices.map(\.name) ?? []
            let tsOK = names.contains("Mac Studio") && names.contains("BIURO-PC") && !names.contains("iPhone")
            note(tsOK ? "OK: Tailscale — \(names.joined(separator: ", "))" : "FAIL: Tailscale — \(names)", out)
            ok = ok && tsOK
        }
        model.showDashboard()
        try? await Task.sleep(for: .seconds(1.5))
        snapshot(window, out.appendingPathComponent("10-pulpit.png"))
        note(model.recentServers.count >= 2 ? "OK: pulpit — \(model.recentServers.count) ostatnio używanych"
                                            : "FAIL: pulpit bez ostatnio używanych", out)
        ok = ok && model.recentServers.count >= 2
        model.setCollapsed("Produkcja", false)
        // 9. Profil poświadczeń: serwer bez własnego hasła loguje się hasłem z profilu (Pęk kluczy, bez
        //    pytania); potem „Połącz jako…" i zrzuty menedżera profili, generatora i edycji serwera.
        if let id = env["WAYPOINT_SMOKE_PROMPT_SERVER"], let password = env["WAYPOINT_SMOKE_PASSWORD"],
           let base = model.servers.first(where: { $0.id == id }) {
            var p = CredentialProfile(name: "CI — konto testowe", username: base.username)
            p.domain = ""
            profileAccount = p.keychainAccount
            model.saveProfiles([p], passwords: [p.id: password])
            var srv = base
            srv.username = "ktos-inny"   // login serwera ma zostać zastąpiony loginem z profilu
            srv.credentialProfileId = p.id
            model.commit(srv)
            let resolved = model.resolved(srv)
            let viaProfile = resolved.username == base.username && resolved.keychainAccount == p.keychainAccount
            SessionPasswords.clear(resolved)   // hasło z kroku 3 nie może pomóc — ma przyjść z profilu
            model.connect(srv)
            let session = model.activeSession!.terminal!
            _ = await waitFor(15, { session.auth.prompt != nil || shellReady(session) ? true : nil })
            session.view.send(txt: "echo WAYPOINT_PROFILE_$((40+2))\r")
            let done = await waitFor(15, { session.auth.prompt != nil ? false : (bufferText(session).contains("WAYPOINT_PROFILE_42") ? true : nil) })
            if session.auth.prompt != nil { session.auth.prompt?.answer(nil, false) }
            note(done == true && viaProfile ? "OK: logowanie loginem i hasłem z profilu poświadczeń"
                                            : "FAIL: profil poświadczeń (login z profilu=\(viaProfile), wynik=\(String(describing: done)))", out)
            ok = ok && done == true && viaProfile
            try? await Task.sleep(for: .seconds(0.5))
            snapshot(window, out.appendingPathComponent("17-profil-terminal.png"))

            // „Połącz jako…" z jednorazowym hasłem.
            model.connectAsTarget = srv
            try? await Task.sleep(for: .seconds(1.2))
            if let sheet = window.attachedSheet { snapshot(sheet, out.appendingPathComponent("18-polacz-jako.png")) }
            model.connectAsTarget = nil
            try? await Task.sleep(for: .seconds(0.8))
            model.connectAs(srv, login: base.username, password: password, remember: false)
            let asTerm = model.activeSession!.terminal!
            _ = await waitFor(15, { asTerm.auth.prompt != nil || shellReady(asTerm) ? true : nil })
            asTerm.view.send(txt: "echo WAYPOINT_AS_$((40+2))\r")
            let asDone = await waitFor(15, { asTerm.auth.prompt != nil ? false : (bufferText(asTerm).contains("WAYPOINT_AS_42") ? true : nil) })
            if asTerm.auth.prompt != nil { asTerm.auth.prompt?.answer(nil, false) }
            note(asDone == true ? "OK: „Połącz jako…” z hasłem tylko dla tego połączenia" : "FAIL: „Połącz jako…”", out)
            ok = ok && asDone == true

            model.activeSessionID = nil
            model.beginEdit(srv)
            try? await Task.sleep(for: .seconds(1.2))
            if let sheet = window.attachedSheet { snapshot(sheet, out.appendingPathComponent("19-edytor-profil.png")) }
            model.editing = nil
            try? await Task.sleep(for: .seconds(0.8))
            model.profileManagerOpen = true
            try? await Task.sleep(for: .seconds(1.2))
            if let sheet = window.attachedSheet { snapshot(sheet, out.appendingPathComponent("20-profile.png")) }
            model.profileManagerOpen = false
            try? await Task.sleep(for: .seconds(0.8))
            model.generatorOpen = true
            try? await Task.sleep(for: .seconds(1.2))
            if let sheet = window.attachedSheet { snapshot(sheet, out.appendingPathComponent("21-generator.png")) }
            model.generatorOpen = false
            try? await Task.sleep(for: .seconds(0.8))
        }

        // 10. Telnet (nc udaje serwer), port szeregowy bez urządzenia, VNC i WWW.
        if let tel = model.servers.first(where: { $0.proto == .telnet && $0.port == 2323 }) {
            model.connect(tel)
            let t = model.activeSession!.terminal!
            let banner = await waitFor(10, { bufferText(t).contains("WAYPOINT_TELNET_BANNER") ? true : nil })
            t.view.send(txt: "hello-telnet\r")
            let sent = await waitFor(6, { () -> Bool? in
                let got = (try? Data(contentsOf: URL(fileURLWithPath: env["WAYPOINT_SMOKE_TELNET_IN"] ?? "/nonexistent"))) ?? Data()
                return String(decoding: got, as: UTF8.self).contains("hello-telnet\r\u{0}") ? true : nil
            })
            try? await Task.sleep(for: .seconds(0.5))
            snapshot(window, out.appendingPathComponent("22-telnet.png"))
            try? bufferText(t).write(to: out.appendingPathComponent("terminal-telnet.txt"), atomically: true, encoding: .utf8)
            note(banner == true && sent == true ? "OK: Telnet — baner odebrany, wpisany tekst wysłany (CR NUL)"
                                                : "FAIL: Telnet baner=\(banner == true) wysłane=\(sent == true)", out)
            ok = ok && banner == true && sent == true
        }
        if let ser = model.servers.first(where: { $0.proto == .serial }) {
            model.connect(ser)
            let t = model.activeSession!.terminal!
            let ended = await waitFor(8, { t.state == .ended(StreamHelper.failedExit) ? true : nil })
            let msg = bufferText(t).contains("cu.waypoint-brak")
            snapshot(window, out.appendingPathComponent("23-com.png"))
            note(ended == true && msg ? "OK: port szeregowy — brak urządzenia zgłoszony w karcie" : "FAIL: port szeregowy (\(t.state))", out)
            ok = ok && ended == true && msg
        }
        for (proto, expected) in [(RemoteProtocol.vnc, "vnc://admin@10.0.0.9"), (.http, "https://grafana.example.com/d/abc")] {
            guard let srv = model.servers.first(where: { $0.proto == proto }) else { continue }
            model.toast = nil
            model.connect(srv)
            let good = model.toast == expected
            note(good ? "OK: \(proto.badge) → \(expected)" : "FAIL: \(proto.badge) → \(model.toast ?? "nic")", out)
            ok = ok && good
        }
        model.activeSessionID = nil
        model.selection = model.servers.first(where: { $0.proto == .serial })?.id
        if let s = model.selected {
            model.beginEdit(s)
            try? await Task.sleep(for: .seconds(1.2))
            if let sheet = window.attachedSheet { snapshot(sheet, out.appendingPathComponent("24-edytor-com.png")) }
            model.editing = nil
            try? await Task.sleep(for: .seconds(0.8))
        }

        // 11. Przenosiny: import z FileZilli (z hasłem do Pęku kluczy) i eksport profilu.
        let fzURL = FileManager.default.temporaryDirectory.appendingPathComponent("wp-smoke-sitemanager.xml")
        let fzXML = """
        <?xml version="1.0"?><FileZilla3><Servers><Folder>Klient X
        <Server><Host>ftp.klient-x.example</Host><Port>21</Port><Protocol>0</Protocol><User>ania</User><Pass encoding="base64">c2VrcmV0</Pass><Logontype>1</Logontype><Name>FTP klienta</Name></Server>
        <Server><Host>sftp.klient-x.example</Host><Port>22</Port><Protocol>1</Protocol><User>ania</User><Logontype>1</Logontype><Name>SFTP klienta</Name></Server>
        </Folder></Servers></FileZilla3>
        """
        try? fzXML.write(to: fzURL, atomically: true, encoding: .utf8)
        let countBefore = model.servers.count
        let imp = model.importExternal(.fileZilla, from: fzURL)
        try? await Task.sleep(for: .seconds(1))
        snapshot(window, out.appendingPathComponent("25-import-filezilla.png"))
        model.alert = nil
        let ftpID = model.servers.first { $0.host == "ftp.klient-x.example" }?.id
        let pwOK = ftpID.map { Keychain.password(for: $0) == "sekret" } ?? false
        model.servers.filter { $0.group == "Klient X" }.forEach { Keychain.delete(for: $0.id) }
        let impOK = imp?.added == 2 && imp?.passwords == 1 && pwOK && model.servers.count == countBefore + 2
        note(impOK ? "OK: import z FileZilli — 2 serwery, hasło w Pęku kluczy" : "FAIL: import z FileZilli \(String(describing: imp)) hasło=\(pwOK)", out)
        ok = ok && impOK
        if env["WAYPOINT_SMOKE_SSHCONFIG"] != nil {
            try? await Task.sleep(for: .seconds(1))   // poprzedni komunikat musi zdążyć zniknąć
            model.importSshConfig()
            try? await Task.sleep(for: .seconds(1))
            snapshot(window, out.appendingPathComponent("25a-import-ssh-config.png"))
            model.alert = nil
            let gate = model.servers.first { $0.name == "smoke-brama" }, db = model.servers.first { $0.name == "smoke-baza" }
            let cfgOK = gate != nil && db?.sshServerId == gate?.id && !model.servers.contains { $0.host == "github.com" }
            note(cfgOK ? "OK: import z ~/.ssh/config z serwerem pośrednim" : "FAIL: import z ~/.ssh/config", out)
            ok = ok && cfgOK
        }
        let exportURL = out.appendingPathComponent("profil-eksport.json")
        let exported = model.exportProfile(to: exportURL)
        let back = (try? ProfileImport.parse(Data(contentsOf: exportURL)))?.count ?? -1
        let backProfiles = ((try? Data(contentsOf: exportURL)).map(ProfileExport.credentialProfiles(in:)) ?? []).count
        let expOK = exported && back == model.servers.count && backProfiles == model.profiles.count
        note(expOK ? "OK: eksport profilu — \(back) serwerów, profile poświadczeń: \(backProfiles)" : "FAIL: eksport profilu (\(back))", out)
        ok = ok && expOK

        // 11a. Hasła z eksportu Proton Pass: dopasowanie, arkusz, zapis do Pęku kluczy, usunięcie pliku.
        if env["WAYPOINT_SMOKE_SSHCONFIG"] != nil {
            _ = await waitFor(5, { window.attachedSheet == nil ? true : nil })
            let file = FileManager.default.temporaryDirectory.appendingPathComponent("wp-smoke-proton.csv")
            try? """
            type,name,url,email,username,password,note,totp,createTime,modifyTime,vault
            login,Panel bramy,https://10.9.9.1/,,ops,proton-1,,,1,2,Praca
            login,smoke-baza stara,,,,proton-2,,,1,2,Praca
            login,smoke-baza nowa,,,,proton-3,,,1,2,Praca
            """.write(to: file, atomically: true, encoding: .utf8)
            model.importProtonPass(from: file)
            _ = await waitFor(5, { window.attachedSheet })
            try? await Task.sleep(for: .seconds(1))
            if let sheet = window.attachedSheet { snapshot(sheet, out.appendingPathComponent("32-proton-pass.png")) }
            let data = model.protonImport
            let gate = model.servers.first { $0.name == "smoke-brama" }, db = model.servers.first { $0.name == "smoke-baza" }
            let first = data?.matches.first { $0.id == gate?.id }, second = data?.matches.first { $0.id == db?.id }
            var protonOK = first?.selected == 0 && second?.selected == nil && second?.logins.count == 2
            if let first, let second { model.saveProtonPass([(first.target, first.logins[0]), (second.target, second.logins[1])], file: file) }
            _ = await waitFor(5, { model.alert })
            try? await Task.sleep(for: .seconds(1))
            snapshot(window, out.appendingPathComponent("33-proton-pass-wynik.png"))
            model.alert?.action?()
            model.alert = nil
            protonOK = protonOK && gate.flatMap { Keychain.password(for: $0.id) } == "proton-1" && db.flatMap { Keychain.password(for: $0.id) } == "proton-3"
                && !FileManager.default.fileExists(atPath: file.path)
            [gate, db].compactMap { $0?.id }.forEach { Keychain.delete(for: $0) }
            note(protonOK ? "OK: hasła z eksportu Proton Pass w Pęku kluczy, plik usunięty" : "FAIL: import z Proton Pass \(String(describing: data?.matches.map { [$0.target.name] + $0.logins.map(\.title) }))", out)
            ok = ok && protonOK
        }

        // 11b. Hasło z KeePassXC: arkusz z pytaniem o hasło główne (raz złe, raz dobre), potem logowanie.
        if let id = env["WAYPOINT_SMOKE_MANAGER_SERVER"], let s = model.servers.first(where: { $0.id == id }),
           let master = env["WAYPOINT_SMOKE_MASTER"], let database = env["WAYPOINT_SMOKE_KDBX"] {
            model.settings.keePassDatabase = database
            // „Sprawdź" w edycji serwera: arkusz nad arkuszem, złe hasło, rezygnacja.
            _ = await waitFor(5, { window.attachedSheet == nil ? true : nil })   // poprzedni komunikat jeszcze się zamyka
            model.beginEdit(s)
            let editor = await waitFor(8, { window.attachedSheet })
            try? await Task.sleep(for: .seconds(1))
            let ref = PasswordRef(s.passwordRef)!
            let test = Task { await ManagedPasswords.read(ref, ask: ManagedPasswords.askInSheet(ref.kind)) }
            var last: NSWindow?
            var asked = 0
            for (text, button) in [("zle", "pm.unlock"), ("", "btn.cancel")] {
                guard let sheet = await waitFor(20, { editor?.attachedSheet.flatMap { $0 === last ? nil : $0 } }) else { break }
                try? await Task.sleep(for: .seconds(0.7))
                snapshot(sheet, out.appendingPathComponent("31\(asked == 0 ? "a" : "b")-sprawdz-haslo-glowne.png"))
                last = sheet
                guard let field: NSSecureTextField = find(in: sheet.contentView, where: { _ in true }),
                      let press: NSButton = find(in: sheet.contentView, where: { $0.title == L(button) }) else {
                    note("arkusz bez pola albo przycisku: \(tree(sheet.contentView))", out)
                    break
                }
                field.stringValue = text
                press.performClick(nil)
                asked += 1
            }
            var cancelled = false
            if asked == 2, case .failure(let f) = await test.value { cancelled = f.problem == .cancelled }
            note(cancelled ? "OK: „Sprawdź” pyta o hasło główne w arkuszu" : "FAIL: „Sprawdź” — pytań \(asked)", out)
            ok = ok && cancelled
            if let editor { snapshot(editor, out.appendingPathComponent("31-edytor-keepassxc.png")) }
            model.editing = nil
            // Bez czekania na zamknięcie arkusza, jak przy wyborze serwera z palety poleceń: pytanie musi pojawić się w karcie.
            model.connect(s)
            let tab = model.activeSession!, session = tab.terminal!
            var questions = 0
            for (text, wrong) in [("zle", false), (master, true)] {
                guard let p = await waitFor(25, { session.auth.prompt.flatMap { $0.title != nil && $0.isRetry == wrong ? $0 : nil } }) else { break }
                try? await Task.sleep(for: .seconds(0.8))
                snapshot(window, out.appendingPathComponent("30\(wrong ? "b" : "a")-haslo-glowne.png"))
                p.answer(text, false)
                questions += 1
            }
            session.view.send(txt: "echo WAYPOINT_KP_$((40+2))\r")
            let done = await waitFor(20, { bufferText(session).contains("WAYPOINT_KP_42") ? true : nil })
            try? await Task.sleep(for: .seconds(0.7))
            snapshot(window, out.appendingPathComponent("30-po-keepassxc.png"))
            let kpOK = questions == 2 && done == true && session.auth.prompt == nil && !Keychain.hasPassword(for: id)
            note(kpOK ? "OK: logowanie hasłem z KeePassXC"
                      : "FAIL: KeePassXC — pytań \(questions), zalogowano \(done == true), pytanie w karcie: \(session.auth.prompt?.problem ?? "brak")", out)
            ok = ok && kpOK
            model.close(tab, confirm: false)
        }

        // 12. Motywy: preset terminala podąża za trybem aplikacji (ciemny Tokyo Night, jasny Solarized).
        if let tab = model.sessions.first(where: { $0.terminal?.isRunning == true }), let term = tab.terminal {
            model.activeSessionID = tab.id
            func bg() -> String {
                guard let c = term.view.nativeBackgroundColor.usingColorSpace(.sRGB) else { return "?" }
                return String(format: "#%02X%02X%02X", Int((c.redComponent * 255).rounded()),
                              Int((c.greenComponent * 255).rounded()), Int((c.blueComponent * 255).rounded()))
            }
            model.settings.themeVariantDark = "TokyoNight"
            model.settings.theme = AppTheme.dark.rawValue
            model.applyAppearance()
            try? await Task.sleep(for: .seconds(1.2))
            snapshot(window, out.appendingPathComponent("26-motyw-tokyo.png"))
            let dark = bg()
            model.settings.themeVariantLight = "Solarized"
            model.settings.theme = AppTheme.light.rawValue
            model.applyAppearance()
            try? await Task.sleep(for: .seconds(1.2))
            snapshot(window, out.appendingPathComponent("27-motyw-solarized.png"))
            let light = bg()
            let themesOK = dark == "#1A1B26" && light == "#FDF6E3"
            note(themesOK ? "OK: motywy terminala (Tokyo Night \(dark), Solarized \(light))" : "FAIL: motywy terminala \(dark) / \(light)", out)
            ok = ok && themesOK
            model.settings.theme = AppTheme.system.rawValue
            model.settings.themeVariantDark = ThemePreset.defaultId
            model.settings.themeVariantLight = ThemePreset.defaultId
            model.applyAppearance()
        }

        // 13. Karta w osobnym oknie i z powrotem (sesja ta sama — proces działa dalej).
        if let tab = model.sessions.first(where: { $0.terminal?.isRunning == true }) {
            let count = model.sessions.count
            model.detach(tab)
            try? await Task.sleep(for: .seconds(1.2))
            let wc = SessionWindowController.open.first { $0.tab.id == tab.id }
            if let w = wc?.window { snapshot(w, out.appendingPathComponent("28-osobne-okno.png")) }
            let detachedOK = wc != nil && model.sessions.count == count - 1 && tab.isRunning
            wc?.reattach()
            try? await Task.sleep(for: .seconds(0.8))
            let backOK = model.sessions.count == count && tab.isRunning && SessionWindowController.open.isEmpty
            note(detachedOK && backOK ? "OK: karta w osobnym oknie i z powrotem (połączenie nie zerwane)"
                                      : "FAIL: osobne okno odłączono=\(detachedOK) powrót=\(backOK)", out)
            ok = ok && detachedOK && backOK
        }

        // 14. Klient REST: import kolekcji Postmana (zmienna base_url → środowisko, token Bearer → Pęk kluczy),
        //     wysyłka do lokalnego serwera HTTP, skrypt testów zapisuje zmienną do środowiska.
        let pmURL = FileManager.default.temporaryDirectory.appendingPathComponent("wp-smoke-postman.json")
        let pm = #"""
        {"info":{"name":"Smoke API"},"variable":[{"key":"base_url","value":"http://127.0.0.1:8088"}],
         "item":[{"name":"Kto ja","request":{"method":"GET","url":{"raw":"{{base_url}}/api/me?x=1","query":[{"key":"x","value":"1"}]},
                  "auth":{"type":"bearer","bearer":[{"key":"token","value":"abc123"}]}},
                  "event":[{"listen":"test","script":{"exec":[
                    "pm.test('status 200', function(){ pm.expect(pm.response.code).to.equal(200); });",
                    "pm.test('token', function(){ pm.expect(pm.response.json().auth).to.equal('Bearer abc123'); });",
                    "pm.environment.set('got', pm.response.json().token);"]}}]}]}
        """#
        try? pm.write(to: pmURL, atomically: true, encoding: .utf8)
        if let restServer = model.importPostman(from: pmURL) {
            try? await Task.sleep(for: .seconds(0.5))   // zaznaczenie nowego wpisu najpierw pokazuje jego szczegóły
            model.connect(restServer)
            if let rs = model.activeSession?.rest {
                rs.send()
                let got = await waitFor(15, { !rs.sending && rs.response != nil ? true : nil })
                try? await Task.sleep(for: .seconds(0.8))
                snapshot(window, out.appendingPathComponent("29-rest.png"))
                let r = rs.response
                let tests = rs.testOutcome.tests
                let envVar = rs.activeEnvironment?.dictionary["got"]
                let restOK = got == true && r?.status == 200 && r?.body.contains("Bearer abc123") == true
                    && tests.count == 2 && tests.allSatisfy { $0.passed } && envVar == "WAYPOINT_REST_42"
                    && rs.collection.history.first?.status == 200
                note(restOK ? "OK: REST — import Postmana, Bearer z Pęku kluczy, testy 2/2, zmienna ze skryptu w środowisku"
                            : "FAIL: REST status=\(r?.status ?? -1) błąd=\(r?.error ?? "-") testy=\(tests.map { "\($0.name):\($0.passed)" }) env=\(envVar ?? "nil") \(rs.testOutcome.error)", out)
                ok = ok && restOK
                rs.collection.requests.forEach { Keychain.delete(for: $0.keychainAccount) }
            } else {
                note("FAIL: REST — brak karty konsoli", out); ok = false
            }
        } else {
            note("FAIL: REST — import Postmana", out); ok = false
        }

        // Okno Ustawień (⌘,) — tylko zrzut.
        let before = Set(NSApp.windows.filter(\.isVisible).map(ObjectIdentifier.init))
        // Pozycja „Ustawienia…" (⌘,) z menu aplikacji — tak, jak kliknąłby użytkownik.
        if let appMenu = NSApp.mainMenu?.items.first?.submenu,
           let i = appMenu.items.firstIndex(where: { $0.keyEquivalent == "," && $0.keyEquivalentModifierMask == .command }) {
            appMenu.performActionForItem(at: i)
        }
        if let w = await waitFor(5, { NSApp.windows.first { $0.isVisible && !before.contains(ObjectIdentifier($0)) } }) {
            try? await Task.sleep(for: .seconds(0.8))
            snapshot(w, out.appendingPathComponent("11-ustawienia.png"))
            w.close()
        } else {
            note("uwaga: nie otworzyło się okno Ustawień", out)
        }
        // Wspólna lista: plik powstaje, a serwer dopisany przez „drugi komputer" pojawia się na liście i zachowuje pole z Windows.
        let cloud = FileManager.default.temporaryDirectory.appendingPathComponent("wp-chmura-\(UUID().uuidString)")
        try? FileManager.default.createDirectory(at: cloud, withIntermediateDirectories: true)
        model.settings.syncFolder = cloud.path
        let shared = cloud.appendingPathComponent(SyncFolder.fileName)
        await model.sync.run()
        _ = await waitFor(10, { FileManager.default.fileExists(atPath: shared.path) ? true : nil })
        var syncOK = false
        if var doc = (try? Data(contentsOf: shared)).flatMap({ try? SyncDocument(data: $0) }) {
            let had = doc.servers.count
            doc.servers["zwindows"] = SyncEntry(time: Int64(Date().timeIntervalSince1970 * 1000), data: [
                "Name": .string("Dodany w Windows"), "Host": .string("10.0.0.9"), "Port": .number(3389), "Protocol": .string("Rdp"), "AudioMode": .number(1)])
            try? doc.serialized().write(to: shared, options: .atomic)
            await model.sync.run()
            let added = await waitFor(10, { model.servers.first { $0.id == "zwindows" } })
            syncOK = had > 0 && added?.name == "Dodany w Windows" && added?.rdpAudioMode == 1 && !model.sync.failed
            if let added { model.delete(added) }
            await model.sync.run()
            let gone = await waitFor(10, { (try? Data(contentsOf: shared)).flatMap { try? SyncDocument(data: $0) }?.servers["zwindows"]?.deleted == true ? true : nil })
            syncOK = syncOK && gone == true
        }
        model.sync.disable()
        try? FileManager.default.removeItem(at: cloud)
        note(syncOK ? "OK: wspólna lista serwerów — zapis, zmiana z drugiego komputera, usunięcie" : "FAIL: wspólna lista (\(model.sync.status))", out)
        ok = ok && syncOK

        // Arkusz „Sprawdź połączenie" — zrzut (serwer SSH z testu, na tym komputerze).
        if let s = model.servers.first(where: { $0.proto == .ssh }), let main = NSApp.windows.first(where: { $0.isVisible && $0.styleMask.contains(.resizable) }) {
            model.checkConnection(s)
            try? await Task.sleep(for: .seconds(4))
            if let sheet = main.attachedSheet { snapshot(sheet, out.appendingPathComponent("12-sprawdzanie.png")) }
            else { note("uwaga: nie otworzył się arkusz sprawdzania połączenia", out) }
            model.checkTarget = nil
        }

        // Link waypoint://connect/… (Skróty): nieznany serwer → komunikat; link z menu serwera prowadzi z powrotem do niego.
        model.alert = nil
        model.openLink(URL(string: "waypoint://connect/nie-ma-takiego-serwera")!)
        let linkMissing = model.alert?.title == L("link.title")
        model.alert = nil
        let linkBack = model.servers.first.flatMap { s in
            ServerLink.url(for: s, among: model.servers).flatMap(ServerLink.query(from:)).flatMap { ServerLink.find($0, in: model.servers)?.id == s.id }
        } ?? false
        note(linkMissing && linkBack ? "OK: link waypoint:// — nieznany serwer zgłoszony, link z menu wraca do serwera"
                                     : "FAIL: link waypoint:// (nieznany=\(linkMissing), powrót=\(linkBack))", out)
        ok = ok && linkMissing && linkBack

        // Aktualizacja: ta sama aplikacja przechodzi, zmieniona i podpisana inaczej (ad-hoc) nie.
        let signCopy = FileManager.default.temporaryDirectory.appendingPathComponent("wp-sign-\(UUID().uuidString).app")
        func tool(_ path: String, _ args: [String]) -> Bool {
            let p = Process()
            p.executableURL = URL(fileURLWithPath: path)
            p.arguments = args
            guard (try? p.run()) != nil else { return false }
            p.waitUntilExit()
            return p.terminationStatus == 0
        }
        let own = CodeIdentity.check(Bundle.main.bundleURL)
        _ = tool("/usr/bin/ditto", [Bundle.main.bundlePath, signCopy.path])
        let same = CodeIdentity.check(signCopy)
        try? Data("x".utf8).write(to: signCopy.appendingPathComponent("Contents/Resources/obcy.txt"))
        let changed = CodeIdentity.check(signCopy)
        _ = tool("/usr/bin/codesign", ["--force", "--sign", "-", signCopy.path])
        let resigned = CodeIdentity.check(signCopy)
        try? FileManager.default.removeItem(at: signCopy)
        let signOK = own == .match && same == .match && changed == .tampered && resigned == .different
        note(signOK ? "OK: aktualizacja — podpis wydawcy sprawdzany (zmieniona i obca paczka odrzucone)"
                    : "FAIL: podpis aktualizacji (własna=\(own), kopia=\(same), zmieniona=\(changed), ad-hoc=\(resigned))", out)
        ok = ok && signOK

        // Sejf haseł: wpis ze starszej wersji (osobny w Pęku kluczy, zapisany tą aplikacją — wpis
        // z narzędzia `security` wywołałby systemowe pytanie) jest czytany i trafia do sejfu.
        let legacyAdd: [String: Any] = [kSecClass as String: kSecClassGenericPassword, kSecAttrService as String: Keychain.service,
                                        kSecAttrAccount as String: "waypoint-smoke-legacy",
                                        kSecValueData as String: Data("stare-haslo".utf8)]
        SecItemDelete(legacyAdd.filter { $0.key != kSecValueData as String } as CFDictionary)
        SecItemAdd(legacyAdd as CFDictionary, nil)
        let legacy = Keychain.password(for: "waypoint-smoke-legacy")
        note(legacy == "stare-haslo" ? "OK: hasło ze starszej wersji przeniesione do sejfu (podpis: \(Keychain.isStableSignature ? "certyfikat" : "ad-hoc"))"
                                     : "FAIL: hasło ze starszej wersji: \(legacy ?? "brak")", out)
        ok = ok && legacy == "stare-haslo"
        Keychain.delete(for: "waypoint-smoke-legacy")
        finish(out, ok: ok)
    }

    private static var keychainServerID: String?
    private static var profileAccount: String?

    private static func finish(_ out: URL, ok: Bool) {
        if let id = keychainServerID { Keychain.delete(for: id) }
        if let a = profileAccount { Keychain.delete(for: a) }
        try? (ok ? "OK" : "FAIL").write(to: out.appendingPathComponent("result.txt"), atomically: true, encoding: .utf8)
        for s in AppModel.shared.sessions { s.close() }
        exit(ok ? 0 : 1)
    }

    static func shellReady(_ s: TerminalSession) -> Bool {
        let t = bufferText(s)
        return t.contains("$ ") || t.contains("% ")
    }

    private static func find<T: NSView>(in view: NSView?, where match: (T) -> Bool) -> T? {
        guard let view else { return nil }
        if let v = view as? T, match(v) { return v }
        for sub in view.subviews { if let v: T = find(in: sub, where: match) { return v } }
        return nil
    }

    private static func tree(_ view: NSView?) -> String {
        guard let view else { return "-" }
        return "\(type(of: view))" + (view.subviews.isEmpty ? "" : "(" + view.subviews.map(tree).joined(separator: ", ") + ")")
    }

    static func bufferText(_ s: TerminalSession) -> String {
        String(decoding: s.view.getTerminal().getBufferAsData(), as: UTF8.self)
    }

    private static func waitFor<T>(_ seconds: Double, _ check: () -> T?) async -> T? {
        let end = Date().addingTimeInterval(seconds)
        while Date() < end {
            if let v = check() { return v }
            try? await Task.sleep(for: .milliseconds(200))
        }
        return check()
    }

    /// Zrzut samego okna przez systemowe `screencapture -l` — obejmuje też zawartość terminala, której
    /// zrzut z wnętrza aplikacji (cacheDisplay) nie łapie, bo SwiftTerm rysuje na warstwach.
    static func snapshot(_ window: NSWindow, _ url: URL) {
        let p = Process()
        p.executableURL = URL(fileURLWithPath: "/usr/sbin/screencapture")
        p.arguments = ["-x", "-o", "-l", String(window.windowNumber), url.path]
        try? p.run()
        p.waitUntilExit()
    }
}
