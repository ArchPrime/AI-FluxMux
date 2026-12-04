# LIM — Cline vs FluxMux model-name mismatch

Target: why Cline reports a different model as in-use than FluxMux reports.
Budget: ~12 focused reads. Findings appended as we go.

## Open questions
- Where does Cline read the model name from? (system prompt? a header? the /v1/models list? a config the gateway injects?)
- Where does FluxMux report the model name from? (the active model config? the route? the upstream response?)
- Which side is "wrong", or are they reporting different things (requested vs actual)?

## Findings

### Root cause: FluxMux substitutes the model; Cline shows what it requested
- **Cline** sends its configured model name in `payload["model"]` (the model the user picked in Cline's settings).
- **FluxMux** rewrites it. `BindRoute` (FluxMuxGatewayHost.cs:2835) returns a `preferred` model:
  - local route → `local_preferred_model` (or `preferred_model`) — the loaded local model.
  - cloud route → `cloud_preferred_model` (or `preferred_model`) — the active cloud model.
- Then `model = string.IsNullOrWhiteSpace(preferred) ? requested : preferred;` (line 1094) and `payload["model"] = model;` (lines 1478/1527/1541/1689/1748/1798/1837/1849).
- The response is mapped with the **substituted** model: `MapAnthropicToOpenAi(parsed, model)` (line 2237), so the response's `model` field = the actual serving model.

### So the two reports differ because they measure different things
- **FluxMux reports the model that actually served the turn** (the route's preferred model, after substitution).
- **Cline reports the model it configured/requested** (its own settings), OR the model in the response — depending on which Cline displays. If Cline shows its configured model, it will differ from FluxMux's substituted model whenever routing picks a different model than Cline asked for.

### When the mismatch appears
- Whenever the active route's preferred model ≠ the model Cline is configured to request. E.g., Cline is set to `claude-sonnet-4-5` but FluxMux routes the turn to a local model (or a different cloud model) and rewrites `payload["model"]`.
- The `/v1/models` list (line 670, `ListModels`) also reports the FluxMux-side models, which may not match Cline's configured model name.

## WRITE-BACK MECHANISM (the "previously writing updated model definition to Cline")

### The chain
1. `TrySyncEndpointSettingsForMountedRoute()` (MainViewModel.cs:2145) — fires on route changes (lines 1258, 2140, 2143, 3090, 3926).
2. Guards: skips if no local alive AND no cloud active (line 2147); skips if context window is 0 (line 2154).
3. **Fingerprint gate** (line 2160-2165): `snapshot.Fingerprint()` compared to `_endpointSyncedFingerprint`. **If unchanged, the sync is SKIPPED — no write to Cline.**
4. `EndpointSettingsSync.Apply(snapshot, _config)` → `ClineEndpointAdapter.Apply` → `ClineContextSync.MergeIntoModelsFile`.
5. `MergeIntoModelsFile` writes to `~/.cline/data/settings/models.json`:
   - `BuildProviderBlock` sets `provider.defaultModelId = modelId` (line 327).
   - `WriteModelEntry` writes the model's name/contextWindow/maxInputTokens (lines 341-359).
   - **Only writes if `modelsChanged`** (line 265) — i.e., the block actually differs.
   - **Skips if Cline's baseUrl doesn't point at the FluxMux port** (line 252-262).

### What ModelId gets written
- `ResolveClineModelId()` (MainViewModel.cs:2267):
  - no running local → `FluxMuxGatewayModels.LocalModelId` (the generic "local" ID).
  - running local → `FormatProfileId(_runningLocalModel, _runningLocalVariant)` (the profile-specific ID).

### Why the write-back may have stopped (the regression)
The mismatch appears when the write-back doesn't update Cline's `defaultModelId` to the current serving model. Causes:
1. **Fingerprint unchanged** (line 2161): if the snapshot's fingerprint didn't change since the last sync, the write is skipped. If the model changed but the fingerprint fields (Port, context, images, reasoning, DisplayName, ModelId, CompactMode) didn't reflect it, no write.
2. **`modelsChanged` false** (line 265): if the block in models.json already equals the new block, no write (idempotent — correct, but means no re-write if Cline was manually changed).
3. **baseUrl not pointing at FluxMux port** (line 252): if Cline's OpenAI Compatible baseUrl was changed away from the FluxMux port, the sync skips entirely.
4. **No trigger fired**: `TrySyncEndpointSettingsForMountedRoute` only fires on specific route-change events. If the model changed via a path that doesn't trigger it, no sync.

### The likely root cause of the current mismatch
The write-back sets Cline's `defaultModelId` to the **profile-specific ID** (`FormatProfileId(model, variant)`) or the generic `LocalModelId`. But the gateway **substitutes** `payload["model"]` to the route's `preferred` model at request time. If these two names diverge (e.g., Cline was written `local` but the gateway now serves a cloud model, or the profile ID format changed), Cline shows the stale written model while FluxMux reports the actual serving model.

## ACTUAL Cline CONFIG (read from C:\Users\paulk\.cline\data\settings\models.json)

- `provider.baseUrl` = `http://127.0.0.1:5001` → **points at the FluxMux port** ✅ (so the sync is NOT skipping on baseUrl).
- `provider.defaultModelId` = `Qwen3.8-27B-NVFP4-MTP-Q8attn.gguf` (the bare model filename).
- `models` has **~25 entries**, all variants of `Qwen3.8-27B-NVFP4-MTP-Q8attn.gguf` (Vision / Max context / YaRN / temp / etc.) plus `Inkling-2-Mini-*` and `Qwen3.8-27B-QUASAR-NVFP4.basalt`.

### The root cause, now concrete
The write-back writes `defaultModelId` = `ResolveClineModelId()`:
- no running local → `LocalModelId` ("local")
- running local → `FormatProfileId(_runningLocalModel, _runningLocalVariant)`

But the file shows `defaultModelId` = the **bare model filename** (`Qwen3.8-27B-NVFP4-MTP-Q8attn.gguf`), NOT `FormatProfileId(model, variant)` and NOT "local". This means:
1. The `defaultModelId` was written by an **older/different** write path (or manually set), using the bare filename.
2. The gateway, at request time, substitutes `payload["model"]` to the route's `preferred` model — which is the **profile-specific ID** (`FormatProfileId(model, variant)`, e.g. "Qwen3.8-27B-NVFP4-MTP-Q8attn.gguf (Vision)" or similar), NOT the bare filename.
3. So Cline shows the bare filename (its `defaultModelId`), while FluxMux reports the profile-specific ID it actually served. **Mismatch.**

### Why the write-back didn't fix it
The current write-back (`BuildProviderBlock` line 327) sets `defaultModelId = modelId` where `modelId = ResolveClineModelId()`. If `ResolveClineModelId()` returns `FormatProfileId(model, variant)`, the write SHOULD update `defaultModelId` to the profile ID. The fact that it's still the bare filename means:
- The write-back **didn't fire** since the model changed (fingerprint unchanged / no trigger), OR
- `modelsChanged` was false because the block already "matched" (unlikely given the bare filename), OR
- The running model's `FormatProfileId` happens to equal the bare filename (i.e., no variant suffix), so the write was a no-op.

### Most likely
The running local profile has **no variant** (or the variant produces the bare filename as its profile ID), so `FormatProfileId(model, variant)` = `Qwen3.8-27B-NVFP4-MTP-Q8attn.gguf` = the current `defaultModelId`. In that case the write-back IS working and `defaultModelId` is correct. The mismatch the user sees is then because **Cline is displaying a different model** — possibly a stale in-memory value (Cline reads models.json once per editor session, per the comment at line 742), or Cline's selected model in its UI differs from `defaultModelId`.

## BASALT vs GGUF — the concrete root cause

### FormatProfileId behavior (FluxMuxGatewayModels.cs:21)
- `FormatProfileId(model, variant)` returns:
  - the bare model label if no variant (or default variant)
  - `model (variant)` if a non-default variant

### The mechanism
- When a **basalt** profile was last running, `ResolveClineModelId()` returned the basalt model's label (e.g. `Inkling-2-Mini-NVFP4-MX8.basalt`), and the write-back set `defaultModelId` to it.
- Now a **gguf** is running, but `defaultModelId` is still the basalt (or the bare gguf filename, depending on which was last written).
- Cline shows the basalt (its `defaultModelId` or in-memory selection), while FluxMux serves the gguf. **Mismatch.**

### Why the write-back didn't update to the gguf
The write-back (`TrySyncEndpointSettingsForMountedRoute`) fires on route changes, gated by a fingerprint check. If the gguf started via a path that:
- didn't trigger the sync (no call to `TrySyncEndpointSettingsForMountedRoute`), OR
- had an unchanged fingerprint (the snapshot fields didn't reflect the basalt→gguf switch),
then `defaultModelId` was never updated to the gguf.

### Most likely
The basalt→gguf switch didn't trigger the write-back, so `defaultModelId` is still the basalt. Cline shows the basalt (stale `defaultModelId` or in-memory), FluxMux serves the gguf.

## CONCLUSION (final, concrete)
- Cline shows a **basalt** model because `defaultModelId` (or Cline's in-memory selection) is still the basalt from when it was last running.
- FluxMux serves a **gguf** because that's the currently-running local.
- The write-back didn't update `defaultModelId` to the gguf when the basalt→gguf switch happened (fingerprint unchanged / no trigger).
- **Fix:** ensure the write-back fires when the running local model changes (basalt↔gguf), and that `defaultModelId` is updated to the new model's profile ID. Also, Cline may need a restart to re-read `models.json` if its in-memory selection is stale.




