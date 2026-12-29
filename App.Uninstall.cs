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

            // Ask before deleting downloaded wallpapers, matching the installer uninstall flow.
            var pictures = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Wallpaper Art");
            var cacheDeleted = false;
            if (System.IO.Directory.Exists(pictures))
            {
                var answer = MessageBox.Show(
                    $"Do you want to delete your saved wallpapers in\n{pictures}?",
                    "WallArt Uninstall",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);
                if (answer == MessageBoxResult.Yes)
                {
                    System.IO.Directory.Delete(pictures, true);
                    cacheDeleted = true;
                }
            }

            // Delete config and logs stored under AppData.
            var appData = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WallArt");
            if (System.IO.Directory.Exists(appData))
                System.IO.Directory.Delete(appData, true);

            var cacheMessage = cacheDeleted ? "Wallpaper cache deleted" : "Wallpaper cache kept";
            MessageBox.Show(
                $"WallArt has been successfully uninstalled.\n\n• Autostart shortcut removed\n• {cacheMessage}\n• Configuration and logs deleted",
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
