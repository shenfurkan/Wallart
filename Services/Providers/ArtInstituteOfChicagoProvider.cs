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
        var page = Random.Shared.Next(1, 41);
        var url = $"https://api.artic.edu/api/v1/artworks/search?q=painting&limit=10&fields=title,image_id,thumbnail,artist_title,is_public_domain,artwork_type_title&page={page}";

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

        // Collect valid paintings, preferring those with a named artist.
        var candidates = new List<ArtworkResult>();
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

            // API values go into URLs and file names, so strip anything unexpected first.
            var imageId = SecurityHelper.SanitizeId(rawImageId);
            // 1686px is the largest width the public IIIF endpoint reliably serves;
            // the old 843px request was too small and got stretched on 1080p/4K screens.
            var imageUrl = $"https://www.artic.edu/iiif/2/{imageId}/full/1686,/0/default.jpg";
            SecurityHelper.RequireHttps(imageUrl);

            candidates.Add(new ArtworkResult
            {
                Id = imageId,
                Title = title!,
                Artist = artist ?? "Unknown Artist",
                Date = "",
                Medium = typeTitle ?? "Painting",
                ImageUrl = imageUrl,
                ProviderName = ProviderName
            });
        }

        if (candidates.Count == 0)
            throw new Exception("No suitable public domain painting found on this page.");

        var namedArtistCandidates = candidates
            .Where(c => !string.IsNullOrWhiteSpace(c.Artist) &&
                        !c.Artist.Equals("Unknown Artist", StringComparison.OrdinalIgnoreCase) &&
                        !c.Artist.Equals("Unknown", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var pool = namedArtistCandidates.Count > 0 ? namedArtistCandidates : candidates;
        return pool[Random.Shared.Next(pool.Count)];

        throw new Exception("No suitable public domain painting found on this page.");
    }
}
