using System.Threading.Tasks;

namespace MCAppsTools
{
    /// <summary>
    /// One local SDK a license's activation can be routed through — Cryptlex
    /// or NexKeyRuntime. Port of the macOS <c>LicenseProvider</c> protocol
    /// (Fase 5, D41): the app never decides which runtime a license uses,
    /// the backend does, per request — this interface is what lets
    /// <see cref="LicenseRuntimeRouter"/> hand either implementation to the
    /// view model without it knowing which SDK is underneath.
    /// </summary>
    public interface ILicenseRuntimeProvider
    {
        /// <summary>
        /// Activates <paramref name="licenseKey"/> for <paramref name="productId"/>
        /// on this machine. Mirrors <c>LexService.ActivateAsync</c>'s
        /// existing contract exactly: returns <c>true</c> on success
        /// (including "already active on this machine"), throws
        /// <see cref="System.InvalidOperationException"/> with a
        /// user-facing message on failure. Kept as the contract — rather
        /// than a new result enum — so <c>CryptlexRuntimeProvider</c> can
        /// wrap the existing <see cref="LexService"/> without changing its
        /// behavior, and so the view model's existing catch/error-message
        /// flow at the activation step needs no changes either.
        /// </summary>
        Task<bool> ActivateAsync(string productId, string licenseKey, string? productData, string machineFingerprint);

        /// <summary>
        /// Deactivates the current license for <paramref name="productId"/> on this machine.
        /// Throws <see cref="System.InvalidOperationException"/> with a user-facing message
        /// when the runtime rejects deactivation and preserves the local receipt (e.g.
        /// deactivation limit reached or network/server error).
        /// </summary>
        Task DeactivateAsync(string productId, string? productData);

        Task DeactivateAsync(string productId, string? productData, string? variant = null, string? licenseKey = null, string? productName = null)
        {
            return DeactivateAsync(productId, productData);
        }

        /// <summary>Local-only check (no network) of whether the license is still genuine.</summary>
        Task<SdkLicenseStatus> ValidateAsync(string productId, string? productData);

        Task<SdkLicenseStatus> ValidateAsync(string productId, string? productData, string? variant, string? productName = null)
        {
            return ValidateAsync(productId, productData);
        }

        /// <summary>Forces a network round trip to sync activation data from the backend.</summary>
        Task<SdkLicenseStatus> SyncActivationAsync(string productId, string? productData);

        Task<SdkLicenseStatus> SyncActivationAsync(string productId, string? productData, string? variant, string? licenseKey = null, string? productName = null)
        {
            return SyncActivationAsync(productId, productData);
        }

        /// <summary>
        /// Syncs activation data from the backend. When <paramref name="force"/> is false,
        /// runtime respects renderDeferMs (never interfering with active host rendering).
        /// </summary>
        Task<SdkLicenseStatus> SyncActivationAsync(string productId, string? productData, string? variant, string? licenseKey, string? productName, bool force)
        {
            return SyncActivationAsync(productId, productData, variant, licenseKey, productName);
        }

        /// <summary>
        /// The license key this provider's local SDK state currently
        /// belongs to, or <c>null</c> when it cannot tell (no cached
        /// identity, or the state is about a different key). Strictly an
        /// identity question, never a health question — callers that want
        /// health call <see cref="ValidateAsync"/>/<see cref="SyncActivationAsync"/>.
        /// </summary>
        Task<string?> ActivatedKeyAsync(string productId);

        Task<string?> ActivatedKeyAsync(string productId, string? variant, string? productName = null)
        {
            return ActivatedKeyAsync(productId);
        }

        /// <summary>
        /// This provider's own identifier for the local activation, if it
        /// has one. Cryptlex has no equivalent concept (its key IS the
        /// identity) and returns <c>null</c>; NexKeyRuntime uses this to
        /// survive a relaunch, since its ABI never hands the raw key back.
        /// </summary>
        Task<string?> LocalActivationIdentifierAsync(string productId)
        {
            return Task.FromResult<string?>(null);
        }

        Task<string?> LocalActivationIdentifierAsync(string productId, string? variant, string? productName = null)
        {
            return LocalActivationIdentifierAsync(productId);
        }

        Task<bool> EnsurePollerAndSyncIfDueAsync(
            string productId,
            string licenseKey,
            string? activationId,
            string? variant = null,
            string? productName = null)
        {
            return Task.FromResult(false);
        }

        /// <summary>
        /// Re-establishes, after a relaunch, that this provider's local
        /// state belongs to <paramref name="licenseKey"/>. Deliberately
        /// pessimistic by default (<c>false</c>) — a provider with no local
        /// activation identifier of its own has no safe way to confirm this,
        /// and defaulting to "adopted" would let one license's local state
        /// be reported as another's after the machine holds a seat for a
        /// DIFFERENT license under the same product (deactivate A, activate
        /// B).
        /// </summary>
        Task<bool> AdoptLocalActivationAsync(string productId, string licenseKey, string? activationId)
        {
            return Task.FromResult(false);
        }

        Task<bool> AdoptLocalActivationAsync(string productId, string licenseKey, string? activationId, string? variant, string? productName = null)
        {
            return AdoptLocalActivationAsync(productId, licenseKey, activationId);
        }

        /// <summary>
        /// Reads current license details (edition, activation seat usage) from local SDK state.
        /// Mirrors macOS <c>getLicenseInfo(key:product:)</c>.
        /// </summary>
        Task<SdkLicenseInfo?> GetLicenseInfoAsync(string productId, string licenseKey, string? variant = null, string? productName = null)
        {
            return Task.FromResult<SdkLicenseInfo?>(null);
        }

        /// <summary>The machine identifier this provider's SDK uses for activation.</summary>
        string MachineFingerprint();
    }
}
