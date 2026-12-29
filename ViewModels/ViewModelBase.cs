using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;

namespace WallArt.ViewModels;

/// <summary>Base class for view models that expose INotifyPropertyChanged to WPF bindings.</summary>
public abstract class ViewModelBase : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        void Raise() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

        // Background updates can touch bound properties; WPF expects notifications on the UI thread.
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished) return;
            try
            {
                dispatcher.BeginInvoke(Raise);
            }
            catch
            {
                // Window is already closing; nothing left to update.
            }
            return;
        }

        Raise();
    }
}
