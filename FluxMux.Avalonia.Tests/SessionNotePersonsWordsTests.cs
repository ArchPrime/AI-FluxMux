using System.Text.Json.Nodes;
using FluxMux.Avalonia.Services;
using FluxMux.Avalonia.Services.ContextEngine;
using Xunit;

namespace FluxMux.Avalonia.Tests;

/// <summary>
/// The session note (VIBE_STATE) carries only the person's words (27 Nov). Its State used to be
/// cut from the model's latest reply, so when a Cline chat's model went wrong ("Let me refocus on
/// the actual issue: the apps listing has stopped working", the opening request, hours old) the
/// note handed that back as the session's state on every later turn.
/// </summary>
public sealed class SessionNotePersonsWordsTests
{
    private static JsonArray Chat()
        => new()
        {
            new JsonObject { ["role"] = "system", ["content"] = "You are Cline." },
            new JsonObject { ["role"] = "user", ["content"] = "<user_input mode=\"act\">fluxmux settings tab apps listing has stopped working</user_input>" },
            new JsonObject { ["role"] = "assistant", ["content"] = "Looking at the listing." },
            new JsonObject { ["role"] = "user", ["content"] = "the context gauges disagree after a model change" },
            new JsonObject { ["role"] = "assistant", ["content"] = "Checking the gauges." },
            new JsonObject { ["role"] = "user", ["content"] = "sorry, why have we pivoted to igpu & dgpu? please leave them alone - they work fine." },
            new JsonObject { ["role"] = "assistant", ["content"] = "You're right. Let me refocus on the actual issue: the apps listing in the settings tab has stopped working." },
        };

    [Fact]
    public void The_note_state_is_the_persons_latest_messages_not_the_models_reply()
    {
        var state = FluxMuxGatewayHost.PersonsLatestWords(Chat());
        Assert.Contains("please leave them alone", state, System.StringComparison.Ordinal);
        Assert.Contains("the context gauges disagree", state, System.StringComparison.Ordinal);
        Assert.DoesNotContain("refocus", state, System.StringComparison.Ordinal);
        Assert.DoesNotContain("Checking the gauges", state, System.StringComparison.Ordinal);
    }

    [Fact]
    public void The_note_block_has_no_Next_line_from_the_model()
    {
        var block = VibeStateMarkdown.BuildReinjectionBlock(new VibeState { Task = "t", State = "s", Next = "an old next step from a reply" });
        Assert.DoesNotContain("Next:", block, System.StringComparison.Ordinal);
        Assert.DoesNotContain("an old next step", block, System.StringComparison.Ordinal);
    }

    [Fact]
    public void The_state_is_a_distilled_where_are_we_line_not_a_verbatim_echo()
    {
        var state = FluxMuxGatewayHost.DistilledState(
            "the chat handover brief seems to include material that is unhelpful in resuming a chat",
            "are you looping");
        // The task is stated once, and the latest steer is distilled (filler stripped, capped).
        Assert.Contains("on: the chat handover brief", state, System.StringComparison.Ordinal);
        Assert.Contains("latest steer: are you looping", state, System.StringComparison.Ordinal);
        // No verbatim "the person's latest messages, oldest first:" echo.
        Assert.DoesNotContain("the person's latest messages", state, System.StringComparison.Ordinal);
    }

    [Fact]
    public void The_state_does_not_repeat_the_task_when_the_person_has_not_steer()
    {
        var state = FluxMuxGatewayHost.DistilledState("fix the build", "fix the build");
        Assert.Equal("on: fix the build", state);
    }

    [Fact]
    public void The_reinjection_block_drops_the_task_line_when_the_state_already_carries_it()
    {
        // The State line already holds the task ("on: …"), so a separate Task line is noise.
        var block = VibeStateMarkdown.BuildReinjectionBlock(new VibeState
        {
            Task = "fix the build",
            State = "on: fix the build; latest steer: check the logs",
        });
        Assert.Contains("State: on: fix the build", block, System.StringComparison.Ordinal);
        Assert.DoesNotContain("Task: fix the build", block, System.StringComparison.Ordinal);
    }

    [Fact]
    public void A_bare_acknowledgment_is_not_a_steer()
    {
        // "ok" carries no direction, so the State line should not end with it.
        var state = FluxMuxGatewayHost.DistilledState("fix the build", "ok");
        Assert.Equal("on: fix the build", state);
        Assert.DoesNotContain("latest steer", state, System.StringComparison.Ordinal);
    }

    [Fact]
    public void A_bare_acknowledgment_with_punctuation_is_not_a_steer()
    {
        var state = FluxMuxGatewayHost.DistilledState("fix the build", "Sounds good.");
        Assert.Equal("on: fix the build", state);
        Assert.DoesNotContain("latest steer", state, System.StringComparison.Ordinal);
    }

    [Fact]
    public void A_message_with_direction_is_a_steer_even_if_it_starts_with_ok()
    {
        // "ok, now fix the build" has a verb and a noun — it is a steer, not a bare ack.
        var state = FluxMuxGatewayHost.DistilledState("fix the build", "ok, now fix the build first");
        Assert.Contains("latest steer", state, System.StringComparison.Ordinal);
    }
}
