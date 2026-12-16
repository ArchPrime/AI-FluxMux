using System;
using System.Collections.Generic;
using System.IO;

namespace FluxMux.Updates.Core;

/// <summary>
/// Resolves the standalone FluxMux.Updates updater executable and builds the command-line
/// arguments for each subcommand from the app's current state. Kept in the shared core so
/// the app (and tests) can use the exact same resolution/arg-building the updater relies on.
/// </summary>
public static class UpdatePlan
{
    public const string UpdaterExeName = "FluxMux.Updates.exe";

    /// <summary>
    /// Finds the updater executable. In a published install it sits next to the running app;
    /// in a development build it is produced in the sibling FluxMux.Updates bin output.
    /// Returns null when it cannot be located.
    /// </summary>
    public static string? ResolveUpdaterExe(string appBaseDirectory)
    {
        var candidates = new List<string>();

        // 1. Next to the running app (published install).
        candidates.Add(Path.Combine(appBaseDirectory, UpdaterExeName));

        // 2. Development layout: the app runs from <repo>\FluxMux.Avalonia\bin\Debug\net10.0,
        //    and the updater (WinForms, net10.0-windows) builds to
        //    <repo>\FluxMux.Updates\bin\Debug\net10.0-windows.
        try
        {
            var appDir = new DirectoryInfo(appBaseDirectory);
            for (var i = 0; i < 6 && appDir is not null; i++)
            {
                candidates.Add(Path.Combine(appDir.FullName, "..", "..", "..", "..",
                    "FluxMux.Updates", "bin", "Debug", "net10.0-windows", UpdaterExeName));
                appDir = appDir.Parent;
            }
        }
        catch
        {
        }

        foreach (var candidate in candidates)
        {
            try
            {
                var full = Path.GetFullPath(candidate);
                if (File.Exists(full))
                {
                    return full;
                }
            }
            catch
            {
            }
        }

        return null;
    }

    /// <summary>
    /// Builds the argument array for the llama-server subcommand.
    /// </summary>
    public static IReadOnlyList<string> LlamaArgs(string serverDir, string? preferredCudaMinor = null)
    {
        var args = new List<string> { "llama", "--server-dir", serverDir };
        if (!string.IsNullOrWhiteSpace(preferredCudaMinor))
        {
            args.Add("--cuda-minor");
            args.Add(preferredCudaMinor);
        }
        return args;
    }

    /// <summary>
    /// Builds the argument array for the AI-FluxMux subcommand.
    /// </summary>
    public static IReadOnlyList<string> FluxMuxArgs(string installDir, string feedUrl)
    {
        var args = new List<string> { "fluxmux", "--install-dir", installDir, "--feed-url", feedUrl };
        return args;
    }

    /// <summary>
    /// Builds the argument array for the DeepSeek Harness subcommand.
    /// </summary>
    public static IReadOnlyList<string> HarnessArgs(string? dshPath = null)
    {
        var args = new List<string> { "harness" };
        if (!string.IsNullOrWhiteSpace(dshPath))
        {
            args.Add("--dsh-path");
            args.Add(dshPath);
        }

        return args;
    }

    /// <summary>
    /// Builds the argument array for the Basalt subcommand.
    /// </summary>
    public static IReadOnlyList<string> BasaltArgs(string serverDir)
    {
        var args = new List<string> { "basalt", "--server-dir", serverDir };
        return args;
    }

    /// <summary>
    /// Builds the argument array for the <c>batch</c> subcommand, which updates several
    /// components in a single run (one close/restart of AI-FluxMux instead of one per
    /// component). Each component is included only when its <c>include</c> flag is set and
    /// its required path/URL is present. The updater runs them in a safe order and reports
    /// each one's result, continuing past failures.
    /// </summary>
    public static IReadOnlyList<string> BatchArgs(
        bool includeFluxMux,
        string? fluxMuxInstallDir,
        string? fluxMuxFeedUrl,
        bool includeLlama,
        string? llamaServerDir,
        string? llamaCudaMinor,
        bool includeBasalt,
        string? basaltServerDir,
        bool includeHarness,
        string? harnessDshPath,
        bool forceReinstall = false)
    {
        var args = new List<string> { "batch" };

        // (12/16: --force tells the updater to re-download the current version even when
        // the installed version matches the latest. This is needed when an installation is
        // broken (e.g. missing uv.lock) but the version number is unchanged.)
        if (forceReinstall)
        {
            args.Add("--force");
        }

        if (includeFluxMux && !string.IsNullOrWhiteSpace(fluxMuxInstallDir))
        {
            args.Add("--fluxmux");
            args.Add("--install-dir");
            args.Add(fluxMuxInstallDir!);
            if (!string.IsNullOrWhiteSpace(fluxMuxFeedUrl))
            {
                args.Add("--feed-url");
                args.Add(fluxMuxFeedUrl!);
            }
        }

        if (includeLlama && !string.IsNullOrWhiteSpace(llamaServerDir))
        {
            args.Add("--llama");
            args.Add("--server-dir");
            args.Add(llamaServerDir!);
            if (!string.IsNullOrWhiteSpace(llamaCudaMinor))
            {
                args.Add("--cuda-minor");
                args.Add(llamaCudaMinor!);
            }
        }

        if (includeBasalt && !string.IsNullOrWhiteSpace(basaltServerDir))
        {
            args.Add("--basalt");
            // BasaltCommand looks for the "server-dir" option (not "basalt-dir"). The batch
            // update previously added "--basalt-dir", which ParseOptions stored under the key
            // "basalt-dir" — so BasaltCommand never found "server-dir" and failed with
            // "server-dir is required". Use "--server-dir" so the option name matches.
            args.Add("--server-dir");
            args.Add(basaltServerDir!);
        }

        if (includeHarness)
        {
            args.Add("--harness");
            if (!string.IsNullOrWhiteSpace(harnessDshPath))
            {
                args.Add("--dsh-path");
                args.Add(harnessDshPath!);
            }
        }

        return args;
    }
}
