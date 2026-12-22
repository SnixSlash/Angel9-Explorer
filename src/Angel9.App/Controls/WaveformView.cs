using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace Angel9.App.Controls;

/// <summary>
/// A sound's waveform (its peaks, mirrored about the middle) with a playhead. The part already
/// played is drawn in the accent colour. Clicking or dragging asks to seek there.
/// </summary>
public sealed class WaveformView : Control
{
    public static readonly StyledProperty<float[]?> PeaksProperty =
        AvaloniaProperty.Register<WaveformView, float[]?>(nameof(Peaks));

    /// <summary>Where playing is, in seconds.</summary>
    public static readonly StyledProperty<double> PositionProperty =
        AvaloniaProperty.Register<WaveformView, double>(nameof(Position));

    /// <summary>The sound's length, in seconds.</summary>
    public static readonly StyledProperty<double> DurationProperty =
        AvaloniaProperty.Register<WaveformView, double>(nameof(Duration));

    /// <summary>How much of the waveform has been worked out, 0–1; the rest is drawn as a faint line.</summary>
    public static readonly StyledProperty<double> ProgressProperty =
        AvaloniaProperty.Register<WaveformView, double>(nameof(Progress));

    private bool _dragging;

    static WaveformView()
    {
        AffectsRender<WaveformView>(PeaksProperty, PositionProperty, DurationProperty, ProgressProperty);
        FocusableProperty.OverrideDefaultValue<WaveformView>(false);
        CursorProperty.OverrideDefaultValue<WaveformView>(new Cursor(StandardCursorType.Hand));
    }

    /// <summary>Raised with the time, in seconds, that was clicked or dragged to.</summary>
    public event EventHandler<double>? SeekRequested;

    public float[]? Peaks
    {
        get => GetValue(PeaksProperty);
        set => SetValue(PeaksProperty, value);
    }

    public double Position
    {
        get => GetValue(PositionProperty);
        set => SetValue(PositionProperty, value);
    }

    public double Duration
    {
        get => GetValue(DurationProperty);
        set => SetValue(DurationProperty, value);
    }

    public double Progress
    {
        get => GetValue(ProgressProperty);
        set => SetValue(ProgressProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        Rect bounds = Bounds.WithX(0).WithY(0);
        if (bounds.Width < 2 || bounds.Height < 2)
        {
            return;
        }

        Color accent = this.TryFindResource("SystemAccentColor", ActualThemeVariant, out object? found) && found is Color color
            ? color
            : Color.FromRgb(0x5A, 0x46, 0xE0);
        bool dark = ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark;
        Color ink = dark ? Colors.White : Colors.Black;
        context.FillRectangle(new SolidColorBrush(ink, 0.04), bounds, 4);

        double middle = bounds.Height / 2;
        double played = Duration > 0 ? Math.Clamp(Position / Duration, 0, 1) * bounds.Width : 0;
        var playedBrush = new SolidColorBrush(accent, 0.95);
        var restBrush = new SolidColorBrush(ink, 0.38);
        float[]? peaks = Peaks;
        if (peaks is { Length: > 0 })
        {
            // One bar per two pixels, from the loudest peak in its stretch.
            int bars = Math.Max(1, (int)(bounds.Width / 2));
            for (int b = 0; b < bars; b++)
            {
                int from = b * peaks.Length / bars;
                int to = Math.Max(from + 1, (b + 1) * peaks.Length / bars);
                float peak = 0;
                for (int i = from; i < to && i < peaks.Length; i++)
                {
                    peak = MathF.Max(peak, peaks[i]);
                }

                // A gentle curve, so quiet speech still shows.
                double height = Math.Max(1, Math.Sqrt(Math.Min(1, peak)) * (middle - 2));
                double x = b * bounds.Width / bars;
                context.FillRectangle(x + 1 <= played ? playedBrush : restBrush, new Rect(x, middle - height, Math.Max(1, (bounds.Width / bars) - 0.6), height * 2));
            }
        }

        if (Progress < 1)
        {
            double done = Math.Clamp(Progress, 0, 1) * bounds.Width;
            context.DrawLine(new Pen(new SolidColorBrush(ink, 0.25), 1), new Point(done, middle), new Point(bounds.Width, middle));
        }

        if (Duration > 0)
        {
            context.DrawLine(new Pen(new SolidColorBrush(accent), 2), new Point(played, 0), new Point(played, bounds.Height));
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && Duration > 0)
        {
            _dragging = true;
            e.Pointer.Capture(this);
            Seek(e.GetPosition(this).X);
            e.Handled = true;
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_dragging)
        {
            Seek(e.GetPosition(this).X);
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        _dragging = false;
        e.Pointer.Capture(null);
    }

    private void Seek(double x) => SeekRequested?.Invoke(this, Math.Clamp(x / Math.Max(1, Bounds.Width), 0, 1) * Duration);
}
