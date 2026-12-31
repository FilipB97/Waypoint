import AppKit
import SwiftUI
import WaypointCore

/// Pasek kart sesji w stylu kart okien macOS: karty równej szerokości we wspólnej kapsule,
/// a gdy się nie mieszczą — przewijane.
struct SessionTabBar: View {
    @Environment(AppModel.self) private var model
    @State private var visibleTab: SessionTab.ID?
    private static let minTabWidth: CGFloat = 130

    var body: some View {
        HStack(spacing: 8) {
            GeometryReader { geo in
                ScrollView(.horizontal, showsIndicators: false) {
                    HStack(spacing: 2) {
                        ForEach(Array(model.sessions.enumerated()), id: \.element.id) { index, s in
                            SessionTabView(session: s, index: index, active: model.activeSessionID == s.id)
                        }
                    }
                    .scrollTargetLayout()
                    .frame(width: max(geo.size.width, CGFloat(model.sessions.count) * Self.minTabWidth))
                }
                // Aktywna karta zawsze w widoku, gdy karty się nie mieszczą.
                .scrollPosition(id: $visibleTab, anchor: .center)
                .onChange(of: model.activeSessionID, initial: true) { _, id in visibleTab = id }
            }
            .clipShape(Capsule())
            .padding(2)
            .background(.quaternary.opacity(0.6), in: Capsule())
            Button { model.openPalette() } label: { Label(L("tab.new"), systemImage: "plus") }
                .labelStyle(.iconOnly)
                .buttonStyle(.borderless)
                .help(L("tab.new") + " (⌘K)")
        }
        .frame(height: 30)
        .padding(.horizontal, 10)
        .padding(.vertical, 6)
        .background(.bar)
    }
}

private struct SessionTabView: View {
    @Environment(AppModel.self) private var model
    let session: SessionTab
    let index: Int
    let active: Bool
    @State private var hover = false

    var body: some View {
        HStack(spacing: 6) {
            // Po najechaniu ikona ustępuje przyciskowi zamykania. Zerwane połączenie: inny symbol
            // i tekst w podpowiedzi, nie sam kolor.
            ZStack {
                Image(systemName: session.isDisconnected ? "bolt.slash" : session.systemImage).opacity(hover ? 0 : 1)
                Button { model.close(session) } label: {
                    Image(systemName: "xmark").font(.caption.bold()).frame(width: 18, height: 18).contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .opacity(hover ? 1 : 0)
                .help(L("tab.close") + " (⌘W)")
            }
            .foregroundStyle(.secondary)
            Text(session.title).fontWeight(active ? .semibold : .regular).lineLimit(1)
        }
        .foregroundStyle(active ? .primary : .secondary)
        .padding(.horizontal, 10)
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .modifier(TabBackground(active: active, hover: hover))
        .contentShape(Capsule())
        .onTapGesture { model.activeSessionID = session.id }
        .onHover { hover = $0 }
        .help(helpText)
        .accessibilityElement(children: .ignore)
        .accessibilityLabel(session.title)
        .accessibilityAddTraits(active ? [.isButton, .isSelected] : .isButton)
        .accessibilityAction { model.activeSessionID = session.id }
        .accessibilityAction(named: L("tab.close")) { model.close(session) }
        .contextMenu {
            Button(L("tab.reconnect")) { session.reconnect() }.disabled(session.isRunning)
            Button(L("tab.duplicate")) { model.duplicate(session) }
            Button(L("tab.detach")) { model.detach(session) }
            Divider()
            Button(L("tab.close")) { model.close(session) }
        }
        // Przeciągnięcie karty na inną zmienia kolejność (jak w Windows).
        .draggable(session.id.uuidString)
        .dropDestination(for: String.self) { ids, _ in
            guard let raw = ids.first, let id = UUID(uuidString: raw) else { return false }
            model.moveTab(id, before: session.id)
            return true
        }
    }

    private var helpText: String {
        let shortcut = index < 9 ? "  ⌘\(index + 1)" : ""
        return session.server.loginAddress + shortcut + (session.isDisconnected ? "\n" + L("tab.disconnected") : "")
    }
}

/// Aktywna karta „uniesiona" nad pasek: szkło w macOS 26, wcześniej zwykłe tło z cieniem.
private struct TabBackground: ViewModifier {
    let active: Bool
    let hover: Bool

    func body(content: Content) -> some View {
        if active {
            #if compiler(>=6.2)   // glassEffect jest w SDK od Xcode 26
            if #available(macOS 26, *) {
                content.glassEffect(.regular, in: .capsule)
            } else {
                raised(content)
            }
            #else
            raised(content)
            #endif
        } else {
            content.background(hover ? AnyShapeStyle(.quaternary) : AnyShapeStyle(.clear), in: Capsule())
        }
    }

    private func raised(_ content: Content) -> some View {
        content.background(Capsule().fill(Color(nsColor: .controlBackgroundColor)).shadow(color: .black.opacity(0.2), radius: 1, y: 0.5))
    }
}

/// Zawartość aktywnej karty.
struct SessionContent: View {
    let tab: SessionTab

    var body: some View {
        switch tab {
        case .terminal(let t): SessionContainer(session: t)
        case .files(let f): FilesView(session: f)
        case .rest(let r): RestView(session: r)
        case .rdp(let d): RdpSessionView(session: d)
        }
    }
}

/// Terminal sesji z nakładkami: ostrzeżenia, pytanie ssh (hasło itd.) i ekran końca połączenia.
struct SessionContainer: View {
    @Environment(AppModel.self) private var model
    @Environment(\.colorScheme) private var scheme
    let session: TerminalSession

    /// Zmiana presetu albo akcentu w Ustawieniach przemalowuje otwarte terminale.
    private var themeKey: String {
        [model.settings.themeVariantDark, model.settings.themeVariantLight, model.settings.accentColor].joined(separator: "|")
    }

    var body: some View {
        VStack(spacing: 0) {
            ForEach(session.warnings, id: \.self) { w in
                Label(L(w), systemImage: "exclamationmark.triangle.fill")
                    .font(.callout)
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .padding(.horizontal, 12).padding(.vertical, 6)
                    .background(Color.orange.opacity(0.15))
            }
            ZStack {
                TerminalHost(session: session, dark: scheme == .dark, themeKey: themeKey)
                if let p = session.auth.prompt {
                    Color.black.opacity(0.35)
                    PromptCard(prompt: p, serverName: session.server.displayName)
                        .id(p.id)
                } else if case .ended(let code) = session.state {
                    EndedCard(session: session, code: code)
                }
            }
            .overlay(alignment: .top) { NoticeBadge(auth: session.auth) }
        }
        .background(Color(nsColor: TerminalAppearance.background(dark: scheme == .dark)))
        .navigationTitle(session.title)
        .navigationSubtitle(session.server.username.isEmpty ? session.server.host
                            : "\(session.server.username)@\(session.server.host)")
    }
}

/// Osadza widok terminala sesji. Widok żyje w sesji (proces działa także na niewidocznej karcie),
/// a ten kontener tylko go podpina.
struct TerminalHost: NSViewRepresentable {
    let session: TerminalSession
    let dark: Bool
    let themeKey: String

    func makeNSView(context: Context) -> NSView {
        let container = NSView()
        container.wantsLayer = true
        attach(to: container)
        paint(container)
        return container
    }

    func updateNSView(_ container: NSView, context: Context) {
        attach(to: container)
        paint(container)
    }

    private func paint(_ container: NSView) {
        container.layer?.backgroundColor = TerminalAppearance.background(dark: dark).cgColor
        TerminalAppearance.applyColors(session.view, dark: dark)
    }

    /// Margines wokół tekstu — bez niego pierwsza kolumna dotyka krawędzi okna.
    static let inset = NSSize(width: 10, height: 6)

    private func attach(to container: NSView) {
        let tv = session.view
        if tv.superview !== container {
            tv.removeFromSuperview()
            // Ograniczenia, nie ramka z autoresizing: kontener przy podpięciu ma jeszcze rozmiar 0×0,
            // a ramka „0×0 minus margines" jest zdegenerowana — terminal liczył z niej 1–2 wiersze.
            tv.translatesAutoresizingMaskIntoConstraints = false
            container.addSubview(tv)
            NSLayoutConstraint.activate([
                tv.leadingAnchor.constraint(equalTo: container.leadingAnchor, constant: Self.inset.width),
                tv.trailingAnchor.constraint(equalTo: container.trailingAnchor, constant: -Self.inset.width),
                tv.topAnchor.constraint(equalTo: container.topAnchor, constant: Self.inset.height),
                tv.bottomAnchor.constraint(equalTo: container.bottomAnchor, constant: -Self.inset.height),
            ])
        }
        if session.auth.prompt == nil {
            DispatchQueue.main.async { tv.window?.makeFirstResponder(tv) }
        }
    }
}

struct PromptCard: View {
    let prompt: PendingPrompt
    let serverName: String
    @State private var value = ""
    @State private var login = ""
    @State private var save = true
    @FocusState private var focused: Field?

    private enum Field { case login, value }

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Label(heading, systemImage: icon).font(.headline)
            if prompt.isRetry {
                Label(L("prompt.retry"), systemImage: "xmark.octagon.fill")
                    .foregroundStyle(.red)
                    .font(.callout)
            }
            if let problem = prompt.problem {
                Label(problem, systemImage: "exclamationmark.triangle.fill")
                    .foregroundStyle(.orange)
                    .font(.callout)
                    .fixedSize(horizontal: false, vertical: true)
            }
            Text(prompt.text.trimmingCharacters(in: .whitespacesAndNewlines))
                .font(.system(.callout, design: prompt.title == nil ? .monospaced : .default))
                .foregroundStyle(.secondary)
                .textSelection(.enabled)
                .fixedSize(horizontal: false, vertical: true)

            if prompt.kind == .confirm {
                HStack {
                    Spacer()
                    Button(L("prompt.no")) { prompt.answer("no", false) }
                        .keyboardShortcut(.cancelAction)
                    Button(L("prompt.yes")) { prompt.answer("yes", false) }
                        .keyboardShortcut(.defaultAction)
                }
            } else {
                if prompt.onLogin != nil {
                    TextField(L("prompt.loginfield"), text: $login)
                        .textFieldStyle(.roundedBorder)
                        .focused($focused, equals: .login)
                        .onSubmit { focused = .value }
                }
                Group {
                    if prompt.kind == .other {
                        TextField("", text: $value)
                    } else {
                        SecureField("", text: $value)
                    }
                }
                .textFieldStyle(.roundedBorder)
                .focused($focused, equals: .value)
                .onSubmit(submit)

                HStack {
                    if prompt.kind == .password {
                        Toggle(L("prompt.save"), isOn: $save)
                    }
                    Spacer()
                    Button(L("btn.cancel")) { prompt.answer(nil, false) }
                        .keyboardShortcut(.cancelAction)
                    Button(L(prompt.title == nil ? "prompt.login" : "pm.unlock"), action: submit)
                        .keyboardShortcut(.defaultAction)
                        .disabled(missingLogin)
                }
            }
        }
        .padding(20)
        .frame(width: 420)
        .background(.regularMaterial, in: RoundedRectangle(cornerRadius: 12))
        .shadow(radius: 20)
        .onAppear {
            login = prompt.login
            focused = prompt.onLogin != nil && prompt.login.isEmpty ? .login : .value
        }
    }

    private var missingLogin: Bool {
        prompt.onLogin != nil && login.trimmingCharacters(in: .whitespaces).isEmpty
    }

    private func submit() {
        guard !missingLogin else { focused = .login; return }
        prompt.onLogin?(login)
        prompt.answer(value, save && prompt.kind == .password)
    }

    private var heading: String {
        if let title = prompt.title { return title }
        switch prompt.kind {
        case .password: return String(format: L("prompt.password"), serverName)
        case .passphrase: return L("prompt.passphrase")
        case .confirm: return L("prompt.hostkey")
        case .other: return String(format: L("prompt.other"), serverName)
        }
    }

    private var icon: String {
        switch prompt.kind {
        case .password, .passphrase: return "key.fill"
        case .confirm: return "checkmark.shield"
        case .other: return "number"
        }
    }
}

private struct EndedCard: View {
    @Environment(AppModel.self) private var model
    let session: TerminalSession
    let code: Int32?

    var body: some View {
        VStack(spacing: 12) {
            Text(code == 0 ? L("ended.clean") : String(format: L("ended.code"), code.map(String.init) ?? "?"))
                .font(.headline)
            HStack {
                Button(L("tab.close")) { model.close(.terminal(session)) }
                // 255 = ssh w ogóle się nie połączył albo zgubił połączenie.
                if code == 255 { Button(L("act.check")) { model.checkConnection(session.server) } }
                Button(L("tab.reconnect")) { session.reconnect() }
                    .keyboardShortcut(.defaultAction)
            }
        }
        .padding(18)
        .background(.regularMaterial, in: RoundedRectangle(cornerRadius: 12))
        .frame(maxHeight: .infinity, alignment: .bottom)
        .padding(.bottom, 24)
    }
}

/// Krótka informacja o zapisie hasła nad kartą (znika po 3 s).
struct NoticeBadge: View {
    let auth: AuthBroker

    var body: some View {
        if let w = auth.waiting {
            HStack(spacing: 8) { ProgressView().controlSize(.small); Text(w).font(.callout) }
                .padding(.horizontal, 12).padding(.vertical, 6)
                .background(.regularMaterial, in: Capsule())
                .padding(.top, 10)
        } else if let n = auth.notice {
            Text(n)
                .font(.callout)
                .padding(.horizontal, 12).padding(.vertical, 6)
                .background(.regularMaterial, in: Capsule())
                .padding(.top, 10)
                .task(id: n) {
                    try? await Task.sleep(for: .seconds(3))
                    auth.notice = nil
                }
        }
    }
}
