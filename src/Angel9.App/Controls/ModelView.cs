using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Angel9.Formats.Models;

namespace Angel9.App.Controls;

/// <summary>
/// The software fallback for <see cref="ModelViewport"/>, used when there is no usable GPU.
/// Shows a <see cref="Model"/> drawn by <see cref="ModelRenderer"/>. Left-drag orbits,
/// right- or middle-drag pans, the wheel zooms, a double-click frames the model again.
/// Frames are drawn in the background; while one is drawing, only the newest request waits.
/// </summary>
public sealed class ModelView : Control
{
    public static readonly StyledProperty<Model?> ModelProperty =
        AvaloniaProperty.Register<ModelView, Model?>(nameof(Model));

    public static readonly StyledProperty<bool> TexturedProperty =
        AvaloniaProperty.Register<ModelView, bool>(nameof(Textured), defaultValue: true);

    public static readonly StyledProperty<bool> WireframeProperty =
        AvaloniaProperty.Register<ModelView, bool>(nameof(Wireframe));

    private const int MaxPixels = 2560 * 1600;

    /// <summary>Textures are drawn from the largest mip level no bigger than this.</summary>
    private const long MaxTexturePixels = 1024 * 1024;

    private (Model Source, Model Decoded)? _decoded;
    private OrbitCamera? _camera;
    private WriteableBitmap? _bitmap;
    private bool _rendering;
    private bool _pending;
    private Point _last;
    private bool _orbiting;
    private bool _panning;

    static ModelView()
    {
        FocusableProperty.OverrideDefaultValue<ModelView>(true);
        ClipToBoundsProperty.OverrideDefaultValue<ModelView>(true);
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

    /// <summary>Frames the whole model from the default angle.</summary>
    public void ResetView()
    {
        _camera = Model is { } model ? OrbitCamera.Frame(model) : null;
        RequestRender();
    }

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        context.FillRectangle(new SolidColorBrush(Color.FromRgb(ModelRenderer.Background.R, ModelRenderer.Background.G, ModelRenderer.Background.B)), bounds);
        if (_bitmap is not null && Model is not null)
        {
            context.DrawImage(_bitmap, new Rect(_bitmap.Size), bounds);
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ModelProperty)
        {
            // Another level of the same drawable keeps the view, so levels can be compared.
            if (_camera is not null && change.OldValue is Model old && change.NewValue is Model now && old.Name == now.Name)
            {
                RequestRender();
            }
            else
            {
                ResetView();
            }
        }
        else if (change.Property == TexturedProperty || change.Property == WireframeProperty || change.Property == BoundsProperty)
        {
            RequestRender();
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        PointerPoint point = e.GetCurrentPoint(this);
        if (e.ClickCount == 2 && point.Properties.IsLeftButtonPressed)
        {
            ResetView();
            e.Handled = true;
            return;
        }

        _last = point.Position;
        _orbiting = point.Properties.IsLeftButtonPressed;
        _panning = point.Properties.IsRightButtonPressed || point.Properties.IsMiddleButtonPressed;
        if (_orbiting || _panning)
        {
            e.Pointer.Capture(this);
            e.Handled = true;
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_camera is null || (!_orbiting && !_panning))
        {
            return;
        }

        Point position = e.GetPosition(this);
        Vector delta = position - _last;
        _last = position;
        _camera = _orbiting
            ? _camera.Orbit((float)(-delta.X * 0.01), (float)(delta.Y * 0.01))
            : _camera.Pan((float)(delta.X / Math.Max(1, Bounds.Height)), (float)(delta.Y / Math.Max(1, Bounds.Height)));
        RequestRender();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        _orbiting = _panning = false;
        e.Pointer.Capture(null);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _orbiting = _panning = false;
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        if (_camera is not null)
        {
            _camera = _camera.Zoom(MathF.Pow(0.87f, (float)e.Delta.Y));
            RequestRender();
        }

        e.Handled = true;
    }

    private async void RequestRender()
    {
        if (_rendering)
        {
            _pending = true;
            return;
        }

        if (Model is not { } model || _camera is not { } camera || Bounds.Width < 1 || Bounds.Height < 1)
        {
            _bitmap = null;
            InvalidateVisual();
            return;
        }

        double scaling = DisplayScale.Of(this);
        int width = Math.Max(1, (int)(Bounds.Width * scaling));
        int height = Math.Max(1, (int)(Bounds.Height * scaling));
        if ((long)width * height > MaxPixels)
        {
            double shrink = Math.Sqrt(MaxPixels / ((double)width * height));
            width = Math.Max(1, (int)(width * shrink));
            height = Math.Max(1, (int)(height * shrink));
        }

        var style = new RenderStyle(Textured, Wireframe);
        Model? decoded = _decoded is { } cached && ReferenceEquals(cached.Source, model) ? cached.Decoded : null;
        _rendering = true;
        try
        {
            // Models arrive with their textures found but not decoded (the GPU renderer uploads
            // them as stored); this renderer needs RGBA, decoded once per model.
            (byte[] rgba, Model drawn) = await Task.Run(() =>
            {
                Model withImages = decoded ?? model.WithImages(MaxTexturePixels);
                return (ModelRenderer.Render(withImages, camera, width, height, style), withImages);
            });
            _decoded = (model, drawn);
            if (ReferenceEquals(model, Model))
            {
                _bitmap = ToBitmap(rgba, width, height);
                InvalidateVisual();
            }
        }
        finally
        {
            _rendering = false;
        }

        if (_pending)
        {
            _pending = false;
            Dispatcher.UIThread.Post(RequestRender, DispatcherPriority.Background);
        }
    }

    private static WriteableBitmap ToBitmap(byte[] rgba, int width, int height)
    {
        GCHandle pin = GCHandle.Alloc(rgba, GCHandleType.Pinned);
        try
        {
            return new WriteableBitmap(PixelFormat.Rgba8888, AlphaFormat.Opaque, pin.AddrOfPinnedObject(), new PixelSize(width, height), new Vector(96, 96), width * 4);
        }
        finally
        {
            pin.Free();
        }
    }
}
