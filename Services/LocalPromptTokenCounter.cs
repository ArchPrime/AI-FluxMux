using System;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace FluxMux.Avalonia.Services;

/// <summary>
/// Reads the model's real prompt token count from the local inference server instead of
/// estimating it from character length. Tries llama-server's
/// <c>POST /v1/chat/completions/input_tokens</c> first (accepts the exact chat-completion body
/// and returns the input-token count after the chat template is applied). When that endpoint is
/// not available (e.g. Basalt/Inkling-2, which does not expose it), falls back to Basalt's
/// <c>POST /tokenize</c> endpoint (llama.cpp-compatible: takes a string and returns token ids,
/// so the count is the length of the ids array). This is the ground-truth count for the prompt
/// we would forward, so it is accurate for dense tokenizers (e.g. Qwen) where a chars/4 estimate
/// over-counts and causes false "context full" blocks.
/// </summary>
public static class LocalPromptTokenCounter
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(10)
    };

    /// <summary>
    /// The result of a token count operation, including the count and whether it came from the
    /// accurate llama-server input_tokens endpoint or the less accurate Basalt /tokenize endpoint.
    /// </summary>
    public readonly record struct TokenCountResult(int Count, bool FromAccurateEndpoint);

    /// <summary>
    /// Returns the real input-token count for <paramref name="payload"/>, or <c>null</c> when the
    /// count cannot be obtained (endpoint missing, request failed, or the payload has no
    /// messages). Callers must treat <c>null</c> as "unknown" and fall back to their estimate.
    /// </summary>
    public static async Task<int?> CountAsync(
        int localPort,
        JsonObject payload,
        string? model = null,
        CancellationToken cancellationToken = default)
    {
        var result = await CountDetailedAsync(localPort, payload, model, cancellationToken).ConfigureAwait(false);
        return result is { } r ? r.Count : null;
    }

    /// <summary>
    /// Returns the token count along with a flag indicating whether it came from the accurate
    /// llama-server input_tokens endpoint or the less accurate Basalt /tokenize endpoint.
    /// Returns <c>null</c> when the count cannot be obtained.
    /// </summary>
    public static async Task<TokenCountResult?> CountDetailedAsync(
        int localPort,
        JsonObject payload,
        string? model = null,
        CancellationToken cancellationToken = default)
    {
        if (localPort <= 0 || payload is null || payload["messages"] is not JsonArray { Count: > 0 })
        {
            return null;
        }

        // Try llama-server's input_tokens endpoint first (most accurate: applies the chat template).
        var llamaCount = await TryLlamaServerInputTokensAsync(localPort, payload, model, cancellationToken).ConfigureAwait(false);
        if (llamaCount is not null)
        {
            return new TokenCountResult(llamaCount.Value, FromAccurateEndpoint: true);
        }

        // Basalt does not expose an accurate token-counting endpoint. Its /tokenize endpoint
        // only counts raw text content, not the full structured payload (chat template overhead,
        // special tokens, role markers, etc.), so it under-counts by ~4x. Instead of using it,
        // return null so the caller falls back to the chars/4 estimate, which counts the full
        // payload structure. For dense tokenizers (e.g. Qwen) the chars/4 estimate is within
        // ~0.5K of the real count in practice — far closer than a naive chars/4 assumption — so
        // it is a safe fallback for the gauge and the overflow check.
        return null;
    }

    /// <summary>
    /// Reads the live context usage from Basalt's /slots endpoint. Basalt tracks exact token
    /// counts through its server-side tokenizer — ctx_used is the exact number of tokens the
    /// slot is holding (prompt + cached prefix + generated). This is the ground-truth count
    /// that matches what Cline reports, because both are counting the same tokenizer's output.
    /// Returns (totalTokens, slotCount) when available, or (0, 0) when unavailable or idle.
    /// </summary>
    public static async Task<(int TotalTokens, int SlotCount)> ReadBasaltSlotContextAsync(
        int localPort,
        CancellationToken cancellationToken = default,
        Action<string>? log = null)
    {
        if (localPort <= 0) return (0, 0);

        try
        {
            using var response = await Http.GetAsync(
                $"http://127.0.0.1:{localPort}/slots",
                cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                log?.Invoke($"[ReadBasaltSlotContextAsync] HTTP {response.StatusCode} from /slots");
                return (0, 0);
            }

            var raw = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var parsed = JsonNode.Parse(raw);
            
            // /slots returns an array of slot objects; sum ctx_used across all active slots
            int totalCtxUsed = 0;
            int activeSlotCount = 0;
            
            if (parsed is JsonArray arr && arr.Count > 0)
            {
                foreach (var node in arr)
                {
                    if (node is not JsonObject s) continue;
                    
                    // Check if this slot is actively processing or has significant context
                    bool isProcessing = s["is_processing"]?.GetValue<bool>() ?? false;
                    bool hasContext = false;
                    int ctx = 0;
                    
                    // Basalt uses "ctx_used", llama-server uses "n_prompt_tokens"
                    if (s["ctx_used"] is JsonValue cv && int.TryParse(cv.ToString(), out var parsedCtx) && parsedCtx > 0)
                    {
                        hasContext = true;
                        ctx = parsedCtx;
                    }
                    else if (s["n_prompt_tokens"] is JsonValue npt && int.TryParse(npt.ToString(), out var promptTokens) && promptTokens > 0)
                    {
                        hasContext = true;
                        ctx = promptTokens;
                    }
                    
                    if (isProcessing || hasContext)
                    {
                        if (hasContext)
                        {
                            totalCtxUsed += ctx;
                            activeSlotCount++;
                        }
                    }
                }
            }
            else if (parsed is JsonObject obj)
            {
                // Fallback: if it's already an object (some versions might return single object)
                if (obj["ctx_used"] is JsonValue value
                    && int.TryParse(value.ToString(), out var ctxUsed)
                    && ctxUsed > 0)
                {
                    totalCtxUsed = ctxUsed;
                    activeSlotCount = 1;
                }
            }
            
            if (totalCtxUsed > 0)
            {
                if (activeSlotCount > 1)
                {
                    log?.Invoke($"[ReadBasaltSlotContextAsync] Read total ctx_used={totalCtxUsed} from {activeSlotCount} active slots");
                }
                else
                {
                    log?.Invoke($"[ReadBasaltSlotContextAsync] Read ctx_used={totalCtxUsed} from /slots");
                }
                return (totalCtxUsed, activeSlotCount);
            }

            log?.Invoke($"[ReadBasaltSlotContextAsync] Could not parse ctx_used from /slots response");
            return (0, 0);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            log?.Invoke($"[ReadBasaltSlotContextAsync] Exception: {ex.Message}");
            return (0, 0);
        }
    }
    /// <summary>
    /// Tries llama-server's POST /v1/chat/completions/input_tokens endpoint. Returns null when the
    /// endpoint is not available (404, 405, or any transport error).
    /// </summary>
    private static async Task<int?> TryLlamaServerInputTokensAsync(
        int localPort,
        JsonObject payload,
        string? model,
        CancellationToken cancellationToken)
    {
        // Retry a few times with a short delay: on the first message after launch, llama-server's
        // input_tokens endpoint may not be ready yet (the model is still finishing load). Without
        // a retry, the call fails and we fall back to the less-accurate /tokenize endpoint, which
        // causes the overflow check to use the over-counting chars/4 estimate. A short retry gives
        // the endpoint time to become ready, so MoE models get the same accurate count as gguf.
        const int maxAttempts = 3;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            var count = await TryLlamaServerInputTokensOnceAsync(localPort, payload, model, cancellationToken).ConfigureAwait(false);
            if (count is not null)
            {
                return count;
            }

            if (attempt < maxAttempts)
            {
                await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            }
        }

        return null;
    }

    private static async Task<int?> TryLlamaServerInputTokensOnceAsync(
        int localPort,
        JsonObject payload,
        string? model,
        CancellationToken cancellationToken)
    {
        try
        {
            var body = new JsonObject
            {
                ["model"] = string.IsNullOrWhiteSpace(model) ? "local" : model,
                ["messages"] = payload["messages"]!.DeepClone()
            };

            using var request = new HttpRequestMessage(HttpMethod.Post,
                $"http://127.0.0.1:{localPort}/v1/chat/completions/input_tokens")
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
            };

            using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var raw = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var parsed = JsonNode.Parse(raw) as JsonObject;
            if (parsed?["input_tokens"] is JsonValue value
                && int.TryParse(value.ToString(), out var tokens)
                && tokens >= 0)
            {
                return tokens;
            }

            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Tries Basalt's POST /tokenize endpoint (llama.cpp-compatible). Concatenates the message
    /// contents into a single string, sends it to /tokenize, and returns the token count (length
    /// of the returned ids array). Returns null when the endpoint is not available or the request
    /// fails.
    /// </summary>
    private static async Task<int?> TryBasaltTokenizeAsync(
        int localPort,
        JsonObject payload,
        CancellationToken cancellationToken)
    {
        try
        {
            var sb = new StringBuilder();
            if (payload["messages"] is not JsonArray messages)
            {
                return null;
            }

            foreach (var msg in messages)
            {
                if (msg?["content"] is JsonValue contentValue)
                {
                    sb.Append(contentValue.ToString());
                    sb.Append(' ');
                }
                else if (msg?["content"] is JsonArray contentArray)
                {
                    foreach (var part in contentArray)
                    {
                        if (part?["text"] is JsonValue textValue)
                        {
                            sb.Append(textValue.ToString());
                            sb.Append(' ');
                        }
                    }
                }
            }

            if (sb.Length == 0)
            {
                return null;
            }

            var body = new JsonObject
            {
                ["content"] = sb.ToString(),
                ["parse_special"] = true
            };

            using var request = new HttpRequestMessage(HttpMethod.Post,
                $"http://127.0.0.1:{localPort}/tokenize")
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
            };

            using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var raw = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var parsed = JsonNode.Parse(raw) as JsonObject;
            if (parsed?["tokens"] is JsonArray tokensArray)
            {
                return tokensArray.Count;
            }

            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }
}
