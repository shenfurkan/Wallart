using System.Collections.Generic;
using WallArt.Models;

namespace WallArt.Services;

/// <summary>A connected display reported by the Windows wallpaper COM interface.</summary>
public sealed record MonitorInfo(string Id, int Width, int Height);

/// <summary>Windows desktop wallpaper operations, cache housekeeping and autostart setup.</summary>
public interface IWallpaperManager
{
    void SetWallpaper(string imagePath);
    void SetWallpaperOnMonitor(string monitorId, string imagePath);
    IReadOnlyList<MonitorInfo> GetMonitors();
    void ManageCache();
    void ClearCache();
    void SetAutostart(bool enable);
    string? GetFallbackImagePath();
    string? SaveCurrentToFavorites(ArtworkResult metadata);
}
