import Foundation
#if DEBUG
import OSLog
#endif

struct ActivationPreparation {
    let key: String
    let product: AppProduct
    let edition: LicenseEdition
    let activationUsage: String
}

struct InstallationValidationDetails {
    let product: AppProduct
    let edition: LicenseEdition
    let skipLocalActivation: Bool
    let activationUsage: String
    let productData: String?
    let releases: [ReleaseInfo]
    let message: LicenseOperationMessage?
    /// Additive (Fase 5) — see `LicenseBackendValidation.runtime`.
    let runtime: LicenseRuntime
    let tenantId: String?
}

enum InstallationExecutionResult {
    case success(installedProduct: AppProduct, installedVersion: String, installedBundleNames: [String], allReleases: [ReleaseVersionInfo], message: LicenseOperationMessage?)
    case failure(String)
}

enum DeactivationExecutionResult {
    case success(updatedUsage: String)
    case failure(String)
}

private enum DeactivationRoute {
    case backendOnly(updatedUsage: String)
    /// Carries the runtime the ROUTE was decided from, which is not always
    /// `license.runtime`: when the stored value is stale or was never
    /// recorded, `deactivationRoute` falls back to the backend's answer, and
    /// that is the one the provider has to be resolved with. Picking the
    /// provider from `license.runtime` after routing on the backend's would
    /// send a NexKey deactivation to `LexActivatorProvider`.
    case sdk(product: AppProduct, runtime: LicenseRuntime?)
}

enum LicenseRefreshResult {
    case success([PluginLicenseItem])
    case fallback([PluginLicenseItem], BackendFallbackNotice?)
}

final class LicenseWorkflowCoordinator: @unchecked Sendable {
    static let shared = LicenseWorkflowCoordinator()

    #if DEBUG
    private static let logger = Logger(subsystem: "MCAppsTools", category: "LicenseWorkflow")
    #endif

    private let licenseBackend: LicenseBackendProvider
    private let runtimeRouter: LicenseRuntimeRouter
    private let releaseProvider: ReleaseProvider
    private let pluginInstaller: PluginInstaller
    private let licenseStore: LicenseStore
    private let productCredentialStore: ProductCredentialStore
    private let availableProducts: [AppProduct]

    init(
        licenseBackend: LicenseBackendProvider? = nil,
        runtimeRouter: LicenseRuntimeRouter = LicenseRuntimeRouter(),
        releaseProvider: ReleaseProvider? = nil,
        pluginInstaller: PluginInstaller = PluginInstaller(),
        licenseStore: LicenseStore = LicenseStore(),
        productCredentialStore: ProductCredentialStore = ProductCredentialStore(),
        availableProducts: [AppProduct] = AppProductCatalog.configuredProducts()
    ) {
        let defaultLicenseBackend = AppLicenseBackendProvider()
        self.licenseBackend = licenseBackend ?? defaultLicenseBackend
        self.runtimeRouter = runtimeRouter
        self.releaseProvider = releaseProvider ?? AppReleaseProvider(licenseProvider: defaultLicenseBackend)
        self.pluginInstaller = pluginInstaller
        self.licenseStore = licenseStore
        self.productCredentialStore = productCredentialStore
        self.availableProducts = availableProducts
    }

    func products() -> [AppProduct] {
        availableProducts
    }

    /// Fire-and-forget wake-up for hibernating backends. Delegated to the
    /// active `LicenseBackendProvider` so alternate implementations stay
    /// no-op via the protocol default.
    func warmUpBackend() async {
        await licenseBackend.warmUp()
    }

    func ensurePollerAndSyncIfDue(_ licenses: [PluginLicenseItem]) async {
        for license in licenses where !license.isRevoked && license.lifecycleState != .deactivating {
            guard license.runtime == .nexkeyRuntimeV1,
                  let key = license.lastKnownLicenseKey ?? license.activatedLicenseKey else {
                continue
            }

            var product = license.resolvedProduct
            if product.resolvedVariant == nil,
               let receipt = NexKeyReceiptInspector.deduceReceipt(
                    for: license.tenantId ?? product.productID,
                    productName: license.pluginName) {
                product = AppProduct(
                    name: product.name,
                    productID: product.productID,
                    purchaseURL: product.purchaseURL,
                    variant: receipt.variant
                )
            }

            guard let provider = runtimeRouter.provider(for: license.runtime),
                  await provider.adoptLocalActivation(
                    key: key,
                    activationId: license.activationId,
                    for: product) else {
                continue
            }

            _ = await provider.ensurePollerAndSyncIfDue(
                key: key,
                activationId: license.activationId,
                for: product
            )
        }
    }

    /// Latest published client release for the current platform, or nil when
    /// the backend is unreachable. Best-effort by contract: callers should
    /// treat nil as "no update" without surfacing errors.
    func fetchLatestApp() async -> AppLatestInfo? {
        await licenseBackend.fetchLatestApp()
    }

    func clearRateLimitCooldown() async {
        await licenseBackend.clearRateLimitCooldown()
    }

    func saveLicenses(_ licenses: [PluginLicenseItem]) throws {
        try licenseStore.saveLicenses(licenses.map { $0.toPersisted() })
    }

    func loadCachedLicenses() throws -> [PluginLicenseItem] {
        let persisted = try licenseStore.loadLicenses()
        return persisted.map(PluginLicenseItem.fromCachedPersisted)
    }

    func recoverPendingInstallTransactions(for licenseID: UUID) async throws {
        try await pluginInstaller.recoverPendingInstallTransactions(for: licenseID)
    }

    /// Detects locally-stale licenses where the encrypted credential file
    /// (`State/Records/*.dat`) was removed out-of-band and folds them into
    /// the `.deactivating` UI state. The deactivated panel exposes "Retry
    /// Installation" / "Remove Key", so the user lands on a coherent recovery
    /// surface instead of clicking Deactivate and tripping the SDK's
    /// `sdkProductConfigurationMissing` error mid-flow.
    ///
    /// File presence is the only signal here because it's authoritative for
    /// local-state integrity. The "SDK lost its activation" case is already
    /// owned by `refreshFromSDKOnly` and `refreshLicenses` — both run right
    /// after this in the boot path and rely on the backend as the source of
    /// truth, which avoids false positives when `GetLicenseKey` returns nil
    /// transiently. `skipLocalActivation == true` licenses use the same file
    /// check (the `.dat` still backs the retained key), they just never had
    /// an SDK activation to clean up.
    func reconcileLocalLicenseState(_ licenses: [PluginLicenseItem]) async -> [PluginLicenseItem] {
        var result = licenses

        for index in result.indices {
            let license = result[index]

            if license.lifecycleState == .deactivating || license.isRevoked {
                continue
            }

            guard !licenseStore.licenseKeyExists(for: license.id) else {
                continue
            }

            #if DEBUG
            Self.logger.debug("reconcile: forcing deactivating state productID=\(license.product.productID, privacy: .public) skipLocalActivation=\(license.skipLocalActivation, privacy: .public)")
            #endif

            // Best-effort SDK cleanup. When `productData` was also wiped the
            // call returns `sdkProductConfigurationMissing` — that's expected
            // here and intentionally swallowed; the goal is just to leave no
            // dangling activation behind for a subsequent retry. A `nil`
            // provider (runtime `.legacyBackendOnly`) means there was never a
            // local SDK activation to clean up in the first place.
            //
            // `skipLocalActivation` alone is not the right gate here: every
            // OpenKey response sets it `true` unconditionally (it predates
            // Fase 5 and only ever meant "no Cryptlex call"), so a NexKey-
            // routed license needs the same carve-out `runInstallation` uses.
            let needsSDKCleanup = license.runtime == .nexkeyRuntimeV1 || !license.skipLocalActivation
            if needsSDKCleanup, let provider = runtimeRouter.provider(for: license.runtime) {
                let key = license.lastKnownLicenseKey ?? license.activatedLicenseKey
                _ = await provider.deactivate(product: license.resolvedProduct, key: key)
            }

            result[index].activatedLicenseKey = nil
            result[index].availableVersion = nil
            result[index].isOfflineGraceExpired = false
            clearOfflineWindow(on: &result[index])
            // The SDK activation this pointed at was just torn down (or was
            // already gone). Keeping the id would leave the record naming
            // something that no longer exists — harmless, since adopting
            // requires a receipt that actually carries it, but a record that
            // lies about its own state is how the next reader gets confused.
            result[index].activationId = nil
            result[index].lifecycleState = .deactivating
            if result[index].deactivationDate == nil {
                result[index].deactivationDate = currentTimestamp()
            }
        }

        return result
    }

    private func applyOfflineWindow(from info: LicenseInfo?, to item: inout PluginLicenseItem) -> Bool {
        let newSyncAfter = info?.offlineSyncAfter
        let newValidUntil = info?.offlineValidUntil
        let newIssuedAt = info?.offlineIssuedAt
        guard item.offlineSyncAfter != newSyncAfter
            || item.offlineValidUntil != newValidUntil
            || item.offlineIssuedAt != newIssuedAt else {
            return false
        }
        item.offlineSyncAfter = newSyncAfter
        item.offlineValidUntil = newValidUntil
        item.offlineIssuedAt = newIssuedAt
        return true
    }

    private func clearOfflineWindow(on item: inout PluginLicenseItem) {
        item.offlineSyncAfter = nil
        item.offlineValidUntil = nil
        item.offlineIssuedAt = nil
    }

    /// Low-cost local snapshot refresh with no direct backend request.
    /// Targets licenses actually activated on this machine where the SDK has a
    /// local record. Remote seat changes are reconciled by the 45-minute
    /// backend heartbeat rather than by a high-frequency SDK request.
    ///
    /// Returns `(updated, changedKeys)`: callers can use `changedKeys` to
    /// decide whether locally cached license presentation needs persistence.
    func refreshFromSDKOnly(_ currentLicenses: [PluginLicenseItem]) async -> (updated: [PluginLicenseItem], changedKeys: [String]) {
        var refreshed = currentLicenses
        var changedKeys: [String] = []
        var inspected = 0

        for index in refreshed.indices {
            let license = refreshed[index]

            // Eligible states: anything where the SDK still has local
            // activation data and can give an authoritative answer.
            //   - active / updateAvailable: catch downgrades (suspended/revoked/expired).
            //   - suspended: catch reinstatements back to active.
            // Revoked/deactivating already wiped `activatedLicenseKey`, so the
            // SDK cannot recover them — the backend heartbeat owns that path.
            let isEligibleState = license.lifecycleState == .active
                || license.lifecycleState == .updateAvailable
                || license.lifecycleState == .suspended
            guard !license.isRevoked,
                  isEligibleState,
                  let licenseKey = license.activatedLicenseKey else {
                continue
            }

            var product = license.resolvedProduct
            if product.resolvedVariant == nil,
               let deduced = NexKeyReceiptInspector.deduceReceipt(for: license.tenantId ?? product.productID, productName: license.pluginName) {
                product = AppProduct(
                    name: product.name,
                    productID: product.productID,
                    purchaseURL: product.purchaseURL,
                    variant: deduced.variant
                )
                refreshed[index].product = product
                if refreshed[index].activationId == nil || refreshed[index].activationId != deduced.activationId {
                    refreshed[index].activationId = deduced.activationId
                }
            }
            guard let provider = runtimeRouter.provider(for: license.runtime) else {
                continue
            }
            // Re-establish ownership after relaunch before reading local SDK
            // state. The NexKey ABI does not return the raw key, so its
            // activation identifier is needed to associate the local receipt.
            let ownsThisKey = await provider.adoptLocalActivation(
                key: licenseKey,
                activationId: refreshed[index].activationId,
                for: product
            )
            guard ownsThisKey else {
                #if DEBUG
                Self.logger.debug("SDK snapshot: skipping productID=\(product.productID, privacy: .public) — SDK state is not about this key")
                #endif
                continue
            }

            inspected += 1
            let syncStatus = await provider.validate(product: product)

            #if DEBUG
            Self.logger.debug("SDK snapshot: productID=\(product.productID, privacy: .public) status=\(String(describing: syncStatus), privacy: .public)")
            #endif

            switch syncStatus {
            case .genuine, .genuineGracePeriod:
                // Reconcile the local SDK snapshot; the 45-minute backend
                // heartbeat remains authoritative for remote seat changes.
                if refreshed[index].lifecycleState == .suspended {
                    refreshed[index].lifecycleState = .active
                    changedKeys.append(licenseKey)
                }
                if refreshed[index].isOfflineGraceExpired {
                    refreshed[index].isOfflineGraceExpired = false
                    changedKeys.append(licenseKey)
                }
                if let info = try? await provider.getLicenseInfo(key: licenseKey, product: product) {
                    if let usage = info.activationUsage, !usage.isEmpty, usage != "--", refreshed[index].activationUsage != usage {
                        refreshed[index].activationUsage = usage
                        changedKeys.append(licenseKey)
                    }
                    if let sdkEdition = info.edition {
                        let ed = LicenseEdition(from: sdkEdition)
                        if refreshed[index].edition != ed {
                            refreshed[index].edition = ed
                            changedKeys.append(licenseKey)
                        }
                    }
                    if applyOfflineWindow(from: info, to: &refreshed[index]) {
                        changedKeys.append(licenseKey)
                    }
                }
                continue

            case .offlineGraceExpired:
                // Offline grace period (30 days) expired without network connectivity.
                // Maintain active lifecycle locally without clearing keys or deactivating,
                // so the user can refresh when back online.
                if refreshed[index].lifecycleState != .active {
                    refreshed[index].lifecycleState = .active
                    changedKeys.append(licenseKey)
                }
                if !refreshed[index].isOfflineGraceExpired {
                    refreshed[index].isOfflineGraceExpired = true
                    changedKeys.append(licenseKey)
                }
                if let info = try? await provider.getLicenseInfo(key: licenseKey, product: product),
                   applyOfflineWindow(from: info, to: &refreshed[index]) {
                    changedKeys.append(licenseKey)
                }
                continue

            case .suspended:
                clearOfflineWindow(on: &refreshed[index])
                if refreshed[index].lifecycleState != .suspended {
                    refreshed[index].lifecycleState = .suspended
                    changedKeys.append(licenseKey)
                }
                if let info = try? await provider.getLicenseInfo(key: licenseKey, product: product) {
                    if let usage = info.activationUsage, !usage.isEmpty, usage != "--", refreshed[index].activationUsage != usage {
                        refreshed[index].activationUsage = usage
                        changedKeys.append(licenseKey)
                    }
                    if let sdkEdition = info.edition {
                        let ed = LicenseEdition(from: sdkEdition)
                        if refreshed[index].edition != ed {
                            refreshed[index].edition = ed
                            changedKeys.append(licenseKey)
                        }
                    }
                }

            case .revoked:
                clearOfflineWindow(on: &refreshed[index])
                refreshed[index].activatedLicenseKey = nil
                refreshed[index].availableVersion = nil
                refreshed[index].isRevoked = true
                refreshed[index].lifecycleState = .deactivating
                if refreshed[index].deactivationDate == nil {
                    refreshed[index].deactivationDate = currentTimestamp()
                }
                changedKeys.append(licenseKey)

            case .expired:
                clearOfflineWindow(on: &refreshed[index])
                // Treat as terminal locally; backend sync will confirm the
                // domain code (license_expired vs license_unavailable).
                refreshed[index].activatedLicenseKey = nil
                refreshed[index].availableVersion = nil
                refreshed[index].lifecycleState = .deactivating
                changedKeys.append(licenseKey)

            case .deactivatedRemotely:
                clearOfflineWindow(on: &refreshed[index])
                // The seat was released somewhere else — nexkeyctl, the
                // backOffice, an offline proof, another admin. NOT a
                // revocation: the licence is still good and activating again
                // is a legitimate move, so `isRevoked` stays false and the
                // user lands on the deactivated panel with Retry Installation
                // rather than the terminal one.
                //
                // This is the case that used to be invisible. It arrived as
                // `.notActivated` — indistinguishable from a failed call —
                // and fell into the branch below that skips the cycle.
                refreshed[index].activatedLicenseKey = nil
                refreshed[index].availableVersion = nil
                refreshed[index].lifecycleState = .deactivating
                if refreshed[index].deactivationDate == nil {
                    refreshed[index].deactivationDate = currentTimestamp()
                }
                changedKeys.append(licenseKey)

            case .notActivated, .error:
                // The local SDK snapshot cannot be trusted for this cycle.
                #if DEBUG
                Self.logger.debug("SDK snapshot: skipping cycle productID=\(product.productID, privacy: .public) — local state unavailable")
                #endif
                continue
            }
        }

        #if DEBUG
        Self.logger.debug("SDK snapshot refresh done: inspected=\(inspected, privacy: .public) changed=\(changedKeys.count, privacy: .public)")
        #endif
        return (refreshed, changedKeys)
    }

    func needsRuntimeSync(_ license: PluginLicenseItem, now: TimeInterval = Date().timeIntervalSince1970) -> Bool {
        guard license.runtime == .nexkeyRuntimeV1,
              !license.isRevoked,
              license.lifecycleState != .deactivating,
              license.lifecycleState != .activating else {
            return false
        }
        if license.isOfflineGraceExpired || license.offlineWindowStatus(at: now) != .normal {
            return true
        }
        if let syncAfter = license.offlineSyncAfter, syncAfter > 0, now > TimeInterval(syncAfter) {
            return true
        }
        return false
    }

    func resyncDueNexKeyLicenses(
        _ licenses: [PluginLicenseItem],
        force: Bool,
        timeout: TimeInterval = 5.0
    ) async -> [PluginLicenseItem] {
        let now = Date().timeIntervalSince1970
        let eligible = licenses.filter { needsRuntimeSync($0, now: now) }
        guard !eligible.isEmpty else { return licenses }

        await withTaskGroup(of: Void.self) { group in
            for license in eligible {
                guard let key = license.lastKnownLicenseKey ?? license.activatedLicenseKey,
                      let provider = runtimeRouter.provider(for: .nexkeyRuntimeV1) else {
                    continue
                }
                var product = license.resolvedProduct
                if product.resolvedVariant == nil,
                   let receipt = NexKeyReceiptInspector.deduceReceipt(
                        for: license.tenantId ?? product.productID,
                        productName: license.pluginName) {
                    product = AppProduct(
                        name: product.name,
                        productID: product.productID,
                        purchaseURL: product.purchaseURL,
                        variant: receipt.variant
                    )
                }
                group.addTask {
                    let adopted = await provider.adoptLocalActivation(
                        key: key,
                        activationId: license.activationId,
                        for: product
                    )
                    guard adopted else { return }
                    if force || license.isOfflineGraceExpired {
                        _ = await provider.syncActivation(product: product, key: key, force: true, timeout: timeout)
                    } else {
                        _ = await provider.ensurePollerAndSyncIfDue(key: key, activationId: license.activationId, for: product)
                    }
                }
            }
        }

        let (updated, _) = await refreshFromSDKOnly(licenses)
        return updated
    }

    func refreshLicenses(
        _ currentLicenses: [PluginLicenseItem],
        allowsBackendSync: Bool = true,
        includeReleasesCheck: Bool = true,
        forceSDKSync: Bool = false,
        sdkSyncTimeout: TimeInterval = 7.0
    ) async -> LicenseRefreshResult {
        guard !currentLicenses.isEmpty else {
            return .fallback(currentLicenses, nil)
        }

        var refreshed = currentLicenses
        if forceSDKSync && allowsBackendSync {
            refreshed = await resyncDueNexKeyLicenses(refreshed, force: true, timeout: sdkSyncTimeout)
        }
        var sdkStatusesByKey: [String: LicenseValidationStatus] = [:]
        var backendRequests: [LicenseBackendSyncRequest] = []

        for index in refreshed.indices {
            if refreshed[index].isRevoked {
                refreshed[index].activatedLicenseKey = nil
                refreshed[index].availableVersion = nil
                refreshed[index].isOfflineGraceExpired = false
                clearOfflineWindow(on: &refreshed[index])
                refreshed[index].lifecycleState = .deactivating
                if refreshed[index].deactivationDate == nil {
                    refreshed[index].deactivationDate = currentTimestamp()
                }
                continue
            }

            if refreshed[index].lifecycleState == .deactivating {
                continue
            }

            var product = refreshed[index].resolvedProduct
            if product.resolvedVariant == nil,
               let deduced = NexKeyReceiptInspector.deduceReceipt(for: refreshed[index].tenantId ?? product.productID, productName: refreshed[index].pluginName) {
                product = AppProduct(
                    name: product.name,
                    productID: product.productID,
                    purchaseURL: product.purchaseURL,
                    variant: deduced.variant
                )
                refreshed[index].product = product
                if refreshed[index].activationId == nil || refreshed[index].activationId != deduced.activationId {
                    refreshed[index].activationId = deduced.activationId
                }
            }
            guard let licenseKey = refreshed[index].lastKnownLicenseKey ?? refreshed[index].activatedLicenseKey else {
                continue
            }

            let sdkStatus: LicenseValidationStatus?
            var sdkCovered = false

            if let provider = runtimeRouter.provider(for: refreshed[index].runtime) {
                // Port of Windows MainWindowViewModel: adopt local activation and validate
                // against the local receipt on disk instantly (<1ms), without blocking the
                // main sync loop on external network roundtrips or Thread.sleep.
                if refreshed[index].runtime == .nexkeyRuntimeV1 {
                    if await provider.adoptLocalActivation(
                        key: licenseKey,
                        activationId: refreshed[index].activationId,
                        for: product) {
                        if let identifier = await provider.localActivationIdentifier(for: product) {
                            refreshed[index].activationId = identifier
                        }
                        sdkCovered = true
                        let validationStatus = await provider.validate(product: product)
                        sdkStatus = isReliableSDKStatus(validationStatus) ? validationStatus : nil
                    } else {
                        sdkStatus = nil
                        refreshed[index].activationId = nil
                    }
                } else {
                    let sdkOwnsThisKey = await provider.adoptLocalActivation(
                        key: licenseKey,
                        activationId: refreshed[index].activationId,
                        for: product
                    )

                    if sdkOwnsThisKey {
                        let validationStatus = await provider.validate(product: product)
                        sdkStatus = isReliableSDKStatus(validationStatus) ? validationStatus : nil
                    } else {
                        sdkStatus = nil
                    }
                }
            } else {
                sdkStatus = nil
            }

            if let sdkStatus {
                sdkStatusesByKey[licenseKey] = sdkStatus
            }

            backendRequests.append(LicenseBackendSyncRequest(
                key: licenseKey,
                product: product,
                tenantId: refreshed[index].tenantId,
                installedVersion: refreshed[index].installedVersion,
                runtime: refreshed[index].runtime,
                edition: refreshed[index].edition.rawValue.lowercased(),
                useSyncBatch: !sdkCovered
            ))
        }

        let backendSyncs: [LicenseBackendSync]
        if allowsBackendSync {
            switch await licenseBackend.syncLicenses(
                backendRequests,
                includeReleasesCheck: includeReleasesCheck
            ) {
            case .success(let syncs):
                backendSyncs = syncs
            case .failure(let error):
                return .fallback(refreshed, fallbackNotice(for: error))
            }
        } else {
            backendSyncs = []
        }
        let backendSyncByKey = Dictionary(uniqueKeysWithValues: backendSyncs.map { ($0.key, $0) })

        for index in refreshed.indices {
            if refreshed[index].isRevoked || refreshed[index].lifecycleState == .deactivating {
                continue
            }

            let product = refreshed[index].product
            guard let licenseKey = refreshed[index].lastKnownLicenseKey ?? refreshed[index].activatedLicenseKey else {
                continue
            }

            let backendSync = backendSyncByKey[licenseKey]
            let localStatus = sdkStatusesByKey[licenseKey]
                ?? backendSync.map { validationStatus(for: $0.status) }

            // THE BACKEND IS THE AUTHORITY ON SEATS, and this is the only
            // signal that survives when the local SDK state is gone too —
            // which is exactly what a deactivation performed on this machine
            // leaves behind (the SDK deletes its own receipt and stored key).
            //
            // It outranks `.genuine` deliberately: a local receipt stays
            // cryptographically valid for its whole offline window, so an app
            // trusting it would keep showing "Active" for up to 30 days after
            // the seat was released. It does NOT outrank a worse verdict about
            // the licence itself — a revoked or suspended licence is a bigger
            // fact than a released seat, and the UI for it is different.
            //
            // `.unknown` changes nothing, by construction. See
            // MachineActivationState.
            let resolvedStatus: LicenseValidationStatus? = {
                guard backendSync?.activation == .removed else { return localStatus }
                switch localStatus {
                case .some(.revoked), .some(.suspended), .some(.expired):
                    return localStatus
                default:
                    return .deactivatedRemotely
                }
            }()

            if let resolvedProduct = backendSync?.product {
                let currentSlug = refreshed[index].pluginName.lowercased().filter { $0.isLetter || $0.isNumber }
                let resolvedSlug = resolvedProduct.displayName.lowercased().filter { $0.isLetter || $0.isNumber }
                let preservedVariant = resolvedProduct.variant ?? refreshed[index].product.variant
                let finalProduct = AppProduct(
                    name: resolvedProduct.name,
                    productID: resolvedProduct.productID,
                    purchaseURL: resolvedProduct.purchaseURL,
                    variant: preservedVariant
                )

                if !currentSlug.isEmpty && !resolvedSlug.isEmpty && currentSlug.hasSuffix(resolvedSlug) && currentSlug.count > resolvedSlug.count {
                    // Current local name has a vendor prefix (e.g. "PD - SoftClip" vs "SoftClip"); preserve it
                    refreshed[index].product = finalProduct
                } else {
                    refreshed[index].pluginName = finalProduct.displayName
                    refreshed[index].product = finalProduct
                }
            }

            // Reconcile the install-time SDK skip flag from backend sync so
            // licenses persisted before the field existed can recover, and so
            // any backend-side policy change propagates without a reinstall.
            if let skipLocal = backendSync?.skipLocalActivation {
                refreshed[index].skipLocalActivation = skipLocal
            }

            // The runtime needs the SAME reconciliation, and not having it was
            // the other half of the silent-deactivate bug. `runtime` used to be
            // written at install time only, by the paths that pass a
            // `licenseID` — so a license installed before the field existed, or
            // updated through `installUpdate`/`installPreviousVersion`, kept
            // `nil` forever while `skipLocalActivation` was refreshed to `true`
            // on every heartbeat. That pair is precisely what routed a
            // NexKey-backed license into the backend-only shortcut in
            // `deactivateLicense`. Every sync response already carries
            // `licensing.runtime`, and for a generation-1 tenant it is resolved
            // PER REQUEST from `X-NexKey-Capabilities`, not stored per tenant —
            // so the wire answer is the only current one, and a cached copy is
            // by nature a stale one.
            if let syncedRuntime = backendSync?.runtime {
                refreshed[index].runtime = syncedRuntime
            }
            if let syncedTenantId = backendSync?.tenantId {
                refreshed[index].tenantId = syncedTenantId
            }

            switch resolvedStatus {
            case .some(.genuine), .some(.genuineGracePeriod):
                let currentProduct = refreshed[index].resolvedProduct
                if refreshed[index].runtime == .nexkeyRuntimeV1,
                   sdkStatusesByKey[licenseKey] == nil,
                   !refreshed[index].skipLocalActivation,
                   let provider = runtimeRouter.provider(for: .nexkeyRuntimeV1) {
                    let activationStatus = await provider.activate(key: licenseKey, product: currentProduct)
                    switch activationStatus {
                    case .activated, .alreadyActivatedOnThisMachine:
                        refreshed[index].activationId = await provider.localActivationIdentifier(for: currentProduct)
                    default:
                        break
                    }
                }
                let sdkInfo = try? await runtimeRouter.provider(for: refreshed[index].runtime)?.getLicenseInfo(key: licenseKey, product: currentProduct)
                if let sdkInfo {
                    _ = applyOfflineWindow(from: sdkInfo, to: &refreshed[index])
                }
                if let edition = await resolvedEdition(
                    backendEdition: backendSync?.edition,
                    key: licenseKey,
                    product: currentProduct,
                    runtime: refreshed[index].runtime,
                    cachedInfo: sdkInfo
                ) {
                    refreshed[index].edition = edition
                }
                if let sdkUsage = sdkInfo?.activationUsage, !sdkUsage.isEmpty, sdkUsage != "--" {
                    refreshed[index].activationUsage = sdkUsage
                } else if let bUsage = backendSync?.activationUsage, !bUsage.isEmpty, bUsage != "--" {
                    refreshed[index].activationUsage = bUsage
                }
                refreshed[index].activatedLicenseKey = licenseKey
                refreshed[index].isRevoked = false
                refreshed[index].isOfflineGraceExpired = false
                if refreshed[index].lifecycleState != .updateAvailable {
                    refreshed[index].lifecycleState = .active
                }

            case .some(.offlineGraceExpired):
                if let sdkInfo = try? await runtimeRouter.provider(for: refreshed[index].runtime)?.getLicenseInfo(key: licenseKey, product: refreshed[index].resolvedProduct) {
                    _ = applyOfflineWindow(from: sdkInfo, to: &refreshed[index])
                }
                refreshed[index].activatedLicenseKey = licenseKey
                refreshed[index].isRevoked = false
                refreshed[index].isOfflineGraceExpired = true
                if refreshed[index].lifecycleState != .updateAvailable {
                    refreshed[index].lifecycleState = .active
                }

            case .some(.suspended):
                clearOfflineWindow(on: &refreshed[index])
                let sdkInfo = try? await runtimeRouter.provider(for: refreshed[index].runtime)?.getLicenseInfo(key: licenseKey, product: product)
                if let edition = await resolvedEdition(
                    backendEdition: backendSync?.edition,
                    key: licenseKey,
                    product: product,
                    runtime: refreshed[index].runtime,
                    cachedInfo: sdkInfo
                ) {
                    refreshed[index].edition = edition
                }
                if let sdkUsage = sdkInfo?.activationUsage, !sdkUsage.isEmpty, sdkUsage != "--" {
                    refreshed[index].activationUsage = sdkUsage
                } else if let bUsage = backendSync?.activationUsage, !bUsage.isEmpty, bUsage != "--" {
                    refreshed[index].activationUsage = bUsage
                }
                refreshed[index].activatedLicenseKey = licenseKey
                refreshed[index].isRevoked = false
                refreshed[index].isOfflineGraceExpired = false
                refreshed[index].lifecycleState = .suspended

            case .some(.revoked):
                clearOfflineWindow(on: &refreshed[index])
                refreshed[index].activatedLicenseKey = nil
                refreshed[index].availableVersion = nil
                refreshed[index].isRevoked = true
                refreshed[index].isOfflineGraceExpired = false
                refreshed[index].lifecycleState = .deactivating
                if refreshed[index].deactivationDate == nil {
                    refreshed[index].deactivationDate = currentTimestamp()
                }

            case .some(.deactivatedRemotely):
                clearOfflineWindow(on: &refreshed[index])
                // The seat is gone but the licence is not: no `isRevoked`, and
                // a deactivation date so the panel reads as a deactivation
                // rather than as an unexplained blank. Activating again is a
                // legitimate move from here.
                refreshed[index].activatedLicenseKey = nil
                refreshed[index].availableVersion = nil
                refreshed[index].isRevoked = false
                refreshed[index].isOfflineGraceExpired = false
                refreshed[index].activationId = nil
                refreshed[index].lifecycleState = .deactivating
                if refreshed[index].deactivationDate == nil {
                    refreshed[index].deactivationDate = currentTimestamp()
                }

            case .some:
                clearOfflineWindow(on: &refreshed[index])
                refreshed[index].activatedLicenseKey = nil
                refreshed[index].availableVersion = nil
                refreshed[index].isRevoked = false
                refreshed[index].isOfflineGraceExpired = false
                refreshed[index].lifecycleState = .deactivating

            case nil:
                break
            }

            let skipReleaseCheck = refreshed[index].lifecycleState == .suspended
                || refreshed[index].lifecycleState == .deactivating

            if allowsBackendSync, !skipReleaseCheck, let installedVersion = refreshed[index].installedVersion {
                let releases = (backendSync?.releases.isEmpty == false
                    ? backendSync?.releases ?? []
                    : ((try? await releaseProvider.listReleases(licenseKey: licenseKey)) ?? []))
                    .filter(\.isCurrentPlatform)

                // ORDERED BY VERSION, NEVER BY ARRIVAL. The backend sorts
                // releases by publication date, and one GitHub release fans
                // out into one entry PER ASSET whose version is read from the
                // asset's own file name — so "the first element" is "whatever
                // was published most recently", which is not the same thing as
                // "the highest version" and is exactly how an update offer for
                // a version that is not the newest (or not even this plugin's)
                // reached the card. Every other path in this app already picks
                // by version (`highestVersion`, `sortedReleases`); this one
                // was the outlier.
                let knownReleases = sortedReleases(
                    dedupedReleases(releases.map { ReleaseVersionInfo(version: $0.version, channel: $0.channel) })
                )

                if let latestRelease = knownReleases.first {
                    if compareVersions(latestRelease.version, installedVersion) == .orderedDescending {
                        refreshed[index].availableVersion = latestRelease.version
                        refreshed[index].lifecycleState = .updateAvailable
                    } else {
                        refreshed[index].availableVersion = nil
                        refreshed[index].lifecycleState = .active
                    }

                    // REPLACED, not merged. The backend response is the whole
                    // list of what exists right now, and merging kept every
                    // version this machine had ever seen — an unpublished,
                    // archived or renamed release stayed in the picker
                    // forever, offering a download the backend can no longer
                    // resolve. Both install paths already replace; only this
                    // one accumulated.
                    refreshed[index].previousVersions = knownReleases
                        .filter { $0.version != installedVersion }
                    refreshed[index].isInitialStatusLoad = true
                }
            }
        }

        return .success(refreshed)
    }

    /// Resolves the edition of a synced license.
    ///
    /// THE BACKEND ANSWER WINS. The local SDK is a fallback, consulted only
    /// when the response carried no edition at all, and that ordering is the
    /// fix: the SDK's edition metadata is a mirror of the backend's, kept in
    /// sync by nothing, and it never learned about `beta` — so letting it
    /// speak first rewrote every beta license as `full` on the first
    /// sync-batch after install (the Beta badge disappearing), and let a
    /// stale `trial`/`demo` metadata value outrank what the licence actually
    /// is today.
    ///
    /// `nil` means neither source could answer, and callers keep the stored
    /// edition rather than downgrading to a guess.
    private func resolvedEdition(
        backendEdition: LicenseEdition?,
        key: String,
        product: AppProduct,
        runtime: LicenseRuntime?,
        cachedInfo: LicenseInfo? = nil
    ) async -> LicenseEdition? {
        if let backendEdition {
            return backendEdition
        }

        let info: LicenseInfo?
        if let cachedInfo {
            info = cachedInfo
        } else {
            info = try? await runtimeRouter.provider(for: runtime)?.getLicenseInfo(key: key, product: product)
        }
        guard let info, let sdkEdition = info.edition else { return nil }
        return LicenseEdition(from: sdkEdition)
    }

    func fetchLicenseInfo(key: String, product: AppProduct, runtime: LicenseRuntime?) async throws -> LicenseInfo? {
        try await runtimeRouter.provider(for: runtime)?.getLicenseInfo(key: key, product: product)
    }

    func prepareActivationKeyOffline(
        _ rawKey: String,
        product: AppProduct,
        existingLicenses: [PluginLicenseItem]
    ) -> Result<ActivationPreparation, LicenseOperationError> {
        let trimmedKey = rawKey.trimmingCharacters(in: .whitespacesAndNewlines).uppercased()
        guard !trimmedKey.isEmpty else {
            return .failure(.local(AppMessages.text(.invalidKeyLocal)))
        }

        guard trimmedKey.isValidSignedLicenseKey else {
            return .failure(.local(AppMessages.text(.invalidKeyFormat)))
        }

        let alreadyExists = existingLicenses.contains {
            $0.activatedLicenseKey?.caseInsensitiveCompare(trimmedKey) == .orderedSame
                || $0.lastKnownLicenseKey?.caseInsensitiveCompare(trimmedKey) == .orderedSame
        }
        if alreadyExists {
            return .failure(.local(AppMessages.text(.keyAlreadyActivated)))
        }

        return .success(ActivationPreparation(key: trimmedKey, product: product, edition: .full, activationUsage: "--"))
    }

    private func validateInstallationLicense(
        key: String,
        activateOnMachine: Bool,
        tenantId: String? = nil
    ) async -> Result<InstallationValidationDetails, LicenseOperationError> {
        switch await licenseBackend.validateInstallationLicense(
            key: key,
            activateOnMachine: activateOnMachine,
            tenantId: tenantId
        ) {
        case .success(let validation):
            // Cryptlex-only — see AppLicenseBackendProvider.validateInstallationLicense
            // for why a NexKeyRuntime-routed license must not persist this
            // field into productCredentialStore.
            if validation.runtime == .cryptlexLexActivatorV1, let productData = validation.productData {
                do {
                    try productCredentialStore.saveProductData(productData, for: validation.product.productID)
                } catch {
                    return .failure(.local(AppMessages.text(.productCredentialsSaveFailed)))
                }
            }

            return .success(InstallationValidationDetails(
                product: validation.product,
                edition: validation.edition,
                skipLocalActivation: validation.skipLocalActivation,
                activationUsage: validation.activationUsage,
                productData: validation.productData,
                releases: validation.releases,
                message: validation.message,
                runtime: validation.runtime,
                tenantId: validation.tenantId
            ))
        case .failure(let error):
            return .failure(error)
        }
    }

    func runInstallation(
        for product: AppProduct,
        targetVersion: String? = nil,
        licenseKey: String? = nil,
        activateOnMachine: Bool = false,
        existingLicenses: [PluginLicenseItem] = [],
        licenseID: UUID? = nil,
        progress: @escaping @MainActor (InstallationStep, StepStatus, String?) -> Void,
        validatedLicense: @escaping @MainActor (InstallationValidationDetails) -> Void = { _ in },
        downloadProgress: @escaping @MainActor (DownloadStats) -> Void = { _ in }
    ) async -> InstallationExecutionResult {
        await licenseBackend.clearRateLimitCooldown()
        var installProduct = product.resolvedProduct
        var validatedReleases: [ReleaseInfo] = []
        var backendSuccessMessage: LicenseOperationMessage?
        var shouldSkipLocalActivation = false
        var installRuntime: LicenseRuntime?
        let knownTenantId: String? = {
            if let licenseID, let match = existingLicenses.first(where: { $0.id == licenseID })?.tenantId {
                return match
            }
            if let licenseKey {
                return existingLicenses.first(where: {
                    $0.lastKnownLicenseKey?.caseInsensitiveCompare(licenseKey) == .orderedSame
                        || $0.activatedLicenseKey?.caseInsensitiveCompare(licenseKey) == .orderedSame
                })?.tenantId
            }
            return nil
        }()
        var installTenantId: String? = knownTenantId
        var installTransactions: [PluginInstallTransaction] = []

        for step in InstallationStep.allCases {
            await MainActor.run {
                progress(step, .pending, nil)
            }
        }

        await MainActor.run {
            progress(.validatingLicense, .inProgress, nil)
        }

        if let licenseKey {
            switch await validateInstallationLicense(
                key: licenseKey,
                activateOnMachine: activateOnMachine,
                tenantId: installTenantId
            ) {
            case .success(let validationDetails):
                installProduct = validationDetails.product.resolvedProduct
                validatedReleases = validationDetails.releases
                backendSuccessMessage = validationDetails.message
                shouldSkipLocalActivation = validationDetails.skipLocalActivation
                installRuntime = validationDetails.runtime
                installTenantId = validationDetails.tenantId ?? installTenantId

                await MainActor.run {
                    validatedLicense(validationDetails)
                    progress(.validatingLicense, .completed, nil)
                }
            case .failure(let error):
                let detail = error.displayMessage
                await MainActor.run {
                    progress(.validatingLicense, .failed, detail)
                }
                return .failure(detail)
            }
        } else {
            let detail = AppMessages.text(.validateInvalidKey)
            await MainActor.run {
                progress(.validatingLicense, .failed, detail)
            }
            return .failure(detail)
        }

        await MainActor.run {
            progress(.downloadingRelease, .inProgress, nil)
        }

        let archiveURL: URL
        let installedVersion: String
        var allReleases: [ReleaseVersionInfo] = []
        do {
            let cachedReleases: [ReleaseInfo]
            if let licenseKey {
                cachedReleases = try await releaseProvider.listReleases(licenseKey: licenseKey)
            } else {
                cachedReleases = []
            }
            let releases = (validatedReleases.isEmpty ? cachedReleases : validatedReleases)
                .filter(\.isCurrentPlatform)
            allReleases = releases.map { ReleaseVersionInfo(version: $0.version, channel: $0.channel) }
            let release: ReleaseInfo
            if let targetVersion {
                guard let found = releases.first(where: { $0.version == targetVersion }) else {
                    throw PluginInstallerError.downloadFailed(AppMessages.text(.releaseVersionNotFound, targetVersion))
                }
                release = found
            } else {
                // Same ordering rule as the refresh path: the highest version,
                // not whatever the backend happened to list first. Picking the
                // first element downloaded the most recently PUBLISHED asset,
                // which on a repo that ships several plugins from one release
                // line is routinely not the newest build of this one.
                guard let latest = highestRelease(in: releases) else {
                    throw PluginInstallerError.downloadFailed(AppMessages.text(.noReleasesAvailable))
                }
                release = latest
            }

            installedVersion = release.version
            #if DEBUG
            print("[Workflow] selected release id=\(release.id) name=\(release.name) version=\(release.version) channel=\(release.channel) totalFiles=\(release.totalFiles)")
            #endif
            archiveURL = try await releaseProvider.downloadRelease(
                releaseId: release.id,
                productID: installProduct.productID,
                licenseKey: licenseKey,
                channel: release.channel,
                tenantId: installTenantId
            ) { event in
                if case .downloading(let stats) = event {
                    Task { @MainActor in
                        downloadProgress(stats)
                    }
                }
            }
            #if DEBUG
            let archiveSize = (try? FileManager.default.attributesOfItem(atPath: archiveURL.path)[.size] as? NSNumber)?.int64Value ?? -1
            print("[Workflow] download returned archive=\(archiveURL.path) size=\(archiveSize)")
            #endif
        } catch {
            let detail = AppMessages.text(.downloadFailed, userFacingDownloadMessage(for: error))
            await MainActor.run {
                progress(.downloadingRelease, .failed, detail)
            }
            return .failure(detail)
        }

        defer {
            Task {
                await pluginInstaller.cleanup()
            }
        }

        await MainActor.run {
            progress(.downloadingRelease, .completed, nil)
            progress(.installingPlugin, .inProgress, nil)
        }

        let ofxBundles: [URL]
        do {
            let extractDir = try await pluginInstaller.extractArchive(at: archiveURL)
            ofxBundles = try await pluginInstaller.findOFXBundles(in: extractDir)
            #if DEBUG
            print("[Workflow] OFX bundles found count=\(ofxBundles.count) names=\(ofxBundles.map(\.lastPathComponent).joined(separator: ", "))")
            #endif
            guard !ofxBundles.isEmpty else {
                throw PluginInstallerError.extractionFailed(AppMessages.text(.noOFXBundlesFound))
            }
        } catch {
            let detail = AppMessages.text(.extractFailed, userFacingExtractionMessage(for: error))
            await MainActor.run {
                progress(.installingPlugin, .failed, detail)
            }
            return .failure(detail)
        }

        await MainActor.run {
            progress(.installingPlugin, .inProgress, nil)
        }

        func failActivation(_ detail: String) async -> InstallationExecutionResult {
            // Commit installed plugin files rather than triggering a second privileged
            // AppleScript execution to roll them back. Matching Windows behavior: the
            // OFX bundle is safely installed, but unlicensed; activation failures surface
            // the error immediately without prompting for an administrative password again.
            await pluginInstaller.commitInstallTransactions(installTransactions)

            await MainActor.run {
                progress(.activatingLicense, .failed, detail)
            }
            return .failure(detail)
        }

        var installedBundleNames: [String] = []
        let currentLicense = existingLicenses.first { $0.id == licenseID }
        let previouslyInstalled = currentLicense?.installedBundleNames ?? []

        do {
            let ext = ".ofx.bundle"
            let productSuffix = String(installProduct.productID
                .replacingOccurrences(of: "-", with: "")
                .prefix(6))
            let environmentSuffix = AppEnvironment.current.installedBundleNameSuffix
            for bundle in ofxBundles {
                let originalBundleName = bundle.lastPathComponent
                let originalBaseName = originalBundleName.hasSuffix(ext)
                    ? String(originalBundleName.dropLast(ext.count))
                    : originalBundleName
                var candidateBaseName = originalBaseName
                if let environmentSuffix {
                    candidateBaseName += "-\(environmentSuffix)"
                }
                let candidateBundleName = "\(candidateBaseName)\(ext)"
                let conflictExists = existingLicenses.contains { other in
                    other.product.productID != installProduct.productID
                        && other.installedBundleNames.contains(candidateBundleName)
                        && other.lifecycleState != .deactivating
                }

                var effectiveBaseName = originalBaseName
                if conflictExists {
                    effectiveBaseName += "-\(productSuffix)"
                }
                if let environmentSuffix {
                    effectiveBaseName += "-\(environmentSuffix)"
                }

                let effectiveBundleName = "\(effectiveBaseName)\(ext)"
                let obsoleteNames = await pluginInstaller.findObsoleteBundles(
                    for: effectiveBundleName,
                    installedBundleNames: previouslyInstalled
                )

                let transaction = try await pluginInstaller.installOFXBundleTransactional(
                    from: bundle,
                    bundleName: effectiveBundleName,
                    licenseID: licenseID,
                    obsoleteBundleNames: obsoleteNames
                )
                installTransactions.append(transaction)
                installedBundleNames.append(effectiveBundleName)
            }
        } catch {
            var detail = AppMessages.text(.installFailed, userFacingInstallationMessage(for: error))
            if !installTransactions.isEmpty {
                do {
                    try await pluginInstaller.rollbackInstallTransactions(installTransactions)
                } catch {
                    detail += " Could not restore previous plugin files: \(userFacingInstallationMessage(for: error))"
                }
            }
            await MainActor.run {
                progress(.installingPlugin, .failed, detail)
            }
            return .failure(detail)
        }

        await MainActor.run {
            progress(.installingPlugin, .completed, nil)
            progress(.activatingLicense, .inProgress, nil)
        }

        // D42 — step 4, here and never earlier: download/install happen in
        // between steps 1 and 4, so migrating at validate time would rename
        // the row to a binding no installed plugin holds yet. Only meaningful
        // for the SDK path; the backend itself no-ops (`runtime_not_applicable`)
        // for anything else, so this is skipped locally as a pure optimization.
        if installRuntime == .nexkeyRuntimeV1, let licenseKey {
            await licenseBackend.migrateBinding(key: licenseKey, tenantId: installTenantId)
        }

        // `skipLocalActivation` predates Fase 5 and is scoped to the Cryptlex
        // path only: every OpenKey response sets it `true` unconditionally
        // (verified against staging — it always has, legacy included, since
        // OpenKey never had a local Cryptlex activation to skip). A
        // NexKeyRuntime-routed license needs the opposite of what that flag
        // says here: D41 moved the real activation OFF `validate-installation`
        // and onto the SDK, so `runInstallation` — not a server flag — is what
        // must call it.
        let needsLocalActivation = installRuntime == .nexkeyRuntimeV1 || !shouldSkipLocalActivation

        // `activateOnMachine: false` NEEDED THE SAME CORRECTION AS
        // `skipLocalActivation`, and not getting it was a silent-unlicensed
        // bug. The flag means "this machine already holds its seat, do not
        // claim another" — installUpdate and installSpecificVersion both send
        // it. That is right for Cryptlex, where validate-installation is what
        // records the machine and a reinstall must not consume a second seat.
        //
        // On the NexKeyRuntime path it left NOBODY activating. D41 made
        // validate-installation a pre-check that writes nothing
        // (`seatOperationFor` -> 'precheck' -> syncLicense), so if the app also
        // skips the SDK call, an update finishes with no seat and no local
        // receipt — and the code below still marks `.activatingLicense`
        // `.completed` and returns success. The plugin installs, the app says
        // it activated, and the plugin refuses to render, with no error
        // anywhere to explain it.
        //
        // WHAT THE FLAG REALLY ASSERTS — "this machine already holds it" — is
        // a question the SDK can answer locally, so ask it instead of assuming
        // it. `validate()` is `load_local` plus a snapshot read: no network, no
        // seat. Only a machine that turns out NOT to hold the license activates,
        // which is exactly the case the flag was silently mishandling. A
        // machine that does hold it still skips, so a reinstall costs nothing,
        // and re-activating is safe anyway — the gateway upserts on the same
        // machine binding and answers E_PRODUCT_ACTIVATED, which maps to
        // `.alreadyActivatedOnThisMachine` and breaks through as success.
        //
        // An indeterminate result (`.error`) activates too: activation is
        // idempotent for a machine that already holds the seat, so guessing
        // "activate" costs nothing there, while guessing "skip" reintroduces
        // exactly this bug.
        var shouldActivateLocally = activateOnMachine
        if !shouldActivateLocally, installRuntime == .nexkeyRuntimeV1, licenseKey != nil,
           let activationProvider = runtimeRouter.provider(for: installRuntime) {
            switch await activationProvider.validate(product: installProduct) {
            case .genuine, .genuineGracePeriod:
                shouldActivateLocally = false
            default:
                shouldActivateLocally = true
            }
        }

        if shouldActivateLocally, needsLocalActivation, let licenseKey,
           let activationProvider = runtimeRouter.provider(for: installRuntime) {
            let activationStatus = await activationProvider.activate(key: licenseKey, product: installProduct)
            switch activationStatus {
            case .activated, .alreadyActivatedOnThisMachine:
                break
            case .revoked:
                let detail = AppMessages.text(.activationRevoked)
                return await failActivation(detail)
            case .suspended:
                let detail = AppMessages.text(.activationSuspended)
                return await failActivation(detail)
            case .noActivationsLeft:
                let detail = AppMessages.text(.activationLimitReached)
                return await failActivation(detail)
            case .invalidKey:
                let detail = AppMessages.text(.activationInvalidKey)
                return await failActivation(detail)
            case .expired:
                let detail = AppMessages.text(.activationExpired)
                return await failActivation(detail)
            case .error(let message):
                let detail = AppMessages.text(.activationFailed, message)
                return await failActivation(detail)
            }
        }

        await pluginInstaller.commitInstallTransactions(installTransactions)

        await MainActor.run {
            progress(.activatingLicense, .completed, nil)
        }

        return .success(
            installedProduct: installProduct,
            installedVersion: installedVersion,
            installedBundleNames: installedBundleNames,
            allReleases: allReleases,
            message: backendSuccessMessage
        )
    }

    func deactivateLicense(for license: PluginLicenseItem) async -> DeactivationExecutionResult {
        let key = license.lastKnownLicenseKey ?? license.activatedLicenseKey

        // Licenses installed with skipLocalActivation never had a Cryptlex
        // local activation — there is no productData on disk and calling the
        // SDK would fail with sdkProductConfigurationMissing. Skip straight to
        // the backend-driven usage refresh so the UI can finish the deactivate
        // flow cleanly.
        //
        // Every OpenKey response sets this `true` unconditionally (verified
        // against staging) — legacy OpenKey never had a local SDK to begin
        // with, but a NexKeyRuntime-routed license now does, and skipping
        // straight to a read-only usage refresh here would leave its seat
        // permanently consumed: only `NexKeyRuntimeProvider.deactivate()`
        // (reached via `deactivationRoute` below) actually releases it.
        //
        // ONLY `.legacyBackendOnly` MAY TAKE THIS SHORTCUT — "not NexKey" is
        // not the same question and was the bug. `skipLocalActivation` is
        // written by the OpenKey provider and nothing else (the Cryptlex path
        // always sends `false`), so `true` here PROVES an OpenKey tenant, and
        // an OpenKey tenant is never `.cryptlexLexActivatorV1`. A license
        // sitting at `.cryptlexLexActivatorV1` or `nil` with the flag set is
        // therefore not a Cryptlex license — it is a NexKey one whose runtime
        // this app never recorded (installed by a build predating the field,
        // or by `installUpdate`/`installPreviousVersion`, which used to drop
        // it), and `!= .nexkeyRuntimeV1` waved exactly that case through:
        // deactivate returned `.success`, the UI showed "deactivated", and no
        // request was ever sent — the seat stayed live on the server forever.
        // Anything not provably local-SDK-free now goes to
        // `deactivationRoute`, which asks the backend instead of guessing.
        if license.skipLocalActivation, license.runtime == .legacyBackendOnly {
            let updatedUsage: String
            if let key, !key.isEmpty {
                updatedUsage = await fetchActivationUsage(for: key)
            } else {
                updatedUsage = license.activationUsage
            }
            return .success(updatedUsage: updatedUsage)
        }

        let route = await deactivationRoute(for: license, key: key)
        switch route {
        case .backendOnly(let updatedUsage):
            return .success(updatedUsage: updatedUsage)
        case .sdk(let product, let runtime):
            guard let provider = runtimeRouter.provider(for: runtime) else {
                return .failure(AppMessages.text(.deactivateFailed, AppMessages.text(.sdkProductConfigurationMissing, license.product.displayName)))
            }
            let status = await provider.deactivate(product: product.resolvedProduct, key: key)
            return await finishSDKDeactivation(status, key: key, fallbackUsage: license.activationUsage)
        case nil:
            return .failure(AppMessages.text(.deactivateFailed, AppMessages.text(.sdkProductConfigurationMissing, license.product.displayName)))
        }
    }

    private func finishSDKDeactivation(
        _ status: LicenseDeactivationStatus,
        key: String?,
        fallbackUsage: String
    ) async -> DeactivationExecutionResult {

        switch status {
        case .deactivated, .notActivated:
            let updatedUsage: String
            if let key, !key.isEmpty {
                let fetched = await fetchActivationUsage(for: key)
                updatedUsage = (fetched.isEmpty || fetched == "--") ? fallbackUsage : fetched
            } else {
                updatedUsage = fallbackUsage
            }
            return .success(updatedUsage: updatedUsage)
        case .error(let detail):
            return .failure(AppMessages.text(.deactivateFailed, detail))
        }
    }

    private func deactivationRoute(for license: PluginLicenseItem, key: String?) async -> DeactivationRoute? {
        // NexKeyRuntimeProvider never populates `productCredentialStore` —
        // its configuration lives in `NexKeyRuntimeConfigurationStore`, a
        // separate key space, precisely so this check stays a Cryptlex-only
        // signal — so `hasStoredProductData` can never see it; the license's
        // own `runtime` is the signal for this path instead.
        if license.runtime == .nexkeyRuntimeV1 {
            var targetProduct = license.resolvedProduct
            if targetProduct.resolvedVariant == nil {
                let tenantOrProd = license.tenantId ?? targetProduct.productID
                if let deduced = NexKeyReceiptInspector.deduceReceipt(for: tenantOrProd, productName: license.pluginName) {
                    targetProduct = AppProduct(
                        name: targetProduct.name,
                        productID: targetProduct.productID,
                        purchaseURL: targetProduct.purchaseURL,
                        variant: deduced.variant
                    )
                }
            }
            return .sdk(product: targetProduct, runtime: .nexkeyRuntimeV1)
        }
        // Stored ProductData proves a local Cryptlex activation ONLY for a
        // license the Cryptlex path actually wrote, and `skipLocalActivation`
        // is how that is known: the Cryptlex branch always sends `false`, the
        // OpenKey branch always `true` (appClient — validation.ts vs
        // providers/openkey.ts). Gating on it keeps the offline deactivate
        // every pre-Fase-5 Cryptlex license depends on — no runtime recorded,
        // blob on disk, no network needed — while stopping a STALE blob from
        // hijacking the route. Stale ones exist: this app saved every
        // response's productData unconditionally until
        // `AppLicenseBackendProvider` learned to persist it for Cryptlex only,
        // so a NexKey-routed product can still have a Cryptlex-era blob on
        // disk. Unguarded, that blob answered "yes" here and sent the
        // deactivation to `LexActivatorProvider` — the wrong SDK, which
        // cannot release an OpenKey seat and, with no runtime recorded to
        // contradict it, was reached without the backend ever being asked.
        if !license.skipLocalActivation, hasStoredProductData(for: license.product) {
            return .sdk(product: license.product, runtime: license.runtime)
        }

        guard let key, !key.isEmpty else {
            return nil
        }

        switch await licenseBackend.syncLicenses([
            LicenseBackendSyncRequest(
                key: key,
                product: license.product,
                tenantId: license.tenantId,
                edition: license.edition.rawValue.lowercased()
            )
        ]) {
        case .success(let syncs):
            guard let sync = syncs.first(where: { $0.key == key }) else {
                return nil
            }

            // Checked before `skipLocalActivation` on purpose: every OpenKey
            // sync response sets that flag `true` unconditionally, which
            // would otherwise route a NexKey-routed license to `.backendOnly`
            // and leave its seat unreleased.
            if sync.runtime == .nexkeyRuntimeV1 {
                return .sdk(product: sync.product.resolvedProduct, runtime: .nexkeyRuntimeV1)
            }

            if sync.skipLocalActivation == true {
                return .backendOnly(updatedUsage: sync.activationUsage)
            }

            if hasStoredProductData(for: sync.product) {
                return .sdk(product: sync.product, runtime: sync.runtime)
            }

            if hasStoredProductData(for: license.product) {
                return .sdk(product: license.product, runtime: sync.runtime)
            }

            return nil
        case .failure:
            return nil
        }
    }

    private func hasStoredProductData(for product: AppProduct) -> Bool {
        guard let productData = try? productCredentialStore.loadProductData(for: product.productID) else {
            return false
        }

        return !productData.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
    }

    func uninstallPluginBundles(for license: PluginLicenseItem) async -> Result<Void, LicenseOperationError> {
        for bundleName in license.installedBundleNames {
            do {
                try await pluginInstaller.uninstallOFXBundle(bundleName: bundleName)
            } catch PluginInstallerError.authenticationCancelled {
                return .failure(.local(AppMessages.text(.installerAuthenticationCancelled)))
            } catch {
                let detail = (error as? LocalizedError)?.errorDescription ?? error.localizedDescription
                return .failure(.local(detail))
            }
        }
        return .success(())
    }

    func sortedReleases(_ releases: [ReleaseVersionInfo]) -> [ReleaseVersionInfo] {
        releases.sorted { compareVersions($0.version, $1.version) == .orderedDescending }
    }

    /// The release with the highest version, keeping the FIRST of any tie.
    ///
    /// The tie-break is not cosmetic: one version legitimately arrives as
    /// several entries (one per published asset) and they carry different
    /// download ids, so "first wins" is what preserves the asset this call
    /// used to resolve to before ordering by version existed.
    func highestRelease(in releases: [ReleaseInfo]) -> ReleaseInfo? {
        releases.reduce(nil) { best, candidate in
            guard let best else { return candidate }
            return compareVersions(candidate.version, best.version) == .orderedDescending ? candidate : best
        }
    }

    /// Collapses the several entries a single version can arrive as — one per
    /// published asset — keeping the first, which is the backend's freshest
    /// (it orders by publication date) and therefore the one whose channel is
    /// worth trusting.
    func dedupedReleases(_ releases: [ReleaseVersionInfo]) -> [ReleaseVersionInfo] {
        var seen: Set<String> = []
        return releases.filter { seen.insert($0.version).inserted }
    }

    func fetchActivationUsage(for key: String, product: AppProduct? = nil, runtime: LicenseRuntime? = nil) async -> String {
        if let product, let runtime {
            if let info = try? await runtimeRouter.provider(for: runtime)?.getLicenseInfo(key: key, product: product),
               let usage = info.activationUsage, !usage.isEmpty, usage != "--" {
                return usage
            }
        }
        let bUsage = await licenseBackend.activationUsage(for: key)
        if !bUsage.isEmpty && bUsage != "--" {
            return bUsage
        }
        return "--"
    }

    func highestVersion(in versions: [String]) -> String? {
        sortedVersions(Array(Set(versions))).first
    }

    func sortedVersions(_ versions: [String]) -> [String] {
        versions.sorted { compareVersions($0, $1) == .orderedDescending }
    }

    private struct ParsedSemver {
        let numbers: [Int]
        let prerelease: [String]?
    }

    private func parseSemver(_ raw: String) -> ParsedSemver? {
        let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        if trimmed.isEmpty { return nil }

        let withoutBuild = trimmed.split(separator: "+", maxSplits: 1).first.map(String.init) ?? trimmed
        let withoutPrefix = withoutBuild.hasPrefix("v") || withoutBuild.hasPrefix("V")
            ? String(withoutBuild.dropFirst())
            : withoutBuild

        let dashComponents = withoutPrefix.split(separator: "-", maxSplits: 1)
        let numericPart = String(dashComponents.first ?? "")
        let prereleasePart = dashComponents.count > 1 ? String(dashComponents[1]) : nil

        let rawNumbers = numericPart.split(separator: ".")
        var numbers: [Int] = []
        for part in rawNumbers {
            let digits = part.prefix { $0.isASCII && $0.isNumber }
            if let val = Int(digits) {
                numbers.append(val)
            } else {
                numbers.append(0)
            }
        }
        if numbers.isEmpty { return nil }

        let prereleaseIds: [String]? = prereleasePart.map {
            $0.split(separator: ".").map(String.init)
        }

        return ParsedSemver(numbers: numbers, prerelease: prereleaseIds)
    }

    func compareVersions(_ lhs: String, _ rhs: String) -> ComparisonResult {
        guard let left = parseSemver(lhs), let right = parseSemver(rhs) else {
            return lhs.compare(rhs, options: .numeric)
        }

        let maxCount = max(left.numbers.count, right.numbers.count)
        for index in 0..<maxCount {
            let lVal = index < left.numbers.count ? left.numbers[index] : 0
            let rVal = index < right.numbers.count ? right.numbers[index] : 0
            if lVal > rVal { return .orderedDescending }
            if lVal < rVal { return .orderedAscending }
        }

        // SemVer: A version without prerelease has higher precedence than with prerelease
        // e.g. 1.14 > 1.14-beta.1
        if left.prerelease == nil && right.prerelease != nil {
            return .orderedDescending
        }
        if left.prerelease != nil && right.prerelease == nil {
            return .orderedAscending
        }

        if let leftPre = left.prerelease, let rightPre = right.prerelease {
            let preCount = max(leftPre.count, rightPre.count)
            for i in 0..<preCount {
                if i >= leftPre.count { return .orderedAscending }
                if i >= rightPre.count { return .orderedDescending }

                let lId = leftPre[i]
                let rId = rightPre[i]

                let lNum = Int(lId)
                let rNum = Int(rId)

                if let lN = lNum, let rN = rNum {
                    if lN > rN { return .orderedDescending }
                    if lN < rN { return .orderedAscending }
                } else if lNum != nil && rNum == nil {
                    // Numeric identifier has lower precedence than non-numeric
                    return .orderedAscending
                } else if lNum == nil && rNum != nil {
                    return .orderedDescending
                } else {
                    let cmp = lId.compare(rId)
                    if cmp != .orderedSame { return cmp }
                }
            }
        }

        return .orderedSame
    }

    private func fallbackNotice(for error: LicenseOperationError) -> BackendFallbackNotice {
        error.fallbackNotice ?? BackendFallbackNotice(
            userMessage: error.displayMessage,
            supportCode: "LICENSE_REFRESH_FAILED",
            canRetry: true,
            preservesCachedData: true
        )
    }

    private func userFacingInstallerMessage(for error: PluginInstallerError) -> String {
        switch error {
        case .downloadFailed(let detail):
            let trimmed = detail.trimmingCharacters(in: .whitespacesAndNewlines)
            return trimmed.isEmpty ? AppMessages.text(.installerDownloadFailed) : trimmed
        case .extractionFailed:
            return AppMessages.text(.installerExtractionFailed)
        case .installationFailed:
            return AppMessages.text(.installerInstallationFailed)
        case .authenticationCancelled:
            return AppMessages.text(.installerAuthenticationCancelled)
        }
    }

    private func userFacingDownloadMessage(for error: Error) -> String {
        if let installerError = error as? PluginInstallerError {
            return userFacingInstallerMessage(for: installerError)
        }

        if let backendError = error as? AppBackendError {
            switch backendError {
            case .http(_, let payload):
                return AppMessages.backendErrorText(
                    code: payload?.code,
                    backendMessage: payload?.message,
                    default: AppMessages.text(.installerDownloadFailed)
                )
            case .transport:
                return AppMessages.text(.installerDownloadFailed)
            case .decoding:
                return AppMessages.text(.installerDownloadFailed)
            case .missingConfiguration, .invalidURL:
                return AppMessages.text(.serviceUnavailable)
            case .unknown:
                return AppMessages.text(.installerDownloadFailed)
            case .integrityCheckFailed, .integrityCheckMissing:
                return AppMessages.text(.installerIntegrityCheckFailed)
            }
        }

        if error is URLError {
            return AppMessages.text(.installerDownloadFailed)
        }

        return AppMessages.text(.installerDownloadFailed)
    }

    private func userFacingExtractionMessage(for error: Error) -> String {
        if let installerError = error as? PluginInstallerError {
            return userFacingInstallerMessage(for: installerError)
        }

        return AppMessages.text(.installerExtractionFailed)
    }

    private func userFacingInstallationMessage(for error: Error) -> String {
        if let installerError = error as? PluginInstallerError {
            return userFacingInstallerMessage(for: installerError)
        }

        return AppMessages.text(.installerInstallationFailed)
    }

    /// Whether an SDK answer is a VERDICT (act on it) or an absence of one
    /// (fall back to the backend).
    ///
    /// `.deactivatedRemotely` belongs here and `.notActivated` does not, and
    /// that difference is exactly what this list used to hide: both arrived
    /// as `.notActivated`, so the one case where the SDK HAD reached the
    /// server and been told the seat was gone got filed under "no
    /// information", alongside every network failure.
    private func isReliableSDKStatus(_ status: LicenseValidationStatus) -> Bool {
        switch status {
        case .genuine, .genuineGracePeriod, .offlineGraceExpired, .suspended, .revoked, .deactivatedRemotely:
            return true
        default:
            return false
        }
    }

    private func validationStatus(for backendStatus: LicenseBackendStatus) -> LicenseValidationStatus {
        switch backendStatus {
        case .active:
            return .genuine
        case .expired:
            return .expired
        case .suspended:
            return .suspended
        case .revoked:
            return .revoked
        case .notFound, .unknown:
            return .notActivated
        }
    }

    private func currentTimestamp() -> String {
        let formatter = DateFormatter()
        formatter.locale = Locale(identifier: "pt_BR")
        formatter.dateFormat = "dd/MM/yyyy HH:mm:ss"
        return formatter.string(from: Date())
    }

    func checkReleases(for tenantId: String, matchItem: PluginLicenseItem?) async -> [ReleaseInfo]? {
        await licenseBackend.checkReleases(for: tenantId, matchItem: matchItem)
    }
}
