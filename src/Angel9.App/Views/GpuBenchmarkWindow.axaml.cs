using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Angel9.App.Controls;
using Angel9.Render.Rendering;
using Angel9.Render.Scene;

namespace Angel9.App.Views;

/// <summary>
/// Draws a synthetic city of 20,000 instances (about 15 million triangles at full detail)
/// continuously, with a frame-rate readout, to measure the GPU renderer and try the fly camera.
/// </summary>
public partial class GpuBenchmarkWindow : Window
{
    private RenderScene? _scene;

    public GpuBenchmarkWindow()
    {
        InitializeComponent();
        Viewport.Settings = CurrentSettings();
        Viewport.PropertyChanged += (_, e) =>
        {
            if (e.Property == GpuViewport.StatsProperty)
            {
                FrameStats stats = Viewport.Stats;
                StatsText.Text = $"{Viewport.Adapter} · {stats.Width} × {stats.Height}, 4× MSAA · {stats.Summary}";
            }
        };
        Viewport.Failed += (_, reason) => StatsText.Text = $"The GPU renderer cannot run here: {reason}";
        Opened += async (_, _) =>
        {
            var options = new BenchmarkScene.Options();
            (RenderScene scene, long triangles) = await Task.Run(() => BenchmarkScene.Create(options));
            _scene = scene;
            SceneText.Text = $"Synthetic scene: {options.Instances:N0} instances of {options.Archetypes} archetypes, {triangles / 1e6:0.0} million triangles at full detail.";
            Viewport.Camera.PlaceFly(BenchmarkScene.StartCamera(scene));
            Viewport.SetScene(scene, frame: false);
            Viewport.Focus();
        };
        Closed += (_, _) => Viewport.SetScene(null, frame: false);
    }

    private RenderSettings CurrentSettings() => RenderSettings.Default with
    {
        VSync = VSyncBox.IsChecked == true,
        Lod = LodBox.IsChecked == true ? LodPolicy.Default : LodPolicy.Highest,
        Textured = TexturesBox.IsChecked == true,
        Wireframe = WireframeBox.IsChecked == true,
        MemoryBudget = 2L << 30,
    };

    private void OnSettingChanged(object? sender, RoutedEventArgs e)
    {
        if (Viewport is not null)
        {
            Viewport.Settings = CurrentSettings();
        }
    }

    private void OnResetClick(object? sender, RoutedEventArgs e)
    {
        if (_scene is { } scene)
        {
            Viewport.Camera.PlaceFly(BenchmarkScene.StartCamera(scene));
            Viewport.View?.Invalidate();
            Viewport.Focus();
        }
    }
}
