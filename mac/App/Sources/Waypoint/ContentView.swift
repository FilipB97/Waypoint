import CoreSpotlight
import SwiftUI
import WaypointCore

struct ContentView: View {
    @Environment(AppModel.self) private var model

    var body: some View {
        @Bindable var model = model
        let accent = Color(hex: model.settings.accentColor)
        NavigationSplitView {
            ServerSidebar()
                .navigationSplitViewColumnWidth(min: 240, ideal: 290, max: 420)
        } detail: {
            VStack(spacing: 0) {
                if !model.sessions.isEmpty { SessionTabBar() }
                if let session = model.activeSession {
                    SessionContent(tab: session).id(session.id).toolbar { sessionToolbar(session) }
                } else if let s = model.selected {
                    ServerDetail(server: s)
                } else {
                    EmptyDetail()
                }
            }
        }
        .tint(accent)   // nil = akcent systemowy
        // waypoint://connect/… (Skróty, Terminal) i wyniki Spotlight — w tym oknie, bez otwierania nowego.
        .onOpenURL { model.openLink($0) }
        .onContinueUserActivity(CSSearchableItemActionType) { model.openSpotlight($0) }
        .handlesExternalEvents(preferring: ["*"], allowing: ["*"])
        // Klik w inny serwer na liście pokazuje jego szczegóły (karty zostają na pasku i działają dalej),
        // a zmiana karty zaznacza na liście jej serwer.
        .onChange(of: model.selection) { _, new in
            if new != nil, new != model.activeSession?.server.id { model.activeSessionID = nil }
        }
        .onChange(of: model.activeSessionID) {
            guard let tab = model.activeSession else { return }
            model.selection = model.servers.first { $0.id == tab.server.id }?.id
        }
        .sheet(item: $model.editing) { s in
            ServerEditor(server: s, isNew: model.editingIsNew)
        }
        .sheet(isPresented: $model.paletteOpen) { CommandPaletteView(seed: model.paletteSeed) }
        .sheet(isPresented: $model.snippetPickerOpen) { SnippetPickerView() }
        .sheet(isPresented: $model.snippetManagerOpen) { SnippetManagerView() }
        .sheet(isPresented: $model.profileManagerOpen) { ProfileManagerView() }
        .sheet(isPresented: $model.generatorOpen) { PasswordGeneratorView() }
        .sheet(item: $model.checkTarget) { CheckView(target: $0) }
        .sheet(item: $model.protonImport, onDismiss: {
            if let r = model.protonResult { model.protonResult = nil; model.alert = r }
        }) { ProtonPassImportView(data: $0) }
        .sheet(item: $model.connectAsTarget) { s in
            ConnectAsView(server: s, login: model.resolved(s).loginText)
        }
        .confirmationDialog(L("del.title"), isPresented: Binding(get: { model.pendingDelete != nil },
                                                                 set: { if !$0 { model.pendingDelete = nil } }),
                            presenting: model.pendingDelete) { s in
            Button(L("del.confirm"), role: .destructive) { model.delete(s) }
        } message: { s in
            Text(String(format: L("del.msg"), s.displayName))
        }
        .alert(model.alert?.title ?? "", isPresented: Binding(get: { model.alert != nil },
                                                               set: { if !$0 { model.alert = nil } }),
               presenting: model.alert) { a in
            if let t = a.actionTitle, let act = a.action {
                Button(t) { act() }
                Button(L("btn.close"), role: .cancel) {}
            } else {
                Button("OK", role: .cancel) {}
            }
        } message: { a in
            Text(a.message)
        }
        .overlay(alignment: .bottom) {
            if let t = model.toast {
                Text(t)
                    .font(.callout)
                    .padding(.horizontal, 14).padding(.vertical, 8)
                    .background(.regularMaterial, in: Capsule())
                    .shadow(radius: 6)
                    .padding(.bottom, 18)
                    .transition(.move(edge: .bottom).combined(with: .opacity))
                    .task(id: t) {
                        try? await Task.sleep(for: .seconds(3))
                        withAnimation { model.toast = nil }
                    }
            }
        }
    }
}

extension ContentView {
    /// Z otwartej karty: pliki tego serwera i powrót do jego szczegółów (karta zostaje na pasku).
    @ToolbarContentBuilder
    fileprivate func sessionToolbar(_ tab: SessionTab) -> some ToolbarContent {
        ToolbarItemGroup(placement: .primaryAction) {
            if tab.server.proto == .ssh && tab.files == nil {
                Button { model.openFiles(tab.server) } label: { Label(L("act.files"), systemImage: "folder") }
                    .help(L("act.files"))
            }
            if model.servers.contains(where: { $0.id == tab.server.id }) {
                Button { model.showDetails(tab.server) } label: { Label(L("act.details"), systemImage: "info.circle") }
                    .help(L("act.details"))
            }
        }
    }
}

/// Prawy panel bez zaznaczenia: przy pustej liście zaprasza do dodania serwera albo importu z Windows.
private struct EmptyDetail: View {
    @Environment(AppModel.self) private var model

    var body: some View {
        if model.servers.isEmpty {
            ContentUnavailableView {
                Label(L("empty.title"), systemImage: "server.rack")
            } description: {
                Text(L("empty.desc"))
            } actions: {
                HStack {
                    Button(L("menu.newserver")) { model.beginNew() }
                        .buttonStyle(.borderedProminent)
                    Button(L("menu.import")) { model.importProfile() }
                }
            }
        } else {
            Dashboard()
        }
    }
}
