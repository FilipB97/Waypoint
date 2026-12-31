import AppKit
import Observation
import SwiftTerm
import WaypointCore

/// Pytanie ssh czekające na użytkownika (hasło, passphrase, klucz hosta, kod 2FA).
struct PendingPrompt: Identifiable {
    let id = UUID()
    let kind: Askpass.Kind
    let text: String
    /// Poprzednia próba (zapisane albo wpisane hasło) została odrzucona.
    let isRetry: Bool
    /// Dlaczego trzeba wpisać hasło ręcznie, np. menedżer haseł go nie oddał.
    var problem: String? = nil
    /// Własny nagłówek karty (hasło główne menedżera haseł).
    var title: String? = nil
    let answer: (String?, Bool) -> Void   // (odpowiedź albo nil = anuluj, zapisać w Pęku kluczy?)
    /// Serwer bez loginu: karta pyta też o login (`DOMENA\user`, na start `login`), podany tu przed `answer`.
    var onLogin: ((String) -> Void)? = nil
    var login = ""
}

/// Hasła podane w tej sesji aplikacji (pytanie w karcie, „Połącz jako…") — tylko w pamięci, do
/// zamknięcia aplikacji, jak hasło sesji w Windows. Dzięki temu panel plików i edytor otwarte po
/// zalogowaniu w terminalu nie pytają drugi raz. Klucz: konto hasła (serwer albo profil) + login.
@MainActor
enum SessionPasswords {
    private static var store: [String: String] = [:]
    private static func key(_ s: Server) -> String { s.keychainAccount + "\n" + s.username }
    static func get(_ s: Server) -> String? { store[key(s)] }
    static func set(_ password: String, for s: Server) { store[key(s)] = password }
    static func clear(_ s: Server) { store.removeValue(forKey: key(s)) }

    /// Opis wpisu w Pęku kluczy: profil albo serwer.
    static func label(_ s: Server) -> String {
        s.credentialProfileId.isEmpty ? "Waypoint — \(s.displayName)"
            : "Waypoint — profil \(AppModel.shared.profiles.first { $0.id == s.credentialProfileId }?.displayName ?? s.username)"
    }
}

/// Logowanie dla procesu ssh (terminal albo panel plików): kanał askpass, hasło z Pęku kluczy przy
/// pierwszej prośbie, pytania dla użytkownika i zapis hasła. Jeden obiekt na jedno uruchomienie ssh.
@MainActor
@Observable
final class AuthBroker {
    let server: Server
    /// Serwery, które mogą zapytać o hasło, w kolejności łączenia: pośrednie, na końcu cel.
    let route: [Server]
    var prompt: PendingPrompt?
    /// Krótka informacja nad kartą („Hasło zapisane w Pęku kluczy").
    var notice: String?
    /// Trwa odczyt hasła z menedżera haseł („Czekam na hasło z 1Password…").
    var waiting: String?
    /// Wołane po odpowiedzi na pytanie — karta oddaje fokus terminalowi.
    @ObservationIgnored var onAnswered: (() -> Void)?

    @ObservationIgnored private var channel: AskpassServer?
    /// Pytania o hasło w tym logowaniu, osobno dla każdego serwera (id → ile razy).
    @ObservationIgnored private var passwordAttempts: [String: Int] = [:]
    /// Zmienia się przy każdym starcie i końcu: hasło odczytane za późno nie może trafić do następnego logowania.
    @ObservationIgnored private var run = UUID()

    init(server: Server, jumps: [Server]) {
        self.server = server
        self.route = jumps.reversed() + [server]
    }

    /// Uruchamia kanał askpass i zwraca zmienne środowiskowe dla ssh (puste, gdy kanał się nie udał —
    /// wtedy terminal zapyta w samym terminalu, a panel plików zgłosi błąd logowania).
    func start() -> [String: String] {
        stop()
        passwordAttempts = [:]
        do {
            let srv = try AskpassServer { [weak self] req, reply in
                Task { @MainActor in
                    guard let self else { reply(Askpass.Reply(value: nil)); return }
                    self.handle(req) { reply(Askpass.Reply(value: $0)) }
                }
            }
            channel = srv
            return srv.environment(askpassExecutable: Bundle.main.executablePath ?? CommandLine.arguments[0])
        } catch {
            channel = nil
            return [:]
        }
    }

    func stop() {
        run = UUID()
        waiting = nil
        prompt?.answer(nil, false)
        prompt = nil
        channel?.stop()
        channel = nil
    }

    private func handle(_ req: Askpass.Request, reply: @escaping (String?) -> Void) {
        let kind = Askpass.classify(req.prompt, promptHint: req.hint)
        // Hasło celu nie może trafić do serwera pośredniego (i odwrotnie): gdy nie wiadomo, kto pyta, decyduje użytkownik.
        let asking = kind == .password ? Askpass.server(for: req.prompt, route: route, asked: Set(passwordAttempts.keys)) : nil
        let attempt = (passwordAttempts[asking?.id ?? ""] ?? 0) + 1
        if kind == .password {
            passwordAttempts[asking?.id ?? ""] = attempt
            // Pierwsza prośba o hasło: zapisane w Pęku kluczy idzie od razu, bez okna.
            if attempt == 1, let asking {
                if let ref = PasswordRef(asking.passwordRef) {
                    fetch(ref) { [weak self] password, problem in
                        if let password {
                            SessionPasswords.set(password, for: asking)   // dla zapisu przez sudo w edytorze
                            reply(password)
                        } else if let self, let problem {
                            self.ask(req, kind, asking, retry: false, problem: problem, reply: reply)
                        } else { reply(nil) }
                    }
                    return
                }
                if let saved = SessionPasswords.get(asking) ?? Keychain.password(for: asking.keychainAccount) {
                    reply(saved)
                    return
                }
            }
        }
        ask(req, kind, asking, retry: kind == .password && attempt > 1, problem: nil, reply: reply)
    }

    /// Hasło z menedżera haseł albo powód, dla którego go nie ma. (nil, nil) = logowanie w międzyczasie zakończono.
    func fetch(_ ref: PasswordRef, done: @escaping @MainActor (String?, String?) -> Void) {
        let started = run
        waiting = ManagedPasswords.waiting(ref)
        Task {
            let r = await ManagedPasswords.read(ref) { [weak self] wrong, answer in
                guard let self, self.run == started else { answer(nil); return }   // kartę zamknięto, zanim padło pytanie
                self.waiting = nil
                self.prompt = ManagedPasswords.prompt(ref.kind, wrong: wrong) { value in
                    self.prompt = nil
                    self.waiting = value == nil ? nil : ManagedPasswords.waiting(ref)
                    answer(value)
                }
                AppModel.shared.reveal(self)
            }
            guard run == started else { done(nil, nil); return }
            waiting = nil
            switch r {
            case .success(let p): done(p, nil)
            case .failure(let f): done(nil, ManagedPasswords.describe(f))
            }
        }
    }

    private func ask(_ req: Askpass.Request, _ kind: Askpass.Kind, _ asking: Server?, retry: Bool, problem: String?, reply: @escaping (String?) -> Void) {
        prompt = PendingPrompt(kind: kind, text: req.prompt, isRetry: retry, problem: problem) { [weak self] value, save in
            reply(value)
            guard let self else { return }
            self.prompt = nil
            if let asking, let value, !value.isEmpty { SessionPasswords.set(value, for: asking) }
            if save, let asking, let value, !value.isEmpty {
                let ok = Keychain.save(value, for: asking.keychainAccount, label: SessionPasswords.label(asking))
                self.notice = ok ? L("prompt.saved") : L("prompt.savefail")
            }
            self.onAnswered?()
        }
    }
}

/// Jedna karta SSH: proces `/usr/bin/ssh` w pseudo-terminalu (SwiftTerm) + kanał askpass.
@MainActor
@Observable
final class TerminalSession: Identifiable {
    enum State: Equatable { case running, ended(Int32?) }

    let id = UUID()
    private(set) var server: Server
    private let jumps: [Server]
    private(set) var state: State = .running
    var title: String
    let auth: AuthBroker
    private(set) var warnings: [String] = []

    @ObservationIgnored let view: SessionTerminalView
    @ObservationIgnored private var transcript: SessionTranscript?
    /// Koniec procesu ssh (kod wyjścia) — do dziennika połączeń.
    @ObservationIgnored var onEnded: ((Int32?) -> Void)?
    @ObservationIgnored var onReconnect: (() -> Void)?   // do dziennika: kolejne CONNECTED

    /// `jumps`: serwery pośrednie od najbliższego celu (`AppModel.jumps`).
    init(server: Server, jumps: [Server]) {
        self.server = server
        self.jumps = jumps
        self.title = server.displayName
        self.auth = AuthBroker(server: server, jumps: jumps)
        self.view = SessionTerminalView(frame: NSRect(x: 0, y: 0, width: 800, height: 500))
        view.session = self
        TerminalAppearance.apply(to: view)
        auth.onAnswered = { [weak self] in
            guard let v = self?.view else { return }
            v.window?.makeFirstResponder(v)
        }
        start()
    }

    var isRunning: Bool { state == .running }

    func start() {
        state = .running
        startTranscript()
        // Telnet i port szeregowy: ten sam plik wykonywalny w trybie pomocniczym (StreamHelper).
        if server.proto == .telnet || server.proto == .serial {
            let args = server.proto == .telnet
                ? StreamHelper.telnetArguments(host: server.host, port: server.port)
                : StreamHelper.serialArguments(device: server.host, baud: server.port)
            let env = SshCommand.environment(base: ProcessInfo.processInfo.environment, extra: [:])
            view.startProcess(executable: Bundle.main.executablePath ?? CommandLine.arguments[0], args: args,
                              environment: env, execName: server.proto == .telnet ? "telnet" : "serial")
            return
        }
        let launch = SshCommand.build(server, via: jumps, homeDirectory: NSHomeDirectory(),
                                      fileExists: { FileManager.default.fileExists(atPath: $0) })
        warnings = launch.warnings
        let extra = auth.start()
        view.startProcess(executable: SshCommand.executable, args: launch.arguments,
                          environment: SshCommand.environment(base: ProcessInfo.processInfo.environment, extra: extra),
                          execName: "ssh")
    }

    /// Zapis sesji do pliku (Ustawienia → Aplikacja). Każde połączenie ma własny plik.
    private func startTranscript() {
        transcript?.close()
        transcript = nil
        let settings = AppModel.shared.settings
        guard settings.termLogEnabled else { return }
        let log = SessionTranscript(folder: settings.termLogDirectory, name: server.displayName, address: server.loginAddress,
                                    fullScreenNote: L("term.log.fullscreen"),
                                    endNote: { String(format: L("term.log.end"), SessionTranscript.stamp($0, "yyyy-MM-dd HH:mm:ss")) })
        transcript = log
        view.feed(text: "\u{1B}[90m" + String(format: L("term.log.on"), log.url.path) + "\u{1B}[0m\r\n")
    }

    /// Dane z ssh, zanim pokaże je terminal.
    func received(_ slice: ArraySlice<UInt8>) {
        do { try transcript?.append(slice) }
        catch { view.feed(text: "\r\n\u{1B}[93m" + String(format: L("term.log.failed"), error.localizedDescription) + "\u{1B}[0m\r\n") }
    }

    func reconnect() {
        guard !isRunning else { return }
        view.feed(text: "\r\n")
        onReconnect?()
        start()
    }

    /// Zamknięcie karty: odpowiada „anuluj" na wiszące pytanie i kończy ssh.
    func close() {
        auth.stop()
        transcript?.close()
        if isRunning { view.terminate() }
    }

    func processEnded(_ raw: Int32?) {
        // SwiftTerm podaje surowy status z waitpid (255 << 8 = 65280) — zamiana na kod wyjścia.
        let code = raw.map { ($0 & 0x7F) == 0 ? ($0 >> 8) & 0xFF : 128 + ($0 & 0x7F) }
        state = .ended(code)
        auth.stop()
        transcript?.close()
        onEnded?(code)
    }
}

/// Widok terminala jednej sesji. Zdarzenia procesu (koniec, tytuł) idą przez osobny obiekt-delegata:
/// metody delegata mają te same nazwy co publiczne (nie-open) metody klasy bazowej, więc sama podklasa
/// nie może być swoim delegatem.
final class SessionTerminalView: LocalProcessTerminalView {
    weak var session: TerminalSession?
    private let bridge = Bridge()

    override init(frame: CGRect) {
        super.init(frame: frame)
        bridge.owner = self
        processDelegate = bridge
    }

    required init?(coder: NSCoder) {
        super.init(coder: coder)
        bridge.owner = self
        processDelegate = bridge
    }

    override func dataReceived(slice: ArraySlice<UInt8>) {
        MainActor.assumeIsolated { session?.received(slice) }
        super.dataReceived(slice: slice)
    }

    /// Linki z wyjścia terminala: tylko http/https (treść pochodzi z serwera — jak w wersji Windows).
    override func requestOpenLink(source: TerminalView, link: String, params: [String: String]) {
        guard let url = URL(string: link), let scheme = url.scheme?.lowercased(),
              scheme == "http" || scheme == "https" else { return }
        NSWorkspace.shared.open(url)
    }

    private final class Bridge: LocalProcessTerminalViewDelegate {
        weak var owner: SessionTerminalView?

        func sizeChanged(source: LocalProcessTerminalView, newCols: Int, newRows: Int) {}
        func hostCurrentDirectoryUpdate(source: TerminalView, directory: String?) {}

        func setTerminalTitle(source: LocalProcessTerminalView, title: String) {
            let t = title.trimmingCharacters(in: .whitespaces)
            DispatchQueue.main.async { [weak self] in
                MainActor.assumeIsolated {
                    guard let s = self?.owner?.session else { return }
                    s.title = t.isEmpty ? s.server.displayName : t
                }
            }
        }

        func processTerminated(source: TerminalView, exitCode: Int32?) {
            DispatchQueue.main.async { [weak self] in
                MainActor.assumeIsolated { self?.owner?.session?.processEnded(exitCode) }
            }
        }
    }
}

/// Wygląd terminala: kolory marki (tło jak kafel ikony), czcionka SF Mono.
enum TerminalAppearance {
    /// Kolory z presetu palety dla bieżącego trybu (jasny/ciemny) — jak TerminalTheme w Windows.
    @MainActor static func colors(dark: Bool) -> TerminalColors {
        let s = AppModel.shared.settings
        return ThemePreset.find(dark ? s.themeVariantDark : s.themeVariantLight, light: !dark)
            .terminal(accentOverride: s.accentColor)
    }

    @MainActor static var isDark: Bool {
        NSApp.effectiveAppearance.bestMatch(from: [.darkAqua, .aqua]) == .darkAqua
    }

    static func ns(_ c: RGB, alpha: Double = 1) -> NSColor {
        NSColor(srgbRed: c.r, green: c.g, blue: c.b, alpha: alpha)
    }

    @MainActor static func background(dark: Bool) -> NSColor { ns(colors(dark: dark).background) }

    static func setFont(_ v: TerminalView, size: Int) {
        v.font = NSFont.monospacedSystemFont(ofSize: CGFloat(size), weight: .regular)
    }

    @MainActor static func applyColors(_ v: TerminalView, dark: Bool) {
        let c = colors(dark: dark)
        v.nativeBackgroundColor = ns(c.background)
        v.nativeForegroundColor = ns(c.foreground)
        v.caretColor = ns(c.cursor)
        v.selectedTextBackgroundColor = ns(c.selection, alpha: c.selectionAlpha)
        // Pasek przewijania w kolorze terminala (przy myszy bez gładzika macOS pokazuje go na stałe).
        v.appearance = NSAppearance(named: dark ? .darkAqua : .aqua)
        v.needsDisplay = true
    }

    static func apply(to v: TerminalView) {
        MainActor.assumeIsolated {
            setFont(v, size: AppModel.shared.settings.terminalFontSize)
            applyColors(v, dark: isDark)
        }
        v.optionAsMetaKey = false   // Option zostaje do polskich znaków (ą, ś, ł…)
    }
}
