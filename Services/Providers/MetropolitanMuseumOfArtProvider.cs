using System;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using WallArt.Models;

namespace WallArt.Services.Providers;

/// <summary>
/// Fetches public-domain paintings from the Met collection API.
/// v1.1 search is paginated, so we first read the total count, pick a random
/// offset and fetch one object ID before loading its details.
/// </summary>
public class MetropolitanMuseumOfArtProvider : IArtProvider
{
    private readonly HttpClient _httpClient;
    private readonly ILogService _logService;

    public string ProviderName => "Metropolitan Museum of Art";

    public MetropolitanMuseumOfArtProvider(HttpClient httpClient, ILogService logService)
    {
        _httpClient = httpClient;
        _logService = logService;
    }

    public async Task<ArtworkResult> FetchHorizontalArtworkAsync(CancellationToken cancellationToken = default)
    {
        _logService.LogInfo($"[{ProviderName}] Fetching artworks...");

        // The old v1/search endpoint was retired in October 2026; v1.1/search is Elastic-backed
        // and paginated. Elasticsearch only exposes the first 10,000 results, so cap the offset.
        const string searchUrl = "https://collectionapi.metmuseum.org/public/collection/v1.1/search?isPublicDomain=true&hasImages=true&medium=Paintings&q=*&limit=1";

        // First request just tells us how many paintings exist.
        using var countResponse = await _httpClient.GetAsync(searchUrl, cancellationToken);
        countResponse.EnsureSuccessStatusCode();
        var countJson = await countResponse.Content.ReadAsStringAsync(cancellationToken);
        using var countDoc = JsonDocument.Parse(countJson);
        var total = countDoc.RootElement.TryGetProperty("total", out var totalProp) && totalProp.TryGetInt32(out var totalValue)
            ? totalValue
            : 0;
        if (total <= 0)
            throw new Exception("No artworks found.");

        // Pick a random painting by offset instead of always using the highlighted/famous list.
        var offset = Random.Shared.Next(Math.Min(total, 10000));
        _logService.LogInfo($"[{ProviderName}] Picking offset {offset} of {total}...");
        using var searchResponse = await _httpClient.GetAsync($"{searchUrl}&offset={offset}", cancellationToken);
        searchResponse.EnsureSuccessStatusCode();
        var searchJson = await searchResponse.Content.ReadAsStringAsync(cancellationToken);
        using var searchDoc = JsonDocument.Parse(searchJson);
        if (!searchDoc.RootElement.TryGetProperty("objectIDs", out var objectIds) ||
            objectIds.ValueKind != JsonValueKind.Array ||
            objectIds.GetArrayLength() == 0)
        {
            throw new Exception("No artworks found.");
        }

        var selectedId = objectIds[0].GetInt32();

        // Fetch the full object record for title/artist/image fields.
        var objectUrl = $"https://collectionapi.metmuseum.org/public/collection/v1/objects/{selectedId}";
        using var objectResponse = await _httpClient.GetAsync(objectUrl, cancellationToken);
        objectResponse.EnsureSuccessStatusCode();
        var objectJson = await objectResponse.Content.ReadAsStringAsync(cancellationToken);
        using var objectDoc = JsonDocument.Parse(objectJson);
        var root = objectDoc.RootElement;

        static string? GetString(JsonElement element, string propertyName) =>
            element.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
                ? prop.GetString()
                : null;

        // Guard against non-painting records sneaking through the medium search filter.
        var classification = GetString(root, "classification");
        if (!string.IsNullOrEmpty(classification) &&
            !classification.Contains("Paint", StringComparison.OrdinalIgnoreCase))
        {
            throw new Exception($"Skipping non-painting object ({classification}).");
        }

        var imageUrl = GetString(root, "primaryImage");
        if (string.IsNullOrEmpty(imageUrl))
            imageUrl = GetString(root, "primaryImageSmall");
        if (string.IsNullOrEmpty(imageUrl))
            throw new Exception("No image found.");

        SecurityHelper.RequireHttps(imageUrl);

        return new ArtworkResult
        {
            Id = selectedId.ToString(),
            Title = GetString(root, "title") ?? "Unknown",
            Artist = GetString(root, "artistDisplayName") ?? "Unknown",
            Date = GetString(root, "objectDate") ?? "",
            Medium = GetString(root, "medium") ?? "Painting",
            ImageUrl = imageUrl,
            ProviderName = ProviderName
        };
    }
}
