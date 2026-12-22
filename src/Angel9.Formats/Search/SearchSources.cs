using System.Globalization;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.Hashing;
using Angel9.Core.Naming;
using Angel9.Formats.Animation;
using Angel9.Formats.Textures;
using Angel9.Formats.World;

namespace Angel9.Formats.Search;

/// <summary>
/// Search segments made from the indexes Angel9 already keeps (the scan, the usage index, the
/// pools' tables, the clip catalogue, the world), so nothing is read from the archives again.
/// </summary>
public static class SearchSources
{
    /// <summary>The most pools a pool texture's number can name, and textures in a pool (see <see cref="PoolTextures"/>).</summary>
    private const int PoolShift = 20;

    /// <summary>An archive's entries, by the name shown in the list; labelled ones also by joaat of the label.</summary>
    public static SearchSegment Entries(string archivePath, ArchiveIndex index)
    {
        var builder = new SearchSegmentBuilder(SearchKind.Entry, Path.GetFullPath(archivePath), capacity: index.Entries.Count);
        foreach (ArchiveEntry entry in index.Entries)
        {
            builder.Add(entry.DisplayName, entry.Offset, SearchSegment.PackEntry(entry.Kind, entry.Content, entry.Category), entry.Label is { } label ? Joaat.HashName(label) : 0);
        }

        return builder.Build();
    }

    /// <summary>
    /// An archive's collision bounds and navmesh tiles, from its physics catalogue, by the labels
    /// the entry list gives them (<c>collision_m1477_408</c>, <c>navmesh_250_260</c>). The scan
    /// lists them by offset before the catalogue types them, so search finds them here by name.
    /// Ray-tracing BVHs have no label and are left out.
    /// </summary>
    public static SearchSegment Physics(Angel9.Formats.Physics.PhysicsCatalogue catalogue)
    {
        var builder = new SearchSegmentBuilder(SearchKind.Entry, Path.GetFullPath(catalogue.ArchivePath), capacity: catalogue.Items.Length);
        foreach (Angel9.Formats.Physics.PhysicsItem item in catalogue.Items)
        {
            if (item.Label is not { } label)
            {
                continue;
            }

            ContentKind content = item.Content;
            builder.Add(label, item.Offset, SearchSegment.PackEntry(FileKind.Resource, content, ContentKindExtensions.Category(FileKind.Resource, content)), Joaat.HashName(label));
        }

        return builder.Build();
    }

    /// <summary>
    /// An archive's characters (its wardrobes, as the character catalogue names them), by name and
    /// then what each is (man, woman, child, an animal's kind) as more words to match.
    /// </summary>
    public static SearchSegment Characters(string archivePath, Characters.WardrobeCatalogue catalogue)
    {
        var builder = new SearchSegmentBuilder(SearchKind.Character, Path.GetFullPath(archivePath), capacity: catalogue.Characters.Count);
        foreach (Characters.CharacterInfo character in catalogue.Characters)
        {
            builder.Add(character.Name, character.EntryOffset, 0, Joaat.HashName(character.Name), character.Kind);
        }

        return builder.Build();
    }

    /// <summary>
    /// The named streams of an audio archive that sit in a known container: every radio
    /// station's tracks, by their title ("Artist – Title", or the station and kind), with the
    /// station, the kind and the artist as more words to match.
    /// </summary>
    public static SearchSegment Sounds(string archivePath, Media.AudioNames names)
    {
        var builder = new SearchSegmentBuilder(SearchKind.AudioStream, Path.GetFullPath(archivePath), capacity: names.Stations.Sum(s => s.Tracks.Count));
        var seen = new HashSet<(long, uint)>();
        foreach (Media.RadioStation station in names.Stations)
        {
            foreach (Media.RadioTrack track in station.Tracks)
            {
                if (!seen.Add((track.Container, track.Stream)))
                {
                    continue; // a track several stations play
                }

                string title = track.Name.Display.Length > 0 ? track.Name.Display : $"{station.Name}, {track.Category}";
                builder.Add(title, track.Container, (int)Math.Round(track.Seconds), track.Stream, $"{station.Name} {track.Category} {track.Name.Artist}".Trim());
            }
        }

        return builder.Build();
    }

    /// <summary>An archive's drawables, from the usage index, by name and joaat of the name.</summary>
    public static SearchSegment Models(ArchiveTextureUsage usage)
    {
        var builder = new SearchSegmentBuilder(SearchKind.Model, Path.GetFullPath(usage.ArchivePath), capacity: usage.Models.Count);
        foreach (UsageModel model in usage.Models)
        {
            builder.Add(model.Name, model.EntryOffset, model.Drawable, Joaat.HashName(model.Name));
        }

        return builder.Build();
    }

    /// <summary>
    /// Every pool texture, by name where <paramref name="nameOf"/> knows one, otherwise by its
    /// asset key as 16 hex digits; always by its asset key as a hash.
    /// </summary>
    public static SearchSegment PoolTextures(PoolKeyIndex pools, Func<ulong, string?> nameOf)
    {
        var builder = new SearchSegmentBuilder(SearchKind.PoolTexture, "pools", pools.Pools, pools.Count);
        Span<char> hex = stackalloc char[16];
        foreach ((ulong key, int pool, int index) in pools.Textures)
        {
            int info = (pool << PoolShift) | (index & ((1 << PoolShift) - 1));
            if (nameOf(key) is { } name)
            {
                builder.Add(name, (long)key, info, key);
            }
            else
            {
                key.TryFormat(hex, out _, "x16", CultureInfo.InvariantCulture);
                builder.Add(hex, (long)key, info, key);
            }
        }

        return builder.Build();
    }

    /// <summary>The pool (into the segment's sources) and position of a pool texture item.</summary>
    public static (int Pool, int Index) PoolTextureAt(SearchSegment segment, int item)
    {
        int info = segment.InfoAt(item);
        return (info >>> PoolShift, info & ((1 << PoolShift) - 1));
    }

    /// <summary>
    /// A catalogue's clips (by clip name, then the dictionary's name as more words to match) and
    /// its clip dictionaries (by name, then the rig).
    /// </summary>
    public static (SearchSegment Clips, SearchSegment Dictionaries) Clips(AnimationCatalogue catalogue)
    {
        string source = Path.GetFullPath(catalogue.ArchivePath);
        var clips = new SearchSegmentBuilder(SearchKind.Clip, source, capacity: catalogue.Clips.Count);
        var dictionaries = new SearchSegmentBuilder(SearchKind.ClipDictionary, source, capacity: catalogue.Dictionaries.Count);
        for (int d = 0; d < catalogue.Dictionaries.Count; d++)
        {
            CatalogueDictionary dictionary = catalogue.Dictionaries[d];
            dictionaries.Add(dictionary.Name, dictionary.EntryOffset, dictionary.ClipCount, Joaat.HashName(dictionary.Name), dictionary.Rig);
            for (int c = dictionary.FirstClip; c < dictionary.FirstClip + dictionary.ClipCount && c < catalogue.Clips.Count; c++)
            {
                string name = catalogue.Clips[c].ShortName;
                clips.Add(name, dictionary.EntryOffset, c, Joaat.HashName(name), dictionary.Name);
            }
        }

        return (clips.Build(), dictionaries.Build());
    }

    /// <summary>The models the world places (with how often) and its map files, named from the world and <paramref name="names"/>.</summary>
    public static (SearchSegment Placed, SearchSegment MapFiles) World(WorldSummary world, NameDictionary? names)
    {
        var placed = new SearchSegmentBuilder(SearchKind.PlacedModel, "world", world.Archives, world.Models.Count);
        foreach (WorldSummary.Model model in world.Models)
        {
            string name = model.Name ?? names?.Find(model.Hash) ?? $"0x{model.Hash:x8}";
            placed.Add(name, model.Props, model.Entities, model.Hash);
        }

        var files = new SearchSegmentBuilder(SearchKind.MapFile, "world", world.Archives, world.MapFiles.Count);
        for (int i = 0; i < world.MapFiles.Count; i++)
        {
            WorldSummary.File file = world.MapFiles[i];
            string name = file.Name ?? names?.Find(file.Hash) ?? $"0x{file.Hash:x8}";
            files.Add(name, file.EntryOffset, (file.Archive << MapFileShift) | (i & ((1 << MapFileShift) - 1)), file.Hash);
        }

        return (placed.Build(), files.Build());
    }

    private const int MapFileShift = 22;

    /// <summary>A map file item's archive (into the segment's sources) and its number in the world.</summary>
    public static (int Archive, int Index) MapFileAt(SearchSegment segment, int item)
    {
        int info = segment.InfoAt(item);
        return (info >>> MapFileShift, info & ((1 << MapFileShift) - 1));
    }
}

/// <summary>
/// What search needs from a world, small enough to cache on its own: each placed model (joaat,
/// name if a model gave one, entity and prop counts) and each map file (name, archive, entry,
/// entity count). Lets placements be searched without loading the world.
/// </summary>
public sealed class WorldSummary
{
    public readonly record struct Model(uint Hash, string? Name, int Entities, long Props);

    public readonly record struct File(uint Hash, string? Name, int Archive, long EntryOffset, int Entities);

    public WorldSummary(IReadOnlyList<WorldArchive> archives, IReadOnlyList<Model> models, IReadOnlyList<File> mapFiles)
    {
        Stamps = archives;
        Archives = [.. archives.Select(a => Path.GetFullPath(a.Path))];
        Models = models;
        MapFiles = mapFiles;
    }

    /// <summary>The archives the world was read from, with their stamps.</summary>
    public IReadOnlyList<WorldArchive> Stamps { get; }

    public IReadOnlyList<string> Archives { get; }

    public IReadOnlyList<Model> Models { get; }

    public IReadOnlyList<File> MapFiles { get; }

    /// <summary>Counts each model's entities (not interior placements) and batch props, as the map's search does.</summary>
    public static WorldSummary From(WorldIndex world)
    {
        var entities = new Dictionary<uint, int>();
        foreach (ref readonly WorldEntity e in world.Entities.AsSpan())
        {
            if (e.Kind != EntityKind.InteriorPlacement)
            {
                entities[e.ArchetypeHash] = entities.GetValueOrDefault(e.ArchetypeHash) + 1;
            }
        }

        var props = new Dictionary<uint, long>();
        foreach (ref readonly PropBatch b in world.Batches.AsSpan())
        {
            props[b.ArchetypeHash] = props.GetValueOrDefault(b.ArchetypeHash) + b.InstanceCount;
        }

        var models = new List<Model>(entities.Count + props.Count);
        foreach (uint hash in entities.Keys.Union(props.Keys))
        {
            models.Add(new Model(hash, world.NameOf(hash), entities.GetValueOrDefault(hash), props.GetValueOrDefault(hash)));
        }

        models.Sort((a, b) => a.Hash.CompareTo(b.Hash));
        var files = new File[world.MapFiles.Length];
        for (int i = 0; i < files.Length; i++)
        {
            MapFile f = world.MapFiles[i];
            files[i] = new File(f.NameHash, world.NameOf(f.NameHash), f.Archive, f.EntryOffset, f.EntityCount);
        }

        return new WorldSummary(world.Archives, models, files);
    }
}
