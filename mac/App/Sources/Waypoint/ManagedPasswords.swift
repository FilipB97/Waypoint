import AppKit
import SwiftUI
import UniformTypeIdentifiers
import WaypointCore

/// Hasła z 1Password, Bitwardena, KeePassXC i Proton Pass: odczyt w tle, pytanie o hasło główne i opisy błędów.
/// Odpowiednik `PasswordManagerService` z Windows.
@MainActor
enum ManagedPasswords {
    nonisolated private static let managers = PasswordManagers()
    /// Jedna kolejka: kilka kart naraz to nadal jedno pytanie o odblokowanie.
    nonisolated private static let queue = DispatchQueue(label: "waypoint.password-managers", qos: .userInitiated)

    /// Odpowiedź przechodząca z wątku głównego na kolejkę odczytu (kolejność zapewnia semafor).
    private final class Reply: @unchecked Sendable { var value: String? }

    /// Pytanie o hasło główne: (poprzednie było złe, odpowiedź). Odpowiedź musi przyjść zawsze, nil = rezygnacja; do tego czasu
    /// czekają też pozostałe karty.
    typealias Ask = @MainActor (Bool, @escaping (String?) -> Void) -> Void

    static func read(_ ref: PasswordRef, ask: @escaping Ask) async -> Result<String, PasswordManagers.Failure> {
        let database = AppModel.shared.settings.keePassDatabase
        return await withCheckedContinuation { c in
            queue.async {
                do {
                    c.resume(returning: .success(try managers.read(ref, database: database) { _, wrong in
                        let done = DispatchSemaphore(value: 0)
                        let reply = Reply()
                        DispatchQueue.main.async { MainActor.assumeIsolated { ask(wrong) { reply.value = $0; done.signal() } } }
                        done.wait()
                        return reply.value
                    }))
                }
                catch let f as PasswordManagers.Failure { c.resume(returning: .failure(f)) }
                catch { c.resume(returning: .failure(.init(problem: .failed, kind: ref.kind, detail: error.localizedDescription))) }
            }
        }
    }

    /// Pytanie w karcie sesji, tak jak pytania ssh. Zamknięcie karty odpowiada nil.
    static func prompt(_ kind: PasswordManagerKind, wrong: Bool, answer: @escaping (String?) -> Void) -> PendingPrompt {
        PendingPrompt(kind: .passphrase, text: L("pm.master.info"), isRetry: wrong, title: String(format: L("pm.master"), kind.displayName)) { value, _ in answer(value) }
    }

    static func waiting(_ ref: PasswordRef) -> String { String(format: L("pm.waiting"), ref.kind.displayName) }

    static func describe(_ f: PasswordManagers.Failure) -> String {
        let name = f.kind.displayName
        switch f.problem {
        case .notInstalled: return String(format: L("pm.err.notInstalled"), f.kind.tool, name)
        case .failed: return String(format: L("pm.err.failed"), name, f.detail)
        case .locked: return String(format: L("pm.err.locked"), name, f.kind.tool)
        default: return String(format: L("pm.err." + f.problem.rawValue), name)
        }
    }

    /// Pytanie w arkuszu nad otwartą edycją serwera albo profilu („Sprawdź"). Przy łączeniu się nie nadaje: arkusz przyczepiony do
    /// okienka, które właśnie się zamyka (np. palety poleceń), znika razem z nim i odpowiedź nigdy nie przychodzi.
    static func askInSheet(_ kind: PasswordManagerKind) -> Ask {
        { wrong, answer in
            let field = NSSecureTextField(frame: NSRect(x: 0, y: 0, width: 260, height: 24))
            let a = NSAlert()
            a.messageText = String(format: L(wrong ? "pm.master.wrong" : "pm.master"), kind.displayName)
            a.informativeText = L("pm.master.info")
            a.accessoryView = field
            a.addButton(withTitle: L("pm.unlock"))
            a.addButton(withTitle: L("btn.cancel"))
            a.window.initialFirstResponder = field
            guard var window = AppModel.mainWindow else { answer(nil); return }
            while let sheet = window.attachedSheet { window = sheet }
            a.beginSheetModal(for: window) { answer($0 == .alertFirstButtonReturn ? field.stringValue : nil) }
        }
    }
}

/// Wybór, skąd brać hasło: z Waypointa albo z wpisu w menedżerze haseł. Wiersze formularza w edycji serwera i profilu.
struct PasswordSourceFields: View {
    @Environment(AppModel.self) private var model
    /// Zapis `PasswordRef`; pusty = hasło trzyma Waypoint. Niedokończony wpis jest niepoprawny i blokuje „Zapisz".
    @Binding var reference: String
    @State private var kind: PasswordManagerKind?
    @State private var entry: String
    @State private var testing = false
    @State private var result: (text: String, ok: Bool)?

    init(reference: Binding<String>) {
        _reference = reference
        let r = PasswordRef(reference.wrappedValue)
        _kind = State(initialValue: r?.kind)
        _entry = State(initialValue: r?.entry ?? "")
    }

    var body: some View {
        Picker(L("pm.source"), selection: $kind) {
            Text(L("pm.own")).tag(PasswordManagerKind?.none)
            ForEach(PasswordManagerKind.allCases, id: \.self) { Text($0.displayName).tag(Optional($0)) }
        }
        .onChange(of: kind) { update() }
        if let kind {
            TextField(L("pm.entry"), text: $entry, prompt: Text(placeholder(kind)))
                .onChange(of: entry) { update() }
            if kind == .keePassXC {
                LabeledContent(L("pm.db")) {
                    Text(database.isEmpty ? L("pm.db.none") : (database as NSString).lastPathComponent).help(database)
                    Button(L("edit.choose")) { chooseDatabase() }
                }
            }
            LabeledContent {
                Button(L("pm.test")) { test() }.disabled(testing || PasswordRef(reference) == nil)
            } label: {
                if let result {
                    Text(result.text).foregroundStyle(result.ok ? .green : .red).fixedSize(horizontal: false, vertical: true)
                } else if testing {
                    Text(L("pm.testing")).foregroundStyle(.secondary)
                }
            }
            Text(L("pm.hint." + kind.rawValue)).font(.callout).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
        }
    }

    private var database: String { model.settings.keePassDatabase }

    private func placeholder(_ kind: PasswordManagerKind) -> String {
        switch kind {
        case .onePassword: return "op://Praca/Serwer/password"
        case .bitwarden: return L("pm.ph.bitwarden")
        case .keePassXC: return L("pm.ph.keepass")
        case .protonPass: return "pass://Praca/Serwer/password"
        }
    }

    private func update() {
        result = nil
        guard let kind else { reference = ""; return }
        // Pusty wpis 1Password albo Proton Pass to nadal wybrany menedżer, a nie „hasło w Waypoincie".
        let text = PasswordRef(kind: kind, entry: entry).text
        reference = text.isEmpty ? "op://" : text
    }

    private func test() {
        guard let ref = PasswordRef(reference) else { return }
        testing = true
        result = nil
        Task {
            switch await ManagedPasswords.read(ref, ask: ManagedPasswords.askInSheet(ref.kind)) {
            case .success: result = (L("pm.test.ok"), true)
            case .failure(let f): result = (ManagedPasswords.describe(f), false)
            }
            testing = false
        }
    }

    private func chooseDatabase() {
        let panel = NSOpenPanel()
        panel.title = L("pm.db")
        panel.canChooseDirectories = false
        if let t = UTType(filenameExtension: "kdbx") { panel.allowedContentTypes = [t] }
        if panel.runModal() == .OK, let url = panel.url { model.settings.keePassDatabase = url.path; result = nil }
    }
}
