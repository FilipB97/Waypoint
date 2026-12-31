import AppKit
import SwiftUI
import WaypointCore

/// Komputery z sieci Tailscale użytkownika, pytane z zainstalowanego tu programu. Odpowiednik `TailscaleService` z Windows.
@MainActor
@Observable
final class TailscaleModel {
    /// nil = nie zainstalowano albo jeszcze nie pytaliśmy.
    private(set) var status: TailscaleStatus?
    @ObservationIgnored private var asked = Date.distantPast
    @ObservationIgnored private var running: Task<TailscaleStatus?, Never>?

    static var installed: Bool { TailscaleStatus.toolPaths.contains { FileManager.default.isExecutableFile(atPath: $0) } }

    /// Odświeża stan, jeśli jest starszy niż kilkanaście sekund. Równoczesne pytania dzielą jedną odpowiedź.
    @discardableResult func refresh(force: Bool = false) async -> TailscaleStatus? {
        if let running { return await running.value }
        if !force && Date().timeIntervalSince(asked) < 20 { return status }
        let task = Task<TailscaleStatus?, Never> {
            await withCheckedContinuation { c in DispatchQueue.global(qos: .userInitiated).async { c.resume(returning: TailscaleStatus.current()) } }
        }
        running = task
        let new = await task.value
        running = nil
        asked = Date()
        if new != status { status = new }
        return new
    }

    func openApp() {
        NSWorkspace.shared.open(URL(fileURLWithPath: "/Applications/Tailscale.app"))
    }
}

/// Sekcja Pulpitu: komputery z listy serwerów łączymy, pozostałe można dodać.
struct TailscaleSection: View {
    @Environment(AppModel.self) private var model
    @State private var all = false

    var body: some View {
        Group {
            if let s = model.tailscale.status {
                if s.running, !s.devices.isEmpty { devices(s.devices) }
                else if !s.running, waiting > 0 { turnedOff(s) }
            }
        }
        .task {
            while !Task.isCancelled {
                await model.tailscale.refresh()
                try? await Task.sleep(for: .seconds(30))
            }
        }
    }

    /// Wyłączony Tailscale jest wart miejsca tylko wtedy, gdy ktoś z listy go potrzebuje.
    private var waiting: Int {
        model.servers.filter { TailscaleStatus.isTailscaleHost(URL(string: $0.host).flatMap { $0.scheme == nil ? nil : $0.host } ?? $0.host) }.count
    }

    private func devices(_ list: [TailscaleDevice]) -> some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack {
                Text(L("ts.title")).font(.headline)
                Spacer()
                if list.count > 6 { Button(L(all ? "ts.less" : "ts.all")) { all.toggle() }.buttonStyle(.link) }
            }
            LazyVGrid(columns: [GridItem(.adaptive(minimum: 200), spacing: 10)], spacing: 10) {
                ForEach(all ? list : Array(list.prefix(6))) { d in
                    HStack(spacing: 10) {
                        Image(systemName: d.os.lowercased() == "macos" ? "desktopcomputer" : d.os.lowercased() == "windows" ? "pc" : "server.rack")
                            .font(.title3).foregroundStyle(d.online ? AnyShapeStyle(.green) : AnyShapeStyle(.secondary)).frame(width: 30)
                        VStack(alignment: .leading, spacing: 1) {
                            Text(d.name).lineLimit(1)
                            Text(state(d)).font(.caption).foregroundStyle(.secondary).lineLimit(1)
                        }
                        Spacer(minLength: 0)
                        if let s = model.servers.first(where: { d.matches($0.host) }) {
                            Button(L("act.connect")) { model.connect(s) }.controlSize(.small)
                        } else {
                            Button(L("ts.add")) { model.add(device: d) }.controlSize(.small)
                        }
                    }
                    .padding(10)
                    .background(.quaternary.opacity(0.5), in: RoundedRectangle(cornerRadius: 8))
                    .help(d.host + "\n" + d.ip)
                }
            }
        }
    }

    private func turnedOff(_ s: TailscaleStatus) -> some View {
        HStack {
            Image(systemName: "network.slash").foregroundStyle(.secondary)
            VStack(alignment: .leading, spacing: 1) {
                Text(L(s.needsLogin ? "ts.login" : "ts.off"))
                Text(String(format: L("ts.waiting"), waiting)).font(.caption).foregroundStyle(.secondary)
            }
            Spacer()
            Button(L("ts.open")) { model.tailscale.openApp() }
        }
        .padding(10)
        .background(.quaternary.opacity(0.5), in: RoundedRectangle(cornerRadius: 8))
    }

    private func state(_ d: TailscaleDevice) -> String {
        if d.online { return L("ts.online") }
        guard let seen = d.lastSeen else { return L("ts.offline") }
        return String(format: L("ts.seen"), seen.formatted(date: .abbreviated, time: .omitted))
    }
}

extension AppModel {
    /// Nowy serwer z danymi urządzenia, otwarty w edytorze do sprawdzenia przed zapisem.
    func add(device d: TailscaleDevice) {
        editing = Server(name: d.name, host: d.host, proto: d.suggestedProtocol, group: "Tailscale")
        editingIsNew = true
    }

    /// Podpowiedź do „Sprawdź połączenie", gdy adres należy do Tailscale; nil = zostaje zwykła.
    func tailscaleHint(_ c: ConnectionCheck) async -> String? {
        guard let v = c.verdict, [.nameUnknown, .hostSilent, .unreachable, .portFiltered].contains(v) else { return nil }
        let status = await tailscale.refresh(force: true)
        let advice = TailscaleStatus.advise(c.host, status)
        if advice == .none { return nil }
        let seen = status?.find(c.host)?.lastSeen?.formatted(date: .abbreviated, time: .shortened) ?? "?"
        return L("ts.advice.\(advice.rawValue)").replacingOccurrences(of: "%1$@", with: String(c.port)).replacingOccurrences(of: "%2$@", with: seen)
    }
}
