using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace FluxMux.Avalonia.Services;

/// <summary>
/// What a model's measured generation and prompt-reading speeds were, learned from AutoTune runs
/// (12/15). This lets AutoTune give honest cross-model advice: when tuning model A, it can cite a
/// real, recently-measured speed for another model the user has on the same card, instead of a
/// guess. A speed is keyed by the model file's name and size (a re-download or another quant starts
/// fresh) and tied to the engine build that showed it (<see cref="EngineBuild"/>): a speed measured
/// on an older basalt/llama-server build is not cited for a newer one, since engine updates change
/// performance. A speed is only recorded from a controlled AutoTune probe (a fixed-length reply),
/// not from chat gen-stats, so the numbers are comparable across models.
/// </summary>
public static class LearnedModelSpeed
{
    /// <summary>
    /// Identifies an engine build by its executable's size and last-write time; empty when the file
    /// cannot be read. Mirrors <see cref="LearnedComputeBuffer.ServerBuild"/> so a speed is only
    /// cited for the same engine build that measured it.
    /// </summary>
    public static string EngineBuild(string? enginePath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(enginePath) || !File.Exists(enginePath))
            {
                return string.Empty;
            }

            var info = new FileInfo(enginePath);
            return info.Length.ToString(CultureInfo.InvariantCulture) + "@" + info.LastWriteTimeUtc.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// The key a speed is learned under: the model file's name and size (a re-download or another
    /// quant starts fresh). Unlike the compute buffer, speed is not split by KV cache type — the
    /// AutoTune probe runs at the profile's own settings, and the advice only needs a per-model
    /// representative number.
    /// </summary>
    public static string KeyFor(string modelPath)
    {
        string file;
        try
        {
            var info = new FileInfo(modelPath);
            file = info.Name + "|" + (info.Exists ? info.Length.ToString(CultureInfo.InvariantCulture) : "?");
        }
        catch
        {
            file = Path.GetFileName(modelPath) + "|?";
        }

        return file;
    }

    /// <summary>
    /// Records a measured speed in <paramref name="store"/> (a JSON object keyed by <see cref="KeyFor"/>).
    /// Returns true when the store changed.
    /// </summary>
    public static bool Record(JsonObject store, string modelPath, double generationTps, double? promptTps, string engineBuild, DateTime nowUtc)
    {
        if (generationTps <= 0)
        {
            return false;
        }

        var key = KeyFor(modelPath);
        store[key] = new JsonObject
        {
            ["generationTps"] = Math.Round(generationTps, 1),
            ["promptTps"] = promptTps is double p && p > 0 ? Math.Round(p, 1) : JsonValue.Create(0.0),
            ["engineBuild"] = engineBuild,
            ["updatedUtc"] = nowUtc.ToString("o", CultureInfo.InvariantCulture),
        };
        return true;
    }

    /// <summary>
    /// The last measured generation speed for <paramref name="modelPath"/> on engine build
    /// <paramref name="engineBuild"/>, or 0 when there is no same-build record. A record saved
    /// without a build is from before builds were recorded and is not cited.
    /// </summary>
    public static double GenerationTps(JsonObject? store, string modelPath, string engineBuild = "")
        => store?[KeyFor(modelPath)] is JsonObject entry && SameBuild(entry, engineBuild)
           && entry["generationTps"] is JsonValue value && value.TryGetValue<double>(out var tps) && tps > 0 ? tps : 0;

    /// <summary>A speed applies only to the build that measured it; one saved without a build is from before builds were recorded.</summary>
    private static bool SameBuild(JsonNode? entry, string engineBuild)
        => (entry?["engineBuild"]?.ToString() ?? string.Empty).Equals(engineBuild ?? string.Empty, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Every model with a same-build measured speed, keyed by model file name, with its generation
    /// tok/s. Used to find a faster alternative model to cite in advice.
    /// </summary>
    public static System.Collections.Generic.Dictionary<string, double> AllModels(JsonObject? store, string engineBuild = "")
    {
        var result = new System.Collections.Generic.Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (store is null)
        {
            return result;
        }

        foreach (var (key, node) in store)
        {
            if (SameBuild(node, engineBuild)
                && node?["generationTps"] is JsonValue value && value.TryGetValue<double>(out var tps) && tps > 0)
            {
                // The key is "name|size"; the advice only needs the file name.
                var name = key.Contains('|') ? key[..key.IndexOf('|')] : key;
                result[name] = tps;
            }
        }

        return result;
    }
}