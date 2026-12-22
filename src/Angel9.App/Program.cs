using Avalonia;
using Angel9.Core.IO;

namespace Angel9.App;

internal static class Program
{
    // Don't touch Avalonia or anything that needs a SynchronizationContext before
    // BuildAvaloniaApp has run.
    [STAThread]
    public static void Main(string[] args)
    {
        // Carries the caches, name lists and recent files over from the Edge9 (or Rpf9) folder once.
        AppDataFolder.Prepare();
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    // Also used by the visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
