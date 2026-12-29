using System;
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

        int attempts = 0;
        Exception? lastException = null;

        // Retry a few times; a random page can sometimes contain no usable public-domain paintings.
        while (attempts < 3)
        {
            attempts++;
            try
            {
                // AIC rejects offsets past 1,000 results, so limit=10 with a random page 1-100 stays valid.
                var page = Random.Shared.Next(1, 101);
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
                {
                    lastException = new Exception("No artworks found on this page.");
                    continue;
                }

                // Shuffle the page result so we do not always land on the first item.
                var indices = System.Linq.Enumerable.Range(0, count).OrderBy(_ => Random.Shared.Next()).ToList();

                foreach (var i in indices)
                {
                    var art = data[i];

                    // Keep only public-domain paintings that have a usable image.
                    var isPublicDomain = art.TryGetProperty("is_public_domain", out var pubProp) && pubProp.ValueKind == JsonValueKind.True;
                    if (!isPublicDomain) continue;

                    var typeTitle = art.TryGetProperty("artwork_type_title", out var typeProp) ? typeProp.GetString() : null;
                    if (typeTitle != "Painting") continue;

                    var rawImageId = art.TryGetProperty("image_id", out var imgProp) ? imgProp.GetString() : null;
                    if (string.IsNullOrEmpty(rawImageId)) continue;

                    // API values go into URLs and file names, so strip anything unexpected first.
                    var imageId = SecurityHelper.SanitizeId(rawImageId);
                    var imageUrl = $"https://www.artic.edu/iiif/2/{imageId}/full/843,/0/default.jpg";
                    SecurityHelper.RequireHttps(imageUrl);

                    return new ArtworkResult
                    {
                        Id = imageId,
                        Title = art.TryGetProperty("title", out var titleProp) ? titleProp.GetString() ?? "Unknown Title" : "Unknown Title",
                        Artist = art.TryGetProperty("artist_title", out var artistProp) ? artistProp.GetString() ?? "Unknown Artist" : "Unknown Artist",
                        Date = "",
                        Medium = typeTitle ?? "Painting",
                        ImageUrl = imageUrl,
                        ProviderName = ProviderName
                    };
                }

                lastException = new Exception("No suitable public domain painting found on this page.");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastException = ex;
                _logService.LogWarning($"[{ProviderName}] Attempt {attempts}/3 failed.", ex);
            }
        }

        throw lastException ?? new Exception("Failed to fetch artwork after retries.");
    }
}
