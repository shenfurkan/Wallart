using System;
using System.IO;
using System.Windows.Input;
using WallArt.Commands;

namespace WallArt.ViewModels;

// Commands exposed to buttons and the tray menu. Created once from the constructor.
public partial class MainViewModel
{
    public ICommand ForceUpdateCommand { get; private set; } = null!;
    public ICommand TogglePauseCommand { get; private set; } = null!;
    public ICommand ClearCacheCommand { get; private set; } = null!;
    public ICommand RestoreCommand { get; private set; } = null!;
    public ICommand ExitCommand { get; private set; } = null!;
    public ICommand OpenCacheCommand { get; private set; } = null!;
    public ICommand OpenLogsCommand { get; private set; } = null!;
    public ICommand SaveLogsCommand { get; private set; } = null!;
    public ICommand BlacklistCurrentCommand { get; private set; } = null!;
    public ICommand SaveFavoriteCommand { get; private set; } = null!;

    private void InitializeCommands()
    {
        // Manual refresh: reset the background timer and start an update right away.
        ForceUpdateCommand = new RelayCommand(_ =>
        {
            _logService.LogInfo("User requested wallpaper change.");
            _scheduler?.ManualTriggerFired();
            _ = UpdateWallpaperAsync();
        }, _ => !IsUpdating);

        TogglePauseCommand = new RelayCommand(_ => { IsPaused = !IsPaused; });

        // User-driven filtering: never show the current artwork again.
        BlacklistCurrentCommand = new RelayCommand(_ =>
        {
            var artwork = ActiveArtwork;
            if (artwork == null) return;

            var compositeId = $"{artwork.ProviderName}|{artwork.Id}";
            _configService.Update(c =>
            {
                if (!c.BlacklistedArtworkIds.Contains(compositeId))
                    c.BlacklistedArtworkIds.Add(compositeId);
            });
            _logService.LogInfo($"Blacklisted current artwork: {compositeId} ({artwork.Title}).");
        }, _ => ActiveArtwork != null);

        // Copy the current rendered wallpaper into the Favorites folder, which cache cleanup skips.
        SaveFavoriteCommand = new RelayCommand(_ =>
        {
            var artwork = ActiveArtwork;
            if (artwork == null) return;

            var savedPath = _wallpaperManager.SaveCurrentToFavorites(artwork);
            if (savedPath != null)
                _logService.LogInfo($"Saved current wallpaper to Favorites: {savedPath}");
            else
                _logService.LogWarning("No cached wallpaper was available to save as favorite.");
        }, _ => ActiveArtwork != null);

        ClearCacheCommand = new RelayCommand(_ =>
        {
            _logService.LogInfo("Clearing local wallpaper cache...");
            _wallpaperManager.ClearCache();
            _logService.LogInfo("Cache cleared.");
        });

        // Bring the hidden tray window back to the foreground.
        RestoreCommand = new RelayCommand(_ =>
        {
            var mainWindow = System.Windows.Application.Current.MainWindow as MainWindow;
            if (mainWindow != null)
            {
                mainWindow.ShowInTaskbar = true;
                mainWindow.Show();
                if (mainWindow.WindowState == System.Windows.WindowState.Minimized)
                    mainWindow.WindowState = System.Windows.WindowState.Normal;
                mainWindow.Activate();
            }
        });

        ExitCommand = new RelayCommand(_ =>
        {
            var mWindow = System.Windows.Application.Current.MainWindow as MainWindow;
            if (mWindow != null)
            {
                // Mark as explicit so OnClosing really closes instead of hiding to tray.
                mWindow.IsExplicitClose = true;
            }
            System.Windows.Application.Current.Shutdown();
        });

        OpenCacheCommand = new RelayCommand(_ =>
        {
            var pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
            var cacheDir = Path.Combine(pictures, "Wallpaper Art");

            // Resolve and verify the path stays inside MyPictures before opening Explorer.
            var resolvedCache = Path.GetFullPath(cacheDir);
            var resolvedPictures = Path.GetFullPath(pictures) + Path.DirectorySeparatorChar;
            if (!resolvedCache.StartsWith(resolvedPictures, StringComparison.OrdinalIgnoreCase))
            {
                _logService.LogWarning("Cache path is outside the Pictures folder; open aborted.");
                return;
            }

            if (Directory.Exists(resolvedCache))
            {
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = resolvedCache,
                        UseShellExecute = true,
                        Verb = "open"
                    });
                }
                catch (Exception ex)
                {
                    _logService.LogError("Could not open the cache folder.", ex);
                }
            }
        });

        // Opens the folder that contains the persistent wallart.log file.
        OpenLogsCommand = new RelayCommand(_ =>
        {
            try
            {
                var logDir = Path.GetDirectoryName(_logService.LogFilePath);
                if (string.IsNullOrEmpty(logDir)) return;
                Directory.CreateDirectory(logDir);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = logDir,
                    UseShellExecute = true,
                    Verb = "open"
                });
            }
            catch (Exception ex)
            {
                _logService.LogError("Could not open the logs folder.", ex);
            }
        });

        // Saves the full persistent log (with stack traces) to the Desktop for sharing/debugging.
        SaveLogsCommand = new RelayCommand(_ =>
        {
            try
            {
                var desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
                var logFile = Path.Combine(desktop, $"WallArt_Logs_{DateTime.Now:yyyyMMdd_HHmmss}.txt");
                var content = File.Exists(_logService.LogFilePath)
                    ? File.ReadAllText(_logService.LogFilePath)
                    : string.Join(Environment.NewLine, _logService.Logs);
                File.WriteAllText(logFile, content);
                _logService.LogInfo($"Logs saved to Desktop: {Path.GetFileName(logFile)}");
            }
            catch (Exception ex)
            {
                _logService.LogError("Failed to save logs.", ex);
            }
        });
    }
}
