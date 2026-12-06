using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MCAppsTools.Services
{
    public enum NotificationKind
    {
        OfflineGraceWarning,
        ReleaseUpdate,
        SdkNotice
    }

    public enum OfflineNotificationStage
    {
        Warning,
        FinalWarning,
        Expired
    }

    public sealed class OfflineNotificationLedger
    {
        private const long RenewalDriftToleranceSeconds = 60;

        private sealed class LedgerEntry
        {
            public long OfflineValidUntil { get; set; }
            public HashSet<OfflineNotificationStage> SentStages { get; set; } = new();
        }

        private static readonly JsonSerializerOptions SerializerOptions = new()
        {
            WriteIndented = true,
            Converters = { new JsonStringEnumConverter() }
        };

        private readonly string _ledgerFilePath;
        private readonly object _syncLock = new();

        public OfflineNotificationLedger(string ledgerFilePath)
        {
            if (string.IsNullOrWhiteSpace(ledgerFilePath))
            {
                throw new ArgumentException("Ledger file path cannot be empty.", nameof(ledgerFilePath));
            }

            _ledgerFilePath = ledgerFilePath;
        }

        public OfflineNotificationStage? StageToNotify(
            string licenseIdentifier,
            long offlineValidUntil,
            OfflineWindowStatus status)
        {
            if (string.IsNullOrWhiteSpace(licenseIdentifier) || offlineValidUntil <= 0)
            {
                return null;
            }

            lock (_syncLock)
            {
                var entries = LoadEntriesLocked();
                if (entries.TryGetValue(licenseIdentifier, out var existing) &&
                    Math.Abs(offlineValidUntil - existing.OfflineValidUntil) > RenewalDriftToleranceSeconds)
                {
                    entries.Remove(licenseIdentifier);
                    SaveEntriesLocked(entries);
                    existing = null;
                }

                OfflineNotificationStage targetStage;
                switch (status.Kind)
                {
                    case OfflineWindowStatusKind.ExpiringSoon:
                        targetStage = status.RemainingSeconds < OfflineWindowStatusEvaluator.OneDaySeconds
                            ? OfflineNotificationStage.FinalWarning
                            : OfflineNotificationStage.Warning;
                        break;

                    case OfflineWindowStatusKind.Expired:
                        targetStage = OfflineNotificationStage.Expired;
                        break;

                    default:
                        return null;
                }

                if (existing != null && existing.SentStages.Contains(targetStage))
                {
                    return null;
                }

                return targetStage;
            }
        }

        public void MarkNotified(
            string licenseIdentifier,
            long offlineValidUntil,
            OfflineNotificationStage stage)
        {
            if (string.IsNullOrWhiteSpace(licenseIdentifier) || offlineValidUntil <= 0)
            {
                return;
            }

            lock (_syncLock)
            {
                var entries = LoadEntriesLocked();
                if (!entries.TryGetValue(licenseIdentifier, out var entry) ||
                    Math.Abs(offlineValidUntil - entry.OfflineValidUntil) > RenewalDriftToleranceSeconds)
                {
                    entry = new LedgerEntry
                    {
                        OfflineValidUntil = offlineValidUntil,
                        SentStages = new HashSet<OfflineNotificationStage>()
                    };
                    entries[licenseIdentifier] = entry;
                }

                entry.SentStages.Add(stage);
                SaveEntriesLocked(entries);
            }
        }

        public bool HasRecordedState(string licenseIdentifier)
        {
            if (string.IsNullOrWhiteSpace(licenseIdentifier))
            {
                return false;
            }

            lock (_syncLock)
            {
                var entries = LoadEntriesLocked();
                return entries.ContainsKey(licenseIdentifier);
            }
        }

        public void RemoveLicense(string licenseIdentifier)
        {
            if (string.IsNullOrWhiteSpace(licenseIdentifier))
            {
                return;
            }

            lock (_syncLock)
            {
                var entries = LoadEntriesLocked();
                if (entries.Remove(licenseIdentifier))
                {
                    SaveEntriesLocked(entries);
                }
            }
        }

        private Dictionary<string, LedgerEntry> LoadEntriesLocked()
        {
            if (!File.Exists(_ledgerFilePath))
            {
                return new Dictionary<string, LedgerEntry>(StringComparer.Ordinal);
            }

            try
            {
                var json = File.ReadAllText(_ledgerFilePath, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(json))
                {
                    var empty = new Dictionary<string, LedgerEntry>(StringComparer.Ordinal);
                    TryResetCorruptedLedgerLocked(empty);
                    return empty;
                }

                var parsed = JsonSerializer.Deserialize<Dictionary<string, LedgerEntry>>(json, SerializerOptions);
                return parsed != null
                    ? new Dictionary<string, LedgerEntry>(parsed, StringComparer.Ordinal)
                    : new Dictionary<string, LedgerEntry>(StringComparer.Ordinal);
            }
            catch (JsonException)
            {
                var empty = new Dictionary<string, LedgerEntry>(StringComparer.Ordinal);
                TryResetCorruptedLedgerLocked(empty);
                return empty;
            }
            catch
            {
                return new Dictionary<string, LedgerEntry>(StringComparer.Ordinal);
            }
        }

        private void TryResetCorruptedLedgerLocked(Dictionary<string, LedgerEntry> empty)
        {
            try
            {
                SaveEntriesLocked(empty);
            }
            catch
            {
                // Best-effort recovery; caller still receives an empty in-memory dictionary.
            }
        }

        private void SaveEntriesLocked(Dictionary<string, LedgerEntry> entries)
        {
            var directory = Path.GetDirectoryName(_ledgerFilePath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var tempPath = $"{_ledgerFilePath}.{Guid.NewGuid():N}.tmp";
            var json = JsonSerializer.Serialize(entries, SerializerOptions);
            var bytes = Encoding.UTF8.GetBytes(json);

            try
            {
                using (var stream = new FileStream(
                    tempPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 4096,
                    FileOptions.WriteThrough))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(flushToDisk: true);
                }

                File.Move(tempPath, _ledgerFilePath, overwrite: true);
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch
                {
                    // Best-effort cleanup of temp file.
                }
            }
        }
    }
}
