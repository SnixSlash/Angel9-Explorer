using System.Numerics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Angel9.Formats.World;
using Angel9.Render.World;

namespace Angel9.App.Controls;

/// <summary>Where the 3D camera is and which way it looks, for the map's marker.</summary>
public readonly record struct MapCameraMarker(double X, double Y, double Yaw);

/// <summary>
/// The 2D map: placements drawn top-down by <see cref="MapRaster"/> in the background, at the
/// screen's own resolution. Panning and zooming move the last image at once and draw a new one
/// as soon as the previous is done, so the map follows the mouse smoothly at any zoom.
/// Selection, search hits and the 3D camera are drawn over it as vectors. Drag to pan, wheel
/// to zoom about the pointer, click to select, double-click to fly there in 3D, Home for the
/// whole map, arrows and +/− from the keyboard.
/// </summary>
public sealed class MapCanvas : Control
{
    public static readonly StyledProperty<MapRaster?> RasterProperty =
        AvaloniaProperty.Register<MapCanvas, MapRaster?>(nameof(Raster));

    public static readonly StyledProperty<MapStyle> MapStyleProperty =
        AvaloniaProperty.Register<MapCanvas, MapStyle>(nameof(MapStyle));

    public static readonly StyledProperty<MapLayers> LayersProperty =
        AvaloniaProperty.Register<MapCanvas, MapLayers>(nameof(Layers), MapLayers.All & ~MapLayers.MapFiles);

    /// <summary>The open water, painted under the placements when <see cref="MapLayers.Water"/> is on.</summary>
    public static readonly StyledProperty<Angel9.Formats.World.WaterMap?> WaterProperty =
        AvaloniaProperty.Register<MapCanvas, Angel9.Formats.World.WaterMap?>(nameof(Water));

    /// <summary>The game's height map, shading the land when <see cref="MapLayers.Relief"/> is on.</summary>
    public static readonly StyledProperty<Angel9.Formats.World.HeightMap?> ReliefProperty =
        AvaloniaProperty.Register<MapCanvas, Angel9.Formats.World.HeightMap?>(nameof(Relief));

    public static readonly StyledProperty<IReadOnlyList<Vector2>?> SelectionOutlineProperty =
        AvaloniaProperty.Register<MapCanvas, IReadOnlyList<Vector2>?>(nameof(SelectionOutline));

    public static readonly StyledProperty<Vector2?> SelectionPointProperty =
        AvaloniaProperty.Register<MapCanvas, Vector2?>(nameof(SelectionPoint));

    public static readonly StyledProperty<IReadOnlyList<Vector2>?> HitsProperty =
        AvaloniaProperty.Register<MapCanvas, IReadOnlyList<Vector2>?>(nameof(Hits));

    public static readonly StyledProperty<MapCameraMarker?> CameraMarkerProperty =
        AvaloniaProperty.Register<MapCanvas, MapCameraMarker?>(nameof(CameraMarker));

    public static readonly StyledProperty<IMapRasterOverlay?> OverlayProperty =
        AvaloniaProperty.Register<MapCanvas, IMapRasterOverlay?>(nameof(Overlay));

    private static readonly IBrush BackgroundBrush = new SolidColorBrush(Color.FromUInt32(MapRaster.Background));
    private static readonly IPen SelectionPen = new Pen(new SolidColorBrush(Color.FromRgb(255, 140, 26)), 2);
    private static readonly IBrush SelectionFill = new SolidColorBrush(Color.FromArgb(60, 255, 140, 26));
    private static readonly IBrush HitBrush = new SolidColorBrush(Color.FromRgb(64, 220, 255));
    private static readonly IPen HitPen = new Pen(Brushes.White, 1);
    private static readonly IBrush CameraBrush = new SolidColorBrush(Color.FromRgb(255, 90, 90));
    private static readonly IPen CameraPen = new Pen(Brushes.White, 1.5);
    private static readonly IBrush ScaleBrush = new SolidColorBrush(Color.FromArgb(220, 230, 230, 235));
    private static readonly IPen ScalePen = new Pen(new SolidColorBrush(Color.FromArgb(220, 230, 230, 235)), 2);

    private MapView _view;
    private bool _hasView;
    private WriteableBitmap? _bitmap;
    private MapView _bitmapView;
    private uint[] _pixels = [];
    private bool _rendering;
    private bool _pending;
    private Point _last;
    private Point _pressed;
    private bool _dragging;
    private bool _moved;

    // Until the user moves the map, it keeps showing the whole map as its size settles.
    private bool _autoFit = true;

    static MapCanvas()
    {
        FocusableProperty.OverrideDefaultValue<MapCanvas>(true);
        ClipToBoundsProperty.OverrideDefaultValue<MapCanvas>(true);
        AffectsRender<MapCanvas>(SelectionOutlineProperty, SelectionPointProperty, HitsProperty, CameraMarkerProperty);
    }

    public MapRaster? Raster
    {
        get => GetValue(RasterProperty);
        set => SetValue(RasterProperty, value);
    }

    public MapStyle MapStyle
    {
        get => GetValue(MapStyleProperty);
        set => SetValue(MapStyleProperty, value);
    }

    public MapLayers Layers
    {
        get => GetValue(LayersProperty);
        set => SetValue(LayersProperty, value);
    }

    public Angel9.Formats.World.WaterMap? Water
    {
        get => GetValue(WaterProperty);
        set => SetValue(WaterProperty, value);
    }

    public Angel9.Formats.World.HeightMap? Relief
    {
        get => GetValue(ReliefProperty);
        set => SetValue(ReliefProperty, value);
    }

    /// <summary>The selected placement's footprint (world corners), outlined.</summary>
    public IReadOnlyList<Vector2>? SelectionOutline
    {
        get => GetValue(SelectionOutlineProperty);
        set => SetValue(SelectionOutlineProperty, value);
    }

    /// <summary>The selected placement's position, marked.</summary>
    public Vector2? SelectionPoint
    {
        get => GetValue(SelectionPointProperty);
        set => SetValue(SelectionPointProperty, value);
    }

    /// <summary>Search hits (world points), marked.</summary>
    public IReadOnlyList<Vector2>? Hits
    {
        get => GetValue(HitsProperty);
        set => SetValue(HitsProperty, value);
    }

    /// <summary>Where the 3D camera is, if it has been used.</summary>
    public MapCameraMarker? CameraMarker
    {
        get => GetValue(CameraMarkerProperty);
        set => SetValue(CameraMarkerProperty, value);
    }

    /// <summary>Drawn over the placements in the background (collision, navmeshes, paths); null for none.</summary>
    public IMapRasterOverlay? Overlay
    {
        get => GetValue(OverlayProperty);
        set => SetValue(OverlayProperty, value);
    }

    /// <summary>Reads a batch's props for drawing and picking them one by one (thread-safe).</summary>
    public Func<int, PropInstance[]>? ReadBatch { get; set; }

    /// <summary>What the map shows now, in device pixels.</summary>
    public MapView View => _view;

    /// <summary>A click picked something, or nothing (null).</summary>
    public event EventHandler<WorldPlacement?>? PlacementClicked;

    /// <summary>A double-click asks to fly to a world point.</summary>
    public event EventHandler<Vector2>? FlyRequested;

    /// <summary>The pointer moved over a world point, or left the map (null).</summary>
    public event EventHandler<Vector2?>? PointerWorldChanged;

    /// <summary>The view moved or zoomed.</summary>
    public event EventHandler? ViewChanged;

    /// <summary>Shows the whole map.</summary>
    public void ShowAll()
    {
        if (Raster is not { } raster)
        {
            return;
        }

        (Vector2 min, Vector2 max) = raster.Extent;
        (int width, int height) = PixelSize();
        SetView(MapView.Fit(min, max, width, height));
    }

    /// <summary>Centres the map on a world point, at <paramref name="metresPerPixel"/> if given.</summary>
    public void CenterOn(double x, double y, double? metresPerPixel = null)
    {
        _autoFit = false;
        (int width, int height) = PixelSize();
        MapView view = _hasView ? _view : new MapView(x, y, 2, width, height);
        SetView(view with
        {
            CenterX = x,
            CenterY = y,
            MetresPerPixel = Math.Clamp(metresPerPixel ?? view.MetresPerPixel, MapView.MinMetresPerPixel, MapView.MaxMetresPerPixel),
            Width = width,
            Height = height,
        });
    }

    /// <summary>The world point at a point of the control (layout units).</summary>
    public Vector2 ToWorld(Point point)
    {
        double scaling = Scaling;
        (double x, double y) = _view.ToWorld(point.X * scaling, point.Y * scaling);
        return new Vector2((float)x, (float)y);
    }

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        context.FillRectangle(BackgroundBrush, bounds);
        double scaling = Scaling;
        if (_bitmap is not null && _hasView)
        {
            // The last image, moved and scaled to where the view is now.
            double factor = _bitmapView.MetresPerPixel / _view.MetresPerPixel;
            Vector2 topLeft = _view.ToScreen(_bitmapView.ToWorld(0, 0).X, _bitmapView.ToWorld(0, 0).Y);
            var destination = new Rect(topLeft.X / scaling, topLeft.Y / scaling, _bitmapView.Width * factor / scaling, _bitmapView.Height * factor / scaling);
            using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = factor > 1.5 ? BitmapInterpolationMode.LowQuality : BitmapInterpolationMode.MediumQuality }))
            {
                context.DrawImage(_bitmap, new Rect(_bitmap.Size), destination);
            }
        }

        if (!_hasView)
        {
            return;
        }

        if (Hits is { Count: > 0 } hits)
        {
            foreach (Vector2 hit in hits.Take(20000))
            {
                Point p = Screen(hit);
                if (bounds.Inflate(6).Contains(p))
                {
                    context.DrawEllipse(HitBrush, HitPen, p, 3.5, 3.5);
                }
            }
        }

        if (SelectionOutline is { Count: >= 3 } outline)
        {
            var geometry = new StreamGeometry();
            using (StreamGeometryContext g = geometry.Open())
            {
                g.BeginFigure(Screen(outline[0]), true);
                for (int i = 1; i < outline.Count; i++)
                {
                    g.LineTo(Screen(outline[i]));
                }

                g.EndFigure(true);
            }

            context.DrawGeometry(SelectionFill, SelectionPen, geometry);
        }

        if (SelectionPoint is { } selected)
        {
            Point p = Screen(selected);
            context.DrawEllipse(null, SelectionPen, p, 9, 9);
            context.DrawLine(SelectionPen, new Point(p.X - 14, p.Y), new Point(p.X - 5, p.Y));
            context.DrawLine(SelectionPen, new Point(p.X + 5, p.Y), new Point(p.X + 14, p.Y));
            context.DrawLine(SelectionPen, new Point(p.X, p.Y - 14), new Point(p.X, p.Y - 5));
            context.DrawLine(SelectionPen, new Point(p.X, p.Y + 5), new Point(p.X, p.Y + 14));
        }

        if (CameraMarker is { } camera)
        {
            Point p = Screen(new Vector2((float)camera.X, (float)camera.Y));
            (double sin, double cos) = Math.SinCos(camera.Yaw);

            // Screen y points south: the arrow's direction flips in y.
            var ahead = new Point(p.X + (cos * 13), p.Y - (sin * 13));
            var left = new Point(p.X + (Math.Cos(camera.Yaw + 2.5) * 8), p.Y - (Math.Sin(camera.Yaw + 2.5) * 8));
            var right = new Point(p.X + (Math.Cos(camera.Yaw - 2.5) * 8), p.Y - (Math.Sin(camera.Yaw - 2.5) * 8));
            var arrow = new StreamGeometry();
            using (StreamGeometryContext g = arrow.Open())
            {
                g.BeginFigure(ahead, true);
                g.LineTo(left);
                g.LineTo(p);
                g.LineTo(right);
                g.EndFigure(true);
            }

            context.DrawGeometry(CameraBrush, CameraPen, arrow);
        }

        DrawScale(context, bounds);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == RasterProperty)
        {
            _bitmap = null;
            if (Raster is { } raster)
            {
                raster.Water = Water;
                raster.Relief = Relief;
            }

            if (Raster is not null && !_hasView)
            {
                ShowAll();
            }

            RequestRaster();
        }
        else if (change.Property == MapStyleProperty || change.Property == LayersProperty)
        {
            RequestRaster();
        }
        else if (change.Property == WaterProperty)
        {
            if (Raster is { } raster)
            {
                raster.Water = Water;
            }

            RequestRaster();
        }
        else if (change.Property == ReliefProperty)
        {
            if (Raster is { } raster)
            {
                raster.Relief = Relief;
            }

            RequestRaster();
        }
        else if (change.Property == OverlayProperty)
        {
            if (change.OldValue is IMapRasterOverlay old)
            {
                old.Changed -= OnOverlayChanged;
            }

            if (change.NewValue is IMapRasterOverlay overlay)
            {
                overlay.Changed += OnOverlayChanged;
            }

            RequestRaster();
        }
        else if (change.Property == BoundsProperty && Bounds.Width > 0 && Bounds.Height > 0)
        {
            (int width, int height) = PixelSize();
            if ((!_hasView || _autoFit) && Raster is not null)
            {
                ShowAll();
            }
            else if (_hasView && (width != _view.Width || height != _view.Height))
            {
                SetView(_view with { Width = width, Height = height });
            }
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        PointerPoint point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed && !point.Properties.IsMiddleButtonPressed)
        {
            return;
        }

        if (e.ClickCount == 2 && point.Properties.IsLeftButtonPressed)
        {
            FlyRequested?.Invoke(this, ToWorld(point.Position));
            e.Handled = true;
            return;
        }

        _last = _pressed = point.Position;
        _dragging = true;
        _moved = false;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        Point position = e.GetPosition(this);
        if (_hasView)
        {
            PointerWorldChanged?.Invoke(this, ToWorld(position));
        }

        if (!_dragging)
        {
            return;
        }

        Avalonia.Vector delta = position - _last;
        _last = position;
        if (!_moved && Math.Abs(position.X - _pressed.X) < 4 && Math.Abs(position.Y - _pressed.Y) < 4)
        {
            return;
        }

        if (!_moved)
        {
            // The drag starts from where it was pressed, so the first move is not lost.
            delta = position - _pressed;
            _moved = true;
        }

        double scaling = Scaling;
        _autoFit = false;
        SetView(_view.Pan(delta.X * scaling, delta.Y * scaling));
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        bool click = _dragging && !_moved && e.InitialPressMouseButton == MouseButton.Left;
        _dragging = false;
        e.Pointer.Capture(null);
        if (click && Raster is { } raster && _hasView)
        {
            double scaling = Scaling;
            Point position = e.GetPosition(this);
            PlacementClicked?.Invoke(this, raster.HitTest(_view, position.X * scaling, position.Y * scaling, Layers, 7 * (float)scaling, ReadBatch));
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _dragging = false;
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        PointerWorldChanged?.Invoke(this, null);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        if (_hasView)
        {
            double scaling = Scaling;
            Point position = e.GetPosition(this);
            _autoFit = false;
            SetView(_view.ZoomAbout(Math.Pow(1.25, e.Delta.Y), position.X * scaling, position.Y * scaling));
        }

        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!_hasView)
        {
            return;
        }

        double step = Math.Min(_view.Width, _view.Height) * 0.2;
        MapView? next = e.Key switch
        {
            Key.Left => _view.Pan(step, 0),
            Key.Right => _view.Pan(-step, 0),
            Key.Up => _view.Pan(0, step),
            Key.Down => _view.Pan(0, -step),
            Key.OemPlus or Key.Add or Key.PageUp => _view.ZoomAbout(1.5, _view.Width / 2.0, _view.Height / 2.0),
            Key.OemMinus or Key.Subtract or Key.PageDown => _view.ZoomAbout(1 / 1.5, _view.Width / 2.0, _view.Height / 2.0),
            _ => null,
        };
        if (e.Key == Key.Home)
        {
            ShowAll();
            e.Handled = true;
        }
        else if (next is { } view)
        {
            _autoFit = false;
            SetView(view);
            e.Handled = true;
        }
    }

    private double Scaling => TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;

    private Point Screen(Vector2 world)
    {
        double scaling = Scaling;
        Vector2 p = _view.ToScreen(world.X, world.Y);
        return new Point(p.X / scaling, p.Y / scaling);
    }

    private (int Width, int Height) PixelSize()
    {
        double scaling = Scaling;
        return (Math.Max(1, (int)Math.Round(Bounds.Width * scaling)), Math.Max(1, (int)Math.Round(Bounds.Height * scaling)));
    }

    private void SetView(MapView view)
    {
        _view = view;
        _hasView = true;
        InvalidateVisual();
        RequestRaster();
        ViewChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Draws the map again, with what the overlay has now.</summary>
    public void Redraw() => RequestRaster();

    private void OnOverlayChanged() => Dispatcher.UIThread.Post(RequestRaster, DispatcherPriority.Background);

    private async void RequestRaster()
    {
        if (_rendering)
        {
            _pending = true;
            return;
        }

        if (Raster is not { } raster || !_hasView || _view.Width < 2 || _view.Height < 2)
        {
            return;
        }

        MapView view = _view;
        MapStyle style = MapStyle;
        MapLayers layers = Layers;
        Func<int, PropInstance[]>? readBatch = ReadBatch;
        IMapRasterOverlay? overlay = Overlay;
        if (_pixels.Length < view.Width * view.Height)
        {
            _pixels = new uint[view.Width * view.Height];
        }

        uint[] pixels = _pixels;
        _rendering = true;
        try
        {
            await Task.Run(() =>
            {
                raster.Render(view, style, layers, pixels, readBatch);
                overlay?.Render(view, pixels);
            });
            if (!ReferenceEquals(raster, Raster))
            {
                return;
            }

            if (_bitmap is null || _bitmap.PixelSize.Width != view.Width || _bitmap.PixelSize.Height != view.Height)
            {
                _bitmap?.Dispose();
                _bitmap = new WriteableBitmap(new PixelSize(view.Width, view.Height), new Avalonia.Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
            }

            using (ILockedFramebuffer frame = _bitmap.Lock())
            {
                CopyRows(pixels, view.Width, view.Height, frame.Address, frame.RowBytes);
            }

            _bitmapView = view;
            InvalidateVisual();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException)
        {
            // A failed frame leaves the last one up; the next change tries again.
        }
        finally
        {
            _rendering = false;
        }

        if (_pending)
        {
            _pending = false;
            Dispatcher.UIThread.Post(RequestRaster, DispatcherPriority.Background);
        }
    }

    private static unsafe void CopyRows(uint[] pixels, int width, int height, nint address, int rowBytes)
    {
        for (int y = 0; y < height; y++)
        {
            MemoryMarshal.AsBytes(pixels.AsSpan(y * width, width)).CopyTo(new Span<byte>((byte*)address + ((long)y * rowBytes), width * 4));
        }
    }

    /// <summary>A scale bar of a round length, bottom left.</summary>
    private void DrawScale(DrawingContext context, Rect bounds)
    {
        double metresPerUnit = _view.MetresPerPixel * Scaling;
        double target = 120 * metresPerUnit;
        double magnitude = Math.Pow(10, Math.Floor(Math.Log10(target)));
        double length = target / magnitude >= 5 ? 5 * magnitude : target / magnitude >= 2 ? 2 * magnitude : magnitude;
        double width = length / metresPerUnit;
        var start = new Point(16, bounds.Height - 18);
        context.DrawLine(ScalePen, start, new Point(start.X + width, start.Y));
        context.DrawLine(ScalePen, new Point(start.X, start.Y - 5), new Point(start.X, start.Y + 1));
        context.DrawLine(ScalePen, new Point(start.X + width, start.Y - 5), new Point(start.X + width, start.Y + 1));
        string text = length >= 1000 ? $"{length / 1000:0.#} km" : $"{length:0.##} m";
        var formatted = new FormattedText(text, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Typeface.Default, 12, ScaleBrush);
        context.DrawText(formatted, new Point(start.X, start.Y - 20));
    }
}
