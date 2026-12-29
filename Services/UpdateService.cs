using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace WallArt.Services;

/// <summary>A newer GitHub release that has a downloadable Windows installer.</summary>
public sealed record AvailableUpdate(Version Version, string TagName, string AssetName, string DownloadUrl, string? Sha256);

/// <summary>
/// Checks the GitHub Releases API for a newer version, downloads the installer to a
/// local updates folder and launches it silently. A small marker file prevents the
/// same failed update from being retried in a loop.
/// </summary>
public class UpdateService
{
    private const string LatestReleaseUrl = "https://api.github.com/repos/shenfurkan/Wallart/releases/latest";
    private const long MaxUpdateBytes = 200L * 1024 * 1024;
    private static readonly TimeSpan AttemptCooldown = TimeSpan.FromHours(6);

    private readonly HttpClient _httpClient;
    private readonly ILogService _logService;
    private readonly string _updatesDirectory;
    private readonly string _attemptMarkerPath;

    public UpdateService(HttpClient httpClient, ILogService logService)
        : this(httpClient, logService, null)
    {
    }

    internal UpdateService(HttpClient httpClient, ILogService logService, string? updatesDirectory)
    {
        _httpClient = httpClient;
        _logService = logService;

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        _updatesDirectory = updatesDirectory ?? Path.Combine(appData, "WallArt", "updates");
        _attemptMarkerPath = Path.Combine(_updatesDirectory, "last_attempt.txt");
    }

    /// <summary>
    /// Returns the latest release if it is newer than <paramref name="currentVersion"/> and
    /// contains a setup executable; otherwise returns null.
    /// </summary>
    public async Task<AvailableUpdate?> CheckForUpdateAsync(Version currentVersion, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseUrl);
        request.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (root.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True) return null;
        if (root.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True) return null;

        var tag = root.TryGetProperty("tag_name", out var tagProp) ? tagProp.GetString() : null;
        if (string.IsNullOrWhiteSpace(tag)) return null;

        if (!TryParseVersion(tag!, out var latestVersion))
        {
            _logService.LogWarning($"Could not parse release version '{tag}'.");
            return null;
        }

        var normalizedCurrent = NormalizeVersion(currentVersion);
        if (latestVersion <= normalizedCurrent) return null;

        string? assetName = null;
        string? downloadUrl = null;
        string? sha256 = null;

        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out var nameProp) ? nameProp.GetString() : null;
                var url = asset.TryGetProperty("browser_download_url", out var urlProp) ? urlProp.GetString() : null;
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url)) continue;
                if (!name!.EndsWith("_Setup.exe", StringComparison.OrdinalIgnoreCase)) continue;

                SecurityHelper.RequireHttps(url);
                assetName = name;
                downloadUrl = url;

                // GitHub provides a sha256 digest for uploaded assets; verify it when available.
                if (asset.TryGetProperty("digest", out var digestProp) &&
                    digestProp.ValueKind == JsonValueKind.String &&
                    digestProp.GetString() is { } digest &&
                    digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                {
                    sha256 = digest["sha256:".Length..];
                }

                break;
            }
        }

        if (assetName == null || downloadUrl == null)
        {
            _logService.LogWarning($"Release {tag} has no installer asset (*_Setup.exe); skipping update.");
            return null;
        }

        return new AvailableUpdate(latestVersion, tag!, assetName, downloadUrl, sha256);
    }

    /// <summary>Streams the installer to the updates folder and optionally checks its SHA-256.</summary>
    public async Task<string> DownloadUpdateAsync(AvailableUpdate update, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(_updatesDirectory);

        // Build our own filename from the numeric version instead of trusting the asset name.
        var versionLabel = update.Version.Revision > 0 ? update.Version.ToString(4) : update.Version.ToString(3);
        var installerPath = Path.Combine(_updatesDirectory, $"WallArt_v{versionLabel}_Setup.exe");
        var tempPath = installerPath + ".part";

        try
        {
            using var response = await _httpClient.GetAsync(update.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();

            if (response.Content.Headers.ContentLength is long contentLength && contentLength > MaxUpdateBytes)
                throw new InvalidOperationException("Update installer exceeds the size limit.");

            await using (var stream = await response.Content.ReadAsStreamAsync(cancellationToken))
            await using (var file = File.Create(tempPath))
            using (var sha = SHA256.Create())
            {
                var buffer = new byte[81920];
                long totalRead = 0;
                int read;

                while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    totalRead += read;
                    if (totalRead > MaxUpdateBytes)
                        throw new InvalidOperationException("Update installer exceeds the size limit.");

                    sha.TransformBlock(buffer, 0, read, null, 0);
                    await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }

                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                var actualHash = Convert.ToHexString(sha.Hash!).ToLowerInvariant();

                if (!string.IsNullOrWhiteSpace(update.Sha256) &&
                    !string.Equals(actualHash, update.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("Update installer checksum verification failed.");
                }
            }

            File.Move(tempPath, installerPath, overwrite: true);
            _logService.LogInfo($"Update installer downloaded: {installerPath}");
            return installerPath;
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
            catch
            {
                // Best-effort cleanup of the partial download.
            }
            throw;
        }
    }

    /// <summary>True if this version was already attempted recently (prevents update loops).</summary>
    public bool WasRecentlyAttempted(Version version)
    {
        try
        {
            if (!File.Exists(_attemptMarkerPath)) return false;
            var lines = File.ReadAllLines(_attemptMarkerPath);
            if (lines.Length < 2) return false;

            return string.Equals(lines[0].Trim(), NormalizeVersion(version).ToString(), StringComparison.Ordinal)
                   && DateTime.TryParse(lines[1].Trim(), null, System.Globalization.DateTimeStyles.RoundtripKind, out var timestamp)
                   && DateTime.UtcNow - timestamp.ToUniversalTime() < AttemptCooldown;
        }
        catch
        {
            return false;
        }
    }

    public void MarkAttempt(Version version)
    {
        try
        {
            Directory.CreateDirectory(_updatesDirectory);
            File.WriteAllText(_attemptMarkerPath, $"{NormalizeVersion(version)}\n{DateTime.UtcNow:O}");
        }
        catch (Exception ex)
        {
            _logService.LogWarning("Could not write the update attempt marker.", ex);
        }
    }

    /// <summary>Spawns a hidden shell command that waits briefly for this process to exit, then runs the installer silently.</summary>
    public void LaunchInstaller(string installerPath)
    {
        SecurityHelper.EnsurePathIsWithin(installerPath, _updatesDirectory);
        if (!File.Exists(installerPath))
            throw new FileNotFoundException("Downloaded update installer was not found.", installerPath);

        // ping gives a reliable ~1 second delay without depending on console input handling.
        var arguments = $"/c ping -n 2 127.0.0.1 >nul & \"{installerPath}\" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS";
        Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = arguments,
            CreateNoWindow = true,
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Hidden
        });

        _logService.LogInfo("Update installer launched; WallArt will restart after installation.");
    }

    internal static bool TryParseVersion(string tag, out Version version)
    {
        var cleaned = tag.Trim().TrimStart('v', 'V');
        var core = cleaned.Split('-', '+')[0];
        if (Version.TryParse(core, out var parsed))
        {
            version = NormalizeVersion(parsed);
            return true;
        }

        version = new Version(0, 0, 0, 0);
        return false;
    }

    private static Version NormalizeVersion(Version version) =>
        new(version.Major, version.Minor, Math.Max(version.Build, 0), Math.Max(version.Revision, 0));
}
