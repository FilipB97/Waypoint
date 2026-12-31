import Foundation

/// Pliki wspólnej listy: `waypoint-sync.json` w folderze użytkownika i `sync-state.json` obok danych aplikacji — odpowiednik
/// plikowej części `SyncService` z Windows. Funkcje blokują (chmura może właśnie pobierać plik), więc wołać poza głównym wątkiem.
public struct SyncFolder: Sendable {
    public static let fileName = "waypoint-sync.json"
    private static let maxBytes = 32 * 1024 * 1024

    public enum Failure: Error, Equatable {
        case folderMissing
        case notOurs
        case newer
        case io(String)
    }

    /// Stan na dysku przed scaleniem.
    public struct Snapshot: Sendable {
        public var state: SyncDocument?
        public var remote: [SyncDocument] = []
        /// Folderu ani pliku nie wolno teraz ruszać; zmiany zbieramy tylko w stanie lokalnym.
        public var failure: Failure?
        var main: SyncDocument?
        var copies: [URL] = []
    }

    public let folder: URL
    public let stateURL: URL
    private let localURL: URL

    public init(folder: URL, dataDirectory: URL) {
        self.folder = folder
        stateURL = dataDirectory.appendingPathComponent("sync-state.json")
        localURL = dataDirectory.appendingPathComponent("sync-local.txt")
    }

    public var fileExists: Bool { FileManager.default.fileExists(atPath: folder.appendingPathComponent(Self.fileName).path) }

    /// Zapomina stan: następne scalenie będzie pierwszym dołączeniem.
    public func forgetState() { try? FileManager.default.removeItem(at: stateURL) }

    /// Zapamiętuje, jak wygląda lista zapisana przez aplikację (`ListSync.fingerprint`). Wołać po każdym jej zapisie.
    public func remember(_ fingerprint: String) { try? Data(fingerprint.utf8).write(to: localURL, options: .atomic) }

    /// Listę zmieniło coś poza Waypointem: następne scalenie ma być jak pierwsze dołączenie, żeby nie rozesłać usunięć.
    public func forgetStateIfListChanged(_ fingerprint: String) {
        if (try? Data(contentsOf: localURL)) != Data(fingerprint.utf8) { forgetState() }
    }

    public func read() -> Snapshot {
        var s = Snapshot()
        // Uszkodzony stan = jak pierwsze dołączenie: listy się połączą, najwyżej wróci coś usuniętego.
        s.state = (try? Data(contentsOf: stateURL)).flatMap { try? SyncDocument(data: $0) }
        var isDirectory: ObjCBool = false
        guard FileManager.default.fileExists(atPath: folder.path, isDirectory: &isDirectory), isDirectory.boolValue else {
            s.failure = .folderMissing
            return s
        }
        do {
            for url in try candidates() {
                if url.lastPathComponent == Self.fileName {
                    s.main = try SyncDocument(data: Self.load(url))
                } else if let copy = try? SyncDocument(data: Self.load(url)) {   // obcy plik zostaje w spokoju
                    s.remote.append(copy)
                    s.copies.append(url)
                }
            }
            if let main = s.main { s.remote.insert(main, at: 0) }
        } catch SyncDocument.Problem.newer { s.failure = .newer
        } catch is SyncDocument.Problem { s.failure = .notOurs
        } catch { s.failure = .io(error.localizedDescription) }
        if s.failure != nil { s.remote = []; s.copies = [] }
        return s
    }

    /// Zapisuje wynik scalenia. Rzuca `Failure`; stan lokalny jest wtedy już zapisany, więc żadna zmiana nie ginie.
    public func write(_ doc: SyncDocument, after s: Snapshot) throws {
        do {
            let data = try doc.serialized()
            try FileManager.default.createDirectory(at: stateURL.deletingLastPathComponent(), withIntermediateDirectories: true)
            if s.state != doc { try data.write(to: stateURL, options: .atomic) }
            if let f = s.failure { throw f }
            if s.main != doc { try data.write(to: folder.appendingPathComponent(Self.fileName), options: .atomic) }
            for copy in s.copies { try FileManager.default.removeItem(at: copy) }   // ich zmiany są już we wspólnym pliku
        } catch let f as Failure { throw f
        } catch { throw Failure.io(error.localizedDescription) }
    }

    /// Odcisk folderu bez czytania plików: chmura nie musi ich wtedy pobierać. Pusty = folderu nie widać.
    public func fingerprint() -> String {
        guard let urls = try? candidates() else { return "" }
        return urls.map { url in
            let a = try? FileManager.default.attributesOfItem(atPath: url.path)
            let time = (a?[.modificationDate] as? Date)?.timeIntervalSince1970 ?? 0
            return "\(url.lastPathComponent):\((a?[.size] as? NSNumber)?.int64Value ?? 0):\(time)"
        }.joined(separator: "|")
    }

    /// Wspólny plik i kopie konfliktowe („waypoint-sync-KOMPUTER.json", „waypoint-sync 2.json"…).
    private func candidates() throws -> [URL] {
        try FileManager.default.contentsOfDirectory(at: folder, includingPropertiesForKeys: nil)
            .filter { $0.lastPathComponent.hasPrefix("waypoint-sync") && $0.pathExtension == "json" }
            .sorted { $0.lastPathComponent < $1.lastPathComponent }
    }

    private static func load(_ url: URL) throws -> Data {
        let data = try Data(contentsOf: url)
        if data.count > maxBytes { throw SyncDocument.Problem.notOurs }
        return data
    }
}
