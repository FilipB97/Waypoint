import SwiftUI
import WaypointCore

struct WaypointApp: App {
    @NSApplicationDelegateAdaptor(AppDelegate.self) private var appDelegate
    @State private var model = AppModel.shared
    @Environment(\.openWindow) private var openWindow

    /// Przez NSImage: SwiftUI po nazwie szuka tylko w katalogu zasobów, a to zwykły plik w paczce.
    /// Poza paczką .app (`swift run`) pliku nie ma, wtedy symbol systemowy.
    private var menuBarIcon: Image {
        NSImage(named: "MenuBarIconTemplate").map { Image(nsImage: $0) } ?? Image(systemName: "server.rack")
    }

    var body: some Scene {
        let _ = (model.openMainWindow = { openWindow(id: AppModel.mainWindowID) })
        WindowGroup("Waypoint", id: AppModel.mainWindowID) {
            ContentView()
                .environment(model)
                .frame(minWidth: 760, minHeight: 460)
                .task { model.load() }
        }
        .defaultSize(width: 1100, height: 760)
        MenuBarExtra(isInserted: Binding(
            get: { model.settings.menuBarEnabled },
            set: { model.setMenuBarEnabled($0) })) {
            MenuBarMenu().environment(model)
        } label: {
            menuBarIcon.accessibilityLabel("Waypoint")
        }
        Settings {
            SettingsView().environment(model)
        }
        .commands {
            CommandGroup(after: .appInfo) {
                Button(L("upd.menu")) { model.inMainWindow { model.checkForUpdates(manual: true) } }
            }
            CommandGroup(replacing: .newItem) {
                Button(L("menu.newserver")) { model.inMainWindow { model.beginNew() } }
                    .keyboardShortcut("n")
            }
            CommandGroup(after: .newItem) {
                Button(L("menu.import")) { model.inMainWindow { model.importProfile() } }
                    .keyboardShortcut("i", modifiers: [.command, .shift])
                Button(L("menu.importpw")) { model.inMainWindow { model.importPasswords() } }
                Button(L("proton.item")) { model.inMainWindow { model.importProtonPass() } }
                Button(L("rdp.import")) { model.inMainWindow { model.importRdp() } }
                Menu(L("migr.menu")) {
                    Button(L("sshcfg.item")) { model.inMainWindow { model.importSshConfig() } }
                    ForEach(ExternalImport.Source.allCases, id: \.self) { src in
                        Button(L("migr.item." + src.rawValue)) { model.inMainWindow { model.importExternal(src) } }
                    }
                }
                Button(L("rest.import.menu")) { model.inMainWindow { model.importPostman() } }
                Button(L("export.menu")) { model.inMainWindow { model.exportProfile() } }
                    .keyboardShortcut("e", modifiers: [.command, .shift])
                Divider()
                Button(L("pal.quickmenu")) { model.inMainWindow { model.openPalette() } }
                    .keyboardShortcut("n", modifiers: [.command, .shift])
            }
            CommandMenu(L("menu.go")) {
                Button(L("dash.title")) { model.inMainWindow { model.showDashboard() } }
                    .keyboardShortcut("d", modifiers: [.command, .shift])
                Button(L("pal.open")) { model.inMainWindow { model.openPalette() } }
                    .keyboardShortcut("k")
            }
            CommandMenu(L("menu.tools")) {
                Button(L("cred.menu")) { model.inMainWindow { model.profileManagerOpen = true } }
                Button(L("gen.menu")) { model.inMainWindow { model.generatorOpen = true } }
                    .keyboardShortcut("g", modifiers: [.command, .option])
            }
            CommandMenu(L("menu.terminal")) {
                Button(L("snip.menu.pick")) { model.inMainWindow { model.snippetPickerOpen = true } }
                    .keyboardShortcut("k", modifiers: [.command, .shift])
                Button(L("snip.menu.manage")) { model.inMainWindow { model.snippetManagerOpen = true } }
                Divider()
                Button(L("term.find")) { model.findInTerminal() }
                    .keyboardShortcut("f")
                    .disabled(model.activeTerminal == nil)
                Divider()
                Button(L("term.zoomin")) { model.zoomTerminal(1) }.keyboardShortcut("+")
                Button(L("term.zoomout")) { model.zoomTerminal(-1) }.keyboardShortcut("-")
                Button(L("term.zoomreset")) { model.zoomTerminal(0) }.keyboardShortcut("0")
                Divider()
                Button(L("tab.duplicate")) { if let t = model.activeSession { model.duplicate(t) } }
                    .disabled(model.activeSession == nil)
                Button(L("tab.detach")) { if let t = model.activeSession { model.detach(t) } }
                    .disabled(model.activeSession == nil)
            }
        }
    }
}
