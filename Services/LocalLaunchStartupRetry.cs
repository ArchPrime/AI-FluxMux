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
    /// output. The engine phrases it as "... not found: &lt;path&gt;" (e.g. an expert profile).
    /// Returns an empty string when no path can be determined.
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
            // The path runs to the first ';', '(', or whitespace that is not part of a Windows
            // path (a drive letter colon is fine; we stop at the first non-path separator).
            int end = rest.Length;
            for (int i = 0; i < rest.Length; i++)
            {
                char c = rest[i];
                if (c == ';' || c == '(' || c == ')' || c == '"' || c == '\'' || c == ',' || c == '\r' || c == '\n')
                {
                    end = i;
                    break;
                }
                if (c == ' ' && i > 0 && rest[i - 1] != '\\')
                {
                    end = i;
                    break;
                }
            }

            string path = rest[..end].Trim();
            if (path.Length > 0)
            {
                return path;
            }
        }

        return string.Empty;
    }

    /// <summary>
    /// A short, user-facing explanation for a missing-required-file launch failure. Names the
    /// file when it can be determined and says what to do about it. Returns an empty string
    /// when the output does not look like a missing-file failure.
    /// </summary>
    public static string DescribeMissingRequiredFile(string? stderr)
    {
        if (!LooksMissingRequiredFile(stderr))
        {
            return string.Empty;
        }

        string path = ExtractMissingFilePath(stderr);
        string file = path.Length > 0 ? path : "a required file";
        return "A required file is missing, so this model cannot load: " + file +
            ". This is not a transient error — retrying will not help. " +
            "Obtain the file (it is usually shipped with the model pack or the engine's data/ directory) " +
            "and place it at the path above, then launch again.";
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
