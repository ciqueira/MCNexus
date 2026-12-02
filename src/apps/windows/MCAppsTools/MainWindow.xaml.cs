using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;

namespace MCAppsTools
{
    public partial class MainWindow : Window
    {
        private readonly MainWindowViewModel _viewModel;
        private readonly bool _isElevationRequiredMode;
        private bool _hideOnNextClose;
        private int _copyLicenseKeyFeedbackVersion;

        public MainWindow()
            : this(isElevationRequiredMode: false, elevationStatusMessage: null)
        {
        }

        public MainWindow(bool isElevationRequiredMode, string? elevationStatusMessage)
        {
            InitializeComponent();
            _isElevationRequiredMode = isElevationRequiredMode;
            _viewModel = new MainWindowViewModel(MachineFingerprintService.Generate());
            DataContext = _viewModel;
            Loaded += MainWindow_Loaded;
            ContentRendered += MainWindow_ContentRendered;

            if (_isElevationRequiredMode)
            {
                ShowElevationOverlay(
                    elevationStatusMessage ?? "Administrator permission was not granted.");
            }
            else
            {
                _ = _viewModel.WarmBackendAsync();
            }
        }

        public event EventHandler? ElevationTryAgainRequested;
        public event EventHandler? ElevationCloseRequested;

        protected override void OnSourceInitialized(System.EventArgs e)
        {
            base.OnSourceInitialized(e);

            if (Application.Current is App app)
            {
                app.RefreshThemeIcon();
            }
        }

        private void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            RefreshThemeIcon();
        }

        private void MainWindow_ContentRendered(object? sender, System.EventArgs e)
        {
            RefreshThemeIcon();
        }

        protected override void OnActivated(System.EventArgs e)
        {
            base.OnActivated(e);
            RefreshThemeIcon();
            if (!_isElevationRequiredMode)
            {
                _viewModel.OnAppActivated();
            }
        }

        /// <summary>
        /// Entry point for a `mcnexus://` URI, whether it arrived as this
        /// process's own startup argument or was forwarded from a second
        /// instance through the named pipe in App.xaml.cs. Brings the window
        /// forward first: a URI that only selected a card behind other
        /// windows would look like nothing happened.
        /// </summary>
        public void HandleDeepLink(Uri uri)
        {
            if (_isElevationRequiredMode)
            {
                return;
            }

            BringToFront();
            _viewModel.HandleDeepLink(uri);
        }

        /// <summary>
        /// A second launch with no deep link (a plain relaunch of the icon
        /// while this instance is already the one running) still forwards
        /// through the same pipe, carrying no URI — this is what that empty
        /// forward does: bring the existing window up, the same outcome a
        /// user gets from most single-instance Windows apps, instead of the
        /// silent no-op a bare mutex check alone would leave behind.
        /// </summary>
        public void ActivateFromSecondInstance()
        {
            if (_isElevationRequiredMode)
            {
                return;
            }

            BringToFront();
        }

        private void BringToFront()
        {
            if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
            }

            Show();
            var wasTopmost = Topmost;
            Topmost = true;
            Topmost = wasTopmost;
            ForceForeground();
            _viewModel.ResumeBackgroundTimers();
        }

        /// <summary>
        /// Plain Activate() is not enough here and was confirmed not enough
        /// live (card selected correctly, window stayed behind): Windows'
        /// foreground-lock timeout refuses a SetForegroundWindow call from a
        /// process that is not itself already the foreground app and has not
        /// just received real user input — exactly this call's situation,
        /// since it runs from a Dispatcher.Invoke triggered by
        /// App.xaml.cs's background pipe listener, on behalf of a SEPARATE
        /// process (the medium-integrity launcher the deep link actually ran
        /// as). AttachThreadInput is the standard, documented workaround: it
        /// temporarily shares this thread's input queue with whichever
        /// thread currently owns the foreground, which is what satisfies the
        /// OS's check for the duration of the call.
        /// </summary>
        private void ForceForeground()
        {
            var hWnd = new WindowInteropHelper(this).Handle;
            if (hWnd == IntPtr.Zero)
            {
                return;
            }

            var foregroundWindow = GetForegroundWindow();
            if (foregroundWindow == hWnd)
            {
                Activate();
                return;
            }

            var foregroundThreadId = GetWindowThreadProcessId(foregroundWindow, out _);
            var currentThreadId = GetCurrentThreadId();
            var attached = foregroundThreadId != 0 && foregroundThreadId != currentThreadId &&
                AttachThreadInput(currentThreadId, foregroundThreadId, true);

            try
            {
                SetForegroundWindow(hWnd);
                Activate();
            }
            finally
            {
                if (attached)
                {
                    AttachThreadInput(currentThreadId, foregroundThreadId, false);
                }
            }
        }

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

        [DllImport("kernel32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint GetCurrentThreadId();

        protected override void OnStateChanged(EventArgs e)
        {
            base.OnStateChanged(e);
            if (!_isElevationRequiredMode)
            {
                if (WindowState == WindowState.Minimized)
                {
                    _viewModel.PauseBackgroundTimers();
                }
                else if (WindowState is WindowState.Normal or WindowState.Maximized)
                {
                    _viewModel.ResumeBackgroundTimers();
                }
            }
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (!_isElevationRequiredMode && !App.IsExplicitShutdown)
            {
                if (_hideOnNextClose)
                {
                    _hideOnNextClose = false;
                    e.Cancel = true;
                    Hide();
                    _viewModel.PauseBackgroundTimers();
                    return;
                }

                // Alt+F4 or external WM_CLOSE (MSIX Remove-AppxPackage, Restart Manager,
                // taskkill) — shut down cleanly instead of hiding to the systray.
                base.OnClosing(e);
                Dispatcher.BeginInvoke(App.QuitApplication);
                return;
            }

            base.OnClosing(e);
        }

        protected override void OnClosed(EventArgs e)
        {
            _viewModel.Dispose();
            base.OnClosed(e);
        }

        private static void RefreshThemeIcon()
        {
            if (Application.Current is App app)
            {
                app.RefreshThemeIcon();
            }
        }

        private void LicenseCard_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { Tag: PluginLicenseItem license })
            {
                _viewModel.SelectLicense(license);
            }
        }

        private void ToggleActivationPanel_Click(object sender, RoutedEventArgs e)
        {
            _viewModel.IsShowingActivationPanel = !_viewModel.IsShowingActivationPanel;
            if (_viewModel.IsShowingActivationPanel)
            {
                LicenseKeyTextBox.Focus();
                ScrollTo(ActivationPanel);
            }
        }

        private async void ActivateButton_Click(object sender, RoutedEventArgs e)
        {
            await _viewModel.ActivateLicenseAsync(ScrollToStatusPanel);
        }

        private async void PrimaryLicenseAction_Click(object sender, RoutedEventArgs e)
        {
            await _viewModel.ExecutePrimaryActionAsync(ScrollToStatusPanel);
        }

        private async void LicenseAction_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: LicenseActionKind action })
            {
                return;
            }

            switch (action)
            {
                case LicenseActionKind.RetrySync:
                    _viewModel.RetrySync();
                    break;
                case LicenseActionKind.Update:
                case LicenseActionKind.RetryInstallation:
                    await _viewModel.ExecutePrimaryActionAsync(ScrollToStatusPanel);
                    break;
                case LicenseActionKind.Deactivate:
                    ConfirmDeactivate();
                    break;
                case LicenseActionKind.RemoveKey:
                    _viewModel.RemoveSelectedLicense();
                    break;
                case LicenseActionKind.RemovePlugin:
                    ConfirmRemovePlugin();
                    break;
                case LicenseActionKind.OnlineSupport:
                    OpenUrl(_viewModel.SupportUrl, "Could not open the support page.", "Online Support");
                    break;
            }
        }

        private void SecondaryLicenseAction_Click(object sender, RoutedEventArgs e)
        {
            if (_viewModel.SelectedLicense == null)
            {
                return;
            }

            if (_viewModel.SelectedLicense.LifecycleState == PluginLifecycleState.Deactivating ||
                _viewModel.SelectedLicense.IsRevoked)
            {
                _viewModel.RemoveSelectedLicense();
                return;
            }

            ConfirmDeactivate();
        }

        private void RemoveKey_Click(object sender, RoutedEventArgs e)
        {
            _viewModel.RemoveSelectedLicense();
        }

        private void RemovePluginButton_Click(object sender, RoutedEventArgs e)
        {
            ConfirmRemovePlugin();
        }

        private void ConfirmDeactivate()
        {
            var result = MessageBox.Show(
                "This removes the license activation from this computer. Plugin files will stay installed.",
                "Deactivate license?",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (result == MessageBoxResult.Yes)
            {
                _viewModel.DeactivateSelectedLicense();
            }
        }

        private void ConfirmRemovePlugin()
        {
            var result = MessageBox.Show(
                "This removes the plugin files from this computer. Your license key will stay saved.",
                "Remove plugin?",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (result == MessageBoxResult.Yes)
            {
                _viewModel.RemovePluginFromSelectedLicense();
            }
        }

        private async void RetryInstallation_Click(object sender, RoutedEventArgs e)
        {
            await _viewModel.RetryInstallationAsync(ScrollToStatusPanel);
        }

        private void CancelInstallation_Click(object sender, RoutedEventArgs e)
        {
            _viewModel.CancelInstallationError();
        }

        private void TogglePreviousVersions_Click(object sender, RoutedEventArgs e)
        {
            _viewModel.TogglePreviousVersions();
        }

        private async void InstallPreviousVersion_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { Tag: ReleaseVersionInfo version })
            {
                await _viewModel.InstallPreviousVersionAsync(version, ScrollToStatusPanel);
            }
        }

        private void RetrySync_Click(object sender, RoutedEventArgs e)
        {
            _viewModel.RetrySync();
        }

        private void SupportOnline_Click(object sender, RoutedEventArgs e)
        {
            OpenUrl(_viewModel.SupportUrl, "Could not open the support page.", "Online Support");
        }

        private void Feedback_Click(object sender, RoutedEventArgs e)
        {
            OpenUrl(_viewModel.FeedbackUrl, "Could not open the feedback page.", "Feedback");
        }

        private async void CopyLicenseKey_Click(object sender, RoutedEventArgs e)
        {
            var key = _viewModel.SelectedLicense?.DisplayKey;
            if (string.IsNullOrWhiteSpace(key))
            {
                return;
            }

            try
            {
                await SetClipboardTextAsync(key);
                var version = ++_copyLicenseKeyFeedbackVersion;
                CopyLicenseKeyIcon.Text = "\uE73E";
                CopyLicenseKeyIcon.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x5E, 0xE0, 0xA1));
                CopyLicenseKeyLabel.Visibility = Visibility.Visible;

                await Task.Delay(2000);
                if (_copyLicenseKeyFeedbackVersion == version)
                {
                    CopyLicenseKeyIcon.Text = "\uE8C8";
                    CopyLicenseKeyIcon.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF));
                    CopyLicenseKeyLabel.Visibility = Visibility.Collapsed;
                }
            }
            catch (Exception ex) when (ex is COMException or ExternalException or InvalidOperationException)
            {
                MessageBox.Show(
                    "Could not copy the license key to the clipboard. Try again after closing any app using the clipboard.",
                    "Copy License Key",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }

        // All Windows users — Store-installed or Setup-installed — are
        // funneled through the Microsoft Store from here on, not a direct
        // .exe download: the Store keeps itself updated automatically,
        // which the Setup .exe never did. A Store-installed process is sent
        // straight to its own updates tab; a Setup-installed one to the
        // listing page, where installing replaces the Setup build with the
        // Store one going forward.
        private const string MicrosoftStoreProductId = "9N1QQT1XC825";
        private const string MicrosoftStoreWebFallbackUrl = "https://apps.microsoft.com/detail/9n1qqt1xc825";

        private void AppUpdate_Click(object sender, RoutedEventArgs e)
        {
            var storeUri = AppPackageIdentity.IsStoreInstalled()
                ? "ms-windows-store://downloadsandupdates"
                : $"ms-windows-store://pdp/?productid={MicrosoftStoreProductId}";

            if (TryOpenUrl(storeUri) || TryOpenUrl(MicrosoftStoreWebFallbackUrl))
            {
                return;
            }

            MessageBox.Show("Could not open the Microsoft Store.", "App Update", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        private static bool TryOpenUrl(string url)
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = url,
                    UseShellExecute = true
                });
                return true;
            }
            catch
            {
                return false;
            }
        }

        private void DismissAppUpdate_Click(object sender, RoutedEventArgs e)
        {
            _viewModel.DismissAppUpdate();
        }

        private static async Task SetClipboardTextAsync(string text)
        {
            Exception? lastError = null;

            for (var attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    Clipboard.SetDataObject(text, copy: true);
                    return;
                }
                catch (Exception ex) when (ex is COMException or ExternalException or InvalidOperationException)
                {
                    lastError = ex;
                    await Task.Delay(80 * (attempt + 1));
                }
            }

            throw new InvalidOperationException("The Windows clipboard is not available.", lastError);
        }

        private void MinimizeWindow_Click(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState.Minimized;
        }

        private void CloseWindow_Click(object sender, RoutedEventArgs e)
        {
            _hideOnNextClose = true;
            Close();
        }

        public void UpdateElevationStatus(string statusMessage)
        {
            ShowElevationOverlay(statusMessage);
        }

        private void ShowElevationOverlay(string statusMessage)
        {
            ElevationStatusText.Text = statusMessage;
            ElevationOverlay.Visibility = Visibility.Visible;
        }

        private void ElevationTryAgain_Click(object sender, RoutedEventArgs e)
        {
            ElevationTryAgainRequested?.Invoke(this, EventArgs.Empty);
        }

        private void ElevationClose_Click(object sender, RoutedEventArgs e)
        {
            ElevationCloseRequested?.Invoke(this, EventArgs.Empty);
        }

        private void ScrollToStatusPanel()
        {
            Dispatcher.InvokeAsync(() => ScrollTo(StatusPanel));
        }

        private void ScrollTo(FrameworkElement element)
        {
            element.BringIntoView();
        }

        private static void OpenUrl(string? url, string errorMessage, string title)
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                MessageBox.Show(errorMessage, title, MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = url,
                    UseShellExecute = true
                });
            }
            catch
            {
                MessageBox.Show(errorMessage, title, MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }
}
