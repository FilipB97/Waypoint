import SwiftUI
import WaypointCore

/// Wygląd serwera wspólny dla listy, szczegółów i szybkiego łączenia: symbol i kolor protokołu.
extension Server {
    var symbol: String {
        switch proto {
        case .ssh?, .telnet?: return "terminal"
        case .rdp?, .vnc?: return "display"
        case .sftp?, .ftp?: return "folder"
        case .serial?: return "cable.connector"
        case .http?: return "globe"
        case .rest?: return "curlybraces"
        case .glass?: return "macwindow"
        case nil: return "questionmark.circle"
        }
    }

    var tint: Color {
        switch proto {
        case .ssh?, .telnet?, .sftp?, .ftp?: return .blue
        case .rdp?: return .purple
        case .vnc?: return .teal
        case .serial?, .http?, .rest?, .glass?: return .orange
        case nil: return .gray
        }
    }

    /// „user@host" albo sam host, gdy login nie jest zapisany.
    var loginAddress: String { username.isEmpty ? host : "\(username)@\(host)" }
}
