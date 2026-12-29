using System;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using WallArt.Models;

namespace WallArt.Services.Providers;

/// <summary>
/// Pulls public-domain paintings from the Art Institute of Chicago public API.
/// The search endpoint only exposes the first 1,000 results, so we pick a random
/// page inside that window and pick a random matching painting from it.
/// Retries are handled centrally by the orchestrator.
/// </summary>
public class ArtInstituteOfChicagoProvider : IArtProvider
{
    private readonly ILogService _logService;
    private readonly HttpClient _httpClient;

    public string ProviderName => "Art Institute of Chicago";

    // Chicago's collection has a high hit rate of well-known paintings; favour it.
    public int SelectionWeight => 3;

    public ArtInstituteOfChicagoProvider(ILogService logService, HttpClient httpClient)
    {
        _logService = logService;
        _httpClient = httpClient;
    }

    public async Task<ArtworkResult> FetchHorizontalArtworkAsync(CancellationToken cancellationToken = default)
    {
        _logService.LogInfo($"[{ProviderName}] Fetching artworks...");

        // AIC rejects offsets past 1,000 results. Bias toward the first 40 pages because
        // the search is relevance-ranked, so earlier pages tend to be better-known paintings.
        var page = 1 + (int)(Math.Pow(Random.Shared.NextDouble(), 1.5) * 40);
        var url = $"https://api.artic.edu/api/v1/artworks/search?q=painting&limit=10&fields=title,image_id,artist_title,artist_display,is_public_domain,artwork_type_title,is_on_view,is_boosted,pageviews,colorfulness&page={page}";

        _logService.LogInfo($"[{ProviderName}] Fetching artwork list (page {page})...");

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        // AIC asks clients to identify themselves; the other headers keep responses consistent.
        request.Headers.TryAddWithoutValidation("AIC-User-Agent", "WallArtClient/1.1 (contact: je.s.se.ldial.4@gmail.com)");
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Headers.TryAddWithoutValidation("Referer", "https://www.artic.edu/");

        using var httpResponse = await _httpClient.SendAsync(request, cancellationToken);
        if (!httpResponse.IsSuccessStatusCode)
            throw new Exception($"API request failed: {httpResponse.StatusCode}");

        var json = await httpResponse.Content.ReadAsStringAsync(cancellationToken);
        using var doc = JsonDocument.Parse(json);

        if (doc.RootElement.TryGetProperty("error", out var errProp))
        {
            var errText = errProp.GetRawText();
            throw new Exception($"API Error: {(errText.Length > 150 ? errText[..150] : errText)}");
        }

        var data = doc.RootElement.GetProperty("data");
        var count = data.GetArrayLength();
        if (count == 0)
            throw new Exception("No artworks found on this page.");

        // Collect valid paintings with a non-AI quality score. AIC exposes several
        // useful signals: is_boosted (curated/featured), is_on_view (gallery display),
        // named artist and pageviews (popularity).
        var candidates = new List<(ArtworkResult Artwork, double Weight)>();
        foreach (var art in data.EnumerateArray())
        {
            // Keep only public-domain paintings that have a usable image.
            var isPublicDomain = art.TryGetProperty("is_public_domain", out var pubProp) && pubProp.ValueKind == JsonValueKind.True;
            if (!isPublicDomain) continue;

            var typeTitle = art.TryGetProperty("artwork_type_title", out var typeProp) ? typeProp.GetString() : null;
            if (typeTitle != "Painting") continue;

            var rawImageId = art.TryGetProperty("image_id", out var imgProp) ? imgProp.GetString() : null;
            if (string.IsNullOrEmpty(rawImageId)) continue;

            var title = art.TryGetProperty("title", out var titleProp) ? titleProp.GetString() : null;
            if (string.IsNullOrWhiteSpace(title)) continue;

            var artist = art.TryGetProperty("artist_title", out var artistProp) ? artistProp.GetString() : null;
            var artistDisplay = art.TryGetProperty("artist_display", out var displayProp) ? displayProp.GetString() : null;

            // API values go into URLs and file names, so strip anything unexpected first.
            var imageId = SecurityHelper.SanitizeId(rawImageId);
            // 1686px is the largest width the public IIIF endpoint reliably serves;
            // the old 843px request was too small and got stretched on 1080p/4K screens.
            var imageUrl = $"https://www.artic.edu/iiif/2/{imageId}/full/1686,/0/default.jpg";
            SecurityHelper.RequireHttps(imageUrl);

            var hasNamedArtist = !string.IsNullOrWhiteSpace(artist) &&
                                 !artist.Equals("Unknown Artist", StringComparison.OrdinalIgnoreCase) &&
                                 !artist.Equals("Unknown", StringComparison.OrdinalIgnoreCase);
            var isOnView = art.TryGetProperty("is_on_view", out var onViewProp) && onViewProp.ValueKind == JsonValueKind.True;
            var isBoosted = art.TryGetProperty("is_boosted", out var boostedProp) && boostedProp.ValueKind == JsonValueKind.True;
            var pageviews = art.TryGetProperty("pageviews", out var viewsProp) && viewsProp.TryGetInt64(out var viewsValue)
                ? viewsValue
                : 0;
            var colorfulness = art.TryGetProperty("colorfulness", out var colorProp) && colorProp.TryGetDouble(out var colorValue)
                ? colorValue
                : 0;

            double weight = 1;
            if (hasNamedArtist) weight *= 3;
            // Birth/death years in artist_display indicate a catalogued, established artist.
            if (ContainsYear(artistDisplay)) weight *= 2;
            if (isOnView) weight *= 2;
            if (isBoosted) weight *= 3;
            if (pageviews > 0) weight *= 1 + Math.Log10(pageviews + 1);
            if (colorfulness > 0) weight *= 1 + Math.Min(colorfulness, 80) / 80.0;

            candidates.Add((new ArtworkResult
            {
                Id = imageId,
                Title = title!,
                Artist = artist ?? "Unknown Artist",
                Date = "",
                Medium = typeTitle ?? "Painting",
                ImageUrl = imageUrl,
                ProviderName = ProviderName
            }, weight));
        }

        if (candidates.Count == 0)
            throw new Exception("No suitable public domain painting found on this page.");

        var totalWeight = candidates.Sum(c => c.Weight);
        var roll = Random.Shared.NextDouble() * totalWeight;
        foreach (var candidate in candidates)
        {
            roll -= candidate.Weight;
            if (roll <= 0) return candidate.Artwork;
        }

        return candidates[^1].Artwork;
    }

    private static bool ContainsYear(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        for (var i = 0; i <= text.Length - 4; i++)
        {
            if (char.IsDigit(text[i]) && char.IsDigit(text[i + 1]) &&
                char.IsDigit(text[i + 2]) && char.IsDigit(text[i + 3]))
            {
                return true;
            }
        }

        return false;
    }
}
