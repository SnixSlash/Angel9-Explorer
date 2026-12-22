using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Angel9.App.Views;

/// <summary>The list of shortcuts, shown in a popup over the window (so over the 3D views too).</summary>
public partial class ShortcutsView : UserControl
{
    public ShortcutsView()
    {
        InitializeComponent();
    }

    /// <summary>Asks the window to close the overlay.</summary>
    public event EventHandler? CloseRequested;

    private void OnCloseClick(object? sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>Gives the overlay the keys, so Escape and F1 close it.</summary>
    public void FocusClose() => CloseShortcutsButton.Focus();
}
