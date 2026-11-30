using FluxMux.Avalonia.Services;
using Xunit;

namespace FluxMux.Avalonia.Tests;

public sealed class LocalProfileCombinationValidatorTests
{
    private static LocalProfileCombinationInput BaseInput() => new()
    {
        Context = 32_768,
        ModelMaxCtx = 32_768,
        GpuOffloadMode = "GPU only",
        ExtendContextIntoRam = false,
        UseYarn = false,
        YarnMaxContext = "Auto",
        SpecType = "none",
        ContextPagingEnabled = false,
        KvBytesPerToken = 73_728,
        TotalRamGb = 64,
        KvComputeBudgetGb = 24,
        GpuAvailable = true,
        HybridKv = false,
    };

    [Fact]
    public void Validate_SmallContext_NoFindings()
    {
        var findings = LocalProfileCombinationValidator.Validate(BaseInput());
        Assert.Empty(findings);
    }

    [Fact]
    public void Validate_KvExceedsVram_Blocks()
    {
        var input = BaseInput() with
        {
            Context = 524_288,
            KvComputeBudgetGb = 16,
        };
        var findings = LocalProfileCombinationValidator.Validate(input);
        Assert.Contains(findings, f => f.Code == "KV_EXCEEDS_VRAM" && f.IsBlocking);
    }

    [Fact]
    public void Validate_KvNearVramLimit_Warns()
    {
        var input = BaseInput() with
        {
            Context = 262_144,
            KvComputeBudgetGb = 24,
        };
        var findings = LocalProfileCombinationValidator.Validate(input);
        Assert.Contains(findings, f => f.Code == "KV_NEAR_VRAM_LIMIT" && !f.IsBlocking);
    }

    [Fact]
    public void Validate_OffloadVeryLargeContext_Blocks()
    {
        var input = BaseInput() with
        {
            Context = 524_288,
            GpuOffloadMode = "GPU + CPU",
            HybridKv = false,
        };
        var findings = LocalProfileCombinationValidator.Validate(input);
        Assert.Contains(findings, f => f.Code == "OFFLOAD_VERY_LARGE_CONTEXT" && f.IsBlocking);
    }

    [Fact]
    public void Validate_OffloadLargeContext_Warns()
    {
        var input = BaseInput() with
        {
            Context = 131_072,
            GpuOffloadMode = "GPU + CPU",
        };
        var findings = LocalProfileCombinationValidator.Validate(input);
        Assert.Contains(findings, f => f.Code == "OFFLOAD_LARGE_CONTEXT" && !f.IsBlocking);
    }

    [Fact]
    public void Validate_RamExtensionVeryLargeContext_Blocks()
    {
        var input = BaseInput() with
        {
            Context = 524_288,
            ExtendContextIntoRam = true,
        };
        var findings = LocalProfileCombinationValidator.Validate(input);
        Assert.Contains(findings, f => f.Code == "RAM_EXTENSION_VERY_LARGE_CONTEXT" && f.IsBlocking);
    }

    [Fact]
    public void Validate_SpecVeryLargeContext_Blocks()
    {
        var input = BaseInput() with
        {
            Context = 524_288,
            SpecType = "draft-mtp",
        };
        var findings = LocalProfileCombinationValidator.Validate(input);
        Assert.Contains(findings, f => f.Code == "SPEC_VERY_LARGE_CONTEXT" && f.IsBlocking);
    }

    [Fact]
    public void Validate_SpecNone_NoFinding()
    {
        var input = BaseInput() with
        {
            Context = 524_288,
            SpecType = "none",
        };
        var findings = LocalProfileCombinationValidator.Validate(input);
        Assert.DoesNotContain(findings, f => f.Code.StartsWith("SPEC_"));
    }

    [Fact]
    public void Validate_ContextPagingVeryLargeContext_Blocks()
    {
        var input = BaseInput() with
        {
            Context = 524_288,
            ContextPagingEnabled = true,
        };
        var findings = LocalProfileCombinationValidator.Validate(input);
        Assert.Contains(findings, f => f.Code == "PAGING_VERY_LARGE_CONTEXT" && f.IsBlocking);
    }

    [Fact]
    public void Validate_YarnBeyond2xNative_Blocks()
    {
        var input = BaseInput() with
        {
            Context = 131_072,
            ModelMaxCtx = 32_768,
        };
        var findings = LocalProfileCombinationValidator.Validate(input);
        Assert.Contains(findings, f => f.Code == "YARN_BEYOND_2X_NATIVE" && f.IsBlocking);
    }

    [Fact]
    public void Validate_YarnBeyondNative_Warns()
    {
        var input = BaseInput() with
        {
            Context = 65_536,
            ModelMaxCtx = 32_768,
        };
        var findings = LocalProfileCombinationValidator.Validate(input);
        Assert.Contains(findings, f => f.Code == "YARN_BEYOND_NATIVE" && !f.IsBlocking);
    }

    [Fact]
    public void Validate_WithinNative_NoYarnFinding()
    {
        var input = BaseInput() with
        {
            Context = 32_768,
            ModelMaxCtx = 32_768,
        };
        var findings = LocalProfileCombinationValidator.Validate(input);
        Assert.DoesNotContain(findings, f => f.Code.StartsWith("YARN_"));
    }

    [Fact]
    public void HasBlockingFindings_TrueWhenBlocking()
    {
        var input = BaseInput() with
        {
            Context = 524_288,
            GpuOffloadMode = "GPU + CPU",
        };
        var findings = LocalProfileCombinationValidator.Validate(input);
        Assert.True(LocalProfileCombinationValidator.HasBlockingFindings(findings));
    }

    [Fact]
    public void HasBlockingFindings_FalseWhenOnlyWarnings()
    {
        var input = BaseInput() with
        {
            Context = 131_072,
            ModelMaxCtx = 131_072,
            GpuOffloadMode = "GPU + CPU",
            // Enough VRAM that the KV cache fits comfortably, so only the offload
            // warning (not a blocking KV finding) is produced.
            KvComputeBudgetGb = 32,
        };
        var findings = LocalProfileCombinationValidator.Validate(input);
        Assert.False(LocalProfileCombinationValidator.HasBlockingFindings(findings));
    }

    [Fact]
    public void Validate_NullInput_ReturnsEmpty()
    {
        var findings = LocalProfileCombinationValidator.Validate(null!);
        Assert.Empty(findings);
    }
}
