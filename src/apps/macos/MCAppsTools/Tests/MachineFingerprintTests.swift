import Foundation

@main
struct MachineFingerprintTests {
    private struct BindingVector {
        let tenantId: String
        let hardwareId: String
        let expectedBinding: String
    }

    // Known-answer vectors copied verbatim from MCBackend/shared/tests/machineBinding.test.ts.
    private static let cppVectors: [BindingVector] = [
        BindingVector(
            tenantId: "tenant-a",
            hardwareId: "hw-1",
            expectedBinding: "45f8aecd7be7072b34bfc1e0ae5b32e464cdcc7cad4ca92086eb86e0a2e89c53"
        ),
        BindingVector(
            tenantId: "tenant-b",
            hardwareId: "hw-1",
            expectedBinding: "85f405476e30698764be8733e20550effc603846a6b669411245bbd2812e31ec"
        ),
        BindingVector(
            tenantId: "tenant-a",
            hardwareId: "hw-2",
            expectedBinding: "fc5e4ebe3665cdf52659ffc1af92450e21674d570af171922746f9a949255366"
        ),
        BindingVector(
            tenantId: "ab",
            hardwareId: "c",
            expectedBinding: "eebdb4eb474850d850d2e88d2c5c94bf1d4e513f1c8bd55d7429be5065882c23"
        ),
        BindingVector(
            tenantId: "a",
            hardwareId: "bc",
            expectedBinding: "bb510151b8e26682442556447b41aa2b99aee2e0cfce63f82309613afe361a67"
        ),
        BindingVector(
            tenantId: "colorequalizer-oss",
            hardwareId: "F1E2D3C4-B5A6-4788-9900-AABBCCDDEEFF",
            expectedBinding: "9bbe9754720e46f562605ec24d624ade48148d97d8af7034fea00c9192ae228d"
        ),
    ]

    private static func isLowercaseHex64(_ value: String) -> Bool {
        guard value.count == 64 else { return false }
        return value.unicodeScalars.allSatisfy { scalar in
            (scalar >= "0" && scalar <= "9") || (scalar >= "a" && scalar <= "f")
        }
    }

    private static func assert(_ condition: Bool, _ message: String) {
        if !condition {
            fputs("FAIL: \(message)\n", stderr)
            exit(1)
        }
    }

    static func main() {
        for vector in cppVectors {
            let actual = MachineFingerprint.machineBinding(
                for: vector.tenantId,
                rawHardwareId: vector.hardwareId
            )
            assert(
                actual == vector.expectedBinding,
                "machineBinding mismatch for (\(vector.tenantId), \(vector.hardwareId)): expected \(vector.expectedBinding), got \(actual)"
            )
            assert(isLowercaseHex64(actual), "machineBinding must be 64 lowercase hex chars: \(actual)")
        }

        let detA = MachineFingerprint.machineBinding(for: "tenant-a", rawHardwareId: "hw-1")
        let detB = MachineFingerprint.machineBinding(for: "tenant-a", rawHardwareId: "hw-1")
        assert(detA == detB, "machineBinding must be deterministic")

        let syntheticInput = "F1E2D3C4-B5A6-4788-9900-AABBCCDDEEFF"
        let syntheticHashed = MachineFingerprint.hashedFingerprint(from: syntheticInput)
        assert(isLowercaseHex64(syntheticHashed), "hashedFingerprint(from:) must be 64 lowercase hex chars")
        assert(syntheticHashed != syntheticInput, "hashedFingerprint(from:) must not equal raw input")
        assert(
            syntheticHashed == MachineFingerprint.hashedFingerprint(from: syntheticInput),
            "hashedFingerprint(from:) must be deterministic"
        )

        let rawLocal = MachineFingerprint.rawHardwareIdentifier()
        let liveHashed = MachineFingerprint.hashedFingerprint()
        assert(!rawLocal.isEmpty, "rawHardwareIdentifier() must be non-empty")
        assert(isLowercaseHex64(liveHashed), "hashedFingerprint() must be 64 lowercase hex chars")
        assert(liveHashed != rawLocal, "hashedFingerprint() must never return raw hardware identifier")
        assert(
            liveHashed == MachineFingerprint.hashedFingerprint(from: rawLocal),
            "hashedFingerprint() must equal hashedFingerprint(from: rawHardwareIdentifier())"
        )

        let liveBinding = MachineFingerprint.machineBinding(for: "colorequalizer-oss")
        assert(isLowercaseHex64(liveBinding), "machineBinding(for:) must be 64 lowercase hex chars")
        assert(
            liveBinding == MachineFingerprint.machineBinding(for: "colorequalizer-oss", rawHardwareId: rawLocal),
            "machineBinding(for:) must match machineBinding(for:rawHardwareId:) using rawHardwareIdentifier()"
        )

        print("PASS: \(cppVectors.count) canonical machineBinding vectors + hashedFingerprint checks passed.")
    }
}
