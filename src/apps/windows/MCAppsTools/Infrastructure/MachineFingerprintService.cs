using System;
using System.Management;

namespace MCAppsTools
{
    public static class MachineFingerprintService
    {
        /// <summary>
        /// Returns the raw WMI SMBIOS UUID (uppercase) for strictly local DPAPI
        /// entropy derivation and as input to <see cref="HashedFingerprint"/>.
        /// Must never be sent over the network or written to logs.
        /// </summary>
        public static string Generate()
        {
            try
            {
                using var searcher = new ManagementObjectSearcher("SELECT UUID FROM Win32_ComputerSystemProduct");
                foreach (var obj in searcher.Get())
                {
                    var uuid = obj["UUID"]?.ToString();
                    if (!string.IsNullOrWhiteSpace(uuid) &&
                        !uuid.Equals("FFFFFFFF-FFFF-FFFF-FFFF-FFFFFFFFFFFF", StringComparison.OrdinalIgnoreCase))
                    {
                        return uuid.ToUpperInvariant();
                    }
                }
            }
            catch
            {
                // WMI can be unavailable in VMs or design-time contexts.
            }

            return string.Empty;
        }

        /// <summary>
        /// Returns <c>SHA-256(rawSmbiosUuid)</c> as lowercase 64-char hex for
        /// <c>X-NexKey-Fingerprint-Mode: hashed-v1</c>.
        /// </summary>
        public static string HashedFingerprint()
        {
            return MachineFingerprintHasher.HashMachineFingerprint(Generate());
        }

        /// <summary>
        /// Computes the per-tenant <c>machineBinding</c> from <see cref="MachineGuidReader.Generate"/>.
        /// </summary>
        public static string? ComputeMachineBinding(string? tenantId)
        {
            return MachineFingerprintHasher.ComputeMachineBinding(tenantId, MachineGuidReader.Generate());
        }
    }
}
