using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Angel9.App.ViewModels;

namespace Angel9.App.Views;

/// <summary>Export a map area: closes with true once the user asks to queue it.</summary>
public partial class ExportAreaWindow : Window
{
    public ExportAreaWindow()
    {
        InitializeComponent();
    }

    private ExportAreaViewModel? ViewModel => DataContext as ExportAreaViewModel;

    private void OnUseShownClick(object? sender, RoutedEventArgs e) => ViewModel?.UseShown();

    private void OnUseSelectionClick(object? sender, RoutedEventArgs e) => ViewModel?.UseSelection();

    private async void OnBrowseClick(object? sender, RoutedEventArgs e)
    {
        IReadOnlyList<IStorageFolder> folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Export the area into" });
        if (ViewModel is { } vm && folders.Count > 0 && folders[0].TryGetLocalPath() is { } path)
        {
            vm.Output = path;
        }
    }

    private void OnQueueClick(object? sender, RoutedEventArgs e) => Close(true);

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close(false);
}
