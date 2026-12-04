using System;
using System.IO;
using System.Text.Json.Nodes;
using FluxMux.Avalonia.Services;
using Xunit;

namespace FluxMux.Avalonia.Tests;

/// <summary>
/// Long Investigation Mode (LIM): a single Port-rules switch that, when the model declares a
/// bounded investigation ([LIM:enter …]), raises the tool-call ceiling so distinct investigation
/// gets room. Repeated/near-identical tool calls still halt (genuine milling is not exempt).
/// Off by default: no LIM, no behavior change.
/// </summary>
public sealed class LongInvestigationModeTests
{
    // ---- Config / clamp / round-trip ----

    [Fact]
    public void Lim_is_off_by_default()
    {
        Assert.False(PortForwardingRules.Defaults.LongInvestigationEnabled);
        Assert.Equal(128, PortForwardingRules.Defaults.LongInvestigationToolCeiling);
    }

    [Fact]
    public void Lim_ceiling_clamps_to_32_to_512()
    {
        Assert.Equal(512, new PortForwardingRules { LongInvestigationToolCeiling = 9999 }.Clamp().LongInvestigationToolCeiling);
        Assert.Equal(32, new PortForwardingRules { LongInvestigationToolCeiling = 1 }.Clamp().LongInvestigationToolCeiling);
        Assert.Equal(200, new PortForwardingRules { LongInvestigationToolCeiling = 200 }.Clamp().LongInvestigationToolCeiling);
    }

    [Fact]
    public void Lim_round_trips_through_the_store()
    {
        var dir = Path.Combine(Path.GetTempPath(), "fluxmux-lim-" + Path.GetRandomFileName());
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, FluxMuxConfigPaths.PortRulesFileName);
        var store = new PortForwardingRulesStore(path);
        store.Save(PortForwardingRules.Defaults with
        {
            LongInvestigationEnabled = true,
            LongInvestigationToolCeiling = 256
        });
        var loaded = store.Load();
        Assert.True(loaded.LongInvestigationEnabled);
        Assert.Equal(256, loaded.LongInvestigationToolCeiling);
        Directory.Delete(dir, recursive: true);
    }

    [Fact]
    public void Master_off_disables_lim_for_forwarding()
    {
        var saved = PortForwardingRules.Defaults with
        {
            Enabled = false,
            LongInvestigationEnabled = true,
            LongInvestigationToolCeiling = 256
        };
        var live = saved.ForForwarding();
        Assert.False(live.LongInvestigationEnabled);
        // The saved value is preserved so re-enabling the master restores it.
        Assert.True(saved.LongInvestigationEnabled);
    }

    // ---- Core behavior: raised ceiling permits distinct investigation; repeat-mill still halts ----
    //
    // MillRulesForTurn returns `baseRules with { RunawayOmittedResults = ceiling }` when LIM is
    // active. The behavior below tests exactly that transformation through ShouldHaltAsToolMill:
    // a distinct-investigation run that would pause at the normal 32 ceiling is permitted up to
    // the raised ceiling, while a repeated/near-identical run still halts.

    private static JsonObject DistinctNonReadCommands(int tools)
    {
        // Distinct echo commands: not repeat-mill (each arg differs), not shell reads (echo is not
        // a read verb), not diverse/file-read investigation. Falls through to the halt at line 87.
        var messages = new JsonArray { new JsonObject { ["role"] = "user", ["content"] = "Trace the Hail Mary path for a non-Cline app." } };
        for (var i = 0; i < tools; i++)
        {
            messages.Add(new JsonObject
            {
                ["role"] = "assistant",
                ["tool_calls"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["id"] = "c" + i,
                        ["type"] = "function",
                        ["function"] = new JsonObject
                        {
                            ["name"] = "run_command",
                            ["arguments"] = new JsonObject { ["command"] = "echo probe " + i }.ToJsonString(),
                        },
                    },
                },
            });
            messages.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = "c" + i, ["content"] = "ok " + i });
        }

        return new JsonObject { ["messages"] = messages };
    }

    private static JsonObject RepeatedShellReads(int tools)
    {
        var messages = new JsonArray { new JsonObject { ["role"] = "user", ["content"] = "Keep looking." } };
        for (var i = 0; i < tools; i++)
        {
            var cmd = i % 2 == 0 ? "dir" : "type notes.txt";
            messages.Add(new JsonObject
            {
                ["role"] = "assistant",
                ["tool_calls"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["id"] = "c" + i,
                        ["type"] = "function",
                        ["function"] = new JsonObject
                        {
                            ["name"] = "run_command",
                            ["arguments"] = new JsonObject { ["command"] = cmd }.ToJsonString(),
                        },
                    },
                },
            });
            messages.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = "c" + i, ["content"] = "ok " + i });
        }

        return new JsonObject { ["messages"] = messages };
    }

    [Fact]
    public void Without_lim_distinct_investigation_pauses_at_the_normal_ceiling()
    {
        // 40 distinct echo commands: past the normal 32 Mill ceiling, not repeat-mill, not
        // file-read/diverse/closed-loop investigation. Without LIM this pauses (line 87).
        var chat = DistinctNonReadCommands(40);
        Assert.True(LocalToolResultClearing.ShouldHaltAsToolMill(chat, PortForwardingRules.Defaults));
    }

    [Fact]
    public void With_lim_raised_ceiling_distinct_investigation_is_permitted()
    {
        // The same 40 distinct commands, but the ceiling is raised to 128 (what MillRulesForTurn
        // produces when LIM is active). Now 40 < 128, so the count gate (line 60) passes: no halt.
        var chat = DistinctNonReadCommands(40);
        var limRules = PortForwardingRules.Defaults with { RunawayOmittedResults = 128 };
        Assert.False(LocalToolResultClearing.ShouldHaltAsToolMill(chat, limRules));
    }

    [Fact]
    public void With_lim_raised_ceiling_repeated_mill_still_halts()
    {
        // The core safety property: even with the ceiling raised to 128, a repeated/near-identical
        // run (genuine milling) still halts. 128 repeated tools get past the raised count gate
        // (128 < 128 is false), then the repeat-mill check (line 75) fires. LIM is not a spinning
        // license.
        var chat = RepeatedShellReads(128);
        var limRules = PortForwardingRules.Defaults with { RunawayOmittedResults = 128 };
        Assert.True(LocalToolResultClearing.ShouldHaltAsToolMill(chat, limRules));
    }

    [Fact]
    public void Lim_ceiling_never_lowers_the_normal_ceiling()
    {
        // MillRulesForTurn only raises the ceiling; a LIM ceiling at or below the normal one is a
        // no-op. Here the "raised" ceiling (32) equals the normal one, so behavior is unchanged:
        // 40 distinct commands still pause.
        var chat = DistinctNonReadCommands(40);
        var limRules = PortForwardingRules.Defaults with { RunawayOmittedResults = 32 };
        Assert.True(LocalToolResultClearing.ShouldHaltAsToolMill(chat, limRules));
    }
}

