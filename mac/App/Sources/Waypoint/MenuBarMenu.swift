import AppKit
import SwiftUI
import WaypointCore

/// Menu ikony na pasku systemu: połączone i przypięte serwery, szybkie łączenie, otwarcie okna.
struct MenuBarMenu: View {
    @Environment(AppModel.self) private var model

    var body: some View {
        items.labelStyle(.titleAndIcon)   // menu domyślnie ukrywa ikony
    }

    @ViewBuilder
    private var items: some View {
        let detached = SessionWindowController.open.filter(\.tab.isRunning)
        let connected = model.sessions.filter(\.isRunning)
        if !connected.isEmpty || !detached.isEmpty {
            Section(L("menubar.connected")) {
                ForEach(connected) { tab in
                    Button { model.inMainWindow { model.activeSessionID = tab.id } } label: {
                        Label(tab.title, systemImage: tab.systemImage)
                    }
                }
                ForEach(detached, id: \.tab.id) { wc in
                    Button { NSApp.activate(ignoringOtherApps: true); wc.window?.makeKeyAndOrderFront(nil) } label: {
                        Label(wc.tab.title, systemImage: wc.tab.systemImage)
                    }
                }
            }
        }
        let pinned = model.servers.filter(\.pinned)
        if !pinned.isEmpty {
            servers(L("list.pinned"), pinned)
        } else if !model.recentServers.isEmpty {
            servers(L("dash.recent"), Array(model.recentServers.prefix(5)))
        }
        Button(L("pal.quickmenu")) { model.inMainWindow { model.openPalette() } }
            .keyboardShortcut("k")
        Button(L("menubar.open")) { model.showMainWindow() }
        Divider()
        Button(L("menubar.quit")) { NSApp.terminate(nil) }
            .keyboardShortcut("q")
    }

    private func servers(_ title: String, _ list: [Server]) -> some View {
        Section(title) {
            ForEach(list) { s in
                Button { model.inMainWindow { model.connect(s) } } label: { Label(s.displayName, systemImage: s.symbol) }
            }
        }
    }
}
