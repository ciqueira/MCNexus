using System;
using System.Security.Cryptography;
using System.Text;

namespace MCAppsTools
{
    /// <summary>
    /// Pure hashing helpers for <c>X-NexKey-Fingerprint-Mode: hashed-v1</c>.
    /// Keeps raw hardware identifiers strictly local while producing the
    /// lowercase 64-char hex digests expected by the backend and SDK.
    /// </summary>
    public static class MachineFingerprintHasher
    {
        private const string MachineBindingDomain = "nexkeyruntime-machine-v1";
        private const int MachineBindingByteCount = 32;

        /// <summary>
        /// Computes <c>SHA-256(UTF8(rawFingerprint))</c> as lowercase 64-char hex.
        /// Returns <see cref="string.Empty"/> when <paramref name="rawFingerprint"/> is null or whitespace.
        /// </summary>
        public static string HashMachineFingerprint(string? rawFingerprint)
        {
            if (string.IsNullOrWhiteSpace(rawFingerprint))
            {
                return string.Empty;
            }

            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(rawFingerprint));
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        /// <summary>
        /// Computes the first 32 bytes of
        /// <c>SHA-512("nexkeyruntime-machine-v1|" + tenantId + "|" + rawHardwareId)</c>
        /// as lowercase 64-char hex, matching <c>libnexkeyruntime</c> and the backend.
        /// Returns <see langword="null"/> when either input is missing.
        /// </summary>
        public static string? ComputeMachineBinding(string? tenantId, string? rawHardwareId)
        {
            if (string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(rawHardwareId))
            {
                return null;
            }

            var normalizedTenantId = tenantId.Trim();
            var material = $"{MachineBindingDomain}|{normalizedTenantId}|{rawHardwareId}";
            var digest = SHA512.HashData(Encoding.UTF8.GetBytes(material));
            return Convert.ToHexString(digest, 0, MachineBindingByteCount).ToLowerInvariant();
        }
    }
}
