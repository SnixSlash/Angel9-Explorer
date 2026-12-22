using System.Text.Json;
using Angel9.Core.IO;

namespace Angel9.App.ViewModels;

/// <summary>
/// How the window was laid out, kept between runs in <c>ui.json</c>: where the split between the
/// entry list and the preview is, whether the preview fills the height, how wide the sidebar, the
/// Model tab's side panel and the map's panels are, which map panels show, and how tall Related
/// is. Reading or writing never fails; defaults stand in.
/// </summary>
public sealed class UiSettings
{
    /// <summary>A third for the list, two for the preview, so the 3D view has room for a timeline.</summary>
    public const double DefaultListShare = 1.0 / 3;

    public const double DefaultModelSideWidth = 320;

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    /// <summary>The entry list's share of the height it shares with the preview, 0.1–0.9.</summary>
    public double ListShare
    {
        get;
        set => field = double.IsFinite(value) ? Math.Clamp(value, 0.1, 0.9) : DefaultListShare;
    } = DefaultListShare;

    /// <summary>The entry list is hidden and the preview has the whole height.</summary>
    public bool PreviewExpanded { get; set; }

    /// <summary>The Model tab's side panel (clips, bones, info), in pixels.</summary>
    public double ModelSideWidth
    {
        get;
        set => field = double.IsFinite(value) ? Math.Clamp(value, 160, 900) : DefaultModelSideWidth;
    } = DefaultModelSideWidth;

    public const double DefaultSidebarWidth = 270;

    public const double DefaultRelatedHeight = 300;

    public const double DefaultMapLeftWidth = 260;

    public const double DefaultMapRightWidth = 320;

    /// <summary>The narrowest the map or 3D view gets before the panels beside it fold away.</summary>
    public const double MinMapViewWidth = 520;

    /// <summary>The sidebar (archives and pools, with Related under them), in pixels.</summary>
    public double SidebarWidth
    {
        get;
        set => field = double.IsFinite(value) ? Math.Clamp(value, 180, 700) : DefaultSidebarWidth;
    } = DefaultSidebarWidth;

    /// <summary>The Related panel under the sidebar's tree and under the map's inspector, in pixels.</summary>
    public double RelatedHeight
    {
        get;
        set => field = double.IsFinite(value) ? Math.Clamp(value, 80, 1200) : DefaultRelatedHeight;
    } = DefaultRelatedHeight;

    /// <summary>The map's left panel (find a model, start views, bookmarks), in pixels.</summary>
    public double MapLeftWidth
    {
        get;
        set => field = double.IsFinite(value) ? Math.Clamp(value, 180, 600) : DefaultMapLeftWidth;
    } = DefaultMapLeftWidth;

    /// <summary>The map's right panel (the inspector, with Related under it), in pixels.</summary>
    public double MapRightWidth
    {
        get;
        set => field = double.IsFinite(value) ? Math.Clamp(value, 220, 700) : DefaultMapRightWidth;
    } = DefaultMapRightWidth;

    /// <summary>The map's left panel is shown (it still folds away while the window is too narrow for it).</summary>
    public bool MapLeftShown { get; set; } = true;

    /// <summary>The map's right panel is shown (it still folds away while the window is too narrow for it).</summary>
    public bool MapRightShown { get; set; } = true;

    /// <summary>
    /// Which side panels fit beside a view of at least <see cref="MinMapViewWidth"/> in
    /// <paramref name="width"/>: the left one folds first, then the right one.
    /// </summary>
    public (bool Left, bool Right) MapPanelsFor(double width, double splitters = 8)
    {
        bool left = MapLeftShown, right = MapRightShown;
        double Free() => width - splitters - (left ? MapLeftWidth : 0) - (right ? MapRightWidth : 0);
        if (left && Free() < MinMapViewWidth)
        {
            left = false;
        }

        if (right && Free() < MinMapViewWidth)
        {
            right = false;
        }

        return (left, right);
    }

    /// <summary>"System" follows Windows' (or the desktop's) light or dark setting; "Light" or "Dark" picks one.</summary>
    public string Theme
    {
        get;
        set => field = value is "Light" or "Dark" ? value : "System";
    } = "System";

    /// <summary>The sizes the interface can be shown at, on top of the display's own scaling.</summary>
    public static IReadOnlyList<double> Zooms { get; } = [1.0, 1.25, 1.5, 1.75];

    /// <summary>How large the interface is drawn, on top of the display's scaling: 1 is as designed, 1.5 half again as large.</summary>
    public double Zoom
    {
        get;
        set => field = double.IsFinite(value) ? Math.Clamp(Math.Round(value * 4) / 4, Zooms[0], Zooms[^1]) : 1;
    } = 1;

    public static string DefaultPath => Path.Combine(AppDataFolder.Root, "ui.json");

    /// <summary>Where <see cref="Save"/> writes when given no path: where they were loaded from, or <see cref="DefaultPath"/>.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? FilePath { get; set; }

    public static UiSettings Load(string? path = null)
    {
        string file = path ?? DefaultPath;
        try
        {
            UiSettings settings = File.Exists(file) ? JsonSerializer.Deserialize<UiSettings>(File.ReadAllText(file), Options) ?? new UiSettings() : new UiSettings();
            settings.FilePath = path;
            return settings;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new UiSettings { FilePath = path };
        }
    }

    /// <summary>Saves the settings; returns false if they could not be written.</summary>
    public bool Save(string? path = null)
    {
        string file = path ?? FilePath ?? DefaultPath;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, JsonSerializer.Serialize(this, Options));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
