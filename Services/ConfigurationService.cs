using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using WallArt.Models;

namespace WallArt.Services;

/// <summary>
/// Loads and saves WallArtConfig under %APPDATA%\WallArt\config.json.
/// Updates work on a cloned config and replace the file atomically, so a crash
/// during save cannot leave a half-written config behind.
/// </summary>
public class ConfigurationService : IConfigurationService
{
    // Reused across calls; MaxDepth keeps crafted config JSON from exhausting the stack.
    private static readonly JsonSerializerOptions ReadOptions = new() { MaxDepth = 8 };
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true, MaxDepth = 8 };

    private readonly string _configPath;
    private readonly ReaderWriterLockSlim _lock = new ReaderWriterLockSlim();
    private WallArtConfig _currentConfig;

    /// <inheritdoc />
    public string? ConfigLoadWarning { get; private set; }

    public WallArtConfig Current
    {
        get
        {
            _lock.EnterReadLock();
            try
            {
                return _currentConfig;
            }
            finally
            {
                _lock.ExitReadLock();
            }
        }
    }

    public ConfigurationService()
    {
        // Store config alongside logs in the roaming AppData folder for this user.
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var dir = Path.Combine(appData, "WallArt");
        Directory.CreateDirectory(dir);
        _configPath = Path.Combine(dir, "config.json");
        _currentConfig = LoadConfig();
    }

    private WallArtConfig LoadConfig()
    {
        if (!File.Exists(_configPath))
            return new WallArtConfig();

        try
        {
            // Reject oversized config files before reading into memory
            var fileInfo = new FileInfo(_configPath);
            if (fileInfo.Length > 5 * 1024 * 1024)
            {
                ConfigLoadWarning = "Config file exceeds 5 MB size limit — defaults applied.";
                return new WallArtConfig();
            }

            var json = File.ReadAllText(_configPath);
            // Bounded JSON depth prevents stack exhaustion from crafted configs
            var config = JsonSerializer.Deserialize<WallArtConfig>(json, ReadOptions);
            if (config != null)
            {
                config.Validate();
                return config;
            }

            ConfigLoadWarning = "Config file was empty or null — defaults applied.";
        }
        catch (Exception ex)
        {
            ConfigLoadWarning = $"Config could not be loaded ({ex.GetType().Name}: {ex.Message}). Defaults applied.";
        }

        return new WallArtConfig();
    }

    public void Update(Action<WallArtConfig> updateAction)
    {
        _lock.EnterWriteLock();
        try
        {
            // Deep-clone via JSON round-trip so the update lambda cannot mutate the live instance
            var json = JsonSerializer.Serialize(_currentConfig, WriteOptions);
            var newConfig = JsonSerializer.Deserialize<WallArtConfig>(json, ReadOptions) ?? new WallArtConfig();

            updateAction(newConfig);
            newConfig.Validate(); // clamp any values the caller may have set out of range

            var newJson = JsonSerializer.Serialize(newConfig, WriteOptions);

            // Atomic write: replace via temp file so a crash never leaves a corrupt config.json
            var tempPath = _configPath + ".tmp";
            File.WriteAllText(tempPath, newJson);
            File.Move(tempPath, _configPath, overwrite: true);

            _currentConfig = newConfig;
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }
}
