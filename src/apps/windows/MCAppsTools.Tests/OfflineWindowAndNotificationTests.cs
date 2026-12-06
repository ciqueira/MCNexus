using System;
using System.IO;
using MCAppsTools;
using MCAppsTools.Services;
using Xunit;

namespace MCAppsTools.Tests;

public sealed class OfflineWindowAndNotificationTests
{
    private const double Hour = 3_600d;
    private const double Day = 86_400d;

    [Fact]
    public void Evaluate_OnlineNormal_DoesNotWarnEvenNearExpiry()
    {
        const long issuedAt = 1_700_000_000;
        var syncAfter = issuedAt + (long)(28 * Day);
        var validUntil = issuedAt + (long)(30 * Day);

        var atBoundary = OfflineWindowStatusEvaluator.Evaluate(
            syncAfter,
            syncAfter,
            validUntil,
            issuedAt);
        Assert.Equal(OfflineWindowStatus.Normal, atBoundary);

        var beforeBoundary = OfflineWindowStatusEvaluator.Evaluate(
            syncAfter - Hour,
            syncAfter,
            validUntil,
            issuedAt);
        Assert.Equal(OfflineWindowStatus.Normal, beforeBoundary);
    }

    [Fact]
    public void Evaluate_ThirtyDayWindow_TransitionsAtThreeDaysAndExpiry()
    {
        const long issuedAt = 1_700_000_000;
        var syncAfter = issuedAt + (long)(1 * Day);
        var validUntil = issuedAt + (long)(30 * Day);

        var at5d = OfflineWindowStatusEvaluator.Evaluate(
            validUntil - (5 * Day),
            syncAfter,
            validUntil,
            issuedAt);
        Assert.Equal(OfflineWindowStatus.Normal, at5d);

        var at3d = OfflineWindowStatusEvaluator.Evaluate(
            validUntil - (3 * Day),
            syncAfter,
            validUntil,
            issuedAt);
        Assert.Equal(OfflineWindowStatus.ExpiringSoon(3 * Day), at3d);

        var at12h = OfflineWindowStatusEvaluator.Evaluate(
            validUntil - (12 * Hour),
            syncAfter,
            validUntil,
            issuedAt);
        Assert.Equal(OfflineWindowStatus.ExpiringSoon(12 * Hour), at12h);

        var atExactExpiry = OfflineWindowStatusEvaluator.Evaluate(
            validUntil,
            syncAfter,
            validUntil,
            issuedAt);
        Assert.Equal(OfflineWindowStatus.Expired, atExactExpiry);

        var pastExpiry = OfflineWindowStatusEvaluator.Evaluate(
            validUntil + Hour,
            syncAfter,
            validUntil,
            issuedAt);
        Assert.Equal(OfflineWindowStatus.Expired, pastExpiry);
    }

    [Fact]
    public void Evaluate_ShortSevenDayWindow_UsesDynamicTwentyFivePercentThreshold()
    {
        const long issuedAt = 1_700_000_000;
        var syncAfter = issuedAt + (long)(1 * Day);
        var validUntil = issuedAt + (long)(7 * Day);
        // 25% of 7 days = 42 hours

        var at50h = OfflineWindowStatusEvaluator.Evaluate(
            validUntil - (50 * Hour),
            syncAfter,
            validUntil,
            issuedAt);
        Assert.Equal(OfflineWindowStatus.Normal, at50h);

        var at36h = OfflineWindowStatusEvaluator.Evaluate(
            validUntil - (36 * Hour),
            syncAfter,
            validUntil,
            issuedAt);
        Assert.Equal(OfflineWindowStatus.ExpiringSoon(36 * Hour), at36h);
    }

    [Fact]
    public void Evaluate_Long365DayWindow_CapsAtThreeDays()
    {
        const long issuedAt = 1_700_000_000;
        var syncAfter = issuedAt + (long)(1 * Day);
        var validUntil = issuedAt + (long)(365 * Day);

        var at10d = OfflineWindowStatusEvaluator.Evaluate(
            validUntil - (10 * Day),
            syncAfter,
            validUntil,
            issuedAt);
        Assert.Equal(OfflineWindowStatus.Normal, at10d);

        var at2d = OfflineWindowStatusEvaluator.Evaluate(
            validUntil - (2 * Day),
            syncAfter,
            validUntil,
            issuedAt);
        Assert.Equal(OfflineWindowStatus.ExpiringSoon(2 * Day), at2d);
    }

    [Fact]
    public void Evaluate_MissingIssuedAt_FallsBackToThreeDayCap()
    {
        const long syncAfter = 1_700_000_000;
        var validUntil = syncAfter + (long)(10 * Day);

        var at4d = OfflineWindowStatusEvaluator.Evaluate(
            validUntil - (4 * Day),
            syncAfter,
            validUntil,
            null);
        Assert.Equal(OfflineWindowStatus.Normal, at4d);

        var at3d = OfflineWindowStatusEvaluator.Evaluate(
            validUntil - (3 * Day),
            syncAfter,
            validUntil,
            null);
        Assert.Equal(OfflineWindowStatus.ExpiringSoon(3 * Day), at3d);
    }

    [Fact]
    public void Formatting_MatchesMacOsCopyExactly()
    {
        Assert.Equal("<24h", OfflineWindowStatusEvaluator.CompactRemainingText(12 * Hour));
        Assert.Equal("2d left", OfflineWindowStatusEvaluator.CompactRemainingText(2 * Day));
        Assert.Equal("Offline: <24h", OfflineWindowStatusEvaluator.CardBadgeText(12 * Hour));
        Assert.Equal("Offline: 3d left", OfflineWindowStatusEvaluator.CardBadgeText(3 * Day));

        Assert.Equal(
            "MCNexus \u2014 Offline window expiring soon",
            OfflineWindowStatusEvaluator.NotificationTitle(OfflineWindowStatus.ExpiringSoon(2 * Day)));
        Assert.Equal(
            "MCNexus \u2014 Offline window expired",
            OfflineWindowStatusEvaluator.NotificationTitle(OfflineWindowStatus.Expired));

        Assert.Equal(
            "ColorEqualizer: less than 24 hours left in the offline window.",
            OfflineWindowStatusEvaluator.NotificationBody("ColorEqualizer", OfflineWindowStatus.ExpiringSoon(12 * Hour)));
        Assert.Equal(
            "ColorEqualizer: 1 day left in the offline window.",
            OfflineWindowStatusEvaluator.NotificationBody("ColorEqualizer", OfflineWindowStatus.ExpiringSoon(1 * Day)));
        Assert.Equal(
            "ColorEqualizer: 3 days left in the offline window.",
            OfflineWindowStatusEvaluator.NotificationBody("ColorEqualizer", OfflineWindowStatus.ExpiringSoon(3 * Day)));
        Assert.Equal(
            "ColorEqualizer: offline grace window ended.",
            OfflineWindowStatusEvaluator.NotificationBody("ColorEqualizer", OfflineWindowStatus.Expired));
    }

    [Fact]
    public void NotificationLedger_EnforcesAntiSpamAndResetsOnRenewal()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"mcnexus_ledger_{Guid.NewGuid():N}");
        var ledgerPath = Path.Combine(tempDir, "offline_notifications.json");
        try
        {
            const string licenseId = "tenant-1|abc123hash";
            const long validUntil1 = 1_702_592_000;

            var ledger1 = new OfflineNotificationLedger(ledgerPath);

            var stage1 = ledger1.StageToNotify(
                licenseId,
                validUntil1,
                OfflineWindowStatus.ExpiringSoon(2 * Day));
            Assert.Equal(OfflineNotificationStage.Warning, stage1);
            ledger1.MarkNotified(licenseId, validUntil1, OfflineNotificationStage.Warning);

            // Simulate app restart with a fresh ledger instance backed by the same JSON file.
            var ledgerAfterRestart = new OfflineNotificationLedger(ledgerPath);
            var repeatedStage1 = ledgerAfterRestart.StageToNotify(
                licenseId,
                validUntil1,
                OfflineWindowStatus.ExpiringSoon(2 * Day));
            Assert.Null(repeatedStage1);

            // Small drift <= 60s (in either direction) must not trigger a false reset.
            var driftedForwardStage1 = ledgerAfterRestart.StageToNotify(
                licenseId,
                validUntil1 + 30,
                OfflineWindowStatus.ExpiringSoon(2 * Day));
            Assert.Null(driftedForwardStage1);

            var driftedBackwardStage1 = ledgerAfterRestart.StageToNotify(
                licenseId,
                validUntil1 - 30,
                OfflineWindowStatus.ExpiringSoon(2 * Day));
            Assert.Null(driftedBackwardStage1);

            // Dropping below 24h triggers Stage 2 once.
            var stage2 = ledgerAfterRestart.StageToNotify(
                licenseId,
                validUntil1,
                OfflineWindowStatus.ExpiringSoon(12 * Hour));
            Assert.Equal(OfflineNotificationStage.FinalWarning, stage2);
            ledgerAfterRestart.MarkNotified(licenseId, validUntil1, OfflineNotificationStage.FinalWarning);

            var repeatedStage2 = ledgerAfterRestart.StageToNotify(
                licenseId,
                validUntil1,
                OfflineWindowStatus.ExpiringSoon(6 * Hour));
            Assert.Null(repeatedStage2);

            // Expired triggers once.
            var expiredStage = ledgerAfterRestart.StageToNotify(
                licenseId,
                validUntil1,
                OfflineWindowStatus.Expired);
            Assert.Equal(OfflineNotificationStage.Expired, expiredStage);
            ledgerAfterRestart.MarkNotified(licenseId, validUntil1, OfflineNotificationStage.Expired);

            var repeatedExpired = ledgerAfterRestart.StageToNotify(
                licenseId,
                validUntil1,
                OfflineWindowStatus.Expired);
            Assert.Null(repeatedExpired);

            // Renewal advances offlineValidUntil -> resets persisted state automatically.
            var validUntil2 = validUntil1 + (long)(30 * Day);
            var afterRenewalNormal = ledgerAfterRestart.StageToNotify(
                licenseId,
                validUntil2,
                OfflineWindowStatus.Normal);
            Assert.Null(afterRenewalNormal);
            Assert.False(ledgerAfterRestart.HasRecordedState(licenseId));

            var newWindowStage1 = ledgerAfterRestart.StageToNotify(
                licenseId,
                validUntil2,
                OfflineWindowStatus.ExpiringSoon(2 * Day));
            Assert.Equal(OfflineNotificationStage.Warning, newWindowStage1);

            // Corrupted JSON recovers cleanly without throwing.
            File.WriteAllText(ledgerPath, "{broken-json");
            var afterCorruption = ledgerAfterRestart.StageToNotify(
                licenseId,
                validUntil2,
                OfflineWindowStatus.ExpiringSoon(2 * Day));
            Assert.Equal(OfflineNotificationStage.Warning, afterCorruption);

            // RemoveLicense clears entry.
            ledgerAfterRestart.MarkNotified(licenseId, validUntil2, OfflineNotificationStage.Warning);
            Assert.True(ledgerAfterRestart.HasRecordedState(licenseId));
            ledgerAfterRestart.RemoveLicense(licenseId);
            Assert.False(ledgerAfterRestart.HasRecordedState(licenseId));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
