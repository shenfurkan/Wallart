using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace WallArt.ViewModels;

/// <summary>Base class for view models that expose INotifyPropertyChanged to WPF bindings.</summary>
public abstract class ViewModelBase : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
