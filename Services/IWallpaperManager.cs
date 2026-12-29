namespace WallArt.Services;

/// <summary>Windows desktop wallpaper operations, cache housekeeping and autostart setup.</summary>
public interface IWallpaperManager
{
    void SetWallpaper(string imagePath);
    void ManageCache();
    void ClearCache();
    void SetAutostart(bool enable);
    string? GetFallbackImagePath();
}
