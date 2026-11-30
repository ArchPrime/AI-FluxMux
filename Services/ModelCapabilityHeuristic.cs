using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace FluxMux.Avalonia.Services;

/// <summary>
/// How confidently the heuristic identified a model's capabilities.
/// </summary>
public enum ModelCapabilityConfidence
{
	/// <summary>A known model family matched by name — capabilities are certain.</summary>
	High,

	/// <summary>The GGUF chat template declared the capability markers — capabilities are reliable.</summary>
	Medium,

	/// <summary>No name match and no template markers found; safe fallback settings were used.</summary>
	Low,

	/// <summary>The model file could not be read or had no readable template; safe fallback used.</summary>
	Unknown,
}

/// <summary>
/// The capability + launch-setting decisions the heuristic derived for one model.
/// </summary>
public sealed record ModelCapabilityProfile
{
	/// <summary>True when the model supports native Jinja tool calling (pass <c>--jinja</c>).</summary>
	public bool SupportsToolCalls { get; init; }

	/// <summary>True when the template accepts a <c>reasoning_effort</c> override.</summary>
	public bool SupportsReasoningEffort { get; init; }

	/// <summary>True when the template emits thinking/reasoning blocks.</summary>
	public bool HasThinking { get; init; }

	/// <summary>True when the model is likely a vision (multimodal) model (keep <c>--mmproj</c> relevant).</summary>
	public bool VisionLikely { get; init; }

	/// <summary>How confident the detection is.</summary>
	public ModelCapabilityConfidence Confidence { get; init; }

	/// <summary>
	/// A short human-readable line for the diagnostics window: what was detected and, when the
	/// confidence is Low/Unknown, that the capability heuristics may need updating. Empty when
	/// confidence is High (nothing to warn about).
	/// </summary>
	public string? DiagnosticsNote { get; init; }

	/// <summary>True when the profile is a fallback (Low/Unknown confidence).</summary>
	public bool IsFallback => Confidence is ModelCapabilityConfidence.Low or ModelCapabilityConfidence.Unknown;

	/// <summary>A profile that enables nothing and asks the user to review the heuristics.</summary>
	public static ModelCapabilityProfile Fallback(string modelStem, string reason) => new()
	{
		SupportsToolCalls = false,
		SupportsReasoningEffort = false,
		HasThinking = false,
		VisionLikely = false,
		Confidence = ModelCapabilityConfidence.Unknown,
		DiagnosticsNote =
			$"Model capability detection fell back to safe defaults for '{modelStem}' ({reason}). " +
			"Tool calling / reasoning settings may be sub-optimal. " +
			"Update the model capability heuristics (ModelCapabilityHeuristic) to recognize this model.",
	};
}

/// <summary>
/// Heuristic detection of a local model's capabilities from its GGUF header (architecture +
/// <c>tokenizer.chat_template</c>) and filename, instead of hardcoding each model family.
///
/// Design goals (29 Nov):
/// <list type="bullet">
/// <item>Give the CORRECT outcomes for the known models (Qwen 3.x, Inkling 2) — matching what the
/// previous name-based logic produced, so nothing regresses.</item>
/// <item>For an unrecognized model, derive capabilities from the template's own markers
/// (<c>tool_call</c>, <c>reasoning_effort</c>, thinking tags) when present.</item>
/// <item>When neither a name match nor template markers are found, use SAFE fallback settings and
/// surface a diagnostics warning that the heuristics need updating.</item>
/// </list>
///
/// SAFETY: the chat template is read in memory only and is NEVER written to disk. A vision build's
/// template embeds a live <c>media_marker</c> / <c>__media_</c> token; persisting it into the
/// workspace would let the coding agent read it back and self-poison the running llama-server
/// session. This class only inspects marker PRESENCE (boolean), never the marker text.
/// </summary>
public static class ModelCapabilityHeuristic
{
	/// <summary>
	/// Detects capabilities for <paramref name="modelPath"/>.
	/// </summary>
	/// <param name="modelPath">Full path to the .gguf file.</param>
	/// <param name="architecture">The GGUF <c>general.architecture</c> value (may be empty).</param>
	/// <param name="chatTemplate">The GGUF <c>tokenizer.chat_template</c> (may be empty). Inspected in
	/// memory only; never persisted.</param>
	public static ModelCapabilityProfile Detect(string modelPath, string architecture, string chatTemplate)
	{
		string stem = GetStem(modelPath);
		string arch = (architecture ?? string.Empty).ToLowerInvariant();
		string template = chatTemplate ?? string.Empty;

		// 1) Known model families — highest confidence, guaranteed-correct outcomes.
		ModelCapabilityProfile? known = MatchKnown(stem, arch, template);
		if (known is not null)
		{
			return known;
		}

		// 2) Template-driven detection: trust the markers the template itself declares.
		bool toolCall = template.Contains("tool_call", StringComparison.Ordinal)
						|| template.Contains("tools", StringComparison.Ordinal)
						|| template.Contains("tool_calls", StringComparison.Ordinal)
						|| template.Contains("function_call", StringComparison.Ordinal)
						|| template.Contains("function_calls", StringComparison.Ordinal)
						|| template.Contains("<tool_call", StringComparison.OrdinalIgnoreCase)
						|| template.Contains("<function=", StringComparison.OrdinalIgnoreCase)
						|| template.Contains("tool_call_id", StringComparison.Ordinal)
						|| template.Contains("tool_call_id", StringComparison.OrdinalIgnoreCase);
		bool reasoningEffort = template.Contains("reasoning_effort", StringComparison.Ordinal)
						|| template.Contains("reasoning_effort", StringComparison.OrdinalIgnoreCase);
		bool thinking = template.Contains("enable_thinking", StringComparison.Ordinal)
						|| template.Contains("reasoning_content", StringComparison.Ordinal)
						|| template.Contains("<think", StringComparison.OrdinalIgnoreCase)
						|| template.Contains("content_thinking", StringComparison.Ordinal)
						|| template.Contains("<|think", StringComparison.OrdinalIgnoreCase)
						|| template.Contains("<|reasoning", StringComparison.OrdinalIgnoreCase);
		bool vision = template.Contains("vision_start", StringComparison.Ordinal)
						|| template.Contains("media_marker", StringComparison.Ordinal)
						|| LooksLikeVisionModelName(stem)
						|| arch.Contains("vl", StringComparison.Ordinal);

		if (template.Length > 0 && (toolCall || reasoningEffort || thinking))
		{
			// The template declared at least one capability marker — medium confidence.
			return new ModelCapabilityProfile
			{
				SupportsToolCalls = toolCall,
				SupportsReasoningEffort = reasoningEffort,
				HasThinking = thinking,
				VisionLikely = vision,
				Confidence = ModelCapabilityConfidence.Medium,
				DiagnosticsNote = toolCall
					? null
					: $"No tool-call markers found in the chat template for '{stem}'; tool calling disabled. " +
					  "If this model supports tools, update the model capability heuristics.",
			};
		}

		// 3) No name match, no usable template markers — safe fallback + warning.
		string reason = template.Length == 0
			? "no readable chat template in the GGUF header"
			: "no capability markers recognized in the chat template";
		return ModelCapabilityProfile.Fallback(stem, reason);
	}

	/// <summary>
	/// Matches a known model family and returns its certain capability profile, or null when the
	/// model is not in the known table.
	/// </summary>
	private static ModelCapabilityProfile? MatchKnown(string stem, string arch, string template)
	{
		bool isQwen3 = stem.Contains("qwen3", StringComparison.OrdinalIgnoreCase) || arch.Contains("qwen3", StringComparison.Ordinal);
		if (isQwen3)
		{
			// Qwen 3.x: native Jinja tool calling + reasoning_effort + thinking. The Qwen 3.x family
			// supports vision (e.g. the Qwen 3.8 27B quants ship with mmproj projectors alongside them,
			// even when the filename has no "-vl"). VisionLikely reports the family capability; the
			// actual --mmproj flag is still driven by on-disk projector discovery, so a text-only
			// profile without a projector is unaffected.
			bool vision = true;
			return new ModelCapabilityProfile
			{
				SupportsToolCalls = true,
				SupportsReasoningEffort = true,
				HasThinking = true,
				VisionLikely = vision,
				Confidence = ModelCapabilityConfidence.High,
				DiagnosticsNote = null,
			};
		}

		bool isQwen2 = stem.Contains("qwen", StringComparison.OrdinalIgnoreCase) || arch.Contains("qwen", StringComparison.Ordinal);
		if (isQwen2)
		{
			// Qwen 2.x: tool calling via the qwen template; thinking not guaranteed. The Qwen family
			// supports vision (VL variants + mmproj sidecars), so report the family capability. The
			// actual --mmproj flag is still driven by on-disk projector discovery.
			bool vision = true;
			return new ModelCapabilityProfile
			{
				SupportsToolCalls = true,
				SupportsReasoningEffort = template.Contains("reasoning_effort", StringComparison.Ordinal),
				HasThinking = template.Contains("enable_thinking", StringComparison.Ordinal) || template.Contains("reasoning_content", StringComparison.Ordinal),
				VisionLikely = vision,
				Confidence = ModelCapabilityConfidence.High,
				DiagnosticsNote = null,
			};
		}

		// Inkling 2 Mini: wraps thinking as <|content_thinking|> ~ reasoning_content ~ <|end_message|>;
		// its template never reads enable_thinking, so Reasoning Off sends the lowest effort level.
		// Tool calling is enabled (Jinja). Vision is supported (an mmproj projector ships alongside
		// the model), so VisionLikely is true. Matches the previous name-based behaviour.
		if (stem.Contains("inkling", StringComparison.OrdinalIgnoreCase) || arch.Contains("inkling", StringComparison.Ordinal))
		{
			return new ModelCapabilityProfile
			{
				SupportsToolCalls = true,
				SupportsReasoningEffort = true,
				HasThinking = true,
				VisionLikely = true,
				Confidence = ModelCapabilityConfidence.High,
				DiagnosticsNote = null,
			};
		}

		// Llama 3.x: tool calling via the llama3 template.
		if (stem.Contains("llama", StringComparison.OrdinalIgnoreCase) || arch.Contains("llama", StringComparison.Ordinal))
		{
			return new ModelCapabilityProfile
			{
				SupportsToolCalls = true,
				SupportsReasoningEffort = template.Contains("reasoning_effort", StringComparison.Ordinal),
				HasThinking = template.Contains("reasoning_content", StringComparison.Ordinal),
				VisionLikely = LooksLikeVisionModelName(stem),
				Confidence = ModelCapabilityConfidence.High,
				DiagnosticsNote = null,
			};
		}

		// Gemma 2/3: tool calling via the gemma template (function_call markers).
		if (stem.Contains("gemma", StringComparison.OrdinalIgnoreCase) || arch.Contains("gemma", StringComparison.Ordinal))
		{
			return new ModelCapabilityProfile
			{
				SupportsToolCalls = true,
				SupportsReasoningEffort = template.Contains("reasoning_effort", StringComparison.Ordinal),
				HasThinking = template.Contains("enable_thinking", StringComparison.Ordinal) || template.Contains("reasoning_content", StringComparison.Ordinal),
				VisionLikely = LooksLikeVisionModelName(stem),
				Confidence = ModelCapabilityConfidence.High,
				DiagnosticsNote = null,
			};
		}

		// Mistral / Mixtral: tool calling via the mistral template.
		if (stem.Contains("mistral", StringComparison.OrdinalIgnoreCase) || stem.Contains("mixtral", StringComparison.OrdinalIgnoreCase) || arch.Contains("mistral", StringComparison.Ordinal))
		{
			return new ModelCapabilityProfile
			{
				SupportsToolCalls = true,
				SupportsReasoningEffort = template.Contains("reasoning_effort", StringComparison.Ordinal),
				HasThinking = template.Contains("reasoning_content", StringComparison.Ordinal),
				VisionLikely = LooksLikeVisionModelName(stem),
				Confidence = ModelCapabilityConfidence.High,
				DiagnosticsNote = null,
			};
		}

		// DeepSeek: tool calling via the deepseek template.
		if (stem.Contains("deepseek", StringComparison.OrdinalIgnoreCase) || arch.Contains("deepseek", StringComparison.Ordinal))
		{
			return new ModelCapabilityProfile
			{
				SupportsToolCalls = true,
				SupportsReasoningEffort = template.Contains("reasoning_effort", StringComparison.Ordinal),
				HasThinking = template.Contains("reasoning_content", StringComparison.Ordinal) || template.Contains("<think", StringComparison.OrdinalIgnoreCase),
				VisionLikely = LooksLikeVisionModelName(stem),
				Confidence = ModelCapabilityConfidence.High,
				DiagnosticsNote = null,
			};
		}

		// Phi-3/4: tool calling via the phi template.
		if (stem.Contains("phi-", StringComparison.OrdinalIgnoreCase) || stem.Contains("phi3", StringComparison.OrdinalIgnoreCase) || stem.Contains("phi4", StringComparison.OrdinalIgnoreCase) || arch.Contains("phi", StringComparison.Ordinal))
		{
			return new ModelCapabilityProfile
			{
				SupportsToolCalls = true,
				SupportsReasoningEffort = template.Contains("reasoning_effort", StringComparison.Ordinal),
				HasThinking = template.Contains("reasoning_content", StringComparison.Ordinal),
				VisionLikely = LooksLikeVisionModelName(stem),
				Confidence = ModelCapabilityConfidence.High,
				DiagnosticsNote = null,
			};
		}

		// Yi: tool calling via the yi template.
		if (stem.Contains("yi-", StringComparison.OrdinalIgnoreCase) || stem.Contains("yi1", StringComparison.OrdinalIgnoreCase) || stem.Contains("yi2", StringComparison.OrdinalIgnoreCase) || arch.Contains("yi", StringComparison.Ordinal))
		{
			return new ModelCapabilityProfile
			{
				SupportsToolCalls = true,
				SupportsReasoningEffort = template.Contains("reasoning_effort", StringComparison.Ordinal),
				HasThinking = template.Contains("reasoning_content", StringComparison.Ordinal),
				VisionLikely = LooksLikeVisionModelName(stem),
				Confidence = ModelCapabilityConfidence.High,
				DiagnosticsNote = null,
			};
		}

		// Command-R / Command-R+: tool calling via the command-r template.
		if (stem.Contains("command-r", StringComparison.OrdinalIgnoreCase) || stem.Contains("command_r", StringComparison.OrdinalIgnoreCase) || arch.Contains("command", StringComparison.Ordinal))
		{
			return new ModelCapabilityProfile
			{
				SupportsToolCalls = true,
				SupportsReasoningEffort = false,
				HasThinking = false,
				VisionLikely = LooksLikeVisionModelName(stem),
				Confidence = ModelCapabilityConfidence.High,
				DiagnosticsNote = null,
			};
		}

		// Falcon: tool calling via the falcon template.
		if (stem.Contains("falcon", StringComparison.OrdinalIgnoreCase) || arch.Contains("falcon", StringComparison.Ordinal))
		{
			return new ModelCapabilityProfile
			{
				SupportsToolCalls = true,
				SupportsReasoningEffort = template.Contains("reasoning_effort", StringComparison.Ordinal),
				HasThinking = template.Contains("reasoning_content", StringComparison.Ordinal),
				VisionLikely = LooksLikeVisionModelName(stem),
				Confidence = ModelCapabilityConfidence.High,
				DiagnosticsNote = null,
			};
		}

		return null;
	}

	/// <summary>
	/// True when the filename suggests a vision (multimodal) model. Mirrors the existing
	/// <c>LooksLikeVisionModelName</c> checks so the heuristic and the launch flags agree.
	/// </summary>
	private static bool LooksLikeVisionModelName(string stem)
	{
		string s = stem.ToLowerInvariant();
		return s.Contains("qwen3-vl", StringComparison.Ordinal)
			|| s.Contains("-vl", StringComparison.Ordinal)
			|| s.Contains("vl-", StringComparison.Ordinal)
			|| s.Contains("mmproj", StringComparison.Ordinal)
			|| s.Contains("vision", StringComparison.Ordinal);
	}

	/// <summary>
	/// The model filename without extension/directory, for matching and diagnostics.
	/// </summary>
	private static string GetStem(string modelPath)
	{
		if (string.IsNullOrWhiteSpace(modelPath))
		{
			return string.Empty;
		}

		try
		{
			string fileName = Path.GetFileName(modelPath);
			int dot = fileName.LastIndexOf('.');
			return dot > 0 ? fileName[..dot] : fileName;
		}
		catch
		{
			return modelPath;
		}
	}
}

