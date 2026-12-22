import Foundation

/// `LicenseProvider` over the NexKeyRuntime C ABI (`nexkeyruntime.h`), the
/// SDK-routed sibling of `LexActivatorProvider`. Conforms to the same
/// runtime-agnostic protocol so `LicenseRuntimeRouter` (Fase 5, Round 3) can
/// hand either provider to `LicenseWorkflowCoordinator` without it knowing
/// which SDK is underneath.
///
/// Unlike Cryptlex's global mutable state (reinitialized before every call,
/// see `LexActivatorProvider.initializeSDK`), NexKeyRuntime hands out an
/// explicit `NexKeyRuntimeLicenseHandle*` per configuration — created once
/// per product and reused, mirroring `mc::License` in the ColorEqualizer
/// plugin's `MCLicense.h`, the reference this class's lifecycle is ported
/// from.
final class NexKeyRuntimeProvider: LicenseProvider, @unchecked Sendable {
    private let sdkQueue = DispatchQueue(label: "com.mcappstools.nexkeyruntime")
    /// Where `set_product_data`/`set_tenant_id`/`set_variant` get their
    /// values. Backend-first, catalog-fallback — see
    /// `NexKeyProductDataResolver`. Injected so tests can supply an entry
    /// without touching Application Support.
    private let productDataResolver: NexKeyProductDataResolving
    /// Confined to `sdkQueue` — every read and write happens inside a block
    /// dispatched to it, so no separate lock is needed for the dictionary
    /// itself (the C handle it stores is not thread-confined the same way;
    /// see the poller-callback note below).
    private var handles: [String: NexKeyHandleContext] = [:]

    init(productDataResolver: NexKeyProductDataResolving = NexKeyProductDataResolver()) {
        self.productDataResolver = productDataResolver
    }

    deinit {
        handles.removeAll()
    }

    // MARK: - Per-product handle

    /// Holds one product's handle plus the state the poller callback (which
    /// runs on the SDK's own background thread, never `sdkQueue`) needs to
    /// report back safely.
    /// Immutable callback target stored on `NexKeyHandleContext` so the C
    /// poller callback never takes an unretained reference to a context that
    /// is already executing `deinit`. Stored properties remain valid until
    /// after `deinit` finishes `nexkeyruntime_license_destroy(handle)`.
    private final class CallbackTarget {
        let syncSignal: SyncPollSignal
        let tenantId: String
        let variant: String

        init(syncSignal: SyncPollSignal, tenantId: String, variant: String) {
            self.syncSignal = syncSignal
            self.tenantId = tenantId
            self.variant = variant
        }
    }

    private final class NexKeyHandleContext {
        let handle: OpaquePointer
        /// The configuration this handle was built from. Kept so
        /// `context(for:)` can tell a still-current handle from one whose
        /// tenant rotated its signing key underneath it.
        let entry: NexKeyProductDataEntry
        let syncSignal = SyncPollSignal()
        let callbackTarget: CallbackTarget

        /// The key most recently handed to `activate()` on this handle,
        /// cleared on `deactivate()`. NexKeyRuntime's ABI never hands a raw
        /// key back (unlike Cryptlex's `GetLicenseKey`), so this in-memory
        /// cache is the only way `activatedKey(for:)`/`getLicenseInfo` can
        /// answer. Deliberate, flagged gap: it does not survive an app
        /// relaunch — a genuinely active license then reads as "unknown key"
        /// for one refresh cycle, until `refreshLicenses`'s fuller path
        /// (which does not depend on this cache) re-establishes state.
        var lastActivatedKey: String?
        var lastActivationsUsed: Int32 = 0
        var lastMaxActivations: Int32 = 0

        private let seedLock = NSLock()
        private var needsKeystoreSeed = false
        private var seedSyncInFlight = false

        init(handle: OpaquePointer, entry: NexKeyProductDataEntry) {
            self.handle = handle
            self.entry = entry
            self.callbackTarget = CallbackTarget(
                syncSignal: syncSignal,
                tenantId: entry.tenantId,
                variant: entry.variant
            )
        }

        deinit {
            nexkeyruntime_license_destroy(handle)
        }

        func markNeedsKeystoreSeed() {
            seedLock.lock()
            needsKeystoreSeed = true
            seedLock.unlock()
        }

        func beginKeystoreSeedSync() -> Bool {
            seedLock.lock()
            defer { seedLock.unlock() }
            guard needsKeystoreSeed, !seedSyncInFlight else {
                return false
            }
            seedSyncInFlight = true
            return true
        }

        func finishKeystoreSeedSync(succeeded: Bool) {
            seedLock.lock()
            seedSyncInFlight = false
            if succeeded {
                needsKeystoreSeed = false
            }
            seedLock.unlock()
        }
    }

    /// Thread-safe counter the poller callback bumps. `NSLock` rather than
    /// `sdkQueue`, because the callback fires on the SDK's own background
    /// thread — the ABI documents it must not block and must not call back
    /// into the handle, so it cannot itself hop onto `sdkQueue`.
    private final class SyncPollSignal {
        private let lock = NSLock()
        private var count = 0

        func bump() {
            lock.lock()
            count += 1
            lock.unlock()
        }

        func snapshot() -> Int {
            lock.lock()
            defer { lock.unlock() }
            return count
        }
    }

    private func unsupportedProductError(for product: AppProduct) -> LicenseActivationStatus {
        .error(AppMessages.text(.sdkProductConfigurationMissing, product.displayName))
    }

    private func contextKey(productID: String, variant: String?, scope: NexKeyRuntimeScope) -> String {
        if let variant = variant?.trimmingCharacters(in: .whitespacesAndNewlines), !variant.isEmpty {
            return "\(productID):\(variant):\(scope)"
        }
        return "\(productID):\(scope)"
    }

    /// Creates (on first use) and configures the handle for this product.
    /// Must run on `sdkQueue`. Order mirrors `mc::License::start()` exactly:
    /// create -> set_callback -> set_product_data -> set_tenant_id ->
    /// set_variant -> set_metadata("product", ...) (D40 — before any
    /// `activate()`).
    private func context(for product: AppProduct, scope: NexKeyRuntimeScope = NEXKEYRUNTIME_SCOPE_USER) -> NexKeyHandleContext? {
        guard let entry = productDataResolver.entry(for: product) else {
            return nil
        }
        let key = contextKey(productID: product.productID, variant: entry.variant, scope: scope)
        if let existing = handles[key] {
            if existing.entry == entry {
                return existing
            }
            handles[key] = nil
        }
        guard let handle = nexkeyruntime_license_create() else {
            return nil
        }
        let context = NexKeyHandleContext(handle: handle, entry: entry)

        // Capture-less closure: the only way a Swift closure converts to the
        // C function pointer `NexKeyRuntimeLicenseCallback` expects. Runs on
        // the poller thread — records and returns, never calls back into the
        // handle, per the ABI's own contract.
        nexkeyruntime_license_set_callback(handle, { _, userData in
            guard let userData else { return }
            let target = Unmanaged<CallbackTarget>.fromOpaque(userData).takeUnretainedValue()
            target.syncSignal.bump()
            DispatchQueue.main.async {
                NotificationCenter.default.post(
                    name: .nexKeyLicenseDidSync,
                    object: nil,
                    userInfo: [
                        "tenantId": target.tenantId,
                        "variant": target.variant
                    ]
                )
            }
        }, Unmanaged.passUnretained(context.callbackTarget).toOpaque())

        guard nexkeyruntime_license_set_product_data(handle, entry.productData) == NEXKEYRUNTIME_OK else {
            return nil
        }
        guard nexkeyruntime_license_set_scope(handle, scope) == NEXKEYRUNTIME_OK else {
            return nil
        }
        _ = nexkeyruntime_license_set_tenant_id(handle, entry.tenantId)
        _ = nexkeyruntime_license_set_variant(handle, entry.variant)
        // "What the program calls itself" (activation_clients schema) — the
        // INTEGRATOR's name, not the product's. `nexkeyctl` identifies as
        // "nexkeyctl"; LexActivatorProvider identifies as "MCAppsTools" via
        // SetActivationMetadata("app", ...). This is that same self-ID for
        // MCNexus, never the per-product UUID.
        _ = nexkeyruntime_license_set_metadata(handle, "product", "mcnexus")

        // THE OTHER HALF OF THAT IDENTITY, and leaving it out froze the
        // version the backoffice shows. "appVersion" is the only other key
        // the SDK understands (LicenseHandle.cpp — everything else is
        // accepted and ignored), and LicenseClient omits the field from the
        // request body when it is empty. So an MCNexus that never set it
        // reported `appVersion: null` on every activate AND every poller
        // sync, and recordActivationClient's
        // `COALESCE(EXCLUDED.app_version, ...)` — right, since a client that
        // goes quiet must not erase what we knew — then preserved whatever
        // number was recorded once, forever. The row read "mcnexus · sdk
        // 0.5.0" with a stale build number behind it that no update could
        // move.
        //
        // The same string `X-App-Version` carries, deliberately: one build
        // is one version, and the appClient audit log and this row
        // disagreeing about which would be a puzzle with no upside.
        //
        // NOT SENT WHEN THE VERSION IS UNKNOWN. `appVersion` falls back to
        // the literal "unknown" when the bundled VERSION resource cannot be
        // read; that is a fine value for a header nobody stores, but here it
        // is non-null and would overwrite a good number through the COALESCE
        // above. Staying silent is what that COALESCE is for.
        let appVersion = AppBackendConfiguration.appVersion
        if appVersion != "unknown", !appVersion.isEmpty {
            _ = nexkeyruntime_license_set_metadata(handle, "appVersion", appVersion)
        }

        handles[key] = context
        return context
    }

    // MARK: - Activate

    func activate(key: String, product: AppProduct) async -> LicenseActivationStatus {
        guard productDataResolver.entry(for: product) != nil else {
            return unsupportedProductError(for: product)
        }
        return await withCheckedContinuation { continuation in
            sdkQueue.async { [self] in
                continuation.resume(returning: activateSync(key: key, product: product))
            }
        }
    }

    private func activateSync(key: String, product: AppProduct) -> LicenseActivationStatus {
        guard let context = localActivationContextSync(product: product)?.context ?? context(for: product) else {
            return unsupportedProductError(for: product)
        }

        guard nexkeyruntime_license_set_license_key(context.handle, key) == NEXKEYRUNTIME_OK else {
            return .error(AppMessages.text(.sdkSetLicenseKeyFailed, key))
        }

        let result = nexkeyruntime_license_activate(context.handle)
        switch result {
        case NEXKEYRUNTIME_OK, NEXKEYRUNTIME_E_PRODUCT_ACTIVATED:
            context.lastActivatedKey = key
            var snapshot = NexKeyRuntimeLicenseSnapshot()
            snapshot.struct_size = MemoryLayout<NexKeyRuntimeLicenseSnapshot>.size
            if nexkeyruntime_license_get_snapshot(context.handle, &snapshot) == NEXKEYRUNTIME_OK {
                if snapshot.max_activations > 0 {
                    context.lastActivationsUsed = snapshot.activations_used
                    context.lastMaxActivations = snapshot.max_activations
                }
            }
            return result == NEXKEYRUNTIME_OK ? .activated : .alreadyActivatedOnThisMachine
        case NEXKEYRUNTIME_E_ACTIVATION_LIMIT:
            return .noActivationsLeft
        case NEXKEYRUNTIME_E_LICENSE_KEY:
            return .invalidKey
        case NEXKEYRUNTIME_E_LICENSE_EXPIRED:
            return .expired
        case NEXKEYRUNTIME_E_LICENSE_SUSPENDED:
            return .suspended
        case NEXKEYRUNTIME_E_LICENSE_REVOKED:
            return .revoked
        default:
            return .error(AppMessages.text(.sdkActivationFailed, resultName(result)))
        }
    }

    // MARK: - Deactivate

    func deactivate(product: AppProduct) async -> LicenseDeactivationStatus {
        await deactivate(product: product, key: nil)
    }

    func deactivate(product: AppProduct, key: String?) async -> LicenseDeactivationStatus {
        guard productDataResolver.entry(for: product) != nil else {
            return .error(AppMessages.text(.sdkProductConfigurationMissing, product.displayName))
        }
        return await withCheckedContinuation { continuation in
            sdkQueue.async { [self] in
                continuation.resume(returning: deactivateSync(product: product, key: key))
            }
        }
    }

    private func deactivateSync(product: AppProduct, key: String? = nil) -> LicenseDeactivationStatus {
        guard let context = localActivationContextSync(product: product)?.context ?? context(for: product) else {
            return .error(AppMessages.text(.sdkProductConfigurationMissing, product.displayName))
        }

        if let key = key?.trimmingCharacters(in: .whitespacesAndNewlines), !key.isEmpty {
            _ = nexkeyruntime_license_set_license_key(context.handle, key)
        }

        let result = nexkeyruntime_license_deactivate(context.handle)
        switch result {
        case NEXKEYRUNTIME_OK:
            context.lastActivatedKey = nil
            context.lastActivationsUsed = 0
            context.lastMaxActivations = 0
            return .deactivated
        case NEXKEYRUNTIME_E_NO_RECEIPT, NEXKEYRUNTIME_E_ACTIVATION_NOT_FOUND:
            context.lastActivatedKey = nil
            context.lastActivationsUsed = 0
            context.lastMaxActivations = 0
            return .notActivated
        case NEXKEYRUNTIME_E_ACTIVATION_LIMIT:
            return .error(AppMessages.text(.sdkDeactivationLimitReached))
        default:
            return .error(AppMessages.text(.sdkDeactivationFailed, resultName(result)))
        }
    }

    // MARK: - Validate (Bloco A — local, no network)

    func validate(product: AppProduct) async -> LicenseValidationStatus {
        guard productDataResolver.entry(for: product) != nil else {
            return .notActivated
        }
        return await withCheckedContinuation { continuation in
            sdkQueue.async { [self] in
                continuation.resume(returning: validateSync(product: product))
            }
        }
    }

    private func validateSync(product: AppProduct) -> LicenseValidationStatus {
        if let localContext = localActivationContextSync(product: product),
           let snapshot = readCurrentSnapshotSync(for: localContext.context) {
            return validationStatus(for: snapshot.status)
        }

        guard let context = context(for: product),
              let snapshot = readCurrentSnapshotSync(for: context) else {
            return .notActivated
        }
        return validationStatus(for: snapshot.status)
    }

    // MARK: - Sync Activation (Bloco C — forces a network round trip)

    func syncActivation(product: AppProduct) async -> LicenseValidationStatus {
        await syncActivation(product: product, key: nil, force: false)
    }

    func syncActivation(product: AppProduct, key: String?) async -> LicenseValidationStatus {
        await syncActivation(product: product, key: key, force: false)
    }

    func syncActivation(product: AppProduct, key: String?, force: Bool) async -> LicenseValidationStatus {
        await syncActivation(product: product, key: key, force: force, timeout: 10.0)
    }

    func syncActivation(product: AppProduct, key: String?, force: Bool, timeout: TimeInterval) async -> LicenseValidationStatus {
        guard productDataResolver.entry(for: product) != nil else {
            return .notActivated
        }
        if !force {
            return await withCheckedContinuation { continuation in
                sdkQueue.async { [self] in
                    continuation.resume(returning: syncActivationSync(product: product, key: key, force: false))
                }
            }
        }

        let start = Date()
        let deadline = start.addingTimeInterval(max(0.5, timeout))

        struct InitialSyncState {
            let context: NexKeyHandleContext
            let beforeSignal: Int
            let requestResult: NexKeyRuntimeResult
            let previousValidUntil: Int64
            let previousLastSyncedAt: Int64
            let immediatelyDone: Bool
        }

        let initial: InitialSyncState? = await withCheckedContinuation { continuation in
            sdkQueue.async { [self] in
                guard let context = localActivationContextSync(product: product)?.context ?? context(for: product) else {
                    continuation.resume(returning: nil)
                    return
                }
                if let key = key?.trimmingCharacters(in: .whitespacesAndNewlines), !key.isEmpty {
                    _ = nexkeyruntime_license_set_license_key(context.handle, key)
                }
                var prevSnap = NexKeyRuntimeLicenseSnapshot()
                prevSnap.struct_size = MemoryLayout<NexKeyRuntimeLicenseSnapshot>.size
                _ = nexkeyruntime_license_get_snapshot(context.handle, &prevSnap)
                let before = context.syncSignal.snapshot()
                let reqResult = nexkeyruntime_license_request_sync(context.handle, 1)
                var immediatelyDone = false
                if reqResult == NEXKEYRUNTIME_OK {
                    var postSnap = NexKeyRuntimeLicenseSnapshot()
                    postSnap.struct_size = MemoryLayout<NexKeyRuntimeLicenseSnapshot>.size
                    if nexkeyruntime_license_get_snapshot(context.handle, &postSnap) == NEXKEYRUNTIME_OK {
                        let nowEpoch = Int64(Date().timeIntervalSince1970)
                        let renewed = postSnap.last_synced_at > prevSnap.last_synced_at
                            || postSnap.offline_valid_until > prevSnap.offline_valid_until
                            || (postSnap.sync_after > prevSnap.sync_after && nowEpoch < postSnap.sync_after)
                        let terminal = postSnap.status == NEXKEYRUNTIME_LICENSE_SUSPENDED
                            || postSnap.status == NEXKEYRUNTIME_LICENSE_REVOKED
                            || postSnap.status == NEXKEYRUNTIME_LICENSE_EXPIRED
                            || postSnap.status == NEXKEYRUNTIME_LICENSE_ACTIVATION_REMOVED
                        immediatelyDone = renewed || (terminal && postSnap.status != prevSnap.status)
                    }
                }
                continuation.resume(returning: InitialSyncState(
                    context: context,
                    beforeSignal: before,
                    requestResult: reqResult,
                    previousValidUntil: prevSnap.offline_valid_until,
                    previousLastSyncedAt: prevSnap.last_synced_at,
                    immediatelyDone: immediatelyDone
                ))
            }
        }

        guard let initial else { return .notActivated }
        var observedSignal = initial.beforeSignal
        var didRetryShort = false

        if initial.requestResult == NEXKEYRUNTIME_OK && !initial.immediatelyDone {
            while Date() < deadline && !Task.isCancelled {
                try? await Task.sleep(for: .milliseconds(50))
                if Task.isCancelled { break }

                let currentSignal = initial.context.syncSignal.snapshot()
                if currentSignal != observedSignal {
                    observedSignal = currentSignal
                    let check: (done: Bool, status: NexKeyRuntimeLicenseStatus?) = await withCheckedContinuation { continuation in
                        sdkQueue.async {
                            var snap = NexKeyRuntimeLicenseSnapshot()
                            snap.struct_size = MemoryLayout<NexKeyRuntimeLicenseSnapshot>.size
                            guard nexkeyruntime_license_get_snapshot(initial.context.handle, &snap) == NEXKEYRUNTIME_OK else {
                                continuation.resume(returning: (false, nil))
                                return
                            }
                            let nowEpoch = Int64(Date().timeIntervalSince1970)
                            let renewed = snap.last_synced_at > initial.previousLastSyncedAt
                                || snap.offline_valid_until > initial.previousValidUntil
                                || (snap.sync_after > 0 && nowEpoch < snap.sync_after)
                            let terminal = snap.status == NEXKEYRUNTIME_LICENSE_SUSPENDED
                                || snap.status == NEXKEYRUNTIME_LICENSE_REVOKED
                                || snap.status == NEXKEYRUNTIME_LICENSE_EXPIRED
                                || snap.status == NEXKEYRUNTIME_LICENSE_ACTIVATION_REMOVED
                            continuation.resume(returning: (renewed || terminal, snap.status))
                        }
                    }

                    if check.done {
                        break
                    }

                    if !didRetryShort,
                       Date().timeIntervalSince(start) < 2.0,
                       check.status != NEXKEYRUNTIME_LICENSE_SERVICE_UNAVAILABLE {
                        didRetryShort = true
                        try? await Task.sleep(for: .seconds(1))
                        if Task.isCancelled || Date() >= deadline { break }
                        observedSignal = initial.context.syncSignal.snapshot()
                        await withCheckedContinuation { (continuation: CheckedContinuation<Void, Never>) in
                            sdkQueue.async {
                                _ = nexkeyruntime_license_request_sync(initial.context.handle, 1)
                                continuation.resume()
                            }
                        }
                    }
                }
            }
        }

        return await withCheckedContinuation { continuation in
            sdkQueue.async { [self] in
                var snapshot = NexKeyRuntimeLicenseSnapshot()
                snapshot.struct_size = MemoryLayout<NexKeyRuntimeLicenseSnapshot>.size
                guard nexkeyruntime_license_get_snapshot(initial.context.handle, &snapshot) == NEXKEYRUNTIME_OK else {
                    continuation.resume(returning: syncFailureStatus(initial.requestResult))
                    return
                }
                if snapshot.max_activations > 0 {
                    initial.context.lastActivationsUsed = snapshot.activations_used
                    initial.context.lastMaxActivations = snapshot.max_activations
                }
                let status = validationStatus(for: snapshot.status)
                if case .notActivated = status {
                    continuation.resume(returning: syncFailureStatus(initial.requestResult))
                } else {
                    continuation.resume(returning: status)
                }
            }
        }
    }

    private func syncActivationSync(product: AppProduct, key: String? = nil, force: Bool = false) -> LicenseValidationStatus {
        guard let context = localActivationContextSync(product: product)?.context ?? context(for: product) else {
            return .notActivated
        }
        if let key = key?.trimmingCharacters(in: .whitespacesAndNewlines), !key.isEmpty {
            _ = nexkeyruntime_license_set_license_key(context.handle, key)
        }

        let before = context.syncSignal.snapshot()
        let requestResult = nexkeyruntime_license_request_sync(context.handle, force ? 1 : 0)
        if force && requestResult == NEXKEYRUNTIME_OK {
            let deadline = Date().addingTimeInterval(4.0)
            while context.syncSignal.snapshot() == before && Date() < deadline {
                Thread.sleep(forTimeInterval: 0.05)
            }
        }

        var snapshot = NexKeyRuntimeLicenseSnapshot()
        snapshot.struct_size = MemoryLayout<NexKeyRuntimeLicenseSnapshot>.size
        guard nexkeyruntime_license_get_snapshot(context.handle, &snapshot) == NEXKEYRUNTIME_OK else {
            return syncFailureStatus(requestResult)
        }
        if snapshot.max_activations > 0 {
            context.lastActivationsUsed = snapshot.activations_used
            context.lastMaxActivations = snapshot.max_activations
        }

        let status = validationStatus(for: snapshot.status)
        if case .notActivated = status {
            // No local state to report on. Whether that is a VERDICT or just
            // a broken call is decided by why the sync could not run — see
            // syncFailureStatus.
            return syncFailureStatus(requestResult)
        }
        return status
    }

    /// Separates "there is genuinely no activation on this machine" from "the
    /// call could not be made", when the snapshot itself has nothing to say.
    ///
    /// `INVALID_CONFIG` is the one that matters and the one that looks least
    /// like a verdict. `request_sync` returns it when no licence key is
    /// stored for the tenant — and the SDK deletes that key as part of
    /// deactivating. So after `nexkeyctl --deactivate` (or any deactivation
    /// performed on this machine) the app's own SDK reports exactly this: no
    /// key, no receipt, nothing here. That is a fact about the seat, not a
    /// failure, and treating it as a failure is what left the UI showing
    /// "Active" for a licence whose plugin had already stopped rendering.
    private func syncFailureStatus(_ result: NexKeyRuntimeResult) -> LicenseValidationStatus {
        switch result {
        case NEXKEYRUNTIME_INVALID_CONFIG, NEXKEYRUNTIME_E_NO_RECEIPT, NEXKEYRUNTIME_E_ACTIVATION_NOT_FOUND:
            return .deactivatedRemotely
        case NEXKEYRUNTIME_OK:
            // The sync ran and the handle still holds no activation. Nothing
            // was taken away that this machine ever had — a licence that was
            // never activated here reads the same way — so this stays the
            // "no information" answer it has always been.
            return .notActivated
        default:
            return .error(AppMessages.text(.sdkSyncFailed, resultName(result)))
        }
    }

    // MARK: - License Info

    func getLicenseInfo(key: String, product: AppProduct) async throws -> LicenseInfo? {
        guard productDataResolver.entry(for: product) != nil else {
            return nil
        }
        return await withCheckedContinuation { continuation in
            sdkQueue.async { [self] in
                guard let ctx = localActivationContextSync(product: product)?.context ?? context(for: product) else {
                    continuation.resume(returning: nil)
                    return
                }
                continuation.resume(returning: readLicenseInfo(expectedKey: key, context: ctx))
            }
        }
    }

    private func readLicenseInfo(expectedKey: String, context: NexKeyHandleContext) -> LicenseInfo? {
        if let cached = context.lastActivatedKey, cached != expectedKey {
            return nil
        }

        guard let snapshot = readCurrentSnapshotSync(for: context) else {
            return nil
        }

        switch snapshot.status {
        case NEXKEYRUNTIME_LICENSE_ACTIVE,
             NEXKEYRUNTIME_LICENSE_OFFLINE_GRACE,
             NEXKEYRUNTIME_LICENSE_OFFLINE_GRACE_EXPIRED,
             NEXKEYRUNTIME_LICENSE_SUSPENDED:
            break
        default:
            return nil
        }

        if context.lastActivatedKey == nil {
            let identifier = withUnsafeBytes(of: snapshot.activation_id) { raw -> String in
                String(decoding: raw.prefix(while: { $0 != 0 }), as: UTF8.self)
            }
            if !identifier.isEmpty {
                context.lastActivatedKey = expectedKey
            }
        }

        if snapshot.max_activations > 0 {
            context.lastActivationsUsed = snapshot.activations_used
            context.lastMaxActivations = snapshot.max_activations
        }

        let used = context.lastMaxActivations > 0 ? context.lastActivationsUsed : snapshot.activations_used
        let max = context.lastMaxActivations > 0 ? context.lastMaxActivations : snapshot.max_activations
        let usage: String? = max > 0 ? "\(used)/\(max)" : nil

        let editionLabel = cString(from: snapshot.edition)
        let syncAfter: Int64? = snapshot.sync_after > 0 ? snapshot.sync_after : nil
        let validUntil: Int64? = snapshot.offline_valid_until > 0 ? snapshot.offline_valid_until : nil
        let rawIssued: Int64? = snapshot.last_synced_at > 0
            ? snapshot.last_synced_at
            : (snapshot.activated_at > 0 ? snapshot.activated_at : nil)
        let issuedAt: Int64? = (rawIssued != nil && validUntil != nil && rawIssued! < validUntil!)
            ? rawIssued
            : nil
        return LicenseInfo(
            edition: LicenseEditionType(fromMetadata: editionLabel),
            activationsUsed: used,
            maxActivations: max,
            activationUsage: usage,
            offlineSyncAfter: syncAfter,
            offlineValidUntil: validUntil,
            offlineIssuedAt: issuedAt
        )
    }

    // MARK: - Activated Key

    func activatedKey(for product: AppProduct) async -> String? {
        guard productDataResolver.entry(for: product) != nil else { return nil }
        return await withCheckedContinuation { continuation in
            sdkQueue.async { [self] in
                guard let ctx = localActivationContextSync(product: product)?.context
                        ?? context(for: product) else {
                    continuation.resume(returning: nil)
                    return
                }
                continuation.resume(returning: activatedKeySync(context: ctx))
            }
        }
    }

    private func activatedKeySync(context: NexKeyHandleContext) -> String? {
        guard let cachedKey = context.lastActivatedKey else { return nil }

        guard let snapshot = readCurrentSnapshotSync(for: context) else {
            return nil
        }
        // ONLY the two statuses that mean "there is no local state here at
        // all" withhold the key. Everything else — suspended, revoked,
        // expired, the seat released elsewhere — IS local state about this
        // key, and saying "I don't know that key" about it is how the caller
        // ends up discarding the exact verdict it asked for.
        //
        // This used to return the key only for ACTIVE/OFFLINE_GRACE, which
        // made the answer circular: `LicenseWorkflowCoordinator` calls
        // `syncActivation()` first and this second, so any status the sync
        // just DOWNGRADED to made this return nil, `sdkOwnsThisKey` false,
        // and the fresh verdict was dropped on the floor. A licence
        // deactivated anywhere but this app then stayed "Active" forever.
        // `LexActivatorProvider` never had the bug: `GetLicenseKey` answers
        // regardless of health, which is what the protocol asks for.
        switch snapshot.status {
        case NEXKEYRUNTIME_LICENSE_NOT_ACTIVATED, NEXKEYRUNTIME_LICENSE_UNKNOWN:
            return nil
        default:
            return cachedKey
        }
    }

    // MARK: - Ownership across relaunches

    func localActivationIdentifier(for product: AppProduct) async -> String? {
        guard productDataResolver.entry(for: product) != nil else { return nil }
        return await withCheckedContinuation { continuation in
            sdkQueue.async { [self] in
                guard let local = localActivationContextSync(product: product),
                      !local.activationId.isEmpty else {
                    continuation.resume(returning: nil)
                    return
                }
                continuation.resume(returning: local.activationId)
            }
        }
    }

    func ensurePollerAndSyncIfDue(
        key: String,
        activationId: String?,
        for product: AppProduct
    ) async -> Bool {
        guard productDataResolver.entry(for: product) != nil else { return false }
        let trimmedKey = key.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmedKey.isEmpty else { return false }
        return await withCheckedContinuation { continuation in
            sdkQueue.async { [self] in
                guard let local = localActivationContextSync(product: product),
                      activationId == nil || local.activationId.isEmpty || activationId == local.activationId else {
                    continuation.resume(returning: false)
                    return
                }
                if let cached = local.context.lastActivatedKey, cached != trimmedKey {
                    continuation.resume(returning: false)
                    return
                }
                guard nexkeyruntime_license_set_license_key(local.context.handle, trimmedKey) == NEXKEYRUNTIME_OK,
                      let snapshot = readCurrentSnapshotSync(for: local.context) else {
                    continuation.resume(returning: false)
                    return
                }

                let nowEpoch = Int64(Date().timeIntervalSince1970)
                let syncDue = snapshot.sync_after > 0 && nowEpoch >= snapshot.sync_after
                let offlineExpired = snapshot.offline_valid_until > 0 && nowEpoch >= snapshot.offline_valid_until
                guard syncDue || offlineExpired else {
                    continuation.resume(returning: false)
                    return
                }

                continuation.resume(returning:
                    nexkeyruntime_license_request_sync(local.context.handle, 0) == NEXKEYRUNTIME_OK)
            }
        }
    }

    private struct LocalActivationContext {
        let context: NexKeyHandleContext
        let activationId: String
        var handle: OpaquePointer { context.handle }
    }

    /// Preserves in-memory transient poller verdicts (such as `SUSPENDED`,
    /// `EXPIRED`, `REVOKED`, `ACTIVATION_REMOVED`) that are not stored in the
    /// on-disk receipt, while calling `load_local` for all other states so
    /// external activations, offline expiry and poller startup are never stale.
    private func readCurrentSnapshotSync(for context: NexKeyHandleContext) -> NexKeyRuntimeLicenseSnapshot? {
        var snapshot = NexKeyRuntimeLicenseSnapshot()
        snapshot.struct_size = MemoryLayout<NexKeyRuntimeLicenseSnapshot>.size
        if nexkeyruntime_license_get_snapshot(context.handle, &snapshot) == NEXKEYRUNTIME_OK {
            switch snapshot.status {
            case NEXKEYRUNTIME_LICENSE_SUSPENDED,
                 NEXKEYRUNTIME_LICENSE_EXPIRED,
                 NEXKEYRUNTIME_LICENSE_REVOKED,
                 NEXKEYRUNTIME_LICENSE_ACTIVATION_REMOVED:
                return snapshot
            default:
                break
            }
        }
        _ = nexkeyruntime_license_load_local(context.handle)
        snapshot = NexKeyRuntimeLicenseSnapshot()
        snapshot.struct_size = MemoryLayout<NexKeyRuntimeLicenseSnapshot>.size
        guard nexkeyruntime_license_get_snapshot(context.handle, &snapshot) == NEXKEYRUNTIME_OK else {
            return nil
        }
        return snapshot
    }

    private func localActivationContextSync(product: AppProduct) -> LocalActivationContext? {
        for scope in [NEXKEYRUNTIME_SCOPE_USER, NEXKEYRUNTIME_SCOPE_SYSTEM] {
            guard let context = context(for: product, scope: scope),
                  let snapshot = readCurrentSnapshotSync(for: context) else {
                continue
            }
            switch snapshot.status {
            case NEXKEYRUNTIME_LICENSE_NOT_ACTIVATED, NEXKEYRUNTIME_LICENSE_UNKNOWN:
                continue
            default:
                break
            }
            let activationId = withUnsafeBytes(of: snapshot.activation_id) { raw -> String in
                String(decoding: raw.prefix(while: { $0 != 0 }), as: UTF8.self)
            }
            if activationId.isEmpty {
                let isPostRemovalVerdict = snapshot.status == NEXKEYRUNTIME_LICENSE_REVOKED
                    || snapshot.status == NEXKEYRUNTIME_LICENSE_ACTIVATION_REMOVED
                guard isPostRemovalVerdict && context.lastActivatedKey != nil else {
                    continue
                }
            }
            return LocalActivationContext(context: context, activationId: activationId)
        }
        return nil
    }

    func adoptLocalActivation(key: String, activationId: String?, for product: AppProduct) async -> Bool {
        guard productDataResolver.entry(for: product) != nil else { return false }
        return await withCheckedContinuation { continuation in
            sdkQueue.async { [self] in
                guard let local = localActivationContextSync(product: product) else {
                    continuation.resume(returning: false)
                    return
                }
                let ctx = local.context
                // Already answered in this process — `activate()` set it, and
                // the in-memory answer is the stronger one.
                if let cached = ctx.lastActivatedKey {
                    if cached == key {
                        _ = nexkeyruntime_license_set_license_key(ctx.handle, key)
                        _ = readCurrentSnapshotSync(for: ctx)
                        self.triggerKeystoreSeedSyncIfNeeded(for: ctx)
                        continuation.resume(returning: true)
                    } else {
                        continuation.resume(returning: false)
                    }
                    return
                }
                // Adopt local receipt if present on disk for this product/variant.
                // NexKey isolates handles by tenant and variant, so a valid local snapshot
                // represents this machine's genuine cryptographic receipt for this handle.
                let localActivationId = local.activationId
                if let activationId = activationId, !activationId.isEmpty, localActivationId != activationId {
                    continuation.resume(returning: false)
                    return
                }
                ctx.lastActivatedKey = key
                _ = nexkeyruntime_license_set_license_key(ctx.handle, key)
                // Reload once after setting the key so `startPollerLocked` can attach
                // when a persisted key already exists on disk, unless an in-memory
                // non-active verdict is already present.
                var snapshot = NexKeyRuntimeLicenseSnapshot()
                snapshot.struct_size = MemoryLayout<NexKeyRuntimeLicenseSnapshot>.size
                if nexkeyruntime_license_get_snapshot(ctx.handle, &snapshot) != NEXKEYRUNTIME_OK ||
                   snapshot.status == NEXKEYRUNTIME_LICENSE_ACTIVE ||
                   snapshot.status == NEXKEYRUNTIME_LICENSE_OFFLINE_GRACE ||
                   snapshot.status == NEXKEYRUNTIME_LICENSE_OFFLINE_GRACE_EXPIRED ||
                   snapshot.status == NEXKEYRUNTIME_LICENSE_UNKNOWN {
                    _ = nexkeyruntime_license_load_local(ctx.handle)
                }
                ctx.markNeedsKeystoreSeed()
                self.triggerKeystoreSeedSyncIfNeeded(for: ctx)
                continuation.resume(returning: true)
            }
        }
    }

    private func triggerKeystoreSeedSyncIfNeeded(for ctx: NexKeyHandleContext) {
        guard ctx.beginKeystoreSeedSync() else { return }
        let tenantId = ctx.entry.tenantId
        let variant = ctx.entry.variant
        DispatchQueue.global(qos: .utility).async {
            let result = nexkeyruntime_license_request_sync(ctx.handle, 0)
            ctx.finishKeystoreSeedSync(succeeded: result == NEXKEYRUNTIME_OK)
            if result == NEXKEYRUNTIME_OK {
                DispatchQueue.main.async {
                    NotificationCenter.default.post(
                        name: .nexKeyLicenseDidSync,
                        object: nil,
                        userInfo: [
                            "tenantId": tenantId,
                            "variant": variant
                        ]
                    )
                }
            }
        }
    }

    // MARK: - Machine Fingerprint

    func machineFingerprint() -> String {
        // Never sends the raw `IOPlatformUUID` off-device: returns the
        // hashed-v1 SHA-256 fingerprint, while local SDK receipts still
        // compute their per-tenant machine binding inside libnexkeyruntime.
        MachineFingerprint.hashedFingerprint()
    }

    // MARK: - Status mapping

    private func validationStatus(for status: NexKeyRuntimeLicenseStatus) -> LicenseValidationStatus {
        switch status {
        case NEXKEYRUNTIME_LICENSE_ACTIVE:
            return .genuine
        case NEXKEYRUNTIME_LICENSE_OFFLINE_GRACE:
            return .genuineGracePeriod
        case NEXKEYRUNTIME_LICENSE_OFFLINE_GRACE_EXPIRED:
            return .offlineGraceExpired
        case NEXKEYRUNTIME_LICENSE_EXPIRED:
            return .expired
        case NEXKEYRUNTIME_LICENSE_SUSPENDED:
            return .suspended
        case NEXKEYRUNTIME_LICENSE_REVOKED:
            return .revoked
        // NOT `.revoked`, which it used to share a branch with. The licence is
        // fine; only this machine's seat was released, and the user can take
        // it back by activating again. Reporting revocation would set
        // `isRevoked` and steer the UI to the terminal panel, which offers no
        // way back from something that is not terminal.
        case NEXKEYRUNTIME_LICENSE_ACTIVATION_REMOVED:
            return .deactivatedRemotely
        case NEXKEYRUNTIME_LICENSE_NOT_ACTIVATED, NEXKEYRUNTIME_LICENSE_UNKNOWN:
            return .notActivated
        default:
            return .error(statusName(status))
        }
    }

    private func statusName(_ status: NexKeyRuntimeLicenseStatus) -> String {
        switch status {
        case NEXKEYRUNTIME_LICENSE_UNKNOWN: return "UNKNOWN"
        case NEXKEYRUNTIME_LICENSE_NOT_ACTIVATED: return "NOT_ACTIVATED"
        case NEXKEYRUNTIME_LICENSE_ACTIVATING: return "ACTIVATING"
        case NEXKEYRUNTIME_LICENSE_ACTIVE: return "ACTIVE"
        case NEXKEYRUNTIME_LICENSE_OFFLINE_GRACE: return "OFFLINE_GRACE"
        case NEXKEYRUNTIME_LICENSE_OFFLINE_GRACE_EXPIRED: return "OFFLINE_GRACE_EXPIRED"
        case NEXKEYRUNTIME_LICENSE_EXPIRED: return "EXPIRED"
        case NEXKEYRUNTIME_LICENSE_SUSPENDED: return "SUSPENDED"
        case NEXKEYRUNTIME_LICENSE_REVOKED: return "REVOKED"
        case NEXKEYRUNTIME_LICENSE_ACTIVATION_REMOVED: return "ACTIVATION_REMOVED"
        case NEXKEYRUNTIME_LICENSE_DEVICE_MISMATCH: return "DEVICE_MISMATCH"
        case NEXKEYRUNTIME_LICENSE_CERTIFICATE_INVALID: return "CERTIFICATE_INVALID"
        case NEXKEYRUNTIME_LICENSE_CLOCK_ROLLBACK: return "CLOCK_ROLLBACK"
        case NEXKEYRUNTIME_LICENSE_SERVICE_UNAVAILABLE: return "SERVICE_UNAVAILABLE"
        case NEXKEYRUNTIME_LICENSE_INTERNAL_ERROR: return "INTERNAL_ERROR"
        default: return "UNKNOWN(\(status.rawValue))"
        }
    }

    private func resultName(_ result: NexKeyRuntimeResult) -> String {
        "NexKeyRuntimeResult(\(result.rawValue))"
    }

    /// Reads a fixed-size C `char[]` field (imported by Swift as a tuple) as
    /// a `String`, stopping at the first NUL — the same layout `snapshot.edition`
    /// and `snapshot.activation_id` use.
    private func cString<T>(from value: T) -> String {
        withUnsafeBytes(of: value) { raw in
            guard let base = raw.baseAddress else { return "" }
            return String(cString: base.assumingMemoryBound(to: CChar.self))
        }
    }
}
