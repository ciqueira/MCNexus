import Foundation

enum OfflineWindowStatus: Equatable, Sendable {
    case normal
    case expiringSoon(remaining: TimeInterval)
    case expired
}

enum OfflineWindowStatusEvaluator {
    static let maxWarningLeadTime: TimeInterval = 3 * 86_400
    static let warningFraction: Double = 0.25
    static let oneDay: TimeInterval = 86_400

    static func evaluate(
        now: TimeInterval,
        syncAfter: Int64?,
        offlineValidUntil: Int64?,
        issuedAt: Int64?
    ) -> OfflineWindowStatus {
        guard let rawValidUntil = offlineValidUntil, rawValidUntil > 0 else {
            return .normal
        }

        let validUntil = TimeInterval(rawValidUntil)
        if now >= validUntil {
            return .expired
        }

        guard let rawSyncAfter = syncAfter, rawSyncAfter > 0 else {
            return .normal
        }

        if now <= TimeInterval(rawSyncAfter) {
            return .normal
        }

        let remaining = validUntil - now
        let threshold: TimeInterval
        if let rawIssuedAt = issuedAt,
           rawIssuedAt > 0,
           TimeInterval(rawIssuedAt) < validUntil {
            let totalWindow = validUntil - TimeInterval(rawIssuedAt)
            threshold = min(maxWarningLeadTime, totalWindow * warningFraction)
        } else {
            threshold = maxWarningLeadTime
        }

        if remaining <= threshold {
            return .expiringSoon(remaining: remaining)
        }

        return .normal
    }

    static func compactRemainingText(remaining: TimeInterval) -> String {
        if remaining < oneDay {
            return "<24h"
        }
        let days = max(1, Int(remaining / oneDay))
        return "\(days)d left"
    }

    static func cardBadgeText(remaining: TimeInterval) -> String {
        "Offline: \(compactRemainingText(remaining: remaining))"
    }

    static func notificationBody(productName: String, status: OfflineWindowStatus) -> String? {
        switch status {
        case .normal:
            return nil
        case .expiringSoon(let remaining):
            if remaining < oneDay {
                return "\(productName): less than 24 hours left in the offline window."
            }
            let days = max(1, Int(remaining / oneDay))
            if days == 1 {
                return "\(productName): 1 day left in the offline window."
            }
            return "\(productName): \(days) days left in the offline window."
        case .expired:
            return "\(productName): offline grace window ended."
        }
    }
}
