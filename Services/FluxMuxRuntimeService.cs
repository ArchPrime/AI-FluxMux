#pragma warning disable CS8600, CS8601, CS8602, CS8603, CS8604, CS8618, CS8619, CS8620, CS8622, CS8625
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace FluxMux.Avalonia.Services;

public sealed record SwitchBenchmarkRouteSelection(
    string RouteType,
    string Provider,
    string Model,
    string Variant,
    string DisplayName);

public sealed record LastServedRouteSnapshot(
    string Kind,
    string Provider,
    string Model,
    string UpdatedUtc);

public sealed record CloudRecommendSnapshot(
    string Status,
    string Reason,
    string UpdatedUtc,
    bool FailOnTimeout = false,
    string Source = "");

public sealed record LocalReloadRecommendSnapshot(
    string Status,
    string Reason,
    string Model,
    string Variant,
    string DisplayName,
    string UpdatedUtc,
    bool CompactRecommended = false,
    bool DestinationTight = false,
    bool ForwardCompactActive = false,
    bool CloudFailover = false,
    bool SpillCompact = false,
    bool DocumentContext = false,
    int DocumentContextTokens = 0,
    int DocumentContextTotal = 0,
    int SpillUrgency = 0);

public sealed class FluxMuxRuntimeService
{
	private sealed class ChatProbeResult
	{
		public bool IsSuccess { get; init; }

		public long LatencyMs { get; init; }

		public string Content { get; init; } = string.Empty;

		public string Details { get; init; } = string.Empty;

		public int? PromptTokens { get; init; }

		public int? CompletionTokens { get; init; }

		/// <summary>llama-server's own generation rate from the reply's "timings" block, when present.</summary>
		public double? PredictedPerSecond { get; init; }

		/// <summary>llama-server's prompt-reading rate from the reply's "timings" block, when present.</summary>
		public double? PromptPerSecond { get; init; }

		public int AttemptsUsed { get; init; }

		public long ProbeWindowMs { get; init; }
	}

	private readonly record struct RouteSlotDescriptor(string SlotId, string Label, string RouteType, string CloudProvider, string CloudModel, string LocalModel, string LocalVariant, string DisplayLabel, string ProbeModelLabel, bool IsValid);

	public readonly record struct LocalVisionRecommendation(bool Enabled, string ProjectorPath, string Hint);

	public sealed class LocalHardwareLaunchAdvice
	{
		public double GpuTotalGb { get; init; }

		public double ModelFileGb { get; init; }

		/// <summary>A GPU with known VRAM was found (any vendor; nvidia-smi or llama-server --list-devices).</summary>
		public bool NvidiaAvailable { get; init; }

		/// <summary>At least one CUDA device — the backend where Flash attention is forced on.</summary>
		public bool CudaAvailable { get; init; }

		public int ContextPriorityFirst { get; init; }

		public int ContextPrioritySecond { get; init; }

		public int ContextSafeDefault { get; init; }

		public int ContextPriorityLower { get; init; }

		/// <summary>The model's native trained context window. YaRN extension may exceed this; native-quality paths never do.</summary>
		public int ModelMaxCtx { get; init; }

		/// <summary>Total system RAM in GiB. Used to bound YaRN context extension into RAM.</summary>
		public double TotalRamGb { get; init; }

		/// <summary>KV cache bytes per token (K+V). Used to estimate how many tokens fit in a given amount of RAM.</summary>
		public long KvBytesPerToken { get; init; }

		/// <summary>True when the model uses hybrid (sliding-window + full) attention, which reduces effective KV per token.</summary>
		public bool HybridKv { get; init; }

		public string OffloadMode { get; init; } = "CPU only";

		public string OffloadModeAtMaxContext { get; init; } = "CPU only";

		public string GpuLayers { get; init; } = "Auto";

		public string BatchSize { get; init; } = "512";

		public string UbatchSize { get; init; } = "128";

		public string FlashAttention { get; init; } = "Auto";

		public bool PreferFitEnabled { get; init; } = true;

		public string SpecType { get; init; } = "ngram-simple";

		/// <summary>The model maker's recommended temperature from the GGUF, or null.</summary>
		public double? RecommendedTemperature { get; init; }

		/// <summary>The GGUF has multi-token prediction heads (nextn_predict_layers), so draft-mtp can draft with them.</summary>
		public bool HasMtpHeads { get; init; }

		/// <summary>
		/// Reasoning-effort levels the model's chat template accepts, as llama-server reported them
		/// the last time the model loaded (<see cref="LocalChatTemplateTraits"/>); empty until then.
		/// </summary>
		public IReadOnlyList<string> TemplateEffortLevels { get; init; } = Array.Empty<string>();

		/// <summary>
		/// A drafter beside the model that this llama-server build can run (<see cref="GgufFileRole"/>):
		/// its path and speculative type, or null. It costs graphics memory, so the wizard uses it only
		/// with Speed ranked above Context length.
		/// </summary>
		public string? DrafterPath { get; init; }

		public string? DrafterSpecType { get; init; }

		/// <summary>The drafter file's size.</summary>
		public long DrafterBytes { get; init; }

		/// <summary>
		/// The drafter's own KV cache per Context token, from its layout at f16 (llama-server's draft
		/// default): DSpark for Inkling has one full-attention layer of three, 8 KV heads x 256, about
		/// 4 KB/token, 1.6 GB at Context 395,264 (28 Nov, measured +2.3 GB with the file and buffers).
		/// </summary>
		public long DrafterKvBytesPerToken { get; init; }

		/// <summary>The cache types this llama-server build accepts (--cache-type-k "allowed values"); empty when unknown.</summary>
		public IReadOnlyList<string> AllowedKvCacheTypes { get; init; } = Array.Empty<string>();

		public bool EnableSwaFull { get; init; }

		/// <summary>
		/// The model declares a per-layer sliding-window pattern (Inkling 2): SWA full is off for
		/// it, and <see cref="KvBytesPerToken"/> is its own figure (full-attention layer passes
		/// only), not the generic q8_0 default.
		/// </summary>
		public bool SlidingWindowPattern { get; init; }

		/// <summary>
		/// Prompt-reading (compute) buffer cost per micro-batch × Context token, learned from
		/// llama-server's own output for this model file, by K cache type (<see cref="LearnedComputeBuffer"/>).
		/// Empty when none was learned: the buffer was the usual small fixed working set.
		/// </summary>
		public IReadOnlyDictionary<string, double> LearnedComputeBytesPerUbatchToken { get; init; } = new Dictionary<string, double>();

		/// <summary>Graphics memory left for the KV cache and compute buffer after weights, overhead and Images (GPU only).</summary>
		public double KvComputeBudgetGb { get; init; }

		/// <summary>
		/// True when the model is a .basalt file. Basalt has a different VRAM context paradigm:
		/// it keeps the most-used KV entries on the card and spills the least-used ones to system
		/// RAM as needed. This means the context window is NOT hard-limited by VRAM the way it is
		/// for llama-server — the model can use its full native window even when the KV cache
		/// exceeds the card's capacity. The priorities wizard should offer the model's native
		/// context for basalt profiles when Context length is the top priority.
		/// </summary>
		public bool BasaltEngine { get; init; }

		public string MaxTokens { get; init; } = "4096";

		public string CacheRam { get; init; } = "8192";

		/// <summary>True when the model is a Mixture-of-Experts model (expert_count > 0).</summary>
		public bool IsMoE { get; init; }

		/// <summary>Number of experts in a MoE model, or 0 for dense models.</summary>
		public int ExpertCount { get; init; }

		/// <summary>Number of experts selected per token in a MoE model, or 0.</summary>
		public int ExpertUsedCount { get; init; }
	}

	private sealed class GgufModelShape
	{
		public string Architecture { get; init; } = string.Empty;

		public int BlockCount { get; init; }

		public int EmbeddingLength { get; init; }

		public int HeadCount { get; init; }

		public int HeadCountKv { get; init; }

		public int ContextLength { get; init; }

		public int SlidingWindow { get; init; }

		/// <summary>Per-layer "uses the sliding window" flags (attention.sliding_window_pattern), when the GGUF has them.</summary>
		public bool[] SlidingWindowLayers { get; init; } = Array.Empty<bool>();

		public int KeyLength { get; init; }

		public int ValueLength { get; init; }

		/// <summary>Looped layers (loop.count / loop.start / loop.end), as in Inkling 2: layers start..end-1 run count times.</summary>
		public int LoopCount { get; init; }

		public int LoopStart { get; init; }

		public int LoopEnd { get; init; }

		/// <summary>The model maker's recommended temperature (general.sampling.temp), or null.</summary>
		public double? SamplingTemperature { get; init; }

		/// <summary>Multi-token prediction heads in the file (nextn_predict_layers), which draft-mtp drafts with.</summary>
		public int NextnPredictLayers { get; init; }

		/// <summary>True when the file declares a state-space-model layout (ssm.state_size), i.e. a hybrid linear-attention model.</summary>
		public bool HasSsm { get; init; }

		/// <summary>Number of experts in a Mixture-of-Experts model (expert_count), or 0 for dense models.</summary>
		public int ExpertCount { get; init; }

		/// <summary>Number of experts selected per token in a MoE model (expert_used_count), or 0.</summary>
		public int ExpertUsedCount { get; init; }

		public long FileLength { get; init; }

		public DateTime LastWriteUtc { get; init; }

		/// <summary>
		/// The model's own <c>tokenizer.chat_template</c> (Jinja), read in memory from the GGUF header
		/// for capability heuristics. NEVER written to disk: the raw template (and the live
		/// <c>media_marker</c> / <c>__media_</c> tokens a vision build embeds in it) must not be persisted
		/// into the workspace, where the coding agent could read it back and self-poison the running
		/// llama-server session. Empty when the header has no template or it could not be read.
		/// </summary>
		public string ChatTemplate { get; init; } = string.Empty;
	}

	private sealed class GpuInventoryRow
	{
		public int Index { get; init; }

		public string Name { get; init; } = string.Empty;

		public double TotalGb { get; init; }

		public double UsedGb { get; init; }

		public double FreeGb { get; init; }

		public string Driver { get; init; } = string.Empty;

		/// <summary>"CUDA" (nvidia-smi, or llama-server's CUDA device), "Vulkan", "ROCm", "SYCL", …</summary>
		public string Backend { get; init; } = "CUDA";
	}

	private sealed class GpuGuardrailState
	{
		public bool UseConservativeLocalLaunch { get; init; }

		public string ShortLabel { get; init; } = "n/a";

		public string Message { get; init; } = string.Empty;
	}

	private sealed class DirectoryIndex
	{
		public IReadOnlyList<string> GgufFiles { get; }

		public IReadOnlyList<string> MmprojFiles { get; }

		public DirectoryIndex(IReadOnlyList<string> ggufFiles, IReadOnlyList<string> mmprojFiles)
		{
			GgufFiles = ggufFiles;
			MmprojFiles = mmprojFiles;
		}
	}

	private static readonly HttpClient HttpClient = new HttpClient
	{
		Timeout = TimeSpan.FromSeconds(4L)
	};

	private static readonly HttpClient ProbeHttpClient = CreateProbeHttpClient();

	private static readonly HttpClient LocalEndpointReadinessClient = new HttpClient
	{
		Timeout = TimeSpan.FromSeconds(2L)
	};

	// The public endpoint probe sends a trivial "Reply with ready" chat completion through the
	// gateway. On a cold start (first request after launch), the model pays a fixed overhead
	// (weight load into GPU, KV-cache init) that is NOT proportional to the tiny prompt size.
	// Measured first-byte times for even small prompts on cold start are 7s+, and the probe is
	// non-streaming (no bytes until the full reply completes), so a 5s timeout false-positives
	// on healthy large-context models (YaRN/VRAM) whose daemon port already reports ready.
	// 30s comfortably exceeds the cold-start cost while still catching genuinely broken models
	// (a truly stuck model will not produce a reply in 30s).
	public const int PublicEndpointReadyProbeTimeoutMs = 60000;

	private const int PublicEndpointReadyProbeAttempts = 3;

	private const int LocalProbeMinimumTimeoutMs = 60000;

	private const int CloudProbeAttemptTimeoutMs = 45000;

	private const int LocalDiscoveryProbeTimeoutMs = 1200;

	private const int LocalDiscoveryMaxDurationMs = 8000;

	private const int LocalDiscoveryMaxCandidatePorts = 24;

	private readonly string _configPath;

	private readonly string _secretsPath;

	private readonly string _scriptRoot;

	private readonly string _workspaceRoot;

	/// <summary>
	/// The workspace root directory (the parent of the config file's folder). This is the default
	/// location for git checkpoints. Exposed so the Settings UI can show the user where checkpoints
	/// will land when no custom directory is configured.
	/// </summary>
	public string WorkspaceRoot => _workspaceRoot;

	/// <summary> 
	/// Path to the session's <c>VIBE_STATE.md</c>. Exposed so the Hail Mary rescue path can read the 
	/// maintained task/state/next/files digest when compacting a non-responsive Cline session. 
	/// </summary> 
	public string VibeStatePath => _vibeStatePath;

	/// <summary>
	/// The directory that git checkpoints commit to. Defaults to the workspace root; the user can
	/// override it via the "LocalGitCheckpointDirectory" setting (a top-level config key, since the
	/// git repo location is not tied to a model profile). Read live so a change in Settings takes
	/// effect on the next checkpoint without a reload.
	/// </summary>
	public string GitCheckpointDirectory
	{
		get
		{
			var custom = ReadLocalGitCheckpointDirectory();
			return string.IsNullOrWhiteSpace(custom) ? _workspaceRoot : custom;
		}
	}

	/// <summary>
	/// Reads the top-level "LocalGitCheckpointDirectory" key from the config. Returns null/empty when
	/// unset (meaning: use the workspace root).
	/// </summary>
	private string? ReadLocalGitCheckpointDirectory()
	{
		try
		{
			var config = LoadJsonCached(_configPath);
			if (config is null)
			{
				return null;
			}

			return config["LocalGitCheckpointDirectory"]?.ToString();
		}
		catch
		{
			return null;
		}
	}

	private readonly string _workbenchRoot;

	private readonly string _logDirectory;

	private readonly string _proxyRuntimeStatePath;

	private readonly string _proxyLastServedPath;
	private readonly string _proxyLastRouteExplanationPath;

	private readonly string _proxyCloudRecommendPath;
	private readonly string _proxyCloudBreakerPath;

	private readonly string _proxyLocalReloadRecommendPath;

	private readonly string _localRuntimeStatePath;
	private readonly string _localContextUsagePath;

	private readonly object _proxyStateLock = new object();

	private readonly JsonObject _proxyRuntimeSecrets = new();

	private bool _requestRoutingEnabled;
	private bool _honorCloudRecommendThisProcess;

	private string _requestRoutingTopology = RequestRoutingTopology.DualHot;

	private string _cloudRoutingCapacity = "Normal";

	private string _endpointApp = string.Empty;

	private readonly List<(string Variant, double Temperature, int MaxTokens, string Reasoning)> _localRequestOverlays = new List<(string, double, int, string)>();

	private readonly string _proxyCloudHandshakeLogPath;

	private readonly string _parkedTasksLogPath;

	private readonly string _parkedTasksAckPath;

	private readonly object _directoryIndexLock = new object();

	private readonly object _jsonCacheLock = new object();

	private static readonly object _ggufShapeLock = new object();

	private static readonly Dictionary<string, GgufModelShape> _ggufShapeCache = new Dictionary<string, GgufModelShape>(StringComparer.OrdinalIgnoreCase);

	private readonly object _nvidiaGpuInventoryLock = new object();

	private List<GpuInventoryRow>? _nvidiaGpuInventoryCache;
	private string? _llamaDeviceInventoryKey;
	private List<GpuInventoryRow>? _llamaDeviceInventory;

	private DateTime _nvidiaGpuInventoryCacheUtc;

	// Cache for BuildLocalHardwareLaunchAdvice to avoid freezing the UI when switching profiles.
	// Keyed on model path + vision settings. Valid for 10 seconds (longer than nvidia-smi cache
	// since the model file doesn't change, but GPU free memory does).
	private readonly object _hardwareAdviceLock = new object();
	private Dictionary<string, (LocalHardwareLaunchAdvice Advice, DateTime CachedUtc)> _hardwareAdviceCache = new(StringComparer.OrdinalIgnoreCase);

	private Process? _localServerProcess;

	// Tracks the in-progress local launch so a second launch can immediately supersede it.
	// When the user initiates a new launch while one is still in progress (between
	// RememberParkedLocalLaunch and process.Start()), _localServerProcess is still null,
	// so the stop-previous logic can't see the first launch's work. This CTS lets the
	// second launch cancel the first immediately, so the user's revised intent wins.
	private readonly object _localLaunchLock = new object();
	private CancellationTokenSource? _inProgressLocalLaunchCts;
	// Identity (model + variant) of the in-progress launch, used to make SupersedeInProgressLocalLaunch
	// idempotent: re-launching the SAME profile while it is still loading must NOT cancel the
	// in-flight load (that's the "mashing Launch resets the clock" loop). Only a genuine profile
	// CHANGE supersedes. Guarded by _localLaunchLock.
	private string _inProgressLocalLaunchModel = string.Empty;
	private string _inProgressLocalLaunchVariant = string.Empty;

	// RAM-overflow watchdog: monitors the llama-server process's working set and auto-kills it
	// if it exceeds a threshold for a sustained period. This is the "belt" in the belt-and-
	// suspenders abort strategy (the "suspenders" is the Ctrl+Shift+K hotkey).
	// The timer itself lives in FluxMuxSupervisor; this class only holds the sustain-tracking
	// state and the threshold/sustain constants.
	private DateTime _ramWatchdogExceededUtc = DateTime.MinValue;
	private const double RamWatchdogThresholdPercent = 0.85;
	private const int RamWatchdogSustainSeconds = 30;

	private FluxMuxGatewayHost? _gatewayHost;
	private FluxMuxSupervisor? _supervisor;

	/// <summary>
	/// The supervisor instance, exposed for the UI to record actual prefill speed
	/// and reset calibration when the model changes. Null until the runtime starts.
	/// </summary>
	public FluxMuxSupervisor? Supervisor => _supervisor;

	private PortForwardingRules _portForwardingRules = PortForwardingRules.Defaults;

	private readonly IdleSessionCoordinator _idleSession = new IdleSessionCoordinator();

	private readonly GenerationSpeedTracker _generationSpeedTracker = new();

	private readonly SemaphoreSlim _idleLifecycle = new SemaphoreSlim(1, 1);

	private CancellationTokenSource? _idleLoopCts;

	private Task? _idleLoopTask;

	private bool _idleTimeoutEnabled;

	private int _idleTimeoutMinutes = IdleTimeoutPolicy.DefaultMinutes;

	private bool _localSleepingFromIdle;

	/// <summary>
	/// Timestamp (UTC) of the last time the memory guard stopped llama-server for low RAM.
	/// Used to avoid rapid stop/restart flapping: after a guard stop, the guard stays quiet
	/// for <see cref="MemoryGuardCooldownMinutes"/> even if RAM is still low (the next chat
	/// reload will re-test it).
	/// </summary>
	private DateTime _lastMemoryGuardStopUtc = DateTime.MinValue;

	/// <summary>Cooldown after a memory-guard stop before the guard may fire again.</summary>
	private const int MemoryGuardCooldownMinutes = 5;

	/// <summary>
	/// Available-RAM threshold (GiB) below which the memory guard stops llama-server to
	/// prevent the machine from OOM-crashing. llama-server with an unbounded RAM KV cache
	/// (--cache-ram -1) can creep up to tens of GB; when free RAM drops below this floor the
	/// OS starts paging to SSD and Windows can crash/reboot.
	/// </summary>
	private const double MemoryGuardMinAvailableRamGiB = 2.0;

	/// <summary>
	/// Available-RAM threshold (GiB) below which the memory guard warns the user (via
	/// <see cref="MemoryGuardWarning"/>) that RAM is getting low and the model may be stopped
	/// soon. This gives the user a chance to free up RAM (compact the chat, close other apps,
	/// or proactively stop the model) BEFORE the hard-stop fires at
	/// <see cref="MemoryGuardMinAvailableRamGiB"/>. The warning is suppressed for
	/// <see cref="MemoryGuardWarningCooldownMinutes"/> after it fires (or after the user
	/// dismisses it) to avoid banner flapping.
	/// </summary>
	private const double MemoryGuardWarningAvailableRamGiB = 4.0;

	/// <summary>
	/// How long (seconds) the low-RAM condition must persist before the warning fires.
	/// A transient dip (e.g. another app briefly allocating memory) should not trigger the
	/// banner; only a sustained low-RAM state warrants user attention.
	/// </summary>
	private const int MemoryGuardWarningSustainSeconds = 60;

	/// <summary>
	/// Cooldown (minutes) after the warning fires (or is dismissed) before it may fire again.
	/// Prevents the banner from re-appearing every 30s while RAM stays low.
	/// </summary>
	private const int MemoryGuardWarningCooldownMinutes = 10;

	/// <summary>
	/// Timestamp (UTC) when the low-RAM condition was first observed. Used together with
	/// <see cref="MemoryGuardWarningSustainSeconds"/> to require a sustained low-RAM state
	/// before the warning fires. Reset to <see cref="DateTime.MinValue"/> when RAM recovers
	/// above the warning threshold.
	/// </summary>
	private DateTime _memoryGuardWarningObservedUtc = DateTime.MinValue;

	/// <summary>
	/// Timestamp (UTC) of the last time the memory-guard warning fired (or was dismissed).
	/// Used to suppress re-firing for <see cref="MemoryGuardWarningCooldownMinutes"/>.
	/// </summary>
	private DateTime _lastMemoryGuardWarningUtc = DateTime.MinValue;

	private ParkedLocalLaunch? _parkedLocalLaunch;

	public event Action<string>? IdleTimeoutNotice;

	public event Action<string>? PortRulesPostMortemNotice;

	/// <summary>Raised when LIM state changes (enter/exit). The UI displays this as a terminal notice.</summary>
	public event Action<string>? LimNotice;

	public event Action<PortRulesTelemetry>? PortRulesTelemetryNotice;

	/// <summary>
	/// Raised when free RAM drops below <see cref="MemoryGuardWarningAvailableRamGiB"/> and
	/// has stayed there for <see cref="MemoryGuardWarningSustainSeconds"/>. The UI shows an
	/// amber banner prompting the user to free up RAM (compact the chat, close other apps,
	/// or proactively stop the model) BEFORE the hard-stop fires at
	/// <see cref="MemoryGuardMinAvailableRamGiB"/>. The argument is a human-readable message
	/// describing the current free-RAM level and the recommended actions.
	/// </summary>
	public event Action<string>? MemoryGuardWarning;

	/// <summary>
	/// Raised (on the UI thread) when the model capability heuristic falls back to safe defaults
	/// for a model it could not confidently recognize, or when it detects a model that supports
	/// tools but the template did not declare tool-call markers. The message is a diagnostics line
	/// suggesting the capability heuristics may need updating.
	/// </summary>
	public event Action<string>? CapabilityHeuristicWarning;

	/// <summary>
	/// Raised when a turn 400s on context overflow and the non-destructive Hail Mary prune
	/// pipeline (stages 1-4) already ran but the turn still can't fit. The UI shows the
	/// Hail Mary banner with a button to run the destructive stage-5 middle-cut.
	/// </summary>
	public event Action<string>? HailMaryOffered;

	/// <summary>
	/// Raised when the Hail Mary banner should be dismissed because the chat has continued
	/// successfully for a couple of turns without further context warnings. The UI clears the
	/// banner when this is invoked.
	/// </summary>
	public event Action? HailMaryDismissed;

	/// <summary>
	/// Raised for every gateway log line (Hail Mary results, context
	/// measurements, route decisions, etc.) so the UI diagnostic terminal can show them live.
	/// </summary>
	public event Action<string>? GatewayLogLine;

	/// <summary>
	/// Raised when a local turn is sent to llama-server and prefill begins (Fix 3 — prefill
	/// progress indicator). The argument is the measured prompt-token count (0 when unknown),
	/// which the UI uses to estimate how long the prefill will take. The UI shows
	/// "Prefilling context… elapsed Xs" from this point until <see cref="PrefillFirstByteNotice"/>.
	/// </summary>
	public event Action<int>? PrefillStartedNotice;

	/// <summary>
	/// Raised when the first byte of a local turn's reply arrives (prefill complete, Fix 3).
	/// The argument is the elapsed milliseconds since prefill started. The UI stops the
	/// "Prefilling context…" indicator when this fires.
	/// </summary>
	public event Action<long>? PrefillFirstByteNotice;

	/// <summary>
	/// Raised when the first REASONING (thinking) token of a local turn's reply arrives.
	/// The model has finished prefilling and started thinking. The UI switches from
	/// "Prefilling context…" to "Thinking…" when this fires. The argument is the elapsed
	/// milliseconds since prefill started.
	/// </summary>
	public event Action<long>? ThinkingStartedNotice;

	/// <summary>
	/// Raised when a real (non-probe) chat request finishes, regardless of whether it
	/// produced visible content. The UI clears the bottom-bar phase so a background or
	/// reasoning-only request cannot leave "Generating…" on screen.
	/// </summary>
	public event Action? ChatCompletedNotice;

	/// <summary>
	/// True when the current real request has produced its first visible content token.
	/// The UI uses this to avoid treating an early SSE/header first-byte notice as the
	/// start of generation.
	/// </summary>
	public Func<bool>? HasVisibleContentForCurrentRequest { get; set; }

	/// <summary>
	/// Sets the estimated prefill duration on the gateway host so the hang detection
	/// can use it to decide when to show the "wait longer" dialog. The dialog only
	/// appears if the elapsed time exceeds BOTH the FirstByteDeadline AND this estimate.
	/// </summary>
	public void SetPrefillEstimate(int seconds)
	{
		if (_gatewayHost is not null)
		{
			_gatewayHost.CurrentPrefillEstimateSeconds = seconds;
		}
	}

	/// <summary>
	/// Clears the prefill estimate so the hang detection uses the default FirstByteDeadline.
	/// Call this when prefill completes, when the model launch fails, or when the user
	/// aborts the model. Without this, a stale estimate from a previous attempt can
	/// suppress the "wait longer" dialog on the next attempt.
	/// </summary>
	public void ClearPrefillEstimate()
	{
		if (_gatewayHost is not null)
		{
			_gatewayHost.CurrentPrefillEstimateSeconds = 0;
		}
	}

	/// <summary>
	/// Computes the prefill estimate (seconds) for the given prompt, delegating to the
	/// supervisor's <see cref="FluxMuxSupervisor.PredictPrefillSeconds"/> so there is a single
	/// source of truth for the estimate. The result drives both the UI progress bar and the
	/// gateway hang-dialog. Returns 0 when the supervisor is unavailable or no learned data
	/// exists; callers should fall back to a conservative default.
	/// </summary>
	public int PredictPrefillSeconds(int promptTokens, bool isColdStart, bool isRamSpill, bool isLongLoadProfile, PrefillPerformanceModel? model)
	{
		if (_supervisor is null)
		{
			return 0;
		}
		var scenario = new ModelScenario(
			IsClineLike: false,
			IsRamSpill: isRamSpill,
			IsLongLoadProfile: isLongLoadProfile,
			IsColdStart: isColdStart,
			IsPortRulesOn: false,
			IsRoutingOn: false,
			IsLocalReady: true,
			IsCloudReady: false,
			CloudCapacity: null,
			HotContext: 0,
			VramContext: 0,
			PromptTokens: promptTokens,
			PredictedPrefillSeconds: 0,
			RamUsagePercent: 0.0,
			CloudBreakerOpen: false);
		return _supervisor.PredictPrefillSeconds(scenario, promptTokens, model);
	}

	private sealed record ParkedLocalLaunch(
		string Model,
		string Variant,
		string ModelDirectory,
		int Port,
		bool VisionEnabled,
		string ProjectorPath,
		int MaxImageEdge);

	private string _lastLocalStderrTail = string.Empty;

	/// <summary>
	/// The most recent captured stderr/output tail from the local engine (llama-server or
	/// Basalt), truncated to ~1200 chars. Exposed so the UI can surface the engine's last
	/// output in the Diagnostic Terminal when a launch fails, without the UI having to
	/// re-read the engine log file. Empty when no output has been captured or after a
	/// successful launch reset.
	/// </summary>
	public string LastLocalStderrTail => _lastLocalStderrTail;

	private string _lastCloudProxyTail = string.Empty;

	private bool _hasUnmanagedLocalEndpoint;

	private int _unmanagedLocalEndpointPort = -1;

	private string? _llamaHelpText;

	private string _llamaHelpTextPath = string.Empty;

	private int _managedLocalPort = -1;

	private string _managedLocalModel = string.Empty;

	private string _managedLocalVariant = string.Empty;

	private string _managedLocalReasoning = "Off";
	private bool _managedLocalVisionEnabled;
	private int _managedLocalContext;
	private int _managedLocalVramContext;
	private bool _managedLocalExtendContextIntoRam;
	private int _managedLocalMaxTokens;
	private string _managedLocalGpuOffloadMode = string.Empty;
	private string _managedLocalLaunchFingerprint = string.Empty;

	private int _managedProxyPort = -1;

	private int _exitShutdownCompleted;

	private readonly Dictionary<string, CloudCatalogVision.Traits> _cloudCatalogTraits = new(StringComparer.OrdinalIgnoreCase);

	private string _activeCloudProvider = string.Empty;

	private string _activeCloudModel = string.Empty;

	private string _lastSuccessfulCloudProvider = string.Empty;

	private string _lastSuccessfulCloudModel = string.Empty;

	private DateTime _activeCloudSinceUtc = DateTime.MinValue;

	private string _cachedDirectoryIndexPath = string.Empty;

	private DateTime _cachedDirectoryIndexStampUtc = DateTime.MinValue;

	private List<string> _cachedGgufFiles = new List<string>();

	private List<string> _cachedMmprojFiles = new List<string>();

	private readonly Dictionary<string, (DateTime StampUtc, JsonObject Root)> _jsonCache = new Dictionary<string, (DateTime, JsonObject)>(StringComparer.OrdinalIgnoreCase);

	private readonly string _proxyContextEventsPath;

	private readonly string _proxyStdOutPath;

	private readonly string _proxyStdErrPath;

	private readonly string _proxyBridgeScriptPath;

	private readonly string _switchBenchmarkLogPath;

	/// <summary>
	/// Path to the session's <c>VIBE_STATE.md</c> file. Lives next to the config file so it is
	/// easy for the user to find and edit. The context engine reads/writes it through
	/// <see cref="ContextEngine.IContextIo"/> so a locked or missing file never breaks a turn.
	/// </summary>
	private readonly string _vibeStatePath;


	private string _startupRuntimeNotice = string.Empty;

	public int ManagedLocalServerPid
	{
		get
		{
			Process localServerProcess = _localServerProcess;
			if (localServerProcess == null)
			{
				return 0;
			}

			// HasExited can throw InvalidOperationException or Win32Exception if the
			// process handle is invalid or stale. Treat that as "exited" (return 0).
			// (12 Jan: AutoTune click crashed the app; switch benchmark left a zombie
			// process that blocked subsequent launches.)
			bool hasExited;
			try
			{
				hasExited = localServerProcess.HasExited;
			}
			catch (Exception)
			{
				return 0;
			}

			int pid;
			try { pid = localServerProcess.Id; }
			catch (Exception) { return 0; }
			return hasExited ? 0 : pid;
		}
	}

	public bool HasCompletedExitShutdown => Volatile.Read(in _exitShutdownCompleted) == 1;

	public bool RequestRoutingEnabled => _requestRoutingEnabled;

	public string RequestRoutingTopologyValue => _requestRoutingTopology;

	private static HttpClient CreateProbeHttpClient()
	{
		SocketsHttpHandler handler = new SocketsHttpHandler
		{
			PooledConnectionLifetime = TimeSpan.FromSeconds(1L),
			PooledConnectionIdleTimeout = TimeSpan.FromSeconds(1L),
			ConnectTimeout = TimeSpan.FromSeconds(3L)
		};
		return new HttpClient(handler)
		{
			Timeout = TimeSpan.FromMinutes(3L)
		};
	}

	public FluxMuxRuntimeService(string configPath)
	{
		_configPath = configPath;
		_scriptRoot = Path.GetDirectoryName(configPath) ?? AppContext.BaseDirectory;
		// VIBE_STATE.md lives next to the config file so the user can find and edit it easily.
		_vibeStatePath = Path.Combine(_scriptRoot, "VIBE_STATE.md");
		
		// Diagnostic: log that _scriptRoot was set.
		try
		{
			string diagPath = Path.Combine(_scriptRoot, "RuntimeService_AfterScriptRootSet.log");
			File.AppendAllText(diagPath, $"[{DateTime.UtcNow:O}] _scriptRoot set to: {_scriptRoot}\n");
		}
		catch { }
		_workspaceRoot = Directory.GetParent(_scriptRoot)?.FullName ?? _scriptRoot;
		_workbenchRoot = Directory.GetParent(_workspaceRoot)?.FullName ?? _workspaceRoot;
		_secretsPath = Path.Combine(_scriptRoot, "fluxmux_secrets.json");
		_logDirectory = Path.Combine(_workspaceRoot, "Logs");
		_proxyRuntimeStatePath = Path.Combine(_logDirectory, "Proxy_Runtime_State.json");
		_proxyLastServedPath = Path.Combine(_logDirectory, "Proxy_Last_Served.json");
		_proxyLastRouteExplanationPath = Path.Combine(_logDirectory, "Proxy_Last_Route_Explanation.json");
		_proxyCloudRecommendPath = Path.Combine(_logDirectory, "Proxy_Cloud_Recommend.json");
		_proxyCloudBreakerPath = Path.Combine(_logDirectory, "Proxy_Cloud_Breaker.json");
		_proxyLocalReloadRecommendPath = Path.Combine(_logDirectory, "Proxy_Local_Reload_Recommend.json");
		_localRuntimeStatePath = Path.Combine(_logDirectory, "Local_Runtime_State.json");
		_localContextUsagePath = Path.Combine(_logDirectory, "Local_Context_Usage.json");
		_proxyCloudHandshakeLogPath = Path.Combine(_logDirectory, "Proxy_Cloud_Handshake.log");
		_proxyContextEventsPath = Path.Combine(_logDirectory, "Proxy_Context_Events.jsonl");
		_proxyStdOutPath = Path.Combine(_logDirectory, "proxy_python_stdout.log");
		_proxyStdErrPath = Path.Combine(_logDirectory, "proxy_python_stderr.log");
		_proxyBridgeScriptPath = Path.Combine(Path.GetTempPath(), "fluxmux_server_bridge.py");
		_switchBenchmarkLogPath = Path.Combine(_logDirectory, "Switch_Context_Fidelity_Benchmarks.jsonl");
		_parkedTasksLogPath = Path.Combine(_logDirectory, "parked_tasks.log");
		_parkedTasksAckPath = Path.Combine(_logDirectory, "parked_tasks_ack.json");
		Directory.CreateDirectory(_logDirectory);

		// Wire up the supervisor. This was previously declared but never instantiated, which
		// silently broke launch_monitor.log logging, the RAM watchdog, and the prefill-estimate
		// path (all calls used `?.` so they no-opped). The supervisor owns the launch-monitor log,
		// the RAM watchdog, and the prefill-estimate math (single source of truth for the UI
		// progress bar and the gateway hang-dialog).
		_supervisor = new FluxMuxSupervisor(_logDirectory);
		_supervisor.GetLocalServerProcess = () => _localServerProcess;
		_supervisor.KillLocalServerProcess = () =>
		{
			try
			{
				Process? p = _localServerProcess;
				if (p != null)
				{
					// HasExited can throw Win32Exception on a stale handle.
					bool pHasExited;
					try { pHasExited = p.HasExited; }
					catch (Exception) { pHasExited = true; }
					if (!pHasExited)
					{
						KillProcessTree(p);
						_localServerProcess = null;
					}
				}
			}
			catch
			{
				// Best-effort; the hotkey is the fallback.
			}
		};
		_supervisor.RamOverflowNotice = msg => IdleTimeoutNotice?.Invoke(msg);

		_gatewayHost = CreateGatewayHost();

		// Wire the supervisor's prefill-estimate delegates to the gateway host so the estimate
		// flows to the hang-detection logic. The ViewModel calls PredictPrefillSeconds on the
		// runtime service (which delegates to the supervisor) and the result is pushed here.
		_supervisor.SetGatewayPrefillEstimate = s => _gatewayHost.CurrentPrefillEstimateSeconds = s;
		_supervisor.ClearGatewayPrefillEstimate = () => _gatewayHost.CurrentPrefillEstimateSeconds = 0;

		_supervisor.Start();

		EnsureIdleTimeoutLoop();
		int stoppedCloudBridges = StopStaleManagedProxyFromRuntimeState(clearStateIfStopped: true);
		int stoppedLocalRuntimes = StopStaleManagedLocalFromRuntimeState(clearStateIfStopped: true);
		int leftoverLocalPort = ReadLocalRuntimeStatePort();
		if (leftoverLocalPort < 1)
		{
			leftoverLocalPort = ResolveOrchestratorPort(LoadJsonCached(_configPath)) + 1;
		}
		if (leftoverLocalPort > 0 && IsTcpPortOpen("127.0.0.1", leftoverLocalPort) && TryStopLocalEndpointOwnerByPort(leftoverLocalPort, out int _, out string _))
		{
			stoppedLocalRuntimes++;
			ClearLocalRuntimeState("startup-orphan-local-cleanup");
		}
		if (stoppedCloudBridges > 0)
		{
			_startupRuntimeNotice = $"Startup cleanup: stopped {stoppedCloudBridges} stale managed cloud bridge process(es).";
		}
		if (stoppedLocalRuntimes > 0)
		{
			_startupRuntimeNotice = (string.IsNullOrWhiteSpace(_startupRuntimeNotice) ? $"Startup cleanup: stopped {stoppedLocalRuntimes} stale managed local runtime process(es)." : (_startupRuntimeNotice + $" Also stopped {stoppedLocalRuntimes} stale managed local runtime process(es)."));
		}

		// Clear the stale local_context that persisted in the proxy runtime state from the
		// previous session. Until a launch completes, _managedLocalContext is 0, so the
		// AttachLocalReloadPool "correct if different" guard cannot overwrite this value. If
		// left in place, the gateway's pre-flight blocking check would use the PREVIOUS
		// session's context on the very first turn after startup (e.g. blocking a 194k-token
		// prompt against a stale 163840 window when the auto-loaded profile is actually
		// 262144), firing a false "context overflow" warning before the user can do anything.
		// Clearing it here means the gateway sees local_context=0 (no blocking) until the
		// launch stamps the correct value via WriteProxyRuntimeStateForLocal.
		ClearStaleLocalContextForStartup();
	}

	/// <summary>
	/// Removes the stale <c>local_context</c> (and <c>local_vram_context</c>) from the proxy
	/// runtime state and deletes the stale <c>Local_Context_Usage.json</c> gauge file at
	/// startup, so neither the gateway's blocking check nor the UI gauge can act on a value
	/// that belongs to a previous session's profile. The launching profile's real context is
	/// written when the launch completes.
	/// </summary>
	private void ClearStaleLocalContextForStartup()
	{
		try
		{
			lock (_proxyStateLock)
			{
				if (File.Exists(_proxyRuntimeStatePath))
				{
					JsonObject state = LoadJson(_proxyRuntimeStatePath);
					if (state["local_context"] is not null
						|| state["local_vram_context"] is not null)
					{
						state["local_context"] = string.Empty;
						state["local_vram_context"] = 0;
						SaveProxyRuntimeState(state);
					}
				}
			}

			if (File.Exists(_localContextUsagePath))
			{
				File.Delete(_localContextUsagePath);
			}
		}
		catch
		{
			// Best-effort: a startup cleanup failure must not block app startup.
		}
	}

	public string ConsumeStartupRuntimeNotice()
	{
		string startupRuntimeNotice = _startupRuntimeNotice;
		_startupRuntimeNotice = string.Empty;
		return startupRuntimeNotice;
	}

	public void SetPortForwardingRules(PortForwardingRules rules)
	{
		_portForwardingRules = (rules ?? PortForwardingRules.Defaults).Clamp();
		if (_gatewayHost is not null)
		{
			_gatewayHost.PortRules = _portForwardingRules.ForForwarding();
		}
	}

	private FluxMuxGatewayHost CreateGatewayHost()
	{
		var host = new FluxMuxGatewayHost(
			_proxyRuntimeStatePath,
			_proxyLastServedPath,
			_proxyCloudRecommendPath,
			_proxyCloudBreakerPath,
			_proxyLocalReloadRecommendPath,
			_proxyCloudHandshakeLogPath,
			_proxyContextEventsPath,
			_proxyLastRouteExplanationPath,
			_idleSession);
		host.PrepareForChatAsync = PrepareLocalAfterIdleAsync;
		host.ParkLocalAfterHangAsync = ParkLocalAfterStreamHangAsync;
		host.HonorCloudRecommendThisProcess = () => _honorCloudRecommendThisProcess;
		host.GenerationSpeed = _generationSpeedTracker;
		host.EnrichState = EnrichProxyRuntimeState;
		host.GetLocalAutoCompactSettings = GetLocalAutoCompactSettings;
		host.GetLocalHasVisionProjector = GetLocalHasVisionProjector;
		host.GetUserClientReinflatesContext = () => UserClientReinflatesContext;
		// VIBE_STATE + paged-context engine. The engine is self-contained: it reads its config
		// flags via injected delegates (backed by the per-profile GetProfileBool one-liners) and
		// does all file I/O through the IContextIo seam, so it has no hard dependency on this
		// service. The VibeStatePath is next to the config file so the user can find/edit it.
		host.GetVibeStateEnabled = GetVibeStateEnabled;
		host.VibeStatePath = _vibeStatePath;
		host.ContextEngine = new FluxMux.Avalonia.Services.ContextEngine.ContextEngine(
			new FluxMux.Avalonia.Services.ContextEngine.FileSystemContextIo(),
			new FluxMux.Avalonia.Services.ContextEngine.ContextEngineOptions
			{
				IsVibeStateEnabled = () => GetVibeStateEnabled(
					_managedLocalModel,
					_managedLocalVariant) != false,
			});

		// Essence log + reasserter (essence-preserving compaction). The essence log lives next to
		// VIBE_STATE.md (kept together with the other session artifacts). The reasserter re-asserts
		// the essence after a compaction edge / cold resume (rewrites the Cline compaction file and/or
		// builds the local re-injection block).
		var essenceLogDir = Path.GetDirectoryName(_vibeStatePath) ?? _scriptRoot;
		var essenceLogPath = Path.Combine(essenceLogDir, "essence.json");
		var essenceLog = new FluxMux.Avalonia.Services.ContextEngine.EssenceLog(
			new FluxMux.Avalonia.Services.ContextEngine.FileSystemContextIo(),
			essenceLogPath);
		host.EssenceLog = essenceLog;
		host.VibeScope = new FluxMux.Avalonia.Services.ContextEngine.VibeConversationScope(_vibeStatePath, essenceLogPath);
		host.EssenceReasserter = new FluxMux.Avalonia.Services.ContextEngine.EssenceReasserter(essenceLog);

		host.ReportPortRulesPostMortem = note => PortRulesPostMortemNotice?.Invoke(note);
		host.ReportLimNotice = note => LimNotice?.Invoke(note);
		host.ReportPortRulesTelemetry = snap => PortRulesTelemetryNotice?.Invoke(snap);
		host.ReportContextUsage = WriteLocalContextUsage;
		host.ReportServedContextUsage = WriteServedContextUsage;
		host.BackfillTokenDensityRatio = BackfillProfileTokenDensityRatio;
		host.ReportHailMaryOffer = line => OfferHailMary(line);
		host.DismissHailMaryOffer = () => DismissHailMaryBanner();
		host.ReportLog = line =>
		{
			// Only forward user-relevant lines to the terminal. The gateway logs many internal
			// lines (route decide, overlay, ContextDiag, long-load, ttfb, upstream ok, etc.)
			// that are useful in the log file but clutter the UI. Forward only:
			//   - [turn N] ...   (one line per turn: route, timing)
			//   - hail-mary ...  (only when armed and executed)
			//   - essence: ... / vibe-state: ...  (the essence-preservation system: goal pivots,
			//     captured decisions/dead ends, compaction-edge detection, and re-assertion). The
			//     user has no other window into what is being preserved across compaction, so these
			//     must surface live — otherwise the whole feature is invisible to the end user.
			if (line.StartsWith("[turn ", StringComparison.Ordinal)
				|| line.StartsWith("hail-mary", StringComparison.Ordinal)
				|| line.StartsWith("essence:", StringComparison.Ordinal)
				|| line.StartsWith("vibe-state:", StringComparison.Ordinal))
			{
				GatewayLogLine?.Invoke(line);
			}
		};
		// Surface tool-heal diagnostics to the UI terminal so the user can see exactly what
		// the healing layer is doing (declared tools, markup detection, heal failures).
		LocalToolCallHealSession.OnDiagLog = msg =>
		{
			GatewayLogLine?.Invoke("[turn] tool-heal: " + msg);
		};
		// Fix 3 — prefill progress indicator: forward the gateway's prefill-start / first-byte
		// signals to the UI so it can show "Prefilling context… elapsed Xs" with an ETA based
		// on the prompt size.
		host.ReportPrefillStarted = promptTokens => PrefillStartedNotice?.Invoke(promptTokens);
		host.ReportPrefillFirstByte = elapsedMs =>
		{
			// Prefill is complete — clear the estimate so the next attempt doesn't inherit it.
			ClearPrefillEstimate();
			PrefillFirstByteNotice?.Invoke(elapsedMs);
		};
		host.ReportThinkingStarted = elapsedMs => ThinkingStartedNotice?.Invoke(elapsedMs);
		host.ReportChatCompleted = () => ChatCompletedNotice?.Invoke();
		host.HasVisibleContentForCurrentRequest = () => _gatewayHost?.HasVisibleContentForCurrentRequest?.Invoke() ?? false;
		host.PortRules = _portForwardingRules;
		TryCaptureAndRedactExistingRuntimeState();
		return host;
	}

	private JsonObject EnrichProxyRuntimeState(JsonObject state)
	{
		ProxyRuntimeStateSecrets.Apply(state, _proxyRuntimeSecrets);
		try
		{
			ProxyRuntimeStateSecrets.FillMissingFromStores(
				state,
				LoadJsonCached(_configPath),
				LoadJsonCached(_secretsPath));
		}
		catch
		{
		}

		// (12/16 fix: detect a dead local process and downgrade the state from "ready" to
		// "failed." After a failed launch, the state file may still say local_phase="ready"
		// and the port may still be open (stale socket), so the gateway would forward
		// requests to a dead port and hang. By checking the process handle here, we can
		// catch this case early and return a 503 with a clear message instead of hanging.)
		try
		{
			string? localPhase = state["local_phase"]?.ToString();
			if (localPhase == "ready" && _localServerProcess != null)
			{
				bool processAlive;
				try
				{
					processAlive = !_localServerProcess.HasExited;
				}
				catch
				{
					// Stale process handle: the process has exited and the handle has been
					// released. Treat it as dead.
					processAlive = false;
				}

				if (!processAlive)
				{
					state["local_phase"] = "failed";
					state["local_error"] = "The local model process exited unexpectedly. "
						+ "The gateway detected a stale 'ready' state and downgraded it to 'failed'. "
						+ "Relaunch the model to recover.";
					GatewayLogLine?.Invoke("[EnrichProxyRuntimeState] local_phase downgraded from 'ready' to 'failed': "
						+ "local process is no longer alive.");
				}
			}
		}
		catch (Exception ex)
		{
			GatewayLogLine?.Invoke("[EnrichProxyRuntimeState] failed to check local process liveness: " + ex.Message);
		}

		return state;
	}

	private (string Mode, double TriggerPercent, int KeepTurns, int KeepToolResults, int PinUserChars)? GetLocalAutoCompactSettings(string model, string variant)
	{
		try
		{
			var config = LoadJsonCached(_configPath);
			if (config is null)
			{
				return null;
			}

			var localProfiles = config["LocalProfiles"] as JsonObject;
			if (localProfiles is null)
			{
				return null;
			}

			var key = model + "::" + variant;
			var profile = localProfiles[key] as JsonObject;
			if (profile is null)
			{
				return null;
			}

			var mode = profile["LocalAutoCompactMode"]?.ToString() ?? "port-rules";
			var triggerPercent = double.TryParse(profile["LocalAutoCompactTriggerPercent"]?.ToString(), out var tp) ? tp / 100.0 : 0.80;
			var keepTurns = int.TryParse(profile["LocalAutoCompactKeepTurns"]?.ToString(), out var kt) ? kt : 6;
			var keepToolResults = int.TryParse(profile["LocalAutoCompactKeepToolResults"]?.ToString(), out var ktr) ? ktr : 8;
			var pinUserChars = int.TryParse(profile["LocalAutoCompactPinUserChars"]?.ToString(), out var pu) ? pu : 2000;

			return (mode, triggerPercent, keepTurns, keepToolResults, pinUserChars);
		}
		catch
		{
			return null;
		}
	}

	/// <summary>
	/// Returns true when the model profile has a vision projector configured. When false, the
	/// gateway strips all images from the payload before sending to llama-server, because without
	/// a projector the image is sent as a huge base64 string that llama-server counts as text
	/// tokens (~390K tokens for a 2M-char base64 string), causing the prompt to exceed the
	/// context limit.
	/// </summary>
	private bool GetLocalHasVisionProjector(string model, string variant)
	{
		try
		{
			var config = LoadJsonCached(_configPath);
			if (config is null)
			{
				return false;
			}

			var localProfiles = config["LocalProfiles"] as JsonObject;
			if (localProfiles is null)
			{
				return false;
			}

			var key = model + "::" + variant;
			var profile = localProfiles[key] as JsonObject;
			if (profile is null)
			{
				return false;
			}

			var projectorPath = profile["LocalVisionProjectorPath"]?.ToString() ?? "";
			return !string.IsNullOrWhiteSpace(projectorPath);
		}
		catch
		{
			return false;
		}
	}

	/// <summary>
	/// Per-profile VIBE_STATE toggle ("LocalVibeStateEnabled", default on). When on, the context
	/// engine re-injects the session's task/state/next at the top of every local turn so the model
	/// always knows "where we are" even after older turns have been shortened. Read live each turn
	/// so it can be switched mid-chat without a reload.
	///
	/// IMPORTANT: VIBE_STATE is SAFE for reinflating clients (Cline-like). The VIBE_STATE block
	/// is a prefix-stable system suffix: its hash is stable across turns (verified), so it does
	/// NOT break the KV cache prefix: it is appended after the stable prefix. It is therefore NOT
	/// forced off for reinflating clients — it remains available as a useful feature for Cline
	/// sessions.
	/// </summary>
	private bool? GetVibeStateEnabled(string model, string variant)
	{
		// Default on: only an explicit "false" disables VIBE_STATE re-injection.
		// NOTE: NOT gated on _userClientReinflatesContext — VIBE_STATE is prefix-safe and
		// works correctly for Cline-like clients without breaking the KV cache.
		return GetProfileBool(model, variant, "LocalVibeStateEnabled", fallback: true);
	}

	/// <summary>
	/// Reads a per-profile boolean flag from <c>fluxmux_config.json</c> (under
	/// <c>LocalProfiles["model::variant"]</c>), falling back to <paramref name="fallback"/> when
	/// the key is absent. This is the single per-profile bool-read for the app; new flags
	/// (e.g. <c>LocalVibeStateEnabled</c>) are one-liners over
	/// it rather than copies of this body.
	/// </summary>
	private bool? GetProfileBool(string model, string variant, string key, bool fallback)
	{
		try
		{
			var config = LoadJsonCached(_configPath);
			if (config is null)
			{
				return null;
			}

			var localProfiles = config["LocalProfiles"] as JsonObject;
			if (localProfiles is null)
			{
				return null;
			}

			var profileKey = model + "::" + variant;
			var profile = localProfiles[profileKey] as JsonObject;
			if (profile is null)
			{
				return null;
			}

			var raw = profile[key]?.ToString();
			if (string.IsNullOrWhiteSpace(raw))
			{
				return fallback;
			}

			return ParseBool(raw, fallback: fallback);
		}
		catch
		{
			return null;
		}
	}

	private void TryCaptureAndRedactExistingRuntimeState()
	{
		try
		{
			lock (_proxyStateLock)
			{
				if (!File.Exists(_proxyRuntimeStatePath))
				{
					return;
				}

				JsonObject state = LoadJson(_proxyRuntimeStatePath);
				if (!ProxyRuntimeStateSecrets.LooksLikeSecretDump(state))
				{
					return;
				}

				ProxyRuntimeStateSecrets.Capture(state, _proxyRuntimeSecrets);
				SaveProxyRuntimeState(state);
			}
		}
		catch
		{
		}
	}

	public void SetIdleTimeout(bool enabled, int minutes)
	{
		_idleTimeoutEnabled = enabled;
		_idleTimeoutMinutes = IdleTimeoutPolicy.ClampMinutes(minutes);
		EnsureIdleTimeoutLoop();
	}

	public void NoteUserInterfaceActivity()
	{
		_idleSession.NoteActivity();
	}

	public int InFlightChatCount => _idleSession.InFlightChatCount;

	public GenerationSpeedSnapshot? ReadGenerationSpeedSnapshot()
		=> _generationSpeedTracker.ReadSnapshot();

	public GenerationSpeedTracker GenerationSpeedTracker => _generationSpeedTracker;

	public void SetGenerationSpeedTelemetryEnabled(bool enabled)
		=> _generationSpeedTracker.SetEnabled(enabled);

	/// <summary>
	/// True when the running local profile says "Context compaction controlled by: the Client app"
	/// (LocalAutoCompactMode "none"). AI-FluxMux then leaves the forwarded chat alone (no
	/// pruning, no Omit, no regular compaction) and only steps in as a last resort near the
	/// Context limit. Read live from the state file and config on every call, so it follows the
	/// running profile and a changed choice applies from the next turn. This replaced the old
	/// global "client style: Other / Cline-like" box, which duplicated the profile choice.
	/// False when no local profile is running or it cannot be resolved.
	/// </summary>
	public bool UserClientReinflatesContext
	{
		get
		{
			try
			{
				var state = LoadJsonCached(_proxyRuntimeStatePath);
				var model = GetString(state, "local_preferred_model");
				if (string.IsNullOrWhiteSpace(model))
				{
					return false;
				}

				var variant = FirstNonEmpty(GetString(state, "local_variant"), "(defaults)");
				var settings = GetLocalAutoCompactSettings(model, variant);
				return settings.HasValue
					&& string.Equals(settings.Value.Mode, "none", StringComparison.OrdinalIgnoreCase);
			}
			catch
			{
				return false;
			}
		}
	}

	private void EnsureIdleTimeoutLoop()
	{
		if (_idleLoopTask != null)
		{
			return;
		}

		_idleLoopCts = new CancellationTokenSource();
		_idleLoopTask = Task.Run(() => IdleTimeoutLoopAsync(_idleLoopCts.Token));
	}

	private async Task IdleTimeoutLoopAsync(CancellationToken cancellationToken)
	{
		using PeriodicTimer timer = new PeriodicTimer(TimeSpan.FromSeconds(30.0));
		try
		{
			while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
			{
				await ConsiderIdleUnloadAsync(cancellationToken).ConfigureAwait(false);
			}
		}
		catch (OperationCanceledException)
		{
		}
	}

	private async Task ConsiderIdleUnloadAsync(CancellationToken cancellationToken)
	{
		// Memory guard: independent of the idle-timeout setting, stop llama-server when free
		// RAM drops below the floor. llama-server with an unbounded RAM KV cache (--cache-ram -1)
		// can creep up to tens of GB and OOM the machine (Windows crash/reboot). This fires even
		// when IdleTimeoutEnabled is false, because the leak happens while the server is idle.
		// A cooldown prevents stop/restart flapping; the next chat reload re-tests the condition.
		if (await ConsiderMemoryGuardStopAsync(cancellationToken).ConfigureAwait(false))
		{
			return;
		}

		if (!IdleTimeoutPolicy.ShouldUnloadLocal(
			    _idleTimeoutEnabled,
			    IsManagedLocalAlive(),
			    _idleSession.InFlightChatCount,
			    _idleSession.LastActivityUtc,
			    DateTime.UtcNow,
			    _idleTimeoutMinutes))
		{
			return;
		}

		if (!_idleSession.TryStartUnload(TimeSpan.FromMinutes(_idleTimeoutMinutes)))
		{
			return;
		}

		try
		{
			await _idleLifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
			try
			{
				if (!IsManagedLocalAlive())
				{
					return;
				}

				await StopLocalCoreAsync(preserveParkedForIdleWake: true).ConfigureAwait(false);
				_localSleepingFromIdle = true;
				LogParkedTask(
					"Idle timeout (no chat for " + _idleTimeoutMinutes.ToString(CultureInfo.InvariantCulture) + " minutes)",
					_managedLocalModel,
					_managedLocalVariant);
				IdleTimeoutNotice?.Invoke(
					"Idle timeout: stopped the local model after " + _idleTimeoutMinutes.ToString(CultureInfo.InvariantCulture)
					+ " minutes with no chat. The next chat will reload it.");
			}
			finally
			{
				_idleLifecycle.Release();
			}
		}
		finally
		{
			_idleSession.EndUnload();
		}
	}

	/// <summary>
	/// Two-tier memory guard:
	/// <list type="number">
	/// <item><b>Warning tier</b> — when free RAM drops below <see cref="MemoryGuardWarningAvailableRamGiB"/>
	/// and stays there for <see cref="MemoryGuardWarningSustainSeconds"/>, raise
	/// <see cref="MemoryGuardWarning"/> so the UI can prompt the user to free up RAM
	/// (compact the chat, close other apps, or proactively stop the model). The model keeps
	/// running during the warning.</item>
	/// <item><b>Hard-stop tier</b> — when free RAM drops below <see cref="MemoryGuardMinAvailableRamGiB"/>,
	/// stop llama-server to prevent the machine from OOM-crashing. This is the last line of
	/// defense; the warning tier above gives the user a chance to act first.</item>
	/// </list>
	/// This is independent of the idle-timeout setting: the RAM leak happens while the server
	/// sits idle with an unbounded RAM KV cache, so the guard must fire even when
	/// <c>IdleTimeoutEnabled</c> is false. Returns true when a stop was performed (or was
	/// skipped due to the cooldown), false when no action was needed.
	/// </summary>
	private async Task<bool> ConsiderMemoryGuardStopAsync(CancellationToken cancellationToken)
	{
		// The guard must fire even when _localServerProcess is null (e.g. the app was restarted
		// and llama-server was already running from a previous session, or the process handle was
		// lost). Check for ANY running llama-server process, not just the one this instance launched.
		bool anyLlamaServerRunning = IsManagedLocalAlive() || HasOrphanedLlamaServerProcess();
		if (!anyLlamaServerRunning)
		{
			// No model running — reset the warning observation so a future launch starts fresh.
			_memoryGuardWarningObservedUtc = DateTime.MinValue;
			return false;
		}

		double availableRamGiB = HostTelemetrySampler.GetAvailablePhysicalRamGiB();
		if (availableRamGiB <= 0.0)
		{
			// Telemetry failed; do not act on a bad reading.
			return false;
		}

		// --- Warning tier: prompt the user BEFORE the hard-stop fires. ---
		if (availableRamGiB < MemoryGuardWarningAvailableRamGiB)
		{
			// Track how long the low-RAM condition has persisted.
			if (_memoryGuardWarningObservedUtc == DateTime.MinValue)
			{
				_memoryGuardWarningObservedUtc = DateTime.UtcNow;
			}

			bool sustained = DateTime.UtcNow - _memoryGuardWarningObservedUtc >= TimeSpan.FromSeconds(MemoryGuardWarningSustainSeconds);
			bool inCooldown = DateTime.UtcNow - _lastMemoryGuardWarningUtc < TimeSpan.FromMinutes(MemoryGuardWarningCooldownMinutes);

			if (sustained && !inCooldown)
			{
				_lastMemoryGuardWarningUtc = DateTime.UtcNow;
				string warningMessage =
					"Low RAM warning: free RAM is " + availableRamGiB.ToString("0.0", CultureInfo.InvariantCulture)
					+ " GiB (below the " + MemoryGuardWarningAvailableRamGiB.ToString("0", CultureInfo.InvariantCulture)
					+ " GiB warning threshold). The local model is still running, but if free RAM drops below "
					+ MemoryGuardMinAvailableRamGiB.ToString("0", CultureInfo.InvariantCulture)
					+ " GiB the memory guard will stop it to protect the PC from running out of memory. "
					+ "To avoid an unexpected stop: compact the chat, close other apps, or stop the model now.";
				GatewayLogLine?.Invoke("MEMGUARD-WARN: " + warningMessage);
				MemoryGuardWarning?.Invoke(warningMessage);
			}
		}
		else
		{
			// RAM recovered above the warning threshold — reset the observation timer.
			_memoryGuardWarningObservedUtc = DateTime.MinValue;
		}

		// --- Hard-stop tier: the last line of defense. ---
		if (availableRamGiB >= MemoryGuardMinAvailableRamGiB)
		{
			return false;
		}

		// Cooldown: after a guard stop, stay quiet for MemoryGuardCooldownMinutes so a still-low
		// RAM reading (e.g. while the next model is loading) does not immediately stop it again.
		if (DateTime.UtcNow - _lastMemoryGuardStopUtc < TimeSpan.FromMinutes(MemoryGuardCooldownMinutes))
		{
			return false;
		}

		if (!_idleSession.TryStartUnload(TimeSpan.FromMinutes(1)))
		{
			return false;
		}

		try
		{
			await _idleLifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
			try
			{
				// Re-check: the process may have exited while we waited.
				if (!IsManagedLocalAlive() && !HasOrphanedLlamaServerProcess())
				{
					return true;
				}

				await StopLocalCoreAsync(preserveParkedForIdleWake: true).ConfigureAwait(false);
				_localSleepingFromIdle = true;
				_lastMemoryGuardStopUtc = DateTime.UtcNow;
				_memoryGuardWarningObservedUtc = DateTime.MinValue;
				LogParkedTask(
					"Memory guard (free RAM dropped to " + availableRamGiB.ToString("0.0", CultureInfo.InvariantCulture) + " GiB, below the " + MemoryGuardMinAvailableRamGiB.ToString("0", CultureInfo.InvariantCulture) + " GiB floor)",
					_managedLocalModel,
					_managedLocalVariant);
				IdleTimeoutNotice?.Invoke(
					"Memory guard: stopped the local model because free RAM dropped to "
					+ availableRamGiB.ToString("0.0", CultureInfo.InvariantCulture)
					+ " GiB (below the " + MemoryGuardMinAvailableRamGiB.ToString("0", CultureInfo.InvariantCulture)
					+ " GiB floor). This protects the PC from running out of memory. The next chat will reload it. "
					+ "To reduce RAM use, lower the context size or set the profile's RAM cache to a fixed value instead of Unlimited.");
				return true;
			}
			finally
			{
				_idleLifecycle.Release();
			}
		}
		finally
		{
			_idleSession.EndUnload();
		}
	}

	/// <summary>
	/// Returns true when a llama-server process is running that this app instance does not
	/// directly own (i.e. <c>_localServerProcess</c> is null or has exited, but a process
	/// named "llama-server" still exists). This covers the case where the app was restarted
	/// and llama-server was already running from a previous session.
	/// </summary>
	private static bool HasOrphanedLlamaServerProcess()
	{
		try
		{
			return System.Diagnostics.Process.GetProcessesByName("llama-server").Length > 0
				|| System.Diagnostics.Process.GetProcessesByName("basalt").Length > 0;
		}
		catch
		{
			return false;
		}
	}

	private async Task ParkLocalAfterStreamHangAsync()
	{
		if (!IsManagedLocalAlive())
		{
			return;
		}

		await _idleLifecycle.WaitAsync(CancellationToken.None).ConfigureAwait(false);
		try
		{
			if (!IsManagedLocalAlive())
			{
				return;
			}

			await StopLocalCoreAsync(preserveParkedForIdleWake: true).ConfigureAwait(false);
			_localSleepingFromIdle = true;
			LogParkedTask(
				"Hang abort (the local stream stalled; parked so the window stays usable)",
				_managedLocalModel,
				_managedLocalVariant);
			IdleTimeoutNotice?.Invoke(
				"Hang abort: parked llama-server so the AI-FluxMux window stays usable. The next local chat reloads it.");
		}
		finally
		{
			_idleLifecycle.Release();
		}
	}

	private async Task PrepareLocalAfterIdleAsync(CancellationToken cancellationToken)
	{
		if (!_localSleepingFromIdle)
		{
			return;
		}

		await _idleLifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			if (!_localSleepingFromIdle || _parkedLocalLaunch is null)
			{
				return;
			}

			ParkedLocalLaunch parked = _parkedLocalLaunch;
			_localSleepingFromIdle = false;
			await LaunchLocalAsync(
				parked.Model,
				parked.Variant,
				parked.ModelDirectory,
				parked.Port,
				parked.VisionEnabled,
				parked.ProjectorPath,
				parked.MaxImageEdge,
				cancellationToken).ConfigureAwait(false);
		}
		finally
		{
			_idleLifecycle.Release();
		}
	}

	private void RememberParkedLocalLaunch(string model, string variant, string modelDirectory, int port, bool visionEnabled, string projectorPath, int maxImageEdge)
	{
		_parkedLocalLaunch = new ParkedLocalLaunch(model, variant, modelDirectory, port, visionEnabled, projectorPath, maxImageEdge);
		_localSleepingFromIdle = false;
		_idleSession.NoteActivity();
	}

	public bool IsManagedLocalProfileLive(string model, string variant)
	{
		Process localServerProcess = _localServerProcess;
		if (localServerProcess == null || _managedLocalPort <= 0)
		{
			return false;
		}

		// HasExited can throw InvalidOperationException or Win32Exception if the
		// process handle is invalid or stale. Treat that as "not alive".
		// (12 Jan: AutoTune click crashed the app; switch benchmark left a zombie
		// process that blocked subsequent launches.)
		bool hasExited;
		try
		{
			hasExited = localServerProcess.HasExited;
		}
		catch (Exception)
		{
			return false;
		}

		return !hasExited
			&& _managedLocalModel.Equals(model ?? string.Empty, StringComparison.OrdinalIgnoreCase)
			&& FirstNonEmpty(_managedLocalVariant, "(defaults)").Equals(FirstNonEmpty(variant, "(defaults)"), StringComparison.OrdinalIgnoreCase);
	}

	public bool IsManagedLocalAlive()
	{
		Process localServerProcess = _localServerProcess;
		if (localServerProcess == null || _managedLocalPort <= 0)
		{
			return false;
		}

		// HasExited can throw InvalidOperationException or Win32Exception if the
		// process handle is invalid or stale. Treat that as "not alive".
		bool hasExited;
		try
		{
			hasExited = localServerProcess.HasExited;
		}
		catch (Exception)
		{
			return false;
		}

		return !hasExited;
	}

	/// <summary>
	/// The port of the currently managed local backend process, or -1 if none is running.
	/// Used by the post-launch context-fit check to query the new model's real token count.
	/// </summary>
	public int ManagedLocalPort => _managedLocalPort;

	/// <summary>
	/// The type of the currently running local server ("Basalt", "llama-server", or null if none).
	/// Used to determine whether the web portal is available (only Basalt has one).
	/// </summary>
	public string? LocalServerType => GetLocalServerType(_localServerProcess);

	public int? GetLocalIdleStopMinutesRemaining()
	{
		if (!_idleTimeoutEnabled || _idleTimeoutMinutes <= 0 || !IsManagedLocalAlive())
		{
			return null;
		}

		if (_idleSession.InFlightChatCount > 0)
		{
			return null;
		}

		var lastActivityUtc = _idleSession.LastActivityUtc;
		return IdleTimeoutPolicy.GetMinutesRemaining(lastActivityUtc, DateTime.UtcNow, _idleTimeoutMinutes);
	}

	public (string Model, string Variant) GetManagedLocalIdentity()
	{
		return (Model: _managedLocalModel, Variant: _managedLocalVariant);
	}

	/// <summary>
	/// Returns the most recently successfully LAUNCHED local profile (model + variant + UTC time),
	/// recorded at launch time (see <see cref="RecordLastLaunchedLocal"/>). This is the source of
	/// truth for auto-load on startup: the user expects the profile they were actually using to
	/// come back, which is the most recent launch — NOT the UI selection and NOT the first Quick
	/// Select slot. Recording at launch (rather than on close) is deliberate because the app does
	/// not always exit gracefully (crash / kill / power loss), so a write-on-close record is
	/// unreliable. Returns empty model when no launch has been recorded yet.
	/// </summary>
	/// <summary>
	/// Path of the separate file that stores the most-recently-launched local profile.
	/// Kept OUT of the main fluxmux_config.json on purpose: FluxMuxConfigService.Save()
	/// (driven by MainViewModel UI settings) rewrites the ENTIRE main config from its own
	/// in-memory copy, which would clobber a LastLaunchedLocal field written by the runtime
	/// service. A separate file avoids that write-collision entirely.
	/// </summary>
	private string LastLaunchedLocalPath
		=> Path.Combine(Path.GetDirectoryName(_configPath) ?? AppContext.BaseDirectory, "last_launched_local.json");

	public (string Model, string Variant, DateTime Utc) GetLastLaunchedLocal()
	{
		try
		{
			string path = LastLaunchedLocalPath;
			if (File.Exists(path))
			{
				JsonObject entry = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
				if (entry is not null)
				{
					string model = entry["model"]?.ToString() ?? string.Empty;
					string variant = entry["variant"]?.ToString() ?? string.Empty;
					if (DateTime.TryParse(entry["utc"]?.ToString() ?? string.Empty,
							CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
							out DateTime utc))
					{
						return (Model: model, Variant: variant, Utc: utc);
					}
					return (Model: model, Variant: variant, Utc: DateTime.MinValue);
				}
			}
		}
		catch
		{
			// Best-effort read; fall through to "no record".
		}
		return (Model: string.Empty, Variant: string.Empty, Utc: DateTime.MinValue);
	}

	public string GetManagedLocalLaunchFingerprint()
		=> _managedLocalLaunchFingerprint ?? string.Empty;

	public void RetargetManagedLocalVariant(string model, string oldVariant, string newVariant)
	{
		if (!_managedLocalModel.Equals(model ?? string.Empty, StringComparison.OrdinalIgnoreCase))
		{
			return;
		}

		if (!FirstNonEmpty(_managedLocalVariant, "(defaults)").Equals(FirstNonEmpty(oldVariant, "(defaults)"), StringComparison.OrdinalIgnoreCase))
		{
			return;
		}

		_managedLocalVariant = newVariant ?? string.Empty;
		if (_parkedLocalLaunch is { } parked
			&& parked.Model.Equals(model ?? string.Empty, StringComparison.OrdinalIgnoreCase)
			&& FirstNonEmpty(parked.Variant, "(defaults)").Equals(FirstNonEmpty(oldVariant, "(defaults)"), StringComparison.OrdinalIgnoreCase))
		{
			_parkedLocalLaunch = parked with { Variant = _managedLocalVariant };
		}
	}

	public bool IsCloudRouteActive()
	{
		return !string.IsNullOrWhiteSpace(_activeCloudProvider) && !string.IsNullOrWhiteSpace(_activeCloudModel);
	}

	public (string Provider, string Model) GetActiveCloudIdentity()
		=> (Provider: _activeCloudProvider, Model: _activeCloudModel);

	public (string Provider, string Model) GetLastSuccessfulCloudIdentity()
		=> (Provider: _lastSuccessfulCloudProvider, Model: _lastSuccessfulCloudModel);

	public void SetRequestRoutingEnabled(bool enabled)
	{
		_requestRoutingEnabled = enabled;
		PatchProxyRoutingFlag();
	}

	public void SetRequestRoutingTopology(string topology)
	{
		_requestRoutingTopology = RequestRoutingTopology.Normalize(topology);
		PatchProxyRoutingFlag();
	}

	private bool IsDualHotRouting()
		=> RequestRoutingTopology.ShouldKeepBothHot(_requestRoutingEnabled, _requestRoutingTopology);

	public void SetCloudRoutingCapacity(string capacity)
	{
		_cloudRoutingCapacity = NormalizeCloudRoutingCapacity(capacity);
		PatchProxyRoutingFlag();
	}

	public void SetEndpointApp(string endpointApp)
	{
		_endpointApp = (endpointApp ?? string.Empty).Trim();
		PatchProxyRoutingFlag();
	}

	public void ResetLocalRequestOverlays()
	{
		_localRequestOverlays.Clear();
		PatchProxyRoutingFlag();
	}

	public void UpsertLocalRequestOverlay(string variant, double temperature, int maxTokens, string? reasoning = null)
	{
		string name = (string.IsNullOrWhiteSpace(variant) ? "(defaults)" : variant.Trim());
		var mode = LocalReasoningLaunchPolicy.NormalizeMode(reasoning);
		_localRequestOverlays.RemoveAll(item => item.Variant.Equals(name, StringComparison.OrdinalIgnoreCase));
		_localRequestOverlays.Add((name, temperature, Math.Max(1, maxTokens), mode));
		PatchProxyRoutingFlag();
	}

	public void ApplyLiveLocalRequestSettings(string variant, double temperature, int maxTokens, string? reasoning)
	{
		_managedLocalReasoning = LocalReasoningLaunchPolicy.NormalizeMode(reasoning);
		if (maxTokens > 0)
		{
			_managedLocalMaxTokens = maxTokens;
		}

		UpsertLocalRequestOverlay(variant, temperature, maxTokens, _managedLocalReasoning);
	}

	public IReadOnlyList<(string Variant, double Temperature, int MaxTokens, string Reasoning)> GetLocalRequestOverlays()
	{
		return _localRequestOverlays.ToList();
	}

	public LastServedRouteSnapshot? ReadLastServedRoute()
	{
		try
		{
			if (!File.Exists(_proxyLastServedPath))
			{
				return null;
			}
			JsonObject root = LoadJson(_proxyLastServedPath);
			string kind = GetString(root, "kind");
			string modelId = GetString(root, "model");
			if (string.IsNullOrWhiteSpace(kind) && string.IsNullOrWhiteSpace(modelId))
			{
				return null;
			}
			return new LastServedRouteSnapshot(kind, GetString(root, "provider"), modelId, GetString(root, "updatedUtc"));
		}
		catch
		{
			return null;
		}
	}

	public GatewayRouteExplanationSnapshot? ReadLastRouteExplanation()
	{
		try
		{
			if (!File.Exists(_proxyLastRouteExplanationPath))
			{
				return null;
			}

			return GatewayRouteExplanation.Parse(LoadJson(_proxyLastRouteExplanationPath) as JsonObject);
		}
		catch
		{
			return null;
		}
	}

	public async Task<LocalValidateSpeedMetrics> ProbeValidateSpeedThroughPublicEndpointAsync(
		int publicGatewayPort,
		string model,
		CancellationToken cancellationToken = default)
		=> await LocalValidateSpeedProbe.ProbePublicEndpointAsync(ProbeHttpClient, publicGatewayPort, model, cancellationToken);

	/// <summary>
	/// Backfills the per-profile token-density ratio (ValidateTokenDensityRatio) from a real
	/// reply's measured ratio, for profiles that don't have a validated value yet. This lets
	/// existing profiles (created before the ratio was saved per-profile) get calibrated
	/// automatically on their next use, without requiring a re-validate. Only writes if the
	/// profile doesn't already have a ValidateTokenDensityRatio value.
	/// </summary>
	private void BackfillProfileTokenDensityRatio(string model, double ratio)
	{
		if (string.IsNullOrWhiteSpace(model) || ratio <= 0)
		{
			return;
		}

		try
		{
			JsonObject root = LoadJsonCached(_configPath);
			if (root["LocalProfiles"] is not JsonObject profiles)
			{
				return;
			}

			// Find the profile for this model (any variant).
			JsonObject? profile = null;
			foreach (var entry in profiles)
			{
				if (entry.Value is JsonObject p &&
					string.Equals(p["Model"]?.ToString() ?? string.Empty, model, StringComparison.Ordinal))
				{
					profile = p;
					break;
				}
			}

			if (profile is null)
			{
				return;
			}

			// Only backfill if the profile doesn't already have a validated ratio.
			if (profile["ValidateTokenDensityRatio"] is not null)
			{
				return;
			}

			profile["ValidateTokenDensityRatio"] = Math.Round(ratio, 4);
			profile["ValidateTokenDensityRatioBackfilledUtc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
			File.WriteAllText(_configPath, root.ToJsonString(new JsonSerializerOptions
			{
				WriteIndented = true
			}));
		}
		catch
		{
			// Best-effort: a backfill failure must not break the gateway turn.
		}
	}

	public void RecordLocalValidateSpeedMetrics(string model, string variant, LocalValidateSpeedMetrics metrics)
	{
		if (!metrics.IsSuccess)
		{
			return;
		}

		// Capture the free VRAM at validate time as the baseline for the launch-time KV-headroom
		// re-check. This is a perishable finding: VRAM availability depends on what else is running,
		// so it must be re-measured at each launch and compared against this baseline.
		double vramFreeGiB = 0;
		if (LocalGpuVramSample.TryRead(out double totalGiB, out double usedGiB, out _))
		{
			vramFreeGiB = Math.Max(0, totalGiB - usedGiB);
		}

		TryUpdateLocalProfileSettings(model, variant, settings =>
		{
			settings["ValidateTtftMs"] = metrics.TtftMs;
			settings["ValidateTokensPerSecond"] = metrics.TokensPerSecond.ToString(CultureInfo.InvariantCulture);
			settings["ValidateCompletionTokens"] = metrics.CompletionTokens;
			settings["ValidatePromptTokens"] = metrics.PromptTokens;
			settings["ValidateVramFreeGiB"] = Math.Round(vramFreeGiB, 2);
			// Durable, memory-independent characteristic: the token-density ratio (measured tokens
			// / chars-4 estimate) is intrinsic to the model's tokenizer, not to the environment.
			// Save it per-profile at validate time so it survives restarts and is available to the
			// pre-switch context warning and live tokens/sec telemetry without depending on the
			// volatile shared prompt_token_ratio.json file.
			if (metrics.PromptTokens > 0)
			{
				const string probePrompt = "Reply with exactly: OK";
				int chars4Estimate = Math.Max(1, probePrompt.Length / 4);
				double ratio = Math.Clamp(metrics.PromptTokens / (double)chars4Estimate, 0.5, 3.0);
				settings["ValidateTokenDensityRatio"] = Math.Round(ratio, 4);
			}
			settings["ValidateSpeedUpdatedUtc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
		});

		// Also mirror the ratio into the volatile shared file so the gateway's in-memory smoothing
		// starts from the validated value rather than 1.0.
		if (metrics.PromptTokens > 0)
		{
			const string probePrompt = "Reply with exactly: OK";
			int chars4Estimate = Math.Max(1, probePrompt.Length / 4);
			double ratio = Math.Clamp(metrics.PromptTokens / (double)chars4Estimate, 0.5, 3.0);
			FluxMuxGatewayHost.SavePromptTokenRatioPublic(LogDirectory, model, ratio);
		}
	}

	public LocalVramVariantSuggestion? FindValidatedVramAlternative(
		string model,
		string variant,
		double freeGiB,
		double footprintGiB,
		double modelFileGiB)
	{
		JsonObject root = LoadJsonCached(_configPath);
		if (root["LocalProfiles"] is not JsonObject profiles)
		{
			return null;
		}

		return LocalVramVariantAdvisor.PickValidatedAlternative(
			profiles,
			model,
			variant,
			freeGiB,
			footprintGiB,
			modelFileGiB);
	}

	public CloudBreakerBlock? ReadCloudBreakerBlock(string provider, string model)
		=> CloudCircuitBreaker.ReadOpenBlock(_proxyCloudBreakerPath, provider, model);

	public CloudRecommendSnapshot? ReadCloudRecommend()
	{
		try
		{
			if (!File.Exists(_proxyCloudRecommendPath))
			{
				return null;
			}
			JsonObject root = LoadJson(_proxyCloudRecommendPath);
			string status = GetString(root, "status");
			if (string.IsNullOrWhiteSpace(status) || status.Equals("idle", StringComparison.OrdinalIgnoreCase))
			{
				return null;
			}
			if (status.Equals("yes", StringComparison.OrdinalIgnoreCase)
			    || status.Equals("no", StringComparison.OrdinalIgnoreCase)
			    || status.Equals(RouteRecoveryPolicy.WaitStatus, StringComparison.OrdinalIgnoreCase)
			    || RouteRecoveryPolicy.IsSteerStatus(status))
			{
				return null;
			}
			var failOnTimeout = false;
			if (!(root["fail_on_timeout"] is JsonValue failValue && failValue.TryGetValue<bool>(out failOnTimeout)))
			{
				failOnTimeout = GetString(root, "fail_on_timeout").Equals("true", StringComparison.OrdinalIgnoreCase);
			}
			if (RouteRecoveryPolicy.IsTimeoutStatus(status)
			    && !RouteRecoveryPolicy.ShouldKeepTimedOutCloudRecommend(failOnTimeout))
			{
				return null;
			}
			string reason = GetString(root, "reason");
			if (string.IsNullOrWhiteSpace(reason) && !status.Equals("pending", StringComparison.OrdinalIgnoreCase) && !status.Equals("timeout", StringComparison.OrdinalIgnoreCase))
			{
				return null;
			}
			return new CloudRecommendSnapshot(
				status,
				reason,
				GetString(root, "updatedUtc"),
				failOnTimeout,
				GetString(root, "source"));
		}
		catch
		{
			return null;
		}
	}

	public bool IsApprovedCloudWindowActive()
	{
		if (!_honorCloudRecommendThisProcess)
		{
			return false;
		}

		try
		{
			if (!File.Exists(_proxyCloudRecommendPath))
			{
				return false;
			}

			JsonObject root = LoadJson(_proxyCloudRecommendPath);
			if (!long.TryParse(GetString(root, "allow_until"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var until)
			    || until <= 0)
			{
				return false;
			}

			return CloudReturnToLocalPolicy.StillHonorCloudWindow(
				GetString(root, "status"),
				GetString(root, "source"),
				until,
				DateTimeOffset.UtcNow.ToUnixTimeSeconds());
		}
		catch
		{
			return false;
		}
	}

	public void AnswerCloudRecommend(bool useCloud)
	{
		_honorCloudRecommendThisProcess = useCloud;
		lock (_proxyStateLock)
		{
			JsonObject jsonObject = (File.Exists(_proxyCloudRecommendPath) ? LoadJson(_proxyCloudRecommendPath) : new JsonObject());
			long untilUnix = DateTimeOffset.UtcNow.AddMinutes(15.0).ToUnixTimeSeconds();
			jsonObject["status"] = (useCloud ? "yes" : "no");
			jsonObject["allow_until"] = (useCloud ? untilUnix : 0);
			jsonObject["suppress_until"] = (useCloud ? 0 : untilUnix);
			if (useCloud)
			{
				jsonObject["return_armed"] = true;
				jsonObject["local_sufficient_count"] = 0;
			}

			jsonObject["updatedUtc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
			File.WriteAllText(_proxyCloudRecommendPath, jsonObject.ToJsonString(new JsonSerializerOptions
			{
				WriteIndented = true
			}));
		}
	}

	public void AnswerPortRuleSteer()
	{
		lock (_proxyStateLock)
		{
			JsonObject jsonObject = (File.Exists(_proxyCloudRecommendPath) ? LoadJson(_proxyCloudRecommendPath) : new JsonObject());
			jsonObject["status"] = RouteRecoveryPolicy.SteerStatus;
			jsonObject["allow_until"] = 0;
			jsonObject["suppress_until"] = 0;
			jsonObject["updatedUtc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
			File.WriteAllText(_proxyCloudRecommendPath, jsonObject.ToJsonString(new JsonSerializerOptions
			{
				WriteIndented = true
			}));
		}
	}

	public void AnswerHangWait()
	{
		lock (_proxyStateLock)
		{
			JsonObject jsonObject = (File.Exists(_proxyCloudRecommendPath) ? LoadJson(_proxyCloudRecommendPath) : new JsonObject());
			jsonObject["status"] = RouteRecoveryPolicy.WaitStatus;
			jsonObject["allow_until"] = 0;
			jsonObject["suppress_until"] = 0;
			jsonObject["updatedUtc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
			File.WriteAllText(_proxyCloudRecommendPath, jsonObject.ToJsonString(new JsonSerializerOptions
			{
				WriteIndented = true
			}));
		}
	}

	public void DeclineReturnToLocal()
	{
		lock (_proxyStateLock)
		{
			JsonObject jsonObject = (File.Exists(_proxyCloudRecommendPath) ? LoadJson(_proxyCloudRecommendPath) : new JsonObject());
			long untilUnix = DateTimeOffset.UtcNow.AddMinutes(15.0).ToUnixTimeSeconds();
			var allowUntil = GetString(jsonObject, "allow_until");
			if (!long.TryParse(allowUntil, NumberStyles.Integer, CultureInfo.InvariantCulture, out var existingUntil)
			    || existingUntil <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
			{
				existingUntil = untilUnix;
			}

			jsonObject["status"] = "yes";
			jsonObject["allow_until"] = existingUntil;
			jsonObject["suppress_until"] = 0;
			jsonObject["return_armed"] = false;
			jsonObject["local_sufficient_count"] = 0;
			jsonObject["source"] = CloudReturnToLocalPolicy.Source;
			jsonObject["reason"] = string.Empty;
			jsonObject["updatedUtc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
			File.WriteAllText(_proxyCloudRecommendPath, jsonObject.ToJsonString(new JsonSerializerOptions
			{
				WriteIndented = true
			}));
		}
	}

	public void DismissCloudRecommend()
	{
		lock (_proxyStateLock)
		{
			JsonObject jsonObject = (File.Exists(_proxyCloudRecommendPath) ? LoadJson(_proxyCloudRecommendPath) : new JsonObject());
			jsonObject["status"] = "idle";
			jsonObject["allow_until"] = 0;
			jsonObject["suppress_until"] = 0;
			jsonObject["updatedUtc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
			File.WriteAllText(_proxyCloudRecommendPath, jsonObject.ToJsonString(new JsonSerializerOptions
			{
				WriteIndented = true
			}));
		}
	}

	public void ClearStaleRecoveryPromptsOnStartup()
	{
		_honorCloudRecommendThisProcess = false;
		DismissCloudRecommend();
		ClearLocalReloadRecommend();
	}

	public LocalReloadRecommendSnapshot? ReadLocalReloadRecommend()
	{
		return _supervisor?.ReadLocalReloadRecommend();
	}


	private string? FormatStoredLocalReloadReason(JsonObject root)
	{
		if (ParseBool(GetString(root, "cloud_failover"), false))
		{
			var storedFailover = ReplaceOtherAppWording(GetString(root, "reason"));
			return string.IsNullOrWhiteSpace(storedFailover) ? null : storedFailover;
		}

		string candModel = GetString(root, "model");
		string candVariant = GetString(root, "variant");
		bool nearLimitEarly = ParseBool(GetString(root, "nearLimit"), false);
		bool compactRecommended = ParseBool(GetString(root, "compactRecommended"), false);
		if (string.IsNullOrWhiteSpace(candModel) && !nearLimitEarly && !compactRecommended)
		{
			return null;
		}

		JsonObject state = File.Exists(_proxyRuntimeStatePath) ? LoadJson(_proxyRuntimeStatePath) : new JsonObject();
		string hotModel = FirstNonEmpty(GetString(root, "hotModel"), GetString(state, "local_preferred_model"), candModel);
		string hotVariant = FirstNonEmpty(GetString(root, "hotVariant"), GetString(state, "local_variant"), "(defaults)");
		bool hotVision = FirstNonEmpty(GetString(root, "hotVision"), GetString(state, "local_vision")).Equals("Enabled", StringComparison.OrdinalIgnoreCase);
		string hotReasoning = FirstNonEmpty(GetString(root, "hotReasoning"), GetString(state, "local_reasoning"), "Off");
		int hotContext = GetProfileInt(root, "hotContext", ParseInt(GetString(state, "local_context"), 0));

		JsonObject profiles = (LoadJsonCached(_configPath)["LocalProfiles"] as JsonObject) ?? new JsonObject();
		JsonObject? profile = FindLocalProfile(profiles, candModel, candVariant);
		string candVision = FirstNonEmpty(GetString(root, "candVision"), profile is null ? string.Empty : GetString(profile, "LocalVisionEnabled"), "Disabled");
		string candReasoning = FirstNonEmpty(GetString(root, "candReasoning"), profile is null ? string.Empty : GetString(profile, "LocalReasoning"), "Off");
		int candContext = GetProfileInt(root, "candContext", profile is null ? 0 : GetProfileInt(profile, "OverrideContext", 0));
		if (hotContext <= 0)
		{
			JsonObject? hotProfile = FindLocalProfile(profiles, hotModel, hotVariant);
			hotContext = hotProfile is null ? 0 : GetProfileInt(hotProfile, "OverrideContext", 0);
		}

		bool needVision = ParseBool(GetString(root, "needVision"), !hotVision && candVision.Equals("Enabled", StringComparison.OrdinalIgnoreCase));
		bool needThinking = ParseBool(GetString(root, "needThinking"), false);
		int neededContext = ParseInt(GetString(root, "neededContext"), 0);
		bool nearLimit = ParseBool(GetString(root, "nearLimit"), false);
		bool destinationTight = ParseBool(GetString(root, "destinationTight"), false);
		bool compactAlreadyOn = ParseBool(GetString(root, "forward_compact"), false);
		bool betterChance = ParseBool(GetString(root, "betterChance"), false);
		if (!needVision && !needThinking && neededContext <= 0 && !nearLimit && !compactAlreadyOn
			&& string.IsNullOrWhiteSpace(candModel) == false)
		{
			string stored = GetString(root, "reason");
			needVision = stored.Contains("picture", StringComparison.OrdinalIgnoreCase)
				|| stored.Contains("Images is off", StringComparison.OrdinalIgnoreCase)
				|| stored.Contains("Images is Disabled", StringComparison.OrdinalIgnoreCase);
			needThinking = stored.Contains("thinking", StringComparison.OrdinalIgnoreCase)
				|| stored.Contains("Reasoning is Off", StringComparison.OrdinalIgnoreCase);
			neededContext = 0;
		}

		if (!needVision && !needThinking && neededContext <= 0 && !nearLimit && string.IsNullOrWhiteSpace(candModel) && !compactRecommended)
		{
			return null;
		}

		JsonObject? candidate = string.IsNullOrWhiteSpace(candModel)
			? null
			: new JsonObject
			{
				["model"] = candModel,
				["variant"] = candVariant,
				["vision"] = candVision.Equals("Enabled", StringComparison.OrdinalIgnoreCase) ? "Enabled" : "Disabled",
				["reasoning"] = candReasoning,
				["context"] = candContext,
				["sameGguf"] = candModel.Equals(hotModel, StringComparison.OrdinalIgnoreCase)
			};

		var lastServed = ReadLastServedRoute();
		return LocalReloadRouting.BuildOfferReason(
			hotModel,
			hotVariant,
			hotVision,
			hotReasoning,
			hotContext,
			needVision,
			needThinking,
			neededContext,
			candidate,
			nearLimit,
			destinationTight,
			compactAlreadyOn,
			betterChance,
			true,
			lastServed?.Kind,
			ProxyRuntimeStateSecrets.FormatCloudLabel(lastServed?.Provider, lastServed?.Model));
	}

	private static string ReplaceOtherAppWording(string message)
	{
		if (string.IsNullOrWhiteSpace(message))
		{
			return message;
		}

		return message
			.Replace("your other AI app", "the Client app", StringComparison.OrdinalIgnoreCase)
			.Replace("Your other AI app", "The Client app")
			.Replace("your other app", "the Client app", StringComparison.OrdinalIgnoreCase)
			.Replace("Your other app", "The Client app");
	}

	public void AnswerLocalReloadRecommend(bool loadSuggested, bool enableCompact = false)
	{
		_supervisor?.AnswerLocalReloadRecommend(loadSuggested, enableCompact);
	}


	/// <summary>
	/// Answers the document context dialog. The mode is one of:
	/// "full_this_turn" (run the document in RAM at full precision for this turn),
	/// "full_n_turns" (run at full precision for N turns),
	/// "summarize" (create a compact summary), or
	/// "cancel" (abort the turn).
	/// </summary>
	public void AnswerDocumentContextDialog(string mode, int turns = 0)
	{
		lock (_proxyStateLock)
		{
			JsonObject jsonObject = (File.Exists(_proxyLocalReloadRecommendPath) ? LoadJson(_proxyLocalReloadRecommendPath) : new JsonObject());
			long until = DateTimeOffset.UtcNow.AddMinutes(15.0).ToUnixTimeSeconds();

			if (mode.Equals("cancel", StringComparison.OrdinalIgnoreCase))
			{
				// Cancel: abort the turn, suppress similar prompts for 15 minutes.
				jsonObject["status"] = "no";
				jsonObject["documentContextMode"] = "cancelled";
				jsonObject["suppress_until"] = until;
				jsonObject["allow_until"] = 0;
			}
			else if (mode.Equals("summarize", StringComparison.OrdinalIgnoreCase))
			{
				// Summarize: let compaction proceed (the document will be summarized).
				jsonObject["status"] = "no";
				jsonObject["documentContextMode"] = "summarize";
				jsonObject["forward_compact"] = true;
				jsonObject["suppress_until"] = 0;
				jsonObject["allow_until"] = 0;
			}
			else
			{
				// Full fidelity (this turn or N turns): skip compaction, run in RAM.
				jsonObject["status"] = "yes";
				jsonObject["documentContextMode"] = (mode.Equals("full_n_turns", StringComparison.OrdinalIgnoreCase) && turns > 0)
					? "full_n_turns"
					: "full_this_turn";
				jsonObject["documentContextTurns"] = turns.ToString();
				jsonObject["forward_compact"] = false;
				jsonObject["suppress_until"] = 0;
				jsonObject["allow_until"] = 0;
			}

			jsonObject["updatedUtc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
			File.WriteAllText(_proxyLocalReloadRecommendPath, jsonObject.ToJsonString(new JsonSerializerOptions
			{
				WriteIndented = true
			}));
		}
	}

	/// <summary>
	/// Dismisses the Hail Mary banner without running the middle-cut. The user chose to
	/// start a fresh chat or take another action instead. Also called automatically when
	/// the chat has continued successfully for a couple of turns without further context
	/// warnings (the banner is no longer relevant).
	/// </summary>
	public void DismissHailMaryBanner()
	{
		try
		{
			HailMaryDismissed?.Invoke();
		}
		catch
		{
		}
	}

	/// <summary>
	/// Raises the Hail Mary offer event to the UI. Called by the gateway when a turn 400s
	/// on context overflow and the non-destructive prune pipeline already ran.
	/// </summary>
	public void OfferHailMary(string diagnosticsLine)
	{
		try
		{
			HailMaryOffered?.Invoke(diagnosticsLine);
		}
		catch
		{
		}
	}

	private void SeedForwardCompactFromProfile(string model, string variant)
	{
		try
		{
			JsonObject root = LoadJsonCached(_configPath);
			JsonObject? profile = ResolveLocalProfile(root, model, variant);
			// "Compact is on" follows the profile's "Context compaction controlled by" choice: on unless
			// the profile leaves context compaction to the Client app. The old Fit and memory "Compact" tick
			// (AutoCompressEnabled) is no longer on the page, so it must not be able to silently
			// switch shortening off; it stays in JSON only so older files load.
			bool compactEnabled = !string.Equals(
				GetString(profile, "LocalAutoCompactMode"), "none", StringComparison.OrdinalIgnoreCase);
			lock (_proxyStateLock)
			{
				JsonObject jsonObject = File.Exists(_proxyLocalReloadRecommendPath)
					? LoadJson(_proxyLocalReloadRecommendPath)
					: new JsonObject();
				jsonObject["forward_compact"] = compactEnabled;
				if (string.IsNullOrWhiteSpace(GetString(jsonObject, "status")))
				{
					jsonObject["status"] = "idle";
				}

				jsonObject["updatedUtc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
				File.WriteAllText(_proxyLocalReloadRecommendPath, jsonObject.ToJsonString(new JsonSerializerOptions
				{
					WriteIndented = true
				}));
			}
		}
		catch
		{
		}
	}

	public void ApplyProfileForwardCompactSetting(string model, string variant)
		=> SeedForwardCompactFromProfile(model, variant);

	public void ClearLocalReloadRecommend()
	{
		_supervisor?.ClearLocalReloadRecommend();
	}


	public Task<RuntimeActionResult> ApplyRequestRoutingAsync(bool enabled, CancellationToken cancellationToken = default(CancellationToken))
	{
		_ = cancellationToken;
		_requestRoutingEnabled = enabled;
		PatchProxyRoutingFlag();
		return Task.FromResult(new RuntimeActionResult
		{
			IsSuccess = true,
			Status = (enabled ? "Request routing on" : "Request routing off"),
			Details = (enabled
				? "Launch a local profile and a cloud profile to keep both hot. The public URL stays the same; each request picks a ready target. Use Cloud Usage Mode to favour local-only routing when both are running."
				: "Launch is exclusive again: launching one side stops the other. The public URL is unchanged.")
		});
	}

	public IReadOnlyList<InstalledLocalServerCandidate> GetInstalledLocalServers()
	{
		return GetInstalledLocalServerCandidates();
	}

	public bool IsSupportedManagedLocalServer(string executablePath)
	{
		string fileName = Path.GetFileName(executablePath);
		bool isLlama = fileName.Equals("llama-server.exe", StringComparison.OrdinalIgnoreCase);
		bool isBasalt = fileName.Equals("basalt.exe", StringComparison.OrdinalIgnoreCase);
		if (!isLlama && !isBasalt)
		{
			return false;
		}
		return File.Exists(executablePath) && IsCompatibleLocalServerExecutable(executablePath);
	}

	public async Task ShutdownManagedRuntimesAsync(bool shutdownGateway = false)
	{
		if (shutdownGateway && Interlocked.Exchange(ref _exitShutdownCompleted, 1) == 1)
		{
			return;
		}
		try
		{
			_idleLoopCts?.Cancel();
		}
		catch
		{
		}
		int leftoverLocalPort = ((_managedLocalPort > 0) ? _managedLocalPort : ReadLocalRuntimeStatePort());
		try
		{
			await StopLocalAsync();
		}
		catch
		{
		}
		if (leftoverLocalPort > 0 && IsTcpPortOpen("127.0.0.1", leftoverLocalPort))
		{
			TryStopLocalEndpointOwnerByPort(leftoverLocalPort, out int _, out string _);
			await WaitForPortToCloseAsync(leftoverLocalPort, CancellationToken.None, 3000);
		}
		try
		{
			await StopCloudAsync();
		}
		catch
		{
		}
		if (!shutdownGateway)
		{
			return;
		}
		try
		{
			if (_gatewayHost != null)
			{
				await _gatewayHost.StopAsync();
			}
		}
		catch
		{
		}
		_managedProxyPort = -1;
		ClearProxyRuntimeState("application-exit");
		ClearLocalRuntimeState("application-exit");
	}

	public async Task<RuntimeActionResult> ValidateCloudAsync(string provider, string model, CancellationToken cancellationToken = default(CancellationToken))
	{
		JsonObject root = LoadJsonCached(_configPath);
		JsonObject secrets = LoadJsonCached(_secretsPath);
		string keyName = provider switch
		{
			"Gemini" => "GeminiApiKey", 
			"Anthropic" => "AnthropicApiKey", 
			"OpenAI" => "OpenAiApiKey", 
			"Copilot GitHub" => "GitHubCopilotApiKey", 
			_ => string.Empty, 
		};
		string key = CustomCloudProviderRegistry.IsCustomCompat(provider, root)
			? CustomCloudProviderRegistry.GetApiKey(secrets, root, provider)
			: FirstNonEmpty(GetString(secrets, keyName), GetString(root, keyName));
		string endpoint = provider switch
		{
			"OpenAI" => GetString(root, "OpenAiEndpoint"), 
			"Copilot GitHub" => GetString(root, "GitHubCopilotEndpoint"), 
			_ => CustomCloudProviderRegistry.IsCustomCompat(provider, root)
				? CustomCloudProviderRegistry.GetEndpoint(root, provider)
				: string.Empty, 
		};
		if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(model))
		{
			return new RuntimeActionResult
			{
				IsSuccess = false,
				Status = "Cloud validation failed",
				Details = "Provider and model must both be selected."
			};
		}
		if (!string.IsNullOrWhiteSpace(keyName) && string.IsNullOrWhiteSpace(key)
			&& !CustomCloudProviderRegistry.IsCustomCompat(provider, root))
		{
			return new RuntimeActionResult
			{
				IsSuccess = false,
				Status = "Cloud validation failed",
				Details = $"Missing API key for {provider} ({keyName})."
			};
		}
		if (CustomCloudProviderRegistry.IsCustomCompat(provider, root)
			&& string.IsNullOrWhiteSpace(key)
			&& !string.Equals(CustomCloudProviderRegistry.GetAuthMode(root, provider), "None", StringComparison.OrdinalIgnoreCase))
		{
			return new RuntimeActionResult
			{
				IsSuccess = false,
				Status = "Cloud validation failed",
				Details = $"Missing API key for {provider}."
			};
		}
		if (!string.IsNullOrWhiteSpace(endpoint) && !Uri.TryCreate(endpoint, UriKind.Absolute, out Uri _))
		{
			return new RuntimeActionResult
			{
				IsSuccess = false,
				Status = "Cloud validation failed",
				Details = "Invalid endpoint URI for " + provider + ": " + endpoint
			};
		}
		if (!string.IsNullOrWhiteSpace(endpoint))
		{
			try
			{
				using HttpRequestMessage req = new HttpRequestMessage(HttpMethod.Head, endpoint);
				using HttpResponseMessage resp = await HttpClient.SendAsync(req, cancellationToken);
				string probe = $"Endpoint probe HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}";
				if (IsOpenAiStyleProvider(provider))
				{
					(bool IsSuccess, string StatusDetail, RuntimeActionResult? Failure) modelCheck = await ProbeOpenAiStyleModelAsync(provider, endpoint, key, model, cancellationToken);
					if (!modelCheck.IsSuccess)
					{
						return modelCheck.Failure ?? new RuntimeActionResult
						{
							IsSuccess = false,
							Status = "Cloud validation failed",
							Details = provider + " / " + model + " model probe failed without details."
						};
					}
					probe = probe + "; model probe HTTP " + modelCheck.StatusDetail;
				}
				return new RuntimeActionResult
				{
					IsSuccess = true,
					Status = "Cloud validation passed",
					Details = $"{provider} / {model} looks configured. {probe}"
				};
			}
			catch (Exception ex)
			{
				if (IsOpenAiStyleProvider(provider))
				{
					(bool IsSuccess, string StatusDetail, RuntimeActionResult? Failure) modelCheck2 = await ProbeOpenAiStyleModelAsync(provider, endpoint, key, model, cancellationToken);
					if (!modelCheck2.IsSuccess)
					{
						return modelCheck2.Failure ?? new RuntimeActionResult
						{
							IsSuccess = false,
							Status = "Cloud validation failed",
							Details = provider + " / " + model + " model probe failed without details."
						};
					}
					return new RuntimeActionResult
					{
						IsSuccess = true,
						Status = "Cloud validation passed",
						Details = $"{provider} / {model} key+shape valid; endpoint HEAD probe skipped ({ex.GetType().Name}). Model probe passed ({modelCheck2.StatusDetail})."
					};
				}
				return new RuntimeActionResult
				{
					IsSuccess = true,
					Status = "Cloud validation passed (offline endpoint probe)",
					Details = $"{provider} / {model} key+shape valid; endpoint probe skipped: {ex.GetType().Name}"
				};
			}
		}
		return new RuntimeActionResult
		{
			IsSuccess = true,
			Status = "Cloud validation passed",
			Details = provider + " / " + model + " key and configuration shape look valid."
		};
	}

	public async Task<CloudModelCatalogResult> ListCloudModelsAsync(string provider, CancellationToken cancellationToken = default(CancellationToken), string? keyOverride = null)
	{
		JsonObject root = LoadJsonCached(_configPath);
		JsonObject secrets = LoadJsonCached(_secretsPath);
		string keyName = provider switch
		{
			"Gemini" => "GeminiApiKey", 
			"Anthropic" => "AnthropicApiKey", 
			"OpenAI" => "OpenAiApiKey", 
			"Copilot GitHub" => "GitHubCopilotApiKey", 
			_ => string.Empty, 
		};
		string storedKey = CustomCloudProviderRegistry.IsCustomCompat(provider, root)
			? CustomCloudProviderRegistry.GetApiKey(secrets, root, provider)
			: FirstNonEmpty(GetString(secrets, keyName), GetString(root, keyName));
		string key = (string.IsNullOrWhiteSpace(keyOverride) ? storedKey : keyOverride.Trim());
		if (string.IsNullOrWhiteSpace(provider))
		{
			return new CloudModelCatalogResult
			{
				IsSuccess = false,
				Status = "Model lookup failed",
				Details = "Choose a cloud provider first."
			};
		}
		var authMode = CustomCloudProviderRegistry.IsCustomCompat(provider, root)
			? CustomCloudProviderRegistry.GetAuthMode(root, provider)
			: "Bearer";
		if (string.IsNullOrWhiteSpace(key) && !string.Equals(authMode, "None", StringComparison.OrdinalIgnoreCase))
		{
			return new CloudModelCatalogResult
			{
				IsSuccess = false,
				Status = "Model lookup failed",
				Details = "Store an API key for " + provider + " on the Servers tab before Refresh Models can ask that provider for current ids."
			};
		}
		try
		{
			using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			timeout.CancelAfter(TimeSpan.FromSeconds(20L));
			var traitsById = new Dictionary<string, CloudCatalogVision.Traits>(StringComparer.OrdinalIgnoreCase);
			List<string> list;
			if (string.Equals(provider, "Gemini", StringComparison.OrdinalIgnoreCase))
			{
				list = await ListGeminiModelsAsync(key, timeout.Token, traitsById);
			}
			else if (string.Equals(provider, "Anthropic", StringComparison.OrdinalIgnoreCase))
			{
				list = await ListAnthropicModelsAsync(key, timeout.Token, traitsById);
			}
			else if (string.Equals(provider, "OpenAI", StringComparison.OrdinalIgnoreCase))
			{
				list = await ListOpenAiStyleModelsAsync(FirstNonEmpty(GetString(root, "OpenAiEndpoint"), "https://api.openai.com/v1"), "/models", key, "Bearer", "Authorization", filterChatLike: true, copilotCatalog: false, timeout.Token, traitsById);
			}
			else if (string.Equals(provider, "Copilot GitHub", StringComparison.OrdinalIgnoreCase))
			{
				list = await ListOpenAiStyleModelsAsync(FirstNonEmpty(GetString(root, "GitHubCopilotEndpoint"), "https://api.githubcopilot.com"), "/models", key, "Bearer", "Authorization", filterChatLike: true, copilotCatalog: true, timeout.Token, traitsById);
			}
			else if (CustomCloudProviderRegistry.IsCustomCompat(provider, root))
			{
				list = await ListOpenAiStyleModelsAsync(
					FirstNonEmpty(CustomCloudProviderRegistry.GetEndpoint(root, provider), "https://api.openai.com/v1"),
					CustomCloudProviderRegistry.GetModelsPath(root, provider),
					key,
					CustomCloudProviderRegistry.GetAuthMode(root, provider),
					CustomCloudProviderRegistry.GetApiKeyHeader(root, provider),
					filterChatLike: false,
					copilotCatalog: false,
					timeout.Token,
					traitsById);
			}
			else
			{
				list = new List<string>();
			}
			List<string> models = list;
			List<string> unique = CloudModelCatalogFilter.Filter(provider, models);
			var keptTraits = new Dictionary<string, CloudCatalogVision.Traits>(StringComparer.OrdinalIgnoreCase);
			foreach (var id in unique)
			{
				if (traitsById.TryGetValue(id, out var traits))
				{
					keptTraits[id] = traits;
					_cloudCatalogTraits[CloudTraitCacheKey(provider, id)] = traits;
				}
			}

			if (unique.Count == 0)
			{
				return new CloudModelCatalogResult
				{
					IsSuccess = true,
					Status = "Provider accepted this key",
					Details = provider + " accepted this key but did not return a chat-oriented model list."
				};
			}
			string catalogNote = string.Equals(provider, "Copilot GitHub", StringComparison.OrdinalIgnoreCase)
				? " Copilot can still list ids that are not yet callable on the chat route AI-FluxMux uses — run Validate to endpoint on each profile before Quick Select."
				: " Run Validate to endpoint on Model Profiles before Quick Select offers a profile.";
			return new CloudModelCatalogResult
			{
				IsSuccess = true,
				Status = "Model lookup succeeded",
				Details = $"Found {unique.Count} chat-oriented {provider} model id(s). Open Model Profiles to create a cloud profile when you are ready.{catalogNote}",
				Models = unique,
				TraitsByModel = keptTraits
			};
		}
		catch (OperationCanceledException)
		{
			return new CloudModelCatalogResult
			{
				IsSuccess = false,
				Status = "Model lookup timed out",
				Details = provider + " did not return a model list in time. Check the connection and try again."
			};
		}
		catch (HttpRequestException ex2)
		{
			return new CloudModelCatalogResult
			{
				IsSuccess = false,
				Status = "Model lookup failed",
				Details = provider + " did not accept this key (" + ex2.Message + "). Confirm you saved the correct key for this provider on the Servers tab."
			};
		}
		catch (Exception ex3)
		{
			return new CloudModelCatalogResult
			{
				IsSuccess = false,
				Status = "Model lookup failed",
				Details = provider + " could not complete this key check (" + ex3.GetType().Name + "). Try again, or confirm the key on the Servers tab."
			};
		}
	}

	private async Task<List<string>> ListGeminiModelsAsync(string key, CancellationToken cancellationToken, IDictionary<string, CloudCatalogVision.Traits>? traitsById = null)
	{
		List<string> ids = new List<string>();
		string pageToken = null;
		for (int page = 0; page < 8; page++)
		{
			string url = "https://generativelanguage.googleapis.com/v1beta/models?pageSize=100&key=" + Uri.EscapeDataString(key);
			if (!string.IsNullOrWhiteSpace(pageToken))
			{
				url = url + "&pageToken=" + Uri.EscapeDataString(pageToken);
			}
			using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, url);
			using HttpResponseMessage response = await ProbeHttpClient.SendAsync(request, cancellationToken);
			string body = await response.Content.ReadAsStringAsync(cancellationToken);
			if (!response.IsSuccessStatusCode)
			{
				throw new HttpRequestException($"Gemini models HTTP {(int)response.StatusCode}");
			}
			JsonNode jsonNode = JsonNode.Parse(body);
			if (!(jsonNode is JsonObject root))
			{
				break;
			}
			jsonNode = root["models"];
			if (jsonNode is JsonArray models)
			{
				foreach (JsonObject entry in models.OfType<JsonObject>())
				{
					jsonNode = entry["supportedGenerationMethods"];
					if (!(jsonNode is JsonArray { Count: >0 } methods) || methods.Any((JsonNode method) => string.Equals(method?.ToString(), "generateContent", StringComparison.OrdinalIgnoreCase)))
					{
						string name = entry["name"]?.ToString() ?? string.Empty;
						string id = (name.Contains('/', StringComparison.Ordinal) ? name.Substring(name.LastIndexOf('/') + 1) : name);
						if (!string.IsNullOrWhiteSpace(id))
						{
							ids.Add(id);
							if (traitsById is not null)
							{
								var traits = CloudCatalogVision.TryRead(entry);
								if (traits.Vision.HasValue || traits.ContextTokens.HasValue
									|| traits.MaxTokens.HasValue || traits.Reasoning.HasValue)
								{
									traitsById[id] = traits;
								}
							}
						}
					}
				}
			}
			pageToken = root["nextPageToken"]?.ToString();
			if (string.IsNullOrWhiteSpace(pageToken))
			{
				break;
			}
			continue;
		}
		return ids;
	}

	private async Task<List<string>> ListAnthropicModelsAsync(string key, CancellationToken cancellationToken, IDictionary<string, CloudCatalogVision.Traits>? traitsById = null)
	{
		List<string> ids = new List<string>();
		string afterId = null;
		for (int page = 0; page < 8; page++)
		{
			string url = "https://api.anthropic.com/v1/models?limit=100";
			if (!string.IsNullOrWhiteSpace(afterId))
			{
				url = url + "&after_id=" + Uri.EscapeDataString(afterId);
			}
			using (HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, url))
			{
				request.Headers.TryAddWithoutValidation("x-api-key", key);
				request.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
				using HttpResponseMessage response = await ProbeHttpClient.SendAsync(request, cancellationToken);
				string body = await response.Content.ReadAsStringAsync(cancellationToken);
				if (!response.IsSuccessStatusCode)
				{
					throw new HttpRequestException($"Anthropic models HTTP {(int)response.StatusCode}");
				}
				JsonNode jsonNode = JsonNode.Parse(body);
				if (jsonNode is JsonObject root)
				{
					var snapshot = CloudCatalogVision.Collect(root, filterChatLike: false);
					if (traitsById is not null)
					{
						CloudCatalogVision.Merge(traitsById, snapshot.TraitsById);
					}

					List<string> pageIds = snapshot.Ids.Count > 0 ? new List<string>(snapshot.Ids) : ExtractModelIds(root, filterChatLike: false);
					ids.AddRange(pageIds);
					bool hasMore;
					if (!string.Equals(root["has_more"]?.ToString(), "true", StringComparison.OrdinalIgnoreCase))
					{
						jsonNode = root["has_more"];
						bool nextPage = false;
						hasMore = (jsonNode is JsonValue value && value.TryGetValue<bool>(out nextPage)) & nextPage;
					}
					else
					{
						hasMore = true;
					}
					object obj;
					if (pageIds.Count <= 0)
					{
						obj = root["last_id"]?.ToString();
					}
					else
					{
						obj = pageIds[pageIds.Count - 1];
					}
					afterId = (string)obj;
					if (hasMore && !string.IsNullOrWhiteSpace(afterId))
					{
						continue;
					}
				}
			}
			break;
		}
		return ids;
	}

	private async Task<List<string>> ListOpenAiStyleModelsAsync(string endpoint, string modelsPath, string key, string authMode, string apiKeyHeader, bool filterChatLike, bool copilotCatalog, CancellationToken cancellationToken, IDictionary<string, CloudCatalogVision.Traits>? traitsById = null)
	{
		using HttpRequestMessage request = new HttpRequestMessage(requestUri: CombineEndpointAndPath(endpoint, modelsPath), method: HttpMethod.Get);
		ApplyCloudCatalogAuth(request, key, authMode, apiKeyHeader);
		if (copilotCatalog)
		{
			CopilotIntegratorHeaders.Apply(request);
		}
		using HttpResponseMessage response = await ProbeHttpClient.SendAsync(request, cancellationToken);
		string body = await response.Content.ReadAsStringAsync(cancellationToken);
		if (!response.IsSuccessStatusCode)
		{
			throw new HttpRequestException($"Models HTTP {(int)response.StatusCode}");
		}
		JsonNode payload = JsonNode.Parse(body);
		if (payload == null)
		{
			return new List<string>();
		}

		var snapshot = CloudCatalogVision.Collect(payload, filterChatLike);
		if (traitsById is not null)
		{
			CloudCatalogVision.Merge(traitsById, snapshot.TraitsById);
		}

		return snapshot.Ids.Count > 0 ? new List<string>(snapshot.Ids) : new List<string>();
	}

	private static void ApplyCloudCatalogAuth(HttpRequestMessage request, string key, string authMode, string apiKeyHeader)
	{
		if (!string.IsNullOrWhiteSpace(key) && !authMode.Equals("None", StringComparison.OrdinalIgnoreCase))
		{
			if (authMode.Equals("Bearer", StringComparison.OrdinalIgnoreCase) || apiKeyHeader.Equals("Authorization", StringComparison.OrdinalIgnoreCase))
			{
				request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + key);
			}
			else
			{
				request.Headers.TryAddWithoutValidation(string.IsNullOrWhiteSpace(apiKeyHeader) ? "Authorization" : apiKeyHeader, key);
			}
		}
	}

	private static string CombineEndpointAndPath(string endpoint, string path)
	{
		string baseUrl = (endpoint ?? string.Empty).Trim().TrimEnd('/');
		string relativePath = (string.IsNullOrWhiteSpace(path) ? "/models" : path.Trim());
		if (!relativePath.StartsWith('/'))
		{
			relativePath = "/" + relativePath;
		}
		if (baseUrl.EndsWith(relativePath, StringComparison.OrdinalIgnoreCase))
		{
			return baseUrl;
		}
		return baseUrl + relativePath;
	}

	private static List<string> ExtractModelIds(JsonNode payload, bool filterChatLike)
	{
		List<string> list = new List<string>();
		JsonArray entries;
		if (payload is JsonObject jsonObject)
		{
			if (jsonObject["data"] is JsonArray data)
			{
				entries = data;
			}
			else if (jsonObject["models"] is JsonArray models)
			{
				entries = models;
			}
			else
			{
				entries = new JsonArray();
			}
		}
		else if (payload is JsonArray array)
		{
			entries = array;
		}
		else
		{
			entries = new JsonArray();
		}
		foreach (JsonNode item in entries)
		{
			string modelId;
			if (item is JsonObject modelObject)
			{
				modelId = !string.IsNullOrWhiteSpace(modelObject["id"]?.ToString())
					? modelObject["id"].ToString()
					: (modelObject["name"]?.ToString() ?? string.Empty);
			}
			else if (item is JsonValue jsonValue)
			{
				modelId = jsonValue.ToString();
			}
			else
			{
				modelId = string.Empty;
			}
			if (modelId.Contains('/', StringComparison.Ordinal) && modelId.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
			{
				modelId = modelId.Substring(modelId.LastIndexOf('/') + 1);
			}
			if (!string.IsNullOrWhiteSpace(modelId) && (!filterChatLike || CloudModelCatalogFilter.IsLikelyChatModelId(modelId)))
			{
				list.Add(modelId.Trim());
			}
		}
		return list;
	}

	public async Task<RuntimeActionResult> TestLocalServerReadinessAsync(string modelDirectory, int port, CancellationToken cancellationToken = default(CancellationToken))
	{
		string serverPath = ResolveLlamaServerPath();
		if (!File.Exists(serverPath))
		{
			return new RuntimeActionResult
			{
				IsSuccess = false,
				Status = "Local server readiness failed",
				Details = "llama-server executable not found at resolved path: " + serverPath + ". Choose an installation on the Servers tab first."
			};
		}
		try
		{
			string helpText = GetLlamaHelpText(serverPath);
			if (string.IsNullOrWhiteSpace(helpText))
			{
				return new RuntimeActionResult
				{
					IsSuccess = false,
					Status = "Local server readiness failed",
					Details = "llama-server at '" + serverPath + "' did not respond to --help. The file may not be a working llama-server binary."
				};
			}
		}
		catch (Exception ex)
		{
			return new RuntimeActionResult
			{
				IsSuccess = false,
				Status = "Local server readiness failed",
				Details = "llama-server at '" + serverPath + "' could not be started for a version check: " + ex.Message
			};
		}
		if (string.IsNullOrWhiteSpace(modelDirectory) || !Directory.Exists(modelDirectory))
		{
			return new RuntimeActionResult
			{
				IsSuccess = false,
				Status = "Local server readiness failed",
				Details = "Local model directory is missing or not accessible. Select a valid folder; local models can be added later."
			};
		}
		if (port < 1 || port > 65535)
		{
			return new RuntimeActionResult
			{
				IsSuccess = false,
				Status = "Local server readiness failed",
				Details = $"Invalid Port: {port}."
			};
		}
		int localBackendPort = port + 1;
		if (localBackendPort > 65535)
		{
			return new RuntimeActionResult
			{
				IsSuccess = false,
				Status = "Local server readiness failed",
				Details = $"Port {port} cannot reserve its daemon port (private listen port for llama-server, usually Port+1)."
			};
		}
		bool portIsOccupied = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any((IPEndPoint endpoint) => endpoint.Port == localBackendPort);
		bool managedServerCanBeRestarted;
		if (_managedLocalPort == localBackendPort)
		{
			Process localServerProcess = _localServerProcess;
			// HasExited can throw Win32Exception on a stale handle.
			bool lsHasExited = true;
			if (localServerProcess != null)
			{
				try { lsHasExited = localServerProcess.HasExited; }
				catch (Exception) { lsHasExited = true; }
			}
			managedServerCanBeRestarted = localServerProcess != null && !lsHasExited;
		}
		else
		{
			managedServerCanBeRestarted = false;
		}
		if (portIsOccupied && !managedServerCanBeRestarted)
		{
			return new RuntimeActionResult
			{
				IsSuccess = false,
				Status = "Local server readiness blocked",
				Details = $"llama-server is installed, but daemon port {localBackendPort} (private listen port for llama-server, usually Port+1) is already occupied by another listener. Choose a different Port or stop that listener before launching a model."
			};
		}
		int ggufCount = 0;
		try
		{
			ggufCount = Directory.GetFiles(modelDirectory, "*.gguf", SearchOption.AllDirectories).Length;
		}
		catch
		{
		}
		string folderNote = ((ggufCount == 0) ? ("The model folder '" + modelDirectory + "' is reachable but does not yet contain local models in its top level. Copy models there before creating a local profile.") : $"The model folder '{modelDirectory}' currently has {ggufCount} top-level local model(s).");
		return new RuntimeActionResult
		{
			IsSuccess = true,
			Status = "Local server ready to mount a model",
			Details = (managedServerCanBeRestarted ? $"llama-server at '{serverPath}' is working. AI-FluxMux already owns daemon port {localBackendPort} (private listen port for llama-server) behind Port {port} and can replace that llama-server when you launch a Model Profiles entry. {folderNote}" : $"llama-server at '{serverPath}' is working. Port {port} can use daemon port {localBackendPort} (private listen port for llama-server, usually Port+1). This check does not start llama-server or load a model. {folderNote}")
		};
	}

	/// <summary>
	/// Checks that Basalt is installed (executable exists), the model folder exists, and the
	/// ports from Endpoint settings are free. Does not start Basalt or load a model. Mirrors
	/// <see cref="TestLocalServerReadinessAsync"/> but for the Basalt engine.
	/// </summary>
	public async Task<RuntimeActionResult> TestBasaltReadinessAsync(string modelDirectory, string basaltExecutablePath, int port, CancellationToken cancellationToken = default(CancellationToken))
	{
		if (string.IsNullOrWhiteSpace(basaltExecutablePath) || !File.Exists(basaltExecutablePath))
		{
			return new RuntimeActionResult
			{
				IsSuccess = false,
				Status = "Basalt readiness failed",
				Details = "Basalt executable not found at the configured path: " + (string.IsNullOrWhiteSpace(basaltExecutablePath) ? "(not set)" : basaltExecutablePath) + ". Set the Basalt installation path on the Servers tab, or install Basalt from the Environment tab."
			};
		}
		if (string.IsNullOrWhiteSpace(modelDirectory) || !Directory.Exists(modelDirectory))
		{
			return new RuntimeActionResult
			{
				IsSuccess = false,
				Status = "Basalt readiness failed",
				Details = "Local model directory is missing or not accessible. Select a valid folder; local models can be added later."
			};
		}
		if (port < 1 || port > 65535)
		{
			return new RuntimeActionResult
			{
				IsSuccess = false,
				Status = "Basalt readiness failed",
				Details = $"Invalid Port: {port}."
			};
		}
		int localBackendPort = port + 1;
		if (localBackendPort > 65535)
		{
			return new RuntimeActionResult
			{
				IsSuccess = false,
				Status = "Basalt readiness failed",
				Details = $"Port {port} cannot reserve its daemon port (private listen port for Basalt, usually Port+1)."
			};
		}
		bool portIsOccupied = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any((IPEndPoint endpoint) => endpoint.Port == localBackendPort);
		bool managedServerCanBeRestarted;
		if (_managedLocalPort == localBackendPort)
		{
			Process localServerProcess = _localServerProcess;
			// HasExited can throw Win32Exception on a stale handle.
			bool bsHasExited = true;
			if (localServerProcess != null)
			{
				try { bsHasExited = localServerProcess.HasExited; }
				catch (Exception) { bsHasExited = true; }
			}
			managedServerCanBeRestarted = localServerProcess != null && !bsHasExited;
		}
		else
		{
			managedServerCanBeRestarted = false;
		}
		if (portIsOccupied && !managedServerCanBeRestarted)
		{
			return new RuntimeActionResult
			{
				IsSuccess = false,
				Status = "Basalt readiness blocked",
				Details = $"Basalt is installed, but daemon port {localBackendPort} (private listen port for Basalt, usually Port+1) is already occupied by another listener. Choose a different Port or stop that listener before launching a model."
			};
		}
		int basaltCount = 0;
		try
		{
			basaltCount = Directory.GetFiles(modelDirectory, "*.basalt", SearchOption.AllDirectories).Length;
		}
		catch
		{
		}
		string folderNote = ((basaltCount == 0) ? ("The model folder '" + modelDirectory + "' is reachable but does not yet contain local models in its top level. Copy models there before creating a local profile.") : $"The model folder '{modelDirectory}' currently has {basaltCount} top-level local model(s).");
		return new RuntimeActionResult
		{
			IsSuccess = true,
			Status = "Basalt ready to mount a model",
			Details = (managedServerCanBeRestarted ? $"Basalt at '{basaltExecutablePath}' is installed. AI-FluxMux already owns daemon port {localBackendPort} (private listen port for Basalt) behind Port {port} and can replace that Basalt when you launch a Model Profiles entry. {folderNote}" : $"Basalt at '{basaltExecutablePath}' is installed. Port {port} can use daemon port {localBackendPort} (private listen port for Basalt, usually Port+1). This check does not start Basalt or load a model. {folderNote}")
		};
	}

	private bool IsOpenAiStyleProvider(string provider)
	{
		JsonObject root = LoadJsonCached(_configPath);
		return string.Equals(provider, "OpenAI", StringComparison.OrdinalIgnoreCase)
			|| string.Equals(provider, "Copilot GitHub", StringComparison.OrdinalIgnoreCase)
			|| string.Equals(provider, "Gemini", StringComparison.OrdinalIgnoreCase)
			|| CustomCloudProviderRegistry.IsCustomCompat(provider, root);
	}

	private async Task<(bool IsSuccess, string StatusDetail, RuntimeActionResult? Failure)> ProbeOpenAiStyleModelAsync(string provider, string endpoint, string key, string model, CancellationToken cancellationToken)
	{
		string baseUri = endpoint.TrimEnd('/');
		string uri = (baseUri.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase) ? baseUri : (baseUri + "/chat/completions"));
		JsonObject payload = CloudEndpointValidationProbe.CreatePayload(model);
		using HttpRequestMessage req = new HttpRequestMessage(HttpMethod.Post, uri)
		{
			Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
		};
		if (!string.IsNullOrWhiteSpace(key))
		{
			req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + key);
		}
		try
		{
			using HttpResponseMessage response = await ProbeHttpClient.SendAsync(req, cancellationToken);
			string body = await response.Content.ReadAsStringAsync(cancellationToken);
			if (response.IsSuccessStatusCode)
			{
				return (IsSuccess: true, StatusDetail: $"{(int)response.StatusCode} {response.ReasonPhrase}", Failure: null);
			}
			string detail = HttpErrorResponseFormatter.FormatHttpErrorDetail((int)response.StatusCode, response.ReasonPhrase, body, 500);
			if ((response.StatusCode == HttpStatusCode.BadRequest || response.StatusCode == HttpStatusCode.NotFound) && (detail.Contains("model_not_supported", StringComparison.OrdinalIgnoreCase) || detail.Contains("requested model is not supported", StringComparison.OrdinalIgnoreCase) || detail.Contains("is not found", StringComparison.OrdinalIgnoreCase) || detail.Contains("not supported for generateContent", StringComparison.OrdinalIgnoreCase) || detail.Contains("does not currently expose", StringComparison.OrdinalIgnoreCase)))
			{
				return (IsSuccess: false, StatusDetail: string.Empty, Failure: new RuntimeActionResult
				{
					IsSuccess = false,
					Status = "Cloud validation failed",
					Details = provider + " did not accept '" + model + "' on the chat route AI-FluxMux uses. Refresh Models can list ids before chat/completions accepts them — try another id (for Copilot GitHub, gpt-4.1 and claude-sonnet variants often validate first), then run Validate to endpoint again."
				});
			}
			if (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden)
			{
				return (IsSuccess: false, StatusDetail: string.Empty, Failure: new RuntimeActionResult
				{
					IsSuccess = false,
					Status = "Cloud validation failed",
					Details = $"{provider} rejected the API key for model validation ({(int)response.StatusCode}). Check key scope/entitlements for this endpoint."
				});
			}
			return (IsSuccess: false, StatusDetail: string.Empty, Failure: new RuntimeActionResult
			{
				IsSuccess = false,
				Status = "Cloud validation failed",
				Details = $"{provider} model probe failed with HTTP {(int)response.StatusCode} {response.ReasonPhrase}. {detail}"
			});
		}
		catch (Exception ex)
		{
			return (IsSuccess: false, StatusDetail: string.Empty, Failure: new RuntimeActionResult
			{
				IsSuccess = false,
				Status = "Cloud validation failed",
				Details = provider + " model probe failed: " + ex.Message
			});
		}
	}

	public async Task<RuntimeActionResult> LaunchCloudAsync(string provider, string model, CancellationToken cancellationToken = default(CancellationToken), Action<string>? progressReporter = null)
	{
		CloudCircuitBreaker.Clear(_proxyCloudBreakerPath, provider, model);
		progressReporter?.Invoke("AI-FluxMux is checking the cloud model");
		RuntimeActionResult validate = await ValidateCloudAsync(provider, model, cancellationToken);
		if (!validate.IsSuccess)
		{
			return BuildCloudFailureResult("Cloud launch failed", provider, model, validate.Details);
		}
		_activeCloudProvider = provider;
		_activeCloudModel = model;
		_lastSuccessfulCloudProvider = provider;
		_lastSuccessfulCloudModel = model;
		_activeCloudSinceUtc = DateTime.UtcNow;
		JsonObject root = LoadJsonCached(_configPath);
		JsonObject secrets = LoadJsonCached(_secretsPath);
		int proxyPort = ResolveOrchestratorPort(root);
		progressReporter?.Invoke("AI-FluxMux is preparing the public endpoint");
		RuntimeActionResult gateway = await EnsureGatewayRunningAsync(proxyPort, cancellationToken);
		if (!gateway.IsSuccess)
		{
			WriteProxyRuntimeStateForCloud(root, secrets, provider, model, proxyPort, "failed", gateway.Details, 0);
			return BuildCloudFailureResult("Cloud launch failed", provider, model, gateway.Details);
		}
		int bridgePid = GetGatewayPid();
		progressReporter?.Invoke(
			IsDualHotRouting() && IsManagedLocalAlive()
				? "AI-FluxMux is adding the cloud model beside the loaded local"
				: "AI-FluxMux is switching the cloud model");
		WriteProxyRuntimeStateForCloud(root, secrets, provider, model, proxyPort, "transitioning", validate.Details, bridgePid);
		AppendCloudHandshakeLog($"Switching cloud route provider={provider} model={model} port={proxyPort}.");
		WriteProxyRuntimeStateForCloud(root, secrets, provider, model, proxyPort, "ready", validate.Details, bridgePid);
		progressReporter?.Invoke("AI-FluxMux cloud route is ready");
		var dualHot = IsDualHotRouting() && IsManagedLocalAlive();
		return new RuntimeActionResult
		{
			IsSuccess = true,
			Status = "Cloud route ready",
			Details = dualHot
				? $"Persistent AI-FluxMux gateway on http://127.0.0.1:{proxyPort} keeps local first; {provider} / {model} is ready for hot routing when Cloud Usage Mode allows."
				: $"Persistent AI-FluxMux gateway on http://127.0.0.1:{proxyPort} is routing to {provider} / {model}."
		};
	}

	private async Task<RuntimeActionResult> EnsureGatewayRunningAsync(int proxyPort, CancellationToken cancellationToken)
	{
		if (_gatewayHost is { IsListening: true } && _managedProxyPort == proxyPort && await IsCloudBridgeReadyAsync(proxyPort, cancellationToken))
		{
			return new RuntimeActionResult
			{
				IsSuccess = true,
				Status = "Gateway ready",
				Details = "Reused the active AI-FluxMux gateway."
			};
		}

		if (IsTcpPortOpen("127.0.0.1", proxyPort) && !(_gatewayHost is { IsListening: true } && _gatewayHost.Port == proxyPort))
		{
			StopStaleManagedProxyFromRuntimeState(clearStateIfStopped: false);
			await WaitForPortToCloseAsync(proxyPort, cancellationToken);
			if (IsTcpPortOpen("127.0.0.1", proxyPort) && !(_gatewayHost is { IsListening: true } && _gatewayHost.Port == proxyPort))
			{
				return new RuntimeActionResult
				{
					IsSuccess = false,
					Status = "Gateway launch blocked",
					Details = $"Port {proxyPort} is occupied by a service that is not an AI-FluxMux gateway."
				};
			}
		}

		try
		{
			_gatewayHost ??= CreateGatewayHost();
			_gatewayHost.GenerationSpeed = _generationSpeedTracker;
			await _gatewayHost.StartAsync(proxyPort, cancellationToken);
			_managedProxyPort = proxyPort;
		}
		catch (Exception ex)
		{
			return new RuntimeActionResult
			{
				IsSuccess = false,
				Status = "Gateway launch failed",
				Details = "Could not start the AI-FluxMux gateway: " + ex.Message
			};
		}

		DateTime deadline = DateTime.UtcNow.AddSeconds(12.0);
		while (DateTime.UtcNow < deadline)
		{
			cancellationToken.ThrowIfCancellationRequested();
			if (await IsCloudBridgeReadyAsync(proxyPort, cancellationToken))
			{
				return new RuntimeActionResult
				{
					IsSuccess = true,
					Status = "Gateway ready",
					Details = $"AI-FluxMux gateway is listening on port {proxyPort}."
				};
			}
			await Task.Delay(250, cancellationToken);
		}

		return new RuntimeActionResult
		{
			IsSuccess = false,
			Status = "Gateway launch timeout",
			Details = $"Timed out waiting for the AI-FluxMux gateway on port {proxyPort}."
		};
	}

	public async Task<RuntimeActionResult> CheckCloudHealthAsync(string provider, string model, CancellationToken cancellationToken = default(CancellationToken))
	{
		RuntimeActionResult validate = await ValidateCloudAsync(provider, model, cancellationToken);
		if (!validate.IsSuccess)
		{
			return BuildCloudFailureResult("Cloud health check failed", provider, model, validate.Details);
		}
		bool isActive = string.Equals(_activeCloudProvider, provider, StringComparison.OrdinalIgnoreCase) && string.Equals(_activeCloudModel, model, StringComparison.OrdinalIgnoreCase) && _activeCloudSinceUtc > DateTime.MinValue;
		JsonObject root = LoadJsonCached(_configPath);
		int proxyPort = ResolveOrchestratorPort(root);
		bool proxyReady = await IsCloudBridgeReadyAsync(proxyPort, cancellationToken);
		bool proxyAlive = _gatewayHost is { IsListening: true };
		string routeState = (isActive ? $"Active route since {_activeCloudSinceUtc:u}." : "Route validated but not marked active in this session.");
		if (!isActive && !proxyReady && !proxyAlive)
		{
			return new RuntimeActionResult
			{
				IsSuccess = false,
				Status = "Cloud route not started",
				Details = validate.Details + $" No cloud route appears to be launched yet in this session. Start Launch Cloud to bring up the bridge endpoint on 127.0.0.1:{proxyPort}."
			};
		}
		routeState += (proxyReady ? $" Bridge endpoint healthy on 127.0.0.1:{proxyPort}." : $" Bridge endpoint not healthy on 127.0.0.1:{proxyPort}.");
		if (proxyAlive)
		{
			routeState += " In-process AI-FluxMux gateway is listening.";
		}
		if (File.Exists(_proxyRuntimeStatePath))
		{
			routeState += " Runtime state file present.";
		}
		string recentUpstreamError = GetRecentUpstreamProxyError(provider, model, TimeSpan.FromMinutes(30L));
		if (!string.IsNullOrWhiteSpace(recentUpstreamError))
		{
			routeState = routeState + " Recent upstream error: " + recentUpstreamError;
		}
		if (!proxyReady)
		{
			string tail = BuildProxyTailSummary();
			if (!string.IsNullOrWhiteSpace(tail))
			{
				routeState = routeState + " Latest proxy detail: " + tail;
			}
		}
		if (proxyReady)
		{
			return new RuntimeActionResult
			{
				IsSuccess = true,
				Status = "Cloud health check passed",
				Details = validate.Details + " " + routeState
			};
		}
		return BuildCloudFailureResult("Cloud health check failed", provider, model, validate.Details + " " + routeState);
	}

	public async Task<RuntimeActionResult> ValidateCloudEndpointAsync(string provider, string model, CancellationToken cancellationToken = default(CancellationToken))
	{
		RuntimeActionResult health = await CheckCloudHealthAsync(provider, model, cancellationToken);
		if (!health.IsSuccess)
		{
			return health;
		}
		int proxyPort = ResolveOrchestratorPort(LoadJsonCached(_configPath));
		ChatProbeResult probe = await SendEndpointValidationProbeAsync(proxyPort, model, cancellationToken);
		if (!probe.IsSuccess)
		{
			string failureDetail = string.IsNullOrWhiteSpace(probe.Details)
				? "The AI-FluxMux bridge is healthy, but its upstream chat request failed."
				: (probe.Details.StartsWith("HTTP ", StringComparison.OrdinalIgnoreCase)
					? probe.Details
					: "The AI-FluxMux bridge is healthy, but its upstream chat request failed. " + probe.Details);
			return BuildCloudFailureResult("Cloud endpoint validation failed", provider, model, failureDetail);
		}
		return new RuntimeActionResult
		{
			IsSuccess = true,
			Status = "Cloud endpoint validation passed",
			Details = $"AI-FluxMux reached {provider} / {model} through the live bridge endpoint in {probe.LatencyMs} ms."
		};
	}

	public async Task<RuntimeActionResult> CheckCloudEndpointLivenessAsync(string provider, string model, CancellationToken cancellationToken = default(CancellationToken))
	{
		bool isActive = string.Equals(_activeCloudProvider, provider, StringComparison.OrdinalIgnoreCase) && string.Equals(_activeCloudModel, model, StringComparison.OrdinalIgnoreCase) && _activeCloudSinceUtc > DateTime.MinValue;
		int proxyPort = ResolveOrchestratorPort(LoadJsonCached(_configPath));
		bool proxyReady = await IsCloudBridgeReadyAsync(proxyPort, cancellationToken);
		bool proxyAlive = _gatewayHost is { IsListening: true };
		bool isSuccess = isActive & proxyReady & proxyAlive & await IsCloudUpstreamReachableAsync(provider, cancellationToken);
		return new RuntimeActionResult
		{
			IsSuccess = isSuccess,
			Status = (isSuccess ? "Cloud endpoint connected" : "Cloud endpoint disconnected"),
			Details = (isSuccess ? $"Managed bridge endpoint is alive on 127.0.0.1:{proxyPort}, and the {provider} upstream is reachable." : $"The active {provider} / {model} bridge or upstream endpoint is no longer reachable.")
		};
	}

	private async Task<bool> IsCloudUpstreamReachableAsync(string provider, CancellationToken cancellationToken)
	{
		JsonObject root = LoadJsonCached(_configPath);
		string endpoint = provider switch
		{
			"Gemini" => "https://generativelanguage.googleapis.com/v1beta/openai", 
			"Anthropic" => "https://api.anthropic.com/v1/messages", 
			"OpenAI" => FirstNonEmpty(GetString(root, "OpenAiEndpoint"), "https://api.openai.com/v1"), 
			"Copilot GitHub" => FirstNonEmpty(GetString(root, "GitHubCopilotEndpoint"), "https://api.githubcopilot.com"), 
			_ => CustomCloudProviderRegistry.IsCustomCompat(provider, root)
				? CustomCloudProviderRegistry.GetEndpoint(root, provider)
				: string.Empty, 
		};
		if (!Uri.TryCreate(endpoint, UriKind.Absolute, out Uri uri))
		{
			return false;
		}
		try
		{
			using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Head, uri);
			using (await HttpClient.SendAsync(request, cancellationToken))
			{
				return true;
			}
		}
		catch
		{
			return false;
		}
	}

	public Task<RuntimeActionResult> StopCloudAsync()
	{
		if (string.IsNullOrWhiteSpace(_activeCloudProvider) && string.IsNullOrWhiteSpace(_activeCloudModel))
		{
			return Task.FromResult(new RuntimeActionResult
			{
				IsSuccess = false,
				Status = "No active cloud route",
				Details = "No cloud route is currently active in this session."
			});
		}
		JsonObject root = LoadJsonCached(_configPath);
		int value = ResolveOrchestratorPort(root);
		string activeCloudProvider = _activeCloudProvider;
		string activeCloudModel = _activeCloudModel;
		_activeCloudProvider = string.Empty;
		_activeCloudModel = string.Empty;
		_activeCloudSinceUtc = DateTime.MinValue;
		if (IsDualHotRouting() && IsManagedLocalAlive())
		{
			DemoteCloudFromProxyState("cloud-stop");
		}
		else
		{
			ClearProxyRuntimeState("cloud-stop");
		}
		AppendCloudHandshakeLog($"Stopped cloud route provider={activeCloudProvider} model={activeCloudModel} at {DateTime.UtcNow:u}");
		return Task.FromResult(new RuntimeActionResult
		{
			IsSuccess = true,
			Status = "Cloud route stopped",
			Details = $"Cleared active cloud route state for {activeCloudProvider} / {activeCloudModel}; the persistent gateway remains available on port {value}."
		});
	}

	/// <summary>
	/// Creates a git checkpoint in the workspace (the 📌 Checkpoint button). The checkpoint is a
	/// git commit with a message like "fluxmux-checkpoint: &lt;message&gt;" so it's easy to find
	/// and reset to later. It went through an MCP control plane until 25 Nov; that plane's other
	/// tools could not be reached by any Client app and were removed, so this calls git directly.
	/// </summary>
	public async Task<RuntimeActionResult> RunGitCheckpointAsync(string message, string? workDir = null, CancellationToken cancellationToken = default(CancellationToken))
	{
		try
		{
			// Prefer the explicit override (the folder the user just confirmed in the picker),
			// falling back to the configured/default checkpoint directory.
			var targetDir = string.IsNullOrWhiteSpace(workDir) ? GitCheckpointDirectory : workDir.Trim();

			var (ok, gitMessage) = await Task.Run(
				() => new FluxMux.Avalonia.Services.ContextEngine.GitRunner().CreateCheckpoint(
					targetDir,
					string.IsNullOrWhiteSpace(message) ? "checkpoint" : message),
				cancellationToken).ConfigureAwait(false);
			var error = ok ? string.Empty : gitMessage;

			return new RuntimeActionResult
			{
				IsSuccess = ok,
				Status = ok ? "Checkpoint created" : "Checkpoint failed",
				Details = ok ? gitMessage : error
			};
		}
		catch (Exception ex)
		{
			return new RuntimeActionResult
			{
				IsSuccess = false,
				Status = "Checkpoint failed",
				Details = ex.Message
			};
		}
	}

	/// <summary>
	/// Lists recent fluxmux-checkpoint commits in the given work directory, filtered to
	/// the current project (folder name). Returns a list of (hash, message, date) tuples.
	/// </summary>
	public List<(string Hash, string Message, string Date)> ListGitCheckpoints(string workDir)
	{
		var results = new List<(string Hash, string Message, string Date)>();
		try
		{
			// If the user selected the .git folder, go up one level to the actual project folder.
			workDir = NormalizeGitWorkDir(workDir);

			// Filter by the folder name so we only get checkpoints for this project,
			// not other projects that share the same git repo. CreateCheckpoint writes
			// "fluxmux-checkpoint [FolderName]: ...", so grep for that exact prefix.
			// --fixed-strings is required: the square brackets would otherwise be read as a
			// regex character class and the match would fail.
			var folderName = System.IO.Path.GetFileName(workDir.TrimEnd(System.IO.Path.DirectorySeparatorChar));
			var grepPattern = $"fluxmux-checkpoint [{folderName}]";

			var psi = new System.Diagnostics.ProcessStartInfo
			{
				FileName = "git",
				WorkingDirectory = workDir,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				UseShellExecute = false,
				CreateNoWindow = true,
			};
			psi.ArgumentList.Add("log");
			psi.ArgumentList.Add("--fixed-strings");
			psi.ArgumentList.Add("--grep");
			psi.ArgumentList.Add(grepPattern);
			psi.ArgumentList.Add("--format=%h|%s|%ad");
			psi.ArgumentList.Add("--date=iso");
			psi.ArgumentList.Add("-20");

			var process = System.Diagnostics.Process.Start(psi);
			if (process is null)
			{
				return results;
			}
			process.WaitForExit();
			var output = process.StandardOutput.ReadToEnd();
			var errOutput = process.StandardError.ReadToEnd();

			// If there's an error, log it to the results list as a special entry.
			if (process.ExitCode != 0 && !string.IsNullOrWhiteSpace(errOutput))
			{
				results.Add(("ERROR", errOutput.Trim(), ""));
				return results;
			}

			foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
			{
				var parts = line.Trim().Split('|', 3);
				if (parts.Length >= 2)
				{
					results.Add((parts[0], parts[1], parts.Length > 2 ? parts[2] : string.Empty));
				}
			}
		}
		catch
		{
			// Return empty list on error
		}
		return results;
	}

	/// <summary>
	/// Restores the workspace to the specified git commit hash.
	/// </summary>
	public RuntimeActionResult RestoreGitCheckpoint(string commitHash, string workDir)
	{
		try
		{
			// If the user selected the .git folder, go up one level to the actual project folder.
			workDir = NormalizeGitWorkDir(workDir);

			var psi = new System.Diagnostics.ProcessStartInfo
			{
				FileName = "git",
				WorkingDirectory = workDir,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				UseShellExecute = false,
				CreateNoWindow = true,
			};
			psi.ArgumentList.Add("checkout");
			psi.ArgumentList.Add(commitHash);

			var process = System.Diagnostics.Process.Start(psi);
			process?.WaitForExit();

			var exit = process?.ExitCode ?? -1;
			var err = process?.StandardError.ReadToEnd() ?? string.Empty;
			var outStr = process?.StandardOutput.ReadToEnd() ?? string.Empty;

			return exit == 0
				? new RuntimeActionResult { IsSuccess = true, Status = "Restored", Details = $"Restored to {commitHash} in {workDir}" }
				: new RuntimeActionResult { IsSuccess = false, Status = "Restore failed", Details = string.IsNullOrWhiteSpace(err) ? outStr.Trim() : err.Trim() };
		}
		catch (Exception ex)
		{
			return new RuntimeActionResult { IsSuccess = false, Status = "Restore failed", Details = ex.Message };
		}
	}

	/// <summary>
	/// If the given path is a .git folder, returns its parent directory.
	/// Otherwise returns the path unchanged. This handles the case where the user
	/// accidentally selects the .git folder instead of the project folder.
	/// </summary>
	private static string NormalizeGitWorkDir(string workDir)
	{
		if (string.IsNullOrWhiteSpace(workDir)) return workDir;
		var trimmed = workDir.TrimEnd(System.IO.Path.DirectorySeparatorChar);
		var folderName = System.IO.Path.GetFileName(trimmed);
		if (string.Equals(folderName, ".git", System.StringComparison.OrdinalIgnoreCase))
		{
			var parent = System.IO.Path.GetDirectoryName(trimmed);
			if (!string.IsNullOrWhiteSpace(parent))
			{
				return parent;
			}
		}
		return workDir;
	}

	public async Task<RuntimeActionResult> RestartCloudAsync(string provider, string model, CancellationToken cancellationToken = default(CancellationToken))
	{
		await StopCloudAsync();
		RuntimeActionResult launch = await LaunchCloudAsync(provider, model, cancellationToken);
		if (!launch.IsSuccess)
		{
			return launch;
		}
		return new RuntimeActionResult
		{
			IsSuccess = true,
			Status = "Cloud route restarted",
			Details = launch.Details
		};
	}

	public async Task<RuntimeActionResult> CheckLocalHealthAsync(int port, CancellationToken cancellationToken = default(CancellationToken))
	{
		Process localServerProcess = _localServerProcess;
		// HasExited can throw Win32Exception on a stale handle.
		bool managedAlive = false;
		if (localServerProcess != null)
		{
			try { managedAlive = !localServerProcess.HasExited; }
			catch (Exception) { managedAlive = false; }
		}
		int probePort = LocalHealthGuidance.ResolveLlamaHealthProbePort(managedAlive, _managedLocalPort, port);
		bool ready = await IsLlamaEndpointReadyAsync(probePort, cancellationToken);
		// While the Client app is generating, /health can time out even though llama-server is fine.
		if (!ready && managedAlive && probePort > 0 && IsTcpPortOpen("127.0.0.1", probePort))
		{
			ready = true;
		}
		string recentContextOverflow = GetRecentLocalContextOverflow(TimeSpan.FromMinutes(5L), _managedLocalContext);
		if (managedAlive)
		{
			_hasUnmanagedLocalEndpoint = false;
			_unmanagedLocalEndpointPort = -1;
		}
		else if (ready)
		{
			_hasUnmanagedLocalEndpoint = false;
			_unmanagedLocalEndpointPort = -1;
		}
		if (!ready && !managedAlive && _managedLocalPort < 1 && !_hasUnmanagedLocalEndpoint)
		{
			return new RuntimeActionResult
			{
				IsSuccess = false,
				Status = "Local route not started",
				Details = "No local model is launched yet in this session. Launch a local model profile from Quick Select, or Validate to endpoint on Model Profiles, so llama-server starts and AI-FluxMux can serve http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "."
			};
		}

		bool portOpen = probePort > 0 && IsTcpPortOpen("127.0.0.1", probePort);
		int? managedPid = null;
		try
		{
			if (managedAlive)
			{
				managedPid = localServerProcess.Id;
			}
		}
		catch
		{
		}

		string detail = LocalHealthGuidance.Build(
			ready,
			managedAlive,
			portOpen,
			probePort,
			port,
			managedPid,
			recentContextOverflow,
			ready ? null : _lastLocalStderrTail,
			_managedLocalModel,
			GetLocalServerType(localServerProcess));
		if (ready && !managedAlive)
		{
			detail += " This llama-server is running outside this AI-FluxMux session, so "
				+ ControlLabelMarkup.Mark("Stop")
				+ " cannot control it. "
				+ ControlLabelMarkup.Mark("Launch")
				+ " from Quick Select if you want AI-FluxMux to own llama-server.";
		}
		else if (!ready && !managedAlive && _managedLocalPort == port)
		{
			detail += " llama-server has exited. Launch the local model profile again.";
		}

		bool hasRecentOverflow = !string.IsNullOrWhiteSpace(recentContextOverflow);
		bool isSuccess = ready && !hasRecentOverflow;
		string status = ((!ready) ? "Local health check failed" : (hasRecentOverflow ? "Local health check needs attention" : "Local health check passed"));
		return new RuntimeActionResult
		{
			IsSuccess = isSuccess,
			Status = status,
			Details = detail
		};
	}

	public async Task<LocalGenerationTimingResult> TimeShortLocalReplyAsync(int publicGatewayPort, string model, CancellationToken cancellationToken = default(CancellationToken))
	{
		Process localServerProcess = _localServerProcess;
		// HasExited can throw Win32Exception on a stale handle.
		bool lsAlive = false;
		if (localServerProcess != null)
		{
			try { lsAlive = !localServerProcess.HasExited; }
			catch (Exception) { lsAlive = false; }
		}
		int probePort = ((lsAlive && _managedLocalPort > 0) ? _managedLocalPort : (publicGatewayPort + 1));
		return await TimeShortReadyReplyAsync(probePort, model, "Short reply completed", "The short reply test did not complete.", cancellationToken, 90000);
	}

	/// <summary>
	/// Measures generation speed (tokens per second) on the running llama-server, for AutoTune.
	/// The "ready" probe (16 tokens) is dominated by prompt start-up, so it cannot see what
	/// speculative decoding or batch size change: MTP roughly doubled generation speed on this
	/// PC (71 → 135-152 tok/s) yet barely moves a 16-token reply. This asks for a fixed ~256-token
	/// coding answer and reports llama-server's own predicted_per_second from the reply's
	/// "timings"; if that block is missing it falls back to completion tokens ÷ wall time.
	/// </summary>
	public async Task<LocalGenerationTimingResult> TimeLocalGenerationSpeedAsync(int publicGatewayPort, string model, CancellationToken cancellationToken = default(CancellationToken))
	{
		Process localServerProcess = _localServerProcess;
		// HasExited can throw Win32Exception on a stale handle.
		bool genAlive = false;
		if (localServerProcess != null)
		{
			try { genAlive = !localServerProcess.HasExited; }
			catch (Exception) { genAlive = false; }
		}
		int probePort = ((genAlive && _managedLocalPort > 0) ? _managedLocalPort : (publicGatewayPort + 1));
		JsonArray messages = new JsonArray
		{
			new JsonObject
			{
				["role"] = "user",
				["content"] = "Write a Python function that parses an ISO 8601 date string without using datetime, with a docstring and three unit tests."
			}
		};
		ChatProbeResult probe = await SendChatProbeAsync(probePort, model, messages, 180000, cancellationToken, GenerationSpeedProbeTokens);
		double? tokensPerSecond = probe.PredictedPerSecond;
		if ((tokensPerSecond is null || tokensPerSecond <= 0) && probe.IsSuccess && probe.CompletionTokens is int n && n > 0 && probe.LatencyMs > 0)
		{
			tokensPerSecond = n * 1000.0 / probe.LatencyMs;
		}
		return new LocalGenerationTimingResult
		{
			IsSuccess = probe.IsSuccess && tokensPerSecond > 0,
			LatencyMs = probe.LatencyMs,
			TokensPerSecond = tokensPerSecond,
			CompletionTokens = probe.CompletionTokens,
			Details = (probe.IsSuccess
				? (tokensPerSecond > 0
					? $"Generated {probe.CompletionTokens?.ToString() ?? "?"} tokens at {tokensPerSecond:0.#} tokens/s."
					: "The reply completed but its generation speed could not be read.")
				: FirstNonEmpty(probe.Details, "The generation speed test did not complete."))
		};
	}

	/// <summary>Reply length for <see cref="TimeLocalGenerationSpeedAsync"/>: long enough that generation, not start-up, dominates.</summary>
	internal const int GenerationSpeedProbeTokens = 256;

	/// <summary>
	/// Measures prompt-reading (prefill) speed on the running llama-server, for AutoTune. This is
	/// the stage Micro-batch / Batch size change (measured on one 32 GB card: ub256 3,937 tok/s
	/// vs ub1024 5,577), and the one a long Client-app turn waits on before the first word. Sends
	/// a fixed ~6K-token prompt with <c>cache_prompt: false</c> (so a cached prefix cannot
	/// flatter a repeat run) and max_tokens 1, and reports llama-server's
	/// <c>timings.prompt_per_second</c>.
	/// </summary>
	public async Task<LocalGenerationTimingResult> TimeLocalPromptReadingAsync(int publicGatewayPort, string model, CancellationToken cancellationToken = default(CancellationToken))
	{
		Process localServerProcess = _localServerProcess;
		// HasExited can throw Win32Exception on a stale handle.
		bool prAlive = false;
		if (localServerProcess != null)
		{
			try { prAlive = !localServerProcess.HasExited; }
			catch (Exception) { prAlive = false; }
		}
		int probePort = ((prAlive && _managedLocalPort > 0) ? _managedLocalPort : (publicGatewayPort + 1));
		JsonArray messages = new JsonArray
		{
			new JsonObject
			{
				["role"] = "user",
				["content"] = PromptReadingProbeText + "\n\nReply with the single word done."
			}
		};
		ChatProbeResult probe = await SendChatProbeAsync(probePort, model, messages, 180000, cancellationToken, 1, extraFields: new JsonObject { ["cache_prompt"] = false });
		double? promptPerSecond = probe.PromptPerSecond;
		return new LocalGenerationTimingResult
		{
			IsSuccess = probe.IsSuccess && promptPerSecond > 0,
			LatencyMs = probe.LatencyMs,
			TokensPerSecond = promptPerSecond,
			CompletionTokens = probe.PromptTokens,
			Details = (probe.IsSuccess
				? (promptPerSecond > 0
					? $"Read a {probe.PromptTokens?.ToString() ?? "?"}-token prompt at {promptPerSecond:0} tokens/s."
					: "The prompt was read but its speed could not be read back.")
				: FirstNonEmpty(probe.Details, "The prompt-reading test did not complete."))
		};
	}

	/// <summary>~6K tokens of fixed text: content does not affect prefill speed, only length does.</summary>
	internal static readonly string PromptReadingProbeText = string.Concat(Enumerable.Repeat(
		"The gateway forwards each request to the local model, measures the prompt, and decides whether the "
		+ "conversation still fits in the loaded context window before any token is generated. ", 160));

	public async Task<LocalGenerationTimingResult> TimeShortLocalReplyThroughPublicEndpointAsync(int publicGatewayPort, string model, CancellationToken cancellationToken = default(CancellationToken), int requestTimeoutMs = 60000)
	{
		return await TimeShortReadyReplyAsync(publicGatewayPort, model, "Public endpoint reply completed", "The public endpoint test did not complete.", cancellationToken, requestTimeoutMs, FluxMuxGatewayRouting.Local);
	}

	private async Task<LocalGenerationTimingResult> TimeShortReadyReplyAsync(int port, string model, string successDetailPrefix, string failureFallback, CancellationToken cancellationToken, int requestTimeoutMs = 5000, string? forceRoute = null)
	{
		ChatProbeResult probe = await SendChatProbeAsync(port, model, CreateShortReadyProbeMessages(), Math.Clamp(requestTimeoutMs, 1000, 180000), cancellationToken, 16, forceRoute);
		return new LocalGenerationTimingResult
		{
			IsSuccess = probe.IsSuccess,
			LatencyMs = probe.LatencyMs,
			Details = (probe.IsSuccess ? $"{successDetailPrefix} in {probe.LatencyMs} ms." : FirstNonEmpty(probe.Details, failureFallback))
		};
	}

	private static JsonArray CreateShortReadyProbeMessages()
	{
		return new JsonArray
		{
			new JsonObject
			{
				["role"] = "user",
				["content"] = "Reply with the single word ready."
			}
		};
	}

	private async Task<LocalGenerationTimingResult> ProbePublicEndpointWithShortRetriesAsync(int publicPort, string model, CancellationToken cancellationToken)
	{
		LocalGenerationTimingResult last = null;
		for (int attempt = 1; attempt <= 3; attempt++)
		{
			last = await TimeShortLocalReplyThroughPublicEndpointAsync(publicPort, model, cancellationToken);
			if (last.IsSuccess)
			{
				return last;
			}
		}
		return last ?? new LocalGenerationTimingResult
		{
			IsSuccess = false,
			Details = "The public endpoint test did not complete."
		};
	}

	public async Task<LocalEndpointDiscoveryResult> DiscoverLocalEndpointAsync(int preferredPort, Action<string>? progressReporter = null, CancellationToken cancellationToken = default(CancellationToken))
	{
		int[] candidates = BuildLocalEndpointDiscoveryCandidates(preferredPort).Take(24).ToArray();
		List<LocalEndpointCandidate> compatibleFindings = new List<LocalEndpointCandidate>();
		List<(int Port, string Detail)> incompatibleFindings = new List<(int, string)>();
		DateTime deadlineUtc = DateTime.UtcNow.AddMilliseconds(8000.0);
		DateTime startedUtc = DateTime.UtcNow;
		DateTime lastProgressUtc = DateTime.MinValue;
		int scannedCount = 0;
		IReadOnlyList<(int Pid, string Name)> llamaProcesses = GetRunningLlamaFamilyProcesses();
		IReadOnlyList<InstalledLocalServerCandidate> installedServers = GetInstalledLocalServerCandidates();
		string installedServerPath = ResolveLlamaServerPath();
		string installationSummary = ((installedServers.Count > 0) ? $"Usable local server installation(s): {string.Join("; ", installedServers.Select((InstalledLocalServerCandidate x) => x.Name + ": " + x.ExecutablePath))}. Selected for AI-FluxMux launch: {installedServerPath}." : ("No usable llama-server installation was found. Expected location: " + installedServerPath + "."));
		TryReportProgress(ref lastProgressUtc, progressReporter, $"Scan 0/{candidates.Length}...");
		int[] array = candidates;
		foreach (int port in array)
		{
			if (cancellationToken.IsCancellationRequested || DateTime.UtcNow >= deadlineUtc)
			{
				break;
			}
			scannedCount++;
			TryReportProgress(ref lastProgressUtc, progressReporter, $"Scan {scannedCount}/{candidates.Length}: p{port}");
			if (IsTcpPortOpen("127.0.0.1", port))
			{
				TryReportProgress(ref lastProgressUtc, progressReporter, $"Probe p{port}...");
				(bool Compatible, string Detail) probe = await ProbeLocalEndpointCompatibilityAsync(port, cancellationToken, 1200);
				if (probe.Compatible)
				{
					bool hasOwner = TryGetLocalEndpointOwnerByPort(port, out int ownerPid, out string ownerName);
					compatibleFindings.Add(new LocalEndpointCandidate
					{
						Port = port,
						OwnerName = (hasOwner ? ownerName : "unknown process"),
						OwnerPid = (hasOwner ? ownerPid : 0),
						Detail = probe.Detail
					});
				}
				else
				{
					incompatibleFindings.Add((port, probe.Detail));
				}
			}
		}
		if (compatibleFindings.Count > 0)
		{
			int elapsedMs = Math.Max(1, (int)(DateTime.UtcNow - startedUtc).TotalMilliseconds);
			LocalEndpointCandidate selected = (from x in compatibleFindings
				orderby x.Port == preferredPort descending, x.Port == _managedLocalPort descending, x.Port
				select x).First();
			string listed = string.Join(", ", from x in compatibleFindings.OrderBy((LocalEndpointCandidate x) => x.Port).Take(6)
				select (x.OwnerPid > 0) ? $"localhost:{x.Port} ({x.OwnerName}, PID {x.OwnerPid})" : $"localhost:{x.Port} ({x.OwnerName})");
			string hasMore = ((compatibleFindings.Count > 6) ? $" (+{compatibleFindings.Count - 6} more)" : string.Empty);
			return new LocalEndpointDiscoveryResult
			{
				Found = true,
				Compatible = true,
				Port = selected.Port,
				InstalledServers = installedServers,
				CompatibleServers = compatibleFindings.OrderBy((LocalEndpointCandidate x) => x.Port).ToArray(),
				Status = ((compatibleFindings.Count == 1) ? "Compatible local server discovered" : "Compatible local servers discovered"),
				Details = $"{installationSummary} Already running compatible server(s): {listed}{hasMore}. Found port {selected.Port}. Do not copy this into Port if you want AI-FluxMux to switch or route models; that other program still owns the process. If this is llama-server, built for this GPU, and nothing else will start or stop it again, point AI-FluxMux at that installation below and close the other program first. Scanned {scannedCount} candidate port(s) in {FormatDurationMs(elapsedMs)}. {selected.Detail}"
			};
		}
		if (incompatibleFindings.Count > 0)
		{
			int elapsedMs2 = Math.Max(1, (int)(DateTime.UtcNow - startedUtc).TotalMilliseconds);
			string sample = string.Join(" | ", from x in incompatibleFindings.Take(3)
				select $"{x.Port}: {x.Detail}");
			string processSummary = ((llamaProcesses.Count == 0) ? "No running llama-server or llserver process was detected." : ("Detected llama-family process(es), but none exposed a compatible model-server port: " + string.Join(", ", llamaProcesses.Select<(int, string), string>(((int Pid, string Name) x) => $"{x.Name} (PID {x.Pid})")) + "."));
			return new LocalEndpointDiscoveryResult
			{
				Found = (llamaProcesses.Count > 0),
				Compatible = false,
				Port = 0,
				InstalledServers = installedServers,
				Status = ((llamaProcesses.Count > 0) ? "Llama server detected but not compatible" : (File.Exists(installedServerPath) ? "Local server installation ready" : "No local server installation found")),
				Details = $"{installationSummary} {processSummary} Scanned {scannedCount} candidate port(s) in {FormatDurationMs(elapsedMs2)}. Unrelated open ports were ignored: {sample}"
			};
		}
		int totalElapsedMs = Math.Max(1, (int)(DateTime.UtcNow - startedUtc).TotalMilliseconds);
		return new LocalEndpointDiscoveryResult
		{
			Found = false,
			Compatible = false,
			Port = 0,
			InstalledServers = installedServers,
			Status = ((llamaProcesses.Count > 0) ? "Llama server detected but not listening" : (File.Exists(installedServerPath) ? "Local server installation ready" : "No local server installation found")),
			Details = ((llamaProcesses.Count > 0) ? $"{installationSummary} Detected {string.Join(", ", llamaProcesses.Select<(int, string), string>(((int Pid, string Name) x) => $"{x.Name} (PID {x.Pid})"))}, but no reachable compatible model-server port. Check its host/port arguments. Scanned {scannedCount} candidate port(s) in {FormatDurationMs(totalElapsedMs)}." : $"{installationSummary} No already-running llama-server or llserver process was detected. AI-FluxMux can start the installed server when you use Launch Local. Scanned {scannedCount} candidate port(s) in {FormatDurationMs(totalElapsedMs)}.")
		};
		static bool TryReportProgress(ref DateTime lastReportUtc, Action<string>? reporter, string message)
		{
			if (reporter == null)
			{
				return false;
			}
			DateTime utcNow = DateTime.UtcNow;
			if ((utcNow - lastReportUtc).TotalMilliseconds < 250.0)
			{
				return false;
			}
			lastReportUtc = utcNow;
			reporter(message);
			return true;
		}
	}

	private static IReadOnlyList<(int Pid, string Name)> GetRunningLlamaFamilyProcesses()
	{
		List<(int, string)> list = new List<(int, string)>();
		Process[] processes = Process.GetProcesses();
		foreach (Process process in processes)
		{
			try
			{
				string processName = process.ProcessName;
				if (processName.Contains("llama", StringComparison.OrdinalIgnoreCase) || processName.Contains("llserver", StringComparison.OrdinalIgnoreCase))
				{
					list.Add((process.Id, processName));
				}
			}
			catch
			{
			}
			finally
			{
				process.Dispose();
			}
		}
		return list;
	}

	public async Task<RuntimeActionResult> StopLocalAsync(bool preserveParkedForIdleWake = false)
	{
		await _idleLifecycle.WaitAsync(CancellationToken.None).ConfigureAwait(false);
		try
		{
			return await StopLocalCoreAsync(preserveParkedForIdleWake).ConfigureAwait(false);
		}
		finally
		{
			_idleLifecycle.Release();
		}
	}

	/// <summary>
	/// Force-stops the local model runtime: cancels any in-progress launch and monitors, then
	/// kills the tracked llama-server/basalt process tree directly (rather than relying on a
	/// graceful shutdown that can hang when the server is wedged), sweeps any orphaned basalt /
	/// llama-server processes, clears the managed local state, and waits for the port and VRAM
	/// to settle. This is the escalation path for a "server stuck" failure where the normal
	/// Stop does not work. It is best-effort and never throws.
	/// </summary>
	public async Task<RuntimeActionResult> ForceStopLocalAsync()
	{
		await _idleLifecycle.WaitAsync(CancellationToken.None).ConfigureAwait(false);
		try
		{
			CancelInProgressLocalLaunch();

			Process? tracked = _localServerProcess;
			int stoppedPid = 0;
			bool killedTracked = false;
			if (tracked != null)
			{
				bool hasExited;
				int pid = 0;
				try { hasExited = tracked.HasExited; pid = tracked.Id; }
				catch (Exception) { hasExited = true; }
				if (!hasExited)
				{
					try
					{
						await Task.Run(() => KillProcessTree(tracked)).ConfigureAwait(false);
						killedTracked = true;
						stoppedPid = pid;
					}
					catch
					{
						// Best-effort; fall through to the orphan sweep.
					}
				}
				_localServerProcess = null;
			}

			// Sweep any orphaned basalt / llama-server / basalt-python processes that the
			// tracked handle did not cover (e.g. a process launched by a different code path,
			// or a wedged child the tree walk missed).
			bool sweptOrphans = KillRunningBasaltProcesses();

			int stoppedPort = ((_managedLocalPort > 0) ? _managedLocalPort : ((_unmanagedLocalEndpointPort > 0) ? _unmanagedLocalEndpointPort : 0));
			ClearManagedLocalState("force-stop");
			StopRamWatchdog();

			if (stoppedPort > 0)
			{
				await WaitForPortToCloseAsync(stoppedPort, CancellationToken.None, 5000).ConfigureAwait(false);
			}
			await WaitForVramToFreeAsync().ConfigureAwait(false);

			if (killedTracked || sweptOrphans)
			{
				return new RuntimeActionResult
				{
					IsSuccess = true,
					Status = "Local route force-stopped",
					Details = stoppedPid > 0
						? $"Force-killed the local model process tree (PID {stoppedPid}) and swept orphaned processes."
						: "Swept orphaned local model processes."
				};
			}
			return new RuntimeActionResult
			{
				IsSuccess = true,
				Status = "Local route force-stopped",
				Details = "No running local model process was found to force-stop; managed state was cleared."
			};
		}
		catch (Exception ex)
		{
			return new RuntimeActionResult
			{
				IsSuccess = false,
				Status = "Force stop failed",
				Details = ex.Message
			};
		}
		finally
		{
			_idleLifecycle.Release();
		}
	}

	/// <summary>
	/// Frees the local model's daemon port by finding and killing whatever process is holding
	/// it (when that process is part of the managed local stack), then waits for the port to
	/// close. Use this for a "port already in use" failure where the owner is a wedged or
	/// orphaned local-model process. Returns a result describing what was stopped.
	/// </summary>
	public async Task<RuntimeActionResult> FreeLocalPortAsync()
	{
		await _idleLifecycle.WaitAsync(CancellationToken.None).ConfigureAwait(false);
		try
		{
			int port = ((_managedLocalPort > 0) ? _managedLocalPort : ((_unmanagedLocalEndpointPort > 0) ? _unmanagedLocalEndpointPort : 0));
			if (port <= 0)
			{
				return new RuntimeActionResult
				{
					IsSuccess = false,
					Status = "No local port to free",
					Details = "The managed local daemon port is not known, so there is nothing to free."
				};
			}

			if (TryStopLocalEndpointOwnerByPort(port, out int ownerPid, out string ownerName))
			{
				await WaitForPortToCloseAsync(port, CancellationToken.None, 5000).ConfigureAwait(false);
				ClearManagedLocalState("free-port");
				return new RuntimeActionResult
				{
					IsSuccess = true,
					Status = "Local port freed",
					Details = $"Stopped the process holding port {port} ({ownerName}, PID {ownerPid})."
				};
			}

			return new RuntimeActionResult
			{
				IsSuccess = false,
				Status = "Could not free the local port",
				Details = $"Port {port} is in use, but the owning process is not part of the managed local stack and was not killed. Close the owning program manually, then retry."
			};
		}
		catch (Exception ex)
		{
			return new RuntimeActionResult
			{
				IsSuccess = false,
				Status = "Free port failed",
				Details = ex.Message
			};
		}
		finally
		{
			_idleLifecycle.Release();
		}
	}

	/// <summary>
	/// Deep reset of the local server state for a "server stuck" situation that a force stop
	/// did not resolve: force-stops the runtime, clears the request overlays and any stale
	/// managed local state, and waits for the port and VRAM to settle. This is the last-resort
	/// recovery before the user gives up and restarts the app. Best-effort; never throws.
	/// </summary>
	public async Task<RuntimeActionResult> ResetLocalServerStateAsync()
	{
		var stop = await ForceStopLocalAsync().ConfigureAwait(false);
		try
		{
			ResetLocalRequestOverlays();
			ClearManagedLocalState("reset-server-state");
			StopRamWatchdog();
		}
		catch
		{
			// Best-effort; the force stop already did the heavy lifting.
		}
		return stop;
	}

	/// <summary>
	/// Clears the managed local runtime state (process handle, port, model/variant, overlays)
	/// without killing anything. Used by the recovery paths after the processes have already
	/// been force-killed, so the UI does not keep showing a stale "running" local route.
	/// </summary>
	private void ClearManagedLocalState(string reason)
	{
		_localServerProcess = null;
		_managedLocalPort = -1;
		_managedLocalModel = string.Empty;
		_managedLocalVariant = string.Empty;
		_hasUnmanagedLocalEndpoint = false;
		_unmanagedLocalEndpointPort = -1;
		_localRequestOverlays.Clear();
		ClearLocalRuntimeState(reason);
	}

	/// <summary>
	/// Starts the RAM-overflow watchdog: a background timer that monitors the llama-server
	/// process's working set and auto-kills it if it exceeds 85% of total RAM for 30 seconds.
	/// This is the "belt" in the belt-and-suspenders abort strategy.
	/// </summary>
	private void StartRamWatchdog()
	{
		_supervisor?.StartRamWatchdog();
	}

	/// <summary>Stops the RAM-overflow watchdog.</summary>
	private void StopRamWatchdog()
	{
		_supervisor?.StopRamWatchdog();
	}

	/// <summary>
	/// Watchdog tick: checks the llama-server process's working set. If it exceeds 85% of total
	/// RAM for 30 seconds, kills the process tree to prevent a system-wide RAM/SSD thrash.
	/// </summary>
	private void OnRamWatchdogTick(object? state)
	{
		try
		{
			var process = _localServerProcess;
			// HasExited can throw Win32Exception on a stale handle.
			bool wdHasExited = true;
			if (process != null)
			{
				try { wdHasExited = process.HasExited; }
				catch (Exception) { wdHasExited = true; }
			}
			if (process is null || wdHasExited)
			{
				return;
			}

			double totalRamBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
			if (totalRamBytes <= 0)
			{
				return;
			}

			double processRamBytes = process.WorkingSet64;
			double thresholdBytes = totalRamBytes * RamWatchdogThresholdPercent;

			if (processRamBytes > thresholdBytes)
			{
				var nowUtc = DateTime.UtcNow;
				if (_ramWatchdogExceededUtc == DateTime.MinValue)
				{
					_ramWatchdogExceededUtc = nowUtc;
				}
				else if ((nowUtc - _ramWatchdogExceededUtc).TotalSeconds >= RamWatchdogSustainSeconds)
				{
					// Sustained RAM overflow: kill the process tree to prevent a system-wide thrash.
					_ramWatchdogExceededUtc = DateTime.MinValue;
					StopRamWatchdog();
					try
					{
						KillProcessTree(process);
						_localServerProcess = null;
					}
					catch
					{
						// Best-effort; the hotkey is the fallback.
					}
					IdleTimeoutNotice?.Invoke(
						"RAM overflow watchdog: the local model was using more than 85% of system RAM for 30 seconds. "
						+ "It was killed automatically to prevent a system-wide freeze. The next local chat will reload it.");
				}
			}
			else
			{
				_ramWatchdogExceededUtc = DateTime.MinValue;
			}
		}
		catch
		{
			// Watchdog is best-effort; never let it crash the app.
		}
	}

	private async Task<RuntimeActionResult> StopLocalCoreAsync(bool preserveParkedForIdleWake = false)
	{
		if (!preserveParkedForIdleWake)
		{
			_parkedLocalLaunch = null;
			_localSleepingFromIdle = false;
		}

		ClearLocalReloadRecommend();

		Process localServerProcess = _localServerProcess;
		// HasExited can throw Win32Exception ("No process is associated with this object")
		// when the process handle is stale (e.g. after a failed benchmark left the process
		// in a zombie state). Treat that as "exited" so we fall through to the stale-process
		// cleanup below instead of crashing. (12 Jan: stuck llama-server after failed switch
		// benchmark blocked all subsequent local launches.)
		bool processHasExited = false;
		if (localServerProcess != null)
		{
			try { processHasExited = localServerProcess.HasExited; }
			catch (Exception) { processHasExited = true; }
		}
		if (localServerProcess == null || processHasExited)
		{
			// The basalt process might not be tracked in _localServerProcess if it was launched
			// by a different code path. Try to find and kill any running basalt processes.
			int reclaimed = StopStaleManagedLocalFromRuntimeState(clearStateIfStopped: true);
			if (reclaimed > 0)
			{
				_hasUnmanagedLocalEndpoint = false;
				_unmanagedLocalEndpointPort = -1;
				_managedLocalPort = -1;
				return new RuntimeActionResult
				{
					IsSuccess = true,
					Status = "Local route stopped",
					Details = $"Stopped {reclaimed} stale managed local runtime process(es) from runtime state cache."
				};
			}
			// If no stale processes were found, try to kill any running basalt processes directly.
			if (KillRunningBasaltProcesses())
			{
				_hasUnmanagedLocalEndpoint = false;
				_unmanagedLocalEndpointPort = -1;
				_managedLocalPort = -1;
				ClearLocalRuntimeState("basalt-process-cleanup");
				return new RuntimeActionResult
				{
					IsSuccess = true,
					Status = "Local route stopped",
					Details = "Stopped running Basalt process(es)."
				};
			}
			int probePort = ((_unmanagedLocalEndpointPort > 0) ? _unmanagedLocalEndpointPort : ((_managedLocalPort > 0) ? _managedLocalPort : 0));
			bool portOpen = probePort > 0;
			bool endpointReady = portOpen;
			if (endpointReady)
			{
				endpointReady = await IsLlamaEndpointReadyAsync(probePort, CancellationToken.None);
			}
			if (endpointReady)
			{
				if (TryStopLocalEndpointOwnerByPort(probePort, out int ownerPid, out string ownerName))
				{
					await WaitForPortToCloseAsync(probePort, CancellationToken.None);
					_hasUnmanagedLocalEndpoint = false;
					_unmanagedLocalEndpointPort = -1;
					_managedLocalPort = -1;
					ClearLocalRuntimeState("stale-local-owner-cleanup");
					return new RuntimeActionResult
					{
						IsSuccess = true,
						Status = "Local route stopped",
						Details = $"Stopped stale local endpoint owner process {ownerName} (PID {ownerPid}) on port {probePort}."
					};
				}
				return new RuntimeActionResult
				{
					IsSuccess = false,
					Status = "Local route stop failed",
					Details = "A local endpoint is already responding on http://127.0.0.1:"
						+ probePort.ToString(CultureInfo.InvariantCulture)
						+ ", but this session could not reclaim the owning process. Stop the owning terminal/process first, then use "
						+ ControlLabelMarkup.Mark("Stop")
						+ " again."
				};
			}
			return new RuntimeActionResult
			{
				IsSuccess = false,
				Status = "No managed local process",
				Details = "No active local llama-server process is currently managed by Avalonia runtime service."
			};
		}
		try
		{
			// .Id can throw Win32Exception ("No process is associated with this object")
			// when the process has already exited and the handle is stale. Treat that as
			// "already exited" and skip the kill. (12 Jan: AutoTune click crashed the app.)
			int pid = 0;
			try
			{
				pid = _localServerProcess.Id;
			}
			catch (Exception)
			{
				// Process handle is invalid; treat as already exited.
			}
			var processToStop = _localServerProcess;
			await Task.Run(() =>
			{
				try
				{
					bool hasExited;
					try { hasExited = processToStop.HasExited; }
					catch (Exception) { hasExited = true; }
					if (!hasExited)
					{
						KillProcessTree(processToStop);
					}
				}
				catch (Exception)
				{
					// Best-effort; a failed kill must not break the stop flow.
				}
			}).ConfigureAwait(false);
			await WaitForProcessExitOrKillAsync(processToStop, TimeSpan.FromSeconds(4L));
			int stoppedPort = ((_managedLocalPort > 0) ? _managedLocalPort : 0);
			_localServerProcess = null;
			StopRamWatchdog();
			_managedLocalPort = -1;
			_managedLocalModel = string.Empty;
			_managedLocalVariant = string.Empty;
			_managedLocalReasoning = "Off";
			_managedLocalVisionEnabled = false;
			_managedLocalContext = 0;
			_managedLocalMaxTokens = 0;
			_managedLocalLaunchFingerprint = string.Empty;
			_hasUnmanagedLocalEndpoint = false;
			_unmanagedLocalEndpointPort = -1;
			_localRequestOverlays.Clear();
			ClearLocalRuntimeState("local-stop");
			// Clear the stale context usage gauge so the UI doesn't show the previous
			// model's token count after the switch. The new model starts with zero context.
			try
			{
				if (File.Exists(_localContextUsagePath))
				{
					File.Delete(_localContextUsagePath);
				}
			}
			catch
			{
				// Best-effort: a gauge-clear failure must not break the stop flow.
			}
			// Reset the generation speed tracker so the graph doesn't plot stale data
			// from the previous model (e.g., basalt's tok/s/TTFT values bleeding into
			// the next model's graph).
			try
			{
				_gatewayHost?.ResetGenerationSpeedTracker();
			}
			catch
			{
				// Best-effort: a tracker-reset failure must not break the stop flow.
			}
			if (IsDualHotRouting() && IsCloudRouteActive())
			{
				DemoteLocalFromProxyState("local-stop");
			}
			else
			{
				ClearProxyRuntimeState("local-stop");
			}
			if (stoppedPort > 0)
			{
				await WaitForPortToCloseAsync(stoppedPort, CancellationToken.None, 4000);
			}
			// Wait for VRAM to be freed after the process is killed. Killing a process
			// doesn't immediately release GPU memory — the driver takes a moment. This
			// ensures the next model (Basalt or llama-server) has VRAM available.
			await WaitForVramToFreeAsync();
			return new RuntimeActionResult
			{
				IsSuccess = true,
				Status = "Local route stopped",
				Details = $"Stopped managed local llama-server process PID {pid}."
			};
		}
		catch (Exception ex)
		{
			return new RuntimeActionResult
			{
				IsSuccess = false,
				Status = "Local stop failed",
				Details = "Could not stop managed local process: " + ex.Message
			};
		}
	}

	/// <summary>
	/// Cancels any in-progress local launch immediately and returns a new CTS linked to the
	/// caller's cancellationToken. The new launch's token is used throughout LaunchLocalAsync
	/// so that if a newer launch supersedes this one, this launch aborts at the next
	/// cancellation check. This ensures the user's revised intent (the second launch) wins
	/// instead of both launches running concurrently.
	/// </summary>
	/// <remarks>
	/// Idempotent for the SAME profile: if a launch of the same model+variant is already in
	/// progress, this returns the EXISTING launch CTS without cancelling it or signalling the
	/// gateway. This is what makes "mashing Launch on the same profile while it loads" a no-op
	/// instead of a cancel-and-restart loop. Only a genuine profile CHANGE supersedes.
	/// </remarks>
	private (CancellationTokenSource Cts, bool AttachedToExisting) SupersedeInProgressLocalLaunch(CancellationToken callerToken, string model, string variant, bool forceMmapExperts = false)
	{
		lock (_localLaunchLock)
		{
			// Same profile already loading? Attach to the in-flight launch instead of
			// superseding it. The re-click just re-observes the same load (countdown keeps
			// ticking); we do NOT cancel the launch or the gateway handlers. The caller
			// should NOT start a new launch loop in this case — it should just wait for the
			// in-flight launch to complete.
			// EXCEPTION: if forceMmapExperts is true, this is a mmap-experts re-launch (the
			// engine reported that the model needs mmap-experts). This is a DIFFERENT launch
			// (with different settings), so it should NOT attach to the in-flight launch — it
			// should start a new loop with the mmap-experts settings.
			if (!forceMmapExperts
				&& _inProgressLocalLaunchCts is { } existing
				&& _inProgressLocalLaunchModel.Equals(model ?? string.Empty, StringComparison.OrdinalIgnoreCase)
				&& _inProgressLocalLaunchVariant.Equals(variant ?? string.Empty, StringComparison.OrdinalIgnoreCase))
			{
				LogLaunchMonitor("same-profile re-launch while loading: attaching to in-flight launch (no supersede, no new loop)");
				return (existing, true);
			}

			// Genuine profile change (or first launch): cancel the previous in-progress launch.
			if (_inProgressLocalLaunchCts is { } previous)
			{
				try
				{
					previous.Cancel();
				}
				catch
				{
				}
				// CRITICAL: cancelling the CTS only stops the previous launch's polling loop.
				// The llama-server process it started is STILL RUNNING, still loading the model,
				// and still holding GPU memory. If we don't kill it here, the new launch's
				// llama-server will compete with the old one for GPU VRAM, and BOTH will load
				// slowly (the 169s cold-start we saw on 10/15 13:21 was two launches fighting
				// for the same GPU). Kill the old process so the new launch has the GPU to itself.
				try
				{
					Process? oldProcess = _localServerProcess;
					if (oldProcess != null && !oldProcess.HasExited)
					{
						LogLaunchMonitor($"supersede: killing previous llama-server (PID {oldProcess.Id}) so the new launch has the GPU to itself");
						KillProcessTree(oldProcess);
						_localServerProcess = null;
					}
				}
				catch
				{
				}
			}

			// Signal the gateway that a launch superseded the previous one, so stale handlers
			// parked in the 503-retry loop (talking to the OLD model) stop retrying and return
			// a clean 502. This is generation-based and one-shot: requests that start AFTER this
			// (talking to the new model) are NOT cancelled, so "next message just works".
			try
			{
				_gatewayHost?.CancelInFlightHandlers();
			}
			catch
			{
			}

			// Create a new CTS linked to the caller's token. If the caller cancels OR a
			// newer launch supersedes this one, the launch aborts.
			var newCts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
			_inProgressLocalLaunchCts = newCts;
			_inProgressLocalLaunchModel = model ?? string.Empty;
			_inProgressLocalLaunchVariant = variant ?? string.Empty;
			return (newCts, false);
		}
	}

	/// <summary>
	/// Clears the in-progress launch tracking when a launch completes (success or failure).
	/// Only clears if the CTS still points to the given instance, so a newer launch that
	/// has already superseded this one is not affected.
	/// </summary>
	private void ClearInProgressLocalLaunch(CancellationTokenSource launchCts)
	{
		lock (_localLaunchLock)
		{
			if (ReferenceEquals(_inProgressLocalLaunchCts, launchCts))
			{
				_inProgressLocalLaunchCts = null;
				_inProgressLocalLaunchModel = string.Empty;
				_inProgressLocalLaunchVariant = string.Empty;
			}
		}
	}

	/// <summary>
	/// Cancels any in-progress local launch. This is called by the "Stop model" button so
	/// that a launch that is still in progress (model not yet alive) is aborted. Without
	/// this, the Stop button does nothing when the model is still launching because
	/// IsManagedLocalAlive() returns false and the method returns early.
	/// </summary>
	public void CancelInProgressLocalLaunch()
	{
		lock (_localLaunchLock)
		{
			if (_inProgressLocalLaunchCts is { } cts)
			{
				try
				{
					cts.Cancel();
				}
				catch
				{
				}
				_inProgressLocalLaunchCts = null;
				_inProgressLocalLaunchModel = string.Empty;
				_inProgressLocalLaunchVariant = string.Empty;
			}
		}
	}

	public async Task<RuntimeActionResult> LaunchLocalAsync(string selectedLocalModel, string selectedVariant, string modelDirectory, int port, bool localVisionEnabled, string localVisionProjectorPath, int localVisionMaxImageEdge, CancellationToken cancellationToken = default(CancellationToken), Action<string>? progressReporter = null, bool recordLastLaunched = true, bool interactiveLaunch = false, bool forceMmapExperts = false)
	{
		// Move the entire launch body to a thread pool thread so the UI thread is never
		// blocked by synchronous file I/O, process startup, or argument building. The
		// progressReporter callback is already marshalled to the UI thread by the caller.
		// The health check loop (await Task.Delay) yields control naturally on the pool thread.
		return await Task.Run(() => LaunchLocalAsyncCore(
			selectedLocalModel, selectedVariant, modelDirectory, port,
			localVisionEnabled, localVisionProjectorPath, localVisionMaxImageEdge,
			cancellationToken, progressReporter, recordLastLaunched, interactiveLaunch, forceMmapExperts),
			cancellationToken);
	}

	private async Task<RuntimeActionResult> LaunchLocalAsyncCore(string selectedLocalModel, string selectedVariant, string modelDirectory, int port, bool localVisionEnabled, string localVisionProjectorPath, int localVisionMaxImageEdge, CancellationToken cancellationToken, Action<string>? progressReporter, bool recordLastLaunched, bool interactiveLaunch, bool forceMmapExperts)
	{
		var launchStartUtc = DateTime.UtcNow;
		progressReporter?.Invoke($"[Launch Telemetry] Starting launch at {launchStartUtc:HH:mm:ss.fff}");
		
		JsonObject root = LoadJsonCached(_configPath);
		int localBackendPort = port + 1;
		if (localBackendPort > 65535)
		{
			return new RuntimeActionResult
			{
				IsSuccess = false,
				Status = "Local launch failed",
				Details = $"Port {port} cannot reserve its daemon port (private listen port for llama-server, usually Port+1)."
			};
		}

		// Clear the stale context usage gauge from the previous model before launching.
		// The new model starts with zero context; the gauge should reflect that.
		try
		{
			if (File.Exists(_localContextUsagePath))
			{
				File.Delete(_localContextUsagePath);
			}
		}
		catch
		{
			// Best-effort: a gauge-clear failure must not break the launch.
		}
		// Reset the generation speed tracker so the graph doesn't plot stale data
		// from the previous model. This is a safety net in case the stop path didn't
		// run (e.g., the user launched a new model without stopping the old one first).
		try
		{
			_gatewayHost?.ResetGenerationSpeedTracker();
		}
		catch
		{
			// Best-effort: a tracker-reset failure must not break the launch.
		}

		// Create the llama-server output log file at the start of the launch, so we can capture
		// stderr/stdout even if the launch fails early (e.g., during the launch prep phase).
		// The file is overwritten on each launch (new launch = new diagnosis).
		string llamaOutputLogPath = Path.Combine(_logDirectory, "llama_server_output.log");
		// Learn from the previous launch's output before this launch overwrites it, and keep it as
		// llama_server_output.prev.log: a Retry from the failure dialog otherwise erases the output
		// that said why the launch failed (28 Nov).
		LearnFromLastLlamaServerOutput();
		try
		{
			if (File.Exists(llamaOutputLogPath))
			{
				File.Copy(llamaOutputLogPath, Path.Combine(_logDirectory, "llama_server_output.prev.log"), overwrite: true);
			}
		}
		catch
		{
			// Best-effort; never block the launch on keeping the old log.
		}
		try
		{
			File.WriteAllText(llamaOutputLogPath,
				"=== llama-server launch log ===" + Environment.NewLine +
				"Model: " + selectedLocalModel + Environment.NewLine +
				"Variant: " + selectedVariant + Environment.NewLine +
				"Port: " + localBackendPort + Environment.NewLine +
				"Started: " + DateTime.Now.ToString("o") + Environment.NewLine +
				"================================" + Environment.NewLine);
		}
		catch
		{
			// Best-effort; never block the launch on log setup.
		}

		// Clear the stale local_context from the previous profile before this launch proceeds.
		// Until _managedLocalContext is set (L3378) and WriteProxyRuntimeStateForLocal stamps the
		// new value, the gateway's pre-flight blocking check would use the PREVIOUS profile's
		// context on any turn that arrives during the launch window, firing a false "context
		// overflow" warning. Clearing it here means the gateway sees local_context=0 (no block)
		// until the launch completes and stamps the correct value.
		ClearStaleLocalContextForStartup();

		int launchBudgetMs = GetLocalLaunchWarmupBudgetMs(selectedLocalModel, selectedVariant);
		int estimatedLaunchMs = GetLocalLaunchEstimateMs(selectedLocalModel, selectedVariant);
		string modelPath = ResolveModelPath(selectedLocalModel, modelDirectory);
		// Resolve the engine purely from the model file extension: .basalt → Basalt, anything
		// else (.gguf, .bin, etc.) → llama-server. No user-facing engine override — the server
		// that opens is the one the model file needs.
		bool useBasalt = BasaltEngineService.ResolveEngine(modelPath);
		string engineName = useBasalt ? "Basalt" : "llama-server";
		string serverPath = useBasalt ? BasaltEngineService.ResolveBasaltPath(root, _configPath) : ResolveLlamaServerPath();
		// Diagnostic: log the engine selection so we can verify .basalt files are routed to basalt.exe.
		LogLaunchMonitor($"engine selection: modelPath={modelPath} useBasalt={useBasalt} engineName={engineName} serverPath={serverPath}");
		if (!File.Exists(serverPath))
		{
			return new RuntimeActionResult
			{
				IsSuccess = false,
				Status = "Local launch failed",
				Details = (useBasalt ? "basalt" : "llama-server") + " executable not found at resolved path: " + serverPath
			};
		}
		if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
		{
			return new RuntimeActionResult
			{
				IsSuccess = false,
				Status = "Local launch failed",
				Details = $"Local model not found for selection '{selectedLocalModel}' in '{modelDirectory}'."
			};
		}
		if (LocalHealthGuidance.IsVisionProjectorFile(modelPath))
		{
			return new RuntimeActionResult
			{
				IsSuccess = false,
				Status = "Local launch failed",
				Details = LocalHealthGuidance.FormatVisionProjectorAsModelWarning(modelPath)
			};
		}
		RememberParkedLocalLaunch(selectedLocalModel, selectedVariant, modelDirectory, port, localVisionEnabled, localVisionProjectorPath, localVisionMaxImageEdge);
		// If another local launch is in progress, supersede it so this launch (the user's
		// revised intent) cleanly takes over instead of both running concurrently. EXCEPT when
		// it's the SAME profile already loading — in that case we attach to the in-flight load
		// (no cancel, no gateway signal), so mashing Launch on the same profile is a no-op.
		// The returned token is linked to the caller's cancellationToken, so the launch aborts
		// if either the caller cancels OR a newer launch supersedes this one.
		var (launchCts, attachedToExisting) = SupersedeInProgressLocalLaunch(cancellationToken, selectedLocalModel, selectedVariant, forceMmapExperts);
		using var launchCtsDisposable = launchCts;
		var launchToken = launchCts.Token;

		// If we attached to an in-flight launch (same profile already loading), do NOT start a
		// new launch loop. The in-flight launch is already polling the process; starting a
		// second loop would create concurrent gateways and flood the telemetry with GATE turns.
		// Instead, return immediately with a "launch in progress" status. The UI will continue
		// showing the in-flight launch's progress (the countdown keeps ticking).
		if (attachedToExisting)
		{
			LogLaunchMonitor("attached to in-flight launch; returning immediately (no new loop)");
			return new RuntimeActionResult
			{
				IsSuccess = true,
				Status = engineName + " ready",
				Details = "Launch already in progress; waiting for it to complete."
			};
		}

		try
		{
		progressReporter?.Invoke("AI-FluxMux is preparing the public endpoint");
		// Run the launch-prep phase OFF the UI thread. It makes several blocking external
		// calls (nvidia-smi x3-4, llama-server --help, where, netstat, and Process.Kill +
		// WaitForExit on the previous llama-server) that together can take 10-20s. Running
		// them inline on the UI thread froze the whole app for that duration. Task.Run moves
		// them to the thread pool; the UI stays responsive and the countdown monitor keeps
		// ticking. All state touched here is already guarded by the existing locks.
		// The lambda returns an early-exit result (already-running / port-in-use / switch
		// blocked) or null to continue with the normal launch.
		bool stoppedPrevious = false;
		double reclaimableVramGiB = 0;
		RuntimeActionResult? prepResult = await Task.Run(async () =>
		{
			RuntimeActionResult gateway = await EnsureGatewayRunningAsync(port, launchToken);
			if (!gateway.IsSuccess)
			{
				WriteProxyRuntimeStateForLocal(selectedLocalModel, port, localBackendPort, "failed", gateway.Details, GetGatewayPid());
				return gateway;
			}
			progressReporter?.Invoke("AI-FluxMux is checking the previous " + engineName);
			// Stop any currently-running local model before launching. If the tracked process
			// is alive and is a DIFFERENT model than the one being launched, it must be stopped
			// first so its RAM/VRAM is freed. If it is the SAME model, it is kept (reused).
			var launchPhaseStartUtc = DateTime.UtcNow;
			int stoppedLeftover = StopStaleManagedLocalFromRuntimeState(clearStateIfStopped: true, targetModel: selectedLocalModel);
			stoppedPrevious = stoppedLeftover > 0;
			// Also kill any process on the target port that is NOT in the runtime state.
			// A stuck llama-server process (e.g., from a previous failed launch) might still
			// be holding the port but not tracked in the runtime state. Without this, the
			// IsLlamaEndpointReadyAsync check below would find the stuck process and try to
			// reuse it, causing the new launch to hang.
			if (IsTcpPortOpen("127.0.0.1", localBackendPort) &&
				TryStopLocalEndpointOwnerByPort(localBackendPort, out int killedPid, out string killedName))
			{
				stoppedPrevious = true;
				LogLaunchMonitor($"pre-launch: killed stale process {killedName} (PID {killedPid}) on port {localBackendPort}");
				// Wait for the port to actually close before proceeding. Without this,
				// the IsLlamaEndpointReadyAsync check below may still see the port as open
				// (the kill is asynchronous) and try to reuse the dying process.
				// 5s is plenty for a process-tree kill to release a port; the poll interval
				// is 200ms so the fast case returns almost immediately.
				var portCloseWaitStartUtc = DateTime.UtcNow;
				await WaitForPortToCloseAsync(localBackendPort, launchToken, 5000);
				var portCloseWaitMs = (int)(DateTime.UtcNow - portCloseWaitStartUtc).TotalMilliseconds;
				LogLaunchMonitor($"pre-launch: port close wait took {portCloseWaitMs}ms");
				if (IsTcpPortOpen("127.0.0.1", localBackendPort))
				{
					LogLaunchMonitor($"pre-launch: WARNING port {localBackendPort} still open after killing {killedName} (PID {killedPid}); proceeding anyway");
				}
			}
			else if (IsTcpPortOpen("127.0.0.1", localBackendPort))
			{
				// Port is open but no stale process was found to kill. This is likely a
				// TIME_WAIT connection from a recently-closed process. Don't wait — just
				// log and proceed. The new process will bind to the port once TIME_WAIT
				// expires, or the OS will allow rebinding with SO_REUSEADDR.
				LogLaunchMonitor($"pre-launch: port {localBackendPort} is open but no stale process found (likely TIME_WAIT); proceeding");
			}
			var preLaunchPrepMs = (int)(DateTime.UtcNow - launchPhaseStartUtc).TotalMilliseconds;
			LogLaunchMonitor($"pre-launch: prep phase took {preLaunchPrepMs}ms");
			Process localServerProcess = null;
			bool alreadyRunningThisProfile = false;
			if (await IsLlamaEndpointReadyAsync(localBackendPort, launchToken))
			{
				localServerProcess = _localServerProcess;
				// HasExited can throw InvalidOperationException or Win32Exception if the
				// process handle is invalid or stale. Treat that as "exited".
				// (12 Jan: AutoTune click crashed the app; switch benchmark left a zombie
				// process that blocked subsequent launches.)
				bool isAlive = false;
				if (localServerProcess != null)
				{
					try { isAlive = !localServerProcess.HasExited; }
					catch (Exception) { isAlive = false; }
				}
				if (isAlive && _managedLocalPort == localBackendPort && _managedLocalModel.Equals(selectedLocalModel, StringComparison.OrdinalIgnoreCase))
				{
					alreadyRunningThisProfile = FirstNonEmpty(_managedLocalVariant, "(defaults)").Equals(FirstNonEmpty(selectedVariant, "(defaults)"), StringComparison.OrdinalIgnoreCase);
				}
			}
			if (alreadyRunningThisProfile)
			{
				WriteProxyRuntimeStateForLocal(selectedLocalModel, port, localBackendPort, "ready", "Local public endpoint is already running this profile.", GetGatewayPid());
				progressReporter?.Invoke("AI-FluxMux public endpoint is already running");
				// Seed the context gauge so it shows the correct context limit even when the
				// model was already running (e.g. re-launching the same profile mid-chat).
				int reuseContextLimit = ManagedLocalContext;
				if (reuseContextLimit <= 0)
				{
					reuseContextLimit = GetLocalProfileContextLimit(selectedLocalModel, selectedVariant);
				}
				SeedContextGaugeAtLaunch(selectedLocalModel, reuseContextLimit);
				LocalGenerationTimingResult reuseProbe = await ProbePublicEndpointWithShortRetriesAsync(port, selectedLocalModel, launchToken);
				if (reuseProbe.IsSuccess)
				{
					progressReporter?.Invoke("AI-FluxMux and " + engineName + " are ready");
					return new RuntimeActionResult
					{
						IsSuccess = true,
						Status = "Local route ready",
						Details = $"{engineName} is already running {selectedLocalModel} / {FirstNonEmpty(selectedVariant, "(defaults)")}. The AI-FluxMux public endpoint replied in {reuseProbe.LatencyMs} ms."
					};
				}
				return new RuntimeActionResult
				{
					IsSuccess = true,
					// Return RouteReady so that IsLocalRouteReady is true and the success path
					// is taken (LED goes green, model card updates). The model is actually running,
					// even if the probe failed transiently.
					Status = LocalLaunchStatus.RouteReady,
					Details = $"{engineName} is already running, but a short check on Port (the public AI-FluxMux address) did not succeed. " + FirstNonEmpty(reuseProbe.Details, "Port check failed.")
				};
			}
			WriteProxyRuntimeStateForLocal(selectedLocalModel, port, localBackendPort, "transitioning", $"Preparing {engineName} on the daemon port.", GetGatewayPid());
			if (await IsLlamaEndpointReadyAsync(localBackendPort, launchToken))
			{
				localServerProcess = _localServerProcess;
				// HasExited can throw InvalidOperationException or Win32Exception if the
				// process handle is invalid or stale. Treat that as "exited".
				bool hasExited = false;
				if (localServerProcess != null)
				{
					try { hasExited = localServerProcess.HasExited; }
					catch (Exception) { hasExited = true; }
				}
				if (localServerProcess == null || hasExited)
				{
					string ownerText = (TryGetLocalEndpointOwnerByPort(localBackendPort, out int ownerPid, out string ownerName) ? $"{ownerName} (PID {ownerPid})" : "another process");
					return new RuntimeActionResult
					{
						IsSuccess = false,
						Status = "Local port already in use",
						Details = $"A compatible listener owned by {ownerText} is already responding on daemon port {localBackendPort} (private listen port for llama-server, usually Port+1). Close that process before AI-FluxMux replaces the managed llama-server."
					};
				}
			}
			localServerProcess = _localServerProcess;
			// HasExited can throw InvalidOperationException or Win32Exception if the
			// process handle is invalid or stale. Treat that as "exited".
			bool processAlive = false;
			if (localServerProcess != null)
			{
				try { processAlive = !localServerProcess.HasExited; }
				catch (Exception) { processAlive = false; }
			}
			if (processAlive)
			{
				reclaimableVramGiB = EstimateManagedLocalReclaimableVramGiB(modelDirectory);
				progressReporter?.Invoke("AI-FluxMux is stopping the previous " + engineName);
				try
				{
					var processToKill = _localServerProcess;
					if (processToKill != null)
					{
						KillProcessTree(processToKill);
						await processToKill.WaitForExitAsync(launchToken);
					}
				}
				catch
				{
					// Best-effort; a failed kill must not block the launch.
				}
				stoppedPrevious = true;
				await WaitForPortToCloseAsync(localBackendPort, launchToken, 15000);
				if (IsTcpPortOpen("127.0.0.1", localBackendPort))
				{
					string detail = $"Previous llama-server did not release daemon port {localBackendPort} (private listen port for llama-server, usually Port+1).";
					WriteProxyRuntimeStateForLocal(selectedLocalModel, port, localBackendPort, "failed", detail, GetGatewayPid());
					return new RuntimeActionResult
					{
						IsSuccess = false,
						Status = "Local switch blocked",
						Details = detail
					};
				}
				// Wait for the GPU driver to reclaim VRAM from the previous engine before
				// launching the new one. Without this, a Basalt launch after a llama-server
				// stop (or vice versa) can fail with a CUDA OOM because the VRAM hasn't been
				// released yet. (12 Jan: switch benchmark failed when transitioning between
				// llama-server and Basalt profiles; same issue affects manual model switches.)
				progressReporter?.Invoke("Waiting for VRAM to be reclaimed...");
				await WaitForVramToFreeAsync(timeoutMs: 30000);
			}
			return null;
		});
		// If the launch-prep phase produced an early-exit result (already running, port in
		// use, or switch blocked), return it now. Otherwise continue with the normal launch.
		if (prepResult is not null)
		{
			return prepResult;
		}
		// Basalt does not use a --help-driven arg builder, so skip the (potentially slow/failing)
		// help-text retrieval when the engine is Basalt. helpText is only consumed by the
		// llama-server arg builders.
		string helpText = useBasalt ? string.Empty : GetLlamaHelpText(serverPath);
		_lastLocalStderrTail = string.Empty;
		JsonObject profile = (ResolveLocalProfile(root, selectedLocalModel, selectedVariant).DeepClone() as JsonObject) ?? new JsonObject();
		// If the engine reported that this model needs mmap-experts (some MoE builds fail in
		// the default expert-cache mode with "needs the profile-filled VRAM expert tier"),
		// force mmap-experts on (with an explicit expert-cache size) so the engine can size
		// the expert tier. This is passed in via the forceMmapExperts parameter when the
		// launch is re-invoked after the detection fires.
		if (useBasalt && forceMmapExperts)
		{
			profile["BasaltMmapExperts"] = true;
		}
		ApplyRecommendedAutoLaunchSettings(profile, modelPath, selectedVariant);
		_managedLocalReasoning = GetString(profile, "LocalReasoning");
		if (string.IsNullOrWhiteSpace(_managedLocalReasoning))
		{
			_managedLocalReasoning = "Off";
		}
		string configuredOffload = NormalizeOffloadMode(GetString(profile, "LocalGpuOffloadMode"));
		_managedLocalGpuOffloadMode = configuredOffload;
		GpuGuardrailState gpuGuardrail = GetLocalGpuGuardrailState();
		string effectiveOffload = (gpuGuardrail.UseConservativeLocalLaunch ? "Auto" : configuredOffload);
		ApplyVisionLaunchOverlay(profile, localVisionEnabled, localVisionProjectorPath, localVisionMaxImageEdge);
		(bool Enabled, string ProjectorPath, int MaxImageEdge) vision = ResolveProfileVision(profile, modelPath);
		// Basalt's .basalt file embeds the vision projector, so there is no separate mmproj file
		// to find on disk. ResolveProfileVision gates Enabled on a projector being present, which
		// is always false for a .basalt model and silently swallowed the "Images: Enable" toggle.
		// For Basalt, vision is on whenever the profile says so — the engine just needs --vision.
		if (useBasalt)
		{
			bool basaltVisionOn = GetString(profile, "LocalVisionEnabled").Equals("Enabled", StringComparison.OrdinalIgnoreCase);
			vision = (Enabled: basaltVisionOn, ProjectorPath: vision.ProjectorPath, MaxImageEdge: vision.MaxImageEdge);
		}
		_managedLocalVisionEnabled = vision.Enabled;
		_managedLocalContext = GetProfileInt(profile, "OverrideContext", 0);
		// If OverrideContext is not explicitly set (0), fall back to the model's native
		// context window so the gateway's blocking check uses the correct limit. Without
		// this, a profile with no OverrideContext would report local_context=0 to the
		// gateway, which either skips the check (if 0) or uses a stale value from a
		// previous model (if the state file wasn't cleared).
		if (_managedLocalContext <= 0)
		{
			try
			{
				var launchAdvice = GetLocalHardwareLaunchAdvice(
					selectedLocalModel,
					modelDirectory,
					_managedLocalVisionEnabled,
					vision.ProjectorPath,
					vision.MaxImageEdge);
				_managedLocalContext = launchAdvice.ModelMaxCtx > 0 ? launchAdvice.ModelMaxCtx : launchAdvice.ContextSafeDefault;
			}
			catch
			{
				_managedLocalContext = 0;
			}
		}
		_managedLocalExtendContextIntoRam = ParseBool(GetString(profile, "LocalExtendContextIntoRam"), fallback: false);
		_managedLocalVramContext = 0;
		if (_managedLocalExtendContextIntoRam && _managedLocalContext > 0)
		{
			// The VRAM-resident context is the native-quality first-priority window (or the
			// native model window). When the live prompt exceeds this, the YaRN overflow is
			// running in ordinary memory and the user may want to compact back onto the card.
			try
			{
				var launchAdvice = GetLocalHardwareLaunchAdvice(
					selectedLocalModel,
					modelDirectory,
					_managedLocalVisionEnabled,
					vision.ProjectorPath,
					vision.MaxImageEdge);
				_managedLocalVramContext = launchAdvice.ContextPriorityFirst > 0
					? Math.Min(launchAdvice.ContextPriorityFirst, _managedLocalContext)
					: (launchAdvice.ModelMaxCtx > 0 ? Math.Min(launchAdvice.ModelMaxCtx, _managedLocalContext) : 0);
			}
			catch
			{
				_managedLocalVramContext = 0;
			}
		}
		// Sample VRAM and estimate the model footprint *before* building args so the
		// cache-strategy advisor can size --ctx-checkpoints to the available headroom.
		// The measured footprint (from a previous launch) is preferred over the estimate
		// because it reflects the real VRAM the model consumed, not a heuristic.
		double modelFileGiB = new FileInfo(modelPath).Length / 1073741824.0;
		double launchVramBaselineGiB = 0;
		double launchVramFreeGiB = 0;
		double launchVramTotalGiB = 0;
		bool launchVramSampled = LocalGpuVramSample.TryRead(out launchVramBaselineGiB, out launchVramTotalGiB, out launchVramFreeGiB);
		double launchVramEstimateGiB = LocalVramFootprintEstimate.EstimateGiB(profile, modelFileGiB, vision.Enabled);
		double launchVramFootprintGiB = GetProfileDouble(profile, "MeasuredVramGiB", 0);
		if (launchVramFootprintGiB <= 0)
		{
			launchVramFootprintGiB = launchVramEstimateGiB;
		}
		List<string> args;
		string argString;
		if (useBasalt)
		{
			// Basalt is driven by a JSON config file, not a CLI arg string. Generate the config and
			// the "serve --config <path> ..." arg string. The OpenAI-compatible API is identical to
			// llama-server, so the rest of the launch (process mgmt, /v1/chat/completions, /props)
			// works unchanged.
			try
			{
				argString = BasaltEngineService.BuildBasaltArgs(
					modelPath,
					localBackendPort,
					profile,
					root,
					_logDirectory,
					vision.Enabled);
			}
			catch (BasaltEngineService.BasaltConfigException ex)
			{
				return new RuntimeActionResult
				{
					IsSuccess = false,
					Status = "Local launch failed",
					Details = "Basalt configuration error: " + ex.Message
				};
			}
			args = new List<string>(argString.Split(' '));
			_managedLocalMaxTokens = 0;
		}
		else
		{
			args = BuildLocalServerArgs(modelPath, localBackendPort, profile, helpText, effectiveOffload, vision.Enabled, vision.ProjectorPath, vision.MaxImageEdge, launchVramTotalGiB, launchVramFootprintGiB);
			_managedLocalMaxTokens = ReadIntArg(args, "-n");
			List<string> multiGpuArgs = BuildMultiGpuArgs(helpText, effectiveOffload, gpuGuardrail.UseConservativeLocalLaunch, profile);
			if (multiGpuArgs.Count > 0)
			{
				args.AddRange(multiGpuArgs);
			}
			argString = string.Join(" ", args.Select(QuoteArg));
		}
		LocalVramPressureAssessment launchVramWarning = LocalVramPressureAdvisor.Assess(
			launchVramEstimateGiB,
			launchVramFreeGiB,
			launchVramTotalGiB,
			effectiveOffload.Equals("Auto", StringComparison.OrdinalIgnoreCase) ? configuredOffload : effectiveOffload,
			vision.Enabled,
			reclaimableGiB: reclaimableVramGiB);
		if (launchVramWarning.ShowWarning)
		{
			var variantHint = string.Empty;
			if (launchVramSampled)
			{
				var suggestion = FindValidatedVramAlternative(
					selectedLocalModel,
					selectedVariant,
					launchVramFreeGiB,
					launchVramEstimateGiB,
					modelFileGiB);
				variantHint = LocalVramVariantAdvisor.FormatSuggestion(suggestion);
			}

			TryUpdateLocalProfileSettings(selectedLocalModel, selectedVariant, settings =>
			{
				settings["LastVramWarning"] = launchVramWarning.Message + variantHint;
				settings["LastVramWarningUtc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
			});
		}

		// Cause-aware KV-headroom re-check (pre-launch). Compares the current free VRAM against
		// the validate-time baseline and distinguishes two different causes:
		//   1. External VRAM contention — free VRAM dropped significantly vs. validate time
		//      (something else is using the GPU). Advice: close other GPU apps, then launch.
		//   2. Intrinsic profile pressure — free VRAM is roughly the same as at validate time,
		//      but still below the KV footprint (the profile itself is too big for this card).
		//      Advice: lower the context, enable Flash Attention, or disable offload/RAM
		//      extension. Closing apps won't help.
		// This runs BEFORE the model loads, so the user can act on it (free VRAM, adjust the
		// profile) and then launch cleanly — no restart needed.
		string kvHeadroomWarning = CheckPreLaunchKvHeadroom(selectedLocalModel, selectedVariant, profile, launchVramFreeGiB);
		if (!string.IsNullOrEmpty(kvHeadroomWarning))
		{
			TryUpdateLocalProfileSettings(selectedLocalModel, selectedVariant, settings =>
			{
				settings["LastKvHeadroomWarning"] = kvHeadroomWarning;
				settings["LastKvHeadroomWarningUtc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
			});
		}

		// Initialize the gateway's in-memory token-density ratio from the profile's validated
		// value, so the live tokens/sec telemetry is calibrated from the start rather than from
		// the default 1.0. This is a durable, memory-independent characteristic saved at validate
		// time.
		double validatedRatio = GetProfileDouble(profile, "ValidateTokenDensityRatio", 0);
		if (validatedRatio > 0 && _gatewayHost is not null)
		{
			_gatewayHost.SetPromptTokenRatioFromProfile(validatedRatio);
		}

		// RAM overflow risk: warn if the model + KV cache footprint is likely to overflow into
		// system RAM and trigger Windows paging (which can cause "device failure" messages,
		// massive slowdowns, and reboots). This works regardless of whether YaRN is on or off.
		try
		{
			var ramAdvice = GetLocalHardwareLaunchAdvice(
				selectedLocalModel,
				modelDirectory,
				vision.Enabled,
				vision.ProjectorPath,
				vision.MaxImageEdge);
			double totalRamGiB = ramAdvice.TotalRamGb;
			string effectiveOffloadForRam = effectiveOffload.Equals("Auto", StringComparison.OrdinalIgnoreCase)
				? configuredOffload
				: effectiveOffload;
			var ramOverflowWarning = LocalRamOverflowAdvisor.Assess(
				launchVramEstimateGiB,
				totalRamGiB,
				effectiveOffloadForRam,
				_managedLocalContext);
			if (ramOverflowWarning.ShowWarning)
			{
				TryUpdateLocalProfileSettings(selectedLocalModel, selectedVariant, settings =>
				{
					settings["LastRamOverflowWarning"] = ramOverflowWarning.Message;
					settings["LastRamOverflowWarningUtc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
				});
			}
		}
		catch
		{
			// RAM overflow warning is best-effort; never block the launch on it.
		}
		bool vramBusyBeforeStart = LocalGpuVramSample.TryRead(out double busyUsedGiB, out double busyTotalGiB, out _)
			&& LocalLaunchStartupRetry.VramLooksBusy(busyUsedGiB, busyTotalGiB);
		if (stoppedPrevious || vramBusyBeforeStart)
		{
			progressReporter?.Invoke("AI-FluxMux is waiting for the GPU after the previous " + engineName);
			await SettleAfterFailedLocalStartupAsync(localBackendPort, launchToken);
		}
		Process process = null;
		RuntimeActionResult? started = null;
		for (int startupAttempt = 1; startupAttempt <= LocalLaunchStartupRetry.MaxAttempts; startupAttempt++)
		{
			started = TryStartManagedLlamaProcess(
				serverPath,
				argString,
				modelPath,
				localBackendPort,
				port,
				selectedLocalModel,
				selectedVariant,
				profile,
				progressReporter,
				out process);
			if (started != null)
			{
				return started;
			}
		Stopwatch launchStopwatch = Stopwatch.StartNew();
		DateTime deadline = DateTime.UtcNow.AddMilliseconds(launchBudgetMs);
		bool modelLoadWaitActive = false;
		bool retryStartup = false;
		int publicProbeFailCount = 0;
		DateTime publicProbeFirstFailUtc = DateTime.MinValue;
		// Adaptive poll interval: start fast (500ms) for quick early detection, back off to 5s
		// after 5 consecutive failed polls to reduce CPU/IO load on long cold loads. Resets to
		// 500ms when a poll succeeds (model ready / probe success) so the next transition is
		// detected quickly. The cancellation token is still respected on every delay, so a
		// superseding launch aborts immediately regardless of the current interval.
		//
		// The backoff is aggressive (5s after 5 fails) because the model's /v1/models endpoint
		// returns 503 "Loading model" until the model is fully loaded. Polling every 500ms
		// during the load phase is wasteful and contributes to thread pool starvation (each
		// poll triggers an HTTP request that the gateway's request handler must process, and
		// the handler performs synchronous file I/O that blocks thread pool threads).
		int pollIntervalMs = 500;
		int consecutivePollFails = 0;
		// Stuck detection: track how long the model has been in "nearly ready" state (port up
		// but model not ready). If the model is stuck for too long, trigger the auto-retry
		// earlier instead of waiting for the full launch budget. This is the "nearly ready"
		// state the user used to have to break out of by manually re-clicking Launch.
		DateTime nearlyReadySinceUtc = DateTime.MinValue;
		const int NearlyReadyStuckMs = 45000; // 45 seconds
		LogLaunchMonitor($"launch loop started; deadline={deadline:HH:mm:ss} localBackendPort={localBackendPort}");
		while (DateTime.UtcNow < deadline)
		{
			launchToken.ThrowIfCancellationRequested();
			if (process == null || process.HasExited)
			{
				if (LocalLaunchStartupRetry.ShouldRetry(_lastLocalStderrTail, startupAttempt))
				{
					WriteProxyRuntimeStateForLocal(
						selectedLocalModel,
						port,
						localBackendPort,
						"transitioning",
						engineName + " exited during startup; AI-FluxMux is waiting for the GPU, then trying once more.",
						GetGatewayPid());
					progressReporter?.Invoke("AI-FluxMux is waiting for the GPU after " + engineName + " stopped");
					await SettleAfterFailedLocalStartupAsync(localBackendPort, launchToken);
					_lastLocalStderrTail = string.Empty;
					try
					{
						process.Dispose();
					}
					catch
					{
					}
					retryStartup = true;
					break;
				}

				ClearLocalRuntimeState("local-exited-during-startup");
				// A missing REQUIRED file (e.g. a MoE model's expert-routing profile) is permanent:
				// retrying cannot make the file appear. Tell the user exactly which file is missing
				// and how to obtain it, instead of just dumping the raw engine output.
				string missingFileNote = LocalLaunchStartupRetry.DescribeMissingRequiredFile(_lastLocalStderrTail);
				// Also check if the engine needs an expert profile (MoE models like Qwen4).
				string missingExpertProfileNote = LocalLaunchStartupRetry.DescribeMissingExpertProfile(_lastLocalStderrTail);
				string launchFailureNote = missingExpertProfileNote.Length > 0 ? missingExpertProfileNote : missingFileNote;
				WriteProxyRuntimeStateForLocal(selectedLocalModel, port, localBackendPort, "failed", engineName + " exited during startup." + (launchFailureNote.Length > 0 ? " " + launchFailureNote : string.Empty), GetGatewayPid());
				return new RuntimeActionResult
				{
					IsSuccess = false,
					Status = launchFailureNote.Length > 0 ? "Local launch failed: " + (missingExpertProfileNote.Length > 0 ? "missing expert profile" : "missing required file") : "Local launch failed",
					Details = (launchFailureNote.Length > 0 ? launchFailureNote + Environment.NewLine + Environment.NewLine : string.Empty) +
						engineName + " exited during startup." + (string.IsNullOrWhiteSpace(_lastLocalStderrTail) ? string.Empty : (Environment.NewLine + "Last " + engineName + " output: " + _lastLocalStderrTail))
				};
			}
			var daemonPortCheckStartUtc = DateTime.UtcNow;
			if (await IsLlamaEndpointReadyAsync(localBackendPort, launchToken))
			{
				var daemonPortCheckMs = (int)(DateTime.UtcNow - daemonPortCheckStartUtc).TotalMilliseconds;
				LogLaunchMonitor($"daemon port check: IsLlamaEndpointReadyAsync took {daemonPortCheckMs}ms");
				// The daemon port is up, but the model may still be loading (llama-server
				// returns 503 "Loading model" until the model is fully loaded). Mark the
				// proxy state as "warming" so the gateway's WaitForRoutableStateAsync waits
				// for the model to finish loading instead of routing requests to a 503-
				// returning llama-server. This prevents the concurrent 503 retry storm that
				// occurs when the user submits replies while the model is still loading.
				WriteProxyRuntimeStateForLocal(selectedLocalModel, port, localBackendPort, "warming", $"{engineName} is responding on the daemon port; the model is still loading.", GetGatewayPid());
				LogLaunchMonitor($"daemon port {localBackendPort} is up; setting local_phase=warming");
				if (!modelLoadWaitActive)
				{
					modelLoadWaitActive = true;
					progressReporter?.Invoke(engineName + " loading model");
				}

				// Wait for the model to be actually ready (not just the daemon port is up).
				// This prevents the launch monitor from probing the public endpoint while the
				// model is still loading, which would trigger the gateway's 503 retry loop and
				// interfere with the model load.
				var modelReadyCheckStartUtc = DateTime.UtcNow;
				var (modelReady, modelReadyStatus) = await IsModelActuallyReadyAsync(localBackendPort, launchToken);
				var modelReadyCheckMs = (int)(DateTime.UtcNow - modelReadyCheckStartUtc).TotalMilliseconds;
				LogLaunchMonitor($"model ready check: IsModelActuallyReadyAsync({localBackendPort}) = {modelReady} (status={modelReadyStatus}) ({modelReadyCheckMs}ms)");
				// (12/15: the per-poll "Model ready check" terminal output was removed because it was
			// very noisy (fired every 500ms-5s during model load). The file log still captures
			// the status code for diagnostics.)
				if (!modelReady)
				{
					// Model is still loading. Wait and retry with the adaptive interval.
					consecutivePollFails++;
					pollIntervalMs = consecutivePollFails >= 5 ? 5000 : 500;
					LogLaunchMonitor($"model not ready yet; waiting {pollIntervalMs}ms and retrying (fail {consecutivePollFails})");
					
					// Stuck detection: if the model has been in "nearly ready" state (port up but
					// model not ready) for too long, trigger the auto-retry earlier instead of
					// waiting for the full launch budget. This is the "nearly ready" state the user
					// used to have to break out of by manually re-clicking Launch.
					if (nearlyReadySinceUtc == DateTime.MinValue)
					{
						nearlyReadySinceUtc = DateTime.UtcNow;
					}
					else if ((DateTime.UtcNow - nearlyReadySinceUtc).TotalMilliseconds >= NearlyReadyStuckMs
						&& startupAttempt < LocalLaunchStartupRetry.MaxAttempts
						&& !LocalLaunchStartupRetry.LooksPermanent(_lastLocalStderrTail))
					{
						LogLaunchMonitor($"model stuck in 'nearly ready' state for {NearlyReadyStuckMs}ms; triggering early auto-retry (attempt {startupAttempt}/{LocalLaunchStartupRetry.MaxAttempts})");
						WriteProxyRuntimeStateForLocal(selectedLocalModel, port, localBackendPort, "transitioning", $"{engineName} is stuck in 'nearly ready' state; AI-FluxMux is restarting it automatically.", GetGatewayPid());
						progressReporter?.Invoke($"AI-FluxMux is restarting {engineName} (stuck in 'nearly ready' state)");
						try
						{
							KillProcessTree(process);
							await process.WaitForExitAsync(launchToken);
						}
						catch
						{
							// Best-effort; the settle step below will wait for the port to close.
						}
						_lastLocalStderrTail = string.Empty;
						await SettleAfterFailedLocalStartupAsync(localBackendPort, launchToken);
						retryStartup = true;
						break; // Break out of the while loop to trigger the for loop's retry.
					}
					
					await Task.Delay(pollIntervalMs, launchToken);
					continue;
				}

				// Model is ready on the daemon port. Set local_phase to "ready" so the gateway
				// will route requests to it. If we leave it at "warming", the gateway's
				// LocalTargetReady check (which requires local_phase == "ready") will reject
				// the public endpoint probe with "No model is launched", creating a deadlock.
				LogLaunchMonitor("model ready on daemon port; setting local_phase=ready before public endpoint probe");
				progressReporter?.Invoke($"[Launch Telemetry] Model ready on daemon port at {DateTime.UtcNow:HH:mm:ss.fff}");
				nearlyReadySinceUtc = DateTime.MinValue; // Reset stuck detection.
				WriteProxyRuntimeStateForLocal(selectedLocalModel, port, localBackendPort, "ready", "Model is loaded on the daemon port; verifying the public endpoint.", GetGatewayPid());

				// Now probe the public endpoint to verify the gateway is working.
				LogLaunchMonitor("probing public endpoint");
				progressReporter?.Invoke("AI-FluxMux is testing the public endpoint");
				var publicProbeStartUtc = DateTime.UtcNow;
				LocalGenerationTimingResult publicProbe = await ProbePublicEndpointWithShortRetriesAsync(port, selectedLocalModel, launchToken);
				var publicProbeMs = (int)(DateTime.UtcNow - publicProbeStartUtc).TotalMilliseconds;
				LogLaunchMonitor($"public endpoint probe: success={publicProbe?.IsSuccess} details={publicProbe?.Details} ({publicProbeMs}ms)");
				progressReporter?.Invoke($"[Launch Telemetry] Public endpoint probe: success={publicProbe?.IsSuccess} ({publicProbeMs}ms) at {DateTime.UtcNow:HH:mm:ss.fff}");
				if (!(publicProbe?.IsSuccess ?? false))
				{
					string probeDetails = FirstNonEmpty(publicProbe?.Details ?? string.Empty, "Public endpoint check failed.");
					if (IsTransientWarmupProbeFailure(probeDetails))
					{
						// Track how long the public endpoint has been failing. If it's been failing
						// for >30 seconds, the model is likely ready on the daemon port but the
						// gateway's public endpoint is stuck. Return a clearer status instead of
						// continuing to loop until the deadline.
						if (publicProbeFirstFailUtc == DateTime.MinValue)
						{
							publicProbeFirstFailUtc = DateTime.UtcNow;
						}
						publicProbeFailCount++;
						var elapsedSinceFirstFail = (DateTime.UtcNow - publicProbeFirstFailUtc).TotalSeconds;

						// Check the engine log for a definitive failure (e.g. "needs the
						// profile-filled VRAM expert tier" which means the model needs
						// mmap-experts). Do this on the first 503, not after 30 seconds,
						// because the engine log shows the error immediately.
						if (publicProbeFailCount == 1 && useBasalt && !forceMmapExperts)
						{
							string engineLogFor503 = ReadLocalEngineLog();
							if (LocalLaunchStartupRetry.LooksNeedsMmapExperts(engineLogFor503))
							{
								// (12/15: only force mmap-experts when the user has enabled resident-experts in the profile.
								// Forcing mmap-experts without an expert profile causes the launch to fail. If resident-experts
								// is enabled but the expert file is missing, report a clear error instead of silently retrying.)
								bool residentExperts = profile != null && profile["BasaltResidentExperts"]?.ToString() == "True";
								if (residentExperts)
								{
									// Validate that the expert profile file exists at the expected location.
									string expertProfilePath = profile != null ? profile["BasaltExpertProfilePath"]?.ToString() : null;
									if (string.IsNullOrWhiteSpace(expertProfilePath))
									{
										string defaultProfileDir = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "data", "profiles");
										expertProfilePath = Path.Combine(defaultProfileDir, "qwen4exp-40x256.prof");
									}
									if (File.Exists(expertProfilePath))
									{
										LogLaunchMonitor($"engine needs mmap-experts and resident-experts is enabled; expert profile found at {expertProfilePath}; re-launching with mmap-experts");
										string mmapNote = "This model needs mmap-experts to run. AI-FluxMux is retrying with that setting.";
										progressReporter?.Invoke(mmapNote);
										int oldPid = SafeProcessId(process);
										bool killSucceeded = false;
										try { process.Kill(entireProcessTree: true); killSucceeded = true; } catch (Exception killEx) { LogLaunchMonitor($"mmap-experts re-launch: process.Kill FAILED for PID {oldPid}: {killEx.Message}"); }
										LogLaunchMonitor($"mmap-experts re-launch: killed PID {oldPid} (success={killSucceeded}); re-invoking LaunchLocalAsync with forceMmapExperts=true");
										ClearLocalRuntimeState("local-needs-mmap-experts");
										return await LaunchLocalAsync(selectedLocalModel, selectedVariant, modelDirectory, port, localVisionEnabled, localVisionProjectorPath, localVisionMaxImageEdge, cancellationToken, progressReporter, recordLastLaunched, interactiveLaunch, forceMmapExperts: true);
									}
									else
									{
										LogLaunchMonitor($"engine needs mmap-experts and resident-experts is enabled, but expert profile not found at {expertProfilePath}");
										string mmapNote = "This model needs mmap-experts to run, and resident-experts is enabled, but the expert profile file is missing. Expected location: " + expertProfilePath + ". Create the file or disable resident-experts in the model profile settings.";
										progressReporter?.Invoke(mmapNote);
										return new RuntimeActionResult
										{
											IsSuccess = false,
											Status = "Local launch failed",
											Details = mmapNote
										};
									}
								}
								else
								{
									LogLaunchMonitor("engine suggested mmap-experts but resident-experts is not enabled; proceeding without mmap-experts (on a large GPU this is the better choice — resident experts can degrade performance)");
									string mmapNote = "This model can optionally use resident experts, but it is not enabled in the model profile. AI-FluxMux is launching without it. Note: on a large GPU the experts already fit in VRAM, so enabling resident experts can actually degrade performance. Only enable it if the model fails to run without it, or on a small GPU where experts must spill to RAM.";
									progressReporter?.Invoke(mmapNote);
								}
							}
						}

						if (elapsedSinceFirstFail > 30)
						{
							WriteLocalRuntimeState(modelPath, localBackendPort, SafeProcessId(process), "warming", $"{engineName} is responding on the daemon port; the public endpoint has been failing for over 30 seconds.");
							WriteProxyRuntimeStateForLocal(selectedLocalModel, port, localBackendPort, "warming", probeDetails, GetGatewayPid());
							return new RuntimeActionResult
							{
								IsSuccess = true,
								// Return RouteReady so that IsLocalRouteReady is true and the success path
								// is taken (LED goes green, model card updates). The model is actually running
								// (daemon port is responding), even if the public endpoint probe is failing.
								Status = LocalLaunchStatus.RouteReady,
								Details = engineName + " is running on the daemon port, but the public endpoint has been failing for over 30 seconds. The model may be ready, but the gateway's public endpoint is not responding. Try using Check Connection Health to verify, or restart the gateway."
							};
						}

						WriteLocalRuntimeState(modelPath, localBackendPort, SafeProcessId(process), "warming", $"{engineName} is responding on the daemon port; the local model is still loading.");
						WriteProxyRuntimeStateForLocal(selectedLocalModel, port, localBackendPort, "warming", probeDetails, GetGatewayPid());
						consecutivePollFails++;
						pollIntervalMs = consecutivePollFails >= 5 ? 5000 : 500;
						await Task.Delay(pollIntervalMs, launchToken);
						continue;
					}

					modelLoadWaitActive = false;

					// The daemon port is up but the model never loaded, so the public endpoint
					// returns a 404 "model not found on Local". That message is misleading when
					// the real cause is a missing REQUIRED file (e.g. a MoE model's expert-routing
					// profile): the engine's log says so. Surface the real cause and mark the
					// launch as FAILED (not ready), so the user sees the actual problem instead
					// of being told the model is ready and then getting a 404 when they use it.

					string modelLoadFailureNote = DescribeLocalModelLoadFailureFromLog();
					if (modelLoadFailureNote.Length > 0)
					{
						ClearLocalRuntimeState("local-model-not-loaded");
						WriteProxyRuntimeStateForLocal(selectedLocalModel, port, localBackendPort, "failed", modelLoadFailureNote, GetGatewayPid());
						return new RuntimeActionResult
						{
							IsSuccess = false,
							Status = "Local launch failed: missing required file",
							Details = modelLoadFailureNote + Environment.NewLine + Environment.NewLine + "The public endpoint reports the model is not loaded, which is why the launch failed: " + probeDetails
						};
					}

					WriteLocalRuntimeState(modelPath, localBackendPort, SafeProcessId(process), "ready", $"{engineName} is responding on the daemon port; Port check failed.");
					WriteProxyRuntimeStateForLocal(selectedLocalModel, port, localBackendPort, "ready", probeDetails, GetGatewayPid());
					// The probe failed, but the model is running. The probe's error message (from the
					// gateway) may include "Retry in a fresh chat" which is misleading here — this is
					// not a chat request, it's a health check. Provide context-appropriate advice instead.
					var probeFailureAdvice = "The model is running, but the public endpoint is not responding. "
						+ "This may be transient (the probe timed out while the server was busy, or a network issue). "
						+ "Wait a moment and try again, or check the public endpoint configuration.";
					return new RuntimeActionResult
					{
						IsSuccess = true,
						// Return RouteReady so that IsLocalRouteReady is true and the success path
						// is taken (LED goes green, model card updates). The model is actually running,
						// even if the probe failed transiently.
						Status = LocalLaunchStatus.RouteReady,
						Details = engineName + " is running on the daemon port, but a short reply through Port (the public AI-FluxMux address) did not succeed. " + probeFailureAdvice
					};
				}
				// Reset the public probe fail counter on success.
				publicProbeFailCount = 0;
				publicProbeFirstFailUtc = DateTime.MinValue;
				consecutivePollFails = 0;
				pollIntervalMs = 500;
				int readyMs = (int)Math.Min(2147483647L, launchStopwatch.ElapsedMilliseconds);
				LogLaunchMonitor($"launch SUCCESS in {readyMs}ms; local_phase=ready");
				WriteLocalRuntimeState(modelPath, localBackendPort, SafeProcessId(process), "ready", $"{engineName} on the daemon port and Port are both responding.");
				_ = RecordTemplateTraitsAsync(modelPath, localBackendPort);
				WriteProxyRuntimeStateForLocal(selectedLocalModel, port, localBackendPort, "ready", "Port is ready.", GetGatewayPid());
				SeedForwardCompactFromProfile(selectedLocalModel, selectedVariant);
				// Seed the context gauge immediately so it shows the correct context limit from
				// the moment of first launch (especially important when launching mid-chat).
				// The prompt token count starts at 0 (empty context at launch); the first
				// gateway turn measures the real prompt count and updates the gauge.
				int launchContextLimit = ManagedLocalContext;
				if (launchContextLimit <= 0)
				{
					launchContextLimit = GetLocalProfileContextLimit(selectedLocalModel, selectedVariant);
				}
				SeedContextGaugeAtLaunch(selectedLocalModel, launchContextLimit);
				RecordLocalLaunchTelemetry(selectedLocalModel, selectedVariant, readyMs, "ready");
				// Record the most-recently-launched profile so auto-load on the next startup
				// restores the profile the user was actually using (recorded at launch time,
				// not on close, because the app does not always exit gracefully).
				//
				// IMPORTANT: only record when recordLastLaunched is true. Auto-load on startup
				// passes recordLastLaunched=false so that its (possibly fallback) launch does NOT
				// overwrite the last-launched record with a profile the user did not explicitly
				// choose. Only explicit user launches update the record.
				if (recordLastLaunched)
				{
					RecordLastLaunchedLocal(selectedLocalModel, selectedVariant);
				}
				double launchVramAfterGiB = 0;
				bool launchVramAfterSampled = launchVramSampled && LocalGpuVramSample.TryRead(out launchVramAfterGiB, out _, out _);
				if (launchVramAfterSampled)
				{
					RecordLocalMeasuredVram(selectedLocalModel, selectedVariant, launchVramBaselineGiB, launchVramAfterGiB, vision.Enabled);
				}
				// Context limit for the launch details: the managed context is the YaRN-extended
			// window when extension is on (OverrideContext already carries the extended value),
			// so label it to make the YaRN extension visible in the terminal output.
			int launchCtxForDetails = ManagedLocalContext;
			if (launchCtxForDetails <= 0)
			{
				launchCtxForDetails = GetLocalProfileContextLimit(selectedLocalModel, selectedVariant);
			}
			string ctxLabel = launchCtxForDetails > 0
				? (ManagedLocalVramContext > 0 && ManagedLocalVramContext < launchCtxForDetails
					? $"context {launchCtxForDetails:N0} (YaRN, {ManagedLocalVramContext:N0} on VRAM)"
					: $"context {launchCtxForDetails:N0}")
				: string.Empty;
			string readyDetails = $"Port is available on http://127.0.0.1:{port}; {engineName} is ready on daemon port {localBackendPort} (private listen port for {engineName}, usually Port+1) with local model {Path.GetFileName(modelPath)} (model profile variant {FirstNonEmpty(selectedVariant, "Variant 1")}, vision {(vision.Enabled ? "on" : "off")}, max-edge {vision.MaxImageEdge}, offload {effectiveOffload}, guardrail {gpuGuardrail.ShortLabel}{(ctxLabel.Length > 0 ? ", " + ctxLabel : string.Empty)}). Port replied in {publicProbe.LatencyMs} ms. Launch to endpoint took {readyMs} ms.";
				if (launchVramWarning.ShowWarning)
				{
					readyDetails += " " + launchVramWarning.Message;
				}
				if (launchVramAfterSampled)
				{
					double measuredDeltaGiB = Math.Max(0, Math.Round(launchVramAfterGiB - launchVramBaselineGiB, 2));
					if (measuredDeltaGiB > 0)
					{
						readyDetails += " " + LocalVramPressureAdvisor.FormatMeasuredFootnote(measuredDeltaGiB, DateTimeOffset.UtcNow);
					}
				}
				progressReporter?.Invoke("AI-FluxMux and " + engineName + " are ready");
				return new RuntimeActionResult
				{
					IsSuccess = true,
					Status = "Local route ready",
					Details = readyDetails
				};
			}
			await Task.Delay(500, launchToken);
		}
		if (retryStartup)
		{
			continue;
		}
		if (process != null && !process.HasExited)
		{
			if (IsTcpPortOpen("127.0.0.1", localBackendPort))
			{
				// The launch budget expired but the llama-server process is still alive and the
				// model is not ready. This is the "stuck" state the user used to have to fix by
				// manually hitting Launch a second time: the first launch's process is alive but
				// the model never reached "ready" (often a cold load that outlasted the budget, or
				// a process wedged mid-prefill). Replicate the manual second-launch automatically:
				// kill this process, let VRAM settle, and retry the launch (up to MaxAttempts).
				// The second attempt benefits from the model file now being in the page cache
				// (warm) and a clean process/VRAM state, which is exactly why the manual retry
				// succeeds.
				//
				// Only retry when we still have attempts left AND this is not a permanent failure.
				// For interactive launches we surface the failure dialog only after exhausting
				// the automatic retries; for non-interactive (auto-load / idle-wake / benchmark)
				// we keep the old success+warming behavior so they don't block on a dialog.
				if (startupAttempt < LocalLaunchStartupRetry.MaxAttempts && !LocalLaunchStartupRetry.LooksPermanent(_lastLocalStderrTail))
				{
					string retryEngineName = useBasalt ? "Basalt" : "llama-server";
					LogLaunchMonitor($"launch budget expired but {retryEngineName} (PID {SafeProcessId(process)}) is still alive and not ready; auto-retrying launch (attempt {startupAttempt}/{LocalLaunchStartupRetry.MaxAttempts}) — replicating a manual re-launch");
					WriteProxyRuntimeStateForLocal(selectedLocalModel, port, localBackendPort, "transitioning", $"{retryEngineName} did not become ready in time; AI-FluxMux is restarting it automatically.", GetGatewayPid());
					progressReporter?.Invoke($"AI-FluxMux is restarting {retryEngineName} (first attempt did not finish in time)");
					try
					{
						KillProcessTree(process);
						await process.WaitForExitAsync(launchToken);
					}
					catch
					{
						// Best-effort; the settle step below will wait for the port to close.
					}
					_lastLocalStderrTail = string.Empty;
					await SettleAfterFailedLocalStartupAsync(localBackendPort, launchToken);
					retryStartup = true;
					continue;
				}

				WriteLocalRuntimeState(modelPath, localBackendPort, process.Id, "warming", "Local process running while endpoint warms up.");
				WriteProxyRuntimeStateForLocal(selectedLocalModel, port, localBackendPort, "warming", engineName + " is still warming up on the daemon port.", GetGatewayPid());
				// For an interactive (user-initiated) launch, the launch window has now expired and
				// the model is NOT ready. Reporting this as a success (IsSuccess=true) makes the
				// caller enter an indefinite "still warming" poll with the progress bar animating,
				// which leaves the user waiting with the impression that things are still proceeding
				// when in fact the launch attempt has failed. Marking it a failure routes the caller
				// to the launch-failure recovery dialog ("Launch did not finish in time" with
				// Wait longer / Retry / Smaller model / Stop), which surfaces the failure and gives
				// the user a choice instead of an open-ended wait. Auto-load / idle-wake / benchmark
				// launches (interactiveLaunch=false) keep the old success+warming behavior so they
				// don't block on a dialog with no user watching.
				return new RuntimeActionResult
				{
					IsSuccess = !interactiveLaunch,
					Status = "Local route warming up",
					Details = engineName + " is running and its port is open, but " + engineName + " health is not ready yet. Current startup window is about " + FormatDurationMs(launchBudgetMs) + " for this model profile based on prior launches. Wait a little longer, then use Check Connection Health." + (string.IsNullOrWhiteSpace(_lastLocalStderrTail) ? string.Empty : (" Last " + engineName + " output: " + _lastLocalStderrTail))
				};
			}
			return new RuntimeActionResult
			{
				IsSuccess = false,
				Status = "Local launch still in progress",
				Details = engineName + " is still running but is not ready yet. " + engineName + " did not finish launching within its previous manual launch timeframe for this model profile (" + FormatDurationMs((estimatedLaunchMs > 0) ? estimatedLaunchMs : launchBudgetMs) + " observed baseline); VRAM availability or other conditions may have changed. Wait and check health before relaunching to avoid duplicate startup attempts." + (string.IsNullOrWhiteSpace(_lastLocalStderrTail) ? string.Empty : (" Last " + engineName + " output: " + _lastLocalStderrTail))
			};
		}
		return new RuntimeActionResult
		{
			IsSuccess = false,
			Status = "Local launch timeout",
			Details = engineName + " did not finish launching within its previous manual launch timeframe for this model profile (" + FormatDurationMs((estimatedLaunchMs > 0) ? estimatedLaunchMs : launchBudgetMs) + " observed baseline); VRAM availability or other conditions may have changed. " + (string.IsNullOrWhiteSpace(_lastLocalStderrTail) ? string.Empty : (" Last " + engineName + " output: " + _lastLocalStderrTail))
		};
		}
		return new RuntimeActionResult
		{
			IsSuccess = false,
			Status = "Local launch failed",
			Details = engineName + " exited during startup." + (string.IsNullOrWhiteSpace(_lastLocalStderrTail) ? string.Empty : (" Last " + engineName + " output: " + _lastLocalStderrTail))
		};
		}
		finally
		{
			// Clear the in-progress launch tracking when this launch completes.
			ClearInProgressLocalLaunch(launchCts);
		}
	}

	public async Task<RuntimeActionResult> RestartLocalAsync(string selectedLocalModel, string selectedVariant, string modelDirectory, int port, bool localVisionEnabled, string localVisionProjectorPath, int localVisionMaxImageEdge, CancellationToken cancellationToken = default(CancellationToken), Action<string>? progressReporter = null)
	{
		// Move the entire restart body to a thread pool thread so the UI thread is never
		// blocked by synchronous file I/O, process startup, or port-wait loops.
		return await Task.Run(() => RestartLocalAsyncCore(
			selectedLocalModel, selectedVariant, modelDirectory, port,
			localVisionEnabled, localVisionProjectorPath, localVisionMaxImageEdge,
			cancellationToken, progressReporter), cancellationToken);
	}

	private async Task<RuntimeActionResult> RestartLocalAsyncCore(string selectedLocalModel, string selectedVariant, string modelDirectory, int port, bool localVisionEnabled, string localVisionProjectorPath, int localVisionMaxImageEdge, CancellationToken cancellationToken, Action<string>? progressReporter)
	{
		// Clear any stale prefill estimate from a previous attempt so the hang detection
		// uses the default FirstByteDeadline for this new launch. The estimate will be
		// set again when prefill starts.
		ClearPrefillEstimate();
		int previousPid = ManagedLocalServerPid;
		int backendPort = port + 1;
		string modelPath = ResolveModelPath(selectedLocalModel, modelDirectory);
		bool useBasalt = BasaltEngineService.ResolveEngine(modelPath);
		string engineName = useBasalt ? "Basalt" : "llama-server";
		var restartStopwatch = System.Diagnostics.Stopwatch.StartNew();
		progressReporter?.Invoke("AI-FluxMux is stopping " + engineName);
		await StopLocalAsync();
		LogLaunchMonitor($"[restart-timing] StopLocalAsync took {restartStopwatch.ElapsedMilliseconds}ms");
		// Wait for BOTH the backend port (port+1) and the public port (port) to close.
		// The old process might still be holding the public port in TIME_WAIT or still dying.
		// If we launch the new model before the port is free, it will fail to bind.
		if (port > 0 && port <= 65535)
		{
			long before = restartStopwatch.ElapsedMilliseconds;
			await WaitForPortToCloseAsync(port, cancellationToken, 15000);
			LogLaunchMonitor($"[restart-timing] WaitForPortToClose(public port {port}) took {restartStopwatch.ElapsedMilliseconds - before}ms");
		}
		if (backendPort > 0 && backendPort <= 65535)
		{
			long before = restartStopwatch.ElapsedMilliseconds;
			await WaitForPortToCloseAsync(backendPort, cancellationToken, 15000);
			LogLaunchMonitor($"[restart-timing] WaitForPortToClose(backend port {backendPort}) took {restartStopwatch.ElapsedMilliseconds - before}ms");
			if (await IsLlamaEndpointReadyAsync(backendPort, cancellationToken) && TryStopLocalEndpointOwnerByPort(backendPort, out int _, out string _))
			{
				before = restartStopwatch.ElapsedMilliseconds;
				await WaitForPortToCloseAsync(backendPort, cancellationToken, 15000);
				LogLaunchMonitor($"[restart-timing] WaitForPortToClose(backend port {backendPort}, retry) took {restartStopwatch.ElapsedMilliseconds - before}ms");
			}
			if (await IsLlamaEndpointReadyAsync(backendPort, cancellationToken) || IsTcpPortOpen("127.0.0.1", backendPort))
			{
				return new RuntimeActionResult
				{
					IsSuccess = false,
					Status = "Local launch failed",
					Details = "The previous local model was still occupying the daemon port (private listen port for llama-server, usually Port+1) after stop, so this trial would have reused a cached process. Stop that process and try AutoTune again."
				};
			}
		}
		progressReporter?.Invoke("AI-FluxMux is starting " + engineName);
		LogLaunchMonitor($"[restart-timing] Pre-launch total: {restartStopwatch.ElapsedMilliseconds}ms");
		RuntimeActionResult launch = await LaunchLocalAsync(selectedLocalModel, selectedVariant, modelDirectory, port, localVisionEnabled, localVisionProjectorPath, localVisionMaxImageEdge, cancellationToken, progressReporter);
		LogLaunchMonitor($"[restart-timing] LaunchLocalAsync took {restartStopwatch.ElapsedMilliseconds}ms total");
		if (!launch.IsSuccess)
		{
			return launch;
		}
		int newPid = ManagedLocalServerPid;
		if (previousPid > 0 && newPid == previousPid)
		{
			return new RuntimeActionResult
			{
				IsSuccess = false,
				Status = "Local launch failed",
				Details = "Reload reused the same " + engineName + " process, so the trial settings and timings would not be trustworthy."
			};
		}
		return new RuntimeActionResult
		{
			IsSuccess = true,
			Status = launch.Status,
			Details = launch.Details + ((previousPid > 0) ? $" Reloaded from PID {previousPid} to PID {((newPid > 0) ? newPid.ToString() : "unknown")}." : ((newPid > 0) ? $" Started {engineName} PID {newPid}." : string.Empty))
		};
	}

	/// <summary>
	/// The Live-Switch fidelity test: the same planted-fact chat is sent through Port to Profile A,
	/// then Profile B, then Profile A again (B's answers in the chat by then), each time as a Client
	/// app sends it, and the facts each profile recalls are scored. See <see cref="SwitchFidelityTest"/>
	/// for why the old anchor-word benchmark was replaced.
	/// </summary>
	public async Task<RuntimeActionResult> RunSwitchBenchmarkAsync(string cloudProvider, string cloudModel, string selectedLocalModel, string selectedVariant, string modelDirectory, int port, bool localVisionEnabled, string localVisionProjectorPath, int localVisionMaxImageEdge, Action<string>? progressReporter = null, CancellationToken cancellationToken = default(CancellationToken), SwitchBenchmarkRouteSelection? profileA = null, SwitchBenchmarkRouteSelection? profileB = null)
	{
		JsonObject configRoot = LoadJsonCached(_configPath);
		(RouteSlotDescriptor Selection1, RouteSlotDescriptor Selection2)? slotPair = (profileA is not null && profileB is not null)
			? (BuildBenchmarkProfileDescriptor(profileA, "Profile A"), BuildBenchmarkProfileDescriptor(profileB, "Profile B"))
			: ResolveBenchmarkRoutePair(configRoot, cloudProvider, cloudModel, selectedLocalModel, selectedVariant);
		if (!slotPair.HasValue || !slotPair.Value.Selection1.IsValid || !slotPair.Value.Selection2.IsValid)
		{
			return new RuntimeActionResult
			{
				IsSuccess = false,
				Status = "Switch test could not start",
				Details = "Pick two model profiles with valid route details as Profile A and Profile B."
			};
		}

		RouteSlotDescriptor slotA = slotPair.Value.Selection1;
		RouteSlotDescriptor slotB = slotPair.Value.Selection2;
		SwitchFidelityTest.ProfileSummary summaryA = DescribeFidelityProfile(configRoot, slotA);
		SwitchFidelityTest.ProfileSummary summaryB = DescribeFidelityProfile(configRoot, slotB);
		IReadOnlyList<SwitchFidelityTest.Tier> tiers = SwitchFidelityTest.PlanTiers(summaryA.Context, summaryB.Context);
		Dictionary<string, JsonArray> chats = tiers.ToDictionary(t => t.Name, t => SwitchFidelityTest.BuildChat(t.TargetTokens));
		// Tier sizes are real tokens, but the chat is built by the chars / 4 estimate, which this
		// code-heavy chat undercounts by about 1.5x (26 Nov: the "Pressure" chat came out larger than
		// both profiles). After Profile A reads the first chat, the measured ratio rebuilds the rest.
		double tokenRatio = 1.0;
		List<SwitchFidelityTest.PhaseResult> phases = new List<SwitchFidelityTest.PhaseResult>();
		bool endedOnProfileA = false;
		try
		{
			// Three loads (A, B, A again), every chat size per load.
			foreach ((string phase, RouteSlotDescriptor slot, SwitchFidelityTest.ProfileSummary summary) in new[] { ("A", slotA, summaryA), ("B", slotB, summaryB), ("A again", slotA, summaryA) })
			{
				string who = (phase == "B" ? "Profile B" : "Profile A") + " (" + summary.Label + ")";
				progressReporter?.Invoke("Switch test: loading " + who + "...");
				await StopCloudAsync();
				await StopLocalAsync();
				await WaitForPortToCloseAsync(port + 1, cancellationToken);
				// Wait for the GPU driver to reclaim VRAM from the previous engine before
				// launching the next one. Without this, a Basalt launch after a llama-server
				// stop (or vice versa) can fail with a CUDA OOM because the VRAM hasn't been
				// released yet. (12 Jan: switch benchmark failed when transitioning between
				// llama-server and Basalt profiles.)
				progressReporter?.Invoke("Switch test: waiting for VRAM to be reclaimed...");
				await WaitForVramToFreeAsync(timeoutMs: 30000);
				RuntimeActionResult launch = await LaunchRouteSlotAsync(slot, modelDirectory, port, localVisionEnabled, localVisionProjectorPath, localVisionMaxImageEdge, cancellationToken);
				if (!launch.IsSuccess)
				{
					foreach (SwitchFidelityTest.Tier tier in tiers)
					{
						phases.Add(FailedFidelityPhase(tier, phase, summary.Label, 0, "could not load the profile: " + launch.Status + ". " + launch.Details));
					}

					break;
				}

				foreach (SwitchFidelityTest.Tier tier in tiers)
				{
					string profileBReply = phases.FirstOrDefault(p => p.Tier == tier.Name && p.Phase == "B")?.Reply ?? string.Empty;
					JsonArray messages = phase == "A again"
						? SwitchFidelityTest.ReturnChat(chats[tier.Name], profileBReply)
						: SwitchFidelityTest.WithRecallQuestion(chats[tier.Name]);
					progressReporter?.Invoke("Switch test: " + who + " checking recall on the " + tier.Name + " chat (~" + tier.TargetTokens.ToString("N0", CultureInfo.InvariantCulture) + " tokens)...");
					SwitchFidelityTest.PhaseResult result = await RunFidelityPhaseAsync(port, slot, summary.Label, tier, phase, messages, tokenRatio, cancellationToken);
					phases.Add(result);
					if (phase == "A" && tokenRatio == 1.0 && result.PromptTokens is int measured && measured > 0 && result.EstimatedTokens > 0)
					{
						tokenRatio = Math.Clamp(measured / (double)result.EstimatedTokens, 0.5, 3.0);
						foreach (SwitchFidelityTest.Tier later in tiers.SkipWhile(t => t.Name != tier.Name).Skip(1))
						{
							chats[later.Name] = SwitchFidelityTest.BuildChat((int)(later.TargetTokens / tokenRatio));
						}
					}
				}

				endedOnProfileA = phase == "A again";
			}
		}
		finally
		{
			if (!endedOnProfileA)
			{
				try
				{
					await StopCloudAsync();
					await StopLocalAsync();
					await WaitForPortToCloseAsync(port + 1, CancellationToken.None);
					// Same VRAM wait as the main loop: the previous engine's VRAM may
					// not have been reclaimed yet.
					await WaitForVramToFreeAsync(timeoutMs: 30000);
					await LaunchRouteSlotAsync(slotA, modelDirectory, port, localVisionEnabled, localVisionProjectorPath, localVisionMaxImageEdge, CancellationToken.None);
				}
				catch
				{
				}
			}
		}

		(string summaryText, string details, string recommendations) = SwitchFidelityTest.BuildReport(summaryA, summaryB, tiers, phases);
		AppendSwitchFidelityLog(summaryA, summaryB, tiers, phases);
		bool completed = phases.Count == tiers.Count * 3 && phases.All(p => !p.Failed);
		bool lossless = completed && phases.All(p => p.RecalledCount == SwitchFidelityTest.Facts.Count);
		return new RuntimeActionResult
		{
			IsSuccess = completed,
			Status = !completed ? "Switch test did not complete" : (lossless ? "Switch test complete: no facts lost" : "Switch test complete: some facts were lost"),
			Details = summaryText + Environment.NewLine + Environment.NewLine + details,
			AdvancedDetails = details,
			Recommendation = recommendations
		};
	}

	private static SwitchFidelityTest.PhaseResult FailedFidelityPhase(SwitchFidelityTest.Tier tier, string phase, string profile, int estimatedTokens, string error)
		=> new SwitchFidelityTest.PhaseResult(tier.Name, phase, profile, estimatedTokens, null, SwitchFidelityTest.Facts.Select(_ => false).ToList(), SwitchFidelityTest.Facts.Select(_ => string.Empty).ToList(), Array.Empty<string>(), string.Empty, error, string.Empty);

	/// <summary>The Context, YaRN, KV and compaction settings of a test profile, which decide how much
	/// of a resent chat it keeps.</summary>
	private static SwitchFidelityTest.ProfileSummary DescribeFidelityProfile(JsonObject configRoot, RouteSlotDescriptor slot)
	{
		if (!slot.RouteType.Equals("local", StringComparison.OrdinalIgnoreCase))
		{
			JsonObject cloud = ResolveCloudProfile(configRoot, slot.CloudProvider, slot.CloudModel, string.Empty);
			int cloudContext = int.TryParse(GetString(cloud, "CloudContextWindow"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int c) && c > 0 ? c : 128000;
			return new SwitchFidelityTest.ProfileSummary(slot.DisplayLabel, cloudContext, "cloud, Context ~" + cloudContext.ToString("N0", CultureInfo.InvariantCulture) + " (provider setting or assumed)");
		}

		JsonObject local = ResolveLocalProfile(configRoot, slot.LocalModel, slot.LocalVariant);
		int context = int.TryParse(GetString(local, "OverrideContext"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) && n > 0 ? n : 131072;
		bool yarn = GetString(local, "LocalRopeScaling").Equals("yarn", StringComparison.OrdinalIgnoreCase);
		string mode = FirstNonEmpty(GetString(local, "LocalAutoCompactMode"), "port-rules");
		string compaction = mode switch
		{
			"none" => "compaction by the Client app (AI-FluxMux only at 95 %)",
			"per-profile" => "compaction by AI-FluxMux, keep " + FirstNonEmpty(GetString(local, "LocalAutoCompactKeepTurns"), "?") + " turns, pin " + FirstNonEmpty(GetString(local, "LocalAutoCompactPinUserChars"), "?") + " chars",
			_ => "compaction by AI-FluxMux Port rules"
		};
		string detail = "Context " + context.ToString("N0", CultureInfo.InvariantCulture) + (yarn ? " (YaRN)" : string.Empty)
			+ ", " + FirstNonEmpty(GetString(local, "LocalGpuOffloadMode"), "GPU offload Auto")
			+ ", KV " + FirstNonEmpty(GetString(local, "LocalKvCacheTypeK"), "f16") + "/" + FirstNonEmpty(GetString(local, "LocalKvCacheTypeV"), "f16")
			+ ", " + compaction;
		return new SwitchFidelityTest.ProfileSummary(slot.DisplayLabel, context, detail);
	}

	private async Task<SwitchFidelityTest.PhaseResult> RunFidelityPhaseAsync(int port, RouteSlotDescriptor slot, string profileLabel, SwitchFidelityTest.Tier tier, string phase, JsonArray messages, double tokenRatio, CancellationToken cancellationToken)
	{
		// The whole chat's expected size in the model's own tokens (estimate x measured ratio), so
		// "llama-server read fewer tokens than this" really means AI-FluxMux shortened it.
		int estimated = (int)(LocalRequestOverlayRouting.EstimatePromptTokens(new JsonObject { ["messages"] = messages.DeepClone() }) * tokenRatio);
		// A YaRN profile that extends into RAM can read as slowly as a few hundred tokens a second,
		// so the wait scales with the chat (about 250 tokens a second, 20 minutes at most).
		int timeoutMs = (int)Math.Clamp(120000L + estimated * 4L, 120000L, 1200000L);
		int warmupBudgetMs = Math.Max(30000, GetRouteWarmupBudgetMs(slot));
		Stopwatch elapsed = Stopwatch.StartNew();
		long logOffset = ProxyLogLength();
		FidelityTurn turn = await SendClientTurnAsync(port, slot.ProbeModelLabel, messages, 700, timeoutMs, cancellationToken);
		while (!turn.IsSuccess && IsTransientWarmupProbeFailure(turn.Details) && elapsed.ElapsedMilliseconds < warmupBudgetMs)
		{
			await Task.Delay(3000, cancellationToken);
			logOffset = ProxyLogLength();
			turn = await SendClientTurnAsync(port, slot.ProbeModelLabel, messages, 700, timeoutMs, cancellationToken);
		}

		// The gateway log is written off the request thread, so give it a moment before reading.
		await Task.Delay(800, cancellationToken);
		IReadOnlyList<string> notes = SwitchFidelityTest.ShorteningNotes(ReadProxyLogSince(logOffset));
		if (!turn.IsSuccess)
		{
			return FailedFidelityPhase(tier, phase, profileLabel, estimated, turn.Details) with { GatewayNotes = notes };
		}

		(IReadOnlyList<bool> recalled, IReadOnlyList<string> answers) = SwitchFidelityTest.Score(turn.Content);
		return new SwitchFidelityTest.PhaseResult(tier.Name, phase, profileLabel, estimated, turn.PromptTokens, recalled, answers, notes, turn.FinishReason, string.Empty, turn.Content);
	}

	private sealed record FidelityTurn(bool IsSuccess, string Content, int? PromptTokens, string FinishReason, string Details);

	/// <summary>
	/// Sends a chat to Port as a Client app does: no probe header, so the gateway applies Compact,
	/// Omit, the 95 % last resort and the session note exactly as for a real chat (it skips them for
	/// probes), and the reply is kept whole.
	/// </summary>
	private async Task<FidelityTurn> SendClientTurnAsync(int port, string model, JsonArray messages, int maxTokens, int timeoutMs, CancellationToken cancellationToken)
	{
		JsonObject payload = new JsonObject
		{
			["model"] = string.IsNullOrWhiteSpace(model) ? "local" : model,
			["stream"] = false,
			["max_tokens"] = maxTokens,
			["messages"] = messages.DeepClone()
		};
		using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/v1/chat/completions")
		{
			Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
		};
		request.Headers.ConnectionClose = true;
		try
		{
			using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			timeout.CancelAfter(timeoutMs);
			using HttpResponseMessage response = await ProbeHttpClient.SendAsync(request, timeout.Token);
			string raw = await response.Content.ReadAsStringAsync(timeout.Token);
			if (!response.IsSuccessStatusCode)
			{
				return new FidelityTurn(false, string.Empty, null, string.Empty, HttpErrorResponseFormatter.FormatHttpErrorDetail((int)response.StatusCode, response.ReasonPhrase, raw));
			}

			JsonObject? parsed = JsonNode.Parse(raw) as JsonObject;
			JsonObject? choice = parsed?["choices"]?[0] as JsonObject;
			JsonObject? message = choice?["message"] as JsonObject;
			string content = FirstNonEmpty(message?["content"]?.ToString() ?? string.Empty, message?["reasoning_content"]?.ToString() ?? string.Empty);
			return new FidelityTurn(true, content, ParseNullableInt(parsed?["usage"]?["prompt_tokens"]?.ToString()), choice?["finish_reason"]?.ToString() ?? string.Empty, string.Empty);
		}
		catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
		{
			return new FidelityTurn(false, string.Empty, null, string.Empty, "timed out after " + FormatDurationMs(timeoutMs) + " waiting for the reply");
		}
		catch (Exception ex)
		{
			return new FidelityTurn(false, string.Empty, null, string.Empty, ex.GetType().Name + ": " + ex.GetBaseException().Message);
		}
	}

	private long ProxyLogLength()
	{
		try
		{
			return new FileInfo(_proxyCloudHandshakeLogPath).Length;
		}
		catch
		{
			return 0L;
		}
	}

	private IReadOnlyList<string> ReadProxyLogSince(long offset)
	{
		try
		{
			using FileStream stream = new FileStream(_proxyCloudHandshakeLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
			// The log rotates at 20 MB; a shorter file means it started again.
			stream.Seek(offset <= stream.Length ? offset : 0L, SeekOrigin.Begin);
			using StreamReader reader = new StreamReader(stream);
			return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		}
		catch
		{
			return Array.Empty<string>();
		}
	}

	private async Task<RuntimeActionResult> LaunchRouteSlotAsync(RouteSlotDescriptor slot, string modelDirectory, int port, bool localVisionEnabled, string localVisionProjectorPath, int localVisionMaxImageEdge, CancellationToken cancellationToken)
	{
		if (slot.RouteType.Equals("local", StringComparison.OrdinalIgnoreCase))
		{
			return await LaunchLocalAsync(slot.LocalModel, slot.LocalVariant, modelDirectory, port, localVisionEnabled, localVisionProjectorPath, localVisionMaxImageEdge, cancellationToken);
		}
		return await LaunchCloudAsync(slot.CloudProvider, slot.CloudModel, cancellationToken);
	}

	private async Task StopRouteSlotAsync(RouteSlotDescriptor slot)
	{
		if (slot.RouteType.Equals("local", StringComparison.OrdinalIgnoreCase))
		{
			await StopLocalAsync();
		}
		else
		{
			await StopCloudAsync();
		}
	}

	private int GetRouteWarmupBudgetMs(RouteSlotDescriptor slot)
	{
		if (slot.RouteType.Equals("local", StringComparison.OrdinalIgnoreCase))
		{
			return GetLocalLaunchWarmupBudgetMs(slot.LocalModel, slot.LocalVariant);
		}
		return 45000;
	}

	private (RouteSlotDescriptor Selection1, RouteSlotDescriptor Selection2)? ResolveBenchmarkRoutePair(JsonObject root, string fallbackCloudProvider, string fallbackCloudModel, string fallbackLocalModel, string fallbackLocalVariant)
	{
		if (root["RouteSlots"] is JsonArray { Count: >0 } jsonArray)
		{
			List<JsonObject> list = jsonArray.OfType<JsonObject>().ToList();
			List<string> list2 = ((root["ActiveRouteSlotIds"] is JsonArray source) ? (from x in source
				select x?.ToString() into x
				where !string.IsNullOrWhiteSpace(x)
				select x).Cast<string>().ToList() : new List<string>());
			List<JsonObject> list3 = new List<JsonObject>();
			foreach (string activeId in list2)
			{
				JsonObject jsonObject = list.FirstOrDefault((JsonObject x) => string.Equals(x["slotId"]?.ToString(), activeId, StringComparison.OrdinalIgnoreCase));
				if (jsonObject != null && ParseBool(jsonObject["enabled"]?.ToString() ?? "true", fallback: true))
				{
					list3.Add(jsonObject);
				}
			}
			foreach (JsonObject item5 in list)
			{
				if (list3.Count >= 2)
				{
					break;
				}
				if (ParseBool(item5["enabled"]?.ToString() ?? "true", fallback: true) && !list3.Contains(item5))
				{
					list3.Add(item5);
				}
			}
			if (list3.Count >= 2)
			{
				RouteSlotDescriptor item = BuildRouteSlotDescriptor(list3[0], "Selection 1");
				RouteSlotDescriptor item2 = BuildRouteSlotDescriptor(list3[1], "Selection 2");
				return (item, item2);
			}
		}
		RouteSlotDescriptor item3 = new RouteSlotDescriptor("fallback-selection-1", "Selection 1", "local", string.Empty, string.Empty, fallbackLocalModel, fallbackLocalVariant, "Selection 1 (local)", FirstNonEmpty(Path.GetFileNameWithoutExtension(fallbackLocalModel), Path.GetFileName(fallbackLocalModel), fallbackLocalModel), !string.IsNullOrWhiteSpace(fallbackLocalModel));
		RouteSlotDescriptor item4 = new RouteSlotDescriptor("fallback-selection-2", "Selection 2", "cloud", fallbackCloudProvider, fallbackCloudModel, string.Empty, string.Empty, "Selection 2 (cloud)", fallbackCloudModel, !string.IsNullOrWhiteSpace(fallbackCloudProvider) && !string.IsNullOrWhiteSpace(fallbackCloudModel));
		return (item3, item4);
	}

	private static RouteSlotDescriptor BuildBenchmarkProfileDescriptor(SwitchBenchmarkRouteSelection profile, string label)
	{
		bool isLocal = profile.RouteType.Equals("Local", StringComparison.OrdinalIgnoreCase);
		bool isValid = (isLocal ? (!string.IsNullOrWhiteSpace(profile.Model)) : (!string.IsNullOrWhiteSpace(profile.Provider) && !string.IsNullOrWhiteSpace(profile.Model)));
		return new RouteSlotDescriptor("switch-" + label.ToLowerInvariant().Replace(" ", "-"), label, isLocal ? "local" : "cloud", isLocal ? string.Empty : profile.Provider, isLocal ? string.Empty : profile.Model, isLocal ? profile.Model : string.Empty, isLocal ? profile.Variant : string.Empty, profile.DisplayName, isLocal ? FirstNonEmpty(Path.GetFileNameWithoutExtension(profile.Model), Path.GetFileName(profile.Model), profile.Model) : profile.Model, isValid);
	}

	private static RouteSlotDescriptor BuildRouteSlotDescriptor(JsonObject slotNode, string defaultLabel)
	{
		string routeType = FirstNonEmpty(slotNode["routeType"]?.ToString() ?? string.Empty, "local");
		string label = FirstNonEmpty(slotNode["label"]?.ToString() ?? string.Empty, defaultLabel);
		string provider = FirstNonEmpty(slotNode["provider"]?.ToString() ?? string.Empty, string.Empty);
		string cloudModel = FirstNonEmpty(slotNode["cloudModel"]?.ToString() ?? string.Empty, string.Empty);
		string localModel = FirstNonEmpty(slotNode["localModel"]?.ToString() ?? string.Empty, string.Empty);
		string localVariant = FirstNonEmpty(slotNode["localVariant"]?.ToString() ?? string.Empty, string.Empty);
		bool isLocal = routeType.Equals("local", StringComparison.OrdinalIgnoreCase);
		bool isValid = (isLocal ? (!string.IsNullOrWhiteSpace(localModel)) : (!string.IsNullOrWhiteSpace(provider) && !string.IsNullOrWhiteSpace(cloudModel)));
		string probeModelLabel = (isLocal ? FirstNonEmpty(Path.GetFileNameWithoutExtension(localModel), Path.GetFileName(localModel), localModel) : cloudModel);
		string displayLabel = (isLocal ? (label + " (local: " + Path.GetFileName(localModel) + ")") : $"{label} (cloud: {provider} / {cloudModel})");
		return new RouteSlotDescriptor(FirstNonEmpty(slotNode["slotId"]?.ToString() ?? string.Empty, defaultLabel.ToLowerInvariant().Replace(" ", "-")), label, routeType, provider, cloudModel, localModel, localVariant, displayLabel, probeModelLabel, isValid);
	}

	private static async Task<bool> IsLlamaEndpointReadyAsync(int port, CancellationToken cancellationToken)
	{
		if (port < 1 || port > 65535)
		{
			return false;
		}
		if (!IsTcpPortOpen("127.0.0.1", port))
		{
			return false;
		}
		string[] endpoints = new string[2]
		{
			$"http://127.0.0.1:{port}/health",
			$"http://127.0.0.1:{port}/v1/models"
		};
		string[] array = endpoints;
		foreach (string endpoint in array)
		{
			try
			{
				using HttpResponseMessage response = await HttpClient.GetAsync(endpoint, cancellationToken);
				// 503 = llama-server is up but busy (no free slot). That is not "down".
				if ((response.StatusCode >= HttpStatusCode.OK && response.StatusCode < HttpStatusCode.InternalServerError)
					|| response.StatusCode == HttpStatusCode.ServiceUnavailable)
				{
					return true;
				}
			}
			catch
			{
			}
		}
		return false;
	}

	/// <summary>
	/// Checks if the model is actually ready (not just the daemon port is up).
	/// Returns false if the daemon port is up but the model is still loading (503 "Loading model").
	/// This is used by the launch monitor to wait for the model to be fully loaded before
	/// probing the public endpoint, which prevents the 503 retry storm.
	/// </summary>
	// (12/15: returns the HTTP status code (0 = no response / request failed) so the caller can
	// log WHY the ready check failed. Previously the method swallowed the status code and the
	// launch log only showed "False", which made it impossible to tell whether the model was
	// genuinely still loading (503) or the check was misreading a ready model.)
	private static async Task<(bool ready, int statusCode)> IsModelActuallyReadyAsync(int port, CancellationToken cancellationToken)
	{
		if (port < 1 || port > 65535)
		{
			return (false, 0);
		}
		if (!IsTcpPortOpen("127.0.0.1", port))
		{
			return (false, 0);
		}
		try
		{
			// Use a short timeout (5s) so the readiness check doesn't hang indefinitely if the
			// llama-server is stuck (loading the model, or wedged mid-prefill). The launch loop
			// polls this every 500ms-2s, so a 5s timeout is generous enough for a normal response
			// but short enough to detect a stuck server.
			using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			cts.CancelAfter(5000);
			using HttpResponseMessage response = await HttpClient.GetAsync($"http://127.0.0.1:{port}/v1/models", cts.Token);
			// 200 = model is ready. 503 = model is still loading.
			return (response.StatusCode == HttpStatusCode.OK, (int)response.StatusCode);
		}
		catch
		{
			return (false, 0);
		}
	}

	/// <summary>
	/// Writes a launch-monitor diagnostic line to the launch log file. This is used to
	/// diagnose hangs during model launch, since the launch monitor only updates the UI
	/// (via progressReporter) and does not otherwise write to a log.
	/// </summary>
	private void LogLaunchMonitor(string message)
	{
		_supervisor?.LogLaunchMonitor(message);
	}

	/// <summary>
	/// Writes a persistent "parked task" breadcrumb to <c>parked_tasks.log</c> in the log
	/// directory. This survives app restarts, so a user who comes back later (e.g. the next
	/// morning) to discover that the AI task they set the evening before has been parked /
	/// unloaded can find out what happened and when. The in-session diagnostic terminal also
	/// shows this (via the IdleTimeoutNotice handler), but that is in-memory only and is lost
	/// on restart — this file is the durable record.
	/// </summary>
	private void LogParkedTask(string reason, string model, string variant)
	{
		try
		{
			string when = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
			string modelLabel = string.IsNullOrWhiteSpace(model) ? "(unknown model)" : model;
			string variantLabel = string.IsNullOrWhiteSpace(variant) ? string.Empty : " (" + variant + ")";
			string line = $"[{when}] PARKED: {reason} Model: {modelLabel}{variantLabel}. The local model was unloaded to free memory; the next local chat will reload it. Your in-progress task is NOT lost — the Client app still has the full conversation. To continue, launch the model again (or send another message, which will auto-reload it).";
			lock (_proxyStateLock)
			{
				File.AppendAllText(_parkedTasksLogPath, line + Environment.NewLine);
			}
		}
		catch
		{
			// Ignore log write failures — the breadcrumb is best-effort.
		}
	}

	/// <summary>
	/// Returns the most recent parked-task breadcrumb that has NOT yet been acknowledged by the
	/// user (i.e. its timestamp is newer than the last dismissal recorded in
	/// <c>parked_tasks_ack.json</c>), or null when there is none. Used on startup to re-surface
	/// the "your model was parked" notice on screen for a user returning to a session where the
	/// model was unloaded (e.g. set a task the evening before, comes back the next morning).
	/// </summary>
	public (string Reason, string Model, string Variant, string When)? GetLastUnacknowledgedParkedTask()
	{
		try
		{
			if (!File.Exists(_parkedTasksLogPath))
			{
				return null;
			}
			// Read the last dismissal timestamp (ISO 8601) if present.
			DateTime lastAck = DateTime.MinValue;
			if (File.Exists(_parkedTasksAckPath))
			{
				try
				{
					var ackRoot = JsonNode.Parse(File.ReadAllText(_parkedTasksAckPath)) as JsonObject;
					if (DateTime.TryParse(ackRoot?["last_ack"]?.ToString() ?? string.Empty, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var parsedAck))
					{
						lastAck = parsedAck;
					}
				}
				catch
				{
					// Corrupt ack file — treat as never-acknowledged.
				}
			}

			// Scan the log from the end for the most recent PARKED line newer than lastAck.
			string[] lines = File.ReadAllLines(_parkedTasksLogPath);
			for (int i = lines.Length - 1; i >= 0; i--)
			{
				string line = lines[i];
				// Line format: [yyyy-MM-dd HH:mm:ss] PARKED: <reason> Model: <model>( <variant>). ...
				if (!line.StartsWith("[", StringComparison.Ordinal) || !line.Contains("] PARKED:", StringComparison.Ordinal))
				{
					continue;
				}
				int closeBracket = line.IndexOf(']');
				if (closeBracket < 1)
				{
					continue;
				}
				string whenText = line.Substring(1, closeBracket - 1);
				if (!DateTime.TryParse(whenText, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var when))
				{
					continue;
				}
				if (when <= lastAck)
				{
					// This and any earlier entries were already acknowledged.
					break;
				}
				// Parse reason / model / variant out of the line.
				string afterMarker = line[(closeBracket + " PARKED:".Length)..];
				string reason = afterMarker;
				string model = string.Empty;
				string variant = string.Empty;
				int modelIdx = afterMarker.IndexOf(" Model: ", StringComparison.Ordinal);
				if (modelIdx >= 0)
				{
					reason = afterMarker[..modelIdx];
					string rest = afterMarker[(modelIdx + " Model: ".Length)..];
					// rest looks like: "<model>( <variant>). The local model was unloaded..."
					int periodIdx = rest.IndexOf(". The local model was unloaded", StringComparison.Ordinal);
					string modelVariantPart = periodIdx >= 0 ? rest[..periodIdx] : rest;
					int parenIdx = modelVariantPart.IndexOf(" (", StringComparison.Ordinal);
					if (parenIdx >= 0)
					{
						model = modelVariantPart[..parenIdx];
						variant = modelVariantPart[(parenIdx + 2)..].TrimEnd(')');
					}
					else
					{
						model = modelVariantPart;
					}
				}
				return (reason.Trim(), model, variant, whenText);
			}
			return null;
		}
		catch
		{
			return null;
		}
	}

	/// <summary>
	/// Records that the user has acknowledged (dismissed) the parked-task banner "now", so the
	/// same breadcrumb does not re-surface on the next startup.
	/// </summary>
	public void MarkParkedTaskBannerDismissed()
	{
		try
		{
			string now = DateTime.Now.ToString("o", CultureInfo.InvariantCulture);
			lock (_proxyStateLock)
			{
				File.WriteAllText(_parkedTasksAckPath, new JsonObject { ["last_ack"] = now }.ToJsonString());
			}
		}
		catch
		{
			// Best-effort; a failed dismissal record just means the banner may re-appear next startup.
		}
	}

	/// <summary>
	/// Records that the user has acknowledged (dismissed) the memory-guard warning banner.
	/// This starts the <see cref="MemoryGuardWarningCooldownMinutes"/> cooldown so the banner
	/// does not re-appear while RAM stays low. The model keeps running; if RAM drops below
	/// <see cref="MemoryGuardMinAvailableRamGiB"/> the hard-stop will still fire (the warning
	/// is a heads-up, not a veto).
	/// </summary>
	public void AcknowledgeMemoryGuardWarning()
	{
		_lastMemoryGuardWarningUtc = DateTime.UtcNow;
		_memoryGuardWarningObservedUtc = DateTime.MinValue;
	}

	/// <summary>
	/// Proactively stops the local llama-server (the same path the memory guard's hard-stop
	/// uses). Exposed so the UI's "Stop model now" button on the memory-guard warning banner
	/// can let the user free up RAM on their own terms instead of waiting for the hard-stop.
	/// Returns true when a stop was performed, false when there was nothing to stop.
	/// </summary>
	public async Task<bool> StopLocalModelForMemoryGuardAsync()
	{
		if (!IsManagedLocalAlive() && !HasOrphanedLlamaServerProcess())
		{
			return false;
		}

		if (!_idleSession.TryStartUnload(TimeSpan.FromMinutes(1)))
		{
			return false;
		}

		try
		{
			await _idleLifecycle.WaitAsync().ConfigureAwait(false);
			try
			{
				if (!IsManagedLocalAlive() && !HasOrphanedLlamaServerProcess())
				{
					return true;
				}

				await StopLocalCoreAsync(preserveParkedForIdleWake: true).ConfigureAwait(false);
				_localSleepingFromIdle = true;
				_lastMemoryGuardStopUtc = DateTime.UtcNow;
				_lastMemoryGuardWarningUtc = DateTime.UtcNow;
				_memoryGuardWarningObservedUtc = DateTime.MinValue;
				LogParkedTask(
					"User-initiated stop from memory-guard warning (free RAM was low)",
					_managedLocalModel,
					_managedLocalVariant);
				IdleTimeoutNotice?.Invoke(
					"Stopped the local model at your request from the memory-guard warning. "
					+ "Free up some RAM, then launch the model again (or send a message to auto-reload it).");
				return true;
			}
			finally
			{
				_idleLifecycle.Release();
			}
		}
		finally
		{
			_idleSession.EndUnload();
		}
	}

	private static int[] BuildLocalEndpointDiscoveryCandidates(int preferredPort)
	{
		int[] obj = new int[12]
		{
			0, 11434, 8080, 8000, 7860, 5000, 3000, 1234, 1337, 4173,
			9000, 9090
		};
		obj[0] = preferredPort;
		int[] first = obj;
		IEnumerable<int> second = (from port in GetLoopbackListeningPorts()
			where port >= 1 && port <= 65535
			select port).Take(16);
		return (from port in first.Concat(second)
			where port >= 1 && port <= 65535
			select port).Distinct().ToArray();
	}

	private static IEnumerable<int> GetLoopbackListeningPorts()
	{
		try
		{
			IPGlobalProperties iPGlobalProperties = IPGlobalProperties.GetIPGlobalProperties();
			IPEndPoint[] activeTcpListeners = iPGlobalProperties.GetActiveTcpListeners();
			return (from port in (from endpoint in activeTcpListeners
					where endpoint?.Address != null
					where endpoint.Address.Equals(IPAddress.Loopback) || endpoint.Address.Equals(IPAddress.IPv6Loopback)
					where endpoint.Port >= 1024
					select endpoint.Port).Distinct()
				orderby port
				select port).ToList();
		}
		catch
		{
			return Array.Empty<int>();
		}
	}

	private static async Task<(bool Compatible, string Detail)> ProbeLocalEndpointCompatibilityAsync(int port, CancellationToken cancellationToken, int timeoutMs)
	{
		string baseUrl = $"http://127.0.0.1:{port}";
		using (CancellationTokenSource probeTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
		{
			probeTimeoutCts.CancelAfter(timeoutMs);
			try
			{
				using HttpResponseMessage healthResponse = await HttpClient.GetAsync(baseUrl + "/health", probeTimeoutCts.Token);
				int healthCode = (int)healthResponse.StatusCode;
				if (healthCode >= 500)
				{
					return (Compatible: false, Detail: $"/health returned HTTP {healthCode}");
				}
			}
			catch
			{
			}
			try
			{
				using HttpResponseMessage modelsResponse = await HttpClient.GetAsync(baseUrl + "/v1/models", probeTimeoutCts.Token);
				int modelsCode = (int)modelsResponse.StatusCode;
				string raw = await modelsResponse.Content.ReadAsStringAsync(probeTimeoutCts.Token);
				if (modelsCode < 200 || modelsCode >= 300)
				{
					return (Compatible: false, Detail: $"/v1/models returned HTTP {modelsCode}");
				}
				if (string.IsNullOrWhiteSpace(raw))
				{
					return (Compatible: false, Detail: "/v1/models returned empty response");
				}
				if (!((JsonNode.Parse(raw) as JsonObject)?["data"] is JsonArray { Count: var count }))
				{
					return (Compatible: false, Detail: "/v1/models response missing data[] payload");
				}
				return (Compatible: true, Detail: $"/v1/models responded with {count} model entry(ies)");
			}
			catch (HttpRequestException)
			{
				return (Compatible: false, Detail: "/v1/models probe failed: endpoint is not serving plain HTTP on this port");
			}
			catch (Exception ex2)
			{
				try
				{
					using HttpResponseMessage ollamaTags = await HttpClient.GetAsync(baseUrl + "/api/tags", probeTimeoutCts.Token);
					int code = (int)ollamaTags.StatusCode;
					string raw2 = await ollamaTags.Content.ReadAsStringAsync(probeTimeoutCts.Token);
					if (code >= 200 && code < 300)
					{
						int count2 = ((JsonNode.Parse(raw2) as JsonObject)?["models"] as JsonArray)?.Count ?? 0;
						return (Compatible: false, Detail: $"Detected Ollama-style endpoint (/api/tags with {count2} model entry(ies)); not directly compatible with AI-FluxMux OpenAI-style local route yet.");
					}
				}
				catch
				{
				}
				if (probeTimeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
				{
					return (Compatible: false, Detail: "Compatibility probe timed out after " + FormatDurationMs(timeoutMs));
				}
				return (Compatible: false, Detail: "/v1/models probe failed: " + ex2.GetType().Name);
			}
		}
	}

	private static async Task<bool> IsLocalEndpointReachableQuickAsync(int port, CancellationToken cancellationToken)
	{
		if (port < 1 || port > 65535)
		{
			return false;
		}
		if (!IsTcpPortOpen("127.0.0.1", port))
		{
			return false;
		}
		string[] endpoints = new string[2]
		{
			$"http://127.0.0.1:{port}/health",
			$"http://127.0.0.1:{port}/v1/models"
		};
		string[] array = endpoints;
		foreach (string endpoint in array)
		{
			try
			{
				using HttpResponseMessage response = await LocalEndpointReadinessClient.GetAsync(endpoint, cancellationToken);
				if (response.StatusCode >= HttpStatusCode.OK && response.StatusCode < HttpStatusCode.InternalServerError)
				{
					return true;
				}
			}
			catch
			{
			}
		}
		return false;
	}

	private async Task<ChatProbeResult> SendChatProbeAsync(int port, string model, JsonArray messages, int requestTimeoutMs, CancellationToken cancellationToken, int maxTokens = 256, string? forceRoute = null, JsonObject? extraFields = null)
	{
		string endpoint = $"http://127.0.0.1:{port}/v1/chat/completions";
		if (!(await IsLocalEndpointReachableQuickAsync(port, cancellationToken)))
		{
			return new ChatProbeResult
			{
				IsSuccess = false,
				LatencyMs = 0L,
				Content = string.Empty,
				Details = $"Endpoint not responding on http://127.0.0.1:{port} yet; skipped chat probe to avoid waiting for an unstarted local server."
			};
		}
		JsonObject payload = new JsonObject
		{
			["model"] = (string.IsNullOrWhiteSpace(model) ? "benchmark-model" : model),
			["stream"] = false,
			["temperature"] = 0.2,
			["max_tokens"] = Math.Clamp(maxTokens, 1, 4096),
			["messages"] = messages.DeepClone()
		};
		if (extraFields is not null)
		{
			foreach (var field in extraFields)
			{
				payload[field.Key] = field.Value?.DeepClone();
			}
		}
		using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, endpoint)
		{
			Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
		};
		request.Headers.ConnectionClose = true;
		// Mark this as a probe request so the gateway does NOT fire PrefillStartedNotice for it.
		// A probe is a tiny "Reply with the single word ready." check, not the user's real message;
		// firing the prefill notice for it would show a misleading "Reading a large conversation
		// (~59 tokens)" line at launch time, before the model is even ready to prefill the user's
		// actual (much larger) conversation.
		request.Headers.TryAddWithoutValidation(CloudEndpointValidationProbe.ProbeRequestHeader, "true");
		if (!string.IsNullOrWhiteSpace(forceRoute))
		{
			request.Headers.TryAddWithoutValidation(CloudEndpointValidationProbe.ForceRouteHeader, forceRoute.Trim());
		}
		Stopwatch sw = Stopwatch.StartNew();
		try
		{
			using CancellationTokenSource probeTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			probeTimeoutCts.CancelAfter(requestTimeoutMs);
			using HttpResponseMessage response = await ProbeHttpClient.SendAsync(request, probeTimeoutCts.Token);
			string raw = await response.Content.ReadAsStringAsync(probeTimeoutCts.Token);
			sw.Stop();
			if (!response.IsSuccessStatusCode)
			{
				return new ChatProbeResult
				{
					IsSuccess = false,
					LatencyMs = sw.ElapsedMilliseconds,
					Content = string.Empty,
					Details = HttpErrorResponseFormatter.FormatHttpErrorDetail((int)response.StatusCode, response.ReasonPhrase, raw)
				};
			}
			JsonObject parsed = JsonNode.Parse(raw) as JsonObject;
			JsonObject choice = parsed?["choices"]?[0] as JsonObject;
			JsonObject message = choice?["message"] as JsonObject;
			string content = FirstNonEmpty(message?["content"]?.ToString() ?? string.Empty, message?["reasoning_content"]?.ToString() ?? string.Empty, choice?["text"]?.ToString() ?? string.Empty, raw);
			return new ChatProbeResult
			{
				IsSuccess = true,
				LatencyMs = sw.ElapsedMilliseconds,
				Content = TruncateTail(content, 1200),
				PromptTokens = ParseNullableInt(parsed?["usage"]?["prompt_tokens"]?.ToString()),
				CompletionTokens = ParseNullableInt(parsed?["usage"]?["completion_tokens"]?.ToString()),
				PredictedPerSecond = ParseNullableDouble(parsed?["timings"]?["predicted_per_second"]?.ToString()),
				PromptPerSecond = ParseNullableDouble(parsed?["timings"]?["prompt_per_second"]?.ToString())
			};
		}
		catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
		{
			sw.Stop();
			return new ChatProbeResult
			{
				IsSuccess = false,
				LatencyMs = sw.ElapsedMilliseconds,
				Content = string.Empty,
				Details = "Probe request timed out after " + FormatDurationMs(requestTimeoutMs) + " waiting for chat completion."
			};
		}
		catch (Exception ex2)
		{
			Exception ex3 = ex2;
			sw.Stop();
			return new ChatProbeResult
			{
				IsSuccess = false,
				LatencyMs = sw.ElapsedMilliseconds,
				Content = string.Empty,
				Details = ex3.GetType().Name + ": " + ex3.GetBaseException().Message
			};
		}
	}

	private async Task<ChatProbeResult> SendEndpointValidationProbeAsync(int port, string model, CancellationToken cancellationToken)
	{
		string endpoint = $"http://127.0.0.1:{port}/v1/chat/completions";
		JsonObject payload = CloudEndpointValidationProbe.CreatePayload(model);
		using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, endpoint)
		{
			Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
		};
		request.Headers.TryAddWithoutValidation(
			CloudEndpointValidationProbe.ForceRouteHeader,
			FluxMuxGatewayRouting.Cloud);
		Stopwatch stopwatch = Stopwatch.StartNew();
		try
		{
			using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			timeoutCts.CancelAfter(TimeSpan.FromSeconds(45L));
			using HttpResponseMessage response = await ProbeHttpClient.SendAsync(request, timeoutCts.Token);
			string body = await response.Content.ReadAsStringAsync(timeoutCts.Token);
			stopwatch.Stop();
			return new ChatProbeResult
			{
				IsSuccess = response.IsSuccessStatusCode,
				LatencyMs = stopwatch.ElapsedMilliseconds,
				Details = (response.IsSuccessStatusCode ? string.Empty : HttpErrorResponseFormatter.FormatHttpErrorDetail((int)response.StatusCode, response.ReasonPhrase, body))
			};
		}
		catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
		{
			stopwatch.Stop();
			return new ChatProbeResult
			{
				IsSuccess = false,
				LatencyMs = stopwatch.ElapsedMilliseconds,
				Details = "The upstream chat probe timed out after 45 seconds."
			};
		}
		catch (Exception ex2)
		{
			Exception ex3 = ex2;
			stopwatch.Stop();
			return new ChatProbeResult
			{
				IsSuccess = false,
				LatencyMs = stopwatch.ElapsedMilliseconds,
				Details = ex3.Message
			};
		}
	}

	private async Task<ChatProbeResult> SendChatProbeWithWarmupRetryAsync(int port, string model, JsonArray messages, string phase, int warmupBudgetMs, Action<string>? progressReporter, CancellationToken cancellationToken, string? routeTypeHint = null)
	{
		int budgetMs = Math.Clamp((warmupBudgetMs <= 0) ? 90000 : warmupBudgetMs, 30000, 180000);
		bool useCloudTimeout = string.Equals(routeTypeHint, "cloud", StringComparison.OrdinalIgnoreCase) || (string.IsNullOrWhiteSpace(routeTypeHint) && string.Equals(phase, "cloud-switch", StringComparison.OrdinalIgnoreCase));
		int attemptTimeoutMs = (useCloudTimeout ? 45000 : GetContextAwareLocalRequestTimeoutMs(messages));
		int estimatedAttemptCostMs = Math.Max(1000, attemptTimeoutMs + 3000);
		int maxAttempts = (useCloudTimeout ? Math.Max(1, (int)Math.Ceiling((double)budgetMs / (double)estimatedAttemptCostMs)) : 2);
		Stopwatch probeWindowStopwatch = Stopwatch.StartNew();
		ChatProbeResult lastFailure = null;
		for (int attempt = 1; attempt <= maxAttempts; attempt++)
		{
			cancellationToken.ThrowIfCancellationRequested();
			progressReporter?.Invoke($"Switch benchmark running: {phase} probe attempt {attempt}/{maxAttempts}...");
			ChatProbeResult probe = await SendChatProbeAsync(port, model, messages, attemptTimeoutMs, cancellationToken);
			if (probe.IsSuccess)
			{
				return new ChatProbeResult
				{
					IsSuccess = true,
					LatencyMs = probe.LatencyMs,
					Content = probe.Content,
					Details = probe.Details,
					PromptTokens = probe.PromptTokens,
					CompletionTokens = probe.CompletionTokens,
					AttemptsUsed = attempt,
					ProbeWindowMs = probeWindowStopwatch.ElapsedMilliseconds
				};
			}
			lastFailure = probe;
			if (!(useCloudTimeout ? IsTransientWarmupProbeFailure(probe.Details) : IsSafeImmediateLocalProbeRetry(probe)))
			{
				progressReporter?.Invoke($"Switch benchmark running: {phase} non-retryable probe failure at attempt {attempt}/{maxAttempts}; stopping retries and surfacing provider/model guidance.");
				return new ChatProbeResult
				{
					IsSuccess = false,
					LatencyMs = probe.LatencyMs,
					Content = probe.Content,
					Details = probe.Details,
					PromptTokens = probe.PromptTokens,
					CompletionTokens = probe.CompletionTokens,
					AttemptsUsed = attempt,
					ProbeWindowMs = probeWindowStopwatch.ElapsedMilliseconds
				};
			}
			if (attempt < maxAttempts)
			{
				progressReporter?.Invoke($"Switch benchmark running: {phase} retrying after warm-up failure in {FormatDurationMs(3000)}...");
				await Task.Delay(3000, cancellationToken);
			}
		}
		if (lastFailure == null)
		{
			return new ChatProbeResult
			{
				IsSuccess = false,
				LatencyMs = 0L,
				Content = string.Empty,
				Details = phase + " probe failed before response was captured.",
				AttemptsUsed = maxAttempts,
				ProbeWindowMs = probeWindowStopwatch.ElapsedMilliseconds
			};
		}
		return new ChatProbeResult
		{
			IsSuccess = false,
			LatencyMs = lastFailure.LatencyMs,
			Content = string.Empty,
			PromptTokens = lastFailure.PromptTokens,
			CompletionTokens = lastFailure.CompletionTokens,
			Details = $"{lastFailure.Details} Warm-up retry window expired after {maxAttempts} attempts (~{FormatDurationMs((int)Math.Min(2147483647L, probeWindowStopwatch.ElapsedMilliseconds))} elapsed). For this model profile, the previous manual launch timeframe is about {FormatDurationMs(budgetMs)}; VRAM availability or other conditions may have changed.",
			AttemptsUsed = maxAttempts,
			ProbeWindowMs = probeWindowStopwatch.ElapsedMilliseconds
		};
	}

	private static int GetContextAwareLocalRequestTimeoutMs(JsonArray messages, int maxCompletionTokens = 256)
	{
		int length = messages.ToJsonString().Length;
		int estimatedTokens = Math.Max(1, length / 4);
		long value = 30000 + (long)estimatedTokens * 2L + (long)Math.Max(1, maxCompletionTokens) * 100L;
		return (int)Math.Clamp(value, 60000L, 300000L);
	}

	private static bool IsTransientWarmupProbeFailure(string details)
	{
		if (string.IsNullOrWhiteSpace(details))
		{
			return false;
		}
		// These patterns cover the common transient failure modes seen when the public
		// endpoint is still warming up after the model has loaded on the daemon port.
		// If any of these match, the readiness monitor should start and keep polling
		// until the public endpoint is ready, instead of leaving the user to manually
		// hit launch a second time.
		return details.Contains("HTTP 503", StringComparison.OrdinalIgnoreCase)
			|| details.Contains("Loading model", StringComparison.OrdinalIgnoreCase)
			|| details.Contains("still loading", StringComparison.OrdinalIgnoreCase)
			|| details.Contains("not ready for completions", StringComparison.OrdinalIgnoreCase)
			|| details.Contains("unavailable_error", StringComparison.OrdinalIgnoreCase)
			|| details.Contains("\"code\":503", StringComparison.OrdinalIgnoreCase)
			|| details.Contains("Connection refused", StringComparison.OrdinalIgnoreCase)
			|| details.Contains("actively refused", StringComparison.OrdinalIgnoreCase)
			|| details.Contains("timed out", StringComparison.OrdinalIgnoreCase)
			|| details.Contains("timeout", StringComparison.OrdinalIgnoreCase)
			|| details.Contains("request was canceled", StringComparison.OrdinalIgnoreCase)
			// .NET's TaskCanceledException (thrown when CancellationTokenSource.CancelAfter
			// fires) has the message "The operation was canceled." — this is the most common
			// failure mode when the public endpoint probe times out. The earlier check for
			// "request was canceled" did NOT match this, causing the readiness monitor to
			// not start and forcing the user to manually hit launch a second time.
			|| details.Contains("The operation was canceled", StringComparison.OrdinalIgnoreCase)
			// Generic HttpRequestException messages that indicate a transient network issue
			// (e.g., the gateway's public endpoint is not yet listening).
			|| details.Contains("An error occurred while sending the request", StringComparison.OrdinalIgnoreCase)
			|| details.Contains("HttpRequestException", StringComparison.OrdinalIgnoreCase)
			|| details.Contains("TaskCanceledException", StringComparison.OrdinalIgnoreCase)
			|| details.Contains("connection reset", StringComparison.OrdinalIgnoreCase)
			|| details.Contains("forcibly closed", StringComparison.OrdinalIgnoreCase)
			|| details.Contains("Endpoint not responding", StringComparison.OrdinalIgnoreCase);
	}

	public static bool IsTransientLocalWarmupFailure(string? details)
		=> IsTransientWarmupProbeFailure(details ?? string.Empty);

	private static bool IsSafeImmediateLocalProbeRetry(ChatProbeResult probe)
	{
		if (probe.LatencyMs > 5000 || string.IsNullOrWhiteSpace(probe.Details))
		{
			return false;
		}
		return probe.Details.Contains("HttpRequestException", StringComparison.OrdinalIgnoreCase) || probe.Details.Contains("Endpoint not responding", StringComparison.OrdinalIgnoreCase) || probe.Details.Contains("Connection refused", StringComparison.OrdinalIgnoreCase) || probe.Details.Contains("actively refused", StringComparison.OrdinalIgnoreCase) || probe.Details.Contains("connection reset", StringComparison.OrdinalIgnoreCase) || probe.Details.Contains("forcibly closed", StringComparison.OrdinalIgnoreCase) || probe.Details.Contains("HTTP 503", StringComparison.OrdinalIgnoreCase) || probe.Details.Contains("Loading model", StringComparison.OrdinalIgnoreCase);
	}

	private static bool IsCloudModelNotSupportedError(string details)
	{
		if (string.IsNullOrWhiteSpace(details))
		{
			return false;
		}
		bool looksLikeNotFound = details.Contains("HTTP 404", StringComparison.OrdinalIgnoreCase) || details.Contains("HTTP 400", StringComparison.OrdinalIgnoreCase) || details.Contains("NOT_FOUND", StringComparison.OrdinalIgnoreCase) || details.Contains("not found", StringComparison.OrdinalIgnoreCase) || details.Contains("model_not_supported", StringComparison.OrdinalIgnoreCase) || details.Contains("not supported", StringComparison.OrdinalIgnoreCase);
		bool mentionsModel = details.Contains("model", StringComparison.OrdinalIgnoreCase) || details.Contains("models/", StringComparison.OrdinalIgnoreCase) || details.Contains("generateContent", StringComparison.OrdinalIgnoreCase) || details.Contains("invalid_request_error", StringComparison.OrdinalIgnoreCase);
		return looksLikeNotFound & mentionsModel;
	}

	/// <summary>One JSON line per switch test in Logs\Switch_Context_Fidelity_Benchmarks.jsonl, with
	/// every phase's full reply, so a result can be checked by hand.</summary>
	private void AppendSwitchFidelityLog(SwitchFidelityTest.ProfileSummary profileA, SwitchFidelityTest.ProfileSummary profileB, IReadOnlyList<SwitchFidelityTest.Tier> tiers, IReadOnlyList<SwitchFidelityTest.PhaseResult> phases)
	{
		try
		{
			JsonArray phaseNodes = new JsonArray();
			foreach (SwitchFidelityTest.PhaseResult p in phases)
			{
				phaseNodes.Add(new JsonObject
				{
					["tier"] = p.Tier,
					["phase"] = p.Phase,
					["profile"] = p.Profile,
					["estimatedTokens"] = p.EstimatedTokens,
					["promptTokens"] = p.PromptTokens,
					["recalled"] = p.RecalledCount,
					["lostFacts"] = new JsonArray(SwitchFidelityTest.Facts.Where((f, i) => !p.Recalled[i]).Select(f => (JsonNode)JsonValue.Create(f.Id)!).ToArray()),
					["gatewayNotes"] = new JsonArray(p.GatewayNotes.Select(n => (JsonNode)JsonValue.Create(n)!).ToArray()),
					["finishReason"] = p.FinishReason,
					["error"] = p.Error,
					["reply"] = p.Reply
				});
			}

			JsonObject entry = new JsonObject
			{
				["timestampUtc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
				["test"] = "planted-fact switch recall",
				["profileA"] = profileA.Label + " — " + profileA.Detail,
				["profileB"] = profileB.Label + " — " + profileB.Detail,
				["tiers"] = new JsonArray(tiers.Select(t => (JsonNode)new JsonObject { ["name"] = t.Name, ["targetTokens"] = t.TargetTokens }).ToArray()),
				["phases"] = phaseNodes
			};
			File.AppendAllText(_switchBenchmarkLogPath, entry.ToJsonString() + Environment.NewLine);
		}
		catch
		{
		}
	}

	private RuntimeActionResult? TryStartManagedLlamaProcess(
		string serverPath,
		string argString,
		string modelPath,
		int localBackendPort,
		int port,
		string selectedLocalModel,
		string selectedVariant,
		JsonObject profile,
		Action<string>? progressReporter,
		out Process process)
	{
		// Derive the engine name from the server path so the progress message is
		// accurate for both Basalt and llama-server. Previously this was hardcoded
		// to "llama-server", which confused users when auto-tuning a Basalt model.
		string engineName = serverPath.Contains("basalt", StringComparison.OrdinalIgnoreCase) ? "Basalt" : "llama-server";
		progressReporter?.Invoke("AI-FluxMux is starting " + engineName);
		string serverDir = Path.GetDirectoryName(serverPath) ?? AppContext.BaseDirectory;
		process = new Process
		{
			StartInfo = new ProcessStartInfo
			{
				FileName = serverPath,
				Arguments = argString,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				UseShellExecute = false,
				CreateNoWindow = true,
				// Set the working directory to the server's folder so that:
				// - basalt.exe can find its serve/ Python module (it runs "python serve.server")
				// - llama-server can find its config files and CUDA DLLs
				WorkingDirectory = serverDir
			},
			EnableRaisingEvents = true
		};
		// For Basalt: set PYTHONPATH so the embedded Python can find the serve/ module.
		// basalt.exe is a compiled binary that invokes "python.exe serve.server", and Python
		// needs to know where to look for the serve/ module. The serve/ directory is in the
		// same folder as basalt.exe.
		if (BasaltEngineService.ResolveEngine(modelPath))
		{
			string existingPythonPath = Environment.GetEnvironmentVariable("PYTHONPATH") ?? string.Empty;
			string newPythonPath = string.IsNullOrEmpty(existingPythonPath)
				? serverDir
				: serverDir + Path.PathSeparator + existingPythonPath;
			process.StartInfo.Environment["PYTHONPATH"] = newPythonPath;
		}
		// Append the server path and args to the existing log file (created at the start of
		// LaunchLocalAsync). This way, the log file captures the launch context even if the
		// process fails to start.
		string llamaOutputLogPath = Path.Combine(_logDirectory, "llama_server_output.log");
		try
		{
			File.AppendAllText(llamaOutputLogPath,
				"Server: " + serverPath + Environment.NewLine +
				LearnedComputeBuffer.ServerBuildLabel + LearnedComputeBuffer.ServerBuild(serverPath) + Environment.NewLine +
				"Args: " + argString + Environment.NewLine +
				"Process start: " + DateTime.Now.ToString("o") + Environment.NewLine);
		}
		catch
		{
			// Best-effort; never block the launch on log writes.
		}
		process.ErrorDataReceived += delegate(object _, DataReceivedEventArgs e)
		{
			if (!string.IsNullOrWhiteSpace(e.Data))
			{
				_lastLocalStderrTail = TruncateTail((_lastLocalStderrTail + Environment.NewLine + e.Data).Trim(), 1200);
				try
				{
					File.AppendAllText(llamaOutputLogPath, "[stderr] " + e.Data + Environment.NewLine);
				}
				catch
				{
					// Best-effort; never block the launch on log writes.
				}
			}
		};
		process.OutputDataReceived += delegate(object _, DataReceivedEventArgs e)
		{
			if (!string.IsNullOrWhiteSpace(e.Data))
			{
				_lastLocalStderrTail = TruncateTail((_lastLocalStderrTail + Environment.NewLine + e.Data).Trim(), 1200);
				try
				{
					File.AppendAllText(llamaOutputLogPath, "[stdout] " + e.Data + Environment.NewLine);
				}
				catch
				{
					// Best-effort; never block the launch on log writes.
				}
			}
		};
		try
		{
			var processStartUtc = DateTime.UtcNow;
			if (!process.Start())
			{
				WriteProxyRuntimeStateForLocal(selectedLocalModel, port, localBackendPort, "failed", "Failed to start llama-server process.", GetGatewayPid());
				return new RuntimeActionResult
				{
					IsSuccess = false,
					Status = "Local launch failed",
					Details = "Failed to start llama-server process."
				};
			}
			var processStartMs = (int)(DateTime.UtcNow - processStartUtc).TotalMilliseconds;
			LogLaunchMonitor($"process start: Process.Start() took {processStartMs}ms");
			progressReporter?.Invoke($"[Launch Telemetry] Engine process started in {processStartMs}ms at {DateTime.UtcNow:HH:mm:ss.fff}");
			process.BeginOutputReadLine();
			process.BeginErrorReadLine();
			_localServerProcess = process;
			_managedLocalPort = localBackendPort;
			_managedLocalModel = selectedLocalModel;
			_managedLocalVariant = selectedVariant;
			_managedLocalLaunchFingerprint = LocalLaunchFingerprint.From(profile);
			_hasUnmanagedLocalEndpoint = false;
			_unmanagedLocalEndpointPort = -1;
			StartRamWatchdog();
			WriteLocalRuntimeState(modelPath, localBackendPort, process.Id, "launching", "Managed llama-server process started on the daemon port.");
			progressReporter?.Invoke(engineName + " loading model");
			return null;
		}
		catch (Exception ex)
		{
			WriteProxyRuntimeStateForLocal(selectedLocalModel, port, localBackendPort, "failed", ex.Message, GetGatewayPid());
			return new RuntimeActionResult
			{
				IsSuccess = false,
				Status = "Local launch failed",
				Details = "Could not start llama-server: " + ex.Message
			};
		}
	}

	private async Task SettleAfterFailedLocalStartupAsync(int daemonPort, CancellationToken cancellationToken)
	{
		await WaitForPortToCloseAsync(daemonPort, cancellationToken, LocalLaunchStartupRetry.PortWaitMs);
		bool haveBefore = LocalGpuVramSample.TryRead(out double usedBefore, out _, out double freeBefore);
		DateTime deadline = DateTime.UtcNow.AddMilliseconds(LocalLaunchStartupRetry.VramSettleMs);
		while (DateTime.UtcNow < deadline)
		{
			cancellationToken.ThrowIfCancellationRequested();
			bool haveNow = LocalGpuVramSample.TryRead(out double usedNow, out _, out double freeNow);
			if (!IsTcpPortOpen("127.0.0.1", daemonPort)
				&& LocalLaunchStartupRetry.VramLooksSettled(haveBefore, usedBefore, freeBefore, haveNow, usedNow, freeNow))
			{
				return;
			}

			await Task.Delay(LocalLaunchStartupRetry.VramPollMs, cancellationToken);
		}
	}

	private static async Task WaitForPortToCloseAsync(int port, CancellationToken cancellationToken, int timeoutMs = 5000)
	{
		if (port < 1 || port > 65535)
		{
			return;
		}
		DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
		while (DateTime.UtcNow < deadline)
		{
			cancellationToken.ThrowIfCancellationRequested();
			if (!IsTcpPortOpen("127.0.0.1", port))
			{
				break;
			}
			await Task.Delay(200, cancellationToken);
		}
	}

	private static async Task WaitForProcessExitOrKillAsync(Process process, TimeSpan timeout)
	{
		try
		{
			using CancellationTokenSource cts = new CancellationTokenSource(timeout);
			await process.WaitForExitAsync(cts.Token);
		}
		catch (OperationCanceledException)
		{
			try
			{
				if (!process.HasExited)
				{
					KillProcessTree(process);
				}
			}
			catch
			{
			}
		}
	}

	/// <summary>
	/// Waits for GPU VRAM to be freed after a local model process is killed.
	/// Killing a process doesn't immediately release GPU memory — the driver takes a
	/// moment to reclaim it. This polls nvidia-smi (or falls back to a short delay)
	/// until VRAM usage drops below a threshold, ensuring the next model has VRAM.
	/// Works symmetrically for both llama-server and Basalt.
	/// </summary>
	private static async Task WaitForVramToFreeAsync(int timeoutMs = 10000, int pollMs = 500)
	{
		DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
		// Poll nvidia-smi for free VRAM. If nvidia-smi is unavailable, fall back to a
		// fixed short delay (the driver usually reclaims VRAM within 2-3 seconds).
		bool usedNvidiaSmi = false;
		// Read total VRAM once so the threshold is GPU-aware (not hardcoded).
		double totalGiB = 0;
		try
		{
			if (LocalGpuVramSample.TryRead(out _, out double total, out _))
			{
				totalGiB = total;
			}
		}
		catch
		{
			// Best-effort; fall through to the heuristic threshold.
		}
		// Consider VRAM "freed" when at least 80% of total is free (i.e. < 20% in use).
		// This is a heuristic — the exact threshold depends on the GPU and other processes.
		// If total VRAM couldn't be read, fall back to 20 GB (works for most GPUs).
		int freeThresholdMib = totalGiB > 0 ? (int)(totalGiB * 1024 * 0.8) : 20000;
		while (DateTime.UtcNow < deadline)
		{
			try
			{
				var process = new Process
				{
					StartInfo = new ProcessStartInfo
					{
						FileName = "nvidia-smi",
						Arguments = "--query-gpu=memory.free --format=csv,noheader,nounits",
						UseShellExecute = false,
						CreateNoWindow = true,
						RedirectStandardOutput = true
					}
				};
				process.Start();
				string output = process.StandardOutput.ReadToEnd().Trim();
				process.WaitForExit(3000);
				if (int.TryParse(output.Split('\n')[0].Trim(), out int freeMib))
				{
					usedNvidiaSmi = true;
					if (freeMib >= freeThresholdMib)
					{
						return;
					}
				}
			}
			catch
			{
				// nvidia-smi unavailable — fall through to the delay fallback.
				break;
			}
			await Task.Delay(pollMs);
		}
		// Fallback: if nvidia-smi wasn't usable, wait a fixed short delay for the driver
		// to reclaim VRAM.
		if (!usedNvidiaSmi)
		{
			await Task.Delay(3000);
		}
	}

	private static RuntimeActionResult BuildBenchmarkFailureResult(string phase, string portLabel, string launchDetails, ChatProbeResult probe)
	{
		List<string> list = new List<string>();
		if (!string.IsNullOrWhiteSpace(launchDetails))
		{
			list.Add(launchDetails);
		}
		if (!string.IsNullOrWhiteSpace(probe.Details))
		{
			list.Add(probe.Details);
		}
		return new RuntimeActionResult
		{
			IsSuccess = false,
			Status = "Switch benchmark failed",
			Details = $"{phase} probe failed on {portLabel}. {string.Join(" ", list)}".Trim()
		};
	}

	private static RuntimeActionResult BuildBenchmarkFailureResult(string phase, string portLabel, RuntimeActionResult launch)
	{
		return new RuntimeActionResult
		{
			IsSuccess = false,
			Status = "Switch benchmark failed",
			Details = $"{phase} launch failed on {portLabel}. {launch.Details}".Trim()
		};
	}

	private static string FirstNonEmpty(params string[] values)
	{
		foreach (string candidate in values)
		{
			if (!string.IsNullOrWhiteSpace(candidate))
			{
				return candidate;
			}
		}
		return string.Empty;
	}

	private static int? ParseNullableInt(string? value)
	{
		int result;
		return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out result) ? new int?(result) : ((int?)null);
	}

	private static double? ParseNullableDouble(string? value)
	{
		return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double result) ? result : null;
	}

	private static bool IsTcpPortOpen(string host, int port)
	{
		try
		{
			using TcpClient tcpClient = new TcpClient();
			// Observe the connect task via Task.WaitAny (NOT task.Wait(timeout)).
			// The previous version did `task.Wait(250ms)`; when that timed out the
			// connect task was left UNOBSERVED, and disposing the TcpClient aborted
			// the in-flight connect, faulting the task with SocketException 995. The
			// GC finalizer then rethrew it as an unobserved AggregateException
			// (TaskScheduler.UnobservedTaskException), crashing the app. WaitAny
			// observes the task, so a timeout or abort can no longer surface as an
			// unobserved exception.
			Task connectTask = tcpClient.ConnectAsync(host, port);
			return Task.WaitAny(new[] { connectTask }, TimeSpan.FromMilliseconds(250L)) == 0;
		}
		catch
		{
			return false;
		}
	}

	private string ResolveLlamaServerPath()
	{
		string configuredPath = GetString(LoadJsonCached(_configPath), "LocalServerExecutablePath");
		if (!string.IsNullOrWhiteSpace(configuredPath) && File.Exists(configuredPath))
		{
			return Path.GetFullPath(configuredPath);
		}
		IReadOnlyList<InstalledLocalServerCandidate> installedLocalServerCandidates = GetInstalledLocalServerCandidates();
		if (installedLocalServerCandidates.Count > 0)
		{
			string picked = installedLocalServerCandidates[0].ExecutablePath;
			if (!string.IsNullOrWhiteSpace(configuredPath) && !string.Equals(_lastLlamaPathRepairNote, picked, StringComparison.OrdinalIgnoreCase))
			{
				// Say once which exe replaced the missing one, so a folder move is visible.
				_lastLlamaPathRepairNote = picked;
				_supervisor?.LogLaunchMonitor("llama-server path repair: configured \"" + configuredPath + "\" does not exist; using \"" + picked + "\"");
			}
			return picked;
		}
		string configDir = Path.GetDirectoryName(_configPath) ?? AppContext.BaseDirectory;
		string configParent = Directory.GetParent(configDir)?.FullName ?? configDir;
		string path = Directory.GetParent(configParent)?.FullName ?? configParent;
		return Path.Combine(path, "llama-server", "llama-server.exe");
	}

	private string? _lastLlamaPathRepairNote;

	/// <summary>
	/// llama-server.exe files one folder below the configured exe's folder and below the standard
	/// "llama-server" folder, ordered with anything under a "backup" folder last.
	///
	/// Why: on 23 Nov 2026 the in-app updater left the new build in
	/// <c>llama-server\llama-server\</c> and the old one in <c>llama-server\llama-server-backup\…</c>,
	/// while a config still pointed at <c>llama-server\llama-server.exe</c>, which no longer
	/// existed. The old search looked only at fixed paths and PATH, so local launches failed.
	/// </summary>
	internal static IReadOnlyList<string> NearbyLlamaServerCandidates(string? configuredPath, string standardDir)
	{
		var roots = new List<string>();
		if (!string.IsNullOrWhiteSpace(configuredPath))
		{
			var configuredDir = Path.GetDirectoryName(configuredPath);
			if (!string.IsNullOrWhiteSpace(configuredDir))
			{
				roots.Add(configuredDir);
			}
		}

		roots.Add(standardDir);
		var found = new List<string>();
		foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
		{
			try
			{
				if (!Directory.Exists(root))
				{
					continue;
				}

				var direct = Path.Combine(root, "llama-server.exe");
				if (File.Exists(direct))
				{
					found.Add(direct);
				}

				foreach (var sub in Directory.EnumerateDirectories(root))
				{
					var candidate = Path.Combine(sub, "llama-server.exe");
					if (File.Exists(candidate))
					{
						found.Add(candidate);
					}

					// Updater backups sit one level deeper (llama-server-backup\<stamp>\).
					if (Path.GetFileName(sub).Contains("backup", StringComparison.OrdinalIgnoreCase))
					{
						foreach (var stamped in Directory.EnumerateDirectories(sub).OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase))
						{
							var backup = Path.Combine(stamped, "llama-server.exe");
							if (File.Exists(backup))
							{
								found.Add(backup);
							}
						}
					}
				}
			}
			catch
			{
				// Unreadable folder: skip it.
			}
		}

		return found
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.OrderBy(p => p.Contains("backup", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
			.ToList();
	}

	private IReadOnlyList<InstalledLocalServerCandidate> GetInstalledLocalServerCandidates()
	{
		string configDir = Path.GetDirectoryName(_configPath) ?? AppContext.BaseDirectory;
		string configParent = Directory.GetParent(configDir)?.FullName ?? configDir;
		string path = Directory.GetParent(configParent)?.FullName ?? configParent;
		List<string> list = new List<string>
		{
			Path.Combine(path, "llama-server", "llama-server.exe"),
			Path.Combine(configDir, "llama-server.exe")
		};
		string configuredPath = GetString(LoadJsonCached(_configPath), "LocalServerExecutablePath");
		if (!string.IsNullOrWhiteSpace(configuredPath))
		{
			list.Insert(0, configuredPath);
		}
		// Self-repair after a folder change: look one level below the configured and standard
		// folders too, backups last (see NearbyLlamaServerCandidates).
		list.AddRange(NearbyLlamaServerCandidates(configuredPath, Path.Combine(path, "llama-server")));
		string[] array = new string[1] { "llama-server.exe" };
		foreach (string arguments in array)
		{
			try
			{
				string whereOutput = RunShortCommand("where", arguments);
				list.AddRange(whereOutput.Split(new char[2] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
			}
			catch
			{
			}
		}
		return (from executablePath in list.Where(File.Exists).Select(Path.GetFullPath).Distinct<string>(StringComparer.OrdinalIgnoreCase)
				.Where(IsCompatibleLocalServerExecutable)
			select new InstalledLocalServerCandidate
			{
				Name = Path.GetFileNameWithoutExtension(executablePath),
				ExecutablePath = executablePath
			}).ToArray();
	}

	private static bool IsCompatibleLocalServerExecutable(string executablePath)
	{
		if (Path.GetFileName(executablePath).Equals("llama-server.exe", StringComparison.OrdinalIgnoreCase))
		{
			return true;
		}
		try
		{
			string helpText = RunShortCommand(executablePath, "--help");
			return (SupportsArg(helpText, "--model") || SupportsArg(helpText, "-m")) && (SupportsArg(helpText, "--port") || SupportsArg(helpText, "-p"));
		}
		catch
		{
			return false;
		}
	}

	private string ResolveModelPath(string selectedLocalModel, string modelDirectory)
	{
		if (File.Exists(selectedLocalModel))
		{
			return Path.GetFullPath(selectedLocalModel);
		}
		if (string.IsNullOrWhiteSpace(modelDirectory) || !Directory.Exists(modelDirectory))
		{
			return string.Empty;
		}
		string path = Path.Combine(modelDirectory, selectedLocalModel);
		if (File.Exists(path))
		{
			return Path.GetFullPath(path);
		}
		string fileName = Path.GetFileName(selectedLocalModel);
		if (string.IsNullOrWhiteSpace(fileName))
		{
			return string.Empty;
		}
		DirectoryIndex directoryIndex = GetDirectoryIndex(modelDirectory);
		string resolvedPath = directoryIndex.GgufFiles.FirstOrDefault((string x) => string.Equals(Path.GetFileName(x), fileName, StringComparison.OrdinalIgnoreCase));
		if (resolvedPath == null)
		{
			try
			{
				resolvedPath = Directory.EnumerateFiles(modelDirectory, fileName, SearchOption.AllDirectories).FirstOrDefault();
			}
			catch
			{
			}
		}
		return (resolvedPath == null) ? string.Empty : Path.GetFullPath(resolvedPath);
	}

	/// <summary>
	/// Reads a numeric llama-server argument back off the built list, so what
	/// AI-FluxMux publishes is what llama-server was actually told.
	/// </summary>
	public static int ReadIntArg(IReadOnlyList<string> args, string name)
	{
		for (int i = 0; i + 1 < args.Count; i++)
		{
			if (args[i].Equals(name, StringComparison.Ordinal)
				&& int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
				&& parsed > 0)
			{
				return parsed;
			}
		}

		return 0;
	}

	private List<string> BuildLocalServerArgs(string modelPath, int port, JsonObject profile, string helpText, string offloadMode, bool localVisionEnabled, string localVisionProjectorPath, int localVisionMaxImageEdge, double totalVramGiB = 0, double measuredFootprintGiB = 0)
	{
		List<string> list = new List<string>
		{
			"-m",
			modelPath,
			"--port",
			port.ToString(),
			"--host",
			"127.0.0.1",
			"--cors-origins",
			"localhost"
		};
		LocalHardwareLaunchAdvice localHardwareLaunchAdvice = BuildLocalHardwareLaunchAdvice(
			modelPath,
			localVisionEnabled,
			localVisionProjectorPath,
			localVisionMaxImageEdge);
		int profileInt = GetProfileInt(profile, "OverrideContext", localHardwareLaunchAdvice.ContextSafeDefault);
		if (profileInt > 0)
		{
			list.Add("-c");
			list.Add(profileInt.ToString());
		}
		int profileInt2 = GetProfileInt(profile, "OverrideMaxTokens", ParseInt(localHardwareLaunchAdvice.MaxTokens, 4096));
		if (profileInt2 > 0)
		{
			list.Add("-n");
			list.Add(profileInt2.ToString());
		}
		double profileDouble = GetProfileDouble(profile, "LocalTemperature", 0.3);
		list.Add("--temp");
		list.Add(profileDouble.ToString(CultureInfo.InvariantCulture));
		int threadCount = ResolveThreadCount(GetString(profile, "OverrideThreads"));
		list.Add("-t");
		list.Add(threadCount.ToString());
		int profileInt3 = GetProfileInt(profile, "LocalBatchSize", ParseInt(localHardwareLaunchAdvice.BatchSize, 512));
		if (profileInt3 > 0 && SupportsArg(helpText, "-b"))
		{
			list.Add("-b");
			list.Add(profileInt3.ToString());
		}
		int profileInt4 = GetProfileInt(profile, "LocalUbatchSize", ParseInt(localHardwareLaunchAdvice.UbatchSize, 128));
		if (profileInt4 > 0 && SupportsArg(helpText, "-ub"))
		{
			list.Add("-ub");
			list.Add(profileInt4.ToString());
		}
		string localReasoning = LocalReasoningLaunchPolicy.ProcessLaunchMode();
		if (SupportsArg(helpText, "--reasoning"))
		{
			list.Add("--reasoning");
			list.Add("auto");
		}

		// Keep raw <think> text in content. Default deepseek/auto streaming split
		// can garble Qwen reasoning_content deltas (missing spaces / Invalid diff).
		if (SupportsArg(helpText, "--reasoning-format"))
		{
			list.Add("--reasoning-format");
			list.Add("none");
		}

		// Reasoning preserve: control whether the reasoning trace is preserved in the full
		// history or just the last assistant message. "Auto" uses the template default.
		// "Disabled" passes --no-reasoning-preserve to reduce context size.
		string reasoningPreserve = GetString(profile, "LocalReasoningPreserve");
		if (reasoningPreserve.Equals("Disabled", StringComparison.OrdinalIgnoreCase) && SupportsArg(helpText, "--no-reasoning-preserve"))
		{
			list.Add("--no-reasoning-preserve");
		}
		else if (reasoningPreserve.Equals("Enabled", StringComparison.OrdinalIgnoreCase) && SupportsArg(helpText, "--reasoning-preserve"))
		{
			list.Add("--reasoning-preserve");
		}

		_ = localReasoning;
		string gpuLayers = GetString(profile, "GpuLayers");
		string resolvedGpuLayers = ResolveGpuLayers(offloadMode, gpuLayers);
		if (!string.IsNullOrWhiteSpace(resolvedGpuLayers) && SupportsArg(helpText, "-ngl"))
		{
			list.Add("-ngl");
			list.Add(resolvedGpuLayers);
		}
		string flashAttention = GetString(profile, "LocalFlashAttention");
		if (SupportsArg(helpText, "-fa"))
		{
			if (flashAttention.Equals("Enabled", StringComparison.OrdinalIgnoreCase))
			{
				list.Add("-fa");
				list.Add("1");
			}
			else if (flashAttention.Equals("Disabled", StringComparison.OrdinalIgnoreCase))
			{
				list.Add("-fa");
				list.Add("0");
			}
			else if (flashAttention.Equals("Auto", StringComparison.OrdinalIgnoreCase))
			{
				list.Add("-fa");
				list.Add("auto");
			}
		}
		else if (SupportsArg(helpText, "--flash-attn"))
		{
			if (flashAttention.Equals("Enabled", StringComparison.OrdinalIgnoreCase))
			{
				list.Add("--flash-attn");
				list.Add("on");
			}
			else if (flashAttention.Equals("Disabled", StringComparison.OrdinalIgnoreCase))
			{
				list.Add("--flash-attn");
				list.Add("off");
			}
			else if (flashAttention.Equals("Auto", StringComparison.OrdinalIgnoreCase))
			{
				list.Add("--flash-attn");
				list.Add("auto");
			}
		}
		string kvCacheTypeK = GetString(profile, "LocalKvCacheTypeK");
		if (!string.IsNullOrWhiteSpace(kvCacheTypeK) && !kvCacheTypeK.Equals("Auto", StringComparison.OrdinalIgnoreCase) && SupportsArg(helpText, "-ctk"))
		{
			list.Add("-ctk");
			list.Add(kvCacheTypeK);
		}
		string kvCacheTypeV = GetString(profile, "LocalKvCacheTypeV");
		if (!string.IsNullOrWhiteSpace(kvCacheTypeV) && !kvCacheTypeV.Equals("Auto", StringComparison.OrdinalIgnoreCase) && SupportsArg(helpText, "-ctv"))
		{
			list.Add("-ctv");
			list.Add(kvCacheTypeV);
		}
		string threadsBatch = GetString(profile, "LocalThreadsBatch");
		if (!string.IsNullOrWhiteSpace(threadsBatch) && !threadsBatch.Equals("Auto", StringComparison.OrdinalIgnoreCase))
		{
			if (SupportsArg(helpText, "--threads-batch"))
			{
				list.Add("--threads-batch");
				list.Add(threadsBatch);
			}
			else if (SupportsArg(helpText, "-tb"))
			{
				list.Add("-tb");
				list.Add(threadsBatch);
			}
		}
		string chatTemplate = ResolveChatTemplate(GetString(profile, "LocalChatTemplate"), modelPath);
		if (!string.IsNullOrWhiteSpace(chatTemplate) && SupportsArg(helpText, "--chat-template"))
		{
			list.Add("--chat-template");
			list.Add(chatTemplate);
		}
		string multiUserMode = GetString(profile, "LocalMultiUserMode");
		// LocalMultiUserMode is now the parallel-slot count as a string ("1".."64"). Legacy profiles
		// stored "Enabled" (mapped to 4) or "Disabled" (1); migrate those here too so a profile that
		// was never re-saved still launches with the intended slot count.
		int parallelSlots = multiUserMode.Equals("Enabled", StringComparison.OrdinalIgnoreCase) ? 4
			: multiUserMode.Equals("Disabled", StringComparison.OrdinalIgnoreCase) ? 1
			: int.TryParse(multiUserMode, out var parsedSlots) && parsedSlots > 0 ? Math.Clamp(parsedSlots, 1, 64)
			: 1;
		string item = parallelSlots.ToString(CultureInfo.InvariantCulture);
		if (SupportsArg(helpText, "--parallel"))
		{
			list.Add("--parallel");
			list.Add(item);
		}
		else if (SupportsArg(helpText, "--n-parallel"))
		{
			list.Add("--n-parallel");
			list.Add(item);
		}
		else if (SupportsArg(helpText, "-np"))
		{
			list.Add("-np");
			list.Add(item);
		}
		if (SupportsArg(helpText, "--slots") && multiUserMode.Equals("Enabled", StringComparison.OrdinalIgnoreCase))
		{
			list.Add("--slots");
		}
		// Slots are enabled by default. We no longer add --no-slots, so the /slots endpoint
		// is always available for the context gauge to read exact token counts.
		string warmup = GetString(profile, "LocalWarmup");
		if (warmup.Equals("Enabled", StringComparison.OrdinalIgnoreCase) && SupportsArg(helpText, "--warmup"))
		{
			list.Add("--warmup");
		}
		string contextShift = GetString(profile, "LocalContextShift");
		if (contextShift.Equals("Enabled", StringComparison.OrdinalIgnoreCase) && SupportsArg(helpText, "--ctx-shift"))
		{
			list.Add("--ctx-shift");
		}
		string noWebUi = GetString(profile, "LocalNoWebUi");
		// Web UI is enabled by default. Only disable it if explicitly set to "Enabled".
		bool disableWebUi = noWebUi.Equals("Enabled", StringComparison.OrdinalIgnoreCase);
		if (disableWebUi && SupportsArg(helpText, "--no-webui"))
		{
			list.Add("--no-webui");
		}
		else if (disableWebUi && SupportsArg(helpText, "--no-ui"))
		{
			list.Add("--no-ui");
		}
		bool drafterLaunched = false;
		string specType = GetString(profile, "LocalSpecType");
		if (string.IsNullOrWhiteSpace(specType) || specType.Equals("Auto", StringComparison.OrdinalIgnoreCase))
		{
			specType = !SupportsArg(helpText, "--spec-type") ? "Disabled" : localHardwareLaunchAdvice.SpecType;
		}
		specType = NormalizeLlamaSpecType(specType);
		specType = CoerceSpecTypeToServerAllowList(specType, helpText);
		if (!string.IsNullOrWhiteSpace(specType) && !specType.Equals("Disabled", StringComparison.OrdinalIgnoreCase) && SupportsArg(helpText, "--spec-type"))
		{
			list.Add("--spec-type");
			list.Add(specType);
			// A draft-model type (DSpark, EAGLE3, ...) runs the drafter found beside the model, on the
			// graphics card unless the profile is CPU only (28 Nov).
			bool needsDrafter = specType.StartsWith("draft-", StringComparison.OrdinalIgnoreCase)
				&& !specType.Equals("draft-mtp", StringComparison.OrdinalIgnoreCase);
			if (needsDrafter && !string.IsNullOrWhiteSpace(localHardwareLaunchAdvice.DrafterPath)
				&& specType.Equals(localHardwareLaunchAdvice.DrafterSpecType, StringComparison.OrdinalIgnoreCase)
				&& SupportsArg(helpText, "--model-draft"))
			{
				list.Add("--model-draft");
				list.Add(localHardwareLaunchAdvice.DrafterPath);
				drafterLaunched = true;
				if (!offloadMode.Equals("CPU only", StringComparison.OrdinalIgnoreCase) && SupportsArg(helpText, "--n-gpu-layers-draft"))
				{
					list.Add("--n-gpu-layers-draft");
					list.Add("999");
				}
			}
			else if (needsDrafter)
			{
				// No matching drafter beside the model: drop the type rather than fail the launch.
				LogLaunchMonitor("speculative type " + specType + " needs a drafter beside the model and none was found; launching without it");
				list.RemoveRange(list.Count - 2, 2);
				specType = "Disabled";
			}
			if (specType.StartsWith("draft-", StringComparison.OrdinalIgnoreCase))
			{
				string rawDraftNMax = GetString(profile, "LocalSpecDraftNMax");
				string displayDraftNMax = string.IsNullOrWhiteSpace(rawDraftNMax) ? "(unset)" : rawDraftNMax;
				int profileInt5 = GetProfileInt(profile, "LocalSpecDraftNMax", 2);
				if (profileInt5 > 0 && SupportsArg(helpText, "--spec-draft-n-max"))
				{
					list.Add("--spec-draft-n-max");
					list.Add(profileInt5.ToString());
					LogLaunchMonitor($"spec-draft-n-max: passing {profileInt5} to {specType} (profile value: {displayDraftNMax})");
				}
				else
				{
					LogLaunchMonitor($"spec-draft-n-max: NOT passing (profile value: {displayDraftNMax}, parsed: {profileInt5}, server supports arg: {SupportsArg(helpText, "--spec-draft-n-max")})");
				}
			}
			else if (specType.StartsWith("ngram", StringComparison.OrdinalIgnoreCase) && SupportsArg(helpText, "--spec-n-max"))
			{
				list.Add("--spec-n-max");
				list.Add("3");
			}
		}
		if (localVisionEnabled)
		{
			string visionProjectorPath = ResolveVisionProjectorPath(localVisionProjectorPath, modelPath, null);
			if (!string.IsNullOrWhiteSpace(visionProjectorPath) && (SupportsArg(helpText, "--mmproj") || SupportsArg(helpText, "-mm")))
			{
				list.Add("--mmproj");
				list.Add(visionProjectorPath);
			}
			if (GetProfileInt(profile, "LocalImageMaxTokens", 0) <= 0)
			{
				int maxEdge = Math.Clamp(localVisionMaxImageEdge, 256, 4096);
				profile["LocalImageMaxTokens"] = Math.Max(2048, maxEdge).ToString(CultureInfo.InvariantCulture);
			}
		}
		int profileInt6 = GetProfileInt(profile, "LocalTopK", 0);
		if (profileInt6 > 0 && SupportsArg(helpText, "--top-k"))
		{
			list.Add("--top-k");
			list.Add(profileInt6.ToString());
		}
		double profileDouble2 = GetProfileDouble(profile, "LocalTopP", 0.0);
		if (profileDouble2 > 0.0 && profileDouble2 < 1.0 && SupportsArg(helpText, "--top-p"))
		{
			list.Add("--top-p");
			list.Add(profileDouble2.ToString(CultureInfo.InvariantCulture));
		}
		// min-p is sent whenever the profile sets an explicit number, including 0. llama-server's
		// own default is 0.05, and Qwen recommends 0, so "0" must reach the server rather than be
		// read as "unset". A non-numeric value ("Server default") leaves the flag off.
		double profileDouble3 = GetProfileDouble(profile, "LocalMinP", -1.0);
		if (profileDouble3 >= 0.0 && profileDouble3 < 1.0 && SupportsArg(helpText, "--min-p"))
		{
			list.Add("--min-p");
			list.Add(profileDouble3.ToString(CultureInfo.InvariantCulture));
		}
		double profileDouble4 = GetProfileDouble(profile, "LocalRepeatPenalty", 0.0);
		if (profileDouble4 > 0.0 && SupportsArg(helpText, "--repeat-penalty"))
		{
			list.Add("--repeat-penalty");
			list.Add(profileDouble4.ToString(CultureInfo.InvariantCulture));
		}
		double profileDouble5 = GetProfileDouble(profile, "LocalPresencePenalty", 0.0);
		if (profileDouble5 != 0.0 && SupportsArg(helpText, "--presence-penalty"))
		{
			list.Add("--presence-penalty");
			list.Add(profileDouble5.ToString(CultureInfo.InvariantCulture));
		}
		double profileDouble6 = GetProfileDouble(profile, "LocalFrequencyPenalty", 0.0);
		if (profileDouble6 != 0.0 && SupportsArg(helpText, "--frequency-penalty"))
		{
			list.Add("--frequency-penalty");
			list.Add(profileDouble6.ToString(CultureInfo.InvariantCulture));
		}
		int profileInt7 = GetProfileInt(profile, "LocalRepeatLastN", 0);
		if (profileInt7 > 0 && SupportsArg(helpText, "--repeat-last-n"))
		{
			list.Add("--repeat-last-n");
			list.Add(profileInt7.ToString());
		}
		string reasoningEffort = GetString(profile, "LocalReasoningEffort");
		if (!string.IsNullOrWhiteSpace(reasoningEffort) && !reasoningEffort.Equals("Auto", StringComparison.OrdinalIgnoreCase) && SupportsArg(helpText, "--reasoning-effort"))
		{
			list.Add("--reasoning-effort");
			list.Add(reasoningEffort);
		}
		// Not GetProfileInt: that treats 0 as "unset", but a budget of 0 (no thinking) is a real
		// choice in the profile editor. Negative or non-numeric ("Unlimited") leaves the flag off.
		int profileInt8 = int.TryParse(GetString(profile, "LocalReasoningBudget"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int reasoningBudget)
			? reasoningBudget
			: -1;
		if (profileInt8 >= 0 && SupportsArg(helpText, "--reasoning-budget"))
		{
			list.Add("--reasoning-budget");
			list.Add(profileInt8.ToString());
		}
		string cachePrompt = GetString(profile, "LocalCachePrompt");
		if (cachePrompt.Equals("Disabled", StringComparison.OrdinalIgnoreCase) && SupportsArg(helpText, "--no-cache-prompt"))
		{
			list.Add("--no-cache-prompt");
		}
		// Derive the optimal cache strategy from the model's attributes (vision, MTP)
		// and VRAM headroom. An explicit user choice (LocalCacheStrategy != Auto) wins;
		// otherwise the advisor picks Full (chunk-based reuse) for text models and
		// PrefixCheckpoints (exact-prefix + --ctx-checkpoints) for vision/MTP models.
		// This keeps the same hardware optimal across different models, and lets a
		// future llama-server build that supports cache-reuse with vision be adopted
		// by simply flipping the strategy (see LocalCacheStrategyAdvisor).
		var cacheDecision = LocalCacheStrategyAdvisor.Derive(profile, localVisionEnabled, totalVramGiB, measuredFootprintGiB);
		int profileInt9 = cacheDecision.CacheReuse;
		if (profileInt9 > 0 && SupportsArg(helpText, "--cache-reuse"))
		{
			list.Add("--cache-reuse");
			list.Add(profileInt9.ToString());
		}
		string cacheRam = GetString(profile, "LocalCacheRam");
		if (cacheRam.Equals("Disabled", StringComparison.OrdinalIgnoreCase) || cacheRam.Equals("0", StringComparison.OrdinalIgnoreCase))
		{
			if (SupportsArg(helpText, "--cache-ram"))
			{
				list.Add("--cache-ram");
				list.Add("0");
			}
		}
		else if (cacheRam.Equals("Unlimited", StringComparison.OrdinalIgnoreCase) || cacheRam.Equals("-1", StringComparison.OrdinalIgnoreCase))
		{
			// "Unlimited" used to mean --cache-ram -1 (truly unbounded), which lets llama-server's
			// RAM KV cache creep up to tens of GB and OOM the machine. Cap it instead at a safe
			// fraction of total physical RAM so the server can still use plenty of RAM for the
			// overflow context, but can never consume the whole machine. The cap is the larger of
			// 16 GB (a sensible floor for small-RAM machines) and 60% of total RAM.
			//
			// IMPORTANT: --cache-ram expects MiB, not GB. The value is computed in GB for
			// readability, then converted to MiB by multiplying by 1024.
			double totalRamGb = localHardwareLaunchAdvice.TotalRamGb;
			int cappedRamGb = (int)Math.Max(16.0, totalRamGb * 0.60);
			int cappedRamMib = cappedRamGb * 1024;
			if (SupportsArg(helpText, "--cache-ram"))
			{
				list.Add("--cache-ram");
				list.Add(cappedRamMib.ToString(CultureInfo.InvariantCulture));
			}
		}
		else
		{
			int profileInt10 = GetProfileInt(profile, "LocalCacheRam", 0);
			if (profileInt10 > 0 && SupportsArg(helpText, "--cache-ram"))
			{
				list.Add("--cache-ram");
				list.Add(profileInt10.ToString());
			}
		}
		int profileInt11 = GetProfileInt(profile, "LocalTimeout", 0);
		if (profileInt11 > 0 && SupportsArg(helpText, "--timeout"))
		{
			list.Add("--timeout");
			list.Add(profileInt11.ToString());
		}
		int profileInt12 = GetProfileInt(profile, "LocalThreadsHttp", 0);
		if (profileInt12 > 0 && SupportsArg(helpText, "--threads-http"))
		{
			list.Add("--threads-http");
			list.Add(profileInt12.ToString());
		}
		string metrics = GetString(profile, "LocalMetrics");
		if (metrics.Equals("Enabled", StringComparison.OrdinalIgnoreCase) && SupportsArg(helpText, "--metrics"))
		{
			list.Add("--metrics");
		}
		string ropeScaling = GetString(profile, "LocalRopeScaling");
		if (!string.IsNullOrWhiteSpace(ropeScaling) && !ropeScaling.Equals("Auto", StringComparison.OrdinalIgnoreCase) && SupportsArg(helpText, "--rope-scaling"))
		{
			list.Add("--rope-scaling");
			list.Add(ropeScaling);
		}
		double profileDouble7 = GetProfileDouble(profile, "LocalRopeScale", 0.0);
		if (profileDouble7 > 0.0 && SupportsArg(helpText, "--rope-scale"))
		{
			list.Add("--rope-scale");
			list.Add(profileDouble7.ToString(CultureInfo.InvariantCulture));
		}
		string loadMode = GetString(profile, "LocalLoadMode");
		if (!string.IsNullOrWhiteSpace(loadMode) && !loadMode.Equals("Auto", StringComparison.OrdinalIgnoreCase) && SupportsArg(helpText, "--load-mode"))
		{
			list.Add("--load-mode");
			list.Add(loadMode);
		}
		string fit = GetString(profile, "LocalFit");
		LocalFitLaunchArgs.Append(list, fit, helpText);
		int profileInt14 = GetProfileInt(profile, "LocalNCpuMoE", 0);
		if (profileInt14 > 0 && SupportsArg(helpText, "--n-cpu-moe"))
		{
			list.Add("--n-cpu-moe");
			list.Add(profileInt14.ToString());
		}
		string loraPath = GetString(profile, "LocalLoraPath");
		if (!string.IsNullOrWhiteSpace(loraPath) && SupportsArg(helpText, "--lora"))
		{
			list.Add("--lora");
			list.Add(loraPath);
		}
		string specDraftKvK = GetString(profile, "LocalSpecDraftKvK");
		string specDraftKvV = GetString(profile, "LocalSpecDraftKvV");
		// A drafter keeps the model's cache type unless set (28 Nov): llama-server's draft default is
		// f16, which doubled DSpark's cache against the model's q8_0 and is not what the wizard sized.
		if (drafterLaunched && (string.IsNullOrWhiteSpace(specDraftKvK) || specDraftKvK.Equals("Auto", StringComparison.OrdinalIgnoreCase)))
		{
			specDraftKvK = kvCacheTypeK;
		}
		if (drafterLaunched && (string.IsNullOrWhiteSpace(specDraftKvV) || specDraftKvV.Equals("Auto", StringComparison.OrdinalIgnoreCase)))
		{
			specDraftKvV = kvCacheTypeV;
		}
		if (!string.IsNullOrWhiteSpace(specDraftKvK) && !specDraftKvK.Equals("Auto", StringComparison.OrdinalIgnoreCase) && SupportsArg(helpText, "--spec-draft-type-k"))
		{
			list.Add("--spec-draft-type-k");
			list.Add(specDraftKvK);
		}
		if (!string.IsNullOrWhiteSpace(specDraftKvV) && !specDraftKvV.Equals("Auto", StringComparison.OrdinalIgnoreCase) && SupportsArg(helpText, "--spec-draft-type-v"))
		{
			list.Add("--spec-draft-type-v");
			list.Add(specDraftKvV);
		}
		int profileInt15 = GetProfileInt(profile, "LocalImageMinTokens", 0);
		if (profileInt15 > 0 && SupportsArg(helpText, "--image-min-tokens"))
		{
			list.Add("--image-min-tokens");
			list.Add(profileInt15.ToString());
		}
		int profileInt16 = GetProfileInt(profile, "LocalImageMaxTokens", 0);
		if (profileInt16 > 0 && SupportsArg(helpText, "--image-max-tokens"))
		{
			list.Add("--image-max-tokens");
			list.Add(profileInt16.ToString());
		}
		int profileInt17 = cacheDecision.CtxCheckpoints;
		if (profileInt17 > 0 && SupportsArg(helpText, "--ctx-checkpoints"))
		{
			list.Add("--ctx-checkpoints");
			list.Add(profileInt17.ToString());
		}
		string swaFull = GetString(profile, "LocalSwaFull");
		if (swaFull.Equals("Enabled", StringComparison.OrdinalIgnoreCase) && SupportsArg(helpText, "--swa-full"))
		{
			list.Add("--swa-full");
		}
		string cpuMask = GetString(profile, "LocalCpuMask");
		if (!string.IsNullOrWhiteSpace(cpuMask) && !cpuMask.Equals("Auto", StringComparison.OrdinalIgnoreCase) && SupportsArg(helpText, "--cpu-mask"))
		{
			list.Add("--cpu-mask");
			list.Add(cpuMask);
		}
		string cpuRange = GetString(profile, "LocalCpuRange");
		if (!string.IsNullOrWhiteSpace(cpuRange) && !cpuRange.Equals("Auto", StringComparison.OrdinalIgnoreCase) && SupportsArg(helpText, "--cpu-range"))
		{
			list.Add("--cpu-range");
			list.Add(cpuRange);
		}
		int profileInt18 = GetProfileInt(profile, "LocalPrio", -1);
		if (profileInt18 >= 0 && profileInt18 <= 3 && SupportsArg(helpText, "--prio"))
		{
			list.Add("--prio");
			list.Add(profileInt18.ToString());
		}
		string chatParser = GetString(profile, "LocalChatParser");
		string jinja = GetString(profile, "LocalJinja");

		// Heuristic capability detection (29 Nov): derive tool-calling / reasoning / vision from the
		// model's own GGUF header (architecture + tokenizer.chat_template) and filename, instead of
		// relying only on hardcoded family names. The template is read in memory only (never to disk),
		// so the live media_marker / raw chat_template can't self-poison the running server.
		//
		// The result is used as an ADDITIVE signal for --jinja: the previous name-based condition is
		// kept (OR'd in) so the known models (Qwen 3.x, Inkling 2) can never regress, while an
		// unrecognized model whose template declares tool calling still gets --jinja. When the
		// heuristic falls back to safe defaults (or flags a missing tool-call marker) it raises a
		// diagnostics warning that the heuristics may need updating.
		ModelCapabilityProfile capability = DetectModelCapability(modelPath);
		if (!string.IsNullOrWhiteSpace(capability.DiagnosticsNote))
		{
			CapabilityHeuristicWarning?.Invoke(capability.DiagnosticsNote);
		}

		bool jinjaFromName = IsQwen3Family(modelPath)
			|| chatParser.Equals("Jinja", StringComparison.OrdinalIgnoreCase)
			|| jinja.Equals("Enabled", StringComparison.OrdinalIgnoreCase);
		bool jinjaFromHeuristic = capability.SupportsToolCalls;
		if ((chatParser.Equals("No Jinja", StringComparison.OrdinalIgnoreCase) || jinja.Equals("Disabled", StringComparison.OrdinalIgnoreCase)) && SupportsArg(helpText, "--no-jinja"))
		{
			// An explicit user "No Jinja" / "Disabled" choice always wins over the heuristic.
			list.Add("--no-jinja");
		}
		else if (SupportsArg(helpText, "--jinja") && (jinjaFromName || jinjaFromHeuristic))
		{
			list.Add("--jinja");
		}
		if (chatParser.Equals("Skip parsing", StringComparison.OrdinalIgnoreCase) && SupportsArg(helpText, "--skip-chat-parsing"))
		{
			list.Add("--skip-chat-parsing");
		}
		string chatTemplateKwargs = GetString(profile, "LocalChatTemplateKwargs");
		if (!string.IsNullOrWhiteSpace(chatTemplateKwargs) && SupportsArg(helpText, "--chat-template-kwargs"))
		{
			list.Add("--chat-template-kwargs");
			list.Add(chatTemplateKwargs);
		}
		return list;
	}

	private static string ResolveGpuLayers(string offloadMode, string gpuLayers)
	{
		if (offloadMode.Equals("CPU only", StringComparison.OrdinalIgnoreCase))
		{
			return "0";
		}
		if (offloadMode.Equals("GPU only", StringComparison.OrdinalIgnoreCase))
		{
			return "999";
		}
		if (int.TryParse(gpuLayers, out var result) && result >= 0)
		{
			return result.ToString();
		}
		if (offloadMode.Equals("GPU + CPU", StringComparison.OrdinalIgnoreCase))
		{
			return string.Empty;
		}
		return string.Empty;
	}

	private static string NormalizeOffloadMode(string value)
	{
		if (string.IsNullOrWhiteSpace(value))
		{
			return "Auto";
		}
		string normalized = value.Trim();
		if (normalized.Equals("none", StringComparison.OrdinalIgnoreCase) || normalized.Equals("cpu only", StringComparison.OrdinalIgnoreCase))
		{
			return "CPU only";
		}
		if (normalized.Equals("balanced", StringComparison.OrdinalIgnoreCase) || normalized.Equals("gpu + cpu", StringComparison.OrdinalIgnoreCase) || normalized.Equals("hybrid", StringComparison.OrdinalIgnoreCase))
		{
			return "GPU + CPU";
		}
		if (normalized.Equals("full", StringComparison.OrdinalIgnoreCase) || normalized.Equals("gpu only", StringComparison.OrdinalIgnoreCase))
		{
			return "GPU only";
		}
		return "Auto";
	}

	private static int ResolveThreadCount(string overrideThreads)
	{
		if (int.TryParse(overrideThreads, out var result) && result > 0)
		{
			return result;
		}
		int processorCount = Environment.ProcessorCount;
		return Math.Max(4, processorCount / 2);
	}

	public static bool IsQwen38Model(string modelPathOrFile)
	{
		// File-derived: the Qwen 3.8 GGUF declares architecture "qwen35" (a hybrid linear-attention
		// model with state-space layers). Match on the architecture, not the file name.
		var info = GgufFileRole.Read(modelPathOrFile);
		return info is not null && info.Architecture.Contains("qwen3", StringComparison.OrdinalIgnoreCase);
	}

	public static bool IsQwen3Family(string modelPathOrFile)
	{
		// File-derived: any Qwen 3.x GGUF declares an architecture starting with "qwen3".
		var info = GgufFileRole.Read(modelPathOrFile);
		return info is not null && info.Architecture.Contains("qwen3", StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>
	/// Runs the heuristic capability detection for <paramref name="modelPath"/>, reading the model's
	/// GGUF header (architecture + tokenizer.chat_template) from the cached shape. The chat template
	/// is inspected in memory only and is never written to disk, so the live media_marker / raw
	/// template can't self-poison the running llama-server session.
	///
	/// Best-effort: when the file can't be read (or has no template), the heuristic returns a safe
	/// fallback profile whose <see cref="ModelCapabilityProfile.DiagnosticsNote"/> explains that the
	/// heuristics may need updating.
	/// </summary>
	private ModelCapabilityProfile DetectModelCapability(string modelPath)
	{
		string architecture = string.Empty;
		string chatTemplate = string.Empty;
		GgufModelShape? shape = TryReadGgufModelShape(modelPath);
		if (shape is not null)
		{
			architecture = shape.Architecture;
			chatTemplate = shape.ChatTemplate;
		}

		return ModelCapabilityHeuristic.Detect(modelPath, architecture, chatTemplate);
	}

	/// <summary>
	/// Public entry point for the heuristic capability detection, usable by other services (e.g. the
	/// Environment-tab capability table). Reads the model's GGUF header (architecture +
	/// tokenizer.chat_template) in memory only and returns the detected capability profile. The raw
	/// template is never written to disk, so the live media_marker can't self-poison the server.
	/// Best-effort: returns a safe fallback profile when the file can't be read.
	/// </summary>
	public static ModelCapabilityProfile DetectModelCapabilities(string modelPath)
	{
		string architecture = string.Empty;
		string chatTemplate = string.Empty;
		GgufModelShape? shape = TryReadGgufModelShape(modelPath);
		if (shape is not null)
		{
			architecture = shape.Architecture;
			chatTemplate = shape.ChatTemplate;
		}

		return ModelCapabilityHeuristic.Detect(modelPath, architecture, chatTemplate);
	}

	public static string RecommendStoredChatTemplate(string modelPathOrFile)
	{
		// File-derived: the chat template comes from the GGUF's architecture, not the file name.
		var info = GgufFileRole.Read(modelPathOrFile);
		if (info is null || string.IsNullOrWhiteSpace(info.Architecture))
		{
			return "Auto";
		}
		var arch = info.Architecture.ToLowerInvariant();
		// If the GGUF header has a chat template, let the model use its own built-in template.
		// This is the heuristic-correct approach: the template is the authoritative signal.
		// Only fall back to a named template when the header has no template.
		var shape = TryReadGgufModelShape(modelPathOrFile);
		if (shape is not null && !string.IsNullOrWhiteSpace(shape.ChatTemplate))
		{
			return "Auto";
		}
		if (arch.Contains("qwen3", StringComparison.Ordinal))
		{
			return "Auto";
		}
		if (arch.Contains("qwen", StringComparison.Ordinal))
		{
			return "qwen";
		}
		if (arch.Contains("llama", StringComparison.Ordinal))
		{
			return "llama3";
		}
		if (arch.Contains("mistral", StringComparison.Ordinal))
		{
			return "mistral";
		}
		if (arch.Contains("deepseek", StringComparison.Ordinal))
		{
			return "deepseek";
		}
		return "Auto";
	}

	public static string SanitizeStoredChatTemplate(string? configured, string modelPathOrFile)
	{
		string normalized = (configured ?? string.Empty).Trim();
		if (string.IsNullOrWhiteSpace(normalized) || normalized.Equals("Auto", StringComparison.OrdinalIgnoreCase))
		{
			return string.IsNullOrWhiteSpace(normalized) ? RecommendStoredChatTemplate(modelPathOrFile) : "Auto";
		}
		if (normalized.Equals("qwen", StringComparison.OrdinalIgnoreCase) && IsQwen3Family(modelPathOrFile))
		{
			return "Auto";
		}
		return normalized;
	}

	private static string ResolveChatTemplate(string configuredTemplate, string modelPath)
	{
		// File-derived: the chat template comes from the GGUF's architecture, not the file name.
		var info = GgufFileRole.Read(modelPath);
		var arch = info?.Architecture.ToLowerInvariant() ?? string.Empty;
		string configured = (configuredTemplate ?? string.Empty).Trim();
		// If the GGUF header has a chat template, let the model use its own built-in template.
		// This is the heuristic-correct approach: the template is the authoritative signal.
		// Only fall back to a named template when the header has no template.
		var shape = TryReadGgufModelShape(modelPath);
		if (shape is not null && !string.IsNullOrWhiteSpace(shape.ChatTemplate))
		{
			return string.Empty;
		}
		if (!string.IsNullOrWhiteSpace(configured) && !configured.Equals("Auto", StringComparison.OrdinalIgnoreCase))
		{
			return configured;
		}
		if (arch.Contains("qwen", StringComparison.Ordinal))
		{
			return "qwen";
		}
		if (arch.Contains("gemma", StringComparison.Ordinal))
		{
			return "gemma";
		}
		return string.Empty;
	}

	public LocalVisionRecommendation RecommendVisionForModel(string modelPath, string modelDirectory = "")
	{
		IReadOnlyList<string> readOnlyList = ListRelevantVisionProjectors(modelPath, modelDirectory);
		string projectorPath = (readOnlyList.Count > 0) ? readOnlyList[0] : string.Empty;
		bool looksLikeVision = LooksLikeVisionModelName(modelPath);
		if (!string.IsNullOrWhiteSpace(projectorPath))
		{
			return new LocalVisionRecommendation(Enabled: true, projectorPath, "A matching projector file was found for this model, so images can be on for this profile. Make a copy and turn Images off if you only want text (saves graphics memory).");
		}
		if (looksLikeVision)
		{
			return new LocalVisionRecommendation(Enabled: false, string.Empty, "The filename looks like a vision model, but no matching projector (mmproj) was found in the models folder. Leave Images off until a matching file is next to this local model or in the same family folder.");
		}
		return new LocalVisionRecommendation(Enabled: false, string.Empty, "This looks like a text model. Images stay off so other profiles are not slowed down. Only projectors that appear to belong to this local model are listed below.");
	}

	public IReadOnlyList<string> ListRelevantVisionProjectors(string modelPath, string modelDirectory)
	{
		List<(string, int)> list = new List<(string, int)>();
		if (string.IsNullOrWhiteSpace(modelPath) && string.IsNullOrWhiteSpace(modelDirectory))
		{
			return Array.Empty<string>();
		}
		string modelFull = null;
		try
		{
			if (!string.IsNullOrWhiteSpace(modelPath) && File.Exists(modelPath))
			{
				modelFull = Path.GetFullPath(modelPath);
			}
		}
		catch
		{
		}
		string modelDir = string.Empty;
		if (modelFull != null)
		{
			modelDir = Path.GetDirectoryName(modelFull) ?? string.Empty;
		}
		List<string> searchRoots = new List<string>();
		AddRoot(modelDir);
		AddRoot(modelDirectory);
		List<string> list2 = new List<string>();
		foreach (string item in searchRoots)
		{
			try
			{
				list2.AddRange(Directory.EnumerateFiles(item, "*mmproj*", SearchOption.AllDirectories));
				list2.AddRange(Directory.EnumerateFiles(item, "*.mmproj", SearchOption.AllDirectories));
			}
			catch
			{
			}
		}
		HashSet<string> modelTokens = DistinctiveModelTokens(modelFull ?? modelPath);
		foreach (string item2 in (from path in list2.Select(delegate(string path)
			{
				try
				{
					return Path.GetFullPath(path);
				}
				catch
				{
					return string.Empty;
				}
			})
			where !string.IsNullOrWhiteSpace(path)
			select path).Distinct<string>(StringComparer.OrdinalIgnoreCase))
		{
			if (modelFull == null || !item2.Equals(modelFull, StringComparison.OrdinalIgnoreCase))
			{
				int score = ScoreVisionProjectorRelevance(item2, modelFull, modelDir, modelTokens);
				if (score > 0)
				{
					list.Add((item2, score));
				}
			}
		}
		return list.OrderByDescending(row => row.Item2)
			.ThenBy(row => Path.GetFileName(row.Item1), StringComparer.OrdinalIgnoreCase)
			.Select(row => row.Item1)
			.Take(12)
			.ToList();
		void AddRoot(string? path)
		{
			if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
			{
				string full = Path.GetFullPath(path);
				if (!searchRoots.Exists((string x) => x.Equals(full, StringComparison.OrdinalIgnoreCase)))
				{
					searchRoots.Add(full);
				}
			}
		}
	}

	public static bool VisionProjectorMatchesModel(string modelPath, string projectorPath)
	{
		if (string.IsNullOrWhiteSpace(modelPath) || string.IsNullOrWhiteSpace(projectorPath))
		{
			return false;
		}

		string modelFull;
		string modelDir;
		try
		{
			modelFull = Path.GetFullPath(modelPath);
			modelDir = Path.GetDirectoryName(modelFull) ?? string.Empty;
		}
		catch
		{
			return false;
		}

		return ScoreVisionProjectorRelevance(projectorPath, modelFull, modelDir, DistinctiveModelTokens(modelFull)) > 0;
	}

	private static int ScoreVisionProjectorRelevance(string candidatePath, string? modelFull, string modelDir, HashSet<string> modelTokens)
	{
		string fileName = Path.GetFileName(candidatePath);
		string candidateDir = Path.GetDirectoryName(candidatePath) ?? string.Empty;
		bool sameFolder = !string.IsNullOrWhiteSpace(modelDir) && candidateDir.Equals(modelDir, StringComparison.OrdinalIgnoreCase);
		HashSet<string> candidateTokens = DistinctiveModelTokens(fileName);
		int sharedTokens = ((modelTokens.Count != 0) ? modelTokens.Intersect<string>(candidateTokens, StringComparer.OrdinalIgnoreCase).Count() : 0);
		string fileNameWithoutExtension = Path.GetFileNameWithoutExtension(modelFull ?? string.Empty);
		bool stemInProjectorName = !string.IsNullOrWhiteSpace(fileNameWithoutExtension)
			&& fileName.Contains(TrimQuantSuffix(fileNameWithoutExtension), StringComparison.OrdinalIgnoreCase)
			&& TrimQuantSuffix(fileNameWithoutExtension).Length >= 6;
		HashSet<string> modelVersions = DottedVersionTokens(modelFull ?? string.Empty);
		HashSet<string> projectorVersions = DottedVersionTokens(candidatePath);
		if (modelVersions.Count > 0 && projectorVersions.Count > 0 && !modelVersions.Overlaps(projectorVersions))
		{
			return 0;
		}

		bool versionAligned = modelVersions.Count > 0 && projectorVersions.Overlaps(modelVersions);
		bool genericSidecar = fileName.Contains("mmproj", StringComparison.OrdinalIgnoreCase);
		if (sameFolder)
		{
			if (stemInProjectorName || versionAligned || genericSidecar || sharedTokens >= 2)
			{
				return 100 + sharedTokens + (stemInProjectorName ? 20 : 0) + (versionAligned ? 25 : 0);
			}

			return 0;
		}

		if (modelVersions.Count > 0 && projectorVersions.Count == 0 && !stemInProjectorName)
		{
			return 0;
		}

		if (stemInProjectorName)
		{
			return 50 + sharedTokens + (versionAligned ? 25 : 0);
		}

		if (versionAligned && sharedTokens >= 1)
		{
			return 40 + sharedTokens;
		}

		if (sharedTokens >= 2)
		{
			return 30 + sharedTokens;
		}

		if (sharedTokens == 1 && modelTokens.Any((string token) => token.Length >= 6 && candidateTokens.Contains(token)))
		{
			return 15;
		}

		return 0;
	}

	private static HashSet<string> DottedVersionTokens(string pathOrName)
	{
		string file = Path.GetFileNameWithoutExtension(pathOrName ?? string.Empty).ToLowerInvariant();
		HashSet<string> versions = new HashSet<string>(StringComparer.Ordinal);
		if (string.IsNullOrWhiteSpace(file))
		{
			return versions;
		}

		foreach (Match match in Regex.Matches(file, @"\d+\.\d+"))
		{
			versions.Add(match.Value);
		}

		foreach (Match match in Regex.Matches(file, @"qwen3[._-](\d)(?!\d)"))
		{
			versions.Add("3." + match.Groups[1].Value);
		}

		return versions;
	}

	private static string TrimQuantSuffix(string stem)
	{
		string trimmed = stem;
		string[] array = new string[9] { "-Q2", "-Q3", "-Q4", "-Q5", "-Q6", "-Q8", "-IQ", "-UD-", ".gguf" };
		foreach (string value in array)
		{
			int cutIndex = trimmed.IndexOf(value, StringComparison.OrdinalIgnoreCase);
			if (cutIndex > 4)
			{
				trimmed = trimmed.Substring(0, cutIndex);
			}
		}
		return trimmed.Trim(new char[3] { '-', '_', ' ' });
	}

	private static HashSet<string> DistinctiveModelTokens(string pathOrName)
	{
		string stem = Path.GetFileNameWithoutExtension(pathOrName ?? string.Empty).ToLowerInvariant();
		string[] source = stem.Split(new char[4] { '-', '_', '.', ' ' }, StringSplitOptions.RemoveEmptyEntries);
		HashSet<string> stop = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
		{
			"gguf", "mmproj", "proj", "f16", "f32", "bf16", "fp16", "fp8", "q2", "q3",
			"q4", "q5", "q6", "q8", "k", "m", "s", "xs", "xl", "it",
			"instruct", "chat", "unsloth", "bartowski", "ggml", "imatrix", "ud"
		};
		return source.Where((string part) => part.Length >= 2 && !stop.Contains(part) && !part.All(char.IsDigit)).ToHashSet<string>(StringComparer.OrdinalIgnoreCase);
	}

	private static void ApplyVisionLaunchOverlay(JsonObject profile, bool enabled, string projectorPath, int maxImageEdge)
	{
		profile["LocalVisionEnabled"] = enabled ? "Enabled" : "Disabled";
		if (!string.IsNullOrWhiteSpace(projectorPath))
		{
			profile["LocalVisionProjectorPath"] = projectorPath.Trim();
		}

		if (maxImageEdge >= 256)
		{
			profile["LocalVisionMaxImageEdge"] = maxImageEdge.ToString(CultureInfo.InvariantCulture);
		}
	}

	private (bool Enabled, string ProjectorPath, int MaxImageEdge) ResolveProfileVision(JsonObject profile, string modelPath)
	{
		bool enabled = GetString(profile, "LocalVisionEnabled").Equals("Enabled", StringComparison.OrdinalIgnoreCase);
		int maxEdge = GetProfileInt(profile, "LocalVisionMaxImageEdge", 1344);
		string projector = ResolveVisionProjectorPath(GetString(profile, "LocalVisionProjectorPath"), modelPath, null);
		if (enabled && string.IsNullOrWhiteSpace(projector))
		{
			projector = ResolveVisionProjectorPath(RecommendVisionForModel(modelPath).ProjectorPath, modelPath, null);
		}

		return (Enabled: enabled && !string.IsNullOrWhiteSpace(projector), ProjectorPath: projector, MaxImageEdge: Math.Clamp(maxEdge, 256, 4096));
	}

	public static bool LooksLikeVisionModelName(string modelPathOrFile)
	{
		string stem = Path.GetFileNameWithoutExtension(modelPathOrFile ?? string.Empty).ToLowerInvariant();
		if (string.IsNullOrWhiteSpace(stem))
		{
			return false;
		}
		return stem.Contains("llava", StringComparison.Ordinal) || stem.Contains("pixtral", StringComparison.Ordinal) || stem.Contains("internvl", StringComparison.Ordinal) || stem.Contains("minicpm-v", StringComparison.Ordinal) || stem.Contains("qwen2-vl", StringComparison.Ordinal) || stem.Contains("qwen2.5-vl", StringComparison.Ordinal) || stem.Contains("qwen2vl", StringComparison.Ordinal) || stem.Contains("qwen3-vl", StringComparison.Ordinal) || stem.Contains("-vl-", StringComparison.Ordinal) || stem.Contains("_vl_", StringComparison.Ordinal) || stem.EndsWith("-vl", StringComparison.Ordinal) || stem.Contains("vision", StringComparison.Ordinal) || stem.Contains("mmproj", StringComparison.Ordinal);
	}

	private string ResolveVisionProjectorPath(string configuredPath, string modelPath, DirectoryIndex? knownIndex)
	{
		if (!string.IsNullOrWhiteSpace(configuredPath) && File.Exists(configuredPath))
		{
			return Path.GetFullPath(configuredPath);
		}

		_ = knownIndex;
		string directoryName = Path.GetDirectoryName(modelPath) ?? string.Empty;
		IReadOnlyList<string> matches = ListRelevantVisionProjectors(modelPath, directoryName);
		return (matches.Count > 0) ? matches[0] : string.Empty;
	}

	private static bool SupportsArg(string helpText, string arg)
	{
		return !string.IsNullOrWhiteSpace(helpText) && !string.IsNullOrWhiteSpace(arg) && helpText.Contains(arg, StringComparison.OrdinalIgnoreCase);
	}

	public static string NormalizeLlamaSpecType(string? specType)
	{
		string normalized = (specType ?? string.Empty).Trim();
		if (string.IsNullOrWhiteSpace(normalized) || normalized.Equals("Auto", StringComparison.OrdinalIgnoreCase) || normalized.Equals("Disabled", StringComparison.OrdinalIgnoreCase) || normalized.Equals("none", StringComparison.OrdinalIgnoreCase))
		{
			return normalized;
		}
		if (normalized.Equals("ngram", StringComparison.OrdinalIgnoreCase))
		{
			return "ngram-simple";
		}
		return normalized;
	}

	private static string CoerceSpecTypeToServerAllowList(string specType, string helpText)
	{
		HashSet<string> hashSet = ParseSpecTypeAllowList(helpText);
		if (hashSet.Count == 0)
		{
			return specType;
		}
		if (hashSet.Contains(specType))
		{
			return specType;
		}
		if (hashSet.Contains("ngram-simple") && specType.StartsWith("ngram", StringComparison.OrdinalIgnoreCase))
		{
			return "ngram-simple";
		}
		return "Disabled";
	}

	/// <summary>
	/// The speculative types the profile editor offers for a model (28 Nov): Disabled, then what this
	/// llama-server build lists that the model can use without another file: draft-mtp only when
	/// the GGUF has MTP heads, and the ngram types. Draft-model types need a draft file and are not
	/// offered here.
	/// </summary>
	/// <summary>The cache types this llama-server build lists as allowed for --cache-type-k; empty when the help has none.</summary>
	private IReadOnlyList<string> AllowedKvCacheTypes()
	{
		try
		{
			string help = GetLlamaHelpText(ResolveLlamaServerPath());
			int at = help.IndexOf("--cache-type-k", StringComparison.OrdinalIgnoreCase);
			int allowed = at < 0 ? -1 : help.IndexOf("allowed values:", at, StringComparison.OrdinalIgnoreCase);
			if (allowed < 0 || allowed - at > 400)
			{
				return Array.Empty<string>();
			}
			int start = allowed + "allowed values:".Length;
			int end = help.IndexOf("(default", start, StringComparison.OrdinalIgnoreCase);
			string list = help.Substring(start, (end > start ? end : Math.Min(help.Length, start + 200)) - start);
			return list.Split(new[] { ',', ' ', '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries)
				.Select(type => type.Trim().ToLowerInvariant())
				.Where(type => type.Length > 1 && type.All(ch => char.IsLetterOrDigit(ch) || ch == '_'))
				.Distinct()
				.ToArray();
		}
		catch
		{
			return Array.Empty<string>();
		}
	}

	public IReadOnlyList<string> GetSpeculativeTypesFor(LocalHardwareLaunchAdvice advice)
	{
		// Basalt models only have DSpark speculation. It is on by default (Auto) and can be
		// turned off (Disabled, --spec 1). The llama-server spec types (draft-mtp, ngram-simple,
		// etc.) don't apply.
		if (advice.BasaltEngine)
		{
			return new List<string> { "Auto", "Disabled" };
		}

		HashSet<string> listed;
		try
		{
			listed = ParseSpecTypeAllowList(GetLlamaHelpText(ResolveLlamaServerPath()));
		}
		catch
		{
			listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		}
		if (listed.Count == 0)
		{
			listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "draft-mtp", "ngram-simple" };
		}
		var types = new List<string> { "Disabled" };
		if (advice.HasMtpHeads && listed.Contains("draft-mtp"))
		{
			types.Add("draft-mtp");
		}
		if (!string.IsNullOrWhiteSpace(advice.DrafterSpecType) && listed.Contains(advice.DrafterSpecType))
		{
			types.Add(advice.DrafterSpecType);
		}
		types.AddRange(listed.Where(type => type.StartsWith("ngram", StringComparison.OrdinalIgnoreCase)).OrderBy(type => type.Equals("ngram-simple", StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(type => type, StringComparer.OrdinalIgnoreCase));
		return types;
	}

	/// <summary>
	/// The drafter for <paramref name="modelPath"/>: a GGUF in the same folder with no token
	/// embeddings of its own whose speculative type this build lists (28 Nov, DSpark for Inkling 2
	/// Mini). With several, the smallest (least graphics memory). Null when there is none.
	/// </summary>
	private (string Path, string SpecType, long Bytes, long KvBytesPerToken)? FindDrafterFor(string modelPath)
	{
		try
		{
			string? folder = Path.GetDirectoryName(modelPath);
			if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
			{
				return null;
			}
			HashSet<string> listed = ParseSpecTypeAllowList(GetLlamaHelpText(ResolveLlamaServerPath()));
			return Directory.EnumerateFiles(folder, "*.gguf", SearchOption.TopDirectoryOnly)
				.Where(path => !path.Equals(modelPath, StringComparison.OrdinalIgnoreCase))
				.Select(path => (Path: path, Info: GgufFileRole.Read(path)))
				.Where(item => item.Info is { IsDrafter: true })
				.Select(item => (item.Path, SpecType: GgufFileRole.SpecTypeFor(item.Info!, listed), Bytes: item.Info!.Length))
				.Where(item => item.SpecType is not null)
				.OrderBy(item => item.Bytes)
				.Select(item => ((string Path, string SpecType, long Bytes, long KvBytesPerToken)?)(item.Path, item.SpecType!, item.Bytes, DrafterKvBytesPerToken(item.Path)))
				.FirstOrDefault();
		}
		catch
		{
			return null;
		}
	}

	/// <summary>A drafter's KV cache per token at f16: its full-attention layers x KV heads x (key + value length) x 2 bytes.</summary>
	private long DrafterKvBytesPerToken(string drafterPath)
	{
		GgufModelShape? shape = TryReadGgufModelShape(drafterPath);
		if (shape == null || shape.BlockCount <= 0 || shape.HeadCountKv <= 0)
		{
			return 0;
		}
		int fullLayers = shape.SlidingWindowLayers.Length > 0 ? FullAttentionLayerPasses(shape) : shape.BlockCount;
		int headDim = shape.HeadCount > 0 ? shape.EmbeddingLength / shape.HeadCount : 0;
		int keyValue = (shape.KeyLength > 0 ? shape.KeyLength : headDim) + (shape.ValueLength > 0 ? shape.ValueLength : headDim);
		return (long)fullLayers * shape.HeadCountKv * keyValue * 2;
	}

	private static HashSet<string> ParseSpecTypeAllowList(string helpText)
	{
		HashSet<string> hashSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		if (string.IsNullOrWhiteSpace(helpText))
		{
			return hashSet;
		}
		int specTypeIndex = helpText.IndexOf("--spec-type", StringComparison.OrdinalIgnoreCase);
		if (specTypeIndex < 0)
		{
			return hashSet;
		}
		string source = helpText.Substring(specTypeIndex + "--spec-type".Length).TrimStart();
		string tokenRun = new string(source.TakeWhile(delegate(char ch)
		{
			bool isAlphanumeric = char.IsLetterOrDigit(ch);
			bool keepChar = isAlphanumeric;
			if (!keepChar)
			{
				bool isSeparator = ((ch == ',' || ch == '-' || ch == '_') ? true : false);
				keepChar = isSeparator;
			}
			return keepChar;
		}).ToArray());
		string[] array = tokenRun.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		foreach (string allowedToken in array)
		{
			if (!string.IsNullOrWhiteSpace(allowedToken))
			{
				hashSet.Add(allowedToken);
			}
		}
		return hashSet;
	}

	private string GetLlamaHelpText(string serverPath)
	{
		if (!string.IsNullOrWhiteSpace(_llamaHelpText) && _llamaHelpTextPath.Equals(serverPath, StringComparison.OrdinalIgnoreCase))
		{
			return _llamaHelpText;
		}
		_llamaHelpText = RunShortCommand(serverPath, "--help");
		_llamaHelpTextPath = serverPath;
		return _llamaHelpText;
	}

	private List<string> BuildMultiGpuArgs(string helpText, string offloadMode, bool useConservativeLocalLaunch, JsonObject profile)
	{
		List<GpuInventoryRow> nvidiaGpuInventory = GetNvidiaGpuInventory();
		List<LocalGpuInventoryEntry> inventory = nvidiaGpuInventory
			.Select(row => new LocalGpuInventoryEntry(row.Index, row.TotalGb, row.FreeGb))
			.ToList();
		return LocalMultiGpuLaunch.BuildArgs(profile, helpText, offloadMode, useConservativeLocalLaunch, inventory);
	}

	private GpuGuardrailState GetLocalGpuGuardrailState()
	{
		List<GpuInventoryRow> nvidiaGpuInventory = GetNvidiaGpuInventory();
		if (nvidiaGpuInventory.Count == 0)
		{
			return new GpuGuardrailState
			{
				UseConservativeLocalLaunch = true,
				ShortLabel = "non-nvidia-conservative",
				Message = "No GPU telemetry (nvidia-smi or llama-server --list-devices); applying conservative local launch settings."
			};
		}
		return new GpuGuardrailState
		{
			UseConservativeLocalLaunch = false,
			ShortLabel = "nvidia-default",
			Message = "GPU telemetry available; default GPU strategy enabled."
		};
	}

	/// <summary>
	/// GPU inventory from <c>llama-server --list-devices</c> (see <see cref="LlamaDeviceList"/>).
	/// Starting llama-server just to list devices initialises every GPU backend (a second or
	/// two), so the result is cached per executable (path + write time) for the process lifetime;
	/// totals do not change, and free memory is only a starting estimate here anyway.
	/// </summary>
	private List<GpuInventoryRow> GetLlamaServerDeviceInventory()
	{
		try
		{
			string serverPath = ResolveLlamaServerPath();
			if (string.IsNullOrWhiteSpace(serverPath) || !File.Exists(serverPath))
			{
				return new List<GpuInventoryRow>();
			}

			string cacheKey = serverPath + "|" + File.GetLastWriteTimeUtc(serverPath).Ticks.ToString(CultureInfo.InvariantCulture);
			lock (_nvidiaGpuInventoryLock)
			{
				if (_llamaDeviceInventoryKey == cacheKey && _llamaDeviceInventory is not null)
				{
					return _llamaDeviceInventory;
				}
			}

			var devices = LlamaDeviceList.Parse(ExternalProcessText.RunOrEmpty(serverPath, "--list-devices", 20000));
			var rows = devices
				.Select((device, position) => new GpuInventoryRow
				{
					// Position in llama-server's own list, which is what --main-gpu / --tensor-split use.
					Index = position,
					Name = device.Name,
					TotalGb = Math.Round(device.TotalMiB / 1024.0, 1),
					FreeGb = Math.Round(device.FreeMiB / 1024.0, 1),
					UsedGb = Math.Round(Math.Max(0.0, device.TotalMiB - device.FreeMiB) / 1024.0, 1),
					Driver = device.Backend + device.Index.ToString(CultureInfo.InvariantCulture),
					Backend = device.Backend
				})
				.ToList();
			lock (_nvidiaGpuInventoryLock)
			{
				_llamaDeviceInventoryKey = cacheKey;
				_llamaDeviceInventory = rows;
			}

			return rows;
		}
		catch
		{
			return new List<GpuInventoryRow>();
		}
	}

	private List<GpuInventoryRow> GetNvidiaGpuInventory()
	{
		lock (_nvidiaGpuInventoryLock)
		{
			if (_nvidiaGpuInventoryCache != null && DateTime.UtcNow - _nvidiaGpuInventoryCacheUtc < TimeSpan.FromSeconds(5.0))
			{
				return _nvidiaGpuInventoryCache;
			}
		}

		List<GpuInventoryRow> list = new List<GpuInventoryRow>();
		string smiOutput = RunShortCommand("nvidia-smi", "--query-gpu=index,name,memory.total,memory.used,driver_version --format=csv,noheader,nounits");
        if (string.IsNullOrWhiteSpace(smiOutput) || smiOutput.Contains("not recognized", StringComparison.OrdinalIgnoreCase) || smiOutput.Contains("NVIDIA-SMI has failed", StringComparison.OrdinalIgnoreCase))
		{
			// No NVIDIA telemetry: ask llama-server itself (any vendor — Vulkan, ROCm, SYCL…).
			// Without this, AMD/Intel GPUs read as 0 GB and every local default was CPU-sized.
			list = GetLlamaServerDeviceInventory();
			lock (_nvidiaGpuInventoryLock)
			{
				_nvidiaGpuInventoryCache = list;
				_nvidiaGpuInventoryCacheUtc = DateTime.UtcNow;
			}

			return list;
		}
		string[] array = smiOutput.Split(new char[2] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
		foreach (string line in array)
		{
			string[] array2 = line.Split(',', StringSplitOptions.TrimEntries);
			if (array2.Length >= 5 && int.TryParse(array2[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var result))
			{
				double totalMiB = (double.TryParse(array2[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var result2) ? result2 : 0.0);
				double usedMiB = (double.TryParse(array2[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var result3) ? result3 : 0.0);
				double totalGb = Math.Round(totalMiB / 1024.0, 1);
				double usedGb = Math.Round(usedMiB / 1024.0, 1);
				double freeGb = Math.Round(Math.Max(0.0, totalGb - usedGb), 1);
				list.Add(new GpuInventoryRow
				{
					Index = result,
					Name = array2[1],
					TotalGb = totalGb,
					UsedGb = usedGb,
					FreeGb = freeGb,
					Driver = array2[4]
				});
			}
		}

		lock (_nvidiaGpuInventoryLock)
		{
			_nvidiaGpuInventoryCache = list;
			_nvidiaGpuInventoryCacheUtc = DateTime.UtcNow;
		}

		return list;
	}

	private DirectoryIndex GetDirectoryIndex(string directory)
	{
		lock (_directoryIndexLock)
		{
			DateTime dateTime = DateTime.MinValue;
			if (Directory.Exists(directory))
			{
				dateTime = Directory.GetLastWriteTimeUtc(directory);
			}
			if (directory.Equals(_cachedDirectoryIndexPath, StringComparison.OrdinalIgnoreCase) && dateTime == _cachedDirectoryIndexStampUtc)
			{
				return new DirectoryIndex(_cachedGgufFiles, _cachedMmprojFiles);
			}
			List<string> cachedGgufFiles = (Directory.Exists(directory) ? Directory.EnumerateFiles(directory, "*.gguf", SearchOption.AllDirectories).Select(Path.GetFullPath).ToList() : new List<string>());
			List<string> cachedBasaltFiles = (Directory.Exists(directory) ? Directory.EnumerateFiles(directory, "*.basalt", SearchOption.AllDirectories).Select(Path.GetFullPath).ToList() : new List<string>());
			cachedGgufFiles.AddRange(cachedBasaltFiles);
			List<string> cachedMmprojFiles = (Directory.Exists(directory) ? Directory.EnumerateFiles(directory, "*mmproj*", SearchOption.AllDirectories).Select(Path.GetFullPath).ToList() : new List<string>());
			_cachedDirectoryIndexPath = directory;
			_cachedDirectoryIndexStampUtc = dateTime;
			_cachedGgufFiles = cachedGgufFiles;
			_cachedMmprojFiles = cachedMmprojFiles;
			return new DirectoryIndex(_cachedGgufFiles, _cachedMmprojFiles);
		}
	}

	private static JsonObject ResolveLocalProfile(JsonObject root, string model, string variant)
	{
		if (string.IsNullOrWhiteSpace(variant) || variant.Trim().Equals("Base (read-only)", StringComparison.OrdinalIgnoreCase) || variant.Trim().Equals("(defaults)", StringComparison.OrdinalIgnoreCase))
		{
			// A saved "<model>::(defaults)" entry is what Quick Select and Model Profiles show for the
			// default profile, so it is what must load. This used to return only the config's top-level
			// keys, so the saved entry was ignored: on 26 Nov "(defaults)" showed Context 213,056 and
			// loaded 163,840 from hardware advice (and its earlier YaRN 393K values never loaded at all).
			// The saved entry is laid over the top-level keys; a model with no saved entry keeps the
			// pure auto defaults.
			JsonObject defaults = BuildDefaultLocalProfile(root);
			JsonObject? saved = FindSavedLocalProfile(root, model, "(defaults)");
			if (saved is not null)
			{
				foreach (KeyValuePair<string, JsonNode?> setting in saved)
				{
					defaults[setting.Key] = setting.Value?.DeepClone();
				}
			}

			return defaults;
		}
		if (!(root["LocalProfiles"] is JsonObject jsonObject))
		{
			return new JsonObject();
		}
		string modelPath = (model ?? string.Empty).Trim();
		string value = (string.IsNullOrWhiteSpace(variant) ? "Variant 1" : variant.Trim());
		string fileName = Path.GetFileName(modelPath);
		JsonObject jsonObject2 = null;
		JsonObject jsonObject3 = null;
		foreach (KeyValuePair<string, JsonNode> item in jsonObject)
		{
			string profileKey = item.Key ?? string.Empty;
			string[] array = profileKey.Split("::", 2, StringSplitOptions.TrimEntries);
			if (array.Length == 0)
			{
				continue;
			}
			string localModel = array[0];
			string variantName = ((array.Length > 1) ? array[1] : "Variant 1");
			string fileName2 = Path.GetFileName(localModel);
			if ((localModel.Equals(modelPath, StringComparison.OrdinalIgnoreCase) || fileName2.Equals(fileName, StringComparison.OrdinalIgnoreCase)) && item.Value is JsonObject jsonObject4)
			{
				if (jsonObject2 == null)
				{
					jsonObject2 = jsonObject4;
				}
				if (variantName.Equals("Variant 1", StringComparison.OrdinalIgnoreCase) && jsonObject3 == null)
				{
					jsonObject3 = jsonObject4;
				}
				if (variantName.Equals(value, StringComparison.OrdinalIgnoreCase))
				{
					return jsonObject4;
				}
			}
		}
		return jsonObject3 ?? jsonObject2 ?? new JsonObject();
	}

	private static JsonObject? FindSavedLocalProfile(JsonObject root, string model, string variant)
	{
		if (root["LocalProfiles"] is not JsonObject profiles)
		{
			return null;
		}

		string fileName = Path.GetFileName((model ?? string.Empty).Trim());
		foreach (KeyValuePair<string, JsonNode?> item in profiles)
		{
			string[] parts = (item.Key ?? string.Empty).Split("::", 2, StringSplitOptions.TrimEntries);
			if (parts.Length == 2
				&& Path.GetFileName(parts[0]).Equals(fileName, StringComparison.OrdinalIgnoreCase)
				&& parts[1].Equals(variant, StringComparison.OrdinalIgnoreCase)
				&& item.Value is JsonObject saved)
			{
				return saved;
			}
		}

		return null;
	}

	private static JsonObject BuildDefaultLocalProfile(JsonObject root)
	{
		JsonObject jsonObject = new JsonObject();
		string[] array = new string[]
		{
			"OverrideContext", "OverrideThreads", "LocalThreadsBatch", "LocalTemperature", "LocalGpuOffloadMode", "GpuLayers", "LocalFlashAttention", "LocalKvCacheTypeK", "LocalKvCacheTypeV", "LocalChatTemplate",
			"LocalMultiUserMode", "AutoCompressEnabled"
		};
		foreach (string propertyName in array)
		{
			JsonNode jsonNode = root[propertyName];
			if (jsonNode != null)
			{
				jsonObject[propertyName] = jsonNode.DeepClone();
			}
		}
		return jsonObject;
	}

	private string LearnedComputeBuffersPath => Path.Combine(_logDirectory, "learned_compute_buffers.json");

	// (12/15: measured per-model speeds, learned from AutoTune runs. Lets AutoTune cite a real,
	// recently-measured speed for another model the user has, instead of a guess.)
	private string LearnedModelSpeedsPath => Path.Combine(_logDirectory, "learned_model_speeds.json");

	// (12/15: measured per-model performance curves across context depths, learned from calibration
	// sweeps. Lets the multi-model overlay chart and predictive warnings use real measured data.)
	private string LearnedModelCurvesPath => Path.Combine(_logDirectory, "learned_model_curves.json");

	private readonly object _learnedCurveLock = new();

	private readonly object _learnedSpeedLock = new();

	/// <summary>
	/// Records a measured speed for <paramref name="modelPath"/> in the learned-speeds store
	/// (<see cref="LearnedModelSpeed"/>). Called at the end of an AutoTune run with the baseline
	/// (usual-settings) generation and prompt speeds. Best-effort: never throws.
	/// </summary>
	public void RecordModelSpeed(string modelPath, double generationTps, double? promptTps, string engineBuild)
	{
		try
		{
			if (string.IsNullOrWhiteSpace(modelPath) || generationTps <= 0)
			{
				return;
			}

			lock (_learnedSpeedLock)
			{
				JsonObject store = File.Exists(LearnedModelSpeedsPath) ? LoadJson(LearnedModelSpeedsPath) : new JsonObject();
				if (LearnedModelSpeed.Record(store, modelPath, generationTps, promptTps, engineBuild, DateTime.UtcNow))
				{
					File.WriteAllText(LearnedModelSpeedsPath, store.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
					LogLaunchMonitor("learned model speed: " + Path.GetFileName(modelPath) + " "
						+ generationTps.ToString("0.#", CultureInfo.InvariantCulture) + " tok/s generation"
						+ (promptTps is double p && p > 0 ? ", " + p.ToString("0", CultureInfo.InvariantCulture) + " tok/s prompt" : string.Empty));
				}
			}
		}
		catch
		{
			// Best-effort: a speed-store failure must not break AutoTune.
		}
	}

	/// <summary>
	/// Every model with a same-engine-build measured speed, keyed by file name, with its generation
	/// tok/s. Used by AutoTune to find a faster alternative model to cite in advice.
	/// </summary>
	public System.Collections.Generic.Dictionary<string, double> GetLearnedModelSpeeds(string engineBuild)
	{
		try
		{
			lock (_learnedSpeedLock)
			{
				JsonObject store = File.Exists(LearnedModelSpeedsPath) ? LoadJson(LearnedModelSpeedsPath) : new JsonObject();
				return LearnedModelSpeed.AllModels(store, engineBuild);
			}
		}
		catch
		{
			return new System.Collections.Generic.Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
		}
	}

	/// <summary>
	/// Records a measured performance curve for <paramref name="modelPath"/> in the learned-curves
	/// store (<see cref="LearnedModelCurve"/>). Called after a calibration sweep completes.
	/// Best-effort: never throws.
	/// </summary>
	public void RecordModelCurve(string modelPath, string engineBuild, System.Collections.Generic.IReadOnlyList<LearnedModelCurve.CurvePoint> points, int contextLimit = 0)
	{
		try
		{
			if (string.IsNullOrWhiteSpace(modelPath) || points.Count == 0)
			{
				return;
			}

			lock (_learnedCurveLock)
			{
				JsonObject store = File.Exists(LearnedModelCurvesPath) ? LoadJson(LearnedModelCurvesPath) : new JsonObject();
				if (LearnedModelCurve.Record(store, modelPath, engineBuild, points, DateTime.UtcNow, contextLimit))
				{
					File.WriteAllText(LearnedModelCurvesPath, store.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
					LogLaunchMonitor("learned model curve: " + Path.GetFileName(modelPath) + " (" + points.Count + " points)");
				}
			}
		}
		catch
		{
			// Best-effort: a curve-store failure must not break the calibration sweep.
		}
	}

	/// <summary>
	/// The last measured curve for <paramref name="modelPath"/> on engine build
	/// <paramref name="engineBuild"/>, or null when there is no same-build record.
	/// </summary>
	public LearnedModelCurve.ModelCurve? GetLearnedModelCurve(string modelPath, string engineBuild)
	{
		try
		{
			lock (_learnedCurveLock)
			{
				JsonObject store = File.Exists(LearnedModelCurvesPath) ? LoadJson(LearnedModelCurvesPath) : new JsonObject();
				return LearnedModelCurve.GetCurve(store, modelPath, engineBuild);
			}
		}
		catch
		{
			return null;
		}
	}

	/// <summary>
	/// Every model with a same-engine-build measured curve, keyed by file name.
	/// Used by the multi-model overlay chart to find curves to display.
	/// </summary>
	public System.Collections.Generic.Dictionary<string, LearnedModelCurve.ModelCurve> GetAllLearnedModelCurves(string engineBuild)
	{
		try
		{
			lock (_learnedCurveLock)
			{
				JsonObject store = File.Exists(LearnedModelCurvesPath) ? LoadJson(LearnedModelCurvesPath) : new JsonObject();
				return LearnedModelCurve.AllCurves(store, engineBuild);
			}
		}
		catch
		{
			return new System.Collections.Generic.Dictionary<string, LearnedModelCurve.ModelCurve>(StringComparer.OrdinalIgnoreCase);
		}
	}

	private readonly object _learnedComputeLock = new();
	private DateTime _learnedFromLogWriteUtc = DateTime.MinValue;

	/// <summary>
	/// Learns the compute buffer of the last llama-server launch from its output log, once per log
	/// write (<see cref="LearnedComputeBuffer"/>). Called before a launch overwrites the log and
	/// when advice is built. Best-effort: never throws.
	/// </summary>
	private void LearnFromLastLlamaServerOutput()
	{
		try
		{
			string logPath = Path.Combine(_logDirectory, "llama_server_output.log");
			if (!File.Exists(logPath))
			{
				return;
			}
			DateTime written = File.GetLastWriteTimeUtc(logPath);
			lock (_learnedComputeLock)
			{
				if (written <= _learnedFromLogWriteUtc)
				{
					return;
				}
				_learnedFromLogWriteUtc = written;
				LearnedComputeBuffer.Observation? seen = LearnedComputeBuffer.Parse(File.ReadAllText(logPath));
				if (seen == null)
				{
					return;
				}
				JsonObject store = File.Exists(LearnedComputeBuffersPath) ? LoadJson(LearnedComputeBuffersPath) : new JsonObject();
				if (LearnedComputeBuffer.Record(store, seen, DateTime.UtcNow))
				{
					File.WriteAllText(LearnedComputeBuffersPath, store.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
					LogLaunchMonitor("learned compute buffer: " + Path.GetFileName(seen.ModelPath) + " K cache " + seen.KvType
						+ " needs " + (seen.ComputeBytes / 1073741824.0).ToString("0.0", CultureInfo.InvariantCulture) + " GiB at Context "
						+ seen.Context.ToString(CultureInfo.InvariantCulture) + " x micro-batch " + seen.Ubatch.ToString(CultureInfo.InvariantCulture)
						+ " (" + seen.BytesPerUbatchToken.ToString("0.0", CultureInfo.InvariantCulture) + " bytes per micro-batch x Context token, "
						+ (seen.Failed ? "out of memory" : "loaded") + ")");
				}
			}
		}
		catch
		{
			// Learning is best-effort; a bad log never affects a launch or advice.
		}
	}

	/// <summary>
	/// Reads the engine's launch log and returns a short, user-facing note about why the model
	/// failed to load, when the log names a missing REQUIRED file (e.g. a MoE model's
	/// expert-routing profile). This is the case where the daemon port comes up but the model
	/// never loads, so the public-endpoint probe returns a 404 "model not found on Local" —
	/// which is misleading, because the real cause is the missing file. Returns an empty string
	/// when the log does not look like a missing-file failure.
	/// </summary>
	private string DescribeLocalModelLoadFailureFromLog()
	{
		try
		{
			string logPath = Path.Combine(_logDirectory, "llama_server_output.log");
			if (!File.Exists(logPath))
			{
				return string.Empty;
			}
			string log = File.ReadAllText(logPath);
			return LocalLaunchStartupRetry.DescribeMissingRequiredFile(log);
		}
		catch
		{
			return string.Empty;
		}
	}

	/// <summary>
	/// Reads the engine's launch log (llama_server_output.log). Returns an empty string when the
	/// log does not exist or cannot be read.
	/// </summary>
	private string ReadLocalEngineLog()
	{
		try
		{
			string logPath = Path.Combine(_logDirectory, "llama_server_output.log");
			if (!File.Exists(logPath))
			{
				return string.Empty;
			}
			return File.ReadAllText(logPath);
		}
		catch
		{
			return string.Empty;
		}
	}

	/// <summary>
	/// Extracts the most relevant error line from the engine log (the last line containing
	/// "error:"), for display in the failure message. Returns an empty string when no error
	/// line is found.
	/// </summary>
	private string ExtractEngineErrorLine(string log)
	{
		if (string.IsNullOrWhiteSpace(log))
		{
			return string.Empty;
		}
		string? lastError = null;
		foreach (string line in log.Split('\n'))
		{
			if (line.Contains("error:", StringComparison.OrdinalIgnoreCase))
			{
				lastError = line.Trim();
			}
		}
		return lastError ?? string.Empty;
	}

	private string ModelTemplateTraitsPath => Path.Combine(_logDirectory, "model_template_traits.json");

	/// <summary>
	/// After a model loads, records what its chat template says (llama-server /props: thinking
	/// markers, effort levels) under the model file, so the wizard knows it before the next load.
	/// Best-effort.
	///
	/// SAFETY: only the DERIVED traits are persisted, never the raw /props payload. llama-server
	/// launched with vision (--mmproj) embeds a live "media_marker" ("<__media_...__>") and the raw
	/// "chat_template" in /props; if that payload were ever written to a file inside the workspace
	/// and later read back and echoed to the same running server session, the server would see its
	/// own live marker, expect an image attachment, and reject the request. StripPoisonFields is a
	/// defense-in-depth guard so even a future change to the record shape cannot persist those fields.
	/// </summary>
	private async Task RecordTemplateTraitsAsync(string modelPath, int port)
	{
		try
		{
			using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
			string text = await HttpClient.GetStringAsync($"http://127.0.0.1:{port}/props", timeout.Token);
			LocalChatTemplateTraits traits = LocalChatTemplateTraits.FromProps(JsonNode.Parse(text) as JsonObject);
			if (ReferenceEquals(traits, LocalChatTemplateTraits.None))
			{
				return;
			}
			lock (_learnedComputeLock)
			{
				JsonObject store = File.Exists(ModelTemplateTraitsPath) ? LoadJson(ModelTemplateTraitsPath) : new JsonObject();
				store[LearnedComputeBuffer.KeyFor(modelPath, "template")] = new JsonObject
				{
					["thinkOpen"] = traits.ThinkOpen,
					["thinkClose"] = traits.ThinkClose,
					["readsEnableThinking"] = traits.ReadsEnableThinking,
					["effortLevels"] = new JsonArray(traits.EffortLevels.Select(level => (JsonNode?)JsonValue.Create(level)).ToArray()),
					["updatedUtc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
				};
				StripPoisonFields(store);
				File.WriteAllText(ModelTemplateTraitsPath, store.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
			}
		}
		catch
		{
			// Recording is best-effort; the gateway reads /props itself when it serves the model.
		}
	}

	/// <summary>
	/// Removes parser-breaking / self-poisoning fields from a JSON object before it is written to a
	/// file inside the workspace: the raw llama-server "chat_template" and "media_marker" keys, and
	/// any string value containing a live media marker ("<__media_...__>"). Recurses into nested
	/// objects/arrays. This guarantees a persisted state/cache file can never carry the payload that
	/// makes the running llama-server reject a request when the agent reads the file back.
	/// </summary>
	private static void StripPoisonFields(JsonNode? node)
	{
		if (node is null)
		{
			return;
		}

		if (node is JsonObject obj)
		{
			var doomed = new List<string>();
			foreach (var (key, value) in obj)
			{
				if (key is "chat_template" or "media_marker" or "chat_template_caps")
				{
					doomed.Add(key);
					continue;
				}

				if (value is JsonValue jv && jv.TryGetValue<string>(out var s) && s.Contains("__media_", StringComparison.Ordinal))
				{
					doomed.Add(key);
					continue;
				}

				StripPoisonFields(value);
			}

			foreach (var key in doomed)
			{
				obj.Remove(key);
			}
		}
		else if (node is JsonArray arr)
		{
			foreach (var item in arr)
			{
				StripPoisonFields(item);
			}
		}
	}

	private IReadOnlyList<string> RecordedEffortLevels(string modelPath)
	{
		try
		{
			lock (_learnedComputeLock)
			{
				JsonObject? store = File.Exists(ModelTemplateTraitsPath) ? LoadJson(ModelTemplateTraitsPath) : null;
				return store?[LearnedComputeBuffer.KeyFor(modelPath, "template")]?["effortLevels"] is JsonArray levels
					? levels.Select(level => level?.ToString() ?? string.Empty).Where(level => level.Length > 0).ToArray()
					: Array.Empty<string>();
			}
		}
		catch
		{
			return Array.Empty<string>();
		}
	}

	private IReadOnlyDictionary<string, double> LearnedComputeFor(string modelPath)
	{
		try
		{
			lock (_learnedComputeLock)
			{
				JsonObject? store = File.Exists(LearnedComputeBuffersPath) ? LoadJson(LearnedComputeBuffersPath) : null;
				return LearnedComputeBuffer.ByKvType(store, modelPath, LearnedComputeBuffer.ServerBuild(ResolveLlamaServerPath()));
			}
		}
		catch
		{
			return new Dictionary<string, double>();
		}
	}

	public LocalHardwareLaunchAdvice GetLocalHardwareLaunchAdvice(
		string selectedLocalModel,
		string modelDirectory,
		bool visionEnabled = false,
		string? visionProjectorPath = null,
		int visionMaxImageEdge = LocalVramFootprintEstimate.ReferenceImageEdge)
	{
		LearnFromLastLlamaServerOutput();
		string modelPath = ResolveModelPath(selectedLocalModel, modelDirectory);
		if (string.IsNullOrWhiteSpace(modelPath))
		{
			modelPath = selectedLocalModel ?? string.Empty;
		}

		// Build a cache key from the model path and vision settings.
		string cacheKey = $"{modelPath}|{visionEnabled}|{visionProjectorPath ?? ""}|{visionMaxImageEdge}";

		// Check the cache first.
		lock (_hardwareAdviceLock)
		{
			if (_hardwareAdviceCache.TryGetValue(cacheKey, out var cached) && DateTime.UtcNow - cached.CachedUtc < TimeSpan.FromSeconds(10.0))
			{
				return cached.Advice;
			}
		}

		// Cache miss or expired — build the advice.
		LocalHardwareLaunchAdvice advice = BuildLocalHardwareLaunchAdvice(modelPath, visionEnabled, visionProjectorPath, visionMaxImageEdge);

		// Store in the cache.
		lock (_hardwareAdviceLock)
		{
			// Evict old entries to prevent unbounded growth.
			if (_hardwareAdviceCache.Count > 20)
			{
				var oldest = _hardwareAdviceCache.OrderBy(kv => kv.Value.CachedUtc).Take(_hardwareAdviceCache.Count - 10).ToList();
				foreach (var kv in oldest)
				{
					_hardwareAdviceCache.Remove(kv.Key);
				}
			}
			_hardwareAdviceCache[cacheKey] = (advice, DateTime.UtcNow);
		}

		return advice;
	}

	private void ApplyRecommendedAutoLaunchSettings(JsonObject profile, string modelPath, string selectedVariant)
	{
		// Hardware advice overrides offload, speculative type, Fit and reasoning only for a default
		// profile that has never been saved. A saved default (it carries IsModelDefault) is the
		// operator's settings: like any variant, only its missing or Auto values are filled in.
		bool isDefaultVariant = IsDefaultLocalVariant(selectedVariant) && !profile.ContainsKey("IsModelDefault");
		LocalVisionRecommendation localVisionRecommendation = RecommendVisionForModel(modelPath);
		int recommendedEdge = GetProfileInt(profile, "LocalVisionMaxImageEdge", LocalVramFootprintEstimate.ReferenceImageEdge);
		LocalHardwareLaunchAdvice localHardwareLaunchAdvice = BuildLocalHardwareLaunchAdvice(
			modelPath,
			localVisionRecommendation.Enabled,
			localVisionRecommendation.ProjectorPath,
			recommendedEdge);
		profile["LocalChatTemplate"] = SanitizeStoredChatTemplate(GetString(profile, "LocalChatTemplate"), modelPath);
		SetIfAutoOrMissing(profile, "LocalChatParser", "Jinja");
		if (isDefaultVariant || IsAutoOrMissing(profile, "LocalReasoning"))
		{
			string localReasoning = GetString(profile, "LocalReasoning");
			if (!localReasoning.Equals("On", StringComparison.OrdinalIgnoreCase))
			{
				profile["LocalReasoning"] = "Off";
			}
		}
		SetIfAutoOrMissing(profile, "LocalFlashAttention", localHardwareLaunchAdvice.FlashAttention);
		SetIfAutoOrMissing(profile, "LocalKvCacheTypeK", "q8_0");
		SetIfAutoOrMissing(profile, "LocalKvCacheTypeV", "q8_0");
		SetIfAutoOrMissing(profile, "LocalBatchSize", localHardwareLaunchAdvice.BatchSize);
		SetIfAutoOrMissing(profile, "LocalUbatchSize", localHardwareLaunchAdvice.UbatchSize);
		SetIfAutoOrMissing(profile, "LocalCacheReuse", "256");
		SetIfAutoOrMissing(profile, "OverrideMaxTokens", localHardwareLaunchAdvice.MaxTokens);
		SetIfAutoOrMissing(profile, "LocalCacheRam", localHardwareLaunchAdvice.CacheRam);
		SetIfAutoOrMissing(profile, "LocalMultiUserMode", "Disabled");
		if (localHardwareLaunchAdvice.EnableSwaFull)
		{
			SetIfAutoOrMissing(profile, "LocalSwaFull", "Enabled");
		}
		SetIfAutoOrMissing(profile, "LocalVisionEnabled", localVisionRecommendation.Enabled ? "Enabled" : "Disabled");
		if (localVisionRecommendation.Enabled)
		{
			SetIfAutoOrMissing(profile, "LocalVisionProjectorPath", localVisionRecommendation.ProjectorPath);
		}
		SetIfAutoOrMissing(profile, "LocalVisionMaxImageEdge", "1344");
		if (IsAutoOrMissing(profile, "OverrideContext"))
		{
			profile["OverrideContext"] = localHardwareLaunchAdvice.ContextSafeDefault.ToString(CultureInfo.InvariantCulture);
		}
		// Only override the GPU offload mode when the user did NOT explicitly set it. An explicit
		// "GPU only" / "GPU + CPU" / "CPU only" choice is respected even on the default variant, so a
		// user who knows their hardware (e.g. a MoE model that fits fully in VRAM) is not silently
		// demoted to "GPU + CPU" by the hardware advice.
		if (IsAutoOrMissing(profile, "LocalGpuOffloadMode"))
		{
			profile["LocalGpuOffloadMode"] = localHardwareLaunchAdvice.OffloadMode;
			if (localHardwareLaunchAdvice.OffloadMode.Equals("GPU + CPU", StringComparison.OrdinalIgnoreCase) && IsAutoOrMissing(profile, "GpuLayers"))
			{
				profile["GpuLayers"] = localHardwareLaunchAdvice.GpuLayers;
			}
		}
		// Respect an explicit user choice of speculative-decode type (e.g. "Disabled" for a model
		// without MTP heads, where ngram-simple is slower than none). Only fill in when Auto/missing.
		if (IsAutoOrMissing(profile, "LocalSpecType"))
		{
			profile["LocalSpecType"] = localHardwareLaunchAdvice.SpecType;
		}
		if ((isDefaultVariant || IsAutoOrMissing(profile, "LocalFit")) && localHardwareLaunchAdvice.PreferFitEnabled)
		{
			profile["LocalFit"] = "Enabled";
		}
		if (IsAutoOrMissing(profile, "LocalTemperature"))
		{
			profile["LocalTemperature"] = "0.3";
		}
		if (GetString(profile, "LocalFlashAttention").Equals("Auto", StringComparison.OrdinalIgnoreCase))
		{
			profile["LocalFlashAttention"] = (localHardwareLaunchAdvice.CudaAvailable ? "Enabled" : "Disabled");
		}
	}

	public JsonObject MaterializeLocalProfileSettings(JsonObject? profile, string selectedLocalModel, string modelDirectory, string variant)
	{
		JsonObject jsonObject = (profile?.DeepClone() as JsonObject) ?? new JsonObject();
		string modelPath = ResolveModelPath(selectedLocalModel, modelDirectory);
		if (string.IsNullOrWhiteSpace(modelPath))
		{
			modelPath = selectedLocalModel ?? string.Empty;
		}
		ApplyRecommendedAutoLaunchSettings(jsonObject, modelPath, variant);
		return jsonObject;
	}

	private static bool IsDefaultLocalVariant(string variant)
	{
		string trimmed = (variant ?? string.Empty).Trim();
		return string.IsNullOrWhiteSpace(trimmed) || trimmed.Equals("(defaults)", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("Base (read-only)", StringComparison.OrdinalIgnoreCase);
	}

	private static bool IsAutoOrMissing(JsonObject profile, string key)
	{
		string value = GetString(profile, key);
		return string.IsNullOrWhiteSpace(value) || value.Equals("Auto", StringComparison.OrdinalIgnoreCase) || value.Equals("fit", StringComparison.OrdinalIgnoreCase);
	}

	private static void SetIfAutoOrMissing(JsonObject profile, string key, string value)
	{
		if (IsAutoOrMissing(profile, key))
		{
			profile[key] = value;
		}
	}

	private LocalHardwareLaunchAdvice BuildLocalHardwareLaunchAdvice(
		string modelPath,
		bool visionEnabled = false,
		string? visionProjectorPath = null,
		int visionMaxImageEdge = LocalVramFootprintEstimate.ReferenceImageEdge)
	{
		List<GpuInventoryRow> nvidiaGpuInventory = GetNvidiaGpuInventory();
		double gpuGb = nvidiaGpuInventory.Select((GpuInventoryRow row) => row.TotalGb).DefaultIfEmpty(0.0).Max();
		bool nvidia = nvidiaGpuInventory.Count > 0 && gpuGb > 0.0;
		double fileGb = 0.0;
		try
		{
			if (!string.IsNullOrWhiteSpace(modelPath) && File.Exists(modelPath))
			{
				fileGb = (double)new FileInfo(modelPath).Length / 1073741824.0;
			}
		}
		catch
		{
		}
		GgufModelShape ggufModelShape = TryReadGgufModelShape(modelPath);
		// For .basalt files, TryReadGgufModelShape returns null (the file starts with "BASALTMF",
		// not "GGUF"). Read the architecture shape from the embedded GGUF metadata so the KV-cache
		// estimate can use the sliding-window-aware path instead of the file-size heuristic.
		if (ggufModelShape == null &&
			string.Equals(Path.GetExtension(modelPath), ".basalt", StringComparison.OrdinalIgnoreCase))
		{
			if (BasaltEngineService.ReadBasaltModelShape(modelPath) is BasaltEngineService.BasaltModelShape basaltShape)
			{
				ggufModelShape = new GgufModelShape
				{
					Architecture = basaltShape.Architecture,
					BlockCount = basaltShape.BlockCount,
					EmbeddingLength = basaltShape.EmbeddingLength,
					ContextLength = basaltShape.ContextLength,
					HeadCount = basaltShape.HeadCount,
					HeadCountKv = basaltShape.HeadCountKv,
					SlidingWindow = basaltShape.SlidingWindow,
					SlidingWindowLayers = basaltShape.SlidingWindowLayers,
					KeyLength = basaltShape.KeyLength,
					ValueLength = basaltShape.ValueLength,
					LoopCount = basaltShape.LoopCount,
					LoopStart = basaltShape.LoopStart,
					LoopEnd = basaltShape.LoopEnd,
				};
			}
		}
		var drafter = FindDrafterFor(modelPath);
		bool hybridKv = (ggufModelShape?.HasSsm ?? false) || IsHybridLinearAttentionArchitecture(ggufModelShape);
		int reportedCtx = ((ggufModelShape != null && ggufModelShape.ContextLength > 0) ? ggufModelShape.ContextLength : 0);
        // For Basalt models the .basalt file embeds the source GGUF metadata in its "meta" section
        // (e.g. "inkling2.context_length"). That is the model-agnostic source of truth for the
        // context limit — different Basalt models have different limits (262,144 to 1,048,576).
        if (reportedCtx <= 0 &&
            string.Equals(Path.GetExtension(modelPath), ".basalt", StringComparison.OrdinalIgnoreCase))
        {
            reportedCtx = BasaltEngineService.ReadBasaltMaxContext(modelPath);
        }
		int modelMaxCtx = LocalVramFootprintEstimate.AdviseModelMaxContext(reportedCtx);
		// The model's TRUE native trained window (from the GGUF), used for YaRN extension
		// comparisons. AdviseModelMaxContext caps at the editor max, which would make
		// "extension" impossible when the native window already equals the editor max.
		int nativeTrainedCtx = reportedCtx > 0 ? reportedCtx : modelMaxCtx;
		double gbPer8k = EstimateKvGigabytesPer8k(ggufModelShape, fileGb, hybridKv);
		bool slidingWindowPattern = ggufModelShape != null && FullAttentionLayerPasses(ggufModelShape) > 0;
		double overheadBaseGb = (nvidia ? Math.Max(0.7, 0.45 + gpuGb * 0.035 + Math.Max(0.0, fileGb) * 0.02) : 0.6);
		double projectorGb = (visionEnabled ? ResolveVisionProjectorGigabytes(visionProjectorPath, modelPath) : 0.0);
		double visionReserveGb = (visionEnabled
			? LocalVramFootprintEstimate.VisionReserveGiB(projectorGb, visionMaxImageEdge)
			: 0.0);
		double leftoverGb = (nvidia ? Math.Max(0.2, gpuGb - fileGb - overheadBaseGb) : 1.0);
		double overheadGb = overheadBaseGb + projectorGb;
		int weightFitContext = ((nvidia && fileGb > 0.0) ? MaxContextForWeights(fileGb) : 4096);
		int gpuFitContext = (nvidia ? MaxContextForWeights(Math.Min((fileGb <= 0.0) ? (gpuGb * 0.5) : fileGb, gpuGb * 0.48)) : 4096);
		if (gpuFitContext < weightFitContext)
		{
			gpuFitContext = weightFitContext;
		}
		int contextPriorityFirst = Math.Min(modelMaxCtx, Math.Max(gpuFitContext, weightFitContext));
		contextPriorityFirst = LocalVramFootprintEstimate.SoftenSaturatedContext(
			contextPriorityFirst,
			modelMaxCtx,
			leftoverGb);
		if (visionEnabled && visionReserveGb > 0.0)
		{
			contextPriorityFirst = LocalVramFootprintEstimate.ApplyVisionContextHaircut(
				contextPriorityFirst,
				leftoverGb,
				visionReserveGb,
				modelMaxCtx);
		}
		int contextQuarterCap = Math.Min(modelMaxCtx, Math.Max(16384, modelMaxCtx / 4));
		int contextSafeDefault = ((nvidia && weightFitContext >= contextQuarterCap) ? SnapCtx(Math.Min(contextPriorityFirst, weightFitContext)) : SnapCtx(Math.Min(contextPriorityFirst, (double)contextPriorityFirst * 0.86)));
		int contextPrioritySecond = SnapCtx(Math.Min(contextPriorityFirst, Math.Max(contextSafeDefault, (double)contextPriorityFirst * 0.72)));
		int contextPriorityLower = SnapCtx(Math.Min(contextSafeDefault, Math.Max(8192.0, (double)contextSafeDefault * 0.42)));
		if (contextPrioritySecond > contextPriorityFirst)
		{
			contextPrioritySecond = contextPriorityFirst;
		}
		if (contextSafeDefault > contextPrioritySecond)
		{
			contextSafeDefault = contextPrioritySecond;
		}
		if (contextPriorityLower > contextSafeDefault)
		{
			contextPriorityLower = contextSafeDefault;
		}
		string offloadMode = OffloadAt(contextSafeDefault);
		string offloadModeAtMaxContext = OffloadAt(contextPriorityFirst);
		double weightsOnGpuGb = (offloadMode.Equals("GPU only", StringComparison.OrdinalIgnoreCase) ? fileGb : Math.Min((fileGb <= 0.0) ? (gpuGb * 0.5) : fileGb, gpuGb * 0.48));
		double headroom = (nvidia ? Math.Max(0.2, gpuGb - weightsOnGpuGb - KvGb(contextSafeDefault) - overheadGb) : 1.0);
		int batchSize = SnapBatchSize(256.0 * Math.Sqrt(Math.Max(1.0, nvidia ? gpuGb : 4.0)) * Math.Clamp(headroom / 2.0, 0.55, 1.85));
		// Micro-batch = batch, capped (see LocalPrioritySettingsCalculator.DeriveUbatch for the
		// measurements); batch ÷ 4 left prompt reading ~30% slower.
		int val = Math.Min(batchSize, LocalPrioritySettingsCalculator.UbatchCapForGpu(gpuGb));
		int maxTokens = SnapTokenOption((int)Math.Clamp((double)contextSafeDefault / 6.0, 4096.0, 16384.0));
		double systemRamGb = (double)GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1073741824.0;
		string cacheRam = ((systemRamGb >= 24.0 || headroom >= Math.Max(6.0, fileGb * 0.4)) ? "Unlimited" : SnapCacheRamMb((int)Math.Round(Math.Max(4096.0, headroom * 1024.0 * 0.55))));
		bool preferFit = nvidia && fileGb + KvGb(contextSafeDefault) + overheadGb >= gpuGb * 0.78;
		return new LocalHardwareLaunchAdvice
		{
			GpuTotalGb = gpuGb,
			ModelFileGb = fileGb,
			NvidiaAvailable = nvidia,
			CudaAvailable = nvidia && nvidiaGpuInventory.Any(row => row.Backend.Equals("CUDA", StringComparison.OrdinalIgnoreCase)),
			ContextPriorityFirst = contextPriorityFirst,
			ContextPrioritySecond = contextPrioritySecond,
			ContextSafeDefault = contextSafeDefault,
			ContextPriorityLower = contextPriorityLower,
			ModelMaxCtx = nativeTrainedCtx,
			TotalRamGb = systemRamGb,
			// q8_0 default (256 KB/token), refined per profile by the ViewModel; a sliding-window
			// model gets its own figure at q8_0 (28 Nov), since only its full-attention layers grow.
			KvBytesPerToken = slidingWindowPattern ? Math.Max(1L, (long)(gbPer8k * 1073741824.0 / 8192.0)) : 262144,
			LearnedComputeBytesPerUbatchToken = LearnedComputeFor(modelPath),
			TemplateEffortLevels = RecordedEffortLevels(modelPath),
			DrafterPath = drafter?.Path,
			DrafterSpecType = drafter?.SpecType,
			DrafterBytes = drafter?.Bytes ?? 0,
			DrafterKvBytesPerToken = drafter?.KvBytesPerToken ?? 0,
			AllowedKvCacheTypes = AllowedKvCacheTypes(),
			KvComputeBudgetGb = nvidia ? Math.Max(0.0, gpuGb - fileGb - overheadBaseGb - (visionEnabled ? visionReserveGb : 0.0)) : 0.0,
			SlidingWindowPattern = slidingWindowPattern,
			HybridKv = hybridKv,
			OffloadMode = offloadMode,
			OffloadModeAtMaxContext = offloadModeAtMaxContext,
			GpuLayers = LayersFor(offloadMode),
			BatchSize = batchSize.ToString(CultureInfo.InvariantCulture),
			UbatchSize = Math.Max(64, val).ToString(CultureInfo.InvariantCulture),
			// "nvidia" above now means "a GPU with known VRAM" from any vendor; force Flash
			// attention on only for CUDA, where it is proven. Other backends keep Auto.
			FlashAttention = (nvidia && nvidiaGpuInventory.Any(row => row.Backend.Equals("CUDA", StringComparison.OrdinalIgnoreCase)) ? "Enabled" : "Auto"),
			PreferFitEnabled = (preferFit || offloadMode.Equals("GPU + CPU", StringComparison.OrdinalIgnoreCase)),
			// From the file, not the name (28 Nov): MTP heads in the GGUF mean draft-mtp; the server
			// build's own list decides at launch (CoerceSpecTypeToServerAllowList).
			SpecType = (ggufModelShape?.NextnPredictLayers ?? 0) > 0 ? "draft-mtp" : "ngram-simple",
			HasMtpHeads = (ggufModelShape?.NextnPredictLayers ?? 0) > 0,
			RecommendedTemperature = ggufModelShape?.SamplingTemperature,
			// Not for a model with a per-layer sliding-window pattern (28 Nov): SWA full keeps the
			// whole Context on every windowed layer too (Inkling 2 Mini: 20 of 24 layers), which put
			// its 1M window out of reach; llama.cpp reuses such a cache through the context
			// checkpoints AI-FluxMux already sets.
			EnableSwaFull = hybridKv && !slidingWindowPattern,
			BasaltEngine = string.Equals(Path.GetExtension(modelPath), ".basalt", StringComparison.OrdinalIgnoreCase),
			MaxTokens = maxTokens.ToString(CultureInfo.InvariantCulture),
			CacheRam = cacheRam,
			IsMoE = (ggufModelShape?.ExpertCount ?? 0) > 0,
			ExpertCount = ggufModelShape?.ExpertCount ?? 0,
			ExpertUsedCount = ggufModelShape?.ExpertUsedCount ?? 0
		};
		double KvGb(int tokens)
		{
			return gbPer8k * ((double)Math.Max(1, tokens) / 8192.0);
		}
		static string LayersFor(string mode)
		{
			return mode.Equals("GPU only", StringComparison.OrdinalIgnoreCase) ? "999" : (mode.Equals("CPU only", StringComparison.OrdinalIgnoreCase) ? "0" : "Auto");
		}
		int SnapCtx(double tokens)
		{
			return LocalVramFootprintEstimate.SnapContextTokens(tokens, modelMaxCtx);
		}
		int MaxContextForWeights(double weightsOnGpuGb)
		{
			if (!nvidia || gbPer8k <= 0.0)
			{
				return SnapCtx(Math.Min(modelMaxCtx, 8192));
			}
			double offloadBudgetGb = gpuGb - weightsOnGpuGb - overheadGb;
			if (offloadBudgetGb < 0.15)
			{
				return 4096;
			}
			return SnapCtx(Math.Min(modelMaxCtx, 8192.0 * (offloadBudgetGb / gbPer8k) * 0.92));
		}
		string OffloadAt(int tokens)
		{
			if (!nvidia)
			{
				return "CPU only";
			}
			return (fileGb + KvGb(tokens) + overheadGb <= gpuGb + 0.05) ? "GPU only" : "GPU + CPU";
		}
	}

	private static bool IsHybridLinearAttentionArchitecture(GgufModelShape? shape)
	{
		if (shape == null)
		{
			return false;
		}
		string architecture = shape.Architecture;
		return architecture.Contains("delta", StringComparison.OrdinalIgnoreCase) || architecture.Contains("linear", StringComparison.OrdinalIgnoreCase) || architecture.Contains("gated", StringComparison.OrdinalIgnoreCase) || (shape.SlidingWindow > 0 && shape.ContextLength > 0 && shape.SlidingWindow < shape.ContextLength);
	}

	/// <summary>
	/// Layers whose KV cache grows with the Context in a model that declares a per-layer sliding-window
	/// pattern: the layers not on the window, each looped layer counted once per pass (whether
	/// llama.cpp keeps separate KV per pass is not known, so the larger figure is used). 0 when
	/// the model has no such pattern. Inkling 2 Mini: 4 of 24 layers are full attention, 2 of them
	/// inside the 3-pass loop, so 8. Sliding-window layers hold a fixed window (1,024 tokens there)
	/// unless SWA full is on.
	/// </summary>
	private static int FullAttentionLayerPasses(GgufModelShape shape)
	{
		if (shape.SlidingWindow <= 0 || shape.SlidingWindowLayers.Length == 0 || shape.BlockCount <= 0)
		{
			return 0;
		}

		var passes = 0;
		for (var layer = 0; layer < shape.BlockCount; layer++)
		{
			var windowed = layer < shape.SlidingWindowLayers.Length && shape.SlidingWindowLayers[layer];
			if (windowed)
			{
				continue;
			}

			var looped = shape.LoopCount > 1 && layer >= shape.LoopStart && layer < shape.LoopEnd;
			passes += looped ? shape.LoopCount : 1;
		}
		return passes;
	}

	private static double EstimateKvGigabytesPer8k(GgufModelShape? shape, double fileGb, bool hybridKv)
	{
		double hybridKvScale = (hybridKv ? 0.38 : 1.0);
		// A model with a per-layer sliding-window pattern (28 Nov, Inkling 2 Mini, 1M native): only
		// its full-attention layers grow with the Context, at the declared key and value lengths.
		// Counting every layer at the full Context made 1M look like ~60 GB, so it was never offered.
		// Other models (Qwen's hybrid scale was calibrated on the formula below) are unchanged.
		if (shape != null && shape.HeadCountKv > 0 && FullAttentionLayerPasses(shape) is var fullLayers and > 0)
		{
			int keyDim = shape.KeyLength > 0 ? shape.KeyLength : Math.Max(1, shape.EmbeddingLength / Math.Max(1, shape.HeadCount));
			int valueDim = shape.ValueLength > 0 ? shape.ValueLength : keyDim;
			double windowedBytesPer8k = (double)fullLayers * shape.HeadCountKv * (keyDim + valueDim) * 8192.0;
			return Math.Max(0.02, windowedBytesPer8k / 1073741824.0);
		}
		if (shape != null && shape.BlockCount > 0 && shape.EmbeddingLength > 0 && shape.HeadCount > 0)
		{
			int headCountKv = ((shape.HeadCountKv > 0) ? shape.HeadCountKv : shape.HeadCount);
			int headDim = Math.Max(1, shape.EmbeddingLength / Math.Max(1, shape.HeadCount));
			double kvBytesPer8k = 2.0 * (double)shape.BlockCount * (double)headCountKv * (double)headDim * 8192.0 * hybridKvScale;
			return Math.Max(0.08, kvBytesPer8k / 1073741824.0);
		}
		double fallbackKvGb = Math.Max(0.12, 0.28 * ((fileGb <= 0.0) ? 1.0 : (fileGb / 10.0)));
		return fallbackKvGb * hybridKvScale;
	}

	private static GgufModelShape? TryReadGgufModelShape(string modelPath)
	{
		if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
		{
			return null;
		}
		FileInfo fileInfo;
		try
		{
			fileInfo = new FileInfo(modelPath);
		}
		catch
		{
			return null;
		}
		string fullPath = Path.GetFullPath(modelPath);
		lock (_ggufShapeLock)
		{
			if (_ggufShapeCache.TryGetValue(fullPath, out GgufModelShape value) && value.FileLength == fileInfo.Length && value.LastWriteUtc == fileInfo.LastWriteTimeUtc)
			{
				return value;
			}
		}
		try
		{
			using FileStream input = new FileStream(modelPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
			using BinaryReader binaryReader = new BinaryReader(input, Encoding.UTF8, leaveOpen: true);
			byte[] array = binaryReader.ReadBytes(4);
			if (array.Length != 4 || array[0] != 71 || array[1] != 71 || array[2] != 85 || array[3] != 70)
			{
				return null;
			}
			uint version = binaryReader.ReadUInt32();
			if ((version < 1 || version > 3) ? true : false)
			{
				return null;
			}
			binaryReader.ReadUInt64();
			ulong metadataCount = binaryReader.ReadUInt64();
			if (metadataCount > 4096)
			{
				return null;
			}
			string architecture = string.Empty;
			int blockCount = 0;
			int embeddingLength = 0;
			int headCount = 0;
			int headCountKv = 0;
			int contextLength = 0;
			int slidingWindow = 0;
			int keyLength = 0;
			int valueLength = 0;
			int loopCount = 0;
			int loopStart = 0;
			int loopEnd = 0;
			bool[] slidingWindowLayers = Array.Empty<bool>();
			double? samplingTemperature = null;
			int nextnPredictLayers = 0;
			bool hasSsm = false;
			int expertCount = 0;
			int expertUsedCount = 0;
			string chatTemplate = string.Empty;
			for (ulong metadataIndex = 0uL; metadataIndex < metadataCount; metadataIndex++)
			{
				string keyName = ReadGgufString(binaryReader);
				uint type = binaryReader.ReadUInt32();
				int value2;
				if (keyName.Equals("general.architecture", StringComparison.Ordinal))
				{
					architecture = ReadGgufValueAsString(binaryReader, type);
				}
				// The model's own Jinja chat template (29 Nov): read in memory for capability
				// heuristics. Cached in memory only (never written to disk), so the raw template /
				// live media_marker never reach the workspace where the coding agent could read it
				// back and self-poison the running llama-server session.
				else if (keyName.Equals("tokenizer.chat_template", StringComparison.Ordinal))
				{
					chatTemplate = ReadGgufValueAsString(binaryReader, type);
				}
				// Per-layer arrays (28 Nov): Inkling 2 gives head counts per layer and a sliding-window
				// flag per layer. Read as scalars they were skipped, the head count stayed 0, and the
				// KV estimate fell back to a guess from the file size.
				else if (type == 9u && (keyName.EndsWith(".attention.head_count", StringComparison.Ordinal)
					|| keyName.EndsWith(".attention.head_count_kv", StringComparison.Ordinal)
					|| keyName.EndsWith(".attention.sliding_window_pattern", StringComparison.Ordinal)))
				{
					List<int> items = ReadGgufIntArray(binaryReader);
					if (keyName.EndsWith(".attention.sliding_window_pattern", StringComparison.Ordinal))
					{
						slidingWindowLayers = items.Select(item => item != 0).ToArray();
					}
					else if (items.Count > 0 && keyName.EndsWith(".attention.head_count_kv", StringComparison.Ordinal))
					{
						headCountKv = items.Max();
					}
					else if (items.Count > 0)
					{
						headCount = items.Max();
					}
				}
				// The maker's recommended temperature (28 Nov): Inkling 2 Mini and Qwen 3.8 both give 1.0;
				// llama-server already takes top-k/top-p/min-p from the file, but FluxMux always sent --temp.
				else if (type == 6u && keyName.Equals("general.sampling.temp", StringComparison.Ordinal))
				{
					float temp = binaryReader.ReadSingle();
					samplingTemperature = float.IsFinite(temp) && temp >= 0f ? Math.Round(temp, 2) : null;
				}
				else if (!TryReadGgufValueAsInt(binaryReader, type, out value2))
				{
					SkipGgufValue(binaryReader, type);
				}
				else if (keyName.EndsWith(".block_count", StringComparison.Ordinal))
				{
					blockCount = value2;
				}
				else if (keyName.EndsWith(".embedding_length", StringComparison.Ordinal))
				{
					embeddingLength = value2;
				}
				else if (keyName.EndsWith(".attention.head_count", StringComparison.Ordinal))
				{
					headCount = value2;
				}
				else if (keyName.EndsWith(".attention.head_count_kv", StringComparison.Ordinal))
				{
					headCountKv = value2;
				}
				else if (keyName.EndsWith(".context_length", StringComparison.Ordinal))
				{
					contextLength = value2;
				}
				else if (keyName.EndsWith(".attention.sliding_window", StringComparison.Ordinal) || keyName.EndsWith(".sliding_window", StringComparison.Ordinal))
				{
					slidingWindow = value2;
				}
				else if (keyName.EndsWith(".attention.key_length", StringComparison.Ordinal))
				{
					keyLength = value2;
				}
				else if (keyName.EndsWith(".attention.value_length", StringComparison.Ordinal))
				{
					valueLength = value2;
				}
				else if (keyName.EndsWith(".loop.count", StringComparison.Ordinal))
				{
					loopCount = value2;
				}
				else if (keyName.EndsWith(".loop.start", StringComparison.Ordinal))
				{
					loopStart = value2;
				}
				else if (keyName.EndsWith(".loop.end", StringComparison.Ordinal))
				{
					loopEnd = value2;
				}
				else if (keyName.EndsWith(".nextn_predict_layers", StringComparison.Ordinal))
				{
					nextnPredictLayers = value2;
				}
				else if (keyName.EndsWith(".ssm.state_size", StringComparison.Ordinal))
				{
					hasSsm = value2 > 0;
				}
				else if (keyName.EndsWith(".expert_count", StringComparison.Ordinal))
				{
					expertCount = value2;
				}
				else if (keyName.EndsWith(".expert_used_count", StringComparison.Ordinal))
				{
					expertUsedCount = value2;
				}
			}
			GgufModelShape ggufModelShape = new GgufModelShape
			{
				Architecture = architecture,
				BlockCount = blockCount,
				EmbeddingLength = embeddingLength,
				HeadCount = headCount,
				HeadCountKv = headCountKv,
				ContextLength = contextLength,
				SlidingWindow = slidingWindow,
				SlidingWindowLayers = slidingWindowLayers,
				KeyLength = keyLength,
				ValueLength = valueLength,
				LoopCount = loopCount,
				LoopStart = loopStart,
				SamplingTemperature = samplingTemperature,
				NextnPredictLayers = nextnPredictLayers,
				HasSsm = hasSsm,
				ExpertCount = expertCount,
				ExpertUsedCount = expertUsedCount,
				LoopEnd = loopEnd,
				FileLength = fileInfo.Length,
				LastWriteUtc = fileInfo.LastWriteTimeUtc,
				ChatTemplate = chatTemplate
			};
			lock (_ggufShapeLock)
			{
				_ggufShapeCache[fullPath] = ggufModelShape;
			}
			return ggufModelShape;
		}
		catch
		{
			return null;
		}
	}

	private static string ReadGgufString(BinaryReader reader)
	{
		ulong byteCount = reader.ReadUInt64();
		if (byteCount > 1000000)
		{
			throw new InvalidDataException("GGUF string too large.");
		}
		byte[] bytes = reader.ReadBytes((int)byteCount);
		return Encoding.UTF8.GetString(bytes);
	}

	private static string ReadGgufValueAsString(BinaryReader reader, uint type)
	{
		if (type == 8)
		{
			return ReadGgufString(reader);
		}
		SkipGgufValue(reader, type);
		return string.Empty;
	}

	/// <summary>Reads a GGUF array of numbers or booleans (true = 1); other element types are skipped and give an empty list.</summary>
	private static List<int> ReadGgufIntArray(BinaryReader reader)
	{
		uint elementType = reader.ReadUInt32();
		ulong count = reader.ReadUInt64();
		if (count > 1000000)
		{
			throw new InvalidDataException("GGUF array too large.");
		}
		var items = new List<int>((int)count);
		for (ulong index = 0uL; index < count; index++)
		{
			if (elementType == 7u)
			{
				items.Add(reader.ReadByte());
			}
			else if (TryReadGgufValueAsInt(reader, elementType, out int item))
			{
				items.Add(item);
			}
			else
			{
				SkipGgufValue(reader, elementType);
			}
		}
		return elementType == 7u || items.Count == (int)count ? items : new List<int>();
	}

	private static bool TryReadGgufValueAsInt(BinaryReader reader, uint type, out int value)
	{
		value = 0;
		switch (type)
		{
		case 0u:
			value = reader.ReadByte();
			return true;
		case 1u:
			value = reader.ReadSByte();
			return true;
		case 2u:
			value = reader.ReadUInt16();
			return true;
		case 3u:
			value = reader.ReadInt16();
			return true;
		case 4u:
			value = (int)Math.Min(2147483647u, reader.ReadUInt32());
			return true;
		case 5u:
			value = reader.ReadInt32();
			return true;
		case 10u:
			value = (int)Math.Min(2147483647uL, reader.ReadUInt64());
			return true;
		case 11u:
			value = (int)Math.Clamp(reader.ReadInt64(), -2147483648L, 2147483647L);
			return true;
		default:
			return false;
		}
	}

	private static void SkipGgufValue(BinaryReader reader, uint type)
	{
		switch (type)
		{
		case 0u:
		case 1u:
		case 7u:
			reader.ReadByte();
			break;
		case 2u:
		case 3u:
			reader.ReadUInt16();
			break;
		case 4u:
		case 5u:
		case 6u:
			reader.ReadUInt32();
			break;
		case 8u:
			ReadGgufString(reader);
			break;
		case 9u:
		{
			uint type2 = reader.ReadUInt32();
			ulong count = reader.ReadUInt64();
			if (count > 1000000)
			{
				throw new InvalidDataException("GGUF array too large.");
			}
			for (ulong index = 0uL; index < count; index++)
			{
				SkipGgufValue(reader, type2);
			}
			break;
		}
		case 10u:
		case 11u:
		case 12u:
			reader.ReadUInt64();
			break;
		default:
			throw new InvalidDataException("Unknown GGUF value type.");
		}
	}

	private static int SnapTokenOption(int value)
	{
		int[] source = new int[5] { 2048, 4096, 8192, 16384, 32768 };
		return source.OrderBy((int option) => Math.Abs(option - Math.Clamp(value, 2048, 32768))).First();
	}

	private static int SnapContextTokens(double tokens)
		=> LocalVramFootprintEstimate.SnapContextTokens(tokens);

	private double ResolveVisionProjectorGigabytes(string? visionProjectorPath, string modelPath)
	{
		try
		{
			string resolved = ResolveVisionProjectorPath(visionProjectorPath ?? string.Empty, modelPath, null);
			if (!string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved))
			{
				return Math.Max(
					LocalVramFootprintEstimate.ProjectorGiB,
					(double)new FileInfo(resolved).Length / 1073741824.0);
			}
		}
		catch
		{
		}

		return LocalVramFootprintEstimate.ProjectorGiB;
	}

	private static int SnapBatchSize(double value)
	{
		double a = Math.Clamp(value, 64.0, 2048.0);
		double value2 = Math.Pow(2.0, Math.Round(Math.Log(a, 2.0)));
		return (int)Math.Clamp(value2, 64.0, 2048.0);
	}

	private static string SnapCacheRamMb(int megabytes)
	{
		int[] source = new int[3] { 4096, 8192, 16384 };
		return source.OrderBy((int option) => Math.Abs(option - Math.Max(4096, megabytes))).First().ToString(CultureInfo.InvariantCulture);
	}

	private static JsonObject ResolveCloudProfile(JsonObject root, string provider, string model, string variant)
	{
		if (string.IsNullOrWhiteSpace(variant) || variant.Trim().Equals("Base (read-only)", StringComparison.OrdinalIgnoreCase) || variant.Trim().Equals("(defaults)", StringComparison.OrdinalIgnoreCase))
		{
			return new JsonObject();
		}
		if (!(root["CloudProfiles"] is JsonObject jsonObject))
		{
			return new JsonObject();
		}
		string value = (provider ?? string.Empty).Trim();
		string value2 = (model ?? string.Empty).Trim();
		string value3 = (string.IsNullOrWhiteSpace(variant) ? "Variant 1" : variant.Trim());
		JsonObject jsonObject2 = null;
		JsonObject jsonObject3 = null;
		foreach (KeyValuePair<string, JsonNode> item in jsonObject)
		{
			string profileKey = item.Key ?? string.Empty;
			string[] array = profileKey.Split("::", 3, StringSplitOptions.TrimEntries);
			if (array.Length < 2)
			{
				continue;
			}
			string keyProvider = array[0];
			string keyModel = array[1];
			string keyVariant = ((array.Length >= 3) ? array[2] : "Variant 1");
			if (keyProvider.Equals(value, StringComparison.OrdinalIgnoreCase) && keyModel.Equals(value2, StringComparison.OrdinalIgnoreCase) && item.Value is JsonObject jsonObject4)
			{
				if (jsonObject2 == null)
				{
					jsonObject2 = jsonObject4;
				}
				if (keyVariant.Equals("Variant 1", StringComparison.OrdinalIgnoreCase) && jsonObject3 == null)
				{
					jsonObject3 = jsonObject4;
				}
				if (keyVariant.Equals(value3, StringComparison.OrdinalIgnoreCase))
				{
					return jsonObject4;
				}
			}
		}
		return jsonObject3 ?? jsonObject2 ?? new JsonObject();
	}

	private static int GetProfileInt(JsonObject profile, string key, int fallback)
	{
		string s = GetString(profile, key);
		int result;
		return (int.TryParse(s, out result) && result > 0) ? result : fallback;
	}

	private static double GetProfileDouble(JsonObject profile, string key, double fallback)
	{
		string s = GetString(profile, key);
		double result;
		return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out result) ? result : fallback;
	}

	private static string QuoteArg(string value)
	{
		if (string.IsNullOrWhiteSpace(value))
		{
			return "\"\"";
		}
		return (value.IndexOfAny(new char[3] { ' ', '\t', '"' }) >= 0) ? ("\"" + value.Replace("\"", "\\\"") + "\"") : value;
	}

	private static JsonObject LoadJson(string path)
	{
		if (!File.Exists(path))
		{
			return new JsonObject();
		}
		try
		{
			JsonNode jsonNode = JsonNode.Parse(File.ReadAllText(path));
			return (jsonNode as JsonObject) ?? new JsonObject();
		}
		catch
		{
			return new JsonObject();
		}
	}

	private static string NormalizeTelemetryToken(string value)
	{
		string normalized = (value ?? string.Empty).Trim();
		if (string.IsNullOrWhiteSpace(normalized))
		{
			return string.Empty;
		}
		return normalized.Replace("::", "_").Replace("\r", " ").Replace("\n", " ");
	}

	private static string BuildLocalLaunchTelemetryKey(string model, string variant)
	{
		return NormalizeTelemetryToken(model) + "::" + CanonicalLaunchTelemetryVariant(variant);
	}

	private static string CanonicalLaunchTelemetryVariant(string? variant)
	{
		string trimmed = (variant ?? string.Empty).Trim();
		// IMPORTANT: "Variant 1" is a REAL variant name (the first user-created variant of a
		// model), NOT a synonym for the base profile. The LocalProfiles config keys use the raw
		// variant name (e.g. "model.gguf::Variant 1"), and RecordLocalLaunchTelemetry writes
		// under that same raw name. If we mapped "Variant 1" → "(defaults)" here, the read key
		// would be "model.gguf::(defaults)" while the write key was "model.gguf::Variant 1",
		// so GetLocalLaunchEstimateMs would never find the recorded samples and the countdown
		// would always fall back to the 200-second default (or show no estimate at all).
		// Only the true base-profile display names map to "(defaults)".
		if (string.IsNullOrWhiteSpace(trimmed) || trimmed.Equals("(defaults)", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("Base (read-only)", StringComparison.OrdinalIgnoreCase))
		{
			return "(defaults)";
		}
		return NormalizeTelemetryToken(trimmed);
	}

	private static string FormatDurationMs(int milliseconds)
	{
		if (milliseconds < 1000)
		{
			return milliseconds + " ms";
		}
		return ((double)milliseconds / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + " s";
	}


	/// <summary>
	/// Launch-time history (the load countdown's data) lives in its OWN file,
	/// <c>local_launch_telemetry.json</c> next to the config, for the same reason as
	/// <see cref="LastLaunchedLocalPath"/>: <c>FluxMuxConfigService.Save()</c> rewrites the whole
	/// main config from the copy MainViewModel loaded at start-up, so history written into
	/// <c>FluxMuxMeta.LocalLaunchTelemetry</c> was put back to its start-up state by the next
	/// settings save. Seen 24 Nov: loads of 11-16 s all day, yet the running profile's history
	/// still dated from 27 Oct, so the countdown never followed recent loads. The old key is
	/// copied over once (<see cref="LoadLaunchTelemetry"/>) and then left alone in the config.
	/// </summary>
	private string LocalLaunchTelemetryPath
		=> Path.Combine(Path.GetDirectoryName(_configPath) ?? AppContext.BaseDirectory, "local_launch_telemetry.json");

	/// <summary>The launch history (key → entry), creating the file from the config's old key once.</summary>
	private JsonObject LoadLaunchTelemetry()
	{
		var path = LocalLaunchTelemetryPath;
		if (File.Exists(path))
		{
			return LoadJsonCached(path);
		}

		var migrated = new JsonObject();
		try
		{
			if (LoadJsonCached(_configPath)["FluxMuxMeta"]?["LocalLaunchTelemetry"] is JsonObject old)
			{
				migrated = (JsonObject)old.DeepClone();
			}
		}
		catch
		{
		}

		SaveLaunchTelemetry(migrated);
		return migrated;
	}

	private void SaveLaunchTelemetry(JsonObject telemetry)
	{
		var path = LocalLaunchTelemetryPath;
		AtomicFile.WriteAllTextResilient(path, telemetry.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
		DateTime written = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.UtcNow;
		lock (_jsonCacheLock)
		{
			_jsonCache[path] = (written, telemetry);
		}
	}

	private JsonObject? GetLocalLaunchTelemetryEntry(string model, string variant)
	{
		JsonObject jsonObject3 = LoadLaunchTelemetry();
		string propertyName = BuildLocalLaunchTelemetryKey(model, variant);
		System.Diagnostics.Debug.WriteLine($"[LaunchTelemetry] GetLocalLaunchTelemetryEntry: looking for key='{propertyName}'");
		var entry = jsonObject3[propertyName] as JsonObject;
		if (entry != null)
		{
			System.Diagnostics.Debug.WriteLine("[LaunchTelemetry] GetLocalLaunchTelemetryEntry: found (exact match)");
			return entry;
		}

		// Fallback: handle pre-existing telemetry recorded under the OLD key format, where
		// "Variant 1" was mapped to "(defaults)" (or vice versa). This ensures previously
		// recorded launch history is still found after the key-normalization fix.
		string modelToken = NormalizeTelemetryToken(model);
		string variantToken = CanonicalLaunchTelemetryVariant(variant);
		string alternateVariant = variantToken.Equals("(defaults)", StringComparison.OrdinalIgnoreCase)
			? "Variant_1"
			: variantToken.Equals("Variant_1", StringComparison.OrdinalIgnoreCase)
				? "(defaults)"
				: string.Empty;
		if (!string.IsNullOrEmpty(alternateVariant))
		{
			string alternateKey = modelToken + "::" + alternateVariant;
			System.Diagnostics.Debug.WriteLine($"[LaunchTelemetry] GetLocalLaunchTelemetryEntry: trying alternate key='{alternateKey}'");
			entry = jsonObject3[alternateKey] as JsonObject;
			if (entry != null)
			{
				System.Diagnostics.Debug.WriteLine("[LaunchTelemetry] GetLocalLaunchTelemetryEntry: found (alternate key)");
				return entry;
			}
		}

		System.Diagnostics.Debug.WriteLine("[LaunchTelemetry] GetLocalLaunchTelemetryEntry: not found");
		return null;
	}

	public int GetLocalLaunchWarmupBudgetMs(string model, string variant)
	{
		try
		{
			JsonObject localLaunchTelemetryEntry = GetLocalLaunchTelemetryEntry(model, variant);
			int slowestMs = ParseInt(localLaunchTelemetryEntry?["slowest_ms"]?.ToString() ?? string.Empty, 0);
			int medianMs = ParseInt(localLaunchTelemetryEntry?["median_ms"]?.ToString() ?? string.Empty, 0);
			int fastestMs = ParseInt(localLaunchTelemetryEntry?["fastest_ms"]?.ToString() ?? string.Empty, 0);
			// Use the MEDIAN as the base for the warmup budget, not the slowest. The slowest is
			// an outlier (e.g., a one-time system hiccup, a cold load after a reboot, or a launch
			// the user waited on before aborting) that inflates the budget for every future launch.
			// The median tracks the typical launch time (~13-20s for this model), so the budget is
			// generous enough for a normal cold load but not stuck at a historical worst-case value.
			//
			// The headroom is 60s for normal profiles, but 120s for long-load (YaRN / extended-context
			// / GPU+CPU) profiles. A YaRN cold load can legitimately take 30–60s (model load + large
			// KV allocation into GPU+RAM), and the launch loop has to wait for the port to open, the
			// model to load, AND probe the public endpoint — all within the budget. If the previous
			// server was holding the port (eating 15s+), or the page cache is cold, the 60s headroom
			// isn't enough and the loop bails before the model is ready. The 120s headroom gives a
			// cold YaRN load the time it needs without being stuck at a historical worst-case value.
			//
			// The readiness monitor (180s deadline) will keep polling if the model takes longer.
			//
			// The readiness monitor (180s deadline) will keep polling if the model takes longer.
			int recordedMs = medianMs > 0 ? medianMs : (slowestMs > 0 ? slowestMs : fastestMs);
			if (recordedMs <= 0)
			{
				return 90000;
			}
			// Check if this is a long-load profile (YaRN / extended-context / GPU+CPU).
			bool isLongLoad = false;
			try
			{
				JsonObject root = LoadJsonCached(_configPath);
				JsonObject profile = ResolveLocalProfile(root, model, variant);
				if (profile is not null)
				{
					int ctx = GetProfileInt(profile, "OverrideContext", 0);
					string offload = GetString(profile, "LocalGpuOffloadMode");
					isLongLoad = LocalLoadingRetryPolicy.IsLongLoadProfile(ctx, offload);
				}
			}
			catch
			{
				// Best-effort; default to false.
			}
			int headroomMs = isLongLoad ? 40000 : 60000;
			int maxMs = isLongLoad ? 120000 : 180000;
			return Math.Clamp(recordedMs + headroomMs, 60000, maxMs);
		}
		catch
		{
			return 90000;
		}
	}

	public int GetLocalLaunchFastestMs(string model, string variant)
	{
		try
		{
			return Math.Max(0, ParseInt(GetLocalLaunchTelemetryEntry(model, variant)?["fastest_ms"]?.ToString() ?? string.Empty, 0));
		}
		catch
		{
			return 0;
		}
	}

	public int GetLocalLaunchEstimateMs(string model, string variant)
	{
		try
		{
			JsonObject localLaunchTelemetryEntry = GetLocalLaunchTelemetryEntry(model, variant);
			int lastMs = ParseInt(localLaunchTelemetryEntry?["last_ms"]?.ToString() ?? string.Empty, 0);
			int slowest = ParseInt(localLaunchTelemetryEntry?["slowest_ms"]?.ToString() ?? string.Empty, 0);
			int median = ParseInt(localLaunchTelemetryEntry?["median_ms"]?.ToString() ?? string.Empty, 0);
			int fastest = ParseInt(localLaunchTelemetryEntry?["fastest_ms"]?.ToString() ?? string.Empty, 0);
			System.Diagnostics.Debug.WriteLine($"[LaunchTelemetry] GetLocalLaunchEstimateMs: model={model}, variant={variant}, last={lastMs}, slowest={slowest}, median={median}, fastest={fastest}, entry={(localLaunchTelemetryEntry != null ? "found" : "null")}");
			// Use the MEDIAN for the countdown estimate, not the last launch time. The last launch
			// time (last_ms) can be an outlier (e.g., a one-time system hiccup, a cold load after
			// a reboot, or a launch the user waited on before aborting). The median tracks the
			// typical launch time (~13-20s for this model), so the "estimated time left" is
			// realistic and not stuck at a historical worst-case value.
			//
			// Fall back to slowest/median/fastest if the median is not available.
			if (median > 0)
			{
				return median;
			}
			if (lastMs > 0)
			{
				return lastMs;
			}
			if (slowest > 0)
			{
				return slowest;
			}

			return Math.Max(0, Math.Max(median, fastest));
		}
		catch
		{
			return 0;
		}
	}

	public string GetLocalLaunchTelemetrySummary(string model, string variant)
	{
		try
		{
			JsonObject localLaunchTelemetryEntry = GetLocalLaunchTelemetryEntry(model, variant);
			if (localLaunchTelemetryEntry == null)
			{
				return string.Empty;
			}
			int countdown = GetLocalLaunchEstimateMs(model, variant);
			string duration = ((countdown > 0) ? FormatDurationMs(countdown) : "n/a");
			return "Recorded cold load ~" + duration + " (warm load can finish sooner)";
		}
		catch
		{
			return string.Empty;
		}
	}

	public string GetLocalValidateSpeedSummary(string model, string variant)
	{
		try
		{
			JsonObject root = LoadJsonCached(_configPath);
			if (root["LocalProfiles"] is not JsonObject profiles)
			{
				return string.Empty;
			}

			JsonObject? settings = FindLocalProfile(profiles, model, FirstNonEmpty(variant, "(defaults)"));
			if (settings is null)
			{
				return string.Empty;
			}

			var ttftMs = ParseInt(settings["ValidateTtftMs"]?.ToString() ?? string.Empty, 0);
			var tokPerSec = ParseDouble(settings["ValidateTokensPerSecond"]?.ToString() ?? string.Empty, 0d);
			if (ttftMs <= 0 && tokPerSec <= 0)
			{
				return string.Empty;
			}

			var ttftText = ttftMs >= 1000
				? (ttftMs / 1000d).ToString("0.#", CultureInfo.InvariantCulture) + " s"
				: ttftMs.ToString(CultureInfo.InvariantCulture) + " ms";
			var speedText = tokPerSec > 0
				? tokPerSec.ToString("0.#", CultureInfo.InvariantCulture) + " tok/s"
				: string.Empty;
			return string.IsNullOrWhiteSpace(speedText)
				? "Validate probe TTFT " + ttftText
				: "Validate probe TTFT " + ttftText + " · " + speedText;
		}
		catch
		{
			return string.Empty;
		}
	}

	public string GetLocalLaunchTelemetryDetailText(string model, string variant)
	{
		try
		{
			JsonObject localLaunchTelemetryEntry = GetLocalLaunchTelemetryEntry(model, variant);
			if (localLaunchTelemetryEntry != null)
			{
				int sampleCount = ParseInt(localLaunchTelemetryEntry["sample_count"]?.ToString() ?? string.Empty, 0);
				int fastestMs = ParseInt(localLaunchTelemetryEntry["fastest_ms"]?.ToString() ?? string.Empty, 0);
				int medianMs = ParseInt(localLaunchTelemetryEntry["median_ms"]?.ToString() ?? string.Empty, 0);
				int slowestMs = ParseInt(localLaunchTelemetryEntry["slowest_ms"]?.ToString() ?? string.Empty, 0);
				int lastMs = ParseInt(localLaunchTelemetryEntry["last_ms"]?.ToString() ?? string.Empty, 0);
				string value = FirstNonEmpty(localLaunchTelemetryEntry["last_status"]?.ToString() ?? string.Empty, "ready");
				string value2 = FirstNonEmpty(localLaunchTelemetryEntry["last_updated_utc"]?.ToString() ?? string.Empty, "unknown time");
				string value3 = ((sampleCount == 1) ? "1 launch" : (sampleCount + " launches"));
				string fastestText = ((fastestMs > 0) ? FormatDurationMs(fastestMs) : "n/a");
				string slowestText = ((slowestMs > 0) ? FormatDurationMs(slowestMs) : FormatDurationMs(medianMs));
				return $"Solo launch telemetry: {value3}, cold-load countdown {slowestText}, warm-load fastest {fastestText}, median {FormatDurationMs(medianMs)}, last {FormatDurationMs(lastMs)} ({value}, {value2}). The countdown follows a cold llama-server load so a warm load can finish sooner. VRAM, drivers, and background load can still change it.";
			}
			return $"No launch history recorded yet for {model} / {FirstNonEmpty(variant, "Variant 1")}. Higher VRAM headroom, fewer background tasks, and a fresh launch after driver changes usually produce better startup times.";
		}
		catch
		{
			return $"Could not read launch history for {model} / {FirstNonEmpty(variant, "Variant 1")}. Higher VRAM headroom, fewer background tasks, and a fresh launch after driver changes usually produce better startup times.";
		}
	}

	public void RecordLocalLaunchTelemetry(string model, string variant, int elapsedMs, string status)
	{
		try
		{
			System.Diagnostics.Debug.WriteLine($"[LaunchTelemetry] Recording: model={model}, variant={variant}, elapsedMs={elapsedMs}, status={status}");
			JsonObject jsonObject2 = LoadLaunchTelemetry();
			string propertyName = BuildLocalLaunchTelemetryKey(model, variant);
			JsonObject jsonObject3 = jsonObject2[propertyName] as JsonObject;
			if (jsonObject3 == null)
			{
				jsonObject3 = (JsonObject)(jsonObject2[propertyName] = new JsonObject());
			}
			JsonArray jsonArray = jsonObject3["samples"] as JsonArray;
			if (jsonArray == null)
			{
				jsonArray = (JsonArray)(jsonObject3["samples"] = new JsonArray());
			}
			jsonArray.Add(elapsedMs);
			while (jsonArray.Count > LocalLaunchCountdownEstimate.SampleLimit)
			{
				jsonArray.RemoveAt(0);
			}
			int[] array = (from node in jsonArray
				select ParseInt(node?.ToString() ?? string.Empty, 0) into ms
				where ms > 0
				orderby ms
				select ms).ToArray();
			if (array.Length == 0)
			{
				array = new int[1] { elapsedMs };
			}
			var stats = LocalLaunchCountdownEstimate.FromSamples(array);
			int previousSlowest = ParseInt(jsonObject3["slowest_ms"]?.ToString() ?? string.Empty, 0);
			int countdownMs = LocalLaunchCountdownEstimate.CountdownMs(stats, previousSlowest);
			jsonObject3["sample_count"] = stats.Count;
			jsonObject3["last_ms"] = elapsedMs;
			jsonObject3["fastest_ms"] = stats.FastestMs;
			jsonObject3["median_ms"] = stats.MedianMs;
			jsonObject3["slowest_ms"] = countdownMs;
			jsonObject3["last_status"] = status;
			jsonObject3["last_updated_utc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
			SaveLaunchTelemetry(jsonObject2);
		}
		catch
		{
		}
	}

	/// <summary>
	/// Records the most recently successfully LAUNCHED local profile (model + variant + UTC time)
	/// in the SEPARATE file at <see cref="LastLaunchedLocalPath"/> (<c>last_launched_local.json</c>).
	/// Called on the launch-success path so that auto-load on the next startup can restore the
	/// profile the user was actually using. Recording at launch time (rather than on close) is
	/// deliberate: the app does not always exit gracefully, so a write-on-close record would be lost
	/// on crash/kill/power-loss.
	///
	/// IMPORTANT: this MUST write to the separate file, not the main fluxmux_config.json.
	/// <see cref="GetLastLaunchedLocal"/> reads from the separate file. Writing to the main config
	/// would be clobbered by FluxMuxConfigService.Save() (which rewrites the whole main config from
	/// its in-memory copy), so the record would never persist and auto-load would always fall back
	/// to the UI selection.
	/// </summary>
	public void RecordLastLaunchedLocal(string model, string variant)
	{
		if (string.IsNullOrWhiteSpace(model))
		{
			return;
		}
		try
		{
			string path = LastLaunchedLocalPath;
			JsonObject entry = new()
			{
				["model"] = model,
				["variant"] = variant ?? string.Empty,
				["utc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)
			};
			File.WriteAllText(path, entry.ToJsonString(new JsonSerializerOptions
			{
				WriteIndented = true
			}));
		}
		catch
		{
			// Best-effort record; never block the launch.
		}
	}

	private double EstimateManagedLocalReclaimableVramGiB(string modelDirectory)
	{
		if (string.IsNullOrWhiteSpace(_managedLocalModel))
		{
			return 0;
		}

		try
		{
			JsonObject root = LoadJsonCached(_configPath);
			JsonObject profile = ResolveLocalProfile(root, _managedLocalModel, _managedLocalVariant);
			double measured = GetProfileDouble(profile, "MeasuredVramGiB", 0);
			if (measured > 0)
			{
				return measured;
			}

			string path = ResolveModelPath(_managedLocalModel, modelDirectory);
			if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
			{
				return 0;
			}

			double fileGiB = new FileInfo(path).Length / 1073741824.0;
			(bool Enabled, string ProjectorPath, int MaxImageEdge) vision = ResolveProfileVision(profile, path);
			return LocalVramFootprintEstimate.EstimateGiB(profile, fileGiB, vision.Enabled);
		}
		catch
		{
			return 0;
		}
	}

	public void RecordLocalMeasuredVram(string model, string variant, double baselineGiB, double afterGiB, bool imagesOn)
	{
		double deltaGiB = Math.Max(0, Math.Round(afterGiB - baselineGiB, 2));
		if (deltaGiB <= 0)
		{
			return;
		}

		TryUpdateLocalProfileSettings(model, variant, settings =>
		{
			settings["MeasuredVramGiB"] = deltaGiB;
			settings["MeasuredVramBaselineGiB"] = Math.Round(baselineGiB, 2);
			settings["MeasuredVramAfterGiB"] = Math.Round(afterGiB, 2);
			settings["MeasuredVramUpdatedUtc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
			settings["MeasuredVramImagesOn"] = imagesOn;
		});
	}

	/// <summary>
	/// Pre-launch, cause-aware KV-headroom re-check. Compares the current free VRAM against the
	/// validate-time baseline and distinguishes two different causes, giving different advice for
	/// each:
	///   1. External VRAM contention — free VRAM dropped significantly vs. validate time
	///      (something else is using the GPU). Advice: close other GPU apps, then launch.
	///   2. Intrinsic profile pressure — free VRAM is roughly the same as at validate time, but
	///      still below the KV footprint (the profile itself is too big for this card). Advice:
	///      lower the context, enable Flash Attention, or disable offload/RAM extension. Closing
	///      apps won't help.
	/// Returns an empty string when no warning is needed.
	/// </summary>
	private string CheckPreLaunchKvHeadroom(string model, string variant, JsonObject profile, double currentFreeGiB)
	{
		try
		{
			if (currentFreeGiB <= 0)
			{
				return string.Empty;
			}

			double validateFreeGiB = GetProfileDouble(profile, "ValidateVramFreeGiB", 0);
			double measuredKvGiB = GetProfileDouble(profile, "MeasuredVramGiB", 0);

			// If there's no validate-time baseline, fall back to a simple check: is the free VRAM
			// below the measured KV footprint? If so, it's intrinsic profile pressure.
			if (validateFreeGiB <= 0)
			{
				if (measuredKvGiB > 0 && currentFreeGiB < measuredKvGiB)
				{
					return FormatIntrinsicPressureWarning(model, variant, currentFreeGiB, measuredKvGiB, validateFreeGiB);
				}

				return string.Empty;
			}

			// Free VRAM dropped significantly vs. validate time → external contention.
			bool droppedSignificantly = currentFreeGiB < validateFreeGiB * 0.5;
			if (droppedSignificantly)
			{
				return FormatExternalContentionWarning(model, variant, currentFreeGiB, validateFreeGiB, measuredKvGiB);
			}

			// Free VRAM is roughly the same as at validate time, but still below the KV footprint
			// → intrinsic profile pressure (the profile is too big for this card, not a
			// contention issue).
			if (measuredKvGiB > 0 && currentFreeGiB < measuredKvGiB)
			{
				return FormatIntrinsicPressureWarning(model, variant, currentFreeGiB, measuredKvGiB, validateFreeGiB);
			}

			return string.Empty;
		}
		catch
		{
			// Best-effort: a headroom-check failure must not break the launch.
			return string.Empty;
		}
	}

	private static string FormatExternalContentionWarning(string model, string variant, double currentFreeGiB, double validateFreeGiB, double measuredKvGiB)
	{
		string kvHint = measuredKvGiB > 0 ? $" (measured KV footprint: {measuredKvGiB:0.#} GiB)" : string.Empty;
		return $"KV headroom: free VRAM dropped from {validateFreeGiB:0.#} GiB at validate time to {currentFreeGiB:0.#} GiB now{kvHint}. " +
			"Something else is using the GPU. Close other GPU apps, then launch. " +
			"If you already assign apps to the iGPU, check for dGPU processes (browsers with hardware acceleration, video editors, etc.).";
	}

	private static string FormatIntrinsicPressureWarning(string model, string variant, double currentFreeGiB, double measuredKvGiB, double validateFreeGiB)
	{
		string baselineHint = validateFreeGiB > 0
			? $" (free VRAM is roughly the same as at validate time: {validateFreeGiB:0.#} GiB, so this is not a contention issue)"
			: string.Empty;
		return $"KV headroom: free VRAM ({currentFreeGiB:0.#} GiB) is below the measured KV footprint ({measuredKvGiB:0.#} GiB){baselineHint}. " +
			"This profile's context is too large for the available VRAM. Lower the context, enable Flash Attention, " +
			"or disable GPU+CPU offload / RAM extension. Closing other apps will not help.";
	}

	private void TryUpdateLocalProfileSettings(string model, string variant, Action<JsonObject> update)
	{
		try
		{
			JsonObject root = LoadJsonCached(_configPath);
			if (root["LocalProfiles"] is not JsonObject profiles)
			{
				return;
			}

			JsonObject? profile = FindLocalProfile(profiles, model, FirstNonEmpty(variant, "(defaults)"));
			if (profile is null)
			{
				return;
			}

			update(profile);
			File.WriteAllText(_configPath, root.ToJsonString(new JsonSerializerOptions
			{
				WriteIndented = true
			}));
			DateTime item = (File.Exists(_configPath) ? File.GetLastWriteTimeUtc(_configPath) : DateTime.UtcNow);
			lock (_jsonCacheLock)
			{
				_jsonCache[_configPath] = (item, root);
			}
		}
		catch
		{
		}
	}

	private JsonObject LoadJsonCached(string path)
	{
		DateTime dateTime = (File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue);
		lock (_jsonCacheLock)
		{
			if (_jsonCache.TryGetValue(path, out (DateTime, JsonObject) value) && value.Item1 == dateTime)
			{
				return value.Item2;
			}
			JsonObject jsonObject = LoadJson(path);
			_jsonCache[path] = (dateTime, jsonObject);
			return jsonObject;
		}
	}

	private async Task<bool> IsCloudBridgeReadyAsync(int proxyPort, CancellationToken cancellationToken)
	{
		if (proxyPort < 1 || proxyPort > 65535)
		{
			return false;
		}
		if (!IsTcpPortOpen("127.0.0.1", proxyPort))
		{
			return false;
		}
		try
		{
			using HttpResponseMessage response = await HttpClient.GetAsync($"http://127.0.0.1:{proxyPort}/health", cancellationToken);
			if (!response.IsSuccessStatusCode)
			{
				return false;
			}
			return string.Equals((JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken)) as JsonObject)?["gateway"]?.ToString(), "FluxMux", StringComparison.Ordinal);
		}
		catch
		{
			return false;
		}
	}

	private int ResolveOrchestratorPort(JsonObject root)
	{
		string s = GetString(root, "OrchestratorPort");
		int result;
		return (int.TryParse(s, out result) && result >= 1 && result <= 65535) ? result : 8080;
	}

	private void WriteProxyRuntimeStateForCloud(JsonObject configRoot, JsonObject secretsRoot, string provider, string model, int proxyPort, string phase, string details, int bridgePid)
	{
		try
		{
			string endpoint = provider switch
			{
				"Gemini" => "https://generativelanguage.googleapis.com/v1beta/openai", 
				"Anthropic" => "https://api.anthropic.com/v1/messages", 
				"Copilot GitHub" => FirstNonEmpty(GetString(configRoot, "GitHubCopilotEndpoint"), "https://api.githubcopilot.com"), 
				_ => CustomCloudProviderRegistry.IsCustomCompat(provider, configRoot)
					? FirstNonEmpty(CustomCloudProviderRegistry.GetEndpoint(configRoot, provider), "https://api.openai.com/v1")
					: FirstNonEmpty(GetString(configRoot, "OpenAiEndpoint"), "https://api.openai.com/v1"), 
			};
			var isCustomCompat = CustomCloudProviderRegistry.IsCustomCompat(provider, configRoot);
			lock (_proxyStateLock)
			{
				bool preserveLocalState = IsDualHotRouting() && IsManagedLocalAlive();
				JsonObject previous = LoadJson(_proxyRuntimeStatePath);
				JsonObject jsonObject = (preserveLocalState ? previous : new JsonObject());
				if (!preserveLocalState)
				{
					RememberLastLocalCatalog(previous, jsonObject);
					jsonObject["local_phase"] = string.Empty;
					jsonObject["local_preferred_model"] = string.Empty;
					jsonObject["local_model_path"] = string.Empty;
					jsonObject["local_context"] = string.Empty;
					jsonObject["local_profile_key"] = string.Empty;
					jsonObject["local_port"] = proxyPort + 1;
				}
				jsonObject["provider"] = provider;
				jsonObject["endpoint"] = endpoint;
				jsonObject["preferred_model"] = model;
				jsonObject["cloud_preferred_model"] = model;
				jsonObject["cloud_phase"] = phase;
				WriteLastSuccessfulCloud(jsonObject);
				jsonObject["gemini_key"] = FirstNonEmpty(GetString(secretsRoot, "GeminiApiKey"), GetString(configRoot, "GeminiApiKey"));
				jsonObject["anthropic_key"] = FirstNonEmpty(GetString(secretsRoot, "AnthropicApiKey"), GetString(configRoot, "AnthropicApiKey"));
				jsonObject["openai_key"] = FirstNonEmpty(GetString(secretsRoot, "OpenAiApiKey"), GetString(configRoot, "OpenAiApiKey"));
				jsonObject["custom_key"] = isCustomCompat
					? CustomCloudProviderRegistry.GetApiKey(secretsRoot, configRoot, provider)
					: string.Empty;
				jsonObject["custom_endpoint"] = isCustomCompat
					? CustomCloudProviderRegistry.GetEndpoint(configRoot, provider)
					: string.Empty;
				jsonObject["custom_models"] = GetString(configRoot, "CustomCompatModels");
				jsonObject["custom_auth_mode"] = isCustomCompat
					? CustomCloudProviderRegistry.GetAuthMode(configRoot, provider)
					: FirstNonEmpty(GetString(configRoot, "CustomCompatAuthMode"), "Bearer");
				jsonObject["custom_api_key_header"] = isCustomCompat
					? CustomCloudProviderRegistry.GetApiKeyHeader(configRoot, provider)
					: FirstNonEmpty(GetString(configRoot, "CustomCompatApiKeyHeader"), "Authorization");
				jsonObject["custom_models_path"] = isCustomCompat
					? CustomCloudProviderRegistry.GetModelsPath(configRoot, provider)
					: FirstNonEmpty(GetString(configRoot, "CustomCompatModelsPath"), "/models");
				jsonObject["custom_chat_path"] = isCustomCompat
					? CustomCloudProviderRegistry.GetChatPath(configRoot, provider)
					: FirstNonEmpty(GetString(configRoot, "CustomCompatChatPath"), "/chat/completions");
				jsonObject["custom_apply_openai_tweaks"] = isCustomCompat
					? CustomCloudProviderRegistry.GetApplyOpenAiTweaks(configRoot, provider)
					: ParseBool(GetString(configRoot, "CustomCompatApplyOpenAiTweaks"), fallback: true);
				jsonObject["is_custom_compat"] = isCustomCompat;
				jsonObject["copilot_key"] = FirstNonEmpty(GetString(secretsRoot, "GitHubCopilotApiKey"), GetString(configRoot, "GitHubCopilotApiKey"));
				jsonObject["copilot_endpoint"] = FirstNonEmpty(GetString(configRoot, "GitHubCopilotEndpoint"), "https://api.githubcopilot.com");
				jsonObject["temperature"] = ParseDouble(GetString(configRoot, "CloudTemperature"), 0.7);
				jsonObject["max_tokens"] = ParseInt(GetString(configRoot, "CloudMaxTokens"), 2048);
				jsonObject["context_window"] = FirstNonEmpty(GetString(configRoot, "CloudContextWindow"), "Auto");
				jsonObject["reasoning_mode"] = FirstNonEmpty(GetString(configRoot, "CloudReasoningMode"), "Balanced");
				jsonObject["gemini_thinking_mode"] = FirstNonEmpty(GetString(configRoot, "GeminiThinkingMode"), "Balanced");
				jsonObject["gemini_thinking_budget"] = ParseInt(GetString(configRoot, "GeminiThinkingBudget"), 0);
				jsonObject["anthropic_thinking_mode"] = FirstNonEmpty(GetString(configRoot, "AnthropicThinkingMode"), "Standard");
				jsonObject["openai_reasoning_effort"] = FirstNonEmpty(GetString(configRoot, "OpenAiReasoningEffort"), "Auto");
				jsonObject["copilot_reasoning_effort"] = FirstNonEmpty(GetString(configRoot, "CopilotReasoningEffort"), "Auto");
				jsonObject["response_format"] = FirstNonEmpty(GetString(configRoot, "CloudResponseFormat"), "Text");
				ApplyDiscoveredCloudTraits(jsonObject, configRoot, provider, model);
				jsonObject["bridge_pid"] = bridgePid;
				jsonObject["proxy_port"] = proxyPort;
				jsonObject["details"] = details;
				jsonObject["updatedUtc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
				ApplyResolvedProxyMode(jsonObject);
				SaveProxyRuntimeState(jsonObject);
			}
		}
		catch
		{
		}
	}

	private void WriteProxyRuntimeStateForLocal(string model, int proxyPort, int localPort, string phase, string details, int bridgePid)
	{
		try
		{
			lock (_proxyStateLock)
			{
				bool cloudAlsoHot = _requestRoutingEnabled && IsCloudRouteActive();
				JsonObject jsonObject = (cloudAlsoHot ? LoadJson(_proxyRuntimeStatePath) : new JsonObject());
				if (!cloudAlsoHot)
				{
					jsonObject["cloud_phase"] = string.Empty;
					jsonObject["cloud_preferred_model"] = string.Empty;
					jsonObject["provider"] = "Local";
					jsonObject["endpoint"] = $"http://127.0.0.1:{localPort}/v1";
				}
				jsonObject["local_port"] = localPort;
				jsonObject["local_preferred_model"] = model;
				jsonObject["local_phase"] = phase;
				jsonObject["local_reasoning"] = (string.IsNullOrWhiteSpace(_managedLocalReasoning) ? "Off" : _managedLocalReasoning);
				jsonObject["local_variant"] = FirstNonEmpty(_managedLocalVariant, "(defaults)");
				jsonObject["last_local_preferred_model"] = model;
				jsonObject["last_local_variant"] = FirstNonEmpty(_managedLocalVariant, "(defaults)");
				jsonObject["local_vision"] = _managedLocalVisionEnabled ? "Enabled" : "Disabled";
				jsonObject["local_context"] = _managedLocalContext;
				jsonObject["local_max_tokens"] = _managedLocalMaxTokens;
				// YaRN spill-compact support: stamp whether this profile opted into context
				// extension and the VRAM-resident context, so the gateway host can offer a
				// manual "compact back onto the graphics card" when the live prompt spills.
				jsonObject["local_extend_context_into_ram"] = _managedLocalExtendContextIntoRam ? "true" : "false";
				jsonObject["local_vram_context"] = _managedLocalVramContext;
				jsonObject["bridge_pid"] = bridgePid;
				jsonObject["proxy_port"] = proxyPort;
				jsonObject["details"] = details;
				jsonObject["updatedUtc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
				if (!cloudAlsoHot)
				{
					jsonObject["preferred_model"] = model;
				}
				WriteLastSuccessfulCloud(jsonObject);
				ApplyResolvedProxyMode(jsonObject);
				SaveProxyRuntimeState(jsonObject);
			}
		}
		catch
		{
		}
	}

	/// <summary>
	/// Reconciles the gateway's local routing state (local_port + local_preferred_model in
	/// Proxy_Runtime_State.json) with a local profile that is ALREADY running. This is called
	/// from the "already running" early-return path so that a re-click on a live profile keeps
	/// the gateway pointed at the model that is actually up — without it, the gateway could
	/// still be routing to a stale target and the chat would not move even though the UI shows
	/// green. Best-effort: silently no-ops on failure.
	/// </summary>
	public void ReconcileLocalRouteState(string model, int proxyPort, int localPort, string details)
	{
		WriteProxyRuntimeStateForLocal(model, proxyPort, localPort, "ready", details, GetGatewayPid());
	}

	private static string CloudTraitCacheKey(string provider, string model)
		=> (provider ?? string.Empty).Trim() + "\n" + (model ?? string.Empty).Trim();

	private void ApplyDiscoveredCloudTraits(JsonObject state, JsonObject configRoot, string provider, string model)
	{
		var profile = ResolveCloudProfile(configRoot, provider, model, string.Empty);
		var vision = GetString(profile, "CloudVisionEnabled");
		var context = GetString(profile, "CloudContextWindow");
		var maxTokens = GetString(profile, "CloudMaxTokens");
		if (_cloudCatalogTraits.TryGetValue(CloudTraitCacheKey(provider, model), out var traits))
		{
			if (string.IsNullOrWhiteSpace(vision) && traits.Vision.HasValue)
			{
				vision = traits.Vision.Value ? "Enabled" : "Disabled";
			}

			if ((string.IsNullOrWhiteSpace(context) || context.Equals("Auto", StringComparison.OrdinalIgnoreCase))
				&& traits.ContextTokens is > 0)
			{
				context = traits.ContextTokens.Value.ToString(CultureInfo.InvariantCulture);
			}

			if ((string.IsNullOrWhiteSpace(maxTokens) || maxTokens == "2048") && traits.MaxTokens is > 0)
			{
				maxTokens = traits.MaxTokens.Value.ToString(CultureInfo.InvariantCulture);
			}
		}

		if (!string.IsNullOrWhiteSpace(vision))
		{
			state["cloud_vision"] = vision;
		}

		if (!string.IsNullOrWhiteSpace(context) && !context.Equals("Auto", StringComparison.OrdinalIgnoreCase))
		{
			state["context_window"] = context;
		}

		if (!string.IsNullOrWhiteSpace(maxTokens))
		{
			state["max_tokens"] = maxTokens;
		}
	}

	private void WriteLastSuccessfulCloud(JsonObject state)
	{
		if (string.IsNullOrWhiteSpace(_lastSuccessfulCloudProvider)
			|| string.IsNullOrWhiteSpace(_lastSuccessfulCloudModel))
		{
			return;
		}

		state["last_cloud_provider"] = _lastSuccessfulCloudProvider;
		state["last_cloud_model"] = _lastSuccessfulCloudModel;
	}

	private void RememberLastSuccessfulCloudFromState(JsonObject existing)
	{
		if (!string.IsNullOrWhiteSpace(_lastSuccessfulCloudProvider)
			&& !string.IsNullOrWhiteSpace(_lastSuccessfulCloudModel))
		{
			return;
		}

		var provider = GetString(existing, "last_cloud_provider");
		var model = GetString(existing, "last_cloud_model");
		if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(model))
		{
			return;
		}

		_lastSuccessfulCloudProvider = provider;
		_lastSuccessfulCloudModel = model;
	}

	private static void RememberLastLocalCatalog(JsonObject from, JsonObject to)
	{
		if (from is null || to is null)
		{
			return;
		}

		string model = FirstNonEmpty(GetString(from, "last_local_preferred_model"), GetString(from, "local_preferred_model"));
		string variant = FirstNonEmpty(GetString(from, "last_local_variant"), GetString(from, "local_variant"));
		if (!string.IsNullOrWhiteSpace(model))
		{
			to["last_local_preferred_model"] = model;
		}

		if (!string.IsNullOrWhiteSpace(variant))
		{
			to["last_local_variant"] = variant;
		}
	}

	private void DemoteCloudFromProxyState(string reason)
	{
			lock (_proxyStateLock)
			{
				JsonObject jsonObject = LoadJson(_proxyRuntimeStatePath);
				RememberLastSuccessfulCloudFromState(jsonObject);
				jsonObject["cloud_phase"] = string.Empty;
				jsonObject["cloud_preferred_model"] = string.Empty;
				WriteLastSuccessfulCloud(jsonObject);
			jsonObject["stopped_reason"] = reason;
			jsonObject["updatedUtc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
			ApplyResolvedProxyMode(jsonObject);
			SaveProxyRuntimeState(jsonObject);
		}
	}

	private void DemoteLocalFromProxyState(string reason)
	{
		lock (_proxyStateLock)
		{
			JsonObject jsonObject = LoadJson(_proxyRuntimeStatePath);
			RememberLastLocalCatalog(jsonObject, jsonObject);
			jsonObject["local_phase"] = string.Empty;
			jsonObject["local_preferred_model"] = string.Empty;
			jsonObject["stopped_reason"] = reason;
			jsonObject["updatedUtc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
			ApplyResolvedProxyMode(jsonObject);
			SaveProxyRuntimeState(jsonObject);
		}
	}

	private void PatchProxyRoutingFlag()
	{
		lock (_proxyStateLock)
		{
			JsonObject jsonObject = LoadJson(_proxyRuntimeStatePath);
			jsonObject["updatedUtc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
			ApplyResolvedProxyMode(jsonObject);
			SaveProxyRuntimeState(jsonObject);
		}
	}

	private static string NormalizeCloudRoutingCapacity(string? value)
	{
		string normalized = (value ?? string.Empty).Trim();
		if (normalized.StartsWith("Hold", StringComparison.OrdinalIgnoreCase) || normalized.Equals("Local only", StringComparison.OrdinalIgnoreCase))
		{
			return "Hold";
		}
		if (normalized.StartsWith("Low", StringComparison.OrdinalIgnoreCase) || normalized.Contains("prefer local", StringComparison.OrdinalIgnoreCase) || normalized.Contains("de-emphas", StringComparison.OrdinalIgnoreCase))
		{
			return "Low";
		}
		return "Normal";
	}

	private void ApplyResolvedProxyMode(JsonObject state)
	{
		state["routing_enabled"] = _requestRoutingEnabled;
		state["routing_topology"] = _requestRoutingTopology;
		state["cloud_routing_capacity"] = NormalizeCloudRoutingCapacity(_cloudRoutingCapacity);
		state["endpoint_app"] = _endpointApp;
		state["local_reasoning"] = string.IsNullOrWhiteSpace(_managedLocalReasoning) ? "Off" : _managedLocalReasoning;
		if (_managedLocalMaxTokens > 0)
		{
			state["local_max_tokens"] = _managedLocalMaxTokens;
		}
		JsonArray jsonArray = new JsonArray();
		foreach (var localRequestOverlay in _localRequestOverlays)
		{
			jsonArray.Add(new JsonObject
			{
				["variant"] = localRequestOverlay.Variant,
				["temperature"] = localRequestOverlay.Temperature,
				["max_tokens"] = localRequestOverlay.MaxTokens,
				["reasoning"] = localRequestOverlay.Reasoning
			});
		}
		state["local_overlays"] = jsonArray;
		bool localReady = GetString(state, "local_phase").Equals("ready", StringComparison.OrdinalIgnoreCase);
		bool cloudReady = GetString(state, "cloud_phase").Equals("ready", StringComparison.OrdinalIgnoreCase);
		if (_requestRoutingEnabled && (localReady | cloudReady))
		{
			var resolvedMode = RequestRoutingTopology.ResolveRoutingMode(_requestRoutingEnabled, localReady, cloudReady, _requestRoutingTopology);
			if (resolvedMode == "route")
			{
				state["mode"] = "route";
				state["phase"] = "ready";
				state["preferred_model"] = FirstNonEmpty(GetString(state, "local_preferred_model"), GetString(state, "cloud_preferred_model"));
			}
			else if (resolvedMode == "local")
			{
				state["mode"] = "local";
				state["provider"] = "Local";
				state["phase"] = FirstNonEmpty(GetString(state, "local_phase"), "ready");
				state["preferred_model"] = GetString(state, "local_preferred_model");
				int localPort = ParseInt(GetString(state, "local_port"), 0);
				if (localPort > 0)
				{
					state["endpoint"] = $"http://127.0.0.1:{localPort}/v1";
				}
			}
			else
			{
				state["mode"] = "cloud";
				state["phase"] = FirstNonEmpty(GetString(state, "cloud_phase"), "ready");
				state["preferred_model"] = FirstNonEmpty(GetString(state, "cloud_preferred_model"), GetString(state, "preferred_model"));
			}
			return;
		}
		if (localReady)
		{
			state["mode"] = "local";
			state["provider"] = "Local";
			state["phase"] = GetString(state, "local_phase");
			state["preferred_model"] = GetString(state, "local_preferred_model");
			return;
		}
		if (cloudReady)
		{
			state["mode"] = "cloud";
			state["phase"] = GetString(state, "cloud_phase");
			state["preferred_model"] = FirstNonEmpty(GetString(state, "cloud_preferred_model"), GetString(state, "preferred_model"));
			return;
		}
		string localPhase = GetString(state, "local_phase");
		string cloudPhase = GetString(state, "cloud_phase");
		if (!string.IsNullOrWhiteSpace(localPhase))
		{
			state["mode"] = "local";
			state["provider"] = "Local";
			state["phase"] = localPhase;
			state["preferred_model"] = GetString(state, "local_preferred_model");
		}
		else if (!string.IsNullOrWhiteSpace(cloudPhase))
		{
			state["mode"] = "cloud";
			state["phase"] = cloudPhase;
		}
		else
		{
			state["mode"] = FirstNonEmpty(GetString(state, "mode"), "idle");
			if (string.IsNullOrWhiteSpace(GetString(state, "phase")))
			{
				state["phase"] = "idle";
			}
		}
	}

	private void SaveProxyRuntimeState(JsonObject state)
	{
		AttachLocalReloadPool(state);
		ProxyRuntimeStateSecrets.Capture(state, _proxyRuntimeSecrets);
		File.WriteAllText(_proxyRuntimeStatePath, ProxyRuntimeStateSecrets.RedactCopy(state).ToJsonString(new JsonSerializerOptions
		{
			WriteIndented = true
		}));

		// Invalidate the gateway's in-memory state cache so that the next LoadState() call
		// re-reads the state file from disk. This ensures the gateway sees the latest state
		// even when the runtime service writes to the state file directly.
		_gatewayHost?.InvalidateStateCache();
	}

	private void AttachLocalReloadPool(JsonObject state)
	{
		try
		{
			JsonObject configRoot = LoadJsonCached(_configPath);
			string modelDirectory = GetString(configRoot, "ModelDirectory");
			state["local_variant"] = FirstNonEmpty(GetString(state, "local_variant"), FirstNonEmpty(_managedLocalVariant, "(defaults)"));
			RememberLastLocalCatalog(state, state);
			state["local_reasoning"] = FirstNonEmpty(GetString(state, "local_reasoning"), string.IsNullOrWhiteSpace(_managedLocalReasoning) ? "Off" : _managedLocalReasoning);
			if (string.IsNullOrWhiteSpace(GetString(state, "local_vision")))
			{
				state["local_vision"] = _managedLocalVisionEnabled ? "Enabled" : "Disabled";
			}
			// Update local_context whenever the managed context differs from the stored one,
			// not just when it's 0. This prevents a stale local_context from persisting after a
			// profile switch (e.g. VRAM-only 213056 -> YaRN 393216), which made the gateway's
			// pre-flight blocking check misclassify the prompt as "context overflow" and Cline's
			// context bar show the wrong (smaller) context.
			//
			// GUARD (YaRN auto-load regression, 10/30): _managedLocalContext is set from the
			// *launching* profile's OverrideContext and persists in memory. If the app last
			// launched the standard VRAM profile (OverrideContext 262144), _managedLocalContext
			// stays 262144. A subsequent YaRN launch (real window 393216) would otherwise have
			// its local_context clobbered down to 262144 by the diff-check below, because the
			// stored value "differs" from the managed one. That made the gateway run a YaRN
			// profile against the wrong (smaller) window -> overflow / spill-compact / slow
			// prefill on large chats. Full-VRAM profiles were unaffected because their real
			// context ~= the managed value, so the overwrite was a no-op.
			//
			// Fix: only refresh these launch-stamped fields when the stored state actually
			// belongs to the managed model/variant. When the stored state is a *different*
			// valid profile (mid-session switch, or a stale state from another profile), leave
			// its context alone -- the launch-success path (WriteProxyRuntimeStateForLocal)
			// stamps the correct value for the profile that is actually running.
			var storedModel = GetString(state, "local_preferred_model");
			var storedVariant = FirstNonEmpty(GetString(state, "local_variant"), "(defaults)");
			var managedModel = _managedLocalModel ?? string.Empty;
			var managedVariant = FirstNonEmpty(_managedLocalVariant, "(defaults)");
			var stateBelongsToManagedProfile =
				!string.IsNullOrWhiteSpace(managedModel)
				&& managedModel.Equals(storedModel ?? string.Empty, StringComparison.OrdinalIgnoreCase)
				&& managedVariant.Equals(storedVariant, StringComparison.OrdinalIgnoreCase);
			if (_managedLocalContext > 0 && stateBelongsToManagedProfile
				&& ParseInt(GetString(state, "local_context"), 0) != _managedLocalContext)
			{
				state["local_context"] = _managedLocalContext;
			}
			// Step A (YaRN switch refresh): the VRAM-resident context and the "extend into RAM"
			// flag are only stamped at launch (WriteProxyRuntimeStateForLocal). A mid-session
			// profile switch (full-VRAM profile -> YaRN profile, or vice versa) left them stale
			// or zero, so the gateway's spill-compact offer and VRAM-boundary compact trigger
			// misbehaved on the first turns after the switch. Refresh them from the managed
			// fields whenever they differ, mirroring the local_context diff-check above. A
			// mid-launch turn already sees local_context=0 (cleared by ClearStaleLocalContextForStartup),
			// so this cannot block a switch.
			var storedExtendIntoRam = ParseBool(GetString(state, "local_extend_context_into_ram"), fallback: false);
			if (stateBelongsToManagedProfile && storedExtendIntoRam != _managedLocalExtendContextIntoRam)
			{
				state["local_extend_context_into_ram"] = _managedLocalExtendContextIntoRam ? "true" : "false";
			}
			var storedVramContext = ParseInt(GetString(state, "local_vram_context"), 0);
			if (stateBelongsToManagedProfile && storedVramContext != _managedLocalVramContext)
			{
				state["local_vram_context"] = _managedLocalVramContext;
			}
			if (ParseInt(GetString(state, "local_max_tokens"), 0) <= 0 && _managedLocalMaxTokens > 0)
			{
				state["local_max_tokens"] = _managedLocalMaxTokens;
			}

			JsonObject profiles = (configRoot["LocalProfiles"] as JsonObject) ?? new JsonObject();
			string hotModel = GetString(state, "local_preferred_model");
			string hotVariant = GetString(state, "local_variant");
			JsonObject? hotProfile = FindLocalProfile(profiles, hotModel, hotVariant);
			if (hotProfile is not null)
			{
				state["local_gpu_offload"] = GetString(hotProfile, "LocalGpuOffloadMode");
				state["local_ttft_ms"] = GetProfileInt(hotProfile, "ValidateTtftMs", 0);
			}

			JsonArray pool = new JsonArray();
			HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

			void TryAdd(string model, string variant, JsonObject? profile, bool fromQuickSelect)
			{
				model = (model ?? string.Empty).Trim();
				variant = FirstNonEmpty((variant ?? string.Empty).Trim(), "(defaults)");
				if (string.IsNullOrWhiteSpace(model))
				{
					return;
				}

				string identity = model + "::" + variant;
				if (!seen.Add(identity))
				{
					return;
				}

				if (model.Equals(hotModel, StringComparison.OrdinalIgnoreCase)
					&& variant.Equals(hotVariant, StringComparison.OrdinalIgnoreCase))
				{
					return;
				}

				if (string.IsNullOrWhiteSpace(ResolveModelPath(model, modelDirectory)))
				{
					return;
				}

				profile ??= FindLocalProfile(profiles, model, variant);
				if (!fromQuickSelect)
				{
					if (profile is null || string.IsNullOrWhiteSpace(GetString(profile, "EndpointValidatedUtc")))
					{
						return;
					}

					if (!string.IsNullOrWhiteSpace(GetString(profile, "EndpointWarning")))
					{
						return;
					}
				}

				bool vision = profile is not null && GetString(profile, "LocalVisionEnabled").Equals("Enabled", StringComparison.OrdinalIgnoreCase);
				int context = profile is null ? 0 : GetProfileInt(profile, "OverrideContext", 0);
				string reasoning = profile is null ? "Off" : FirstNonEmpty(GetString(profile, "LocalReasoning"), "Off");
				bool isDefault = variant.Equals("(defaults)", StringComparison.OrdinalIgnoreCase);
				string display = isDefault ? ("Local | " + model + " (default)") : ("Local | " + model + ": " + variant);
				pool.Add(new JsonObject
				{
					["model"] = model,
					["variant"] = variant,
					["displayName"] = display,
					["vision"] = vision ? "Enabled" : "Disabled",
					["context"] = context,
					["reasoning"] = reasoning,
					["sameGguf"] = model.Equals(hotModel, StringComparison.OrdinalIgnoreCase),
					["gpuOffload"] = profile is null ? string.Empty : GetString(profile, "LocalGpuOffloadMode"),
					["ttftMs"] = profile is null ? 0 : GetProfileInt(profile, "ValidateTtftMs", 0)
				});
			}

			if (configRoot["RouteSlots"] is JsonArray slots)
			{
				foreach (JsonObject slot in slots.OfType<JsonObject>())
				{
					if (!GetString(slot, "routeType").Equals("local", StringComparison.OrdinalIgnoreCase))
					{
						continue;
					}

					TryAdd(GetString(slot, "localModel"), GetString(slot, "localVariant"), null, fromQuickSelect: true);
				}
			}

			foreach (var entry in profiles)
			{
				string[] parts = entry.Key.Split("::");
				if (parts.Length < 2 || entry.Value is not JsonObject profile)
				{
					continue;
				}

				TryAdd(parts[0], parts[1], profile, fromQuickSelect: false);
			}

			state["local_reload_pool"] = pool;
		}
		catch
		{
		}
	}

	private static JsonObject? FindLocalProfile(JsonObject profiles, string model, string variant)
	{
		string exact = model + "::" + variant;
		if (profiles[exact] is JsonObject direct)
		{
			return direct;
		}

		foreach (var entry in profiles)
		{
			string[] parts = entry.Key.Split("::");
			if (parts.Length >= 2
				&& parts[0].Trim().Equals(model, StringComparison.OrdinalIgnoreCase)
				&& parts[1].Trim().Equals(variant, StringComparison.OrdinalIgnoreCase)
				&& entry.Value is JsonObject profile)
			{
				return profile;
			}
		}

		return null;
	}

	private int GetGatewayPid()
	{
		return _gatewayHost is { IsListening: true } ? Environment.ProcessId : 0;
	}

	private void ClearProxyRuntimeState(string stoppedReason)
	{
		try
		{
			lock (_proxyStateLock)
			{
				JsonObject previous = LoadJson(_proxyRuntimeStatePath);
				RememberLastSuccessfulCloudFromState(previous);
				JsonObject state = new JsonObject
				{
					["mode"] = "idle",
					["provider"] = string.Empty,
					["endpoint"] = string.Empty,
					["preferred_model"] = string.Empty,
					["routing_enabled"] = _requestRoutingEnabled,
					["routing_topology"] = _requestRoutingTopology,
					["cloud_routing_capacity"] = NormalizeCloudRoutingCapacity(_cloudRoutingCapacity),
					["endpoint_app"] = _endpointApp,
					["local_port"] = ((_managedProxyPort > 0) ? (_managedProxyPort + 1) : 8081),
					["local_model_path"] = string.Empty,
					["local_context"] = string.Empty,
					["local_profile_key"] = string.Empty,
					["local_phase"] = string.Empty,
					["local_preferred_model"] = string.Empty,
					["cloud_phase"] = string.Empty,
					["cloud_preferred_model"] = string.Empty,
					["bridge_pid"] = 0,
					["proxy_port"] = ((_managedProxyPort > 0) ? _managedProxyPort : 8080),
					["phase"] = "idle",
					["stopped_at"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
					["stopped_reason"] = stoppedReason,
					["updatedUtc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)
				};
				RememberLastLocalCatalog(previous, state);
				WriteLastSuccessfulCloud(state);
				SaveProxyRuntimeState(state);
			}
		}
		catch
		{
		}
	}

	private string BuildProxyExitDetail(int proxyPort, int exitCode)
	{
		string value = BuildProxyTailSummary();
		return string.IsNullOrWhiteSpace(value) ? $"Python proxy exited before opening port {proxyPort} (exit code {exitCode})." : $"Python proxy exited before opening port {proxyPort} (exit code {exitCode}): {value}";
	}

	private string BuildProxyTailSummary()
	{
		List<string> list = new List<string>();
		if (!string.IsNullOrWhiteSpace(_lastCloudProxyTail))
		{
			list.Add(_lastCloudProxyTail);
		}
		if (File.Exists(_proxyStdErrPath))
		{
			try
			{
				string stderrTail = string.Join(Environment.NewLine, from x in File.ReadLines(_proxyStdErrPath).TakeLast(6)
					where !string.IsNullOrWhiteSpace(x)
					select x);
				if (!string.IsNullOrWhiteSpace(stderrTail))
				{
					list.Add(stderrTail);
				}
			}
			catch
			{
			}
		}
		if (File.Exists(_proxyStdOutPath))
		{
			try
			{
				string stdoutTail = string.Join(Environment.NewLine, from x in File.ReadLines(_proxyStdOutPath).TakeLast(6)
					where !string.IsNullOrWhiteSpace(x)
					select x);
				if (!string.IsNullOrWhiteSpace(stdoutTail))
				{
					list.Add(stdoutTail);
				}
			}
			catch
			{
			}
		}
		return TruncateTail(string.Join(" | ", list.Where((string x) => !string.IsNullOrWhiteSpace(x)).Distinct()), 1200);
	}

	private string GetRecentUpstreamProxyError(string provider, string model, TimeSpan lookback)
	{
		if (!File.Exists(_proxyContextEventsPath))
		{
			return string.Empty;
		}
		string value = "provider=" + provider;
		string value2 = "model=" + model;
		DateTimeOffset dateTimeOffset = DateTimeOffset.UtcNow - lookback;
		DateTimeOffset? dateTimeOffset2 = null;
		string lastError = string.Empty;
		DateTimeOffset? dateTimeOffset3 = null;
		try
		{
			foreach (string item in File.ReadLines(_proxyContextEventsPath).TakeLast(500))
			{
				if (string.IsNullOrWhiteSpace(item))
				{
					continue;
				}
				JsonObject jsonObject;
				try
				{
					jsonObject = JsonNode.Parse(item) as JsonObject;
				}
				catch
				{
					continue;
				}
				if (jsonObject == null)
				{
					continue;
				}
				string eventType = jsonObject["event_type"]?.ToString() ?? string.Empty;
				string eventDetails = jsonObject["details"]?.ToString() ?? string.Empty;
				if (!eventDetails.Contains(value, StringComparison.OrdinalIgnoreCase) || !eventDetails.Contains(value2, StringComparison.OrdinalIgnoreCase))
				{
					continue;
				}
				int unixTimestamp = ParseInt(jsonObject["timestamp"]?.ToString() ?? string.Empty, 0);
				DateTimeOffset dateTimeOffset4 = ((unixTimestamp > 0) ? DateTimeOffset.FromUnixTimeSeconds(unixTimestamp) : DateTimeOffset.MinValue);
				if (dateTimeOffset4 < dateTimeOffset)
				{
					continue;
				}
				if (eventType.Equals("upstream_error", StringComparison.OrdinalIgnoreCase))
				{
					if (!dateTimeOffset2.HasValue || dateTimeOffset4 > dateTimeOffset2.Value)
					{
						dateTimeOffset2 = dateTimeOffset4;
						lastError = eventDetails;
					}
				}
				else if (eventType.Equals("upstream_ok", StringComparison.OrdinalIgnoreCase) && (!dateTimeOffset3.HasValue || dateTimeOffset4 > dateTimeOffset3.Value))
				{
					dateTimeOffset3 = dateTimeOffset4;
				}
			}
		}
		catch
		{
			return string.Empty;
		}
		if (!dateTimeOffset2.HasValue)
		{
			return string.Empty;
		}
		if (dateTimeOffset3.HasValue && dateTimeOffset3.Value >= dateTimeOffset2.Value)
		{
			return string.Empty;
		}
		return TruncateTail(lastError, 320);
	}

	private string GetRecentLocalContextOverflow(TimeSpan lookback, int currentContext)
	{
		if (!File.Exists(_proxyContextEventsPath))
		{
			return string.Empty;
		}

		DateTimeOffset cutoff = DateTimeOffset.UtcNow - lookback;
		DateTimeOffset? overflowAt = null;
		string overflowDetails = string.Empty;
		DateTimeOffset? laterOkAt = null;
		try
		{
			foreach (string item in File.ReadLines(_proxyContextEventsPath).TakeLast(500))
			{
				if (string.IsNullOrWhiteSpace(item))
				{
					continue;
				}

				JsonObject jsonObject;
				try
				{
					jsonObject = JsonNode.Parse(item) as JsonObject;
				}
				catch
				{
					continue;
				}

				if (jsonObject == null)
				{
					continue;
				}

				int unix = ParseInt(jsonObject["timestamp"]?.ToString() ?? string.Empty, 0);
				DateTimeOffset at = unix > 0 ? DateTimeOffset.FromUnixTimeSeconds(unix) : DateTimeOffset.MinValue;
				if (at < cutoff)
				{
					continue;
				}

				string eventType = jsonObject["event_type"]?.ToString() ?? string.Empty;
				if (eventType.Equals("local_context_overflow", StringComparison.OrdinalIgnoreCase))
				{
					if (!overflowAt.HasValue || at > overflowAt.Value)
					{
						overflowAt = at;
						overflowDetails = jsonObject["details"]?.ToString() ?? string.Empty;
					}
				}
				else if (eventType.Equals("upstream_ok", StringComparison.OrdinalIgnoreCase))
				{
					if (!laterOkAt.HasValue || at > laterOkAt.Value)
					{
						laterOkAt = at;
					}
				}
			}
		}
		catch
		{
			return string.Empty;
		}

		if (!overflowAt.HasValue)
		{
			return string.Empty;
		}

		if (laterOkAt.HasValue && laterOkAt.Value >= overflowAt.Value)
		{
			return string.Empty;
		}

		if (!TryFormatContextOverflowDetails(overflowDetails, out string formatted, out int used, out int overflowCtx))
		{
			return string.Empty;
		}

		if (currentContext > 0 && overflowCtx > 0 && currentContext > overflowCtx)
		{
			return string.Empty;
		}

		if (currentContext > 0 && used > 0 && currentContext >= used)
		{
			return string.Empty;
		}

		return formatted;
	}

	private static bool TryFormatContextOverflowDetails(string details, out string formatted)
		=> TryFormatContextOverflowDetails(details, out formatted, out _, out _);

	private static bool TryFormatContextOverflowDetails(string details, out string formatted, out int used, out int overflowCtx)
	{
		formatted = string.Empty;
		used = 0;
		overflowCtx = 0;
		if (string.IsNullOrWhiteSpace(details))
		{
			return false;
		}

		try
		{
			if (JsonNode.Parse(details) is JsonObject jsonObject)
			{
				used = ParseInt(jsonObject["n_prompt"]?.ToString() ?? string.Empty, 0);
				overflowCtx = ParseInt(jsonObject["n_ctx"]?.ToString() ?? string.Empty, 0);
			}
		}
		catch
		{
		}

		if (used <= 0 || overflowCtx <= 0)
		{
			used = ParseInt(ExtractTaggedInt(details, "n_prompt"), 0);
			overflowCtx = ParseInt(ExtractTaggedInt(details, "n_ctx"), 0);
		}

		if (used <= 0 || overflowCtx <= 0)
		{
			return false;
		}

		int over = Math.Max(0, used - overflowCtx);
		formatted = "request tokens " + used.ToString("N0", CultureInfo.InvariantCulture)
			+ " exceeded context " + overflowCtx.ToString("N0", CultureInfo.InvariantCulture)
			+ " by " + over.ToString("N0", CultureInfo.InvariantCulture) + ".";
		return true;
	}

	private static string ExtractTaggedInt(string details, string tag)
	{
		var match = Regex.Match(details ?? string.Empty, tag + @"\s*=\s*(\d+)", RegexOptions.IgnoreCase);
		return match.Success ? match.Groups[1].Value : string.Empty;
	}

	private static int ParseInt(string value, int fallback)
	{
		int result;
		return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out result) ? result : fallback;
	}

	private static double ParseDouble(string value, double fallback)
	{
		double result;
		return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out result) ? result : fallback;
	}

	private static bool ParseBool(string value, bool fallback)
	{
		if (string.IsNullOrWhiteSpace(value))
		{
			return fallback;
		}
		if (bool.TryParse(value, out var result))
		{
			return result;
		}
		string normalized = value.Trim().ToLowerInvariant();
		bool result2;
		switch (normalized)
		{
		case "1":
		case "yes":
		case "on":
			result2 = true;
			break;
		case "0":
		case "no":
		case "off":
			result2 = false;
			break;
		default:
			result2 = fallback;
			break;
		}
		return result2;
	}

	private static string GetCustomCompatBaseEndpoint(JsonObject root, string? provider = null)
	{
		var name = string.IsNullOrWhiteSpace(provider)
			? CustomCloudProviderRegistry.DefaultCustomProviderName
			: provider;
		string endpoint = CustomCloudProviderRegistry.GetEndpoint(root, name);
		if (!string.IsNullOrWhiteSpace(endpoint))
		{
			return endpoint;
		}
		return FirstNonEmpty(GetString(root, "OpenAiEndpoint"), "https://api.openai.com/v1");
	}

	private int StopStaleManagedProxyFromRuntimeState(bool clearStateIfStopped)
	{
		try
		{
			if (!File.Exists(_proxyRuntimeStatePath))
			{
				return 0;
			}
			JsonObject root = LoadJson(_proxyRuntimeStatePath);
			int bridgePid = ParseInt(GetString(root, "bridge_pid"), 0);
			if (bridgePid <= 0)
			{
				return 0;
			}
			if (bridgePid == Environment.ProcessId || _gatewayHost is { IsListening: true })
			{
				return 0;
			}
			Process processById = Process.GetProcessById(bridgePid);
			if (processById.HasExited)
			{
				return 0;
			}
			string processName = processById.ProcessName;
			if (!processName.Equals("python", StringComparison.OrdinalIgnoreCase)
				&& !processName.Equals("pythonw", StringComparison.OrdinalIgnoreCase)
				&& !processName.Equals("py", StringComparison.OrdinalIgnoreCase))
			{
				return 0;
			}
			processById.Kill(entireProcessTree: true);
			AppendCloudHandshakeLog($"Stopped stale managed bridge PID {bridgePid} from runtime state cache.");
			if (clearStateIfStopped)
			{
				ClearProxyRuntimeState("stale-proxy-cleanup");
			}
			return 1;
		}
		catch
		{
			return 0;
		}
	}

	private void WriteLocalRuntimeState(string modelPath, int localPort, int localPid, string phase, string details)
	{
		try
		{
			JsonObject jsonObject = new JsonObject
			{
				["mode"] = "local",
				["phase"] = phase,
				["updated_utc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
				["local_port"] = localPort,
				["local_pid"] = localPid,
				["local_model_path"] = modelPath,
				["details"] = details
			};
			File.WriteAllText(_localRuntimeStatePath, jsonObject.ToJsonString(new JsonSerializerOptions
			{
				WriteIndented = true
			}));
		}
		catch
		{
		}
	}

	private void ClearLocalRuntimeState(string stoppedReason)
	{
		try
		{
			JsonObject jsonObject = new JsonObject
			{
				["mode"] = "local",
				["phase"] = "stopped",
				["updated_utc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
				["details"] = stoppedReason,
				["local_port"] = -1,
				["local_pid"] = 0,
				["local_model_path"] = string.Empty
			};
			File.WriteAllText(_localRuntimeStatePath, jsonObject.ToJsonString(new JsonSerializerOptions
			{
				WriteIndented = true
			}));
		}
		catch
		{
		}
	}

	private int ReadLocalRuntimeStatePort()
	{
		try
		{
			if (!File.Exists(_localRuntimeStatePath))
			{
				return -1;
			}
			JsonObject root = LoadJson(_localRuntimeStatePath);
			return ParseInt(GetString(root, "local_port"), -1);
		}
		catch
		{
			return -1;
		}
	}

	private int StopStaleManagedLocalFromRuntimeState(bool clearStateIfStopped, string? targetModel = null)
	{
		try
		{
			if (!File.Exists(_localRuntimeStatePath))
			{
				return 0;
			}
			JsonObject root = LoadJson(_localRuntimeStatePath);
			if (!GetString(root, "mode").Equals("local", StringComparison.OrdinalIgnoreCase))
			{
				return 0;
			}
			int localPid = ParseInt(GetString(root, "local_pid"), 0);
			if (localPid <= 0)
			{
				return 0;
			}
			Process? localServerProcess = _localServerProcess;
			// HasExited and Id can throw Win32Exception on a stale handle.
			bool trackedAlive = false;
			int trackedPid = 0;
			if (localServerProcess != null)
			{
				try { trackedAlive = !localServerProcess.HasExited; }
				catch (Exception) { trackedAlive = false; }
				if (trackedAlive)
				{
					try { trackedPid = localServerProcess.Id; }
					catch (Exception) { trackedAlive = false; }
				}
			}
			// If the tracked process is alive and matches the PID in the runtime state, it is
			// the currently-running local model. Only skip stopping it if it is the SAME model
			// as the one being launched. If a DIFFERENT model is being launched, the current
			// model must be stopped first so its RAM/VRAM is freed (otherwise the new model
			// cannot load, or loads in a degraded mode).
			if (trackedAlive && trackedPid == localPid)
			{
				string runningModelPath = GetString(root, "local_model_path");
				string runningModelName = Path.GetFileName(runningModelPath);
				string targetModelName = Path.GetFileName(targetModel ?? string.Empty);
				if (targetModelName.Length > 0 && runningModelName.Equals(targetModelName, StringComparison.OrdinalIgnoreCase))
				{
					return 0;
				}
			}
			Process processById = Process.GetProcessById(localPid);
			// HasExited can throw Win32Exception on a stale handle.
			bool staleHasExited;
			try { staleHasExited = processById.HasExited; }
			catch (Exception) { staleHasExited = true; }
			if (staleHasExited || !IsLikelyManagedLlamaProcess(processById))
			{
				return 0;
			}
			KillProcessTree(processById);
			if (clearStateIfStopped)
			{
				ClearLocalRuntimeState("stale-local-cleanup");
			}
			return 1;
		}
		catch
		{
			return 0;
		}
	}

	private static bool IsLikelyManagedLlamaProcess(Process process)
	{
		string processName = process.ProcessName ?? string.Empty;
		if (processName.Contains("llama", StringComparison.OrdinalIgnoreCase)
			|| processName.Contains("basalt", StringComparison.OrdinalIgnoreCase))
		{
			return true;
		}
		// Basalt spawns a python subprocess tree that actually binds the serve port:
		//   basalt.exe → python.exe (venv) → python.exe (system) → basalt.exe (engine)
		// The port owner is often one of the python processes, not basalt.exe itself.
		// Recognise python processes whose command line identifies them as part of the
		// Basalt serve tree, so the stale-port killer does not skip them.
		if (processName.Contains("python", StringComparison.OrdinalIgnoreCase))
		{
			try
			{
				// Use WMI to read the command line (MainModule.FileName is just the exe path).
				using var searcher = new System.Management.ManagementObjectSearcher(
					$"SELECT CommandLine FROM Win32_Process WHERE ProcessId={process.Id}");
				foreach (System.Management.ManagementObject obj in searcher.Get())
				{
					string cl = obj["CommandLine"] as string ?? string.Empty;
					if (cl.Contains("serve.server", StringComparison.OrdinalIgnoreCase)
						|| cl.Contains("--engine-bin", StringComparison.OrdinalIgnoreCase))
					{
						return true;
					}
				}
			}
			catch
			{
				// WMI query failed; fall through to false.
			}
		}
		return false;
	}

	/// <summary>
	/// Walks up the process tree from <paramref name="process"/> to find the nearest
	/// ancestor that is a managed llama/basalt process. Returns null if no such ancestor
	/// exists or the walk fails. Used by the stale-port killer to find the root process
	/// to kill when the port is held by a child (e.g. Basalt's python subprocess).
	/// </summary>
	private static Process? FindManagedAncestor(Process process)
	{
		if (process == null) return null;
		if (IsLikelyManagedLlamaProcess(process)) return process;
		try
		{
			int currentPid;
			try { currentPid = process.Id; }
			catch { return null; }
			// Walk up at most 6 levels to avoid infinite loops.
			for (int depth = 0; depth < 6; depth++)
			{
				int? parentPid = null;
				try
				{
					using var searcher = new System.Management.ManagementObjectSearcher(
						$"SELECT ParentProcessId FROM Win32_Process WHERE ProcessId={currentPid}");
					foreach (System.Management.ManagementObject obj in searcher.Get())
					{
						if (obj["ParentProcessId"] is uint pid && pid > 0 && pid != currentPid)
						{
							parentPid = (int)pid;
							break;
						}
					}
				}
				catch { return null; }
				if (parentPid == null) return null;
				try
				{
					var parent = Process.GetProcessById(parentPid.Value);
					if (IsLikelyManagedLlamaProcess(parent)) return parent;
					currentPid = parentPid.Value;
				}
				catch { return null; }
			}
		}
		catch { return null; }
		return null;
	}

	/// <summary>
	/// Returns the server type name for the local model process (e.g., "llama-server" or "Basalt").
	/// Returns null when the process is null or the type cannot be determined.
	/// </summary>
	private static string? GetLocalServerType(Process? process)
	{
		if (process == null)
		{
			return null;
		}
		string processName = process.ProcessName ?? string.Empty;
		if (processName.Contains("basalt", StringComparison.OrdinalIgnoreCase))
		{
			return "Basalt";
		}
		if (processName.Contains("llama", StringComparison.OrdinalIgnoreCase))
		{
			return "llama-server";
		}
		return null;
	}

	/// <summary>
	/// Kills any running basalt / llama-server processes and their trees. Returns true if at
	/// least one process was killed. This is used as a fallback when the basalt process is not
	/// tracked in _localServerProcess (e.g. on application exit when the tracked handle is
	/// stale or null).
	///
	/// IMPORTANT: the basalt engine does NOT run as a process literally named "basalt".
	/// basalt.exe is a compiled launcher that spawns "python -m serve.server" (the basalt
	/// serve wrapper), which in turn spawns the actual GPU worker (another python.exe) and,
	/// for the llama-server engine, a llama-server.exe. So we must match:
	///   - "basalt"            (the launcher, when it is still alive)
	///   - "llama-server"      (the engine binary)
	///   - "python"            (ONLY when its command line is the basalt serve module,
	///                          i.e. contains "serve.server" — never a random python.exe)
	/// Killing the tree of each matched root also takes out its descendants (the python
	/// worker child of the serve wrapper), so the whole stack goes down together.
	/// </summary>
	private static bool KillRunningBasaltProcesses()
	{
		bool killedAny = false;
		try
		{
			// Candidate process names that can be part of the basalt / local-model stack.
			string[] candidateNames = { "basalt", "llama-server", "python" };
			var seen = new HashSet<int>();
			foreach (string name in candidateNames)
			{
				Process[] processes;
				try
				{
					processes = Process.GetProcessesByName(name);
				}
				catch
				{
					// Best-effort; a failed enumeration must not prevent the caller from continuing.
					continue;
				}
				foreach (var process in processes)
				{
					try
					{
						// HasExited and Id can throw Win32Exception on a stale handle.
						bool basaltHasExited;
						int basaltPid = 0;
						try { basaltHasExited = process.HasExited; }
						catch (Exception) { basaltHasExited = true; }
						if (!basaltHasExited)
						{
							try { basaltPid = process.Id; }
							catch (Exception) { basaltHasExited = true; basaltPid = 0; }
						}
						if (basaltHasExited || !seen.Add(basaltPid))
						{
							continue;
						}
						// For python.exe, only kill the basalt serve module — never an
						// unrelated python process (e.g. the user's own scripts).
						if (name.Equals("python", StringComparison.OrdinalIgnoreCase))
						{
							int procId;
							try { procId = process.Id; }
							catch (Exception) { procId = 0; }
							string cmd = procId > 0 ? SafeGetCommandLine(procId) : null;
							if (string.IsNullOrEmpty(cmd) ||
								!cmd.Contains("serve.server", StringComparison.OrdinalIgnoreCase))
							{
								continue;
							}
						}
						// HasExited can throw Win32Exception on a stale handle.
						bool killHasExited;
						try { killHasExited = process.HasExited; }
						catch (Exception) { killHasExited = true; }
						if (!killHasExited)
						{
							KillProcessTree(process);
							killedAny = true;
						}
					}
					catch
					{
						// Best-effort; a failed kill must not prevent killing the rest.
					}
					finally
					{
						process.Dispose();
					}
				}
			}
		}
		catch
		{
			// Best-effort; a failed enumeration must not prevent the caller from continuing.
		}
		return killedAny;
	}

	/// <summary>
	/// Public final sweep used on application exit. Kills every basalt / llama-server process
	/// and the basalt "python -m serve.server" worker (and their trees). This is a guaranteed
	/// last-chance cleanup: the main <see cref="ShutdownManagedRuntimesAsync"/> path can time out
	/// (it is bounded by a short Wait in the exit handler) or the tracked <c>_localServerProcess</c>
	/// handle can be stale, leaving the basalt stack (llama-server.exe + python serve.server +
	/// its worker child) alive. Calling this after the main shutdown ensures no local-model
	/// processes are orphaned when the app closes.
	/// </summary>
	public void KillAllLocalModelProcesses()
	{
		// Best-effort; the exit handler swallows any exception.
		KillRunningBasaltProcesses();
	}

	/// <summary>
	/// Returns the full command line of a process, or null when it cannot be read (e.g.
	/// access denied). Used to distinguish the basalt "python -m serve.server" worker from
	/// unrelated python.exe processes.
	/// </summary>
	private static string? SafeGetCommandLine(int pid)
	{
		try
		{
			using var searcher = new System.Management.ManagementObjectSearcher(
				$"SELECT CommandLine FROM Win32_Process WHERE ProcessId={pid}");
			using var results = searcher.Get();
			foreach (System.Management.ManagementObject obj in results)
			{
				return obj["CommandLine"] as string;
			}
		}
		catch
		{
			// Best-effort.
		}
		return null;
	}

	/// <summary>
	/// Kills the entire process tree rooted at <paramref name="root"/>. On Windows,
	/// <c>Process.Kill(entireProcessTree: true)</c> only kills the specified process and its
	/// direct children — it does NOT kill grandchildren. The basalt engine spawns a Python
	/// child process (the serve module), which may be a grandchild of the basalt process.
	/// This method walks the process tree and kills all descendants.
	/// </summary>
	private static void KillProcessTree(Process root)
	{
		if (root == null)
		{
			return;
		}
		// HasExited can throw Win32Exception ("No process is associated with this object")
		// when the process handle is stale. Treat that as "exited" and return.
		bool hasExited;
		try { hasExited = root.HasExited; }
		catch (Exception) { hasExited = true; }
		if (hasExited)
		{
			return;
		}
		try
		{
			// Collect all descendant PIDs (BFS) before killing, so we don't miss any.
			// .NET has no direct "get child processes" API, so we enumerate all processes
			// and filter by ParentProcessId (via Win32_Process).
			int rootPid;
			try { rootPid = root.Id; }
			catch (Exception) { return; }
			var toKill = new List<Process> { root };
			var visited = new HashSet<int> { rootPid };
			int index = 0;
			while (index < toKill.Count)
			{
				var current = toKill[index++];
				int currentPid;
				try { currentPid = current.Id; }
				catch (Exception) { continue; }
				try
				{
					using var searcher = new System.Management.ManagementObjectSearcher(
						$"SELECT ProcessId FROM Win32_Process WHERE ParentProcessId={currentPid}");
					using var results = searcher.Get();
					foreach (System.Management.ManagementObject obj in results)
					{
						if (obj["ProcessId"] is uint childPid)
						{
							if (visited.Add((int)childPid))
							{
								try
								{
									toKill.Add(Process.GetProcessById((int)childPid));
								}
								catch
								{
									// Process already exited; skip.
								}
							}
						}
					}
				}
				catch
				{
					// Best-effort; a failed enumeration must not prevent killing the rest.
				}
			}
			// Kill from the deepest descendants up to the root, so children don't
			// outlive their parent and get reparented to init/system.
			for (int i = toKill.Count - 1; i >= 0; i--)
			{
				try
				{
					// HasExited can throw Win32Exception on a stale handle.
					bool childHasExited;
					try { childHasExited = toKill[i].HasExited; }
					catch (Exception) { childHasExited = true; }
					if (!childHasExited)
					{
						toKill[i].Kill(entireProcessTree: true);
					}
				}
				catch
				{
					// Best-effort; a failed kill must not prevent killing the rest.
				}
				finally
				{
					toKill[i].Dispose();
				}
			}
		}
		catch
		{
			// Best-effort; never let a tree-kill failure propagate.
		}
	}

	/// <summary>
	/// Returns the PID of <paramref name="process"/> when it is associated with a running
	/// process, or 0 when it is not (null, never started, already exited, or the handle is
	/// stale). Accessing <see cref="Process.Id"/> throws
	/// <see cref="InvalidOperationException"/> ("No process is associated with this object")
	/// when the process handle is stale — e.g. the engine exited after binding the port but
	/// before the readiness probe completed. This helper lets the launch-readiness code record
	/// a runtime state without crashing the UI dispatcher thread when that happens.
	/// </summary>
	private static int SafeProcessId(Process? process)
	{
		if (process == null)
		{
			return 0;
		}
		try
		{
			return process.Id;
		}
		catch (Exception)
		{
			return 0;
		}
	}

	private static bool TryStopLocalEndpointOwnerByPort(int port, out int ownerPid, out string ownerName)
	{
		ownerPid = 0;
		ownerName = string.Empty;
		if (port < 1 || port > 65535)
		{
			return false;
		}
		try
		{
			string netstatOutput = RunShortCommand("netstat", "-ano -p tcp");
			if (string.IsNullOrWhiteSpace(netstatOutput))
			{
				return false;
			}
			string[] array = (from line in netstatOutput.Split(new char[2] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
				where line.Contains($":{port}", StringComparison.OrdinalIgnoreCase) && line.Contains("LISTENING", StringComparison.OrdinalIgnoreCase)
				select line).ToArray();
			string[] array2 = array;
			foreach (string listeningLine in array2)
			{
				string[] array3 = listeningLine.Split(new char[1] { ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
				if (array3.Length < 5 || !int.TryParse(array3[^1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) || result <= 0 || result == Environment.ProcessId)
				{
					continue;
				}
				try
				{
					Process processById = Process.GetProcessById(result);
					// HasExited can throw Win32Exception on a stale handle.
					bool ownerHasExited;
					try { ownerHasExited = processById.HasExited; }
					catch (Exception) { ownerHasExited = true; }
					if (ownerHasExited)
					{
						continue;
					}
					if (IsLikelyManagedLlamaProcess(processById))
					{
						KillProcessTree(processById);
						ownerPid = result;
						ownerName = processById.ProcessName;
						return true;
					}
					// The port is held by a process that is not directly recognised
					// (e.g. Basalt's python subprocess). Walk up the process tree to
					// find the managed ancestor (basalt.exe / llama-server.exe) and kill
					// that root instead — KillProcessTree takes the whole tree with it.
					Process? ancestor = FindManagedAncestor(processById);
					if (ancestor != null)
					{
						KillProcessTree(ancestor);
						ownerPid = ancestor.Id;
						ownerName = ancestor.ProcessName;
						return true;
					}
				}
				catch
				{
				}
			}
		}
		catch
		{
		}
		return false;
	}

	private static bool TryGetLocalEndpointOwnerByPort(int port, out int ownerPid, out string ownerName)
	{
		ownerPid = 0;
		ownerName = string.Empty;
		if (port < 1 || port > 65535)
		{
			return false;
		}
		try
		{
			string netstatOutput = RunShortCommand("netstat", "-ano -p tcp");
			if (string.IsNullOrWhiteSpace(netstatOutput))
			{
				return false;
			}
			string[] array = (from line in netstatOutput.Split(new char[2] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
				where line.Contains($":{port}", StringComparison.OrdinalIgnoreCase) && line.Contains("LISTENING", StringComparison.OrdinalIgnoreCase)
				select line).ToArray();
			string[] array2 = array;
			foreach (string listeningLine in array2)
			{
				string[] array3 = listeningLine.Split(new char[1] { ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
				if (array3.Length < 5 || !int.TryParse(array3[^1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) || result <= 0)
				{
					continue;
				}
				try
				{
					Process processById = Process.GetProcessById(result);
					// HasExited can throw Win32Exception on a stale handle.
					bool getHasExited;
					try { getHasExited = processById.HasExited; }
					catch (Exception) { getHasExited = true; }
					if (getHasExited)
					{
						continue;
					}
					ownerPid = result;
					ownerName = processById.ProcessName;
					return true;
				}
				catch
				{
				}
			}
		}
		catch
		{
		}
		return false;
	}

	private RuntimeActionResult BuildCloudFailureResult(string status, string provider, string model, string detail, string? categoryOverride = null)
	{
		string category = (string.IsNullOrWhiteSpace(categoryOverride) ? GetProviderErrorCategory(detail) : categoryOverride);
		string cloudFailureStatusText = GetCloudFailureStatusText(category, provider, model, status);
		string combinedDetail = string.IsNullOrWhiteSpace(detail)
			? cloudFailureStatusText
			: (detail.Contains(cloudFailureStatusText, StringComparison.OrdinalIgnoreCase)
				? detail.Trim()
				: cloudFailureStatusText + " " + detail.Trim());
		return new RuntimeActionResult
		{
			IsSuccess = false,
			Status = status,
			Details = combinedDetail
		};
	}

	private static string GetCloudFailureStatusText(string category, string provider, string model, string fallback)
	{
		string providerLabel = (string.IsNullOrWhiteSpace(provider) ? "Cloud provider" : provider);
		string modelLabel = (string.IsNullOrWhiteSpace(model) ? "selected model" : model);
		string result = category switch
		{
			"Authentication" => providerLabel + " rejected authentication for " + modelLabel + ".", 
			"Model availability" => providerLabel + " model route is unavailable for " + modelLabel + ".", 
			"Rate limit" => providerLabel + " rate-limited requests for " + modelLabel + ".", 
			"Quota/billing" => providerLabel + " quota or billing constraint blocked " + modelLabel + ".", 
			"Endpoint/transport" => providerLabel + " endpoint or transport path failed for " + modelLabel + ".", 
			"Provider timeout" => providerLabel + " timed out while initializing or serving " + modelLabel + ".", 
			"Dependency/missing" => $"Local dependency missing while preparing {providerLabel} route for {modelLabel}.", 
			_ => fallback, 
		};
		return result;
	}

	private static string GetProviderErrorCategory(string message)
	{
		string normalized = (message ?? string.Empty).ToLowerInvariant();
		if (string.IsNullOrWhiteSpace(normalized))
		{
			return "Provider/unknown";
		}
		if (normalized.Contains("api key") || normalized.Contains("invalid api") || normalized.Contains("unauthorized") || normalized.Contains("401") || normalized.Contains("forbidden") || normalized.Contains("403"))
		{
			return "Authentication";
		}
		if (normalized.Contains("404") || normalized.Contains("not found") || normalized.Contains("model_not_supported") || normalized.Contains("does not currently expose") || (normalized.Contains("model") && normalized.Contains("not available")) || normalized.Contains("unknown model") || normalized.Contains("does not exist"))
		{
			return "Model availability";
		}
		if (normalized.Contains("429") || normalized.Contains("rate limit") || normalized.Contains("too many requests"))
		{
			return "Rate limit";
		}
		if (normalized.Contains("quota") || normalized.Contains("billing") || (normalized.Contains("insufficient") && normalized.Contains("credit")) || normalized.Contains("payment"))
		{
			return "Quota/billing";
		}
		if (normalized.Contains("timed out") || normalized.Contains("timeout") || normalized.Contains("504"))
		{
			return "Provider timeout";
		}
		if (normalized.Contains("dns") || normalized.Contains("socket") || normalized.Contains("connection") || normalized.Contains("refused") || normalized.Contains("invalid endpoint") || normalized.Contains("no such host"))
		{
			return "Endpoint/transport";
		}
		if (normalized.Contains("llama-server") && normalized.Contains("not found"))
		{
			return "Dependency/missing";
		}
		return "Provider/unknown";
	}

	private void AppendCloudHandshakeLog(string message)
	{
		try
		{
			string line = $"[{DateTime.Now:HH:mm:ss}] {message}";
			File.AppendAllText(_proxyCloudHandshakeLogPath, line + Environment.NewLine);
		}
		catch
		{
		}
	}

	private static string GetString(JsonObject root, string key)
	{
		if (string.IsNullOrWhiteSpace(key))
		{
			return string.Empty;
		}
		try
		{
			if (root[key] is not JsonNode jsonNode)
			{
				return string.Empty;
			}
			if (jsonNode is JsonValue)
			{
				try
				{
					return jsonNode.GetValue<string>()?.Trim() ?? string.Empty;
				}
				catch
				{
					return jsonNode.ToString().Trim();
				}
			}
			return jsonNode.ToString().Trim();
		}
		catch
		{
			return string.Empty;
		}
	}

	private static string RunShortCommand(string fileName, string arguments)
		=> ExternalProcessText.RunOrEmpty(fileName, arguments, 5000);

	private static string RunGpuCommand(string fileName, string arguments)
	{
		try
		{
			using Process process = new Process
			{
				StartInfo = new ProcessStartInfo
				{
					FileName = fileName,
					Arguments = arguments,
					RedirectStandardOutput = true,
					RedirectStandardError = true,
					UseShellExecute = false,
					CreateNoWindow = true
				}
			};
			process.Start();
			if (!process.WaitForExit(7000))
			{
				try
				{
					process.Kill(entireProcessTree: true);
				}
				catch
				{
				}
				return string.Empty;
			}
			return (process.StandardOutput.ReadToEnd() + Environment.NewLine + process.StandardError.ReadToEnd()).Trim();
		}
		catch
		{
			return string.Empty;
		}
	}

	public Task<RuntimeActionResult> GetVramStatusAsync(CancellationToken cancellationToken = default(CancellationToken))
	{
		StringBuilder stringBuilder = new StringBuilder();
		List<VramProcessListItem> processItems = new List<VramProcessListItem>();
		bool nvidiaAvailable = false;
		int gpuCount = 0;
		string smiOutput = RunGpuCommand("nvidia-smi", "--query-gpu=name,memory.used,memory.free,memory.total --format=csv,noheader,nounits");
		if (!string.IsNullOrWhiteSpace(smiOutput) && !smiOutput.Contains("NVIDIA-SMI has failed") && !smiOutput.Contains("not found") && !smiOutput.Contains("is not recognized") && !smiOutput.Contains("No such file"))
		{
			nvidiaAvailable = true;
			stringBuilder.AppendLine("Graphics card memory:");
			int cardUsedMb = 0;
			string[] array = smiOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries);
			foreach (string line in array)
			{
				string[] array2 = line.Split(',');
				if (array2.Length >= 4)
				{
					gpuCount++;
					stringBuilder.AppendLine($"{array2[0].Trim()}: {array2[1].Trim()} MB used  |  {array2[3].Trim()} MB total  ({array2[2].Trim()} MB free)");
					if (int.TryParse(array2[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int usedMb))
					{
						cardUsedMb += usedMb;
					}
				}
			}

			List<GpuProcessUse> processes = CollectGpuProcessUses();
			List<GpuProcessUse> listed = processes
				.GroupBy(p => p.FriendlyName, StringComparer.OrdinalIgnoreCase)
				.Select(g => new GpuProcessUse(
					g.Key,
					g.Sum(x => x.Megabytes),
					g.Count(),
					g.Any(x => x.Megabytes <= 0),
					RawName: g.Select(x => x.RawName).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)) ?? string.Empty,
					FullPath: g.Select(x => x.FullPath).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)) ?? string.Empty))
				.OrderByDescending(x => x.Megabytes)
				.ThenBy(x => x.FriendlyName, StringComparer.OrdinalIgnoreCase)
				.ToList();
			if (listed.Count > 0)
			{
				int listedMb = 0;
				List<GpuProcessUse> userGroups = listed.Where(g => !IsGpuStabilitySensitive(g.FriendlyName)).ToList();
				List<GpuProcessUse> cautionGroups = listed.Where(g => IsGpuStabilitySensitive(g.FriendlyName)).ToList();
				foreach (GpuProcessUse group in listed)
				{
					if (group.Megabytes > 0)
					{
						listedMb += group.Megabytes;
					}
				}

				List<VramProcessListItem> listedItems = new List<VramProcessListItem>();
				foreach (GpuProcessUse group in userGroups)
				{
					listedItems.Add(ToVramProcessListItem(group, caution: false));
				}

				foreach (GpuProcessUse group in cautionGroups)
				{
					listedItems.Add(ToVramProcessListItem(group, caution: true));
				}

				int leftoverMb = cardUsedMb - listedMb;
				if (leftoverMb >= 8)
				{
					listedItems.Add(new VramProcessListItem
					{
						MemoryLabel = $"{leftoverMb} MB",
						NameLabel = "Unlisted (drivers and shared)",
						IsCaution = true,
						GpuKind = GpuKind.DiscreteVram,
						CanToggle = false
					});
				}

				processItems.AddRange(listedItems);
			}
			else
			{
				stringBuilder.AppendLine();
				stringBuilder.AppendLine("No programs reported as using this graphics card right now.");
			}
		}
		else
		{
			stringBuilder.AppendLine("NVIDIA's nvidia-smi tool is needed to list graphics-card memory by program.");
			stringBuilder.AppendLine("On AMD or Intel cards, Task Manager → Performance → GPU shows similar detail.");
		}
		string details = stringBuilder.ToString().Trim();
		return Task.FromResult(new RuntimeActionResult
		{
			IsSuccess = nvidiaAvailable,
			Status = (nvidiaAvailable ? "Graphics-card memory updated" : "Graphics-card memory detail not available"),
			Details = details,
			VramProcessItems = processItems,
			GpuCardCount = gpuCount
		});
	}

	private static bool IsGpuStabilitySensitive(string friendlyName)
	{
		return friendlyName.Equals("Windows desktop", StringComparison.OrdinalIgnoreCase)
			|| friendlyName.Equals("Windows background processes", StringComparison.OrdinalIgnoreCase)
			|| friendlyName.Equals("NVIDIA overlay", StringComparison.OrdinalIgnoreCase)
			|| friendlyName.StartsWith("Unlisted", StringComparison.OrdinalIgnoreCase);
	}

	private static VramProcessListItem ToVramProcessListItem(GpuProcessUse group, bool caution)
	{
		return new VramProcessListItem
		{
			MemoryLabel = group.Megabytes > 0 ? $"{group.Megabytes} MB" : "—",
			NameLabel = group.FriendlyName,
			RawName = group.RawName,
			FullPath = group.FullPath,
			CountLabel = FormatGpuProcessCountNote(group),
			IsCaution = caution,
			GpuKind = group.GpuKind,
			CanToggle = !IsGpuStabilitySensitive(group.FriendlyName)
				&& !WindowsGpuPreference.IsPinnedName(group.FriendlyName)
		};
	}

	private static string FormatGpuProcessCountNote(GpuProcessUse group)
	{
		if (group.InstanceCount <= 1)
		{
			return string.Empty;
		}

		string countWord = group.FriendlyName.Equals("Windows background processes", StringComparison.OrdinalIgnoreCase)
			? "instances"
			: "running";
		return $"({group.InstanceCount} {countWord})";
	}

	private sealed record GpuProcessUse(string FriendlyName, int Megabytes, int InstanceCount = 1, bool MissingAmount = false, int Pid = 0, GpuKind GpuKind = GpuKind.Unknown, string RawName = "", string FullPath = "");

	/// <summary>
	/// Resolves the full executable path for a running process. Uses WMI (Win32_Process.ExecutablePath)
	/// as the primary source because it works regardless of the calling process's elevation level.
	/// Process.MainModule.FileName throws (and returns null) when the calling process is elevated
	/// and the target process is not, which silently breaks GPU-affinity lookups. WMI is slower but
	/// reliable; MainModule is kept as a fast fallback for the common same-elevation case.
	/// </summary>
	[System.Runtime.Versioning.SupportedOSPlatform("windows")]
	private static string ResolveProcessFullPath(int pid)
	{
		if (pid <= 0)
		{
			return string.Empty;
		}

		// Primary: WMI. Works cross-elevation. Returns the exact on-disk path, which is what the
		// GPU-affinity registry keys use.
		try
		{
			using var searcher = new System.Management.ManagementObjectSearcher(
				"SELECT ExecutablePath FROM Win32_Process WHERE ProcessId = " + pid);
			using var results = searcher.Get();
			foreach (System.Management.ManagementObject mo in results)
			{
				var path = mo["ExecutablePath"]?.ToString();
				if (!string.IsNullOrWhiteSpace(path))
				{
					return path;
				}
			}
		}
		catch
		{
			// WMI failed; fall through to MainModule.
		}

		// Fallback: MainModule. Fast, but fails cross-elevation.
		try
		{
			using var proc = Process.GetProcessById(pid);
			return proc.MainModule?.FileName ?? string.Empty;
		}
		catch
		{
			return string.Empty;
		}
	}
private List<GpuProcessUse> CollectGpuProcessUses()
	{
		var windows = CollectWindowsGpuLocalUsage()
			.Select(use => (use.Pid, use.FriendlyName, use.Megabytes, use.RawName, use.FullPath));
		var compute = new List<(int Pid, string Name, int Megabytes, string RawName, string FullPath)>();
		foreach (var row in ParseNvidiaComputeApps())
		{
			// nvidia-smi sometimes reports a process but with [N/A] for memory (Mb = 0).
			// This happens on some systems where the driver doesn't expose per-process memory.
			// We still want to list these processes (so the user can toggle their GPU affinity),
			// so we treat them as having the minimum 8 MB (the threshold used by the Windows
			// counter path) rather than skipping them.
			int mb = row.Mb > 0 ? row.Mb : 8;

			// nvidia-smi only reports the process name, not the full path. Resolve the full
			// path from the running process so the GPU toggle can write the registry for the
			// correct executable (e.g. "C:\Program Files\Graphisoft\Archicad 30\node.exe"
			// instead of just "node"). Use WMI (elevation-proof) with MainModule fallback.
			string fullPath = ResolveProcessFullPath(row.Pid);

			compute.Add((row.Pid, FriendlyGpuProcessName(row.Name, row.Pid), mb, row.Name, fullPath));
		}

		return GpuProcessMemoryAggregator.UnionPreferringLargerMegabytes(windows, compute)
			.Select(entry => new GpuProcessUse(entry.Value.Name, entry.Value.Megabytes, Pid: entry.Key, GpuKind: GpuKind.DiscreteVram, RawName: entry.Value.RawName, FullPath: entry.Value.FullPath))
			.ToList();
	}

	private static List<GpuProcessUse> CollectWindowsGpuLocalUsage()
	{
		List<GpuProcessUse> result = new List<GpuProcessUse>();
		if (!OperatingSystem.IsWindows())
		{
			return result;
		}

		return CollectWindowsGpuLocalUsageCore();
	}

	/// <summary>
	/// <see cref="PerformanceCounterCategory.Exists(string)"/> can block indefinitely when the
	/// Windows performance-counter subsystem is wedged (seen after driver updates), which froze
	/// the GPU scan. Bound it to 5 s and treat a timeout as "category missing", so the scan
	/// falls back to the nvidia-smi rows alone instead of hanging.
	/// </summary>
	[System.Runtime.Versioning.SupportedOSPlatform("windows")]
	private static bool PerformanceCounterCategoryExistsWithTimeout(string category)
	{
		var existsTask = Task.Run(() =>
		{
			try
			{
				return PerformanceCounterCategory.Exists(category);
			}
			catch
			{
				return false;
			}
		});
		if (!existsTask.Wait(TimeSpan.FromSeconds(5)))
		{
			System.Diagnostics.Debug.WriteLine($"[GpuScan] PerformanceCounterCategory.Exists('{category}') timed out after 5s; skipping.");
			return false;
		}
		return existsTask.Result;
	}

	[System.Runtime.Versioning.SupportedOSPlatform("windows")]
	private static List<GpuProcessUse> CollectWindowsGpuLocalUsageCore()
	{
		List<GpuProcessUse> result = new List<GpuProcessUse>();
		try
		{
			if (!PerformanceCounterCategoryExistsWithTimeout("GPU Process Memory"))
			{
				return result;
			}

			PerformanceCounterCategory category = new PerformanceCounterCategory("GPU Process Memory");
			string[] instances = category.GetInstanceNames();
			// Read BOTH "Local Usage" (shared memory) and "Dedicated Usage" (dedicated VRAM)
			// per process and sum them. Using only "Local Usage" misses apps that use a small
			// amount of dedicated VRAM (e.g. ArchiCAD using 0.6 GiB of dedicated VRAM but only
			// 0.02 GiB of shared memory on the dGPU). The "Dedicated Usage" counter reports the
			// actual dedicated VRAM per process, which is what the user cares about.
			Dictionary<string, Dictionary<int, long>> bytesByGpuThenPid = new Dictionary<string, Dictionary<int, long>>(StringComparer.OrdinalIgnoreCase);
			foreach (string instance in instances)
			{
				if (!TryParseGpuProcessInstance(instance, out int pid, out string gpuKey) || pid <= 4)
				{
					continue;
				}

				long bytes = 0;
				// Read "Local Usage" (shared memory).
				try
				{
					using PerformanceCounter counter = new PerformanceCounter("GPU Process Memory", "Local Usage", instance, readOnly: true);
					// Warm up the counter: the first read initializes it and returns 0.
					_ = counter.NextValue();
					bytes += counter.RawValue;
				}
				catch
				{
					// Counter unavailable; fall through to Dedicated Usage.
				}

				// Read "Dedicated Usage" (dedicated VRAM).
				try
				{
					using PerformanceCounter dedicatedCounter = new PerformanceCounter("GPU Process Memory", "Dedicated Usage", instance, readOnly: true);
					// Warm up the counter: the first read initializes it and returns 0.
					_ = dedicatedCounter.NextValue();
					bytes += dedicatedCounter.RawValue;
				}
				catch
				{
					// Counter unavailable; use whatever Local Usage gave us.
				}

				if (bytes < 1)
				{
					continue;
				}

				if (!bytesByGpuThenPid.TryGetValue(gpuKey, out Dictionary<int, long>? perPid))
				{
					perPid = new Dictionary<int, long>();
					bytesByGpuThenPid[gpuKey] = perPid;
				}

				perPid[pid] = perPid.GetValueOrDefault(pid) + bytes;
			}

            Dictionary<int, long> mergedByPid = GpuProcessMemoryAggregator.MergeDedicatedGpuProcesses(
                bytesByGpuThenPid,
                ReadGpuAdapterMemoryByKey());
			if (mergedByPid.Count == 0)
			{
				return result;
			}

			const int minimumMegabytes = 8;
			foreach (KeyValuePair<int, long> entry in mergedByPid)
			{
				int mb = (int)Math.Round(entry.Value / (1024d * 1024d));
				if (mb < minimumMegabytes)
				{
					continue;
				}

				string processName = string.Empty;
				string fullPath = string.Empty;
				try
				{
					using var proc = Process.GetProcessById(entry.Key);
					processName = proc.ProcessName;
				}
				catch
				{
				}

				// Resolve the full path via WMI (elevation-proof) with MainModule fallback.
				// MainModule alone fails when the app is elevated and the target is not.
				fullPath = ResolveProcessFullPath(entry.Key);

				result.Add(new GpuProcessUse(FriendlyGpuProcessName(processName, entry.Key), mb, Pid: entry.Key, GpuKind: GpuKind.DiscreteVram, RawName: processName, FullPath: fullPath));
			}
		}
		catch
		{
		}

		return result;
	}

	[System.Runtime.Versioning.SupportedOSPlatform("windows")]
	private static Dictionary<string, (long DedicatedBytes, long SharedBytes)> ReadGpuAdapterMemoryByKey()
	{
		var result = new Dictionary<string, (long DedicatedBytes, long SharedBytes)>(StringComparer.OrdinalIgnoreCase);
		try
		{
			if (!PerformanceCounterCategoryExistsWithTimeout("GPU Adapter Memory"))
			{
				return result;
			}

			var category = new PerformanceCounterCategory("GPU Adapter Memory");
			foreach (string instance in category.GetInstanceNames())
			{
				var key = GpuProcessMemoryAggregator.NormalizeGpuKey(instance);
				if (string.IsNullOrWhiteSpace(key))
				{
					continue;
				}

				long dedicated = 0;
				long shared = 0;
				try
				{
					using var dedicatedCounter = new PerformanceCounter("GPU Adapter Memory", "Dedicated Usage", instance, readOnly: true);
					// Warm up the counter: the first read initializes it and returns 0.
					_ = dedicatedCounter.NextValue();
					dedicated = dedicatedCounter.RawValue;
				}
				catch
				{
				}

				try
				{
					using var sharedCounter = new PerformanceCounter("GPU Adapter Memory", "Shared Usage", instance, readOnly: true);
					// Warm up the counter: the first read initializes it and returns 0.
					_ = sharedCounter.NextValue();
					shared = sharedCounter.RawValue;
				}
				catch
				{
				}

				result[key] = (dedicated, shared);
			}
		}
		catch
		{
		}

		return result;
	}

	private static bool TryParseGpuProcessInstance(string instance, out int pid, out string gpuKey)
	{
		pid = 0;
		gpuKey = string.Empty;
		if (string.IsNullOrWhiteSpace(instance))
		{
			return false;
		}

		System.Text.RegularExpressions.Match match = System.Text.RegularExpressions.Regex.Match(
			instance,
			@"pid_(\d+)_luid_(0x[0-9a-fA-F]+_0x[0-9a-fA-F]+)(?:_phys_(\d+))?",
			System.Text.RegularExpressions.RegexOptions.IgnoreCase);
		if (!match.Success || !int.TryParse(match.Groups[1].Value, out pid) || pid <= 0)
		{
			return false;
		}

		gpuKey = match.Groups[2].Value;
		if (match.Groups[3].Success)
		{
			gpuKey += "_phys_" + match.Groups[3].Value;
		}

		return true;
	}

	private List<(int Pid, string Name, int Mb)> ParseNvidiaComputeApps()
	{
		List<(int Pid, string Name, int Mb)> list = new List<(int, string, int)>();
		string smiOutput = RunGpuCommand("nvidia-smi", "--query-compute-apps=pid,process_name,used_gpu_memory --format=csv,noheader,nounits");
		if (string.IsNullOrWhiteSpace(smiOutput) || smiOutput.Contains("No running compute", StringComparison.OrdinalIgnoreCase))
		{
			return list;
		}

		string[] array = smiOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries);
		foreach (string line in array)
		{
			if (line.TrimStart().StartsWith("No running", StringComparison.OrdinalIgnoreCase))
			{
				continue;
			}

			string[] parts = line.Split(',');
			if (parts.Length >= 3 && int.TryParse(parts[0].Trim(), out int pid) && pid > 0)
			{
				int mb = ParseGpuMegabytes(parts[2]);
				list.Add((pid, parts[1].Trim(), mb));
			}
		}

		return list;
	}

	private static int ParseGpuMegabytes(string? raw)
	{
		if (string.IsNullOrWhiteSpace(raw))
		{
			return 0;
		}

		string normalized = raw.Trim();
		if (normalized.Contains("N/A", StringComparison.OrdinalIgnoreCase) || normalized.Contains("Not Available", StringComparison.OrdinalIgnoreCase))
		{
			return 0;
		}

		StringBuilder digits = new StringBuilder();
		foreach (char ch in normalized)
		{
			if (char.IsDigit(ch))
			{
				digits.Append(ch);
			}
			else if (digits.Length > 0)
			{
				break;
			}
		}

		return int.TryParse(digits.ToString(), out int mb) ? mb : 0;
	}

	private static string FriendlyGpuProcessName(string processPathOrName, int pid)
	{
		string file = Path.GetFileNameWithoutExtension(processPathOrName ?? string.Empty).Trim();
		if (string.IsNullOrWhiteSpace(file))
		{
			try
			{
				file = Process.GetProcessById(pid).ProcessName;
			}
			catch
			{
				file = "Unknown program";
			}
		}

		string key = file.ToLowerInvariant();
		return key switch
		{
			"chrome" or "msedge" or "msedgewebview2" or "brave" or "opera" or "vivaldi" or "iexplore" => "Web browser",
			"firefox" => "Firefox",
			"dwm" => "Windows desktop",
			"explorer" => "File Explorer",
			"csrss" or "winlogon" or "smss" or "searchhost" or "startmenuexperiencehost" or "shellexperiencehost" or "textinputhost" or "applicationframehost" or "lockapp" or "shellhost" or "crossdeviceresume" => "Windows background processes",
			"cursor" => "Cursor",
			"code" => "VS Code",
			"devenv" => "Visual Studio",
			"llama-server" or "llama-server-cuda" => "llama-server",
			"fluxmux.avalonia" => "AI-FluxMux",
			"nvcontainer" or "nvidia web helper" or "nvidia overlay" or "nvsphelper64" => "NVIDIA overlay",
			"discord" => "Discord",
			"slack" => "Slack",
			"teams" or "ms-teams" => "Microsoft Teams",
			"mscopilot" => "Microsoft Copilot",
			"steam" or "steamwebhelper" => "Steam",
			"snagiteditor" or "snagitcapture" => "Snagit",
			"outlook" => "Outlook",
			"whatsapp.root" or "whatsapp" => "WhatsApp",
			"notepad++" => "Notepad++",
			"obs64" or "obs32" or "obs" => "OBS",
			"photoshop" => "Photoshop",
			"afterfx" => "After Effects",
			"premiere" or "adobe premiere pro" => "Premiere Pro",
			"blender" => "Blender",
			"unity" => "Unity",
			"unrealeditor" => "Unreal Editor",
			"python" or "pythonw" => "Python",
			"powershell" or "pwsh" => "PowerShell",
			_ => PrettifyProcessFileName(file)
		};
	}

	private static string PrettifyProcessFileName(string file)
	{
		if (string.IsNullOrWhiteSpace(file))
		{
			return "Unknown program";
		}

		string spaced = file.Replace('_', ' ').Replace('-', ' ').Trim();
		if (spaced.Length == 0)
		{
			return "Unknown program";
		}

		return char.ToUpperInvariant(spaced[0]) + spaced[1..];
	}


	public Task<RuntimeActionResult> GetGpuAdaptersAsync(CancellationToken cancellationToken = default(CancellationToken))
	{
		string deviceOutput = RunGpuCommand("powershell.exe", "-ExecutionPolicy Bypass -Command \"Get-PnpDevice -Class Display | Sort-Object FriendlyName | ForEach-Object { $_.FriendlyName + ' — ' + $_.Status }\"");
		List<DisplayAdapterListItem> adapterItems = new List<DisplayAdapterListItem>();
		string details;
		if (string.IsNullOrWhiteSpace(deviceOutput))
		{
			details = "No display adapters detected, or PowerShell query failed.";
		}
		else
		{
			StringBuilder labeled = new StringBuilder();
			foreach (string line in deviceOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
			{
				string trimmed = line.Trim();
				adapterItems.Add(DisplayAdapterLabeling.ParseRow(trimmed));
				labeled.AppendLine(DisplayAdapterLabeling.LabelLine(trimmed));
			}

			details = labeled.ToString().Trim();
		}

		return Task.FromResult(new RuntimeActionResult
		{
			IsSuccess = !string.IsNullOrWhiteSpace(deviceOutput),
			Status = "Display adapters refreshed",
			Details = details,
			DisplayAdapterItems = adapterItems
		});
	}

	private static string TruncateTail(string value, int max)
	{
		if (string.IsNullOrWhiteSpace(value) || value.Length <= max)
		{
			return value;
		}
		return value.Substring(value.Length - max);
	}

	/// <summary>
	/// Reads the live context-usage state written by the gateway. Returns (promptTokens,
	/// contextLimit, model) or (0, 0, "") when unavailable.
	/// </summary>
	public (int PromptTokens, int ContextLimit, string Model) ReadLocalContextUsage()
	{
		try
		{
			if (!File.Exists(_localContextUsagePath))
			{
				return (0, 0, string.Empty);
			}
			JsonObject root = LoadJson(_localContextUsagePath);
			int promptTokens = ParseInt(root["prompt_tokens"]?.ToString() ?? string.Empty, 0);
			int contextLimit = ParseInt(root["context_limit"]?.ToString() ?? string.Empty, 0);
			string model = root["model"]?.ToString() ?? string.Empty;
			return (promptTokens, contextLimit, model);
		}
		catch
		{
			return (0, 0, string.Empty);
		}
	}

	/// <summary>
	/// Writes the live context-usage state that the UI's "Context" gauge reads. Invoked by the
	/// gateway (via <c>ReportContextUsage</c>) each turn after the model's real prompt-token
	/// count is measured. The <paramref name="contextLimit"/> is the gateway's live
	/// <c>local_context</c> for the currently-loaded profile, so the gauge denominator tracks
	/// profile switches instead of staying frozen at a stale value.
	/// </summary>
	private void WriteLocalContextUsage(int promptTokens, int contextLimit, string model, int activeSlotCount = 0)
	{
		lock (_localContextUsageGate)
		{
			try
			{
				JsonObject root = new()
				{
					["prompt_tokens"] = promptTokens,
					["context_limit"] = contextLimit,
					["model"] = model ?? string.Empty,
					["active_slot_count"] = activeSlotCount,
					["updated_utc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)
				};
				// What the model held after the last reply stays while the same model and Context
				// are loaded (the gauge shows it until the next reply, as the Client app does); a
				// launch (prompt 0) or another model clears it.
				JsonObject previous = File.Exists(_localContextUsagePath) ? LoadJson(_localContextUsagePath) : new JsonObject();
				if (promptTokens > 0
					&& string.Equals(previous["model"]?.ToString() ?? string.Empty, model ?? string.Empty, StringComparison.Ordinal)
					&& ParseInt(previous["context_limit"]?.ToString() ?? string.Empty, 0) == contextLimit
					&& ParseInt(previous["served_tokens"]?.ToString() ?? string.Empty, 0) > 0)
				{
					root["served_tokens"] = previous["served_tokens"]?.DeepClone();
					root["served_utc"] = previous["served_utc"]?.DeepClone();
				}
				// Preserve the last measured prompt_tokens across a launch (prompt 0) event when the
				// model and context are unchanged. This keeps the accurate value available for the
				// pre-switch context warning after a restart, instead of falling back to the
				// over-estimating chars/4 heuristic.
				if (promptTokens == 0
					&& string.Equals(previous["model"]?.ToString() ?? string.Empty, model ?? string.Empty, StringComparison.Ordinal)
					&& ParseInt(previous["context_limit"]?.ToString() ?? string.Empty, 0) == contextLimit
					&& ParseInt(previous["prompt_tokens"]?.ToString() ?? string.Empty, 0) > 0)
				{
					root["prompt_tokens"] = previous["prompt_tokens"]?.DeepClone();
				}
				File.WriteAllText(_localContextUsagePath, root.ToJsonString(new JsonSerializerOptions
				{
					WriteIndented = true
				}));
			}
			catch
			{
				// Best-effort: a gauge-write failure must not break the gateway turn.
			}
		}
	}

	private readonly object _localContextUsageGate = new();

	/// <summary>
	/// Records what the model held after a reply (llama-server's prompt plus completion for the
	/// request it was sent), beside the chat as the Client app sent it (<c>prompt_tokens</c>, which
	/// Hail Mary and the hand over brief size the chat by). The gauge shows this one.
	/// </summary>
	private void WriteServedContextUsage(int heldTokens, int contextLimit, string model)
	{
		lock (_localContextUsageGate)
		{
			try
			{
				JsonObject root = File.Exists(_localContextUsagePath) ? LoadJson(_localContextUsagePath) : new JsonObject();
				root["served_tokens"] = heldTokens;
				root["context_limit"] = contextLimit;
				root["model"] = model ?? string.Empty;
				root["served_utc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
				File.WriteAllText(_localContextUsagePath, root.ToJsonString(new JsonSerializerOptions
				{
					WriteIndented = true
				}));
			}
			catch
			{
				// Best-effort, as above.
			}
		}
	}

	/// <summary>
	/// What the Context gauge shows: the chat as the Client app last sent it, measured by the
	/// model's tokenizer. The served count (what the model held after AI-FluxMux shortened the
	/// pack) is kept in the file for diagnostics but no longer drives the gauge: alternating
	/// between the two every step made the gauge swing by the whole shortening (100K+ tokens on
	/// long chats), which grew with the chat and made context management impossible. <c>Held</c>
	/// is always false now; the parameter is kept so the call site compiles unchanged.
	/// </summary>
	public (int Tokens, int ContextLimit, string Model, bool Held) ReadContextGauge()
	{
		try
		{
			if (!File.Exists(_localContextUsagePath))
			{
				return (0, 0, string.Empty, false);
			}
			JsonObject root = LoadJson(_localContextUsagePath);
			int prompt = ParseInt(root["prompt_tokens"]?.ToString() ?? string.Empty, 0);
			int contextLimit = ParseInt(root["context_limit"]?.ToString() ?? string.Empty, 0);
			string model = root["model"]?.ToString() ?? string.Empty;
			return (prompt, contextLimit, model, false);
		}
		catch
		{
			return (0, 0, string.Empty, false);
		}
	}

	/// <summary>
	/// Proactively seeds the context gauge at model launch so the gauge is accurate from the
	/// moment of first launch, not waiting for the next gateway turn. This is especially
	/// important when a model is launched mid-chat: the gauge would otherwise show
	/// "Waiting for a turn…" (or a stale value from the previous model) until the next
	/// request flows through the gateway. We write the correct context limit and a prompt
	/// token count of 0 (the model's context is empty at launch), so the gauge denominator
	/// is immediately correct and the first gateway turn fills in the real prompt count.
	/// Best-effort: a gauge-write failure must not break the launch.
	/// </summary>
	public void SeedContextGaugeAtLaunch(string model, int contextLimit)
	{
		if (contextLimit <= 0)
		{
			return;
		}
		WriteLocalContextUsage(0, contextLimit, model);
	}

	/// <summary>
	/// Updates the context gauge with the current prompt-token count and context limit.
	/// Called by the context-fill stress test after each level so the gauge reflects the
	/// test's current fill level (the test bypasses the gateway, so the gauge would
	/// otherwise show a stale value from the last real chat). Best-effort: a gauge-write
	/// failure must not break the stress test.
	/// </summary>
	public void UpdateContextGauge(int promptTokens, int contextLimit, string model)
	{
		WriteLocalContextUsage(promptTokens, contextLimit, model);
	}

	/// <summary>
	/// Pre-warms the OS page cache for the model file in the background so the next launch
	/// is a warm RAM read, not a cold NVMe read.
	/// </summary>
	public void PreWarmModelPageCache(string modelPath)
	{
		if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
		{
			return;
		}
		_ = Task.Run(async () =>
		{
			try
			{
				using var stream = File.OpenRead(modelPath);
				var buffer = new byte[64 * 1024 * 1024];
				while (await stream.ReadAsync(buffer.AsMemory()) > 0)
				{
				}
			}
			catch
			{
			}
		});
	}

	/// <summary>
	/// Returns the context limit for the given local profile/variant, or 0 when unknown.
	/// </summary>
	public int GetLocalProfileContextLimit(string model, string variant)
	{
		try
		{
			JsonObject root = LoadJsonCached(_configPath);
			JsonObject profile = ResolveLocalProfile(root, model, variant);
			if (profile is null)
			{
				return 0;
			}
			return GetProfileInt(profile, "OverrideContext", 0);
		}
		catch
		{
			return 0;
		}
	}

	/// <summary>
	/// True when the local model is not yet ready (still loading, or no model loaded).
	/// Used to detect cold starts so the prefill progress bar can use a conservative
	/// estimate instead of the warm-speed model (which would under-estimate a 30s cold load
	/// as ~2s).
	/// </summary>
	public bool IsLocalModelCold
	{
		get
		{
			try
			{
				if (!File.Exists(_localRuntimeStatePath))
				{
					return true;
				}
				JsonObject root = LoadJson(_localRuntimeStatePath);
				string phase = GetString(root, "phase");
				// "ready" means the model is loaded and warm. Anything else (loading, launching,
				// empty, etc.) means the first request will trigger a cold load.
				return !phase.Equals("ready", StringComparison.OrdinalIgnoreCase);
			}
			catch
			{
				return true;
			}
		}
	}

	/// <summary>
	/// The UTC time when the local model last became ready (phase transitioned to "ready").
	/// Used to detect recent model switches: a prefill that starts within a short window of
	/// the model becoming ready is likely a cold prefill (KV cache not yet warm), even though
	/// the model is loaded. Returns <c>DateTime.MinValue</c> when the timestamp is unavailable.
	/// </summary>
	public DateTime LocalModelReadyUtc
	{
		get
		{
			try
			{
				if (!File.Exists(_localRuntimeStatePath))
				{
					return DateTime.MinValue;
				}
				JsonObject root = LoadJson(_localRuntimeStatePath);
				string updatedUtc = GetString(root, "updated_utc");
				if (DateTime.TryParse(
					updatedUtc,
					CultureInfo.InvariantCulture,
					DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
					out var dt))
				{
					return dt;
				}
				return DateTime.MinValue;
			}
			catch
			{
				return DateTime.MinValue;
			}
		}
	}

	/// <summary>
	/// The context limit the gateway is currently using for the managed local model. This is the
	/// actual launched context (which may differ from the profile's OverrideContext due to VRAM
	/// constraints, YaRN spill, or a manual -c override). The context-fill stress test uses this
	/// value (not OverrideContext) so its fill levels match what the gateway will actually allow.
	/// Returns 0 when no local model is currently managed.
	/// </summary>
	public int ManagedLocalContext => _managedLocalContext;

	/// <summary>
	/// Resolves the parallel-slot count for the currently managed local model, so the context
	/// gauge can explain its denominator. Returns 1 when no local model is managed or the slot
	/// count cannot be determined.
	///
	/// Semantics (verified against the engine, not assumed):
	///  - Basalt (.basalt): the engine prints "slots N × up to &lt;max-context&gt; ctx" at startup,
	///    i.e. each parallel slot may use up to the WHOLE max-context. The slot count is the
	///    profile's BasaltMaxRunning (LocalVariantMaxRunning). The gauge denominator is the full
	///    window, NOT divided by this count. (basalt_config_ref.md:155.)
	///  - GGUF / llama-server: Multi-user Enabled maps to -np 4, Disabled to -np 1. With -np 1 the
	///    single slot gets the full -c window; with -np 4 llama-server splits the KV pool across
	///    slots, so concurrent chats contend for the window while a single active chat can still
	///    use it in full.
	/// </summary>
	public int ResolveManagedLocalSlotCount()
	{
		if (string.IsNullOrEmpty(_managedLocalModel))
		{
			return 1;
		}

		try
		{
			JsonObject root = LoadJsonCached(_configPath);
			JsonObject profiles = (root["LocalProfiles"] as JsonObject) ?? new JsonObject();
			JsonObject? profile = FindLocalProfile(profiles, _managedLocalModel, _managedLocalVariant);
			if (profile is null)
			{
				return 1;
			}

			bool isBasalt = BasaltEngineService.ResolveEngine(_managedLocalModel);

			if (isBasalt)
			{
				return Math.Max(1, GetProfileInt(profile, "BasaltMaxRunning", 1));
			}

			// GGUF: Multi-user Enabled => 4 slots, Disabled => 1 slot.
			string multiUser = GetString(profile, "LocalMultiUserMode");
			return multiUser.Equals("Enabled", StringComparison.OrdinalIgnoreCase) ? 4 : 1;
		}
		catch
		{
			return 1;
		}
	}

	/// <summary>
	/// The VRAM-resident context window (the portion that fits on the GPU without YaRN spill).
	/// Used to compute stress-test step sizes: the step is derived from this value so that
	/// VRAM-only profiles get ~4 steps and YaRN-extended profiles get more steps of the same size.
	/// Returns 0 when YaRN extension is not enabled or no local model is currently managed.
	/// </summary>
	public int ManagedLocalVramContext => _managedLocalVramContext;

	/// <summary>
	/// The GPU offload mode for the currently managed local profile (e.g. "GPU + CPU", "GPU only",
	/// "CPU only"). Used to detect long-load / RAM-spill profiles for prefill estimation.
	/// Returns an empty string when no local model is currently managed.
	/// </summary>
	public string ManagedLocalGpuOffloadMode => _managedLocalGpuOffloadMode;

	/// <summary>
	/// Writes a diagnostic line to the gateway's persistent rolling log. Used by UI-side
	/// phase handlers so gateway requests and bottom-bar transitions can be correlated
	/// after the fact, without relying on debugger-only output.
	/// </summary>
	public void WriteGatewayDiagnostic(string message)
	{
		if (_gatewayHost is null || string.IsNullOrWhiteSpace(message))
		{
			return;
		}

		_gatewayHost.WriteDiagnosticLog(message);
	}

	/// <summary>
	/// The log directory where runtime logs are written.
	/// </summary>
	public string LogDirectory => _logDirectory;

	/// <summary>
	/// True when a pending local-reload offer is stale: the context the offer was raised for
	/// (<paramref name="neededContext"/>) is now comfortably below the loaded window
	/// (<paramref name="hotContext"/>), so the chat has shrunk and the offer no longer applies.
	/// Stale offers are dropped so the user is not nagged to reload for a turn that now fits.
	///
	/// The rule is "strictly less than 70% of the window": a needed context at or above 70% of
	/// the window is still near the limit and the offer must be kept. When either number is
	/// missing (0 — older offer files may not carry neededContext / hotContext), the offer is
	/// kept (not stale) so a missing number never silently hides a genuine offer.
	/// </summary>
	public static bool IsLocalReloadOfferStale(int neededContext, int hotContext)
	{
		if (neededContext <= 0 || hotContext <= 0)
		{
			return false;
		}

		// Stale when the needed context is strictly less than 70% of the window.
		return neededContext * 10 < hotContext * 7;
	}

}









