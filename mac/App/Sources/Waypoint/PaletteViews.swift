import AppKit
import SwiftUI
import WaypointCore

/// Szybkie łączenie i paleta poleceń (⌘K) w stylu Spotlight: karty, serwery, akcje i połączenie z adresem
/// w jednym polu. Strzałki wybierają, Enter wykonuje, Esc zamyka.
struct CommandPaletteView: View {
    @Environment(AppModel.self) private var model
    @Environment(\.dismiss) private var dismiss
    @State private var query: String
    @State private var selected = 0
    @FocusState private var focused: Bool

    private static let rowHeight: CGFloat = 46
    private static let visibleRows = 8

    init(seed: String) { _query = State(initialValue: seed) }

    struct Item: Identifiable {
        let id: String
        let title: String
        var subtitle = ""
        let icon: String
        var tint: Color = .secondary
        /// Po prawej: rodzaj wyniku, a na zaznaczonym — co zrobi Enter.
        let kind: String
        let verb: String
        let run: () -> Void
    }

    private var items: [Item] {
        var out: [(Int, Item)] = []
        let q = query.trimmingCharacters(in: .whitespaces)
        func add(_ score: Int, _ item: Item) { if q.isEmpty || score >= 0 { out.append((score, item)) } }

        for tab in model.sessions {
            let s = max(CommandPalette.score(tab.title, q), CommandPalette.score(tab.server.host, q))
            add(s + 50, Item(id: "t" + tab.id.uuidString, title: tab.title, subtitle: tab.server.loginAddress,
                             icon: tab.systemImage, tint: tab.server.tint, kind: L("pal.tabs"), verb: L("pal.switch")) {
                model.activeSessionID = tab.id
            })
        }
        let recent = model.settings.recentIds
        for srv in model.servers {
            // Bez wpisanego tekstu najpierw ostatnio używane.
            let s = q.isEmpty ? (recent.firstIndex(of: srv.id).map { 40 - $0 } ?? 0)
                : [srv.displayName, srv.host, srv.group].map { CommandPalette.score($0, q) }.max() ?? -1
            add(s, Item(id: "s" + srv.id, title: srv.displayName,
                        subtitle: srv.group.isEmpty ? srv.loginAddress : "\(srv.group) · \(srv.loginAddress)",
                        icon: srv.symbol, tint: srv.tint, kind: srv.proto?.badge ?? srv.protocolName, verb: L("act.connect")) {
                model.connect(srv)
            })
        }
        let actions: [(String, String, () -> Void)] = [
            (L("menu.newserver"), "plus", { model.beginNew() }),
            (L("menu.import"), "square.and.arrow.down", { model.importProfile() }),
            (L("snip.menu.pick"), "text.badge.plus", { model.snippetPickerOpen = true }),
            (L("snip.menu.manage"), "list.bullet.rectangle", { model.snippetManagerOpen = true }),
            (L("term.find"), "magnifyingglass", { model.findInTerminal() }),
        ]
        for (t, icon, run) in actions {
            add(CommandPalette.score(t, q) - 100,
                Item(id: "a" + t, title: t, icon: icon, kind: L("pal.actions"), verb: L("pal.run"), run: run))
        }
        var sorted = Array(out.sorted { $0.0 > $1.0 }.map(\.1).prefix(40))
        // Połączenie z wpisanym tekstem: adres na górze, a zwykły tekst („prod") pod znalezionymi serwerami.
        if let srv = QuickConnect.server(from: q), !model.servers.contains(where: { $0.host == srv.host }) {
            let quick = Item(id: "q", title: String(format: L("pal.quick"), q), subtitle: L("pal.quick.hint"),
                             icon: "bolt.horizontal", kind: srv.proto?.badge ?? "", verb: L("act.connect")) { model.quickConnect(q) }
            sorted.insert(quick, at: QuickConnect.looksLikeAddress(q) ? 0 : sorted.count)
        }
        return sorted
    }

    var body: some View {
        let list = items
        VStack(spacing: 0) {
            HStack(spacing: 12) {
                Image(systemName: "magnifyingglass").font(.title2).foregroundStyle(.secondary)
                TextField(L("pal.placeholder"), text: $query)
                    .textFieldStyle(.plain)
                    .font(.title)
                    .focused($focused)
                    .onSubmit { run(list) }
                    .onKeyPress(.downArrow) { selected = min(selected + 1, max(list.count - 1, 0)); return .handled }
                    .onKeyPress(.upArrow) { selected = max(selected - 1, 0); return .handled }
                    .onKeyPress(.escape) { dismiss(); return .handled }
            }
            .padding(.horizontal, 20)
            .frame(height: 60)
            Divider().padding(.horizontal, 12)
            if list.isEmpty {
                Text(L("pal.empty")).foregroundStyle(.secondary).frame(maxWidth: .infinity).frame(height: Self.rowHeight + 16)
            } else {
                results(list)
            }
        }
        .frame(width: 600)
        .onChange(of: query) { selected = 0 }
        .onAppear { focused = true }
    }

    /// Lista rośnie z liczbą wyników, do ośmiu wierszy — dalej przewijanie.
    private func results(_ list: [Item]) -> some View {
        ScrollViewReader { proxy in
            ScrollView {
                LazyVStack(spacing: 0) {
                    ForEach(Array(list.enumerated()), id: \.element.id) { i, item in
                        PaletteRow(item: item, selected: i == selected)
                            .frame(height: Self.rowHeight)
                            .onTapGesture { selected = i; run(list) }
                    }
                }
                .padding(8)
            }
            .frame(height: CGFloat(min(list.count, Self.visibleRows)) * Self.rowHeight + 16)
            .onChange(of: selected) { _, new in if list.indices.contains(new) { proxy.scrollTo(list[new].id) } }
        }
    }

    private func run(_ list: [Item]) {
        guard list.indices.contains(selected) else { return }
        let item = list[selected]
        dismiss()
        DispatchQueue.main.async { item.run() }
    }
}

private struct PaletteRow: View {
    let item: CommandPaletteView.Item
    let selected: Bool

    var body: some View {
        HStack(spacing: 12) {
            Image(systemName: item.icon)
                .font(.title3)
                .frame(width: 26)
                .foregroundStyle(selected ? .white : item.tint)
            VStack(alignment: .leading, spacing: 1) {
                Text(item.title).fontWeight(.medium)
                if !item.subtitle.isEmpty {
                    Text(item.subtitle).font(.caption).foregroundStyle(selected ? AnyShapeStyle(.white.opacity(0.85)) : AnyShapeStyle(.secondary))
                }
            }
            .lineLimit(1)
            Spacer()
            Text(selected ? item.verb : item.kind)
                .font(.callout)
                .foregroundStyle(selected ? AnyShapeStyle(.white) : AnyShapeStyle(.secondary))
        }
        .foregroundStyle(selected ? .white : .primary)
        .padding(.horizontal, 12)
        .frame(maxHeight: .infinity)
        .background(selected ? Color.accentColor : .clear, in: RoundedRectangle(cornerRadius: 10))
        .contentShape(Rectangle())
        .accessibilityElement(children: .combine)
        .accessibilityAddTraits(selected ? [.isButton, .isSelected] : .isButton)
    }
}

/// Wybór snippetu do wysłania (⌘⇧K) — filtr, strzałki, Enter.
struct SnippetPickerView: View {
    @Environment(AppModel.self) private var model
    @Environment(\.dismiss) private var dismiss
    @State private var query = ""
    @State private var selected = 0
    @FocusState private var focused: Bool

    private var list: [(Int, CommandSnippet)] {
        let q = query.trimmingCharacters(in: .whitespaces)
        return model.snippets.enumerated().map { ($0.offset, $0.element) }
            .filter { q.isEmpty || CommandPalette.score($0.1.displayName, q) >= 0 || CommandPalette.score($0.1.command, q) >= 0 }
    }

    var body: some View {
        let items = list
        VStack(spacing: 0) {
            TextField(L("snip.filter"), text: $query)
                .textFieldStyle(.plain).font(.title3).padding(14)
                .focused($focused)
                .onSubmit { send(items) }
                .onKeyPress(.downArrow) { selected = min(selected + 1, max(items.count - 1, 0)); return .handled }
                .onKeyPress(.upArrow) { selected = max(selected - 1, 0); return .handled }
            Divider()
            if model.snippets.isEmpty {
                ContentUnavailableView {
                    Label(L("snip.empty"), systemImage: "text.badge.plus")
                } description: { Text(L("snip.empty.desc")) } actions: {
                    Button(L("snip.menu.manage")) { dismiss(); model.snippetManagerOpen = true }
                }
            } else {
                List {
                    ForEach(Array(items.enumerated()), id: \.element.1.id) { i, pair in
                        let (index, s) = pair
                        HStack {
                            VStack(alignment: .leading, spacing: 2) {
                                Text(s.displayName)
                                Text(SnippetVars.expand(s.command, server: model.activeTerminal?.server))
                                    .font(.system(.caption, design: .monospaced)).foregroundStyle(.secondary).lineLimit(2)
                            }
                            Spacer()
                            if index < 9 { Text("⌥⌘\(index + 1)").font(.caption).foregroundStyle(.tertiary) }
                            if !s.sendEnter { Image(systemName: "return").foregroundStyle(.tertiary).help(L("snip.noenter")) }
                        }
                        .padding(.vertical, 2)
                        .listRowBackground(i == selected ? Color.accentColor.opacity(0.18) : Color.clear)
                        .contentShape(Rectangle())
                        .onTapGesture { selected = i; send(items) }
                    }
                }
                .listStyle(.plain)
            }
            Divider()
            HStack {
                Button(L("snip.menu.manage")) { dismiss(); model.snippetManagerOpen = true }
                Spacer()
                Text(model.activeTerminal.map { String(format: L("snip.target"), $0.title) } ?? L("snip.noterminal"))
                    .font(.caption).foregroundStyle(.secondary)
            }
            .padding(10)
        }
        .frame(width: 520, height: 400)
        .onChange(of: query) { selected = 0 }
        .onAppear { focused = true }
    }

    private func send(_ items: [(Int, CommandSnippet)]) {
        guard items.indices.contains(selected) else { return }
        let s = items[selected].1
        dismiss()
        DispatchQueue.main.async { model.send(s) }
    }
}

/// Zarządzanie snippetami: lista + edycja (nazwa, treść, Enter na końcu, zmienne).
struct SnippetManagerView: View {
    @Environment(AppModel.self) private var model
    @Environment(\.dismiss) private var dismiss
    @State private var list: [CommandSnippet] = []
    @State private var selection: CommandSnippet.ID?

    var body: some View {
        VStack(spacing: 0) {
            HSplitView {
                List(selection: $selection) {
                    ForEach(list) { s in Text(s.displayName.isEmpty ? L("snip.new") : s.displayName).tag(s.id) }
                        .onMove { list.move(fromOffsets: $0, toOffset: $1) }
                }
                .frame(minWidth: 180, idealWidth: 200)
                editor.frame(minWidth: 360)
            }
            Divider()
            HStack {
                Button { let s = CommandSnippet(); list.append(s); selection = s.id } label: { Image(systemName: "plus") }
                Button { list.removeAll { $0.id == selection }; selection = list.first?.id } label: { Image(systemName: "minus") }
                    .disabled(selection == nil)
                Spacer()
                Text(L("snip.hint")).font(.caption).foregroundStyle(.secondary)
                Spacer()
                Button(L("btn.cancel"), role: .cancel) { dismiss() }.keyboardShortcut(.cancelAction)
                Button(L("btn.save")) { model.saveSnippets(list); dismiss() }.keyboardShortcut(.defaultAction)
            }
            .padding(12)
        }
        .frame(width: 720, height: 460)
        .onAppear { list = model.snippets; selection = list.first?.id }
    }

    @ViewBuilder private var editor: some View {
        if let i = list.firstIndex(where: { $0.id == selection }) {
            Form {
                TextField(L("snip.name"), text: $list[i].name, prompt: Text(SnippetStore.firstLine(list[i].command)))
                VStack(alignment: .leading, spacing: 6) {
                    Text(L("snip.command"))
                    TextEditor(text: $list[i].command)
                        .font(.system(.body, design: .monospaced))
                        .frame(minHeight: 140)
                        .overlay(RoundedRectangle(cornerRadius: 6).stroke(.quaternary))
                    HStack(spacing: 4) {
                        Text(L("snip.vars")).font(.caption).foregroundStyle(.secondary)
                        ForEach(SnippetVars.names, id: \.self) { n in
                            Button("{\(n)}") { list[i].command += "{\(n)}" }.buttonStyle(.link).font(.caption.monospaced())
                        }
                    }
                }
                Toggle(L("snip.sendenter"), isOn: $list[i].sendEnter)
            }
            .formStyle(.grouped)
        } else {
            ContentUnavailableView(L("snip.empty"), systemImage: "text.badge.plus")
        }
    }
}
