using System.Globalization;
using System.Numerics;
using System.Text;
using Angel9.Core.Archives;
using Angel9.Core.IO;
using Angel9.Core.Naming;
using Angel9.Formats.Textures;
using Angel9.Formats.World;

namespace Angel9.Formats.Export.Jobs;

/// <summary>How a job writes its files.</summary>
public sealed record ExportJobSettings(string Output, ModelFileFormat Models = ModelFileFormat.Glb, TextureFileFormat Textures = TextureFileFormat.Png, bool Overwrite = false);

/// <summary>Turns what the user picked (an archive, a dictionary, a pool, an area of the map) into a job's items.</summary>
public static class ExportJobPlanner
{
    /// <summary>Every given entry of an archive, each into a folder for its kind: <c>&lt;archive&gt;/models/…</c>.</summary>
    /// <param name="what">What the entries are, for the title: "levels.rpf", "levels.rpf, type:models".</param>
    public static ExportJob Archive(string root, string archivePath, IReadOnlyList<ArchiveEntry> entries, ExportJobSettings settings, string? what = null)
    {
        var items = new ExportJobItem[entries.Count];
        for (int i = 0; i < entries.Count; i++)
        {
            items[i] = new ExportJobItem(0, entries[i].Offset, -1, string.Empty);
        }

        string name = Path.GetFileName(archivePath);
        string shared = $"{SafePath.SanitizeSegment(Path.GetFileNameWithoutExtension(archivePath))}/model-textures";
        return ExportJob.Create(root, Info(settings, ExportJobKind.Archive, $"Export {what ?? name}", $"{entries.Count:N0} entries of {name}", [Source(archivePath, isPool: false)], shared), items);
    }

    /// <summary>
    /// Each drawable of a model resource, or each texture of a texture dictionary, as an item of
    /// its own, into a folder named after the entry.
    /// </summary>
    /// <exception cref="InvalidDataException">The entry has no parts (it is neither).</exception>
    public static ExportJob Dictionary(string root, IByteSource archive, string archivePath, ArchiveIndex index, ArchiveEntry entry, ExportJobSettings settings, NameDictionary names, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<string> parts = EntryExporter.PartNames(archive, index, entry, names, cancellationToken);
        if (parts.Count == 0)
        {
            throw new InvalidDataException($"{entry.DisplayName} holds no models or textures to export one by one.");
        }

        string folder = SafePath.SanitizeSegment(Path.GetFileNameWithoutExtension(entry.FileName));
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var items = new ExportJobItem[parts.Count];
        for (int i = 0; i < parts.Count; i++)
        {
            items[i] = new ExportJobItem(0, entry.Offset, i, $"{folder}/{Unique(used, parts[i], i)}");
        }

        return ExportJob.Create(root, Info(settings, ExportJobKind.Dictionary, $"Export {entry.DisplayName}", $"{parts.Count:N0} parts of {entry.DisplayName} in {Path.GetFileName(archivePath)}", [Source(archivePath, isPool: false)], $"{folder}/textures"), items);
    }

    /// <summary>Each texture of a pool, named by <paramref name="nameOf"/> (its own name by default).</summary>
    public static ExportJob Pool(string root, string poolPath, IReadOnlyList<TextureInfo> textures, ExportJobSettings settings, Func<TextureInfo, string>? nameOf = null, string? poolName = null)
    {
        string folder = SafePath.SanitizeSegment(poolName ?? Path.GetFileNameWithoutExtension(poolPath));
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var items = new ExportJobItem[textures.Count];
        for (int i = 0; i < textures.Count; i++)
        {
            items[i] = new ExportJobItem(0, textures[i].Index, -1, $"{folder}/{Unique(used, nameOf?.Invoke(textures[i]) ?? textures[i].Name, i)}");
        }

        string name = poolName ?? Path.GetFileName(poolPath);
        return ExportJob.Create(root, Info(settings, ExportJobKind.Pool, $"Export the pool {name}", $"{textures.Count:N0} textures of {name}", [Source(poolPath, isPool: true)]), items);
    }

    /// <summary>What an area of the map holds, for showing before the job is made.</summary>
    /// <param name="Placements">Entities and prop instances placed in the area (at the chosen levels of detail).</param>
    /// <param name="Models">Distinct models among them that have one.</param>
    public readonly record struct AreaSummary(int Placements, int Models, int WithoutModel);

    /// <summary>Counts what <see cref="MapArea"/> would export.</summary>
    public static AreaSummary Measure(WorldIndex world, WorldBox area, bool detailedOnly, CancellationToken cancellationToken = default)
    {
        int placements = 0, without = 0;
        var models = new HashSet<DrawableRef>();
        foreach ((_, DrawableRef? model, _, _, _, _) in Placements(world, area, detailedOnly, cancellationToken))
        {
            placements++;
            if (model is { } found)
            {
                models.Add(found);
            }
            else
            {
                without++;
            }
        }

        return new AreaSummary(placements, models.Count, without);
    }

    /// <summary>
    /// The models placed in an area, each once, into <c>models/</c>, and a <c>placements.csv</c>
    /// listing every placement (written now, into the output folder) with its model's file.
    /// </summary>
    /// <param name="detailedOnly">Only the most detailed placements (HD and orphan HD), not the far LOD stand-ins.</param>
    /// <param name="names">Names for archetype hashes the world does not know.</param>
    public static ExportJob MapArea(string root, WorldIndex world, WorldBox area, bool detailedOnly, ExportJobSettings settings, NameDictionary names, CancellationToken cancellationToken = default)
    {
        var sources = new List<ExportJobSource>();
        var sourceOf = new Dictionary<int, ushort>();
        var items = new List<ExportJobItem>();
        var fileOf = new Dictionary<DrawableRef, string>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        Directory.CreateDirectory(settings.Output);
        string placementsPath = Path.Combine(settings.Output, "placements.csv");
        string extension = EntryExporter.ModelExtension(settings.Models);
        int count = 0;
        using (var csv = new StreamWriter(placementsPath + ".partial", false, new UTF8Encoding(false)))
        {
            csv.WriteLine("kind,lod,archetype,name,model,x,y,z,qx,qy,qz,qw,scale_x,scale_y,scale_z");
            foreach ((string kind, DrawableRef? model, uint archetype, Vector3 position, Quaternion rotation, Vector3 scale) in Placements(world, area, detailedOnly, cancellationToken))
            {
                string name = world.NameOf(archetype) ?? names.Find(archetype) ?? $"0x{archetype:X8}";
                string file = string.Empty;
                if (model is { } found)
                {
                    if (!fileOf.TryGetValue(found, out string? path))
                    {
                        if (!sourceOf.TryGetValue(found.Archive, out ushort source))
                        {
                            source = (ushort)sources.Count;
                            sourceOf[found.Archive] = source;
                            sources.Add(Source(world.Archives[found.Archive].Path, isPool: false));
                        }

                        path = $"models/{Unique(used, name, items.Count)}";
                        fileOf[found] = path;
                        int part = found.DictionaryIndex == DrawableRef.NotInDictionary ? 0 : found.DictionaryIndex;
                        items.Add(new ExportJobItem(source, found.EntryOffset, part, path));
                    }

                    file = path + extension;
                }

                string lod = kind.Split(':')[1];
                csv.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"{kind.Split(':')[0]},{lod},0x{archetype:X8},{Csv(name)},{file},{position.X:R},{position.Y:R},{position.Z:R},{rotation.X:R},{rotation.Y:R},{rotation.Z:R},{rotation.W:R},{scale.X:R},{scale.Y:R},{scale.Z:R}"));
                count++;
            }
        }

        File.Move(placementsPath + ".partial", placementsPath, overwrite: true);
        string where = string.Create(CultureInfo.InvariantCulture, $"({area.Min.X:0}, {area.Min.Y:0}) to ({area.Max.X:0}, {area.Max.Y:0})");
        return ExportJob.Create(root, Info(settings, ExportJobKind.MapArea, $"Export the map from {where}",
            $"{items.Count:N0} models for {count:N0} placements" + (detailedOnly ? ", most detailed only" : string.Empty), sources, "textures"), items);
    }

    /// <summary>Entities and prop instances in an area: kind ("entity:hd"), model, archetype and world transform.</summary>
    private static IEnumerable<(string Kind, DrawableRef? Model, uint Archetype, Vector3 Position, Quaternion Rotation, Vector3 Scale)> Placements(
        WorldIndex world, WorldBox area, bool detailedOnly, CancellationToken cancellationToken)
    {
        var found = new List<int>();
        world.QueryEntities(area, found);
        found.Sort();
        foreach (int i in found)
        {
            WorldEntity e = world.Entities[i];
            if ((detailedOnly && !IsDetailed(e.LodLevel)) || !area.Contains(e.Position))
            {
                continue;
            }

            yield return ($"entity:{Level(e.LodLevel)}", world.DrawableOf(i), e.ArchetypeHash, e.Position, e.Rotation, new Vector3(e.ScaleXY, e.ScaleXY, e.ScaleZ));
        }

        found.Clear();
        world.QueryBatches(area, found);
        found.Sort();
        foreach (int b in found)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PropBatch batch = world.Batches[b];
            if (detailedOnly && !IsDetailed(batch.LodLevel))
            {
                continue;
            }

            DrawableRef? model = world.FindDrawable(batch.ArchetypeHash);
            foreach (PropInstance p in world.ReadInstances(b))
            {
                if (area.Contains(p.Position))
                {
                    yield return ($"instance:{Level(batch.LodLevel)}", model, batch.ArchetypeHash, p.Position, p.Rotation, p.Scale);
                }
            }
        }
    }

    private static bool IsDetailed(LodLevel level) => level is LodLevel.Hd or LodLevel.OrphanHd;

    private static string Level(LodLevel level) => level switch
    {
        LodLevel.Hd => "hd",
        LodLevel.OrphanHd => "orphan_hd",
        LodLevel.Lod => "lod",
        _ => level.ToString().ToLowerInvariant(),
    };

    private static string Csv(string text) => text.Contains(',') || text.Contains('"') ? $"\"{text.Replace("\"", "\"\"")}\"" : text;

    private static string Unique(HashSet<string> used, string name, int index)
    {
        string clean = SafePath.SanitizeSegment(string.IsNullOrWhiteSpace(name) ? $"part_{index}" : name);
        string unique = clean;
        for (int n = 2; !used.Add(unique); n++)
        {
            unique = $"{clean}_{n}";
        }

        return unique;
    }

    private static ExportJobSource Source(string path, bool isPool)
    {
        FileStamp stamp = FileStamp.Of(path);
        return new ExportJobSource(Path.GetFullPath(path), isPool, stamp.Length, stamp.LastWriteTimeUtc);
    }

    /// <param name="texturesFolder">Where models' textures are shared, under the output folder; null for none.</param>
    private static ExportJobInfo Info(ExportJobSettings settings, ExportJobKind kind, string title, string description, IReadOnlyList<ExportJobSource> sources, string? texturesFolder = null) => new()
    {
        Id = ExportJob.NewId(),
        Title = title,
        Kind = kind,
        Description = description,
        Output = Path.GetFullPath(settings.Output),
        Models = settings.Models,
        Textures = settings.Textures,
        Overwrite = settings.Overwrite,
        TexturesFolder = texturesFolder,
        Sources = sources,
    };
}
