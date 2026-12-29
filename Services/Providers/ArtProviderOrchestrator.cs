using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using WallArt.Models;

namespace WallArt.Services.Providers;

/// <summary>
/// Coordinates the museum providers and image download. The UI only asks for
/// "the next artwork"; this class shuffles providers, filters candidates and
/// returns the first usable painting that is not in recent history.
/// </summary>
public class ArtProviderOrchestrator
{
    // Titles/mediums containing these words are decorative objects rather than paintings.
    private static readonly string[] _excludeWords =
        { "vase", "pottery", "ceramic", "vessel", "bowl", "plate", "cup", "dish", "urn", "jar", "pitcher" };

    // These are only checked against the medium/type field, because words like "print"
    // or "drawing" can legitimately appear in a painting's title.
    private static readonly string[] _nonPaintingMediums =
    {
        "drawing", "sketch", "print", "engraving", "etching", "lithograph", "poster",
        "photograph", "sculpture", "statue", "textile", "tapestry", "furniture",
        "jewel", "manuscript", "map", "ceramic", "pottery"
    };

    // Download guard: refuse images larger than 50 MB while streaming.
    private const long MaxImageBytes = 50L * 1024 * 1024;

    // Small images look blurry when fitted to a desktop, so skip them and retry.
    private const int MinImageLongEdge = 1000;
    private const long MinImagePixels = 600_000;

    // Cheap non-AI visual heuristics on a tiny downscan. Prints, drawings and
    // photographs are mostly colourless; object/document scans are mostly white paper.
    private const int AnalysisSize = 64;
    private const int ColorChromaThreshold = 20;
    private const int LightNeutralLuminance = 215;
    private const double MinColorfulRatio = 0.03;
    private const double MaxLightNeutralRatio = 0.55;

    // A 64-bit dHash of the same image survives resizing/cropping with only a few bits changed.
    private const int MaxDuplicateHashDistance = 4;

    // Only used when the user opts into "Prefer vivid, brighter artwork".
    private const double MinVividQualityScore = 45;

    // Failed providers are skipped briefly instead of stalling every update.
    private const int ProviderCooldownMinutes = 10;

    private readonly IEnumerable<IArtProvider> _providers;
    private readonly IConfigurationService _configService;
    private readonly ILogService _logService;
    private readonly HttpClient _httpClient;
    private readonly ConcurrentDictionary<string, DateTime> _providerCooldownUntil = new(StringComparer.OrdinalIgnoreCase);

    public ArtProviderOrchestrator(IEnumerable<IArtProvider> providers, IConfigurationService configService, ILogService logService, HttpClient httpClient)
    {
        _providers = providers;
        _configService = configService;
        _logService = logService;
        _httpClient = httpClient;
    }

    /// <summary>
    /// Picks a provider at random, fetches a candidate artwork and downloads its image.
    /// Recent history is skipped to avoid showing the same piece over and over.
    /// </summary>
    public async Task<(ArtworkResult? Metadata, byte[]? ImageBytes)> GetNextArtworkAsync(CancellationToken cancellationToken = default)
    {
        // Only use providers the user left enabled in settings.
        var activeToggles = _configService.Current.ProviderToggles;
        var activeProviders = _providers.Where(p =>
            !activeToggles.TryGetValue(p.ProviderName, out var isEnabled) || isEnabled).ToList();

        if (!activeProviders.Any())
        {
            _logService.LogWarning("All providers are disabled in settings.");
            return (null, null);
        }

        var now = DateTime.UtcNow;
        var readyProviders = activeProviders
            .Where(p => !_providerCooldownUntil.TryGetValue(p.ProviderName, out var until) || until <= now)
            .ToList();
        if (readyProviders.Count == 0)
        {
            _logService.LogWarning("All enabled providers are cooling down after recent failures.");
            return (null, null);
        }

        // Avoid repeating recent artworks; also prevents duplicates within this fetch run.
        // Provider name is part of the key because IDs can overlap between museums.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var recentHashes = new List<string>();
        foreach (var item in _configService.Current.History.Take(WallArtConfig.MaxHistoryEntries))
        {
            seen.Add($"{item.ProviderName}|{item.Id}");
            if (!string.IsNullOrWhiteSpace(item.ImageHash))
                recentHashes.Add(item.ImageHash);
        }

        var shuffledProviders = OrderProvidersForSelection(readyProviders);

        // Keep the retry budget in one place. Two attempts per provider is enough to
        // survive a bad random page while keeping a failing network from stalling for minutes.
        const int MaxAttemptsPerProvider = 2;

        foreach (var provider in shuffledProviders)
        {
            int attempts = 0;
            while (attempts < MaxAttemptsPerProvider)
            {
                cancellationToken.ThrowIfCancellationRequested();
                attempts++;
                try
                {
                    var artwork = await provider.FetchHorizontalArtworkAsync(cancellationToken);

                    if (!seen.Add($"{artwork.ProviderName}|{artwork.Id}"))
                        throw new Exception($"Skipping recent/duplicate artwork: {artwork.Title}");

                    var titleLower = (artwork.Title ?? "").ToLowerInvariant();
                    var mediumLower = (artwork.Medium ?? "").ToLowerInvariant();
                    if (_excludeWords.Any(w => titleLower.Contains(w) || mediumLower.Contains(w)) ||
                        _nonPaintingMediums.Any(w => mediumLower.Contains(w)))
                    {
                        throw new Exception($"Skipping non-painting object '{artwork.Title}' ({artwork.Medium}).");
                    }

                    // New blacklist entries use "ProviderName|Id" to avoid IDs colliding
                    // between museums; plain legacy IDs still match as before.
                    var blacklist = _configService.Current.BlacklistedArtworkIds;
                    var compositeId = $"{artwork.ProviderName}|{artwork.Id}";
                    if (blacklist.Contains(artwork.Id) || blacklist.Contains(compositeId))
                        throw new Exception($"Skipping blacklisted artwork: {compositeId}");

                    _logService.LogInfo($"[{provider.ProviderName}] Selected: {artwork.Title} by {artwork.Artist}");
                    HttpResponseMessage response;
                    if (artwork.ImageUrl.Contains("artic.edu", StringComparison.OrdinalIgnoreCase))
                    {
                        // AIC's image CDN is picky about client headers, so send a full browser-like set.
                        using var request = new HttpRequestMessage(HttpMethod.Get, artwork.ImageUrl);
                        request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/110.0.0.0 Safari/537.36");
                        request.Headers.TryAddWithoutValidation("AIC-User-Agent", "WallArtClient/1.1 (contact: je.s.se.ldial.4@gmail.com)");
                        request.Headers.TryAddWithoutValidation("Accept", "image/webp,image/apng,image/*,*/*;q=0.8");
                        request.Headers.TryAddWithoutValidation("Referer", "https://www.artic.edu/");
                        response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                    }
                    else
                    {
                        response = await _httpClient.GetAsync(artwork.ImageUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                    }

                    byte[] bytes;
                    using (response)
                    {
                        response.EnsureSuccessStatusCode();
                        var ct = response.Content.Headers.ContentType?.MediaType ?? "";
                        if (!ct.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                            throw new Exception($"Unexpected Content-Type '{ct}' — expected an image.");

                        // Stream into memory with a hard size cap, then check orientation once we have
                        // enough bytes for GDI+ to read the image header.
                        using var contentStream = await response.Content.ReadAsStreamAsync(cancellationToken);
                        using var ms = new MemoryStream();
                        byte[] buffer = new byte[8192];
                        int bytesRead;
                        bool identified = false;

                        while ((bytesRead = await contentStream.ReadAsync(buffer, 0, buffer.Length, cancellationToken)) > 0)
                        {
                            ms.Write(buffer, 0, bytesRead);
                            if (ms.Length > MaxImageBytes)
                                throw new Exception("Image exceeds 50 MB limit.");

                            if (!identified && ms.Length >= 8192)
                            {
                                var size = TryReadImageSize(ms);
                                if (size is { } imageSize)
                                {
                                    identified = true;
                                    var reason = GetImageRejectionReason(imageSize, _configService.Current.PreferHorizontalImages);
                                    if (reason != null)
                                        throw new Exception(reason);
                                }
                            }
                        }

                        // One last check in case the image was very small or identify failed earlier.
                        if (!identified)
                        {
                            var size = TryReadImageSize(ms);
                            if (size is { } imageSize)
                            {
                                var reason = GetImageRejectionReason(imageSize, _configService.Current.PreferHorizontalImages);
                                if (reason != null)
                                    throw new Exception(reason);
                            }
                        }

                        bytes = ms.ToArray();
                    }

                    var analysis = AnalyzeImage(bytes);
                    if (analysis.RejectionReason != null)
                        throw new Exception(analysis.RejectionReason);

                    if (IsNearDuplicate(analysis.Hash, recentHashes))
                        throw new Exception("Skipping visually similar artwork already shown recently — retrying.");

                    if (!string.IsNullOrEmpty(analysis.Hash))
                        artwork.ImageHash = analysis.Hash;

                    if (_configService.Current.PreferVividColors &&
                        analysis.QualityScore is { } quality && quality < MinVividQualityScore)
                    {
                        throw new Exception($"Skipping low-vividness image (visual quality {quality:F0}/100) — retrying.");
                    }

                    _logService.LogInfo($"[{provider.ProviderName}] Downloaded {bytes.Length / 1024} KB" +
                        (analysis.QualityScore is { } score ? $" (visual quality {score:F0}/100)" : ""));

                    _providerCooldownUntil.TryRemove(provider.ProviderName, out _);
                    return (artwork, bytes);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // Keep every retry visible in the log file; the last one also gets the stack trace.
                    if (attempts == MaxAttemptsPerProvider)
                        _logService.LogError($"[{provider.ProviderName}] Failed after {attempts} attempts: {ex.Message}", ex);
                    else
                        _logService.LogWarning($"[{provider.ProviderName}] Attempt {attempts} failed: {ex.Message}");
                }
            }

            // All attempts for this provider failed; skip it briefly so a dead API
            // does not add retries and delays to every update.
            _providerCooldownUntil[provider.ProviderName] = DateTime.UtcNow.AddMinutes(ProviderCooldownMinutes);
            _logService.LogWarning($"[{provider.ProviderName}] Cooling down for {ProviderCooldownMinutes} minutes after repeated failures.");
        }

        _logService.LogError("All providers failed.");
        return (null, null);
    }

    // Weighted shuffle (Efraimidis-Spirakis): a higher SelectionWeight makes a provider
    // more likely to be tried first, while every enabled museum still keeps a chance.
    internal static List<IArtProvider> OrderProvidersForSelection(IEnumerable<IArtProvider> providers)
        => providers
            .Select(p => (Provider: p, Key: -Math.Log(1.0 - Random.Shared.NextDouble()) / Math.Max(1, p.SelectionWeight)))
            .OrderBy(x => x.Key)
            .Select(x => x.Provider)
            .ToList();

    private static string? GetImageRejectionReason(System.Drawing.Size size, bool preferHorizontal)
    {
        if (preferHorizontal && size.Width < size.Height)
            return $"Skipping portrait image {size.Width}×{size.Height} — retrying.";

        if (Math.Max(size.Width, size.Height) < MinImageLongEdge ||
            (long)size.Width * size.Height < MinImagePixels)
        {
            return $"Skipping low-resolution image {size.Width}×{size.Height} — retrying.";
        }

        // Ultra-wide scrolls or tall strips become tiny letterboxed slivers on a desktop.
        if ((long)size.Width * 4 < size.Height || (long)size.Height * 4 < size.Width)
            return $"Skipping extreme aspect ratio image {size.Width}×{size.Height} — retrying.";

        return null;
    }

    // Decodes a small preview once to run all visual checks: colour/background filters,
    // perceptual dHash for duplicates and a 0-100 quality score used when vividness is preferred.
    private static (string? RejectionReason, string? Hash, double? QualityScore) AnalyzeImage(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            using var source = System.Drawing.Image.FromStream(stream, useEmbeddedColorManagement: false, validateImageData: false);
            using var thumb = new System.Drawing.Bitmap(AnalysisSize, AnalysisSize, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            using (var graphics = System.Drawing.Graphics.FromImage(thumb))
            {
                graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                graphics.DrawImage(source, 0, 0, AnalysisSize, AnalysisSize);
            }

            int total = 0, colorful = 0, lightNeutral = 0;
            double luminanceSum = 0, luminanceSquares = 0, chromaSum = 0;
            for (var y = 0; y < AnalysisSize; y++)
            for (var x = 0; x < AnalysisSize; x++)
            {
                var pixel = thumb.GetPixel(x, y);
                var max = Math.Max(pixel.R, Math.Max(pixel.G, pixel.B));
                var min = Math.Min(pixel.R, Math.Min(pixel.G, pixel.B));
                var chroma = max - min;
                var luminance = (pixel.R * 30 + pixel.G * 59 + pixel.B * 11) / 100.0;

                total++;
                luminanceSum += luminance;
                luminanceSquares += luminance * luminance;
                chromaSum += chroma;
                if (chroma > ColorChromaThreshold) colorful++;
                if (chroma < ColorChromaThreshold && luminance > LightNeutralLuminance) lightNeutral++;
            }

            if ((double)colorful / total < MinColorfulRatio)
                return ("Skipping nearly colourless image (likely print or photograph) — retrying.", null, null);

            if ((double)lightNeutral / total > MaxLightNeutralRatio)
                return ("Skipping image dominated by white paper/background — retrying.", null, null);

            var hash = ComputeDifferenceHash(source);

            var meanLuminance = luminanceSum / total;
            var variance = Math.Max(0, luminanceSquares / total - meanLuminance * meanLuminance);
            var contrast = Math.Min(1.0, Math.Sqrt(variance) / 70.0);
            var colorfulness = Math.Min(1.0, (chromaSum / total) / 60.0);
            var brightness = 1.0 - Math.Min(1.0, Math.Abs(meanLuminance - 128.0) / 128.0);
            var quality = Math.Round(100.0 * (0.40 * colorfulness + 0.35 * contrast + 0.25 * brightness));

            return (null, hash, quality);
        }
        catch
        {
            // Visual heuristics are best-effort; header checks already validate the stream.
            return (null, null, null);
        }
    }

    // Difference hash: compare neighbouring pixel brightness in a 9x8 greyscale preview.
    private static string? ComputeDifferenceHash(System.Drawing.Image source)
    {
        try
        {
            using var small = new System.Drawing.Bitmap(9, 8, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            using (var graphics = System.Drawing.Graphics.FromImage(small))
            {
                graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                graphics.DrawImage(source, 0, 0, 9, 8);
            }

            ulong hash = 0;
            var bit = 0;
            for (var y = 0; y < 8; y++)
            for (var x = 0; x < 8; x++)
            {
                var left = small.GetPixel(x, y);
                var right = small.GetPixel(x + 1, y);
                var leftLum = left.R * 30 + left.G * 59 + left.B * 11;
                var rightLum = right.R * 30 + right.G * 59 + right.B * 11;
                if (leftLum > rightLum) hash |= 1UL << bit;
                bit++;
            }

            return hash.ToString("x16", CultureInfo.InvariantCulture);
        }
        catch
        {
            return null;
        }
    }

    private static bool IsNearDuplicate(string? hash, IReadOnlyCollection<string> recentHashes)
    {
        if (string.IsNullOrWhiteSpace(hash) || recentHashes.Count == 0) return false;
        if (!ulong.TryParse(hash, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value))
            return false;

        foreach (var recent in recentHashes)
        {
            if (ulong.TryParse(recent, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var recentValue) &&
                System.Numerics.BitOperations.PopCount(value ^ recentValue) <= MaxDuplicateHashDistance)
            {
                return true;
            }
        }

        return false;
    }

    // GDI+ only needs the image header when validateImageData is false, so this is cheap
    // enough to call while the download is still streaming. Position is always restored.
    private static System.Drawing.Size? TryReadImageSize(MemoryStream stream)
    {
        var position = stream.Position;
        try
        {
            stream.Position = 0;
            using var image = System.Drawing.Image.FromStream(stream, useEmbeddedColorManagement: false, validateImageData: false);
            return image.Size;
        }
        catch
        {
            return null;
        }
        finally
        {
            stream.Position = position;
        }
    }
}
