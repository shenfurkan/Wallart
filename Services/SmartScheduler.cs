using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace WallArt.Services;

/// <summary>
/// Runs the wallpaper update callback on a schedule without polling in the background.
/// It waits on a semaphore until either the next run time arrives or something changes
/// the schedule (interval change, manual refresh, retry, wake from sleep).
/// </summary>
public class SmartScheduler : IDisposable
{
    private readonly Func<Task> _action;
    private readonly ILogService _logService;

    // Guards schedule state because Start/Stop/Update and system events can come from different threads.
    private readonly object _gate = new();

    // Used to wake the waiting loop early when the schedule changes. Count starts at zero.
    private readonly SemaphoreSlim _wake = new(0);

    // The configured delay between runs. TimeSpan.FromTicks(-1) is our marker for "daily at midnight".
    private TimeSpan _interval;

    private DateTime _nextRunTime;
    private CancellationTokenSource? _cts;
    private bool _disposed;

    public DateTime NextRunTime
    {
        get
        {
            lock (_gate) return _nextRunTime;
        }
    }

    public SmartScheduler(Func<Task> action, TimeSpan interval, ILogService logService)
    {
        _action = action;
        _interval = interval;
        _logService = logService;

        // Sleep/wake and clock changes are handled by re-checking the schedule instead of a timer.
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.TimeChanged += OnTimeChanged;
    }

    private static DateTime CalculateNextRun(DateTime fromTime, TimeSpan interval)
    {
        // -1 ticks is a special marker in the config for "daily at midnight".
        if (interval == TimeSpan.FromTicks(-1))
        {
            return fromTime.Date.AddDays(1);
        }

        return fromTime.Add(interval);
    }

    /// <summary>
    /// Starts the background loop. Calling this while already running is a no-op.
    /// Starting again after Stop creates a fresh cancellation source and next run time.
    /// </summary>
    public void Start()
    {
        CancellationTokenSource cts;
        lock (_gate)
        {
            if (_disposed || _cts != null) return;

            _nextRunTime = CalculateNextRun(DateTime.Now, _interval);
            cts = new CancellationTokenSource();
            _cts = cts;
            _ = Task.Run(() => RunLoopAsync(cts));
        }

        _logService.LogInfo($"Scheduler started. Expected next run: {NextRunTime:HH:mm:ss}");
    }

    /// <summary>
    /// Stops the current loop. The loop's own cancellation source is disposed when it exits.
    /// </summary>
    public void Stop()
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            cts = _cts;
            _cts = null;
        }

        cts?.Cancel();
    }

    public void UpdateInterval(TimeSpan newInterval)
    {
        DateTime next;
        lock (_gate)
        {
            _interval = newInterval;
            _nextRunTime = CalculateNextRun(DateTime.Now, _interval);
            next = _nextRunTime;
        }

        _logService.LogInfo($"Interval updated. Next run pushed to: {next:HH:mm:ss}");
        WakeLoop();
    }

    public void ManualTriggerFired()
    {
        DateTime next;
        lock (_gate)
        {
            // A manual refresh resets the timer so the background job does not fire right after it.
            _nextRunTime = CalculateNextRun(DateTime.Now, _interval);
            next = _nextRunTime;
        }

        _logService.LogInfo($"Manual trigger run. Next background run pushed into the future: {next:HH:mm:ss}");
        WakeLoop();
    }

    public void ScheduleTemporaryRetry(TimeSpan delay)
    {
        DateTime retry;
        lock (_gate)
        {
            // Retries only make sense while the scheduler is actually running.
            if (_cts == null) return;

            var retryTime = DateTime.Now.Add(delay);
            if (retryTime >= _nextRunTime) return;

            _nextRunTime = retryTime;
            retry = retryTime;
        }

        _logService.LogInfo($"Scheduled temporary retry for: {retry:HH:mm:ss}");
        WakeLoop();
    }

    private async Task RunLoopAsync(CancellationTokenSource cts)
    {
        var token = cts.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                DateTime next;
                bool due;
                lock (_gate)
                {
                    var now = DateTime.Now;
                    due = now >= _nextRunTime;

                    // Move the next run forward before executing so a slow update cannot double-fire.
                    if (due)
                    {
                        _nextRunTime = CalculateNextRun(now, _interval);
                    }

                    next = _nextRunTime;
                }

                if (due)
                {
                    if (token.IsCancellationRequested) break;

                    _logService.LogInfo("Scheduled time reached. Executing...");
                    try
                    {
                        await _action();
                    }
                    catch (Exception ex)
                    {
                        _logService.LogError("Background execution failed.", ex);
                    }

                    // Re-check the schedule after the run; a retry may have been requested meanwhile.
                    continue;
                }

                var delay = next - DateTime.Now;
                if (delay < TimeSpan.Zero) delay = TimeSpan.Zero;

                try
                {
                    // Wait returns early if WakeLoop() is called; timeout means the scheduled time arrived.
                    // If the timeout is reached we simply loop and execute the action.
                    await _wake.WaitAsync(delay, token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        finally
        {
            cts.Dispose();
        }
    }

    // Wakes the waiting loop so it re-reads the schedule. Safe to call from any thread.
    private void WakeLoop()
    {
        try
        {
            _wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // There is already a pending wake-up; another one is not needed.
        }
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode != PowerModes.Resume) return;

        _logService.LogInfo("System wake detected. Resolving missed background scheduling...");
        EvaluateMisfire();
    }

    private void OnTimeChanged(object? sender, EventArgs e)
    {
        _logService.LogInfo("System time change detected. Re-evaluating schedule...");
        EvaluateMisfire();
    }

    private void EvaluateMisfire()
    {
        var now = DateTime.Now;
        DateTime next;
        lock (_gate)
        {
            if (_disposed || _cts == null) return;
            if (now < _nextRunTime) return;

            // Missed one or more runs while asleep. Fire once and re-anchor the next run from now,
            // so we do not build up a queue of overdue updates.
            _nextRunTime = CalculateNextRun(now, _interval);
            next = _nextRunTime;
        }

        _logService.LogInfo($"Detected a missed interval during sleep/downtime. Firing precisely once to catch up, next run {next:HH:mm:ss}.");
        WakeLoop();

        _ = Task.Run(async () =>
        {
            try
            {
                await _action();
            }
            catch (Exception ex)
            {
                _logService.LogError("Misfire execution failed.", ex);
            }
        });
    }

    public void Dispose()
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            cts = _cts;
            _cts = null;
        }

        cts?.Cancel();
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.TimeChanged -= OnTimeChanged;
    }
}
