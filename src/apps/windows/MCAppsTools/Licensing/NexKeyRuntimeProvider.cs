using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace MCAppsTools
{
    /// <summary>
    /// <see cref="ILicenseRuntimeProvider"/> over the NexKeyRuntime C ABI —
    /// the SDK-routed sibling of <see cref="CryptlexRuntimeProvider"/>.
    /// Port of macOS's <c>NexKeyRuntimeProvider.swift</c>; see that file's
    /// comments for the reasoning behind each piece of the status mapping,
    /// most of which came from real bugs (see PLANO_CONSOLIDADO.md, Fase 5).
    ///
    /// Unlike Cryptlex's global mutable state, NexKeyRuntime hands out an
    /// explicit handle per product configuration, created once and reused —
    /// mirroring <c>mc::License</c> in the ColorEqualizer plugin's
    /// <c>MCLicense.h</c>.
    /// </summary>
    public sealed class NexKeyRuntimeProvider : ILicenseRuntimeProvider, IDisposable
    {
        public static event Action<string, string?>? OnLicenseSynced;

        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly INexKeyProductDataResolver _productDataResolver;
        private readonly Dictionary<string, NexKeyHandleContext> _handles = new(StringComparer.Ordinal);
        private bool _disposed;

        public NexKeyRuntimeProvider(INexKeyProductDataResolver? productDataResolver = null)
        {
            _productDataResolver = productDataResolver
                ?? new NexKeyProductDataResolver(new NexKeyRuntimeConfigurationStore(MachineFingerprintService.Generate()));
        }

        private sealed class NexKeyHandleContext
        {
            public required IntPtr Handle { get; init; }
            public required NexKeyProductDataEntry Entry { get; init; }

            // Kept alive here for the handle's whole lifetime — the ABI
            // invokes this on its own poller thread at any time, so letting
            // the GC collect it while nexkeyruntime.dll still holds the
            // pointer would crash the process on the next callback.
            public required NexKeyRuntimeLicenseCallback Callback { get; init; }

            // The key most recently handed to Activate() on this handle,
            // cleared on Deactivate(). The ABI never hands a raw key back
            // (unlike Cryptlex's GetLicenseKey), so this in-memory cache is
            // the only way ActivatedKeyAsync can answer. Does not survive a
            // relaunch — a genuinely active license reads as "unknown key"
            // for one refresh cycle after restart.
            public string? LastActivatedKey;

            public int LastActivationsUsed;
            public int LastMaxActivations;

            // Bumped by the callback (runs on the SDK's poller thread, never
            // on _gate) so SyncActivationAsync can tell a fresh sync result
            // apart from a stale one without racing the callback itself.
            private int _syncSignal;
            public void BumpSyncSignal() => Interlocked.Increment(ref _syncSignal);
            public int SnapshotSyncSignal() => Volatile.Read(ref _syncSignal);

            // Reference-counted ownership of the native handle so background
            // fire-and-forget request_sync() calls cannot hit use-after-free
            // if Dispose() or ProductData rotation releases the context.
            private int _refCount = 1;
            public bool TryRetain()
            {
                while (true)
                {
                    var current = Volatile.Read(ref _refCount);
                    if (current <= 0)
                    {
                        return false;
                    }
                    if (Interlocked.CompareExchange(ref _refCount, current + 1, current) == current)
                    {
                        return true;
                    }
                }
            }

            public void Release()
            {
                if (Interlocked.Decrement(ref _refCount) == 0)
                {
                    NexKeyRuntimeNative.nexkeyruntime_license_destroy(Handle);
                    GC.KeepAlive(this);
                }
            }

            private const int SeedIdle = 0;
            private const int SeedNeeded = 1;
            private const int SeedInFlight = 2;
            private int _seedState = SeedIdle;

            public void MarkNeedsKeystoreSeed() =>
                Interlocked.CompareExchange(ref _seedState, SeedNeeded, SeedIdle);

            public bool TryBeginKeystoreSeedSync() =>
                Interlocked.CompareExchange(ref _seedState, SeedInFlight, SeedNeeded) == SeedNeeded;

            public void FinishKeystoreSeedSync(bool succeeded) =>
                Interlocked.Exchange(ref _seedState, succeeded ? SeedIdle : SeedNeeded);
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _gate.Wait();
            try
            {
                foreach (var context in _handles.Values)
                {
                    context.Release();
                }
                _handles.Clear();
            }
            finally
            {
                _gate.Release();
            }
        }

        // MARK: - Handle lifecycle

        /// <summary>
        /// Creates (on first use) and configures the handle for this
        /// product. Must run inside <see cref="RunOnQueueAsync{T}"/>. Order
        /// mirrors <c>mc::License::start()</c> exactly: create -&gt;
        /// set_callback -&gt; set_product_data -&gt; set_tenant_id -&gt;
        /// set_variant -&gt; set_metadata("product", ...) (D40) -&gt;
        /// set_metadata("appVersion", ...) — all before any call that can
        /// consume a seat.
        /// </summary>
        private NexKeyHandleContext? Context(
            string productId,
            string? variant = null,
            string? productName = null,
            NexKeyRuntimeScope scope = NexKeyRuntimeScope.User)
        {
            var entry = _productDataResolver.Entry(productId, variant, productName);
            if (entry is null)
            {
                return null;
            }

            var handleKey = $"{productId}_{entry.Variant}_{scope}";
            if (_handles.TryGetValue(handleKey, out var existing))
            {
                if (existing.Entry == entry)
                {
                    return existing;
                }

                // The tenant's signing key rotated under a live handle.
                // Rebuilt, not reconfigured: set_product_data is only
                // honoured before the handle's first activate(). Nothing on
                // disk is touched — the receipt and the seat outlive the
                // handle, and load_local picks them back up.
                existing.Release();
                _handles.Remove(handleKey);
            }

            var handle = NexKeyRuntimeNative.nexkeyruntime_license_create();
            if (handle == IntPtr.Zero)
            {
                return null;
            }

            // Closure captures the still-being-built context via a local,
            // resolved once the object initializer below completes. Storing
            // the delegate on the context itself is what keeps it alive.
            NexKeyHandleContext? contextRef = null;
            NexKeyRuntimeLicenseCallback callback = (status, userData) =>
            {
                if (contextRef != null)
                {
                    contextRef.BumpSyncSignal();
                    var tenantId = contextRef.Entry.TenantId;
                    var variant = contextRef.Entry.Variant;
                    _ = Task.Run(() => OnLicenseSynced?.Invoke(tenantId, variant));
                }
            };

            var context = new NexKeyHandleContext
            {
                Handle = handle,
                Entry = entry,
                Callback = callback
            };
            contextRef = context;

            NexKeyRuntimeNative.nexkeyruntime_license_set_callback(handle, callback, IntPtr.Zero);

            if (NexKeyRuntimeNative.nexkeyruntime_license_set_product_data(handle, entry.ProductData) != NexKeyRuntimeResult.Ok)
            {
                NexKeyRuntimeNative.nexkeyruntime_license_destroy(handle);
                return null;
            }

            if (NexKeyRuntimeNative.nexkeyruntime_license_set_scope(handle, scope) != NexKeyRuntimeResult.Ok)
            {
                NexKeyRuntimeNative.nexkeyruntime_license_destroy(handle);
                return null;
            }
            NexKeyRuntimeNative.nexkeyruntime_license_set_tenant_id(handle, entry.TenantId);
            NexKeyRuntimeNative.nexkeyruntime_license_set_variant(handle, entry.Variant);

            // "What the program calls itself" (activation_clients schema) —
            // the INTEGRATOR's name, never the per-product UUID.
            NexKeyRuntimeNative.nexkeyruntime_license_set_metadata(handle, "product", "mcnexus");

            var appVersion = AppBackendConfiguration.AppVersion;
            if (!string.IsNullOrEmpty(appVersion) && appVersion != "unknown")
            {
                NexKeyRuntimeNative.nexkeyruntime_license_set_metadata(handle, "appVersion", appVersion);
            }

            _handles[handleKey] = context;
            return context;
        }

        private async Task<T> RunOnQueueAsync<T>(Func<T> action)
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                return await Task.Run(action).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        // MARK: - Activate

        public Task<bool> ActivateAsync(string productId, string licenseKey, string? productData, string machineFingerprint)
        {
            return ActivateAsync(productId, licenseKey, productData, machineFingerprint, null, null);
        }

        public Task<bool> ActivateAsync(string productId, string licenseKey, string? productData, string machineFingerprint, string? variant = null, string? productName = null)
        {
            return RunOnQueueAsync(() =>
            {
                var context = FindLocalActivationContext(productId, variant, productName)?.Context
                    ?? Context(productId, variant, productName)
                    ?? throw new InvalidOperationException($"NexKeyRuntime has no configuration for product '{productId}'.");

                if (NexKeyRuntimeNative.nexkeyruntime_license_set_license_key(context.Handle, licenseKey) != NexKeyRuntimeResult.Ok)
                {
                    throw new InvalidOperationException("NexKeyRuntime rejected the license key.");
                }

                var result = NexKeyRuntimeNative.nexkeyruntime_license_activate(context.Handle);
                switch (result)
                {
                    case NexKeyRuntimeResult.Ok:
                    case NexKeyRuntimeResult.ProductActivated:
                        context.LastActivatedKey = licenseKey;
                        var actSnap = NexKeyRuntimeLicenseSnapshot.Create();
                        if (NexKeyRuntimeNative.nexkeyruntime_license_get_snapshot(context.Handle, ref actSnap) == NexKeyRuntimeResult.Ok && actSnap.max_activations > 0)
                        {
                            context.LastActivationsUsed = actSnap.activations_used;
                            context.LastMaxActivations = actSnap.max_activations;
                        }
                        return true;
                    case NexKeyRuntimeResult.ActivationLimit:
                        throw new InvalidOperationException(
                            "No activations are available for this license. Deactivate another machine or contact support.");
                    case NexKeyRuntimeResult.LicenseKey:
                        throw new InvalidOperationException("This license key is not valid.");
                    case NexKeyRuntimeResult.LicenseExpired:
                        throw new InvalidOperationException("This license has expired.");
                    case NexKeyRuntimeResult.LicenseSuspended:
                        throw new InvalidOperationException("This license is suspended.");
                    case NexKeyRuntimeResult.LicenseRevoked:
                        throw new InvalidOperationException("This license has been revoked.");
                    default:
                        throw new InvalidOperationException($"NexKeyRuntime activation failed: {result}.");
                }
            });
        }

        // MARK: - Deactivate

        public Task DeactivateAsync(string productId, string? productData)
        {
            return DeactivateAsync(productId, productData, null, null, null);
        }

        public Task DeactivateAsync(string productId, string? productData, string? variant = null, string? licenseKey = null, string? productName = null)
        {
            return RunOnQueueAsync(() =>
            {
                var context = FindLocalActivationContext(productId, variant, productName)?.Context
                    ?? Context(productId, variant, productName);
                if (context is null)
                {
                    throw new InvalidOperationException($"License setup is unavailable for {productName ?? productId}. Please contact support.");
                }

                if (!string.IsNullOrWhiteSpace(licenseKey))
                {
                    NexKeyRuntimeNative.nexkeyruntime_license_set_license_key(context.Handle, licenseKey.Trim());
                }

                var result = NexKeyRuntimeNative.nexkeyruntime_license_deactivate(context.Handle);
                switch (result)
                {
                    case NexKeyRuntimeResult.Ok:
                    case NexKeyRuntimeResult.NoReceipt:
                    case NexKeyRuntimeResult.ActivationNotFound:
                        context.LastActivatedKey = null;
                        context.LastActivationsUsed = 0;
                        context.LastMaxActivations = 0;
                        return true;
                    case NexKeyRuntimeResult.ActivationLimit:
                        throw new InvalidOperationException("Deactivation limit reached for this license. Please try again later or contact support.");
                    default:
                        throw new InvalidOperationException("Could not deactivate this license. Please try again.");
                }
            });
        }

        // MARK: - Validate (local, no network)

        public Task<SdkLicenseStatus> ValidateAsync(string productId, string? productData)
        {
            return ValidateAsync(productId, productData, null, null);
        }

        public Task<SdkLicenseStatus> ValidateAsync(string productId, string? productData, string? variant, string? productName = null)
        {
            return RunOnQueueAsync(() =>
            {
                foreach (var scope in new[] { NexKeyRuntimeScope.User, NexKeyRuntimeScope.System })
                {
                    var context = Context(productId, variant, productName, scope);
                    if (context is null)
                    {
                        continue;
                    }

                    if (!TryReadCurrentSnapshot(context, out var snapshot))
                    {
                        continue;
                    }

                    var status = MapStatus(snapshot.status);
                    if (status != SdkLicenseStatus.NotActivated)
                    {
                        return status;
                    }
                }

                return SdkLicenseStatus.NotActivated;
            });
        }

        // MARK: - Sync (forces a network round trip)

        public Task<SdkLicenseStatus> SyncActivationAsync(string productId, string? productData)
        {
            return SyncActivationAsync(productId, productData, null, null, null, false);
        }

        public Task<SdkLicenseStatus> SyncActivationAsync(string productId, string? productData, string? variant, string? licenseKey = null, string? productName = null)
        {
            return SyncActivationAsync(productId, productData, variant, licenseKey, productName, false);
        }

        public Task<SdkLicenseStatus> SyncActivationAsync(string productId, string? productData, string? variant, string? licenseKey, string? productName, bool force)
        {
            return SyncActivationAsync(productId, productData, variant, licenseKey, productName, force, TimeSpan.FromSeconds(10), CancellationToken.None);
        }

        public async Task<SdkLicenseStatus> SyncActivationAsync(
            string productId,
            string? productData,
            string? variant,
            string? licenseKey,
            string? productName,
            bool force,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            if (!force)
            {
                return await RunOnQueueAsync(() =>
                {
                    var context = FindLocalActivationContext(productId, variant, productName)?.Context
                        ?? Context(productId, variant, productName);
                    if (context is null)
                    {
                        return SdkLicenseStatus.NotActivated;
                    }

                    if (!string.IsNullOrWhiteSpace(licenseKey))
                    {
                        NexKeyRuntimeNative.nexkeyruntime_license_set_license_key(context.Handle, licenseKey.Trim());
                    }

                    var requestResult = NexKeyRuntimeNative.nexkeyruntime_license_request_sync(context.Handle, 0);
                    var snapshot = NexKeyRuntimeLicenseSnapshot.Create();
                    if (NexKeyRuntimeNative.nexkeyruntime_license_get_snapshot(context.Handle, ref snapshot) != NexKeyRuntimeResult.Ok)
                    {
                        return SyncFailureStatus(requestResult);
                    }

                    if (snapshot.max_activations > 0)
                    {
                        context.LastActivationsUsed = snapshot.activations_used;
                        context.LastMaxActivations = snapshot.max_activations;
                    }

                    var status = MapStatus(snapshot.status);
                    return status == SdkLicenseStatus.NotActivated ? SyncFailureStatus(requestResult) : status;
                }).ConfigureAwait(false);
            }

            var start = DateTimeOffset.UtcNow;
            var effectiveTimeout = timeout > TimeSpan.FromMilliseconds(500) ? timeout : TimeSpan.FromMilliseconds(500);
            var deadline = start + effectiveTimeout;

            var initial = await RunOnQueueAsync(() =>
            {
                var context = FindLocalActivationContext(productId, variant, productName)?.Context
                    ?? Context(productId, variant, productName);
                if (context is null)
                {
                    return (Context: (NexKeyHandleContext?)null, BeforeSignal: 0, RequestResult: NexKeyRuntimeResult.InvalidConfig, PrevValidUntil: 0L, PrevLastSyncedAt: 0L, ImmediatelyDone: false);
                }

                if (!string.IsNullOrWhiteSpace(licenseKey))
                {
                    NexKeyRuntimeNative.nexkeyruntime_license_set_license_key(context.Handle, licenseKey.Trim());
                }

                var prevSnap = NexKeyRuntimeLicenseSnapshot.Create();
                NexKeyRuntimeNative.nexkeyruntime_license_get_snapshot(context.Handle, ref prevSnap);
                var before = context.SnapshotSyncSignal();
                var reqResult = NexKeyRuntimeNative.nexkeyruntime_license_request_sync(context.Handle, 1);
                var immediatelyDone = false;
                if (reqResult == NexKeyRuntimeResult.Ok)
                {
                    var postSnap = NexKeyRuntimeLicenseSnapshot.Create();
                    if (NexKeyRuntimeNative.nexkeyruntime_license_get_snapshot(context.Handle, ref postSnap) == NexKeyRuntimeResult.Ok)
                    {
                        var nowEpoch = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                        var renewed = postSnap.last_synced_at > prevSnap.last_synced_at
                            || postSnap.offline_valid_until > prevSnap.offline_valid_until
                            || (postSnap.sync_after > prevSnap.sync_after && nowEpoch < postSnap.sync_after);
                        var terminal = postSnap.status is NexKeyRuntimeLicenseStatus.Suspended
                            or NexKeyRuntimeLicenseStatus.Revoked
                            or NexKeyRuntimeLicenseStatus.Expired
                            or NexKeyRuntimeLicenseStatus.ActivationRemoved;
                        immediatelyDone = renewed || (terminal && postSnap.status != prevSnap.status);
                    }
                }
                return (Context: (NexKeyHandleContext?)context, BeforeSignal: before, RequestResult: reqResult, PrevValidUntil: prevSnap.offline_valid_until, PrevLastSyncedAt: prevSnap.last_synced_at, ImmediatelyDone: immediatelyDone);
            }).ConfigureAwait(false);

            if (initial.Context is null)
            {
                return SdkLicenseStatus.NotActivated;
            }

            var observedSignal = initial.BeforeSignal;
            var didRetryShort = false;

            if (initial.RequestResult == NexKeyRuntimeResult.Ok && !initial.ImmediatelyDone)
            {
                while (DateTimeOffset.UtcNow < deadline && !cancellationToken.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(50, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    var currentSignal = initial.Context.SnapshotSyncSignal();
                    if (currentSignal != observedSignal)
                    {
                        observedSignal = currentSignal;
                        var check = await RunOnQueueAsync(() =>
                        {
                            var snap = NexKeyRuntimeLicenseSnapshot.Create();
                            if (NexKeyRuntimeNative.nexkeyruntime_license_get_snapshot(initial.Context.Handle, ref snap) != NexKeyRuntimeResult.Ok)
                            {
                                return (Done: false, Status: NexKeyRuntimeLicenseStatus.Unknown);
                            }

                            var nowEpoch = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                            var renewed = snap.last_synced_at > initial.PrevLastSyncedAt
                                || snap.offline_valid_until > initial.PrevValidUntil
                                || (snap.sync_after > 0 && nowEpoch < snap.sync_after);
                            var terminal = snap.status is NexKeyRuntimeLicenseStatus.Suspended
                                or NexKeyRuntimeLicenseStatus.Revoked
                                or NexKeyRuntimeLicenseStatus.Expired
                                or NexKeyRuntimeLicenseStatus.ActivationRemoved;
                            return (Done: renewed || terminal, Status: snap.status);
                        }).ConfigureAwait(false);

                        if (check.Done)
                        {
                            break;
                        }

                        if (!didRetryShort &&
                            (DateTimeOffset.UtcNow - start) < TimeSpan.FromSeconds(2) &&
                            check.Status != NexKeyRuntimeLicenseStatus.ServiceUnavailable)
                        {
                            didRetryShort = true;
                            try
                            {
                                await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException)
                            {
                                break;
                            }

                            if (DateTimeOffset.UtcNow >= deadline || cancellationToken.IsCancellationRequested)
                            {
                                break;
                            }

                            observedSignal = initial.Context.SnapshotSyncSignal();
                            await RunOnQueueAsync(() =>
                            {
                                NexKeyRuntimeNative.nexkeyruntime_license_request_sync(initial.Context.Handle, 1);
                                return true;
                            }).ConfigureAwait(false);
                        }
                    }
                }
            }

            return await RunOnQueueAsync(() =>
            {
                var snapshot = NexKeyRuntimeLicenseSnapshot.Create();
                if (NexKeyRuntimeNative.nexkeyruntime_license_get_snapshot(initial.Context.Handle, ref snapshot) != NexKeyRuntimeResult.Ok)
                {
                    return SyncFailureStatus(initial.RequestResult);
                }

                if (snapshot.max_activations > 0)
                {
                    initial.Context.LastActivationsUsed = snapshot.activations_used;
                    initial.Context.LastMaxActivations = snapshot.max_activations;
                }

                var status = MapStatus(snapshot.status);
                return status == SdkLicenseStatus.NotActivated ? SyncFailureStatus(initial.RequestResult) : status;
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// Separates "genuinely no activation on this machine" from "the
        /// call could not be made". <see cref="NexKeyRuntimeResult.InvalidConfig"/>
        /// is the one that matters most and looks least like a verdict:
        /// request_sync returns it when no license key is stored for the
        /// tenant, which is exactly the state right after a deactivation —
        /// that is a fact about the seat, not a failure.
        /// </summary>
        private static SdkLicenseStatus SyncFailureStatus(NexKeyRuntimeResult result)
        {
            return result switch
            {
                NexKeyRuntimeResult.InvalidConfig or NexKeyRuntimeResult.NoReceipt or NexKeyRuntimeResult.ActivationNotFound
                    => SdkLicenseStatus.DeactivatedRemotely,
                NexKeyRuntimeResult.Ok => SdkLicenseStatus.NotActivated,
                _ => SdkLicenseStatus.Unknown
            };
        }

        // MARK: - Activated key / ownership across relaunches

        public Task<string?> ActivatedKeyAsync(string productId)
        {
            return ActivatedKeyAsync(productId, null, null);
        }

        public Task<string?> ActivatedKeyAsync(string productId, string? variant, string? productName = null)
        {
            return RunOnQueueAsync(() =>
            {
                var context = FindLocalActivationContext(productId, variant, productName)?.Context
                    ?? Context(productId, variant, productName);
                if (context is null || context.LastActivatedKey is null)
                {
                    return (string?)null;
                }

                if (!TryReadCurrentSnapshot(context, out var snapshot))
                {
                    return (string?)null;
                }

                // Only the two statuses meaning "no local state at all"
                // withhold the key. Everything else — suspended, revoked,
                // expired, seat released elsewhere — IS local state about
                // this key.
                return snapshot.status is NexKeyRuntimeLicenseStatus.NotActivated or NexKeyRuntimeLicenseStatus.Unknown
                    ? null
                    : context.LastActivatedKey;
            });
        }

        public Task<string?> LocalActivationIdentifierAsync(string productId)
        {
            return LocalActivationIdentifierAsync(productId, null, null);
        }

        public Task<string?> LocalActivationIdentifierAsync(string productId, string? variant, string? productName = null)
        {
            return RunOnQueueAsync(() =>
            {
                var localId = FindLocalActivationContext(productId, variant, productName)?.LocalActivationId;
                return string.IsNullOrEmpty(localId) ? null : localId;
            });
        }

        public Task<bool> EnsurePollerAndSyncIfDueAsync(
            string productId,
            string licenseKey,
            string? activationId,
            string? variant = null,
            string? productName = null)
        {
            return RunOnQueueAsync(() =>
            {
                var local = FindLocalActivationContext(productId, variant, productName);
                if (local is null ||
                    (!string.IsNullOrEmpty(activationId) &&
                     !string.IsNullOrEmpty(local.LocalActivationId) &&
                     !string.Equals(local.LocalActivationId, activationId, StringComparison.Ordinal)))
                {
                    return false;
                }

                var context = local.Context;
                if (context.LastActivatedKey is { } cached &&
                    !string.Equals(cached, licenseKey, StringComparison.Ordinal))
                {
                    return false;
                }
                if (NexKeyRuntimeNative.nexkeyruntime_license_set_license_key(
                        context.Handle, licenseKey.Trim()) != NexKeyRuntimeResult.Ok)
                {
                    return false;
                }

                // Ensure load_local has attached the native poller when needed
                // without wiping in-memory poller verdicts (such as Suspended).
                if (!TryReadCurrentSnapshot(context, out var snapshot))
                {
                    return false;
                }

                var nowEpoch = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var syncDue = snapshot.sync_after > 0 && nowEpoch >= snapshot.sync_after;
                var offlineExpired = snapshot.offline_valid_until > 0 && nowEpoch >= snapshot.offline_valid_until;
                if (!syncDue && !offlineExpired)
                {
                    return false;
                }

                return NexKeyRuntimeNative.nexkeyruntime_license_request_sync(
                    context.Handle, 0) == NexKeyRuntimeResult.Ok;
            });
        }

        public Task<bool> AdoptLocalActivationAsync(string productId, string licenseKey, string? activationId)
        {
            return AdoptLocalActivationAsync(productId, licenseKey, activationId, null, null);
        }

        public Task<bool> AdoptLocalActivationAsync(string productId, string licenseKey, string? activationId, string? variant, string? productName = null)
        {
            return RunOnQueueAsync(() =>
            {
                var local = FindLocalActivationContext(productId, variant, productName);
                if (local is null)
                {
                    return false;
                }
                var context = local.Context;

                if (context.LastActivatedKey is { } cached)
                {
                    if (cached == licenseKey)
                    {
                        if (!string.IsNullOrWhiteSpace(licenseKey))
                        {
                            NexKeyRuntimeNative.nexkeyruntime_license_set_license_key(context.Handle, licenseKey.Trim());
                            TryReadCurrentSnapshot(context, out _);
                            TriggerKeystoreSeedSyncIfNeeded(context);
                        }
                        return true;
                    }
                    return false;
                }

                if (!string.IsNullOrEmpty(activationId) &&
                    !string.Equals(local.LocalActivationId, activationId, StringComparison.Ordinal))
                {
                    return false;
                }

                context.LastActivatedKey = licenseKey;
                if (!string.IsNullOrWhiteSpace(licenseKey))
                {
                    NexKeyRuntimeNative.nexkeyruntime_license_set_license_key(context.Handle, licenseKey.Trim());
                    var snapshot = NexKeyRuntimeLicenseSnapshot.Create();
                    if (NexKeyRuntimeNative.nexkeyruntime_license_get_snapshot(context.Handle, ref snapshot) != NexKeyRuntimeResult.Ok ||
                        snapshot.status is NexKeyRuntimeLicenseStatus.Active or NexKeyRuntimeLicenseStatus.OfflineGrace or NexKeyRuntimeLicenseStatus.OfflineGraceExpired or NexKeyRuntimeLicenseStatus.Unknown)
                    {
                        NexKeyRuntimeNative.nexkeyruntime_license_load_local(context.Handle);
                    }
                    context.MarkNeedsKeystoreSeed();
                    TriggerKeystoreSeedSyncIfNeeded(context);
                }
                return true;
            });
        }

        private static void TriggerKeystoreSeedSyncIfNeeded(NexKeyHandleContext context)
        {
            if (!context.TryBeginKeystoreSeedSync())
            {
                return;
            }
            if (!context.TryRetain())
            {
                context.FinishKeystoreSeedSync(false);
                return;
            }
            _ = Task.Run(() =>
            {
                try
                {
                    var result = NexKeyRuntimeNative.nexkeyruntime_license_request_sync(context.Handle, 0);
                    context.FinishKeystoreSeedSync(result == NexKeyRuntimeResult.Ok);
                    if (result == NexKeyRuntimeResult.Ok)
                    {
                        var tenantId = context.Entry.TenantId;
                        var variant = context.Entry.Variant;
                        _ = Task.Run(() => OnLicenseSynced?.Invoke(tenantId, variant));
                    }
                }
                finally
                {
                    context.Release();
                }
            });
        }

        private sealed record LocalActivationContext(NexKeyHandleContext Context, string LocalActivationId);

        /// <summary>
        /// Preserves in-memory transient poller verdicts (such as <c>Suspended</c>,
        /// <c>Expired</c>, <c>Revoked</c>, <c>ActivationRemoved</c>) that are not stored in the
        /// on-disk receipt, while calling <c>load_local</c> for all other states so
        /// external activations, offline expiry and poller startup are never stale.
        /// </summary>
        private static bool TryReadCurrentSnapshot(NexKeyHandleContext context, out NexKeyRuntimeLicenseSnapshot snapshot)
        {
            snapshot = NexKeyRuntimeLicenseSnapshot.Create();
            if (NexKeyRuntimeNative.nexkeyruntime_license_get_snapshot(context.Handle, ref snapshot) == NexKeyRuntimeResult.Ok &&
                snapshot.status is NexKeyRuntimeLicenseStatus.Suspended
                    or NexKeyRuntimeLicenseStatus.Expired
                    or NexKeyRuntimeLicenseStatus.Revoked
                    or NexKeyRuntimeLicenseStatus.ActivationRemoved)
            {
                return true;
            }

            NexKeyRuntimeNative.nexkeyruntime_license_load_local(context.Handle);
            snapshot = NexKeyRuntimeLicenseSnapshot.Create();
            return NexKeyRuntimeNative.nexkeyruntime_license_get_snapshot(context.Handle, ref snapshot) == NexKeyRuntimeResult.Ok;
        }

        private LocalActivationContext? FindLocalActivationContext(
            string productId,
            string? variant,
            string? productName)
        {
            foreach (var scope in new[] { NexKeyRuntimeScope.User, NexKeyRuntimeScope.System })
            {
                var context = Context(productId, variant, productName, scope);
                if (context is null || !TryReadCurrentSnapshot(context, out var snapshot))
                {
                    continue;
                }

                if (snapshot.status is NexKeyRuntimeLicenseStatus.NotActivated or NexKeyRuntimeLicenseStatus.Unknown)
                {
                    continue;
                }

                var activationId = snapshot.ActivationId;
                if (string.IsNullOrEmpty(activationId))
                {
                    var isPostRemovalVerdict = snapshot.status is NexKeyRuntimeLicenseStatus.Revoked or NexKeyRuntimeLicenseStatus.ActivationRemoved;
                    if (!isPostRemovalVerdict || context.LastActivatedKey is null)
                    {
                        continue;
                    }
                }

                return new LocalActivationContext(context, activationId);
            }

            return null;
        }

        // MARK: - Machine fingerprint

        public string MachineFingerprint()
        {
            return MachineFingerprintService.HashedFingerprint();
        }

        // MARK: - Status mapping

        private static SdkLicenseStatus MapStatus(NexKeyRuntimeLicenseStatus status)
        {
            return status switch
            {
                NexKeyRuntimeLicenseStatus.Active => SdkLicenseStatus.Active,
                NexKeyRuntimeLicenseStatus.OfflineGrace => SdkLicenseStatus.GenuineGracePeriod,
                NexKeyRuntimeLicenseStatus.Expired => SdkLicenseStatus.Expired,
                NexKeyRuntimeLicenseStatus.OfflineGraceExpired => SdkLicenseStatus.OfflineGraceExpired,
                NexKeyRuntimeLicenseStatus.Suspended => SdkLicenseStatus.Suspended,
                NexKeyRuntimeLicenseStatus.Revoked => SdkLicenseStatus.Revoked,
                // NOT Revoked, which this used to share a branch with in an
                // earlier draft. The license is fine; only this machine's
                // seat was released, and the user can take it back by
                // activating again.
                NexKeyRuntimeLicenseStatus.ActivationRemoved => SdkLicenseStatus.DeactivatedRemotely,
                NexKeyRuntimeLicenseStatus.NotActivated or NexKeyRuntimeLicenseStatus.Unknown => SdkLicenseStatus.NotActivated,
                _ => SdkLicenseStatus.Unknown
            };
        }

        // MARK: - License info

        public Task<SdkLicenseInfo?> GetLicenseInfoAsync(string productId, string licenseKey, string? variant = null, string? productName = null)
        {
            return RunOnQueueAsync(() =>
            {
                var context = FindLocalActivationContext(productId, variant, productName)?.Context
                    ?? Context(productId, variant, productName);
                if (context is null)
                {
                    return (SdkLicenseInfo?)null;
                }

                if (context.LastActivatedKey != null && !string.Equals(context.LastActivatedKey, licenseKey, StringComparison.OrdinalIgnoreCase))
                {
                    return (SdkLicenseInfo?)null;
                }

                if (!TryReadCurrentSnapshot(context, out var snapshot))
                {
                    return (SdkLicenseInfo?)null;
                }

                if (snapshot.status is not (
                    NexKeyRuntimeLicenseStatus.Active or
                    NexKeyRuntimeLicenseStatus.OfflineGrace or
                    NexKeyRuntimeLicenseStatus.OfflineGraceExpired or
                    NexKeyRuntimeLicenseStatus.Suspended))
                {
                    return (SdkLicenseInfo?)null;
                }

                if (context.LastActivatedKey is null && !string.IsNullOrEmpty(snapshot.ActivationId))
                {
                    context.LastActivatedKey = licenseKey;
                }

                if (snapshot.max_activations > 0)
                {
                    context.LastActivationsUsed = snapshot.activations_used;
                    context.LastMaxActivations = snapshot.max_activations;
                }

                var used = context.LastMaxActivations > 0 ? context.LastActivationsUsed : snapshot.activations_used;
                var max = context.LastMaxActivations > 0 ? context.LastMaxActivations : snapshot.max_activations;
                var usage = max > 0 ? $"{used}/{max}" : null;
                long? syncAfter = snapshot.sync_after > 0 ? snapshot.sync_after : null;
                long? validUntil = snapshot.offline_valid_until > 0 ? snapshot.offline_valid_until : null;
                long? rawIssued = snapshot.last_synced_at > 0
                    ? snapshot.last_synced_at
                    : (snapshot.activated_at > 0 ? snapshot.activated_at : null);
                long? issuedAt = (rawIssued.HasValue && validUntil.HasValue && rawIssued.Value < validUntil.Value)
                    ? rawIssued
                    : null;

                return new SdkLicenseInfo
                {
                    Edition = ParseEdition(snapshot.EditionText),
                    ActivationsUsed = used,
                    MaxActivations = max,
                    ActivationUsage = usage,
                    OfflineSyncAfter = syncAfter,
                    OfflineValidUntil = validUntil,
                    OfflineIssuedAt = issuedAt
                };
            });
        }

        private static LicenseEdition? ParseEdition(string? edition)
        {
            return (edition ?? string.Empty).Trim().ToLowerInvariant() switch
            {
                "full" => LicenseEdition.Full,
                "demo" => LicenseEdition.Demo,
                "trial" => LicenseEdition.Trial,
                "beta" => LicenseEdition.Beta,
                _ => null
            };
        }
    }
}
