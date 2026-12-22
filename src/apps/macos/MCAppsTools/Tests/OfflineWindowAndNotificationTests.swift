import Foundation

@main
struct OfflineWindowAndNotificationTests {
    private static let hour: TimeInterval = 3_600
    private static let day: TimeInterval = 86_400

    private static func assert(_ condition: Bool, _ message: String) {
        if !condition {
            fputs("FAIL: \(message)\n", stderr)
            exit(1)
        }
    }

    private static func testOnlineNormalDoesNotWarn() {
        let issuedAt: Int64 = 1_700_000_000
        let syncAfter = issuedAt + Int64(28 * day)
        let validUntil = issuedAt + Int64(30 * day)

        // Even 1 hour before offlineValidUntil, if now <= syncAfter (online normal), must remain .normal
        let statusAtSyncBoundary = OfflineWindowStatusEvaluator.evaluate(
            now: TimeInterval(syncAfter),
            syncAfter: syncAfter,
            offlineValidUntil: validUntil,
            issuedAt: issuedAt
        )
        assert(statusAtSyncBoundary == .normal, "Expected .normal at now == syncAfter, got \(statusAtSyncBoundary)")

        let statusBeforeSync = OfflineWindowStatusEvaluator.evaluate(
            now: TimeInterval(syncAfter) - hour,
            syncAfter: syncAfter,
            offlineValidUntil: validUntil,
            issuedAt: issuedAt
        )
        assert(statusBeforeSync == .normal, "Expected .normal before syncAfter, got \(statusBeforeSync)")
    }

    private static func testThirtyDayWindowTransitions() {
        let issuedAt: Int64 = 1_700_000_000
        let syncAfter = issuedAt + Int64(1 * day)
        let validUntil = issuedAt + Int64(30 * day)

        // 5 days left -> .normal (threshold = min(3d, 7.5d) = 3d)
        let status5d = OfflineWindowStatusEvaluator.evaluate(
            now: TimeInterval(validUntil) - (5 * day),
            syncAfter: syncAfter,
            offlineValidUntil: validUntil,
            issuedAt: issuedAt
        )
        assert(status5d == .normal, "30d window with 5d remaining must be .normal, got \(status5d)")

        // 3 days left -> .expiringSoon
        let status3d = OfflineWindowStatusEvaluator.evaluate(
            now: TimeInterval(validUntil) - (3 * day),
            syncAfter: syncAfter,
            offlineValidUntil: validUntil,
            issuedAt: issuedAt
        )
        assert(status3d == .expiringSoon(remaining: 3 * day), "30d window with 3d remaining must be .expiringSoon, got \(status3d)")

        // 12 hours left -> .expiringSoon
        let status12h = OfflineWindowStatusEvaluator.evaluate(
            now: TimeInterval(validUntil) - (12 * hour),
            syncAfter: syncAfter,
            offlineValidUntil: validUntil,
            issuedAt: issuedAt
        )
        assert(status12h == .expiringSoon(remaining: 12 * hour), "30d window with 12h remaining must be .expiringSoon, got \(status12h)")

        // At exact boundary -> .expired
        let statusExact = OfflineWindowStatusEvaluator.evaluate(
            now: TimeInterval(validUntil),
            syncAfter: syncAfter,
            offlineValidUntil: validUntil,
            issuedAt: issuedAt
        )
        assert(statusExact == .expired, "Expected .expired at now == offlineValidUntil, got \(statusExact)")

        // Past boundary -> .expired
        let statusPast = OfflineWindowStatusEvaluator.evaluate(
            now: TimeInterval(validUntil) + hour,
            syncAfter: syncAfter,
            offlineValidUntil: validUntil,
            issuedAt: issuedAt
        )
        assert(statusPast == .expired, "Expected .expired after offlineValidUntil, got \(statusPast)")
    }

    private static func testShortSevenDayWindowDynamicThreshold() {
        let issuedAt: Int64 = 1_700_000_000
        let syncAfter = issuedAt + Int64(1 * day)
        let validUntil = issuedAt + Int64(7 * day)
        // 25% of 7 days = 42 hours

        // 50 hours remaining > 42h -> .normal
        let status50h = OfflineWindowStatusEvaluator.evaluate(
            now: TimeInterval(validUntil) - (50 * hour),
            syncAfter: syncAfter,
            offlineValidUntil: validUntil,
            issuedAt: issuedAt
        )
        assert(status50h == .normal, "7d window with 50h remaining must be .normal, got \(status50h)")

        // 36 hours remaining <= 42h -> .expiringSoon
        let status36h = OfflineWindowStatusEvaluator.evaluate(
            now: TimeInterval(validUntil) - (36 * hour),
            syncAfter: syncAfter,
            offlineValidUntil: validUntil,
            issuedAt: issuedAt
        )
        assert(status36h == .expiringSoon(remaining: 36 * hour), "7d window with 36h remaining must be .expiringSoon, got \(status36h)")
    }

    private static func testLong365DayWindowCap() {
        let issuedAt: Int64 = 1_700_000_000
        let syncAfter = issuedAt + Int64(1 * day)
        let validUntil = issuedAt + Int64(365 * day)
        // 25% of 365d = 91.25d, capped at 3 days

        // 10 days remaining -> .normal
        let status10d = OfflineWindowStatusEvaluator.evaluate(
            now: TimeInterval(validUntil) - (10 * day),
            syncAfter: syncAfter,
            offlineValidUntil: validUntil,
            issuedAt: issuedAt
        )
        assert(status10d == .normal, "365d window with 10d remaining must be .normal, got \(status10d)")

        // 2 days remaining -> .expiringSoon
        let status2d = OfflineWindowStatusEvaluator.evaluate(
            now: TimeInterval(validUntil) - (2 * day),
            syncAfter: syncAfter,
            offlineValidUntil: validUntil,
            issuedAt: issuedAt
        )
        assert(status2d == .expiringSoon(remaining: 2 * day), "365d window with 2d remaining must be .expiringSoon, got \(status2d)")
    }

    private static func testMissingIssuedAtFallbackUsesThreeDayCap() {
        let syncAfter: Int64 = 1_700_000_000
        let validUntil = syncAfter + Int64(10 * day)

        let status4d = OfflineWindowStatusEvaluator.evaluate(
            now: TimeInterval(validUntil) - (4 * day),
            syncAfter: syncAfter,
            offlineValidUntil: validUntil,
            issuedAt: nil
        )
        assert(status4d == .normal, "Missing issuedAt with 4d remaining must be .normal, got \(status4d)")

        let status3d = OfflineWindowStatusEvaluator.evaluate(
            now: TimeInterval(validUntil) - (3 * day),
            syncAfter: syncAfter,
            offlineValidUntil: validUntil,
            issuedAt: nil
        )
        assert(status3d == .expiringSoon(remaining: 3 * day), "Missing issuedAt with 3d remaining must be .expiringSoon, got \(status3d)")
    }

    private static func testFormattingCopy() {
        assert(
            OfflineWindowStatusEvaluator.compactRemainingText(remaining: 12 * hour) == "<24h",
            "Compact <24h mismatch"
        )
        assert(
            OfflineWindowStatusEvaluator.compactRemainingText(remaining: 2 * day) == "2d left",
            "Compact 2d left mismatch"
        )
        assert(
            OfflineWindowStatusEvaluator.cardBadgeText(remaining: 12 * hour) == "Offline: <24h",
            "Card badge <24h mismatch"
        )
        assert(
            OfflineWindowStatusEvaluator.cardBadgeText(remaining: 3 * day) == "Offline: 3d left",
            "Card badge 3d mismatch"
        )
        assert(
            OfflineWindowStatusEvaluator.notificationBody(productName: "ColorEqualizer", status: .expiringSoon(remaining: 12 * hour))
                == "ColorEqualizer: less than 24 hours left in the offline window.",
            "Notification body <24h mismatch"
        )
        assert(
            OfflineWindowStatusEvaluator.notificationBody(productName: "ColorEqualizer", status: .expiringSoon(remaining: 1 * day))
                == "ColorEqualizer: 1 day left in the offline window.",
            "Notification body 1 day singular mismatch"
        )
        assert(
            OfflineWindowStatusEvaluator.notificationBody(productName: "ColorEqualizer", status: .expiringSoon(remaining: 3 * day))
                == "ColorEqualizer: 3 days left in the offline window.",
            "Notification body 3 days plural mismatch"
        )
        assert(
            OfflineWindowStatusEvaluator.notificationBody(productName: "ColorEqualizer", status: .expired)
                == "ColorEqualizer: offline grace window ended.",
            "Notification body expired mismatch"
        )
    }

    private static func testNotificationLedgerAntiSpamAndReset() {
        let suiteName = "com.mcnexus.tests.offlineNotification.\(UUID().uuidString)"
        guard let defaults = UserDefaults(suiteName: suiteName) else {
            assert(false, "Failed to create isolated UserDefaults suite")
            return
        }
        defer {
            defaults.removePersistentDomain(forName: suiteName)
        }

        let licenseId = OfflineNotificationLedger.hashedLicenseIdentifier(
            tenantId: "tenant-1",
            rawKey: "KEY-ABCD-1234",
            fallbackId: UUID()
        )
        assert(!licenseId.contains("KEY-ABCD-1234"), "hashedLicenseIdentifier must never expose raw key")
        assert(
            licenseId == OfflineNotificationLedger.hashedLicenseIdentifier(
                tenantId: "tenant-1",
                rawKey: "KEY-ABCD-1234",
                fallbackId: UUID()
            ),
            "hashedLicenseIdentifier must be deterministic"
        )
        let validUntil1: Int64 = 1_702_592_000

        let ledger1 = OfflineNotificationLedger(userDefaults: defaults)

        // Stage 1: warning (e.g. 2 days left)
        let firstStage = ledger1.stageToNotify(
            for: licenseId,
            offlineValidUntil: validUntil1,
            status: .expiringSoon(remaining: 2 * day)
        )
        assert(firstStage == .warning, "First expiringSoon (>=24h) should trigger .warning")
        ledger1.markNotified(for: licenseId, offlineValidUntil: validUntil1, stage: .warning)

        // Simulate app restart with a new ledger instance backed by the same persisted defaults
        let ledgerAfterRestart = OfflineNotificationLedger(userDefaults: defaults)
        assert(ledgerAfterRestart.recordedValidUntil(for: licenseId) == validUntil1, "recordedValidUntil mismatch")
        let repeatedStage1 = ledgerAfterRestart.stageToNotify(
            for: licenseId,
            offlineValidUntil: validUntil1,
            status: .expiringSoon(remaining: 2 * day)
        )
        assert(repeatedStage1 == nil, "Restart must not re-send Stage 1 for the same offlineValidUntil")

        // Bidirectional drift tolerance <= 60s must not reset anti-spam
        let driftedForward = ledgerAfterRestart.stageToNotify(
            for: licenseId,
            offlineValidUntil: validUntil1 + 30,
            status: .expiringSoon(remaining: 2 * day)
        )
        assert(driftedForward == nil, "Small positive drift <= 60s must not reset Stage 1")
        let driftedBackward = ledgerAfterRestart.stageToNotify(
            for: licenseId,
            offlineValidUntil: validUntil1 - 30,
            status: .expiringSoon(remaining: 2 * day)
        )
        assert(driftedBackward == nil, "Small negative drift <= 60s must not reset Stage 1")

        // Stage 2: drops below 24h -> triggers .finalWarning once
        let stage2 = ledgerAfterRestart.stageToNotify(
            for: licenseId,
            offlineValidUntil: validUntil1,
            status: .expiringSoon(remaining: 12 * hour)
        )
        assert(stage2 == .finalWarning, "Dropping below 24h must trigger .finalWarning")
        ledgerAfterRestart.markNotified(for: licenseId, offlineValidUntil: validUntil1, stage: .finalWarning)

        let repeatedStage2 = ledgerAfterRestart.stageToNotify(
            for: licenseId,
            offlineValidUntil: validUntil1,
            status: .expiringSoon(remaining: 6 * hour)
        )
        assert(repeatedStage2 == nil, "Must not re-send Stage 2 for the same offlineValidUntil")

        // Expired stage: triggers once
        let expiredStage = ledgerAfterRestart.stageToNotify(
            for: licenseId,
            offlineValidUntil: validUntil1,
            status: .expired
        )
        assert(expiredStage == .expired, "Entering .expired must trigger .expired once")
        ledgerAfterRestart.markNotified(for: licenseId, offlineValidUntil: validUntil1, stage: .expired)

        let repeatedExpired = ledgerAfterRestart.stageToNotify(
            for: licenseId,
            offlineValidUntil: validUntil1,
            status: .expired
        )
        assert(repeatedExpired == nil, "Must not re-send .expired for the same offlineValidUntil")

        // Renewal advances offlineValidUntil -> automatically resets persisted state
        let validUntil2 = validUntil1 + Int64(30 * day)
        let normalAfterRenewal = ledgerAfterRestart.stageToNotify(
            for: licenseId,
            offlineValidUntil: validUntil2,
            status: .normal
        )
        assert(normalAfterRenewal == nil, "Normal state after renewal must not notify")

        // Later, in the new window, Stage 1 can fire again
        let newWindowStage1 = ledgerAfterRestart.stageToNotify(
            for: licenseId,
            offlineValidUntil: validUntil2,
            status: .expiringSoon(remaining: 2 * day)
        )
        assert(newWindowStage1 == .warning, "New offlineValidUntil after renewal must allow Stage 1 again")

        // Legacy plaintext v1 keys are purged while v2 keys remain intact
        ledgerAfterRestart.markNotified(for: licenseId, offlineValidUntil: validUntil2, stage: .warning)
        let legacyKey = "\(OfflineNotificationLedger.legacyKeyPrefix)tenant-1|RAW-SECRET-KEY"
        defaults.set(Data([1, 2, 3]), forKey: legacyKey)
        ledgerAfterRestart.purgeLegacyPlaintextKeys()
        assert(defaults.object(forKey: legacyKey) == nil, "Legacy v1 plaintext key must be purged")
        assert(ledgerAfterRestart.recordedValidUntil(for: licenseId) == validUntil2, "v2 ledger entry must survive legacy purge")

        // clearState removes persisted state
        ledgerAfterRestart.clearState(for: licenseId)
        assert(ledgerAfterRestart.recordedValidUntil(for: licenseId) == nil, "clearState must remove persisted entry")
    }

    @MainActor
    private static func testNormalStatusClearsLedgerWhenValidUntilIsNil() {
        let suiteName = "com.mcnexus.tests.offlineNotification.normalClear.\(UUID().uuidString)"
        guard let defaults = UserDefaults(suiteName: suiteName) else {
            assert(false, "Failed to create isolated UserDefaults suite")
            return
        }
        defer {
            defaults.removePersistentDomain(forName: suiteName)
        }

        let licenseId = OfflineNotificationLedger.hashedLicenseIdentifier(
            tenantId: "tenant-1",
            rawKey: "KEY-CLEAR-NIL",
            fallbackId: UUID()
        )
        let ledger = OfflineNotificationLedger(userDefaults: defaults)
        let service = AppNotificationService(ledger: ledger)

        ledger.markNotified(for: licenseId, offlineValidUntil: 1_702_592_000, stage: .warning)
        assert(ledger.recordedValidUntil(for: licenseId) == 1_702_592_000, "Expected seeded ledger entry")

        service.evaluateOfflineWindowNotification(
            licenseIdentifier: licenseId,
            productName: "ColorEqualizer",
            offlineValidUntil: nil,
            status: .normal
        )
        assert(ledger.recordedValidUntil(for: licenseId) == nil, "Normal status with nil offlineValidUntil must clear ledger")

        ledger.markNotified(for: licenseId, offlineValidUntil: 1_702_592_000, stage: .finalWarning)
        service.evaluateOfflineWindowNotification(
            licenseIdentifier: licenseId,
            productName: "ColorEqualizer",
            offlineValidUntil: 0,
            status: .normal
        )
        assert(ledger.recordedValidUntil(for: licenseId) == nil, "Normal status with zero offlineValidUntil must clear ledger")
    }

    static func main() {
        testOnlineNormalDoesNotWarn()
        testThirtyDayWindowTransitions()
        testShortSevenDayWindowDynamicThreshold()
        testLong365DayWindowCap()
        testMissingIssuedAtFallbackUsesThreeDayCap()
        testFormattingCopy()
        testNotificationLedgerAntiSpamAndReset()
        MainActor.assumeIsolated {
            testNormalStatusClearsLedgerWhenValidUntilIsNil()
        }
        print("PASS: OfflineWindowAndNotificationTests (all assertions passed)")
    }
}
