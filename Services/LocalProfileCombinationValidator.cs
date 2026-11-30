using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace FluxMux.Avalonia.Services;

/// <summary>
/// How strongly a <see cref="LocalProfileCombinationFinding"/> should be enforced.
/// </summary>
public enum LocalProfileCombinationSeverity
{
    /// <summary>Informational; the combination may still work.</summary>
    Info,

    /// <summary>The combination is risky and may stall; the user should be warned but may proceed.</summary>
    Warn,

    /// <summary>The combination is known to not function; the wizard/autotune should not apply it.</summary>
    Block,
}

/// <summary>
/// One problem (or near-problem) with a proposed local-model launch combination.
/// </summary>
public sealed record LocalProfileCombinationFinding(
    LocalProfileCombinationSeverity Severity,
    string Code,
    string Message)
{
    public bool IsBlocking => Severity == LocalProfileCombinationSeverity.Block;
}
/// <summary>
/// The proposed launch combination to validate. All values are the ones the wizard/autotune
/// would write to the profile (or the current form values), so the validator can be run before
/// anything is applied or saved.
/// </summary>
public sealed record LocalProfileCombinationInput
{
    /// <summary>The requested Context window in tokens (OverrideContext).</summary>
    public int Context { get; init; }

    /// <summary>The model's native trained context window.</summary>
    public int ModelMaxCtx { get; init; }

    /// <summary>GPU offload mode: "GPU only", "GPU + CPU", or "CPU only".</summary>
    public string GpuOffloadMode { get; init; } = "GPU only";

    /// <summary>Whether context is extended into system RAM (YaRN extension).</summary>
    public bool ExtendContextIntoRam { get; init; }

    /// <summary>Whether YaRN rope scaling is enabled.</summary>
    public bool UseYarn { get; init; }

    /// <summary>The YaRN max-context target option ("Auto", "512K", "768K", "1M", or a number).</summary>
    public string YarnMaxContext { get; init; } = "Auto";

    /// <summary>Speculative decoding type ("none", "ngram-simple", "draft-mtp", ...).</summary>
    public string SpecType { get; init; } = "none";

    /// <summary>Whether context paging is enabled.</summary>
    public bool ContextPagingEnabled { get; init; }

    /// <summary>Effective KV cache bytes per token (K+V), after hybrid/FA adjustments.</summary>
    public long KvBytesPerToken { get; init; } = 73_728;

    /// <summary>Total system RAM in GiB.</summary>
    public double TotalRamGb { get; init; }

    /// <summary>Graphics memory left for the KV cache and compute buffer (GiB).</summary>
    public double KvComputeBudgetGb { get; init; }

    /// <summary>Whether a GPU with known VRAM was found.</summary>
    public bool GpuAvailable { get; init; }

    /// <summary>Whether the model uses hybrid (sliding-window + full) attention.</summary>
    public bool HybridKv { get; init; }
}

/// <summary>
/// Validates that a proposed local-model launch combination will actually function, not just fit
/// in memory. The autotune/wizard picks settings that fit in VRAM/RAM, but a combination can still
/// stall at runtime: a very large context with GPU+CPU offload, RAM extension, YaRN, MTP and
/// context paging produces a huge KV cache that llama-server must evict ("making room for prompt
/// cache entry") on every request, so prefill "completes" (the gauge hits 100%) but the first
/// decode token stalls for minutes or never arrives. This validator surfaces those combinations
/// before they are applied, so the wizard can refuse or warn instead of producing a profile that
/// hangs.
/// </summary>
public static class LocalProfileCombinationValidator
{
    /// <summary>
    /// The context (in tokens) at which a combination starts to be "large" for the purposes of
    /// the stall heuristics. Below this, the aggressive options are usually fine.
    /// </summary>
    public const int LargeContextThreshold = 131_072;

    /// <summary>
    /// The context (in tokens) at which a combination is "very large" and the aggressive options
    /// are known to stall on typical consumer hardware.
    /// </summary>
    public const int VeryLargeContextThreshold = 262_144;

    /// <summary>
    /// Validates the proposed combination and returns every finding, most severe first.
    /// An empty list means the combination is expected to function.
    /// </summary>
    public static IReadOnlyList<LocalProfileCombinationFinding> Validate(LocalProfileCombinationInput input)
    {
        var findings = new List<LocalProfileCombinationFinding>();
        if (input is null || input.Context <= 0)
        {
            return findings;
        }

        CheckKvCachePressure(input, findings);
        CheckOffloadAtLargeContext(input, findings);
        CheckRamExtensionAtLargeContext(input, findings);
        CheckSpeculativeDecodingAtLargeContext(input, findings);
        CheckContextPagingAtLargeContext(input, findings);
        CheckYarnBeyondNative(input, findings);

        return findings
            .OrderByDescending(f => f.Severity)
            .ThenBy(f => f.Code)
            .ToList();
    }

    /// <summary>True when any finding is a <see cref="LocalProfileCombinationSeverity.Block"/>.</summary>
    public static bool HasBlockingFindings(IReadOnlyList<LocalProfileCombinationFinding> findings)
        => findings is { Count: > 0 } && findings.Any(f => f.IsBlocking);

    /// <summary>
    /// The single most important check: will the KV cache for the requested context fit in the
    /// available graphics memory? If it does not, llama-server must spill to RAM and evict
    /// ("making room for prompt cache entry") on every request, which is exactly what produces the
    /// "gauge hits 100% then stalls" symptom. A KV cache that is a large fraction of the budget is
    /// warned; one that clearly exceeds it is blocked.
    /// </summary>
    private static void CheckKvCachePressure(LocalProfileCombinationInput input, List<LocalProfileCombinationFinding> findings)
    {
        if (input.KvBytesPerToken <= 0 || input.KvComputeBudgetGb <= 0)
        {
            return;
        }

        long kvBytes = (long)input.Context * input.KvBytesPerToken;
        double kvGb = kvBytes / 1_073_741_824.0;
        double budgetGb = input.KvComputeBudgetGb;

        // Leave headroom for the compute buffer and model weights that also live in VRAM.
        double usableBudgetGb = budgetGb * 0.85;

        if (kvGb > usableBudgetGb)
        {
            findings.Add(new LocalProfileCombinationFinding(
                LocalProfileCombinationSeverity.Block,
                "KV_EXCEEDS_VRAM",
                string.Format(CultureInfo.InvariantCulture,
                    "The {0:N0}K context needs ~{1:0.#} GiB of KV cache but only ~{2:0.#} GiB of graphics memory is available for it. " +
                    "llama-server will spill to RAM and evict the cache on every request, so prefill reaches 100%% and then the first token stalls. " +
                    "Lower the context, enable Flash Attention, or use a smaller KV type.",
                    input.Context / 1024, kvGb, usableBudgetGb)));
        }
        else if (kvGb > usableBudgetGb * 0.70)
        {
            findings.Add(new LocalProfileCombinationFinding(
                LocalProfileCombinationSeverity.Warn,
                "KV_NEAR_VRAM_LIMIT",
                string.Format(CultureInfo.InvariantCulture,
                    "The {0:N0}K context needs ~{1:0.#} GiB of KV cache, which is most of the ~{2:0.#} GiB available. " +
                    "Expect slow first tokens and possible cache eviction under load.",
                    input.Context / 1024, kvGb, usableBudgetGb)));
        }
    }
    /// <summary>
    /// GPU+CPU offload at a large context moves the KV cache across the PCIe bus on every decode
    /// step. Combined with a big context this is a common cause of the first-token stall. Warn at
    /// large context; block when the context is very large and the model is not hybrid (hybrid
    /// models have a smaller resident KV, so they tolerate it better).
    /// </summary>
    private static void CheckOffloadAtLargeContext(LocalProfileCombinationInput input, List<LocalProfileCombinationFinding> findings)
    {
        if (!input.GpuOffloadMode.Equals("GPU + CPU", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (input.Context >= VeryLargeContextThreshold && !input.HybridKv)
        {
            findings.Add(new LocalProfileCombinationFinding(
                LocalProfileCombinationSeverity.Block,
                "OFFLOAD_VERY_LARGE_CONTEXT",
                string.Format(CultureInfo.InvariantCulture,
                    "GPU + CPU offload at {0:N0}K context moves the KV cache across the PCIe bus on every decode step, which stalls the first token. " +
                    "Use GPU only (and lower the context if it does not fit), or CPU only.",
                    input.Context / 1024)));
        }
        else if (input.Context >= LargeContextThreshold)
        {
            findings.Add(new LocalProfileCombinationFinding(
                LocalProfileCombinationSeverity.Warn,
                "OFFLOAD_LARGE_CONTEXT",
                string.Format(CultureInfo.InvariantCulture,
                    "GPU + CPU offload at {0:N0}K context can make the first token slow because the KV cache crosses the PCIe bus. " +
                    "Prefer GPU only if the context fits in VRAM.",
                    input.Context / 1024)));
        }
    }

    /// <summary>
    /// Extending context into system RAM (YaRN extension) makes decode read the KV cache from RAM,
    /// which is slow. At a very large context this is a known stall.
    /// </summary>
    private static void CheckRamExtensionAtLargeContext(LocalProfileCombinationInput input, List<LocalProfileCombinationFinding> findings)
    {
        if (!input.ExtendContextIntoRam)
        {
            return;
        }

        if (input.Context >= VeryLargeContextThreshold)
        {
            findings.Add(new LocalProfileCombinationFinding(
                LocalProfileCombinationSeverity.Block,
                "RAM_EXTENSION_VERY_LARGE_CONTEXT",
                string.Format(CultureInfo.InvariantCulture,
                    "Extending context into RAM at {0:N0}K context makes decode read the KV cache from system RAM, which stalls the first token. " +
                    "Disable RAM extension or lower the context.",
                    input.Context / 1024)));
        }
        else if (input.Context >= LargeContextThreshold)
        {
            findings.Add(new LocalProfileCombinationFinding(
                LocalProfileCombinationSeverity.Warn,
                "RAM_EXTENSION_LARGE_CONTEXT",
                string.Format(CultureInfo.InvariantCulture,
                    "Extending context into RAM at {0:N0}K context slows the first token. Consider disabling it if the context fits in VRAM.",
                    input.Context / 1024)));
        }
    }
    /// <summary>
    /// Speculative decoding (MTP / draft) at a large context adds extra KV and verification work on
    /// every decode step. On a cold or thrashing cache it can stall the first token. Warn at large
    /// context; block when the context is very large.
    /// </summary>
    private static void CheckSpeculativeDecodingAtLargeContext(LocalProfileCombinationInput input, List<LocalProfileCombinationFinding> findings)
    {
        if (string.IsNullOrWhiteSpace(input.SpecType) ||
            input.SpecType.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (input.Context >= VeryLargeContextThreshold)
        {
            findings.Add(new LocalProfileCombinationFinding(
                LocalProfileCombinationSeverity.Block,
                "SPEC_VERY_LARGE_CONTEXT",
                string.Format(CultureInfo.InvariantCulture,
                    "Speculative decoding ({0}) at {1:N0}K context adds extra KV and verification work on every decode step, which stalls the first token on a large cache. " +
                    "Disable speculative decoding or lower the context.",
                    input.SpecType, input.Context / 1024)));
        }
        else if (input.Context >= LargeContextThreshold)
        {
            findings.Add(new LocalProfileCombinationFinding(
                LocalProfileCombinationSeverity.Warn,
                "SPEC_LARGE_CONTEXT",
                string.Format(CultureInfo.InvariantCulture,
                    "Speculative decoding ({0}) at {1:N0}K context can slow the first token. Consider disabling it if turns feel slow.",
                    input.SpecType, input.Context / 1024)));
        }
    }

    /// <summary>
    /// Context paging adds bookkeeping overhead on every decode step. At a very large context it
    /// compounds the stall. Warn at large context; block at very large.
    /// </summary>
    private static void CheckContextPagingAtLargeContext(LocalProfileCombinationInput input, List<LocalProfileCombinationFinding> findings)
    {
        if (!input.ContextPagingEnabled)
        {
            return;
        }

        if (input.Context >= VeryLargeContextThreshold)
        {
            findings.Add(new LocalProfileCombinationFinding(
                LocalProfileCombinationSeverity.Block,
                "PAGING_VERY_LARGE_CONTEXT",
                string.Format(CultureInfo.InvariantCulture,
                    "Context paging at {0:N0}K context adds bookkeeping overhead on every decode step, which stalls the first token. " +
                    "Disable context paging or lower the context.",
                    input.Context / 1024)));
        }
        else if (input.Context >= LargeContextThreshold)
        {
            findings.Add(new LocalProfileCombinationFinding(
                LocalProfileCombinationSeverity.Warn,
                "PAGING_LARGE_CONTEXT",
                string.Format(CultureInfo.InvariantCulture,
                    "Context paging at {0:N0}K context adds overhead on every decode step. Consider disabling it if turns feel slow.",
                    input.Context / 1024)));
        }
    }

    /// <summary>
    /// YaRN rope scaling beyond the model's native context is a quality and stability risk: the
    /// model was not trained for that range, so long-context behaviour degrades and the first token
    /// can be slow. Warn when the requested context exceeds the native window; block when it is
    /// more than 2x the native window (a range the model has no business running in).
    /// </summary>
    private static void CheckYarnBeyondNative(LocalProfileCombinationInput input, List<LocalProfileCombinationFinding> findings)
    {
        if (input.ModelMaxCtx <= 0 || input.Context <= input.ModelMaxCtx)
        {
            return;
        }

        if (input.Context > input.ModelMaxCtx * 2)
        {
            findings.Add(new LocalProfileCombinationFinding(
                LocalProfileCombinationSeverity.Block,
                "YARN_BEYOND_2X_NATIVE",
                string.Format(CultureInfo.InvariantCulture,
                    "The {0:N0}K context is more than 2x the model's native {1:N0}K window. YaRN extrapolation this far is unreliable and stalls the first token. " +
                    "Lower the context to at most ~{2:N0}K.",
                    input.Context / 1024, input.ModelMaxCtx / 1024, (input.ModelMaxCtx * 2) / 1024)));
        }
        else
        {
            findings.Add(new LocalProfileCombinationFinding(
                LocalProfileCombinationSeverity.Warn,
                "YARN_BEYOND_NATIVE",
                string.Format(CultureInfo.InvariantCulture,
                    "The {0:N0}K context exceeds the model's native {1:N0}K window, so YaRN rope scaling is required. Quality degrades and the first token can be slow.",
                    input.Context / 1024, input.ModelMaxCtx / 1024)));
        }
    }
}


