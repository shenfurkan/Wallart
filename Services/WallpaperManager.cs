using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using WallArt.Models;

namespace WallArt.Services;

/// <summary>
/// Handles Windows desktop integration: sets the wallpaper through the modern
/// IDesktopWallpaper COM interface (with a legacy Win32 fallback), trims the
/// local cache, and creates/removes the Startup folder shortcut.
/// </summary>
public class WallpaperManager : IWallpaperManager
{
    private const int SPI_SETDESKWALLPAPER = 0x0014;
    private const int SPIF_UPDATEINIFILE = 0x01;
    private const int SPIF_SENDWININICHANGE = 0x02;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, string pvParam, uint fWinIni);

    [ComImport]
    [Guid("B92B56A9-8B55-4E14-9A89-0199BBB6F93B")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDesktopWallpaper
    {
        void SetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string monitorID, [MarshalAs(UnmanagedType.LPWStr)] string wallpaper);
        [return: MarshalAs(UnmanagedType.LPWStr)]
        string GetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string monitorID);
        [return: MarshalAs(UnmanagedType.LPWStr)]
        string GetMonitorDevicePathAt(uint monitorIndex);
        [return: MarshalAs(UnmanagedType.U4)]
        uint GetMonitorDevicePathCount();
        [return: MarshalAs(UnmanagedType.Struct)]
        Rect GetMonitorRECT([MarshalAs(UnmanagedType.LPWStr)] string monitorID);
        void SetBackgroundColor([MarshalAs(UnmanagedType.U4)] uint color);
        [return: MarshalAs(UnmanagedType.U4)]
        uint GetBackgroundColor();
        void SetPosition([MarshalAs(UnmanagedType.I4)] int position);
        [return: MarshalAs(UnmanagedType.I4)]
        int GetPosition();
        void SetSlideshow(IntPtr items);
        IntPtr GetSlideshow();
        void SetSlideshowOptions(uint options, uint slideshowTick);
        [PreserveSig]
        int GetSlideshowOptions(out uint options, out uint slideshowTick);
        void AdvanceSlideshow([MarshalAs(UnmanagedType.LPWStr)] string monitorID, [MarshalAs(UnmanagedType.I4)] int direction);
        int GetStatus();
        bool Enable(bool enable);
    }

    [ComImport]
    [Guid("C2CF3110-460E-4fc1-B9D0-8A1C0C9CC4BD")]
    private class DesktopWallpaperClass { }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    private readonly IConfigurationService _configService;
    private readonly ILogService _logService;
    private readonly string _cacheDirectory;
    private readonly string _exePath;

    public WallpaperManager(IConfigurationService configService, ILogService logService)
    {
        _configService = configService;
        _logService = logService;
        var pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        _cacheDirectory = Path.Combine(pictures, "Wallpaper Art");
        if (!Directory.Exists(_cacheDirectory))
        {
            Directory.CreateDirectory(_cacheDirectory);
        }

        using var process = System.Diagnostics.Process.GetCurrentProcess();
        _exePath = process.MainModule?.FileName ?? string.Empty;
    }

    public void SetWallpaper(string imagePath)
    {
        ApplyWallpaper(monitorId: null, imagePath);
    }

    public void SetWallpaperOnMonitor(string monitorId, string imagePath)
    {
        if (string.IsNullOrWhiteSpace(monitorId))
            throw new ArgumentException("A monitor identifier is required.", nameof(monitorId));

        ApplyWallpaper(monitorId, imagePath);
    }

    private void ApplyWallpaper(string? monitorId, string imagePath)
    {
        // Ensure the path stays within the cache directory before any Win32 call
        var validated = SecurityHelper.EnsurePathIsWithin(imagePath, _cacheDirectory);

        try
        {
            var desktopWallpaper = (IDesktopWallpaper)new DesktopWallpaperClass();
            try
            {
                // Our generated image already matches the screen aspect/size; Fill avoids
                // Windows applying its own extra stretch/fit scaling on top of that.
                desktopWallpaper.SetPosition(4);

                if (monitorId != null)
                {
                    desktopWallpaper.SetWallpaper(monitorId, validated);
                }
                else
                {
                    uint monitorCount = desktopWallpaper.GetMonitorDevicePathCount();

                    for (uint i = 0; i < monitorCount; i++)
                    {
                        string id = desktopWallpaper.GetMonitorDevicePathAt(i);
                        desktopWallpaper.SetWallpaper(id, validated);
                    }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(desktopWallpaper);
            }
        }
        catch (Exception ex)
        {
            // Fallback to the legacy API when the modern COM wallpaper interface is unavailable.
            _logService.LogError("COM IDesktopWallpaper failed, falling back to SystemParametersInfo.", ex);
            var applied = SystemParametersInfoW(SPI_SETDESKWALLPAPER, 0, validated, SPIF_UPDATEINIFILE | SPIF_SENDWININICHANGE);
            if (!applied)
            {
                _logService.LogError("SystemParametersInfo also failed to set the wallpaper.");
            }
        }
    }

    public IReadOnlyList<MonitorInfo> GetMonitors()
    {
        var monitors = new List<MonitorInfo>();
        try
        {
            var desktopWallpaper = (IDesktopWallpaper)new DesktopWallpaperClass();
            try
            {
                uint count = desktopWallpaper.GetMonitorDevicePathCount();
                for (uint i = 0; i < count; i++)
                {
                    var id = desktopWallpaper.GetMonitorDevicePathAt(i);
                    var rect = desktopWallpaper.GetMonitorRECT(id);
                    var width = Math.Max(0, rect.Right - rect.Left);
                    var height = Math.Max(0, rect.Bottom - rect.Top);
                    if (width > 0 && height > 0)
                        monitors.Add(new MonitorInfo(id, width, height));
                }
            }
            finally
            {
                Marshal.ReleaseComObject(desktopWallpaper);
            }
        }
        catch (Exception ex)
        {
            _logService.LogWarning("Could not enumerate monitors; using the primary display only.", ex);
        }

        return monitors;
    }

    // Copies the most recent cached wallpaper into the Favorites subfolder so cache cleanup keeps it.
    public string? SaveCurrentToFavorites(ArtworkResult metadata)
    {
        try
        {
            var cacheDir = new DirectoryInfo(_cacheDirectory);
            var latest = cacheDir.EnumerateFiles("*.jpg")
                .Concat(cacheDir.EnumerateFiles("*.png"))
                .OrderByDescending(f => f.LastWriteTime)
                .FirstOrDefault();
            if (latest == null) return null;

            var favoritesDir = Path.Combine(_cacheDirectory, "Favorites");
            Directory.CreateDirectory(favoritesDir);
            var safeId = SecurityHelper.SanitizeId(metadata.Id);
            var targetPath = SecurityHelper.EnsurePathIsWithin(
                Path.Combine(favoritesDir, $"{DateTime.Now:yyyyMMdd_HHmmss}_{safeId}.jpg"),
                _cacheDirectory);
            File.Copy(latest.FullName, targetPath, overwrite: true);
            return targetPath;
        }
        catch (Exception ex)
        {
            _logService.LogError("Could not save the current wallpaper to Favorites.", ex);
            return null;
        }
    }

    // Delete the oldest cached wallpapers once the configured limit is exceeded.
    public void ManageCache()
    {
        var bounds = _configService.Current.CacheBounds;
        if (bounds <= 0) return;

        var di = new DirectoryInfo(_cacheDirectory);
        var fileInfos = di.EnumerateFiles("*.jpg").Concat(di.EnumerateFiles("*.png")).ToList();

        if (fileInfos.Count > bounds)
        {
            var filesToDelete = fileInfos.OrderBy(f => f.LastWriteTime).Take(fileInfos.Count - bounds);
            foreach (var file in filesToDelete)
            {
                try
                {
                    file.Delete();
                }
                catch
                {
                    // Ignore delete errors
                }
            }
        }
    }

    // Used by the "clear cache" command; files currently locked by Windows are skipped.
    public void ClearCache()
    {
        var di = new DirectoryInfo(_cacheDirectory);
        if (!di.Exists) return;

        var files = di.GetFiles("*.jpg").Concat(di.GetFiles("*.png")).ToList();
        foreach (var file in files)
        {
            try
            {
                file.Delete();
            }
            catch
            {
                // Ignore if in use
            }
        }
    }

    // Creates a .lnk in the user's Startup folder with the --autostart flag; no admin rights needed.
    public void SetAutostart(bool enable)
    {
        if (string.IsNullOrEmpty(_exePath)) return;

        var startupFolderPath = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
        var shortcutPath = Path.Combine(startupFolderPath, "WallArt.lnk");

        if (enable)
        {
            try
            {
                Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType == null) return;

                dynamic? shell = Activator.CreateInstance(shellType);
                if (shell == null) return;

                dynamic shortcut = shell.CreateShortcut(shortcutPath);
                shortcut.TargetPath = _exePath;
                shortcut.WorkingDirectory = Path.GetDirectoryName(_exePath);
                shortcut.Arguments = "--autostart";
                shortcut.Description = "WallArt Daemon";
                shortcut.Save();

                Marshal.ReleaseComObject(shortcut);
                Marshal.ReleaseComObject(shell);
            }
            catch (Exception ex)
            {
                _logService.LogError("Failed to create the autostart shortcut.", ex);
            }
        }
        else
        {
            if (File.Exists(shortcutPath))
            {
                try
                {
                    File.Delete(shortcutPath);
                }
                catch
                {
                    // Ignore
                }
            }
        }
    }

    // Newest cached image, used when all providers fail so the desktop still changes.
    public string? GetFallbackImagePath()
    {
        var di = new DirectoryInfo(_cacheDirectory);
        if (!di.Exists) return null;
        var file = di.GetFiles("*.jpg").Concat(di.GetFiles("*.png")).OrderByDescending(f => f.LastWriteTime).FirstOrDefault();
        return file?.FullName;
    }
}
