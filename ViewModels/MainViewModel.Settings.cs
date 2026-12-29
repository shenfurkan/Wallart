using System;
using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using WallArt.Models;

namespace WallArt.ViewModels;

// Bound settings properties. Each setter writes through to WallArtConfig immediately,
// so the UI and config file stay in sync without a separate "Save" button.
public partial class MainViewModel
{
    public bool IsPaused
    {
        get => _configService.Current.IsPaused;
        set
        {
            if (_configService.Current.IsPaused != value)
            {
                _configService.Update(c => c.IsPaused = value);
                OnPropertyChanged();
                OnPropertyChanged(nameof(DebugStatus));

                // Pausing stops the scheduler loop; resuming starts a fresh one.
                if (value) _scheduler.Stop();
                else _scheduler.Start();

                _logService.LogInfo(value ? "Background fetching paused." : "Background fetching resumed.");
            }
        }
    }

    public int UpdateInterval
    {
        get => _configService.Current.UpdateIntervalMinutes;
        set
        {
            if (_configService.Current.UpdateIntervalMinutes != value)
            {
                _configService.Update(c => c.UpdateIntervalMinutes = value);
                OnPropertyChanged();

                // -1 is the config marker for "daily at midnight"; other values are minutes.
                var newInterval = value == -1 ? TimeSpan.FromTicks(-1) : TimeSpan.FromMinutes(value);
                _scheduler?.UpdateInterval(newInterval);

                // Changing the schedule is an explicit user action, so fetch one now as well,
                // unless background fetching is paused.
                if (!IsPaused)
                    _ = UpdateWallpaperAsync();
            }
        }
    }

    // Values offered in the interval dropdown; -1 is rendered as "Daily at Midnight".
    public ObservableCollection<int> AvailableIntervals { get; } = new(new[] { 60, 360, 1440, -1 });

    // Live list for the History tab, newest first.
    public ObservableCollection<ArtworkResult> History { get; }

    // Provider checkboxes map directly to names used by the provider implementations.
    public bool UseArtInstituteOfChicago
    {
        get => GetProviderToggle("Art Institute of Chicago");
        set => SetProviderToggle("Art Institute of Chicago", value);
    }

    public bool UseClevelandMuseum
    {
        get => GetProviderToggle("Cleveland Museum of Art");
        set => SetProviderToggle("Cleveland Museum of Art", value);
    }

    public bool UseMetropolitanMuseum
    {
        get => GetProviderToggle("Metropolitan Museum of Art");
        set => SetProviderToggle("Metropolitan Museum of Art", value);
    }

    public bool UseVictoriaAndAlbert
    {
        get => GetProviderToggle("Victoria and Albert Museum");
        set => SetProviderToggle("Victoria and Albert Museum", value);
    }

    public bool ShowTextOverlay
    {
        get => _configService.Current.ShowTextOverlay;
        set
        {
            if (_configService.Current.ShowTextOverlay != value)
            {
                _configService.Update(c => c.ShowTextOverlay = value);
                OnPropertyChanged();
            }
        }
    }

    public bool PreferHorizontalImages
    {
        get => _configService.Current.PreferHorizontalImages;
        set
        {
            if (_configService.Current.PreferHorizontalImages != value)
            {
                _configService.Update(c => c.PreferHorizontalImages = value);
                OnPropertyChanged();
            }
        }
    }

    public bool PreferVividColors
    {
        get => _configService.Current.PreferVividColors;
        set
        {
            if (_configService.Current.PreferVividColors != value)
            {
                _configService.Update(c => c.PreferVividColors = value);
                OnPropertyChanged();
            }
        }
    }

    // All four corners the user can choose from for the overlay text.
    public ObservableCollection<TextOverlayPosition> AvailableTextPositions { get; } =
        new(new[]
        {
            TextOverlayPosition.TopRight,
            TextOverlayPosition.TopLeft,
            TextOverlayPosition.BottomRight,
            TextOverlayPosition.BottomLeft
        });

    public TextOverlayPosition TextPosition
    {
        get => _configService.Current.TextPosition;
        set
        {
            if (_configService.Current.TextPosition != value)
            {
                _configService.Update(c => c.TextPosition = value);
                OnPropertyChanged();
            }
        }
    }

    // Human-readable label shown in the ComboBox.
    public static string GetTextPositionLabel(TextOverlayPosition pos) => pos switch
    {
        TextOverlayPosition.TopRight => "Top Right (default)",
        TextOverlayPosition.TopLeft => "Top Left",
        TextOverlayPosition.BottomRight => "Bottom Right",
        TextOverlayPosition.BottomLeft => "Bottom Left",
        _ => pos.ToString()
    };

    private bool GetProviderToggle(string name)
    {
        // Missing entries default to enabled, matching a fresh config.
        return !_configService.Current.ProviderToggles.TryGetValue(name, out var isEnabled) || isEnabled;
    }

    private void SetProviderToggle(string name, bool value, [CallerMemberName] string? propertyName = null)
    {
        _configService.Update(c => c.ProviderToggles[name] = value);
        OnPropertyChanged(propertyName);
    }

    private ArtworkResult? _activeArtwork;
    public ArtworkResult? ActiveArtwork
    {
        get => _activeArtwork;
        set
        {
            _activeArtwork = value;
            OnPropertyChanged();
            // Enable/disable the blacklist and favorite commands for the new artwork.
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        }
    }
}
