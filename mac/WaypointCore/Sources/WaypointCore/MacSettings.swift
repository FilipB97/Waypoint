import Foundation

/// Ustawienia wersji na macOS (`settings.json` obok listy serwerów). Nazwy pól jak w AppSettings wersji
/// Windows tam, gdzie znaczenie jest to samo (TerminalFontSize, ConfirmCloseConnected).
public struct MacSettings: Codable, Equatable, Sendable {
    public var terminalFontSize: Int = 13
    public var confirmCloseConnected: Bool = true
    /// Sonda TCP host:port w tle → kropki dostępności na liście (domyślnie jak w Windows).
    public var reachabilityEnabled: Bool = true
    public var reachabilityIntervalSec: Int = 30
    public var probeTimeoutSeconds: Int = 2
    /// Opóźnienie (ms) obok kropki — domyślnie wyłączone, jak w Windows.
    public var showLatency: Bool = false
    /// Dziennik połączeń (connections.log) — tylko metadane, nigdy hasła.
    public var connectionLogEnabled: Bool = true
    /// Zapis treści sesji SSH, Telnet i COM do plików; pusty folder = Dokumenty/Waypoint.
    public var termLogEnabled: Bool = false
    public var termLogFolder: String = ""
    /// Komputery z sieci Tailscale na Pulpicie (gdy jest zainstalowany).
    public var tailscaleOnHome: Bool = true
    /// Baza KeePassXC (.kdbx), z której bierzemy hasła na tym Macu.
    public var keePassDatabase: String = ""
    /// Folder wspólnej listy serwerów (docs/specs/sync.md); pusty = lista tylko na tym Macu.
    public var syncFolder: String = ""
    /// Zwinięte grupy listy (po nazwie grupy).
    public var collapsedGroups: [String] = []
    /// Ostatnio używane serwery (id), najnowszy pierwszy.
    public var recentIds: [String] = []
    /// Sprawdzanie nowej wersji przy starcie (jak CheckUpdates w Windows).
    public var checkUpdates: Bool = true
    /// Panel plików z lokalnym katalogiem po lewej (jak DualFilePanel w Windows).
    public var filesDualPane: Bool = true
    /// Wygląd: „System" (domyślnie na Macu — jak reszta systemu), „Light", „Dark".
    public var theme: String = AppTheme.system.rawValue
    /// Presety terminala dla trybu ciemnego i jasnego (te same id co w Windows).
    public var themeVariantDark: String = ThemePreset.defaultId
    public var themeVariantLight: String = ThemePreset.defaultId
    /// Własny akcent („#RRGGBB"); pusty = akcent systemu / presetu.
    public var accentColor: String = ""
    /// Pulpit zdalny (wbudowany klient RDP): rozdzielczość („fit" albo „1920x1080"), skala w % (0 = auto)
    /// i piksele Retina przy dopasowaniu do okna (ostrzej; bez nich — jak domyślnie w Windows App).
    public var rdpResolution: String = RdpDisplay.fit
    public var rdpScale: Int = 0
    public var rdpRetina: Bool = true
    /// Serwery łączone automatycznie po uruchomieniu, w tej kolejności (jak AutoConnectServerIds w Windows).
    public var autoConnectServerIds: [String] = []
    /// Dziennik diagnostyczny RDP (~/Library/Logs/Waypoint/waypoint-rdp.log) — do zgłaszania błędów.
    public var rdpDiagnostics: Bool = false
    /// Option w pulpicie zdalnym jak Alt na PC (lewy = Alt, prawy = AltGr — polskie znaki prawym Option).
    /// false: Option+litera wysyła znak z macOS (ą, ę…), Alt tylko z klawiszami specjalnymi.
    public var rdpOptionAsAlt: Bool = true
    /// Prawy ⌘ w pulpicie zdalnym jak AltGr na PC: prawy ⌘ + litera pisze znak z Option (ą, ę…) jako Unicode,
    /// niezależnie od układu w Windows. false: prawy ⌘ działa jak Ctrl, tak jak lewy.
    public var rdpRightCommandAltGr: Bool = true
    /// Powiadomienia systemowe: koniec długiego przesyłania plików, nieoczekiwane rozłączenie (gdy karta
    /// albo aplikacja nie jest na wierzchu).
    public var notificationsEnabled: Bool = true
    /// Serwery w wynikach Spotlight (wybranie = połączenie).
    public var spotlightEnabled: Bool = true
    /// Ikona na pasku menu z połączonymi i przypiętymi serwerami; z nią aplikacja działa po zamknięciu okna.
    public var menuBarEnabled: Bool = true

    public init() {}

    enum CodingKeys: String, CodingKey {
        case terminalFontSize = "TerminalFontSize", confirmCloseConnected = "ConfirmCloseConnected"
        case reachabilityEnabled = "ReachabilityEnabled", reachabilityIntervalSec = "ReachabilityIntervalSec"
        case probeTimeoutSeconds = "ProbeTimeoutSeconds", showLatency = "ShowLatency"
        case connectionLogEnabled = "ConnectionLogEnabled", collapsedGroups = "CollapsedGroups"
        case termLogEnabled = "TermLogEnabled", termLogFolder = "TermLogFolder", syncFolder = "SyncFolder", tailscaleOnHome = "TailscaleOnHome"
        case keePassDatabase = "KeePassDatabase"
        case recentIds = "RecentIds", checkUpdates = "CheckUpdates", filesDualPane = "FilesDualPane"
        case theme = "Theme", themeVariantDark = "ThemeVariantDark", themeVariantLight = "ThemeVariantLight"
        case accentColor = "AccentColor"
        case rdpResolution = "MacRdpResolution", rdpScale = "MacRdpScale", rdpRetina = "MacRdpRetina"
        case autoConnectServerIds = "AutoConnectServerIds"
        case rdpDiagnostics = "MacRdpDiagnostics"
        case rdpOptionAsAlt = "MacRdpOptionAsAlt"
        case rdpRightCommandAltGr = "MacRdpRightCommandAltGr"
        case notificationsEnabled = "MacNotifications", spotlightEnabled = "MacSpotlight"
        case menuBarEnabled = "MacMenuBar"
    }

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        terminalFontSize = (try? c.decode(Int.self, forKey: .terminalFontSize)) ?? 13
        confirmCloseConnected = (try? c.decode(Bool.self, forKey: .confirmCloseConnected)) ?? true
        terminalFontSize = Self.clampFont(terminalFontSize)
        reachabilityEnabled = (try? c.decode(Bool.self, forKey: .reachabilityEnabled)) ?? true
        reachabilityIntervalSec = Self.clampInterval((try? c.decode(Int.self, forKey: .reachabilityIntervalSec)) ?? 30)
        probeTimeoutSeconds = Self.clampTimeout((try? c.decode(Int.self, forKey: .probeTimeoutSeconds)) ?? 2)
        showLatency = (try? c.decode(Bool.self, forKey: .showLatency)) ?? false
        connectionLogEnabled = (try? c.decode(Bool.self, forKey: .connectionLogEnabled)) ?? true
        termLogEnabled = (try? c.decode(Bool.self, forKey: .termLogEnabled)) ?? false
        termLogFolder = (try? c.decode(String.self, forKey: .termLogFolder)) ?? ""
        tailscaleOnHome = (try? c.decode(Bool.self, forKey: .tailscaleOnHome)) ?? true
        keePassDatabase = (try? c.decode(String.self, forKey: .keePassDatabase)) ?? ""
        syncFolder = (try? c.decode(String.self, forKey: .syncFolder)) ?? ""
        collapsedGroups = (try? c.decode([String].self, forKey: .collapsedGroups)) ?? []
        recentIds = (try? c.decode([String].self, forKey: .recentIds)) ?? []
        checkUpdates = (try? c.decode(Bool.self, forKey: .checkUpdates)) ?? true
        filesDualPane = (try? c.decode(Bool.self, forKey: .filesDualPane)) ?? true
        theme = AppTheme(rawValue: (try? c.decode(String.self, forKey: .theme)) ?? "")?.rawValue ?? AppTheme.system.rawValue
        themeVariantDark = (try? c.decode(String.self, forKey: .themeVariantDark)) ?? ThemePreset.defaultId
        themeVariantLight = (try? c.decode(String.self, forKey: .themeVariantLight)) ?? ThemePreset.defaultId
        accentColor = RGB(hex: (try? c.decode(String.self, forKey: .accentColor)) ?? "") != nil
            ? ((try? c.decode(String.self, forKey: .accentColor)) ?? "") : ""
        let res = (try? c.decode(String.self, forKey: .rdpResolution)) ?? RdpDisplay.fit
        rdpResolution = RdpDisplay.parse(res) != nil ? res : RdpDisplay.fit
        rdpScale = (try? c.decode(Int.self, forKey: .rdpScale)).flatMap { RdpDisplay.scales.contains($0) ? $0 : nil } ?? 0
        rdpRetina = (try? c.decode(Bool.self, forKey: .rdpRetina)) ?? true
        autoConnectServerIds = (try? c.decode([String].self, forKey: .autoConnectServerIds)) ?? []
        rdpDiagnostics = (try? c.decode(Bool.self, forKey: .rdpDiagnostics)) ?? false
        rdpOptionAsAlt = (try? c.decode(Bool.self, forKey: .rdpOptionAsAlt)) ?? true
        rdpRightCommandAltGr = (try? c.decode(Bool.self, forKey: .rdpRightCommandAltGr)) ?? true
        notificationsEnabled = (try? c.decode(Bool.self, forKey: .notificationsEnabled)) ?? true
        spotlightEnabled = (try? c.decode(Bool.self, forKey: .spotlightEnabled)) ?? true
        menuBarEnabled = (try? c.decode(Bool.self, forKey: .menuBarEnabled)) ?? true
    }

    /// Zakresy jak w Windows: interwał sondy 5–3600 s, limit czasu 1–60 s.
    public static func clampInterval(_ v: Int) -> Int { min(3600, max(5, v)) }
    public static func clampTimeout(_ v: Int) -> Int { min(60, max(1, v)) }

    /// Przenosi serwer na początek „ostatnich", przycinając listę do `max` (jak RecordRecent w Windows).
    public mutating func recordRecent(_ id: String, max: Int = 15) {
        guard !id.isEmpty else { return }
        recentIds.removeAll { $0 == id }
        recentIds.insert(id, at: 0)
        if recentIds.count > max { recentIds.removeLast(recentIds.count - max) }
    }

    /// Włącza/wyłącza „Połącz na starcie" dla serwera (nowy na końcu kolejki).
    public mutating func setAutoConnect(_ id: String, _ on: Bool) {
        autoConnectServerIds.removeAll { $0 == id }
        if on { autoConnectServerIds.append(id) }
    }

    /// Folder zapisów sesji terminala.
    public var termLogDirectory: URL {
        if !termLogFolder.isEmpty { return URL(fileURLWithPath: termLogFolder, isDirectory: true) }
        let docs = FileManager.default.urls(for: .documentDirectory, in: .userDomainMask).first ?? URL(fileURLWithPath: NSHomeDirectory())
        return docs.appendingPathComponent("Waypoint", isDirectory: true)
    }

    /// Ten sam zakres co w Windows (8–24).
    public static func clampFont(_ v: Int) -> Int { min(24, max(8, v)) }

    public static func load(from dir: URL) -> MacSettings {
        guard let d = try? Data(contentsOf: dir.appendingPathComponent("settings.json")),
              let s = try? JSONDecoder().decode(MacSettings.self, from: d) else { return MacSettings() }
        return s
    }

    public func save(to dir: URL) throws {
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        let e = JSONEncoder()
        e.outputFormatting = [.prettyPrinted, .sortedKeys]
        try e.encode(self).write(to: dir.appendingPathComponent("settings.json"), options: .atomic)
    }
}
