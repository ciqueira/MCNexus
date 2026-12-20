import CryptoKit
import Foundation
import UserNotifications
#if os(macOS)
import AppKit
#endif

enum NotificationKind: String, Sendable {
    case offlineGraceWarning
    case releaseUpdate
    case sdkNotice
}

enum OfflineNotificationStage: String, Codable, Hashable, Sendable, CaseIterable {
    case warning
    case finalWarning
    case expired
}

struct OfflineNotificationLedger {
    private struct Entry: Codable {
        var offlineValidUntil: Int64
        var sentStages: Set<OfflineNotificationStage>
    }

    static let legacyKeyPrefix = "mcnexus.notifications.offlineWindow.v1."
    static let keyPrefix = "mcnexus.notifications.offlineWindow.v2."
    static let renewalDriftToleranceSeconds: Int64 = 60

    private let userDefaults: UserDefaults

    init(userDefaults: UserDefaults = .standard) {
        self.userDefaults = userDefaults
    }

    static func hashedLicenseIdentifier(tenantId: String?, rawKey: String?, fallbackId: UUID) -> String {
        let trimmedTenant = tenantId?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        let tenant = trimmedTenant.isEmpty ? "default" : trimmedTenant
        let trimmedKey = rawKey?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""

        if !trimmedKey.isEmpty {
            let material = "\(tenant)|\(trimmedKey)"
            let digest = SHA256.hash(data: Data(material.utf8))
            let hex = digest.map { String(format: "%02x", $0) }.joined()
            return "\(tenant)|\(hex)"
        }

        return "\(tenant)|\(fallbackId.uuidString.lowercased())"
    }

    func purgeLegacyPlaintextKeys() {
        for key in userDefaults.dictionaryRepresentation().keys where key.hasPrefix(Self.legacyKeyPrefix) {
            userDefaults.removeObject(forKey: key)
        }
    }

    func recordedValidUntil(for licenseIdentifier: String) -> Int64? {
        loadEntry(for: licenseIdentifier)?.offlineValidUntil
    }

    func stageToNotify(
        for licenseIdentifier: String,
        offlineValidUntil: Int64,
        status: OfflineWindowStatus
    ) -> OfflineNotificationStage? {
        guard offlineValidUntil > 0 else { return nil }

        if let existing = loadEntry(for: licenseIdentifier),
           abs(offlineValidUntil - existing.offlineValidUntil) > Self.renewalDriftToleranceSeconds {
            clearState(for: licenseIdentifier)
        }

        let targetStage: OfflineNotificationStage
        switch status {
        case .normal:
            return nil
        case .expiringSoon(let remaining):
            targetStage = remaining < OfflineWindowStatusEvaluator.oneDay ? .finalWarning : .warning
        case .expired:
            targetStage = .expired
        }

        if let current = loadEntry(for: licenseIdentifier),
           abs(offlineValidUntil - current.offlineValidUntil) <= Self.renewalDriftToleranceSeconds,
           current.sentStages.contains(targetStage) {
            return nil
        }

        return targetStage
    }

    func markNotified(
        for licenseIdentifier: String,
        offlineValidUntil: Int64,
        stage: OfflineNotificationStage
    ) {
        guard offlineValidUntil > 0 else { return }

        var entry: Entry
        if let existing = loadEntry(for: licenseIdentifier),
           abs(offlineValidUntil - existing.offlineValidUntil) <= Self.renewalDriftToleranceSeconds {
            entry = existing
        } else {
            entry = Entry(offlineValidUntil: offlineValidUntil, sentStages: [])
        }
        entry.sentStages.insert(stage)
        saveEntry(entry, for: licenseIdentifier)
    }

    func clearState(for licenseIdentifier: String) {
        userDefaults.removeObject(forKey: storageKey(for: licenseIdentifier))
    }

    private func storageKey(for licenseIdentifier: String) -> String {
        "\(Self.keyPrefix)\(licenseIdentifier)"
    }

    private func loadEntry(for licenseIdentifier: String) -> Entry? {
        guard let data = userDefaults.data(forKey: storageKey(for: licenseIdentifier)) else {
            return nil
        }
        return try? JSONDecoder().decode(Entry.self, from: data)
    }

    private func saveEntry(_ entry: Entry, for licenseIdentifier: String) {
        guard let data = try? JSONEncoder().encode(entry) else { return }
        userDefaults.set(data, forKey: storageKey(for: licenseIdentifier))
    }
}

#if os(macOS)
@MainActor
final class AppNotificationService: NSObject, UNUserNotificationCenterDelegate {
    static let shared = AppNotificationService()
    private static let expiredFallbackValidUntilSentinel: Int64 = 1

    private let ledger: OfflineNotificationLedger
    private var didConfigureDelegate = false
    private var didRequestAuthorization = false
    private var authorizationTask: Task<Bool, Never>?
    private var inFlightIdentifiers: Set<String> = []
    private var generationByLicense: [String: UInt64] = [:]

    var openMainWindowHandler: (@MainActor () -> Void)?

    private var isSupportedBundle: Bool {
        Bundle.main.bundleIdentifier != nil
    }

    init(ledger: OfflineNotificationLedger? = nil) {
        self.ledger = ledger ?? OfflineNotificationLedger()
        super.init()
    }

    func configure() {
        ledger.purgeLegacyPlaintextKeys()
        guard isSupportedBundle, !didConfigureDelegate else { return }
        UNUserNotificationCenter.current().delegate = self
        didConfigureDelegate = true
    }

    func requestAuthorizationIfNeeded(hasActiveLicense: Bool) {
        guard hasActiveLicense, isSupportedBundle, !didRequestAuthorization else { return }
        didRequestAuthorization = true
        authorizationTask = Task {
            (try? await UNUserNotificationCenter.current().requestAuthorization(options: [.alert, .sound])) ?? false
        }
    }

    func evaluateOfflineWindowNotification(
        licenseIdentifier: String,
        productName: String,
        offlineValidUntil: Int64?,
        status: OfflineWindowStatus
    ) {
        if status == .normal {
            if let validUntil = offlineValidUntil, validUntil > 0 {
                generationByLicense[licenseIdentifier, default: 0] += 1
                clearDeliveredNotifications(for: licenseIdentifier, validUntil: validUntil)
                ledger.clearState(for: licenseIdentifier)
            }
            return
        }

        let effectiveValidUntil: Int64
        if let validUntil = offlineValidUntil, validUntil > 0 {
            effectiveValidUntil = validUntil
        } else if status == .expired {
            effectiveValidUntil = Self.expiredFallbackValidUntilSentinel
        } else {
            return
        }

        guard let stage = ledger.stageToNotify(
            for: licenseIdentifier,
            offlineValidUntil: effectiveValidUntil,
            status: status
        ) else {
            return
        }
        guard let body = OfflineWindowStatusEvaluator.notificationBody(
            productName: productName,
            status: status
        ) else {
            return
        }

        let title: String
        switch stage {
        case .warning, .finalWarning:
            title = "MCNexus \u{2014} Offline window expiring soon"
        case .expired:
            title = "MCNexus \u{2014} Offline window expired"
        }

        let content = UNMutableNotificationContent()
        content.title = title
        content.body = body
        content.sound = .default
        content.userInfo = ["kind": NotificationKind.offlineGraceWarning.rawValue]

        guard isSupportedBundle else { return }

        let identifier = notificationIdentifier(
            licenseIdentifier: licenseIdentifier,
            validUntil: effectiveValidUntil,
            stage: stage
        )
        guard !inFlightIdentifiers.contains(identifier) else { return }
        inFlightIdentifiers.insert(identifier)
        let expectedGeneration = generationByLicense[licenseIdentifier, default: 0]

        Task { @MainActor [weak self] in
            guard let self else { return }
            defer { self.inFlightIdentifiers.remove(identifier) }

            _ = await self.authorizationTask?.value
            guard self.generationByLicense[licenseIdentifier, default: 0] == expectedGeneration else {
                return
            }

            let center = UNUserNotificationCenter.current()
            let settings = await center.notificationSettings()
            guard self.generationByLicense[licenseIdentifier, default: 0] == expectedGeneration,
                  settings.authorizationStatus == .authorized
                    || settings.authorizationStatus == .provisional else {
                return
            }

            let request = UNNotificationRequest(identifier: identifier, content: content, trigger: nil)
            do {
                try await center.add(request)
                guard self.generationByLicense[licenseIdentifier, default: 0] == expectedGeneration else {
                    center.removeDeliveredNotifications(withIdentifiers: [identifier])
                    center.removePendingNotificationRequests(withIdentifiers: [identifier])
                    return
                }
                self.ledger.markNotified(
                    for: licenseIdentifier,
                    offlineValidUntil: effectiveValidUntil,
                    stage: stage
                )
            } catch {
                // Silent failure when notification delivery is unavailable or denied.
            }
        }
    }

    func removeLicense(licenseIdentifier: String) {
        generationByLicense[licenseIdentifier, default: 0] += 1
        let recorded = ledger.recordedValidUntil(for: licenseIdentifier)
        ledger.clearState(for: licenseIdentifier)
        clearDeliveredNotifications(for: licenseIdentifier, validUntil: recorded)
    }

    func clearDeliveredNotifications(for licenseIdentifier: String, validUntil: Int64? = nil) {
        guard isSupportedBundle else { return }

        var candidateValidUntils = Set<Int64>([Self.expiredFallbackValidUntilSentinel])
        if let validUntil, validUntil > 0 {
            candidateValidUntils.insert(validUntil)
        }
        if let recorded = ledger.recordedValidUntil(for: licenseIdentifier), recorded > 0 {
            candidateValidUntils.insert(recorded)
        }

        var identifiers: [String] = []
        for candidate in candidateValidUntils {
            for stage in OfflineNotificationStage.allCases {
                identifiers.append(notificationIdentifier(
                    licenseIdentifier: licenseIdentifier,
                    validUntil: candidate,
                    stage: stage
                ))
            }
        }

        let center = UNUserNotificationCenter.current()
        center.removeDeliveredNotifications(withIdentifiers: identifiers)
        center.removePendingNotificationRequests(withIdentifiers: identifiers)

        let prefix = "\(NotificationKind.offlineGraceWarning.rawValue).\(licenseIdentifier)."
        let expectedGeneration = generationByLicense[licenseIdentifier, default: 0]
        Task { @MainActor [weak self] in
            guard let self else { return }
            let delivered = await center.deliveredNotifications()
            let matchingDelivered = delivered
                .map { $0.request.identifier }
                .filter { $0.hasPrefix(prefix) }
            if !matchingDelivered.isEmpty,
               self.generationByLicense[licenseIdentifier, default: 0] == expectedGeneration {
                center.removeDeliveredNotifications(withIdentifiers: matchingDelivered)
            }

            let pending = await center.pendingNotificationRequests()
            let matchingPending = pending
                .map { $0.identifier }
                .filter { $0.hasPrefix(prefix) }
            if !matchingPending.isEmpty,
               self.generationByLicense[licenseIdentifier, default: 0] == expectedGeneration {
                center.removePendingNotificationRequests(withIdentifiers: matchingPending)
            }
        }
    }

    private func notificationIdentifier(
        licenseIdentifier: String,
        validUntil: Int64,
        stage: OfflineNotificationStage
    ) -> String {
        "\(NotificationKind.offlineGraceWarning.rawValue).\(licenseIdentifier).\(validUntil).\(stage.rawValue)"
    }

    nonisolated func userNotificationCenter(
        _ center: UNUserNotificationCenter,
        willPresent notification: UNNotification,
        withCompletionHandler completionHandler: @escaping (UNNotificationPresentationOptions) -> Void
    ) {
        completionHandler([.banner, .sound])
    }

    nonisolated func userNotificationCenter(
        _ center: UNUserNotificationCenter,
        didReceive response: UNNotificationResponse,
        withCompletionHandler completionHandler: @escaping () -> Void
    ) {
        Task { @MainActor [weak self] in
            if let openHandler = self?.openMainWindowHandler {
                openHandler()
            } else {
                NSApp.activate()
                if let window = NSApp.windows.first(where: { $0.canBecomeMain && !$0.className.contains("StatusBar") }) {
                    if window.isMiniaturized {
                        window.deminiaturize(nil)
                    }
                    window.makeKeyAndOrderFront(nil)
                } else if let url = URL(string: "mcnexus://open") {
                    NSWorkspace.shared.open(url)
                }
            }
            completionHandler()
        }
    }
}
#endif
