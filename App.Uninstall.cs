using System.Windows;

namespace WallArt;

public partial class App
{
    /// <summary>
    /// Removes autostart registration, wallpaper cache and config, then tells the user.
    /// Kept separate from startup code so the uninstall path is easy to read and test.
    /// </summary>
    private void RunUninstall()
    {
        try
        {
            // Remove the old registry autostart entry if a previous version created one.
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true);
            key?.DeleteValue("WallArt", false);

            // Remove the Startup folder shortcut used by current versions.
            var startupFolderPath = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
            var shortcutPath = System.IO.Path.Combine(startupFolderPath, "WallArt.lnk");
            if (System.IO.File.Exists(shortcutPath))
            {
                System.IO.File.Delete(shortcutPath);
            }

            // Delete the downloaded/resized wallpaper cache.
            var pictures = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Wallpaper Art");
            if (System.IO.Directory.Exists(pictures))
                System.IO.Directory.Delete(pictures, true);

            // Delete config and logs stored under AppData.
            var appData = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WallArt");
            if (System.IO.Directory.Exists(appData))
                System.IO.Directory.Delete(appData, true);

            MessageBox.Show(
                "WallArt has been successfully uninstalled.\n\n• Autostart shortcut removed\n• Wallpaper cache cleared\n• Configuration and logs deleted",
                "WallArt Uninstalled",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Some items could not be removed:\n{ex.Message}",
                "WallArt Uninstall",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }
}
