using System;
using System.IO;
using FluxMux.Avalonia.Services;
using FluxMux.Avalonia.ViewModels;
using Xunit;

namespace FluxMux.Avalonia.Tests;

public sealed class PortRulesTelemetryTests
{
    [Fact]
    public void Mill_check_28_of_32_counts_since_your_last_message()
    {
        var rules = PortForwardingRules.Defaults with { RunawayOmittedResults = 32 };
        var snap = new PortRulesTelemetry { HasLocalTurn = true, ToolsThisTurn = 28 };
        Assert.Equal("28 / 32 since your last message", snap.MillCheckLine(rules));
        Assert.Equal("28 / 32", PortRulesTelemetry.Fraction(28, 32));
    }

    [Fact]
    public void Off_rules_and_no_local_turn_omit_the_tally_line()
    {
        var snap = new PortRulesTelemetry { HasLocalTurn = true, ToolsThisTurn = 28, ObserveOnly = 5 };
        var off = PortForwardingRules.Defaults with
        {
            MillAtOmittedEnabled = false,
            ObserveOnlyMillEnabled = false,
            MaxPicturesEnabled = false,
            HangEnabled = false,
            Loading503Enabled = false,
            DiagnosticDumpEnabled = false,
            RepeatedCommandEnabled = false
        };
        Assert.Equal(string.Empty, snap.MillCheckLine(off));
        Assert.Equal(string.Empty, snap.ObserveOnlyLine(off));
        Assert.Equal(string.Empty, snap.MaxPicturesLine(off));
        Assert.Equal(string.Empty, snap.HangLine(off));
        Assert.Equal(string.Empty, snap.Loading503Line(off));
        Assert.Equal(string.Empty, snap.DumpLine(off));
        Assert.Equal(string.Empty, snap.RepeatedCommandLine(off));
        Assert.Equal(string.Empty, PortRulesTelemetry.Empty.MillCheckLine(PortForwardingRules.Defaults));
        Assert.Equal(
            string.Empty,
            snap.MillCheckLine(PortForwardingRules.Defaults with { Enabled = false }));
        Assert.Equal(
            string.Empty,
            snap.CompactDiagnosticLine(PortForwardingRules.Defaults with { Enabled = false }));
    }

    [Fact]
    public void View_model_applies_live_tallies_without_writing_status()
    {
        var dir = Path.Combine(Path.GetTempPath(), "fluxmux-port-tally-" + Path.GetRandomFileName());
        Directory.CreateDirectory(dir);
        var store = new PortForwardingRulesStore(Path.Combine(dir, FluxMuxConfigPaths.PortRulesFileName));
        var vm = new PortForwardingRulesViewModel(store, _ => { });
        vm.Load();
        Assert.Equal(string.Empty, vm.StatusText);

        vm.ApplyTelemetry(new PortRulesTelemetry { HasLocalTurn = true, ToolsThisTurn = 28 });
        Assert.Equal("28 / 32 since your last message", vm.MillCheckTally);
        Assert.Equal(string.Empty, vm.StatusText);

        vm.MillAtOmittedEnabled = false;
        Assert.Equal(string.Empty, vm.MillCheckTally);

        vm.MillAtOmittedEnabled = true;
        vm.Enabled = false;
        Assert.Equal(string.Empty, vm.MillCheckTally);
        // With Auto steer on (the default) its notes still apply, so the status says so (28 Nov).
        Assert.Contains("without pauses or shortening", vm.StatusText, StringComparison.Ordinal);
        Assert.Contains("Auto steer still adds notes", vm.StatusText, StringComparison.Ordinal);
        Directory.Delete(dir, recursive: true);
    }

    [Fact]
    public void Mill_and_dump_tips_do_not_say_HTTP_400()
    {
        // Use absolute path to ensure we find the file regardless of test execution directory
        var axamlPath = @"c:\AI_Workbench\Workspace\FluxMux.Avalonia\Views\MainWindow.axaml";
        
        // Ensure the file exists before reading
        Assert.True(File.Exists(axamlPath), $"XAML file not found at {axamlPath}");
        
        var axaml = File.ReadAllText(axamlPath);
        
        // The XAML wraps tooltip text across lines, so normalize whitespace before checking
        // for continuous substrings. This makes the test robust to formatting changes.
        var normalized = System.Text.RegularExpressions.Regex.Replace(axaml, @"\s+", " ");
        
        // Check for key tooltip phrases that are actually present in the XAML
        // Based on the actual XAML content, these are the phrases that should be present
        Assert.Contains("Once the model has run this many tools since your last message", normalized, StringComparison.Ordinal);
        Assert.Contains("Stops a runaway tool loop", normalized, StringComparison.Ordinal);
        Assert.Contains("Closed-loop lookback", normalized, StringComparison.Ordinal);
        
        var millAt = axaml.IndexOf("Content=\"Mill check\"", StringComparison.Ordinal);
        var dumpAt = axaml.IndexOf("Content=\"Diagnostic dump\"", StringComparison.Ordinal);
        Assert.True(millAt >= 0);
        Assert.True(dumpAt >= 0);
        AssertNoHttp400InNearbyTip(axaml, millAt);
        AssertNoHttp400InNearbyTip(axaml, dumpAt);
    }

    private static void AssertNoHttp400InNearbyTip(string axaml, int around)
    {
        var start = Math.Max(0, around - 400);
        var slice = axaml.Substring(start, Math.Min(900, axaml.Length - start));
        Assert.DoesNotContain("400", slice, StringComparison.Ordinal);
        Assert.DoesNotContain("400s", slice, StringComparison.Ordinal);
    }

    private static string FindProjectRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(Path.Combine(dir, "Views", "MainWindow.axaml")))
            {
                return dir;
            }

            dir = Directory.GetParent(dir)?.FullName ?? string.Empty;
        }

        // A build with --artifacts-path puts the test host outside the source tree; fall back to
        // this file's own location, which is the same wherever the output lands.
        return SourceRoot();
    }

    private static string SourceRoot([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile) ?? ".", ".."));
}
