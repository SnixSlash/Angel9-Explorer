using System.Collections.ObjectModel;
using System.Numerics;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Angel9.Core.IO;
using Angel9.Formats.Search;
using Angel9.Formats.Textures;
using Angel9.Render.World;

namespace Angel9.App.ViewModels.Search;

/// <summary>
/// Goes to places (<see cref="NavTarget"/>) and remembers the way: Back returns to where you
/// were before a jump (whatever you then had selected), Forward undoes Back, as in a browser.
/// Every jump also joins the recent items, kept between runs.
/// </summary>
public sealed partial class Navigator : ObservableObject
{
    public const int MaxHistory = 100;

    /// <summary>How long a clip waits for the model of its rig to be read and given its skeleton.</summary>
    private static readonly TimeSpan RigWait = TimeSpan.FromSeconds(20);
    public const int MaxRecent = 30;

    private readonly MainViewModel _main;
    private readonly RecentItemStore? _store;
    private readonly List<NavTarget> _back = [];
    private readonly List<NavTarget> _forward = [];

    public Navigator(MainViewModel main, RecentItemStore? store)
    {
        _main = main;
        _store = store;
        foreach (NavTarget target in store?.Load() ?? [])
        {
            Recent.Add(target);
        }
    }

    /// <summary>Places jumped to, newest first.</summary>
    public ObservableCollection<NavTarget> Recent { get; } = [];

    public bool CanGoBack => _back.Count > 0;

    public bool CanGoForward => _forward.Count > 0;

    public string BackTip => _back.Count > 0 ? $"Back to {_back[^1].Title} ({_back[^1].Kind}). Alt+Left or the mouse's back button." : "Back: returns to where you were before a jump (Alt+Left).";

    public string ForwardTip => _forward.Count > 0 ? $"Forward to {_forward[^1].Title} ({_forward[^1].Kind}). Alt+Right." : "Forward: undoes Back (Alt+Right).";

    /// <summary>Finishes when the last jump has arrived; for tests.</summary>
    public Task Navigating { get; private set; } = Task.CompletedTask;

    /// <summary>Asks the view to select a string in the Text tab once it shows.</summary>
    public event EventHandler<TextTarget>? TextRevealRequested;

    /// <summary>Goes to <paramref name="target"/>, remembering where you were for Back.</summary>
    public Task<bool> GoAsync(NavTarget target)
    {
        NavTarget? here = Locate();
        if (here is not null && !Equals(here, target) && (_back.Count == 0 || !Equals(_back[^1], here)))
        {
            Push(_back, here);
        }

        _forward.Clear();
        Changed();
        AddRecent(target);
        Task<bool> going = OpenAsync(target);
        Navigating = going;
        return going;
    }

    /// <summary>
    /// Remembers where the app is now for Back, before a move that is not a jump to a place
    /// (a category or the map from the overview).
    /// </summary>
    public void RememberHere()
    {
        if (Locate() is { } here && (_back.Count == 0 || !Equals(_back[^1], here)))
        {
            Push(_back, here);
            _forward.Clear();
            Changed();
        }
    }

    [RelayCommand(CanExecute = nameof(CanGoBack), AllowConcurrentExecutions = true)]
    public Task BackAsync() => Step(_back, _forward);

    [RelayCommand(CanExecute = nameof(CanGoForward), AllowConcurrentExecutions = true)]
    public Task ForwardAsync() => Step(_forward, _back);

    private Task Step(List<NavTarget> from, List<NavTarget> to)
    {
        if (from.Count == 0)
        {
            return Task.CompletedTask;
        }

        NavTarget target = from[^1];
        from.RemoveAt(from.Count - 1);
        if (Locate() is { } here && !Equals(here, target))
        {
            Push(to, here);
        }

        Changed();
        Task<bool> going = OpenAsync(target);
        Navigating = going;
        return going;
    }

    private static void Push(List<NavTarget> stack, NavTarget target)
    {
        stack.Add(target);
        if (stack.Count > MaxHistory)
        {
            stack.RemoveAt(0);
        }
    }

    private void Changed()
    {
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
        OnPropertyChanged(nameof(BackTip));
        OnPropertyChanged(nameof(ForwardTip));
        BackCommand.NotifyCanExecuteChanged();
        ForwardCommand.NotifyCanExecuteChanged();
    }

    private void AddRecent(NavTarget target)
    {
        if (target is HomeTarget)
        {
            return;
        }

        int at = Recent.IndexOf(target);
        if (at == 0)
        {
            return;
        }

        if (at > 0)
        {
            Recent.RemoveAt(at);
        }

        Recent.Insert(0, target);
        while (Recent.Count > MaxRecent)
        {
            Recent.RemoveAt(Recent.Count - 1);
        }

        _store?.Save(Recent);
    }

    /// <summary>Forgets the recent items.</summary>
    public void ClearRecent()
    {
        Recent.Clear();
        _store?.Save(Recent);
    }

    /// <summary>
    /// Where the app is now, as a place to come back to: the selected placement on the map; or
    /// in the files, the drawable, clip, texture or entry the shown tab is about.
    /// </summary>
    public NavTarget? Locate()
    {
        if (_main.IsMapMode)
        {
            MapViewModel map = _main.Map;
            if (map.Selected is { } placement && map.Info is { } info)
            {
                return new PlacementTarget(placement.IsProp, placement.Index, placement.Batch, info.Title, info.Position.X, info.Position.Y, info.Position.Z);
            }

            if (map.SelectedModel is { } model)
            {
                return new PlacedModelTarget(model.Hit.Hash, model.Name, model.Hit.Entities, model.Hit.Props);
            }

            return map.ShownMapFile is { } shown ? new MapFileTarget(shown.Hash, shown.Name, shown.ArchivePath, shown.EntryOffset) : null;
        }

        if (_main.IsHomeShown)
        {
            return HomeTarget.Instance;
        }

        if (_main.SelectedFile is not { } file)
        {
            return null;
        }

        var tab = (PreviewTab)file.PreviewTabIndex;
        if (!file.IsArchive)
        {
            // A pool or a set of pools.
            return tab == PreviewTab.Textures && file.TexturePreview.SelectedTexture is { Info.AssetKey: { } key } texture
                ? new PoolTextureTarget(key, texture.HasName ? texture.Name : null, texture.HasName ? null : texture.Name) // unnamed: "graphics #000118" says where it is
                : null;
        }

        if (file.SelectedEntry?.Entry is not { } entry)
        {
            return null;
        }

        return tab switch
        {
            PreviewTab.Model when file.ModelPreview.ShowingDictionary =>
                new ClipTarget(file.Path, entry.Offset, entry.DisplayName, file.ModelPreview.SelectedClip?.Name),
            PreviewTab.Model when file.ModelPreview.SelectedDrawable is { } drawable =>
                new ModelTarget(file.Path, entry.Offset, drawable.Info.Index, drawable.Name),
            PreviewTab.Media when file.MediaPreview.SelectedStream is { Stream.Id: not 0 } stream =>
                new SoundTarget(file.Path, entry.Offset, stream.Stream.Id, stream.Name, null),
            PreviewTab.Textures when file.TexturePreview.SelectedTexture is { } texture =>
                new DictionaryTextureTarget(file.Path, entry.Offset, entry.DisplayName, texture.Info.Index, texture.Name, texture.Info.AssetKey ?? 0),
            _ => new EntryTarget(file.Path, entry.Offset, entry.DisplayName, entry.Category),
        };
    }

    /// <summary>The container in the Media tab, then the stream selected once its streams are listed.</summary>
    private async Task<bool> OpenSoundAsync(SoundTarget sound)
    {
        _main.IsMapMode = false;
        if (!await _main.ShowEntryAsync(sound.ArchivePath, sound.ContainerOffset, PreviewTab.Media, sound.Name)
            || _main.OpenFileAt(sound.ArchivePath) is not { } file)
        {
            return false;
        }

        await file.MediaLoading;
        const uint idMask = 0x1FFF_FFFF;
        if (file.MediaPreview.Streams.FirstOrDefault(s => (s.Stream.Id & idMask) == (sound.Stream & idMask)) is not { } row)
        {
            _main.Status = $"{sound.Name} is not among the streams of this container any more.";
            return false;
        }

        file.MediaPreview.SelectedStream = row;
        _main.Status = $"Showing {sound.Name} ({row.Id}) in its container.";
        return true;
    }

    /// <summary>Shows a place; returns false (with the reason in the status bar) if it cannot.</summary>
    private async Task<bool> OpenAsync(NavTarget target)
    {
        try
        {
            switch (target)
            {
                case ModelTarget model:
                    _main.IsMapMode = false;
                    return await _main.ShowModelAsync(new TextureUser(model.ArchivePath, model.EntryOffset, model.Drawable, model.Name));

                case PoolTextureTarget texture:
                    _main.IsMapMode = false;
                    return await _main.ShowTextureAsync(texture.Key, texture.Name);

                case DictionaryTextureTarget texture:
                    return await OpenDictionaryTextureAsync(texture);

                case EntryTarget entry:
                    _main.IsMapMode = false;
                    return await _main.ShowEntryAsync(entry.ArchivePath, entry.Offset, entry.Tab, entry.Name);

                case TextTarget text:
                    _main.IsMapMode = false;
                    if (!await _main.ShowEntryAsync(text.ArchivePath, text.Offset, PreviewTab.Text, text.Table))
                    {
                        return false;
                    }

                    TextRevealRequested?.Invoke(this, text);
                    return true;

                case ClipTarget clip:
                    return await OpenClipAsync(clip);

                case PlacedModelTarget placed:
                    if (await MapReadyAsync() is not { } placedMap)
                    {
                        return false;
                    }

                    placedMap.ShowPlacedModel(placed.Hash, placed.Name);
                    return true;

                case PlacementTarget placement:
                    if (await MapReadyAsync() is not { } map)
                    {
                        return false;
                    }

                    return map.GoToPlacement(new WorldPlacement(placement.IsProp, placement.Index, placement.Batch), fly: true);

                case MapFileTarget mapFile:
                    if (await MapReadyAsync() is not { } fileMap)
                    {
                        return false;
                    }

                    if (!fileMap.ShowMapFile(mapFile.Hash, mapFile.ArchivePath, mapFile.EntryOffset, mapFile.Name))
                    {
                        _main.Status = $"The map has no map file {mapFile.Name} in {Path.GetFileName(mapFile.ArchivePath)}.";
                        return false;
                    }

                    return true;

                case SoundTarget sound:
                    return await OpenSoundAsync(sound);

                case HomeTarget:
                    _main.ShowHome();
                    return _main.IsHomeShown;

                case CoordinatesTarget point:
                    if (await MapReadyAsync() is not { } pointMap)
                    {
                        return false;
                    }

                    pointMap.GoToPoint(new Vector3(point.X, point.Y, point.Z ?? float.NaN));
                    _main.Status = $"Showing {point.Title} on the map.";
                    return true;

                default:
                    return false;
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException or UnauthorizedAccessException)
        {
            _main.Status = $"Could not show {target.Title}: {ex.Message}";
            return false;
        }
    }

    /// <summary>The map, shown and loaded; null (with the reason in the status bar) without a game folder.</summary>
    private async Task<MapViewModel?> MapReadyAsync()
    {
        MapViewModel map = _main.Map;
        if (!map.HasGame)
        {
            _main.Status = "Open a game folder first (File, then Open a game folder, or Ctrl+Shift+O): the map needs its levels.rpf.";
            return null;
        }

        _main.IsMapMode = true;
        await map.EnsureLoadedAsync();
        if (!map.IsReady)
        {
            _main.Status = map.StatusText;
            return null;
        }

        return map;
    }

    private async Task<bool> OpenDictionaryTextureAsync(DictionaryTextureTarget texture)
    {
        _main.IsMapMode = false;
        if (!await _main.ShowEntryAsync(texture.ArchivePath, texture.EntryOffset, PreviewTab.Textures, texture.Dictionary)
            || _main.OpenFileAt(texture.ArchivePath) is not { } file)
        {
            return false;
        }

        TexturePreviewViewModel preview = file.TexturePreview;
        TextureRowViewModel? row = texture.Key != 0 ? preview.SelectKey(texture.Key) : null;
        if (row is null && preview.Textures.FirstOrDefault(r => r.Info.Index == texture.Texture) is { } byIndex)
        {
            preview.Filter = string.Empty;
            preview.SelectedTexture = row = byIndex;
        }

        _main.Status = row is null
            ? $"{texture.Dictionary} has no texture {texture.Name} any more."
            : $"Showing {texture.Name} in {texture.Dictionary}.";
        return row is not null;
    }

    /// <summary>
    /// Plays a clip on a model that fits it: the model last shown with a skeleton if it does,
    /// otherwise a model of the rig the clip was made for, found by name; then selects the clip.
    /// </summary>
    private async Task<bool> OpenClipAsync(ClipTarget clip)
    {
        _main.IsMapMode = false;
        if (!await _main.ShowEntryAsync(clip.ArchivePath, clip.DictionaryOffset, PreviewTab.Model, clip.Dictionary)
            || _main.OpenFileAt(clip.ArchivePath) is not { } file)
        {
            return false;
        }

        ModelPreviewViewModel preview = file.ModelPreview;
        string? rig = null;
        if (!Fits(preview, clip.Clip))
        {
            rig = await RigOfAsync(clip);
            if (rig is not null && FindRigModel(rig) is { } model)
            {
                // Show the rig's model, so the clip plays on it once its skeleton is found; then the dictionary again.
                Formats.Models.Model? before = _main.Animations.Target;
                if (await _main.ShowModelAsync(model) && _main.OpenFileAt(model.ArchivePath) is { } modelFile)
                {
                    var waited = System.Diagnostics.Stopwatch.StartNew();
                    while (ReferenceEquals(_main.Animations.Target, before) && waited.Elapsed < RigWait)
                    {
                        await modelFile.ModelLoading;
                        await modelFile.ModelPreview.SkeletonSearch;
                        await Task.Delay(50);
                    }
                }

                file.SelectedEntry = null;
                if (!await _main.ShowEntryAsync(clip.ArchivePath, clip.DictionaryOffset, PreviewTab.Model, clip.Dictionary))
                {
                    return false;
                }
            }
        }

        if (clip.Clip is { } name && preview.Clips.FirstOrDefault(c => c.Name == name) is { } row)
        {
            preview.ClipFilter = string.Empty;
            preview.SelectedClip = row;
        }

        _main.Status = preview.Model is { } shown
            ? $"Playing {clip.Title} on {shown.Name}"
                + (rig is not null && shown.Name.StartsWith(rig, StringComparison.OrdinalIgnoreCase) ? $", a model of {rig}, which its clips were made for."
                    : Fits(preview, clip.Clip) ? "." : ", which it may not fit.")
            : rig is null
                ? $"Showing {clip.Dictionary}; its clips name no rig, so open a model with a skeleton to play them on."
                : $"Showing {clip.Dictionary}; no open archive has a model of {rig}, which its clips were made for.";
        return true;
    }

    /// <summary>The rig a clip dictionary was made for: from the catalogue, or else from its animations' names.</summary>
    private async Task<string?> RigOfAsync(ClipTarget clip)
    {
        if (_main.Animations.CatalogueOf(clip.ArchivePath) is not { } catalogue)
        {
            return null;
        }

        if (catalogue.DictionaryAt(clip.DictionaryOffset)?.Rig is { } rig)
        {
            return rig;
        }

        try
        {
            return await Task.Run(() => _main.Animations.ReadDictionary(catalogue, clip.DictionaryOffset).Animations
                .Select(a => Formats.Animation.AnimationCatalogue.RigOf(a.Name))
                .FirstOrDefault(r => r is not null));
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private static bool Fits(ModelPreviewViewModel preview, string? clip) =>
        clip is null ? preview.Clips.Any(c => c.FitsModel) : preview.Clips.FirstOrDefault(c => c.Name == clip)?.FitsModel ?? false;

    /// <summary>
    /// A model made for a rig: one named as the rig, else a part of it (rig_body_00 first),
    /// from the search index's models and files.
    /// </summary>
    internal TextureUser? FindRigModel(string rig)
    {
        SearchIndex index = _main.SearchIndex.Index;
        SearchResults found = index.Search(SearchQuery.Parse(rig), 200, SearchGroup.Models);
        SearchHit[] hits = [.. found.Groups.SelectMany(g => g.Hits)];
        SearchHit? best = hits.Where(h => string.Equals(h.Name, rig, StringComparison.OrdinalIgnoreCase)).Cast<SearchHit?>().FirstOrDefault()
            ?? hits.Where(h => h.Name.StartsWith(rig + "_", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(h => h.Name.Contains("_body", StringComparison.OrdinalIgnoreCase))
                .ThenBy(h => h.Name.Length)
                .Cast<SearchHit?>()
                .FirstOrDefault();
        if (best is { } model)
        {
            return new TextureUser(model.Segment.Source, model.Segment.RefAt(model.Item), model.Segment.InfoAt(model.Item), model.Name);
        }

        // A skeleton-only fragment has no textures, so it is not among the models: look in the files.
        SearchResults files = index.Search(SearchQuery.Parse(rig), 50, SearchGroup.Files);
        foreach (SearchHit hit in files.Groups.SelectMany(g => g.Hits))
        {
            if (Path.GetFileNameWithoutExtension(hit.Name).Equals(rig, StringComparison.OrdinalIgnoreCase)
                && SearchSegment.UnpackEntry(hit.Segment.InfoAt(hit.Item)).Category == Core.EntryCategory.Models)
            {
                return new TextureUser(hit.Segment.Source, hit.Segment.RefAt(hit.Item), 0, Path.GetFileNameWithoutExtension(hit.Name));
            }
        }

        return null;
    }
}

/// <summary>Keeps the recent items in <c>recent-items.json</c>. Reading or writing never fails; the list is then empty or unsaved.</summary>
public sealed class RecentItemStore(string path)
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static string DefaultPath => Path.Combine(AppDataFolder.Root, "recent-items.json");

    public IReadOnlyList<NavTarget> Load()
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<List<NavTarget>>(File.ReadAllText(path), Options) ?? [] : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return [];
        }
    }

    public bool Save(IEnumerable<NavTarget> targets)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(targets.ToList(), Options));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
