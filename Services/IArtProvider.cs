using WallArt.Models;

namespace WallArt.Services;

/// <summary>
/// A museum collection adapter. Implementations pick one random artwork,
/// validate its image URL and return metadata; downloading is handled by the orchestrator.
/// </summary>
public interface IArtProvider
{
    string ProviderName { get; }

    // Relative chance of being picked first. Higher means the collection is tried
    // more often; the orchestrator still gives every enabled provider a chance.
    int SelectionWeight => 1;

    Task<ArtworkResult> FetchHorizontalArtworkAsync(CancellationToken cancellationToken = default);
}
