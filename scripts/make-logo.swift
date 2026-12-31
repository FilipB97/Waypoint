// Buduje wszystkie pliki logo z jednego mastera: logo-export/waypoint-logo.svg.
// Uruchom na Macu, z katalogu repo: swift scripts/make-logo.swift
//
// Ręcznie przenosi się tylko geometrię wklejoną w kod: src/RdpManager/Themes/Logo.xaml i site/index.html.
import AppKit

let master = try String(contentsOfFile: "logo-export/waypoint-logo.svg", encoding: .utf8)

func parts(_ pattern: String) -> String {
    let regex = try! NSRegularExpression(pattern: pattern, options: .dotMatchesLineSeparators)
    let found = regex.matches(in: master, range: NSRange(master.startIndex..., in: master))
    precondition(!found.isEmpty, "Brak w masterze: \(pattern)")
    return found.map { "  " + master[Range($0.range, in: master)!] }.joined(separator: "\n")
}

let defs = parts("<defs>.*</defs>")
let route = parts("<path.*?/>")
let points = parts("<circle.*?/>")
let mark = [defs, route, points].joined(separator: "\n")

func svg(_ body: String, viewBox: String = "0 0 512 512", size: Int? = nil) -> String {
    let dimensions = size.map { " width=\"\($0)\" height=\"\($0)\"" } ?? ""
    return "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"\(viewBox)\"\(dimensions)>\n\(body)\n</svg>\n"
}

func image(_ svg: String) -> NSImage { NSImage(data: Data(svg.utf8))! }

func render(_ svg: String, _ size: Int, shadow: NSShadow? = nil) -> NSBitmapImageRep {
    let bitmap = NSBitmapImageRep(
        bitmapDataPlanes: nil, pixelsWide: size, pixelsHigh: size, bitsPerSample: 8, samplesPerPixel: 4,
        hasAlpha: true, isPlanar: false, colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0
    )!.retagging(with: .sRGB)!
    NSGraphicsContext.current = NSGraphicsContext(bitmapImageRep: bitmap)
    shadow?.set()
    image(svg).draw(in: NSRect(x: 0, y: 0, width: size, height: size))
    return bitmap
}

func png(_ bitmap: NSBitmapImageRep) -> Data { bitmap.representation(using: .png, properties: [:])! }

func write(_ data: Data, _ path: String) { try! data.write(to: URL(fileURLWithPath: path)) }
func write(_ text: String, _ path: String) { write(Data(text.utf8), path) }

func bytes<T: FixedWidthInteger>(_ value: T) -> Data { withUnsafeBytes(of: value.littleEndian) { Data($0) } }

// Klatka BMP: nagłówek, piksele BGRA od dołu, pusta maska AND (przezroczystość niesie kanał alfa).
func bmpFrame(_ bitmap: NSBitmapImageRep) -> Data {
    let size = bitmap.pixelsWide
    var data = bytes(UInt32(40)) + bytes(Int32(size)) + bytes(Int32(size * 2)) + bytes(UInt16(1)) + bytes(UInt16(32))
    data += Data(count: 24)
    for y in (0..<size).reversed() {
        for x in 0..<size {
            let color = bitmap.colorAt(x: x, y: y)!
            for component in [color.blueComponent, color.greenComponent, color.redComponent, color.alphaComponent] {
                data.append(UInt8((component * 255).rounded()))
            }
        }
    }
    return data + Data(count: (size + 31) / 32 * 4 * size)
}

// Układ jak w scripts/make-icon.ps1: 16-64 px jako BMP, bo ikona w zasobniku Windows nie czyta małych
// klatek PNG; 128 i 256 px jako PNG.
func ico(_ svg: String) -> Data {
    let sizes = [16, 24, 32, 48, 64, 128, 256]
    let frames = sizes.map { $0 <= 64 ? bmpFrame(render(svg, $0)) : png(render(svg, $0)) }
    var data = bytes(UInt16(0)) + bytes(UInt16(1)) + bytes(UInt16(sizes.count))
    var offset = 6 + 16 * sizes.count
    for (size, frame) in zip(sizes, frames) {
        data += [UInt8(size % 256), UInt8(size % 256), 0, 0]
        data += bytes(UInt16(1)) + bytes(UInt16(32)) + bytes(UInt32(frame.count)) + bytes(UInt32(offset))
        offset += frame.count
    }
    return frames.reduce(data, +)
}

// logo-export: kafel, znak bez tła, znak na jasne i ciemne tło.
let markBox = "41 42 430 430"
let glyph = svg(mark, viewBox: markBox)
let onLight = glyph.replacingOccurrences(of: "#FFFFFF", with: "#0F1117").replacingOccurrences(of: "#A9C4FF", with: "#5B8CFF")

write(master, "logo-export/waypoint-icon-tile.svg")
write(glyph, "logo-export/waypoint-glyph.svg")
write(glyph, "logo-export/waypoint-mark-on-dark.svg")
write(onLight, "logo-export/waypoint-mark-on-light.svg")
for size in [16, 32, 48, 64, 128, 256, 512] {
    write(png(render(master, size)), "logo-export/icon/waypoint-\(size).png")
    write(png(render(glyph, size)), "logo-export/glyph/waypoint-glyph-\(size).png")
}
for size in [256, 512] {
    write(png(render(glyph, size)), "logo-export/waypoint-mark-on-dark-\(size).png")
    write(png(render(onLight, size)), "logo-export/waypoint-mark-on-light-\(size).png")
}
write(ico(master), "logo-export/waypoint.ico")
write(ico(glyph), "logo-export/waypoint-glyph.ico")

// Windows
write(png(render(master, 256)), "scripts/waypoint-icon.png")
write(ico(master), "src/RdpManager/Assets/app.ico")

// macOS 14 i 15: kafel 824 px na płótnie 1024 (siatka ikon Apple, margines na cień).
// Cień dokłada render, bo macOS pomija filtry SVG.
let appIcon = svg("""
  <defs>
    <linearGradient id="sheen" x1="0" y1="0" x2="0" y2="512" gradientUnits="userSpaceOnUse">
      <stop offset="0" stop-color="#FFFFFF" stop-opacity="0.07"/>
      <stop offset="0.5" stop-color="#FFFFFF" stop-opacity="0"/>
    </linearGradient>
  </defs>
  <g transform="translate(100 100) scale(1.609375)">
  <rect width="512" height="512" rx="114" fill="#0F1117"/>
  <rect width="512" height="512" rx="114" fill="url(#sheen)"/>
\(mark)
  </g>
""", viewBox: "0 0 1024 1024", size: 1024)
let shadow = NSShadow()
shadow.shadowOffset = NSSize(width: 0, height: -10)
shadow.shadowBlurRadius = 28
shadow.shadowColor = NSColor.black.withAlphaComponent(0.35)
write(appIcon, "mac/Resources/AppIcon.svg")
write(png(render(appIcon, 1024, shadow: shadow)), "mac/Resources/AppIcon-1024.png")

// macOS 26+: warstwy ikony (tło i szkło opisuje AppIcon.icon/icon.json).
write(svg(defs + "\n" + route, size: 1024), "mac/Resources/AppIcon.icon/Assets/route.svg")
write(svg(points, size: 1024), "mac/Resources/AppIcon.icon/Assets/points.svg")

// Pasek menu: jeden kolor, więc linia jest cieńsza i kończy się przed mniejszą kropką celu, żeby było ją widać.
let split = route.replacingOccurrences(of: "L256 352", with: "L220 258 M292 258")
precondition(split != route, "Zmieniona trasa w masterze: popraw przerwę przy kropce celu")
let menuBar = svg((split + "\n" + points)
    .replacingOccurrences(of: "stroke-width=\"50\"", with: "stroke-width=\"40\"")
    .replacingOccurrences(of: "r=\"40\" fill=\"#FFFFFF\"", with: "r=\"34\" fill=\"#000000\"")
    .replacingOccurrences(of: "#A9C4FF", with: "#000000")
    .replacingOccurrences(of: "url(#g)", with: "#000000"), viewBox: "31 32 450 450")
var page = CGRect(x: 0, y: 0, width: 18, height: 18)
let pdf = CGContext(URL(fileURLWithPath: "mac/Resources/MenuBarIconTemplate.pdf") as CFURL, mediaBox: &page, nil)!
pdf.beginPDFPage(nil)
NSGraphicsContext.current = NSGraphicsContext(cgContext: pdf, flipped: false)
image(menuBar).draw(in: page)
pdf.endPDFPage()
pdf.closePDF()
