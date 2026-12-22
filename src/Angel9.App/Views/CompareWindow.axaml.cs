using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Angel9.App.ViewModels;
using Angel9.Formats.Compare;

namespace Angel9.App.Views;

/// <summary>Compare game versions: pick two (folders or snapshots), compare, browse what differs.</summary>
public partial class CompareWindow : Window
{
    public CompareWindow()
    {
        InitializeComponent();
        Closed += (_, _) => (DataContext as CompareViewModel)?.Dispose();
    }

    private CompareViewModel? ViewModel => DataContext as CompareViewModel;

    private async Task<string?> PickFolderAsync(string title)
    {
        IReadOnlyList<IStorageFolder> folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title });
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }

    private async Task<string?> PickSnapshotAsync(string title)
    {
        Directory.CreateDirectory(VersionSnapshot.DefaultFolder);
        IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(VersionSnapshot.DefaultFolder),
            FileTypeFilter = [new FilePickerFileType("Angel9 snapshot") { Patterns = ["*" + VersionSnapshot.Extension] }],
        });
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    private async void OnOldFolderClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } vm && await PickFolderAsync("The older game folder") is { } path)
        {
            vm.OldPath = path;
        }
    }

    private async void OnOldSnapshotClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } vm && await PickSnapshotAsync("A snapshot of the older version") is { } path)
        {
            vm.OldPath = path;
        }
    }

    private async void OnNewFolderClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } vm && await PickFolderAsync("The newer game folder") is { } path)
        {
            vm.NewPath = path;
        }
    }

    private async void OnNewSnapshotClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } vm && await PickSnapshotAsync("A snapshot of the newer version") is { } path)
        {
            vm.NewPath = path;
        }
    }

    private async void OnCompareClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } vm)
        {
            await vm.CompareAsync();
        }
    }

    private void OnStopClick(object? sender, RoutedEventArgs e) => ViewModel?.Stop();

    private async void OnSaveSnapshotClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }

        string folder = vm.NewPath.Trim();
        if (!Directory.Exists(folder))
        {
            folder = await PickFolderAsync("The game folder to save a snapshot of") ?? string.Empty;
            if (folder.Length == 0)
            {
                return;
            }
        }

        Directory.CreateDirectory(VersionSnapshot.DefaultFolder);
        IStorageFile? file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save a snapshot of " + folder,
            SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(VersionSnapshot.DefaultFolder),
            SuggestedFileName = $"{Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar))}-{DateTime.Now:yyyyMMdd-HHmm}{VersionSnapshot.Extension}",
            DefaultExtension = VersionSnapshot.Extension.TrimStart('.'),
            FileTypeChoices = [new FilePickerFileType("Angel9 snapshot") { Patterns = ["*" + VersionSnapshot.Extension] }],
            ShowOverwritePrompt = true,
        });
        if (file?.TryGetLocalPath() is { } path)
        {
            await vm.SaveSnapshotAsync(folder, path);
        }
    }

    private async void OnSaveReportClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }

        IStorageFile? file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save the differences as CSV",
            SuggestedFileName = $"angel9-diff-{DateTime.Now:yyyyMMdd-HHmm}.csv",
            DefaultExtension = "csv",
            FileTypeChoices = [new FilePickerFileType("CSV") { Patterns = ["*.csv"] }],
            ShowOverwritePrompt = true,
        });
        if (file?.TryGetLocalPath() is { } path)
        {
            await vm.SaveReportAsync(path);
        }
    }

    private async void OnShowEntryClick(object? sender, RoutedEventArgs e) => await ShowEntryAsync();

    private async void OnEntryDoubleTapped(object? sender, TappedEventArgs e) => await ShowEntryAsync();

    private async Task ShowEntryAsync()
    {
        if (ViewModel is { CanShowEntry: true } vm && await vm.ShowEntryAsync())
        {
            Owner?.Activate();
        }
    }
}
