using System;
using System.Collections.Generic;
using System.Linq;

namespace WallArt.Models;

/// <summary>Corner of the wallpaper where the artwork info text is drawn.</summary>
public enum TextOverlayPosition
{
    TopRight,
    TopLeft,
    BottomRight,
    BottomLeft
}

/// <summary>
/// Everything the app persists between runs: schedule, UI preferences,
/// provider switches, recent history and the currently active artwork.
/// </summary>
public class WallArtConfig
{
    // How many recent artworks we remember. This doubles as the repeat-avoidance window.
    public const int MaxHistoryEntries = 100;

    // -1 is a special value: update once a day at midnight.
    public int UpdateIntervalMinutes { get; set; } = 60;
    public DateTime LastUpdateTime { get; set; } = DateTime.MinValue;
    public bool AutostartEnabled { get; set; } = true;
    public int CacheBounds { get; set; } = 50;
    public bool IsPaused { get; set; } = false;
    public ArtworkResult? ActiveArtwork { get; set; }

    public bool ShowTextOverlay { get; set; } = true;
    public bool PreferHorizontalImages { get; set; } = true;
    public bool PreferVividColors { get; set; } = false;
    public TextOverlayPosition TextPosition { get; set; } = TextOverlayPosition.TopRight;

    public List<string> BlacklistedArtworkIds { get; set; } = new();
    public Dictionary<string, bool> ProviderToggles { get; set; } = new();
    public List<ArtworkResult> History { get; set; } = new();

    /// <summary>
    /// Clamps values to sane bounds after deserialization, so a hand-edited or
    /// partially corrupted config cannot crash the app or create huge files.
    /// </summary>
    public void Validate()
    {
        int[] allowedIntervals = { 60, 360, 1440, -1 };
        if (!allowedIntervals.Contains(UpdateIntervalMinutes))
            UpdateIntervalMinutes = 60;

        CacheBounds = Math.Clamp(CacheBounds, 0, 1000);

        BlacklistedArtworkIds ??= new();
        ProviderToggles ??= new();
        History ??= new();

        // Keep the config file bounded even if someone manually pastes a huge history.
        if (History.Count > MaxHistoryEntries)
            History = History.Take(MaxHistoryEntries).ToList();
    }
}
