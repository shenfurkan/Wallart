using System;

namespace WallArt.ViewModels;

// Read-only values for the Debug & Logs tab. The timer only ticks while the
// window is actually visible, so hiding to the tray leaves the CPU alone.
public partial class MainViewModel
{
    public string DebugNextRun => _scheduler != null
        ? _scheduler.NextRunTime.ToString("yyyy-MM-dd HH:mm:ss")
        : "Not Scheduled";

    public string DebugAppUptime => (DateTime.Now - _processStartTime).ToString(@"dd\.hh\:mm\:ss");

    public string DebugMemory => $"{GC.GetTotalMemory(false) / 1024 / 1024} MB";

    public string DebugStatus => IsUpdating
        ? "Fetching Artwork..."
        : (IsPaused ? "Paused" : "Idle (Waiting)");

    private void OnDebugTimerTick(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(DebugNextRun));
        OnPropertyChanged(nameof(DebugAppUptime));
        OnPropertyChanged(nameof(DebugMemory));
    }

    /// <summary>Starts or stops the 1-second debug refresh timer. Safe to call repeatedly.</summary>
    public void SetDebugTimerActive(bool active)
    {
        if (_disposed) return;

        if (active)
        {
            if (!_debugTimer.IsEnabled)
                _debugTimer.Start();
        }
        else
        {
            _debugTimer.Stop();
        }
    }
}
