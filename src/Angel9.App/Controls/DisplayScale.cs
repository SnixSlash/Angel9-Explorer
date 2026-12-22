using Avalonia;
using Avalonia.Controls;

namespace Angel9.App.Controls;

/// <summary>
/// How many device pixels one layout unit of a control covers: the display's scaling (125% on a
/// 125% screen) times any scaling of the layout above the control (the interface size in
/// Settings). Views that draw into pixels of their own, such as the GPU views, size their
/// surfaces and map the pointer with it.
/// </summary>
public static class DisplayScale
{
    public static double Of(Visual visual)
    {
        TopLevel? top = TopLevel.GetTopLevel(visual);
        double screen = top?.RenderScaling ?? 1;
        if (top is not null && visual.TransformToVisual(top) is { } transform)
        {
            double layout = Math.Sqrt((transform.M11 * transform.M11) + (transform.M12 * transform.M12));
            if (double.IsFinite(layout) && layout > 0)
            {
                return screen * layout;
            }
        }

        return screen;
    }
}
