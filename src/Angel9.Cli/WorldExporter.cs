using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Angel9.Formats.World;

/// <summary>
/// Writes world records as CSV (a header, then a row each) or JSON (an array with one object per
/// line), streaming, so a whole world of millions of records needs little memory.
/// </summary>
internal sealed class WorldExporter(WorldIndex world, WorldCommands.Names names, TextWriter writer, bool json)
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private long _written;
    private string[] _columns = [];

    public long Entities(WorldBox? area)
    {
        Begin("index", "kind", "lod", "archetype", "name", "x", "y", "z", "qx", "qy", "qz", "qw", "scale_xy", "scale_z", "flags",
            "lod_distance", "child_lod_distance", "parent", "parent_instance", "num_children", "map_file", "interior", "radius",
            "model_archive", "model_offset", "model_dictionary_index");
        IEnumerable<int> which = Range(world.Entities.Length);
        if (area is { } box)
        {
            var found = new List<int>();
            world.QueryEntities(box, found);
            found.Sort();
            which = found;
        }

        foreach (int i in which)
        {
            WorldEntity e = world.Entities[i];
            DrawableRef? model = world.DrawableOf(i);
            Row(i, Kind(e.Kind), WorldCommands.Level(e.LodLevel), Hex(e.ArchetypeHash), names.Known(e.ArchetypeHash),
                e.Position.X, e.Position.Y, e.Position.Z, e.Rotation.X, e.Rotation.Y, e.Rotation.Z, e.Rotation.W, e.ScaleXY, e.ScaleZ, Hex(e.Flags),
                world.LodDistance(i), e.ChildLodDistance, e.Parent, e.ParentInstance, e.NumChildren, e.MapFile, e.Interior, e.Radius,
                ModelArchive(model), ModelOffset(model), ModelIndex(model));
        }

        return End();
    }

    public long Batches(WorldBox? area)
    {
        Begin("index", "lod", "archetype", "name", "min_x", "min_y", "min_z", "max_x", "max_y", "max_z", "lod_distance", "instances",
            "first_instance", "map_file", "slot", "model_archive", "model_offset", "model_dictionary_index");
        foreach (int b in BatchesIn(area))
        {
            PropBatch batch = world.Batches[b];
            DrawableRef? model = world.FindDrawable(batch.ArchetypeHash);
            Row(b, WorldCommands.Level(batch.LodLevel), Hex(batch.ArchetypeHash), names.Known(batch.ArchetypeHash),
                batch.Min.X, batch.Min.Y, batch.Min.Z, batch.Max.X, batch.Max.Y, batch.Max.Z, batch.LodDistance, batch.InstanceCount,
                batch.FirstInstance, batch.MapFile, batch.Slot, ModelArchive(model), ModelOffset(model), ModelIndex(model));
        }

        return End();
    }

    public long Instances(WorldBox? area, CancellationToken cancellationToken)
    {
        Begin("instance", "batch", "archetype", "name", "x", "y", "z", "qx", "qy", "qz", "qw", "scale_x", "scale_y", "scale_z", "tint");
        foreach (int b in BatchesIn(area))
        {
            cancellationToken.ThrowIfCancellationRequested();
            PropBatch batch = world.Batches[b];
            PropInstance[] instances = world.ReadInstances(b);
            string name = names.Known(batch.ArchetypeHash);
            for (int k = 0; k < instances.Length; k++)
            {
                PropInstance p = instances[k];
                if (area is { } box && !box.Contains(p.Position))
                {
                    continue;
                }

                Quaternion q = p.Rotation;
                Vector3 s = p.Scale;
                Row(batch.FirstInstance + k, b, Hex(batch.ArchetypeHash), name, p.Position.X, p.Position.Y, p.Position.Z,
                    q.X, q.Y, q.Z, q.W, s.X, s.Y, s.Z, Hex(p.Tint));
            }
        }

        return End();
    }

    public long Archetypes()
    {
        Begin("index", "kind", "archetype", "name", "lod_distance", "hd_texture_distance", "min_x", "min_y", "min_z", "max_x", "max_y", "max_z",
            "sphere_x", "sphere_y", "sphere_z", "sphere_radius", "flags", "physics_dictionary", "clip_dictionary", "asset_name", "map_file",
            "model_archive", "model_offset", "model_dictionary_index");
        for (int i = 0; i < world.Archetypes.Length; i++)
        {
            ArchetypeDef a = world.Archetypes[i];
            DrawableRef? model = a.Drawable >= 0 ? world.Drawables[a.Drawable] : null;
            Row(i, a.Kind.ToString().ToLowerInvariant(), Hex(a.NameHash), names.Known(a.NameHash), a.LodDistance, a.HdTextureDistance,
                a.BoundsMin.X, a.BoundsMin.Y, a.BoundsMin.Z, a.BoundsMax.X, a.BoundsMax.Y, a.BoundsMax.Z,
                a.SphereCentre.X, a.SphereCentre.Y, a.SphereCentre.Z, a.SphereRadius, Hex(a.Flags), Hex(a.PhysicsDictionary),
                Hex(a.ClipDictionary), Hex(a.AssetName), a.MapFile, ModelArchive(model), ModelOffset(model), ModelIndex(model));
        }

        return End();
    }

    public long Maps()
    {
        Begin("index", "space", "name", "parent", "parent_file", "archive", "entry_offset", "entities", "batches", "grass_batches",
            "archetypes", "region", "group", "min_x", "min_y", "min_z", "max_x", "max_y", "max_z");
        for (int i = 0; i < world.MapFiles.Length; i++)
        {
            MapFile m = world.MapFiles[i];
            Row(i, m.Space.ToString().ToLowerInvariant(), Hex(m.NameHash), Hex(m.ParentHash), m.Parent, Path.GetFileName(world.Archives[m.Archive].Path),
                $"0x{m.EntryOffset:X}", m.EntityCount, m.BatchCount, m.GrassCount, m.ArchetypeCount, Hex(m.RegionCode), $"0x{m.Group:X16}",
                m.EntitiesMin.X, m.EntitiesMin.Y, m.EntitiesMin.Z, m.EntitiesMax.X, m.EntitiesMax.Y, m.EntitiesMax.Z);
        }

        return End();
    }

    private IEnumerable<int> BatchesIn(WorldBox? area)
    {
        if (area is not { } box)
        {
            return Range(world.Batches.Length);
        }

        var found = new List<int>();
        world.QueryBatches(box, found);
        found.Sort();
        return found;
    }

    private static IEnumerable<int> Range(int count)
    {
        for (int i = 0; i < count; i++)
        {
            yield return i;
        }
    }

    private void Begin(params string[] columns)
    {
        _columns = columns;
        _written = 0;
        writer.WriteLine(json ? "[" : string.Join(',', columns));
    }

    private void Row(params object?[] values)
    {
        if (json)
        {
            if (_written > 0)
            {
                writer.WriteLine(',');
            }

            writer.Write('{');
            for (int i = 0; i < values.Length; i++)
            {
                if (i > 0)
                {
                    writer.Write(',');
                }

                writer.Write('"');
                writer.Write(_columns[i]);
                writer.Write("\":");
                writer.Write(values[i] switch
                {
                    string s => JsonSerializer.Serialize(s),
                    null => "null",
                    float f => float.IsFinite(f) ? (f + 0f).ToString("R", Invariant) : "null", // + 0 turns −0 into 0
                    IFormattable f => f.ToString(null, Invariant),
                    object o => JsonSerializer.Serialize(o.ToString()),
                });
            }

            writer.Write('}');
        }
        else
        {
            for (int i = 0; i < values.Length; i++)
            {
                if (i > 0)
                {
                    writer.Write(',');
                }

                writer.Write(values[i] switch
                {
                    string s => s.Contains(',') || s.Contains('"') ? $"\"{s.Replace("\"", "\"\"")}\"" : s,
                    null => string.Empty,
                    float f => (f + 0f).ToString("R", Invariant),
                    IFormattable f => f.ToString(null, Invariant),
                    object o => o.ToString(),
                });
            }

            writer.WriteLine();
        }

        _written++;
    }

    private long End()
    {
        if (json)
        {
            writer.WriteLine(_written > 0 ? "\n]" : "]");
        }

        return _written;
    }

    private static string Hex(uint value) => $"0x{value:X8}";

    private static string Kind(EntityKind kind) => kind switch
    {
        EntityKind.InteriorPlacement => "interior_placement",
        EntityKind.InteriorContent => "interior_content",
        _ => "map",
    };

    private string? ModelArchive(DrawableRef? model) => model is { } m ? Path.GetFileName(world.Archives[m.Archive].Path) : null;

    private static string? ModelOffset(DrawableRef? model) => model is { } m ? $"0x{m.EntryOffset:X}" : null;

    private static object? ModelIndex(DrawableRef? model) => model is { DictionaryIndex: not DrawableRef.NotInDictionary } m ? m.DictionaryIndex : null;
}
