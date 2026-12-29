using System.Diagnostics;
using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using WallArt.Services;
using WallArt.ViewModels;

namespace WallArt;

public partial class App
{
    private static Mutex? _singleInstanceMutex;
    private CancellationTokenSource? _wakeListenerCts;
    private Task? _wakeListenerTask;

    private async void Application_Startup(object sender, StartupEventArgs e)
    {
        // Uninstall is handled before the single-instance check so it also works while
        // another copy of WallArt is already running in the tray.
        if (e.Args.Contains("--uninstall"))
        {
            RunUninstall();
            Shutdown();
            return;
        }

        // Only one background copy should exist; launch args just wake the running one.
        bool createdNew;
        _singleInstanceMutex = new Mutex(true, "Global\\WallArtDaemonSingleInstance", out createdNew);

        if (!createdNew)
        {
            try
            {
                using var wakeUpEvent = new EventWaitHandle(false, EventResetMode.AutoReset, "Global\\WallArtWakeUpEvent");
                wakeUpEvent.Set();
            }
            catch
            {
                // If the event cannot be opened, exiting is still the right move.
            }

            Environment.Exit(0);
            return;
        }

        // Primary instance listens for wake-up signals from later launches.
        _wakeListenerCts = new CancellationTokenSource();
        var wakeToken = _wakeListenerCts.Token;
        _wakeListenerTask = Task.Run(() =>
        {
            using var wakeUpEvent = new EventWaitHandle(false, EventResetMode.AutoReset, "Global\\WallArtWakeUpEvent");
            WaitHandle[] handles = [wakeUpEvent, wakeToken.WaitHandle];
            while (!wakeToken.IsCancellationRequested)
            {
                if (WaitHandle.WaitAny(handles) != 0) break;

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (wakeToken.IsCancellationRequested) return;
                    var mainViewModel = _serviceProvider.GetRequiredService<MainViewModel>();
                    mainViewModel.RestoreCommand.Execute(null);
                }));
            }
        });

        var logService = _serviceProvider.GetRequiredService<ILogService>();
        logService.LogInfo($"Startup arguments: {(e.Args.Length == 0 ? "(none)" : string.Join(" ", e.Args))}");

        if (e.Args.Contains("--autostart"))
        {
            // Explorer sometimes needs a moment to create the taskbar/tray area at login.
            await Task.Delay(4000);
        }

        // Background work should never compete with foreground apps for CPU priority.
        using (var currentProcess = Process.GetCurrentProcess())
        {
            currentProcess.PriorityClass = ProcessPriorityClass.BelowNormal;
        }

        var mainViewModel = _serviceProvider.GetRequiredService<MainViewModel>();

        // Resolve the window explicitly so the tray icon exists even when starting hidden.
        var mainWindow = _serviceProvider.GetRequiredService<MainWindow>();
        MainWindow = mainWindow;

        if (!e.Args.Contains("--autostart"))
        {
            mainViewModel.RestoreCommand.Execute(null);
        }
    }

    private void Application_Exit(object sender, ExitEventArgs e)
    {
        // Stop the wake listener before disposing the container it uses.
        _wakeListenerCts?.Cancel();
        try
        {
            _wakeListenerTask?.Wait(TimeSpan.FromMilliseconds(500));
        }
        catch
        {
            // Shutdown should continue even if the listener does not stop in time.
        }

        _wakeListenerCts?.Dispose();
        _serviceProvider.Dispose();
    }
}
