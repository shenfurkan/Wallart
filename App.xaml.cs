using System.Net.Http;
using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using WallArt.Services;
using WallArt.Services.Providers;
using WallArt.ViewModels;

namespace WallArt;

public partial class App : Application
{
    private readonly ServiceProvider _serviceProvider;

    public App()
    {
        // Last line of defence for UI-thread crashes: write both to the persistent
        // log file and to the small crash_log.txt fallback in AppData.
        DispatcherUnhandledException += (_, e) =>
        {
            try
            {
                _serviceProvider?.GetService<ILogService>()?.LogError("Unhandled UI exception.", e.Exception);
            }
            catch
            {
                // Ignore logger failures here; the fallback file below still runs.
            }

            try
            {
                var appData = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WallArt");
                System.IO.Directory.CreateDirectory(appData);

                var exText = e.Exception.ToString();
                if (exText.Length > 8000) exText = exText[..8000] + "\n[truncated]";
                var entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}]\n{exText}\n---\n";
                System.IO.File.AppendAllText(
                    System.IO.Path.Combine(appData, "crash_log.txt"), entry);
            }
            catch
            {
                // Best effort only; never throw from an unhandled exception handler.
            }

            e.Handled = true;
        };

        // Dependency injection container for the small set of app services.
        var services = new ServiceCollection();

        services.AddSingleton<IConfigurationService, ConfigurationService>();
        services.AddSingleton<ILogService, LogService>();
        services.AddSingleton<IWallpaperManager, WallpaperManager>();
        services.AddSingleton<IImageProcessingService, ImageProcessingService>();

        // HTTP pipeline: shared client with a real browser UA, short timeout and HTTPS-only handler.
        services.AddTransient<HttpsEnforcingHandler>();

        services.AddHttpClient("Default", client =>
        {
            // A standard browser UA avoids some public APIs rejecting custom client tokens.
            client.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/110.0.0.0 Safari/537.36");
            client.Timeout = TimeSpan.FromSeconds(20);
            // Hard cap for buffered responses; streaming downloads have their own limit.
            client.MaxResponseContentBufferSize = 50L * 1024 * 1024;
        })
        .AddHttpMessageHandler<HttpsEnforcingHandler>();

        services.AddSingleton(sp => sp.GetRequiredService<IHttpClientFactory>().CreateClient("Default"));

        // Separate client for update downloads: installers are larger and can take longer than API calls.
        services.AddHttpClient("Updates", client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/110.0.0.0 Safari/537.36");
            client.Timeout = TimeSpan.FromMinutes(5);
            client.MaxResponseContentBufferSize = 200L * 1024 * 1024;
        })
        .AddHttpMessageHandler<HttpsEnforcingHandler>();

        services.AddSingleton(sp => new UpdateService(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("Updates"),
            sp.GetRequiredService<ILogService>()));

        // Museum providers. Order here does not affect selection; the orchestrator shuffles them.
        services.AddTransient<IArtProvider, ArtInstituteOfChicagoProvider>();
        services.AddTransient<IArtProvider, ClevelandMuseumOfArtProvider>();
        services.AddTransient<IArtProvider, MetropolitanMuseumOfArtProvider>();
        services.AddTransient<IArtProvider, VictoriaAndAlbertMuseumProvider>();

        services.AddSingleton<ArtProviderOrchestrator>();

        // ViewModel/window are singletons so background work and UI share the same state.
        services.AddSingleton<MainViewModel>();
        services.AddSingleton<MainWindow>();

        _serviceProvider = services.BuildServiceProvider();
    }
}
