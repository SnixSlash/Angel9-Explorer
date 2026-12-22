using System.Reflection;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Angel9.Core.IO;

namespace Angel9.App.Views;

public partial class AboutWindow : Window
{
    public AboutWindow()
    {
        InitializeComponent();
        VersionText.Text = $"Version {Version}";
        DataFolderText.Text = AppDataFolder.Root;
        Opened += (_, _) => CloseButton.Focus();
    }

    /// <summary>The version from Directory.Build.props, without any build metadata after a '+'.</summary>
    public static string Version
    {
        get
        {
            string? informational = typeof(AboutWindow).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            return informational?.Split('+')[0] ?? typeof(AboutWindow).Assembly.GetName().Version?.ToString(3) ?? "unknown";
        }
    }

    private async void OnOpenDataFolderClick(object? sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(AppDataFolder.Root);
        await Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(AppDataFolder.Root));
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
