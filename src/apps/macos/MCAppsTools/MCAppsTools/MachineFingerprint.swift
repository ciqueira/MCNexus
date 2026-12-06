import CryptoKit
import Foundation
#if os(macOS)
import IOKit
#endif

struct MachineFingerprint {
    private static let machineBindingDomain = "nexkeyruntime-machine-v1"
    private static let machineBindingByteCount = 32

    /// Returns the raw local hardware identifier (`IOPlatformUUID` on macOS, or
    /// the persisted fallback UUID).
    ///
    /// Strictly local: used only for local encrypted store key derivation
    /// (so existing `.cache` / encrypted files are preserved) and as input to
    /// the one-way hash functions below. Must never be sent over the network
    /// or written to logs.
    nonisolated static func rawHardwareIdentifier() -> String {
        #if os(macOS)
        if let hardwareUUID = platformUUID() {
            return hardwareUUID
        }
        #endif
        return persistedFallbackUUID()
    }

    /// Lowercase 64-char hex SHA-256 of `rawHardwareIdentifier()`.
    nonisolated static func hashedFingerprint() -> String {
        hashedFingerprint(from: rawHardwareIdentifier())
    }

    /// Lowercase 64-char hex SHA-256 of the supplied raw hardware identifier.
    nonisolated static func hashedFingerprint(from rawHardwareId: String) -> String {
        let digest = SHA256.hash(data: Data(rawHardwareId.utf8))
        return lowercaseHex(digest)
    }

    /// Precomputed per-tenant machine binding: first 32 bytes of
    /// `SHA-512("nexkeyruntime-machine-v1|" + tenantId + "|" + rawHardwareId)`
    /// as lowercase 64-char hex, matching `libnexkeyruntime` and the backend.
    nonisolated static func machineBinding(for tenantId: String) -> String {
        machineBinding(for: tenantId, rawHardwareId: rawHardwareIdentifier())
    }

    /// Deterministic `machineBinding` calculation for a given tenant and raw
    /// hardware identifier.
    nonisolated static func machineBinding(for tenantId: String, rawHardwareId: String) -> String {
        let material = "\(machineBindingDomain)|\(tenantId)|\(rawHardwareId)"
        let digest = SHA512.hash(data: Data(material.utf8))
        return lowercaseHex(digest.prefix(machineBindingByteCount))
    }

    nonisolated private static func lowercaseHex<S: Sequence>(_ bytes: S) -> String where S.Element == UInt8 {
        bytes.map { String(format: "%02x", $0) }.joined()
    }

    #if os(macOS)
    nonisolated private static func platformUUID() -> String? {
        let service = IOServiceGetMatchingService(
            kIOMainPortDefault,
            IOServiceMatching("IOPlatformExpertDevice")
        )
        guard service != 0 else { return nil }
        defer { IOObjectRelease(service) }

        let key = kIOPlatformUUIDKey as CFString
        guard let uuid = IORegistryEntryCreateCFProperty(service, key, kCFAllocatorDefault, 0)?
            .takeRetainedValue() as? String else {
            return nil
        }
        return uuid
    }
    #endif

    nonisolated private static func persistedFallbackUUID() -> String {
        let key = "com.mcappstools.machine-fingerprint"
        if let existing = UserDefaults.standard.string(forKey: key) {
            return existing
        }
        let newUUID = UUID().uuidString
        UserDefaults.standard.set(newUUID, forKey: key)
        return newUUID
    }
}
