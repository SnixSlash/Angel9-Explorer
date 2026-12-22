using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Angel9.Render.Gpu;
using Angel9.Render.Rendering;
using Angel9.Render.Scene;

namespace Angel9.App.Controls;

/// <summary>The app's one GPU device, opened in the background at start-up and shared by every view.</summary>
internal static class GpuServices
{
    private static readonly Lazy<Task<(GpuDevice? Device, string Problem)>> Shared = new(() => Task.Run(() =>
    {
        GpuDevice? device = GpuDevice.TryCreate(out string problem);
        return (device, problem);
    }));

    public static Task<(GpuDevice? Device, string Problem)> DeviceAsync => Shared.Value;

    /// <summary>Starts opening the device (about a second the first time) so the first model does not wait for it.</summary>
    public static void Warm() => _ = Shared.Value;
}

/// <summary>
/// A 3D view drawn by the GPU renderer on its own thread. Left-drag orbits (or looks, when
/// flying), right- or middle-drag pans, the wheel zooms (or sets the flying speed). WASD, Q and
/// E fly, Shift flies faster; F, Home or a double-click frames the scene again.
/// </summary>
public sealed class GpuViewport : Panel
{
    public static readonly StyledProperty<RenderSettings> SettingsProperty =
        AvaloniaProperty.Register<GpuViewport, RenderSettings>(nameof(Settings), RenderSettings.Default);

    public static readonly StyledProperty<bool> ContinuousProperty =
        AvaloniaProperty.Register<GpuViewport, bool>(nameof(Continuous));

    public static readonly DirectProperty<GpuViewport, FrameStats> StatsProperty =
        AvaloniaProperty.RegisterDirect<GpuViewport, FrameStats>(nameof(Stats), v => v.Stats);

    private readonly GpuHost _host = new();
    private readonly HashSet<Key> _keys = [];
    private GpuDevice? _device;
    private NativeWindow? _window;
    private RenderScene? _scene;
    private bool _frameScene;
    private Point _last;
    private Point _pressed;
    private bool _dragging, _panning;

    static GpuViewport()
    {
        FocusableProperty.OverrideDefaultValue<GpuViewport>(true);
        ClipToBoundsProperty.OverrideDefaultValue<GpuViewport>(true);
    }

    public GpuViewport()
    {
        // A background makes the panel hit-testable: the native window lets the mouse through to it.
        Background = Brushes.Transparent;
        Children.Add(_host);
        _host.WindowCreated += window =>
        {
            _window = window;
            Start();
        };
        _host.WindowDestroying += Stop;
    }

    public RenderSettings Settings
    {
        get => GetValue(SettingsProperty);
        set => SetValue(SettingsProperty, value);
    }

    /// <summary>Draw every frame (benchmark) rather than only on change.</summary>
    public bool Continuous
    {
        get => GetValue(ContinuousProperty);
        set => SetValue(ContinuousProperty, value);
    }

    public FrameStats Stats
    {
        get;
        private set => SetAndRaise(StatsProperty, ref field, value);
    } = FrameStats.Empty;

    /// <summary>The device's adapter, once it is open.</summary>
    public GpuAdapterInfo? Adapter => _device?.Info;

    /// <summary>Raised on the UI thread when the GPU cannot be used here; the owner shows the software renderer instead.</summary>
    public event EventHandler<string>? Failed;

    /// <summary>A left click (press and release without dragging), at a point in the control.</summary>
    public event EventHandler<Point>? Clicked;

    /// <summary>F, Home and double-clicks frame the whole scene; off for a world, which is too big to frame.</summary>
    public bool CanFrame { get; set; } = true;

    /// <summary>Device pixels per layout unit: the display's scaling times the interface size (see <see cref="DisplayScale"/>).</summary>
    public double RenderScaling => DisplayScale.Of(this);

    /// <summary>Raised on the render thread before each frame with the seconds since the last (see <see cref="RenderView.FrameStarting"/>).</summary>
    public event Action<double>? FrameStarting;

    /// <summary>Asks for a frame, from any thread.</summary>
    public void Invalidate() => View?.Invalidate();

    public RenderView? View { get; private set; }

    /// <summary>Shows a scene; with <paramref name="frame"/> the camera frames it.</summary>
    public void SetScene(RenderScene? scene, bool frame)
    {
        _scene = scene;
        _frameScene |= frame;
        if (View is { } view)
        {
            view.SetScene(scene, _frameScene);
            _frameScene = false;
        }
    }

    /// <summary>The camera, kept while the view is hidden and shown again.</summary>
    public CameraRig Camera { get; } = new();

    /// <summary>Frames the whole scene from the default angle.</summary>
    public void ResetView()
    {
        if (_scene is { } scene)
        {
            Camera.Frame(scene.Bounds());
            View?.Invalidate();
        }
    }

    protected override async void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        (GpuDevice? device, string problem) = await GpuServices.DeviceAsync;
        if (device is null || device.IsLost)
        {
            Failed?.Invoke(this, device?.LostReason ?? problem);
            return;
        }

        _device = device;
        Start();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (View is not { } view)
        {
            return;
        }

        if (change.Property == SettingsProperty)
        {
            view.Settings = Settings;
        }
        else if (change.Property == ContinuousProperty)
        {
            view.Continuous = Continuous;
        }
        else if (change.Property == BoundsProperty)
        {
            (int width, int height) = PixelSize();
            view.Resize(width, height);
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        PointerPoint point = e.GetCurrentPoint(this);
        if (e.ClickCount == 2 && point.Properties.IsLeftButtonPressed && CanFrame)
        {
            ResetView();
            e.Handled = true;
            return;
        }

        _last = _pressed = point.Position;
        _dragging = point.Properties.IsLeftButtonPressed;
        _panning = point.Properties.IsRightButtonPressed || point.Properties.IsMiddleButtonPressed;
        if (_dragging || _panning)
        {
            e.Pointer.Capture(this);
            e.Handled = true;
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (View is not { } view || (!_dragging && !_panning))
        {
            return;
        }

        Point position = e.GetPosition(this);
        Avalonia.Vector delta = position - _last;
        _last = position;
        if (_dragging)
        {
            view.Camera.Drag((float)delta.X, (float)delta.Y);
        }
        else
        {
            double height = Math.Max(1, Bounds.Height);
            view.Camera.Pan((float)(delta.X / height), (float)(delta.Y / height));
        }

        view.Invalidate();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        Point position = e.GetPosition(this);
        bool click = _dragging && e.InitialPressMouseButton == MouseButton.Left && Math.Abs(position.X - _pressed.X) < 4 && Math.Abs(position.Y - _pressed.Y) < 4;
        _dragging = _panning = false;
        e.Pointer.Capture(null);
        if (click)
        {
            Clicked?.Invoke(this, position);
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _dragging = _panning = false;
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        if (View is { } view)
        {
            view.Camera.Wheel((float)e.Delta.Y);
            view.Invalidate();
        }

        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key is Key.F or Key.Home && CanFrame)
        {
            ResetView();
            e.Handled = true;
            return;
        }

        if (IsMovementKey(e.Key))
        {
            _keys.Add(e.Key);
            UpdateMovement(e.KeyModifiers);
            e.Handled = true;
        }
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (_keys.Remove(e.Key) || e.Key is Key.LeftShift or Key.RightShift)
        {
            UpdateMovement(e.KeyModifiers);
            e.Handled = true;
        }
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        _keys.Clear();
        UpdateMovement(KeyModifiers.None);
    }

    private static bool IsMovementKey(Key key) => key is Key.W or Key.A or Key.S or Key.D or Key.Q or Key.E
        or Key.Up or Key.Down or Key.Left or Key.Right or Key.PageUp or Key.PageDown;

    private void UpdateMovement(KeyModifiers modifiers)
    {
        if (View is not { } view)
        {
            return;
        }

        float right = (Held(Key.D, Key.Right) ? 1 : 0) - (Held(Key.A, Key.Left) ? 1 : 0);
        float forward = (Held(Key.W, Key.Up) ? 1 : 0) - (Held(Key.S, Key.Down) ? 1 : 0);
        float up = (Held(Key.E, Key.PageUp) ? 1 : 0) - (Held(Key.Q, Key.PageDown) ? 1 : 0);
        view.Camera.SetMovement(new Vector3(right, forward, up), (modifiers & KeyModifiers.Shift) != 0);
        view.Invalidate();

        bool Held(Key a, Key b) => _keys.Contains(a) || _keys.Contains(b);
    }

    private (int Width, int Height) PixelSize()
    {
        double scaling = DisplayScale.Of(this);
        return (Math.Max(1, (int)Math.Round(Bounds.Width * scaling)), Math.Max(1, (int)Math.Round(Bounds.Height * scaling)));
    }

    private void Start()
    {
        if (View is not null || _device is null || _window is not { } window)
        {
            return;
        }

        try
        {
            (int width, int height) = PixelSize();
            var view = new RenderView(_device, window, width, height, Camera) { Settings = Settings, Continuous = Continuous };
            view.StatsUpdated += stats => Dispatcher.UIThread.Post(() => Stats = stats);
            view.FrameStarting += seconds => FrameStarting?.Invoke(seconds);
            view.Failed += message => Dispatcher.UIThread.Post(() =>
            {
                Stop();
                Failed?.Invoke(this, message);
            });
            View = view;
            view.SetScene(_scene, _frameScene);
            _frameScene = false;
        }
        catch (InvalidOperationException ex)
        {
            Failed?.Invoke(this, ex.Message);
        }
    }

    private void Stop()
    {
        View?.Dispose();
        View = null;
        _window = null;
    }
}
