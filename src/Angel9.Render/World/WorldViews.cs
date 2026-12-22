using System.Globalization;
using System.Numerics;
using Angel9.Core.Naming;
using Angel9.Formats.World;
using Angel9.Render.Scene;

namespace Angel9.Render.World;

/// <summary>A place to look at the world from: a named fly camera.</summary>
/// <param name="Yaw">Radians around Z; 0 looks east (+X), π/2 north.</param>
/// <param name="Pitch">Radians above the horizon.</param>
public sealed record WorldViewpoint(string Name, Vector3 Position, float Yaw, float Pitch, float Speed = 30)
{
    public FlyCamera ToCamera(float fieldOfView = 0.9f) => new(Position, Yaw, Pitch, Speed, fieldOfView, 0.1f);

    public static WorldViewpoint From(string name, FlyCamera camera) => new(name, camera.Position, camera.Yaw, camera.Pitch, camera.Speed);

    public override string ToString() => Name;
}

/// <summary>One line of what the inspector says about a placement.</summary>
public sealed record PlacementFact(string Label, string Value);

/// <summary>Everything the inspector shows about one placement.</summary>
/// <param name="Model">Where its model is, if it was found.</param>
/// <param name="MapFile">Index into <see cref="WorldIndex.MapFiles"/> of the file that places it, or −1.</param>
/// <param name="Children">Placements it is the LOD parent of (entities it stands in for).</param>
public sealed record PlacementInfo(
    WorldPlacement Placement,
    string Title,
    string Subtitle,
    uint ArchetypeHash,
    Vector3 Position,
    Quaternion Rotation,
    float Radius,
    IReadOnlyList<PlacementFact> Facts,
    WorldPlacement? Parent,
    IReadOnlyList<WorldPlacement> Children,
    DrawableRef? Model,
    int MapFile);

/// <summary>Start views, cameras that frame a placement, and what a placement is, in words.</summary>
public static class WorldViews
{
    /// <summary>
    /// Places worth starting from: the whole map from high up, then the busiest districts
    /// (most detailed placements in a 512 m square, at least 2.5 km apart).
    /// </summary>
    public static IReadOnlyList<WorldViewpoint> StartViews(WorldIndex world, (Vector2 Min, Vector2 Max) extent, int busiest = 5)
    {
        var views = new List<WorldViewpoint>();
        Vector2 centre = (extent.Min + extent.Max) / 2;
        float span = Math.Max(extent.Max.X - extent.Min.X, extent.Max.Y - extent.Min.Y);
        views.Add(new WorldViewpoint("Whole map from above", new Vector3(centre.X, extent.Min.Y - (span * 0.35f), span * 0.45f), MathF.PI / 2, -0.78f, 400));

        const float Cell = 512;
        var counts = new Dictionary<(int, int), int>();
        var heights = new Dictionary<(int, int), List<float>>();
        foreach (ref readonly WorldEntity e in world.Entities.AsSpan())
        {
            if (e.Kind == EntityKind.Placed && e.LodLevel is LodLevel.Hd or LodLevel.OrphanHd)
            {
                var key = ((int)MathF.Floor(e.Position.X / Cell), (int)MathF.Floor(e.Position.Y / Cell));
                counts[key] = counts.GetValueOrDefault(key) + 1;
                if (counts[key] % 8 == 0)
                {
                    (heights.TryGetValue(key, out List<float>? list) ? list : heights[key] = []).Add(e.Position.Z);
                }
            }
        }

        var chosen = new List<Vector2>();
        foreach (((int x, int y) key, int count) in counts.OrderByDescending(c => c.Value))
        {
            var spot = new Vector2((key.x + 0.5f) * Cell, (key.y + 0.5f) * Cell);
            if (chosen.Any(c => Vector2.Distance(c, spot) < 2500))
            {
                continue;
            }

            chosen.Add(spot);
            float ground = heights.TryGetValue(key, out List<float>? zs) && zs.Count > 0 ? zs.Order().ElementAt(zs.Count / 4) : 0;
            views.Add(new WorldViewpoint(
                $"Busy district {chosen.Count} ({spot.X.ToString("0", CultureInfo.InvariantCulture)}, {spot.Y.ToString("0", CultureInfo.InvariantCulture)}), {count:N0} placements",
                new Vector3(spot.X, spot.Y - 260, ground + 90),
                MathF.PI / 2,
                -0.32f,
                40));
            if (chosen.Count >= busiest)
            {
                break;
            }
        }

        return views;
    }

    /// <summary>A camera a little south of and above a point, looking north and down at it.</summary>
    public static WorldViewpoint Above(Vector3 point, string name = "Here")
    {
        const float Back = 120, Up = 70;
        return new WorldViewpoint(name, point + new Vector3(0, -Back, Up), MathF.PI / 2, -MathF.Atan2(Up, Back), 30);
    }

    /// <summary>A camera that shows something of <paramref name="radius"/> at <paramref name="target"/> whole, from the south-west.</summary>
    public static WorldViewpoint Framing(Vector3 target, float radius, string name = "Selection")
    {
        float distance = Math.Clamp(radius * 2.6f, 20, 3000);
        var direction = Vector3.Normalize(new Vector3(0.55f, 0.65f, -0.5f));
        Vector3 eye = target - (direction * distance);
        return new WorldViewpoint(name, eye, MathF.Atan2(direction.Y, direction.X), MathF.Asin(direction.Z), Math.Clamp(distance * 0.5f, 5, 400));
    }

    /// <summary>What a placement is, for the inspector.</summary>
    public static PlacementInfo Describe(WorldIndex world, WorldPlacement placement, NameDictionary? names = null, Func<int, PropInstance[]>? readBatch = null)
    {
        string Name(uint hash) => world.NameOf(hash) ?? names?.Find(hash) ?? $"0x{hash:X8}";
        var facts = new List<PlacementFact>();
        if (!placement.IsProp)
        {
            int i = (int)placement.Index;
            WorldEntity e = world.Entities[i];
            DrawableRef? model = world.DrawableOf(i);
            string kind = e.Kind switch
            {
                EntityKind.InteriorContent => "Interior content",
                EntityKind.InteriorPlacement => "Interior placement",
                _ => "Map entity",
            };
            facts.Add(new("Kind", $"{kind}, {LodName(e.LodLevel)}"));
            AddTransform(facts, e.Position, e.Rotation, e.ScaleXY == e.ScaleZ ? $"{e.ScaleXY:0.###}" : $"{e.ScaleXY:0.###} across, {e.ScaleZ:0.###} up");
            float lod = world.LodDistance(i);
            facts.Add(new("LOD distance", e.LodDistance >= 0 ? $"{lod:0.#} m" : lod >= 0 ? $"{lod:0.#} m (the archetype's)" : "not given"));
            if (e.NumChildren > 0 || e.ChildLodDistance > 0)
            {
                facts.Add(new("Children", $"{world.Children(i).Length:N0} within {e.ChildLodDistance:0.#} m"));
            }

            facts.Add(new("Archetype", $"0x{e.ArchetypeHash:X8}" + (e.Archetype >= 0 ? $", radius {world.Archetypes[e.Archetype].SphereRadius:0.#} m" : ", definition not found")));
            AddModel(facts, world, model);
            AddMapFile(facts, world, e.MapFile, Name);
            if (e.Flags != 0)
            {
                facts.Add(new("Flags", $"0x{e.Flags:X8}"));
            }

            WorldPlacement? parent = e.Parent >= 0 ? WorldPlacement.Entity(e.Parent)
                : e.ParentInstance >= 0 && BatchOf(world, e.ParentInstance) is int batch and >= 0 ? WorldPlacement.Prop(batch, e.ParentInstance)
                : null;
            WorldPlacement[] children = [.. world.Children(i).ToArray().Take(500).Select(WorldPlacement.Entity)];
            return new PlacementInfo(placement, Name(e.ArchetypeHash), $"{kind} · {LodName(e.LodLevel)} · {ArchiveOf(world, e.MapFile)}", e.ArchetypeHash, e.Position, e.Rotation, Math.Max(e.Radius, 1), facts, parent, children, model, e.MapFile);
        }

        PropBatch b = world.Batches[placement.Batch];
        int k = (int)(placement.Index - b.FirstInstance);
        PropInstance[] props = readBatch?.Invoke(placement.Batch) ?? world.ReadInstances(placement.Batch);
        PropInstance prop = (uint)k < (uint)props.Length ? props[k] : default;
        DrawableRef? propModel = b.Archetype >= 0 && world.Archetypes[b.Archetype].Drawable is int d and >= 0 ? world.Drawables[d] : world.FindDrawable(b.ArchetypeHash);
        facts.Add(new("Kind", $"Prop {k + 1:N0} of a batch of {b.InstanceCount:N0}, {LodName(b.LodLevel)}"));
        Vector3 scale = prop.Scale;
        AddTransform(facts, prop.Position, prop.Rotation, scale.X == scale.Y && scale.Y == scale.Z ? $"{scale.X:0.###}" : $"{scale.X:0.###}, {scale.Y:0.###}, {scale.Z:0.###}");
        facts.Add(new("LOD distance", $"{b.LodDistance:0.#} m (the batch's)"));
        if (prop.Tint != 0)
        {
            facts.Add(new("Tint", $"0x{prop.Tint:X8}"));
        }

        facts.Add(new("Archetype", $"0x{b.ArchetypeHash:X8}"));
        AddModel(facts, world, propModel);
        AddMapFile(facts, world, b.MapFile, Name);
        var standsFor = new List<WorldPlacement>();
        for (int i = 0; i < world.Entities.Length && standsFor.Count < 500; i++)
        {
            if (world.Entities[i].ParentInstance == placement.Index)
            {
                standsFor.Add(WorldPlacement.Entity(i));
            }
        }

        if (standsFor.Count > 0)
        {
            facts.Add(new("Stands in for", $"{standsFor.Count:N0} entities"));
        }

        float radius = b.Archetype >= 0 ? world.Archetypes[b.Archetype].SphereRadius * MathF.Max(scale.X, MathF.Max(scale.Y, scale.Z)) : 2;
        return new PlacementInfo(placement, Name(b.ArchetypeHash), $"Prop · {LodName(b.LodLevel)} · {ArchiveOf(world, b.MapFile)}", b.ArchetypeHash, prop.Position, prop.Rotation, Math.Max(radius, 0.5f), facts, null, standsFor, propModel, b.MapFile);
    }

    /// <summary>A placement's name and level, short, for lists.</summary>
    public static string Label(WorldIndex world, WorldPlacement placement, NameDictionary? names = null)
    {
        uint hash = placement.IsProp ? world.Batches[placement.Batch].ArchetypeHash : world.Entities[(int)placement.Index].ArchetypeHash;
        LodLevel level = placement.IsProp ? world.Batches[placement.Batch].LodLevel : world.Entities[(int)placement.Index].LodLevel;
        return $"{world.NameOf(hash) ?? names?.Find(hash) ?? $"0x{hash:X8}"} ({LodName(level)})";
    }

    /// <summary>The batch a prop (by its index among all props) belongs to, or −1.</summary>
    public static int BatchOf(WorldIndex world, long instance)
    {
        PropBatch[] batches = world.Batches;
        int low = 0, high = batches.Length - 1;
        while (low <= high)
        {
            int middle = (low + high) >>> 1;
            if (instance < batches[middle].FirstInstance)
            {
                high = middle - 1;
            }
            else if (instance >= batches[middle].FirstInstance + batches[middle].InstanceCount)
            {
                low = middle + 1;
            }
            else
            {
                return middle;
            }
        }

        // Batches are not always in instance order: look through them all.
        for (int b = 0; b < batches.Length; b++)
        {
            if (instance >= batches[b].FirstInstance && instance < batches[b].FirstInstance + batches[b].InstanceCount)
            {
                return b;
            }
        }

        return -1;
    }

    private static string ArchiveOf(WorldIndex world, int mapFile) =>
        (uint)mapFile < (uint)world.MapFiles.Length ? Path.GetFileName(world.Archives[world.MapFiles[mapFile].Archive].Path) : "unknown file";

    public static string LodName(LodLevel level) => level switch
    {
        LodLevel.Hd => "HD",
        LodLevel.OrphanHd => "orphan HD",
        LodLevel.Lod => "LOD",
        LodLevel.Slod1 => "SLOD1",
        LodLevel.Slod2 => "SLOD2",
        LodLevel.Slod3 => "SLOD3",
        LodLevel.Slod4 => "SLOD4",
        _ => level.ToString(),
    };

    private static void AddTransform(List<PlacementFact> facts, Vector3 position, Quaternion rotation, string scale)
    {
        facts.Add(new("Position", $"{position.X:0.##}, {position.Y:0.##}, {position.Z:0.##}"));
        (float yaw, float pitch, float roll) = Angles(rotation);
        facts.Add(new("Rotation", $"heading {yaw:0.#}°, pitch {pitch:0.#}°, roll {roll:0.#}°"));
        facts.Add(new("Quaternion", $"{rotation.X:0.####}, {rotation.Y:0.####}, {rotation.Z:0.####}, {rotation.W:0.####}"));
        facts.Add(new("Scale", scale));
    }

    private static void AddModel(List<PlacementFact> facts, WorldIndex world, DrawableRef? model) =>
        facts.Add(new("Model", model is { } m
            ? $"{Path.GetFileName(world.Archives[m.Archive].Path)} at 0x{m.EntryOffset:X}" + (m.DictionaryIndex == DrawableRef.NotInDictionary ? string.Empty : $", drawable {m.DictionaryIndex} of a dictionary")
            : "not found"));

    private static void AddMapFile(List<PlacementFact> facts, WorldIndex world, int mapFile, Func<uint, string> name)
    {
        if ((uint)mapFile < (uint)world.MapFiles.Length)
        {
            MapFile file = world.MapFiles[mapFile];
            facts.Add(new("Map file", $"{name(file.NameHash)} in {Path.GetFileName(world.Archives[file.Archive].Path)} at 0x{file.EntryOffset:X}"));
        }
    }

    /// <summary>Turns about Z (heading, from +X towards +Y), X (pitch) and Y (roll), in degrees.</summary>
    private static (float Yaw, float Pitch, float Roll) Angles(Quaternion q)
    {
        float yaw = MathF.Atan2(2 * ((q.W * q.Z) + (q.X * q.Y)), 1 - (2 * ((q.Y * q.Y) + (q.Z * q.Z))));
        float sinPitch = Math.Clamp(2 * ((q.W * q.X) + (q.Y * q.Z)), -1, 1);
        float pitch = MathF.Asin(sinPitch);
        float roll = MathF.Atan2(2 * ((q.W * q.Y) - (q.X * q.Z)), 1 - (2 * ((q.X * q.X) + (q.Y * q.Y))));
        const float Degrees = 180 / MathF.PI;
        return (yaw * Degrees, pitch * Degrees, roll * Degrees);
    }
}
