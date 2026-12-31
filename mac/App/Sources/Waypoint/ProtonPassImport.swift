import AppKit
import SwiftUI
import UniformTypeIdentifiers
import WaypointCore

/// Dopasowania z pliku eksportu Proton Pass, czekające na zatwierdzenie w arkuszu.
struct ProtonPassImport: Identifiable {
    let id = UUID()
    var file: URL
    var matches: [ProtonPassExport.Match]
    /// Konta, które mają już inne zapisane hasło.
    var replaces: Set<String>
    /// Serwery i profile z tym samym hasłem już w Pęku kluczy.
    var same: Int
    /// Serwery i profile bez pasującego wpisu.
    var rest: Int
}

/// Hasła z pliku eksportu Proton Pass do Pęku kluczy. Odpowiednik `ImportProtonPass` z Windows.
extension AppModel {
    func importProtonPass() {
        let panel = NSOpenPanel()
        panel.title = L("proton.title")
        panel.message = L("proton.hint")
        panel.allowedContentTypes = [.zip, .json, .commaSeparatedText, .data]
        guard panel.runModal() == .OK, let url = panel.url else { return }
        importProtonPass(from: url)
    }

    /// Wspólne dla okna wyboru i testu dymnego.
    func importProtonPass(from url: URL) {
        let title = L("proton.title")
        let logins: [ProtonPassExport.Login]
        do { logins = try ProtonPassExport.read(path: url.path) }
        catch { alert = AppAlert(title: title, message: L(error as? ProtonPassExport.Failure == .encrypted ? "proton.encrypted" : "proton.unrecognized")); return }
        let targets = ProtonPassExport.targets(servers: servers, profiles: profiles)
        var matches = ProtonPassExport.matches(targets, logins)
        let found = matches.count
        matches.removeAll { m in Keychain.password(for: m.id).map { p in !p.isEmpty && m.logins.contains { $0.password == p } } ?? false }
        let same = found - matches.count
        if matches.isEmpty {
            alert = AppAlert(title: title, message: same > 0 ? L("proton.uptodate") : String(format: L("proton.nomatch"), logins.count))
            return
        }
        protonImport = ProtonPassImport(file: url, matches: matches, replaces: Set(matches.map(\.id).filter { Keychain.hasPassword(for: $0) }), same: same, rest: targets.count - found)
    }

    /// Zapisuje wybrane hasła i pyta o usunięcie pliku z jawnymi hasłami.
    func saveProtonPass(_ chosen: [(target: ProtonPassExport.Target, login: ProtonPassExport.Login)], file: URL) {
        var saved = 0, changed = false
        for (target, login) in chosen {
            if let p = profiles.first(where: { $0.keychainAccount == target.id }) {
                if Keychain.save(login.password, for: p.keychainAccount, label: "Waypoint — profil \(p.displayName)") { saved += 1 }
                continue
            }
            guard let i = servers.firstIndex(where: { $0.id == target.id }) else { continue }
            var s = servers[i]
            if profile(for: s) == nil { s.credentialProfileId = "" }   // profil zniknął; hasło ma należeć do serwera
            if s.username.isEmpty {
                let (user, domain) = Credentials.splitLogin(login.name)
                s.username = user
                if s.proto == .rdp && s.domain.isEmpty { s.domain = domain }
            }
            if Keychain.save(login.password, for: s.keychainAccount, label: SessionPasswords.label(s)) { saved += 1; SessionPasswords.clear(s) }
            if s != servers[i] { servers[i] = s; changed = true }
        }
        if changed { persist() }
        var message = String(format: L("proton.saved"), saved)
        if saved < chosen.count { message += "\n" + L("prompt.savefail") }
        protonResult = AppAlert(title: L("proton.title"), message: message + "\n\n" + L("proton.delete"), actionTitle: L("proton.delete.yes")) { [weak self] in
            do { try FileManager.default.removeItem(at: file) }
            catch {
                let text = error.localizedDescription
                // Po powrocie z tego przycisku SwiftUI dopiero zamyka bieżący komunikat.
                DispatchQueue.main.asyncAfter(deadline: .now() + 0.5) { self?.alert = AppAlert(title: L("proton.title"), message: text) }
            }
        }
        protonImport = nil
    }
}

/// Podgląd importu: który wpis da hasło któremu serwerowi. Niepewne dopasowania wybiera użytkownik.
struct ProtonPassImportView: View {
    @Environment(AppModel.self) private var model
    @Environment(\.dismiss) private var dismiss
    let data: ProtonPassImport
    @State private var choice: [String: Int]

    init(data: ProtonPassImport) {
        self.data = data
        _choice = State(initialValue: Dictionary(uniqueKeysWithValues: data.matches.compactMap { m in m.selected.map { (m.id, $0) } }))
    }

    var body: some View {
        VStack(spacing: 0) {
            Form {
                Section {
                    ForEach(data.matches) { m in
                        Picker(selection: Binding(get: { choice[m.id] }, set: { choice[m.id] = $0 })) {
                            Text(L("proton.skip")).tag(Int?.none)
                            ForEach(Array(m.logins.enumerated()), id: \.offset) { i, l in
                                Text(l.name.isEmpty ? l.title : "\(l.title) (\(l.name))").tag(Optional(i))
                            }
                        } label: {
                            Text(m.target.name.isEmpty ? m.target.host : m.target.name)
                            Text(detail(m.target)).font(.callout).foregroundStyle(.secondary)
                            if data.replaces.contains(m.id) { Text(L("proton.replaces")).font(.callout).foregroundStyle(.orange) }
                        }
                    }
                } header: {
                    Text(L("proton.msg")).font(.callout).foregroundStyle(.secondary)
                } footer: {
                    if !rest.isEmpty { Text(rest).foregroundStyle(.secondary) }
                }
            }
            .formStyle(.grouped)
            Divider()
            HStack {
                Spacer()
                Button(L("btn.cancel"), role: .cancel) { dismiss() }.keyboardShortcut(.cancelAction)
                Button(String(format: L("proton.save"), choice.count)) { model.saveProtonPass(chosen, file: data.file) }
                    .keyboardShortcut(.defaultAction)
                    .disabled(choice.isEmpty)
            }
            .padding(16)
        }
        .frame(width: 620, height: min(560, 220 + CGFloat(data.matches.count) * 58))
    }

    private var chosen: [(target: ProtonPassExport.Target, login: ProtonPassExport.Login)] {
        data.matches.compactMap { m in choice[m.id].map { (m.target, m.logins[$0]) } }
    }

    private func detail(_ t: ProtonPassExport.Target) -> String {
        let user = t.domain.isEmpty || t.user.isEmpty ? t.user : t.domain + "\\" + t.user
        return [t.host.isEmpty ? L("proton.profile") : t.host, user].filter { !$0.isEmpty }.joined(separator: ", ")
    }

    private var rest: String {
        [data.same > 0 ? String(format: L("proton.same"), data.same) : "", data.rest > 0 ? String(format: L("proton.rest"), data.rest) : ""].filter { !$0.isEmpty }.joined(separator: " ")
    }
}
