using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace Angel9.App.Controls;

/// <summary>Small line icons for the overview's ways in, by name ("map", "search", "models").</summary>
public sealed class HomeIcons : IValueConverter
{
    public static HomeIcons Instance { get; } = new();

    private static readonly Dictionary<string, Geometry> Icons = new(StringComparer.Ordinal)
    {
        // A folded map.
        ["map"] = Geometry.Parse("M1,3 L6,1 L11,3 L16,1 L16,14 L11,16 L6,14 L1,16 Z M6,1 L6,14 M11,3 L11,16"),

        // A magnifying glass.
        ["search"] = Geometry.Parse("M7,1.5 A5.5,5.5 0 1 0 7.01,1.5 Z M11,11 L15.5,15.5"),

        // A grid of four tiles.
        ["textures"] = Geometry.Parse("M1,1 H7 V7 H1 Z M9,1 H15 V7 H9 Z M1,9 H7 V15 H1 Z M9,9 H15 V15 H9 Z"),

        // A cube.
        ["models"] = Geometry.Parse("M8,1 L15,4.5 L15,11.5 L8,15 L1,11.5 L1,4.5 Z M1,4.5 L8,8 L15,4.5 M8,8 L8,15"),

        // A head and shoulders.
        ["characters"] = Geometry.Parse("M8,1 A3.2,3.2 0 1 0 8.01,1 Z M1.5,15.5 C1.5,11 4.5,9 8,9 C11.5,9 14.5,11 14.5,15.5"),

        // A play triangle in a frame.
        ["clips"] = Geometry.Parse("M1,2 H15 V14 H1 Z M6,5 L11,8 L6,11 Z"),

        // A note.
        ["media"] = Geometry.Parse("M6,13 A2.5,2 0 1 1 6,12.9 Z M6,13 V2 L15,1 V11 M15,11 A2.5,2 0 1 1 15,10.9 Z"),

        // A box drawn as its edges.
        ["collision"] = Geometry.Parse("M2,5 L8,2 L14,5 L14,11 L8,14 L2,11 Z M2,5 L8,8 L14,5 M8,8 V14 M5,3.5 L11,6.5"),
    };

    public static Geometry? For(string? name) => name is not null && Icons.TryGetValue(name, out Geometry? icon) ? icon : null;

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => For(value as string);

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
