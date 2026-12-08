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

        // Fall back to Basalt's /tokenize endpoint (llama.cpp-compatible). This works for any
        // engine that exposes /tokenize, including Basalt/Inkling-2.
        var basaltCount = await TryBasaltTokenizeAsync(localPort, payload, cancellationToken).ConfigureAwait(false);
        if (basaltCount is not null)
        {
            return new TokenCountResult(basaltCount.Value, FromAccurateEndpoint: false);
        }

        return null;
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
