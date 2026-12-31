import AppKit
import SwiftUI
import WaypointCore

/// Wszystkie akcje serwera: menu kontekstowe na liście i „Więcej" w szczegółach.
struct ServerMenu: View {
    @Environment(AppModel.self) private var model
    let server: Server

    var body: some View {
        Button(L("act.connect")) { model.connect(server) }
        if server.supportsConnectAs {
            Button(L("act.connectas")) { model.connectAsTarget = server }
        }
        if server.proto == .ssh {
            Button(L("act.files")) { model.openFiles(server) }
        }
        Divider()
        Button(L("act.edit")) { model.beginEdit(server) }
        Button(L("act.duplicate")) { model.duplicate(server) }
        if server.proto?.probeable == true {
            Button(L("act.check")) { model.checkConnection(server) }
        }
        if WakeOnLan.parseMac(server.macAddress) != nil {
            Button(L("wol.menu")) { model.wake(server) }
        }
        Button(server.pinned ? L("act.unpin") : L("act.pin")) { model.togglePin(server) }
        if server.proto?.supportedOnMac == true {
            Toggle(L("set.autoconnect.toggle"), isOn: Binding(get: { model.isAutoConnect(server) },
                                                             set: { model.setAutoConnect(server, $0) }))
        }
        Menu(L("group.moveto")) {
            ForEach(model.groupNames.filter { $0 != server.group }, id: \.self) { g in
                Button(g) { model.moveToGroup(server, group: g) }
            }
            if !server.group.isEmpty { Button(L("list.ungrouped")) { model.moveToGroup(server, group: "") } }
            Divider()
            Button(L("group.new")) { model.promptNewGroup(for: server) }
        }
        Divider()
        if server.proto == .rdp {
            Button(L("rdp.export")) { model.exportRdp(server) }
        }
        Button(L("link.copy")) { model.copyLink(server) }
        Button(L("act.copyhost")) {
            NSPasteboard.general.clearContents()
            NSPasteboard.general.setString(server.host, forType: .string)
        }
        Divider()
        Button(L("act.delete"), role: .destructive) { model.pendingDelete = server }
    }
}
