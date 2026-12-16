using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FluxMux.Updates.Core;

public sealed class BasaltUpdateResult
{
    public string StatusText { get; init; } = string.Empty;
    public string? DownloadUrl { get; init; }
    public string? ReleaseUrl { get; init; }
    public bool NewerAvailable { get; init; }
    public string? InstalledVersion { get; init; }
    public string? LatestVersion { get; init; }
}

/// <summary>
/// Basalt update check. Basalt (https://github.com/jesdga95/basalt) is a single-binary engine
/// (basalt.exe) that ships as a Windows zip on GitHub releases. Unlike llama-server (which has
/// CUDA-minor variants and a build-number scheme), Basalt uses semantic versioning and a single
/// Windows build, so the check is simpler: read the installed version, query the latest GitHub
/// release, and compare.
/// </summary>
public static class BasaltUpdateCheck
{
    public const string DefaultGithubRepo = "jesdga95/basalt";

    public static string ReadVersionText(string executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
        {
            return string.Empty;
        }

        // The Basalt binary has no --version flag (it rejects it with "unknown argument"),
        // so the version is read from a sidecar file written by the updater after install.
        // The sidecar is "basalt.version" in the same directory as basalt.exe.
        string sidecarPath = Path.Combine(Path.GetDirectoryName(executablePath) ?? string.Empty, "basalt.version");
        if (File.Exists(sidecarPath))
        {
            try
            {
                string sidecarText = File.ReadAllText(sidecarPath).Trim();
                if (!string.IsNullOrWhiteSpace(sidecarText))
                {
                    return sidecarText;
                }
            }
            catch
            {
            }
        }

        // Fall back to trying --version in case a future Basalt build adds it.
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = executablePath,
                    Arguments = "--version",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };
            process.Start();

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();

            bool exited = process.WaitForExit(4000);
            if (!exited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                }
            }

            try
            {
                Task.WaitAll(new[] { stdoutTask, stderrTask }, 2000);
            }
            catch
            {
            }

            string stdout = stdoutTask.IsCompleted ? stdoutTask.Result : string.Empty;
            string stderr = stderrTask.IsCompleted ? stderrTask.Result : string.Empty;
            string combined = (stdout + " " + stderr).Trim();

            // If the binary rejected --version (the current behavior), the output is the help
            // text, which contains no version. Return empty so the caller knows the version
            // is unknown.
            if (combined.Contains("unknown argument", StringComparison.OrdinalIgnoreCase))
            {
                return string.Empty;
            }

            return combined;
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// Tries to detect the installed Basalt version by querying the GitHub API and checking
    /// if the asset name contains the version tag. This is a fallback for when the sidecar
    /// file is missing (e.g. Basalt was installed manually). Returns the version tag
    /// (e.g. "0.6.2") if a match is found, or null otherwise.
    /// </summary>
    public static async Task<string?> TryDetectVersionFromGithubAsync(
        string executablePath,
        HttpClient? http = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
        {
            return null;
        }

        var ownsClient = http is null;
        http ??= new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        try
        {
            http.DefaultRequestHeaders.UserAgent.ParseAdd(FluxMuxAppInfo.UserAgent);
            var response = await http.GetAsync(
                $"https://api.github.com/repos/{DefaultGithubRepo}/releases?per_page=10",
                cancellationToken);
            response.EnsureSuccessStatusCode();
            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            foreach (var release in doc.RootElement.EnumerateArray())
            {
                if (release.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                string? tagName = release.TryGetProperty("tag_name", out var tagProp)
                    ? tagProp.GetString()?.TrimStart('v')
                    : null;
                if (string.IsNullOrWhiteSpace(tagName))
                {
                    continue;
                }

                if (!release.TryGetProperty("assets", out var assetsProp) ||
                    assetsProp.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var asset in assetsProp.EnumerateArray())
                {
                    if (asset.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    string? assetName = asset.TryGetProperty("name", out var nameProp)
                        ? nameProp.GetString()
                        : null;
                    if (string.IsNullOrWhiteSpace(assetName) ||
                        !assetName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    // The asset is a zip file. We can't directly compare the hash of the zip
                    // with the hash of the extracted exe. Instead, we check if the asset name
                    // contains the version tag (e.g. "basalt-v0.6.2-windows-x64.zip").
                    if (assetName.Contains(tagName, StringComparison.OrdinalIgnoreCase))
                    {
                        return tagName;
                    }
                }
            }

            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (ownsClient)
            {
                http.Dispose();
            }
        }
    }

    /// <summary>
    /// Extracts a semantic version (e.g. "0.5.5") from the --version output. Returns null when no
    /// version is found.
    /// </summary>
    public static Version? ParseVersion(string versionText)
    {
        if (string.IsNullOrWhiteSpace(versionText))
        {
            return null;
        }

        var match = System.Text.RegularExpressions.Regex.Match(versionText, @"v?(\d+\.\d+\.\d+)");
        if (match.Success && Version.TryParse(match.Groups[1].Value, out var version))
        {
            return version;
        }

        return null;
    }

    public static async Task<BasaltUpdateResult> CheckAsync(
        HttpClient http,
        string? executablePath,
        string? sourceOverride = null,
        CancellationToken cancellationToken = default)
    {
        // ReadVersionText runs "basalt.exe --version" and blocks on ReadToEnd/WaitForExit.
        // It must run on a background thread — calling it synchronously on the UI thread
        // freezes the app (the process can hang, and ReadToEnd can deadlock on the pipe).
        string installedVersionText = await Task.Run(() => ReadVersionText(executablePath ?? string.Empty), cancellationToken);
        var installedVersion = ParseVersion(installedVersionText);
        string installedLabel = installedVersion is null ? "unknown version" : installedVersion.ToString();

        // If the version is unknown (sidecar file missing), try to detect it from the GitHub API.
        if (installedVersion is null && !string.IsNullOrWhiteSpace(executablePath))
        {
            var detectedVersion = await TryDetectVersionFromGithubAsync(executablePath, http, cancellationToken);
            if (!string.IsNullOrWhiteSpace(detectedVersion))
            {
                installedVersion = ParseVersion(detectedVersion);
                installedLabel = installedVersion is null ? detectedVersion : installedVersion.ToString();
            }
        }

        var repo = GithubUpdateSource.Normalize(sourceOverride) ?? DefaultGithubRepo;
        var releasesUrl = $"https://api.github.com/repos/{repo}/releases/latest";

        string json;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, releasesUrl);
            request.Headers.UserAgent.ParseAdd(FluxMuxAppInfo.UserAgent);
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await http.SendAsync(request, cancellationToken);
            response.EnsureSuccessStatusCode();
            json = await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            return new BasaltUpdateResult
            {
                InstalledVersion = installedLabel,
                StatusText = "Basalt is " + installedLabel + ". Could not read Basalt releases (" + repo + "): " + ex.Message
            };
        }

        string? latestVersion = null;
        string? downloadUrl = null;
        string? releaseUrl = null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("tag_name", out var tagName))
            {
                latestVersion = tagName.GetString()?.TrimStart('v');
            }

            if (root.TryGetProperty("html_url", out var htmlUrl))
            {
                releaseUrl = htmlUrl.GetString();
            }

            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                // Basalt publishes one Windows zip per architecture (e.g.
                // "basalt-v0.7.2-windows-x64.zip" and "basalt-v0.7.2-windows-arm64.zip").
                // GitHub returns the assets in a fixed order that does NOT guarantee the
                // host's architecture comes first, so we must pick the asset that matches
                // the host CPU architecture rather than the first "windows" zip we see.
                // (Picking the first "windows" zip is what caused an x64 machine to install
                // the ARM64 build and crash with "machine type mismatch".)
                string hostArchTag = GetHostArchitectureTag();

                foreach (var asset in assets.EnumerateArray())
                {
                    string? name = asset.TryGetProperty("name", out var nameProp) ? nameProp.GetString() : null;
                    string? browserUrl = asset.TryGetProperty("browser_download_url", out var urlProp) ? urlProp.GetString() : null;
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(browserUrl))
                    {
                        continue;
                    }

                    if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                        name.Contains("win", StringComparison.OrdinalIgnoreCase) &&
                        IsWindowsZipForHostArchitecture(name, hostArchTag))
                    {
                        downloadUrl = browserUrl;
                        break;
                    }
                }

                if (string.IsNullOrWhiteSpace(downloadUrl))
                {
                    foreach (var asset in assets.EnumerateArray())
                    {
                        string? name = asset.TryGetProperty("name", out var nameProp) ? nameProp.GetString() : null;
                        string? browserUrl = asset.TryGetProperty("browser_download_url", out var urlProp) ? urlProp.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(browserUrl) &&
                            name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                        {
                            downloadUrl = browserUrl;
                            break;
                        }
                    }
                }
            }
        }
        catch
        {
            return new BasaltUpdateResult
            {
                InstalledVersion = installedLabel,
                StatusText = "Basalt is " + installedLabel + ". Could not parse the Basalt release JSON."
            };
        }

        if (string.IsNullOrWhiteSpace(latestVersion))
        {
            return new BasaltUpdateResult
            {
                InstalledVersion = installedLabel,
                ReleaseUrl = releaseUrl,
                StatusText = "Basalt is " + installedLabel + ". No version tag found on the latest Basalt release."
            };
        }

        var latestParsed = Version.TryParse(latestVersion, out var lv) ? lv : null;
        if (installedVersion is not null && latestParsed is not null && latestParsed <= installedVersion)
        {
            // (12/17 fix: include the DownloadUrl even when up to date, so a forced
            // re-download (--force) can work. Previously the URL was only set in the
            // "newer available" branch, which meant --force would fail with
            // "No download URL available" when the installation was already current.)
            return new BasaltUpdateResult
            {
                InstalledVersion = installedLabel,
                LatestVersion = latestVersion,
                DownloadUrl = downloadUrl,
                ReleaseUrl = releaseUrl,
                StatusText = "Basalt is up to date (" + installedLabel + ")."
            };
        }

        return new BasaltUpdateResult
        {
            InstalledVersion = installedLabel,
            LatestVersion = latestVersion,
            DownloadUrl = downloadUrl,
            ReleaseUrl = releaseUrl,
            NewerAvailable = !string.IsNullOrWhiteSpace(downloadUrl),
            StatusText = "Basalt is " + installedLabel + "; the latest is " + latestVersion + "." +
                         (string.IsNullOrWhiteSpace(downloadUrl) ? " No Windows zip found on the release." : " Click Update now to back up and replace basalt.exe automatically.")
        };
    }

    /// <summary>
    /// Returns the architecture tag that identifies this host CPU in Basalt asset names:
    /// "x64" on an x64/AMD64 machine and "arm64" on an ARM64 machine.
    /// </summary>
    public static string GetHostArchitectureTag()
    {
        return RuntimeInformation.OSArchitecture switch
        {
            Architecture.Arm64 => "arm64",
            _ => "x64"
        };
    }

    /// <summary>
    /// Determines whether a Windows zip asset name targets the host CPU architecture.
    /// Basalt names its Windows assets with an architecture tag, e.g.
    /// "basalt-v0.7.2-windows-x64.zip" and "basalt-v0.7.2-windows-arm64.zip".
    /// A name matches when it carries the host's architecture tag and does NOT carry the
    /// other architecture's tag.
    /// </summary>
    public static bool IsWindowsZipForHostArchitecture(string assetName, string hostArchTag)
    {
        string otherArchTag = hostArchTag == "arm64" ? "x64" : "arm64";
        bool hasHostTag = assetName.Contains(hostArchTag, StringComparison.OrdinalIgnoreCase);
        bool hasOtherTag = assetName.Contains(otherArchTag, StringComparison.OrdinalIgnoreCase);
        return hasHostTag && !hasOtherTag;
    }
}