import AppKit
import SwiftUI
import WaypointCore

/// Co sprawdzamy: przy połączeniu przez inny serwer to ten pierwszy na trasie, bo cel jest stąd niewidoczny.
struct CheckTarget: Identifiable {
    let id = UUID()
    let name: String
    let server: Server
    /// Nazwa serwera pośredniego, jeśli to jego sprawdzamy.
    let via: String?
}

extension AppModel {
    func checkConnection(_ s: Server) {
        // Pętla albo usunięty serwer pośredni: powód pokazuje `jumps`.
        guard let jumps = jumps(for: s) else { return }
        checkTarget = CheckTarget(name: s.displayName, server: jumps.last ?? s, via: jumps.last?.displayName)
    }
}

/// Arkusz „Sprawdź połączenie": cztery kroki z wynikiem na żywo i wniosek, co zrobić dalej.
struct CheckView: View {
    @Environment(AppModel.self) private var model
    @Environment(\.dismiss) private var dismiss
    let target: CheckTarget
    @State private var check: ConnectionCheck?
    @State private var attempt = 0
    /// Podpowiedź z Tailscale zamiast ogólnej.
    @State private var betterHint: String?

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            VStack(alignment: .leading, spacing: 4) {
                Text(String(format: L("check.title"), target.name)).font(.headline)
                Text("\(target.server.host):\(String(target.server.port))").foregroundStyle(.secondary).textSelection(.enabled)
                if let via = target.via {
                    Text(String(format: L("check.via"), via)).foregroundStyle(.secondary)
                }
            }
            .padding(.bottom, 14)

            Grid(alignment: .leadingFirstTextBaseline, horizontalSpacing: 10, verticalSpacing: 10) {
                ForEach(ConnectionCheck.Step.allCases, id: \.self) { step in
                    GridRow {
                        icon(check?.state(step) ?? .waiting).frame(width: 18)
                        Text(L("check.step.\(step.rawValue)"))
                        Text(detail(step)).foregroundStyle(.secondary).textSelection(.enabled)
                            .frame(maxWidth: .infinity, alignment: .leading)
                    }
                }
            }

            GroupBox {
                VStack(alignment: .leading, spacing: 3) {
                    Text(verdict.title).fontWeight(.semibold)
                    if !verdict.hint.isEmpty { Text(verdict.hint).foregroundStyle(.secondary) }
                }
                .fixedSize(horizontal: false, vertical: true)
                .frame(maxWidth: .infinity, alignment: .leading)
                .padding(6)
            }
            .padding(.top, 16)

            HStack {
                Button(L("check.copy"), action: copy).disabled(check?.verdict == nil)
                Spacer()
                Button(L("check.again")) { attempt += 1 }.disabled(check?.verdict == nil)
                Button(L("btn.close")) { dismiss() }.keyboardShortcut(.defaultAction)
            }
            .padding(.top, 18)
        }
        .padding(20)
        .frame(width: 480)
        .onExitCommand { dismiss() }
        .task(id: attempt) { await run() }
    }

    /// Kroki blokują wątek (DNS, connect), więc idą na kolejkę GCD, a stany wracają strumieniem.
    private func run() async {
        let s = target.server
        guard let proto = s.proto else { return }
        let start = ConnectionCheck(host: s.host, port: s.port, proto: proto, implicitTls: s.ftpEncryption == 1)
        check = start
        betterHint = nil
        let cancelled = CheckCancel()
        let updates = AsyncStream<ConnectionCheck> { c in
            c.onTermination = { _ in cancelled.set() }
            DispatchQueue.global(qos: .userInitiated).async {
                var work = start
                work.run(onChange: { c.yield($0) }, cancelled: { cancelled.isSet })
                c.finish()
            }
        }
        for await u in updates { check = u }
        if let done = check, let hint = await model.tailscaleHint(done), !Task.isCancelled { betterHint = hint }
    }

    @ViewBuilder private func icon(_ state: ConnectionCheck.State) -> some View {
        switch state {
        case .running: ProgressView().controlSize(.small)
        case .ok: Image(systemName: "checkmark.circle.fill").foregroundStyle(.green).accessibilityLabel(L("check.state.ok"))
        case .note: Image(systemName: "info.circle").foregroundStyle(.secondary).accessibilityLabel(L("check.state.note"))
        case .failed: Image(systemName: "xmark.circle.fill").foregroundStyle(.red).accessibilityLabel(L("check.state.failed"))
        case .waiting, .skipped: Image(systemName: "circle.dashed").foregroundStyle(.tertiary).accessibilityHidden(true)
        }
    }

    private var verdict: (title: String, hint: String) {
        guard let c = check, let v = c.verdict else { return (L("check.running"), "") }
        return (fill("check.\(v.rawValue)", String(c.port), c.proto.badge), betterHint ?? fill("check.\(v.rawValue).hint", String(c.port), c.proto.badge))
    }

    /// Nie String(format:), bo część tekstów używa tylko drugiej wartości.
    private func fill(_ key: String, _ first: String, _ second: String) -> String {
        L(key).replacingOccurrences(of: "%1$@", with: first).replacingOccurrences(of: "%2$@", with: second)
    }

    private func detail(_ step: ConnectionCheck.Step) -> String {
        guard let c = check else { return "" }
        let state = c.state(step)
        if state == .waiting || state == .running { return "" }
        if state == .skipped { return L("check.skipped") }
        switch step {
        case .name:
            if state == .failed { return L("check.name.none") }
            return c.hostIsIp ? L("check.name.ip") : c.addresses.prefix(3).joined(separator: ", ") + " · \(c.nameMs) ms"
        case .ping:
            return c.pingMs.map { "\($0) ms" } ?? L("check.ping.none")
        case .port:
            return fill("check.port.\(c.portState.rawValue)", String(c.port), String(max(1, c.portMs)))
        case .service:
            return (c.service == .expected || c.service == .different) && !c.banner.isEmpty ? c.banner : L("check.service.\(c.service.rawValue)")
        }
    }

    private func copy() {
        var lines = [String(format: L("check.title"), target.name), "\(target.server.host):\(target.server.port)", ""]
        lines += ConnectionCheck.Step.allCases.map { L("check.step.\($0.rawValue)") + ": " + detail($0) }
        lines += ["", verdict.title, verdict.hint]
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(lines.joined(separator: "\n"), forType: .string)
    }
}

/// Znacznik „okno zamknięte", czytany z kolejki sprawdzania.
private final class CheckCancel: @unchecked Sendable {
    private let lock = NSLock()
    private var value = false
    var isSet: Bool { lock.withLock { value } }
    func set() { lock.withLock { value = true } }
}
