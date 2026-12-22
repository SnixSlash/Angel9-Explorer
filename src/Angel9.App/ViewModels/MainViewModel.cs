using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.IO;
using Angel9.Core.Naming;
using Angel9.Formats.Textures;

namespace Angel9.App.ViewModels;

/// <param name="cache">Where scan results are kept between runs; null to always scan.</param>
/// <param name="nameStore">The folder of name lists; null for none.</param>
/// <param name="recent">Where the recently opened files are kept; null to keep none.</param>
/// <param name="usage">Finds which models use which textures; by default one that caches nothing.</param>
public sealed partial class MainViewModel(ScanCache? cache, NameStore? nameStore = null, RecentFiles? recent = null, TextureUsageViewModel? usage = null, AnimationCatalogueViewModel? animations = null, PhysicsCatalogueViewModel? physics = null) : ObservableObject, IDisposable
{
    private const string IdleStatus = "Ready";

    /// <summary>Uses the scan cache, the usage cache and the name lists in their default folders.</summary>
    public MainViewModel()
        : this(new ScanCache(ScanCache.DefaultDirectory), new NameStore(NameStore.DefaultDirectory), new RecentFiles(RecentFiles.DefaultPath), new TextureUsageViewModel(), new AnimationCatalogueViewModel(), new PhysicsCatalogueViewModel())
    {
    }

    private TextureUsageViewModel? _usage;

    /// <summary>The scan cache, for the map's own use of the archives (null when caching is off).</summary>
    private ScanCache? ScanCache => cache;

    /// <summary>
    /// Which models use which textures over every open archive, and where pool textures are.
    /// Built in the background as archives are scanned; its texture names join <see cref="Names"/>.
    /// </summary>
    public TextureUsageViewModel Usage
    {
        get
        {
            if (_usage is null)
            {
                _usage = usage ?? new TextureUsageViewModel(null, new Angel9.Formats.Naming.ContentNamer().Version);
                _usage.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(TextureUsageViewModel.Index))
                    {
                        _ = MergeNamesAsync();
                    }
                };
            }

            return _usage;
        }
    }

    private AnimationCatalogueViewModel? _animations;

    /// <summary>
    /// The clips of every open archive, catalogued in the background as archives are scanned. A
    /// ready catalogue names and types its archive's clip dictionaries in the entry list.
    /// </summary>
    public AnimationCatalogueViewModel Animations
    {
        get
        {
            if (_animations is null)
            {
                _animations = animations ?? new AnimationCatalogueViewModel(null);
                _animations.CatalogueReady += catalogue => FindFile(catalogue.ArchivePath)?.ApplyCatalogue(catalogue);
            }

            return _animations;
        }
    }

    private PhysicsCatalogueViewModel? _physics;

    /// <summary>
    /// The collision bounds, navmesh tiles and road graph of every open archive, catalogued in the
    /// background as archives are scanned. A ready catalogue types its archive's entries.
    /// </summary>
    public PhysicsCatalogueViewModel Physics
    {
        get
        {
            if (_physics is null)
            {
                _physics = physics ?? new PhysicsCatalogueViewModel(null);
                _physics.CatalogueReady += catalogue => FindFile(catalogue.ArchivePath)?.ApplyPhysics(catalogue);
            }

            return _physics;
        }
    }

    // The names from the name lists, before the usage index's are added.
    private NameDictionary _listNames = NameDictionary.Empty;
    private int _namesVersion;

    /// <summary>Raised when something should be scrolled into view: an entry row after a jump to a model.</summary>
    public event EventHandler<object>? RevealRequested;

    /// <summary>Finishes when the names last asked for are in <see cref="Names"/>; for tests.</summary>
    public Task NamesMerged { get; private set; } = Task.CompletedTask;

    /// <summary>The name lists' names plus the texture names the usage index found, in the background.</summary>
    private Task MergeNamesAsync() => NamesMerged = MergeNamesCoreAsync();

    private async Task MergeNamesCoreAsync()
    {
        int version = ++_namesVersion;
        NameDictionary lists = _listNames;
        TextureUsageIndex index = Usage.Index;
        NameDictionary merged = index.NameCount == 0 ? lists : await Task.Run(() =>
        {
            // On top of the lists rather than a copy of them: the community lists hold a million names.
            var names = new NameDictionary(lists);
            names.AddRange(index.Names);
            return names;
        });
        if (version == _namesVersion)
        {
            Names = merged;
        }
    }

    /// <summary>
    /// Shows a model that uses a texture: opens its archive if needed, selects the entry and the
    /// drawable, and shows the Model tab. Returns false (and says why) if it cannot.
    /// </summary>
    public async Task<bool> ShowModelAsync(TextureUser user)
    {
        OpenedFileViewModel? file = FindFile(user.ArchivePath);
        if (file is null)
        {
            OpenFiles([user.ArchivePath], remember: false);
            file = FindFile(user.ArchivePath);
            if (file is null)
            {
                return false; // OpenFiles said why
            }
        }

        if (file.Index is null)
        {
            Status = $"Opening {file.Name} to show {user.Name}…";
            await file.WhenScanned;
        }

        if (file.Index is null)
        {
            Status = $"{file.Name} could not be scanned, so {user.Name} cannot be shown.";
            return false;
        }

        // The archive's models, then the entry, in the Archives tab, unfolded down to the archive.
        foreach (FolderNodeViewModel folder in _folders.Values)
        {
            if (file.Path.StartsWith(folder.Path + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                folder.IsExpanded = true;
            }
        }

        file.IsExpanded = true;
        SelectedNode = (object?)file.Categories.FirstOrDefault(c => c.Category == EntryCategory.Models) ?? file;
        if (file.SelectEntryAt(user.EntryOffset) is not { } row)
        {
            Status = $"{file.Name} has no entry at {Format.Offset(user.EntryOffset)} any more; it may have changed since the usage index was built.";
            return false;
        }

        RevealRequested?.Invoke(this, row);
        await file.ShowTabAsync(PreviewTab.Model);
        if (file.ModelPreview.Drawables.FirstOrDefault(d => d.Info.Index == user.Drawable) is { } drawable)
        {
            file.ModelPreview.SelectedDrawable = drawable;
            RevealRequested?.Invoke(this, drawable);
        }

        Status = $"Showing {user.Name} in {file.Name}.";
        return true;
    }

    /// <summary>
    /// Shows a pool texture: in the pools already shown if they hold it, otherwise in the folder of
    /// pools it is in, selected and scrolled into view. Returns false (and says why) if no open
    /// pool holds it.
    /// </summary>
    public async Task<bool> ShowTextureAsync(ulong key, string? name = null)
    {
        string shown = name ?? Names.Find(key) ?? $"0x{key:X16}";
        if (Usage.Pools.Find(key) is not { } location)
        {
            Status = Usage.IsBuilding && Usage.Pools.Count == 0
                ? $"Still finding the textures in the pools; try {shown} again in a moment."
                : $"No open texture pool holds {shown}.";
            return false;
        }

        bool Holds(PoolNodeViewModel pool) => string.Equals(pool.Path, location.PoolPath, StringComparison.OrdinalIgnoreCase);
        object? target = SelectedPoolNode switch
        {
            PoolLibraryViewModel all when all.Categories.Any(c => c.Pools.Any(Holds)) => all,
            PoolCategoryViewModel category when category.Pools.Any(Holds) => category,
            PoolNodeViewModel pool when Holds(pool) => pool,
            _ => Pools.Categories.FirstOrDefault(c => c.Pools.Any(Holds)),
        };
        if (target is null)
        {
            Status = $"{shown} is in {ModelPreviewViewModel.PoolPlace(location).Place}, which is not listed in the Texture pools tab.";
            return false;
        }

        SelectedNode = target;
        if (SelectedFile is not { } file)
        {
            return false;
        }

        await file.ShowTabAsync(PreviewTab.Textures);
        if (file.TexturePreview.SelectKey(key) is not { } row)
        {
            Status = $"{shown} should be at {ModelPreviewViewModel.PoolPlace(location).Place}, but that pool does not list it.";
            return false;
        }

        Status = $"Showing {row.Name} in {ModelPreviewViewModel.PoolPlace(location).Folder}.";
        return true;
    }

    private OpenedFileViewModel? FindFile(string path)
    {
        string full = Path.GetFullPath(path);
        return Files.FirstOrDefault(f => string.Equals(f.Path, full, StringComparison.OrdinalIgnoreCase));
    }

    private void OnFileScanned(object? sender, EventArgs e)
    {
        if (sender is OpenedFileViewModel { FileSource: { } source, Index: { } index })
        {
            Usage.AddArchive(source, index);
            Animations.AddArchive(source, index);
            SearchIndex.AddArchive(source, index);
            Physics.AddArchive(source, index);
            Audio.AddArchive(source, index);
        }
    }

    /// <summary>The most files one folder opens, so a wrong pick does not open thousands.</summary>
    public const int MaxFolderFiles = 200;

    public ObservableCollection<OpenedFileViewModel> Files { get; } = [];

    [ObservableProperty]
    public partial OpenedFileViewModel? SelectedFile { get; set; }

    /// <summary>What is selected in the sidebar: a file, or one of its categories.</summary>
    [ObservableProperty]
    public partial object? SelectedNode { get; set; }

    /// <summary>Files and folders opened before, newest first.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<string> RecentPaths { get; set; } = recent?.Load() ?? [];

    public bool HasFiles => Files.Count > 0 || _pools?.PoolCount > 0;

    public bool HasRecent => RecentPaths.Count > 0;

    public string WindowTitle => SelectedFile is { } file ? $"{file.Name} – Angel9"
        : IsHomeShown && OpenedFolder is { } folder ? $"{Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar))} – Angel9"
        : "Angel9";

    /// <summary>Textures are exported as PNG (true) or DDS.</summary>
    [ObservableProperty]
    public partial bool ExportTexturesAsPng { get; set; } = true;

    public Angel9.Formats.Export.ExportOptions ExportOptions => new()
    {
        Models = ExportModelFormat,
        Textures = ExportTexturesAsPng ? Angel9.Formats.Export.TextureFileFormat.Png : Angel9.Formats.Export.TextureFileFormat.Dds,
    };

    /// <summary>
    /// Opens the archives in a folder and the folders below it, such as a game install, and lists
    /// the folder's texture pools in the sidebar's "Texture pools" section.
    /// </summary>
    public void OpenFolder(string folder)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MatchCasing = MatchCasing.CaseInsensitive };
        List<string> found;
        List<string> pools;
        try
        {
            found = [.. Directory.EnumerateFiles(folder, "*.rpf", options).Order(StringComparer.OrdinalIgnoreCase).Take(MaxFolderFiles + 1)];
            pools = [.. Directory.EnumerateFiles(folder, "*.ttpf", options)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = $"Could not open {folder}: {ex.Message}";
            return;
        }

        if (found.Count == 0 && pools.Count == 0)
        {
            Status = $"No .rpf archives or .ttpf pools in {folder}.";
            return;
        }

        AddPools(pools);
        if (found.Count == 0)
        {
            // Only pools: show them all together.
            Remember([folder]);
            SelectedNode = Pools;
            return;
        }

        bool tooMany = found.Count > MaxFolderFiles;
        OpenFiles(found.Take(MaxFolderFiles), remember: false, select: false);

        // A game folder opens many archives: they start folded, and the overview shows what they hold.
        var opened = new HashSet<string>(found.Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase);
        foreach (OpenedFileViewModel file in Files.Where(f => opened.Contains(f.Path)))
        {
            file.IsExpanded = false;
        }

        Remember([folder]);
        OpenedFolder = Path.GetFullPath(folder);

        // A game folder: its world can be explored on the map.
        Map.SetGameFolder(folder);
        ShowHome();
        if (tooMany)
        {
            Status = $"Opened the first {MaxFolderFiles} files in {folder}; open a smaller folder for the rest.";
        }
    }

    /// <summary>Opens a recent entry, a file or a folder.</summary>
    public void OpenRecent(string path)
    {
        if (Directory.Exists(path))
        {
            OpenFolder(path);
        }
        else if (File.Exists(path))
        {
            OpenFiles([path]);
        }
        else
        {
            Status = $"{path} is no longer there.";
        }
    }

    private void Remember(IEnumerable<string> paths)
    {
        if (recent is not null)
        {
            RecentPaths = recent.Add(paths);
        }
    }

    /// <summary>The status bar text: the selected file's status, or the last general message.</summary>
    [ObservableProperty]
    public partial string Status { get; set; } = IdleStatus;

    /// <summary>Known names, shared by every open file.</summary>
    [ObservableProperty]
    public partial NameDictionary Names { get; set; } = NameDictionary.Empty;

    public string? NamesFolder => nameStore?.Directory;

    /// <summary>Opens each path, or selects it if it is already open. Archives are scanned straight away.</summary>
    /// <param name="remember">Add the files to the recent list.</param>
    /// <param name="select">Select the last of them; a folder shows the overview instead.</param>
    public void OpenFiles(IEnumerable<string> paths, bool remember = true, bool select = true)
    {
        OpenedFileViewModel? last = null;
        string? error = null;
        var opened = new List<string>();

        foreach (string path in paths)
        {
            string fullPath = Path.GetFullPath(path);
            OpenedFileViewModel? file = Files.FirstOrDefault(
                f => string.Equals(f.Path, fullPath, StringComparison.OrdinalIgnoreCase));

            if (file is null)
            {
                FileByteSource? source = null;
                try
                {
                    source = new FileByteSource(fullPath);
                    Textures.Remove(NearbyKey(fullPath)); // opened now, so no longer looked in as a nearby pool
                    file = new OpenedFileViewModel(FileProbe.Probe(fullPath, source), source, cache) { Names = Names, Textures = Textures, Usage = Usage, Animations = Animations, Physics = Physics };
                    file.Scanned += OnFileScanned;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    source?.Dispose();
                    error = $"Could not open {Path.GetFileName(fullPath)}: {ex.Message}";
                    continue;
                }

                Files.Add(file);
                opened.Add(fullPath);
                if (file.IsArchive)
                {
                    // Runs in the background and reports through the file's own status.
                    _ = file.ScanAsync();
                    AddNearbyPools(fullPath);
                    IReadOnlyList<string> nearby = TextureLibrary.NearbyPools(fullPath);
                    Pools.Add(nearby);
                    Usage.AddPools(nearby);
                }
            }

            last = file;
        }

        // The sidebar lists the files before one of them is selected there.
        SyncSidebar();
        if (last is not null && select)
        {
            SelectedFile = last;
        }

        if (remember && opened.Count > 0)
        {
            Remember(opened);
        }

        SyncSidebar();

        if (error is not null)
        {
            Status = error;
        }
    }

    /// <summary>Scans the selected archive again, ignoring and then replacing its cached scan results.</summary>
    public Task RescanSelectedAsync() => SelectedFile?.ScanAsync(rescan: true) ?? Task.CompletedTask;

    /// <summary>Reads every list in the names folder, in the background.</summary>
    public async Task LoadNamesAsync()
    {
        if (nameStore is null)
        {
            return;
        }

        NameDictionary names = await Task.Run(() => nameStore.Load());
        _listNames = names;
        await MergeNamesAsync();
        Status = names.Count == 0
            ? $"No names loaded yet. Add name lists or harvest an archive (Names menu); they are kept in {nameStore.Directory}."
            : nameStore.Lists().Count is var lists && lists == 1
                ? $"{names.Count:N0} names loaded from 1 list."
                : $"{names.Count:N0} names loaded from {lists:N0} lists.";
    }

    /// <summary>Copies name lists into the names folder, so they load every time, and reloads.</summary>
    public async Task AddNameListsAsync(IEnumerable<string> paths)
    {
        if (nameStore is null)
        {
            return;
        }

        int copied = 0;
        foreach (string path in paths)
        {
            try
            {
                var names = new NameDictionary();
                using (var reader = new StreamReader(path))
                {
                    names.AddLines(reader);
                }

                nameStore.Save(Path.GetFileNameWithoutExtension(path), names.Names);
                copied++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Status = $"Could not add {Path.GetFileName(path)}: {ex.Message}";
            }
        }

        if (copied > 0)
        {
            await LoadNamesAsync();
        }
    }

    /// <summary>Collects candidate names from everything in the selected archive, saves them as a list, and reloads.</summary>
    public async Task HarvestSelectedAsync()
    {
        if (nameStore is null || SelectedFile is not { IsArchive: true } file)
        {
            Status = "Select an archive to harvest names from.";
            return;
        }

        SortedSet<string>? found = await file.HarvestNamesAsync();
        if (found is null)
        {
            return;
        }

        string path = nameStore.Save($"harvested-{Path.GetFileNameWithoutExtension(file.Name)}", found);
        int before = Names.Count;
        await LoadNamesAsync();
        Status = $"Harvested {found.Count:N0} candidate names from {file.Name} into {Path.GetFileName(path)}; {Names.Count - before:N0} were new.";
    }

    public void CloseSelectedFile()
    {
        if (SelectedFile is not { } file)
        {
            return;
        }

        int index = Files.IndexOf(file);
        if (index < 0)
        {
            Status = "Pools listed under Texture pools stay listed; close the archives instead.";
            return;
        }

        Files.RemoveAt(index);
        if (Files.Count == 0)
        {
            OpenedFolder = null;
            IsHomeShown = false;
        }

        SelectedFile = Files.Count == 0 ? null : Files[Math.Min(index, Files.Count - 1)];
        file.Scanned -= OnFileScanned;
        Usage.RemoveArchive(file.Path);
        Animations.RemoveArchive(file.Path);
        _search?.RemoveArchive(file.Path);
        Physics.RemoveArchive(file.Path);
        file.Dispose();
        SyncSidebar();
    }

    public void Dispose()
    {
        foreach (OpenedFileViewModel file in Files)
        {
            file.Dispose();
        }

        foreach (OpenedFileViewModel file in _pools?.MadeFiles() ?? [])
        {
            file.Dispose();
        }

        Textures.Dispose();
        _search?.Dispose();
        _usage?.Dispose();
        _map?.Dispose();
        _animations?.Dispose();
        _physics?.Dispose();
        _audio?.Dispose();
        _jobs?.Dispose();
    }

    /// <summary>Texture sources for models: open archives and pools, and the pools near open archives.</summary>
    public TextureLibrary Textures { get; } = new();

    private static string NearbyKey(string path) => "nearby:" + path.ToUpperInvariant();

    /// <summary>Looks in the .ttpf pools near an archive too (beside it and in data/ttdb folders), as other tools do; they are only opened once a model needs them.</summary>
    private void AddNearbyPools(string archivePath)
    {
        foreach (string pool in TextureLibrary.NearbyPools(archivePath))
        {
            bool open = Files.Any(f => string.Equals(f.Path, pool, StringComparison.OrdinalIgnoreCase));
            if (!open && !Textures.Contains(NearbyKey(pool)))
            {
                string name = TextureLibrary.PoolName(pool);
                Textures.AddLater(NearbyKey(pool), name, (_, _) => SourceTextureLookup.OpenPool(pool, name));
            }
        }
    }

    partial void OnNamesChanged(NameDictionary value)
    {
        foreach (OpenedFileViewModel file in Files.Concat(_pools?.MadeFiles() ?? []))
        {
            file.Names = value;
        }
    }

    partial void OnSelectedFileChanged(OpenedFileViewModel? oldValue, OpenedFileViewModel? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.PropertyChanged -= OnSelectedFilePropertyChanged;
        }

        if (newValue is not null)
        {
            newValue.PropertyChanged += OnSelectedFilePropertyChanged;
        }

        Status = newValue?.StatusText ?? IdleStatus;
        if (newValue is not null)
        {
            IsHomeShown = false;
        }

        OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(ShowsFile));
        OnPropertyChanged(nameof(ShowsNothing));

        // Keep the sidebar on this file, unless a row standing for it (one of its categories, a pool) is already selected.
        bool shown = SelectedNode switch
        {
            CategoryNodeViewModel node => node.File == newValue,
            IFileNode node => node.File == newValue,
            _ => false,
        };
        if (newValue is null || !shown)
        {
            SelectedNode = newValue;
        }

        SyncSidebar();
    }

    partial void OnSelectedNodeChanged(object? value)
    {
        switch (value)
        {
            case OpenedFileViewModel file:
                SelectedFile = file;
                file.Category = null;
                file.IsExpanded = true;
                break;
            case CategoryNodeViewModel node:
                SelectedFile = node.File;
                node.File.Category = node.Category;
                break;
            case IFileNode node:
                try
                {
                    SelectedFile = node.OpenFile();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Status = $"Could not open {node}: {ex.Message}";
                }

                break;
        }

        // Show the row in its tab, and that tab.
        if (value is PoolLibraryViewModel or PoolCategoryViewModel or PoolNodeViewModel)
        {
            SelectedPoolNode = value;
            SidebarTab = SidebarTab.Pools;
        }
        else if (value is not null)
        {
            SelectedArchiveNode = value;
            SidebarTab = SidebarTab.Archives;
        }
    }

    /// <summary>The sidebar's tab: the open archives, or the texture pools found.</summary>
    [ObservableProperty]
    public partial SidebarTab SidebarTab { get; set; }

    /// <summary>The Archives tab's rows: the open files in the folders they are in.</summary>
    public ObservableCollection<object> ArchiveItems { get; } = [];

    /// <summary>The Texture pools tab's rows: all pools together, then each folder of pools.</summary>
    public ObservableCollection<object> PoolItems { get; } = [];

    /// <summary>The row selected in the Archives tab, kept while the other tab is shown.</summary>
    [ObservableProperty]
    public partial object? SelectedArchiveNode { get; set; }

    /// <summary>The row selected in the Texture pools tab, kept while the other tab is shown.</summary>
    [ObservableProperty]
    public partial object? SelectedPoolNode { get; set; }

    public bool HasArchives => Files.Count > 0;

    public bool HasPools => _pools?.PoolCount > 0;

    /// <summary>The tab shown, as an index for the tab control.</summary>
    public int SidebarTabIndex
    {
        get => (int)SidebarTab;
        set => SidebarTab = (SidebarTab)value;
    }

    public string ArchivesTabTitle => Files.Count == 0 ? "Archives" : $"Archives ({Files.Count:N0})";

    public string PoolsTabTitle => _pools is not { PoolCount: > 0 } pools ? "Texture pools" : $"Texture pools ({pools.PoolCount:N0})";

    partial void OnSelectedArchiveNodeChanged(object? value)
    {
        if (value is not null && SidebarTab == SidebarTab.Archives && !ReferenceEquals(value, SelectedNode))
        {
            SelectedNode = value;
        }
    }

    partial void OnSelectedPoolNodeChanged(object? value)
    {
        if (value is not null && SidebarTab == SidebarTab.Pools && !ReferenceEquals(value, SelectedNode))
        {
            SelectedNode = value;
        }
    }

    /// <summary>Switching tabs shows what was selected there last: an archive, or (at first) all pools together.</summary>
    partial void OnSidebarTabChanged(SidebarTab value)
    {
        OnPropertyChanged(nameof(SidebarTabIndex));
        object? node = value == SidebarTab.Archives
            ? SelectedArchiveNode ?? Files.FirstOrDefault()
            : SelectedPoolNode ?? (Pools.PoolCount > 0 ? Pools : null);
        if (node is not null && !ReferenceEquals(node, SelectedNode))
        {
            SelectedNode = node;
        }
    }

    private PoolLibraryViewModel? _pools;

    /// <summary>Every texture pool found in opened folders and near opened archives, by folder.</summary>
    public PoolLibraryViewModel Pools => _pools ??= new PoolLibraryViewModel(OpenPoolSet, OpenPool);

    /// <summary>Lists pools in the Texture pools tab.</summary>
    public void AddPools(IEnumerable<string> paths)
    {
        string[] list = [.. paths];
        Pools.Add(list);
        Usage.AddPools(list);
        SyncSidebar();
    }

    // The folder rows made so far, by path, so their expansion survives the tree being rebuilt.
    private readonly Dictionary<string, FolderNodeViewModel> _folders = new(StringComparer.OrdinalIgnoreCase);
    private string[] _treeFiles = [];

    /// <summary>Puts both tabs' rows in line with the open files and the pools found.</summary>
    private void SyncSidebar()
    {
        string[] files = [.. Files.Select(f => f.Path)];
        if (!files.SequenceEqual(_treeFiles, StringComparer.OrdinalIgnoreCase))
        {
            _treeFiles = files;
            object? selected = SelectedArchiveNode;
            Replace(ArchiveItems, BuildArchiveTree());

            // The tree dropped its selection with the old rows; put it back if the row is still there.
            SelectedArchiveNode = null;
            SelectedArchiveNode = selected is OpenedFileViewModel file && !Files.Contains(file) ? null : selected;
        }

        List<object> pools = Pools.PoolCount == 0 ? [] : [Pools, .. Pools.Categories];
        if (!pools.SequenceEqual(PoolItems))
        {
            Replace(PoolItems, pools);
        }

        OnPropertyChanged(nameof(HasFiles));
        OnPropertyChanged(nameof(ArchivesTabTitle));
        OnPropertyChanged(nameof(HasArchives));
        OnPropertyChanged(nameof(HasPools));
        OnPropertyChanged(nameof(PoolsTabTitle));
    }

    private static void Replace(ObservableCollection<object> list, IEnumerable<object> items)
    {
        list.Clear();
        foreach (object item in items)
        {
            list.Add(item);
        }
    }

    /// <summary>
    /// The open files arranged as on disk, below the folder they all share: in a game folder,
    /// the main archives at the top and the packs' archives under pack/&lt;name&gt;.
    /// Folders come before files, each in name order.
    /// </summary>
    private List<object> BuildArchiveTree()
    {
        foreach (FolderNodeViewModel folder in _folders.Values)
        {
            folder.Children.Clear();
        }

        string root = CommonFolder(Files.Select(f => f.Path));
        var topFolders = new List<FolderNodeViewModel>();
        var topFiles = new List<object>();
        foreach (OpenedFileViewModel file in Files.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase))
        {
            string folder = Path.GetDirectoryName(file.Path) ?? root;
            string relative = root.Length == 0 ? "." : Path.GetRelativePath(root, folder);
            if (relative == ".")
            {
                topFiles.Add(file);
                continue;
            }

            FolderNodeViewModel? parent = null;
            string path = root;
            foreach (string part in relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            {
                path = Path.Combine(path, part);
                if (!_folders.TryGetValue(path, out FolderNodeViewModel? node))
                {
                    node = _folders[path] = new FolderNodeViewModel(path, part);
                }

                if (parent is null)
                {
                    if (!topFolders.Contains(node))
                    {
                        topFolders.Add(node);
                    }
                }
                else if (!parent.Children.Contains(node))
                {
                    InsertFolder(parent.Children, node);
                }

                parent = node;
            }

            parent!.Children.Add(file);
        }

        foreach (FolderNodeViewModel folder in _folders.Values)
        {
            folder.Changed();
        }

        List<object> top = [.. topFolders.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase), .. topFiles];
        Flatten(top);
        return top;
    }

    /// <summary>
    /// A folder holding just one archive (as each pack folder does: pack/core_bvh4/core_bvh4.rpf)
    /// shows the archive in its place, folders still before files.
    /// </summary>
    private static void Flatten(IList<object> items)
    {
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is not FolderNodeViewModel folder)
            {
                continue;
            }

            Flatten(folder.Children);
            if (folder.Children is [OpenedFileViewModel only])
            {
                items[i] = only;
            }
        }

        // Folders first, then files, each in name order, as before.
        object[] sorted =
        [
            .. items.OfType<FolderNodeViewModel>().OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase),
            .. items.OfType<OpenedFileViewModel>().OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase),
        ];
        for (int i = 0; i < sorted.Length; i++)
        {
            if (!ReferenceEquals(items[i], sorted[i]))
            {
                items[i] = sorted[i];
            }
        }
    }

    /// <summary>Puts a folder after the other folders in name order, ahead of the files.</summary>
    private static void InsertFolder(IList<object> children, FolderNodeViewModel folder)
    {
        int at = 0;
        while (at < children.Count && children[at] is FolderNodeViewModel other && string.Compare(other.Name, folder.Name, StringComparison.OrdinalIgnoreCase) < 0)
        {
            at++;
        }

        children.Insert(at, folder);
    }

    /// <summary>One pool, opened from the sidebar. Models already look in it as a nearby pool.</summary>
    private OpenedFileViewModel OpenPool(PoolNodeViewModel node)
    {
        var source = new FileByteSource(node.Path);
        return new OpenedFileViewModel(FileProbe.Probe(node.Path, source), source, cache: null, offerTextures: false)
        {
            Names = Names,
            Textures = Textures,
            Usage = Usage,
        };
    }

    /// <summary>Several pools as one texture set.</summary>
    private OpenedFileViewModel OpenPoolSet(string name, IReadOnlyList<PoolNodeViewModel> pools)
    {
        string folder = CommonFolder(pools.Select(p => p.Path));
        OpenedFileViewModel set = OpenedFileViewModel.ForPoolSet(name, folder, [.. pools.Select(p => (p.Path, p.Title))]);
        set.Names = Names;
        set.Textures = Textures;
        set.Usage = Usage;
        return set;
    }

    /// <summary>The deepest folder that holds all of <paramref name="paths"/>.</summary>
    public static string CommonFolder(IEnumerable<string> paths)
    {
        string? common = null;
        foreach (string path in paths)
        {
            string folder = Path.GetDirectoryName(path) ?? path;
            while (common is not null && !folder.StartsWith(common, StringComparison.OrdinalIgnoreCase))
            {
                common = Path.GetDirectoryName(common);
            }

            common = common is null ? folder : common;
            if (string.IsNullOrEmpty(common))
            {
                return string.Empty;
            }
        }

        return common ?? string.Empty;
    }

    partial void OnRecentPathsChanged(IReadOnlyList<string> value) => OnPropertyChanged(nameof(HasRecent));

    partial void OnExportTexturesAsPngChanged(bool value) => OnPropertyChanged(nameof(ExportOptions));

    private void OnSelectedFilePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(OpenedFileViewModel.StatusText) && sender is OpenedFileViewModel file)
        {
            Status = file.StatusText;
        }
    }
}
