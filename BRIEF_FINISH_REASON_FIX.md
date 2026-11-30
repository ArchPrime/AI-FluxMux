# Implementation Brief: Fix Missing `finish_reason` in `ContentDelta` SSE Chunks

## Project

`c:\AI_Workbench\Workspace\FluxMux.Avalonia` (Avalonia-based AI proxy/mux)

## The Bug

The `ContentDelta` method in `Services/LocalToolCallHealSession.cs` builds a synthetic SSE chunk that is **missing the `finish_reason` field entirely** on the `choices[0]` object. Every other synthetic chunk in the codebase includes this field (as either a string like `"stop"`/`"tool_calls"` or an explicit JSON `null`). Downstream consumers (Cline/Harness) that parse `choice["finish_reason"]` will throw a `KeyError`/`NullReferenceException` when they encounter these chunks, corrupting the JSON stream read.

## File to Edit

`C:\AI_Workbench\Workspace\FluxMux.Avalonia\Services\LocalToolCallHealSession.cs`

## Exact Changes Required

### Change 1: Add `finishReason` parameter to `ContentDelta` signature

Find (around line 453):

```csharp
    private static JsonObject ContentDelta(string content)
```

Replace with:

```csharp
    private static JsonObject ContentDelta(string content, string? finishReason = null)
```

### Change 2: Add `finish_reason` to the choice object inside `ContentDelta`

Find (inside the `ContentDelta` method body, the `new JsonObject` for the choice):

```csharp
                new JsonObject
                {
                    ["index"] = 0,
                    ["delta"] = new JsonObject { ["content"] = content }
                }
```

Replace with:

```csharp
                new JsonObject
                {
                    ["index"] = 0,
                    ["delta"] = new JsonObject { ["content"] = content },
                    ["finish_reason"] = finishReason
                }
```

> **Note:** The `finishReason` parameter defaults to `null`, which serializes as JSON `null` via `System.Text.Json` — matching the OpenAI SSE protocol where non-terminal chunks carry `"finish_reason": null`.

### Change 3: Pass `"stop"` in `TakeFinishChunks()` (terminal chunk)

Find (inside `TakeFinishChunks()`, the last `return` statement, around line 160):

```csharp
        return ["data: " + ContentDelta(held).ToJsonString()];
```

Replace with:

```csharp
        return ["data: " + ContentDelta(held, "stop").ToJsonString()];
```

**Why `"stop"`?** This chunk is emitted as the last `data:` line before `[DONE]` when the stream ends without a `finish_reason` on the choice. It is the terminal chunk for choice index 0, so it must carry a terminal `finish_reason`. The OpenAI protocol requires the final chunk to have a non-null `finish_reason`.

### Change 4 (NO CHANGE NEEDED — verify only): `ApplyDelta()` call site

Find (inside `ApplyDelta()`, around line 293):

```csharp
                extrasBefore = ["data: " + ContentDelta(held).ToJsonString()];
```

Leave as-is. This is an intermediate chunk (emitted before the finish chunk that follows on the same SSE line). The default `finishReason = null` is correct here.

## Why This Fixes the Bug

| Chunk source | Before fix | After fix |
|---|---|---|
| `ContentDelta` (intermediate, from `ApplyDelta`) | No `finish_reason` key → parse error | `"finish_reason": null` ✓ |
| `ContentDelta` (terminal, from `TakeFinishChunks`) | No `finish_reason` key → parse error + no terminal signal | `"finish_reason": "stop"` ✓ |
| `TryHealHeld` (intermediate) | `"finish_reason": null` ✓ | unchanged ✓ |
| `TryHealHeld` (terminal) | `"finish_reason": "tool_calls"` ✓ | unchanged ✓ |
| `ThinkOnlyFinishChunk` | `"finish_reason": "stop"` ✓ | unchanged ✓ |
| `ThinkCloseChunk` | `"finish_reason": null` ✓ | unchanged ✓ |
| `ThinkCutoffFinishChunk` | `"finish_reason": "stop"` ✓ | unchanged ✓ |
| `WriteErrorAndDoneAsync` | `"finish_reason": "stop"` ✓ | unchanged ✓ |

## Verification Steps

### Build the project

```powershell
dotnet build C:\AI_Workbench\Workspace\FluxMux.Avalonia\FluxMux.Avalonia.sln
```

### Run existing tests

There are tests in `FluxMux.Avalonia.Tests`:

```powershell
dotnet test C:\AI_Workbench\Workspace\FluxMux.Avalonia\FluxMux.Avalonia.Tests
```

Key test files to watch:

- `StreamedToolCallFilterTests.cs`
- `LocalToolCallHealingTests.cs`
- `OpenAiStreamTelemetryProxyTests.cs`

### Manual verification (optional)

Add a unit test that:

1. Creates a `LocalToolCallHealSession` with a declared tool
2. Feeds it an SSE line with content that triggers the "held" path
3. Calls `TakeFinishChunks()`
4. Asserts the returned chunk JSON contains `"finish_reason":"stop"` on `choices[0]`

## Secondary Issues (Noted, Not Fixed Here)

These are separate issues you may want to address in a follow-up:

1. **Inconsistent `id` across chunks:** Original upstream chunks use e.g. `"chatcmpl-abc123"`, while `ContentDelta`/`TryHealHeld` use `"chatcmpl-fluxmux-tool-heal"` and `TakeFinishChunks` flush uses `"chatcmpl-fluxmux-tool-calls"`. The OpenAI protocol expects all chunks in one completion to share the same `id`. Parsers that group by `id` will treat these as orphaned.

2. **`created` timestamp mismatch:** Synthetic chunks use `DateTimeOffset.UtcNow.ToUnixTimeSeconds()` at emission time, while the original stream has a fixed `created` value.

These are lower-severity and may not cause the immediate parse failure, but they violate the OpenAI SSE contract.

## Consumer Context (for reference)

The write path is in `C:\AI_Workbench\Workspace\FluxMux.Avalonia\Services\OpenAiStreamTelemetryProxy.cs`, method `CopyAsync`:

For each upstream SSE line:

1. `decision = healSession.ApplySseLine(outbound)`
2. Write each line in `decision.ExtraBefore`  ← `ContentDelta` chunks go here
3. Write `decision.Line` (modified original)

On stream end (line == null):

4. Write each line in `healSession.TakeFinishChunks()`  ← terminal `ContentDelta` goes here
5. Break loop

All lines are written via `WriteLineAsync` which does `writer.WriteLineAsync` + `writer.FlushAsync` + `downstream.FlushAsync`, so there is no buffering issue — the corruption is purely in the JSON shape.

## Reference: Current `ContentDelta` Method (before fix)

```csharp
    private static JsonObject ContentDelta(string content)
        => new()
        {
            ["id"] = "chatcmpl-fluxmux-tool-heal",
            ["object"] = "chat.completion.chunk",
            ["created"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["model"] = "local",
            ["choices"] = new JsonArray
            {
                new JsonObject
                {
                    ["index"] = 0,
                    ["delta"] = new JsonObject { ["content"] = content }
                }
            }
        };
```

## Reference: `TakeFinishChunks()` (relevant section, before fix)

```csharp
    public IReadOnlyList<string> TakeFinishChunks()
    {
        if (_assembling.Count > 0)
        {
            // The stream ended without a finish_reason on the choice: send what was assembled.
            var flush = new JsonObject();
            var finish = FlushAssembled(flush);
            _holding = false;
            return ["data: " + new JsonObject
            {
                ["id"] = "chatcmpl-fluxmux-tool-calls",
                ["object"] = "chat.completion.chunk",
                ["created"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                ["model"] = "local",
                ["choices"] = new JsonArray
                {
                    new JsonObject { ["index"] = 0, ["delta"] = flush, ["finish_reason"] = finish },
                },
            }.ToJsonString()];
        }

        if (_emittedFinish || !_holding || _nativeToolCalls || _held.Length == 0)
        {
            _holding = false;
            return Array.Empty<string>();
        }

        _emittedFinish = true;
        _holding = false;
        var held = _held.ToString();
        _held.Clear();
        if (TryHealHeld(held, out var chunk))
        {
            Healed = true;
            return ["data: " + chunk.ToJsonString()];
        }

        if (string.IsNullOrWhiteSpace(held))
        {
            return Array.Empty<string>();
        }

        return ["data: " + ContentDelta(held).ToJsonString()];
    }
```

## Reference: `ApplyDelta()` call site (relevant section, before fix)

```csharp
            else
            {
                extrasBefore = ["data: " + ContentDelta(held).ToJsonString()];
                forward = true;
            }
```

## Reference: `TryHealHeld()` (for comparison — already includes `finish_reason`)

```csharp
    private bool TryHealHeld(string held, out JsonObject chunk, bool includeFinish = true)
    {
        chunk = ContentDelta(string.Empty);
        var message = new JsonObject { ["content"] = held };
        if (!LocalToolCallHealing.HealMessage(message, _declared, _allowParallel, _artifacts))
        {
            return false;
        }

        if (message["tool_calls"] is not JsonArray { Count: > 0 } calls)
        {
            return false;
        }

        var leftover = message["content"]?.ToString();
        chunk = new JsonObject
        {
            ["id"] = "chatcmpl-fluxmux-tool-heal",
            ["object"] = "chat.completion.chunk",
            ["created"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["model"] = "local",
            ["choices"] = new JsonArray
            {
                new JsonObject
                {
                    ["index"] = 0,
                    ["delta"] = BuildHealedDelta(calls, leftover),
                    ["finish_reason"] = includeFinish ? "tool_calls" : JsonValue.Create((string?)null)
                }
            }
        };
        return true;
    }
```
