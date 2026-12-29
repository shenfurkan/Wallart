using System;
using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using WallArt.Models;
using WallArt.Services;
using WallArt.Services.Providers;

namespace WallArt.ViewModels;

/// <summary>
/// Main window state and wallpaper update pipeline. The class is split by concern:
/// - MainViewModel.cs: lifecycle, scheduler wiring and update flow
/// - MainViewModel.Settings.cs: persisted preferences and provider toggles
/// - MainViewModel.Commands.cs: button/tray commands
/// - MainViewModel.Debug.cs: debug readouts and the visibility-aware refresh timer
/// </summary>
public partial class MainViewModel : ViewModelBase, IDisposable
{
    private readonly IConfigurationService _configService;
    private readonly ILogService _logService;
    private readonly ArtProviderOrchestrator _orchestrator;
    private readonly IImageProcessingService _imageService;
    private readonly IWallpaperManager _wallpaperManager;
    private SmartScheduler _scheduler;
    private CancellationTokenSource? _cts;
    private readonly DispatcherTimer _debugTimer;
    private readonly DateTime _processStartTime;

    // 0 means idle, 1 means an update is running. Interlocked keeps it safe across threads.
    private int _updating;
    private bool _disposed;

    /// <summary>Live log lines for the Debug &amp; Logs tab.</summary>
    public ObservableCollection<string> Logs => _logService.Logs;

    private bool _isUpdating;
    public bool IsUpdating
    {
        get => _isUpdating;
        set
        {
            _isUpdating = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DebugStatus));
        }
    }

    public MainViewModel(
        IConfigurationService configService,
        ILogService logService,
        ArtProviderOrchestrator orchestrator,
        IImageProcessingService imageService,
        IWallpaperManager wallpaperManager)
    {
        _configService = configService;
        _logService = logService;
        _orchestrator = orchestrator;
        _imageService = imageService;
        _wallpaperManager = wallpaperManager;

        // Cache the process start time once instead of creating a Process object on every debug tick.
        using (var currentProcess = System.Diagnostics.Process.GetCurrentProcess())
        {
            _processStartTime = currentProcess.StartTime;
        }

        // Load recent artworks once; new ones are inserted at the top while the app runs.
        History = new ObservableCollection<ArtworkResult>(_configService.Current.History);
        while (History.Count > WallArtConfig.MaxHistoryEntries)
            History.RemoveAt(History.Count - 1);

        ActiveArtwork = _configService.Current.ActiveArtwork;

        InitializeCommands();

        // Keep the startup shortcut in sync with the persisted preference.
        _wallpaperManager.SetAutostart(_configService.Current.AutostartEnabled);

        _logService.LogInfo("WallArt starting up.");
        _logService.LogInfo($"Log file: {_logService.LogFilePath}");
        _logService.LogInfo($"Runtime: {RuntimeInformation.FrameworkDescription} | OS: {RuntimeInformation.OSDescription}");
        _logService.LogInfo($"Settings: interval={UpdateInterval}, paused={IsPaused}, overlay={ShowTextOverlay}, horizontalOnly={PreferHorizontalImages}, cacheLimit={_configService.Current.CacheBounds}");

        // Surface any config load warning (for example, a corrupted config reset to defaults).
        if (_configService.ConfigLoadWarning is { } warning)
            _logService.LogWarning(warning);

        var initialInterval = UpdateInterval == -1 ? TimeSpan.FromTicks(-1) : TimeSpan.FromMinutes(UpdateInterval);
        _scheduler = new SmartScheduler(UpdateWallpaperAsync, initialInterval, _logService);
        if (!IsPaused)
        {
            _scheduler.Start();
        }

        // The timer is created here but only runs while the window is visible (see SetDebugTimerActive).
        _debugTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _debugTimer.Tick += OnDebugTimerTick;

        // If the app was closed longer than the configured interval, catch up on launch.
        bool isOverdue;
        if (UpdateInterval == -1)
        {
            isOverdue = _configService.Current.LastUpdateTime.Date < DateTime.Now.Date
                        && _configService.Current.LastUpdateTime != DateTime.MinValue;
        }
        else
        {
            var sinceLastUpdate = DateTime.Now - _configService.Current.LastUpdateTime;
            isOverdue = sinceLastUpdate.TotalMinutes >= UpdateInterval;
        }

        if (isOverdue && !IsPaused)
        {
            _logService.LogInfo("Last update is overdue; fetching a new artwork now.");
            _ = UpdateWallpaperAsync();
        }

        _logService.LogInfo("WallArt initialized.");
    }

    private void UpdateHistoryUi(ArtworkResult artwork)
    {
        void Apply()
        {
            History.Insert(0, artwork);
            while (History.Count > WallArtConfig.MaxHistoryEntries)
                History.RemoveAt(History.Count - 1);
        }

        // ObservableCollection must be changed on the UI thread, but updates run in the background.
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            if (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
                dispatcher.BeginInvoke(Apply);
        }
        else
        {
            Apply();
        }
    }

    /// <summary>
    /// Runs one full update: fetch metadata + image, process it, set the wallpaper and save config.
    /// Only one run can be active at a time; extra triggers return immediately.
    /// </summary>
    private async Task UpdateWallpaperAsync()
    {
        if (Interlocked.CompareExchange(ref _updating, 1, 0) != 0) return;
        IsUpdating = true;

        using var cts = new CancellationTokenSource();
        _cts = cts;

        try
        {
            _logService.LogInfo("Starting background update...");
            var result = await _orchestrator.GetNextArtworkAsync(cts.Token);
            var metadata = result.Metadata;
            var bytes = result.ImageBytes;

            if (metadata != null && bytes != null)
            {
                var showText = ShowTextOverlay;

                // Resizing/drawing/encoding is CPU-heavy; keep it off the UI thread.
                var path = await Task.Run(
                    () => _imageService.ProcessAndSaveArtworkAsync(bytes, metadata, cts.Token, showText),
                    cts.Token);
                cts.Token.ThrowIfCancellationRequested();
                _wallpaperManager.SetWallpaper(path);

                _configService.Update(c =>
                {
                    c.ActiveArtwork = metadata;
                    c.History.Insert(0, metadata);
                    if (c.History.Count > WallArtConfig.MaxHistoryEntries)
                    {
                        c.History.RemoveRange(
                            WallArtConfig.MaxHistoryEntries,
                            c.History.Count - WallArtConfig.MaxHistoryEntries);
                    }
                    c.LastUpdateTime = DateTime.Now;
                });

                UpdateHistoryUi(metadata);
                ActiveArtwork = metadata;
                _wallpaperManager.ManageCache();
                _logService.LogInfo($"Update successful: {metadata.Title} ({metadata.ProviderName}).");
            }
            else
            {
                _logService.LogWarning("Update failed; checking local cache for a fallback image.");
                var fallbackInfo = _wallpaperManager.GetFallbackImagePath();
                if (fallbackInfo != null)
                {
                    _wallpaperManager.SetWallpaper(fallbackInfo);
                    _logService.LogInfo($"Applied fallback wallpaper: {fallbackInfo}");
                }
                else
                {
                    _logService.LogWarning("No local cache available for fallback.");
                }

                _scheduler?.ScheduleTemporaryRetry(TimeSpan.FromMinutes(5));
            }
        }
        catch (OperationCanceledException)
        {
            _logService.LogInfo("Update cancelled.");
        }
        catch (Exception ex)
        {
            _logService.LogError("Error during update.", ex);
        }
        finally
        {
            _cts = null;
            IsUpdating = false;
            Interlocked.Exchange(ref _updating, 0);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _logService.LogInfo("WallArt shutting down.");
        _debugTimer.Tick -= OnDebugTimerTick;
        _debugTimer.Stop();
        _cts?.Cancel();
        _scheduler?.Dispose();
        GC.SuppressFinalize(this);
    }
}
