using WallArt.Models;

namespace WallArt.Services;

/// <summary>Resizes a fetched artwork to a screen resolution, draws optional metadata text and saves it to the cache.</summary>
public interface IImageProcessingService
{
    // Pass targetWidth/targetHeight to render a copy for a specific monitor; 0 uses the primary screen size.
    Task<string> ProcessAndSaveArtworkAsync(byte[] imageBytes, ArtworkResult metadata, CancellationToken cancellationToken = default, bool showText = true, int targetWidth = 0, int targetHeight = 0);
}
