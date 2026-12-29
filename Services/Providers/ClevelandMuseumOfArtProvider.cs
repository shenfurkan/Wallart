using System;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using WallArt.Models;

namespace WallArt.Services.Providers;

/// <summary>
/// Fetches paintings from the Cleveland Museum of Art open access API.
/// The API returns the real total in the response, so the random skip stays in range.
/// </summary>
public class ClevelandMuseumOfArtProvider : IArtProvider
{
    private readonly HttpClient _httpClient;
    private readonly ILogService _logService;

    public string ProviderName => "Cleveland Museum of Art";

    public ClevelandMuseumOfArtProvider(HttpClient httpClient, ILogService logService)
    {
        _httpClient = httpClient;
        _logService = logService;
    }

    public async Task<ArtworkResult> FetchHorizontalArtworkAsync(CancellationToken cancellationToken = default)
    {
        _logService.LogInfo($"[{ProviderName}] Fetching artworks...");
        const string baseUrl = "https://openaccess-api.clevelandart.org/api/artworks/?has_image=1&type=Painting&limit=1";

        // Read the current total first so the random skip never points past the end.
        using var countResponse = await _httpClient.GetAsync($"{baseUrl}&skip=0", cancellationToken);
        countResponse.EnsureSuccessStatusCode();
        using var countDoc = JsonDocument.Parse(await countResponse.Content.ReadAsStringAsync(cancellationToken));
        var total = countDoc.RootElement.TryGetProperty("info", out var info) &&
                    info.TryGetProperty("total", out var totalProp) &&
                    totalProp.TryGetInt32(out var totalValue)
            ? totalValue
            : 0;
        if (total <= 0)
            throw new Exception("No artworks found.");

        var skip = Random.Shared.Next(total);
        _logService.LogInfo($"[{ProviderName}] Picking offset {skip} of {total}...");
        using var response = await _httpClient.GetAsync($"{baseUrl}&skip={skip}", cancellationToken);
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        using var doc = JsonDocument.Parse(json);
        var data = doc.RootElement.GetProperty("data");
        if (data.GetArrayLength() == 0)
            throw new Exception("No artworks found.");

        static string? GetString(JsonElement element, string propertyName) =>
            element.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
                ? prop.GetString()
                : null;

        var art = data[0];
        var id = art.GetProperty("id").GetInt32().ToString();
        var title = GetString(art, "title") ?? "Unknown";
        var artist = "Unknown";
        if (art.TryGetProperty("creators", out var creators) &&
            creators.ValueKind == JsonValueKind.Array &&
            creators.GetArrayLength() > 0)
        {
            artist = GetString(creators[0], "description") ?? "Unknown";
        }
        if (artist == "Unknown")
            throw new Exception("Skipping painting with no named creator — retrying.");

        var date = GetString(art, "creation_date") ?? "";
        var medium = GetString(art, "technique") ?? "Painting";

        // Prefer the higher-resolution print JPEG; the old web image was only ~730px wide
        // and looked heavily upscaled on normal monitors. Web remains as a fallback.
        var imageUrl = string.Empty;
        if (art.TryGetProperty("images", out var images) && images.ValueKind == JsonValueKind.Object)
        {
            if (images.TryGetProperty("print", out var printImage))
                imageUrl = GetString(printImage, "url") ?? "";
            if (string.IsNullOrEmpty(imageUrl) && images.TryGetProperty("web", out var webImage))
                imageUrl = GetString(webImage, "url") ?? "";
        }

        if (string.IsNullOrEmpty(imageUrl))
            throw new Exception("No suitable image found.");

        SecurityHelper.RequireHttps(imageUrl);

        return new ArtworkResult
        {
            Id = id,
            Title = title,
            Artist = artist,
            Date = date,
            Medium = medium,
            ImageUrl = imageUrl,
            ProviderName = ProviderName
        };
    }
}
