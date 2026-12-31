import AppKit
import SwiftUI
import WaypointCore

/// Wspólna lista serwerów w folderze użytkownika (iCloud Drive, OneDrive…): docs/specs/sync.md. Scalanie i pliki są w
/// WaypointCore, tu jest harmonogram i nanoszenie zmian na listę. Odpowiednik `SyncService` z Windows.
@MainActor
@Observable
final class SyncModel {
    /// Zdanie do Ustawień i czy to błąd.
    private(set) var status = ""
    private(set) var failed = false
    private(set) var busy = false

    @ObservationIgnored private unowned let model: AppModel
    @ObservationIgnored private var poll: Task<Void, Never>?
    @ObservationIgnored private var soon: Task<Void, Never>?
    @ObservationIgnored private var again = false
    /// Jak wyglądał folder po ostatnim scaleniu; nil = scal przy najbliższej okazji.
    @ObservationIgnored private var seen: String?
    @ObservationIgnored private let queue = DispatchQueue(label: "waypoint.sync", qos: .utility)

    init(model: AppModel) { self.model = model }

    var enabled: Bool { !model.settings.syncFolder.isEmpty }

    private var files: SyncFolder {
        SyncFolder(folder: URL(fileURLWithPath: model.settings.syncFolder, isDirectory: true), dataDirectory: model.dataDirectory)
    }

    func start() {
        guard enabled, poll == nil else { return }
        if let mark = fingerprint { files.forgetStateIfListChanged(mark) }
        poll = Task { [weak self] in
            await self?.run()
            while !Task.isCancelled {
                try? await Task.sleep(for: .seconds(15))
                guard let self, !Task.isCancelled else { return }
                let files = self.files
                if await self.background({ files.fingerprint() }) != self.seen { await self.run() }
            }
        }
    }

    private func stop() {
        poll?.cancel(); poll = nil
        soon?.cancel(); soon = nil
    }

    /// Lista na tym komputerze się zmieniła; kilka zmian pod rząd to jedno scalenie.
    func request() {
        guard enabled else { return }
        rememberList()
        schedule()
    }

    private var fingerprint: String? {
        guard let s = try? model.servers.map(Self.json), let p = try? model.profiles.map(Self.json) else { return nil }
        return ListSync.fingerprint(servers: s, profiles: p)
    }

    private func rememberList() { if let mark = fingerprint { files.remember(mark) } }

    private func schedule() {
        soon?.cancel()
        soon = Task { [weak self] in
            try? await Task.sleep(for: .seconds(1.5))
            if !Task.isCancelled { await self?.run() }
        }
    }

    /// Wybór folderu i pierwsze dołączenie: listy się łączą i nic nie ginie.
    func choose() {
        let panel = NSOpenPanel()
        panel.canChooseDirectories = true
        panel.canChooseFiles = false
        panel.canCreateDirectories = true
        panel.message = L("sync.pick")
        let icloud = FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent("Library/Mobile Documents/com~apple~CloudDocs")
        if FileManager.default.fileExists(atPath: icloud.path) { panel.directoryURL = icloud }
        guard panel.runModal() == .OK, let url = panel.url else { return }
        stop()
        model.settings.syncFolder = url.path
        let existed = files.fileExists
        files.forgetState()
        Task {
            if let added = await run() {
                model.toast = existed ? String(format: L("sync.joined"), added) : L("sync.created")
                start()
            } else {
                model.settings.syncFolder = ""
                model.alert = AppAlert(title: L("sync.title"), message: status)
            }
            model.saveSettings()
        }
    }

    func disable() {
        stop()
        files.forgetState()
        model.settings.syncFolder = ""
        model.saveSettings()
        report("", failed: false)
    }

    /// Zwraca, ile serwerów doszło z innych komputerów; nil = nie udało się (powód w `status`) albo scalanie odłożono.
    @discardableResult func run() async -> Int? {
        guard enabled else { return nil }
        if busy { again = true; return nil }
        // Otwarte okno edycji serwera albo profili zapisze swoją kopię listy; zmiany z zewnątrz czekają, aż się zamknie.
        if model.editing != nil || model.profileManagerOpen { schedule(); return nil }
        busy = true
        defer {
            busy = false
            if again { again = false; schedule() }
        }
        let files = self.files
        let disk = await background { files.read() }
        guard enabled, files.folder == self.files.folder else { return nil }   // w międzyczasie wyłączono albo zmieniono folder
        if model.editing != nil || model.profileManagerOpen { schedule(); return nil }
        if let f = disk.failure, disk.state == nil {
            if case .io = f { seen = nil } else { seen = await background { files.fingerprint() } }
            report(describe(f), failed: true)
            return nil
        }
        do {
            let r = ListSync.merge(servers: try model.servers.map(Self.json), profiles: try model.profiles.map(Self.json),
                                   state: disk.state, remote: disk.remote, now: Int64(Date().timeIntervalSince1970 * 1000))
            if r.localChanged { try model.applySync(r) }
            rememberList()
            let written: Result<String, SyncFolder.Failure> = await background {
                do { try files.write(r.document, after: disk); return .success(files.fingerprint()) }
                catch let f as SyncFolder.Failure { return .failure(f) }
                catch { return .failure(.io(error.localizedDescription)) }
            }
            switch written {
            case .success(let mark):
                seen = mark
                report(String(format: L("sync.ok"), Date().formatted(date: .omitted, time: .shortened)), failed: false)
                return r.added
            case .failure(let f):
                // Zajęty plik: spróbujemy ponownie. Brak folderu albo obcy plik: czekamy, aż coś się tam zmieni.
                if case .io = f { seen = nil } else { seen = await background { files.fingerprint() } }
                report(describe(f), failed: true)
                return nil
            }
        } catch {
            report(String(format: L("sync.err"), error.localizedDescription), failed: true)
            return nil
        }
    }

    private func report(_ text: String, failed: Bool) {
        status = text
        self.failed = failed
    }

    private func describe(_ f: SyncFolder.Failure) -> String {
        switch f {
        case .folderMissing: return L("sync.nofolder")
        case .notOurs: return L("sync.bad")
        case .newer: return L("sync.newer")
        case .io(let text): return String(format: L("sync.err"), text)
        }
    }

    /// Pliki w chmurze potrafią blokować (pobieranie), więc idą na własną kolejkę, a nie na wątki współbieżności Swifta.
    private func background<T: Sendable>(_ work: @escaping @Sendable () -> T) async -> T {
        await withCheckedContinuation { c in queue.async { c.resume(returning: work()) } }
    }

    static func json<T: Encodable>(_ item: T) throws -> JSONObject {
        try JSONDecoder().decode(JSONObject.self, from: JSONEncoder().encode(item))
    }
}

extension AppModel {
    /// Nanosi zmiany z innych komputerów.
    func applySync(_ r: ListSync.Result) throws {
        func decode<T: Decodable>(_ type: T.Type, _ o: JSONObject) throws -> T { try JSONDecoder().decode(type, from: JSONEncoder().encode(o)) }
        let merged = try r.servers.map { try decode(Server.self, $0) }
        let mergedProfiles = try r.profiles.map { try decode(CredentialProfile.self, $0) }

        // Pierwsze dołączenie: ten sam serwer ma już we wspólnej liście inne Id, więc hasło i odnośniki idą za nim.
        for (from, to) in r.serverIds {
            let label = servers.first { $0.id == from }.map(SessionPasswords.label) ?? "Waypoint"
            for suffix in ["", ".sudo"] { movePassword(from + suffix, to + suffix, label: label) }
            settings.recentIds = settings.recentIds.map { $0 == from ? to : $0 }
            settings.autoConnectServerIds = settings.autoConnectServerIds.map { $0 == from ? to : $0 }
            if selection == from { selection = to }
        }
        for (from, to) in r.profileIds {
            movePassword("profile:" + from, "profile:" + to, label: "Waypoint — profil \(profiles.first { $0.id == from }?.displayName ?? "")")
        }
        if !r.serverIds.isEmpty { saveSettings() }

        if !r.removedServers.isEmpty {
            try? ServerStore.encode(servers).write(to: dataDirectory.appendingPathComponent("servers.before-sync.json"), options: .atomic)
            for id in r.removedServers { Keychain.delete(for: id); Keychain.delete(for: id + ".sudo") }
        }
        for id in r.removedProfiles { Keychain.delete(for: "profile:" + id) }

        servers = merged
        profiles = mergedProfiles
        if let s = selection, !merged.contains(where: { $0.id == s }) { selection = nil }
        // Zapis wprost, bez persist(): to nie jest zmiana z tego komputera.
        try ServerStore(directory: dataDirectory).save(servers)
        try CredentialProfileStore(directory: dataDirectory).save(profiles)
        SpotlightIndex.schedule(servers, enabled: settings.spotlightEnabled)
    }

    private func movePassword(_ from: String, _ to: String, label: String) {
        guard let p = Keychain.password(for: from) else { return }
        if Keychain.save(p, for: to, label: label) { Keychain.delete(for: from) }
    }
}

/// Sekcja Ustawień „Wspólna lista serwerów".
struct SyncSettingsSection: View {
    @Environment(AppModel.self) private var model
    @State private var confirmOff = false

    var body: some View {
        Section {
            if model.sync.enabled {
                LabeledContent(L("sync.folder")) {
                    Text((model.settings.syncFolder as NSString).abbreviatingWithTildeInPath)
                        .lineLimit(1).truncationMode(.middle).help(model.settings.syncFolder)
                }
                HStack {
                    if !model.sync.status.isEmpty {
                        Text(model.sync.status).foregroundStyle(model.sync.failed ? AnyShapeStyle(.red) : AnyShapeStyle(.secondary))
                            .fixedSize(horizontal: false, vertical: true)
                    }
                    Spacer()
                    Button(L("sync.now")) { Task { await model.sync.run() } }.disabled(model.sync.busy)
                    Button(L("sync.off")) { confirmOff = true }
                }
            } else {
                LabeledContent(L("sync.title")) { Button(L("sync.on")) { model.sync.choose() } }
            }
        } header: {
            Text(L("sync.title"))
        } footer: {
            Text(L("sync.hint")).foregroundStyle(.secondary)
        }
        .confirmationDialog(L("sync.off.title"), isPresented: $confirmOff) {
            Button(L("sync.off")) { model.sync.disable() }
        } message: { Text(L("sync.off.note")) }
    }
}
