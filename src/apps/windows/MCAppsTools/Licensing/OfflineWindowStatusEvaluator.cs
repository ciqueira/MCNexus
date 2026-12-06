using System;

namespace MCAppsTools
{
    public enum OfflineWindowStatusKind
    {
        Normal,
        ExpiringSoon,
        Expired
    }

    public readonly record struct OfflineWindowStatus(
        OfflineWindowStatusKind Kind,
        double RemainingSeconds)
    {
        public static OfflineWindowStatus Normal => new(OfflineWindowStatusKind.Normal, 0);
        public static OfflineWindowStatus Expired => new(OfflineWindowStatusKind.Expired, 0);
        public static OfflineWindowStatus ExpiringSoon(double remainingSeconds) =>
            new(OfflineWindowStatusKind.ExpiringSoon, remainingSeconds);
    }

    public static class OfflineWindowStatusEvaluator
    {
        public const double MaxWarningLeadTimeSeconds = 3d * 86_400d;
        public const double WarningFraction = 0.25d;
        public const double OneDaySeconds = 86_400d;

        public static OfflineWindowStatus Evaluate(
            double nowUnixSeconds,
            long? syncAfter,
            long? offlineValidUntil,
            long? issuedAt)
        {
            if (!offlineValidUntil.HasValue || offlineValidUntil.Value <= 0)
            {
                return OfflineWindowStatus.Normal;
            }

            double validUntil = offlineValidUntil.Value;
            if (nowUnixSeconds >= validUntil)
            {
                return OfflineWindowStatus.Expired;
            }

            if (!syncAfter.HasValue || syncAfter.Value <= 0)
            {
                return OfflineWindowStatus.Normal;
            }

            if (nowUnixSeconds <= syncAfter.Value)
            {
                return OfflineWindowStatus.Normal;
            }

            var remaining = validUntil - nowUnixSeconds;
            double threshold;
            if (issuedAt.HasValue && issuedAt.Value > 0 && issuedAt.Value < validUntil)
            {
                var totalWindow = validUntil - issuedAt.Value;
                threshold = Math.Min(MaxWarningLeadTimeSeconds, totalWindow * WarningFraction);
            }
            else
            {
                threshold = MaxWarningLeadTimeSeconds;
            }

            return remaining <= threshold
                ? OfflineWindowStatus.ExpiringSoon(remaining)
                : OfflineWindowStatus.Normal;
        }

        public static string CompactRemainingText(double remainingSeconds)
        {
            if (remainingSeconds < OneDaySeconds)
            {
                return "<24h";
            }

            var days = Math.Max(1, (int)(remainingSeconds / OneDaySeconds));
            return $"{days}d left";
        }

        public static string CardBadgeText(double remainingSeconds)
        {
            return $"Offline: {CompactRemainingText(remainingSeconds)}";
        }

        public static string? NotificationTitle(OfflineWindowStatus status)
        {
            return status.Kind switch
            {
                OfflineWindowStatusKind.ExpiringSoon => "MCNexus \u2014 Offline window expiring soon",
                OfflineWindowStatusKind.Expired => "MCNexus \u2014 Offline window expired",
                _ => null
            };
        }

        public static string? NotificationBody(string productName, OfflineWindowStatus status)
        {
            switch (status.Kind)
            {
                case OfflineWindowStatusKind.ExpiringSoon:
                    if (status.RemainingSeconds < OneDaySeconds)
                    {
                        return $"{productName}: less than 24 hours left in the offline window.";
                    }

                    var days = Math.Max(1, (int)(status.RemainingSeconds / OneDaySeconds));
                    return days == 1
                        ? $"{productName}: 1 day left in the offline window."
                        : $"{productName}: {days} days left in the offline window.";

                case OfflineWindowStatusKind.Expired:
                    return $"{productName}: offline grace window ended.";

                default:
                    return null;
            }
        }
    }
}
