using Avalonia.Controls;
using Avalonia.Interactivity;
using Angel9.App.ViewModels;

namespace Angel9.App.Views;

/// <summary>Settings (Ctrl+,): export formats, the layout, name lists and the data folders.</summary>
public partial class SettingsWindow : Window
{
    public SettingsWindow()
    {
        InitializeComponent();
        Opened += (_, _) => CloseSettingsButton.Focus();
    }

    private SettingsViewModel? ViewModel => DataContext as SettingsViewModel;

    private MainWindow? Main => Owner as MainWindow;

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();

    private void OnResetLayoutClick(object? sender, RoutedEventArgs e) => ViewModel?.ResetLayout();

    private async void OnAddNamesClick(object? sender, RoutedEventArgs e)
    {
        if (Main is { } main)
        {
            await main.AddNameListsAsync();
        }
    }

    private async void OnOpenNamesClick(object? sender, RoutedEventArgs e)
    {
        if (Main is { } main && ViewModel?.NamesFolder is { } folder)
        {
            await main.RevealFolderAsync(folder);
        }
    }

    private async void OnOpenDataClick(object? sender, RoutedEventArgs e)
    {
        if (Main is { } main && ViewModel is { } settings)
        {
            await main.RevealFolderAsync(settings.DataFolder);
        }
    }
}
