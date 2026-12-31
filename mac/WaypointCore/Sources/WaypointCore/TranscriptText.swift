import Foundation

/// Zamienia strumień terminala na zwykły tekst do pliku: usuwa kolory i sterowanie, a poprawki w wierszu (Backspace,
/// strzałki, paski postępu) nanosi, zamiast je dopisywać. Programy pełnoekranowe (vim, htop) pomija.
/// Odpowiednik w Windows: TranscriptText.cs; oba mają te same przypadki testowe.
public struct TranscriptText {
    private static let maxLine = 16384   // wiersz bez końca nie może rosnąć w pamięci
    private enum State { case text, escape, csi, osc, oscEscape, charset }

    private let fullScreenNote: String
    private var line: [Unicode.Scalar] = []
    private var args = ""
    private var col = 0, row = -1
    private var fullScreen = false
    private var state = State.text
    private var pending: [UInt8] = []   // niedokończony znak UTF-8 z poprzedniej porcji
    private var out: [String] = []

    /// `fullScreenNote`: wiersz wstawiany w miejscu programu pełnoekranowego.
    public init(fullScreenNote: String) { self.fullScreenNote = fullScreenNote }

    /// Przyjmuje porcję danych, oddaje gotowe wiersze (bez znaku końca).
    public mutating func append<S: Sequence>(_ bytes: S) -> [String] where S.Element == UInt8 {
        pending += bytes
        let cut = Self.completePrefix(pending)
        let text = String(decoding: pending[..<cut], as: UTF8.self)
        pending.removeFirst(cut)
        for c in text.unicodeScalars { next(c) }
        defer { out.removeAll() }
        return out
    }

    /// Ostatni, niedokończony wiersz (koniec sesji).
    public mutating func finish() -> [String] {
        if !line.isEmpty { flush() }
        defer { out.removeAll() }
        return out
    }

    /// Ile bajtów od początku tworzy całe znaki (na końcu porcji może leżeć ucięty znak wielobajtowy).
    private static func completePrefix(_ b: [UInt8]) -> Int {
        var i = b.count - 1, back = 0
        while i >= 0, back < 4 {
            if b[i] & 0xC0 != 0x80 {
                let need = b[i] >= 0xF0 ? 4 : b[i] >= 0xE0 ? 3 : b[i] >= 0xC0 ? 2 : 1
                return need > back + 1 ? i : b.count
            }
            i -= 1
            back += 1
        }
        return b.count
    }

    private mutating func next(_ c: Unicode.Scalar) {
        switch state {
        case .text: plain(c)
        case .escape:
            args = ""
            switch c {
            case "[": state = .csi
            case "]", "P", "_", "^", "X": state = .osc
            case "(", ")", "*", "+", "#", " ", "%": state = .charset
            default: state = .text
            }
        case .charset: state = .text   // jeden znak parametru
        case .csi:
            if ("@"..."~").contains(c) { state = .text; control(c, args) }
            else if c == "\u{1B}" { state = .escape }
            else if args.unicodeScalars.count < 64 { args.unicodeScalars.append(c) }
        case .osc:   // tytuł okna, linki: do BEL albo ESC \
            if c == "\u{07}" { state = .text } else if c == "\u{1B}" { state = .oscEscape }
        case .oscEscape: state = c == "\\" ? .text : .osc
        }
    }

    private mutating func plain(_ c: Unicode.Scalar) {
        switch c {
        case "\u{1B}": state = .escape; return
        case "\n":
            if fullScreen { return }
            flush()
            if row > 0 { row += 1 }
            return
        case "\r": col = 0; return
        case "\u{08}": if col > 0 { col -= 1 }; return
        case "\t": move(to: (col / 8 + 1) * 8); return
        default: break
        }
        if c.value < 0x20 || c.value == 0x7F || fullScreen { return }
        pad()
        if col < line.count { line[col] = c } else { line.append(c) }
        col += 1
        if line.count >= Self.maxLine { flush() }
    }

    /// Programy proszą o kolumnę 999, żeby stanąć przy prawej krawędzi; bez granicy dostalibyśmy tyle spacji.
    private mutating func move(to c: Int) { col = min(max(c, 0), 300) }

    /// Kursor za końcem tekstu: spacje dopisujemy dopiero, gdy coś tam trafi.
    private mutating func pad() { while line.count < col { line.append(" ") } }

    private mutating func flush() {
        while line.last == " " { line.removeLast() }
        out.append(String(String.UnicodeScalarView(line)))
        line.removeAll()
        col = 0
    }

    private mutating func control(_ cmd: Unicode.Scalar, _ args: String) {
        if args.hasPrefix("?") {
            // Osobny ekran programów pełnoekranowych.
            if cmd == "h" || cmd == "l", ["?1049", "?1047", "?47"].contains(args) {
                if cmd == "h" && !fullScreen {
                    if !line.isEmpty { flush() }
                    out.append(fullScreenNote)
                }
                fullScreen = cmd == "h"
                row = -1
            }
            return
        }
        if fullScreen { return }
        let n = args.split(separator: ";", omittingEmptySubsequences: false).map { part -> Int in
            guard !part.isEmpty, part.allSatisfy({ ("0"..."9").contains($0) }) else { return 0 }
            return min(Int(part) ?? Self.maxLine, Self.maxLine)
        }
        let first = max(n.first ?? 1, 1)
        switch cmd {
        case "C": move(to: col + first)
        case "D": move(to: col - first)
        case "G", "`": move(to: first - 1)
        case "H", "f":
            // Windows (ConPTY) ustawia kursor współrzędnymi: ten sam wiersz to poprawka, inny to nowy wiersz.
            if first != row && !line.isEmpty { flush() }
            row = first
            move(to: (n.count > 1 ? max(n[1], 1) : 1) - 1)
        case "A", "B", "E", "F", "d":
            if !line.isEmpty { flush() }
            row = -1
        case "J":
            if (n.first ?? 0) >= 2 { if !line.isEmpty { flush() }; row = -1 } else { eraseToEnd() }
        case "K":
            switch n.first ?? 0 {
            case 0: eraseToEnd()
            case 2: line.removeAll()
            default: for i in 0..<min(col + 1, line.count) { line[i] = " " }
            }
        case "P": if col < line.count { line.removeSubrange(col..<min(col + first, line.count)) }
        case "X": if col < line.count { for i in col..<min(col + first, line.count) { line[i] = " " } }
        case "@":
            pad()
            line.insert(contentsOf: repeatElement(" ", count: min(first, 512)), at: col)
        default: break
        }
    }

    private mutating func eraseToEnd() { if col < line.count { line.removeSubrange(col...) } }
}

/// Zapis jednej sesji terminala do pliku tekstowego — odpowiednik `SessionTranscript` z Windows. Plik powstaje z pierwszą
/// treścią, a każdy wiersz trafia do niego od razu. Używać z jednego wątku (głównego).
public final class SessionTranscript {
    public let url: URL
    private let header: String
    private let endNote: (Date) -> String
    private var text: TranscriptText
    private var file: FileHandle?
    private var closed = false

    public init(folder: URL, name: String, address: String, now: Date = Date(), fullScreenNote: String, endNote: @escaping (Date) -> String) {
        url = folder.appendingPathComponent(Self.fileName(name, now: now))
        header = "\(name) (\(address)), \(Self.stamp(now, "yyyy-MM-dd HH:mm:ss"))"
        text = TranscriptText(fullScreenNote: fullScreenNote)
        self.endNote = endNote
    }

    public static func stamp(_ date: Date, _ format: String) -> String {
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_US_POSIX")
        f.dateFormat = format
        return f.string(from: date)
    }

    public static func fileName(_ name: String, now: Date) -> String {
        let bad = CharacterSet(charactersIn: "/\\:*?\"<>|").union(.controlCharacters)   // także znaki zakazane w Windows (wspólny folder)
        let safe = String(name.unicodeScalars.map { bad.contains($0) ? "_" : Character($0) }.prefix(80))
            .trimmingCharacters(in: CharacterSet(charactersIn: " ."))
        return stamp(now, "yyyy-MM-dd HH-mm-ss") + (safe.isEmpty ? "" : " " + safe) + ".log"
    }

    /// Rzuca raz, gdy zapis się nie udał (brak miejsca, folder zniknął); dalsza treść nie jest zapisywana.
    public func append<S: Sequence>(_ bytes: S) throws where S.Element == UInt8 {
        guard !closed else { return }
        do {
            if file == nil {
                let fm = FileManager.default
                try fm.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
                if !fm.fileExists(atPath: url.path) { try Data().write(to: url) }
                file = try FileHandle(forWritingTo: url)
                try file?.seekToEnd()
                try write([header, ""])
            }
            try write(text.append(bytes))
        } catch {
            closed = true
            try? file?.close()
            throw error
        }
    }

    public func close() {
        guard !closed else { return }
        closed = true
        guard let file else { return }
        try? write(text.finish() + ["", endNote(Date())])
        try? file.close()
    }

    private func write(_ lines: [String]) throws {
        guard !lines.isEmpty else { return }
        try file?.write(contentsOf: Data((lines.joined(separator: "\n") + "\n").utf8))
    }
}
