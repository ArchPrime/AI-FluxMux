using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace FluxMux.Avalonia.Services;

/// <summary>
/// Stores and caches measured performance curves for models across context depths.
/// A curve is a series of (context_depth, tg_tps, vram_gb, ram_gb) data points measured
/// by the calibration sweep (bench_overlay.py). This enables the multi-model overlay chart
/// and predictive warnings about context-switch performance.
/// </summary>
public static class LearnedModelCurve
{
    /// <summary>
    /// A single data point in a model's performance curve.
    /// </summary>
    public readonly record struct CurvePoint(
        int ContextDepth,
        double TgTps,
        double VramUsedGb,
        double RamUsedGb,
        double PpTps,
        long TtftMs);

    /// <summary>
    /// A complete performance curve for a model.
    /// </summary>
    public readonly record struct ModelCurve(
        string ModelPath,
        string EngineBuild,
        DateTime MeasuredUtc,
        int ContextLimit,
        IReadOnlyList<CurvePoint> Points);

    /// <summary>
    /// The key a curve is learned under: the model file's name and size (a re-download or
    /// another quant starts fresh). Unlike the compute buffer, speed is not split by KV cache
    /// type — the calibration sweep runs at the profile's own settings, and the advice only
    /// needs a per-model representative curve.
    /// </summary>
    public static string KeyFor(string modelPath)
    {
        try
        {
            var info = new FileInfo(modelPath);
            return info.Name + "|" + (info.Exists ? info.Length.ToString(CultureInfo.InvariantCulture) : "?");
        }
        catch
        {
            return Path.GetFileName(modelPath) + "|?";
        }
    }

    /// <summary>
    /// Records a measured curve in <paramref name="store"/> (a JSON object keyed by <see cref="KeyFor"/>).
    /// Returns true when the store changed.
    /// </summary>
    public static bool Record(JsonObject store, string modelPath, string engineBuild, IReadOnlyList<CurvePoint> points, DateTime nowUtc, int contextLimit = 0)
    {
        if (points.Count == 0)
        {
            return false;
        }

        var key = KeyFor(modelPath);
        var pointsArray = new JsonArray();
        foreach (var point in points)
        {
            pointsArray.Add(new JsonObject
            {
                ["depth"] = point.ContextDepth,
                ["tgTps"] = Math.Round(point.TgTps, 1),
                ["vramGb"] = Math.Round(point.VramUsedGb, 2),
                ["ramGb"] = Math.Round(point.RamUsedGb, 2),
                ["ppTps"] = Math.Round(point.PpTps, 1),
                ["ttftMs"] = point.TtftMs,
            });
        }

        store[key] = new JsonObject
        {
            ["engineBuild"] = engineBuild,
            ["measuredUtc"] = nowUtc.ToString("o", CultureInfo.InvariantCulture),
            ["contextLimit"] = contextLimit,
            ["points"] = pointsArray,
        };
        return true;
    }
    /// <summary>
    /// The last measured curve for <paramref name="modelPath"/> on engine build
    /// <paramref name="engineBuild"/>, or null when there is no same-build record.
    /// </summary>
    public static ModelCurve? GetCurve(JsonObject? store, string modelPath, string engineBuild = "")
    {
        if (store?[KeyFor(modelPath)] is not JsonObject entry)
        {
            return null;
        }

        // A curve applies only to the build that measured it; one saved without a build is from
        // before builds were recorded.
        if ((entry["engineBuild"]?.ToString() ?? string.Empty).Equals(engineBuild ?? string.Empty, StringComparison.OrdinalIgnoreCase) == false)
        {
            return null;
        }

        if (entry["points"] is not JsonArray pointsArray)
        {
            return null;
        }

        var points = new List<CurvePoint>();
        foreach (var pointNode in pointsArray)
        {
            if (pointNode is JsonObject pointObj
                && pointObj["depth"] is JsonValue depthValue && depthValue.TryGetValue<int>(out var depth)
                && pointObj["tgTps"] is JsonValue tgValue && tgValue.TryGetValue<double>(out var tgTps))
            {
                points.Add(new CurvePoint(
                    depth,
                    tgTps,
                    pointObj["vramGb"] is JsonValue vramValue && vramValue.TryGetValue<double>(out var vram) ? vram : 0,
                    pointObj["ramGb"] is JsonValue ramValue && ramValue.TryGetValue<double>(out var ram) ? ram : 0,
                    pointObj["ppTps"] is JsonValue ppValue && ppValue.TryGetValue<double>(out var pp) ? pp : 0,
                    pointObj["ttftMs"] is JsonValue ttftValue && ttftValue.TryGetValue<long>(out var ttft) ? ttft : 0));
            }
        }

        if (points.Count == 0)
        {
            return null;
        }

        return new ModelCurve(
            modelPath,
            engineBuild,
            entry["measuredUtc"] is JsonValue dateValue && dateValue.TryGetValue<DateTime>(out var date) ? date : DateTime.MinValue,
            entry["contextLimit"] is JsonValue limitValue && limitValue.TryGetValue<int>(out var limit) ? limit : 0,
            points);
    }

    /// <summary>
    /// Every model with a same-engine-build measured curve, keyed by model file name.
    /// Used to find a faster alternative model to cite in advice.
    /// </summary>
    public static Dictionary<string, ModelCurve> AllCurves(JsonObject? store, string engineBuild = "")
    {
        var result = new Dictionary<string, ModelCurve>(StringComparer.OrdinalIgnoreCase);
        if (store is null)
        {
            return result;
        }

        foreach (var (key, node) in store)
        {
            if (node is JsonObject entry
                && (entry["engineBuild"]?.ToString() ?? string.Empty).Equals(engineBuild ?? string.Empty, StringComparison.OrdinalIgnoreCase)
                && entry["points"] is JsonArray pointsArray)
            {
                // The key is "name|size"; the advice only needs the file name.
                var name = key.Contains('|') ? key[..key.IndexOf('|')] : key;

                // Parse points directly from the entry (not via GetCurve, which would
                // re-derive the key from a file path and fail for name-only lookups).
                var points = new List<CurvePoint>();
                foreach (var pointNode in pointsArray)
                {
                    if (pointNode is JsonObject pointObj
                        && pointObj["depth"] is JsonValue depthValue && depthValue.TryGetValue<int>(out var depth)
                        && pointObj["tgTps"] is JsonValue tgValue && tgValue.TryGetValue<double>(out var tgTps))
                    {
                        points.Add(new CurvePoint(
                            depth,
                            tgTps,
                            pointObj["vramGb"] is JsonValue vramValue && vramValue.TryGetValue<double>(out var vram) ? vram : 0,
                            pointObj["ramGb"] is JsonValue ramValue && ramValue.TryGetValue<double>(out var ram) ? ram : 0,
                            pointObj["ppTps"] is JsonValue ppValue && ppValue.TryGetValue<double>(out var pp) ? pp : 0,
                            pointObj["ttftMs"] is JsonValue ttftValue && ttftValue.TryGetValue<long>(out var ttft) ? ttft : 0));
                    }
                }

                if (points.Count > 0)
                {
                    result[name] = new ModelCurve(
                        name,
                        engineBuild,
                        entry["measuredUtc"] is JsonValue dateValue && dateValue.TryGetValue<DateTime>(out var date) ? date : DateTime.MinValue,
                        entry["contextLimit"] is JsonValue limitValue && limitValue.TryGetValue<int>(out var limit) ? limit : 0,
                        points);
                }
            }
        }

        return result;
    }
}