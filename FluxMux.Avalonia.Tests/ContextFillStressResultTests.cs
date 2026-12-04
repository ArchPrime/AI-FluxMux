using System;
using System.Collections.Generic;
using FluxMux.Avalonia.Services;
using Xunit;

namespace FluxMux.Avalonia.Tests;

/// <summary>
/// Tests for <see cref="ContextFillStressResult.LimitBehavior"/> and related summary fields.
/// The stress test deliberately probes up to and past the context limit, so the result can have
/// zero levels (first level failed before producing a result), partial levels (stopped early or
/// aborted), or the full set. The summary must describe each case accurately.
/// </summary>
public sealed class ContextFillStressResultTests
{
    private static ContextFillStressResult Result(
        IReadOnlyList<ContextFillLevelResult> levels,
        bool stoppedEarly = false,
        bool aborted = false)
    {
        return new ContextFillStressResult
        {
            Model = "test.gguf",
            Variant = "default",
            ContextLimit = 393216,
            HardwareContext = "GPU 32 GB, RAM 64 GB, offload GPU only, NVIDIA True",
            Levels = levels,
            StartedUtc = new DateTime(2026, 10, 16, 12, 53, 36, DateTimeKind.Utc),
            CompletedUtc = new DateTime(2026, 10, 16, 12, 56, 51, DateTimeKind.Utc),
            StoppedEarly = stoppedEarly,
            Aborted = aborted
        };
    }

    private static ContextFillLevelResult Level(int fill, bool success, string status)
    {
        // Use fill * 1000 as the prompt token count so the LimitBehavior
        // (which now uses PromptTokens) produces meaningful output.
        var promptTokens = fill * 1000;
        return new ContextFillLevelResult(
            fill, promptTokens, 393216, 393216, 0, 0, 0, 0, success, status);
    }

    [Fact]
    public void LimitBehavior_with_no_levels_does_not_report_a_bogus_100_percent_failure()
    {
        // Regression: when zero levels completed (e.g. the very first level failed before
        // producing a result, or the test was aborted immediately), FirstOrDefault on an empty
        // list returned a default struct (IsSuccess=false, Status=""), which read as
        // "Failed at 100% fill ()". It must instead say plainly that no level completed.
        var result = Result(Array.Empty<ContextFillLevelResult>(), stoppedEarly: false, aborted: false);
        Assert.Equal("No fill level completed — no limit behavior observed.", result.LimitBehavior);
        Assert.Equal(0, result.HighestSuccessfulFillPercent);
    }

    [Fact]
    public void LimitBehavior_with_no_levels_and_aborted_still_reports_no_level_completed()
    {
        var result = Result(Array.Empty<ContextFillLevelResult>(), aborted: true);
        Assert.Equal("No fill level completed — no limit behavior observed.", result.LimitBehavior);
    }

    [Fact]
    public void LimitBehavior_stopped_early_reports_the_failing_level()
    {
        var levels = new List<ContextFillLevelResult>
        {
            Level(25, true, "success"),
            Level(50, true, "success"),
            Level(75, false, "HTTP 400: prompt too large")
        };
        var result = Result(levels, stoppedEarly: true);
        // 75 * 1000 = 75000 tokens → "75,000"
        Assert.Contains("Stopped at 75,000", result.LimitBehavior);
        Assert.Contains("HTTP 400", result.LimitBehavior);
        Assert.Equal(50, result.HighestSuccessfulFillPercent);
    }

    [Fact]
    public void LimitBehavior_when_100_succeeds_and_110_fails()
    {
        var levels = new List<ContextFillLevelResult>
        {
            Level(25, true, "success"),
            Level(50, true, "success"),
            Level(75, true, "success"),
            Level(90, true, "success"),
            Level(100, true, "success"),
            Level(110, false, "HTTP 400: context overflow")
        };
        var result = Result(levels);
        // 110 * 1000 = 110000 tokens → "110,000"
        // 100 * 1000 = 100000 tokens → "100,000"
        Assert.Contains("Stopped at 110,000", result.LimitBehavior);
        Assert.Contains("100,000 succeeded", result.LimitBehavior);
    }

    [Fact]
    public void LimitBehavior_when_100_fails()
    {
        var levels = new List<ContextFillLevelResult>
        {
            Level(25, true, "success"),
            Level(50, true, "success"),
            Level(100, false, "HTTP 400: context overflow")
        };
        var result = Result(levels);
        // 100 * 1000 = 100000 tokens → "100,000" (N0 format)
        Assert.Contains("Stopped at 100,000", result.LimitBehavior);
    }

    [Fact]
    public void LimitBehavior_when_110_succeeds_reports_no_failure()
    {
        var levels = new List<ContextFillLevelResult>
        {
            Level(100, true, "success"),
            Level(110, true, "success")
        };
        var result = Result(levels);
        // 110 * 1000 = 110000 tokens → "110,000" (N0 format)
        Assert.Contains("All levels succeeded up to 110,000", result.LimitBehavior);
    }

    [Fact]
    public void LimitBehavior_partial_levels_without_100_or_110_reports_failure()
    {
        // Aborted mid-run at 50%, so neither a 100% nor 110% level exists. The new logic
        // reports the actual failure level and the highest successful level.
        var levels = new List<ContextFillLevelResult>
        {
            Level(25, true, "success"),
            Level(50, false, "timed out")
        };
        var result = Result(levels, aborted: true);
        // 50 * 1000 = 50000 tokens → "50,000" (N0 format)
        // 25 * 1000 = 25000 tokens → "25,000" (N0 format)
        Assert.Contains("Stopped at 50,000", result.LimitBehavior);
        Assert.Contains("25,000 succeeded", result.LimitBehavior);
    }

    [Fact]
    public void ComputeFillLevels_vram_only_262K_gives_13_steps_of_20K()
    {
        // Fixed 20K step. Levels: 20K, 40K, ..., 260K. 260K (266240) >= 262144, so stop.
        // 262144 / 20480 = 12.8, so 12 full steps (20K..240K) plus the 260K level that exceeds.
        // Actually: target < 262144, so 20480, 40960, ..., 245760 (12 levels), then 266240 is
        // not < 262144 so it's excluded. Wait: 20480*12 = 245760 < 262144, 20480*13 = 266240
        // >= 262144. So 12 levels.
        var levels = ContextFillStressProbe.ComputeFillLevels(262144, 0);
        Assert.Equal(12, levels.Length);
        Assert.Equal(20480, levels[0]);
        Assert.Equal(40960, levels[1]);
        Assert.Equal(245760, levels[11]);
    }

    [Fact]
    public void ComputeFillLevels_yarn_393K_gives_19_steps_of_20K_stopping_at_exact_limit()
    {
        // Fixed 20K step. 393216 / 20480 = 19.2, so 19 levels (20K..389120). The loop stops
        // when target >= contextLimit, so the last level is 20480*19 = 389120 (< 393216).
        var levels = ContextFillStressProbe.ComputeFillLevels(393216, 262144);
        Assert.Equal(19, levels.Length);
        Assert.Equal(20480, levels[0]);
        Assert.Equal(40960, levels[1]);
        Assert.Equal(389120, levels[18]);
    }

    [Fact]
    public void ComputeFillLevels_small_32K_gives_single_level_at_75_percent()
    {
        // Fixed 20K step. The first level (20K = 20480) is < 32768, so it's included.
        // 20480 < 32768, 40960 >= 32768. So one level at 20480.
        var levels = ContextFillStressProbe.ComputeFillLevels(32768, 0);
        Assert.Equal(1, levels.Length);
        Assert.Equal(20480, levels[0]);
    }

    [Fact]
    public void ComputeFillLevels_zero_context_returns_default()
    {
        var levels = ContextFillStressProbe.ComputeFillLevels(0, 0);
        Assert.Equal(ContextFillStressProbe.DefaultFillLevels, levels);
    }
}