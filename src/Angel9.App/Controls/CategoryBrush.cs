using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Angel9.Core;

namespace Angel9.App.Controls;

/// <summary>One colour per category, used for the dots in the sidebar and the entry list.</summary>
public sealed class CategoryBrush : IValueConverter
{
    public static CategoryBrush Instance { get; } = new();

    private static readonly IBrush Models = new SolidColorBrush(Color.FromRgb(0x4F, 0xA8, 0xF0));
    private static readonly IBrush Animations = new SolidColorBrush(Color.FromRgb(0x3C, 0xC8, 0xC8));
    private static readonly IBrush Characters = new SolidColorBrush(Color.FromRgb(0xE8, 0x8F, 0xC8));
    private static readonly IBrush Collisions = new SolidColorBrush(Color.FromRgb(0xE0, 0x7B, 0x53));
    private static readonly IBrush Navigation = new SolidColorBrush(Color.FromRgb(0xD4, 0xC2, 0x4A));
    private static readonly IBrush Textures = new SolidColorBrush(Color.FromRgb(0x5C, 0xC2, 0x7A));
    private static readonly IBrush Metadata = new SolidColorBrush(Color.FromRgb(0xF0, 0xA3, 0x3C));
    private static readonly IBrush Text = new SolidColorBrush(Color.FromRgb(0xB0, 0x7C, 0xE0));
    private static readonly IBrush Media = new SolidColorBrush(Color.FromRgb(0xE8, 0x6A, 0x9A));
    private static readonly IBrush Resources = new SolidColorBrush(Color.FromRgb(0x8C, 0x9B, 0xAD));
    private static readonly IBrush Other = new SolidColorBrush(Color.FromRgb(0x70, 0x70, 0x70));

    public static IBrush For(EntryCategory category) => category switch
    {
        EntryCategory.Models => Models,
        EntryCategory.Animations => Animations,
        EntryCategory.Characters => Characters,
        EntryCategory.Collisions => Collisions,
        EntryCategory.Navigation => Navigation,
        EntryCategory.Textures => Textures,
        EntryCategory.Metadata => Metadata,
        EntryCategory.Text => Text,
        EntryCategory.AudioVideo => Media,
        EntryCategory.Resources => Resources,
        _ => Other,
    };

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is EntryCategory category ? For(category) : Other;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
