import SwiftUI
import WaypointCore

/// Szczegóły zaznaczonego serwera. Akcje są na pasku okna, reszta w menu „Więcej" (to samo co na liście).
struct ServerDetail: View {
    @Environment(AppModel.self) private var model
    let server: Server
    @State private var hasPassword = false
    @State private var visits: [ConnectionLog.Visit] = []

    var body: some View {
        Form {
            connectionSection
            if server.usesCredentials || !server.username.isEmpty { loginSection }
            if !visits.isEmpty {
                Section(L("detail.recent")) {
                    ForEach(visits, id: \.start) { VisitRow(visit: $0, ongoing: $0 == visits.first && open > 0) }
                }
            }
            if !server.notes.isEmpty {
                Section(L("f.notes")) { Text(server.notes).textSelection(.enabled) }
            }
        }
        .formStyle(.grouped)
        .navigationTitle(server.displayName)
        .navigationSubtitle(address)
        .toolbar { toolbar }
        .task(id: account) { hasPassword = Keychain.hasPassword(for: account) }
        .onChange(of: server, initial: true) { loadVisits() }
        .onChange(of: open) { loadVisits() }
    }

    @ToolbarContentBuilder
    private var toolbar: some ToolbarContent {
        ToolbarItemGroup(placement: .primaryAction) {
            if server.proto == .ssh {
                Button { model.openFiles(server) } label: { Label(L("act.files"), systemImage: "folder") }
                    .help(L("act.files"))
            }
            Button { model.beginEdit(server) } label: { Label(L("act.edit"), systemImage: "pencil") }
                .help(L("act.edit"))
            Menu { ServerMenu(server: server) } label: { Label(L("act.more"), systemImage: "ellipsis") }
                .menuIndicator(.hidden)
                .help(L("act.more"))
        }
        ToolbarItem(placement: .primaryAction) {
            Button { model.connect(server) } label: { Label(L("act.connect"), systemImage: "play.fill") }
                .labelStyle(.titleAndIcon)
                .buttonStyle(.borderedProminent)
                .keyboardShortcut(.defaultAction)
                .disabled(!supported)
        }
    }

    private var header: some View {
        HStack(spacing: 14) {
            Image(systemName: server.symbol)
                .font(.system(size: 26))
                .foregroundStyle(.white)
                .frame(width: 56, height: 56)
                .background(server.tint.gradient, in: RoundedRectangle(cornerRadius: 13))
                .accessibilityHidden(true)
            VStack(alignment: .leading, spacing: 2) {
                Text(server.displayName).font(.title2.bold()).foregroundStyle(.primary)
                Text(status).font(.body).foregroundStyle(.secondary)
            }
        }
    }

    private var connectionSection: some View {
        Section {
            if !supported {
                Label(L("detail.unsupported"), systemImage: "info.circle").foregroundStyle(.secondary)
            }
            row(L("f.host"), server.host)
            if server.proto != .http && server.proto != .glass && server.proto != .rest {
                row(server.proto == .serial ? L("f.baud") : L("f.port"), String(server.port))
            }
            if !server.group.isEmpty { row(L("f.group"), server.group) }
            if !server.tags.isEmpty { row(L("f.tags"), server.tags.joined(separator: ", ")) }
            if !server.tunnels.isEmpty { row(L("f.tunnels"), server.tunnels.joined(separator: "\n")) }
            if supported {
                Toggle(L("set.autoconnect.toggle"), isOn: Binding(get: { model.isAutoConnect(server) },
                                                                 set: { model.setAutoConnect(server, $0) }))
            }
        } header: {
            VStack(alignment: .leading, spacing: 20) {
                header
                Text(L("detail.sec.connection"))
            }
        }
    }

    private var loginSection: some View {
        Section(L("edit.sec.login")) {
            if let p = model.profile(for: server) {
                row(L("f.profile"), "\(p.displayName) — \(p.login)")
            } else {
                if !server.username.isEmpty { row(L("f.user"), server.username) }
                if !server.domain.isEmpty { row(L("f.domain"), server.domain) }
            }
            if !server.privateKeyPath.isEmpty { row(L("f.key"), server.privateKeyPath) }
            if let ref = PasswordRef(model.resolved(server).passwordRef) {
                row(L("detail.password"), String(format: L("detail.password.manager"), ref.kind.displayName))
            } else if hasPassword {
                LabeledContent(L("detail.password")) {
                    Text(L(model.profile(for: server) == nil ? "detail.password.saved" : "detail.password.profile"))
                    Button(L("detail.password.forget")) {
                        Keychain.delete(for: account)
                        hasPassword = false
                    }
                }
            } else if server.usesCredentials && server.privateKeyPath.isEmpty {
                // Np. po imporcie z Windows — hasła nie przechodzą; jedno kliknięcie do edytora.
                LabeledContent(L("detail.password")) {
                    Text(L("f.password.none"))
                    Button(L("detail.password.set")) { model.beginEdit(server) }
                }
            }
        }
    }

    private func row(_ label: String, _ value: String) -> some View {
        LabeledContent(label) { Text(value).textSelection(.enabled) }
    }

    private var open: Int { model.openConnections(server) }

    private func loadVisits() {
        visits = ConnectionLog.recent(ConnectionLog.readLines(dir: model.dataDirectory), server: server, limit: 5, stillOpen: open)
    }

    private var supported: Bool { server.proto?.supportedOnMac == true }

    /// Konto hasła w Pęku kluczy: profilu albo serwera.
    private var account: String { model.resolved(server).keychainAccount }

    private var address: String { model.resolved(server).loginAddress }

    /// „SSH · Osiągalny · 12 ms"
    private var status: String {
        let name = server.proto?.badge ?? server.protocolName
        switch model.reach[server.id] {
        case .online(let ms)?: return name + " · " + String(format: L("reach.online"), ms)
        case .offline?: return name + " · " + L("reach.offline")
        case nil: return name
        }
    }
}

/// „Dzisiaj, 09:14 — 47 min"
private struct VisitRow: View {
    let visit: ConnectionLog.Visit
    let ongoing: Bool

    private static let date: DateFormatter = {
        let f = DateFormatter()
        f.dateStyle = .medium
        f.timeStyle = .short
        f.doesRelativeDateFormatting = true
        return f
    }()

    var body: some View {
        LabeledContent(Self.date.string(from: visit.start)) { Text(detail) }
    }

    private var detail: String {
        if visit.failed { return L("detail.recent.failed") }
        guard let end = visit.end else { return ongoing ? L("detail.recent.now") : "–" }
        let seconds = end.timeIntervalSince(visit.start)
        guard seconds >= 60 else { return L("detail.recent.short") }
        return Duration.seconds(seconds).formatted(.units(allowed: [.hours, .minutes], width: .abbreviated))
    }
}
