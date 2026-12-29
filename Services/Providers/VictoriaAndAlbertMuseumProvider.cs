using System;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using WallArt.Models;

namespace WallArt.Services.Providers;

/// <summary>
/// Fetches paintings from the V&amp;A collections API. Search results are paged,
/// so we pick a random page and a random record from that page.
/// </summary>
public class VictoriaAndAlbertMuseumProvider : IArtProvider
{
    private readonly HttpClient _httpClient;
    private readonly ILogService _logService;

    public string ProviderName => "Victoria and Albert Museum";

    public VictoriaAndAlbertMuseumProvider(HttpClient httpClient, ILogService logService)
    {
        _httpClient = httpClient;
        _logService = logService;
    }

    public async Task<ArtworkResult> FetchHorizontalArtworkAsync(CancellationToken cancellationToken = default)
    {
        _logService.LogInfo($"[{ProviderName}] Fetching artworks...");

        // q=painting filters to actual paintings; the API exposes up to 100 pages of 100 records.
        var page = Random.Shared.Next(1, 101);
        var url = $"https://api.vam.ac.uk/v2/objects/search?images_exist=1&q=painting&page_size=100&page={page}";
        _logService.LogInfo($"[{ProviderName}] Fetching page {page}...");

        using var response = await _httpClient.GetAsync(url, cancellationToken);
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        using var doc = JsonDocument.Parse(json);
        var records = doc.RootElement.GetProperty("records");
        var count = records.GetArrayLength();
        if (count == 0)
            throw new Exception("No artworks found.");

        // Full-text q=painting can also match drawings, prints or decorative objects that
        // merely mention a painting. Keep only records whose object type is actually a painting.
        var paintingIndices = new System.Collections.Generic.List<int>();
        for (var i = 0; i < count; i++)
        {
            var candidate = records[i];
            var objectType = candidate.TryGetProperty("objectType", out var ot) ? ot.GetString() ?? "" : "";
            if (objectType.Contains("painting", StringComparison.OrdinalIgnoreCase))
                paintingIndices.Add(i);
        }

        if (paintingIndices.Count == 0)
            throw new Exception("No paintings found on this page.");

        var record = records[paintingIndices[Random.Shared.Next(paintingIndices.Count)]];

        // systemNumber is already alphanumeric, but sanitize it anyway since it becomes a filename ID.
        var id = SecurityHelper.SanitizeId(record.GetProperty("systemNumber").GetString());

        var title = record.TryGetProperty("_primaryTitle", out var t) ? t.GetString() ?? "Unknown" : "Unknown";
        var artist = record.TryGetProperty("_primaryMaker", out var m) &&
                     m.TryGetProperty("name", out var n) ? n.GetString() ?? "Unknown" : "Unknown";
        var date = record.TryGetProperty("_primaryDate", out var d) ? d.GetString() ?? "" : "";

        string? imageUrl = null;
        if (record.TryGetProperty("_images", out var imgs) &&
            imgs.TryGetProperty("_primary_thumbnail", out var thumb))
        {
            var raw = thumb.GetString();
            if (!string.IsNullOrEmpty(raw))
            {
                // Thumbnail URLs look like .../full/!100,100/0/default.jpg; swap the size
                // qualifier for "max" to get the full-resolution image from the same CDN path.
                imageUrl = raw
                    .Replace("!100,100", "max")
                    .Replace("!200,200", "max");

                // Some records only return a path fragment; prepend the public image CDN host.
                if (!imageUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    imageUrl = "https://framemark.vam.ac.uk/collections/" + imageUrl.TrimStart('/');
            }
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
            Medium = "Painting",
            ImageUrl = imageUrl,
            ProviderName = ProviderName
        };
    }
}
