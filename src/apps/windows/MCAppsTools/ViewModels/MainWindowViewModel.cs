using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using MCAppsTools.Services;

namespace MCAppsTools
{
    public sealed class MainWindowViewModel : NotifyObject, IDisposable
    {
        private const string ValidKeyPattern = "^[0-9A-Fa-f]{6}-[0-9A-Fa-f]{6}-[0-9A-Fa-f]{6}-[0-9A-Fa-f]{6}-[0-9A-Fa-f]{6}-[0-9A-Fa-f]{8}$";
        // Cloudflare Workers has a hard ceiling of 50 subrequests per invocation.
        // Each license in OpenKey/Neon makes ~2-3 DB subrequests. Chunking by 10 items
        // guarantees a batch stays comfortably under the 50-subrequest limit.
        private const int MaxSyncBatchItems = 10;
        private static readonly Regex KeyRegex = new(ValidKeyPattern, RegexOptions.Compiled);

        // Header headline rotation: one of these is shown at a time, swapped
        // only when a sync fires (see RotateHeaderHeadline), so the change
        // reads as "the app opened this way" rather than a visible transition.
        private static readonly string[] AppHeaderHeadlines =
        {
            "Apps Tools for Editing",
            "Apps Tools for Effects",
            "Apps Tools for Color",
            "Apps Tools for Finishing",
            "Apps Tools for Post-Production"
        };

        private PluginLicenseItem? _selectedLicense;
        private bool _isShowingActivationPanel;
        private string _licenseKeyInput = string.Empty;
        private string? _activationErrorMessage;
        private bool _isBusy;
        private LicenseSyncState _syncState = LicenseSyncState.Idle;
        private string _headerHeadline = AppHeaderHeadlines[Random.Shared.Next(AppHeaderHeadlines.Length)];
        private Visibility _appUpdateBannerVisibility = Visibility.Collapsed;
        private string _syncNoticeMessage = string.Empty;
        private string _supportCodeText = string.Empty;
        private bool _hasSyncNotice;
        private readonly LicenseStorageService _storageService;
        private readonly AppBackendService _backendService;
        private readonly InstallService _installService = new();
        private readonly LexService _lexService = new();
        private readonly NexKeyRuntimeConfigurationStore _nexKeyRuntimeConfigurationStore;
        private readonly LicenseRuntimeRouter _licenseRuntimeRouter;
        private System.Threading.Timer? _heartbeatTimer;
        private System.Threading.Timer? _offlineWindowCheckTimer;
        private string? _dismissedAppUpdateVersion;
        private string? _latestAppVersion;
        private readonly DispatcherTimer _uiTimer;
        private bool _isSdkSnapshotRefreshRunning;
        private bool _pendingSdkSnapshotRefresh;
        private bool _isSyncRunning;
        private bool _startupSdkSyncInFlight;
        private DateTime _lastAutoReconnectSyncTime = DateTime.MinValue;
        private volatile bool _disposed;
        private bool _isInstallationInteractionLocked;
        private DateTime? _lastSuccessfulSyncDate;
        private DateTime? _lastReleasesCheckDate;
        private ReleasesCheckResponseDto? _cachedReleasesCheckResponse;
        private readonly Dictionary<Guid, InstallationRetryContext> _installationRetryContexts = new();

        public MainWindowViewModel(string machineFingerprint)
            : this(machineFingerprint, new AppBackendService(machineFingerprint))
        {
        }

        public MainWindowViewModel(string machineFingerprint, AppBackendService backendService)
        {
            MachineFingerprint = machineFingerprint;
            HashedMachineFingerprint = MachineFingerprintHasher.HashMachineFingerprint(machineFingerprint);
            _backendService = backendService;
            _storageService = new LicenseStorageService(machineFingerprint);
            _nexKeyRuntimeConfigurationStore = new NexKeyRuntimeConfigurationStore(machineFingerprint);
            _licenseRuntimeRouter = new LicenseRuntimeRouter(
                new CryptlexRuntimeProvider(_lexService),
                new NexKeyRuntimeProvider(new NexKeyProductDataResolver(_nexKeyRuntimeConfigurationStore)));
            NexKeyRuntimeProvider.OnLicenseSynced += OnNexKeyLicenseSynced;
            Licenses = new ObservableCollection<PluginLicenseItem>();

            _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _uiTimer.Tick += (s, e) =>
            {
                OnPropertyChanged(nameof(RetrySyncText));
                OnPropertyChanged(nameof(CanRetrySync));
            };
            _uiTimer.Start();

            var storedLicenses = _storageService.Load();
            IEnumerable<PluginLicenseItem> initialLicenses = storedLicenses is not null
                ? storedLicenses
                : Array.Empty<PluginLicenseItem>();
            foreach (var license in initialLicenses)
            {
                NormalizeInterruptedInstallation(license);
                Licenses.Add(license);
            }

            if (Licenses.Count > 0)
            {
                SelectLicense(Licenses[0]);
            }
            else
            {
                IsShowingActivationPanel = true;
            }

            _syncNoticeMessage = "Could not refresh latest status. Saved local data is still available.";
            SaveLicenses();
        }

        public ObservableCollection<PluginLicenseItem> Licenses { get; }
        /// <summary>
        /// Raw local WMI SMBIOS UUID retained exclusively for local DPAPI entropy.
        /// Never serialized to HTTP payloads or logs.
        /// </summary>
        public string MachineFingerprint { get; }
        private string HashedMachineFingerprint { get; }

        public PluginLicenseItem? SelectedLicense
        {
            get => _selectedLicense;
            set
            {
                if (SetProperty(ref _selectedLicense, value))
                {
                    RefreshCardSelection();
                    OnPropertyChanged(nameof(SelectedLicenseVisibility));
                }
            }
        }

        public string LicenseKeyInput
        {
            get => _licenseKeyInput;
            set
            {
                if (SetProperty(ref _licenseKeyInput, value))
                {
                    ActivationErrorMessage = null;
                    OnPropertyChanged(nameof(CanActivate));
                    OnPropertyChanged(nameof(LicenseKeyPlaceholderVisibility));
                }
            }
        }

        public bool IsShowingActivationPanel
        {
            get => _isShowingActivationPanel;
            set
            {
                if (SetProperty(ref _isShowingActivationPanel, value))
                {
                    OnPropertyChanged(nameof(ActivationPanelTitle));
                    OnPropertyChanged(nameof(ActivationFormVisibility));
                }
            }
        }

        public string ActivationPanelTitle => IsShowingActivationPanel ? "New license activation" : "Activate another license";
        public Visibility ActivationFormVisibility => IsShowingActivationPanel ? Visibility.Visible : Visibility.Collapsed;
        public Visibility LicenseKeyPlaceholderVisibility => string.IsNullOrWhiteSpace(LicenseKeyInput) ? Visibility.Visible : Visibility.Collapsed;

        public string? ActivationErrorMessage
        {
            get => _activationErrorMessage;
            set
            {
                if (SetProperty(ref _activationErrorMessage, value))
                {
                    OnPropertyChanged(nameof(ActivationErrorVisibility));
                }
            }
        }

        public Visibility ActivationErrorVisibility => string.IsNullOrWhiteSpace(ActivationErrorMessage) ? Visibility.Collapsed : Visibility.Visible;

        public bool IsBusy
        {
            get => _isBusy;
            set
            {
                if (SetProperty(ref _isBusy, value))
                {
                    OnPropertyChanged(nameof(CanInteract));
                    OnPropertyChanged(nameof(CanActivate));
                    OnPropertyChanged(nameof(CanRetrySync));
                }
            }
        }

        public bool CanInteract => !IsBusy && !_isInstallationInteractionLocked;
        public bool HasMachineFingerprint => !string.IsNullOrWhiteSpace(MachineFingerprint);
        public bool CanActivate => CanInteract && HasMachineFingerprint && !string.IsNullOrWhiteSpace(LicenseKeyInput);

        public Visibility LicenseListVisibility => Licenses.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        public Visibility EmptyLicensesVisibility => Licenses.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        public Visibility SelectedLicenseVisibility => SelectedLicense == null ? Visibility.Collapsed : Visibility.Visible;

        public string HeaderHeadline
        {
            get => _headerHeadline;
            private set => SetProperty(ref _headerHeadline, value);
        }

        /// <summary>
        /// Picks the next header headline, excluding the current one so every
        /// sync attempt reads as a change. Called the moment a sync starts,
        /// not when it finishes -- the two are independent, just coincide in
        /// time. Plain property assignment, no animation, so it swaps
        /// silently on next render instead of transitioning.
        /// </summary>
        private void RotateHeaderHeadline()
        {
            var candidates = AppHeaderHeadlines.Where(h => h != HeaderHeadline).ToArray();
            if (candidates.Length == 0)
            {
                return;
            }

            HeaderHeadline = candidates[Random.Shared.Next(candidates.Length)];
        }

        public LicenseSyncState SyncState
        {
            get => _syncState;
            set
            {
                if (SetProperty(ref _syncState, value))
                {
                    OnPropertyChanged(nameof(SyncMessage));
                    OnPropertyChanged(nameof(SyncIcon));
                    OnPropertyChanged(nameof(SyncBrush));
                    OnPropertyChanged(nameof(IsSyncing));
                }
            }
        }

        public string SyncMessage => SyncState switch
        {
            LicenseSyncState.Syncing => "Syncing latest status...",
            LicenseSyncState.Synced => "Status updated",
            LicenseSyncState.Failed => "Could not refresh latest status",
            _ => "Using saved data"
        };

        public string SyncIcon => SyncState switch
        {
            LicenseSyncState.Syncing => "\uE895",
            LicenseSyncState.Synced => "\uE930",
            LicenseSyncState.Failed => "\uE7BA",
            _ => "\uE823"
        };

        public bool IsSyncing => SyncState == LicenseSyncState.Syncing;

        public Brush SyncBrush => SyncState switch
        {
            LicenseSyncState.Syncing => Brushes.StatusInfo,
            LicenseSyncState.Synced => Brushes.StatusActive,
            LicenseSyncState.Failed => Brushes.StatusError,
            _ => Brushes.TextSecondary
        };

        public Visibility SyncNoticeVisibility => _hasSyncNotice ? Visibility.Visible : Visibility.Collapsed;
        public string LastUpdatedText => _lastSuccessfulSyncDate.HasValue
            ? $"Last updated: {_lastSuccessfulSyncDate.Value:yyyy-MM-dd HH:mm:ss}"
            : "Last updated: saved data";
        public string RetrySyncText
        {
            get
            {
                var rateLimit = _backendService.RateLimitedUntil;
                if (rateLimit.HasValue && rateLimit.Value > DateTimeOffset.UtcNow)
                {
                    var remaining = (int)(rateLimit.Value - DateTimeOffset.UtcNow).TotalSeconds;
                    return $"Retry in {remaining}s";
                }
                return "Retry";
            }
        }

        public bool CanRetrySync
        {
            get
            {
                var rateLimit = _backendService.RateLimitedUntil;
                var notRateLimited = !rateLimit.HasValue || rateLimit.Value <= DateTimeOffset.UtcNow;
                return CanInteract && notRateLimited;
            }
        }
        public string SyncNoticeMessage => _syncNoticeMessage;
        public Visibility SupportCodeVisibility => string.IsNullOrWhiteSpace(SupportCodeText) ? Visibility.Collapsed : Visibility.Visible;

        public string SupportCodeText
        {
            get => _supportCodeText;
            set
            {
                if (SetProperty(ref _supportCodeText, value))
                {
                    OnPropertyChanged(nameof(SupportCodeVisibility));
                }
            }
        }

        public Visibility AppUpdateBannerVisibility
        {
            get => _appUpdateBannerVisibility;
            set => SetProperty(ref _appUpdateBannerVisibility, value);
        }

        private string _appUpdateVersionText = "Version 1.1.0 is ready";

        public string AppUpdateVersionText
        {
            get => _appUpdateVersionText;
            set => SetProperty(ref _appUpdateVersionText, value);
        }

        public string SupportUrl => "https://github.com/ciqueira/MCNexus/issues";

        private static string CurrentTimestamp() => DateTime.Now.ToString("dd/MM/yyyy HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);

        private static void MarkLicenseRevoked(PluginLicenseItem license, string? feedbackMessage = null)
        {
            license.IsRevoked = true;
            license.AvailableVersion = null;
            license.AvailableReleaseId = null;
            license.LifecycleState = PluginLifecycleState.Deactivating;
            if (string.IsNullOrWhiteSpace(license.DeactivationDate))
            {
                license.DeactivationDate = CurrentTimestamp();
            }
            license.FeedbackMessage = string.IsNullOrWhiteSpace(feedbackMessage)
                ? "This key is no longer valid."
                : feedbackMessage;
            license.FeedbackBrush = Brushes.StatusError;
        }

        public string AppClientVersionText => $"App Client Version {AppBackendConfiguration.AppVersion}";

        public async Task WarmBackendAsync()
        {
            await InitializeAsync();
        }

        public async Task InitializeAsync()
        {
            try
            {
                IsNetworkAvailable = System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable();
            }
            catch
            {
                IsNetworkAvailable = true;
            }

            if (_isNetworkAvailable)
            {
                _startupSdkSyncInFlight = true;
                try
                {
                    _ = await _backendService.CheckHealthAsync();
                }
                catch
                {
                    // Health check is only a backend wake-up ping. The mock UI must keep working offline.
                }

                _ = CheckForAppUpdatesAsync();
                _ = SyncAllLicensesAsync(trigger: "startup");
                StartBackgroundTimers();
            }
            else
            {
                // Calm offline boot (CUJ 1): operate silently from local memory/cache without network attempts
                SyncState = LicenseSyncState.Idle;
                _hasSyncNotice = false;
                StartBackgroundTimers();
                PauseBackgroundTimers();
                _ = RefreshLicensesFromSdkSilentlyAsync();
            }
        }

        private DateTime _lastAppVersionCheckTime = DateTime.MinValue;

        private async Task CheckForAppUpdatesAsync(bool force = false)
        {
            var now = DateTime.UtcNow;
            if (!force && now - _lastAppVersionCheckTime < TimeSpan.FromMinutes(15))
            {
                return;
            }
            _lastAppVersionCheckTime = now;

            try
            {
                var response = await _backendService.FetchLatestAppAsync("windows");
                if (response != null && !string.IsNullOrWhiteSpace(response.Version))
                {
                    _latestAppVersion = response.Version;
                    if (_dismissedAppUpdateVersion == response.Version)
                    {
                        System.Windows.Application.Current.Dispatcher.Invoke(() =>
                        {
                            AppUpdateBannerVisibility = Visibility.Collapsed;
                        });
                        return;
                    }

                    var currentVersion = AppBackendConfiguration.AppVersion;
                    // Same fix as SyncAllLicensesAsync: the await above can
                    // resume off the UI thread depending on the call site
                    // (this runs from the constructor, before StartBackgroundTimers
                    // ever gets a chance to marshal onto the dispatcher itself),
                    // and WPF throws InvalidOperationException — silently, since
                    // this whole block already sits inside a catch-all try —
                    // the moment a bound property changes from the wrong thread.
                    // Confirmed in a debug session: exactly three
                    // InvalidOperationExceptions, one per property below.
                    if (VersionSortKeyComparer.Instance.Compare(response.Version, currentVersion) > 0)
                    {
                        System.Windows.Application.Current.Dispatcher.Invoke(() =>
                        {
                            AppUpdateVersionText = $"Version {response.Version} is ready";
                            AppUpdateBannerVisibility = Visibility.Visible;
                        });
                    }
                    else
                    {
                        System.Windows.Application.Current.Dispatcher.Invoke(() =>
                        {
                            AppUpdateBannerVisibility = Visibility.Collapsed;
                        });
                    }
                }
            }
            catch
            {
                // Ignora falhas/400 silenciosamente mantendo o banner oculto
                System.Windows.Application.Current.Dispatcher.Invoke(() =>
                {
                    AppUpdateBannerVisibility = Visibility.Collapsed;
                });
            }
        }

        public void DismissAppUpdate()
        {
            _dismissedAppUpdateVersion = _latestAppVersion;
            AppUpdateBannerVisibility = Visibility.Collapsed;
        }

        private bool _areBackgroundTimersPaused;
        private bool _isNetworkAvailable = true;

        public bool IsNetworkAvailable
        {
            get => _isNetworkAvailable;
            set => SetProperty(ref _isNetworkAvailable, value);
        }

        public void PauseBackgroundTimers()
        {
            _areBackgroundTimersPaused = true;
            _heartbeatTimer?.Change(System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite);
        }

        public void ResumeBackgroundTimers()
        {
            if (!_areBackgroundTimersPaused || !_isNetworkAvailable)
            {
                return;
            }
            _areBackgroundTimersPaused = false;
            _heartbeatTimer?.Change(TimeSpan.FromSeconds(2700), TimeSpan.FromSeconds(2700));
            OnAppActivated();
        }

        private void StartBackgroundTimers()
        {
            // Calm heartbeat: 45 minutes (2700s)
            _heartbeatTimer ??= new System.Threading.Timer(_ => _ = HandleHeartbeatTickAsync(), null, TimeSpan.FromSeconds(2700), TimeSpan.FromSeconds(2700));
            // Local-only offline grace window check: 30 minutes (no network traffic; runs even while hidden/minimized)
            _offlineWindowCheckTimer ??= new System.Threading.Timer(_ => _ = HandleOfflineWindowCheckTickAsync(), null, TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(30));
        }

        private async Task HandleOfflineWindowCheckTickAsync()
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                await RunOnDispatcherAsync(async () =>
                {
                    if (_disposed ||
                        IsBusy ||
                        _isInstallationInteractionLocked ||
                        Licenses.Any(l => l.LifecycleState == PluginLifecycleState.Activating))
                    {
                        return;
                    }
                    if (IsNetworkAvailable)
                    {
                        await ResyncDueNexKeyLicensesAsync(force: false, timeout: TimeSpan.FromSeconds(5));
                    }
                    await RefreshLicensesFromSdkSilentlyAsync();
                });
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[OfflineWindowCheck] Error: {ex}");
            }
        }

        private async Task HandleHeartbeatTickAsync()
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                await RunOnDispatcherAsync(async () =>
                {
                    if (_disposed ||
                        _areBackgroundTimersPaused ||
                        !_isNetworkAvailable ||
                        IsBusy ||
                        _isInstallationInteractionLocked ||
                        Licenses.Any(l => l.LifecycleState == PluginLifecycleState.Activating))
                    {
                        return;
                    }
                    await SyncAllLicensesAsync(trigger: "heartbeat");
                    await CheckForAppUpdatesAsync();
                });
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Heartbeat] Error: {ex}");
            }
        }

        private DateTime _lastAppActivatedTime = DateTime.MinValue;

        public void OnAppActivated()
        {
            if (IsNetworkAvailable)
            {
                _ = CheckForAppUpdatesAsync();
            }

            if (IsBusy || _isInstallationInteractionLocked || Licenses.Any(l => l.LifecycleState == PluginLifecycleState.Activating))
            {
                return;
            }

            var now = DateTime.UtcNow;
            if (now - _lastAppActivatedTime < TimeSpan.FromSeconds(60))
            {
                return;
            }
            _lastAppActivatedTime = now;

            if (IsNetworkAvailable &&
                !_isSyncRunning &&
                (!_lastSuccessfulSyncDate.HasValue ||
                 DateTime.Now - _lastSuccessfulSyncDate.Value >= TimeSpan.FromMinutes(45)))
            {
                _ = SyncAllLicensesAsync(trigger: "app-open");
            }
            if (IsNetworkAvailable)
            {
                _ = RunAppActivatedSdkRefreshAsync();
            }
            else
            {
                _ = RefreshLicensesFromSdkSilentlyAsync();
            }
        }

        private async Task RunAppActivatedSdkRefreshAsync()
        {
            await ResyncDueNexKeyLicensesAsync(force: false, timeout: TimeSpan.FromSeconds(5));
            await RefreshLicensesFromSdkSilentlyAsync();
        }

        private async Task ResyncDueNexKeyLicensesAsync(bool force, TimeSpan timeout)
        {
            var nowEpoch = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var toForceSync = new List<(PluginLicenseItem License, NexKeyRuntimeProvider Provider)>();

            foreach (var license in Licenses.ToList())
            {
                if (!Licenses.Contains(license) ||
                    license.Runtime != LicenseRuntime.NexkeyRuntimeV1 ||
                    license.IsRevoked ||
                    license.IsCredentialMissing ||
                    license.LifecycleState is PluginLifecycleState.Activating or PluginLifecycleState.Deactivating ||
                    !_storageService.KeyFileExists(license.Id))
                {
                    continue;
                }

                if (string.IsNullOrEmpty(license.Variant) || license.Variant == "download:default")
                {
                    var deduced = NexKeyReceiptInspector.DeduceReceipt(license.TenantId ?? license.ProductId, license.PluginName);
                    if (deduced != null)
                    {
                        license.Variant = deduced.Variant;
                        if (string.IsNullOrEmpty(license.ActivationId))
                        {
                            license.ActivationId = deduced.ActivationId;
                        }
                    }
                }

                var provider = _licenseRuntimeRouter.Provider(license.Runtime);
                if (provider is null)
                {
                    continue;
                }

                var adopted = await provider.AdoptLocalActivationAsync(
                    license.ProductId,
                    license.DisplayKey,
                    license.ActivationId,
                    license.Variant,
                    license.PluginName);
                if (!adopted)
                {
                    continue;
                }

                if (string.IsNullOrEmpty(license.ActivationId))
                {
                    var localActId = await provider.LocalActivationIdentifierAsync(license.ProductId, license.Variant, license.PluginName);
                    if (!string.IsNullOrEmpty(localActId))
                    {
                        license.ActivationId = localActId;
                    }
                }

                var localStatus = await provider.ValidateAsync(license.ProductId, license.ProductData, license.Variant, license.PluginName);
                var info = await provider.GetLicenseInfoAsync(license.ProductId, license.DisplayKey, license.Variant, license.PluginName);
                var evalStatus = OfflineWindowStatusEvaluator.Evaluate(
                    nowEpoch,
                    info?.OfflineSyncAfter,
                    info?.OfflineValidUntil,
                    info?.OfflineIssuedAt);
                var isExpired = localStatus == SdkLicenseStatus.OfflineGraceExpired ||
                                evalStatus.Kind == OfflineWindowStatusKind.Expired;

                if ((force || isExpired || evalStatus.Kind != OfflineWindowStatusKind.Normal) &&
                    provider is NexKeyRuntimeProvider nexKeyProvider)
                {
                    toForceSync.Add((license, nexKeyProvider));
                }
                else if (info?.OfflineSyncAfter > 0 && nowEpoch > info.OfflineSyncAfter.Value)
                {
                    _ = await provider.EnsurePollerAndSyncIfDueAsync(
                        license.ProductId,
                        license.DisplayKey,
                        license.ActivationId,
                        license.Variant,
                        license.PluginName);
                }
            }

            if (toForceSync.Count == 0)
            {
                return;
            }

            using var cts = new CancellationTokenSource(timeout);
            await Task.WhenAll(toForceSync.Select(entry => entry.Provider.SyncActivationAsync(
                entry.License.ProductId,
                entry.License.ProductData,
                entry.License.Variant,
                entry.License.DisplayKey,
                entry.License.PluginName,
                force: true,
                timeout: timeout,
                cancellationToken: cts.Token)));
        }

        private async Task RefreshLicensesFromSdkSilentlyAsync()
        {
            await RefreshSDKSnapshotAsync();
        }

        private async Task RefreshSDKSnapshotAsync()
        {
            if (_disposed)
            {
                return;
            }
            if (_isSdkSnapshotRefreshRunning)
            {
                _pendingSdkSnapshotRefresh = true;
                return;
            }
            if (IsBusy || _isInstallationInteractionLocked || Licenses.Any(l => l.LifecycleState == PluginLifecycleState.Activating))
            {
                return;
            }

            _isSdkSnapshotRefreshRunning = true;
            _pendingSdkSnapshotRefresh = false;
            var changed = false;
            var betaChannelChanged = false;
            try
            {
                foreach (var l in Licenses.ToList())
                {
                    if (!Licenses.Contains(l))
                    {
                        continue;
                    }
                    // SkipLocalActivation is `true` unconditionally for every
                    // OpenKey license (legacy included — it predates Fase 5
                    // and only ever meant "no Cryptlex call"), so on its own
                    // it must not skip a NexKeyRuntime-routed license out of
                    // this poll: that license DOES have local SDK state
                    // worth checking. Same carve-out as the Activation step.
                    var skipForRuntime = l.SkipLocalActivation && l.Runtime != LicenseRuntime.NexkeyRuntimeV1;
                    if (l.IsCredentialMissing || skipForRuntime || l.LifecycleState == PluginLifecycleState.Activating || l.LifecycleState == PluginLifecycleState.Deactivating)
                    {
                        continue;
                    }

                    if (!_storageService.KeyFileExists(l.Id))
                    {
                        l.IsCredentialMissing = true;
                        l.LifecycleState = PluginLifecycleState.Deactivating;
                        l.FeedbackMessage = "Corrupted license";
                        l.FeedbackBrush = Brushes.StatusError;
                        changed = true;
                        continue;
                    }

                    var provider = _licenseRuntimeRouter.Provider(l.Runtime);
                    if (provider is null)
                    {
                        continue;
                    }

                    SdkLicenseStatus sdkStatus;
                    if (l.Runtime == LicenseRuntime.NexkeyRuntimeV1)
                    {
                        if (string.IsNullOrEmpty(l.Variant) || l.Variant == "download:default")
                        {
                            var deduced = NexKeyReceiptInspector.DeduceReceipt(l.TenantId ?? l.ProductId, l.PluginName);
                            if (deduced != null)
                            {
                                l.Variant = deduced.Variant;
                                if (string.IsNullOrEmpty(l.ActivationId))
                                {
                                    l.ActivationId = deduced.ActivationId;
                                }
                            }
                        }

                        var adopted = await provider.AdoptLocalActivationAsync(l.ProductId, l.DisplayKey, l.ActivationId, l.Variant, l.PluginName);
                        // Calm passive read from memory (<1ms), without blocking or forcing network
                        var localStatus = await provider.ValidateAsync(l.ProductId, l.ProductData, l.Variant, l.PluginName);
                        if (!adopted)
                        {
                            adopted = await provider.AdoptLocalActivationAsync(l.ProductId, l.DisplayKey, l.ActivationId, l.Variant, l.PluginName);
                        }

                        if (adopted)
                        {
                            var localId = await provider.LocalActivationIdentifierAsync(l.ProductId, l.Variant, l.PluginName);
                            if (!string.IsNullOrEmpty(localId))
                            {
                                l.ActivationId = localId;
                            }
                            sdkStatus = localStatus;
                        }
                        else
                        {
                            // In macOS parity: guard ownsThisKey else { continue }
                            // When local activation state is not about this key or in flux, skip this cycle.
                            continue;
                        }
                    }
                    else
                    {
                        sdkStatus = await provider.ValidateAsync(l.ProductId, l.ProductData);
                    }
                    if (!Licenses.Contains(l))
                    {
                        continue;
                    }
                    switch (sdkStatus)
                    {
                        case SdkLicenseStatus.Active:
                        case SdkLicenseStatus.GenuineGracePeriod:
                            l.IsRevoked = false;
                            if (l.IsOfflineGraceExpired)
                            {
                                l.IsOfflineGraceExpired = false;
                                changed = true;
                            }
                            if (!l.InstallationFailed)
                            {
                                l.ClearWarningOrErrorFeedback();
                            }
                            if (l.LifecycleState == PluginLifecycleState.Suspended)
                            {
                                l.LifecycleState = string.IsNullOrWhiteSpace(l.AvailableVersion)
                                    ? PluginLifecycleState.Active
                                    : PluginLifecycleState.UpdateAvailable;
                                l.FeedbackMessage = "Status updated";
                                l.FeedbackBrush = Brushes.StatusActive;
                                changed = true;
                            }
                            if (l.Runtime == LicenseRuntime.NexkeyRuntimeV1)
                            {
                                var info = await provider.GetLicenseInfoAsync(l.ProductId, l.DisplayKey, l.Variant, l.PluginName);
                                if (info != null && Licenses.Contains(l))
                                {
                                    if (!string.IsNullOrEmpty(info.ActivationUsage) && l.ActivationUsage != info.ActivationUsage)
                                    {
                                        l.ActivationUsage = info.ActivationUsage;
                                        changed = true;
                                    }
                                    if (info.Edition.HasValue && l.Edition != info.Edition.Value)
                                    {
                                        var oldEdition = l.Edition;
                                        l.Edition = info.Edition.Value;
                                        if ((oldEdition == LicenseEdition.Demo || oldEdition == LicenseEdition.Trial) && l.Edition == LicenseEdition.Full)
                                        {
                                            l.FeedbackMessage = "Upgraded to Full!";
                                            l.FeedbackBrush = Brushes.StatusActive;
                                        }
                                        if ((oldEdition == LicenseEdition.Beta) != (l.Edition == LicenseEdition.Beta))
                                        {
                                            betaChannelChanged = true;
                                        }
                                        changed = true;
                                    }
                                    l.ApplyOfflineWindow(info.OfflineSyncAfter, info.OfflineValidUntil, info.OfflineIssuedAt);
                                }
                            }
                            break;
                        case SdkLicenseStatus.OfflineGraceExpired:
                            l.IsRevoked = false;
                            if (!l.IsOfflineGraceExpired)
                            {
                                l.IsOfflineGraceExpired = true;
                                changed = true;
                            }
                            if (l.Runtime == LicenseRuntime.NexkeyRuntimeV1)
                            {
                                var expiredInfo = await provider.GetLicenseInfoAsync(l.ProductId, l.DisplayKey, l.Variant, l.PluginName);
                                if (expiredInfo != null && Licenses.Contains(l))
                                {
                                    l.ApplyOfflineWindow(expiredInfo.OfflineSyncAfter, expiredInfo.OfflineValidUntil, expiredInfo.OfflineIssuedAt);
                                }
                            }
                            break;
                        case SdkLicenseStatus.Suspended:
                            l.IsOfflineGraceExpired = false;
                            l.ClearOfflineWindow();
                            if (l.LifecycleState != PluginLifecycleState.Suspended)
                            {
                                l.LifecycleState = PluginLifecycleState.Suspended;
                                l.FeedbackMessage = "Suspended key";
                                l.FeedbackBrush = Brushes.StatusWarning;
                                changed = true;
                            }
                            if (l.Runtime == LicenseRuntime.NexkeyRuntimeV1)
                            {
                                var suspendedInfo = await provider.GetLicenseInfoAsync(l.ProductId, l.DisplayKey, l.Variant, l.PluginName);
                                if (suspendedInfo != null && Licenses.Contains(l))
                                {
                                    if (!string.IsNullOrEmpty(suspendedInfo.ActivationUsage) && l.ActivationUsage != suspendedInfo.ActivationUsage)
                                    {
                                        l.ActivationUsage = suspendedInfo.ActivationUsage;
                                        changed = true;
                                    }
                                    if (suspendedInfo.Edition.HasValue && l.Edition != suspendedInfo.Edition.Value)
                                    {
                                        l.Edition = suspendedInfo.Edition.Value;
                                        changed = true;
                                    }
                                }
                            }
                            break;
                        case SdkLicenseStatus.Revoked:
                            l.IsOfflineGraceExpired = false;
                            l.ClearOfflineWindow();
                            MarkLicenseRevoked(l);
                            changed = true;
                            break;
                        case SdkLicenseStatus.Expired:
                            l.IsOfflineGraceExpired = false;
                            l.ClearOfflineWindow();
                            l.AvailableVersion = null;
                            l.AvailableReleaseId = null;
                            l.LifecycleState = PluginLifecycleState.Deactivating;
                            l.FeedbackMessage = "This license is not available for activation.";
                            l.FeedbackBrush = Brushes.StatusError;
                            changed = true;
                            break;
                        case SdkLicenseStatus.NotActivated:
                            // In macOS parity: transient network failure, Cryptlex rate limit,
                            // or offline state during SDK poll skips the cycle without modifying local license state.
                            continue;
                        case SdkLicenseStatus.DeactivatedRemotely:
                            l.IsOfflineGraceExpired = false;
                            l.ClearOfflineWindow();
                            // DeactivatedRemotely is NOT revoked — the seat
                            // was released elsewhere (backOffice, another
                            // machine, an offline proof), and the user can
                            // take it back by activating again. Reusing the
                            // Deactivating lifecycle is deliberate: it puts the card
                            // into the non-terminal "needs re-activation" state without
                            // injecting a false error into the UI.
                            l.AvailableVersion = null;
                            l.AvailableReleaseId = null;
                            l.ActivationId = null;
                            l.LifecycleState = PluginLifecycleState.Deactivating;
                            if (string.IsNullOrWhiteSpace(l.DeactivationDate))
                            {
                                l.DeactivationDate = CurrentTimestamp();
                            }
                            changed = true;
                            break;
                    }
                }

                if (changed)
                {
                    SaveLicenses();
                }

                foreach (var item in Licenses)
                {
                    item.RefreshOfflineWindowPresentation();
                }
                if (!_startupSdkSyncInFlight)
                {
                    EvaluateOfflineWindowNotifications();
                }
            }
            finally
            {
                _isSdkSnapshotRefreshRunning = false;
            }

            if (_pendingSdkSnapshotRefresh)
            {
                _pendingSdkSnapshotRefresh = false;
                await RefreshSDKSnapshotAsync();
                return;
            }

            if (betaChannelChanged && IsNetworkAvailable && !_isSyncRunning)
            {
                _ = SyncAllLicensesAsync(trigger: "edition-change");
            }
        }

        private async Task RunOnDispatcherAsync(Func<Task> action)
        {
            if (_disposed)
            {
                return;
            }

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            {
                return;
            }

            if (dispatcher.CheckAccess())
            {
                await action();
                return;
            }

            try
            {
                await dispatcher.InvokeAsync(async () =>
                {
                    if (!_disposed)
                    {
                        await action();
                    }
                }).Task.Unwrap();
            }
            catch (OperationCanceledException)
            {
                // Dispatcher shut down while queued work was pending.
            }
        }

        public void Dispose()
        {
            _disposed = true;
            NexKeyRuntimeProvider.OnLicenseSynced -= OnNexKeyLicenseSynced;
            _uiTimer?.Stop();
            _heartbeatTimer?.Dispose();
            _offlineWindowCheckTimer?.Dispose();
            _licenseRuntimeRouter.Dispose();
        }

        private void OnNexKeyLicenseSynced(string tenantId, string? variant)
        {
            _ = RunOnDispatcherAsync(async () =>
            {
                await HandleNexKeyLicenseSyncedAsync(tenantId, variant);
            });
        }

        private async Task HandleNexKeyLicenseSyncedAsync(string tenantId, string? variant)
        {
            await RefreshSDKSnapshotAsync();
        }

        public void SelectLicense(PluginLicenseItem license, bool ignoreBusy = false)
        {
            if (IsBusy && !ignoreBusy)
            {
                return;
            }

            if (!license.InstallationFailed &&
                license.LifecycleState is PluginLifecycleState.Active or PluginLifecycleState.UpdateAvailable)
            {
                license.ClearWarningOrErrorFeedback();
            }

            SelectedLicense = license;
        }

        /// <summary>
        /// Routes `mcnexus://updates/&lt;tenantId&gt;?artifact=…&amp;release=…`
        /// (backlog item 4 — see the mirrored handling in ContentView.swift's
        /// handleDeepLink on macOS). This NAVIGATES rather than installs: the
        /// manifest is public and unsigned by design (SPEC_UPDATES_NOTICES.md),
        /// so "version X exists" is not authorization to install it, and the
        /// click originates from inside a running OFX host that this app
        /// never checks before replacing plugin bundles. Selecting the
        /// matching card and refreshing is what surfaces the existing
        /// "Update Available" button for the user to confirm.
        ///
        /// `notices` is intentionally not routed here: the shipping plugin
        /// build listens to the release channel only
        /// (`MC_NEXKEY_NOTICE_CHANNEL=0`), so it has no traffic today, and a
        /// notice carries no tenant to select by.
        ///
        /// `artifact` and `release` in the query string are never read — the
        /// link only ever needs to say WHICH TENANT, not what to install.
        /// </summary>
        public void HandleDeepLink(Uri uri)
        {
            if (string.Equals(uri.Host, "open", StringComparison.OrdinalIgnoreCase))
            {
                OnAppActivated();
                return;
            }

            if (!string.Equals(uri.Host, "updates", StringComparison.OrdinalIgnoreCase))
            {
                System.Diagnostics.Debug.WriteLine($"[DeepLink] Unrouted deep link host: {uri.Host}");
                return;
            }

            var tenant = uri.AbsolutePath.Trim('/');
            var variant = ExtractQueryParameter(uri, "variant");
            if (!string.IsNullOrEmpty(tenant))
            {
                _ = CheckReleasesForTenantAsync(tenant, force: true, variant: variant);
            }
            else
            {
                OnAppActivated();
            }
        }

        private static string? ExtractQueryParameter(Uri uri, string name)
        {
            var query = uri.Query;
            if (string.IsNullOrEmpty(query)) return null;

            foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = part.IndexOf('=');
                var rawKey = eq >= 0 ? part[..eq] : part;
                if (!string.Equals(Uri.UnescapeDataString(rawKey), name, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var rawVal = eq >= 0 ? part[(eq + 1)..] : string.Empty;
                var decoded = Uri.UnescapeDataString(rawVal.Replace('+', ' '));
                return string.IsNullOrWhiteSpace(decoded) ? null : decoded;
            }

            return null;
        }

        public async Task CheckReleasesForTenantAsync(string tenantId, bool force = true, string? variant = null)
        {
            if (string.IsNullOrWhiteSpace(tenantId)) return;

            var match = (!string.IsNullOrWhiteSpace(variant)
                ? Licenses.FirstOrDefault(l =>
                    string.Equals(l.TenantId, tenantId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(l.Variant, variant, StringComparison.OrdinalIgnoreCase))
                : null)
                ?? Licenses.FirstOrDefault(l => string.Equals(l.TenantId, tenantId, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                SelectLicense(match, ignoreBusy: true);
            }
            else
            {
                System.Diagnostics.Debug.WriteLine($"[DeepLink] updates deep link: no license matched tenantId={tenantId}");
            }

            try
            {
                var checkItems = new List<ReleasesCheckItemDto>();
                if (match != null)
                {
                    checkItems.Add(new ReleasesCheckItemDto
                    {
                        Key = match.DisplayKey,
                        TenantId = match.TenantId,
                        InstalledVersion = match.InstalledVersion,
                        ProductName = match.PluginName,
                        Edition = match.Edition.ToString().ToLowerInvariant()
                    });
                }
                else
                {
                    checkItems.Add(new ReleasesCheckItemDto
                    {
                        Key = tenantId,
                        TenantId = tenantId,
                        InstalledVersion = "0.0.0",
                        ProductName = tenantId,
                        Edition = "standard"
                    });
                }

                var response = await _backendService.CheckReleasesAsync(new ReleasesCheckRequestDto
                {
                    Platform = "windows",
                    Items = checkItems
                });

                if (response?.Catalogs != null)
                {
                    _cachedReleasesCheckResponse ??= new ReleasesCheckResponseDto { Catalogs = new Dictionary<string, ReleasesCheckCatalogDto>(StringComparer.OrdinalIgnoreCase) };
                    foreach (var pair in response.Catalogs)
                    {
                        _cachedReleasesCheckResponse.Catalogs[pair.Key] = pair.Value;
                    }
                    if (match is not null)
                    {
                        System.Windows.Application.Current.Dispatcher.Invoke(() =>
                        {
                            if (Licenses.Contains(match) &&
                                match.LifecycleState is PluginLifecycleState.Active or PluginLifecycleState.UpdateAvailable)
                            {
                                ApplyReleasesToLicense(match, response, null, null);
                                SaveLicenses();
                            }
                        });
                    }
                }
            }
            catch
            {
                // Non-fatal: offline or transient network error degrades to cached state
            }
        }

        private static void ApplyReleasesToLicense(
            PluginLicenseItem lic,
            ReleasesCheckResponseDto? checkResponse,
            List<AppBackendReleaseDto>? directReleases,
            List<string>? entitlements)
        {
            List<AppBackendReleaseDto>? rawReleases = null;
            if (checkResponse?.Catalogs != null && !string.IsNullOrWhiteSpace(lic.TenantId) &&
                checkResponse.Catalogs.TryGetValue(lic.TenantId, out var catalog) &&
                catalog.Releases.Count > 0)
            {
                var targetProductName = lic.PluginName ?? string.Empty;
                var targetSlug = new string(targetProductName.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();

                var matchingReleases = catalog.Releases.Where(release =>
                {
                    if (string.IsNullOrWhiteSpace(targetSlug)) return true;

                    if (release.RequiredEntitlements != null && release.RequiredEntitlements.Count > 0 &&
                        entitlements != null && entitlements.Count > 0)
                    {
                        var ownedSet = new HashSet<string>(entitlements.Select(e => e.Trim().ToLowerInvariant()));
                        if (release.RequiredEntitlements.Any(req => ownedSet.Contains(req.Trim().ToLowerInvariant())))
                            return true;
                    }

                    if (!string.IsNullOrWhiteSpace(release.DisplayName))
                    {
                        var normDisp = new string(release.DisplayName.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
                        if (normDisp == targetSlug || targetSlug.Contains(normDisp) || normDisp.Contains(targetSlug))
                            return true;
                    }

                    var normName = new string(release.Name.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
                    return normName.Contains(targetSlug) || targetSlug.Contains(normName);
                }).ToList();

                rawReleases = matchingReleases.Count > 0 ? matchingReleases : catalog.Releases;
            }
            else if (directReleases != null && directReleases.Count > 0)
            {
                rawReleases = directReleases;
            }

            if (rawReleases != null)
            {
                var releases = rawReleases
                    .Where(release => string.Equals(release.Platform, "windows", StringComparison.OrdinalIgnoreCase))
                    .Where(release => lic.Edition == LicenseEdition.Beta || !string.Equals(release.Channel, "beta", StringComparison.OrdinalIgnoreCase))
                    .Select(release => new ReleaseVersionInfo(release.Version, string.IsNullOrWhiteSpace(release.Channel) ? "stable" : release.Channel!, release.Id))
                    .Where(release => !string.IsNullOrWhiteSpace(release.Version))
                    .GroupBy(release => release.Version, StringComparer.OrdinalIgnoreCase)
                    .Select(group => group.First())
                    .OrderByDescending(release => release.Version, VersionSortKeyComparer.Instance)
                    .ToList();

                if (releases.Count > 0)
                {
                    var latest = releases[0];
                    var previousVersions = releases.Skip(1).ToArray();

                    // Update previous versions collection on the license
                    lic.PreviousVersions.Clear();
                    foreach (var prev in previousVersions)
                    {
                        lic.PreviousVersions.Add(prev);
                    }

                    // Check if we have an update
                    var installedVer = lic.InstalledVersion;
                    if (!string.IsNullOrWhiteSpace(installedVer) &&
                        VersionSortKeyComparer.Instance.Compare(latest.Version, installedVer) > 0)
                    {
                        lic.AvailableVersion = latest.Version;
                        lic.AvailableReleaseId = latest.ReleaseId;

                        // If currently active, change status to UpdateAvailable
                        if (lic.LifecycleState == PluginLifecycleState.Active)
                        {
                            lic.LifecycleState = PluginLifecycleState.UpdateAvailable;
                        }
                    }
                    else
                    {
                        lic.AvailableVersion = null;
                        lic.AvailableReleaseId = null;
                        if (lic.LifecycleState == PluginLifecycleState.UpdateAvailable)
                        {
                            lic.LifecycleState = PluginLifecycleState.Active;
                        }
                    }
                }
            }
        }

        public async Task ActivateLicenseAsync(Action scrollToStatus)
        {
            var normalizedKey = LicenseKeyInput.Trim().ToUpperInvariant();
            if (!HasMachineFingerprint)
            {
                ActivationErrorMessage = "Machine fingerprint unavailable. Activation requires a real Windows hardware UUID.";
                return;
            }

            if (!KeyRegex.IsMatch(normalizedKey))
            {
                ActivationErrorMessage = "Invalid key format. Expected XXXXXX-XXXXXX-XXXXXX-XXXXXX-XXXXXX-XXXXXXXX.";
                return;
            }

            var keyHash = LicenseKeyIdentity.Hash(normalizedKey);
            foreach (var license in Licenses)
            {
                if (string.Equals(license.LicenseKeyHash, keyHash, StringComparison.OrdinalIgnoreCase))
                {
                    ActivationErrorMessage = "This license key is already active in the manager.";
                    return;
                }
            }

            // Instantly transition UI to Activating status checklist panel
            var newLicense = PluginLicenseItem.Create(
                "Validating license...",
                "",
                LicenseEdition.Full,
                PluginLifecycleState.Activating,
                normalizedKey,
                null,
                null,
                null,
                null,
                DateTime.Now.ToString("dd/MM/yyyy HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
                DateTime.Now.ToString("dd/MM/yyyy HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
                "--",
                Array.Empty<ReleaseVersionInfo>(),
                false);

            Licenses.Insert(0, newLicense);
            RefreshCollectionState();
            SelectedLicense = newLicense;
            IsShowingActivationPanel = false;
            LicenseKeyInput = string.Empty;
            ActivationErrorMessage = null;
            SupportCodeText = string.Empty;
            scrollToStatus();

            _installationRetryContexts[newLicense.Id] = InstallationRetryContext.CaptureNewActivation();
            var result = await RunWorkflowAsync(newLicense, null, null, activateOnMachine: true);
            if (result.Success)
            {
                CommitPendingInstall(newLicense.Id);
                _installationRetryContexts.Remove(newLicense.Id);
                await Task.Delay(1500);
                newLicense.InstalledVersion = result.TargetVersion;
                newLicense.InstalledReleaseId = result.TargetReleaseId;
                newLicense.InstallationTargetVersion = null;

                if (!string.IsNullOrWhiteSpace(result.LatestVersion) && 
                    !string.Equals(result.TargetVersion, result.LatestVersion, StringComparison.OrdinalIgnoreCase))
                {
                    newLicense.AvailableVersion = result.LatestVersion;
                    newLicense.AvailableReleaseId = result.LatestReleaseId;
                    newLicense.LifecycleState = PluginLifecycleState.UpdateAvailable;
                }
                else
                {
                    newLicense.AvailableVersion = null;
                    newLicense.AvailableReleaseId = null;
                    newLicense.LifecycleState = PluginLifecycleState.Active;
                }

                newLicense.FeedbackMessage = result.SuccessMessage ?? "Installation completed successfully";
                newLicense.FeedbackBrush = Brushes.StatusActive;
                SetInstallationInteractionLock(false);
                SaveLicenses();
            }
        }

        private static string? ComputeMachineBinding(string? tenantId)
        {
            return MachineFingerprintService.ComputeMachineBinding(tenantId);
        }

        private async Task<BackendActivationValidation> ValidateInstallationWithBackendAsync(string normalizedKey, bool activateOnMachine, string? tenantId = null, IEnumerable<ReleaseVersionInfo>? cachedReleases = null)
        {
            var response = await _backendService.ValidateInstallationAsync(new ValidateInstallationRequestDto
            {
                Key = normalizedKey,
                MachineFingerprint = HashedMachineFingerprint,
                MachineBinding = ComputeMachineBinding(tenantId),
                ActivateOnMachine = activateOnMachine
            });

            if (!string.IsNullOrWhiteSpace(response.SessionToken) && response.ExpiresIn.GetValueOrDefault() > 0)
            {
                _backendService.SessionTokens.Store(response.SessionToken, response.ExpiresIn.Value, normalizedKey);
            }

            var isBeta = string.Equals(response.Edition, "beta", StringComparison.OrdinalIgnoreCase);
            var releases = response.Releases
                .Where(release => string.Equals(release.Platform, "windows", StringComparison.OrdinalIgnoreCase))
                .Where(release => isBeta || !string.Equals(release.Channel, "beta", StringComparison.OrdinalIgnoreCase))
                .Select(release => new ReleaseVersionInfo(release.Version, string.IsNullOrWhiteSpace(release.Channel) ? "stable" : release.Channel!, release.Id))
                .Where(release => !string.IsNullOrWhiteSpace(release.Version))
                .GroupBy(release => release.Version, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .OrderByDescending(release => release.Version, VersionSortKeyComparer.Instance)
                .ToList();

            // Port of macOS LicenseWorkflowCoordinator: if the backend response returned no releases
            // (e.g. transient GitHub rate limiting on edge Worker), fall back to cached releases.
            if (releases.Count == 0 && cachedReleases != null)
            {
                releases.AddRange(cachedReleases
                    .Where(release => !string.IsNullOrWhiteSpace(release.Version))
                    .GroupBy(release => release.Version, StringComparer.OrdinalIgnoreCase)
                    .Select(group => group.First())
                    .OrderByDescending(release => release.Version, VersionSortKeyComparer.Instance));
            }

            var latest = releases.Count > 0 ? releases[0] : null;
            var previousVersions = releases.Count > 1
                ? releases
                    .Skip(1)
                    .Where(r => latest != null && !string.Equals(r.Version, latest.Version, StringComparison.OrdinalIgnoreCase))
                    .Take(5)
                    .ToArray()
                : Array.Empty<ReleaseVersionInfo>();
            var pluginName = string.IsNullOrWhiteSpace(response.Product.Name) ? "MC Plugin" : response.Product.Name;

            return new BackendActivationValidation(
                pluginName,
                response.Product.ProductId,
                EditionFromBackend(response.Edition),
                latest?.Version,
                latest?.ReleaseId,
                latest?.Channel ?? "stable",
                response.ActivationUsage,
                previousVersions,
                response.Message?.Message,
                response.SkipLocalActivation.GetValueOrDefault(false),
                response.Product.ProductData,
                response.Product.PurchaseUrl,
                LicenseRuntimeWire.FromWireValue(response.Licensing?.Runtime),
                response.TenantId,
                response.Entitlements);
        }

        /// <summary>
        /// Ports the "silent-unlicensed" fix from the macOS bridge (Fase 5,
        /// 27/08). The backend's <c>activateOnMachine: false</c> means "our
        /// records say this machine already holds a seat" — true for the
        /// legacy runtime, whose only local state IS the backend's records.
        /// For a NexKeyRuntime-routed license that is not enough: without
        /// this check, a machine that lost its local receipt (a fresh
        /// install after the app data was wiped, a migration edge case)
        /// would skip activation entirely and end up with no seat and no
        /// local receipt, while the workflow still reports success.
        /// </summary>
        private async Task<bool> NeedsLocalActivationDespiteBackendAsync(PluginLicenseItem license)
        {
            if (license.Runtime != LicenseRuntime.NexkeyRuntimeV1)
            {
                return false;
            }

            var provider = _licenseRuntimeRouter.Provider(license.Runtime);
            if (provider is null)
            {
                return false;
            }

            var status = await provider.ValidateAsync(license.ProductId, license.ProductData, license.Variant, license.PluginName);
            return status is not (SdkLicenseStatus.Active or SdkLicenseStatus.GenuineGracePeriod);
        }

        /// <summary>
        /// Fase 5 / D42. No-op for every runtime except NexKeyRuntime — the
        /// legacy and Cryptlex paths have nothing to migrate. Swallows every
        /// failure by design: migrate-binding is best-effort, and a
        /// transport error here must not block the SDK activation that
        /// follows (worst case on failure is the pre-Fase-5 seat behavior
        /// for this one machine, not a broken install).
        /// </summary>
        private async Task MigrateBindingBestEffortAsync(PluginLicenseItem license)
        {
            if (license.Runtime != LicenseRuntime.NexkeyRuntimeV1)
            {
                return;
            }

            try
            {
                var sessionToken = _backendService.SessionTokens.TokenFor(license.DisplayKey);
                if (string.IsNullOrWhiteSpace(sessionToken))
                {
                    return;
                }

                var machineBinding = ComputeMachineBinding(license.TenantId);
                if (string.IsNullOrWhiteSpace(machineBinding))
                {
                    return;
                }

                await _backendService.MigrateBindingAsync(machineBinding, sessionToken);
            }
            catch
            {
                // Best-effort by contract (D42).
            }
        }

        /// <summary>
        /// Caches what <see cref="NexKeyRuntimeProvider"/> needs before
        /// activate(): the derived ProductData blob, the tenant, and the
        /// entitlement the SDK calls the "variant". Port of macOS's
        /// <c>cacheNexKeyConfiguration</c>.
        ///
        /// Writes only a complete triple, and never clears an incomplete
        /// one: a backend that cannot derive the blob answers
        /// <c>productData: null</c> rather than failing the request, and
        /// overwriting a good cached entry with that would take a working
        /// install offline over one response that could not answer.
        /// </summary>
        private void CacheNexKeyConfiguration(string productId, string? tenantId, List<string>? entitlements, string? productData, string? variantOverride = null)
        {
            var trimmedTenantId = tenantId?.Trim();
            var trimmedProductData = productData?.Trim();
            if (string.IsNullOrEmpty(trimmedTenantId) || string.IsNullOrEmpty(trimmedProductData))
            {
                return;
            }

            // The SDK takes ONE variant and the backend guarantees exactly
            // one download entitlement per OpenKey license, so
            // first-non-empty is the whole rule. The default matches the
            // backend's own DEFAULT_DOWNLOAD_ENTITLEMENT and covers a
            // response too old to carry the field.
            var variant = variantOverride;
            if (string.IsNullOrEmpty(variant))
            {
                variant = entitlements?
                    .Select(e => e.Trim())
                    .FirstOrDefault(e => !string.IsNullOrEmpty(e))
                    ?? "download:default";
            }

            try
            {
                var entry = new NexKeyProductDataEntry(trimmedTenantId, variant, trimmedProductData);
                _nexKeyRuntimeConfigurationStore.Save(entry, productId, variant);
                if (string.IsNullOrEmpty(variant) || variant == "download:default" || _nexKeyRuntimeConfigurationStore.Load(productId) == null)
                {
                    _nexKeyRuntimeConfigurationStore.Save(entry, productId);
                }
            }
            catch
            {
                // Not fatal: the resolver falls back to the compiled-in
                // catalog, and the next validate/sync tries again.
            }
        }

        public async Task ExecutePrimaryActionAsync(Action scrollToStatus)
        {
            if (SelectedLicense == null)
            {
                return;
            }

            if (SelectedLicense.LifecycleState == PluginLifecycleState.UpdateAvailable)
            {
                await InstallUpdateAsync(SelectedLicense, scrollToStatus);
                return;
            }

            if (SelectedLicense.LifecycleState == PluginLifecycleState.Deactivating && !SelectedLicense.IsCorrupted)
            {
                await RetryInstallationAsync(scrollToStatus);
                return;
            }

            if (SelectedLicense.HasSavedLicense &&
                !SelectedLicense.HasInstalledPlugin &&
                !SelectedLicense.IsCorrupted &&
                !SelectedLicense.IsRevoked &&
                SelectedLicense.LifecycleState != PluginLifecycleState.Suspended)
            {
                await RetryInstallationAsync(scrollToStatus);
            }
        }

        public async Task RetryInstallationAsync(Action scrollToStatus)
        {
            _backendService.ClearRateLimitCooldown();
            if (SelectedLicense == null || SelectedLicense.IsCorrupted)
            {
                return;
            }

            if (_installationRetryContexts.TryGetValue(SelectedLicense.Id, out var retryContext))
            {
                if (retryContext.RemoveLicenseOnCancel)
                {
                    await RunNewActivationRetryAsync(SelectedLicense, scrollToStatus, retryContext);
                    return;
                }

                await InstallUpdateAsync(
                    SelectedLicense,
                    scrollToStatus,
                    retryContext.TargetVersion,
                    retryContext.IsPreviousVersion,
                    retryContext.TargetReleaseId,
                    keepExistingRetryContext: true);
                return;
            }

            var targetVersion = SelectedLicense.LifecycleState == PluginLifecycleState.Deactivating ? null : SelectedLicense.AvailableVersion ?? SelectedLicense.InstalledVersion;
            await InstallUpdateAsync(SelectedLicense, scrollToStatus, targetVersion);
        }

        public async Task InstallPreviousVersionAsync(ReleaseVersionInfo version, Action scrollToStatus)
        {
            if (SelectedLicense == null)
            {
                return;
            }

            // Mirrors macOS: close dropdown immediately before starting workflow
            SelectedLicense.IsShowingPreviousVersions = false;

            await InstallUpdateAsync(SelectedLicense, scrollToStatus, version.Version, isPreviousVersion: true);
        }

        private async Task InstallUpdateAsync(
            PluginLicenseItem license,
            Action scrollToStatus,
            string? targetVersion = null,
            bool isPreviousVersion = false,
            string? targetReleaseIdOverride = null,
            bool keepExistingRetryContext = false)
        {
            string? targetReleaseId = targetReleaseIdOverride;
            if (!string.IsNullOrEmpty(targetVersion))
            {
                if (!string.IsNullOrWhiteSpace(targetReleaseIdOverride))
                {
                    targetReleaseId = targetReleaseIdOverride;
                }
                else if (targetVersion == license.AvailableVersion && !string.IsNullOrWhiteSpace(license.AvailableReleaseId))
                {
                    targetReleaseId = license.AvailableReleaseId;
                }
                else if (targetVersion == license.InstalledVersion && !string.IsNullOrWhiteSpace(license.InstalledReleaseId))
                {
                    targetReleaseId = license.InstalledReleaseId;
                }
                else
                {
                    var matchedPrev = license.PreviousVersions.FirstOrDefault(v => v.Version == targetVersion);
                    if (matchedPrev != null && !string.IsNullOrWhiteSpace(matchedPrev.ReleaseId))
                    {
                        targetReleaseId = matchedPrev.ReleaseId;
                    }
                }
            }

            var previous = license.InstalledVersion;
            var previousReleaseId = license.InstalledReleaseId;
            var displayTargetVersion = targetVersion ?? license.AvailableVersion;
            var activateOnMachine = license.LifecycleState == PluginLifecycleState.Deactivating;
            if (!keepExistingRetryContext || !_installationRetryContexts.TryGetValue(license.Id, out var retryContext))
            {
                retryContext = InstallationRetryContext.Capture(
                    license,
                    targetVersion,
                    targetReleaseId,
                    isPreviousVersion,
                    activateOnMachine);
                _installationRetryContexts[license.Id] = retryContext;
            }
            else
            {
                if (!RollbackPendingInstall(license, restoreStateForRetry: true))
                {
                    return;
                }

                activateOnMachine = retryContext.ActivateOnMachine;
            }

            // Mirrors macOS: close dropdown immediately
            license.IsShowingPreviousVersions = false;
            license.InstallationTargetVersion = displayTargetVersion;
            scrollToStatus();

            var result = await RunWorkflowAsync(license, targetReleaseId, targetVersion, activateOnMachine);
            if (!result.Success)
            {
                return;
            }

            CommitPendingInstall(license.Id);
            _installationRetryContexts.Remove(license.Id);

            if (!string.IsNullOrWhiteSpace(previous) && previous != result.TargetVersion)
            {
                license.PreviousVersions.Insert(0, new ReleaseVersionInfo(previous, "stable", previousReleaseId ?? string.Empty));
            }

            await Task.Delay(1500);
            license.InstalledVersion = result.TargetVersion;
            license.InstalledReleaseId = result.TargetReleaseId;
            license.InstallationTargetVersion = null;
            license.IsShowingPreviousVersions = false;
            license.PluginUpdateDate = DateTime.Now.ToString("dd/MM/yyyy HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
            license.DeactivationDate = null;
            license.FeedbackMessage = result.SuccessMessage ?? "Installation completed successfully";
            license.FeedbackBrush = Brushes.StatusActive;

            if (isPreviousVersion && !string.IsNullOrWhiteSpace(result.LatestVersion) && 
                !string.Equals(result.TargetVersion, result.LatestVersion, StringComparison.OrdinalIgnoreCase))
            {
                // Mirrors macOS installPreviousVersion: if the installed version is not the latest known,
                // expose the latest as AvailableVersion and switch to UpdateAvailable state.
                license.AvailableVersion = result.LatestVersion;
                license.AvailableReleaseId = result.LatestReleaseId;
                license.LifecycleState = PluginLifecycleState.UpdateAvailable;
            }
            else
            {
                license.AvailableVersion = null;
                license.AvailableReleaseId = null;
                license.LifecycleState = PluginLifecycleState.Active;
            }

            SetInstallationInteractionLock(false);
            SaveLicenses();
        }

        private async Task RunNewActivationRetryAsync(
            PluginLicenseItem license,
            Action scrollToStatus,
            InstallationRetryContext retryContext)
        {
            if (!RollbackPendingInstall(license, restoreStateForRetry: true))
            {
                return;
            }

            license.InstallationTargetVersion = retryContext.TargetVersion ?? license.InstallationTargetVersion;
            scrollToStatus();
            var result = await RunWorkflowAsync(
                license,
                retryContext.TargetReleaseId,
                retryContext.TargetVersion,
                activateOnMachine: true);
            if (!result.Success)
            {
                return;
            }

            CommitPendingInstall(license.Id);
            _installationRetryContexts.Remove(license.Id);

            await Task.Delay(1500);
            license.InstalledVersion = result.TargetVersion;
            license.InstalledReleaseId = result.TargetReleaseId;
            license.InstallationTargetVersion = null;

            if (!string.IsNullOrWhiteSpace(result.LatestVersion) &&
                !string.Equals(result.TargetVersion, result.LatestVersion, StringComparison.OrdinalIgnoreCase))
            {
                license.AvailableVersion = result.LatestVersion;
                license.AvailableReleaseId = result.LatestReleaseId;
                license.LifecycleState = PluginLifecycleState.UpdateAvailable;
            }
            else
            {
                license.AvailableVersion = null;
                license.AvailableReleaseId = null;
                license.LifecycleState = PluginLifecycleState.Active;
            }

            license.FeedbackMessage = result.SuccessMessage ?? "Installation completed successfully";
            license.FeedbackBrush = Brushes.StatusActive;
            SetInstallationInteractionLock(false);
            SaveLicenses();
        }



        private async Task<(bool Success, string? TargetReleaseId, string? TargetVersion, string? LatestVersion, string? LatestReleaseId, string? SuccessMessage)> RunWorkflowAsync(
            PluginLicenseItem license,
            string? releaseId,
            string? targetVersion,
            bool activateOnMachine)
        {
            SetInstallationInteractionLock(true);
            IsBusy = true;
            license.BeginWorkflow();
            license.LifecycleState = PluginLifecycleState.Activating;
            string? downloadedZipPath = null;
            string? resolvedReleaseId = releaseId;
            string? resolvedTargetVersion = targetVersion;
            // PLAN_Release_Integrity_And_Listing.md §2.4: which channel rule
            // applies to the resolved release when its resolve-download
            // response carries no sha256. "stable" is the safe default —
            // resolved below once resolvedReleaseId is final.
            string resolvedChannel = "stable";
            string? latestVersion = null;
            string? latestReleaseId = null;
            string? successMessage = null;

            for (var i = 0; i < license.InstallationSteps.Count; i++)
            {
                var step = license.InstallationSteps[i];
                step.Status = InstallationStepStatus.Running;

                try
                {
                    if (step.Kind == InstallationStepKind.Validation)
                    {
                        if (!HasMachineFingerprint || string.IsNullOrWhiteSpace(HashedMachineFingerprint))
                        {
                            throw new InvalidOperationException("Machine fingerprint unavailable. Activation requires a real Windows hardware UUID.");
                        }

                        var validation = await ValidateInstallationWithBackendAsync(license.DisplayKey, activateOnMachine, license.TenantId, license.PreviousVersions);

                        await RunOnDispatcherAsync(() =>
                        {
                            license.PluginName = validation.PluginName;
                            license.ProductId = validation.ProductId;
                            license.Edition = validation.Edition;
                            license.SkipLocalActivation = validation.SkipLocalActivation;
                            license.ActivationUsage = validation.ActivationUsage;
                            license.ProductData = validation.ProductData;
                            license.PurchaseUrl = validation.PurchaseUrl;
                            license.Runtime = validation.Runtime;
                            license.TenantId = validation.TenantId;
                            if (validation.Runtime == LicenseRuntime.NexkeyRuntimeV1)
                            {
                                var entVariant = validation.Entitlements?
                                    .Select(e => e.Trim())
                                    .FirstOrDefault(e => !string.IsNullOrEmpty(e) && e.StartsWith("download:", StringComparison.OrdinalIgnoreCase));
                                if (!string.IsNullOrEmpty(entVariant))
                                {
                                    license.Variant = entVariant;
                                }
                                CacheNexKeyConfiguration(validation.ProductId, validation.TenantId, validation.Entitlements, validation.ProductData, license.Variant);
                            }

                            license.PreviousVersions.Clear();
                            foreach (var v in validation.PreviousVersions)
                            {
                                license.PreviousVersions.Add(v);
                            }
                            return Task.CompletedTask;
                        });

                        latestVersion = validation.TargetVersion;
                        latestReleaseId = validation.TargetReleaseId;

                        var hasExplicitTargetVersion = !string.IsNullOrWhiteSpace(targetVersion);
                        var hasExplicitReleaseId = !string.IsNullOrWhiteSpace(releaseId);
                        if (string.IsNullOrEmpty(resolvedReleaseId) ||
                            (!hasExplicitReleaseId && resolvedReleaseId == "rel_demo_version") ||
                            (!hasExplicitReleaseId && string.IsNullOrEmpty(license.InstalledVersion)))
                        {
                            resolvedReleaseId = validation.TargetReleaseId;
                        }
                        if (string.IsNullOrEmpty(resolvedTargetVersion) ||
                            (!hasExplicitTargetVersion && (resolvedTargetVersion == "1.0.0" || resolvedTargetVersion == "1.1.0")) ||
                            (!hasExplicitTargetVersion && string.IsNullOrEmpty(license.InstalledVersion)))
                        {
                            resolvedTargetVersion = validation.TargetVersion;
                        }
                        license.InstallationTargetVersion = resolvedTargetVersion;
                        successMessage = validation.SuccessMessage;

                        // Same lookup shape as macOS's ReleaseInfo.channel at
                        // its download call site: the target release itself
                        // carries the channel validation just resolved;
                        // anything else must be one of the previous versions
                        // that came back in the same response.
                        resolvedChannel = !string.IsNullOrEmpty(resolvedReleaseId) && string.Equals(resolvedReleaseId, validation.TargetReleaseId, StringComparison.OrdinalIgnoreCase)
                            ? validation.TargetChannel
                            : validation.PreviousVersions
                                .FirstOrDefault(v => string.Equals(v.ReleaseId, resolvedReleaseId, StringComparison.OrdinalIgnoreCase))
                                ?.Channel
                              ?? "stable";
                    }
                    else if (step.Kind == InstallationStepKind.Download)
                    {
                        if (string.IsNullOrWhiteSpace(resolvedReleaseId))
                        {
                            throw new InvalidOperationException("No releases available");
                        }

                        var token = _backendService.SessionTokens.TokenFor(license.DisplayKey);
                        var resolved = await _backendService.ResolveDownloadAsync(
                            resolvedReleaseId,
                            new ResolveDownloadRequestDto
                            {
                                Platform = "windows",
                                MachineFingerprint = HashedMachineFingerprint,
                                MachineBinding = ComputeMachineBinding(license.TenantId)
                            },
                            token);

                        step.ProgressValue = 0;
                        step.ProgressText = $"0% of {FormatBytes(resolved.FileSize.GetValueOrDefault())}";

                        var progressHandler = new Progress<DownloadProgress>(progress =>
                        {
                            step.ProgressValue = (int)(progress.Fraction * 100);
                            step.ProgressText = $"{FormatBytes(progress.BytesWritten)} of {FormatBytes(progress.BytesTotal)}";
                        });

                        downloadedZipPath = await _backendService.DownloadFileAsync(
                            resolved.Url,
                            resolved.Name,
                            progressHandler,
                            // Same `resolved` response as Url/FileSize above
                            // — never re-fetched (PLAN §4.2/§5.2).
                            expectedSha256: resolved.Sha256,
                            channel: resolvedChannel);
                    }
                    else if (step.Kind == InstallationStepKind.Install)
                    {
                        if (string.IsNullOrWhiteSpace(downloadedZipPath) || !File.Exists(downloadedZipPath))
                        {
                            throw new FileNotFoundException("Downloaded installer file not found.");
                        }

                        var previousBundles = license.InstalledBundleNames.ToList();
                        var installTransaction = await _installService.ExtractAndInstallTransactionalAsync(
                            downloadedZipPath,
                            resolvedTargetVersion,
                            previousBundles);
                        AttachInstallTransaction(license, installTransaction);
                        var installedBundles = installTransaction.InstalledBundleNames;
                        license.InstalledBundleNames.Clear();
                        if (installedBundles != null && installedBundles.Count > 0)
                        {
                            foreach (var bundleName in installedBundles)
                            {
                                license.InstalledBundleNames.Add(bundleName);
                            }
                        }
                        else
                        {
                            license.InstalledBundleNames.Add($"{license.PluginName}.ofx.bundle");
                        }

                        try
                        {
                            File.Delete(downloadedZipPath);
                        }
                        catch
                        {
                            // Suppress cleanup issues
                        }
                    }
                    else if (step.Kind == InstallationStepKind.Activation)
                    {
                        // Port of macOS LicenseWorkflowCoordinator's fix.
                        // SkipLocalActivation predates Fase 5 and is scoped to
                        // Cryptlex only — every OpenKey validate-installation
                        // response sets it `true` unconditionally, legacy
                        // included (appClient/src/providers/openkey.ts, all
                        // three success branches). A NexKeyRuntime-routed
                        // license needs the OPPOSITE of what that flag says
                        // here: D41 moved the real activation OFF
                        // validate-installation and onto the SDK, so this
                        // step — not a server flag — is what has to call it.
                        var needsLocalActivation = license.Runtime == LicenseRuntime.NexkeyRuntimeV1 || !license.SkipLocalActivation;

                        // activateOnMachine: false needed the same correction:
                        // it means "this machine already holds its seat",
                        // right for Cryptlex (whose validate-installation IS
                        // the record) but leaves NOBODY activating on the
                        // NexKeyRuntime path, where validate-installation
                        // writes nothing (D41 precheck). Ask the SDK locally
                        // instead of trusting the flag.
                        var shouldActivateLocally = activateOnMachine;
                        if (!shouldActivateLocally && license.Runtime == LicenseRuntime.NexkeyRuntimeV1)
                        {
                            shouldActivateLocally = await NeedsLocalActivationDespiteBackendAsync(license);
                        }

                        if (shouldActivateLocally && needsLocalActivation)
                        {
                            // D42 — migrate the legacy activation row to the
                            // SDK's binding before the SDK's own activate
                            // runs, so a 1-seat license does not appear to
                            // consume a second seat on this machine.
                            await MigrateBindingBestEffortAsync(license);

                            var provider = _licenseRuntimeRouter.Provider(license.Runtime);
                            if (provider != null)
                            {
                                if (license.Runtime == LicenseRuntime.NexkeyRuntimeV1 && provider is NexKeyRuntimeProvider nexKeyProvider)
                                {
                                    await nexKeyProvider.ActivateAsync(license.ProductId, license.DisplayKey, license.ProductData, HashedMachineFingerprint, license.Variant, license.PluginName);
                                    var localId = await nexKeyProvider.LocalActivationIdentifierAsync(license.ProductId, license.Variant, license.PluginName);
                                    if (!string.IsNullOrEmpty(localId))
                                    {
                                        license.ActivationId = localId;
                                    }
                                    var sdkInfo = await nexKeyProvider.GetLicenseInfoAsync(license.ProductId, license.DisplayKey, license.Variant, license.PluginName);
                                    if (sdkInfo != null)
                                    {
                                        if (!string.IsNullOrEmpty(sdkInfo.ActivationUsage))
                                        {
                                            license.ActivationUsage = sdkInfo.ActivationUsage;
                                        }
                                        license.ApplyOfflineWindow(sdkInfo.OfflineSyncAfter, sdkInfo.OfflineValidUntil, sdkInfo.OfflineIssuedAt);
                                    }
                                }
                                else
                                {
                                    await provider.ActivateAsync(license.ProductId, license.DisplayKey, license.ProductData, HashedMachineFingerprint);
                                }
                            }
                        }
                        else
                        {
                            step.ProgressText = needsLocalActivation
                                ? "License already active on this machine"
                                : "Bypassing local machine activation";
                        }
                    }
                    // Provide a small visual buffer so steps don't flash instantly
                    await Task.Delay(420);

                    step.Status = InstallationStepStatus.Completed;
                }
                catch (Exception error)
                {
                    var userMessage = UserFacingErrorMessage(error);
                    step.Status = InstallationStepStatus.Failed;
                    step.ErrorDetail = $"— {userMessage}";
                    step.ProgressText = userMessage;
                    license.FeedbackMessage = userMessage;
                    license.FeedbackBrush = Brushes.StatusError;
                    license.InstallationFailed = true;
                    IsBusy = false;
                    license.EndWorkflow();
                    RefreshCollectionState();
                    return (false, null, null, null, null, null);
                }
            }

            IsBusy = false;
            license.EndWorkflow();
            RefreshCollectionState();
            return (true, resolvedReleaseId, resolvedTargetVersion, latestVersion, latestReleaseId, successMessage);
        }

        private void AttachInstallTransaction(PluginLicenseItem license, InstallTransaction transaction)
        {
            if (_installationRetryContexts.TryGetValue(license.Id, out var retryContext))
            {
                retryContext.InstallTransaction = transaction;
                return;
            }

            _installService.CommitInstallTransaction(transaction);
        }

        private void CommitPendingInstall(Guid licenseId)
        {
            if (!_installationRetryContexts.TryGetValue(licenseId, out var retryContext))
            {
                return;
            }

            _installService.CommitInstallTransaction(retryContext.InstallTransaction);
            retryContext.InstallTransaction = null;
        }

        private bool RollbackPendingInstall(PluginLicenseItem license, bool restoreStateForRetry)
        {
            if (!_installationRetryContexts.TryGetValue(license.Id, out var retryContext) ||
                retryContext.InstallTransaction == null)
            {
                return true;
            }

            try
            {
                _installService.RollbackInstallTransaction(retryContext.InstallTransaction);
                retryContext.InstallTransaction = null;

                if (restoreStateForRetry)
                {
                    retryContext.RestoreBeforeRetry(license);
                }

                return true;
            }
            catch (Exception ex)
            {
                license.FeedbackMessage = $"Could not restore previous plugin files: {ex.Message}";
                license.FeedbackBrush = Brushes.StatusError;
                license.InstallationFailed = true;
                SetInstallationInteractionLock(true);
                IsBusy = false;
                RefreshCollectionState();
                return false;
            }
        }

        private sealed class InstallationRetryContext
        {
            private InstallationRetryContext(
                PluginLifecycleState previousLifecycleState,
                string? previousInstalledVersion,
                string? previousInstalledReleaseId,
                string? previousAvailableVersion,
                string? previousAvailableReleaseId,
                string? previousDeactivationDate,
                IReadOnlyList<ReleaseVersionInfo> previousVersions,
                IReadOnlyList<string> installedBundleNames,
                string? targetVersion,
                string? targetReleaseId,
                bool isPreviousVersion,
                bool activateOnMachine,
                bool removeLicenseOnCancel)
            {
                PreviousLifecycleState = previousLifecycleState;
                PreviousInstalledVersion = previousInstalledVersion;
                PreviousInstalledReleaseId = previousInstalledReleaseId;
                PreviousAvailableVersion = previousAvailableVersion;
                PreviousAvailableReleaseId = previousAvailableReleaseId;
                PreviousDeactivationDate = previousDeactivationDate;
                PreviousVersions = previousVersions;
                InstalledBundleNames = installedBundleNames;
                TargetVersion = targetVersion;
                TargetReleaseId = targetReleaseId;
                IsPreviousVersion = isPreviousVersion;
                ActivateOnMachine = activateOnMachine;
                RemoveLicenseOnCancel = removeLicenseOnCancel;
            }

            public PluginLifecycleState PreviousLifecycleState { get; }
            public string? PreviousInstalledVersion { get; }
            public string? PreviousInstalledReleaseId { get; }
            public string? PreviousAvailableVersion { get; }
            public string? PreviousAvailableReleaseId { get; }
            public string? PreviousDeactivationDate { get; }
            public IReadOnlyList<ReleaseVersionInfo> PreviousVersions { get; }
            public IReadOnlyList<string> InstalledBundleNames { get; }
            public string? TargetVersion { get; }
            public string? TargetReleaseId { get; }
            public bool IsPreviousVersion { get; }
            public bool ActivateOnMachine { get; }
            public bool RemoveLicenseOnCancel { get; }
            public InstallTransaction? InstallTransaction { get; set; }

            public static InstallationRetryContext Capture(
                PluginLicenseItem license,
                string? targetVersion,
                string? targetReleaseId,
                bool isPreviousVersion,
                bool activateOnMachine)
            {
                var previousVersions = license.PreviousVersions
                    .Select(version => new ReleaseVersionInfo(version.Version, version.Channel, version.ReleaseId))
                    .ToArray();
                var installedBundleNames = license.InstalledBundleNames.ToArray();

                return new InstallationRetryContext(
                    license.LifecycleState,
                    license.InstalledVersion,
                    license.InstalledReleaseId,
                    license.AvailableVersion,
                    license.AvailableReleaseId,
                    license.DeactivationDate,
                    previousVersions,
                    installedBundleNames,
                    targetVersion,
                    targetReleaseId,
                    isPreviousVersion,
                    activateOnMachine,
                    false);
            }

            public static InstallationRetryContext CaptureNewActivation()
            {
                return new InstallationRetryContext(
                    PluginLifecycleState.Idle,
                    null,
                    null,
                    null,
                    null,
                    null,
                    Array.Empty<ReleaseVersionInfo>(),
                    Array.Empty<string>(),
                    null,
                    null,
                    false,
                    true,
                    true);
            }

            public void RestoreOnCancel(PluginLicenseItem license)
            {
                RestoreBaseState(license);
                license.InstallationTargetVersion = null;
                license.InstallationFailed = false;
                license.FeedbackMessage = null;
                license.FeedbackBrush = Brushes.StatusActive;
                license.EndWorkflow();
            }

            public void RestoreBeforeRetry(PluginLicenseItem license)
            {
                RestoreBaseState(license);
            }

            private void RestoreBaseState(PluginLicenseItem license)
            {
                license.InstalledVersion = PreviousInstalledVersion;
                license.InstalledReleaseId = PreviousInstalledReleaseId;
                license.AvailableVersion = PreviousAvailableVersion;
                license.AvailableReleaseId = PreviousAvailableReleaseId;
                license.DeactivationDate = PreviousDeactivationDate;
                license.LifecycleState = PreviousLifecycleState;
                license.IsShowingPreviousVersions = false;

                license.PreviousVersions.Clear();
                foreach (var version in PreviousVersions)
                {
                    license.PreviousVersions.Add(version);
                }

                license.InstalledBundleNames.Clear();
                foreach (var bundleName in InstalledBundleNames)
                {
                    license.InstalledBundleNames.Add(bundleName);
                }

                license.RefreshInstalledBundleActions();
            }
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes <= 0) return "0 B";
            string[] suffix = { "B", "KB", "MB", "GB", "TB" };
            int index = 0;
            double value = bytes;
            while (value >= 1024 && index < suffix.Length - 1)
            {
                value /= 1024;
                index++;
            }
            return $"{value:F1} {suffix[index]}";
        }

        public void CancelInstallationError()
        {
            var license = SelectedLicense;
            if (license == null)
            {
                return;
            }

            if (_installationRetryContexts.TryGetValue(license.Id, out var retryContext))
            {
                if (!RollbackPendingInstall(license, restoreStateForRetry: false))
                {
                    return;
                }

                if (retryContext.RemoveLicenseOnCancel)
                {
                    RemoveFailedActivationAttempt(license);
                    _installationRetryContexts.Remove(license.Id);
                    SetInstallationInteractionLock(false);
                    SaveLicenses();
                    return;
                }

                retryContext.RestoreOnCancel(license);
                _installationRetryContexts.Remove(license.Id);
                SetInstallationInteractionLock(false);
                SaveLicenses();
                return;
            }

            license.EndWorkflow();
            license.InstallationFailed = false;
            license.FeedbackMessage = null;
            license.InstallationTargetVersion = null;
            SetInstallationInteractionLock(false);

            if (string.IsNullOrEmpty(license.ProductId))
            {
                license.LifecycleState = PluginLifecycleState.Deactivating;
                license.InstalledVersion = null;
                license.AvailableVersion = null;
                license.DeactivationDate = DateTime.Now.ToString("dd/MM/yyyy HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
                SaveLicenses();
                return;
            }

            if (license.InstalledVersion == null)
            {
                license.LifecycleState = PluginLifecycleState.Deactivating;
            }
            else
            {
                license.LifecycleState = !string.IsNullOrEmpty(license.AvailableVersion)
                    ? PluginLifecycleState.UpdateAvailable
                    : PluginLifecycleState.Active;
            }

            SaveLicenses();
        }

        private void RemoveFailedActivationAttempt(PluginLicenseItem license)
        {
            Licenses.Remove(license);
            SelectedLicense = Licenses.Count > 0 ? Licenses[0] : null;
            IsShowingActivationPanel = Licenses.Count == 0;
            RefreshCollectionState();
        }

        public void TogglePreviousVersions()
        {
            if (SelectedLicense != null)
            {
                SelectedLicense.IsShowingPreviousVersions = !SelectedLicense.IsShowingPreviousVersions;
            }
        }

        public void DeactivateSelectedLicense()
        {
            // Fire-and-forget with internal exception handling, same
            // swallow-all discipline the previous synchronous body had
            // ("Suppress ... issues on deactivation to always allow local
            // cleanup") — kept as a sync entry point so MainWindow.xaml.cs's
            // call sites need no changes.
            _ = DeactivateSelectedLicenseAsync();
        }

        private async Task DeactivateSelectedLicenseAsync()
        {
            if (SelectedLicense == null || IsBusy)
            {
                return;
            }

            var license = SelectedLicense;
            IsBusy = true;
            try
            {
                // Same fix as the Activation step: SkipLocalActivation is `true`
                // unconditionally for every OpenKey response (legacy included —
                // OpenKey never had a local Cryptlex activation to skip), so it
                // must not by itself block a NexKeyRuntimeProvider.DeactivateAsync
                // call, or the seat never gets released.
                if (!license.SkipLocalActivation || license.Runtime == LicenseRuntime.NexkeyRuntimeV1)
                {
                    try
                    {
                        var provider = _licenseRuntimeRouter.Provider(license.Runtime);
                        if (provider != null)
                        {
                            var targetVariant = license.Variant;
                            if (license.Runtime == LicenseRuntime.NexkeyRuntimeV1 && string.IsNullOrEmpty(targetVariant))
                            {
                                targetVariant = NexKeyReceiptInspector.DeduceReceipt(license.TenantId ?? license.ProductId, license.PluginName)?.Variant;
                            }
                            await provider.DeactivateAsync(license.ProductId, license.ProductData, targetVariant, license.DisplayKey, license.PluginName);
                        }
                    }
                    catch (InvalidOperationException ex)
                    {
                        license.FeedbackMessage = ex.Message;
                        license.FeedbackBrush = Brushes.StatusError;
                        return;
                    }
                    catch (Exception) when (license.Runtime == LicenseRuntime.NexkeyRuntimeV1)
                    {
                        license.FeedbackMessage = "Could not deactivate this license. Please try again.";
                        license.FeedbackBrush = Brushes.StatusError;
                        return;
                    }
                    catch
                    {
                        // Suppress unexpected runtime issues on legacy/Cryptlex deactivation to allow local cleanup
                    }
                }

                license.LifecycleState = PluginLifecycleState.Deactivating;
                license.IsOfflineGraceExpired = false;
                license.ClearOfflineWindow();
                license.ActivationId = null;
                license.DeactivationDate = CurrentTimestamp();
                license.AvailableVersion = null;
                license.AvailableReleaseId = null;
                license.FeedbackMessage = "Plugin files were not removed.";
                license.FeedbackBrush = Brushes.StatusWarning;
                SaveLicenses();
            }
            finally
            {
                IsBusy = false;
            }
        }

        public void RemovePluginFromSelectedLicense()
        {
            if (SelectedLicense == null)
            {
                return;
            }

            try
            {
                _installService.UninstallBundles(SelectedLicense.InstalledBundleNames);
            }
            catch (Exception ex)
            {
                SelectedLicense.FeedbackMessage = $"Failed to remove plugin files: {ex.Message}";
                SelectedLicense.FeedbackBrush = Brushes.StatusError;
                return;
            }

            SelectedLicense.InstalledBundleNames.Clear();
            SelectedLicense.InstalledVersion = null;
            SelectedLicense.InstalledReleaseId = null;
            SelectedLicense.AvailableVersion = null;
            SelectedLicense.AvailableReleaseId = null;
            SelectedLicense.PreviousVersions.Clear();
            SelectedLicense.IsShowingPreviousVersions = false;
            SelectedLicense.RefreshInstalledBundleActions();
            var wasDeactivated = SelectedLicense.LifecycleState == PluginLifecycleState.Deactivating;
            if (wasDeactivated)
            {
                SelectedLicense.LifecycleState = PluginLifecycleState.Deactivating;
            }
            else if (SelectedLicense.IsRevoked)
            {
                SelectedLicense.LifecycleState = PluginLifecycleState.Deactivating;
            }
            else if (SelectedLicense.LifecycleState == PluginLifecycleState.UpdateAvailable)
            {
                SelectedLicense.LifecycleState = PluginLifecycleState.Active;
            }

            if (wasDeactivated)
            {
                SelectedLicense.DeactivationDate = DateTime.Now.ToString("dd/MM/yyyy HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
            }
            SelectedLicense.FeedbackMessage = "Plugin removed. Your license was not cancelled.";
            SelectedLicense.FeedbackBrush = Brushes.StatusWarning;
            SaveLicenses();
        }

        public void RemoveSelectedLicense()
        {
            if (SelectedLicense == null)
            {
                return;
            }

            var removed = SelectedLicense;
            AppNotificationService.Shared.RemoveLicense(NotificationIdentifierFor(removed));
            _installationRetryContexts.Remove(removed.Id);
            Licenses.Remove(removed);
            SelectedLicense = Licenses.Count > 0 ? Licenses[0] : null;
            IsShowingActivationPanel = Licenses.Count == 0;
            RefreshCollectionState();
            SaveLicenses();
        }

        public async Task OnNetworkReconnectedAsync()
        {
            if (_disposed || !IsNetworkAvailable)
            {
                return;
            }

            var now = DateTime.UtcNow;
            if (now - _lastAutoReconnectSyncTime < TimeSpan.FromSeconds(30))
            {
                return;
            }
            _lastAutoReconnectSyncTime = now;

            await ResyncDueNexKeyLicensesAsync(force: false, timeout: TimeSpan.FromSeconds(5));
            await RefreshLicensesFromSdkSilentlyAsync();
        }

        public void RetrySync()
        {
            _backendService.ClearRateLimitCooldown();
            _ = SyncAllLicensesAsync(force: true, trigger: "manual-retry");
        }

        public async Task SyncAllLicensesAsync(bool force = false, string trigger = "unspecified")
        {
            if (_disposed || _isSyncRunning || Licenses.Count == 0)
            {
                return;
            }

            _isSyncRunning = true;
            SyncState = LicenseSyncState.Syncing;
            RotateHeaderHeadline();
            var nowEpoch = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var sdkRenewedAny = false;
            try
            {
                if (!force &&
                    (string.Equals(trigger, "startup", StringComparison.Ordinal) ||
                     string.Equals(trigger, "heartbeat", StringComparison.Ordinal)))
                {
                    await ResyncDueNexKeyLicensesAsync(force: false, timeout: TimeSpan.FromSeconds(5));
                    await RefreshLicensesFromSdkSilentlyAsync();
                }

                var items = new List<SyncBatchItemDto>();
                var checkItems = new List<ReleasesCheckItemDto>();
                // This loop awaits the local runtime several times. Keep the
                // enumeration stable while the UI remains free to remove a
                // license (for example through RemoveSelectedLicense).
                var licensesToSync = Licenses.ToList();
                var dueNexKeyLicenses = new List<(PluginLicenseItem License, NexKeyRuntimeProvider Provider)>();

                foreach (var l in licensesToSync)
                {
                    if (l.IsCredentialMissing ||
                        l.LifecycleState == PluginLifecycleState.Deactivating ||
                        l.LifecycleState == PluginLifecycleState.Activating)
                    {
                        continue;
                    }

                    var sdkCovered = false;
                    if (l.Runtime == LicenseRuntime.NexkeyRuntimeV1 && _storageService.KeyFileExists(l.Id))
                    {
                        if (string.IsNullOrEmpty(l.Variant) || l.Variant == "download:default")
                        {
                            var receipt = NexKeyReceiptInspector.DeduceReceipt(l.TenantId ?? l.ProductId, l.PluginName);
                            if (receipt != null)
                            {
                                l.Variant = receipt.Variant;
                                if (string.IsNullOrEmpty(l.ActivationId))
                                {
                                    l.ActivationId = receipt.ActivationId;
                                }
                            }
                        }

                        var provider = _licenseRuntimeRouter.Provider(l.Runtime);
                        if (provider != null)
                        {
                            sdkCovered = await provider.AdoptLocalActivationAsync(
                                l.ProductId,
                                l.DisplayKey,
                                l.ActivationId,
                                l.Variant,
                                l.PluginName);
                            if (sdkCovered && string.IsNullOrEmpty(l.ActivationId))
                            {
                                var localActId = await provider.LocalActivationIdentifierAsync(l.ProductId, l.Variant, l.PluginName);
                                if (!string.IsNullOrEmpty(localActId))
                                {
                                    l.ActivationId = localActId;
                                }
                            }
                            if (sdkCovered && string.Equals(trigger, "startup", StringComparison.Ordinal))
                            {
                                _ = await provider.EnsurePollerAndSyncIfDueAsync(
                                    l.ProductId,
                                    l.DisplayKey,
                                    l.ActivationId,
                                    l.Variant,
                                    l.PluginName);
                            }

                            var needsSync = l.IsEffectivelyOfflineExpired
                                || l.OfflineWindowStatus.Kind != OfflineWindowStatusKind.Normal
                                || (l.OfflineSyncAfter.HasValue && l.OfflineSyncAfter.Value > 0 && nowEpoch > l.OfflineSyncAfter.Value);

                            if (sdkCovered && force && needsSync && provider is NexKeyRuntimeProvider nexKeyProvider)
                            {
                                dueNexKeyLicenses.Add((l, nexKeyProvider));
                            }
                        }
                    }

                    if (!sdkCovered)
                    {
                        items.Add(new SyncBatchItemDto
                        {
                            Key = l.DisplayKey,
                            SessionToken = _backendService.SessionTokens.TokenFor(l.DisplayKey),
                            MachineBinding = ComputeMachineBinding(l.TenantId)
                        });
                    }

                    checkItems.Add(new ReleasesCheckItemDto
                    {
                        Key = l.DisplayKey,
                        TenantId = l.TenantId,
                        InstalledVersion = l.InstalledVersion,
                        ProductName = l.PluginName,
                        Edition = l.Edition.ToString().ToLowerInvariant()
                    });
                }

                if (dueNexKeyLicenses.Count > 0)
                {
                    using var sdkTimeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(7));
                    await Task.WhenAll(dueNexKeyLicenses.Select(async entry =>
                    {
                        var l = entry.License;
                        var retryStatus = await entry.Provider.SyncActivationAsync(
                            l.ProductId,
                            l.ProductData,
                            l.Variant,
                            l.DisplayKey,
                            l.PluginName,
                            force: true,
                            timeout: TimeSpan.FromSeconds(7),
                            cancellationToken: sdkTimeoutCts.Token);
                        var sdkInfo = await entry.Provider.GetLicenseInfoAsync(l.ProductId, l.DisplayKey, l.Variant, l.PluginName);
                        await RunOnDispatcherAsync(() =>
                        {
                            if (!Licenses.Contains(l))
                            {
                                return Task.CompletedTask;
                            }

                            if (retryStatus is SdkLicenseStatus.Active or SdkLicenseStatus.GenuineGracePeriod)
                            {
                                l.IsOfflineGraceExpired = false;
                                sdkRenewedAny = true;
                            }

                            if (sdkInfo != null)
                            {
                                if (!string.IsNullOrEmpty(sdkInfo.ActivationUsage) && l.ActivationUsage != sdkInfo.ActivationUsage)
                                {
                                    l.ActivationUsage = sdkInfo.ActivationUsage;
                                }
                                if (sdkInfo.Edition.HasValue && l.Edition != sdkInfo.Edition.Value)
                                {
                                    l.Edition = sdkInfo.Edition.Value;
                                }
                                l.ApplyOfflineWindow(sdkInfo.OfflineSyncAfter, sdkInfo.OfflineValidUntil, sdkInfo.OfflineIssuedAt);
                            }

                            return Task.CompletedTask;
                        });
                    }));
                }

                if (checkItems.Count == 0)
                {
                    SyncState = LicenseSyncState.Synced;
                    return;
                }

                // Manual retry is scoped to sync-batch; catalog checks remain independent.
                var shouldCheckReleases = !force && (_lastReleasesCheckDate == null || (DateTime.UtcNow - _lastReleasesCheckDate > TimeSpan.FromHours(12)));
                using var cts = force ? new CancellationTokenSource(TimeSpan.FromSeconds(10)) : new CancellationTokenSource();
                var ct = cts.Token;

                Task<ReleasesCheckResponseDto>? checkTask = null;
                if (shouldCheckReleases && checkItems.Count > 0)
                {
                    checkTask = _backendService.CheckReleasesAsync(new ReleasesCheckRequestDto
                    {
                        Platform = "windows",
                        Items = checkItems
                    }, CancellationToken.None);
                }

                var results = new List<SyncBatchResultDto>();
                if (items.Count > 0)
                {
                    if (string.IsNullOrWhiteSpace(HashedMachineFingerprint))
                    {
                        throw new InvalidOperationException("Machine fingerprint unavailable. Synchronization requires a real Windows hardware UUID.");
                    }

                    for (var i = 0; i < items.Count; i += MaxSyncBatchItems)
                    {
                        var response = await _backendService.SyncBatchAsync(new SyncBatchRequestDto
                        {
                            MachineFingerprint = HashedMachineFingerprint,
                            Items = items.Skip(i).Take(MaxSyncBatchItems).ToList(),
                            OmitReleases = true
                        }, ct);
                        results.AddRange(response.Results);
                        if (i + MaxSyncBatchItems < items.Count)
                        {
                            await Task.Delay(250, ct); // Respect edge subrequest throttling
                        }
                    }
                }

                ReleasesCheckResponseDto? checkResponse = _cachedReleasesCheckResponse;
                if (checkTask != null)
                {
                    try
                    {
                        var fetched = await checkTask;
                        if (fetched?.Catalogs != null)
                        {
                            _cachedReleasesCheckResponse = fetched;
                            _lastReleasesCheckDate = DateTime.UtcNow;
                            checkResponse = fetched;
                        }
                    }
                    catch
                    {
                        // Non-fatal: releases/check degrades to existing cached releases
                    }
                }

                System.Windows.Application.Current.Dispatcher.Invoke(() =>
                {
                    foreach (var result in results)
                    {
                        var license = Licenses.FirstOrDefault(l => string.Equals(l.DisplayKey, result.Key, StringComparison.OrdinalIgnoreCase));
                        if (license == null) continue;

                        if (result.Ok)
                        {
                            license.IsRevoked = false;
                            license.IsCredentialMissing = false;
                            var oldEdition = license.Edition;
                            var hasPositiveFeedback = false;
                            license.ProductId = result.Product?.ProductId ?? license.ProductId;
                            if (!string.IsNullOrWhiteSpace(result.Product?.Name))
                            {
                                var currentSlug = new string((license.PluginName ?? string.Empty).Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
                                var resolvedSlug = new string(result.Product.Name.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();

                                if (!string.IsNullOrEmpty(currentSlug) && !string.IsNullOrEmpty(resolvedSlug) &&
                                    currentSlug.EndsWith(resolvedSlug, StringComparison.Ordinal) && currentSlug.Length > resolvedSlug.Length)
                                {
                                    // Current local name has a vendor prefix (e.g. "PD - SoftClip" vs "SoftClip"); preserve it
                                }
                                else
                                {
                                    license.PluginName = result.Product.Name;
                                }
                            }
                            if (!string.IsNullOrWhiteSpace(result.Product?.ProductData))
                            {
                                license.ProductData = result.Product.ProductData;
                            }
                            if (!string.IsNullOrWhiteSpace(result.Product?.PurchaseUrl))
                            {
                                license.PurchaseUrl = result.Product.PurchaseUrl;
                            }
                            license.Edition = EditionFromBackend(result.Edition ?? "full");
                            license.ActivationUsage = result.ActivationUsage ?? license.ActivationUsage;
                            license.Runtime = LicenseRuntimeWire.FromWireValue(result.Licensing?.Runtime);
                            if (!string.IsNullOrWhiteSpace(result.TenantId))
                            {
                                license.TenantId = result.TenantId;
                            }
                            if (license.Runtime == LicenseRuntime.NexkeyRuntimeV1)
                            {
                                var entVariant = result.Entitlements?
                                    .Select(e => e.Trim())
                                    .FirstOrDefault(e => !string.IsNullOrEmpty(e) && e.StartsWith("download:", StringComparison.OrdinalIgnoreCase));
                                if (!string.IsNullOrEmpty(entVariant))
                                {
                                    license.Variant = entVariant;
                                }
                                else if (string.IsNullOrEmpty(license.Variant) || license.Variant == "download:default")
                                {
                                    var deduced = NexKeyReceiptInspector.DeduceReceipt(license.TenantId ?? license.ProductId, license.PluginName);
                                    if (deduced != null)
                                    {
                                        license.Variant = deduced.Variant;
                                        if (string.IsNullOrEmpty(license.ActivationId))
                                        {
                                            license.ActivationId = deduced.ActivationId;
                                        }
                                    }
                                }

                                CacheNexKeyConfiguration(license.ProductId, result.TenantId, result.Entitlements, result.Product?.ProductData, license.Variant);
                            }
                            if (result.SkipLocalActivation.HasValue)
                            {
                                license.SkipLocalActivation = result.SkipLocalActivation.Value;
                            }

                            if ((oldEdition == LicenseEdition.Demo || oldEdition == LicenseEdition.Trial) && license.Edition == LicenseEdition.Full)
                            {
                                license.FeedbackMessage = "Upgraded to Full!";
                                license.FeedbackBrush = Brushes.StatusActive;
                                hasPositiveFeedback = true;
                            }
                            else if (!string.IsNullOrWhiteSpace(result.Message?.Message))
                            {
                                license.FeedbackMessage = result.Message.Message;
                                license.FeedbackBrush = Brushes.StatusActive;
                                hasPositiveFeedback = true;
                            }

                            if (!string.IsNullOrWhiteSpace(result.SessionToken) && result.ExpiresIn.GetValueOrDefault() > 0)
                            {
                                _backendService.SessionTokens.Store(result.SessionToken, result.ExpiresIn.Value, result.Key);
                            }

                            // Sync releases: from releases/check catalog first, or direct batch releases if present
                            ApplyReleasesToLicense(license, checkResponse, result.Releases, result.Entitlements);

                            // Update lifecycle state based on backend status.
                            //
                            // THE BACKEND IS THE AUTHORITY ON SEATS — port of
                            // macOS's LicenseWorkflowCoordinator.refreshLicenses.
                            // `result.Activation == "removed"` is a different
                            // axis from `result.Status`: the LICENSE can be
                            // perfectly "active" while THIS machine's seat was
                            // released elsewhere (backOffice, nexkeyctl,
                            // another admin) — a NexKeyRuntime-routed license's
                            // local receipt stays valid for its whole offline
                            // window, so without this check the app would keep
                            // showing "Active" for up to 30 days after the seat
                            // was actually released. It is checked AFTER
                            // suspended/revoked/expired on purpose: a worse
                            // verdict about the license itself outranks a
                            // released seat, and the UI for it is different.
                            var activationRemoved = string.Equals(result.Activation, "removed", StringComparison.OrdinalIgnoreCase);

                            if (result.Status == "suspended")
                            {
                                license.IsOfflineGraceExpired = false;
                                license.ClearOfflineWindow();
                                license.LifecycleState = PluginLifecycleState.Suspended;
                            }
                            else if (result.Status == "revoked" || result.Status == "expired")
                            {
                                license.IsOfflineGraceExpired = false;
                                license.ClearOfflineWindow();
                                MarkLicenseRevoked(license);
                            }
                            else if (activationRemoved)
                            {
                                // NOT a revocation — the license is still good
                                // and re-activating is a legitimate move, so
                                // IsRevoked stays false and the user lands on
                                // the deactivated panel (Retry Installation),
                                // not the terminal one.
                                license.IsRevoked = false;
                                license.IsOfflineGraceExpired = false;
                                license.ClearOfflineWindow();
                                license.ActivationId = null;
                                license.AvailableVersion = null;
                                license.AvailableReleaseId = null;
                                license.LifecycleState = PluginLifecycleState.Deactivating;
                                if (string.IsNullOrWhiteSpace(license.DeactivationDate))
                                {
                                    license.DeactivationDate = CurrentTimestamp();
                                }
                            }
                            else if (result.Status == "active")
                            {
                                if (license.LifecycleState == PluginLifecycleState.Suspended)
                                {
                                    license.LifecycleState = license.AvailableVersion != null ? PluginLifecycleState.UpdateAvailable : PluginLifecycleState.Active;
                                }
                                if (license.Runtime == LicenseRuntime.NexkeyRuntimeV1 && !license.SkipLocalActivation)
                                {
                                    var provider = _licenseRuntimeRouter.Provider(LicenseRuntime.NexkeyRuntimeV1);
                                    if (provider is NexKeyRuntimeProvider nexKeyProvider && !string.IsNullOrWhiteSpace(license.DisplayKey))
                                    {
                                        var targetLicense = license;
                                        _ = Task.Run(async () =>
                                        {
                                            try
                                            {
                                                // Check if local snapshot is already genuinely active (< 1ms). Only activate if not active.
                                                var localStatus = await nexKeyProvider.ValidateAsync(
                                                    targetLicense.ProductId,
                                                    targetLicense.ProductData,
                                                    targetLicense.Variant,
                                                    targetLicense.PluginName);

                                                if (localStatus is SdkLicenseStatus.Active or SdkLicenseStatus.GenuineGracePeriod)
                                                {
                                                    return;
                                                }

                                                await nexKeyProvider.ActivateAsync(
                                                    targetLicense.ProductId,
                                                    targetLicense.DisplayKey,
                                                    targetLicense.ProductData,
                                                    HashedMachineFingerprint,
                                                    targetLicense.Variant,
                                                    targetLicense.PluginName);
                                                var localId = await nexKeyProvider.LocalActivationIdentifierAsync(
                                                    targetLicense.ProductId,
                                                    targetLicense.Variant,
                                                    targetLicense.PluginName);
                                                if (!string.IsNullOrEmpty(localId))
                                                {
                                                    System.Windows.Application.Current.Dispatcher.Invoke(() =>
                                                    {
                                                        targetLicense.ActivationId = localId;
                                                        SaveLicenses();
                                                    });
                                                }
                                            }
                                            catch
                                            {
                                                // Best-effort local receipt materialization
                                            }
                                        });
                                    }
                                }
                            }

                            if (!hasPositiveFeedback &&
                                !license.InstallationFailed &&
                                license.LifecycleState is PluginLifecycleState.Active or PluginLifecycleState.UpdateAvailable)
                            {
                                license.ClearWarningOrErrorFeedback();
                            }
                        }
                        else
                        {
                            // Handle item error
                            if (result.Error != null)
                            {
                                if (!string.IsNullOrWhiteSpace(result.Error.Message))
                                {
                                    license.FeedbackMessage = result.Error.Message;
                                    license.FeedbackBrush = Brushes.StatusError;
                                }

                                if (result.Error.Code == "license_not_found" || result.Error.Code == "license_revoked")
                                {
                                    license.IsOfflineGraceExpired = false;
                                    license.ClearOfflineWindow();
                                    MarkLicenseRevoked(license, result.Error.Message);
                                }
                                else if (result.Error.Code == "license_suspended")
                                {
                                    license.IsOfflineGraceExpired = false;
                                    license.ClearOfflineWindow();
                                    license.LifecycleState = PluginLifecycleState.Suspended;
                                }
                            }
                        }
                    }

                    // Apply releases from catalog to licenses not returned in batch results (fallback)
                    var processedKeys = new HashSet<string>(results.Select(r => r.Key), StringComparer.OrdinalIgnoreCase);
                    foreach (var lic in Licenses)
                    {
                        if (processedKeys.Contains(lic.DisplayKey)) continue;
                        if (lic.IsCredentialMissing ||
                            lic.LifecycleState == PluginLifecycleState.Deactivating ||
                            lic.LifecycleState == PluginLifecycleState.Activating)
                        {
                            continue;
                        }

                        ApplyReleasesToLicense(lic, checkResponse, null, null);
                    }

                    var stillExpired = force && Licenses.Any(l => l.IsEffectivelyOfflineExpired);
                    if (stillExpired)
                    {
                        SyncState = LicenseSyncState.Failed;
                        _hasSyncNotice = true;
                        _syncNoticeMessage = "Could not refresh offline license window. Please try again.";
                        SupportCodeText = string.Empty;
                        OnPropertyChanged(nameof(SyncNoticeMessage));
                        OnPropertyChanged(nameof(SyncNoticeVisibility));
                    }
                    else
                    {
                        SyncState = LicenseSyncState.Synced;
                        _hasSyncNotice = false;
                        _lastSuccessfulSyncDate = DateTime.Now;
                        OnPropertyChanged(nameof(SyncNoticeVisibility));
                        OnPropertyChanged(nameof(LastUpdatedText));
                    }
                    SaveLicenses();
                    foreach (var item in Licenses)
                    {
                        item.RefreshOfflineWindowPresentation();
                    }
                });
            }
            catch (OperationCanceledException)
            {
                System.Windows.Application.Current.Dispatcher.Invoke(() =>
                {
                    SyncState = LicenseSyncState.Failed;
                    _hasSyncNotice = true;
                    _syncNoticeMessage = "Unable to complete sync within 10 seconds. Using saved local data.";
                    SupportCodeText = null;
                    _backendService.ClearRateLimitCooldown();
                    OnPropertyChanged(nameof(RetrySyncText));
                    OnPropertyChanged(nameof(CanRetrySync));
                    OnPropertyChanged(nameof(SyncNoticeMessage));
                    OnPropertyChanged(nameof(SyncNoticeVisibility));
                });
            }
            catch (Exception ex)
            {
                System.Windows.Application.Current.Dispatcher.Invoke(() =>
                {
                    if (force)
                    {
                        SyncState = LicenseSyncState.Failed;
                        _hasSyncNotice = true;
                        _syncNoticeMessage = UserFacingErrorMessage(ex);
                        SupportCodeText = ex is AppBackendException backendError
                            ? SupportCodeFor(backendError)
                            : "SYNC_BATCH_FAILED";
                        OnPropertyChanged(nameof(SyncNoticeMessage));
                        OnPropertyChanged(nameof(SyncNoticeVisibility));
                    }
                    else
                    {
                        // Background heartbeat failure degrades calmly to existing saved data (D1 / CUJ 1)
                        SyncState = LicenseSyncState.Idle;
                        _hasSyncNotice = false;
                        OnPropertyChanged(nameof(SyncNoticeVisibility));
                    }
                });
                _ = ex;
            }
            finally
            {
                _startupSdkSyncInFlight = false;
                _isSyncRunning = false;
                _ = RunOnDispatcherAsync(() =>
                {
                    if (sdkRenewedAny)
                    {
                        SaveLicenses();
                    }
                    foreach (var item in Licenses)
                    {
                        item.RefreshOfflineWindowPresentation();
                    }
                    EvaluateOfflineWindowNotifications();
                    return Task.CompletedTask;
                });
            }
        }

        private void EvaluateOfflineWindowNotifications()
        {
            if (_disposed)
            {
                return;
            }

            foreach (var license in Licenses.ToList())
            {
                var identifier = NotificationIdentifierFor(license);
                if (license.LifecycleState is not (PluginLifecycleState.Active or PluginLifecycleState.UpdateAvailable))
                {
                    if (license.LifecycleState == PluginLifecycleState.Deactivating || license.IsRevoked)
                    {
                        AppNotificationService.Shared.RemoveLicense(identifier);
                    }
                    else
                    {
                        AppNotificationService.Shared.ClearToastHistory(identifier);
                    }
                    continue;
                }

                AppNotificationService.Shared.EvaluateOfflineWindowNotification(
                    identifier,
                    license.PluginName,
                    license.OfflineValidUntil,
                    license.OfflineWindowStatus);
            }
        }

        private static string NotificationIdentifierFor(PluginLicenseItem license)
        {
            var tenant = string.IsNullOrWhiteSpace(license.TenantId) ? "default" : license.TenantId.Trim();
            string keyToken;
            if (!string.IsNullOrWhiteSpace(license.LicenseKeyHash))
            {
                keyToken = license.LicenseKeyHash;
            }
            else if (!string.IsNullOrWhiteSpace(license.DisplayKey))
            {
                keyToken = LicenseKeyIdentity.Hash(LicenseKeyIdentity.Normalize(license.DisplayKey));
            }
            else
            {
                keyToken = license.Id.ToString("N");
            }

            return $"{tenant}|{keyToken}";
        }

        private void RefreshCardSelection()
        {
            foreach (var license in Licenses)
            {
                license.IsSelected = ReferenceEquals(license, SelectedLicense);
            }
        }

        private void RefreshCollectionState()
        {
            OnPropertyChanged(nameof(LicenseListVisibility));
            OnPropertyChanged(nameof(EmptyLicensesVisibility));
            OnPropertyChanged(nameof(SelectedLicenseVisibility));
        }

        private void SaveLicenses()
        {
            _storageService.Save(Licenses);
        }

        private void SetInstallationInteractionLock(bool isLocked)
        {
            if (_isInstallationInteractionLocked == isLocked)
            {
                return;
            }

            _isInstallationInteractionLocked = isLocked;
            OnPropertyChanged(nameof(CanInteract));
            OnPropertyChanged(nameof(CanActivate));
            OnPropertyChanged(nameof(CanRetrySync));
        }

        private static void NormalizeInterruptedInstallation(PluginLicenseItem license)
        {
            if (license.LifecycleState != PluginLifecycleState.Activating)
            {
                return;
            }

            license.InstallationFailed = false;
            license.FeedbackMessage = null;
            license.FeedbackBrush = Brushes.StatusActive;
            license.InstallationTargetVersion = null;
            license.LifecycleState = !string.IsNullOrWhiteSpace(license.InstalledVersion)
                ? string.IsNullOrWhiteSpace(license.AvailableVersion)
                    ? PluginLifecycleState.Active
                    : PluginLifecycleState.UpdateAvailable
                : PluginLifecycleState.Deactivating;
        }

        private static LicenseEdition EditionFromBackend(string edition)
        {
            return edition.Trim().ToLowerInvariant() switch
            {
                "demo" => LicenseEdition.Demo,
                "trial" => LicenseEdition.Trial,
                "beta" => LicenseEdition.Beta,
                _ => LicenseEdition.Full
            };
        }

        private static string ActivationErrorMessageFor(AppBackendException error)
        {
            if (string.Equals(error.Payload?.Code, "activation_limit_reached", StringComparison.OrdinalIgnoreCase))
            {
                return "No activations are available for this license. Deactivate another machine or contact support.";
            }

            if (error.Payload is not null && !string.IsNullOrWhiteSpace(error.Payload.Message))
            {
                return error.Payload.Message;
            }

            if (error.StatusCode == HttpStatusCode.TooManyRequests)
            {
                return "Too many requests. Please try again later.";
            }

            if (error.StatusCode == HttpStatusCode.Unauthorized || error.StatusCode == HttpStatusCode.Forbidden)
            {
                return "This license cannot be activated on this machine.";
            }

            if (error.StatusCode == HttpStatusCode.NotFound)
            {
                return "No Windows release is available for this license.";
            }

            return error.Kind switch
            {
                AppBackendErrorKind.Transport => "Could not reach the license service. Please check your connection and try again.",
                AppBackendErrorKind.Decoding => "The license service returned an unexpected response. Please try again.",
                AppBackendErrorKind.InvalidUrl or AppBackendErrorKind.MissingConfiguration => "License service is not configured correctly.",
                // PLAN_Release_Integrity_And_Listing.md §5.6 — deliberately
                // does not say "hash mismatch"; error.Message already carries
                // this same wording (VerifyDownloadIntegrity), repeated here
                // because this switch's catch-all below would otherwise show
                // "Could not validate this license" for a download failure.
                AppBackendErrorKind.IntegrityCheckFailed or AppBackendErrorKind.IntegrityCheckMissing =>
                    "The download failed verification and was not installed. Please try again.",
                _ => "Could not validate this license. Please try again."
            };
        }

        private static string UserFacingErrorMessage(Exception error)
        {
            if (error is AppBackendException backendError)
            {
                return ActivationErrorMessageFor(backendError);
            }

            return string.IsNullOrWhiteSpace(error.Message)
                ? "Unexpected error, please contact support"
                : error.Message;
        }

        private static string SupportCodeFor(AppBackendException error)
        {
            if (error.Payload is not null && !string.IsNullOrWhiteSpace(error.Payload.Code))
            {
                return error.Payload.Code.ToUpperInvariant();
            }

            if (error.StatusCode is not null)
            {
                return $"LICENSE_HTTP_{(int)error.StatusCode.Value}";
            }

            return error.Kind switch
            {
                AppBackendErrorKind.Transport => "LICENSE_SERVICE_UNAVAILABLE",
                AppBackendErrorKind.Decoding => "LICENSE_RESPONSE_INVALID",
                _ => "LICENSE_VALIDATE_FAILED"
            };
        }

        private sealed record BackendActivationValidation(
            string PluginName,
            string ProductId,
            LicenseEdition Edition,
            string? TargetVersion,
            string? TargetReleaseId,
            // Dropped here before this change even though `latest` (below)
            // already carried it — PLAN_Release_Integrity_And_Listing.md
            // §2.4 needs it at download time to decide what a missing
            // sha256 means.
            string TargetChannel,
            string ActivationUsage,
            ReleaseVersionInfo[] PreviousVersions,
            string? SuccessMessage,
            bool SkipLocalActivation,
            string? ProductData,
            string? PurchaseUrl,
            LicenseRuntime Runtime,
            string? TenantId,
            List<string>? Entitlements);

        public sealed class VersionSortKeyComparer : IComparer<string>
        {
            public static VersionSortKeyComparer Instance { get; } = new();

            private sealed record ParsedSemver(int[] Numbers, string[]? Prerelease);

            private static ParsedSemver? ParseSemver(string? raw)
            {
                if (string.IsNullOrWhiteSpace(raw)) return null;

                var trimmed = raw.Trim();
                var withoutBuild = trimmed.Split('+')[0];
                var withoutPrefix = withoutBuild.StartsWith("v", StringComparison.OrdinalIgnoreCase)
                    ? withoutBuild[1..]
                    : withoutBuild;

                var dashIndex = withoutPrefix.IndexOf('-');
                var numericPart = dashIndex == -1 ? withoutPrefix : withoutPrefix[..dashIndex];
                var prereleasePart = dashIndex == -1 ? null : withoutPrefix[(dashIndex + 1)..];

                var rawNumbers = numericPart.Split('.', StringSplitOptions.RemoveEmptyEntries);
                var numbers = new List<int>();
                foreach (var part in rawNumbers)
                {
                    var len = 0;
                    while (len < part.Length && char.IsAsciiDigit(part[len])) len++;
                    numbers.Add(len > 0 && int.TryParse(part[..len], out var val) ? val : 0);
                }
                if (numbers.Count == 0) return null;

                var prereleaseIds = prereleasePart?.Split('.', StringSplitOptions.RemoveEmptyEntries);
                return new ParsedSemver(numbers.ToArray(), prereleaseIds);
            }

            public int Compare(string? x, string? y)
            {
                var left = ParseSemver(x);
                var right = ParseSemver(y);

                if (left == null && right == null) return string.Compare(x, y, StringComparison.OrdinalIgnoreCase);
                if (left == null) return -1;
                if (right == null) return 1;

                var maxNumbers = Math.Max(left.Numbers.Length, right.Numbers.Length);
                for (var i = 0; i < maxNumbers; i++)
                {
                    var lVal = i < left.Numbers.Length ? left.Numbers[i] : 0;
                    var rVal = i < right.Numbers.Length ? right.Numbers[i] : 0;
                    if (lVal != rVal) return lVal.CompareTo(rVal);
                }

                // SemVer: Version without prerelease has higher precedence than with prerelease
                // e.g. 1.14 > 1.14-beta.1
                if (left.Prerelease == null && right.Prerelease != null) return 1;
                if (left.Prerelease != null && right.Prerelease == null) return -1;

                if (left.Prerelease != null && right.Prerelease != null)
                {
                    var maxPre = Math.Max(left.Prerelease.Length, right.Prerelease.Length);
                    for (var i = 0; i < maxPre; i++)
                    {
                        if (i >= left.Prerelease.Length) return -1;
                        if (i >= right.Prerelease.Length) return 1;

                        var lId = left.Prerelease[i];
                        var rId = right.Prerelease[i];

                        var lIsNum = int.TryParse(lId, out var lNum);
                        var rIsNum = int.TryParse(rId, out var rNum);

                        if (lIsNum && rIsNum)
                        {
                            if (lNum != rNum) return lNum.CompareTo(rNum);
                        }
                        else if (lIsNum && !rIsNum)
                        {
                            return -1; // numeric identifier ranks lower than alphanumeric
                        }
                        else if (!lIsNum && rIsNum)
                        {
                            return 1;
                        }
                        else
                        {
                            var cmp = string.Compare(lId, rId, StringComparison.OrdinalIgnoreCase);
                            if (cmp != 0) return cmp;
                        }
                    }
                }

                return 0;
            }
        }
    }
}
