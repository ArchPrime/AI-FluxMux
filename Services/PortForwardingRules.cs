using System;

namespace FluxMux.Avalonia.Services;

/// <summary>
/// Port-wide forwarding hygiene. Not llama-server launch args and not a
/// model profile. Missing or dirty JSON falls back to <see cref="Defaults"/>.
/// </summary>
public sealed record PortForwardingRules
{
    public const string ClientMaxTokensProfile = "profile";
    public const string ClientMaxTokensClient = "client";
    public const string ClientMaxTokensSmaller = "smaller";
    public const string StopPassThrough = "passthrough";
    public const string StopIgnore = "ignore";

    public const string ClientMaxTokensProfileLabel = "Prefer profile";
    public const string ClientMaxTokensClientLabel = "Prefer Client app";
    public const string ClientMaxTokensSmallerLabel = "Prefer smaller of the two";
    public const string StopPassThroughLabel = "Pass through";
    public const string StopIgnoreLabel = "Ignore Client-app stop";

    public static readonly string[] ClientMaxTokensModeLabels =
    [
        ClientMaxTokensProfileLabel,
        ClientMaxTokensClientLabel,
        ClientMaxTokensSmallerLabel
    ];

    public static readonly string[] StopHygieneModeLabels =
    [
        StopPassThroughLabel,
        StopIgnoreLabel
    ];

    public static PortForwardingRules Defaults { get; } = new();

    public bool Enabled { get; init; } = true;
    public bool CompactEnabled { get; init; } = true;
    public bool OmitEnabled { get; init; } = true;
    public bool MaxPicturesEnabled { get; init; } = true;
    public bool MillAtOmittedEnabled { get; init; } = true;
    public bool ClosedLoopLookbackEnabled { get; init; } = true;
    public bool ClosedLoopCeilingEnabled { get; init; } = true;
    public bool ObserveOnlyMillEnabled { get; init; } = true;
    public bool HangEnabled { get; init; } = true;
    public bool Loading503Enabled { get; init; } = true;
    public bool RepeatedCommandEnabled { get; init; } = true;
    public bool DiagnosticDumpEnabled { get; init; } = true;

    /// <summary>
    /// Long Investigation Mode (LIM): when the model declares a bounded investigation
    /// ([LIM:enter target=… budget=… findings=…]), the gateway raises the tool-call ceiling
    /// for that phase so distinct investigation gets room. Repeated/near-identical tool calls
    /// still halt (genuine milling is not exempt). Off by default: no LIM, no advisories.
    /// </summary>
    public bool LongInvestigationEnabled { get; init; } = false;
    /// <summary>Tool-call ceiling while LIM is active. 32-512.</summary>
    public int LongInvestigationToolCeiling { get; init; } = 128;

    /// <summary>
    /// Auto steer: notes to the model when it loops or keeps failing, before any pause (28 Nov).
    /// Independent of Port rules, so it also works when they are off: the Port rules master
    /// switch means "forward without pausing", and steering adds only a note.
    /// </summary>
    public bool AutoSteerEnabled { get; init; } = true;

    /// <summary>Wizard-controlled auto-compaction. Independent of Port rules.</summary>
    public bool AutoCompactEnabled { get; init; } = true;
    /// <summary>Trigger as a fraction of the model's native context window (0.6-0.95).</summary>
    public double AutoCompactTriggerPercent { get; init; } = 0.80;
    /// <summary>How many recent turns to keep full. 4-12.</summary>
    public int AutoCompactKeepTurns { get; init; } = 6;
    /// <summary>How many recent tool results to keep. 4-16.</summary>
    public int AutoCompactKeepToolResults { get; init; } = 8;
    /// <summary>How many chars of an older user task to pin verbatim. 500-5000.</summary>
    public int AutoCompactPinUserChars { get; init; } = 2000;

    public int CompactWatermarkPercent { get; init; } = 85;
    public int CompactKeepTurns { get; init; } = LocalHistoryCompaction.KeepTurns;
    public int CompactToolKeepTurns { get; init; } = LocalHistoryCompaction.ToolKeepTurns;
    public int CompactHeadroom { get; init; } = LocalHistoryCompaction.Headroom;
    public int CompactPreservedUserChars { get; init; } = LocalHistoryCompaction.PreservedUserChars;

    public int KeepRecentResults { get; init; } = LocalToolResultClearing.KeepRecentResults;
    public bool ToolResultClearingEnabled { get; init; } = true;
    public int PinLatestShellResults { get; init; } = LocalToolResultClearing.PinLatestShellResults;
    public int RunawayOmittedResults { get; init; } = LocalToolResultClearing.RunawayOmittedResults;
    public int ClosedLoopRunawayOmittedResults { get; init; } = LocalToolResultClearing.ClosedLoopRunawayOmittedResults;
    public int ObserveOnlyMillCount { get; init; } = LocalToolResultClearing.ObserveOnlyMillCount;
    public int ClosedLoopMillLookback { get; init; } = LocalToolResultClearing.ClosedLoopMillLookback;
    public int MinResultCharsToClear { get; init; } = LocalToolResultClearing.MinResultCharsToClear;
    public int MaxForwardedImages { get; init; } = LocalChatPayloadSignals.MaxForwardedImages;

    public int FirstByteSeconds { get; init; } = LocalStreamHangPolicy.FirstByteSeconds;
    public int ThinkingFirstByteSeconds { get; init; } = LocalStreamHangPolicy.ThinkingFirstByteSeconds;
    public int HangQuietSeconds { get; init; } = 15;
    public int ThinkTokensPerSecond { get; init; } = LocalStreamHangPolicy.ThinkTokensPerSecond;
    public int MaxThinkFirstByteSeconds { get; init; } = LocalStreamHangPolicy.MaxThinkFirstByteSeconds;
    public int StallSeconds { get; init; } = LocalStreamHangPolicy.StallSeconds;
    public int WaitLongerSeconds { get; init; } = LocalStreamHangPolicy.WaitLongerSeconds;
    public int DecisionSeconds { get; init; } = LocalStreamHangPolicy.DecisionSeconds;

    public int LoadingRetryCount { get; init; } = LocalLoadingRetryPolicy.DefaultRetryCount;
    public int LoadingRetryDelaySeconds { get; init; } = LocalLoadingRetryPolicy.DefaultDelaySeconds;
    /// <summary>
    /// Kept only so existing settings files and packs still load. Nothing reads it: the prompt
    /// cache always stays on after a compact, because llama-server rereads only from the first
    /// changed token, so reuse is always safe.
    /// </summary>
    public bool SkipPrefixCacheAfterCompact { get; init; } = true;
    public string ClientMaxTokensMode { get; init; } = ClientMaxTokensProfile;
    public string StopHygieneMode { get; init; } = StopPassThrough;

    public double CompactWatermark => CompactWatermarkPercent / 100.0;

    public int MinCopyTimeoutSeconds
        => FirstByteSeconds + DecisionSeconds + WaitLongerSeconds + DecisionSeconds;

    public int CopyTimeoutExtendSeconds
        => WaitLongerSeconds + DecisionSeconds + 30;

    /// <summary>
    /// Rules the gateway should honor. When <see cref="Enabled"/> is off,
    /// Client-app turns go to llama-server as usual.
    /// </summary>
    public PortForwardingRules ForForwarding()
    {
        var live = Clamp();
        if (live.Enabled)
        {
            return live;
        }

        return live with
        {
            CompactEnabled = false,
            OmitEnabled = false,
            MaxPicturesEnabled = false,
            MillAtOmittedEnabled = false,
            ClosedLoopLookbackEnabled = false,
            ClosedLoopCeilingEnabled = false,
            ObserveOnlyMillEnabled = false,
            HangEnabled = false,
            Loading503Enabled = false,
            RepeatedCommandEnabled = false,
            DiagnosticDumpEnabled = false,
            LongInvestigationEnabled = false,
            SkipPrefixCacheAfterCompact = false,
            ClientMaxTokensMode = ClientMaxTokensClient,
            StopHygieneMode = StopPassThrough
        };
    }

    public PortForwardingRules Clamp()
        => this with
        {
            CompactWatermarkPercent = Math.Clamp(CompactWatermarkPercent, 50, 95),
            CompactKeepTurns = Math.Clamp(CompactKeepTurns, 4, 24),
            CompactToolKeepTurns = Math.Clamp(CompactToolKeepTurns, 6, 32),
            CompactHeadroom = Math.Clamp(CompactHeadroom, 64, 4096),
            CompactPreservedUserChars = Math.Clamp(CompactPreservedUserChars, 500, 20000),
            KeepRecentResults = Math.Clamp(KeepRecentResults, 4, 64),
            PinLatestShellResults = Math.Clamp(PinLatestShellResults, 1, 16),
            RunawayOmittedResults = Math.Clamp(RunawayOmittedResults, 8, 128),
            ClosedLoopRunawayOmittedResults = Math.Max(
                Math.Clamp(RunawayOmittedResults, 8, 128),
                Math.Clamp(ClosedLoopRunawayOmittedResults, 32, 512)),
            ObserveOnlyMillCount = Math.Clamp(ObserveOnlyMillCount, 4, 24),
            ClosedLoopMillLookback = Math.Clamp(ClosedLoopMillLookback, 2, 16),
            MinResultCharsToClear = Math.Clamp(MinResultCharsToClear, 80, 2000),
            MaxForwardedImages = Math.Clamp(MaxForwardedImages, 1, 8),
            FirstByteSeconds = Math.Clamp(FirstByteSeconds, 5, 120),
            ThinkingFirstByteSeconds = Math.Clamp(ThinkingFirstByteSeconds, 60, 900),
            HangQuietSeconds = Math.Clamp(HangQuietSeconds, 5, 60),
            ThinkTokensPerSecond = Math.Clamp(ThinkTokensPerSecond, 5, 80),
            MaxThinkFirstByteSeconds = Math.Clamp(MaxThinkFirstByteSeconds, 30, 300),
            StallSeconds = Math.Clamp(StallSeconds, 10, 180),
            WaitLongerSeconds = Math.Clamp(WaitLongerSeconds, 15, 180),
            DecisionSeconds = Math.Clamp(DecisionSeconds, 10, 120),
            LoadingRetryCount = Math.Clamp(LoadingRetryCount, 0, 12),
            LoadingRetryDelaySeconds = Math.Clamp(LoadingRetryDelaySeconds, 1, 10),
            ClientMaxTokensMode = NormalizeClientMaxTokensMode(ClientMaxTokensMode),
            StopHygieneMode = NormalizeStopHygieneMode(StopHygieneMode),
            AutoCompactTriggerPercent = Math.Clamp(AutoCompactTriggerPercent, 0.60, 0.95),
            AutoCompactKeepTurns = Math.Clamp(AutoCompactKeepTurns, 4, 12),
            AutoCompactKeepToolResults = Math.Clamp(AutoCompactKeepToolResults, 4, 16),
            AutoCompactPinUserChars = Math.Clamp(AutoCompactPinUserChars, 500, 5000),
            LongInvestigationToolCeiling = Math.Clamp(LongInvestigationToolCeiling, 32, 512)
        };

    public static string NormalizeClientMaxTokensMode(string? mode)
    {
        var value = (mode ?? string.Empty).Trim();
        if (value.Equals(ClientMaxTokensClient, StringComparison.OrdinalIgnoreCase)
            || value.Equals(ClientMaxTokensClientLabel, StringComparison.OrdinalIgnoreCase))
        {
            return ClientMaxTokensClient;
        }

        if (value.Equals(ClientMaxTokensSmaller, StringComparison.OrdinalIgnoreCase)
            || value.Equals(ClientMaxTokensSmallerLabel, StringComparison.OrdinalIgnoreCase))
        {
            return ClientMaxTokensSmaller;
        }

        return ClientMaxTokensProfile;
    }

    public static string NormalizeStopHygieneMode(string? mode)
    {
        var value = (mode ?? string.Empty).Trim();
        if (value.Equals(StopIgnore, StringComparison.OrdinalIgnoreCase)
            || value.Equals(StopIgnoreLabel, StringComparison.OrdinalIgnoreCase))
        {
            return StopIgnore;
        }

        return StopPassThrough;
    }

    public static string ClientMaxTokensModeLabel(string? mode)
        => NormalizeClientMaxTokensMode(mode) switch
        {
            ClientMaxTokensClient => ClientMaxTokensClientLabel,
            ClientMaxTokensSmaller => ClientMaxTokensSmallerLabel,
            _ => ClientMaxTokensProfileLabel
        };

    public static string StopHygieneModeLabel(string? mode)
        => NormalizeStopHygieneMode(mode) == StopIgnore
            ? StopIgnoreLabel
            : StopPassThroughLabel;
}
