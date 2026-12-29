# WallArt

![WallArt](Images/header.png)

> A Windows desktop wallpaper daemon that automatically fetches and displays fine art from world class museum collections.

WallArt runs quietly in the background and updates your desktop wallpaper on a customizable schedule, fetching high quality artworks from public museum APIs. Each image is processed to fit your screen perfectly and is accompanied by details including the title, artist, and source institution.

## Features

- **Automatic Wallpaper Updates** Fetches a new artwork at a configurable interval (default: every 60 minutes).
- **Multiple Museum Sources** Aggregates artwork from four major public collections:
  - 🏛️ Art Institute of Chicago
  - 🏛️ Metropolitan Museum of Art (New York)
  - 🏛️ Cleveland Museum of Art
  - 🏛️ Victoria and Albert Museum (London)
- **Smart Image Processing** Resizes and crops artwork to your primary display's resolution using high-quality GDI+ resampling; intelligently letterboxes unusual aspect ratios with a black background.
- **Typography Overlay** Renders artwork metadata (title, artist, and source) directly onto the wallpaper using the Google Sans font (configurable position and scale).
- **Instant Refresh** Skip any artwork immediately with a single click.
- **Provider Customization** Enable or disable individual museum sources via the Settings tab.
- **Local Cache Management** Downloaded images are saved to `Pictures\Wallpaper Art` for offline browsing; includes a configurable cache size limit (default: 50 images).
- **Windows Autostart** launch WallArt silently at login.
- **System Tray Integration** Minimizes perfectly to the system tray, running unobtrusively in the background without cluttering the taskbar.
- **Optional Text Overlay** Toggle artwork metadata (title, artist, source) on or off directly from the Dashboard. Changes apply to the next wallpaper fetch.
- **Horizontal Image Priority** Optionally filter out portrait oriented artworks so only landscape images are set as your wallpaper
- **Automatic Updates** Checks GitHub Releases at startup and once a day; newer installers download and install in the background, then WallArt restarts in the tray
- **Screen-Aware Sizing** Wallpapers are rendered at the primary display's resolution and aspect ratio instead of always being upscaled to 4K
- **Quality-First Selection** Prefers museum highlights, curated/on-view works, named and dated artists, relevance-ranked pages and higher-resolution images
- **Visual Filtering & Duplicate Avoidance** Skips decorative objects, low-resolution images, colourless prints, white-paper scans, extreme aspect ratios and perceptually identical repeats (dHash)
- **Blacklist & Favorites** Hide the current artwork from all future updates or save it to `Pictures\Wallpaper Art\Favorites`; favorites are kept when the cache is cleaned
- **Vivid Color Preference** Optional setting that skips very dark, flat or muted results so brighter, more colorful artwork is preferred
- **Multi-Monitor Rendering** Renders the artwork separately for each display's own resolution instead of stretching the primary image
- **Resilient Fetching** A museum API that fails repeatedly cools down for 10 minutes instead of stalling every update

---

## Screenshots
### Preferences
![Preferences](Images/preferences.png)

### Example Wallpaper
![Example Wallpaper](Images/wallpaper.png)

### System Tray
![System Tray](Images/systemtray.png)

## Architecture

WallArt follows the **MVVM (Model View ViewModel)** architectural pattern to ensure a clean separation of concerns and maintainability.

- **Models**: Defines the core data structures, such as `ArtworkResult` and application configuration `WallArtConfig`.
- **Views**: The user interface built with WPF (`MainWindow.xaml`).
- **ViewModels**: Handles presentation logic and UI state (`MainViewModel`).
- **Services**: Encapsulates core application logic and external integrations:
  - **Art Providers**: Implements the `IArtProvider` interface to fetch artworks from various museum APIs.
  - **Image Processing**: Handles resizing, cropping, and rendering typography onto images (`ImageProcessingService`).
  - **Configuration**: Manages application settings and user preferences (`ConfigurationService`)

### Install (Recommended)

1. Open [Releases](https://github.com/shenfurkan/Wallart/releases) and download `WallArt_v*_Setup.exe`.
2. Run the installer. No administrator rights are required.
3. The application starts automatically and keeps running in the system tray. Each release also contains the standalone `WallArt.exe` if you prefer a portable setup.

## Uninstallation

Use **Add or Remove Programs** (or the uninstall shortcut in the Start menu). You can also run the following command from the application directory:

```powershell
WallArt.exe --uninstall
```

This removes the autostart shortcut, local configuration and logs. The installer asks whether to keep or delete the image cache.

## Development

```powershell
# Run the self-contained test suite
dotnet run --project tests/WallArt.Tests/WallArt.Tests.csproj -c Release

# Build a local release exe
dotnet publish WallArt.csproj -c Release -r win-x64 --self-contained true -o publish
```

## License

WallArt is released under the [MIT License](LICENSE).

## Data & Privacy

WallArt interacts exclusively with public museum APIs. No personal data is collected or transmitted. Downloaded images are stored locally in your `Pictures\Wallpaper Art` directory.
