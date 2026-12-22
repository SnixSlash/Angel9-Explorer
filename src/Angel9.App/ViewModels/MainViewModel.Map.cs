using CommunityToolkit.Mvvm.ComponentModel;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.IO;
using Angel9.Formats.Textures;
using Angel9.Formats.World;
using Angel9.Render.World;

namespace Angel9.App.ViewModels;

/// <summary>The map: the app's second half, beside the files.</summary>
public sealed partial class MainViewModel
{
    private MapViewModel? _map;

    /// <summary>The map of the open game folder's world.</summary>
    public MapViewModel Map => _map ??= CreateMap();

    /// <summary>Shows the map rather than the files.</summary>
    [ObservableProperty]
    public partial bool IsMapMode { get; set; }

    partial void OnIsMapModeChanged(bool value)
    {
        if (value)
        {
            _ = Map.EnsureLoadedAsync();
        }
    }

    /// <summary>
    /// Shows an archive entry in a preview tab: opens the archive if needed, selects the entry
    /// in its category and shows the tab. Returns false (and says why) if it cannot.
    /// </summary>
    public async Task<bool> ShowEntryAsync(string archivePath, long offset, PreviewTab tab, string name)
    {
        OpenedFileViewModel? file = FindFile(archivePath);
        if (file is null)
        {
            OpenFiles([archivePath], remember: false);
            file = FindFile(archivePath);
            if (file is null)
            {
                return false;
            }
        }

        if (file.Index is null)
        {
            Status = $"Opening {file.Name} to show {name}…";
            await file.WhenScanned;
        }

        if (file.Index is not { } index)
        {
            Status = $"{file.Name} could not be scanned, so {name} cannot be shown.";
            return false;
        }

        foreach (FolderNodeViewModel folder in _folders.Values)
        {
            if (file.Path.StartsWith(folder.Path + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                folder.IsExpanded = true;
            }
        }

        EntryCategory? category = index.Entries.FirstOrDefault(e => e.Offset == offset)?.Category;
        file.IsExpanded = true;
        SelectedNode = (object?)file.Categories.FirstOrDefault(c => c.Category == category) ?? file;
        if (file.SelectEntryAt(offset) is not { } row)
        {
            Status = $"{file.Name} has no entry at {Format.Offset(offset)} any more; it may have changed since the map was read.";
            return false;
        }

        // A clip dictionary is typed after the scan: the sidebar shows the category the row is in.
        if (row.Entry.Category != category && file.Categories.FirstOrDefault(c => c.Category == row.Entry.Category) is { } shown)
        {
            SelectedNode = shown;
        }

        RevealRequested?.Invoke(this, row);
        await file.ShowTabAsync(tab);
        Status = $"Showing {name} in {file.Name}.";
        return true;
    }

    private MapViewModel CreateMap()
    {
        var map = new MapViewModel(
            ScanCache is null ? null : new WorldCache(WorldCache.DefaultDirectory),
            ScanCache,
            () => Names,
            () => Textures,
            world => new OpenedWorldArchives(world, OpenArchives(), ScanCache),
            ScanCache is null ? null : new MapBookmarkStore(MapBookmarkStore.DefaultPath))
        {
            PrepareTextures = () => Textures.BuildPendingAsync(),
        };
        map.Physics = Physics;
        // Through the navigator, so Back returns to the placement.
        map.OpenModelRequested += async (_, user) =>
            await Navigator.GoAsync(new Search.ModelTarget(user.ArchivePath, user.EntryOffset, user.Drawable, user.Name));
        map.OpenMapFileRequested += async (_, file) =>
            await Navigator.GoAsync(new Search.EntryTarget(file.ArchivePath, file.Offset, file.Name, EntryCategory.Metadata));
        return map;
    }

    /// <summary>The archives open and scanned now, by path: the map reads models through them rather than opening them again.</summary>
    private Dictionary<string, OpenWorldArchive> OpenArchives()
    {
        var open = new Dictionary<string, OpenWorldArchive>(StringComparer.OrdinalIgnoreCase);
        foreach (OpenedFileViewModel file in Files)
        {
            if (file.FileSource is { } source && file.Index is { } index)
            {
                open[file.Path] = new OpenWorldArchive(source, index);
            }
        }

        return open;
    }

    /// <summary>The world's archives: the app's open ones where it has them, the others opened for the map.</summary>
    private sealed class OpenedWorldArchives(WorldIndex world, Dictionary<string, OpenWorldArchive> open, ScanCache? scanCache) : IWorldArchiveSource, IDisposable
    {
        private readonly FileWorldArchives _others = new(world, scanCache);

        public OpenWorldArchive? Open(int archive) =>
            (uint)archive < (uint)world.Archives.Count && open.TryGetValue(Path.GetFullPath(world.Archives[archive].Path), out OpenWorldArchive? known)
                ? known
                : _others.Open(archive);

        public void Dispose() => _others.Dispose();
    }
}
