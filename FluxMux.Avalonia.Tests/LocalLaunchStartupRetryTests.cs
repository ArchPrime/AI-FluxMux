using FluxMux.Avalonia.Services;
using Xunit;

namespace FluxMux.Avalonia.Tests;

public sealed class LocalLaunchStartupRetryTests
{
    [Fact]
    public void ShouldRetry_a_first_empty_crash()
    {
        Assert.True(LocalLaunchStartupRetry.ShouldRetry(stderr: null, attemptNumber: 1));
        Assert.True(LocalLaunchStartupRetry.ShouldRetry(string.Empty, 1));
    }

    [Fact]
    public void ShouldRetry_a_cuda_busy_or_oom_tail()
    {
        Assert.True(LocalLaunchStartupRetry.ShouldRetry("CUDA error: out of memory", 1));
        Assert.True(LocalLaunchStartupRetry.ShouldRetry("ggml_backend_cuda: failed to allocate", 1));
    }

    [Fact]
    public void LooksTransientStartupFailure_matches_an_exit_during_startup()
    {
        Assert.True(LocalLaunchStartupRetry.LooksTransientStartupFailure(
            "llama-server exited during startup. Last llama-server output: CUDA"));
        Assert.False(LocalLaunchStartupRetry.LooksTransientStartupFailure(
            "error: unknown argument --not-a-flag"));
    }

    [Fact]
    public void ShouldNotRetry_a_second_attempt()
    {
        Assert.False(LocalLaunchStartupRetry.ShouldRetry("CUDA error: out of memory", 2));
    }

    [Theory]
    [InlineData("error: unknown argument --not-a-flag")]
    [InlineData("gguf_init_from_file: failed to open file")]
    [InlineData("failed to open 'missing.gguf': no such file")]
    public void ShouldNotRetry_a_permanent_launch_error(string stderr)
    {
        Assert.True(LocalLaunchStartupRetry.LooksPermanent(stderr));
        Assert.False(LocalLaunchStartupRetry.ShouldRetry(stderr, 1));
    }

    [Fact]
    public void VramLooksBusy_when_used_is_still_a_large_fraction()
    {
        Assert.True(LocalLaunchStartupRetry.VramLooksBusy(usedGiB: 20, totalGiB: 32));
        Assert.False(LocalLaunchStartupRetry.VramLooksBusy(usedGiB: 2, totalGiB: 32));
    }

    [Fact]
    public void VramLooksSettled_when_free_rises_after_a_kill()
    {
        Assert.True(LocalLaunchStartupRetry.VramLooksSettled(
            haveBefore: true,
            usedBeforeGiB: 22,
            freeBeforeGiB: 8,
            haveNow: true,
            usedNowGiB: 4,
            freeNowGiB: 26));
        Assert.False(LocalLaunchStartupRetry.VramLooksSettled(
            haveBefore: true,
            usedBeforeGiB: 22,
            freeBeforeGiB: 8,
            haveNow: true,
            usedNowGiB: 21.8,
            freeNowGiB: 8.1));
    }

    [Theory]
    [InlineData("[server] error: expert profile not found: C:\\AI_Workbench\\data\\profiles\\qwen4exp-40x256.prof; ship data/profiles with the engine")]
    [InlineData("failed to open 'missing.gguf': no such file")]
    [InlineData("error: file not found: /models/mmproj.gguf")]
    // Different engines and different kinds of missing dependency — the classifier must be
    // generic, not tied to one model or one engine's phrasing.
    [InlineData("llama-server: failed to open model file '/home/user/models/model.gguf'")]
    [InlineData("gguf_init_from_file: failed to open file: /data/models/llama-3-8b.gguf")]
    [InlineData("error: cannot find the file 'C:\\models\\projector.safetensors'")]
    [InlineData("No such file or directory: /etc/basalt/config.json")]
    [InlineData("error: failed to open C:\\Users\\me\\models\\weights.bin")]
    public void LooksMissingRequiredFile_matches_a_missing_dependency(string stderr)
    {
        Assert.True(LocalLaunchStartupRetry.LooksMissingRequiredFile(stderr));
    }

    [Theory]
    [InlineData("CUDA error: out of memory")]
    [InlineData("error: unknown argument --not-a-flag")]
    [InlineData("ggml_backend_cuda: failed to allocate")]
    [InlineData("[server] ready http://127.0.0.1:5002/v1")]
    [InlineData("")]
    [InlineData(null)]
    public void LooksMissingRequiredFile_ignores_non_missing_failures(string? stderr)
    {
        Assert.False(LocalLaunchStartupRetry.LooksMissingRequiredFile(stderr));
    }

    [Theory]
    // Windows absolute path (the Basalt expert-profile case).
    [InlineData("[server] error: expert profile not found: C:\\AI_Workbench\\data\\profiles\\qwen4exp-40x256.prof; ship data/profiles", @"C:\AI_Workbench\data\profiles\qwen4exp-40x256.prof")]
    // POSIX absolute path (llama-server / Linux).
    [InlineData("llama-server: failed to open model file '/home/user/models/model.gguf'", "/home/user/models/model.gguf")]
    // Quoted path.
    [InlineData("error: failed to open 'C:\\models\\weights.bin'", @"C:\models\weights.bin")]
    // Relative path.
    [InlineData("error: file not found: models/mmproj.gguf", "models/mmproj.gguf")]
    public void ExtractMissingFilePath_pulls_the_named_path(string stderr, string expected)
    {
        Assert.Equal(expected, LocalLaunchStartupRetry.ExtractMissingFilePath(stderr));
    }

    [Fact]
    public void ExtractMissingFilePath_is_empty_when_no_path_is_named()
    {
        // A missing-file error that does not name a path (e.g. a bare "no such file").
        Assert.Equal(string.Empty, LocalLaunchStartupRetry.ExtractMissingFilePath("error: no such file"));
    }

    [Theory]
    [InlineData("[server] error: expert profile not found: C:\\AI_Workbench\\data\\profiles\\qwen4exp-40x256.prof; ship data/profiles with the engine")]
    [InlineData("llama-server: failed to open model file '/home/user/models/model.gguf'")]
    public void DescribeMissingRequiredFile_names_the_file_and_says_what_to_do(string stderr)
    {
        string note = LocalLaunchStartupRetry.DescribeMissingRequiredFile(stderr);
        Assert.Contains("Missing file:", note);
        Assert.Contains("get it", note);
        // The named path must appear in the note.
        string path = LocalLaunchStartupRetry.ExtractMissingFilePath(stderr);
        Assert.Contains(path, note);
    }

    [Fact]
    public void DescribeMissingRequiredFile_falls_back_to_generic_when_no_path_is_named()
    {
        string note = LocalLaunchStartupRetry.DescribeMissingRequiredFile("error: no such file");
        Assert.Contains("a required file", note);
        Assert.Contains("get it", note);
    }

    [Fact]
    public void DescribeMissingRequiredFile_is_empty_for_a_non_missing_failure()
    {
        Assert.Equal(string.Empty, LocalLaunchStartupRetry.DescribeMissingRequiredFile("CUDA error: out of memory"));
    }

    [Theory]
    [InlineData("[server] error: verify: needs the profile-filled VRAM expert tier (the model file's profile and --expert-cache); with --expert-cache auto, no VRAM was left for it")]
    [InlineData("[server] error: the experts need 16.9 GiB of RAM, 15.9 GiB can be pinned; use --resident-experts or --mmap-experts")]
    public void LooksNeedsMmapExperts_matches_expert_tier_failures(string stderr)
    {
        Assert.True(LocalLaunchStartupRetry.LooksNeedsMmapExperts(stderr));
    }

    [Theory]
    [InlineData("CUDA error: out of memory")]
    [InlineData("[server] ready http://127.0.0.1:5002/v1")]
    [InlineData("")]
    [InlineData(null)]
    public void LooksNeedsMmapExperts_ignores_other_failures(string? stderr)
    {
        Assert.False(LocalLaunchStartupRetry.LooksNeedsMmapExperts(stderr));
    }
}
