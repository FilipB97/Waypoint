import Foundation
import Security

/// Czy pobrana aktualizacja pochodzi od tego samego wydawcy co działająca aplikacja (odpowiednik
/// `Core/CodeSign` z wersji Windows). Certyfikat jest samopodpisany, więc nie pytamy macOS o zaufanie do
/// niego, tylko porównujemy go z certyfikatem, którym podpisana jest działająca aplikacja.
enum CodeIdentity {
    enum Verdict: Equatable {
        case match
        /// Działająca aplikacja ma podpis ad-hoc (build lokalny): nie ma z czym porównać.
        case currentUnsigned
        /// Podpis nie zgadza się z zawartością paczki albo go nie ma.
        case tampered
        /// Poprawny podpis, ale inny certyfikat albo ad-hoc.
        case different

        var acceptable: Bool { self == .match || self == .currentUnsigned }
    }

    static func check(_ app: URL) -> Verdict {
        var candidate: SecStaticCode?
        guard SecStaticCodeCreateWithPath(app as CFURL, SecCSFlags(), &candidate) == errSecSuccess, let candidate else { return .tampered }
        let flags = SecCSFlags(rawValue: kSecCSCheckAllArchitectures | kSecCSCheckNestedCode | kSecCSStrictValidate)
        guard SecStaticCodeCheckValidity(candidate, flags, nil) == errSecSuccess else { return .tampered }
        guard let current = running().flatMap(certificate) else { return .currentUnsigned }
        return certificate(candidate) == current ? .match : .different
    }

    private static func running() -> SecStaticCode? {
        var me: SecCode?
        guard SecCodeCopySelf(SecCSFlags(), &me) == errSecSuccess, let me else { return nil }
        var onDisk: SecStaticCode?
        guard SecCodeCopyStaticCode(me, SecCSFlags(), &onDisk) == errSecSuccess else { return nil }
        return onDisk
    }

    /// Certyfikat podpisującego; nil przy podpisie ad-hoc.
    private static func certificate(_ code: SecStaticCode) -> Data? {
        var info: CFDictionary?
        guard SecCodeCopySigningInformation(code, SecCSFlags(rawValue: kSecCSSigningInformation), &info) == errSecSuccess,
              let certs = (info as? [String: Any])?[kSecCodeInfoCertificates as String] as? [SecCertificate],
              let leaf = certs.first else { return nil }
        return SecCertificateCopyData(leaf) as Data
    }
}
