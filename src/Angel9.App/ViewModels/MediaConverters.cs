using Avalonia;
using Avalonia.Data.Converters;

namespace Angel9.App.ViewModels;

/// <summary>Small converters for the Media tab.</summary>
public static class MediaConverters
{
    /// <summary>The play button's accessible name: what pressing it does.</summary>
    public static readonly IValueConverter PlayPauseName = new FuncValueConverter<bool, string>(playing => playing ? "Pause" : "Play");

    /// <summary>Channel rows sit indented under their multi-channel sound.</summary>
    public static readonly IValueConverter ChannelIndent = new FuncValueConverter<bool, Thickness>(channel => channel ? new Thickness(18, 0, 0, 0) : default);

    /// <summary>Full opacity when true, dimmed when false.</summary>
    public static readonly IValueConverter DimUnless = new FuncValueConverter<bool, double>(on => on ? 1 : 0.55);
}
