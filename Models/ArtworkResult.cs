namespace WallArt.Models;

/// <summary>
/// Minimal artwork metadata returned by the museum providers. It is stored in
/// config history and used for both the wallpaper text overlay and the History tab.
/// </summary>
public class ArtworkResult
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public string Date { get; set; } = string.Empty;
    public string Medium { get; set; } = string.Empty;
    public string ImageUrl { get; set; } = string.Empty;
    public string ProviderName { get; set; } = string.Empty;

    // 64-bit perceptual hash (16 hex chars) used to skip visually identical repeats.
    public string ImageHash { get; set; } = string.Empty;
}
