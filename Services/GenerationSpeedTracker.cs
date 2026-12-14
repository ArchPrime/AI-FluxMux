using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;

namespace FluxMux.Avalonia.Services;

public sealed record GenerationSpeedSnapshot(
    bool Active,
    string RouteKind,
    double TokensPerSecond,
    int CompletionTokens,
    string DisplayText,
    DateTimeOffset UpdatedUtc,
    double TtftSeconds = 0.0);

/// <summary>
/// Tracks reply generation speed from gateway chat responses. Disabled by default in UI until the operator turns it on.
/// </summary>
public sealed class GenerationSpeedTracker
{
    private readonly object _gate = new();
    private bool _enabled;
    private bool _active;
    private string _routeKind = string.Empty;
    private DateTimeOffset _turnStartUtc;
    private DateTimeOffset _firstTokenUtc;
    private DateTimeOffset _lastTokenUtc;
    private int _completionTokens;
    private double _liveTokensPerSecond;
    private double _lastTokensPerSecond;
    private double? _serverReportedRate;
    private int _lastCompletionTokens;
    private string _lastRouteKind = string.Empty;
    private double _lastTtftSeconds;
    private DateTimeOffset _lastUpdatedUtc = DateTimeOffset.MinValue;

    // Queue of completed steps that haven't been plotted yet. This ensures that each step
    // is plotted individually, even when multiple steps complete between telemetry polls.
    // Without this queue, the poll would only see the latest step's data and skip the
    // intermediate steps, causing the "missing bars" symptom in the telemetry graph.
    private readonly Queue<CompletedStep> _completedStepsQueue = new();
    private int _stepCounter = 0;

    public readonly record struct CompletedStep(
        int StepNumber,
        double TokensPerSecond,
        int CompletionTokens,
        double TtftSeconds,
        string RouteKind);

    public void SetEnabled(bool enabled)
    {
        Volatile.Write(ref _enabled, enabled);
        if (!enabled)
        {
            lock (_gate)
            {
                _active = false;
            }
        }
    }

    public bool IsEnabled => Volatile.Read(ref _enabled);

    public void Begin(string routeKind)
    {
        if (!IsEnabled)
        {
            return;
        }

        lock (_gate)
        {
            _active = true;
            _routeKind = NormalizeRouteKind(routeKind);
            _turnStartUtc = DateTimeOffset.UtcNow;
            _firstTokenUtc = default;
            _lastTokenUtc = default;
            _completionTokens = 0;
            _liveTokensPerSecond = 0;
            _serverReportedRate = null;
        }
    }

    public void ProcessSseLine(string? line)
    {
        if (!IsEnabled || string.IsNullOrWhiteSpace(line) || !line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var payload = line.Substring(5).Trim();
        if (payload.Length == 0 || payload.Equals("[DONE]", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        ProcessJsonPayload(payload);
    }

    public void ProcessJsonBody(ReadOnlySpan<byte> body)
    {
        if (!IsEnabled || body.IsEmpty)
        {
            return;
        }

        try
        {
            ProcessJsonPayload(Encoding.UTF8.GetString(body));
        }
        catch
        {
        }
    }

    public void Complete()
    {
        if (!IsEnabled)
        {
            return;
        }

        lock (_gate)
        {
            if (!_active)
            {
                return;
            }

            FinalizeGenerationLocked();
            _active = false;

            // Enqueue the completed step so the telemetry poll can plot it individually.
            // This ensures that each step is plotted, even when multiple steps complete
            // between polls.
            _stepCounter++;
            _completedStepsQueue.Enqueue(new CompletedStep(
                _stepCounter,
                _lastTokensPerSecond,
                _lastCompletionTokens,
                _lastTtftSeconds,
                _lastRouteKind));
        }
    }

    /// <summary>
    /// Clears all state including the last-completed-turn values. Call this when the model
    /// changes (e.g., switching from basalt to llama-server) so the graph doesn't plot
    /// stale data from the previous model.
    /// </summary>
    public void Reset()
    {
        lock (_gate)
        {
            _active = false;
            _routeKind = string.Empty;
            _turnStartUtc = default;
            _firstTokenUtc = default;
            _lastTokenUtc = default;
            _completionTokens = 0;
            _liveTokensPerSecond = 0;
            _lastTokensPerSecond = 0;
            _serverReportedRate = null;
            _lastCompletionTokens = 0;
            _lastRouteKind = string.Empty;
            _lastTtftSeconds = 0;
            _lastUpdatedUtc = DateTimeOffset.MinValue;
            _completedStepsQueue.Clear();
            _stepCounter = 0;
        }
    }

    public GenerationSpeedSnapshot? ReadSnapshot()
    {
        if (!IsEnabled)
        {
            return null;
        }

        lock (_gate)
        {
            if (_active)
            {
                // If the server reported a predicted_per_second, use it directly — don't recalculate
                // with FluxMux's end-to-end measurement, which includes network/proxy overhead.
                if (!_serverReportedRate.HasValue)
                {
                    RecalculateLiveRateLocked(DateTimeOffset.UtcNow, useLiveClock: true);
                }
                return BuildSnapshotLocked(
                    active: true,
                    routeKind: _routeKind,
                    tokensPerSecond: _liveTokensPerSecond,
                    completionTokens: _completionTokens,
                    ttftSeconds: ComputeTtftSecondsLocked(DateTimeOffset.UtcNow));
            }

            if (_lastUpdatedUtc == DateTimeOffset.MinValue)
            {
                return null;
            }

            return BuildSnapshotLocked(
                active: false,
                routeKind: _lastRouteKind,
                tokensPerSecond: _lastTokensPerSecond,
                completionTokens: _lastCompletionTokens,
                ttftSeconds: _lastTtftSeconds);
        }
    }

    /// <summary>
    /// Dequeues all completed steps that haven't been plotted yet. This is called by the
    /// telemetry poll to plot each step individually, ensuring that no steps are skipped
    /// even when multiple steps complete between polls.
    /// </summary>
    public IReadOnlyList<CompletedStep> DequeueCompletedSteps()
    {
        if (!IsEnabled)
        {
            return Array.Empty<CompletedStep>();
        }

        lock (_gate)
        {
            if (_completedStepsQueue.Count == 0)
            {
                return Array.Empty<CompletedStep>();
            }

            var steps = new List<CompletedStep>(_completedStepsQueue.Count);
            while (_completedStepsQueue.Count > 0)
            {
                steps.Add(_completedStepsQueue.Dequeue());
            }
            return steps;
        }
    }

    /// <summary>
    /// Returns the current step counter (the number of steps that have completed).
    /// </summary>
    public int StepCounter
    {
        get
        {
            lock (_gate)
            {
                return _stepCounter;
            }
        }
    }

    public static int EstimateTokenCount(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        return Math.Max(1, (text.Length + 3) / 4);
    }

    public static bool TryApplyTimings(JsonObject root, ref int completionTokens, ref double tokensPerSecond)
    {
        if (root["timings"] is not JsonObject timings)
        {
            return false;
        }

        var applied = false;
        var hasServerRate = false;
        if (TryReadInt(timings["predicted_n"], out var predictedN) && predictedN > 0)
        {
            completionTokens = Math.Max(completionTokens, predictedN);
            applied = true;
        }

        if (TryReadDouble(timings["predicted_per_second"], out var predictedPerSecond) && predictedPerSecond > 0)
        {
            // The server-reported predicted_per_second is the cumulative average over the entire
            // decode phase, calculated by the server's own tokenizer. This is more accurate and
            // consistent than FluxMux's end-to-end measurement (which includes network/proxy overhead).
            // Always prefer the server-reported rate when available.
            tokensPerSecond = predictedPerSecond;
            applied = true;
            hasServerRate = true;
        }

        return hasServerRate;
    }

    public static bool TryApplyUsage(JsonObject root, ref int completionTokens)
    {
        if (root["usage"] is not JsonObject usage)
        {
            return false;
        }

        if (TryReadInt(usage["completion_tokens"], out var completion) && completion >= 0)
        {
            completionTokens = Math.Max(completionTokens, completion);
            return true;
        }

        return false;
    }

    public static int CountDeltaTokens(JsonObject root)
    {
        if (root["choices"] is not JsonArray choices || choices.Count == 0)
        {
            return 0;
        }

        if (choices[0] is not JsonObject firstChoice)
        {
            return 0;
        }

        var total = 0;
        if (firstChoice["delta"] is JsonObject delta)
        {
            total += EstimateTokenCount(delta["content"]?.ToString());
            total += EstimateTokenCount(delta["reasoning_content"]?.ToString());
            total += EstimateTokenCount(delta["text"]?.ToString());
            if (delta["tool_calls"] is JsonArray toolCalls)
            {
                foreach (var callNode in toolCalls)
                {
                    if (callNode is not JsonObject call)
                    {
                        continue;
                    }

                    if (call["function"] is JsonObject function)
                    {
                        total += EstimateTokenCount(function["name"]?.ToString());
                        total += EstimateTokenCount(function["arguments"]?.ToString());
                    }
                }
            }
        }

        if (firstChoice["text"] is JsonValue textValue)
        {
            total += EstimateTokenCount(textValue.ToString());
        }

        if (firstChoice["message"] is JsonObject message)
        {
            total += EstimateTokenCount(message["content"]?.ToString());
        }

        return total;
    }

    private void ProcessJsonPayload(string json)
    {
        JsonObject root;
        try
        {
            root = JsonNode.Parse(json) as JsonObject ?? new JsonObject();
        }
        catch
        {
            return;
        }

        lock (_gate)
        {
            if (!_active)
            {
                return;
            }

            var now = DateTimeOffset.UtcNow;
            var deltaTokens = CountDeltaTokens(root);
            if (deltaTokens > 0)
            {
                if (_firstTokenUtc == default)
                {
                    _firstTokenUtc = now;
                }

                _lastTokenUtc = now;
                _completionTokens += deltaTokens;
            }

            var liveRate = _liveTokensPerSecond;
            var completionTokens = _completionTokens;
            var previousCompletionTokens = _completionTokens;
            var serverReportedRate = TryApplyTimings(root, ref completionTokens, ref liveRate);
            _ = TryApplyUsage(root, ref completionTokens);
            _completionTokens = completionTokens;

            if (serverReportedRate)
            {
                // The server-reported predicted_per_second is the ground truth — use it directly.
                // Do NOT recalculate with FluxMux's end-to-end measurement, which includes
                // network/proxy overhead and produces inflated values.
                _liveTokensPerSecond = liveRate;
                _serverReportedRate = liveRate;
            }
            else if (liveRate > 0)
            {
                _liveTokensPerSecond = liveRate;
            }
            else
            {
                RecalculateLiveRateLocked(now, useLiveClock: false);
            }

            // When the final chunk arrives with the accurate usage.completion_tokens, the
            // chars/4 estimate from CountDeltaTokens may have been significantly off (e.g. for
            // Basalt models with a different tokenizer density). If the accurate count differs
            // from the estimated count by more than 20%, recalculate the live rate using the
            // accurate count so the graph doesn't show a discontinuity.
            // BUT: if we have a server-reported rate, don't override it — the server's rate
            // already accounts for the accurate token count.
            if (!_serverReportedRate.HasValue
                && completionTokens > 0 && previousCompletionTokens > 0
                && Math.Abs(completionTokens - previousCompletionTokens) > previousCompletionTokens * 0.2)
            {
                RecalculateLiveRateLocked(now, useLiveClock: false);
            }
        }
    }

    private void FinalizeGenerationLocked()
    {
        var now = DateTimeOffset.UtcNow;

        // If the server reported a predicted_per_second, use it directly — don't recalculate
        // with FluxMux's end-to-end measurement, which includes network/proxy overhead.
        if (!_serverReportedRate.HasValue)
        {
            RecalculateLiveRateLocked(now, useLiveClock: false);
        }

        if (_liveTokensPerSecond > 0)
        {
            _lastTokensPerSecond = _liveTokensPerSecond;
        }

        _lastCompletionTokens = _completionTokens;
        _lastRouteKind = _routeKind;
        _lastTtftSeconds = ComputeTtftSecondsLocked(now);
        _lastUpdatedUtc = now;
    }

    /// <summary>
    /// Seconds from the start of the turn (Begin) to the first generated token. 0 when no
    /// token has arrived yet. This is the "time to first token" the operator sees as the delay
    /// before a reply starts flowing.
    /// </summary>
    private double ComputeTtftSecondsLocked(DateTimeOffset now)
    {
        if (_firstTokenUtc == default || _turnStartUtc == default)
        {
            return 0.0;
        }

        var seconds = (_firstTokenUtc - _turnStartUtc).TotalSeconds;
        return seconds > 0 ? seconds : 0.0;
    }

    private void RecalculateLiveRateLocked(DateTimeOffset now, bool useLiveClock)
    {
        if (_completionTokens <= 0 || _firstTokenUtc == default)
        {
            return;
        }

        var end = useLiveClock
            ? now
            : _lastTokenUtc == default ? now : _lastTokenUtc;
        var seconds = Math.Max(0.05, (end - _firstTokenUtc).TotalSeconds);
        _liveTokensPerSecond = _completionTokens / seconds;
    }

    private GenerationSpeedSnapshot BuildSnapshotLocked(
        bool active,
        string routeKind,
        double tokensPerSecond,
        int completionTokens,
        double ttftSeconds)
    {
        var kindLabel = routeKind.Equals("cloud", StringComparison.OrdinalIgnoreCase) ? "cloud" : "local";
        var rateText = tokensPerSecond > 0
            ? tokensPerSecond.ToString("0.0", CultureInfo.InvariantCulture) + " tok/s"
            : active ? "waiting for tokens…" : "—";
        var tokenText = completionTokens > 0
            ? completionTokens.ToString("N0", CultureInfo.InvariantCulture) + " tokens"
            : string.Empty;
        var prefix = active ? "Generating" : "Last reply";
        var display = string.IsNullOrWhiteSpace(tokenText)
            ? $"{prefix} \u00b7 {rateText} \u00b7 {kindLabel}"
            : $"{prefix} \u00b7 {rateText} \u00b7 {kindLabel} \u00b7 {tokenText}";

        return new GenerationSpeedSnapshot(
            active,
            routeKind,
            tokensPerSecond,
            completionTokens,
            display,
            active ? DateTimeOffset.UtcNow : _lastUpdatedUtc,
            ttftSeconds);
    }

    private static string NormalizeRouteKind(string? routeKind)
        => string.IsNullOrWhiteSpace(routeKind) ? "local" : routeKind.Trim();

    private static bool TryReadInt(JsonNode? node, out int value)
    {
        value = 0;
        if (node is null)
        {
            return false;
        }

        return int.TryParse(node.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private static bool TryReadDouble(JsonNode? node, out double value)
    {
        value = 0;
        if (node is null)
        {
            return false;
        }

        return double.TryParse(node.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }
}
