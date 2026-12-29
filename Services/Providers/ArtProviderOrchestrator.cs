using System;
using System.Collections.Generic;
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

    private readonly IEnumerable<IArtProvider> _providers;
    private readonly IConfigurationService _configService;
    private readonly ILogService _logService;
    private readonly HttpClient _httpClient;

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

        // Avoid repeating recent artworks; also prevents duplicates within this fetch run.
        // Provider name is part of the key because IDs can overlap between museums.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in _configService.Current.History.Take(WallArtConfig.MaxHistoryEntries))
            seen.Add($"{item.ProviderName}|{item.Id}");

        // No provider is favoured; every enabled museum gets an equal chance each time.
        var shuffledProviders = activeProviders.OrderBy(_ => Random.Shared.Next()).ToList();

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

                    _logService.LogInfo($"[{provider.ProviderName}] Downloaded {bytes.Length / 1024} KB");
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
        }

        _logService.LogError("All providers failed.");
        return (null, null);
    }

    private static string? GetImageRejectionReason(System.Drawing.Size size, bool preferHorizontal)
    {
        if (preferHorizontal && size.Width < size.Height)
            return $"Skipping portrait image {size.Width}×{size.Height} — retrying.";

        if (Math.Max(size.Width, size.Height) < MinImageLongEdge ||
            (long)size.Width * size.Height < MinImagePixels)
        {
            return $"Skipping low-resolution image {size.Width}×{size.Height} — retrying.";
        }

        return null;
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
