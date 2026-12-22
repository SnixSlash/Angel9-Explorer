using Avalonia;
using Avalonia.Controls;
using Angel9.Formats.Models;
using Angel9.Render.Rendering;
using Angel9.Render.Scene;

namespace Angel9.App.Controls;

/// <summary>
/// The Model tab's view: the GPU renderer when there is a usable GPU, otherwise the software
/// renderer (<see cref="ModelView"/>), which also takes over if the GPU is lost. Set
/// <c>ANGEL9_RENDERER=software</c> to choose the software renderer.
/// </summary>
public sealed class ModelViewport : Panel
{
    public static readonly StyledProperty<Model?> ModelProperty =
        AvaloniaProperty.Register<ModelViewport, Model?>(nameof(Model));

    public static readonly StyledProperty<bool> TexturedProperty =
        AvaloniaProperty.Register<ModelViewport, bool>(nameof(Textured), defaultValue: true);

    public static readonly StyledProperty<bool> WireframeProperty =
        AvaloniaProperty.Register<ModelViewport, bool>(nameof(Wireframe));

    public static readonly StyledProperty<bool> GridProperty =
        AvaloniaProperty.Register<ModelViewport, bool>(nameof(Grid), defaultValue: true);

    public static readonly StyledProperty<bool> SmoothProperty =
        AvaloniaProperty.Register<ModelViewport, bool>(nameof(Smooth), defaultValue: true);

    public static readonly DirectProperty<ModelViewport, string> StatusProperty =
        AvaloniaProperty.RegisterDirect<ModelViewport, string>(nameof(Status), v => v.Status);

    public static readonly DirectProperty<ModelViewport, bool> UsesGpuProperty =
        AvaloniaProperty.RegisterDirect<ModelViewport, bool>(nameof(UsesGpu), v => v.UsesGpu);

    public static readonly StyledProperty<AnimationPlayer?> PlayerProperty =
        AvaloniaProperty.Register<ModelViewport, AnimationPlayer?>(nameof(Player));

    public static readonly StyledProperty<LineVertex[]?> HighlightLinesProperty =
        AvaloniaProperty.Register<ModelViewport, LineVertex[]?>(nameof(HighlightLines));

    // The scene the GPU view draws, to put highlight lines into.
    private RenderScene? _scene;

    /// <summary>
    /// A click (not a drag) in the GPU view, as a ray from the camera through the point clicked,
    /// in the model's space: what was clicked can then be found on the CPU.
    /// </summary>
    public event EventHandler<(System.Numerics.Vector3 Origin, System.Numerics.Vector3 Direction)>? RayClicked;

    /// <summary>Lines drawn over the model (a picked polygon's outline, say); null for none.</summary>
    public LineVertex[]? HighlightLines
    {
        get => GetValue(HighlightLinesProperty);
        set => SetValue(HighlightLinesProperty, value);
    }

    private GpuViewport? _gpu;
    private ModelView? _software;
    private int _version;
    private string _softwareReason = string.Empty;

    // Read on the render thread: swapped whole, never changed in place.
    private volatile ModelAnimator? _animator;

    public ModelViewport()
    {
        _gpu = new GpuViewport { Settings = CurrentSettings() };
        _gpu.Failed += (_, reason) => UseSoftware(reason);
        _gpu.FrameStarting += seconds => _animator?.OnFrame(seconds);
        _gpu.Clicked += OnGpuClicked;
        _gpu.PropertyChanged += (_, e) =>
        {
            if (e.Property == GpuViewport.StatsProperty)
            {
                UpdateStatus();
            }
        };
        Children.Add(_gpu);
        UsesGpu = true;
        Status = "Starting the GPU renderer…";
    }

    public Model? Model
    {
        get => GetValue(ModelProperty);
        set => SetValue(ModelProperty, value);
    }

    public bool Textured
    {
        get => GetValue(TexturedProperty);
        set => SetValue(TexturedProperty, value);
    }

    public bool Wireframe
    {
        get => GetValue(WireframeProperty);
        set => SetValue(WireframeProperty, value);
    }

    /// <summary>A ground grid under the model (GPU renderer only).</summary>
    public bool Grid
    {
        get => GetValue(GridProperty);
        set => SetValue(GridProperty, value);
    }

    /// <summary>Smooth shading from vertex normals; off shades each face flat (GPU renderer only).</summary>
    public bool Smooth
    {
        get => GetValue(SmoothProperty);
        set => SetValue(SmoothProperty, value);
    }

    /// <summary>Which renderer draws, and what the last frames cost.</summary>
    public string Status
    {
        get;
        private set => SetAndRaise(StatusProperty, ref field, value);
    } = string.Empty;

    public bool UsesGpu
    {
        get;
        private set => SetAndRaise(UsesGpuProperty, ref field, value);
    }

    /// <summary>
    /// What the view plays on the model's skeleton: a clip, the time, the bones overlay. The GPU
    /// view only; the software renderer shows the model at rest.
    /// </summary>
    public AnimationPlayer? Player
    {
        get => GetValue(PlayerProperty);
        set => SetValue(PlayerProperty, value);
    }

    /// <summary>Frames the whole model from the default angle.</summary>
    public void ResetView()
    {
        _gpu?.ResetView();
        _software?.ResetView();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == PlayerProperty)
        {
            if (change.OldValue is AnimationPlayer old)
            {
                old.Changed -= OnPlayerChanged;
            }

            if (change.NewValue is AnimationPlayer player)
            {
                player.Changed += OnPlayerChanged;
            }

            ShowOnGpu(Model, Model);
        }
        else if (change.Property == ModelProperty)
        {
            if (_software is { } software)
            {
                software.Model = Model;
            }
            else
            {
                ShowOnGpu(change.OldValue as Model, change.NewValue as Model);
            }
        }
        else if (change.Property == HighlightLinesProperty)
        {
            ShowHighlight();
        }
        else if (change.Property == TexturedProperty || change.Property == WireframeProperty || change.Property == GridProperty || change.Property == SmoothProperty)
        {
            if (_gpu is { } gpu)
            {
                gpu.Settings = CurrentSettings();
            }

            if (_software is { } software)
            {
                software.Textured = Textured;
                software.Wireframe = Wireframe;
            }
        }
    }

    private RenderSettings CurrentSettings() => RenderSettings.Default with { Textured = Textured, Wireframe = Wireframe, Grid = Grid, SmoothNormals = Smooth };

    private async void ShowOnGpu(Model? old, Model? model)
    {
        int version = ++_version;
        if (model is null)
        {
            _animator = null;
            _scene = null;
            _gpu?.SetScene(null, frame: false);
            return;
        }

        // Another level of the same drawable keeps the view, so levels can be compared.
        bool keepView = old is not null && old.Name == model.Name;
        AnimationPlayer? player = Player;
        (RenderScene scene, ModelAnimator? animator) = await Task.Run(() =>
        {
            MeshData mesh = ModelMeshes.Build(model);
            RenderScene built = RenderScene.ForModel(model, mesh);
            return (built, model.Skeleton is not null && player is not null ? new ModelAnimator(built, 0, model, mesh, player) : null);
        });
        if (version == _version)
        {
            _animator = animator;
            _scene = scene;
            ShowHighlight();
            _gpu?.SetScene(scene, frame: !keepView);
            UpdateContinuous();
        }
    }

    private void ShowHighlight()
    {
        if (_scene is { } scene && _animator is null)
        {
            scene.Lines = HighlightLines ?? [];
            _gpu?.Invalidate();
        }
    }

    private void OnGpuClicked(object? sender, Point point)
    {
        if (_gpu is not { } gpu || RayClicked is null || gpu.Bounds.Width <= 0 || gpu.Bounds.Height <= 0)
        {
            return;
        }

        float aspect = (float)(gpu.Bounds.Width / gpu.Bounds.Height);
        CameraView view = gpu.Camera.View(aspect);
        RayClicked.Invoke(this, CameraRay(view, (float)(point.X / gpu.Bounds.Width), (float)(point.Y / gpu.Bounds.Height)));
    }

    /// <summary>The ray through a point of the view, given as fractions of its width and height from the top left.</summary>
    public static (System.Numerics.Vector3 Origin, System.Numerics.Vector3 Direction) CameraRay(CameraView view, float x, float y)
    {
        // Row-vector view matrix: its first two columns are the camera's right and up.
        var right = new System.Numerics.Vector3(view.View.M11, view.View.M21, view.View.M31);
        var up = new System.Numerics.Vector3(view.View.M12, view.View.M22, view.View.M32);
        float tan = MathF.Tan(view.FieldOfView / 2);
        float ndcX = (2 * x) - 1;
        float ndcY = 1 - (2 * y);
        System.Numerics.Vector3 direction = view.Forward + (right * (ndcX * tan * view.Aspect)) + (up * (ndcY * tan));
        return (view.Eye, System.Numerics.Vector3.Normalize(direction));
    }

    // Any thread: draw again; while playing, every frame.
    private void OnPlayerChanged()
    {
        _gpu?.Invalidate();
        Avalonia.Threading.Dispatcher.UIThread.Post(UpdateContinuous);
    }

    private void UpdateContinuous()
    {
        if (_gpu is { } gpu)
        {
            gpu.Continuous = _animator is not null && Player is { IsPlaying: true };
            gpu.Invalidate();
        }
    }

    private void UseSoftware(string reason)
    {
        if (_software is not null)
        {
            return;
        }

        if (_gpu is { } gpu)
        {
            Children.Remove(gpu);
            _gpu = null;
            _animator = null;
        }

        _softwareReason = reason;
        _software = new ModelView { Model = Model, Textured = Textured, Wireframe = Wireframe };
        Children.Add(_software);
        UsesGpu = false;
        UpdateStatus();
    }

    private void UpdateStatus()
    {
        if (_gpu is { } gpu)
        {
            FrameStats stats = gpu.Stats;
            Status = stats.Width == 0 ? "Starting the GPU renderer…" : $"GPU: {gpu.Adapter} · {stats.Summary}";
        }
        else
        {
            Status = $"Software renderer. {_softwareReason}";
        }
    }
}
