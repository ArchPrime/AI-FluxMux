using System;

namespace FluxMux.Avalonia.Services;

/// <summary>
/// One settle-and-retry when llama-server dies during startup after a kill.
/// The daemon port can look free while CUDA still holds VRAM. Do not AutoStart
/// on app open, and do not retry a second time.
/// </summary>
public static class LocalLaunchStartupRetry
{
    public const int MaxAttempts = 2;
    public const int PortWaitMs = 15000;
    public const int VramSettleMs = 20000;
    public const int VramPollMs = 1000;
    public const double VramFreeGainGiB = 1.0;
    public const double BusyUsedGiB = 6;

    public static bool ShouldRetry(string? stderr, int attemptNumber)
        => attemptNumber < MaxAttempts && !LooksPermanent(stderr);

    public static bool LooksTransientStartupFailure(string? details)
    {
        if (LooksPermanent(details))
        {
            return false;
        }

        var text = details ?? string.Empty;
        return text.Contains("exited during startup", StringComparison.OrdinalIgnoreCase)
            || text.Contains("CUDA", StringComparison.OrdinalIgnoreCase)
            || text.Contains("out of memory", StringComparison.OrdinalIgnoreCase)
            || text.Contains("failed to allocate", StringComparison.OrdinalIgnoreCase);
    }

    public static bool LooksPermanent(string? stderr)
    {
        var text = stderr ?? string.Empty;
        if (text.Length == 0)
        {
            return false;
        }

        return ContainsAny(
            text,
            "unknown argument",
            "unknown option",
            "unrecognized",
            "invalid argument",
            "failed to open",
            "no such file",
            "cannot find the file",
            "gguf_init_from_file: failed",
            "is not a valid gguf");
    }

    /// <summary>
    /// True when the engine reports that the model cannot run in its default expert-cache
    /// mode and needs either --resident-experts or --mmap-experts. This happens with some
    /// MoE builds (e.g. Qwen4 35B-A3B) whose experts need more pinned RAM than is available,
    /// so the default "auto" expert-cache tier cannot be filled. The fix is to retry with
    /// mmap-experts on and an explicit expert-cache size. This is detected from the engine's
    /// own error text, not from the model name, so it applies generically.
    /// </summary>
    public static bool LooksNeedsMmapExperts(string? stderr)
    {
        var text = stderr ?? string.Empty;
        if (text.Length == 0)
        {
            return false;
        }

        return ContainsAny(
            text,
            "use --resident-experts or --mmap-experts",
            "needs the profile-filled vram expert tier",
            "no vram was left for it",
            "expert-cache auto, no vram");
    }

    /// <summary>
    /// True when the engine's startup output says a REQUIRED file is missing (a model
    /// dependency such as an expert-routing profile, a projector, or the model itself).
    /// These are permanent: retrying the same launch cannot make the file appear, so the
    /// caller should stop retrying and tell the user exactly which file to obtain.
    /// </summary>
    public static bool LooksMissingRequiredFile(string? stderr)
    {
        var text = stderr ?? string.Empty;
        if (text.Length == 0)
        {
            return false;
        }

        return ContainsAny(
            text,
            "profile not found",
            "expert profile not found",
            "ship data/profiles",
            "file not found",
            "not found:",
            "no such file",
            "cannot find the file",
            "failed to open");
    }

    /// <summary>
    /// Extracts the path of the missing file the engine named, when it can be found in the
    /// output. Engines phrase it variously: "... not found: &lt;path&gt;", "failed to open
    /// '&lt;path&gt;'", "failed to open model file '&lt;path&gt;'". Handles Windows absolute
    /// paths, POSIX paths, relative paths, and quoted paths. Returns an empty string when no
    /// path can be determined.
    /// </summary>
    public static string ExtractMissingFilePath(string? stderr)
    {
        var text = stderr ?? string.Empty;
        foreach (var marker in new[] { "not found: ", "failed to open " })
        {
            int idx = text.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                continue;
            }

            string rest = text[(idx + marker.Length)..].Trim();
            string path = ExtractPathFromRest(rest);
            if (path.Length > 0)
            {
                return path;
            }
        }

        return string.Empty;
    }

    /// <summary>
    /// Given the text immediately after a "not found: " / "failed to open " marker, extracts
    /// the file path. Handles:
    ///   - quoted paths: 'C:\models\weights.bin' or "/home/user/model.gguf"
    ///   - unquoted Windows paths: C:\AI_Workbench\data\profiles\x.prof; ship ...
    ///   - unquoted POSIX paths: /home/user/models/model.gguf
    ///   - relative paths: models/mmproj.gguf
    ///   - paths preceded by a descriptor: "failed to open model file '/home/...'"
    /// Stops at the first character that cannot be part of a path (semicolon, comma, newline,
    /// or — for unquoted paths — whitespace or a closing quote/paren).
    /// </summary>
    private static string ExtractPathFromRest(string rest)
    {
        if (rest.Length == 0)
        {
            return string.Empty;
        }

        // Quoted path: the path runs to the matching closing quote.
        char first = rest[0];
        if (first == '\'' || first == '"')
        {
            int close = rest.IndexOf(first, 1);
            if (close > 0)
            {
                return rest[1..close];
            }
            // No closing quote; take the rest.
            return rest[1..];
        }

        // Unquoted: if the first token looks like a path (starts with /, \, a drive letter,
        // or is a relative path like "models/mmproj.gguf"), extract it. Otherwise, the marker
        // may be followed by a descriptor word (e.g. "model file") before the actual path —
        // scan forward for a quoted path or a path-like token.
        if (LooksLikePathStart(rest))
        {
            return ExtractUnquotedPath(rest);
        }

        // Scan forward for a quoted path or a path-like token.
        for (int i = 0; i < rest.Length; i++)
        {
            char c = rest[i];
            if (c == '\'' || c == '"')
            {
                int close = rest.IndexOf(c, i + 1);
                if (close > i + 1)
                {
                    string candidate = rest[(i + 1)..close];
                    if (LooksLikePath(candidate))
                    {
                        return candidate;
                    }
                }
            }
            // A path-like token starting at a word boundary.
            if ((c == '/' || c == '\\' || (char.IsLetter(c) && i + 1 < rest.Length && rest[i + 1] == ':'))
                && (i == 0 || rest[i - 1] == ' '))
            {
                string candidate = ExtractUnquotedPath(rest[i..]);
                if (LooksLikePath(candidate))
                {
                    return candidate;
                }
            }
        }

        return string.Empty;
    }

    /// <summary>True when the text starts like a file path (POSIX /, Windows \, a drive letter,
    /// or a relative path containing a separator like "models/mmproj.gguf").</summary>
    private static bool LooksLikePathStart(string text)
    {
        if (text.Length == 0)
        {
            return false;
        }
        char c = text[0];
        if (c == '/' || c == '\\')
        {
            return true;
        }
        // Drive letter: "C:" or "C:\"
        if (char.IsLetter(c) && text.Length > 1 && text[1] == ':')
        {
            return true;
        }
        // Relative path: the first token (up to whitespace or a non-path char) contains a
        // separator. A bare word like "model" does not; "models/mmproj.gguf" does.
        int end = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (ch == ' ' || ch == ';' || ch == ',' || ch == '\r' || ch == '\n' || ch == ')' || ch == '\'' || ch == '"')
            {
                end = i;
                break;
            }
            end = i + 1;
        }
        string token = text[..end];
        return token.Contains('/') || token.Contains('\\');
    }

    /// <summary>True when the text looks like a file path (contains a separator or a drive letter).</summary>
    private static bool LooksLikePath(string text)
    {
        if (text.Length == 0)
        {
            return false;
        }
        return text.Contains('/') || text.Contains('\\') || (text.Length > 1 && text[1] == ':');
    }

    /// <summary>Extracts an unquoted path from the start of the text, stopping at the first
    /// character that cannot be part of a path.</summary>
    private static string ExtractUnquotedPath(string rest)
    {
        int end = rest.Length;
        for (int i = 0; i < rest.Length; i++)
        {
            char c = rest[i];
            // Semicolon, comma, newline, and closing paren/quote are never part of a path.
            if (c == ';' || c == ',' || c == '\r' || c == '\n' || c == ')' || c == '\'' || c == '"')
            {
                end = i;
                break;
            }
            // Whitespace ends an unquoted path (but not a backslash-escaped Windows separator).
            if (c == ' ' && i > 0 && rest[i - 1] != '\\')
            {
                end = i;
                break;
            }
        }

        return rest[..end].Trim();
    }

    /// <summary>
    /// A short, user-facing explanation for a missing-required-file launch failure. Names the
    /// file when it can be determined and says what to do about it. Kept concise (one sentence)
    /// so it fits in the UI's single-line status display without being clipped by an ellipsis.
    /// Returns an empty string when the output does not look like a missing-file failure.
    /// </summary>
    public static string DescribeMissingRequiredFile(string? stderr)
    {
        if (!LooksMissingRequiredFile(stderr))
        {
            return string.Empty;
        }

        string path = ExtractMissingFilePath(stderr);
        string file = path.Length > 0 ? path : "a required file";
        return "Missing file: " + file + " — get it (shipped with model pack or engine data/ dir), then relaunch.";
    }

    /// <summary>
    /// A short, user-facing explanation for a launch failure where the engine needs an
    /// expert profile (MoE models like Qwen4). The engine error "needs the profile-filled
    /// VRAM expert tier" means the model needs its expert profile file to be loaded.
    /// Returns an empty string when the output does not look like an expert-profile failure.
    /// </summary>
    public static string DescribeMissingExpertProfile(string? stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr))
        {
            return string.Empty;
        }

        // The engine reports this when the model needs an expert profile but none is available.
        if (stderr.Contains("needs the profile-filled VRAM expert tier", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("expert-cache auto, no VRAM was left", StringComparison.OrdinalIgnoreCase))
        {
            return "This model needs its expert profile to run. The profile file (e.g. qwen4exp-40x256.prof) must be in the model's data/profiles/ folder or passed via --expert-profile. Get the profile (shipped with the model pack or generated by running the model once), then relaunch.";
        }

        return string.Empty;
    }

    public static bool VramLooksBusy(double usedGiB, double totalGiB)
    {
        if (usedGiB < BusyUsedGiB)
        {
            return false;
        }

        if (totalGiB <= 0)
        {
            return true;
        }

        return usedGiB >= Math.Max(BusyUsedGiB, totalGiB * 0.25);
    }

    public static bool VramLooksSettled(
        bool haveBefore,
        double usedBeforeGiB,
        double freeBeforeGiB,
        bool haveNow,
        double usedNowGiB,
        double freeNowGiB)
    {
        if (!haveNow)
        {
            return true;
        }

        if (!haveBefore)
        {
            return !VramLooksBusy(usedNowGiB, usedNowGiB + freeNowGiB);
        }

        if (Math.Abs(freeNowGiB - freeBeforeGiB) < 0.25
            && Math.Abs(usedNowGiB - usedBeforeGiB) < 0.25
            && !VramLooksBusy(usedNowGiB, usedNowGiB + freeNowGiB))
        {
            return true;
        }

        return freeNowGiB >= freeBeforeGiB + VramFreeGainGiB
            || usedNowGiB <= usedBeforeGiB - VramFreeGainGiB;
    }

    private static bool ContainsAny(string text, params string[] needles)
    {
        foreach (var needle in needles)
        {
            if (text.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
