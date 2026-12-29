using System;
using System.ComponentModel;
using System.Drawing;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Forms;
using System.Windows.Input;
using WallArt.Models;
using WallArt.ViewModels;
using Application = System.Windows.Application;

namespace WallArt;

/// <summary>Maps TextOverlayPosition enum values to the labels shown in the corner dropdown.</summary>
public class TextOverlayPositionConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is TextOverlayPosition pos ? MainViewModel.GetTextPositionLabel(pos) : value?.ToString() ?? "";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => DependencyProperty.UnsetValue; // one-way only
}

/// <summary>Turns the stored interval number into a friendly label; -1 means midnight.</summary>
public class IntervalConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is int val)
            return val == -1 ? "Daily at Midnight" : $"{val} minutes";

        return value?.ToString() ?? "";
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => DependencyProperty.UnsetValue;
}

public partial class MainWindow : Window
{
    // Set when the user really wants to exit (close button / tray exit), not just hide to tray.
    public bool IsExplicitClose { get; set; } = false;

    private NotifyIcon? _notifyIcon;
    private readonly MainViewModel _viewModel;

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;

        // Tray icon created in code because WPF has no built-in NotifyIcon.
        using (var iconStream = Application.GetResourceStream(new Uri("pack://application:,,,/Wallart.ico"))!.Stream)
        {
            _notifyIcon = new NotifyIcon
            {
                Icon = new Icon(iconStream),
                Text = "WallArt",
                Visible = true
            };
        }

        _notifyIcon.DoubleClick += (_, _) => RestoreWindow();

        // Tray shortcuts for the common actions without opening the window.
        var contextMenu = new ContextMenuStrip();

        var changeItem = new ToolStripMenuItem("Change Wallpaper Now");
        changeItem.Click += (_, _) => _viewModel.ForceUpdateCommand.Execute(null);
        contextMenu.Items.Add(changeItem);

        var blacklistItem = new ToolStripMenuItem("Don't Show Current Artwork Again");
        blacklistItem.Click += (_, _) => _viewModel.BlacklistCurrentCommand.Execute(null);
        contextMenu.Items.Add(blacklistItem);

        var favoriteItem = new ToolStripMenuItem("Save Current to Favorites");
        favoriteItem.Click += (_, _) => _viewModel.SaveFavoriteCommand.Execute(null);
        contextMenu.Items.Add(favoriteItem);
        contextMenu.Items.Add(new ToolStripSeparator());

        var exitItem = new ToolStripMenuItem("Exit WallArt");
        exitItem.Click += (_, _) =>
        {
            IsExplicitClose = true;
            DisposeTrayIcon();
            Application.Current.Shutdown();
        };
        contextMenu.Items.Add(exitItem);
        _notifyIcon.ContextMenuStrip = contextMenu;

        // Only refresh debug timers while the window is visible; hiding to tray stops them.
        IsVisibleChanged += OnIsVisibleChanged;
        _viewModel.SetDebugTimerActive(IsVisible);
    }

    private void DisposeTrayIcon()
    {
        if (_notifyIcon == null) return;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _notifyIcon = null;
    }

    private void RestoreWindow()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            DragMove();
        }
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e)
    {
        ShrinkToTray();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        IsExplicitClose = true;
        DisposeTrayIcon();
        Application.Current.Shutdown();
    }

    private void ShrinkToTray()
    {
        Hide();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!IsExplicitClose)
        {
            // Closing the window normally just hides it; the daemon keeps running in the tray.
            e.Cancel = true;
            ShrinkToTray();
        }
        else
        {
            DisposeTrayIcon();
        }

        base.OnClosing(e);
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        _viewModel.SetDebugTimerActive(IsVisible);
    }

    protected override void OnClosed(EventArgs e)
    {
        IsVisibleChanged -= OnIsVisibleChanged;
        _viewModel.SetDebugTimerActive(false);
        base.OnClosed(e);
    }
}
