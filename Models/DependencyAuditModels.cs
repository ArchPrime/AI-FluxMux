using System.Collections.Generic;

namespace FluxMux.Avalonia.Models;

public sealed class DependencyAuditReport
{
    public string HardwareSummary { get; init; } = "Hardware telemetry unavailable.";

    /// <summary>
    /// The installed NVIDIA driver version (e.g. "572.16"), read from nvidia-smi.
    /// Captured in the known-good snapshot so a driver update is visible in the comparison.
    /// </summary>
    public string GpuDriverVersion { get; init; } = string.Empty;

    /// <summary>
    /// The installed Basalt version (e.g. "0.5.5"), read from the basalt.version sidecar.
    /// Captured in the known-good snapshot so a Basalt update is visible in the comparison.
    /// Empty when Basalt is not installed.
    /// </summary>
    public string BasaltVersion { get; init; } = string.Empty;

    public IReadOnlyList<DependencyMatrixRow> CoreDependencies { get; init; } = [];

    public IReadOnlyList<DependencyMatrixRow> ProviderAddons { get; init; } = [];

    public IReadOnlyList<InstallGuideRow> CoreInstallGuide { get; init; } = [];

    public IReadOnlyList<InstallGuideRow> SdkInstallGuide { get; init; } = [];

    public IReadOnlyList<ProviderRequirementRow> ProviderRequirements { get; init; } = [];

    public IReadOnlyList<PathStatusRow> HardRequiredPaths { get; init; } = [];

    public IReadOnlyList<PathStatusRow> RuntimePaths { get; init; } = [];

    public IReadOnlyList<LocalModelCapabilityRow> LocalModelCapabilities { get; init; } = [];
}

public sealed class DependencyMatrixRow
{
    public string Dependency { get; init; } = string.Empty;

    public string Minimum { get; init; } = string.Empty;

    public string Installed { get; init; } = string.Empty;

    public string Status { get; init; } = string.Empty;

    public string Guidance { get; init; } = string.Empty;

    public string RowBackground { get; set; } = string.Empty;
}

public sealed class InstallGuideRow
{
    public string Dependency { get; init; } = string.Empty;

    public string InstallOrUpdate { get; init; } = string.Empty;

    public string Source { get; init; } = string.Empty;

    public string Guidance { get; init; } = string.Empty;

    public string RowBackground { get; set; } = string.Empty;
}

public sealed class ProviderRequirementRow
{
    public string Provider { get; init; } = string.Empty;

    public string Sdk { get; init; } = string.Empty;

    public string RequiredFiles { get; init; } = string.Empty;

    public string RequiredFields { get; init; } = string.Empty;

    public string Guidance { get; init; } = string.Empty;

    public string RowBackground { get; set; } = string.Empty;
}

public sealed class PathStatusRow
{
    public string Component { get; init; } = string.Empty;

    public string Kind { get; init; } = string.Empty;

    public string ResolvedPath { get; init; } = string.Empty;

    public string Status { get; init; } = string.Empty;

    public string Guidance { get; init; } = string.Empty;

    public string RowBackground { get; set; } = string.Empty;
}

public sealed class LocalModelCapabilityRow
{
    public string Model { get; init; } = string.Empty;

    public string Format { get; init; } = string.Empty;

    public string VisionSupport { get; init; } = string.Empty;

    public string Notes { get; init; } = string.Empty;

    public string Guidance { get; init; } = string.Empty;

    public string RowBackground { get; set; } = string.Empty;

    /// <summary>Detected tool-calling support (from the heuristic).</summary>
    public string Tools { get; init; } = string.Empty;

    /// <summary>Detected reasoning-effort support (from the heuristic).</summary>
    public string Reasoning { get; init; } = string.Empty;

    /// <summary>Detected thinking/reasoning-block support (from the heuristic).</summary>
    public string Thinking { get; init; } = string.Empty;

    /// <summary>How confident the detection is (High/Medium/Low/Unknown).</summary>
    public string Confidence { get; init; } = string.Empty;
}
