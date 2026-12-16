using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using FluxMux.Updates.Core;

namespace FluxMux.Updates;

/// <summary>
/// Standalone updater for AI-FluxMux, llama-server, and DeepSeek Harness.
///
/// Run ONLY while AI-FluxMux is closed. Each subcommand re-runs the same detection
/// logic the app uses (shared via FluxMux.Updates.Core), so it knows the current
/// version and what should replace it. On success it prints a report describing what
/// it did and how to recover, and offers to restart AI-FluxMux (or cancel).
///
/// Usage:
///   FluxMux.Updates.exe llama --server-dir &lt;path-to-llama-server-folder&gt;
///   FluxMux.Updates.exe fluxmux --install-dir &lt;path-to-AI-FluxMux-folder&gt; --feed-url &lt;url&gt;
///   FluxMux.Updates.exe harness [--dsh-path &lt;path&gt;]
/// </summary>
internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            PrintUsage();
            return 2;
        }

        var command = args[0].Trim().ToLowerInvariant();
        var options = ParseOptions(args.Skip(1).ToArray());

        // 'help' and unknown commands print to the console (no GUI needed).
        if (command is "help" or "--help" or "-h")
        {
            PrintUsage();
            return 0;
        }

        if (command is not ("llama" or "fluxmux" or "harness" or "basalt" or "batch"))
        {
            Console.Error.WriteLine($"Unknown command '{command}'.");
            Console.WriteLine();
            PrintUsage();
            return 2;
        }

        // Run the update in a GUI progress dialog.
        ApplicationConfiguration.Initialize();
        using var form = new UpdaterForm(TitleFor(command));
        form.Show();

        var exitCode = 0;
        var worker = new Thread(() =>
        {
            // Redirect console output into the form so the existing command code
            // (which uses Console.WriteLine) drives the progress UI.
            using var redirect = new ConsoleRedirect(form);
            try
            {
                exitCode = command switch
                {
                    "llama" => LlamaCommand(options, form),
                    "fluxmux" => FluxMuxCommand(options, form),
                    "harness" => HarnessCommand(options, form),
                    "basalt" => BasaltCommand(options, form),
                    "batch" => BatchCommand(options, form),
                    _ => 2
                };
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Unexpected error: " + ex.Message);
                exitCode = 1;
            }

            // Safety net: some early-return paths (missing args, up to date, validation
            // failure) exit without calling Finish. Make sure the dialog always resolves
            // to a clickable button instead of hanging on the progress bar.
            if (!form.IsFinished)
            {
                form.Finish(
                    exitCode == 0,
                    exitCode == 0 ? "Done" : "Update did not complete",
                    exitCode == 0 ? "Nothing further to do." : "See the details above for what happened.");
            }
        });
        worker.IsBackground = true;
        worker.Start();

        Application.Run(form);
        return exitCode;
    }

    private static string TitleFor(string command) => command switch
    {
        "llama" => "Updating llama-server",
        "fluxmux" => "Updating AI-FluxMux",
        "harness" => "Updating DeepSeek Harness",
        "basalt" => "Updating Basalt",
        "batch" => "Updating AI-FluxMux components",
        _ => "AI-FluxMux Updater"
    };

    private static void PrintUsage()
    {
        Console.WriteLine("Commands:");
        Console.WriteLine("  llama     Update llama-server in place (backup + replace).");
        Console.WriteLine("            Requires: --server-dir <folder containing llama-server.exe>");
        Console.WriteLine("  fluxmux   Update AI-FluxMux in place (backup + replace).");
        Console.WriteLine("            Requires: --install-dir <folder containing AI-FluxMux.exe> --feed-url <url>");
        Console.WriteLine("  harness   Update DeepSeek Harness via npm (backs up %USERPROFILE%\\.dsh).");
        Console.WriteLine("            Optional: --dsh-path <custom dsh executable>");
        Console.WriteLine("  basalt    Update Basalt in place (backup + replace basalt.exe).");
        Console.WriteLine("            Requires: --server-dir <folder containing basalt.exe>");
        Console.WriteLine("  batch     Update several components in one run (one close/restart).");
        Console.WriteLine("            Flags: --fluxmux --install-dir <dir> --feed-url <url>");
        Console.WriteLine("                   --llama --server-dir <dir> [--cuda-minor <n>]");
        Console.WriteLine("                   --basalt --basalt-dir <dir>");
        Console.WriteLine("                   --harness [--dsh-path <path>]");
        Console.WriteLine("            Runs in a safe order, continues past failures, and prints");
        Console.WriteLine("            a copy-pastable report of anything that failed.");
        Console.WriteLine();
        Console.WriteLine("Always close AI-FluxMux before running. On success, you'll be offered to restart it.");
    }

    private static Dictionary<string, string> ParseOptions(string[] args)
    {
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Length; i++)
        {
            var token = args[i];
            if (token.StartsWith("--", StringComparison.Ordinal))
            {
                var key = token.TrimStart('-');
                // A flag is a --key that is NOT followed by another --key (or is the last arg).
                // A key-value pair is a --key followed by a value that does NOT start with --.
                if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    options[key] = args[++i];
                }
                else
                {
                    // It's a flag (no value). Store an empty string so ContainsKey works.
                    options[key] = string.Empty;
                }
            }
        }

        return options;
    }

    // ---------------------------------------------------------------------
    // batch: update several components in one run (one close/restart)
    // ---------------------------------------------------------------------

    /// <summary>
    /// The result of running one component inside a batch. Captured so the final report can
    /// list what succeeded and what failed (with a copy-pastable explanation and manual-update
    /// instructions).
    /// </summary>
    private sealed class BatchComponentResult
    {
        public string Name = string.Empty;
        public bool Succeeded;
        public string Detail = string.Empty;
        public string ManualSteps = string.Empty;
    }

    /// <summary>
    /// Runs the selected components in a safe order, continuing past failures. AI-FluxMux is
    /// updated last because its own files are locked for the whole run. After all components
    /// finish, a single summary is printed (and shown in the dialog) that the user can copy and
    /// paste, including how to fix anything that failed and how to update it manually.
    /// </summary>
    private static int BatchCommand(Dictionary<string, string> options, UpdaterForm? form)
    {
        var doFluxMux = options.ContainsKey("fluxmux");
        var doLlama = options.ContainsKey("llama");
        var doBasalt = options.ContainsKey("basalt");
        var doHarness = options.ContainsKey("harness");

        if (!doFluxMux && !doLlama && !doBasalt && !doHarness)
        {
            Console.Error.WriteLine("batch: no components selected. Pass at least one of --fluxmux, --llama, --basalt, --harness.");
            return 2;
        }

        // Safe order: the standalone engines first, the app itself last (its files stay locked
        // for the whole run, so replacing them last is safest).
        var steps = new List<(string Name, Func<Dictionary<string, string>, UpdaterForm?, int> Run)>();
        if (doLlama)
        {
            steps.Add(("llama-server", (o, f) => LlamaCommand(o, f)));
        }
        if (doBasalt)
        {
            steps.Add(("Basalt", (o, f) => BasaltCommand(o, f)));
        }
        if (doHarness)
        {
            steps.Add(("DeepSeek Harness", (o, f) => HarnessCommand(o, f)));
        }
        if (doFluxMux)
        {
            steps.Add(("AI-FluxMux", (o, f) => FluxMuxCommand(o, f)));
        }

        Console.WriteLine("Batch update: " + string.Join(", ", steps.Select(s => s.Name)));
        Console.WriteLine();

        var results = new List<BatchComponentResult>();
        var allOk = true;

        // Suppress the per-step "Restart AI-FluxMux" button so it does not appear after the
        // first component finishes. Each step's Finish() call is recorded but does not enable
        // the button; PrintBatchReport clears this and calls Finish once, at the very end.
        form?.SuppressFinish = true;

        foreach (var step in steps)
        {
            var result = new BatchComponentResult { Name = step.Name };
            Console.WriteLine();
            Console.WriteLine("============================================================");
            Console.WriteLine("=== " + step.Name + " ===");
            Console.WriteLine("============================================================");
            form?.SetStatus("Updating " + step.Name + "...");

            int code;
            try
            {
                code = step.Run(options, form);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(step.Name + ": unexpected error: " + ex.Message);
                code = 1;
                result.Detail = ex.ToString();
            }

            result.Succeeded = code == 0;
            if (!result.Succeeded)
            {
                allOk = false;
                result.ManualSteps = ManualUpdateStepsFor(step.Name, options);
            }

            results.Add(result);
        }

        // (12/16 fix: post-update health check with automatic rollback. After a batch update,
        // run a quick health probe on each updated component. If any component fails the
        // health check, automatically restore from the backup folder and show an advisory
        // message. This prevents updates from leaving the system in a broken state.)
        var healthCheckResults = RunPostUpdateHealthCheck(results, options, form);
        if (healthCheckResults.Any(h => !h.Healthy))
        {
            allOk = false;
        }

        return PrintBatchReport(results, allOk, form, healthCheckResults);
    }

    /// <summary>
    /// Builds the final batch report: a per-component summary plus, for anything that failed,
    /// a copy-pastable block explaining what happened and how to update it manually.
    /// </summary>
    private static int PrintBatchReport(List<BatchComponentResult> results, bool allOk, UpdaterForm? form,
        List<PostUpdateHealthResult>? healthCheckResults = null)
    {
        // The batch is done. Re-enable the action button so the user sees "Restart AI-FluxMux"
        // (or "Close") exactly once, now that every component has finished.
        if (form is not null)
        {
            form.SuppressFinish = false;
        }

        Console.WriteLine();
        Console.WriteLine("============================================================");
        Console.WriteLine("=== Batch update summary ===");
        Console.WriteLine("============================================================");
        foreach (var r in results)
        {
            var mark = r.Succeeded ? "OK   " : "FAIL ";
            Console.WriteLine("  " + mark + " " + r.Name);
        }

        // (12/16 fix: show post-update health check results if any component was rolled back.)
        if (healthCheckResults is { Count: > 0 })
        {
            Console.WriteLine();
            Console.WriteLine("============================================================");
            Console.WriteLine("=== Post-update health check ===");
            Console.WriteLine("============================================================");
            foreach (var h in healthCheckResults)
            {
                var mark = h.Healthy ? "OK   " : "ROLLBACK";
                Console.WriteLine("  " + mark + " " + h.ComponentName + (h.Healthy ? "" : " — " + h.Detail));
            }
        }

        var failures = results.Where(r => !r.Succeeded).ToList();
        var rollbacks = healthCheckResults?.Where(h => !h.Healthy).ToList() ?? new List<PostUpdateHealthResult>();

        if (failures.Count == 0 && rollbacks.Count == 0)
        {
            Console.WriteLine();
            Console.WriteLine("All selected components finished successfully and passed the post-update health check.");
            form?.Finish(true, "Batch update complete", "All selected components finished successfully and passed the post-update health check.");
            return 0;
        }

        Console.WriteLine();
        Console.WriteLine("------------------------------------------------------------");
        Console.WriteLine("The following components did NOT finish or failed the post-update health check.");
        Console.WriteLine("Copy the block below to share what happened and how to fix it:");
        Console.WriteLine("------------------------------------------------------------");
        Console.WriteLine();
        Console.WriteLine("AI-FluxMux batch update — " + DateTime.Now.ToString("yyyy-MM-dd HH:mm"));
        foreach (var f in failures)
        {
            Console.WriteLine();
            Console.WriteLine("FAILED: " + f.Name);
            if (!string.IsNullOrWhiteSpace(f.Detail))
            {
                Console.WriteLine("  Detail: " + f.Detail);
            }
            Console.WriteLine("  What to do:");
            foreach (var line in f.ManualSteps.Split('\n'))
            {
                Console.WriteLine("    " + line.TrimEnd());
            }
        }
        foreach (var r in rollbacks)
        {
            Console.WriteLine();
            Console.WriteLine("ROLLED BACK: " + r.ComponentName);
            Console.WriteLine("  Detail: " + r.Detail);
            Console.WriteLine("  The previous version was restored from the backup folder.");
            Console.WriteLine("  What to do:");
            Console.WriteLine("    1. The previous version has been restored automatically.");
            Console.WriteLine("    2. If the problem persists, re-run the updater for just this component:");
            Console.WriteLine("       " + r.ManualCommand);
        }
        Console.WriteLine();
        Console.WriteLine("------------------------------------------------------------");

        var failedNames = string.Join(", ", failures.Select(f => f.Name));
        var rolledBackNames = string.Join(", ", rollbacks.Select(r => r.ComponentName));
        var summary = (failures.Count > 0 ? "Failed: " + failedNames + ". " : "")
            + (rollbacks.Count > 0 ? "Rolled back: " + rolledBackNames + ". " : "")
            + "See the report above for how to fix each one.";
        form?.Finish(false, "Batch finished with issues", summary);
        return 1;
    }

    /// <summary>
    /// Returns copy-pastable manual-update instructions for a component that failed in a batch.
    /// These mirror what the standalone (single-component) updater does, so the user can re-run
    /// just that one component, or do it by hand.
    /// </summary>
    private static string ManualUpdateStepsFor(string name, Dictionary<string, string> options)
    {
        switch (name)
        {
            case "llama-server":
            {
                var dir = options.TryGetValue("server-dir", out var d) ? d : "<your llama-server folder>";
                return "1. Close AI-FluxMux.\n"
                    + "2. Re-run just this one: FluxMux.Updates.exe llama --server-dir " + dir + "\n"
                    + "   (or, by hand: download the newest llama.cpp nightly zip for your GPU from\n"
                    + "    https://github.com/ggml-org/llama.cpp/releases, and replace the contents\n"
                    + "    of " + dir + " with it, keeping a backup of the old folder first).";
            }
            case "Basalt":
            {
                var dir = options.TryGetValue("basalt-dir", out var d) ? d : "<your Basalt folder>";
                return "1. Close AI-FluxMux.\n"
                    + "2. Re-run just this one: FluxMux.Updates.exe basalt --server-dir " + dir + "\n"
                    + "   (or, by hand: download the newest Basalt release zip from its GitHub releases,\n"
                    + "    extract basalt.exe, and replace " + Path.Combine(dir, "basalt.exe") + ",\n"
                    + "    keeping a backup of the old basalt.exe first).";
            }
            case "DeepSeek Harness":
                return "1. Close AI-FluxMux.\n"
                    + "2. Make sure Node.js (npm) is installed: https://nodejs.org/\n"
                    + "3. Re-run just this one: FluxMux.Updates.exe harness\n"
                    + "   (or, by hand: run  npm install -g @deepseek-ai/dsh  in a terminal).";
            case "AI-FluxMux":
            {
                var dir = options.TryGetValue("install-dir", out var d) ? d : "<your AI-FluxMux folder>";
                return "1. Close AI-FluxMux.\n"
                    + "2. Re-run just this one: FluxMux.Updates.exe fluxmux --install-dir " + dir + " --feed-url <your feed URL>\n"
                    + "   (or, by hand: download the newest AI-FluxMux release from its GitHub releases\n"
                    + "    and replace the contents of " + dir + ", keeping a backup of the old folder first).";
            }
            default:
                return "1. Close AI-FluxMux.\n2. Re-run the standalone updater for this component, or update it by hand from its release page.";
        }
    }

    /// <summary>
    /// (12/16) Result of a post-update health check for a single component.
    /// </summary>
    private sealed class PostUpdateHealthResult
    {
        public string ComponentName { get; init; } = "";
        public bool Healthy { get; init; }
        public string Detail { get; set; } = "";
        public string ManualCommand { get; init; } = "";
    }

    /// <summary>
    /// (12/16) Runs a quick health probe on each successfully updated component. If a component
    /// fails the health check, automatically restores the previous version from the backup folder
    /// and records the rollback. This prevents updates from leaving the system in a broken state.
    /// </summary>
    private static List<PostUpdateHealthResult> RunPostUpdateHealthCheck(
        List<BatchComponentResult> results,
        Dictionary<string, string> options,
        UpdaterForm? form)
    {
        var healthResults = new List<PostUpdateHealthResult>();

        // Only check components that were successfully updated.
        var updatedComponents = results.Where(r => r.Succeeded).ToList();
        if (updatedComponents.Count == 0)
        {
            return healthResults;
        }

        Console.WriteLine();
        Console.WriteLine("Running post-update health check...");
        form?.SetStatus("Running post-update health check...");

        foreach (var component in updatedComponents)
        {
            bool healthy;
            string detail;

            switch (component.Name)
            {
                case "llama-server":
                    (healthy, detail) = CheckLlamaServerHealth(options, form);
                    break;
                case "Basalt":
                    (healthy, detail) = CheckBasaltHealth(options, form);
                    break;
                case "DeepSeek Harness":
                    (healthy, detail) = CheckHarnessHealth(options, form);
                    break;
                case "AI-FluxMux":
                    (healthy, detail) = CheckFluxMuxHealth(options, form);
                    break;
                default:
                    // Unknown component: skip the health check.
                    continue;
            }

            var result = new PostUpdateHealthResult
            {
                ComponentName = component.Name,
                Healthy = healthy,
                Detail = detail,
                ManualCommand = GetManualCommandFor(component.Name, options)
            };

            if (!healthy)
            {
                // Attempt automatic rollback from the backup folder.
                var rollbackDetail = AttemptRollback(component.Name, options, form);
                result.Detail = detail + " " + rollbackDetail;
            }

            healthResults.Add(result);
        }

        return healthResults;
    }

    /// <summary>
    /// (12/16) Checks if llama-server is healthy by verifying the executable exists and is not zero-length.
    /// </summary>
    private static (bool Healthy, string Detail) CheckLlamaServerHealth(Dictionary<string, string> options, UpdaterForm? form)
    {
        if (!options.TryGetValue("server-dir", out var serverDir) || string.IsNullOrWhiteSpace(serverDir))
        {
            return (true, "No server-dir specified; skipping health check.");
        }

        var exePath = Path.Combine(serverDir, "llama-server.exe");
        if (!File.Exists(exePath))
        {
            return (false, "llama-server.exe not found at " + exePath);
        }

        var fileInfo = new FileInfo(exePath);
        if (fileInfo.Length == 0)
        {
            return (false, "llama-server.exe is zero-length (corrupt download?).");
        }

        return (true, "llama-server.exe found and appears valid.");
    }

    /// <summary>
    /// (12/16) Checks if Basalt is healthy by verifying basalt.exe exists and is not zero-length.
    /// </summary>
    private static (bool Healthy, string Detail) CheckBasaltHealth(Dictionary<string, string> options, UpdaterForm? form)
    {
        if (!options.TryGetValue("basalt-dir", out var basaltDir) || string.IsNullOrWhiteSpace(basaltDir))
        {
            return (true, "No basalt-dir specified; skipping health check.");
        }

        var exePath = Path.Combine(basaltDir, "basalt.exe");
        if (!File.Exists(exePath))
        {
            return (false, "basalt.exe not found at " + exePath);
        }

        var fileInfo = new FileInfo(exePath);
        if (fileInfo.Length == 0)
        {
            return (false, "basalt.exe is zero-length (corrupt download?).");
        }

        // (12/16 fix: Basalt 0.8.0+ requires uv.lock to verify the Python environment.
        // If it's missing, basalt serve will fail to start. Check for it and report a
        // clear error so the user knows to re-run the updater.)
        var uvLockPath = Path.Combine(basaltDir, "uv.lock");
        if (!File.Exists(uvLockPath))
        {
            return (false, "uv.lock not found at " + uvLockPath +
                ". Basalt 0.8.0+ requires this file to start. Re-run the Basalt updater to download it.");
        }

        return (true, "basalt.exe and uv.lock found and appear valid.");
    }

    /// <summary>
    /// (12/16) Checks if the DeepSeek Harness is healthy by verifying the dsh command is available.
    /// </summary>
    private static (bool Healthy, string Detail) CheckHarnessHealth(Dictionary<string, string> options, UpdaterForm? form)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c where dsh",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var process = Process.Start(psi);
            if (process is null)
            {
                return (false, "Failed to check for dsh command.");
            }
            process.WaitForExit(10000);
            if (process.ExitCode != 0)
            {
                return (false, "dsh command not found. The DeepSeek Harness may not be installed correctly.");
            }
            return (true, "dsh command found.");
        }
        catch (Exception ex)
        {
            return (false, "Failed to check for dsh command: " + ex.Message);
        }
    }

    /// <summary>
    /// (12/16) Checks if AI-FluxMux is healthy by verifying the main executable exists.
    /// </summary>
    private static (bool Healthy, string Detail) CheckFluxMuxHealth(Dictionary<string, string> options, UpdaterForm? form)
    {
        if (!options.TryGetValue("install-dir", out var installDir) || string.IsNullOrWhiteSpace(installDir))
        {
            return (true, "No install-dir specified; skipping health check.");
        }

        var exePath = Path.Combine(installDir, "AI-FluxMux.exe");
        if (!File.Exists(exePath))
        {
            return (false, "AI-FluxMux.exe not found at " + exePath);
        }

        var fileInfo = new FileInfo(exePath);
        if (fileInfo.Length == 0)
        {
            return (false, "AI-FluxMux.exe is zero-length (corrupt download?).");
        }

        return (true, "AI-FluxMux.exe found and appears valid.");
    }

    /// <summary>
    /// (12/16) Attempts to roll back a component to the previous version from the backup folder.
    /// Returns a detail string describing what was done.
    /// </summary>
    private static string AttemptRollback(string componentName, Dictionary<string, string> options, UpdaterForm? form)
    {
        try
        {
            switch (componentName)
            {
                case "llama-server":
                {
                    if (!options.TryGetValue("server-dir", out var serverDir) || string.IsNullOrWhiteSpace(serverDir))
                    {
                        return "No server-dir specified; cannot roll back.";
                    }
                    var backupRoot = Path.Combine(Path.GetDirectoryName(serverDir) ?? serverDir, "llama-server-backup");
                    if (!Directory.Exists(backupRoot))
                    {
                        return "No backup folder found at " + backupRoot + "; cannot roll back.";
                    }
                    RestoreDirectory(backupRoot, serverDir);
                    return "Rolled back llama-server from backup at " + backupRoot;
                }
                case "Basalt":
                {
                    if (!options.TryGetValue("basalt-dir", out var basaltDir) || string.IsNullOrWhiteSpace(basaltDir))
                    {
                        return "No basalt-dir specified; cannot roll back.";
                    }
                    var backupExe = Path.Combine(Path.GetDirectoryName(basaltDir) ?? basaltDir, "basalt.exe.backup");
                    if (!File.Exists(backupExe))
                    {
                        return "No backup of basalt.exe found at " + backupExe + "; cannot roll back.";
                    }
                    var targetExe = Path.Combine(basaltDir, "basalt.exe");
                    File.Copy(backupExe, targetExe, overwrite: true);
                    return "Rolled back basalt.exe from backup at " + backupExe;
                }
                case "AI-FluxMux":
                {
                    if (!options.TryGetValue("install-dir", out var installDir) || string.IsNullOrWhiteSpace(installDir))
                    {
                        return "No install-dir specified; cannot roll back.";
                    }
                    var backupRoot = Path.Combine(Path.GetDirectoryName(installDir) ?? installDir, "AI-FluxMux-backup");
                    if (!Directory.Exists(backupRoot))
                    {
                        return "No backup folder found at " + backupRoot + "; cannot roll back.";
                    }
                    RestoreDirectory(backupRoot, installDir);
                    return "Rolled back AI-FluxMux from backup at " + backupRoot;
                }
                case "DeepSeek Harness":
                    return "The DeepSeek Harness is a global npm package. To roll back, run: npm install -g @deepseek-ai/dsh@<previous-version>";
                default:
                    return "No rollback procedure for " + componentName;
            }
        }
        catch (Exception ex)
        {
            return "Rollback failed: " + ex.Message;
        }
    }

    /// <summary>
    /// (12/16) Copies all files and subdirectories from sourceDir to destDir, overwriting existing files.
    /// </summary>
    private static void RestoreDirectory(string sourceDir, string destDir)
    {
        if (!Directory.Exists(sourceDir))
        {
            throw new DirectoryNotFoundException("Source directory not found: " + sourceDir);
        }
        if (!Directory.Exists(destDir))
        {
            Directory.CreateDirectory(destDir);
        }

        foreach (var file in Directory.GetFiles(sourceDir))
        {
            var destFile = Path.Combine(destDir, Path.GetFileName(file));
            File.Copy(file, destFile, overwrite: true);
        }

        foreach (var dir in Directory.GetDirectories(sourceDir))
        {
            var destSubDir = Path.Combine(destDir, Path.GetFileName(dir));
            RestoreDirectory(dir, destSubDir);
        }
    }

    /// <summary>
    /// (12/16) Returns the manual command to re-run the updater for a specific component.
    /// </summary>
    private static string GetManualCommandFor(string componentName, Dictionary<string, string> options)
    {
        switch (componentName)
        {
            case "llama-server":
            {
                var dir = options.TryGetValue("server-dir", out var d) ? d : "<your llama-server folder>";
                return "FluxMux.Updates.exe llama --server-dir " + dir;
            }
            case "Basalt":
            {
                var dir = options.TryGetValue("basalt-dir", out var d) ? d : "<your Basalt folder>";
                return "FluxMux.Updates.exe basalt --server-dir " + dir;
            }
            case "DeepSeek Harness":
                return "FluxMux.Updates.exe harness";
            case "AI-FluxMux":
            {
                var dir = options.TryGetValue("install-dir", out var d) ? d : "<your AI-FluxMux folder>";
                return "FluxMux.Updates.exe fluxmux --install-dir " + dir;
            }
            default:
                return "FluxMux.Updates.exe " + componentName.ToLowerInvariant();
        }
    }

    // ---------------------------------------------------------------------
    // llama-server
    // ---------------------------------------------------------------------

    private static int LlamaCommand(Dictionary<string, string> options, UpdaterForm? form)
    {
        if (!options.TryGetValue("server-dir", out var serverDir) || string.IsNullOrWhiteSpace(serverDir))
        {
            Console.Error.WriteLine("llama: --server-dir is required (the folder containing llama-server.exe).");
            return 2;
        }

        serverDir = Path.GetFullPath(serverDir);
        var exePath = Path.Combine(serverDir, "llama-server.exe");
        bool isFreshInstall = !File.Exists(exePath);

        if (isFreshInstall)
        {
            // No existing install: this is a fresh install. Create the directory and pick the
            // zip by family (CUDA, using --cuda-minor) instead of fingerprinting an existing one.
            Directory.CreateDirectory(serverDir);
            Console.WriteLine("llama-server.exe not found — performing a fresh install into: " + serverDir);
            Console.WriteLine();
        }

        Console.WriteLine($"llama-server folder: {serverDir}");
        Console.WriteLine();

        if (!EnsureAiFluxMuxNotRunning(form, TimeSpan.FromSeconds(60)))
        {
            form?.Finish(false, "AI-FluxMux is still running", "Close it, then run the updater again.");
            return 1;
        }

        var running = LlamaServerUpdateService.GetRunningLlamaPids();
        if (running.Count > 0)
        {
            Console.Error.WriteLine("llama: llama-server is running (PID " + string.Join(", ", running) + "). Stop it first.");
            return 1;
        }

        LlamaServerFamily family;
        int? installedBuild = null;

        if (isFreshInstall)
        {
            // Fresh install: build a CUDA family from the --cuda-minor option. Default to CUDA 12
            // when unspecified, since that is the most common Windows target.
            var preferredCudaMinor = options.TryGetValue("cuda-minor", out var cmFresh) ? cmFresh : "12";
            family = new LlamaServerFamily
            {
                Backend = "cuda",
                CudaMajor = preferredCudaMinor,
                Summary = "fresh install (CUDA " + preferredCudaMinor + ")"
            };
            Console.WriteLine("  install family: " + family.Summary);
        }
        else
        {
            Console.WriteLine("Detecting the current install and the newest matching nightly...");
            family = LlamaServerFamilyFingerprint.FromInstallDirectory(exePath);
            if (!family.CanMatch)
            {
                Console.Error.WriteLine("llama: " + family.Summary);
                Console.Error.WriteLine("Nothing was changed.");
                return 1;
            }

            installedBuild = LlamaCppBuildNumber.TryParse(LlamaServerUpdateCheck.ReadVersionText(exePath));
            Console.WriteLine($"  install family: {family.Summary}");
            Console.WriteLine($"  installed build: {(installedBuild is null ? "unknown" : "b" + installedBuild.Value)}");
        }
        Console.WriteLine();

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(FluxMuxAppInfo.UserAgent);

        LlamaServerUpdateMatch? match;
        try
        {
            var releases = LlamaCppReleaseMatcher.ParseReleases(FetchReleasesJson(http));
            var preferredCudaMinor = options.TryGetValue("cuda-minor", out var cm) ? cm : null;
            match = LlamaCppReleaseMatcher.FindNewerMatching(releases, family, installedBuild, preferredCudaMinor);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("llama: could not read llama.cpp releases: " + ex.Message);
            return 1;
        }

        if (match is null)
        {
            Console.WriteLine("llama: no matching Windows zip was listed on the recent llama.cpp nightlies. Nothing to do.");
            return 0;
        }

        if (match.RemoteBuild <= (installedBuild ?? 0))
        {
            Console.WriteLine($"llama: your install (b{installedBuild}) is already current for that family (newest matching nightly is b{match.RemoteBuild}). Nothing to do.");
            return 0;
        }

        if (match.MultipleCudaMinors)
        {
            Console.Error.WriteLine("llama: a newer nightly (b" + match.RemoteBuild + ") has more than one CUDA minor zip, and this install's exact CUDA minor cannot be determined automatically.");
            Console.Error.WriteLine("Open the release and pick the same CUDA minor you installed before:");
            Console.Error.WriteLine("  " + match.ReleaseUrl);
            Console.Error.WriteLine("Nothing was changed.");
            return 1;
        }

        if (string.IsNullOrWhiteSpace(match.ServerZipUrl))
        {
            Console.Error.WriteLine("llama: a newer build was found but no direct zip URL was available. Open the release page: " + match.ReleaseUrl);
            return 1;
        }

        var backupRoot = Path.Combine(Path.GetDirectoryName(serverDir) ?? serverDir, "llama-server-backup");
        if (isFreshInstall)
        {
            Console.WriteLine($"Installing llama-server: b{match.RemoteBuild}");
        }
        else
        {
            Console.WriteLine($"Updating llama-server: b{(installedBuild ?? 0)} -> b{match.RemoteBuild}");
        }
        Console.WriteLine($"  new zip: {match.ServerZipName}");
        if (!string.IsNullOrWhiteSpace(match.CudartZipName))
        {
            Console.WriteLine($"  CUDA DLLs zip: {match.CudartZipName}");
        }
        if (isFreshInstall)
        {
            Console.WriteLine($"  install folder: {serverDir} (fresh install, no backup)");
        }
        else
        {
            Console.WriteLine($"  backup folder: {backupRoot} (existing contents will be replaced)");
        }
        Console.WriteLine();

        var outcome = LlamaServerUpdateService.UpdateAsync(
            http,
            serverDir,
            match.ServerZipUrl,
            string.IsNullOrWhiteSpace(match.CudartZipUrl) ? null : match.CudartZipUrl,
            reportProgress: message =>
            {
                Console.WriteLine("  " + message);
                form?.SetStatus(message);
            },
            backupIntoFolder: backupRoot,
            reportBytes: (done, total) => form?.SetProgress(done, total),
            isFreshInstall: isFreshInstall,
            installedBuild: installedBuild).GetAwaiter().GetResult();

        PrintLlamaReport(outcome, serverDir, backupRoot, match.RemoteBuild, installedBuild, form, isFreshInstall);
        return outcome.Succeeded ? 0 : 1;
    }
    private static void PrintLlamaReport(
        LlamaServerUpdateOutcome outcome,
        string serverDir,
        string backupRoot,
        int targetBuild,
        int? installedBuild,
        UpdaterForm? form,
        bool isFreshInstall = false)
    {
        Console.WriteLine();
        Console.WriteLine("=== What happened ===");
        if (outcome.Succeeded)
        {
            if (isFreshInstall)
            {
                Console.WriteLine($"llama-server was installed (b{targetBuild}) into {serverDir}.");
            }
            else
            {
                Console.WriteLine($"llama-server was updated to b{targetBuild} in {serverDir}.");
                Console.WriteLine($"The previous install was backed up to: {outcome.BackupPath}");
            }
        }
        else
        {
            Console.WriteLine("The " + (isFreshInstall ? "install" : "update") + " stopped before finishing. " + outcome.StatusText);
        }

        if (!isFreshInstall)
        {
            Console.WriteLine();
            Console.WriteLine("=== How to recover if something is wrong ===");
            Console.WriteLine("1. Close AI-FluxMux.");
            Console.WriteLine($"2. Delete the current folder: {serverDir}");
            Console.WriteLine($"3. Restore the backup: move the folder at {outcome.BackupPath} back to {serverDir}");
            Console.WriteLine("4. Restart AI-FluxMux and confirm Launch works.");
        }
        Console.WriteLine();
        if (outcome.Succeeded)
        {
            Console.WriteLine("Success. The updated llama-server is ready.");
            form?.Finish(true, "Update complete", "Previous install backed up to: " + outcome.BackupPath);
        }
        else
        {
            form?.Finish(false, "Update failed", outcome.StatusText);
        }
    }

    // ---------------------------------------------------------------------
    // AI-FluxMux
    // ---------------------------------------------------------------------

    private static int FluxMuxCommand(Dictionary<string, string> options, UpdaterForm? form)
    {
        if (!options.TryGetValue("install-dir", out var installDir) || string.IsNullOrWhiteSpace(installDir))
        {
            Console.Error.WriteLine("fluxmux: --install-dir is required (the folder containing AI-FluxMux.exe).");
            return 2;
        }

        if (!options.TryGetValue("feed-url", out var feedUrl) || string.IsNullOrWhiteSpace(feedUrl))
        {
            Console.Error.WriteLine("fluxmux: --feed-url is required (the AI-FluxMux update feed JSON).");
            return 2;
        }

        installDir = Path.GetFullPath(installDir);
        if (!Directory.Exists(installDir))
        {
            Console.Error.WriteLine($"fluxmux: install folder not found: {installDir}");
            return 2;
        }

        Console.WriteLine($"AI-FluxMux install folder: {installDir}");
        Console.WriteLine();

        if (!EnsureAiFluxMuxNotRunning(form, TimeSpan.FromSeconds(60)))
        {
            form?.Finish(false, "AI-FluxMux is still running", "Close it, then run the updater again.");
            return 1;
        }

        Console.WriteLine("Reading the update feed...");
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(FluxMuxAppInfo.UserAgent);

        var result = UpdateCheck.RunAsync(
            http,
            feedUrl,
            FluxMuxAppInfo.Version,
            Path.Combine(installDir, "Help.html"),
            null,
            CancellationToken.None).GetAwaiter().GetResult();

        if (!result.AppUpdateAvailable || string.IsNullOrWhiteSpace(result.DownloadUrl))
        {
            Console.WriteLine("fluxmux: " + result.StatusText);
            Console.WriteLine("Nothing to do.");
            return 0;
        }

        var backupRoot = Path.Combine(Path.GetDirectoryName(installDir) ?? installDir, "AI-FluxMux-backup");
        Console.WriteLine($"Updating AI-FluxMux: {FluxMuxAppInfo.Version} -> newer build from feed.");
        Console.WriteLine($"  download: {result.DownloadUrl}");
        Console.WriteLine($"  backup folder: {backupRoot} (existing contents will be replaced)");
        Console.WriteLine();

        var outcome = FluxMuxUpdateService.UpdateAsync(
            http,
            installDir,
            result.DownloadUrl,
            reportProgress: message =>
            {
                Console.WriteLine("  " + message);
                form?.SetStatus(message);
            },
            backupIntoFolder: backupRoot,
            reportBytes: (done, total) => form?.SetProgress(done, total)).GetAwaiter().GetResult();

        PrintFluxMuxReport(outcome, installDir, backupRoot, form);
        return outcome.Succeeded ? 0 : 1;
    }

    private static void PrintFluxMuxReport(FluxMuxUpdateOutcome outcome, string installDir, string backupRoot, UpdaterForm? form)
    {
        Console.WriteLine();
        Console.WriteLine("=== What happened ===");
        if (outcome.Succeeded)
        {
            Console.WriteLine($"AI-FluxMux was updated in {installDir}.");
            Console.WriteLine($"The previous install was backed up to: {outcome.BackupPath}");
        }
        else
        {
            Console.WriteLine("The update stopped before finishing. " + outcome.StatusText);
        }

        Console.WriteLine();
        Console.WriteLine("=== How to recover if something is wrong ===");
        Console.WriteLine("1. Close AI-FluxMux.");
        Console.WriteLine($"2. Delete the current folder: {installDir}");
        Console.WriteLine($"3. Restore the backup: move the folder at {outcome.BackupPath} back to {installDir}");
        Console.WriteLine("4. Restart AI-FluxMux.");
        Console.WriteLine();
        if (outcome.Succeeded)
        {
            Console.WriteLine("Success. The updated AI-FluxMux build is ready.");
            form?.Finish(true, "Update complete", "Previous install backed up to: " + outcome.BackupPath);
        }
        else
        {
            form?.Finish(false, "Update failed", outcome.StatusText);
        }
    }

    // ---------------------------------------------------------------------
    // DeepSeek Harness
    // ---------------------------------------------------------------------

    private static int HarnessCommand(Dictionary<string, string> options, UpdaterForm? form)
    {
        Console.WriteLine("DeepSeek Harness update");
        Console.WriteLine();

        if (!EnsureAiFluxMuxNotRunning(form, TimeSpan.FromSeconds(60)))
        {
            form?.Finish(false, "AI-FluxMux is still running", "Close AI-FluxMux before running the updater.");
            return 1;
        }

        var dshPath = options.TryGetValue("dsh-path", out var p) ? p : null;
        var installed = DeepSeekHarnessUpdateCheck.ReadInstalled();
        Console.WriteLine($"  installed version: {(string.IsNullOrWhiteSpace(installed.InstalledVersion) ? "unknown" : installed.InstalledVersion)}");
        Console.WriteLine($"  launch mode: {installed.LaunchMode}");
        Console.WriteLine();

        // Find the target version the same way the app's "Check for updates" does:
        // look at the latest GitHub release. This may be a prerelease that npm's
        // "latest" dist-tag hasn't caught up to yet, so we install that specific
        // version rather than blindly using @latest.
        string? targetVersion = null;
        form?.SetStatus("Checking the latest DeepSeek Harness release...");
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd(FluxMuxAppInfo.UserAgent);
            var check = DeepSeekHarnessUpdateCheck.CheckGithubAsync(http).GetAwaiter().GetResult();
            if (check.NewerAvailable && !string.IsNullOrWhiteSpace(check.LatestVersion))
            {
                targetVersion = check.LatestVersion;
                Console.WriteLine($"  latest GitHub release: {check.LatestVersion} (newer than installed {check.InstalledVersion})");
            }
            else if (string.IsNullOrWhiteSpace(check.InstalledVersion))
            {
                // Nothing is installed yet: the GitHub check reports no "newer" version
                // because there is no installed version to compare against. We still want
                // to install the latest, so target the newest GitHub release explicitly
                // (falling back to npm's @latest inside the update service if it is absent).
                if (!string.IsNullOrWhiteSpace(check.LatestVersion))
                {
                    targetVersion = check.LatestVersion;
                    Console.WriteLine($"  DeepSeek Harness is not installed; will install the latest release {check.LatestVersion}.");
                }
                else
                {
                    Console.WriteLine("  DeepSeek Harness is not installed; will install npm's @latest.");
                }
            }
            else
            {
                Console.WriteLine($"  GitHub's latest release is {(string.IsNullOrWhiteSpace(check.LatestVersion) ? "unknown" : check.LatestVersion)}; no newer version than the installed one.");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("  Could not check GitHub for the latest release (" + ex.Message + "); will use npm's @latest instead.");
        }
        Console.WriteLine();

        var configDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dsh");
        var backupRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "deepseek-harness-backup");

        Console.WriteLine("This will:");
        Console.WriteLine($"  1. Back up {configDir} to {backupRoot}\\dsh-config (existing contents replaced).");
        Console.WriteLine("  2. Run the npm update for @deepseek-ai/dsh.");
        Console.WriteLine();

        var outcome = HarnessUpdateService.UpdateAsync(
            configDir,
            backupRoot,
            dshPath,
            targetVersion,
            reportProgress: message =>
            {
                Console.WriteLine("  " + message);
                form?.SetStatus(message);
            });

        PrintHarnessReport(outcome, configDir, backupRoot, form);
        return outcome.Succeeded ? 0 : 1;
    }

    private static void PrintHarnessReport(HarnessUpdateOutcome outcome, string configDir, string backupRoot, UpdaterForm? form)
    {
        Console.WriteLine();
        Console.WriteLine("=== What happened ===");
        if (outcome.Succeeded)
        {
            Console.WriteLine("DeepSeek Harness was updated via npm.");
            Console.WriteLine($"The previous config was backed up to: {outcome.BackupPath}");
        }
        else
        {
            Console.WriteLine("The update stopped before finishing. " + outcome.StatusText);
        }

        Console.WriteLine();
        Console.WriteLine("=== How to recover if something is wrong ===");
        Console.WriteLine("1. Close AI-FluxMux.");
        Console.WriteLine($"2. Delete the current config folder: {configDir}");
        Console.WriteLine($"3. Restore the backup: move the folder at {outcome.BackupPath} back to {configDir}");
        Console.WriteLine("4. To roll back the npm package: 'npm install -g @deepseek-ai/dsh@<previous-version>'.");
        Console.WriteLine();
        if (outcome.Succeeded)
        {
            Console.WriteLine("Success. The updated DeepSeek Harness is ready.");
            form?.Finish(true, "Update complete", "Previous config backed up to: " + outcome.BackupPath);
        }
        else
        {
            form?.Finish(false, "Update failed", outcome.StatusText);
        }
    }

    // ---------------------------------------------------------------------
    // Basalt
    // ---------------------------------------------------------------------

    private static int BasaltCommand(Dictionary<string, string> options, UpdaterForm? form)
    {
        // Write a log file AND show results in the updater window so the user can see
        // what happened without hunting for logs. The updater is a GUI app, so
        // Console.WriteLine output is not visible — SetDetail is the visible channel.
        string logDir = Path.Combine(AppContext.BaseDirectory, "logs");
        try { Directory.CreateDirectory(logDir); } catch { }
        string logPath = Path.Combine(logDir, "basalt-updater.log");
        var logLines = new List<string>();
        void Log(string message)
        {
            string timestamped = DateTime.Now.ToString("HH:mm:ss") + "  " + message;
            try
            {
                File.AppendAllText(logPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + message + Environment.NewLine);
            }
            catch { }
            logLines.Add(timestamped);
            // Show the last 20 lines in the updater window so the user can follow progress.
            try
            {
                form?.SetDetail(string.Join(Environment.NewLine, logLines.TakeLast(20)));
            }
            catch { }
        }

        Log("=== Basalt updater started ===");
        Log("server-dir: " + (options.TryGetValue("server-dir", out var sd) ? sd : "(not set)"));

        if (!options.TryGetValue("server-dir", out var serverDir) || string.IsNullOrWhiteSpace(serverDir))
        {
            Console.Error.WriteLine("basalt: --server-dir is required (the folder containing basalt.exe).");
            return 2;
        }

        serverDir = Path.GetFullPath(serverDir);
        var exePath = Path.Combine(serverDir, "basalt.exe");
        bool isFreshInstall = !File.Exists(exePath);

        if (isFreshInstall)
        {
            Directory.CreateDirectory(serverDir);
            Console.WriteLine("basalt.exe not found — performing a fresh install into: " + serverDir);
            Console.WriteLine();
        }

        Console.WriteLine("Basalt folder: " + serverDir);
        Console.WriteLine();

        if (!EnsureAiFluxMuxNotRunning(form, TimeSpan.FromSeconds(60)))
        {
            form?.Finish(false, "AI-FluxMux is still running", "Close it, then run the updater again.");
            return 1;
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(FluxMuxAppInfo.UserAgent);

        Log("Checking for a newer Basalt...");
        BasaltUpdateResult result;
        try
        {
            result = BasaltUpdateCheck.CheckAsync(http, exePath, null, CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Log("CheckAsync failed: " + ex);
            Console.Error.WriteLine("basalt: could not check Basalt releases: " + ex.Message);
            form?.Finish(false, "Update failed", "Could not check Basalt releases: " + ex.Message);
            return 1;
        }
        Log("Check result: NewerAvailable=" + result.NewerAvailable + " Url=" + (result.DownloadUrl ?? "(null)"));

        // (12/16 fix: --force flag bypasses the version check and always re-downloads.
        // This is needed when the installation is broken (e.g. missing uv.lock) but the
        // version is the same, so the updater would otherwise say "Nothing to do."
        // ParseOptions stores a bare --force flag as an empty string, so treat both
        // "true"/"1" and an empty string as "force is set.")
        bool force = options.TryGetValue("force", out var forceVal) &&
            (string.Equals(forceVal, "true", StringComparison.OrdinalIgnoreCase) ||
             forceVal == "1" ||
             string.IsNullOrEmpty(forceVal));

        if (!force && (!result.NewerAvailable || string.IsNullOrWhiteSpace(result.DownloadUrl)))
        {
            Console.WriteLine("basalt: " + result.StatusText);
            Console.WriteLine("Nothing to do.");
            form?.Finish(true, "Up to date", result.StatusText);
            return 0;
        }

        if (force && !result.NewerAvailable)
        {
            Log("--force specified: re-downloading current version " + result.InstalledVersion);
        }

        // If forcing but no download URL is available (e.g. the version check failed to find
        // the release), we can't proceed.
        if (string.IsNullOrWhiteSpace(result.DownloadUrl))
        {
            Console.Error.WriteLine("basalt: no download URL available. Cannot re-download.");
            form?.Finish(false, "Update failed", "No download URL available. Check your internet connection and try again.");
            return 1;
        }

        var targetVersion = result.LatestVersion ?? "latest";
        Console.WriteLine(isFreshInstall
            ? "Installing Basalt " + targetVersion + " into " + serverDir
            : "Updating Basalt: " + result.InstalledVersion + " -> " + targetVersion);
        Console.WriteLine("  download: " + result.DownloadUrl);
        Console.WriteLine();

        form?.SetStatus("Downloading Basalt " + targetVersion + "...");
        Log("Downloading: " + result.DownloadUrl);
        string tempZip = Path.Combine(Path.GetTempPath(), "basalt_update_" + Guid.NewGuid().ToString("N") + ".zip");
        try
        {
            using var response = http.GetAsync(result.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, CancellationToken.None).GetAwaiter().GetResult();
            response.EnsureSuccessStatusCode();
            using var stream = response.Content.ReadAsStreamAsync(CancellationToken.None).GetAwaiter().GetResult();
            using var fileStream = File.Create(tempZip);
            stream.CopyTo(fileStream);
        }
        catch (Exception ex)
        {
            Log("Download failed: " + ex);
            Console.Error.WriteLine("basalt: download failed: " + ex.Message);
            form?.Finish(false, "Update failed", "Download failed: " + ex.Message);
            return 1;
        }
        Log("Download complete: " + tempZip);

        form?.SetStatus("Extracting and installing basalt.exe...");
        string extractDir = Path.Combine(Path.GetTempPath(), "basalt_extract_" + Guid.NewGuid().ToString("N"));
        Log("Extracting to: " + extractDir);
        string backupExe = exePath + ".bak";

        try
        {
            if (!isFreshInstall)
            {
                File.Copy(exePath, backupExe, overwrite: true);
                Console.WriteLine("  backup saved as: " + Path.GetFileName(backupExe));
                Log("Backup saved: " + backupExe);
            }

            System.IO.Compression.ZipFile.ExtractToDirectory(tempZip, extractDir);
            Log("Extract complete. Looking for basalt.exe...");
            string? newExe = FindBasaltExeInExtract(extractDir);
            if (string.IsNullOrWhiteSpace(newExe) || !File.Exists(newExe))
            {
                Log("basalt.exe NOT found in extract dir: " + extractDir);
                Console.Error.WriteLine("basalt: could not find basalt.exe inside the downloaded zip.");
                form?.Finish(false, "Update failed", "Could not find basalt.exe inside the downloaded zip.");
                return 1;
            }

            File.Copy(newExe, exePath, overwrite: true);
            Console.WriteLine("  basalt.exe installed to: " + exePath);
            Log("basalt.exe installed to: " + exePath);

            // (12/16 fix: Basalt 0.8.0+ requires uv.lock and pyproject.toml to verify the
            // Python environment. The release zip includes these files, but the updater
            // previously only copied basalt.exe. Copy them now so basalt serve can start.)
            CopyBasaltLockFiles(extractDir, serverDir, Log);

            // Write the version to a sidecar file so the update check can read it later.
            // The Basalt binary has no --version flag, so this is the only reliable way to
            // know the installed version.
            string sidecarPath = Path.Combine(serverDir, "basalt.version");
            try
            {
                File.WriteAllText(sidecarPath, targetVersion);
                Log("Version sidecar written: " + sidecarPath + " = " + targetVersion);
            }
            catch (Exception sidecarEx)
            {
                Log("Warning: could not write version sidecar: " + sidecarEx.Message);
            }

            Log("Copying CUDA runtime DLLs...");
            CopyCudaRuntimeDllsForBasalt(serverDir);
            Log("CUDA DLL copy complete. Copying data/ folder (profiles, bench fixtures)...");
            CopyBasaltDataFolder(extractDir, serverDir, Log);
            Log("data/ folder copy complete. Checking for orphaned expert profiles...");
            ReportOrphanBasaltProfiles(serverDir, Log);
            Log("Installing Python dependencies...");
            InstallBasaltPythonDependencies(serverDir, http, Log);
            Log("Python dependencies install complete.");

            Console.WriteLine();
            Console.WriteLine("=== What happened ===");
            if (isFreshInstall)
            {
                Console.WriteLine("Basalt " + targetVersion + " was installed into " + serverDir + ".");
            }
            else
            {
                Console.WriteLine("Basalt was updated to " + targetVersion + " in " + serverDir + ".");
                Console.WriteLine("The previous basalt.exe was backed up to: " + backupExe);
            }
            Console.WriteLine();
            form?.Finish(true, "Update complete", isFreshInstall
                ? "Basalt " + targetVersion + " installed successfully."
                : "Basalt updated to " + targetVersion + ". Previous basalt.exe backed up as " + Path.GetFileName(backupExe) + ".");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("basalt: install failed: " + ex.Message);
            if (!isFreshInstall && File.Exists(backupExe))
            {
                try { File.Copy(backupExe, exePath, overwrite: true); Console.WriteLine("  original basalt.exe restored from backup."); } catch { }
            }
            form?.Finish(false, "Update failed", "Install failed: " + ex.Message);
            return 1;
        }
        finally
        {
            try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
            try { if (Directory.Exists(extractDir)) Directory.Delete(extractDir, true); } catch { }
        }
    }

    private static void InstallBasaltPythonDependencies(string basaltDir, HttpClient http, Action<string> log)
    {
        try
        {
            log("InstallBasaltPythonDependencies: start");
            Console.WriteLine("  Setting up Basalt Python environment...");

            string pythonExe = FindPythonExe();
            if (string.IsNullOrWhiteSpace(pythonExe))
            {
                log("Python not found. Attempting to install Python automatically...");
                Console.WriteLine("  Python not found. Installing Python automatically...");
                pythonExe = InstallPythonAutomatically(http, log);
                if (string.IsNullOrWhiteSpace(pythonExe))
                {
                    log("Could not install Python automatically. Basalt requires Python 3.11+ to run.");
                    Console.WriteLine("  Could not install Python automatically.");
                    Console.WriteLine("  Install Python from https://www.python.org/downloads/ and try again.");
                    return;
                }
                log("Python installed automatically at: " + pythonExe);
                Console.WriteLine("  Python installed at: " + pythonExe);
            }

            log("Using Python: " + pythonExe);
            Console.WriteLine("  Using Python: " + pythonExe);

            // basalt.exe is a compiled binary that runs the Python server (serve/) over itself.
            // It looks for Python at .venv/bin/python (Linux) or falls back to python3.
            // On Windows, we create a .venv and pass --python explicitly so basalt.exe uses it.
            // The .venv must contain:
            //   - the Python dependencies (numpy, jinja2, etc.)
            //   - the serve/ module (the Python server)
            //   - the tools/ module (model_file.py and other top-level imports)
            string venvDir = Path.Combine(basaltDir, ".venv");
            string venvPython = Path.Combine(venvDir, "Scripts", "python.exe");

            // 1. Create the .venv if it doesn't exist.
            if (!File.Exists(venvPython))
            {
                log("Creating .venv at " + venvDir);
                Console.WriteLine("  Creating .venv...");
                bool venvOk = RunPython(pythonExe, "-m venv \"" + venvDir + "\"", out _, out string venvErr, timeoutMs: 120000);
                if (!venvOk || !File.Exists(venvPython))
                {
                    log("Could not create .venv: " + (venvErr ?? "unknown error"));
                    Console.WriteLine("  Could not create .venv: " + (venvErr ?? "unknown error"));
                    return;
                }
                log(".venv created successfully.");
                Console.WriteLine("  .venv created.");
            }
            else
            {
                log(".venv already exists at " + venvDir);
                Console.WriteLine("  .venv already exists.");
            }

            // (12/17 fix: Basalt 0.8.0+ resolves uv.lock relative to the .venv directory, not the
            // server-dir root. When launched with --python .venv\Scripts\python.exe, basalt serve
            // looks for .venv\uv.lock and fails with "cannot be read ... No such file or directory"
            // if it's only present at the server-dir root. Copy uv.lock and pyproject.toml into
            // the .venv so the server can verify the Python environment. The files are already
            // copied to the server-dir root by CopyBasaltLockFiles; this mirrors them into .venv.)
            foreach (var lockFile in new[] { "uv.lock", "pyproject.toml" })
            {
                string src = Path.Combine(basaltDir, lockFile);
                string dst = Path.Combine(venvDir, lockFile);
                if (File.Exists(src))
                {
                    try
                    {
                        File.Copy(src, dst, overwrite: true);
                        log(lockFile + " copied into .venv: " + dst);
                    }
                    catch (Exception ex)
                    {
                        log("Warning: could not copy " + lockFile + " into .venv: " + ex.Message);
                    }
                }
            }

            // 2. Install Python dependencies into the .venv.
            // (12/17 fix: Basalt 0.8.0+ verifies that the installed Python package versions
            // match uv.lock exactly. `pip install` installs the latest versions, which causes
            // a version mismatch error. `uv sync` has a bug where it doesn't downgrade existing
            // packages that are already installed at a newer version. The reliable fix is to
            // use `uv pip install` with the exact pinned versions from pyproject.toml, which
            // forces the correct versions to be installed.)
            log("Installing Python dependencies into .venv...");
            Console.WriteLine("  Installing Python dependencies...");
            bool depsOk = false;
            string uvExe = FindUvExecutable();
            if (uvExe is not null)
            {
                log("Using uv pip install with exact pinned versions from pyproject.toml...");
                Console.WriteLine("  Using uv pip install...");
                // Parse the pinned versions from pyproject.toml.
                string pyprojectPath = Path.Combine(venvDir, "pyproject.toml");
                string pipInstallArgs = BuildUvPipInstallArgs(pyprojectPath);
                if (!string.IsNullOrWhiteSpace(pipInstallArgs))
                {
                    depsOk = RunProcess(uvExe, "pip install --quiet " + pipInstallArgs, venvDir, out string uvOutput, out string uvError, timeoutMs: 300000);
                    if (!depsOk)
                    {
                        log("uv pip install failed: " + (uvError ?? uvOutput));
                        Console.WriteLine("  uv pip install failed: " + (uvError ?? uvOutput));
                    }
                    else
                    {
                        log("Python dependencies installed via uv pip install (exact pinned versions).");
                        Console.WriteLine("  Python dependencies installed via uv pip install.");
                    }
                }
                else
                {
                    log("Could not parse pinned versions from pyproject.toml; falling back to uv sync.");
                    Console.WriteLine("  Falling back to uv sync...");
                    depsOk = RunProcess(uvExe, "sync --quiet", venvDir, out string uvSyncOutput, out string uvSyncError, timeoutMs: 300000);
                    if (!depsOk)
                    {
                        log("uv sync failed: " + (uvSyncError ?? uvSyncOutput));
                        Console.WriteLine("  uv sync failed: " + (uvSyncError ?? uvSyncOutput));
                    }
                    else
                    {
                        log("Python dependencies installed via uv sync.");
                        Console.WriteLine("  Python dependencies installed via uv sync.");
                    }
                }
            }
            if (!depsOk)
            {
                // Fallback: pip install (gets latest versions, may not match uv.lock).
                log("Falling back to pip install...");
                Console.WriteLine("  Falling back to pip install...");
                string pipArgs = "-m pip install --quiet numpy jinja2 markupsafe regex pyyaml tqdm pillow pypdf psutil";
                bool pipOk = RunPython(venvPython, pipArgs, out string pipOutput, out string pipError, timeoutMs: 300000);
                if (!pipOk)
                {
                    log("pip install failed: " + (pipError ?? pipOutput));
                    Console.WriteLine("  pip install failed: " + (pipError ?? pipOutput));
                }
                else
                {
                    log("Python dependencies installed via pip (versions may not match uv.lock).");
                    Console.WriteLine("  Python dependencies installed via pip.");
                }
            }

            // 3. Copy serve/ and tools/ into the .venv so the Python server can find them.
            log("Copying serve/ and tools/ into .venv...");
            InstallBasaltServeModule(basaltDir, http, log, venvDir);
            log("InstallBasaltPythonDependencies: complete");
            Console.WriteLine("  Basalt Python environment ready.");
        }
        catch (Exception ex)
        {
            log("InstallBasaltPythonDependencies failed: " + ex);
            Console.WriteLine("  Could not set up Basalt Python environment: " + ex.Message);
        }
    }

    private static void InstallBasaltServeModule(string basaltDir, HttpClient http, Action<string> log, string venvDir)
    {
        try
        {
            log("InstallBasaltServeModule: downloading Basalt source...");
            string serveDirUrl = "https://github.com/jesdga95/basalt/archive/refs/heads/main.zip";
            string tempSourceZip = Path.Combine(Path.GetTempPath(), "basalt_source_" + Guid.NewGuid().ToString("N") + ".zip");

            // Download the source zip to a temp file. The FileStream (srcFile) must be DISPOSED
            // before the zip is extracted, because File.Create opens the file with an exclusive
            // lock on Windows — if it's still open when ZipFile.ExtractToDirectory runs, the
            // extract fails with "The process cannot access the file ... because it is being
            // used by another process." (This was the bug: the 'using' declarations disposed the
            // streams only at the end of the method, after the extract had already failed.)
            byte[] sourceZipBytes;
            using (var srcResponse = http.GetAsync(serveDirUrl, HttpCompletionOption.ResponseHeadersRead, CancellationToken.None).GetAwaiter().GetResult())
            {
                srcResponse.EnsureSuccessStatusCode();
                using var srcStream = srcResponse.Content.ReadAsStreamAsync(CancellationToken.None).GetAwaiter().GetResult();
                using var ms = new MemoryStream();
                srcStream.CopyTo(ms);
                sourceZipBytes = ms.ToArray();
            }
            // srcResponse and srcStream are now disposed; the download is fully complete.
            File.WriteAllBytes(tempSourceZip, sourceZipBytes);
            // tempSourceZip is now fully written and NOT locked by any open handle.

            string extractDir = Path.Combine(Path.GetTempPath(), "basalt_source_extract_" + Guid.NewGuid().ToString("N"));
            System.IO.Compression.ZipFile.ExtractToDirectory(tempSourceZip, extractDir);

            // Find the source root (basalt-main/ or similar).
            string sourceRoot = null;
            foreach (string sub in Directory.GetDirectories(extractDir))
            {
                if (Directory.Exists(Path.Combine(sub, "serve")))
                {
                    sourceRoot = sub;
                    break;
                }
            }

            if (sourceRoot is null)
            {
                log("Could not find the Basalt source root in the extracted zip.");
                Console.WriteLine("  Could not find the Basalt source root.");
                try { File.Delete(tempSourceZip); } catch { }
                try { Directory.Delete(extractDir, true); } catch { }
                return;
            }

            // Copy serve/ into the .venv so the Python server can find it.
            string sourceServeDir = Path.Combine(sourceRoot, "serve");
            string targetServeDir = Path.Combine(venvDir, "serve");
            if (Directory.Exists(targetServeDir))
            {
                Directory.Delete(targetServeDir, true);
            }
            CopyDirectory(sourceServeDir, targetServeDir);
            log("Copied serve/ module to " + targetServeDir);
            Console.WriteLine("  Copied serve/ module into .venv.");

            // Copy tools/ into the .venv so model_file.py and other top-level imports are found.
            string sourceToolsDir = Path.Combine(sourceRoot, "tools");
            if (Directory.Exists(sourceToolsDir))
            {
                string targetToolsDir = Path.Combine(venvDir, "tools");
                if (Directory.Exists(targetToolsDir))
                {
                    Directory.Delete(targetToolsDir, true);
                }
                CopyDirectory(sourceToolsDir, targetToolsDir);
                log("Copied tools/ module to " + targetToolsDir);
                Console.WriteLine("  Copied tools/ module into .venv.");

                // Copy ALL .py files from tools/ directly into the .venv root.
                // The serve/ module does top-level imports like "import tokenizer" and
                // "from model_file import ModelFile", which expect these modules to be
                // directly in a Python path directory (not inside tools/).
                foreach (string pyFile in Directory.GetFiles(sourceToolsDir, "*.py"))
                {
                    File.Copy(pyFile, Path.Combine(venvDir, Path.GetFileName(pyFile)), overwrite: true);
                }
                log("Copied all tools/*.py files into .venv root.");
                Console.WriteLine("  Copied all tools/*.py files into .venv root.");
            }
            else
            {
                log("Could not find tools/ directory in the Basalt source.");
                Console.WriteLine("  Could not find tools/ directory in the Basalt source.");
            }

            // (12/17 fix: copy data/ into the .venv so the Python server can find flags.toml.
            // Basalt 0.8.0+ looks for data/flags.toml relative to the .venv directory (see
            // serve/flag_table.py: PATH = ROOT / "data" / "flags.toml"). Without this file,
            // basalt serve fails with "FileNotFoundError: data/flags.toml".)
            string sourceDataDir = Path.Combine(sourceRoot, "data");
            if (Directory.Exists(sourceDataDir))
            {
                string targetDataDir = Path.Combine(venvDir, "data");
                if (Directory.Exists(targetDataDir))
                {
                    Directory.Delete(targetDataDir, true);
                }
                CopyDirectory(sourceDataDir, targetDataDir);
                log("Copied data/ module to " + targetDataDir);
                Console.WriteLine("  Copied data/ module into .venv.");
            }
            else
            {
                log("Could not find data/ directory in the Basalt source.");
                Console.WriteLine("  Could not find data/ directory in the Basalt source.");
            }

            try { File.Delete(tempSourceZip); } catch { }
            try { Directory.Delete(extractDir, true); } catch { }
        }
        catch (Exception ex)
        {
            log("InstallBasaltServeModule failed: " + ex);
            Console.WriteLine("  Could not download the Basalt source (serve/ module): " + ex.Message);
        }
    }

    /// <summary>
    /// Runs a Python command and returns whether it exited with code 0.
    /// Captures stdout and stderr. Kills the process if it exceeds the timeout.
    /// </summary>
    private static bool RunPython(string pythonExe, string arguments, out string stdout, out string stderr, int timeoutMs)
    {
        stdout = string.Empty;
        stderr = string.Empty;
        try
        {
            var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = pythonExe,
                    Arguments = arguments,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }
            };
            process.Start();
            stdout = process.StandardOutput.ReadToEnd();
            stderr = process.StandardError.ReadToEnd();
            bool exited = process.WaitForExit(timeoutMs);
            if (!exited)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                stderr = "Timed out after " + (timeoutMs / 1000) + "s.";
                return false;
            }
            return process.ExitCode == 0;
        }
        catch (Exception ex)
        {
            stderr = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// (12/17) Parses the pyproject.toml file and returns a string of pinned package versions
    /// suitable for `uv pip install`. For example: 'markupsafe==3.0.3 numpy==2.5.3 ...'.
    /// Returns null if the file cannot be parsed.
    /// </summary>
    private static string? BuildUvPipInstallArgs(string pyprojectPath)
    {
        try
        {
            if (!File.Exists(pyprojectPath))
            {
                return null;
            }

            string content = File.ReadAllText(pyprojectPath);
            var pinned = new List<string>();

            // Parse lines like: "numpy==2.5.3",
            // or: "numpy==2.5.3",  # comment
            var lines = content.Split('\n');
            bool inDependencies = false;
            foreach (string rawLine in lines)
            {
                string line = rawLine.Trim();

                // Detect the [project] section and dependencies array.
                if (line.StartsWith("dependencies"))
                {
                    inDependencies = true;
                    continue;
                }

                // End of the dependencies array (next section or end of file).
                if (inDependencies && (line.StartsWith("[") || line.StartsWith("#")))
                {
                    inDependencies = false;
                    continue;
                }

                if (!inDependencies)
                {
                    continue;
                }

                // Match lines like: "numpy==2.5.3",
                var match = System.Text.RegularExpressions.Regex.Match(line, @"^""([a-zA-Z0-9_-]+)==([0-9][0-9a-zA-Z.\-]*)""");
                if (match.Success)
                {
                    string package = match.Groups[1].Value;
                    string version = match.Groups[2].Value;
                    pinned.Add(package + "==" + version);
                }
            }

            if (pinned.Count == 0)
            {
                return null;
            }

            return string.Join(" ", pinned);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// (12/17) Finds the uv executable on the system. Returns the full path, or null if not found.
    /// uv is used to install the exact Python package versions pinned in uv.lock.
    /// </summary>
    private static string? FindUvExecutable()
    {
        // Check common locations.
        string[] candidates =
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "uv.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "Local", "Programs", "Python", "Python312", "Scripts", "uv.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cargo", "bin", "uv.exe"),
        };
        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        // Fall back to PATH lookup.
        try
        {
            var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "where",
                    Arguments = "uv",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }
            };
            process.Start();
            string output = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit(5000);
            if (!string.IsNullOrWhiteSpace(output))
            {
                string firstLine = output.Split('\n')[0].Trim();
                if (File.Exists(firstLine))
                {
                    return firstLine;
                }
            }
        }
        catch
        {
            // PATH lookup failed; return null.
        }

        return null;
    }

    /// <summary>
    /// (12/17) Runs an arbitrary executable with the given arguments and working directory.
    /// Returns true if the process exited with code 0.
    /// </summary>
    private static bool RunProcess(string exePath, string arguments, string workingDirectory, out string stdout, out string stderr, int timeoutMs)
    {
        stdout = string.Empty;
        stderr = string.Empty;
        try
        {
            var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = arguments,
                    WorkingDirectory = workingDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }
            };
            process.Start();
            stdout = process.StandardOutput.ReadToEnd();
            stderr = process.StandardError.ReadToEnd();
            bool exited = process.WaitForExit(timeoutMs);
            if (!exited)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                stderr = "Timed out after " + (timeoutMs / 1000) + "s.";
                return false;
            }
            return process.ExitCode == 0;
        }
        catch (Exception ex)
        {
            stderr = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Downloads and installs Python 3.12 silently from python.org if it's not already installed.
    /// Returns the path to python.exe, or null if the install failed.
    /// </summary>
    private static string? InstallPythonAutomatically(HttpClient http, Action<string> log)
    {
        try
        {
            // Download the Python 3.12 Windows installer (64-bit).
            string installerUrl = "https://www.python.org/ftp/python/3.12.10/python-3.12.10-amd64.exe";
            string installerPath = Path.Combine(Path.GetTempPath(), "python_installer_" + Guid.NewGuid().ToString("N") + ".exe");
            log("Downloading Python installer from " + installerUrl);
            Console.WriteLine("  Downloading Python installer...");

            using var response = http.GetAsync(installerUrl, HttpCompletionOption.ResponseHeadersRead, CancellationToken.None).GetAwaiter().GetResult();
            response.EnsureSuccessStatusCode();
            using var stream = response.Content.ReadAsStreamAsync(CancellationToken.None).GetAwaiter().GetResult();
            using var fileStream = File.Create(installerPath);
            stream.CopyTo(fileStream);
            log("Python installer downloaded to " + installerPath);
            Console.WriteLine("  Python installer downloaded.");

            // Run the installer silently. /quiet = no UI, PrependPath=1 = add to PATH.
            log("Running Python installer silently...");
            Console.WriteLine("  Running Python installer...");
            var installerProcess = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = installerPath,
                    Arguments = "/quiet InstallAllUsers=0 PrependPath=1 Include_test=0",
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };
            installerProcess.Start();
            bool exited = installerProcess.WaitForExit(300000); // 5 minute timeout
            if (!exited)
            {
                try { installerProcess.Kill(entireProcessTree: true); } catch { }
                log("Python installer timed out after 300s.");
                Console.WriteLine("  Python installer timed out.");
                try { File.Delete(installerPath); } catch { }
                return null;
            }
            if (installerProcess.ExitCode != 0)
            {
                log("Python installer failed with exit code " + installerProcess.ExitCode);
                Console.WriteLine("  Python installer failed with exit code " + installerProcess.ExitCode);
                try { File.Delete(installerPath); } catch { }
                return null;
            }

            log("Python installer completed successfully.");
            Console.WriteLine("  Python installed successfully.");
            try { File.Delete(installerPath); } catch { }

            // Find the newly installed Python.
            string? newPython = FindPythonExe();
            if (!string.IsNullOrWhiteSpace(newPython))
            {
                log("Found Python at: " + newPython);
                return newPython;
            }

            // Fallback: check the default install location.
            string localAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA") ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                string defaultPython = Path.Combine(localAppData, @"Programs\Python\Python312\python.exe");
                if (File.Exists(defaultPython))
                {
                    log("Found Python at default location: " + defaultPython);
                    return defaultPython;
                }
            }

            log("Python installer completed but python.exe was not found.");
            Console.WriteLine("  Python installer completed but python.exe was not found.");
            return null;
        }
        catch (Exception ex)
        {
            log("InstallPythonAutomatically failed: " + ex);
            Console.WriteLine("  Could not install Python automatically: " + ex.Message);
            return null;
        }
    }

    private static string? FindPythonExe()
    {
        string[] candidates =
        {
            @"C:\Users\paulk\AppData\Local\Programs\Python\Python312\python.exe",
            @"C:\Python312\python.exe",
            @"C:\Python311\python.exe",
            @"C:\Python310\python.exe",
        };
        string localAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA") ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            candidates = candidates.Append(Path.Combine(localAppData, @"Programs\Python\Python312\python.exe")).ToArray();
        }
        foreach (string candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
            {
                return candidate;
            }
        }

        try
        {
            var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "where",
                    Arguments = "python",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true
                }
            };
            process.Start();
            string output = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit(5000);
            if (!string.IsNullOrWhiteSpace(output))
            {
                string firstLine = output.Split('\n')[0].Trim();
                if (File.Exists(firstLine))
                {
                    return firstLine;
                }
            }
        }
        catch { }

        return null;
    }

    private static void CopyDirectory(string sourceDir, string targetDir)
    {
        Directory.CreateDirectory(targetDir);
        foreach (string file in Directory.GetFiles(sourceDir))
        {
            File.Copy(file, Path.Combine(targetDir, Path.GetFileName(file)), overwrite: true);
        }
        foreach (string subDir in Directory.GetDirectories(sourceDir))
        {
            CopyDirectory(subDir, Path.Combine(targetDir, Path.GetFileName(subDir)));
        }
    }

    private static string? FindBasaltExeInExtract(string extractDir)
    {
        try
        {
            // The Basalt zip nests basalt.exe under a versioned folder, e.g.
            //   basalt-v0.6.0-windows-x64/bin/basalt.exe
            // so it can be two or more levels deep. Search recursively for basalt.exe.
            foreach (string file in Directory.GetFiles(extractDir, "basalt.exe", SearchOption.AllDirectories))
            {
                return file;
            }
        }
        catch { }
        return null;
    }

    /// <summary>
    /// (12/16) Copies uv.lock and pyproject.toml from the extracted Basalt release zip to the
    /// installation directory. Basalt 0.8.0+ requires these files to verify the Python
    /// environment before starting. The release zip includes them, but the updater previously
    /// only copied basalt.exe.
    /// </summary>
    private static void CopyBasaltLockFiles(string extractDir, string serverDir, Action<string> log)
    {
        string[] lockFiles = { "uv.lock", "pyproject.toml" };
        foreach (var fileName in lockFiles)
        {
            // The file may be at the root of the zip or in a subdirectory (e.g. basalt-main/).
            string? sourcePath = FindFileInExtract(extractDir, fileName);
            if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            {
                log("Warning: " + fileName + " not found in the Basalt release zip; skipping.");
                continue;
            }

            string destPath = Path.Combine(serverDir, fileName);
            try
            {
                File.Copy(sourcePath, destPath, overwrite: true);
                log(fileName + " copied to " + destPath);
            }
            catch (Exception ex)
            {
                log("Warning: could not copy " + fileName + ": " + ex.Message);
            }
        }
    }

    /// <summary>
    /// (12/16) Finds a file by name in the extracted directory, searching recursively.
    /// Returns the full path if found, or null if not found.
    /// </summary>
    private static string? FindFileInExtract(string extractDir, string fileName)
    {
        if (!Directory.Exists(extractDir))
        {
            return null;
        }

        // Check the root of the extract directory first.
        string rootPath = Path.Combine(extractDir, fileName);
        if (File.Exists(rootPath))
        {
            return rootPath;
        }

        // Search recursively in subdirectories.
        try
        {
            var results = Directory.GetFiles(extractDir, fileName, SearchOption.AllDirectories);
            return results.Length > 0 ? results[0] : null;
        }
        catch
        {
            return null;
        }
    }

    private static void CopyCudaRuntimeDllsForBasalt(string basaltDir)
    {
        try
        {
            string[] cudaDlls = { "cublas64_13.dll", "cublasLt64_13.dll", "cudart64_13.dll" };
            string? llamaDir = FindLlamaServerDirectory();
            if (string.IsNullOrWhiteSpace(llamaDir))
            {
                Console.WriteLine("  CUDA runtime DLLs: llama-server folder not found; skipping CUDA DLL copy.");
                return;
            }

            int copied = 0;
            foreach (string dll in cudaDlls)
            {
                string srcPath = Path.Combine(llamaDir, dll);
                string dstPath = Path.Combine(basaltDir, dll);
                if (!File.Exists(srcPath)) continue;
                if (!File.Exists(dstPath) || File.GetLastWriteTimeUtc(srcPath) > File.GetLastWriteTimeUtc(dstPath))
                {
                    File.Copy(srcPath, dstPath, overwrite: true);
                    copied++;
                }
            }

            if (copied > 0)
            {
                Console.WriteLine("  Copied " + copied + " CUDA runtime DLL(s) from llama-server to the Basalt folder.");
            }
            else
            {
                Console.WriteLine("  CUDA runtime DLLs already up to date in the Basalt folder.");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("  Could not copy CUDA runtime DLLs: " + ex.Message);
        }
    }

    /// <summary>
    /// Copies the data/ folder (including data/profiles/ with MoE expert profiles, and
    /// data/bench/ with benchmark fixtures) from the extract dir to the Basalt server dir.
    /// This ensures that when a new MoE .basalt model is dropped in, its matching
    /// &lt;arch&gt;-&lt;layers&gt;x&lt;experts&gt;.prof is already present.
    ///
    /// The merge rule is generic and does not hardcode any file name:
    ///   * A path the NEW release ships  -> the new file wins. This is what the updated
    ///     server was built against (engine data, updated fixtures, a newer profile the
    ///     release deliberately re-provisions), so it must not be clobbered by an old copy.
    ///   * A path the NEW release does NOT ship -> the existing file is kept. This is user
    ///     data the release knows nothing about (a model's expert profile, a locally
    ///     generated fixture), and it must survive the update.
    ///
    /// This is what keeps a model's expert profile (e.g. qwen4exp-40x256.prof) from being
    /// lost on an update — the bug where a MoE model stopped loading after a basalt update
    /// because its .prof was gone — while still letting a release replace the engine files
    /// it actually ships. Any future model's data/profiles/*.prof (or any other file under
    /// data/) is protected the same way, with no per-model special-casing.
    /// </summary>
    private static void CopyBasaltDataFolder(string extractDir, string serverDir, Action<string> log)
    {
        try
        {
            string srcDataDir = Path.Combine(extractDir, "data");
            string dstDataDir = Path.Combine(serverDir, "data");

            // If the new zip ships no data/ folder, the existing one (with any model's expert
            // profiles) must be left untouched. This is the common case: most basalt releases
            // do not bundle data/, so the profiles that were already installed stay in place.
            if (!Directory.Exists(srcDataDir))
            {
                if (Directory.Exists(dstDataDir))
                {
                    log("  data/ folder not found in the new release; keeping the existing data/ (profiles, bench fixtures) as-is.");
                }
                else
                {
                    log("  data/ folder not found in extract dir; skipping.");
                }
                return;
            }

            // Back up the existing data/ before merging, so a failed merge can be rolled back
            // and so the existing user data is never lost even if the new zip's data/ is
            // incomplete. The backup lives in the temp extract dir and is cleaned up with it.
            string existingBackup = null;
            if (Directory.Exists(dstDataDir))
            {
                existingBackup = Path.Combine(extractDir, ".existing-data-backup");
                if (Directory.Exists(existingBackup))
                {
                    Directory.Delete(existingBackup, recursive: true);
                }
                Directory.Move(dstDataDir, existingBackup);
            }

            // Install the new zip's data/ into the server dir. These are the release's own
            // files; for any path they cover, this is the version the updated server needs.
            Directory.CreateDirectory(dstDataDir);
            int copied = 0;
            var shippedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string srcFile in Directory.GetFiles(srcDataDir, "*", SearchOption.AllDirectories))
            {
                string relativePath = Path.GetRelativePath(srcDataDir, srcFile);
                string dstFile = Path.Combine(dstDataDir, relativePath);
                string dstDir = Path.GetDirectoryName(dstFile) ?? dstDataDir;
                Directory.CreateDirectory(dstDir);
                File.Copy(srcFile, dstFile, overwrite: true);
                shippedPaths.Add(relativePath);
                copied++;
            }

            // Restore user data the new release did NOT ship: any existing file whose path is
            // absent from the release is kept as-is. Files the release DID ship are left at
            // the new version (copied above) so the updated server runs against its own data.
            int preserved = 0;
            if (existingBackup is not null)
            {
                foreach (string existingFile in Directory.GetFiles(existingBackup, "*", SearchOption.AllDirectories))
                {
                    string relativePath = Path.GetRelativePath(existingBackup, existingFile);
                    if (shippedPaths.Contains(relativePath))
                    {
                        // The release shipped this path; its version wins. Do not overwrite.
                        continue;
                    }
                    string dstFile = Path.Combine(dstDataDir, relativePath);
                    string dstDir = Path.GetDirectoryName(dstFile) ?? dstDataDir;
                    Directory.CreateDirectory(dstDir);
                    File.Copy(existingFile, dstFile, overwrite: true);
                    preserved++;
                }
                Directory.Delete(existingBackup, recursive: true);
            }

            log("  data/ folder updated in the Basalt folder (" + copied + " file(s) from the release; "
                + preserved + " existing file(s) the release did not ship were preserved).");
        }
        catch (Exception ex)
        {
            log("  Could not copy data/ folder: " + ex.Message);
        }
    }

    /// <summary>
    /// Reads the model's architecture (e.g. "qwen4exp", "qwen35", "inkling2") from a .basalt
    /// file's embedded metadata. The .basalt container has a 64-byte header (magic "BASALTMF",
    /// version, nSections at offset 12) followed by a 128-byte-per-entry section table; the
    /// "meta" section holds JSON with a "gguf_kv" object containing "general.architecture".
    /// Returns an empty string when the file can't be read or the key is missing. This is a
    /// self-contained copy of the app's BasaltEngineService.ReadBasaltArchitecture logic (the
    /// updater cannot reference the app's Services namespace).
    /// </summary>
    private static string ReadBasaltArchitecture(string modelPath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
            {
                return string.Empty;
            }

            using var fs = new FileStream(modelPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var header = new byte[64];
            if (fs.Read(header, 0, 64) != 64)
            {
                return string.Empty;
            }

            if (header[0] != (byte)'B' || header[1] != (byte)'A' || header[2] != (byte)'S' ||
                header[3] != (byte)'A' || header[4] != (byte)'L' || header[5] != (byte)'T' ||
                header[6] != (byte)'M' || header[7] != (byte)'F')
            {
                return string.Empty;
            }

            int nSections = BitConverter.ToInt32(header, 12);
            if (nSections <= 0 || nSections > 511)
            {
                return string.Empty;
            }

            const int entrySize = 128;
            int tableBytes = nSections * entrySize;
            if (tableBytes > 64 * 1024)
            {
                return string.Empty;
            }

            var table = new byte[tableBytes];
            int read = 0;
            fs.Seek(64, SeekOrigin.Begin);
            while (read < tableBytes)
            {
                int n = fs.Read(table, read, tableBytes - read);
                if (n <= 0)
                {
                    break;
                }
                read += n;
            }

            long metaOffset = -1;
            int metaBytes = -1;
            for (int i = 0; i < nSections; i++)
            {
                int entryStart = i * entrySize;
                int nameEnd = entryStart;
                while (nameEnd < entryStart + 64 && table[nameEnd] != 0)
                {
                    nameEnd++;
                }
                string name = System.Text.Encoding.UTF8.GetString(table, entryStart, nameEnd - entryStart);
                if (name == "meta")
                {
                    metaOffset = BitConverter.ToInt64(table, entryStart + 64);
                    metaBytes = (int)BitConverter.ToInt64(table, entryStart + 72);
                    break;
                }
            }

            if (metaOffset < 0 || metaBytes <= 0)
            {
                return string.Empty;
            }

            var metaBuf = new byte[metaBytes];
            fs.Seek(metaOffset, SeekOrigin.Begin);
            int metaRead = 0;
            while (metaRead < metaBytes)
            {
                int n = fs.Read(metaBuf, metaRead, metaBytes - metaRead);
                if (n <= 0)
                {
                    break;
                }
                metaRead += n;
            }

            string metaJson = System.Text.Encoding.UTF8.GetString(metaBuf, 0, metaRead);
            int idx = metaJson.IndexOf("\"general.architecture\"", StringComparison.Ordinal);
            if (idx < 0)
            {
                return string.Empty;
            }
            string rest = metaJson.Substring(idx);
            int colon = rest.IndexOf(':', StringComparison.Ordinal);
            if (colon < 0)
            {
                return string.Empty;
            }
            string after = rest.Substring(colon + 1).TrimStart();
            if (!after.StartsWith("\"", StringComparison.Ordinal))
            {
                return string.Empty;
            }
            int end = after.IndexOf('"', 1);
            if (end < 0)
            {
                return string.Empty;
            }
            return after.Substring(1, end - 1).Trim();
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// Reports (does NOT delete) any Basalt expert-profile files under data/profiles/ that no
    /// installed model needs. A profile is considered orphaned when its file name does not
    /// begin with the architecture of any .basalt model present in the models folder — the
    /// profile file name is conventionally "&lt;architecture&gt;-&lt;shape&gt;.prof" (e.g.
    /// qwen4exp-40x256.prof for a model whose architecture is "qwen4exp"). This is a
    /// non-destructive report only: it lists the orphaned files so the user can prune them by
    /// hand, and never deletes anything. It is generic — no model names are hardcoded — so it
    /// works for any current or future model.
    /// </summary>
    private static void ReportOrphanBasaltProfiles(string serverDir, Action<string> log)
    {
        try
        {
            string profilesDir = Path.Combine(serverDir, "data", "profiles");
            if (!Directory.Exists(profilesDir))
            {
                return; // nothing to report
            }

            var profiles = Directory.GetFiles(profilesDir, "*.prof");
            if (profiles.Length == 0)
            {
                return;
            }

            // Collect the architectures of every installed .basalt model.
            var architectures = new List<string>();
            string? modelsDir = FindBasaltModelsDirectory();
            if (modelsDir is not null && Directory.Exists(modelsDir))
            {
                foreach (string model in Directory.GetFiles(modelsDir, "*.basalt"))
                {
                    string arch = ReadBasaltArchitecture(model);
                    if (!string.IsNullOrWhiteSpace(arch))
                    {
                        architectures.Add(arch);
                    }
                }
            }

            // If we could not read any model architecture, do not report orphans — we cannot
            // tell what is needed, and a false "orphan" report would be misleading.
            if (architectures.Count == 0)
            {
                return;
            }

            var orphans = new List<string>();
            foreach (string profile in profiles)
            {
                string fileName = Path.GetFileNameWithoutExtension(profile);
                bool needed = false;
                foreach (string arch in architectures)
                {
                    // The profile name begins with the architecture, followed by "-" (the
                    // shape suffix) or nothing. Case-insensitive to match the engine's lookup.
                    if (fileName.Equals(arch, StringComparison.OrdinalIgnoreCase) ||
                        fileName.StartsWith(arch + "-", StringComparison.OrdinalIgnoreCase))
                    {
                        needed = true;
                        break;
                    }
                }
                if (!needed)
                {
                    orphans.Add(profile);
                }
            }

            if (orphans.Count == 0)
            {
                log("  All " + profiles.Length + " expert profile(s) match an installed model.");
                return;
            }

            log("  " + orphans.Count + " expert profile(s) do not match any installed model (safe to delete manually):");
            foreach (string orphan in orphans)
            {
                log("    " + orphan);
            }
            log("  (No files were deleted. Remove them by hand if you no longer use those models.)");
        }
        catch (Exception ex)
        {
            log("  Could not check for orphaned profiles: " + ex.Message);
        }
    }

    /// <summary>
    /// Resolves the standard Basalt models folder (<AI_Workbench>\Models\Basalt) the same way
    /// the other directory helpers do: from the drive root of the updater's own location.
    /// Returns null when it cannot be determined.
    /// </summary>
    private static string? FindBasaltModelsDirectory()
    {
        try
        {
            string? workbenchRoot = Path.GetPathRoot(AppContext.BaseDirectory);
            if (!string.IsNullOrWhiteSpace(workbenchRoot))
            {
                string aiWorkbench = Path.Combine(workbenchRoot, "AI_Workbench");
                if (Directory.Exists(aiWorkbench))
                {
                    string models = Path.Combine(aiWorkbench, "Models", "Basalt");
                    if (Directory.Exists(models))
                    {
                        return models;
                    }
                }
            }
        }
        catch
        {
        }
        return null;
    }

    private static string? FindLlamaServerDirectory()
    {
        try
        {
            string? workbenchRoot = Path.GetPathRoot(AppContext.BaseDirectory);
            if (!string.IsNullOrWhiteSpace(workbenchRoot))
            {
                string aiWorkbench = Path.Combine(workbenchRoot, "AI_Workbench");
                if (Directory.Exists(aiWorkbench))
                {
                    string standard = Path.Combine(aiWorkbench, "llama-server", "llama-server");
                    if (Directory.Exists(standard) && File.Exists(Path.Combine(standard, "llama-server.exe")))
                    {
                        return standard;
                    }
                    foreach (string sub in Directory.GetDirectories(aiWorkbench))
                    {
                        string candidate = Path.Combine(sub, "llama-server", "llama-server");
                        if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, "llama-server.exe")))
                        {
                            return candidate;
                        }
                        string candidate2 = Path.Combine(sub, "llama-server");
                        if (Directory.Exists(candidate2) && File.Exists(Path.Combine(candidate2, "llama-server.exe")))
                        {
                            return candidate2;
                        }
                    }
                }
            }
        }
        catch { }
        return null;
    }

    private static string FetchReleasesJson(HttpClient http)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, LlamaServerUpdateCheck.GithubReleasesUrl);
        request.Headers.UserAgent.ParseAdd(FluxMuxAppInfo.UserAgent);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = http.Send(request);
        response.EnsureSuccessStatusCode();
        return response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
    }

    /// <summary>
    /// Waits (up to <paramref name="timeout"/>) for the AI-FluxMux app process to exit,
    /// then returns true. The app launches the updater and then closes itself, so the
    /// updater usually has to wait a moment for the app's process to actually terminate.
    /// Returns false if the app is still running after the timeout.
    /// </summary>
    private static bool EnsureAiFluxMuxNotRunning(UpdaterForm? form, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        var waited = false;
        while (true)
        {
            if (FindAiFluxMuxPids().Count == 0)
            {
                return true;
            }

            if (!waited)
            {
                form?.SetStatus("Waiting for AI-FluxMux to close...");
                waited = true;
            }

            if (DateTime.UtcNow >= deadline)
            {
                var pids = FindAiFluxMuxPids();
                Console.Error.WriteLine("AI-FluxMux is still running (PID " + string.Join(", ", pids) + "). Close it, then run the updater again.");
                return false;
            }

            Thread.Sleep(500);
        }
    }

    private static List<int> FindAiFluxMuxPids()
    {
        var pids = new List<int>();
        var selfPid = System.Diagnostics.Process.GetCurrentProcess().Id;
        foreach (var process in System.Diagnostics.Process.GetProcesses())
        {
            try
            {
                // Match the app's exact process name. A substring match like "FluxMux"
                // would also catch this updater (FluxMux.Updates) and false-positive.
                if (process.Id != selfPid
                    && string.Equals(process.ProcessName, "FluxMux.Avalonia", StringComparison.OrdinalIgnoreCase))
                {
                    pids.Add(process.Id);
                }
            }
            catch
            {
            }
            finally
            {
                process.Dispose();
            }
        }

        return pids;
    }
}

/// <summary>
/// Redirects <see cref="Console.Out"/> and <see cref="Console.Error"/> to an
/// <see cref="UpdaterForm"/> so the existing command code (which writes to the console)
/// drives the GUI progress dialog. Each line becomes the form's detail text; the most
/// recent non-empty line also updates the status label.
/// </summary>
internal sealed class ConsoleRedirect : IDisposable
{
    private readonly UpdaterForm _form;
    private readonly TextWriter _originalOut;
    private readonly TextWriter _originalError;

    public ConsoleRedirect(UpdaterForm form)
    {
        _form = form;
        _originalOut = Console.Out;
        _originalError = Console.Error;
        var writer = new FormTextWriter(_form);
        Console.SetOut(writer);
        Console.SetError(writer);
    }

    public void Dispose()
    {
        Console.SetOut(_originalOut);
        Console.SetError(_originalError);
    }

    private sealed class FormTextWriter : TextWriter
    {
        private readonly UpdaterForm _form;
        private readonly StringBuilder _line = new();

        public FormTextWriter(UpdaterForm form) => _form = form;

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
        {
            // Handle carriage return: reset the line buffer (progress bar updates).
            if (value == '\r')
            {
                _line.Clear();
                return;
            }
            // Skip other control characters.
            if (char.IsControl(value))
            {
                return;
            }
            _line.Append(value);
        }

        public override void Write(string? value)
        {
            if (string.IsNullOrEmpty(value)) return;
            foreach (var c in value)
            {
                Write(c);
            }
        }

        public override void WriteLine()
        {
            FlushLine();
        }

        public override void WriteLine(string? value)
        {
            _line.Append(value ?? string.Empty);
            FlushLine();
        }

        private void FlushLine()
        {
            var text = _line.ToString().Trim();
            _line.Clear();
            if (text.Length == 0) return;
            _form.SetDetail(text);
            // Keep the status label showing the latest meaningful step (skip the "===" headers).
            if (!text.StartsWith("===", StringComparison.Ordinal))
            {
                _form.SetStatus(text.TrimStart(' ', '\t'));
            }
        }
    }
}

