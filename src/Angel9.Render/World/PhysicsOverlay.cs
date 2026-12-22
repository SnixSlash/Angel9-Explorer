using System.Numerics;
using Angel9.Formats.Models;
using Angel9.Formats.Navigation;
using Angel9.Formats.Physics;
using Angel9.Render.Gpu;
using Angel9.Render.Scene;

namespace Angel9.Render.World;

/// <summary>A collision bound or a navmesh tile the map can draw, with its box in the world.</summary>
/// <param name="Key">Whatever the loader needs to find it (an archive and entry offset).</param>
public sealed record OverlayItem(object Key, PhysicsKind Kind, Vector3 Min, Vector3 Max, string Name)
{
    public Vector3 Centre => (Min + Max) / 2;

    public float Radius => Math.Max(1, (Max - Min).Length() / 2);
}

/// <summary>An item, decoded: what is drawn, and what it can say about a polygon of it.</summary>
public sealed record OverlayData(ShownData Shown, Func<SourceRef, Vector3, PickedItem> Describe);

/// <summary>What a pick on the overlay hit: an item, and the decoded data it was drawn from.</summary>
public sealed record OverlayHit(OverlayItem Item);

/// <summary>
/// Collision, navmeshes and road paths drawn with the world in the 3D map, near the camera: items
/// within range are added as streamed archetypes (decoded and built on the renderer's loader
/// threads, nearest first, evicted under the GPU budget like the world's models) and drawn as a
/// translucent layer pulled towards the viewer, so they show over the surfaces they lie on. Paths
/// are drawn as lines. Thread-safe: the UI changes the settings, the streamer selects.
/// </summary>
public sealed class PhysicsOverlay : IWorldOverlay
{
    private const float GridCell = 256;
    private const int KeptShown = 192;
    private const byte LayerAlpha = 150;

    private readonly Dictionary<(int X, int Y), List<int>> _grid = [];
    private readonly OverlayItem[] _items;
    private readonly Func<OverlayItem, CancellationToken, OverlayData> _load;
    private readonly Dictionary<int, int> _archetypes = [];
    private readonly Lock _gate = new();
    private readonly LinkedList<(int Item, OverlayData Data)> _shown = [];
    private static readonly Dictionary<uint, PreparedTexture> Swatches = [];

    /// <param name="load">Reads and builds an item (on a loader thread).</param>
    public PhysicsOverlay(IReadOnlyList<OverlayItem> items, Func<OverlayItem, CancellationToken, OverlayData> load)
    {
        _items = [.. items];
        _load = load;
        for (int i = 0; i < _items.Length; i++)
        {
            OverlayItem item = _items[i];
            for (int x = Cell(item.Min.X); x <= Cell(item.Max.X); x++)
            {
                for (int y = Cell(item.Min.Y); y <= Cell(item.Max.Y); y++)
                {
                    if (!_grid.TryGetValue((x, y), out List<int>? list))
                    {
                        _grid[(x, y)] = list = [];
                    }

                    list.Add(i);
                }
            }
        }
    }

    public IReadOnlyList<OverlayItem> Items => _items;

    /// <summary>Draws opaque and lit, in each polygon's colour, rather than see-through over the world: for when the world's models are hidden.</summary>
    public bool Opaque { get; init; }

    public bool ShowCollision { get; set; }

    public bool ShowNavMesh { get; set; }

    public bool ShowPaths { get; set; }

    /// <summary>Collision is drawn within this many metres of the camera.</summary>
    public float CollisionRange { get; set; } = 220;

    /// <summary>Navmesh tiles are drawn within this many metres of the camera.</summary>
    public float NavMeshRange { get; set; } = 450;

    /// <summary>Paths are drawn within this many metres of the camera.</summary>
    public float PathRange { get; set; } = 900;

    /// <summary>The road graph, once read; null until then.</summary>
    public RoadGraph? Roads
    {
        get;
        set
        {
            field = value;
            _roadGrid = value is null ? null : RoadGrid(value);
        }
    }

    private Dictionary<(int X, int Y), List<(int A, int B)>>? _roadGrid;

    /// <summary>Lines drawn with the paths: the outline of what was picked, say.</summary>
    public LineVertex[] Extra { get; set; } = [];

    /// <summary>Items drawn in the last pass, for the readout.</summary>
    public int Drawn { get; private set; }

    /// <summary>The data an item was drawn from, if it is still kept (the last ones loaded are).</summary>
    public OverlayData? DataOf(OverlayItem item)
    {
        int index = Array.IndexOf(_items, item);
        lock (_gate)
        {
            for (LinkedListNode<(int Item, OverlayData Data)>? node = _shown.First; node is not null; node = node.Next)
            {
                if (node.Value.Item == index)
                {
                    return node.Value.Data;
                }
            }
        }

        return null;
    }

    /// <summary>Reads an item now (on the calling thread) and keeps it, for picking when it was evicted.</summary>
    public OverlayData Load(OverlayItem item, CancellationToken cancellationToken = default)
    {
        OverlayData data = DataOf(item) ?? _load(item, cancellationToken);
        Keep(Array.IndexOf(_items, item), data);
        return data;
    }

    public void Select(Vector3 eye, RenderScene scene, List<OverlayInstance> into)
    {
        int drawn = 0;
        float range = Math.Max(ShowCollision ? CollisionRange : 0, ShowNavMesh ? NavMeshRange : 0);
        if (range > 0)
        {
            var seen = new HashSet<int>();
            for (int x = Cell(eye.X - range); x <= Cell(eye.X + range); x++)
            {
                for (int y = Cell(eye.Y - range); y <= Cell(eye.Y + range); y++)
                {
                    if (!_grid.TryGetValue((x, y), out List<int>? list))
                    {
                        continue;
                    }

                    foreach (int i in list)
                    {
                        OverlayItem item = _items[i];
                        bool wanted = item.Kind switch
                        {
                            PhysicsKind.Bounds => ShowCollision && Distance(eye, item) <= CollisionRange,
                            PhysicsKind.NavMesh => ShowNavMesh && Distance(eye, item) <= NavMeshRange,
                            _ => false,
                        };
                        if (wanted && seen.Add(i))
                        {
                            into.Add(new OverlayInstance(ArchetypeFor(scene, i), InstanceData.From(Matrix4x4.Identity, Vector4.One), new OverlayHit(item)));
                            drawn++;
                        }
                    }
                }
            }
        }

        Drawn = drawn;
        scene.Lines = ShowPaths && Roads is { } roads && _roadGrid is { } grid ? [.. PathLines(roads, grid, eye, PathRange), .. Extra] : Extra;
    }

    /// <summary>Every linked pair of the graph, by the grid cells its ends are in.</summary>
    public static Dictionary<(int X, int Y), List<(int A, int B)>> RoadGrid(RoadGraph roads)
    {
        var grid = new Dictionary<(int X, int Y), List<(int A, int B)>>();
        foreach ((int a, int b) in RoadExport.Pairs(roads))
        {
            Vector3 p = roads.Nodes[a].Position;
            if (!float.IsFinite(p.X) || !float.IsFinite(p.Y))
            {
                continue;
            }

            (int, int) cell = (Cell(p.X), Cell(p.Y));
            if (!grid.TryGetValue(cell, out List<(int A, int B)>? list))
            {
                grid[cell] = list = [];
            }

            list.Add((a, b));
        }

        return grid;
    }

    /// <summary>The road graph's links near a point as lines, coloured by road class.</summary>
    public static LineVertex[] PathLines(RoadGraph roads, Dictionary<(int X, int Y), List<(int A, int B)>> grid, Vector3 eye, float range)
    {
        var lines = new List<LineVertex>();
        float range2 = range * range;
        var lift = new Vector3(0, 0, 0.4f);
        for (int x = Cell(eye.X - range); x <= Cell(eye.X + range); x++)
        {
            for (int y = Cell(eye.Y - range); y <= Cell(eye.Y + range); y++)
            {
                if (!grid.TryGetValue((x, y), out List<(int A, int B)>? pairs))
                {
                    continue;
                }

                foreach ((int a, int b) in pairs)
                {
                    Vector3 p = roads.Nodes[a].Position;
                    Vector3 q = roads.Nodes[b].Position;
                    if (!float.IsFinite(q.X) || Vector2.DistanceSquared(new(p.X, p.Y), new(eye.X, eye.Y)) > range2)
                    {
                        continue;
                    }

                    uint color = SurfaceNames.ToRgba(RoadColor(roads.Nodes[a]));
                    lines.Add(new LineVertex(p + lift, color));
                    lines.Add(new LineVertex(q + lift, color));
                }
            }
        }

        return [.. lines];
    }

    /// <summary>A path node's colour, sRGB 0xRRGGBB: boats blue, junctions white, else by road class from fast (red) to slow (yellow-green).</summary>
    public static uint RoadColor(in RoadNode node)
    {
        if (RoadGraph.HasFlag(node.Flags, RoadGraph.WaterBit))
        {
            return 0x4FA3FF;
        }

        return node.RoadClass switch
        {
            0 => 0xFF4D4D,
            1 => 0xFF8A3D,
            2 => 0xFFC23D,
            3 or 4 => 0xF2E35C,
            5 or 11 => 0xB8E35C,
            _ => 0x7FD98C,
        };
    }

    private int ArchetypeFor(RenderScene scene, int index)
    {
        if (_archetypes.TryGetValue(index, out int id))
        {
            return id;
        }

        OverlayItem item = _items[index];
        id = scene.Add(new Archetype(item.Name, new BoundingSphere(item.Centre, item.Radius), [float.PositiveInfinity], token => Build(index, token)));
        _archetypes[index] = id;
        return id;
    }

    private ArchetypeContent Build(int index, CancellationToken cancellationToken)
    {
        OverlayData loaded = _load(_items[index], cancellationToken);
        Keep(index, loaded);
        ShownData shown = loaded.Shown;
        if (Opaque)
        {
            return new ArchetypeContent(ModelMeshes.Build(shown.Model), [.. shown.Model.Materials.Select(m => new MaterialDesc(m.Name, null, null, m.Color))]);
        }


        // Untextured vertex colours draw opaque; a 1×1 texture per colour, with alpha, draws them see-through.
        var meshes = new List<ModelMesh>(shown.Model.Meshes.Count);
        foreach (ModelMesh mesh in shown.Model.Meshes)
        {
            meshes.Add(new ModelMesh(mesh.Name, mesh.Positions, mesh.Indices, mesh.Normals, new Vector2[mesh.Positions.Length], mesh.Material, mesh.Colors));
        }

        var model = new Model(shown.Model.Name, meshes, shown.Model.Materials);
        MeshData data = ModelMeshes.Build(model);
        MaterialDesc[] materials =
        [
            .. shown.Model.Materials.Select(m => new MaterialDesc(m.Name, new PreparedTextureDesc(Swatch(m.Color ?? Vector4.One)), null, m.Color, MaterialAlpha.Decal)),
        ];
        return new ArchetypeContent(data, materials);
    }

    private void Keep(int index, OverlayData data)
    {
        lock (_gate)
        {
            for (LinkedListNode<(int Item, OverlayData Data)>? node = _shown.First; node is not null; node = node.Next)
            {
                if (node.Value.Item == index)
                {
                    _shown.Remove(node);
                    break;
                }
            }

            _shown.AddFirst((index, data));
            while (_shown.Count > KeptShown)
            {
                _shown.RemoveLast();
            }
        }
    }

    private static PreparedTexture Swatch(Vector4 color)
    {
        byte C(float v) => (byte)Math.Clamp((int)MathF.Round(v * 255), 0, 255);
        uint key = (uint)(C(color.X) | (C(color.Y) << 8) | (C(color.Z) << 16));
        lock (Swatches)
        {
            if (!Swatches.TryGetValue(key, out PreparedTexture? texture))
            {
                byte[] rgba = [C(color.X), C(color.Y), C(color.Z), LayerAlpha];
                texture = TexturePreparer.FromImage($"overlay {key:X6}", new ModelImage(rgba, 1, 1), srgb: true);
                Swatches[key] = texture;
            }

            return texture;
        }
    }

    private static float Distance(Vector3 eye, OverlayItem item)
    {
        Vector3 nearest = Vector3.Clamp(eye, item.Min, item.Max);
        return Vector2.Distance(new Vector2(eye.X, eye.Y), new Vector2(nearest.X, nearest.Y));
    }

    private static int Cell(float v) => (int)MathF.Floor(v / GridCell);
}
