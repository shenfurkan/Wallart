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
    private readonly IConfigurationService _configService;

    public string ProviderName => "Cleveland Museum of Art";

    public ClevelandMuseumOfArtProvider(HttpClient httpClient, ILogService logService, IConfigurationService configService)
    {
        _httpClient = httpClient;
        _logService = logService;
        _configService = configService;
    }

    public async Task<ArtworkResult> FetchHorizontalArtworkAsync(CancellationToken cancellationToken = default)
    {
        // The highlight set is small, so avoid items already in recent history and
        // fall back to the full pool if the highlight list overlaps too much.
        var recentlySeen = new System.Collections.Generic.HashSet<string>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var item in _configService.Current.History)
            recentlySeen.Add(item.Id);

        for (var attempt = 0; attempt < 4; attempt++)
        {
            var useHighlights = attempt < 3 && Random.Shared.Next(100) < 70;
            var candidate = await FetchCandidateAsync(useHighlights, cancellationToken);
            if (!recentlySeen.Contains(candidate.Id) || attempt == 3)
                return candidate;
        }

        throw new Exception("No fresh artwork found.");
    }

    private async Task<ArtworkResult> FetchCandidateAsync(bool useHighlights, CancellationToken cancellationToken)
    {
        _logService.LogInfo($"[{ProviderName}] Fetching {(useHighlights ? "highlighted " : "")}paintings...");
        var baseUrl = useHighlights
            ? "https://openaccess-api.clevelandart.org/api/artworks/?has_image=1&type=Painting&highlight=1&limit=1"
            : "https://openaccess-api.clevelandart.org/api/artworks/?has_image=1&type=Painting&limit=1";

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
        var hasArtistDates = false;
        if (art.TryGetProperty("creators", out var creators) &&
            creators.ValueKind == JsonValueKind.Array &&
            creators.GetArrayLength() > 0)
        {
            var creator = creators[0];
            artist = GetString(creator, "description") ?? "Unknown";
            hasArtistDates = !string.IsNullOrWhiteSpace(GetString(creator, "birth_year")) ||
                             !string.IsNullOrWhiteSpace(GetString(creator, "death_year"));
        }
        if (artist == "Unknown")
            throw new Exception("Skipping painting with no named creator — retrying.");

        // Established artists usually have recorded birth/death years; gently prefer them.
        if (!hasArtistDates && Random.Shared.Next(100) < 50)
            throw new Exception("Skipping artist without documented lifespan — retrying.");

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
