using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace MCAppsTools.Services
{
    public sealed class AppNotificationService
    {
        private const string AppUserModelId = "MagnoCiqueira.MCNexus";
        private const string ToastGroup = "offline-grace";
        private const long ExpiredFallbackValidUntilSentinel = 1L;
        private static readonly TimeSpan ToastExpiration = TimeSpan.FromHours(24);

        public static AppNotificationService Shared { get; } = new();

        private readonly OfflineNotificationLedger _ledger;
        private readonly object _sendLock = new();
        private bool _unpackagedAumidRegistered;

        private AppNotificationService()
        {
            var localAppDataRoot = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var appLocalDir = AppEnvironment.Current.GetApplicationDataDirectory(localAppDataRoot);
            var ledgerPath = Path.Combine(appLocalDir, "State", "offline_notifications.json");
            _ledger = new OfflineNotificationLedger(ledgerPath);
        }

        public void EvaluateOfflineWindowNotification(
            string licenseIdentifier,
            string productName,
            long? offlineValidUntil,
            OfflineWindowStatus status)
        {
            if (string.IsNullOrWhiteSpace(licenseIdentifier) ||
                string.IsNullOrWhiteSpace(productName))
            {
                return;
            }

            lock (_sendLock)
            {
                if (status.Kind == OfflineWindowStatusKind.Normal)
                {
                    try
                    {
                        _ledger.RemoveLicense(licenseIdentifier);
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"[Notifications] Could not clear notification ledger: {ex.Message}");
                    }
                    TryRemoveToastHistory(licenseIdentifier);
                    return;
                }

                long effectiveValidUntil;
                if (offlineValidUntil.HasValue && offlineValidUntil.Value > 0)
                {
                    effectiveValidUntil = offlineValidUntil.Value;
                }
                else if (status.Kind == OfflineWindowStatusKind.Expired)
                {
                    effectiveValidUntil = ExpiredFallbackValidUntilSentinel;
                }
                else
                {
                    return;
                }

                OfflineNotificationStage? stage;
                try
                {
                    stage = _ledger.StageToNotify(licenseIdentifier, effectiveValidUntil, status);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[Notifications] Could not read notification ledger: {ex.Message}");
                    return;
                }

                if (!stage.HasValue)
                {
                    return;
                }

                var title = OfflineWindowStatusEvaluator.NotificationTitle(status);
                var body = OfflineWindowStatusEvaluator.NotificationBody(productName, status);
                if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(body))
                {
                    return;
                }

                try
                {
                    var notifier = CreateToastNotifier();
                    if (notifier is null)
                    {
                        return;
                    }

                    if (notifier.Setting != NotificationSetting.Enabled)
                    {
                        Debug.WriteLine($"[Notifications] Toast suppressed by Windows setting: {notifier.Setting}");
                        return;
                    }

                    var toastXml = BuildToastXml(title, body);
                    var toast = new ToastNotification(toastXml)
                    {
                        Tag = ShortTag(licenseIdentifier),
                        Group = ToastGroup,
                        ExpirationTime = DateTimeOffset.Now.Add(ToastExpiration)
                    };

                    notifier.Show(toast);
                    _ledger.MarkNotified(licenseIdentifier, effectiveValidUntil, stage.Value);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[Notifications] Failed to deliver Windows toast: {ex.Message}");
                }
            }
        }

        public void RemoveLicense(string licenseIdentifier)
        {
            if (string.IsNullOrWhiteSpace(licenseIdentifier))
            {
                return;
            }

            lock (_sendLock)
            {
                try
                {
                    _ledger.RemoveLicense(licenseIdentifier);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[Notifications] Could not update notification ledger on removal: {ex.Message}");
                }
                TryRemoveToastHistory(licenseIdentifier);
            }
        }

        public void ClearToastHistory(string licenseIdentifier)
        {
            if (string.IsNullOrWhiteSpace(licenseIdentifier))
            {
                return;
            }

            lock (_sendLock)
            {
                TryRemoveToastHistory(licenseIdentifier);
            }
        }

        private ToastNotifier? CreateToastNotifier()
        {
            if (AppPackageIdentity.IsStoreInstalled())
            {
                return ToastNotificationManager.CreateToastNotifier();
            }

            EnsureUnpackagedAumidRegistered();
            return ToastNotificationManager.CreateToastNotifier(AppUserModelId);
        }

        private void EnsureUnpackagedAumidRegistered()
        {
            if (_unpackagedAumidRegistered)
            {
                return;
            }

            try
            {
                using var key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\AppUserModelId\{AppUserModelId}");
                if (key is not null)
                {
                    key.SetValue("DisplayName", "MCNexus", RegistryValueKind.String);
                    var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIconDark.ico");
                    if (File.Exists(iconPath))
                    {
                        key.SetValue("IconUri", iconPath, RegistryValueKind.String);
                    }
                }
                _unpackagedAumidRegistered = true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Notifications] Could not register unpackaged AUMID in HKCU: {ex.Message}");
            }
        }

        private static void TryRemoveToastHistory(string licenseIdentifier)
        {
            try
            {
                var tag = ShortTag(licenseIdentifier);
                if (AppPackageIdentity.IsStoreInstalled())
                {
                    ToastNotificationManager.History.Remove(tag, ToastGroup);
                }
                else
                {
                    ToastNotificationManager.History.Remove(tag, ToastGroup, AppUserModelId);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Notifications] Could not clear toast history: {ex.Message}");
            }
        }

        private static XmlDocument BuildToastXml(string title, string body)
        {
            var doc = new XmlDocument();
            doc.LoadXml(
                "<toast activationType=\"protocol\" launch=\"mcnexus://open\">" +
                "<visual><binding template=\"ToastGeneric\">" +
                "<text/><text/>" +
                "</binding></visual>" +
                "</toast>");

            var textNodes = doc.GetElementsByTagName("text");
            if (textNodes.Count >= 2)
            {
                textNodes[0].AppendChild(doc.CreateTextNode(title));
                textNodes[1].AppendChild(doc.CreateTextNode(body));
            }

            return doc;
        }

        private static string ShortTag(string licenseIdentifier)
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(licenseIdentifier));
            return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
        }
    }
}
