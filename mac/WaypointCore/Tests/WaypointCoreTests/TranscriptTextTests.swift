import Foundation
import Testing
@testable import WaypointCore

@Suite struct TranscriptTextTests {
    // Te same przypadki są w TranscriptTextTests.cs: oba systemy mają dawać ten sam plik.
    @Test(arguments: [
        ("jeden\r\ndwa\r\n", "jeden|dwa"),
        ("\u{1B}[32mzielony\u{1B}[0m tekst\r\n", "zielony tekst"),
        ("\u{1B}]0;tytuł okna\u{07}$ ls\r\n", "$ ls"),
        ("\u{1B}]8;;https://x\u{1B}\\link\u{1B}]8;;\u{1B}\\\r\n", "link"),
        ("lss\u{08} \u{08} -la\r\n", "ls -la"),
        ("10%\r50%\r100%\r\n", "100%"),
        ("długi wiersz\rnowy\u{1B}[K\r\n", "nowy"),
        ("a\tb\r\n", "a       b"),
        ("abc\u{1B}[2Dx\r\n", "axc"),
        ("abcdef\u{1B}[4D\u{1B}[2P\r\n", "abef"),
        ("\u{1B}(B\u{1B}[mtekst\r\n", "tekst"),
        ("przed\r\n\u{1B}[?1049h~\r\n~\u{1B}[5;5Hvim\u{1B}[?1049lpo\r\n", "przed|[program]|po"),
        ("\u{1B}[1;1Hpierwszy\u{1B}[2;1Hdrugi\u{1B}[2;1HDRUGI\r\n", "pierwszy|DRUGI"),
        ("bez końca", "bez końca"),
        ("spacje na końcu   \r\n\r\nx\r\n", "spacje na końcu||x"),
    ])
    func czytelnyTekst(stream: String, lines: String) {
        #expect(convert(stream, chunk: 10_000) == lines)
        #expect(convert(stream, chunk: 1) == lines)   // porcje tną sekwencje i znaki UTF-8 w dowolnym miejscu
    }

    private func convert(_ stream: String, chunk: Int) -> String {
        var t = TranscriptText(fullScreenNote: "[program]"), out: [String] = []
        let bytes = Array(stream.utf8)
        for i in stride(from: 0, to: bytes.count, by: chunk) { out += t.append(bytes[i..<min(i + chunk, bytes.count)]) }
        return (out + t.finish()).joined(separator: "|")
    }

    @Test(arguments: ["\u{1B}[999Cx\r\n", "\u{1B}[99999999999999999999Cx\r\n", "\u{1B}[1;9999Hx\r\n"])
    func skokDoPrawejKrawedziNieDajeTysiecySpacji(stream: String) {
        #expect((2...301).contains(convert(stream, chunk: 5).count))
    }

    @Test func plikZNaglowkiemIZakonczeniem() throws {
        let dir = FileManager.default.temporaryDirectory.appendingPathComponent("wp-log-\(UUID().uuidString)")
        defer { try? FileManager.default.removeItem(at: dir) }
        let log = SessionTranscript(folder: dir, name: "Baza: prod/1", address: "u@h:22", now: Date(timeIntervalSince1970: 0),
                                    fullScreenNote: "", endNote: { _ in "Koniec" })
        #expect(!FileManager.default.fileExists(atPath: dir.path))   // bez treści nie ma pliku
        #expect(log.url.lastPathComponent.hasSuffix(" Baza_ prod_1.log"))
        try log.append(Array("$ ls\r\nplik".utf8))
        log.close()
        try log.append(Array("po zamknięciu".utf8))
        let lines = try String(contentsOf: log.url, encoding: .utf8).components(separatedBy: "\n")
        #expect(lines[0].hasPrefix("Baza: prod/1 (u@h:22), 19"))
        #expect(Array(lines.dropFirst()) == ["", "$ ls", "plik", "", "Koniec", ""])
    }

    @Test func bladZapisuZglaszanyRaz() throws {
        let log = SessionTranscript(folder: URL(fileURLWithPath: "/dev/null/nie-da-sie"), name: "x", address: "", fullScreenNote: "", endNote: { _ in "" })
        #expect(throws: (any Error).self) { try log.append([65]) }
        try log.append([65])
    }
}
