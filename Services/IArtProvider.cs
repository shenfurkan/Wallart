using WallArt.Models;

namespace WallArt.Services;

/// <summary>
/// A museum collection adapter. Implementations pick one random artwork,
/// validate its image URL and return metadata; downloading is handled by the orchestrator.
/// </summary>
public interface IArtProvider
{
    string ProviderName { get; }
    Task<ArtworkResult> FetchHorizontalArtworkAsync(CancellationToken cancellationToken = default);
}
