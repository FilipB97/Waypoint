import Foundation
import Testing
@testable import WaypointCore

/// Ikona na pasku menu: domyślnie włączona, klucz JSON "MacMenuBar".
@Suite struct MenuBarSettingTests {
    @Test func domyslnieWlaczonaTakzeDlaStaregoPliku() throws {
        #expect(MacSettings().menuBarEnabled)
        #expect(try JSONDecoder().decode(MacSettings.self, from: Data("{}".utf8)).menuBarEnabled)
    }

    @Test func wylaczenieZapisujeSie() throws {
        var s = MacSettings(); s.menuBarEnabled = false
        let json = try JSONEncoder().encode(s)
        #expect(String(decoding: json, as: UTF8.self).contains("\"MacMenuBar\":false"))
        #expect(try JSONDecoder().decode(MacSettings.self, from: json).menuBarEnabled == false)
    }
}
