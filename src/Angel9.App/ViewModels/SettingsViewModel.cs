using CommunityToolkit.Mvvm.ComponentModel;
using Angel9.Core.IO;

namespace Angel9.App.ViewModels;

/// <summary>One of Angel9's data folders (a cache, the name lists) and how much it holds.</summary>
public sealed record DataFolderRow(string Name, string What, string Path, string Size);

/// <summary>
/// The settings window: export formats, the layout (Related, Larger view, the map's panels),
/// name lists, and Angel9's data folders with their sizes. Changes apply at once and are kept.
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly UiSettings _layout;

    /// <param name="dataFolder">Angel9's data folder; by default the one in use.</param>
    public SettingsViewModel(MainViewModel main, UiSettings layout, string? dataFolder = null)
    {
        _main = main;
        _layout = layout;
        DataFolder = dataFolder ?? AppDataFolder.Root;
        NamesText = main.Names.Count == 0 ? "No names loaded." : $"{main.Names.Count:N0} names loaded.";
        Folders = [.. Known.Select(k => new DataFolderRow(k.Name, k.What, Path.Combine(DataFolder, k.Folder), "…"))];
        _ = MeasureAsync();
    }

    /// <summary>The folders Angel9 keeps, with what each holds.</summary>
    private static readonly (string Name, string Folder, string What)[] Known =
    [
        ("Scan cache", "scan-cache", "Each archive's entries, so it is not scanned again"),
        ("Texture usage", "usage-cache", "Which models use which textures"),
        ("Clips", "anim-cache", "The clip catalogue of each archive"),
        ("Collision and navmeshes", "physics-cache", "Where each archive's bounds and tiles are"),
        ("Characters", "wardrobe-cache", "Each archive's characters and who wears which part"),
        ("Search", "search-cache", "Dictionary textures, strings and placed models"),
        ("World", "world-cache", "The map's world index"),
        ("Name lists", "names", "Lists that turn hashes into names"),
    ];

    public string DataFolder { get; }

    public string NamesText { get; }

    public string? NamesFolder => _main.NamesFolder;

    [ObservableProperty]
    public partial IReadOnlyList<DataFolderRow> Folders { get; private set; }

    [ObservableProperty]
    public partial string TotalText { get; private set; } = "Measuring…";

    public bool ModelsAsGlb
    {
        get => _main.ExportModelsAsGlb;
        set
        {
            _main.ExportModelsAsGlb = value;
            ModelFormatChanged();
        }
    }

    public bool ModelsAsObj
    {
        get => _main.ExportModelsAsObj;
        set
        {
            _main.ExportModelsAsObj = value;
            ModelFormatChanged();
        }
    }

    public bool ModelsAsFbx
    {
        get => _main.ExportModelsAsFbx;
        set
        {
            _main.ExportModelsAsFbx = value;
            ModelFormatChanged();
        }
    }

    private void ModelFormatChanged()
    {
        OnPropertyChanged(nameof(ModelsAsGlb));
        OnPropertyChanged(nameof(ModelsAsObj));
        OnPropertyChanged(nameof(ModelsAsFbx));
    }

    public bool TexturesAsPng
    {
        get => _main.ExportTexturesAsPng;
        set
        {
            _main.ExportTexturesAsPng = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(TexturesAsDds));
        }
    }

    public bool TexturesAsDds
    {
        get => !TexturesAsPng;
        set => TexturesAsPng = !value;
    }

    public bool ShowRelated
    {
        get => _main.ShowRelated;
        set
        {
            _main.ShowRelated = value;
            OnPropertyChanged();
        }
    }

    public bool LargerView
    {
        get => _layout.PreviewExpanded;
        set
        {
            _layout.PreviewExpanded = value;
            _layout.Save();
            OnPropertyChanged();
        }
    }

    public bool MapLeftShown
    {
        get => _layout.MapLeftShown;
        set
        {
            _layout.MapLeftShown = value;
            _layout.Save();
            OnPropertyChanged();
        }
    }

    public bool MapRightShown
    {
        get => _layout.MapRightShown;
        set
        {
            _layout.MapRightShown = value;
            _layout.Save();
            OnPropertyChanged();
        }
    }

    /// <summary>Called when the theme or the interface size changes, so the window shows it at once.</summary>
    public Action? AppearanceChanged { get; init; }

    public static IReadOnlyList<string> Themes { get; } = ["Follow Windows", "Light", "Dark"];

    /// <summary>The theme, as an index into <see cref="Themes"/>.</summary>
    public int ThemeIndex
    {
        get => _layout.Theme switch { "Light" => 1, "Dark" => 2, _ => 0 };
        set
        {
            _layout.Theme = value switch { 1 => "Light", 2 => "Dark", _ => "System" };
            _layout.Save();
            OnPropertyChanged();
            AppearanceChanged?.Invoke();
        }
    }

    public static IReadOnlyList<string> Zooms { get; } = [.. UiSettings.Zooms.Select(z => z.ToString("P0", System.Globalization.CultureInfo.CurrentCulture))];

    /// <summary>The interface size, as an index into <see cref="Zooms"/>.</summary>
    public int ZoomIndex
    {
        get => Math.Max(0, UiSettings.Zooms.ToList().FindIndex(z => Math.Abs(z - _layout.Zoom) < 0.01));
        set
        {
            _layout.Zoom = UiSettings.Zooms[Math.Clamp(value, 0, UiSettings.Zooms.Count - 1)];
            _layout.Save();
            OnPropertyChanged();
            AppearanceChanged?.Invoke();
        }
    }

    /// <summary>Puts every splitter and panel back as it was at first.</summary>
    public void ResetLayout()
    {
        var defaults = new UiSettings();
        _layout.ListShare = defaults.ListShare;
        _layout.PreviewExpanded = defaults.PreviewExpanded;
        _layout.ModelSideWidth = defaults.ModelSideWidth;
        _layout.SidebarWidth = defaults.SidebarWidth;
        _layout.RelatedHeight = defaults.RelatedHeight;
        _layout.MapLeftWidth = defaults.MapLeftWidth;
        _layout.MapRightWidth = defaults.MapRightWidth;
        _layout.MapLeftShown = defaults.MapLeftShown;
        _layout.MapRightShown = defaults.MapRightShown;
        _layout.Zoom = defaults.Zoom;
        _layout.Save();
        OnPropertyChanged(nameof(LargerView));
        OnPropertyChanged(nameof(MapLeftShown));
        OnPropertyChanged(nameof(MapRightShown));
        OnPropertyChanged(nameof(ZoomIndex));
        AppearanceChanged?.Invoke();
    }

    /// <summary>Finishes when the folder sizes are known; for tests.</summary>
    public Task Measuring { get; private set; } = Task.CompletedTask;

    private Task MeasureAsync() => Measuring = MeasureCoreAsync();

    private async Task MeasureCoreAsync()
    {
        DataFolderRow[] rows = [.. Folders];
        long[] sizes = await Task.Run(() => rows.Select(r => SizeOf(r.Path)).ToArray());
        Folders = [.. rows.Select((r, i) => r with { Size = sizes[i] < 0 ? "none yet" : Format.Size(sizes[i]) })];
        TotalText = $"{Format.Size(sizes.Where(s => s > 0).Sum())} in all";
    }

    private static long SizeOf(string folder)
    {
        try
        {
            return Directory.Exists(folder)
                ? new DirectoryInfo(folder).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }).Sum(f => f.Length)
                : -1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return -1;
        }
    }
}
