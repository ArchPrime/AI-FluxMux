using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace FluxMux.Avalonia.Services;

public static class LocalPrioritySettingsCalculator
{
    /// <summary>
    /// Lowest KV cache type the priorities wizard / AutoTune may choose.
    /// Below q8_0, fidelity loss usually outweighs any Context gain.
    /// </summary>
    public const string MinimumKvCacheType = "q8_0";

    public static readonly string[] GoalNames =
    [
        "Stability",
        "Speed",
        "Fidelity",
        "Context length",
        "Reply length",
        "Reasoning depth"
    ];

    public static string CanonicalizeGoalName(string? value)
    {
        var text = (value ?? string.Empty).Trim();
        if (text.Equals("Thinking + Fidelity", StringComparison.OrdinalIgnoreCase))
        {
            return "Fidelity";
        }

        if (text.Equals("Thinking", StringComparison.OrdinalIgnoreCase)
            || text.Equals("Deep Reasoning", StringComparison.OrdinalIgnoreCase))
        {
            return "Reasoning depth";
        }

        if (text.Equals("Context Capacity", StringComparison.OrdinalIgnoreCase)
            || text.Equals("Long Context", StringComparison.OrdinalIgnoreCase))
        {
            return "Context length";
        }

        return text;
    }

    public static IReadOnlyList<string> ResolveOrder(IEnumerable<string> priorityOrder)
    {
        var resolved = (priorityOrder ?? Array.Empty<string>())
            .Select(CanonicalizeGoalName)
            .Where(value => GoalNames.Contains(value, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var fallback in GoalNames)
        {
            if (!resolved.Contains(fallback, StringComparer.OrdinalIgnoreCase))
            {
                resolved.Add(fallback);
            }
        }

        return resolved;
    }

    public static Dictionary<string, string> Calculate(
        IReadOnlyList<string> resolved,
        FluxMuxRuntimeService.LocalHardwareLaunchAdvice advice,
        string chatTemplate,
        string specType,
        string currentSwaFull,
        bool autoCompress,
        string visionEnabled,
        string visionProjectorPath,
        string visionMaxImageEdge,
        string overrideThreads,
        string threadsBatch,
        string? currentMaxTokens = null,
        string? currentContext = null,
        bool extendContextIntoRam = false,
        string yarnMaxContext = "Auto",
        long? effectiveKvBytesPerToken = null,
        string? kvCacheChoice = null,
        bool useYarn = true,
        string? currentDraftNMax = null)
    {
        int Rank(string name)
        {
            for (var i = 0; i < resolved.Count; i++)
            {
                if (resolved[i].Equals(name, StringComparison.OrdinalIgnoreCase))
                    return i;
            }

            return resolved.Count;
        }

        var speed = Rank("Speed");
        var fidelity = Rank("Fidelity");
        var thinking = Rank("Reasoning depth");
        var context = Rank("Context length");
        var reply = Rank("Reply length");
        var stability = Rank("Stability");
        var autoTemplate = string.IsNullOrWhiteSpace(chatTemplate) ? "Auto" : chatTemplate;
        if (string.IsNullOrWhiteSpace(specType) || specType.Equals("Auto", StringComparison.OrdinalIgnoreCase))
        {
            specType = advice.SpecType;
        }

        var lastIndex = Math.Max(0, resolved.Count - 1);
        var imagesOn = visionEnabled.Equals("Enabled", StringComparison.OrdinalIgnoreCase);
        int nativeCeiling = advice.ModelMaxCtx;
        // YaRN extension: the context may exceed the native window. The target is bounded by:
        //   1. The user's "Max YaRN context" choice (Auto / 512K / 768K / 1M).
        //   2. How much RAM is available for the KV overflow (Auto mode).
        //   3. YaRN's practical ceiling (~1M tokens).
        int extendedCeiling = 0;
        if (extendContextIntoRam && nativeCeiling > 0)
        {
            int ramBounded = RamBoundedYarnCeiling(advice, nativeCeiling, effectiveKvBytesPerToken);
            int userTarget;
            if ((yarnMaxContext ?? string.Empty).Trim().ToUpperInvariant() == "AUTO")
            {
                // Auto: default to the largest safe target, not the absolute maximum.
                userTarget = LargestSafeYarnTarget(advice, nativeCeiling, effectiveKvBytesPerToken);
            }
            else
            {
                userTarget = YarnTargetFromOption(yarnMaxContext, nativeCeiling);
            }
            int yarnPracticalCeiling = 1048576; // ~1M, YaRN's practical limit
            extendedCeiling = Math.Min(userTarget, Math.Min(ramBounded, yarnPracticalCeiling));
            // Never extend below the native window.
            if (extendedCeiling < nativeCeiling)
            {
                extendedCeiling = nativeCeiling;
            }
        }

        int BaseContextPick()
        {
            // Basalt models have a different VRAM context paradigm: they keep the most-used KV
            // entries on the card and spill the least-used ones to system RAM as needed. This
            // means the context window is NOT hard-limited by VRAM the way it is for llama-server.
            // When Context length is the top priority, offer the model's full native window —
            // basalt will handle the overflow to RAM automatically.
            if (advice.BasaltEngine && context == 0 && advice.ModelMaxCtx > 0)
            {
                return Math.Min(advice.ModelMaxCtx, DeepSeekHarnessSetup.MaxLocalContextWindowWithYarn);
            }

            // (12/15: when Speed is the top priority, the context was hard-capped at
            // ContextPriorityLower (~42% of ContextSafeDefault), which left performance on the
            // table. The user's principle: priorities are a ranking for trade-offs, not hard caps.
            // A "free" improvement on a lower priority (Context) should be taken as long as it
            // doesn't compromise a higher priority (Speed). So when Speed is first, use
            // ContextSafeDefault (~86% of the max) instead of ContextPriorityLower. The
            // FitToLearnedCompute method will reduce it further if needed to fit in VRAM.)
            return speed == 0
                ? advice.ContextSafeDefault
                : context == 0
                    ? advice.ContextPriorityFirst
                    : context == 1
                        ? advice.ContextPrioritySecond
                        : context >= lastIndex - 1
                            ? advice.ContextPriorityLower
                            : advice.ContextSafeDefault;
        }

        int wizardContext = BaseContextPick();
        if (extendContextIntoRam && extendedCeiling > 0 && context == 0)
        {
            // Context length is the top priority and the user opted into extension: aim for the
            // extended ceiling. If Speed is the top priority instead, keep the context small
            // (for speed) even when extension is enabled — the user explicitly prioritized speed.
            wizardContext = Math.Max(wizardContext, extendedCeiling);
        }

        var ctx = KeepHandTunedContext(
            wizardContext,
            currentContext,
            imagesOn ? advice.ContextPriorityFirst : 0,
            Math.Max(advice.ModelMaxCtx, extendedCeiling),
            contextIsTopPriority: context == 0);

        var gpuMode = context == 0
            ? advice.OffloadModeAtMaxContext
            : speed == 0 && advice.OffloadMode.Equals("GPU only", StringComparison.OrdinalIgnoreCase)
                ? "GPU only"
                : advice.OffloadMode;
        // YaRN extension needs the overflow to live in ordinary memory, so force GPU + CPU when extending.
        if (extendContextIntoRam && extendedCeiling > 0
            && !gpuMode.Equals("GPU + CPU", StringComparison.OrdinalIgnoreCase)
            && !gpuMode.Equals("CPU only", StringComparison.OrdinalIgnoreCase))
        {
            gpuMode = "GPU + CPU";
        }
        // When extending, ensure the KV overflow can actually spill to RAM.
        // For basalt models with Context as the top priority, also force Unlimited: basalt's
        // paradigm is that spilling to RAM is intended for less-used elements.
        var cacheRam = advice.CacheRam;
        if ((extendContextIntoRam && extendedCeiling > 0
            || (advice.BasaltEngine && context == 0))
            && !cacheRam.Equals("Unlimited", StringComparison.OrdinalIgnoreCase))
        {
            cacheRam = "Unlimited";
        }
        var gpuLayers = gpuMode.Equals("GPU only", StringComparison.OrdinalIgnoreCase)
            ? "999"
            : gpuMode.Equals("CPU only", StringComparison.OrdinalIgnoreCase)
                ? "0"
                : "Auto";
        var kv = kvCacheChoice is not null
            ? ClampKvCacheTypeForPriorities(kvCacheChoice, resolved)
            : fidelity == 0
                ? "f16" // (12/15: when Fidelity is the top priority, always use the best KV cache
                        // type, regardless of PreferFitEnabled. The user explicitly prioritized
                        // Fidelity, so we should not degrade the KV cache quality.)
                : advice.BasaltEngine && context == 0
                    ? MinimumKvCacheType // Basalt handles KV overflow to RAM natively; keep the best quality.
                    : PickKvTypeForYarnFit(advice, int.TryParse(ctx, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ctxInt) ? ctxInt : 0, extendContextIntoRam, effectiveKvBytesPerToken);
        // Context length first with Fidelity below it, and the model's own window larger than what
        // fits at this cache type (28 Nov: Inkling 2 Mini, 1M window, 668K at q8_0 with Images):
        // step down the ladder until the window fits, as far as q4_0.
        // For basalt models with Context as the top priority, skip this: basalt handles the KV
        // overflow to RAM natively, so degrading the cache type to fit more in VRAM is
        // counterproductive (it adds compression overhead for no benefit).
        var extendingIntoRam = extendContextIntoRam && extendedCeiling > 0 && nativeCeiling > 0;
        var widenedUncapped = 0;
        if (kvCacheChoice is null && context == 0 && !extendingIntoRam && !KvMinimumApplies(resolved)
            && !(advice.BasaltEngine && context == 0)
            && advice.ContextPriorityFirst > 0 && advice.ModelMaxCtx > advice.ContextPriorityFirst
            && int.TryParse(ctx, NumberStyles.Integer, CultureInfo.InvariantCulture, out var atLadderTop)
            && atLadderTop >= advice.ContextPriorityFirst)
        {
            var fromKv = kv;
            (kv, var widened) = WidenContextWithSmallerCache(advice, kv);
            ctx = widened.ToString(CultureInfo.InvariantCulture);
            // What the memory holds at the new type before the model's window caps it, so a drafter
            // is taken from spare room first.
            widenedUncapped = (int)(advice.ContextPriorityFirst * KvBitsForType(fromKv) / KvBitsForType(kv));
        }
        // Temperature starts from the model maker's recommendation in the GGUF (28 Nov: Inkling 2 Mini
        // and Qwen 3.8 both say 1.0; the wizard used to always pick 0.2-0.4), else 0.3. Fidelity or
        // Stability first lowers it to 60 % for more repeatable answers. Speed does not change it.
        var baseTemp = advice.RecommendedTemperature is > 0 and <= 2 ? advice.RecommendedTemperature.Value : 0.3;
        var tempValue = fidelity == 0 || stability == 0 ? baseTemp * 0.6 : baseTemp;
        var temp = (Math.Round(tempValue / 0.05) * 0.05).ToString("0.##", CultureInfo.InvariantCulture);
        // The speculative method is NOT derived from the priority order. It used to be: Fidelity
        // first turned MTP off and Stability first swapped it for ngram-simple. Both were wrong —
        // speculative decoding is lossless (the model verifies every drafted token, so output is
        // unchanged) and draft-mtp loads and runs reliably — and the swap silently halved
        // generation speed (71 vs 135-152 tok/s on the 27B NVFP4 MTP model). That is how two
        // variants ended up with MTP Disabled in Nov 2026. The caller passes the form's current
        // choice (or the model-based guess when unset), and the preset keeps it.
        var spec = specType;
        // A drafter beside the model (DSpark for Inkling 2 Mini, 28 Nov) is faster than ngram but
        // takes graphics memory from Context, so it is chosen when Speed ranks above Context length,
        // and only in place of an ngram type or Auto (never over Disabled or MTP).
        // (12/15: drafter was left off when Speed was top priority and Context was second — the
        // condition speed < context missed the case where speed == 0 and context == 1.)
        var drafterSpec = advice.DrafterSpecType;
        if (!string.IsNullOrWhiteSpace(drafterSpec) && (speed == 0 || speed < context)
            && (string.IsNullOrWhiteSpace(spec) || spec.Equals("Auto", StringComparison.OrdinalIgnoreCase)
                || spec.StartsWith("ngram", StringComparison.OrdinalIgnoreCase)))
        {
            spec = drafterSpec;
        }

        var drafterReserveBytes = !string.IsNullOrWhiteSpace(drafterSpec) && drafterSpec.Equals(spec, StringComparison.OrdinalIgnoreCase)
            ? DrafterReserveBytes(advice.DrafterBytes)
            : 0;
        // With effort levels known for the model's template (recorded at its last load), Reasoning
        // depth's rank picks a level: first XHigh, second Medium, lower Off. Without them, On or Off.
        // The gateway sends the template's nearest level (LocalChatTemplateTraits.NearestEffort).
        var reasoning = advice.TemplateEffortLevels.Count > 0
            ? thinking == 0 ? "XHigh" : thinking == 1 ? "Medium" : "Off"
            : thinking == 0 ? "On" : "Off";
        // When YaRN extends the context past the native window, the overflow is meant to live
        // in ordinary memory. Fit-to-VRAM (KV compression to squeeze more onto the card) is
        // counterproductive there — it adds compression overhead for no benefit, since the
        // extra context is deliberately spilling to RAM.
        // For basalt models with Context as the top priority, fit is also disabled: basalt
        // handles the KV overflow to RAM natively, so squeezing more into VRAM is pointless.
        var extending = extendContextIntoRam && extendedCeiling > 0 && nativeCeiling > 0;
        var fit = extending || (advice.BasaltEngine && context == 0)
            ? "Disabled"
            : speed == 0 && !advice.PreferFitEnabled ? "Disabled" : "Enabled";
        var batch = context == 0
            ? SnapWizardBatchDown(advice.BatchSize)
            : speed == 0 && context > 1 ? ScaleWizardBatchUp(advice.BatchSize) : advice.BatchSize;
        var ubatch = DeriveUbatch(batch, advice.GpuTotalGb);
        var maxTokens = KeepHigherMaxTokens(
            reply == 0 ? 16384
            : reply == 1 ? 8192
            : reply == 2 ? 4096
            : 2048,
            currentMaxTokens);

        // YaRN rope scaling: only set when actually extending past the native window AND the
        // user has YaRN enabled. When YaRN is off, the context may still exceed the native
        // window (the overflow spills to RAM) but no rope scaling is applied, so the far
        // context relies on the model's native positional encoding only.
        string ropeScaling = "Auto";
        string ropeScale = "Auto";
        if (useYarn && extendContextIntoRam && extendedCeiling > 0 && nativeCeiling > 0)
        {
            var target = int.TryParse(ctx, NumberStyles.Integer, CultureInfo.InvariantCulture, out var c) ? c : 0;
            if (target > nativeCeiling)
            {
                var ratio = (double)target / nativeCeiling;
                double[] options = { 1.0, 1.5, 2.0, 2.5, 3.0, 4.0, 8.0 };
                string chosen = options.Length.ToString(CultureInfo.InvariantCulture); // fallback
                foreach (var opt in options)
                {
                    if (opt >= ratio - 1e-6)
                    {
                        chosen = opt.ToString(CultureInfo.InvariantCulture);
                        break;
                    }
                }

                ropeScaling = "yarn";
                ropeScale = chosen;
            }
        }

        // The drafter's memory comes out of Context: its file and buffers, plus its own KV cache,
        // which grows with Context too (c x (model + drafter KV) + fixed <= what Context had).
        // The launch gives the drafter the model's cache type (advice figure is f16), and the model's
        // KV per token is scaled from q8_0 to the chosen type.
        var drafterKvPerToken = drafterReserveBytes > 0 ? Math.Max(0, advice.DrafterKvBytesPerToken) * KvBitsForType(kv) / KvBitsForType("f16") : 0;
        var modelKvPerToken = advice.KvBytesPerToken * KvBitsForType(kv) / KvBitsForType("q8_0");
        if (drafterReserveBytes > 0 && modelKvPerToken > 0 && !extending
            && int.TryParse(ctx, NumberStyles.Integer, CultureInfo.InvariantCulture, out var beforeDrafter))
        {
            var fitted = DrafterFitContext(Math.Max(beforeDrafter, widenedUncapped), modelKvPerToken, drafterKvPerToken, drafterReserveBytes);
            ctx = Math.Min(fitted, widenedUncapped > 0 ? Math.Max(beforeDrafter, Math.Min(fitted, advice.ModelMaxCtx)) : fitted).ToString(CultureInfo.InvariantCulture);
        }

        // A learned compute buffer that grows with micro-batch x Context (28 Nov): fit both to the card.
        // For basalt models with Context as the top priority, skip this step: basalt handles the
        // KV overflow to RAM natively (it keeps the most-used entries on the card and spills the
        // rest), so the learned-compute fit would incorrectly shrink the context to what fits in
        // VRAM alone.
        var swaFullSetting = advice.SlidingWindowPattern ? "Disabled" : advice.EnableSwaFull ? "Enabled" : currentSwaFull;
        if (!(advice.BasaltEngine && context == 0))
        {
            (ctx, ubatch, batch) = FitToLearnedCompute(
                advice, ctx, ubatch, batch,
                LearnedComputeBuffer.KvKey(kv, swaFullSetting.Equals("Enabled", StringComparison.OrdinalIgnoreCase)),
                contextOutranksSpeed: context < speed,
                reserveBytes: drafterReserveBytes,
                extraKvBytesPerToken: drafterKvPerToken);
        }

        // (12 Jan: AutoTune speed/reliability/fidelity optimizations)
        // Tune threads for speed: more threads = faster on CPU, but more context switching on GPU.
        // When Speed is the top priority, use the CPU's physical core count. When Context is the
        // top priority, use fewer threads (to reduce context switching and free up CPU for KV).
        var tunedThreads = overrideThreads;
        if (string.IsNullOrWhiteSpace(tunedThreads) || tunedThreads.Equals("Auto", StringComparison.OrdinalIgnoreCase))
        {
            var physicalCores = Environment.ProcessorCount;
            tunedThreads = speed == 0
                ? physicalCores.ToString(CultureInfo.InvariantCulture)
                : context == 0
                    ? Math.Max(4, physicalCores / 2).ToString(CultureInfo.InvariantCulture)
                    : (physicalCores / 2).ToString(CultureInfo.InvariantCulture);
        }

        // Enable Flash Attention for speed when the GPU supports it and Speed is the top priority.
        // Flash Attention reduces memory bandwidth and speeds up attention computation.
        var tunedFlashAttention = advice.FlashAttention;
        if (speed == 0 && !advice.BasaltEngine)
        {
            tunedFlashAttention = "Enabled";
        }

        // Tune Cache Reuse for speed: larger cache = faster prefix reuse. When Speed is the top
        // priority, increase Cache Reuse. When Context is the top priority, decrease it (to free
        // up VRAM for KV).
        var tunedCacheReuse = "256";
        if (speed == 0)
        {
            tunedCacheReuse = "512";
        }
        else if (context == 0)
        {
            tunedCacheReuse = "128";
        }

        // Tune Reasoning Preserve for speed: when Speed is the top priority and Reasoning is not
        // the top priority, disable Reasoning Preserve (less context used).
        var tunedReasoningPreserve = "Auto";
        if (speed == 0 && thinking > 0)
        {
            tunedReasoningPreserve = "Disabled";
        }

        // MTP draft length: when Speed is the top priority and the spec type is a draft- type,
        // use a longer draft (4) to maximize speculative acceptance. But only if:
        // 1. The context wasn't already shrunk by FitToLearnedCompute (which means VRAM is tight).
        // 2. The current draft-max is "Auto" or unset (meaning it hasn't been tuned by AutoTune yet).
        // If AutoTune has already found a better value, respect it.
        var tunedDraftNMax = "Auto";
        if (speed == 0 && spec.StartsWith("draft-", StringComparison.OrdinalIgnoreCase))
        {
            // If FitToLearnedCompute already shrank the context, VRAM is tight — don't add more.
            var contextWasShrunk = int.TryParse(ctx, NumberStyles.Integer, CultureInfo.InvariantCulture, out var finalCtx)
                && int.TryParse(wizardContext.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var wizardCtx)
                && finalCtx < wizardCtx;

            // If the current draft-max is already set to a specific value (not "Auto"), respect it.
            // AutoTune may have found a better value for this machine.
            var currentIsTuned = !string.IsNullOrWhiteSpace(currentDraftNMax)
                && !currentDraftNMax.Equals("Auto", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(currentDraftNMax, NumberStyles.Integer, CultureInfo.InvariantCulture, out var currentDraft)
                && currentDraft > 0;

            tunedDraftNMax = (contextWasShrunk || currentIsTuned) ? "Auto" : "4";
        }

        // MoE expert offload: when the model is MoE and VRAM is tight, offload some experts to CPU
        // to free VRAM for context. This is llama-server only (--n-cpu-moe); Basalt manages experts
        // via mmap-experts and expert-cache instead.
        var tunedNCpuMoE = "0";
        if (advice.IsMoE && !advice.BasaltEngine)
        {
            // Check if VRAM is tight: context was shrunk, or the model file is large relative to VRAM.
            var contextWasShrunk = int.TryParse(ctx, NumberStyles.Integer, CultureInfo.InvariantCulture, out var finalCtx2)
                && int.TryParse(wizardContext.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var wizardCtx2)
                && finalCtx2 < wizardCtx2;
            var modelIsLarge = advice.ModelFileGb > advice.GpuTotalGb * 0.7; // Model takes >70% of VRAM

            if (contextWasShrunk || modelIsLarge)
            {
                // Offload a fraction of experts to CPU. For a model with N experts, offload ~25% to free VRAM.
                // Round to a reasonable value (1, 2, 4, 8, etc.).
                var expertsToOffload = Math.Max(1, advice.ExpertCount / 4);
                tunedNCpuMoE = expertsToOffload.ToString(CultureInfo.InvariantCulture);
            }
        }

        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["OverrideContext"] = ctx,
            ["LocalTemperature"] = temp,
            ["LocalKvCacheTypeK"] = kv,
            ["LocalKvCacheTypeV"] = kv,
            ["LocalFlashAttention"] = tunedFlashAttention,
            ["LocalGpuOffloadMode"] = gpuMode,
            ["OverrideThreads"] = tunedThreads,
            ["LocalThreadsBatch"] = threadsBatch,
            ["LocalChatTemplate"] = autoTemplate,
            ["LocalMultiUserMode"] = "1",
            ["AutoCompressEnabled"] = autoCompress.ToString(),
            ["GpuLayers"] = gpuLayers,
            ["OverrideMaxTokens"] = maxTokens,
            ["LocalBatchSize"] = batch,
            ["LocalUbatchSize"] = ubatch,
            ["LocalSpecType"] = spec,
            ["LocalSpecDraftNMax"] = tunedDraftNMax,
            ["LocalNCpuMoE"] = tunedNCpuMoE,
            ["LocalCacheReuse"] = tunedCacheReuse,
            ["LocalCacheRam"] = cacheRam,
            ["LocalFit"] = fit,
            // Off for a sliding-window model (28 Nov): it keeps the whole Context on every windowed
            // layer. The wizard used to only ever switch it on, so an old "Enabled" survived.
            ["LocalSwaFull"] = swaFullSetting,
            ["LocalReasoning"] = reasoning,
            ["LocalReasoningPreserve"] = tunedReasoningPreserve,
            ["LocalChatParser"] = "Jinja",
            ["LocalVisionEnabled"] = visionEnabled,
            ["LocalVisionProjectorPath"] = visionProjectorPath,
            ["LocalVisionMaxImageEdge"] = visionMaxImageEdge,
            ["LocalRopeScaling"] = ropeScaling,
            ["LocalRopeScale"] = ropeScale
        };
    }

    /// <summary>
    /// The smallest step down the cache ladder from <paramref name="kv"/> at which the model's own
    /// window fits the memory Context had at <paramref name="kv"/> (advice.ContextPriorityFirst);
    /// with none, the smallest step and the Context it fits. Never below <paramref name="kv"/>'s Context.
    /// </summary>
    public static (string Kv, int Context) WidenContextWithSmallerCache(FluxMuxRuntimeService.LocalHardwareLaunchAdvice advice, string kv)
    {
        var baseBits = KvBitsForType(kv);
        var best = (Kv: kv, Context: advice.ContextPriorityFirst);
        foreach (var type in WizardKvLadder(advice.AllowedKvCacheTypes).Where(type => KvBitsForType(type) < baseBits))
        {
            var fits = (int)(Math.Floor(advice.ContextPriorityFirst * baseBits / KvBitsForType(type) / 1024.0) * 1024);
            best = (type, Math.Min(advice.ModelMaxCtx, fits));
            if (fits >= advice.ModelMaxCtx)
            {
                break;
            }
        }

        return best.Context > advice.ContextPriorityFirst ? best : (kv, advice.ContextPriorityFirst);
    }

    /// <summary>Fixed graphics memory for a drafter: its file and 256 MiB for its buffers (its KV cache is per token).</summary>
    public static double DrafterReserveBytes(long drafterBytes)
        => drafterBytes > 0 ? drafterBytes + 256.0 * 1024 * 1024 : 0;

    /// <summary>
    /// The Context that fits in the memory <paramref name="context"/> used, once a drafter takes
    /// <paramref name="fixedBytes"/> plus <paramref name="drafterKvPerToken"/> per token; snapped down to 1,024.
    /// </summary>
    public static int DrafterFitContext(int context, double kvPerToken, double drafterKvPerToken, double fixedBytes)
    {
        var fitted = ((double)context * kvPerToken - fixedBytes) / (kvPerToken + Math.Max(0, drafterKvPerToken));
        return Math.Max(4096, (int)(Math.Floor(Math.Max(0, fitted) / 1024.0) * 1024));
    }

    /// <summary>Smallest micro-batch the fit lowers to before it lowers Context.</summary>
    public const int SmallestFitUbatch = 64;

    /// <summary>
    /// Fits Context and micro-batch to the card when llama-server's compute buffer for this model
    /// and K cache type was learned to grow with micro-batch x Context (<see cref="LearnedComputeBuffer"/>):
    /// the KV cache plus that buffer must fit the memory left after weights, overhead and Images.
    /// With Context ranked above Speed the micro-batch is halved first, down to
    /// <see cref="SmallestFitUbatch"/> (prompt reading gets slower, Context is kept), then Context is
    /// lowered; otherwise Context is lowered and the micro-batch kept. Unchanged when nothing was
    /// learned, so models whose buffer is the usual small working set are not affected.
    /// </summary>
    public static (string Context, string Ubatch, string Batch) FitToLearnedCompute(
        FluxMuxRuntimeService.LocalHardwareLaunchAdvice advice,
        string context,
        string ubatch,
        string batch,
        string kvType,
        bool contextOutranksSpeed,
        double reserveBytes = 0,
        double extraKvBytesPerToken = 0)
    {
        if (advice.LearnedComputeBytesPerUbatchToken is not { Count: > 0 } learned
            || !learned.TryGetValue((kvType ?? string.Empty).Trim().ToLowerInvariant(), out var computePerUbatchToken)
            || computePerUbatchToken <= 0
            || advice.KvComputeBudgetGb <= 0
            || !int.TryParse(context, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ctx)
            || !int.TryParse(ubatch, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ub))
        {
            return (context, ubatch, batch);
        }

        var q8 = KvBytesPerTokenForType("q8_0");
        var kvTypeOnly = (kvType ?? "q8_0").Split('+')[0];
        var kvPerToken = advice.KvBytesPerToken * (q8 > 0 ? KvBytesPerTokenForType(kvTypeOnly) / q8 : 1.0) + Math.Max(0, extraKvBytesPerToken);
        // The same margin the advice keeps when it sizes Context from leftover memory.
        var budget = Math.Max(0, advice.KvComputeBudgetGb * 1073741824.0 - reserveBytes) * 0.92;
        bool Fits(int c, int u) => (double)c * (kvPerToken + computePerUbatchToken * u) <= budget;
        if (Fits(ctx, ub))
        {
            return (context, ubatch, batch);
        }

        // Always try halving the micro-batch first before reducing the context, regardless of
        // priority order. Context reduction is far more impactful on the user's experience than
        // micro-batch reduction (which only slows prompt reading). (12/15: context was reduced
        // from 262K to 32K when Speed was first and Context was second, because the micro-batch
        // was only halved when contextOutranksSpeed was true.)
        while (ub > SmallestFitUbatch && !Fits(ctx, ub))
        {
            ub = Math.Max(SmallestFitUbatch, ub / 2);
        }

        if (!Fits(ctx, ub))
        {
            ctx = Math.Max(4096, LearnedComputeBuffer.FittingContext(budget, kvPerToken, computePerUbatchToken, ub));
        }

        var newBatch = int.TryParse(batch, NumberStyles.Integer, CultureInfo.InvariantCulture, out var b) && b >= ub ? batch : ub.ToString(CultureInfo.InvariantCulture);
        return (ctx.ToString(CultureInfo.InvariantCulture), ub.ToString(CultureInfo.InvariantCulture), newBatch);
    }

    /// <summary>
    /// Maps the "Max YaRN context" option to a target context. Auto returns a large value
    /// (so the RAM bound is the limiting factor); the fixed options return their token counts.
    /// </summary>
    public static int YarnTargetFromOption(string option, int nativeCeiling)
    {
        int target = (option ?? string.Empty).Trim().ToUpperInvariant() switch
        {
            "256K" => 256 * 1024,
            "384K" => 384 * 1024,
            "512K" => 512 * 1024,
            "768K" => 768 * 1024,
            "1M" => 1024 * 1024,
            _ => int.MaxValue // Auto: let the RAM bound decide
        };
        return Math.Max(target, nativeCeiling);
    }

    /// <summary>
    /// Computes the largest "safe" YaRN extension target for the given hardware. A target is
    /// "safe" when it fits within the RAM-bounded ceiling AND the RAM overflow is smaller than
    /// the VRAM-resident portion (so most of the context runs at the faster VRAM speed). This is
    /// the target that "Auto" should default to, so the user gets a reasonable extension without
    /// running mostly in slow RAM. Returns the RAM-bounded ceiling if no fixed target is safe.
    /// </summary>
    public static int LargestSafeYarnTarget(
        FluxMuxRuntimeService.LocalHardwareLaunchAdvice advice,
        int nativeCeiling,
        long? effectiveKvBytesPerToken = null)
    {
        int ramBounded = RamBoundedYarnCeiling(advice, nativeCeiling, effectiveKvBytesPerToken);
        int vramWindow = Math.Max(nativeCeiling, advice.ContextPriorityFirst);

        var fixedTargets = new[] { 256 * 1024, 384 * 1024, 512 * 1024, 768 * 1024, 1024 * 1024 };
        int largestSafe = ramBounded; // fallback: absolute maximum

        foreach (int tokens in fixedTargets)
        {
            if (tokens <= nativeCeiling)
            {
                continue;
            }
            int vramPortion = Math.Min(tokens, vramWindow);
            int ramPortion = Math.Max(0, tokens - vramWindow);
            bool isSafe = tokens <= ramBounded && ramPortion < vramPortion;
            if (isSafe)
            {
                largestSafe = tokens;
            }
        }

        return largestSafe;
    }

    /// <summary>
    /// True when "Extend context into RAM" is ticked but the Context fits the model's native window,
    /// so extending adds nothing (27 Nov): a variant made from a YaRN profile kept the tick after its
    /// Context was lowered to 151,232 on a 262,144-token model, and it looked as if editing had
    /// ticked it. False when the native window is unknown.
    /// </summary>
    public static bool YarnAddsNothing(bool extendContextIntoRam, int context, int modelNativeContext)
        => extendContextIntoRam && modelNativeContext > 0 && context > 0 && context <= modelNativeContext;

    /// <summary>
    /// Determines whether YaRN extension is actually useful given the priority order and hardware.
    /// Returns false when:
    ///   1. The priority order means the context target would be small (e.g., Speed is top priority),
    ///      so extending the context would contradict the user's explicit priority choice.
    ///   2. The VRAM can already hold the desired context natively (no overflow needed), so YaRN
    ///      adds nothing.
    /// When true, the second return value is the recommended extension target (capped at what RAM
    /// can hold). When false, the second return value is 0.
    /// </summary>
    public static (bool IsUseful, int RecommendedTarget) EvaluateYarnUsefulness(
        IReadOnlyList<string> resolvedOrder,
        FluxMuxRuntimeService.LocalHardwareLaunchAdvice advice,
        bool extendContextIntoRam,
        string yarnMaxContext,
        long? effectiveKvBytesPerToken = null)
    {
        if (!extendContextIntoRam || advice.ModelMaxCtx <= 0)
        {
            return (false, 0);
        }

        int Rank(string name)
        {
            for (var i = 0; i < resolvedOrder.Count; i++)
            {
                if (resolvedOrder[i].Equals(name, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
            return resolvedOrder.Count;
        }

        var speed = Rank("Speed");
        var context = Rank("Context length");
        var nativeCeiling = advice.ModelMaxCtx;

        // If Speed is the top priority, the user explicitly wants fast responses, not a huge
        // context. Extending the context would contradict this choice.
        if (speed == 0)
        {
            return (false, 0);
        }

        // If Context length is not a top priority (rank 0 or 1), the user doesn't want a huge
        // context. Extending the context would contradict this choice.
        if (context > 1)
        {
            return (false, 0);
        }

        // Compute the RAM-bounded ceiling.
        int ramBounded = RamBoundedYarnCeiling(advice, nativeCeiling, effectiveKvBytesPerToken);
        int userTarget;
        if ((yarnMaxContext ?? string.Empty).Trim().ToUpperInvariant() == "AUTO")
        {
            // When "Auto" is selected, do NOT auto-enable YaRN. The default profile should
            // have YaRN OFF and a conservative hardware-supported context. YaRN should only
            // be enabled when the user explicitly opts in by setting a specific YaRN max
            // context value. This ensures the default profile is a reliable baseline that
            // can then be performance-enhanced via copies.
            return (false, 0);
        }
        else
        {
            userTarget = YarnTargetFromOption(yarnMaxContext, nativeCeiling);
        }
        int yarnPracticalCeiling = 1048576;
        int extendedCeiling = Math.Min(userTarget, Math.Min(ramBounded, yarnPracticalCeiling));

        // If the extended ceiling is not greater than the native window, YaRN adds nothing.
        if (extendedCeiling <= nativeCeiling)
        {
            return (false, 0);
        }

        // If the VRAM can already hold the desired context natively (no overflow needed), YaRN
        // adds nothing. The VRAM-resident window is ContextPriorityFirst.
        int vramWindow = Math.Max(nativeCeiling, advice.ContextPriorityFirst);
        if (extendedCeiling <= vramWindow)
        {
            return (false, 0);
        }

        // MoE models often have a small ContextLength in their GGUF metadata but can run
        // with much larger contexts without YaRN. Only enable YaRN for MoE models when
        // the requested context is significantly larger than the native context (>= 2x),
        // not just slightly larger.
        if (advice.IsMoE && nativeCeiling > 0 && extendedCeiling > nativeCeiling && extendedCeiling < nativeCeiling * 2)
        {
            // For MoE models, treat the native context as "large enough" if the requested
            // context is less than 2x the native context. This prevents YaRN from being
            // auto-enabled for MoE models that can handle the requested context without it.
            return (false, 0);
        }

        return (true, extendedCeiling);
    }

    /// <summary>
    /// Computes how far YaRN can extend the context given the available RAM. The overflow
    /// (context above the VRAM-resident window) lives in system RAM, so the target is bounded
    /// by how many tokens of KV fit in the available RAM. A conservative reserve is subtracted
    /// to leave headroom for the OS and other processes.
    /// </summary>
    public static int RamBoundedYarnCeiling(FluxMuxRuntimeService.LocalHardwareLaunchAdvice advice, int nativeCeiling, long? effectiveKvBytesPerToken = null)
    {
        double totalRamGb = advice.TotalRamGb;
        if (totalRamGb <= 0.0)
        {
            // No RAM info: fall back to a modest 2x extension.
            return nativeCeiling * 2;
        }

        // Conservative reserve: 8 GB for the OS + other processes (or 25% of total, whichever is smaller).
        // This leaves more room for the KV cache overflow when extending context into RAM.
        double reserveGb = Math.Min(8.0, totalRamGb * 0.25);
        double availableGb = Math.Max(0.0, totalRamGb - reserveGb);

        // Use the effective KV bytes per token if provided (from the profile's actual KV type,
        // adjusted for hybrid-KV and Flash Attention); otherwise fall back to the advice default.
        long kvBytesPerToken = effectiveKvBytesPerToken ?? Math.Max(1L, advice.KvBytesPerToken);
        double availableBytes = availableGb * 1073741824.0;
        int overflowTokens = (int)(availableBytes / kvBytesPerToken);

        // The VRAM-resident window is ContextPriorityFirst (what fits on the card).
        int vramWindow = Math.Max(nativeCeiling, advice.ContextPriorityFirst);
        int ceiling = vramWindow + overflowTokens;

        // Snap down to a clean 1024 boundary.
        ceiling = (int)(Math.Floor(ceiling / 1024.0) * 1024.0);
        return Math.Max(ceiling, nativeCeiling);
    }

    /// <summary>
    /// The "effective useful ceiling" for a YaRN extension: the context length beyond which the
    /// extension stops paying for itself. Two penalties kick in as the target grows past the
    /// model's native window:
    ///   1. RoPE extrapolation degrades. Past ~4x the native window the positional encoding is
    ///      heavily interpolated (not native), so retrieval quality on far context drops off.
    ///   2. KV fidelity degrades. If the best KV type that still fits is coarser than q8_0, the
    ///      far tokens are quantised harder and the model "remembers the topic but loses the
    ///      details".
    /// Returns the smaller of the two ceilings (or 0 when no meaningful bound applies). This is a
    /// warning heuristic, not a hard limit — the RAM/1M ceilings still allow going further.
    /// </summary>
    public static int EffectiveUsefulCeiling(int nativeCeiling, string bestFittingKvType)
    {
        if (nativeCeiling <= 0)
        {
            return 0;
        }

        // RoPE extrapolation bound: 4x the native window.
        int ropeBound = nativeCeiling * 4;

        // KV fidelity bound: if the best fitting type is already below the q8_0 floor, the far
        // context is quantised harder, so treat 2x native as the useful ceiling.
        int kvBound = IsBelowMinimumKvCacheType(bestFittingKvType) ? nativeCeiling * 2 : int.MaxValue;

        return Math.Min(ropeBound, kvBound);
    }

    /// <summary>
    /// Maps a KV cache type to its bytes-per-token (K+V combined).
    /// </summary>
    /// <summary>
    /// Bits per stored value for each llama.cpp cache type (28 Nov): q4_0 4.5, q4_1 5, q5_0 5.5,
    /// q5_1 6, q8_0 8.5, f16/bf16 16. The old table put q4_0 at 38 % of q8_0 (it is 53 %) and
    /// listed q6_k, which llama-server does not accept as a cache type.
    /// </summary>
    public static double KvBitsForType(string? kvType) => (kvType ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "q4_0" or "iq4_nl" => 4.5,
        "q4_1" => 5.0,
        "q5_0" => 5.5,
        "q5_1" => 6.0,
        "q8_0" => 8.5,
        "f8_e4m3" => 8.0,
        "f32" => 32.0,
        _ => 16.0 // f16, bf16
    };

    /// <summary>Generic KV bytes per token (K + V) for a cache type, scaled from 128 KiB per side at q8_0.</summary>
    public static double KvBytesPerTokenForType(string kvType)
        => 128 * 1024d * KvBitsForType(kvType) / KvBitsForType("q8_0") * 2;

    /// <summary>
    /// The cache types the wizard, YaRN fit and AutoTune pick from, best first: q8_0 then q4_0,
    /// those this llama-server build accepts (<paramref name="allowed"/>; all when unknown). They
    /// are the quantized types every CUDA build runs with Flash Attention; q5/q4_1 need a build
    /// with all FA quant kernels, so they stay manual choices.
    /// </summary>
    public static IReadOnlyList<string> WizardKvLadder(IReadOnlyCollection<string>? allowed)
    {
        string[] ladder = ["q8_0", "q4_0"];
        var usable = allowed is { Count: > 0 }
            ? ladder.Where(type => allowed.Contains(type, StringComparer.OrdinalIgnoreCase)).ToArray()
            : ladder;
        return usable.Length > 0 ? usable : ladder;
    }

    /// <summary>
    /// Estimates the KV cache size in GB for a given context length and KV type.
    /// </summary>
    public static double EstimateKvCacheGb(int contextTokens, string kvType)
    {
        if (contextTokens <= 0)
        {
            return 0.0;
        }

        double bytesPerToken = KvBytesPerTokenForType(kvType);
        double totalBytes = contextTokens * bytesPerToken;
        return totalBytes / 1073741824.0; // to GB
    }

    /// <summary>
    /// Estimates the KV cache size in GB for a given context length, using an explicit
    /// bytes-per-token value (e.g. the effective KV bytes per token that accounts for
    /// hybrid-KV and Flash Attention). Use this when the bytes-per-token has already been
    /// adjusted for the model's characteristics, rather than deriving it from the KV type.
    /// </summary>
    public static double EstimateKvCacheGb(int contextTokens, double bytesPerToken)
    {
        if (contextTokens <= 0 || bytesPerToken <= 0)
        {
            return 0.0;
        }

        double totalBytes = contextTokens * bytesPerToken;
        return totalBytes / 1073741824.0; // to GB
    }

    /// <summary>
    /// Returns true when <paramref name="kvType"/> is coarser than <see cref="MinimumKvCacheType"/> (q8_0).
    /// Unknown or empty values are treated as below the floor so callers raise them to q8_0.
    /// </summary>
    public static bool IsBelowMinimumKvCacheType(string? kvType)
    {
        var text = (kvType ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(text)
            || text.Equals("Auto", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return text.ToLowerInvariant() switch
        {
            "f16" or "f32" or "bf16" or "q8_0" or "q8_1" or "q8_k" => false,
            _ => true
        };
    }

    /// <summary>
    /// True when the q8_0 KV minimum should apply: Fidelity ranks above Context length. Lower
    /// precision KV is a real trade — roughly twice the Context in the same VRAM, weaker recall
    /// of earlier turns — and when the operator ranks Context length higher, maximum Context is
    /// the point. The minimum used to apply to every order, which undid the YaRN-fit choice of
    /// q5/q4 for Context-first profiles.
    /// </summary>
    public static bool KvMinimumApplies(IReadOnlyList<string> resolvedOrder)
    {
        int Rank(string name)
        {
            for (var i = 0; i < resolvedOrder.Count; i++)
            {
                if (resolvedOrder[i].Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }

            return int.MaxValue;
        }

        return Rank("Fidelity") < Rank("Context length");
    }

    /// <summary>
    /// <see cref="ClampKvCacheTypeAtOrAboveMinimum"/> when <see cref="KvMinimumApplies"/>; otherwise
    /// the type is kept as chosen (blank falls back to the minimum).
    /// </summary>
    public static string ClampKvCacheTypeForPriorities(string? kvType, IReadOnlyList<string> resolvedOrder)
        => KvMinimumApplies(resolvedOrder) || string.IsNullOrWhiteSpace(kvType)
            ? ClampKvCacheTypeAtOrAboveMinimum(kvType)
            : kvType.Trim();

    public static string ClampKvCacheTypeAtOrAboveMinimum(string? kvType)
        => IsBelowMinimumKvCacheType(kvType) ? MinimumKvCacheType : kvType!.Trim();

    /// <summary>
    /// Picks the best KV cache type for a YaRN-extended context. When the context target
    /// exceeds what fits in VRAM with q8_0, a lower quantization (q6_k, q5_0, q4_0) is chosen
    /// so that more of the KV cache stays in VRAM, avoiding the 10-20x slowdown of RAM spill.
    /// Returns q8_0 when the context fits in VRAM with q8_0 (no spill, no need to degrade).
    /// </summary>
    public static string PickKvTypeForYarnFit(
        FluxMuxRuntimeService.LocalHardwareLaunchAdvice advice,
        int contextTokens,
        bool extendContextIntoRam,
        long? effectiveKvBytesPerToken = null)
    {
        if (!extendContextIntoRam || contextTokens <= 0 || advice.GpuTotalGb <= 0.0)
        {
            return MinimumKvCacheType;
        }

        // Estimate how much VRAM is available for the KV cache.
        double overheadGb = Math.Max(0.7, 0.45 + advice.GpuTotalGb * 0.035 + Math.Max(0.0, advice.ModelFileGb) * 0.02);
        double kvVramGb = Math.Max(0.0, advice.GpuTotalGb - advice.ModelFileGb - overheadGb);

        // Use the effective (hybrid-aware, Flash-Attention-aware) bytes-per-token when
        // provided. This is critical: for hybrid-KV models (e.g. Qwen3.8) the effective
        // bytes/token is ~38% of the raw value, and Flash Attention reduces it further.
        // Without this adjustment, q8_0 appears to "fit" in VRAM when it actually doesn't,
        // and the auto-pick never degrades to q4_0/q5_0.
        double effectiveScale = 1.0;
        if (effectiveKvBytesPerToken is > 0)
        {
            double rawQ8 = KvBytesPerTokenForType("q8_0");
            effectiveScale = (double)effectiveKvBytesPerToken.Value / rawQ8;
        }

        // The ladder, best first; the first whose KV cache fits in VRAM, else the smallest to
        // keep the RAM spill down.
        var ladder = WizardKvLadder(advice.AllowedKvCacheTypes);
        foreach (var type in ladder)
        {
            double kvGb = contextTokens * KvBytesPerTokenForType(type) * effectiveScale / 1073741824.0;
            if (kvGb <= kvVramGb)
            {
                return type;
            }
        }

        return ladder[^1];
    }

    public static string KeepHigherInteger(int wizardValue, string? currentValue)
    {
        if (int.TryParse(currentValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var current)
            && current > wizardValue)
        {
            return current.ToString(CultureInfo.InvariantCulture);
        }

        return wizardValue.ToString(CultureInfo.InvariantCulture);
    }

    public static string KeepHigherMaxTokens(int wizardMaxTokens, string? currentMaxTokens)
        => KeepHigherInteger(wizardMaxTokens, currentMaxTokens);

    /// <summary>
    /// Keeps a working hand-set Context above the wizard pick, but not the editor max
    /// and not a text-only window after Images was turned on.
    /// <paramref name="adviceCeiling"/> is Context-first when Images are on; 0 means no Images cap.
    /// </summary>
    public static string KeepHandTunedContext(int wizardValue, string? currentValue, int adviceCeiling = 0, int maxContextWindow = 0, bool contextIsTopPriority = false)
    {
        if (!int.TryParse(currentValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var current)
            || current <= 0)
        {
            return wizardValue.ToString(CultureInfo.InvariantCulture);
        }

        var cap = maxContextWindow > 0 ? maxContextWindow : DeepSeekHarnessSetup.MaxLocalContextWindow;
        if (current >= cap)
        {
            return wizardValue.ToString(CultureInfo.InvariantCulture);
        }

        // When Context length is the top priority, the wizard already chose the maximum context
        // the hardware can support. Clamping it down to adviceCeiling (which is the context that
        // fits in VRAM at the current KV cache type) contradicts the user's explicit priority —
        // they asked for the most context, not the most context that fits in VRAM alone.
        // (12 Jan: user set Context as top priority, AutoTune dropped it from 262k to 212k
        // because adviceCeiling was 212k, even though the model's native window is 262k.)
        if (!contextIsTopPriority && adviceCeiling > 0 && current > adviceCeiling)
        {
            current = adviceCeiling;
        }

        return KeepHigherInteger(wizardValue, current.ToString(CultureInfo.InvariantCulture));
    }

    public static void PreserveHandTunedReplySettings(
        IDictionary<string, string> settings,
        IReadOnlyDictionary<string, string> current,
        int contextCeiling = 0,
        bool contextIsConstrained = false)
    {
        if (current.TryGetValue("OverrideMaxTokens", out var currentMax)
            && settings.TryGetValue("OverrideMaxTokens", out var wizardMax)
            && int.TryParse(wizardMax, NumberStyles.Integer, CultureInfo.InvariantCulture, out var wizard))
        {
            settings["OverrideMaxTokens"] = KeepHigherInteger(wizard, currentMax);
        }

        if (current.TryGetValue("OverrideContext", out var currentContext)
            && settings.TryGetValue("OverrideContext", out var wizardContext)
            && int.TryParse(wizardContext, NumberStyles.Integer, CultureInfo.InvariantCulture, out var wizardCtx))
        {
            // When the context is constrained, preserve the wizard's value (the constraint)
            // instead of comparing with the current value and keeping the higher one.
            settings["OverrideContext"] = contextIsConstrained
                ? wizardContext
                : KeepHandTunedContext(wizardCtx, currentContext, contextCeiling);
        }

        KeepIfPresent(settings, current, "LocalTemperature");
        KeepIfPresent(settings, current, "LocalReasoning");
        KeepIfPresent(settings, current, "LocalChatTemplate");
        KeepIfPresent(settings, current, "LocalChatParser");
        KeepIfPresent(settings, current, "AutoCompressEnabled");
        KeepIfPresent(settings, current, "LocalVisionEnabled");
        KeepIfPresent(settings, current, "LocalVisionProjectorPath");
        KeepIfPresent(settings, current, "LocalVisionMaxImageEdge");
        KeepIfPresent(settings, current, "LocalMultiGpuMode");
        KeepIfPresent(settings, current, "LocalSplitMode");
        KeepIfPresent(settings, current, "LocalMainGpu");
        KeepIfPresent(settings, current, "LocalTensorSplit");
    }

    private static void KeepIfPresent(
        IDictionary<string, string> settings,
        IReadOnlyDictionary<string, string> current,
        string key)
    {
        if (current.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value))
        {
            settings[key] = value;
        }
    }

    public static string SnapWizardBatchDown(string value)
    {
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) || parsed <= 64)
        {
            return value;
        }

        return Math.Max(64, parsed / 2).ToString(CultureInfo.InvariantCulture);
    }

    public static string ScaleWizardBatchUp(string value)
    {
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return value;
        }

        return Math.Min(2048, parsed * 2).ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Micro-batch (-ub) for a Batch size (-b): the batch itself, capped at
    /// <see cref="MaxUbatch"/>. It used to be batch ÷ 4 (1024 → 256), which was measured on the
    /// RTX 5090 with the 27B NVFP4 MTP model (Images on, Context 163840, ~16.7K-token prompt) to
    /// read prompts ~30% slower than it could: ub256 3,937 tok/s, ub512 5,196, ub1024 5,577,
    /// ub2048 5,557 — no gain past 1024 — for +0.7 GiB VRAM at 1024 and no change to generation
    /// speed or reply quality. Cards much smaller than 32 GB are untested; Fit VRAM still
    /// shrinks Context if the larger compute buffer does not fit.
    /// </summary>
    public static string DeriveUbatch(string batch, double gpuTotalGb = 0)
    {
        var cap = UbatchCapForGpu(gpuTotalGb);
        if (!int.TryParse(batch, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return Math.Min(512, cap).ToString(CultureInfo.InvariantCulture);
        }

        return Math.Clamp(parsed, 64, cap).ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Largest micro-batch AutoTune proposes; 2048 measured no faster than 1024.</summary>
    public const int MaxUbatch = 1024;

    /// <summary>
    /// Micro-batch ceiling by GPU size. 1024 was measured only on a 32 GB card (+0.7 GiB VRAM
    /// over 256); smaller cards have less room for the larger compute buffer, so the rule steps
    /// down until Speed AutoTune measures that machine: ≥ 24 GB → 1024, ≥ 12 GB → 512, else 256
    /// (the old batch ÷ 4 value for the usual batch 1024). Unknown VRAM (0) is treated as small.
    /// </summary>
    public static int UbatchCapForGpu(double gpuTotalGb) => gpuTotalGb switch
    {
        >= 24 => MaxUbatch,
        >= 12 => 512,
        _ => 256,
    };
}
