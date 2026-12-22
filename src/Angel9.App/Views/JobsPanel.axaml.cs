using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Angel9.App.ViewModels;

namespace Angel9.App.Views;

/// <summary>The export jobs: shown from the status bar's Jobs button and the Export menu.</summary>
public partial class JobsPanel : UserControl
{
    public JobsPanel()
    {
        InitializeComponent();
        JobRowViewModel.Reveal ??= RevealAsync;
    }

    private static async Task RevealAsync(string path)
    {
        if (TopLevel.GetTopLevel(Avalonia.Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop ? desktop.MainWindow : null) is not { } top)
        {
            return;
        }

        if (Directory.Exists(path))
        {
            await top.Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(path));
        }
        else if (File.Exists(path))
        {
            await top.Launcher.LaunchFileInfoAsync(new FileInfo(path));
        }
    }

    private async void OnClearFinishedClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is JobsViewModel jobs)
        {
            await jobs.ClearFinishedAsync();
        }
    }

    private async void OnJobsFolderClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is JobsViewModel jobs)
        {
            Directory.CreateDirectory(jobs.Root);
            await RevealAsync(jobs.Root);
        }
    }
}
