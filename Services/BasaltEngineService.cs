using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;

namespace FluxMux.Avalonia.Services
{
	/// <summary>
	/// Basalt engine support. Basalt (https://basalt.jgulfo.com, github.com/jesdga95/basalt) is a
	/// fast local inference engine for NVIDIA Blackwell GPUs that exposes the same OpenAI- and
	/// Anthropic-compatible HTTP API as llama-server. Because the API surface is identical, the rest
	/// of AI-FluxMux (chat, routing, context management, updater) works unchanged; only the process
	/// launch differs.
	///
	/// Unlike llama-server (driven by a long CLI arg string), Basalt is driven by a JSON config file:
	///   bin/basalt serve --config basalt_config.json
	///
	/// Config schema (version 2):
	///   {
	///     "version": 2,
	///     "models": [ { "model": "path/to/model.basalt", "gpu": "0", "kv": "int8" } ],
	///     "engine": { "resident-experts": true },
	///     "server": { "port": 8080 }
	///   }
	///
	/// Additional CLI flags (passed after --config):
	///   --max-context N      context length (up to 1048576)
	///   --kv fp8|int8|bf16   KV cache precision
	///   --vision dynamic     dynamic vision (no VRAM held at rest)
	///   --spec 1             turn the DSpark drafter OFF (on by default)
	/// </summary>
	public static class BasaltEngineService
	{
		/// <summary>The engine identifier for Basalt (used in error messages and config keys).</summary>
		public const string EngineId = "basalt";

		/// <summary>
		/// True when the configured engine is Basalt. Defaults to false (llama-server) when the key
		/// is missing, so existing installs are unaffected.
		/// </summary>
		/// <summary>
		/// Resolves which engine to use for a given model file. The engine is determined purely by
		/// the model file extension: ".basalt" → Basalt, anything else (".gguf", ".bin", etc.) →
		/// llama-server. This lets mixed profiles (some .gguf, some .basalt) work without any
		/// user-facing engine selection — the server that opens is the one the model file needs.
		/// </summary>
		public static bool ResolveEngine(string modelPath)
		{
			string ext = Path.GetExtension(modelPath ?? string.Empty);
			return string.Equals(ext, ".basalt", StringComparison.OrdinalIgnoreCase);
		}

		/// <summary>
		/// Reads the model's native context length from a .basalt file's embedded GGUF metadata.
		/// The .basalt file has a 64 KiB header (magic "BASALTMF", version 2) followed by a table of
		/// named sections. The "meta" section holds JSON with a "gguf_kv" object containing the source
		/// GGUF metadata, including "n_ctx" (the model's trained context window). This is the
		/// model-agnostic source of truth for the max context — different Basalt models have different
		/// limits (262,144 to 1,048,576), so we read it from the file rather than hardcoding.
		/// Returns 0 when the file can't be read or the metadata is missing.
		/// </summary>
		public static int ReadBasaltMaxContext(string modelPath)
		{
			if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
			{
				System.Diagnostics.Debug.WriteLine($"[Basalt] ReadBasaltMaxContext: no file at {modelPath}");
				return 0;
			}

			try
			{
				using var fs = new FileStream(modelPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
				var header = new byte[64];
				if (fs.Read(header, 0, 64) != 64)
				{
					System.Diagnostics.Debug.WriteLine($"[Basalt] ReadBasaltMaxContext: short read on {modelPath}");
					return 0;
				}

				// Verify magic: "BASALTMF"
				if (header[0] != (byte)'B' || header[1] != (byte)'A' || header[2] != (byte)'S' ||
				    header[3] != (byte)'A' || header[4] != (byte)'L' || header[5] != (byte)'T' ||
				    header[6] != (byte)'M' || header[7] != (byte)'F')
				{
					return 0;
				}

				// n_sections is at offset 12 (after magic[8] + version[4])
				int nSections = BitConverter.ToInt32(header, 12);
				if (nSections <= 0 || nSections > 511)
				{
					return 0;
				}

				// Each SectionEntry is 128 bytes: name[64] + offset[8] + bytes[8] + sha256[32] + reserved[16]
				// The section table starts at offset 64 (after the FileHeader).
				const int entrySize = 128;
				int tableBytes = nSections * entrySize;
				if (tableBytes > 64 * 1024)
				{
					return 0;
				}

				var table = new byte[tableBytes];
				int read = 0;
				fs.Seek(64, SeekOrigin.Begin);
				while (read < tableBytes)
				{
					int n = fs.Read(table, read, tableBytes - read);
					if (n <= 0)
					{
						break;
					}
					read += n;
				}

				// Find the "meta" section
				long metaOffset = -1;
				int metaBytes = -1;
				for (int i = 0; i < nSections; i++)
				{
					int entryStart = i * entrySize;
					// name is the first 64 bytes (NUL-padded)
					int nameEnd = entryStart;
					while (nameEnd < entryStart + 64 && table[nameEnd] != 0)
					{
						nameEnd++;
					}
					string name = System.Text.Encoding.UTF8.GetString(table, entryStart, nameEnd - entryStart);
					if (name == "meta")
					{
						metaOffset = BitConverter.ToInt64(table, entryStart + 64);
						metaBytes = (int)BitConverter.ToInt64(table, entryStart + 72);
						break;
					}
				}

				if (metaOffset < 0 || metaBytes <= 0)
				{
					return 0;
				}

				// Read the meta section
				var metaBuf = new byte[metaBytes];
				fs.Seek(metaOffset, SeekOrigin.Begin);
				int metaRead = 0;
				while (metaRead < metaBytes)
				{
					int n = fs.Read(metaBuf, metaRead, metaBytes - metaRead);
					if (n <= 0)
					{
						break;
					}
					metaRead += n;
				}

				string metaJson = System.Text.Encoding.UTF8.GetString(metaBuf, 0, metaRead);
				var metaNode = JsonNode.Parse(metaJson);
				if (metaNode is not JsonObject metaObj)
				{
					return 0;
				}

				// The context length is in gguf_kv. Basalt models use a model-prefixed key
				// (e.g. "inkling2.context_length"), but some may use the standard "n_ctx" or
				// "context_length". Check all three, preferring the model-prefixed key.
				if (metaObj["gguf_kv"] is JsonObject ggufKv)
				{
					// 1. Standard keys first (n_ctx, context_length)
					if (ggufKv["n_ctx"] is JsonValue ctxVal && ctxVal.TryGetValue(out int ctx))
					{
						return ctx > 0 ? ctx : 0;
					}
					if (ggufKv["context_length"] is JsonValue ctxLenVal && ctxLenVal.TryGetValue(out int ctxLen))
					{
						return ctxLen > 0 ? ctxLen : 0;
					}

					// 2. Model-prefixed key (e.g. "inkling2.context_length", "flash-next.context_length")
					// Scan all keys for one ending in ".context_length" or ".n_ctx".
					foreach (var kvp in ggufKv)
					{
						if (kvp.Value is not JsonValue val)
						{
							continue;
						}
						string key = kvp.Key ?? string.Empty;
						if ((key.EndsWith(".context_length", StringComparison.OrdinalIgnoreCase) ||
						     key.EndsWith(".n_ctx", StringComparison.OrdinalIgnoreCase)) &&
						    val.TryGetValue(out int modelCtx))
						{
							System.Diagnostics.Debug.WriteLine($"[Basalt] ReadBasaltMaxContext: found " + key + " = " + modelCtx + " in " + modelPath);
                    return modelCtx > 0 ? modelCtx : 0;
						}
					}
				}

				// Dump all gguf_kv keys to a file so we can see what the actual key name is
				// when no context key is found. This is the diagnostic for the 131k-cap bug.
				try
					{
						var keyParts = new List<string>();
						if (metaObj["gguf_kv"] is JsonObject ggufKvForLog)
						{
							foreach (var kvp in ggufKvForLog)
							{
														string valStr = "?";
														if (kvp.Value is JsonValue jv)
														{
																					try { valStr = jv.ToString(); } catch { }
														}
														keyParts.Add((kvp.Key ?? "?") + "=" + valStr);
							}
						}
						var diagPath = Path.Combine(AppContext.BaseDirectory, "basalt_gguf_kv_diag.txt");
						File.AppendAllText(diagPath, "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] " + modelPath + "\r\n  " + string.Join("\r\n  ", keyParts) + "\r\n\r\n");
					}
					catch { }
				return 0;
			}
			catch
			{
				return 0;
			}
		}

		/// <summary>
		/// Reads the model's architecture shape from a .basalt file's embedded GGUF metadata, so the
		/// KV-cache estimate can use the sliding-window-aware path instead of the file-size heuristic.
		/// Mirrors the fields FluxMuxRuntimeService.GgufModelShape needs: block_count, embedding_length,
		/// attention head counts, key/value lengths, sliding_window, sliding_window_pattern, and loop
		/// count/start/end. Returns null when the file can't be read or the metadata is missing.
		/// </summary>
		public static BasaltModelShape? ReadBasaltModelShape(string modelPath)
		{
			if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
			{
				return null;
			}

			try
			{
				using var fs = new FileStream(modelPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
				var header = new byte[64];
				if (fs.Read(header, 0, 64) != 64)
				{
					return null;
				}

				if (header[0] != (byte)'B' || header[1] != (byte)'A' || header[2] != (byte)'S' ||
				    header[3] != (byte)'A' || header[4] != (byte)'L' || header[5] != (byte)'T' ||
				    header[6] != (byte)'M' || header[7] != (byte)'F')
				{
					return null;
				}

				int nSections = BitConverter.ToInt32(header, 12);
				if (nSections <= 0 || nSections > 511)
				{
					return null;
				}

				const int entrySize = 128;
				int tableBytes = nSections * entrySize;
				if (tableBytes > 64 * 1024)
				{
					return null;
				}

				var table = new byte[tableBytes];
				int read = 0;
				fs.Seek(64, SeekOrigin.Begin);
				while (read < tableBytes)
				{
					int n = fs.Read(table, read, tableBytes - read);
					if (n <= 0)
					{
						break;
					}
					read += n;
				}

				long metaOffset = -1;
				int metaBytes = -1;
				for (int i = 0; i < nSections; i++)
				{
					int entryStart = i * entrySize;
					int nameEnd = entryStart;
					while (nameEnd < entryStart + 64 && table[nameEnd] != 0)
					{
						nameEnd++;
					}
					string name = System.Text.Encoding.UTF8.GetString(table, entryStart, nameEnd - entryStart);
					if (name == "meta")
					{
						metaOffset = BitConverter.ToInt64(table, entryStart + 64);
						metaBytes = (int)BitConverter.ToInt64(table, entryStart + 72);
						break;
					}
				}

				if (metaOffset < 0 || metaBytes <= 0)
				{
					return null;
				}

				var metaBuf = new byte[metaBytes];
				fs.Seek(metaOffset, SeekOrigin.Begin);
				int metaRead = 0;
				while (metaRead < metaBytes)
				{
					int n = fs.Read(metaBuf, metaRead, metaBytes - metaRead);
					if (n <= 0)
					{
						break;
					}
					metaRead += n;
				}

				string metaJson = System.Text.Encoding.UTF8.GetString(metaBuf, 0, metaRead);
				var metaNode = JsonNode.Parse(metaJson);
				if (metaNode is not JsonObject metaObj)
				{
					return null;
				}

				if (metaObj["gguf_kv"] is not JsonObject ggufKv)
				{
					return null;
				}

				int blockCount = 0, embeddingLength = 0, headCount = 0, headCountKv = 0;
				int slidingWindow = 0, keyLength = 0, valueLength = 0, contextLength = 0;
				int loopCount = 0, loopStart = 0, loopEnd = 0;
				bool[] slidingWindowLayers = Array.Empty<bool>();

				// Scope to the main architecture prefix (e.g. "inkling2") so sub-architectures
				// (e.g. "inkling2.dspark.*") don't overwrite the main model's values. Model-agnostic:
				// the prefix comes from general.architecture, not a hardcoded model name.
				string archPrefix = string.Empty;
				if (ggufKv["general.architecture"] is JsonValue archVal && archVal.TryGetValue(out string archName))
				{
					archPrefix = archName + ".";
				}

				// True when the key belongs to the main architecture (not a sub-arch like ".dspark.").
				// A key is in-scope when it starts with "{arch}." and has no further dotted sub-arch
				// segment before the known field suffix. We check the field suffix directly and reject
				// keys that contain a sub-arch segment (a dot after the arch prefix that isn't the
				// start of a known field path).
				bool InScope(string key)
				{
					if (archPrefix.Length == 0 || !key.StartsWith(archPrefix, StringComparison.OrdinalIgnoreCase))
					{
						return false;
					}
					// Reject sub-architectures: keys like "{arch}.dspark.attention.head_count" have an
					// extra segment between the arch prefix and the field. Detect by checking whether
					// the remainder after the arch prefix starts with a known sub-arch-like segment
					// followed by a dot. The simplest robust check: the remainder must match one of
					// the known field paths exactly (no extra leading segment).
					string remainder = key.Substring(archPrefix.Length);
					return IsKnownFieldPath(remainder);
				}

				static bool IsKnownFieldPath(string remainder)
				{
					return remainder is
						"block_count" or
						"embedding_length" or
						"context_length" or
						"attention.head_count" or
						"attention.head_count_kv" or
						"attention.key_length" or
						"attention.value_length" or
						"attention.sliding_window" or
						"attention.sliding_window_pattern" or
						"sliding_window" or
						"loop.count" or
						"loop.start" or
						"loop.end";
				}

				foreach (var kvp in ggufKv)
				{
					string key = kvp.Key ?? string.Empty;
					if (!InScope(key))
					{
						continue;
					}
					string field = key.Substring(archPrefix.Length);
					if (kvp.Value is JsonValue val)
					{
						if (field == "block_count" && val.TryGetValue(out int bc)) blockCount = bc;
						else if (field == "embedding_length" && val.TryGetValue(out int el)) embeddingLength = el;
						else if (field == "context_length" && val.TryGetValue(out int cl)) contextLength = cl;
						else if (field == "attention.head_count" && val.TryGetValue(out int hc)) headCount = hc;
						else if (field == "attention.head_count_kv" && val.TryGetValue(out int hck)) headCountKv = hck;
						else if ((field == "attention.sliding_window" || field == "sliding_window") && val.TryGetValue(out int sw)) slidingWindow = sw;
						else if (field == "attention.key_length" && val.TryGetValue(out int kl)) keyLength = kl;
						else if (field == "attention.value_length" && val.TryGetValue(out int vl)) valueLength = vl;
						else if (field == "loop.count" && val.TryGetValue(out int lc)) loopCount = lc;
						else if (field == "loop.start" && val.TryGetValue(out int ls)) loopStart = ls;
						else if (field == "loop.end" && val.TryGetValue(out int le)) loopEnd = le;
					}
					else if (kvp.Value is JsonArray arr)
					{
						// Per-layer arrays: some models store head counts / sliding-window flags as
						// arrays (one entry per layer). Take the max for head counts (matching the
						// GGUF reader) and the full flag array for the sliding-window pattern.
						if (field == "attention.head_count")
						{
							int max = 0;
							for (int i = 0; i < arr.Count; i++)
							{
								if (arr[i] is JsonValue v && v.TryGetValue(out int iv) && iv > max) max = iv;
							}
							if (max > 0) headCount = max;
						}
						else if (field == "attention.head_count_kv")
						{
							int max = 0;
							for (int i = 0; i < arr.Count; i++)
							{
								if (arr[i] is JsonValue v && v.TryGetValue(out int iv) && iv > max) max = iv;
							}
							if (max > 0) headCountKv = max;
						}
						else if (field == "attention.sliding_window_pattern" || field == "sliding_window_pattern")
						{
							var flags = new bool[arr.Count];
							for (int i = 0; i < arr.Count; i++)
							{
								flags[i] = arr[i] is JsonValue v && v.TryGetValue(out int iv) && iv != 0;
							}
							slidingWindowLayers = flags;
						}
					}
				}
				if (blockCount <= 0 || embeddingLength <= 0)
				{
					return null;
				}

				System.Diagnostics.Debug.WriteLine(
					$"[Basalt] ReadBasaltModelShape: {modelPath} blocks={blockCount} emb={embeddingLength} heads={headCount} kvHeads={headCountKv} sw={slidingWindow} swLayers={slidingWindowLayers.Length} key={keyLength} val={valueLength} loop={loopCount}[{loopStart}..{loopEnd})");

				return new BasaltModelShape
				{
					Architecture = "basalt",
					BlockCount = blockCount,
					EmbeddingLength = embeddingLength,
					ContextLength = contextLength,
					HeadCount = headCount,
					HeadCountKv = headCountKv,
					SlidingWindow = slidingWindow,
					SlidingWindowLayers = slidingWindowLayers,
					KeyLength = keyLength,
					ValueLength = valueLength,
					LoopCount = loopCount,
					LoopStart = loopStart,
					LoopEnd = loopEnd,
				};
			}
			catch
			{
				return null;
			}
		}

		/// <summary>
		/// Architecture shape read from a .basalt file's embedded GGUF metadata. Carries exactly the
		/// fields FluxMuxRuntimeService needs for the sliding-window-aware KV-cache estimate.
		/// </summary>
		public sealed class BasaltModelShape
		{
			public string Architecture { get; init; } = string.Empty;
			public int BlockCount { get; init; }
			public int EmbeddingLength { get; init; }
			public int ContextLength { get; init; }
			public int HeadCount { get; init; }
			public int HeadCountKv { get; init; }
			public int SlidingWindow { get; init; }
			public bool[] SlidingWindowLayers { get; init; } = Array.Empty<bool>();
			public int KeyLength { get; init; }
			public int ValueLength { get; init; }
			public int LoopCount { get; init; }
			public int LoopStart { get; init; }
			public int LoopEnd { get; init; }
		}

		/// <summary>
		/// Resolves the basalt.exe path. A configured path wins, then a search of the standard
		/// locations, then a sensible default.
		/// </summary>
		public static string ResolveBasaltPath(JsonObject root, string configPath)
		{
			string configuredPath = ReadString(root, "BasaltExecutablePath");
			if (!string.IsNullOrWhiteSpace(configuredPath) && File.Exists(configuredPath))
			{
				return Path.GetFullPath(configuredPath);
			}

			string configDir = Path.GetDirectoryName(configPath) ?? AppContext.BaseDirectory;
			string configParent = Directory.GetParent(configDir)?.FullName ?? configDir;
			string path = Directory.GetParent(configParent)?.FullName ?? configParent;

			var candidates = new List<string>();
			if (!string.IsNullOrWhiteSpace(configuredPath))
			{
				string? dir = Path.GetDirectoryName(configuredPath);
				if (!string.IsNullOrWhiteSpace(dir))
				{
					candidates.Add(Path.Combine(dir, "basalt.exe"));
				}
			}
			candidates.Add(Path.Combine(path, "basalt", "basalt.exe"));
			candidates.Add(Path.Combine(path, "basalt.exe"));
			candidates.Add(Path.Combine(configDir, "basalt.exe"));

			foreach (string candidate in candidates)
			{
				if (File.Exists(candidate))
				{
					return Path.GetFullPath(candidate);
				}
			}

			return Path.Combine(path, "basalt", "basalt.exe");
		}

		/// <summary>
		/// Generates a Basalt config file and returns the CLI arg string to launch the server.
		/// The config file is written to the log directory (outside the agent workspace) so it is
		/// never indexed by a coding agent.
		///
		/// Returns the arg string (e.g. "serve --config &lt;path&gt; --max-context 262144 --kv int8").
		/// Throws <see cref="BasaltConfigException"/> when the model file is missing or unusable.
		/// </summary>
		public static string BuildBasaltArgs(
			string modelPath,
			int port,
			JsonObject profile,
			JsonObject root,
			string logDirectory,
			bool visionEnabled)
		{
			if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
			{
				throw new BasaltConfigException("Basalt model file not found: " + modelPath);
			}

			// Basalt models are single .basalt files. A .gguf is a llama-server model and cannot be
			// loaded by Basalt — fail fast with a clear message.
			if (!modelPath.EndsWith(".basalt", StringComparison.OrdinalIgnoreCase))
			{
				throw new BasaltConfigException(
					"Basalt requires a .basalt model file, but the selected model is: " +
					Path.GetFileName(modelPath) +
					" (a .gguf is for llama-server). Download a Basalt pack (e.g. from Hugging Face) " +
					"and select it.");
			}

			// KV cache: prefer the per-profile BasaltKvCache (int8/fp8/bf16) so AutoTune can trial
		// it independently of the llama-server KV type. Fall back to LocalKvCacheTypeK (the
		// shared llama-server field) when BasaltKvCache is unset, preserving the old behaviour.
		// NormalizeKv maps the raw value to a Basalt-valid type for this model's architecture.
		string kvRaw = ReadString(profile, "BasaltKvCache");
		if (string.IsNullOrWhiteSpace(kvRaw))
		{
			kvRaw = ReadString(profile, "LocalKvCacheTypeK");
		}
		string kv = NormalizeKv(kvRaw, ReadBasaltArchitecture(modelPath));
			string gpu = ReadString(profile, "LocalMainGpu");
			if (string.IsNullOrWhiteSpace(gpu) || gpu.Equals("Auto", StringComparison.OrdinalIgnoreCase))
			{
				gpu = "0";
			}

			// resident-experts is the low-RAM mode that keeps a subset of routed experts on the
			// card; it requires an expert profile file (data/profiles or --expert-profile). Most
			// Basalt models (including Qwen4) are self-contained and do NOT ship a profile, so the
			// default must be OFF — forcing it on makes the engine look for a profile that doesn't
			// exist and fail to load. Users who have a profile and want the low-RAM mode can enable
			// it via the profile's BasaltResidentExperts key.
			bool residentExperts = ReadBool(profile, "BasaltResidentExperts", fallback: false);
			// mmap-experts is OFF by default. It is only meaningful for MoE models (where experts
			// can spill to system RAM on smaller cards). For non-MoE models, --mmap-experts is
			// NOT a no-op — it changes the expert-cache behavior and can trigger the "needs the
			// profile-filled VRAM expert tier" error. Enable it explicitly in the profile for
			// MoE models that need it (e.g. Qwen4 on smaller cards).
			bool mmapExperts = ReadBool(profile, "BasaltMmapExperts", fallback: false);
			string expertProfilePath = ReadString(profile, "BasaltExpertProfilePath");
			int maxContext = ReadInt(profile, "OverrideContext", fallback: 262144);
			// DSpark speculation: the speculative dropdown (LocalVariantSpecType) is the single
			// source of truth. "Disabled" turns it off (--spec 1); "Auto" (or anything else)
			// leaves it on. The legacy BasaltSpec bool is honoured as a fallback when the
			// dropdown value is unset, so older profiles keep working.
			string specType = ReadString(profile, "LocalVariantSpecType");
			bool specOn;
			if (string.Equals(specType, "Disabled", StringComparison.OrdinalIgnoreCase))
			{
				specOn = false;
			}
			else if (string.IsNullOrWhiteSpace(specType))
			{
				specOn = ReadBool(profile, "BasaltSpec", fallback: true);
			}
			else
			{
				specOn = true;
			}
			// max-running: the most requests that run at once. The engine's default is the
			// model's maximum (often 64), which reserves a full-context KV slot for each —
			// on a large-context MoE model that eats the VRAM the expert cache needs and
			// causes "no VRAM left for the expert cache." A single-user chat app only needs
			// one slot; 4 slots reserves 4x the KV cache VRAM. Default to 1. Users who want
			// more parallel conversations can raise it via the profile's BasaltMaxRunning key.
			int maxRunning = ReadInt(profile, "BasaltMaxRunning", fallback: 1);
			// expert-cache: how many expert blobs to keep resident in VRAM. Some MoE builds
			// (e.g. Qwen4 35B-A3B) fail in the default "auto" mode with "needs the profile-filled
			// VRAM expert tier" — the engine can't size the tier without a profile. An explicit
			// small value (32) lets the engine size the tier deterministically. The KV cache
			// takes most of the VRAM, leaving only ~0.07 GiB for the expert cache, so 32 slots
			// (0.06 GiB) fits. Users can raise it if they get "ExpertCache: N slots ... but only
			// X GiB of VRAM is free."
			// expert-cache: how many expert blobs to keep resident in VRAM. Use "auto" by default
			// (expertCache == 0) so the engine sizes the tier to fit the available VRAM. A fixed
			// size (e.g. 32) can fail with "only N fit" if the available VRAM is too small.
			// (12/15: model-specific workaround for the "needs the profile-filled VRAM expert tier"
		// bug. Some MoE builds (notably Qwen4-35B-A3B, arch "qwen4exp") fail in the default
		// "auto" mode: the engine can't size the VRAM expert tier without a profile file, and
		// demands one even on a large card where every expert fits in VRAM (Basalt issue #1256).
		// Setting an explicit small value (32) lets the engine size the tier deterministically,
		// bypassing the profile requirement. This is a WORKAROUND for an upstream engine bug —
		// the engine really should not need the tier at all when all experts fit. We only apply
		// it when the user has NOT set BasaltExpertCache explicitly, so a user's own choice
		// (including "auto" or a custom size) always wins. The value is a small fixed slot count
		// (~0.06 GiB), NOT scaled to card memory — a large value would re-introduce the
		// "only N fit" failure and steal VRAM from the KV cache.)
		int expertCache = ReadInt(profile, "BasaltExpertCache", fallback: -1);
		if (expertCache < 0)
		{
			// User did not set BasaltExpertCache. Check if this is a model known to hit the bug.
			string arch = ReadBasaltArchitecture(modelPath);
			if (arch == "qwen4exp")
			{
				expertCache = 32;
				System.Diagnostics.Debug.WriteLine(
					"[Basalt] " + Path.GetFileName(modelPath) + " (arch=" + arch +
					"): auto-applying expert-cache=32 as a workaround for the 'needs the profile-filled " +
					"VRAM expert tier' bug (Basalt #1256). Set BasaltExpertCache in the profile to override.");
			}
			else
			{
				expertCache = 0; // "auto" — the normal default for other models.
			}
		}

			// prefill chunk size: controls how much context is processed in one prefill batch.
			// Default is "auto" (0), which lets Basalt size chunks dynamically based on free VRAM.
			// A fixed value (e.g. 4096) can improve throughput on some models by reducing overhead,
			// but may cause OOM on tight cards. Only include when explicitly set (> 0).
			int prefillChunk = ReadInt(profile, "BasaltPrefillChunk", fallback: 0);

			// YaRN context extension: the profile's "Extend context into RAM" checkbox sets
			// LocalRopeScaling="yarn" and LocalRopeScale=<factor>. For llama-server these are
			// passed as --rope-scaling/--rope-scale CLI args; for Basalt they go into the model
			// entry of the JSON config. Only include them when the user has explicitly enabled
			// YaRN (LocalRopeScaling is set and not "Auto") AND the requested context exceeds
			// the model's native context — otherwise YaRN adds nothing and Basalt may reject
			// it. Many Basalt models already ship with large native context (262K-1M), so this
			// is a no-op for most profiles; it only activates when the user has raised Context
			// past the native window and ticked the YaRN checkbox.
			string ropeScaling = ReadString(profile, "LocalRopeScaling");
			double ropeScale = ReadDouble(profile, "LocalRopeScale", fallback: 0.0);
			bool useYarn = !string.IsNullOrWhiteSpace(ropeScaling)
				&& !ropeScaling.Equals("Auto", StringComparison.OrdinalIgnoreCase)
				&& ropeScale > 0.0;

			// Cap the requested context at the model's native context — but only when YaRN is
			// NOT enabled. The profile's OverrideContext is a llama-server concept (it can be
			// pushed past the trained length via YaRN). When YaRN is off, requesting more
			// context than the model was trained for forces Basalt to allocate a KV cache it
			// can't use well (and on a tight card, to spill it to RAM). When YaRN is on, the
			// user has explicitly asked to extend past the native window, so we keep the
			// requested context and let Basalt's rope-scaling handle the extension.
			// Many Basalt models already ship with large native context (262K-1M), so when
			// OverrideContext is at or below the native ceiling this is a no-op; it only
			// clamps the case where the profile asks for more than the model supports AND
			// YaRN is off. ReadBasaltMaxContext returns 0 when the metadata is missing, in
			// which case we keep the profile value untouched.
			int nativeContext = ReadBasaltMaxContext(modelPath);
			if (!useYarn && nativeContext > 0 && maxContext > nativeContext)
			{
				maxContext = nativeContext;
			}

			// NOTE: no auto-enable of mmap-experts here. Basalt already keeps the routed experts
			// on the card and spills only the least-routed ones to system RAM when the context
			// needs the room (the model card's "experts spilled to RAM as needed"). Forcing the
			// whole model through the OS page cache with --mmap-experts is far slower than that,
			// and the old "model file > 70% of free RAM" heuristic fired for nearly every large
			// model, silently dropping throughput well below the benchmark's "every expert on the
			// card" numbers. mmap-experts is now opt-in via the profile only.

			// Write the config to the log directory (runtime state, not part of the workspace).
			string configPath = Path.Combine(logDirectory, "basalt_config.json");
			var modelEntry = new JsonObject
			{
				["model"] = modelPath,
				["gpu"] = gpu,
				["kv"] = kv,
				["max-context"] = maxContext,
				["fit-max-tokens"] = true
			};

			// YaRN context extension (opt-in). Only included when the user has explicitly
			// enabled it AND the requested context exceeds the model's native context.
			// Basalt's rope-scaling/rope-scale settings are per-model, so they go in the
			// model entry. When the context fits the native window, YaRN adds nothing and
			// is omitted (matching the llama-server behavior where the checkbox is unticked).
			if (useYarn)
			{
				modelEntry["rope-scaling"] = ropeScaling.ToLowerInvariant();
				modelEntry["rope-scale"] = ropeScale;
			}

			var config = new JsonObject
			{
				["version"] = 2,
				["models"] = new JsonArray
				{
					modelEntry
				},
				["engine"] = new JsonObject
				{
					["resident-experts"] = residentExperts,
					["mmap-experts"] = mmapExperts,
					["max-running"] = maxRunning
				},
				["server"] = new JsonObject
				{
					["port"] = port
				}
			};
			// Add prefill chunk size if explicitly set (> 0). Default is "auto" (dynamic sizing).
			if (prefillChunk > 0)
			{
				var engineConfig = (JsonObject)config["engine"]!;
				engineConfig["prefill"] = prefillChunk;
			}
			// PLE/N-Gram table I/O mode: "ram" keeps the lookup table in fast DDR5 system RAM
			// (+10-25% overall speed); "nvme" streams from SSD (slower). Default is "ram".
			string pleIo = ReadString(profile, "BasaltPleIo");
			if (string.IsNullOrWhiteSpace(pleIo))
			{
				pleIo = "ram"; // Default to ram for best speed
			}
			var engineConfigForPle = (JsonObject)config["engine"]!;
			engineConfigForPle["ple-io"] = pleIo;
			// VRAM reserve in MiB: how much VRAM to leave free for the OS and other apps.
			// Setting this higher (e.g. 800) lets Basalt pack more MoE experts into VRAM
			// without spilling into Windows shared GPU memory. Default is 0 (engine default).
			int vramReserveMib = ReadInt(profile, "BasaltVramReserveMib", fallback: 0);
			if (vramReserveMib > 0)
			{
				var engineConfigForVram = (JsonObject)config["engine"]!;
				engineConfigForVram["vram-reserve-mib"] = vramReserveMib;
			}
			// Relaxed drafting: extra ~20% decode boost on non-greedy sampling. When enabled,
			// the drafter uses a relaxed acceptance threshold, generating more tokens per
			// forward pass at the cost of slightly lower quality on edge cases.
			// Default is 0 (off). Set to 0.5 for a typical boost.
			double relaxedDrafting = ReadDouble(profile, "BasaltRelaxedDrafting", fallback: 0.0);
			if (relaxedDrafting > 0.0)
			{
				var engineConfigForDraft = (JsonObject)config["engine"]!;
				engineConfigForDraft["relaxed-drafting"] = relaxedDrafting;
			}
			// Pass the expert profile path to the engine when mmap-experts or resident-experts
			// is on and a profile is specified. Without this, the engine looks in data/profiles/
			// (relative to its working dir) and fails if it's not there.
			if ((mmapExperts || residentExperts) && !string.IsNullOrWhiteSpace(expertProfilePath))
			{
				var engineConfig = (JsonObject)config["engine"]!;
				engineConfig["expert-profile"] = expertProfilePath;
			}
			// When mmap-experts is on, pass an expert-cache size. Use "auto" when the profile
			// doesn't specify a value (expertCache == 0), because a fixed size can fail with
			// "only N fit" if the available VRAM is too small. "auto" lets the engine size the
			// tier to fit the available VRAM.
			if (mmapExperts)
			{
				var engineConfig = (JsonObject)config["engine"]!;
				if (expertCache > 0)
				{
					engineConfig["expert-cache"] = expertCache;
				}
				else
				{
					engineConfig["expert-cache"] = "auto";
				}
			}
			File.WriteAllText(configPath, config.ToJsonString());

			var args = new List<string> { "serve", "--config", configPath };

			// Pass the .venv Python explicitly so basalt.exe uses the virtual environment
			// that has the serve/ and tools/ modules installed. Without this, basalt.exe
			// falls back to python3 (which on Windows is often a Microsoft Store stub) and
			// can't find the serve/ module.
			string basaltDir = Path.GetDirectoryName(ResolveBasaltPath(root, configPath: null)) ?? string.Empty;
			string venvPython = Path.Combine(basaltDir, ".venv", "Scripts", "python.exe");
			if (!string.IsNullOrWhiteSpace(basaltDir) && File.Exists(venvPython))
			{
				args.Add("--python");
				args.Add(venvPython);
			}

			if (mmapExperts)
			{
				args.Add("--mmap-experts");
			}
			if (maxContext > 0)
			{
				args.Add("--max-context");
				args.Add(maxContext.ToString(CultureInfo.InvariantCulture));
			}
			if (visionEnabled)
			{
				// Basalt's .basalt file already embeds the vision projector, so --vision dynamic
				// is the complete way to enable images (no separate mmproj file, unlike
				// llama-server). This is what makes the profile editor's "Images: Enable"
				// toggle actually take effect on .basalt models.
				args.Add("--vision");
				args.Add("dynamic");
			}
			if (!specOn)
			{
				args.Add("--spec");
				args.Add("1");
			}

			return string.Join(" ", args);
		}

		/// <summary>
		/// Reads the model's architecture (e.g. "qwen35", "inkling2") from a .basalt file's embedded
		/// GGUF metadata. Returns empty string when the file can't be read or the metadata is missing.
		/// </summary>
		public static string ReadBasaltArchitecture(string modelPath)
		{
			if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
			{
				return string.Empty;
			}

			try
			{
				using var fs = new FileStream(modelPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
				var header = new byte[64];
				if (fs.Read(header, 0, 64) != 64)
				{
					return string.Empty;
				}

				if (header[0] != (byte)'B' || header[1] != (byte)'A' || header[2] != (byte)'S' ||
				    header[3] != (byte)'A' || header[4] != (byte)'L' || header[5] != (byte)'T' ||
				    header[6] != (byte)'M' || header[7] != (byte)'F')
				{
					return string.Empty;
				}

				int nSections = BitConverter.ToInt32(header, 12);
				if (nSections <= 0 || nSections > 511)
				{
					return string.Empty;
				}

				const int entrySize = 128;
				int tableBytes = nSections * entrySize;
				if (tableBytes > 64 * 1024)
				{
					return string.Empty;
				}

				var table = new byte[tableBytes];
				int read = 0;
				fs.Seek(64, SeekOrigin.Begin);
				while (read < tableBytes)
				{
					int n = fs.Read(table, read, tableBytes - read);
					if (n <= 0)
					{
						break;
					}
					read += n;
				}

				long metaOffset = -1;
				int metaBytes = -1;
				for (int i = 0; i < nSections; i++)
				{
					int entryStart = i * entrySize;
					int nameEnd = entryStart;
					while (nameEnd < entryStart + 64 && table[nameEnd] != 0)
					{
						nameEnd++;
					}
					string name = System.Text.Encoding.UTF8.GetString(table, entryStart, nameEnd - entryStart);
					if (name == "meta")
					{
						metaOffset = BitConverter.ToInt64(table, entryStart + 64);
						metaBytes = (int)BitConverter.ToInt64(table, entryStart + 72);
						break;
					}
				}

				if (metaOffset < 0 || metaBytes <= 0)
				{
					return string.Empty;
				}

				var metaBuf = new byte[metaBytes];
				fs.Seek(metaOffset, SeekOrigin.Begin);
				int metaRead = 0;
				while (metaRead < metaBytes)
				{
					int n = fs.Read(metaBuf, metaRead, metaBytes - metaRead);
					if (n <= 0)
					{
						break;
					}
					metaRead += n;
				}

				string metaJson = System.Text.Encoding.UTF8.GetString(metaBuf, 0, metaRead);
				var metaNode = JsonNode.Parse(metaJson);
				if (metaNode is not JsonObject metaObj)
				{
					return string.Empty;
				}

				if (metaObj["gguf_kv"] is JsonObject ggufKv &&
				    ggufKv["general.architecture"] is JsonValue archVal &&
				    archVal.TryGetValue(out string archName))
				{
					return archName?.Trim() ?? string.Empty;
				}

				return string.Empty;
			}
			catch
			{
				return string.Empty;
			}
		}

		private static string NormalizeKv(string raw, string architecture)
		{
			// Basalt accepts different KV types per model. The engine rejects any KV type the
			// model doesn't support (e.g. Qwen NVFP4 models only accept fp16, int8 or nvfp4;
			// Inkling-2 accepts fp8). Map llama-style KV types to the nearest Basalt one that
			// the model actually supports.
			//
			// Per-model optimal types (from the Basalt configuration reference):
			//   - Flash-Next: int8 halves VRAM, but k8v4/k8v5 are smaller still (k8v5 is
			//     ~45% of fp16). So Flash-Next can use the low-VRAM k8v* types.
			//   - Qwen3.8-27B / Qwen3.6-35B-A3B: nvfp4 is ~1/4 the memory of fp16.
			//   - Inkling 2 Mini: fp8 halves the full-attention caches, nvfp4 is smallest.
			//   - Qwen3.5 / Qwen3.5-MoE / Qwen4-Exp: only fp16, int8, nvfp4 (no fp8).
			string arch = (architecture ?? string.Empty).Trim().ToLowerInvariant();
			bool isFlashNext = arch.Contains("flash", StringComparison.OrdinalIgnoreCase)
				|| arch.Contains("next", StringComparison.OrdinalIgnoreCase);
			bool supportsFp8 = arch != "qwen35" && arch != "qwen35moe" && arch != "qwen4exp";
			// k8v4/k8v5 (hybrid KV) are documented for Flash-Next. We allow them for any
			// model that is not a Qwen variant (Qwen models reject them), and they are the
			// recommended low-VRAM choice for Flash-Next.
			bool supportsHybridKv = isFlashNext
				|| (arch != "qwen35" && arch != "qwen35moe" && arch != "qwen4exp" && arch != "qwen38" && arch != "qwen36");

			switch (raw.Trim().ToLowerInvariant())
			{
				case "fp8":
				case "q8_0":
				case "q8_1":
					// fp8 is only valid for models that support it (e.g. Inkling-2). For Qwen
					// models, fall back to int8 (the closest supported type).
					return supportsFp8 ? "fp8" : "int8";
				case "int8":
					return "int8";
				case "nvfp4":
					return "nvfp4";
				case "k8v4":
				case "k8v5":
					// Hybrid KV (smaller than int8). Only for models that support it; otherwise
					// fall back to int8 so the engine doesn't reject the launch.
					return supportsHybridKv ? raw.Trim().ToLowerInvariant() : "int8";
				case "q4_0":
				case "q5_0":
				case "q5_1":
					// llama.cpp's low-VRAM KV types. Basalt has no q4/q5 KV; the closest
					// supported low-VRAM types are the hybrid k8v* (when available) or int8.
					return supportsHybridKv ? "k8v5" : "int8";
				case "bf16":
				case "f16":
					return "fp16";
				default:
					// int8 is the safe default (smaller than fp16, more accurate than fp8).
					return "int8";
			}
		}

		private static string ReadString(JsonObject root, string key)
		{
			if (root is null || string.IsNullOrWhiteSpace(key))
			{
				return string.Empty;
			}
			try
			{
				if (root[key] is not JsonNode node)
				{
					return string.Empty;
				}
				if (node is JsonValue)
				{
					// Handle JSON strings, numbers, and booleans. GetValue<string>() only works
					// for JSON string values; a number or boolean would throw. Use the raw JSON
					// text so all scalar types are read correctly.
					try
					{
						return node.ToJsonString().Trim().Trim('"');
					}
					catch
					{
						return string.Empty;
					}
				}
				return string.Empty;
			}
			catch
			{
				return string.Empty;
			}
		}

		private static bool ReadBool(JsonObject root, string key, bool fallback)
		{
			// Handle JSON boolean values directly (e.g. "BasaltMmapExperts": true), not just
			// string values ("true"). ReadString only reads JSON string values, so a boolean
			// stored without quotes would otherwise fall through to the fallback.
			if (root[key] is JsonValue boolNode)
			{
				try
				{
					if (boolNode.GetValueKind() == System.Text.Json.JsonValueKind.True)
					{
						return true;
					}
					if (boolNode.GetValueKind() == System.Text.Json.JsonValueKind.False)
					{
						return false;
					}
				}
				catch
				{
					// Fall through to string parsing below.
				}
			}
			string s = ReadString(root, key);
			if (string.IsNullOrWhiteSpace(s))
			{
				return fallback;
			}
			return s.Equals("true", StringComparison.OrdinalIgnoreCase) || s == "1";
		}

		private static int ReadInt(JsonObject root, string key, int fallback)
		{
			string s = ReadString(root, key);
			if (string.IsNullOrWhiteSpace(s))
			{
				return fallback;
			}

			// Handle both integer and decimal values (e.g. "1048576" or "1048576.0").
			// If the value is a decimal, truncate to the integer part.
			if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int result))
			{
				return result;
			}

			if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double doubleResult))
			{
				return (int)doubleResult;
			}

			return fallback;
		}

		private static double ReadDouble(JsonObject root, string key, double fallback)
		{
			string s = ReadString(root, key);
			if (string.IsNullOrWhiteSpace(s))
			{
				return fallback;
			}
			if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double result))
			{
				return result;
			}
			return fallback;
		}

		/// <summary>Raised when a Basalt launch cannot be prepared (missing/invalid model, etc.).</summary>
		public sealed class BasaltConfigException : Exception
		{
			public BasaltConfigException(string message) : base(message)
			{
			}
		}
	}
}
