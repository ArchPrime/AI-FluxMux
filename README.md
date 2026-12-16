# AI-FluxMux 0.4.3

Desktop router for local and cloud models. Designed for any OpenAI-compatible Client app (Cline, DeepSeek Harness, and similar). Extensive control, turn by turn, or per stored model profile, or via port rules, over model behavior. Model tuning wizard, model switch testing, YaRN context extension, Basalt model support, and more.

**Requirements:** Windows 10/11 (x64). No .NET install needed — the app is self-contained.

> **Optional prerequisites** (local models, Ollama, DeepSeek harness, cloud API keys, build-from-source) with download links: see [**prerequisites.md**](prerequisites.md).

## Features

- **One Port for local and cloud** — Cline, DeepSeek Harness, or any OpenAI-compatible Client app calls `http://127.0.0.1:5001`. AI-FluxMux talks to the local model server (llama-server or Basalt) on a private daemon port.
- **Local GGUF launch** — starts and stops the local model server (llama-server or Basalt), loads a saved model profile (Context, Images, reasoning, GPU/CPU), and parks the model when idle.
- **Basalt model support** — full support for Basalt-based models on NVIDIA cards. Basalt handles KV overflow to RAM natively, so context is not hard-limited by VRAM. AutoTune applies Basalt-specific logic: skip Fit-to-VRAM, use best cache type (f16/q8_0), Unlimited Cache RAM.
- **MoE vs dense model context management (new in 0.4.2)** — MoE models (Qwen4, etc.) now get correct context handling: conservative compaction ratio when token count is approximate, false context-overflow blocks fixed, mmap-experts auto-retry on launch failure, expert-cache defaults aligned, and resident-experts mode with file picker. Dense models continue using standard KV cache management.
- **Server type flags system (new in 0.4.2)** — settings UI now correctly greys out Basalt-specific options for llama-server models and vice versa. YaRN applies to both engines; Slots setting added for Basalt max-running control.
- **Basalt updater fixes (new in 0.4.2)** — updater uses same path resolver as launcher (single source of truth), refuses to install into llama-server folder, disposes download stream before extracting, batch update fixed, dialogs resizable.
- **Port rules (optional)** — watch a local Client-app turn for a hang, tool mill, repeated command, diagnostic dump, filling Context, or the model server still loading. Pause in time and offer **Send this turn anyway**, **End this turn**, **Let me steer**, or switch to a ready cloud. Turn the whole set off to forward without intervention. Cloud models do not use Port rules.
- **Compact and omit** — shorten older turns and stub older tool bodies on the pack forwarded to the model server. The Client app still has the full chat.
- **Route requests** — when the loaded local cannot take a turn, or a ready cloud would spare RAM, AI-FluxMux asks before switching. Overlay temperature / max tokens can apply without a reload.
- **Generation progress** — live progress bar that moves during thinking/prefill and generation phases, with data-driven prefill estimates and generation ETA.
- **One choice for who controls context compaction** — each model profile says whether AI-FluxMux (Port rules or the profile's own settings) or the Client app (Cline Auto compact, Harness's own shortening) shortens a chat that outgrows the Context. With the Client app, AI-FluxMux leaves the chat alone and only shortens it as a last resort at 95 % of the Context, so the turn still runs. Auto-compact now runs even without per-profile settings when prompt exceeds context.
- **Hail Mary rescue for a Client app that no longer responds** — rebuilds the stuck chat in the Client app's own files from AI-FluxMux's session note and reopens it (Cline's compaction file; Harness's session log, with Harness stopped and reopened on the same chat). Other Client apps are added as `RescueAdapters` in `fluxmux_config.json` (see `rescue-adapters.example.json`). Banner auto-dismisses when chat continues for 2 turns without context warning.
- **Improved chat handover brief (new in 0.4.2)** — handover brief generation refined and validated against real Cline sessions. Better fact extraction, cleaner dialogue formatting, proper XML wrapper stripping.
- **YaRN context extension** — extend a local model's context far beyond its VRAM budget, up to 1M tokens, by spilling the KV cache into system RAM.
- **AutoTune speed optimizations** — AutoTune now tunes threads, Flash Attention, Cache Reuse, and Reasoning Preserve based on the user's priority order. When Speed is the top priority, AutoTune uses more threads, enables Flash Attention (llama-server), increases Cache Reuse, and disables Reasoning Preserve. When Context is the top priority, AutoTune uses fewer threads, decreases Cache Reuse, and respects the maximum context the hardware can support.
- **VIBE STATE distilled** — the session note's State line is now a distilled "where are we" line instead of a verbatim echo of the person's last two messages. System-generated noise is stripped from the task and steer lines.
- **Stability and UI fixes (new in 0.4.2)** — fixed UI freeze during AutoTune, garbled telemetry graph, stale status bar after AutoTune, stale steering/recovery status messages, startup freeze (GetInstalledLocalServers moved to background thread), multiple concurrent launch loops prevented, RAM/VRAM flushed before launching different model, missing-file launch failures surfaced clearly.
- **In-app Help** — install, llama-server/Basalt, Cline, Harness, and Port rules. Setting Help links keep a stable topic id so a later Help text update does not break the jump.

## Changelog

### 0.4.3-beta
- **Calibration sweep improvements** — uniform 4K intervals for smooth curves on all context sizes; algorithmic depth scaling based on model context limit; per-step progress reporting in diagnostic bar ("Calibrating {model}: {depth} context...").
- **Progress bar fixes** — prefilling and generating animations restored; root cause was `_userHasSentFirstMessage` guard never set and `_prefillCycleActive` guard always true.
- **Overlays/Telemetry button** — button now toggles between "Overlays" and "Telemetry" based on current mode.
- **Force update tickbox** — tickbox now appears in update dialog; Basalt force update now works (includes `DownloadUrl` even when up to date).
- **Health button crash fix** — `CheckConnectionHealthAsync` wrapped in try/catch; now shows error message instead of crashing.
- **Basalt launch failure fix** — three cascading issues fixed: `uv.lock` location, Python package versions, `data/flags.toml` missing from `.venv`.

### 0.4.2-beta
- **MoE vs dense model context management** — MoE models (Qwen4, etc.) now get correct context handling: conservative compaction ratio when token count is approximate, false context-overflow blocks fixed, mmap-experts auto-retry on launch failure, expert-cache defaults aligned, and resident-experts mode with file picker. Dense models continue using standard KV cache management.
- **Server type flags system** — settings UI now correctly greys out Basalt-specific options for llama-server models and vice versa. YaRN applies to both engines; Slots setting added for Basalt max-running control.
- **Basalt updater fixes** — updater uses same path resolver as launcher (single source of truth), refuses to install into llama-server folder, disposes download stream before extracting, batch update fixed, dialogs resizable.
- **Improved chat handover brief** — handover brief generation refined and validated against real Cline sessions. Better fact extraction, cleaner dialogue formatting, proper XML wrapper stripping.
- **Stability and UI fixes** — fixed UI freeze during AutoTune, garbled telemetry graph, stale status bar after AutoTune, stale steering/recovery status messages, startup freeze (GetInstalledLocalServers moved to background thread), multiple concurrent launch loops prevented, RAM/VRAM flushed before launching different model, missing-file launch failures surfaced clearly.

## Install (Release zip)

1. Download the app zip. Use this direct link (it skips the GitHub releases page, whose asset list can fail to load):
   [AI-FluxMux-0.4.3.zip](https://github.com/ArchPrime/AI-FluxMux/releases/download/v0.4.3/AI-FluxMux-0.4.3.zip)
   It is about 85 MB. Do **not** use the "Source code (zip)" download on the repo's Code menu — that is the source to build from, not the app, and it has no ready-to-run exe.
2. Unzip it. You get a folder of files (no nested subfolder). Move or open that folder somewhere you own (for example `C:\AI-FluxMux`). Do not use Program Files — Help updates write next to the program, and Windows will refuse that there.
3. Double-click `FluxMux.Avalonia.exe` **inside that unzipped folder**. If Windows SmartScreen appears, choose **More info**, then **Run anyway**. This build is not code-signed.
4. Open the **Help** tab in AI-FluxMux and follow the instructions there. In a nutshell:
   - Install the latest `llama-server` version for your GPU (don't forget the CUDA DLLs if applicable). For Basalt models, the Basalt engine is required (minimum version 0.8 — earlier versions lack the changes required for reliable launch). You can have both installed; AI-FluxMux uses the correct engine per model.
   - Nominate your local GGUF models folder.
   - Point your Client app at `http://127.0.0.1:5001` (or whatever free port you prefer), model id `local`, API key `""`.
   - Do **not** point it at llama-server directly, or at a Harness web port (often 3080).

Settings are stored in `%AppData%\AI-FluxMux\`, not in the unzip folder.

llama-server (or Basalt), `.gguf` model files, and the Client app are separate downloads. Help names them.

Do not copy `fluxmux_config.json` or `fluxmux_secrets.json` from a development PC into this folder.

## Make a Release zip

Publishing into `artifacts\publish` is safe while the Debug window is open:

```
dotnet publish -c Release -p:PublishProfile=win-x64-selfcontained -o artifacts\publish\AI-FluxMux-0.4.3
```

Zip that folder. Do not launch the daily app from `artifacts\`.

## Build from source (developers)

.NET 10. Close AI-FluxMux, then `dotnet build` / `dotnet test` — that is the Debug launcher. `start-ai-fluxmux.cmd` in this folder builds Debug and starts the exe from the project directory so a Word-saved `Help.html` here is what the Help tab loads.

While the app is already running, send compile and test output aside so the live files are not overwritten (file-lock safety only; do not launch from this folder):

```
dotnet build -p:UseAppHost=false -o artifacts\test-ref
dotnet test -p:UseAppHost=false -o artifacts\test-ref
```

How to continue development without a long briefing is in [`AGENTS.md`](AGENTS.md).

## Licence

Copyright (c) 2026 by Paul King and Architecture Prime Ltd.

AI-FluxMux is licensed under the [PolyForm Noncommercial License 1.0.0](LICENSE). Commercial use requires a separate licence from Architecture Prime Ltd. Third-party components remain under their own terms (`THIRD-PARTY-NOTICES.md`).
