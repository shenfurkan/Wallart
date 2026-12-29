using WallArt.Models;

namespace WallArt.Services;

/// <summary>Resizes a fetched artwork to 4K, draws optional metadata text and saves it to the cache.</summary>
public interface IImageProcessingService
{
    Task<string> ProcessAndSaveArtworkAsync(byte[] imageBytes, ArtworkResult metadata, CancellationToken cancellationToken = default, bool showText = true);
}
