using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Angel9.App.Controls;

/// <summary>Two upright bars, left and right, showing the level of what is playing (0–1), green to amber to red.</summary>
public sealed class LevelMeter : Control
{
    public static readonly StyledProperty<double> LeftProperty =
        AvaloniaProperty.Register<LevelMeter, double>(nameof(Left));

    public static readonly StyledProperty<double> RightProperty =
        AvaloniaProperty.Register<LevelMeter, double>(nameof(Right));

    private static readonly IBrush Low = new SolidColorBrush(Color.FromRgb(0x3F, 0xB9, 0x6B));
    private static readonly IBrush Mid = new SolidColorBrush(Color.FromRgb(0xE8, 0xA3, 0x17));
    private static readonly IBrush High = new SolidColorBrush(Color.FromRgb(0xE0, 0x4B, 0x3B));

    static LevelMeter() => AffectsRender<LevelMeter>(LeftProperty, RightProperty);

    public double Left
    {
        get => GetValue(LeftProperty);
        set => SetValue(LeftProperty, value);
    }

    public double Right
    {
        get => GetValue(RightProperty);
        set => SetValue(RightProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        double width = (Bounds.Width - 2) / 2;
        Color ink = ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark ? Colors.White : Colors.Black;
        var track = new SolidColorBrush(ink, 0.08);
        Bar(context, 0, width, Left, track);
        Bar(context, width + 2, width, Right, track);
    }

    private void Bar(DrawingContext context, double x, double width, double level, IBrush track)
    {
        double height = Bounds.Height;
        context.FillRectangle(track, new Rect(x, 0, width, height), 1);
        // A decibel scale over 48 dB reads better than a linear one: quiet speech still moves it.
        double db = level > 0 ? 20 * Math.Log10(level) : -100;
        double fill = Math.Clamp((db + 48) / 48, 0, 1);
        if (fill <= 0)
        {
            return;
        }

        double top = height * (1 - fill);
        IBrush brush = db > -3 ? High : db > -12 ? Mid : Low;
        context.FillRectangle(brush, new Rect(x, top, width, height - top), 1);
    }
}
