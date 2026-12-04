# LIM — Hail Mary on non-Cline endpoints

Target: identify what prevents Hail Mary from working after a chat fails on an endpoint other than Cline.
Budget: ~15 focused reads per phase. Findings appended as we go.

## Phase 1 — Decision points (verified)

### How a chat is saved & marked failed
- `SavedChats.Keep(messages, clientApp)` (SavedChats.cs:88) — stores the latest chat per Client app, keyed by `ClientAppDetector` name; unrecognised apps go to key "unrecognised" (line 46).
- `SavedChats.MarkCurrentOverflowed()` (line 114) — marks the *current request's* chat failed. Only fires when the gateway refuses a request as too large.
- `SavedChats.Preferred()` / `PickPreferred` (line 146-153) — returns the most recently **failed** chat, else the most recent. This is what Hail Mary acts on.

### Key implication for non-Cline
- A non-Cline app's chat is only marked `Overflowed` if `MarkCurrentOverflowed()` runs for it. If that app's failure surfaces as a different error type (not "too large"), the chat is never marked failed → `Preferred()` may not pick it.
- `ClientAppDetector` must recognise the app, else it lands in "unrecognised". Hail Mary still runs, but per-app rescue-adapter lookup by `clientApps` won't match.

## Phase 2 — Rescue adapter lookup (verified)

### How the adapter is picked
- `RunHailMary` (MainViewModel.cs:5844) → `SavedChats.Preferred()` (line 5846) → `RescueAdapterFor(clientApp)` (line 5848).
- `RescueAdapterFor` (line 6012) → `RescueAdapterCatalog.ForClientApp(adapters, clientApp)` (RescueAdapter.cs:182).
- `ForClientApp` returns the first **enabled** adapter whose `ClientApps` list matches the chat's ClientApp (case-insensitive).
- Built-ins (`RescueAdapterCatalog.BuiltIns`, line 115) cover only **"Cline"** and **"DeepSeek Harness"**.

### What happens when no adapter matches (the non-Cline case)
- `RunHailMary` line 5858: `if (adapter is null)` → `OfferBriefInsteadAsync` (line 5860). **Hail Mary does NOT rebuild the chat; it prepares a handover brief instead.**
- So for any app other than Cline/Harness, Hail Mary only "works" (rebuilds in-place) if a `RescueAdapters` entry exists in `fluxmux_config.json` for that app.

### How a chat is marked failed (decision point 1)
- `SavedChats.MarkCurrentOverflowed()` (SavedChats.cs:114) is called ONLY from `SendOpenAiErrorAsync` (FluxMuxGatewayHost.cs:6560), and ONLY when `errorType` is `LocalFillingBlockedType` or `"exceed_context_size_error"` (line 6558).
- `Preferred()` (line 146) picks the most recently **failed** chat, else the most recent.
- So a non-Cline chat is only marked `Overflowed` if its failure surfaces as one of those two error types. If the app's failure is a different error type, the chat is never marked failed → `Preferred()` may not prioritize it.

## CONCLUSION — What prevents Hail Mary from working on non-Cline endpoints

1. **No rescue adapter** (the main blocker). Built-ins cover only Cline + Harness. For any other app, `ForClientApp` returns null → Hail Mary falls back to a handover brief, not a rebuild. A `RescueAdapters` entry in `fluxmux_config.json` (with `clientApps`, `find`, `steps`, `reopen`) is required for in-place rescue.

2. **Chat not marked failed** (secondary). `MarkCurrentOverflowed` fires only on `LocalFillingBlockedType` / `exceed_context_size_error`. If a non-Cline app's failure surfaces as a different error type, the chat isn't marked `Overflowed`, so `Preferred()` may not pick it (it falls back to "most recent", which could be a different app's chat).

3. **Client app not recognised** (tertiary). `ClientAppDetector` must name the app; if unrecognised, the chat lands in the "unrecognised" key and the `clientApps` match in `ForClientApp` won't find an adapter even if one is configured for the app's real name.

## FIX PATH — How to make Hail Mary work on a specific non-Cline app

Add a `RescueAdapters` entry to `fluxmux_config.json` (see `rescue-adapters.example.json` in the repo). Shape:
```json
{
  "id": "my-app-rescue",
  "label": "MyApp can't continue — rebuild & reopen",
  "clientApps": [ "MyApp" ],          // must match what ClientAppDetector reports
  "enabled": true,
  "keepRecent": 6,
  "find": { "root": "%USERPROFILE%\\.myapp\\chats", "dirs": "*", "file": "chat.json" },
  "stop": { "kind": "process", "target": "myapp", "waitSeconds": 10 },
  "backup": true,
  "steps": [
    { "kind": "write-file", "path": "{sessionDir}\\resume-summary.json", "content": "{ \"summary\": {summaryJson} }" }
  ],
  "reopen": { "kind": "command", "target": "myapp.exe", "args": [ "--open-chat", "{sessionId}" ] },
  "doneMessage": "Rebuilt and reopened."
}
```
Placeholders: {summary} {summaryJson} {summaryFile} {sessionId} {sessionDir} {sessionFile} {keepRecent} {rescueScripts} {nowMs} + %ENV%.
Step kinds: command, write-file, delete, builtin. Stop kinds: none, process, harness-web. Reopen kinds: none, url, command, harness-web.

## LIM TEST RESULT
- Entry: bounded target + budget 10 + findings file. ✅
- All tool calls distinct (different files/symbols). ✅
- No repeat-mill. ✅
- Findings written to disk per phase (compact-resilient). ✅
- Exit: complete, all 4 blockers + fix path documented. ✅
- Terminal advisories: should now show "LIM active" and "LIM concluded" (switch on + rebuilt app).


