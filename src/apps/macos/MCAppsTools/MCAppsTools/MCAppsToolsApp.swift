//
//  MCAppsToolsApp.swift
//  MCAppsTools
//
//  Created by Magno Ciqueira on 28/04/2026.
//

import Combine
import SwiftUI
#if os(macOS)
import AppKit
#endif

#if os(macOS)
@MainActor
final class AppDelegate: NSObject, NSApplicationDelegate {
    private var activity: NSObjectProtocol?
    private var offlineMonitorTask: Task<Void, Never>?
    private var networkCancellable: AnyCancellable?
    private var networkReconnectTask: Task<Void, Never>?
    private var lastKnownConnected: Bool?
    private var lastAutoReconnectSyncDate: Date = .distantPast
    private let offlineCoordinator = LicenseWorkflowCoordinator.shared

    func applicationDidFinishLaunching(_ notification: Notification) {
        // Prevent App Nap while MIDI hub is running
        activity = ProcessInfo.processInfo.beginActivity(
            options: [.userInitiated, .latencyCritical],
            reason: "NexControl MIDI Streaming Hub"
        )

        StatusBarController.shared.openMainWindowHandler = { [weak self] in
            self?.openOrRestoreMainWindow()
        }
        StatusBarController.shared.install()
        NexControlBridge.shared.start()
        AppNotificationService.shared.openMainWindowHandler = { [weak self] in
            self?.openOrRestoreMainWindow()
        }
        AppNotificationService.shared.configure()
        startOfflineWindowMonitor()
        startNetworkReconnectObserver()
    }

    func applicationWillTerminate(_ notification: Notification) {
        offlineMonitorTask?.cancel()
        offlineMonitorTask = nil
        networkReconnectTask?.cancel()
        networkReconnectTask = nil
        networkCancellable?.cancel()
        networkCancellable = nil
        StatusBarController.shared.uninstall()
        NexControlBridge.shared.stop()
        if let act = activity {
            ProcessInfo.processInfo.endActivity(act)
        }
    }

    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool {
        false // Keep app alive in menu bar
    }

    private func openOrRestoreMainWindow() {
        NSApp.activate()
        if let window = NSApp.windows.first(where: { $0.canBecomeMain && !$0.className.contains("StatusBar") }) {
            if window.isMiniaturized {
                window.deminiaturize(nil)
            }
            window.makeKeyAndOrderFront(nil)
            return
        }
        if let url = URL(string: "mcnexus://open") {
            NSWorkspace.shared.open(url)
        }
    }

    private func startOfflineWindowMonitor() {
        offlineMonitorTask?.cancel()
        offlineMonitorTask = Task { [weak self] in
            while !Task.isCancelled {
                try? await Task.sleep(for: .seconds(1800))
                if Task.isCancelled { break }
                await self?.evaluateOfflineWindowsInBackground(resyncIfOnline: true)
            }
        }
    }

    private func startNetworkReconnectObserver() {
        lastKnownConnected = NetworkReachabilityService.shared.isConnected
        networkCancellable = NetworkReachabilityService.shared.$isConnected
            .receive(on: RunLoop.main)
            .sink { [weak self] isConnected in
                guard let self else { return }
                let wasConnected = self.lastKnownConnected ?? isConnected
                self.lastKnownConnected = isConnected

                self.networkReconnectTask?.cancel()
                self.networkReconnectTask = nil

                guard !wasConnected && isConnected else { return }

                self.networkReconnectTask = Task { [weak self] in
                    try? await Task.sleep(for: .seconds(3))
                    guard !Task.isCancelled, let self else { return }
                    self.networkReconnectTask = nil

                    let now = Date()
                    guard now.timeIntervalSince(self.lastAutoReconnectSyncDate) >= 30 else { return }
                    self.lastAutoReconnectSyncDate = now

                    await self.evaluateOfflineWindowsInBackground(resyncIfOnline: true)
                }
            }
    }

    private func evaluateOfflineWindowsInBackground(resyncIfOnline: Bool = false) async {
        guard let cached = try? offlineCoordinator.loadCachedLicenses(), !cached.isEmpty else {
            return
        }
        let reconciled = await offlineCoordinator.reconcileLocalLicenseState(cached)
        let (sdkRefreshed, _) = await offlineCoordinator.refreshFromSDKOnly(reconciled)
        let refreshed: [PluginLicenseItem]
        if resyncIfOnline && NetworkReachabilityService.shared.isConnected {
            refreshed = await offlineCoordinator.resyncDueNexKeyLicenses(sdkRefreshed, force: false, timeout: 5.0)
        } else {
            refreshed = sdkRefreshed
        }

        let hasActiveLicense = refreshed.contains {
            $0.lifecycleState == .active || $0.lifecycleState == .updateAvailable
        }
        AppNotificationService.shared.requestAuthorizationIfNeeded(hasActiveLicense: hasActiveLicense)

        let now = Date().timeIntervalSince1970
        for license in refreshed {
            let identifier = OfflineNotificationLedger.hashedLicenseIdentifier(
                tenantId: license.tenantId,
                rawKey: license.activatedLicenseKey ?? license.lastKnownLicenseKey,
                fallbackId: license.id
            )
            if license.lifecycleState == .active || license.lifecycleState == .updateAvailable {
                let status = license.offlineWindowStatus(at: now)
                AppNotificationService.shared.evaluateOfflineWindowNotification(
                    licenseIdentifier: identifier,
                    productName: license.pluginName,
                    offlineValidUntil: license.offlineValidUntil,
                    status: status
                )
            } else if license.lifecycleState == .deactivating || license.isRevoked {
                AppNotificationService.shared.removeLicense(licenseIdentifier: identifier)
            } else {
                AppNotificationService.shared.clearDeliveredNotifications(for: identifier)
            }
        }
    }
}
#endif

@main
struct MCAppToolsApp: App {
    #if os(macOS)
    @NSApplicationDelegateAdaptor(AppDelegate.self) private var appDelegate
    #endif

    var body: some Scene {
        WindowGroup {
            ContentView()
                .handlesExternalEvents(preferring: Set(arrayLiteral: "*"), allowing: Set(arrayLiteral: "*"))
        }
        .windowResizability(.contentSize)
        .handlesExternalEvents(matching: Set(arrayLiteral: "*"))
    }
}
