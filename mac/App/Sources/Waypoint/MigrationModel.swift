import AppKit
import UniformTypeIdentifiers
import WaypointCore

/// Przenosiny: import z innych menedżerów połączeń i eksport profilu (dla Windows albo innego Maca).
extension AppModel {
    func importExternal(_ source: ExternalImport.Source) {
        let panel = NSOpenPanel()
        panel.title = L("migr.title." + source.rawValue)
        panel.message = L("migr.hint." + source.rawValue)
        panel.allowedContentTypes = source == .rdcMan ? [UTType(filenameExtension: "rdg") ?? .xml, .xml] : [.xml, .data]
        if source == .fileZilla {   // FileZilla na Macu trzyma listę w ~/.config/filezilla
            let dir = URL(fileURLWithPath: NSHomeDirectory()).appendingPathComponent(".config/filezilla")
            if FileManager.default.fileExists(atPath: dir.path) { panel.directoryURL = dir }
        }
        guard panel.runModal() == .OK, let url = panel.url else { return }
        importExternal(source, from: url)
    }

    /// Import z pliku (wspólne dla okna wyboru i testu dymnego). Duplikaty host:port:login są pomijane.
    @discardableResult
    func importExternal(_ source: ExternalImport.Source, from url: URL) -> (added: Int, skipped: Int, passwords: Int)? {
        let title = L("migr.title." + source.rawValue)
        let result: ExternalImport.Result
        do { result = try ExternalImport.parse(Data(contentsOf: url), as: source) }
        catch ExternalImport.Failure.empty { alert = AppAlert(title: title, message: L("import.err.empty")); return nil }
        catch { alert = AppAlert(title: title, message: L("migr.err.format")); return nil }
        let m = ExternalImport.merge(servers, result)
        servers = m.servers
        persist()
        var saved = 0
        for (id, pw) in m.passwords {
            let name = servers.first { $0.id == id }?.displayName ?? id
            if Keychain.save(pw, for: id, label: "Waypoint — \(name)") { saved += 1 }
        }
        var msg = String(format: L("migr.done"), m.added)
        if m.skipped > 0 { msg += "\n" + String(format: L("migr.dup"), m.skipped) }
        if result.unsupported > 0 { msg += "\n" + String(format: L("migr.unsupported"), result.unsupported) }
        if saved > 0 { msg += "\n" + String(format: L("migr.passwords"), saved) }
        alert = AppAlert(title: title, message: msg)
        return (m.added, m.skipped, saved)
    }

    /// `~/.ssh/config`. Plik jest zwykle w stałym miejscu, więc pytamy o niego dopiero, gdy go tam nie ma.
    func importSshConfig() {
        let files = SshConfig.Files.disk()
        var path = files.home + "/.ssh/config"
        if !files.exists(path) {
            let panel = NSOpenPanel()
            panel.title = L("sshcfg.title")
            panel.showsHiddenFiles = true
            guard panel.runModal() == .OK, let url = panel.url else { return }
            path = url.path
        }
        // Domyślne klucze (~/.ssh/id_…) i agenta sprawdza sam ssh, więc nie wpisujemy ich do serwera.
        let r = SshConfig.load(files, path: path, existing: servers, defaultKeys: false)
        let new = r?.servers ?? []
        if !new.isEmpty {
            servers += new.map(ServerValidation.normalized)
            persist()
        }
        var lines = [new.isEmpty ? L("sshcfg.none") : String(format: L("migr.done"), new.count)]
        if let r {
            if r.alreadyOnList > 0 { lines.append(String(format: L("sshcfg.already"), r.alreadyOnList)) }
            if r.git > 0 { lines.append(String(format: L("sshcfg.git"), r.git)) }
            if !r.proxyCommands.isEmpty { lines.append(String(format: L("sshcfg.proxy"), r.proxyCommands.joined(separator: ", "))) }
        }
        alert = AppAlert(title: L("sshcfg.title"), message: lines.joined(separator: "\n"))
    }

    func exportProfile() {
        let panel = NSSavePanel()
        panel.title = L("export.title")
        panel.message = L("export.msg")
        panel.nameFieldStringValue = ProfileExport.fileName()
        panel.allowedContentTypes = [.json]
        guard panel.runModal() == .OK, let url = panel.url else { return }
        exportProfile(to: url)
    }

    @discardableResult
    func exportProfile(to url: URL) -> Bool {
        do {
            try ProfileExport.serialize(servers: servers, profiles: profiles).write(to: url, options: .atomic)
            toast = String(format: L("export.done"), servers.count)
            return true
        } catch {
            alert = AppAlert(title: L("export.title"), message: error.localizedDescription)
            return false
        }
    }
}

/// Hasła z „Eksportuj hasła…" w wersji Windows (plik szyfrowany hasłem) → Pęk kluczy.
extension AppModel {
    func importPasswords() {
        let panel = NSOpenPanel()
        panel.title = L("pwimp.title")
        panel.message = L("pwimp.msg")
        panel.allowedContentTypes = [.json]
        guard panel.runModal() == .OK, let url = panel.url else { return }

        let ask = NSAlert()
        ask.messageText = L("pwimp.title")
        ask.informativeText = L("pwimp.pass")
        let field = NSSecureTextField(frame: NSRect(x: 0, y: 0, width: 260, height: 24))
        ask.accessoryView = field
        ask.addButton(withTitle: L("pwimp.ok"))
        ask.addButton(withTitle: L("btn.cancel"))
        ask.window.initialFirstResponder = field
        guard ask.runModal() == .alertFirstButtonReturn else { return }
        importPasswords(from: url, password: field.stringValue)
    }

    @discardableResult
    func importPasswords(from url: URL, password: String) -> (saved: Int, skipped: Int)? {
        let title = L("pwimp.title")
        let passwords: [String: String]
        do { passwords = try PasswordExport.decrypt(Data(contentsOf: url), password: password) }
        catch PasswordExport.Failure.wrongPassword { alert = AppAlert(title: title, message: L("pwimp.err.password")); return nil }
        catch { alert = AppAlert(title: title, message: L("pwimp.err.format")); return nil }

        let picked = PasswordExport.select(passwords, servers: servers, profiles: profiles)
        var saved = 0
        for (account, pw) in picked.accepted where Keychain.save(pw, for: account, label: "Waypoint") { saved += 1 }
        var msg = String(format: L("pwimp.done"), saved)
        if picked.skipped > 0 { msg += "\n" + String(format: L("pwimp.skipped"), picked.skipped) }
        alert = AppAlert(title: title, message: msg)
        return (saved, picked.skipped)
    }
}

/// Wake-on-LAN i sprawdzanie aktualizacji.
extension AppModel {
    func wake(_ s: Server) {
        guard let mac = WakeOnLan.parseMac(s.macAddress) else {
            alert = AppAlert(title: L("wol.title"), message: String(format: L("wol.badmac"), s.macAddress))
            return
        }
        if let err = WakeOnLan.send(mac) { alert = AppAlert(title: L("wol.title"), message: err) }
        else { toast = String(format: L("wol.sent"), s.displayName) }
    }

    static var currentVersion: String {
        Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "0.0.0"
    }

    /// Przy starcie (gdy włączone) cicho; z menu — zawsze z odpowiedzią.
    func checkForUpdates(manual: Bool) {
        if !manual && (!settings.checkUpdates || ProcessInfo.processInfo.environment["WAYPOINT_SMOKE_DIR"] != nil) { return }
        var req = URLRequest(url: UpdateCheck.latestURL, timeoutInterval: 8)
        req.setValue("Waypoint-mac", forHTTPHeaderField: "User-Agent")
        Task {
            let data = try? await URLSession.shared.data(for: req).0
            let release = data.flatMap(UpdateCheck.parseRelease)
            if let r = UpdateCheck.update(from: release, current: Self.currentVersion) {
                // Podmiana w miejscu, gdy się da; inaczej (np. aplikacja poza zapisywalnym folderem) — strona wydania.
                let inPlace = Updater.blocker() == nil
                var msg = String(format: L("upd.available"), r.versionText, Self.currentVersion)
                if let b = Updater.blocker() { msg += "\n\n" + (b.errorDescription ?? "") }
                alert = AppAlert(title: L("upd.title"), message: msg,
                                 actionTitle: L(inPlace ? "upd.install" : "upd.download"),
                                 action: { [weak self] in
                                     if inPlace { self?.installUpdate(r) } else { NSWorkspace.shared.open(r.pageURL ?? r.macZipURL!) }
                                 })
            } else if manual {
                alert = AppAlert(title: L("upd.title"),
                                 message: data == nil ? L("upd.failed") : String(format: L("upd.current"), Self.currentVersion))
            }
        }
    }
}

extension AppModel {
    func installUpdate(_ r: UpdateCheck.Release) {
        Task {
            do {
                try await Updater.install(r) { [weak self] text in self?.toast = text }
            } catch {
                alert = AppAlert(title: L("upd.title"), message: String(format: L("upd.err"), error.localizedDescription),
                                 actionTitle: L("upd.download"),
                                 action: { NSWorkspace.shared.open(r.pageURL ?? r.macZipURL!) })
            }
        }
    }
}

/// Import kolekcji Postmana: nowy wpis REST z kolekcją, sekrety do Pęku kluczy (jak w Windows).
extension AppModel {
    func importPostman() {
        let panel = NSOpenPanel()
        panel.title = L("rest.import.title")
        panel.message = L("rest.import.msg")
        panel.allowedContentTypes = [.json]
        guard panel.runModal() == .OK, let url = panel.url else { return }
        importPostman(from: url)
    }

    @discardableResult
    func importPostman(from url: URL) -> Server? {
        guard let data = try? Data(contentsOf: url) else { return nil }
        if PostmanImport.looksLikeEnvironment(data), let (env, blanked) = try? PostmanImport.parseEnvironment(data) {
            let st = EnvironmentStore(directory: dataDirectory)
            try? st.save(st.load() + [env])
            var msg = String(format: L("rest.import.env"), env.name)
            if !blanked.isEmpty { msg += "\n" + String(format: L("rest.env.secrets"), blanked.joined(separator: ", ")) }
            alert = AppAlert(title: L("rest.import.title"), message: msg)
            return nil
        }
        guard let r = try? PostmanImport.parse(data) else {
            alert = AppAlert(title: L("rest.import.title"), message: L("rest.import.bad"))
            return nil
        }
        var coll = r.collection
        let base = coll.environments.first?.dictionary["base_url"] ?? coll.environments.first?.dictionary["baseUrl"] ?? ""
        let s = Server(name: r.name, host: base.isEmpty ? r.name : base, proto: .rest, group: "REST")
        coll.baseUrl = base
        // Środowisko z kolekcji trafia do wspólnej listy (jak w Windows po migracji środowisk).
        if !coll.environments.isEmpty {
            let st = EnvironmentStore(directory: dataDirectory)
            try? st.save(st.load() + coll.environments)
            st.activeId = coll.activeEnvironmentId
        }
        do { try RestStore(directory: dataDirectory).put(coll, for: s.id) }
        catch { alert = AppAlert(title: L("rest.import.title"), message: error.localizedDescription); return nil }
        for (account, secret) in r.secrets { Keychain.save(secret, for: account, label: "Waypoint — REST \(r.name)") }
        if let cs = r.collectionSecret { Keychain.save(cs, for: "restcoll:" + s.id, label: "Waypoint — REST \(r.name)") }
        servers.append(ServerValidation.normalized(s))
        persist()
        selection = s.id
        toast = String(format: L("rest.import.done"), r.requestCount)
        return s
    }
}
