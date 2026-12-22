using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using Angel9.App.ViewModels.Search;
using Angel9.Core.IO;
using Angel9.Formats.Naming;
using Angel9.Formats.Search;
using Angel9.Formats.World;

namespace Angel9.App.ViewModels;

/// <summary>Global search, the way back and forward, and the Related panel.</summary>
public sealed partial class MainViewModel
{
    private SearchIndexViewModel? _search;
    private Navigator? _navigator;
    private SearchPaletteViewModel? _palette;
    private RelatedViewModel? _related;
    private bool _searchSettingsLoaded;

    /// <summary>Everything searchable in what is open, kept up to date in the background.</summary>
    public SearchIndexViewModel SearchIndex => _search ??= new SearchIndexViewModel(
        this,
        ScanCache is null ? null : new SearchCache(SearchCache.DefaultDirectory),
        ScanCache is null ? null : new WorldCache(WorldCache.DefaultDirectory),
        new ContentNamer().Version);

    /// <summary>Jumps, with Back and Forward, and the recent items.</summary>
    public Navigator Navigator => _navigator ??= new Navigator(this, ScanCache is null ? null : new RecentItemStore(RecentItemStore.DefaultPath));

    /// <summary>The search palette (Ctrl+K).</summary>
    public SearchPaletteViewModel Palette => _palette ??= new SearchPaletteViewModel(SearchIndex, Navigator);

    /// <summary>What is related to what is shown.</summary>
    public RelatedViewModel Related => _related ??= new RelatedViewModel(this, Navigator, SearchIndex);

    /// <summary>The Related panel is shown (under the sidebar's tree, and under the map's inspector); remembered between runs.</summary>
    [ObservableProperty]
    public partial bool ShowRelated { get; set; } = true;

    partial void OnShowRelatedChanged(bool value)
    {
        if (_searchSettingsLoaded && ScanCache is not null)
        {
            SearchSettings.Save(new SearchSettings { ShowRelated = value });
        }

        if (value)
        {
            Related.Refresh(force: true);
        }
    }

    /// <summary>Reads the remembered search settings (the Related panel's state); call once at start.</summary>
    public void LoadSearchSettings()
    {
        if (ScanCache is not null)
        {
            ShowRelated = SearchSettings.Load().ShowRelated;
        }

        _searchSettingsLoaded = true;
    }

    /// <summary>An open file by path, for the navigator.</summary>
    internal OpenedFileViewModel? OpenFileAt(string path) => FindFile(path);
}

/// <summary>The search and navigation settings, kept in <c>search.json</c>. Reading or writing never fails.</summary>
public sealed class SearchSettings
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    /// <summary>On at first: it sits under the sidebar's tree and under the map's inspector, so it takes no width from a view.</summary>
    public bool ShowRelated { get; set; } = true;

    public static string DefaultPath => Path.Combine(AppDataFolder.Root, "search.json");

    public static SearchSettings Load(string? path = null)
    {
        try
        {
            string file = path ?? DefaultPath;
            return File.Exists(file) ? JsonSerializer.Deserialize<SearchSettings>(File.ReadAllText(file), Options) ?? new SearchSettings() : new SearchSettings();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new SearchSettings();
        }
    }

    public static bool Save(SearchSettings settings, string? path = null)
    {
        string file = path ?? DefaultPath;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, JsonSerializer.Serialize(settings, Options));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
