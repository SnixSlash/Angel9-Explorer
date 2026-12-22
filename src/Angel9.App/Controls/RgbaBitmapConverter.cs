using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Data.Converters;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Angel9.App.ViewModels;

namespace Angel9.App.Controls;

/// <summary>Turns a decoded RGBA image from a view model into a bitmap the UI can show.</summary>
public sealed class RgbaBitmapConverter : IValueConverter
{
    public static RgbaBitmapConverter Instance { get; } = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not DecodedImage image)
        {
            return null;
        }

        GCHandle pin = GCHandle.Alloc(image.Rgba, GCHandleType.Pinned);
        try
        {
            // This constructor copies the pixels, so the array can be released afterwards.
            return new WriteableBitmap(
                PixelFormat.Rgba8888,
                AlphaFormat.Unpremul,
                pin.AddrOfPinnedObject(),
                new PixelSize(image.Width, image.Height),
                new Vector(96, 96),
                image.Width * 4);
        }
        finally
        {
            pin.Free();
        }
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
