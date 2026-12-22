using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Angel9.Core;

namespace Angel9.App.ViewModels;

/// <summary>A sidebar row that shows a file, or something shown as one, when selected.</summary>
public interface IFileNode
{
    /// <summary>What the main area shows for this row, made the first time it is asked for.</summary>
    OpenedFileViewModel OpenFile();

    /// <summary>The file made so far, or null.</summary>
    OpenedFileViewModel? File { get; }
}

/// <summary>One texture pool in the sidebar.</summary>
public sealed partial class PoolNodeViewModel(string path, string title, Func<PoolNodeViewModel, OpenedFileViewModel> open) : ObservableObject, IFileNode
{
    public string Path { get; } = path;

    /// <summary>"ttdb_terrain_0_7", or "story000 · ttdb_maps" for a pack's pool.</summary>
    public string Title { get; } = title;

    public long Size { get; } = SafeLength(path);

    public string SizeText => Format.Size(Size);

    public OpenedFileViewModel? File { get; private set; }

    public OpenedFileViewModel OpenFile() => File ??= open(this);

    public bool IsExpanded
    {
        get => false;
        set { }
    }

    public string AccessibleName => $"{Title}, {SizeText}";

    public override string ToString() => AccessibleName;

    internal static long SafeLength(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }
}

/// <summary>The pools of one folder (terrain, props, peds…), shown together when selected.</summary>
public sealed partial class PoolCategoryViewModel(string name, Func<string, IReadOnlyList<PoolNodeViewModel>, OpenedFileViewModel> openSet) : ObservableObject, IFileNode
{
    public string Name { get; } = name;

    public ObservableCollection<PoolNodeViewModel> Pools { get; } = [];

    [ObservableProperty]
    public partial bool IsExpanded { get; set; }

    public string CountText => $"{Pools.Count:N0}";

    /// <summary>"10 pools · 13,6 GiB".</summary>
    public string Summary => $"{Pools.Count:N0} {(Pools.Count == 1 ? "pool" : "pools")} · {Format.Size(Pools.Sum(p => p.Size))}";

    public OpenedFileViewModel? File { get; private set; }

    /// <summary>All the category's pools as one set. Made again if pools were added since.</summary>
    public OpenedFileViewModel OpenFile()
    {
        if (File is null || _poolsInFile != Pools.Count)
        {
            File?.Dispose();
            File = openSet(Name, [.. Pools]);
            _poolsInFile = Pools.Count;
        }

        return File;
    }

    private int _poolsInFile;

    internal void Changed()
    {
        OnPropertyChanged(nameof(CountText));
        OnPropertyChanged(nameof(Summary));
    }

    public string AccessibleName => $"{Name}, {Pools.Count:N0} pools";

    public override string ToString() => AccessibleName;
}

/// <summary>The sidebar's "Texture pools" section: every pool found, by folder.</summary>
public sealed partial class PoolLibraryViewModel(Func<string, IReadOnlyList<PoolNodeViewModel>, OpenedFileViewModel> openSet, Func<PoolNodeViewModel, OpenedFileViewModel> openPool) : ObservableObject, IFileNode
{
    private readonly HashSet<string> _known = new(StringComparer.OrdinalIgnoreCase);

    public ObservableCollection<PoolCategoryViewModel> Categories { get; } = [];

    [ObservableProperty]
    public partial bool IsExpanded { get; set; } = true;

    public string Title => "Texture pools";

    public int PoolCount => _known.Count;

    public string CountText => $"{PoolCount:N0}";

    /// <summary>"57 pools · 57,9 GiB".</summary>
    public string Summary => $"{PoolCount:N0} pools · {Format.Size(Categories.Sum(c => c.Pools.Sum(p => p.Size)))}";

    public OpenedFileViewModel? File { get; private set; }

    private int _poolsInFile;

    /// <summary>Every pool as one set. Made again if pools were added since.</summary>
    public OpenedFileViewModel OpenFile()
    {
        if (File is null || _poolsInFile != PoolCount)
        {
            File?.Dispose();
            File = openSet("All texture pools", [.. Categories.SelectMany(c => c.Pools)]);
            _poolsInFile = PoolCount;
        }

        return File;
    }

    /// <summary>Adds pools not listed yet, each under its folder's category, keeping both in name order.</summary>
    /// <returns>True if any was new.</returns>
    public bool Add(IEnumerable<string> paths)
    {
        bool added = false;
        foreach (string path in paths.Select(System.IO.Path.GetFullPath))
        {
            if (!_known.Add(path))
            {
                continue;
            }

            (string category, string title) = Describe(path);
            PoolCategoryViewModel? group = Categories.FirstOrDefault(c => c.Name == category);
            if (group is null)
            {
                group = new PoolCategoryViewModel(category, openSet);
                Insert(Categories, group, c => c.Name);
            }

            Insert(group.Pools, new PoolNodeViewModel(path, title, openPool), p => p.Title);
            group.Changed();
            added = true;
        }

        if (added)
        {
            OnPropertyChanged(nameof(PoolCount));
            OnPropertyChanged(nameof(CountText));
            OnPropertyChanged(nameof(Summary));
        }

        return added;
    }

    /// <summary>The category is the folder the pool is in ("terrain"); a pack's pools say which pack they belong to.</summary>
    public static (string Category, string Title) Describe(string path)
    {
        string[] parts = path.Split(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
        string folder = parts.Length >= 2 ? parts[^2] : string.Empty;
        string category = folder.Equals("ttdb", StringComparison.OrdinalIgnoreCase) || folder.Length == 0 ? "loose" : folder.ToLowerInvariant();
        int pack = Array.FindLastIndex(parts, p => p.Equals("pack", StringComparison.OrdinalIgnoreCase));
        string name = System.IO.Path.GetFileNameWithoutExtension(path);
        return (category, pack >= 0 && pack + 2 < parts.Length ? $"{parts[pack + 1]} · {name}" : name);
    }

    private static void Insert<T>(ObservableCollection<T> list, T item, Func<T, string> key)
    {
        int at = 0;
        while (at < list.Count && string.Compare(key(list[at]), key(item), StringComparison.OrdinalIgnoreCase) < 0)
        {
            at++;
        }

        list.Insert(at, item);
    }

    /// <summary>Every file made for the section's rows, to close them.</summary>
    public IEnumerable<OpenedFileViewModel> MadeFiles() =>
        new[] { File }.Concat(Categories.Select(c => c.File)).Concat(Categories.SelectMany(c => c.Pools).Select(p => p.File)).OfType<OpenedFileViewModel>();

    public string AccessibleName => $"{Title}, {PoolCount:N0}";

    public override string ToString() => AccessibleName;
}
