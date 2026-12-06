using System.Text.Json;
using System.Text.RegularExpressions;
using MCAppsTools;
using Xunit;

namespace MCAppsTools.Tests;

public sealed class MachineFingerprintHasherTests
{
    private static readonly JsonSerializerOptions WebJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false
    };

    private static readonly Regex LowercaseHex64 = new("^[0-9a-f]{64}$", RegexOptions.Compiled);

    // Known-answer vectors copied verbatim from MCBackend/shared/tests/machineBinding.test.ts.
    [Theory]
    [InlineData("tenant-a", "hw-1", "45f8aecd7be7072b34bfc1e0ae5b32e464cdcc7cad4ca92086eb86e0a2e89c53")]
    [InlineData("tenant-b", "hw-1", "85f405476e30698764be8733e20550effc603846a6b669411245bbd2812e31ec")]
    [InlineData("tenant-a", "hw-2", "fc5e4ebe3665cdf52659ffc1af92450e21674d570af171922746f9a949255366")]
    [InlineData("ab", "c", "eebdb4eb474850d850d2e88d2c5c94bf1d4e513f1c8bd55d7429be5065882c23")]
    [InlineData("a", "bc", "bb510151b8e26682442556447b41aa2b99aee2e0cfce63f82309613afe361a67")]
    [InlineData("colorequalizer-oss", "F1E2D3C4-B5A6-4788-9900-AABBCCDDEEFF", "9bbe9754720e46f562605ec24d624ade48148d97d8af7034fea00c9192ae228d")]
    public void ComputeMachineBinding_MatchesCanonicalCppVectors(
        string tenantId,
        string rawHardwareId,
        string expectedBinding)
    {
        var actual = MachineFingerprintHasher.ComputeMachineBinding(tenantId, rawHardwareId);

        Assert.Equal(expectedBinding, actual);
        Assert.Matches(LowercaseHex64, actual!);
    }

    [Theory]
    [InlineData(null, "hw-1")]
    [InlineData("", "hw-1")]
    [InlineData("   ", "hw-1")]
    [InlineData("tenant-a", null)]
    [InlineData("tenant-a", "")]
    [InlineData("tenant-a", "   ")]
    public void ComputeMachineBinding_ReturnsNullWhenInputsMissing(string? tenantId, string? rawHardwareId)
    {
        Assert.Null(MachineFingerprintHasher.ComputeMachineBinding(tenantId, rawHardwareId));
    }

    [Fact]
    public void HashMachineFingerprint_ReturnsLowercaseHex64AndIsDeterministic()
    {
        const string rawSmbiosUuid = "A1B2C3D4-E5F6-4788-9900-112233445566";

        var first = MachineFingerprintHasher.HashMachineFingerprint(rawSmbiosUuid);
        var second = MachineFingerprintHasher.HashMachineFingerprint(rawSmbiosUuid);

        Assert.Equal(first, second);
        Assert.NotEqual(rawSmbiosUuid, first);
        Assert.Matches(LowercaseHex64, first);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void HashMachineFingerprint_ReturnsEmptyForMissingInput(string? rawFingerprint)
    {
        Assert.Equal(string.Empty, MachineFingerprintHasher.HashMachineFingerprint(rawFingerprint));
    }

    [Fact]
    public void RequestDtos_OmitHardwareIdAndSerializeMachineBindingOnlyWhenPresent()
    {
        var fpHash = MachineFingerprintHasher.HashMachineFingerprint("A1B2C3D4-E5F6-4788-9900-112233445566");
        var binding = MachineFingerprintHasher.ComputeMachineBinding(
            "colorequalizer-oss",
            "F1E2D3C4-B5A6-4788-9900-AABBCCDDEEFF")!;

        var validateWithoutBinding = JsonSerializer.Serialize(new ValidateInstallationRequestDto
        {
            Key = "KEY-1",
            MachineFingerprint = fpHash,
            MachineBinding = null,
            ActivateOnMachine = true
        }, WebJsonOptions);
        Assert.DoesNotContain("hardwareId", validateWithoutBinding, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("machineBinding", validateWithoutBinding, StringComparison.OrdinalIgnoreCase);

        var validateWithBinding = JsonSerializer.Serialize(new ValidateInstallationRequestDto
        {
            Key = "KEY-1",
            MachineFingerprint = fpHash,
            MachineBinding = binding,
            ActivateOnMachine = true
        }, WebJsonOptions);
        Assert.DoesNotContain("hardwareId", validateWithBinding, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"\"machineBinding\":\"{binding}\"", validateWithBinding, StringComparison.Ordinal);

        var syncBatch = JsonSerializer.Serialize(new SyncBatchRequestDto
        {
            MachineFingerprint = fpHash,
            Items = new()
            {
                new SyncBatchItemDto { Key = "KEY-1", SessionToken = "tok-1", MachineBinding = binding },
                new SyncBatchItemDto { Key = "KEY-2", SessionToken = "tok-2", MachineBinding = null }
            },
            OmitReleases = true
        }, WebJsonOptions);
        Assert.DoesNotContain("hardwareId", syncBatch, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"\"machineBinding\":\"{binding}\"", syncBatch, StringComparison.Ordinal);
        Assert.DoesNotContain("\"machineBinding\":null", syncBatch, StringComparison.Ordinal);

        var resolveDownload = JsonSerializer.Serialize(new ResolveDownloadRequestDto
        {
            Platform = "windows",
            MachineFingerprint = fpHash,
            MachineBinding = binding
        }, WebJsonOptions);
        Assert.DoesNotContain("hardwareId", resolveDownload, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"\"machineBinding\":\"{binding}\"", resolveDownload, StringComparison.Ordinal);

        var migrateBinding = JsonSerializer.Serialize(new MigrateBindingRequestDto
        {
            MachineBinding = binding
        }, WebJsonOptions);
        Assert.DoesNotContain("hardwareId", migrateBinding, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"\"machineBinding\":\"{binding}\"", migrateBinding, StringComparison.Ordinal);

        var syncSingleWithoutBinding = JsonSerializer.Serialize(new SyncLicenseRequestDto
        {
            MachineFingerprint = fpHash,
            MachineBinding = null
        }, WebJsonOptions);
        Assert.DoesNotContain("hardwareId", syncSingleWithoutBinding, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("machineBinding", syncSingleWithoutBinding, StringComparison.OrdinalIgnoreCase);

        var syncSingleWithBinding = JsonSerializer.Serialize(new SyncLicenseRequestDto
        {
            MachineFingerprint = fpHash,
            MachineBinding = binding
        }, WebJsonOptions);
        Assert.Contains($"\"machineBinding\":\"{binding}\"", syncSingleWithBinding, StringComparison.Ordinal);
    }
}
