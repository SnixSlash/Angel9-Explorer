using CommunityToolkit.Mvvm.ComponentModel;
using Angel9.Core;
using Angel9.Core.Hashing;
using Angel9.Core.Naming;
using Angel9.Formats.Search;
using Angel9.Formats.Textures;
using Angel9.Formats.World;
using Angel9.Render.World;

namespace Angel9.App.ViewModels.Search;

/// <summary>One thing related to the subject: a place to go, or something to do here (play a clip).</summary>
public sealed class RelatedLink(string title, string context, string badge, NavTarget? target, Action? action = null)
{
    public string Title { get; } = title;

    public string Context { get; } = context;

    public string Badge { get; } = badge;

    public NavTarget? Target { get; } = target;

    public Action? Action { get; } = action;

    public bool CanOpen => Target is not null || Action is not null;

    public override string ToString() => $"{Title}, {Context}";
}

/// <summary>A titled list of related things, with a note when the list is cut or empty.</summary>
public sealed record RelatedSection(string Title, IReadOnlyList<RelatedLink> Links, string? Note = null)
{
    public bool HasNote => !string.IsNullOrEmpty(Note);
}

/// <summary>
/// What is related to what you are looking at: a texture's models; a model's textures, its
/// placements and the clips that fit it; a map file's entities; a placement's LOD parent,
/// children, model and map file. Built from the links Angel9 already has (the usage index, the
/// world, the clip matches, the search index), so it costs a few milliseconds.
/// </summary>
public sealed partial class RelatedViewModel(MainViewModel main, Navigator navigator, SearchIndexViewModel search) : ObservableObject
{
    private const int MaxLinks = 40;
    private int _version;
    private Inputs? _inputs;

    /// <summary>The sources the lists were made from; compared by reference, so a new index means listing again.</summary>
    private sealed record Inputs(object Usage, object Pools, object? Summary, object? World, object? Clips, string? ClipsCaption, object Physics, bool OnMap, object? Script);

    [ObservableProperty]
    public partial NavTarget? Subject { get; private set; }

    [ObservableProperty]
    public partial IReadOnlyList<RelatedSection> Sections { get; private set; } = [];

    /// <summary>Finishes when the sections for the current subject are shown; for tests.</summary>
    public Task Updating { get; private set; } = Task.CompletedTask;

    public string Title => Subject?.Title ?? "Nothing selected";

    public string Caption => Subject is { } subject ? $"{subject.Kind} · {subject.Where}" : "Select a model, a texture, a clip, a map file or a placement to see what is related to it.";

    public bool HasSubject => Subject is not null;

    partial void OnSubjectChanged(NavTarget? value)
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Caption));
        OnPropertyChanged(nameof(HasSubject));
    }

    /// <summary>Looks at what is shown now; if it changed, lists what is related to it.</summary>
    /// <param name="force">List again even if the subject is the same (an index became ready).</param>
    public void Refresh(bool force = false)
    {
        // The overview is about everything, so nothing in particular is related to it.
        NavTarget? located = navigator.Locate();
        NavTarget? subject = located is HomeTarget ? null : located;

        // What the lists come from: when one is ready or changes (the usage index, the map, the clips matched), list again.
        ModelPreviewViewModel? preview = main.SelectedFile?.ModelPreview;
        var inputs = new Inputs(main.Usage.Index, main.Usage.Pools, search.World, main.Map.World, preview?.Clips, preview?.ClipsCaption, main.Physics.Catalogues, main.IsMapMode, main.SelectedFile?.ScriptPreview.Loaded);
        if (!force && Equals(subject, Subject) && Equals(inputs, _inputs))
        {
            return;
        }

        _inputs = inputs;
        Subject = subject;
        int version = ++_version;
        Updating = subject is null ? Show(version, []) : UpdateAsync(subject, version);
    }

    private Task Show(int version, IReadOnlyList<RelatedSection> sections)
    {
        if (version == _version)
        {
            Sections = sections;
        }

        return Task.CompletedTask;
    }

    private async Task UpdateAsync(NavTarget subject, int version)
    {
        // What the work needs, taken on the UI thread.
        var context = new Snapshot(
            main.Usage.Index,
            main.Usage.Pools,
            search.Index,
            search.World,
            main.Map.IsReady ? main.Map.World : null,
            main.Names,
            main.Map,
            main.Physics.Catalogues);
        List<RelatedSection> sections = subject switch
        {
            ModelTarget model => [.. await Task.Run(() => ForModel(model, context)), .. ClipsOf(model)],
            ClipTarget clip => await ForClipAsync(clip),
            EntryTarget { Category: Core.EntryCategory.Scripts } script => await ForScriptAsync(script, context),

            // On the map the inspector above already shows a placement's model, LOD links and map file.
            PlacementTarget placement when main.IsMapMode => await Task.Run(() => ForPlacementModel(placement, context)),
            PlacementTarget placement => await Task.Run(() => ForPlacement(placement, context)),
            _ => await Task.Run(() => ForOther(subject, context)),
        };

        if (sections.Count == 0)
        {
            sections.Add(new RelatedSection("No links", [], "Angel9 knows no model, texture, clip, placement or file linked to this."));
        }

        await Show(version, sections);
    }

    private sealed record Snapshot(TextureUsageIndex Usage, PoolKeyIndex Pools, SearchIndex Search, WorldSummary? Summary, WorldIndex? World, NameDictionary Names, MapViewModel Map, IReadOnlyList<Angel9.Formats.Physics.PhysicsCatalogue> Physics);

    /// <summary>Opens a link: goes to its place (remembered for Back), or does its action here.</summary>
    public async Task OpenAsync(RelatedLink link)
    {
        if (link.Action is { } action)
        {
            action();
        }
        else if (link.Target is { } target)
        {
            await navigator.GoAsync(target);
        }
    }

    // ---- Per kind ----

    private static List<RelatedSection> ForOther(NavTarget subject, Snapshot s) => subject switch
    {
        PoolTextureTarget texture => ForTexture(texture.Key, inPool: true, s),
        DictionaryTextureTarget texture => ForTexture(texture.Key, inPool: false, s),
        PlacedModelTarget placed => ForPlacedModel(placed.Hash, placed.Name, s),
        MapFileTarget file => ForMapFile(file.Hash, file.ArchivePath, file.EntryOffset, file.Name, s),
        EntryTarget entry => ForEntry(entry, s),
        SoundTarget sound => ForEntry(new EntryTarget(sound.ArchivePath, sound.ContainerOffset, sound.Name, EntryCategory.AudioVideo), s),
        TextTarget text => [new RelatedSection("Table", [new RelatedLink(text.Table, Path.GetFileName(text.ArchivePath), "TXT", new EntryTarget(text.ArchivePath, text.Offset, text.Table, EntryCategory.Text))])],
        _ => [],
    };

    private static List<RelatedSection> ForTexture(ulong key, bool inPool, Snapshot s)
    {
        var sections = new List<RelatedSection>();
        if (key == 0)
        {
            sections.Add(new RelatedSection("Used by", [], "It has no asset key, so the usage index cannot tell which models use it."));
            return sections;
        }

        IReadOnlyList<TextureUser> users = s.Usage.UsersOf(key);
        var links = users.Take(MaxLinks).Select(u => new RelatedLink(u.Name, Path.GetFileName(u.ArchivePath), "MDL", new ModelTarget(u.ArchivePath, u.EntryOffset, u.Drawable, u.Name))).ToList();
        string? note = users.Count == 0
            ? (s.Usage.ModelCount == 0 ? "The usage index is not ready yet." : "No model Angel9 has read uses it.")
            : users.Count > links.Count ? $"The first {links.Count:N0} of {users.Count:N0}." : null;
        sections.Add(new RelatedSection(users.Count == 0 ? "Used by" : $"Used by {users.Count:N0} {(users.Count == 1 ? "model" : "models")}", links, note));

        if (!inPool && s.Pools.Find(key) is { } location)
        {
            string place = SearchTargets.PoolPlace(location.PoolPath, location.Index);
            sections.Add(new RelatedSection("Also in a pool", [new RelatedLink(s.Names.Find(key) ?? $"0x{key:X16}", place, "TEX", new PoolTextureTarget(key, s.Names.Find(key), place))]));
        }

        return sections;
    }

    private static List<RelatedSection> ForModel(ModelTarget model, Snapshot s)
    {
        var sections = new List<RelatedSection>();
        IReadOnlyList<UsedTexture> textures = s.Usage.TexturesOf(model.ArchivePath, model.EntryOffset, model.Drawable);
        var links = new List<RelatedLink>();
        foreach (UsedTexture texture in textures.Take(MaxLinks))
        {
            string name = texture.Name ?? s.Names.Find(texture.AssetKey) ?? $"0x{texture.AssetKey:X16}";
            if (texture.AssetKey != 0 && s.Pools.Find(texture.AssetKey) is { } location)
            {
                links.Add(new RelatedLink(name, $"{texture.Role} · {SearchTargets.PoolPlace(location.PoolPath, location.Index)}", "TEX", new PoolTextureTarget(texture.AssetKey, texture.Name ?? s.Names.Find(texture.AssetKey), SearchTargets.PoolPlace(location.PoolPath, location.Index))));
            }
            else if (texture.AssetKey != 0 && FindByHash(s.Search, SearchKind.DictionaryTexture, texture.AssetKey) is { } hit)
            {
                (NavTarget target, _, string where) = SearchTargets.Describe(hit);
                links.Add(new RelatedLink(name, $"{texture.Role} · {where}", "TEX", target));
            }
            else
            {
                links.Add(new RelatedLink(name, $"{texture.Role} · not in an open pool or dictionary", "TEX", null));
            }
        }

        sections.Add(new RelatedSection(
            textures.Count == 0 ? "Textures" : $"Textures ({textures.Count:N0})",
            links,
            textures.Count == 0 ? (s.Usage.ModelCount == 0 ? "The usage index is not ready yet." : "The usage index lists no textures for it.") : null));
        sections.AddRange(Placements(Joaat.HashName(model.Name), model.Name, s));
        return sections;
    }

    /// <summary>Where a model is placed: listed from the world when the map is open, otherwise counted.</summary>
    private static List<RelatedSection> Placements(uint hash, string name, Snapshot s)
    {
        WorldSummary.Model? counted = s.Summary?.Models.FirstOrDefault(m => m.Hash == hash) is { Hash: not 0 } m ? m : null;
        if (s.World is { } world)
        {
            int[] entities = world.EntitiesOfArchetype(hash).ToArray();
            long props = counted?.Props ?? 0;
            if (entities.Length == 0 && props == 0)
            {
                return [];
            }

            var links = new List<RelatedLink> { new("Show all on the map", SearchTargets.Placements(entities.Length, props), "MAP", new PlacedModelTarget(hash, name, entities.Length, props)) };
            foreach (int i in entities.Take(MaxLinks))
            {
                links.Add(PlacementLink(world, WorldPlacement.Entity(i), s.Names));
            }

            return [new RelatedSection($"Placements ({entities.Length + props:N0})", links, entities.Length > MaxLinks ? $"The first {MaxLinks} entities of {entities.Length:N0}." : null)];
        }

        if (counted is { } known)
        {
            return [new RelatedSection(
                $"Placements ({known.Entities + known.Props:N0})",
                [new RelatedLink("Show them on the map", SearchTargets.Placements(known.Entities, known.Props), "MAP", new PlacedModelTarget(hash, name, known.Entities, known.Props))],
                "Open the map to list each one here.")];
        }

        return [];
    }

    /// <summary>The clips that fit the model, when it is the one shown in the Model tab; a click plays one on it.</summary>
    private IEnumerable<RelatedSection> ClipsOf(ModelTarget model)
    {
        if (main.SelectedFile is not { } file || file.ModelPreview is not { SelectedDrawable: { } drawable } preview
            || drawable.Info.Index != model.Drawable || file.SelectedEntry?.Entry.Offset != model.EntryOffset)
        {
            yield break;
        }

        if (preview.Skeleton is null)
        {
            yield break;
        }

        var links = preview.Clips.Take(MaxLinks)
            .Select(row => new RelatedLink(row.Name, $"{row.Duration} · {row.Dictionary}", "CLIP", null, () =>
            {
                preview.ClipFilter = string.Empty;
                preview.SelectedClip = row;
            }))
            .ToList();
        yield return new RelatedSection(
            preview.Clips.Count == 0 ? "Clips that fit" : $"Clips that fit ({preview.Clips.Count:N0})",
            links,
            preview.Clips.Count == 0 ? preview.ClipsCaption : preview.Clips.Count > links.Count ? $"The best {links.Count} of {preview.Clips.Count:N0}; all are in the Clips tab." : "A click plays it on this model.");
    }

    /// <summary>A clip's dictionary and a model of the rig it was made for.</summary>
    private async Task<List<RelatedSection>> ForClipAsync(ClipTarget clip)
    {
        var sections = new List<RelatedSection>();
        if (clip.Clip is not null)
        {
            sections.Add(new RelatedSection("Clip dictionary", [new RelatedLink(clip.Dictionary, Path.GetFileName(clip.ArchivePath), "ANIM", clip with { Clip = null })]));
        }

        if (main.Animations.CatalogueOf(clip.ArchivePath)?.DictionaryAt(clip.DictionaryOffset) is { } dictionary)
        {
            if (dictionary.Rig is { } rig)
            {
                TextureUser? model = await Task.Run(() => navigator.FindRigModel(rig));
                sections.Add(new RelatedSection(
                    "Made for",
                    [new RelatedLink(rig, model is null ? "no model of it is open" : $"{model.Name} · {model.ArchiveName}", "MDL", model is null ? null : new ModelTarget(model.ArchivePath, model.EntryOffset, model.Drawable, model.Name))]));
            }

            sections.Add(new RelatedSection($"Clips ({dictionary.ClipCount:N0})", [], "All of the dictionary's clips are in the Model tab's Clips list."));
        }

        return sections;
    }

    private static List<RelatedSection> ForPlacedModel(uint hash, string name, Snapshot s)
    {
        var sections = new List<RelatedSection>();
        NavTarget? model = null;
        if (s.World?.FindDrawable(hash) is { } drawable && (uint)drawable.Archive < (uint)s.World.Archives.Count)
        {
            int index = drawable.DictionaryIndex == DrawableRef.NotInDictionary ? 0 : drawable.DictionaryIndex;
            model = new ModelTarget(s.World.Archives[drawable.Archive].Path, drawable.EntryOffset, index, name);
        }
        else if (FindByHash(s.Search, SearchKind.Model, hash) is { } hit)
        {
            model = SearchTargets.Describe(hit).Target;
        }

        sections.Add(new RelatedSection("Model", [new RelatedLink(name, model is ModelTarget m ? Path.GetFileName(m.ArchivePath) : "not found in the open archives", "MDL", model)]));
        sections.AddRange(Placements(hash, name, s));
        return sections;
    }

    private static List<RelatedSection> ForMapFile(uint hash, string archivePath, long entryOffset, string name, Snapshot s)
    {
        var sections = new List<RelatedSection>();
        var show = new RelatedLink("Show its area on the map", "entities marked", "YMAP", new MapFileTarget(hash, name, archivePath, entryOffset));
        if (s.World is not { } world || MapViewModel.FindMapFile(world, hash, archivePath, entryOffset) is not int index)
        {
            int? count = s.Summary?.MapFiles.FirstOrDefault(f => f.EntryOffset == entryOffset && f.Hash == hash).Entities;
            sections.Add(new RelatedSection(count is > 0 ? $"Entities ({count:N0})" : "Entities", [show], "Open the map to list each one here."));
            return sections;
        }

        MapFile file = world.MapFiles[index];
        var links = new List<RelatedLink> { show };
        for (int i = file.FirstEntity; i < file.FirstEntity + Math.Min(file.EntityCount, MaxLinks); i++)
        {
            links.Add(PlacementLink(world, WorldPlacement.Entity(i), s.Names));
        }

        sections.Add(new RelatedSection($"Entities ({file.EntityCount:N0})", links, file.EntityCount > MaxLinks ? $"The first {MaxLinks} of {file.EntityCount:N0}." : null));
        if (file.Parent >= 0 && file.Parent < world.MapFiles.Length)
        {
            MapFile parent = world.MapFiles[file.Parent];
            string parentName = world.NameOf(parent.NameHash) ?? s.Names.Find(parent.NameHash) ?? $"0x{parent.NameHash:X8}";
            string parentArchive = world.Archives[parent.Archive].Path;
            sections.Add(new RelatedSection("Parent map file", [new RelatedLink(parentName, Path.GetFileName(parentArchive), "YMAP", new MapFileTarget(parent.NameHash, parentName, parentArchive, parent.EntryOffset))]));
        }

        return sections;
    }

    private static List<RelatedSection> ForEntry(EntryTarget entry, Snapshot s)
    {
        var sections = new List<RelatedSection>();

        // A map file: its entities.
        if (entry.Category == EntryCategory.Metadata && s.Summary is { } summary)
        {
            int archive = -1;
            for (int a = 0; a < summary.Archives.Count; a++)
            {
                if (string.Equals(summary.Archives[a], Path.GetFullPath(entry.ArchivePath), StringComparison.OrdinalIgnoreCase))
                {
                    archive = a;
                }
            }

            WorldSummary.File? file = archive < 0 ? null : summary.MapFiles.FirstOrDefault(f => f.Archive == archive && f.EntryOffset == entry.Offset) is { Hash: not 0 } f ? f : null;
            if (file is { } mapFile)
            {
                string name = mapFile.Name ?? s.Names.Find(mapFile.Hash) ?? entry.Name;
                sections.AddRange(ForMapFile(mapFile.Hash, entry.ArchivePath, entry.Offset, name, s));
            }
        }

        // Collision and navmesh tiles in the world: where they are on the map.
        if (entry.Category is EntryCategory.Collisions or EntryCategory.Navigation
            && s.Physics.FirstOrDefault(c => string.Equals(c.ArchivePath, Path.GetFullPath(entry.ArchivePath), StringComparison.OrdinalIgnoreCase)) is { } catalogue
            && catalogue.ItemAt(entry.Offset) is { InWorld: true } item)
        {
            System.Numerics.Vector3 centre = item.Centre;
            sections.Add(new RelatedSection("Where it is", [
                new RelatedLink("On the 2D map", string.Create(System.Globalization.CultureInfo.CurrentCulture, $"{centre.X:0}, {centre.Y:0}"), "MAP", new CoordinatesTarget(centre.X, centre.Y, null)),
                new RelatedLink("In the 3D view", string.Create(System.Globalization.CultureInfo.CurrentCulture, $"above {centre.X:0}, {centre.Y:0}, {centre.Z:0}"), "MAP", new CoordinatesTarget(centre.X, centre.Y, centre.Z)),
            ], "Turn on the Collision or Navmesh layer to see it there."));
        }

        // Others of the same name: a model's texture dictionary, a dictionary's models.
        string stem = Path.GetFileNameWithoutExtension(entry.Name);
        if (stem.Length >= 3 && !stem.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            SearchResults same = s.Search.Search(SearchQuery.Parse(stem), 60);
            var links = same.Groups.SelectMany(g => g.Hits)
                .Where(h => string.Equals(Path.GetFileNameWithoutExtension(h.Name), stem, StringComparison.OrdinalIgnoreCase))
                .Select(SearchTargets.Describe)
                .Where(d => !Equals(d.Target, entry) && !IsItself(d.Target, entry))
                .Take(MaxLinks)
                .Select(d => new RelatedLink(d.Name, d.Context, SearchTargets.Badge(d.Target), d.Target))
                .ToList();
            if (links.Count > 0)
            {
                sections.Add(new RelatedSection($"Same name ({links.Count:N0})", links));
            }
        }

        return sections;
    }

    /// <summary>A search hit that is the entry itself under another name: its label, or a sound inside this very container.</summary>
    private static bool IsItself(NavTarget hit, EntryTarget entry)
    {
        (string? archive, long offset) = hit switch
        {
            EntryTarget other => (other.ArchivePath, other.Offset),
            SoundTarget sound => (sound.ArchivePath, sound.ContainerOffset),
            _ => (null, -1),
        };
        return archive is not null && offset == entry.Offset
            && string.Equals(Path.GetFullPath(archive), Path.GetFullPath(entry.ArchivePath), StringComparison.OrdinalIgnoreCase);
    }

    private static List<RelatedSection> ForPlacement(PlacementTarget target, Snapshot s)
    {
        var sections = new List<RelatedSection>();
        if (s.World is not { } world)
        {
            return sections;
        }

        var placement = new WorldPlacement(target.IsProp, target.Index, target.Batch);
        PlacementInfo info;
        try
        {
            info = WorldViews.Describe(world, placement, s.Names, s.Map.ReadBatch);
        }
        catch (Exception ex) when (ex is IOException or ArgumentOutOfRangeException or IndexOutOfRangeException)
        {
            return sections;
        }

        if (info.Model is { } model && (uint)model.Archive < (uint)world.Archives.Count)
        {
            int drawable = model.DictionaryIndex == DrawableRef.NotInDictionary ? 0 : model.DictionaryIndex;
            string archive = world.Archives[model.Archive].Path;
            sections.Add(new RelatedSection("Model", [
                new RelatedLink(info.Title, Path.GetFileName(archive), "MDL", new ModelTarget(archive, model.EntryOffset, drawable, info.Title)),
                new RelatedLink("Every placement of it", "on the map", "MAP", new PlacedModelTarget(info.ArchetypeHash, info.Title, 0, 0)),
            ]));
        }

        if (info.Parent is { } parent)
        {
            sections.Add(new RelatedSection("LOD parent", [PlacementLink(world, parent, s.Names)]));
        }

        if (info.Children.Count > 0)
        {
            sections.Add(new RelatedSection(
                $"LOD children ({info.Children.Count:N0})",
                [.. info.Children.Take(MaxLinks).Select(c => PlacementLink(world, c, s.Names))],
                info.Children.Count > MaxLinks ? $"The first {MaxLinks} of {info.Children.Count:N0}." : null));
        }

        if (info.MapFile >= 0 && info.MapFile < world.MapFiles.Length)
        {
            MapFile file = world.MapFiles[info.MapFile];
            string name = world.NameOf(file.NameHash) ?? s.Names.Find(file.NameHash) ?? $"0x{file.NameHash:X8}";
            string archive = world.Archives[file.Archive].Path;
            sections.Add(new RelatedSection("Map file", [new RelatedLink(name, $"{file.EntityCount:N0} entities · {Path.GetFileName(archive)}", "YMAP", new MapFileTarget(file.NameHash, name, archive, file.EntryOffset))]));
        }

        return sections;
    }

    /// <summary>What the map's inspector does not show about a placement: its model's textures and every placement of the model.</summary>
    private static List<RelatedSection> ForPlacementModel(PlacementTarget target, Snapshot s)
    {
        if (s.World is not { } world)
        {
            return [];
        }

        PlacementInfo info;
        try
        {
            info = WorldViews.Describe(world, new WorldPlacement(target.IsProp, target.Index, target.Batch), s.Names, s.Map.ReadBatch);
        }
        catch (Exception ex) when (ex is IOException or ArgumentOutOfRangeException or IndexOutOfRangeException)
        {
            return [];
        }

        if (info.Model is not { } model || (uint)model.Archive >= (uint)world.Archives.Count)
        {
            return [new RelatedSection("Its model", [], "The world names no model file for it.")];
        }

        int drawable = model.DictionaryIndex == DrawableRef.NotInDictionary ? 0 : model.DictionaryIndex;
        return ForModel(new ModelTarget(world.Archives[model.Archive].Path, model.EntryOffset, drawable, info.Title), s);
    }

    private static RelatedLink PlacementLink(WorldIndex world, WorldPlacement placement, NameDictionary names)
    {
        System.Numerics.Vector3 at = placement.IsProp ? default : world.Entities[(int)placement.Index].Position;
        string label = WorldViews.Label(world, placement, names);
        var target = new PlacementTarget(placement.IsProp, placement.Index, placement.Batch, label, at.X, at.Y, at.Z);
        return new RelatedLink(label, target.Where, "MAP", target);
    }

    /// <summary>The first item of a kind with this hash, from the search index's hash arrays.</summary>
    private static SearchHit? FindByHash(SearchIndex index, SearchKind kind, ulong hash)
    {
        foreach (SearchSegment segment in index.Segments)
        {
            if (segment.Kind != kind)
            {
                continue;
            }

            for (int i = 0; i < segment.Count; i++)
            {
                if (segment.HashAt(i) == hash)
                {
                    return new SearchHit(segment, i, 0, ByHash: true);
                }
            }
        }

        return null;
    }
}
