using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Angel9.App.ViewModels;
using Angel9.App.Views;

namespace Angel9.App;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Opening the GPU takes about a second the first time; start now so the first model doesn't wait.
            Controls.GpuServices.Warm();
            var viewModel = new MainViewModel();

            // Paths on the command line open at startup ("Open with", drag onto the exe); folders open their archives.
            string[] args = desktop.Args ?? [];
            if (args.Any(File.Exists))
            {
                viewModel.OpenFiles(args.Where(File.Exists));
            }

            foreach (string folder in args.Where(Directory.Exists))
            {
                viewModel.OpenFolder(folder);
            }

            desktop.MainWindow = new MainWindow { DataContext = viewModel };

            // Name lists load in the background; anything shown before then is renamed when they arrive.
            _ = viewModel.LoadNamesAsync();
        }

        base.OnFrameworkInitializationCompleted();
    }
}
