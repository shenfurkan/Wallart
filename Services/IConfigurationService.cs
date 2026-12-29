using WallArt.Models;

namespace WallArt.Services;

/// <summary>Read/write access to the persisted WallArtConfig.</summary>
public interface IConfigurationService
{
    WallArtConfig Current { get; }

    /// <summary>
    /// Non-null when the config file could not be deserialized and defaults were applied.
    /// Consumers should log this to inform the user.
    /// </summary>
    string? ConfigLoadWarning { get; }

    /// <summary>Applies a change to a cloned config, validates it and saves atomically.</summary>
    void Update(Action<WallArtConfig> updateAction);
}
