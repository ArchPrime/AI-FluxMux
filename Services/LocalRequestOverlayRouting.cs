using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace FluxMux.Avalonia.Services;

public static class LocalRequestOverlayRouting
{
    public static JsonObject? Pick(JsonObject state, JsonObject payload, string requestedModel)
    {
        if (state["local_overlays"] is not JsonArray overlays)
        {
            return null;
        }

        var usable = overlays.OfType<JsonObject>().ToList();
        if (usable.Count == 0)
        {
            return null;
        }

        var requested = (requestedModel ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(requested))
        {
            requested = Str(payload, "model");
        }

        var named = MatchByRequestedName(usable, requested);
        if (named is not null)
        {
            return named;
        }

        if (usable.Count == 1)
        {
            return usable[0];
        }

        if (LocalChatPayloadSignals.PayloadHasToolCalls(payload))
        {
            return usable.MinBy(item => ParseDouble(Str(item, "temperature"), 0.3));
        }

        var user = LocalChatPayloadSignals.LastUserText(payload).ToLowerInvariant();
        if (LocalChatPayloadSignals.PayloadLooksLikePatchOrPlan(payload)
            || user.Contains("refactor") || user.Contains("compile") || user.Contains("function")
            || user.Contains("class ") || user.Contains("stack trace") || user.Contains("bugfix") || user.Contains("unit test"))
        {
            return usable.MinBy(item => ParseDouble(Str(item, "temperature"), 0.3));
        }

        if (user.Length >= 4000)
        {
            return usable.MaxBy(item => ParseInt(Str(item, "max_tokens"), 0));
        }

        return usable[^1];
    }

    public static void Apply(JsonObject payload, JsonObject? overlay)
        => Apply(payload, overlay, PortForwardingRules.Defaults, clientMaxTokens: 0);

    public static void Apply(
        JsonObject payload,
        JsonObject? overlay,
        PortForwardingRules rules,
        int clientMaxTokens)
    {
        if (overlay is null)
        {
            return;
        }

        if (overlay["temperature"] is not null
            && double.TryParse(overlay["temperature"]?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var temperature))
        {
            payload["temperature"] = temperature;
        }

        var overlayMax = ParseInt(Str(overlay, "max_tokens"), 0);
        var chosen = ChooseMaxTokens(clientMaxTokens, overlayMax, rules?.ClientMaxTokensMode);
        if (chosen > 0)
        {
            payload["max_tokens"] = chosen;
        }

        // Thinking depth follows the live Quick Select slot (local_reasoning),
        // not whichever overlay Pick chose for temperature / max tokens.
    }

    public static int ChooseMaxTokens(int clientMax, int overlayMax, string? mode)
    {
        var normalized = PortForwardingRules.NormalizeClientMaxTokensMode(mode);
        if (normalized == PortForwardingRules.ClientMaxTokensClient)
        {
            return clientMax > 0 ? clientMax : overlayMax;
        }

        if (normalized == PortForwardingRules.ClientMaxTokensSmaller)
        {
            if (clientMax > 0 && overlayMax > 0)
            {
                return Math.Min(clientMax, overlayMax);
            }

            return clientMax > 0 ? clientMax : overlayMax;
        }

        return overlayMax > 0 ? overlayMax : clientMax;
    }

    /// <summary>
    /// Compact and clamp use 4 chars/token. Filling/fail-early uses
    /// <see cref="FillingCharsPerToken"/> so code-heavy Endpoint packs are not
    /// underestimated into a multi-minute llama-server prompt eval.
    /// </summary>
    public const int FillingCharsPerToken = 2;
    public const int ImagePromptTokens = 2048;

    private static readonly Regex EmbeddedImagePayloadRegex = new(
        @"data:(?:image\\*/[A-Za-z0-9.+\-]+|application\\*/octet-stream);base64,[A-Za-z0-9+/=\r\n]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex LongBase64BlobRegex = new(
        @"[A-Za-z0-9+/]{256,}={0,2}",
        RegexOptions.Compiled);

    public static string RedactImageBytesForEstimate(string blob, out int imageCount, bool payloadHasImage = false)
    {
        var found = 0;
        var text = blob ?? string.Empty;
        var redacted = EmbeddedImagePayloadRegex.Replace(text, _ =>
        {
            found++;
            return "data:image/png;base64,AA==";
        });
        if (payloadHasImage)
        {
            redacted = LongBase64BlobRegex.Replace(redacted, _ =>
            {
                found++;
                return "AA==";
            });
        }

        imageCount = found;
        return redacted;
    }

    public static int EstimatePromptTokens(JsonObject payload, int charsPerToken = 4)
    {
        var textChars = 0;
        var imageCount = 0;
        CollectTextAndImages(payload["messages"] ?? payload["prompt"], ref textChars, ref imageCount);
        if (imageCount == 0 && LocalChatPayloadSignals.PayloadHasImage(payload))
        {
            imageCount = 1;
        }

        // Count tool definitions (Cline sends these, and they can be quite large).
        // The tools are in payload["tools"] as an array of tool definition objects.
        if (payload["tools"] is JsonArray tools)
        {
            CollectTextAndImages(tools, ref textChars, ref imageCount);
        }

        var per = Math.Max(1, charsPerToken);
        return Math.Max(0, textChars / per) + (imageCount * ImagePromptTokens);
    }

    private static void CollectTextAndImages(JsonNode? node, ref int textChars, ref int imageCount)
    {
        if (node is null)
        {
            return;
        }

        if (node is JsonValue value)
        {
            var text = value.ToString() ?? string.Empty;
            if (LooksLikeImagePayload(text))
            {
                imageCount++;
                return;
            }

            textChars += text.Length;
            return;
        }

        if (node is JsonObject obj)
        {
            if (LooksLikeImageObject(obj))
            {
                imageCount++;
                return;
            }

            foreach (var property in obj)
            {
                if (IsImageKey(property.Key))
                {
                    imageCount++;
                    continue;
                }

                CollectTextAndImages(property.Value, ref textChars, ref imageCount);
            }

            return;
        }

        if (node is JsonArray items)
        {
            foreach (var item in items)
            {
                CollectTextAndImages(item, ref textChars, ref imageCount);
            }
        }
    }

    private static bool LooksLikeImageObject(JsonObject part)
    {
        var type = (part["type"]?.ToString() ?? string.Empty).Trim();
        return type.Contains("image", StringComparison.OrdinalIgnoreCase)
            || part["image_url"] is not null
            || part["input_image"] is not null
            || part["image"] is not null
            || (part["source"] is JsonObject source
                && (source["data"] is not null || source["url"] is not null));
    }

    private static bool IsImageKey(string key)
        => key.Equals("image_url", StringComparison.OrdinalIgnoreCase)
           || key.Equals("input_image", StringComparison.OrdinalIgnoreCase)
           || key.Equals("image", StringComparison.OrdinalIgnoreCase)
           || key.Equals("b64_json", StringComparison.OrdinalIgnoreCase);

    private static bool LooksLikeImagePayload(string text)
        => text.StartsWith("data:image", StringComparison.OrdinalIgnoreCase)
           || text.StartsWith("data:application/octet-stream;base64,", StringComparison.OrdinalIgnoreCase);
    // (12/16: the bare-base64 heuristic (text.Length > 1000 && IsLikelyBase64(text)) was removed.
    // It misclassified long alphanumeric text (e.g. a 14000-char 'n' string, a long hash, a
    // base64-encoded text blob) as an image because such strings are >95% base64 characters.
    // Real images are caught by the data:image / data:application/octet-stream prefixes above.
    // The IsLikelyBase64 helper is now unused but kept for reference.)

    private static bool IsLikelyBase64(string text)
    {
        // Check if the string is mostly base64 characters (A-Z, a-z, 0-9, +, /, =).
        // A string with > 95% base64 chars and length > 1000 is very likely base64 image data.
        var base64Chars = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '+' || c == '/' || c == '=')
            {
                base64Chars++;
            }
        }
        return base64Chars / (double)text.Length > 0.95;
    }

    public static bool PromptExceedsContext(JsonObject payload, int hotContext, int headroom = LocalHistoryCompaction.Headroom, int? measuredPromptTokens = null)
    {
        if (hotContext <= 0)
        {
            return false;
        }

        // Use the measured token count when available (from llama-server's input_tokens endpoint,
        // which is accurate). When not available (measuredPromptTokens is null), do NOT block on
        // the chars/4 estimate — it over-counts for dense content (code, JSON, tool definitions,
        // long conversation history), causing false blocks where the prompt actually fits.
        //
        // This is safe because:
        // 1. For gguf models and non-MoE Basalt models, the accurate input_tokens endpoint works,
        //    so the measured count is available, and the block works correctly.
        // 2. For MoE Basalt models (where the accurate endpoint is not available), the estimate
        //    over-counts, so blocking on it would be a false positive. Let llama-server report a
        //    genuine overflow instead.
        //
        // The caller (FluxMuxGatewayHost) passes measuredPromptTokens only when it comes from an
        // accurate endpoint. When the count comes from Basalt's /tokenize endpoint (which is less
        // accurate), the caller passes null so the estimate is NOT used for blocking.
        if (measuredPromptTokens is null)
        {
            return false;
        }
        var promptTokens = measuredPromptTokens.Value;
        return promptTokens + 1 + Math.Max(0, headroom) > hotContext;
    }

    /// <summary>
    /// Detects whether the prompt contains a dominant document message — a single user message
    /// that is large enough to suggest the user is introducing a document for analysis.
    /// Returns the document's estimated token count and the total prompt token count.
    /// A message is "dominant" if it is >50K tokens OR >50% of the total prompt.
    /// </summary>
    public static (bool HasDocument, int DocumentTokens, int TotalTokens) DetectDominantDocument(JsonObject payload)
    {
        var messages = payload["messages"] as JsonArray;
        if (messages is null || messages.Count == 0)
        {
            return (false, 0, 0);
        }

        int totalTokens = EstimatePromptTokens(payload);
        int largestUserTokens = 0;

        foreach (var node in messages)
        {
            if (node is not JsonObject msg)
            {
                continue;
            }

            var role = msg["role"]?.ToString() ?? string.Empty;
            if (!role.Equals("user", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Estimate the token count for just this message.
            // DeepClone: msg already has a parent (the original messages array);
            // adding a live node to a new JsonArray throws "The node already has a parent."
            var singleMsgPayload = new JsonObject
            {
                ["messages"] = new JsonArray { msg.DeepClone() }
            };
            int msgTokens = EstimatePromptTokens(singleMsgPayload);
            largestUserTokens = Math.Max(largestUserTokens, msgTokens);
        }

        bool hasDocument = largestUserTokens > 50_000
            || (totalTokens > 0 && largestUserTokens * 2 > totalTokens);

        return (hasDocument, largestUserTokens, totalTokens);
    }

    public static int ClampMaxTokensToContext(JsonObject payload, int hotContext, int headroom = LocalHistoryCompaction.Headroom)
    {
        var requested = ParseInt(Str(payload, "max_tokens"), 0);
        if (hotContext <= 0)
        {
            return requested;
        }

        var available = hotContext - EstimatePromptTokens(payload) - Math.Max(0, headroom);
        if (available < 1)
        {
            payload["max_tokens"] = 1;
            return 1;
        }

        var used = requested <= 0 ? available : Math.Min(requested, available);
        payload["max_tokens"] = used;
        return used;
    }

    private static JsonObject? MatchByRequestedName(IReadOnlyList<JsonObject> usable, string requested)
    {
        if (string.IsNullOrWhiteSpace(requested))
        {
            return null;
        }

        var lowered = requested.ToLowerInvariant();
        JsonObject? best = null;
        var bestLength = 0;
        foreach (var item in usable)
        {
            var name = Str(item, "variant").Trim();
            if (string.IsNullOrWhiteSpace(name)
                || name.Equals("(defaults)", StringComparison.OrdinalIgnoreCase)
                || name.Equals("base", StringComparison.OrdinalIgnoreCase)
                || name.Equals("default", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (lowered.Contains(name.ToLowerInvariant(), StringComparison.Ordinal)
                && name.Length > bestLength)
            {
                best = item;
                bestLength = name.Length;
            }
        }

        return best;
    }

    private static string LastUserText(JsonObject payload)
        => LocalChatPayloadSignals.LastUserText(payload);

    private static string Str(JsonObject obj, string key)
        => obj[key]?.ToString() ?? string.Empty;

    private static double ParseDouble(string value, double fallback)
        => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : fallback;

    private static int ParseInt(string value, int fallback)
        => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : fallback;
}
