using System;
using System.Text.Json.Nodes;
using FluxMux.Avalonia.Services;
using Xunit;

namespace FluxMux.Avalonia.Tests;

public sealed class GenerationSpeedTrackerTests
{
    [Fact]
    public void Disabled_tracker_does_not_record()
    {
        var tracker = new GenerationSpeedTracker();
        tracker.Begin("local");
        tracker.ProcessSseLine("data: {\"choices\":[{\"delta\":{\"content\":\"hello\"}}]}");
        tracker.Complete();

        Assert.Null(tracker.ReadSnapshot());
    }

    [Fact]
    public void Enabled_tracker_uses_llama_timings_when_present()
    {
        var tracker = new GenerationSpeedTracker();
        tracker.SetEnabled(true);
        tracker.Begin("local");
        tracker.ProcessSseLine("data: {\"timings\":{\"predicted_n\":12,\"predicted_per_second\":48.5}}");
        tracker.Complete();

        var snapshot = tracker.ReadSnapshot();
        Assert.NotNull(snapshot);
        Assert.Equal(48.5, snapshot!.TokensPerSecond, 1);
        Assert.Equal(12, snapshot.CompletionTokens);
        Assert.Contains("local", snapshot.DisplayText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Enabled_tracker_estimates_from_delta_content()
    {
        var tracker = new GenerationSpeedTracker();
        tracker.SetEnabled(true);
        tracker.Begin("cloud");
        tracker.ProcessSseLine("data: {\"choices\":[{\"delta\":{\"content\":\"abcd\"}}]}");
        tracker.ProcessSseLine("data: {\"usage\":{\"completion_tokens\":10}}");
        tracker.Complete();

        var snapshot = tracker.ReadSnapshot();
        Assert.NotNull(snapshot);
        Assert.Equal(10, snapshot!.CompletionTokens);
        Assert.Contains("cloud", snapshot.DisplayText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void JsonBody_visible_content_is_detected()
    {
        var message = """
            {"choices":[{"message":{"content":"hello"},"finish_reason":"stop"}]}
            """;
        var toolCall = """
            {"choices":[{"message":{"tool_calls":[{"function":{"name":"read","arguments":"{}"}}]}}]}
            """;

        Assert.True(OpenAiStreamTelemetryProxy.JsonBodyHasVisibleContent(
            System.Text.Encoding.UTF8.GetBytes(message)));
        Assert.True(OpenAiStreamTelemetryProxy.JsonBodyHasVisibleContent(
            System.Text.Encoding.UTF8.GetBytes(toolCall)));
    }

    [Fact]
    public void JsonBody_reasoning_empty_and_malformed_have_no_visible_content()
    {
        var reasoning = """
            {"choices":[{"message":{"reasoning_content":"thinking"},"finish_reason":"stop"}]}
            """;
        var empty = """
            {"choices":[{"message":{"content":""},"finish_reason":"stop"}]}
            """;

        Assert.False(OpenAiStreamTelemetryProxy.JsonBodyHasVisibleContent(
            System.Text.Encoding.UTF8.GetBytes(reasoning)));
        Assert.False(OpenAiStreamTelemetryProxy.JsonBodyHasVisibleContent(
            System.Text.Encoding.UTF8.GetBytes(empty)));
        Assert.False(OpenAiStreamTelemetryProxy.JsonBodyHasVisibleContent(
            System.Text.Encoding.UTF8.GetBytes("not json")));
        Assert.False(OpenAiStreamTelemetryProxy.JsonBodyHasVisibleContent(ReadOnlySpan<byte>.Empty));
    }

    [Fact]
    public void SseHeaderAndEmptyDataLinesAreNotVisibleContent()
    {
        Assert.False(OpenAiStreamTelemetryProxy.SseLineHasVisibleContent("data: [DONE]"));
        Assert.False(OpenAiStreamTelemetryProxy.SseLineHasVisibleContent("data: {}"));
        Assert.False(OpenAiStreamTelemetryProxy.SseLineHasVisibleContent(
            "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"thinking\"}}]}"));
        Assert.False(OpenAiStreamTelemetryProxy.SseLineHasVisibleContent(
            "data: {\"choices\":[{\"delta\":{\"content\":\"\"}}]}"));

        Assert.True(OpenAiStreamTelemetryProxy.SseLineHasVisibleContent(
            "data: {\"choices\":[{\"delta\":{\"content\":\"hello\"}}]}"));
    }

    [Fact]
    public void EstimateTokenCount_uses_character_heuristic()
    {
        Assert.Equal(0, GenerationSpeedTracker.EstimateTokenCount(string.Empty));
        Assert.Equal(1, GenerationSpeedTracker.EstimateTokenCount("hi"));
        Assert.Equal(3, GenerationSpeedTracker.EstimateTokenCount("hello world"));
    }

    [Fact]
    public void CountDelta_tokens_includes_tool_call_arguments()
    {
        var root = JsonNode.Parse("""
            {"choices":[{"delta":{"tool_calls":[{"function":{"name":"read","arguments":"{}"}}]}}]}
            """) as JsonObject;
        Assert.NotNull(root);
        Assert.True(GenerationSpeedTracker.CountDeltaTokens(root) > 0);
    }

    [Fact]
    public void CountDelta_tokens_includes_reasoning_content()
    {
        var root = JsonNode.Parse("""{"choices":[{"delta":{"reasoning_content":"think"}}]}""") as JsonObject;
        Assert.NotNull(root);
        Assert.Equal(2, GenerationSpeedTracker.CountDeltaTokens(root));
    }

    [Fact]
    public void Enabled_tracker_reports_time_to_first_token()
    {
        var tracker = new GenerationSpeedTracker();
        tracker.SetEnabled(true);
        tracker.Begin("local");

        // Let a little wall-clock time pass so the first-token arrival is measurably after Begin.
        System.Threading.Thread.Sleep(60);
        tracker.ProcessSseLine("data: {\"choices\":[{\"delta\":{\"content\":\"hello\"}}]}");
        tracker.Complete();

        var snapshot = tracker.ReadSnapshot();
        Assert.NotNull(snapshot);
        // TTFT is measured from Begin() to the first generated token, so it must be positive.
        Assert.True(snapshot!.TtftSeconds > 0, $"expected positive TTFT, got {snapshot.TtftSeconds}");
        // And it should be small (the turn only slept ~60ms before the first token).
        Assert.True(snapshot.TtftSeconds < 5.0, $"expected small TTFT, got {snapshot.TtftSeconds}");
    }

    [Fact]
    public void Disabled_tracker_reports_zero_ttft()
    {
        var tracker = new GenerationSpeedTracker();
        tracker.Begin("local");
        tracker.ProcessSseLine("data: {\"choices\":[{\"delta\":{\"content\":\"hello\"}}]}");
        tracker.Complete();

        // Disabled -> no snapshot at all.
        Assert.Null(tracker.ReadSnapshot());
    }
}
