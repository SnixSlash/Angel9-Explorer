using System.Numerics;
using Angel9.Formats.Models;
using Angel9.Formats.Navigation;
using Angel9.Formats.Physics;

namespace Angel9.Render.World;

/// <summary>Something drawn into the 2D map's pixels after its placements, in the background.</summary>
public interface IMapRasterOverlay
{
    /// <summary>Draws into the map's pixels (0xAARRGGBB, row by row) for this view. Called off the UI thread.</summary>
    void Render(MapView view, uint[] pixels);

    /// <summary>Raised (on any thread) when what it draws has changed, so the map draws again.</summary>
    event Action? Changed;
}

/// <summary>
/// Collision, navmeshes and paths on the 2D map: road paths as lines coloured by road class;
/// navmesh tiles and collision bounds as outlines from afar and, zoomed in, as their polygons
/// seen from above, coloured as in 3D (tiles and bounds are read in the background as they come
/// into view). Clicks find the polygon or path node under the pointer.
/// </summary>
public sealed class PhysicsMapRaster : IMapRasterOverlay
{
    /// <summary>Navmesh polygons are drawn at this many metres per pixel and closer; tile outlines farther out.</summary>
    public const double NavMeshDetail = 1.6;

    /// <summary>Collision polygons are drawn at this many metres per pixel and closer; boxes farther out.</summary>
    public const double CollisionDetail = 0.7;

    private const double TileOutlineLimit = 8;
    private const double BoxOutlineLimit = 6;
    private const int KeptFlat = 700;
    private const byte FillAlpha = 150;

    private readonly PhysicsOverlay _overlay;
    private readonly Lock _gate = new();
    private readonly Dictionary<OverlayItem, Flat> _flat = [];
    private readonly LinkedList<OverlayItem> _recent = [];
    private readonly HashSet<OverlayItem> _queued = [];
    private readonly Queue<OverlayItem> _queue = new();
    private Task _worker = Task.CompletedTask;
    private long _changedAt;

    public PhysicsMapRaster(PhysicsOverlay overlay) => _overlay = overlay;

    public event Action? Changed;

    public bool ShowCollision { get; set; }

    public bool ShowNavMesh { get; set; }

    public bool ShowPaths { get; set; }

    public void Render(MapView view, uint[] pixels)
    {
        (double x0, double y0, double x1, double y1) = view.Area;
        double mpp = view.MetresPerPixel;
        var wanted = new List<OverlayItem>();
        foreach (OverlayItem item in _overlay.Items)
        {
            if (item.Max.X < x0 || item.Min.X > x1 || item.Max.Y < y0 || item.Min.Y > y1)
            {
                continue;
            }

            bool navmesh = item.Kind == PhysicsKind.NavMesh;
            if (navmesh ? !ShowNavMesh : !ShowCollision)
            {
                continue;
            }

            double detail = navmesh ? NavMeshDetail : CollisionDetail;
            if (mpp <= detail)
            {
                if (FlatOf(item) is { } flat)
                {
                    Fill(view, pixels, flat);
                    continue;
                }

                wanted.Add(item);
            }

            if (mpp <= (navmesh ? TileOutlineLimit : BoxOutlineLimit))
            {
                Box(view, pixels, item.Min, item.Max, navmesh ? 0x60D4C24Au : 0x60E07B53u);
            }
        }

        Request(wanted, new Vector2((float)((x0 + x1) / 2), (float)((y0 + y1) / 2)));
        if (ShowPaths && _overlay.Roads is { } roads)
        {
            DrawPaths(view, pixels, roads);
        }
    }

    /// <summary>What is under a point of the map, topmost first: a path node, a navmesh polygon, a collision polygon.</summary>
    /// <param name="tolerance">How far off a path node may be, in metres.</param>
    public PickedItem? Pick(Vector2 point, double tolerance)
    {
        if (ShowPaths && _overlay.Roads is { } roads)
        {
            int best = -1;
            float nearest = (float)tolerance;
            for (int i = 0; i < roads.Nodes.Length; i++)
            {
                Vector3 p = roads.Nodes[i].Position;
                float d = Vector2.Distance(new Vector2(p.X, p.Y), point);
                if (d < nearest)
                {
                    nearest = d;
                    best = i;
                }
            }

            if (best >= 0)
            {
                return PhysicsInspector.DescribeRoad(roads, best);
            }
        }

        (Flat Flat, int Triangle, float Z)? top = null;
        lock (_gate)
        {
            foreach ((OverlayItem item, Flat flat) in _flat)
            {
                if ((item.Kind == PhysicsKind.NavMesh ? !ShowNavMesh : !ShowCollision) || point.X < item.Min.X || point.X > item.Max.X || point.Y < item.Min.Y || point.Y > item.Max.Y)
                {
                    continue;
                }

                for (int t = 0; t < flat.Sources.Length; t++)
                {
                    if (Inside(flat, t, point, out float z) && (top is null || z > top.Value.Z))
                    {
                        top = (flat, t, z);
                    }
                }
            }
        }

        return top is { } hit ? hit.Flat.Data.Describe(hit.Flat.Sources[hit.Triangle], new Vector3(point, hit.Z)) : null;
    }

    private Flat? FlatOf(OverlayItem item)
    {
        lock (_gate)
        {
            return _flat.GetValueOrDefault(item);
        }
    }

    // Reads what came into view, nearest first, one at a time in the background.
    private void Request(List<OverlayItem> items, Vector2 centre)
    {
        if (items.Count == 0)
        {
            return;
        }

        lock (_gate)
        {
            _queue.Clear();
            foreach (OverlayItem item in items.OrderBy(i => Vector2.DistanceSquared(new Vector2(i.Centre.X, i.Centre.Y), centre)))
            {
                if (!_flat.ContainsKey(item))
                {
                    _queue.Enqueue(item);
                }
            }

            if (_worker.IsCompleted && _queue.Count > 0)
            {
                _worker = Task.Run(Work);
            }
        }
    }

    private void Work()
    {
        while (true)
        {
            OverlayItem item;
            lock (_gate)
            {
                if (!_queue.TryDequeue(out item!))
                {
                    return;
                }

                if (_flat.ContainsKey(item) || !_queued.Add(item))
                {
                    continue;
                }
            }

            try
            {
                var flat = new Flat(_overlay.Load(item));
                lock (_gate)
                {
                    _flat[item] = flat;
                    _recent.AddFirst(item);
                    while (_recent.Count > KeptFlat)
                    {
                        _flat.Remove(_recent.Last!.Value);
                        _recent.RemoveLast();
                    }
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or ObjectDisposedException or ArgumentException)
            {
                // Left as an outline.
            }
            finally
            {
                lock (_gate)
                {
                    _queued.Remove(item);
                }
            }

            // Draw again now and then while tiles arrive, not after every one.
            long now = Environment.TickCount64;
            if (now - Interlocked.Read(ref _changedAt) > 120)
            {
                Interlocked.Exchange(ref _changedAt, now);
                Changed?.Invoke();
            }
        }
    }

    private void DrawPaths(MapView view, uint[] pixels, RoadGraph roads)
    {
        double mpp = view.MetresPerPixel;
        foreach ((int a, int b) in RoadExport.Pairs(roads))
        {
            RoadNode n = roads.Nodes[a];
            if (mpp > 6 && n.RoadClass > 4 && !RoadGraph.HasFlag(n.Flags, RoadGraph.WaterBit))
            {
                continue;
            }

            Vector3 p = n.Position;
            Vector3 q = roads.Nodes[b].Position;
            if (!float.IsFinite(p.X) || !float.IsFinite(q.X))
            {
                continue;
            }

            Vector2 s = view.ToScreen(p.X, p.Y);
            Vector2 e = view.ToScreen(q.X, q.Y);
            uint color = 0xFF000000u | PhysicsOverlay.RoadColor(n);
            Line(pixels, view.Width, view.Height, s, e, color);
            if (mpp < 1.5)
            {
                Line(pixels, view.Width, view.Height, s + Vector2.UnitY, e + Vector2.UnitY, color);
            }
        }
    }

    private static void Fill(MapView view, uint[] pixels, Flat flat)
    {
        Span<Vector2> corners = stackalloc Vector2[3];
        for (int t = 0; t < flat.Sources.Length; t++)
        {
            for (int k = 0; k < 3; k++)
            {
                corners[k] = view.ToScreen(flat.Xy[(t * 6) + (k * 2)], flat.Xy[(t * 6) + (k * 2) + 1]);
            }

            Triangle(pixels, view.Width, view.Height, corners, (flat.Colors[t] & 0x00FFFFFFu) | ((uint)FillAlpha << 24));
        }
    }

    private static void Box(MapView view, uint[] pixels, Vector3 min, Vector3 max, uint color)
    {
        Vector2 a = view.ToScreen(min.X, min.Y);
        Vector2 b = view.ToScreen(max.X, min.Y);
        Vector2 c = view.ToScreen(max.X, max.Y);
        Vector2 d = view.ToScreen(min.X, max.Y);
        Line(pixels, view.Width, view.Height, a, b, color);
        Line(pixels, view.Width, view.Height, b, c, color);
        Line(pixels, view.Width, view.Height, c, d, color);
        Line(pixels, view.Width, view.Height, d, a, color);
    }

    /// <summary>A filled triangle, blended by the colour's alpha (0xAARRGGBB).</summary>
    private static void Triangle(uint[] pixels, int width, int height, ReadOnlySpan<Vector2> v, uint color)
    {
        float minX = MathF.Min(v[0].X, MathF.Min(v[1].X, v[2].X));
        float maxX = MathF.Max(v[0].X, MathF.Max(v[1].X, v[2].X));
        float minY = MathF.Min(v[0].Y, MathF.Min(v[1].Y, v[2].Y));
        float maxY = MathF.Max(v[0].Y, MathF.Max(v[1].Y, v[2].Y));
        int x0 = Math.Max(0, (int)MathF.Floor(minX));
        int x1 = Math.Min(width - 1, (int)MathF.Ceiling(maxX));
        int y0 = Math.Max(0, (int)MathF.Floor(minY));
        int y1 = Math.Min(height - 1, (int)MathF.Ceiling(maxY));
        if (x0 > x1 || y0 > y1)
        {
            return;
        }

        float area = Edge(v[0], v[1], v[2]);
        if (MathF.Abs(area) < 1e-6f)
        {
            return;
        }

        for (int y = y0; y <= y1; y++)
        {
            for (int x = x0; x <= x1; x++)
            {
                var p = new Vector2(x + 0.5f, y + 0.5f);
                float w0 = Edge(v[1], v[2], p);
                float w1 = Edge(v[2], v[0], p);
                float w2 = Edge(v[0], v[1], p);
                bool inside = area > 0 ? w0 >= 0 && w1 >= 0 && w2 >= 0 : w0 <= 0 && w1 <= 0 && w2 <= 0;
                if (inside)
                {
                    Blend(ref pixels[(y * width) + x], color);
                }
            }
        }
    }

    private static float Edge(Vector2 a, Vector2 b, Vector2 p) => ((b.X - a.X) * (p.Y - a.Y)) - ((b.Y - a.Y) * (p.X - a.X));

    private static void Line(uint[] pixels, int width, int height, Vector2 a, Vector2 b, uint color)
    {
        // Clip coarsely: skip lines wholly off one side.
        if ((a.X < 0 && b.X < 0) || (a.Y < 0 && b.Y < 0) || (a.X >= width && b.X >= width) || (a.Y >= height && b.Y >= height))
        {
            return;
        }

        int steps = (int)MathF.Ceiling(MathF.Max(MathF.Abs(b.X - a.X), MathF.Abs(b.Y - a.Y)));
        steps = Math.Clamp(steps, 1, 8192);
        for (int i = 0; i <= steps; i++)
        {
            Vector2 p = Vector2.Lerp(a, b, (float)i / steps);
            int x = (int)p.X;
            int y = (int)p.Y;
            if ((uint)x < (uint)width && (uint)y < (uint)height)
            {
                Blend(ref pixels[(y * width) + x], color);
            }
        }
    }

    private static void Blend(ref uint dst, uint src)
    {
        uint a = src >> 24;
        if (a >= 255)
        {
            dst = src;
            return;
        }

        uint inv = 255 - a;
        uint r = ((((src >> 16) & 0xFF) * a) + (((dst >> 16) & 0xFF) * inv)) / 255;
        uint g = ((((src >> 8) & 0xFF) * a) + (((dst >> 8) & 0xFF) * inv)) / 255;
        uint b = (((src & 0xFF) * a) + ((dst & 0xFF) * inv)) / 255;
        dst = 0xFF000000u | (r << 16) | (g << 8) | b;
    }

    private static bool Inside(Flat flat, int t, Vector2 p, out float z)
    {
        var a = new Vector2(flat.Xy[t * 6], flat.Xy[(t * 6) + 1]);
        var b = new Vector2(flat.Xy[(t * 6) + 2], flat.Xy[(t * 6) + 3]);
        var c = new Vector2(flat.Xy[(t * 6) + 4], flat.Xy[(t * 6) + 5]);
        z = flat.Z[t];
        float area = Edge(a, b, c);
        if (MathF.Abs(area) < 1e-9f)
        {
            return false;
        }

        float w0 = Edge(b, c, p);
        float w1 = Edge(c, a, p);
        float w2 = Edge(a, b, p);
        return area > 0 ? w0 >= 0 && w1 >= 0 && w2 >= 0 : w0 <= 0 && w1 <= 0 && w2 <= 0;
    }

    /// <summary>An item's triangles seen from above, in draw order (lowest first): corners, colour, height, source.</summary>
    private sealed class Flat
    {
        public Flat(OverlayData data)
        {
            Data = data;
            var triangles = new List<(float Z, float[] Xy, uint Color, SourceRef Source)>();
            Model model = data.Shown.Model;
            for (int m = 0; m < model.Meshes.Count; m++)
            {
                ModelMesh mesh = model.Meshes[m];
                for (int t = 0; t < mesh.TriangleCount; t++)
                {
                    Vector3 a = mesh.Positions[mesh.Indices[t * 3]];
                    Vector3 b = mesh.Positions[mesh.Indices[(t * 3) + 1]];
                    Vector3 c = mesh.Positions[mesh.Indices[(t * 3) + 2]];
                    uint rgba = mesh.Colors?[mesh.Indices[t * 3]] ?? 0xFFFFFFFFu;
                    uint argb = (rgba & 0xFF00FF00u) | ((rgba & 0xFF) << 16) | ((rgba >> 16) & 0xFF);
                    triangles.Add((MathF.Max(a.Z, MathF.Max(b.Z, c.Z)), [a.X, a.Y, b.X, b.Y, c.X, c.Y], argb, data.Shown.SourceOf(m, t) ?? default));
                }
            }

            triangles.Sort((x, y) => x.Z.CompareTo(y.Z));
            Xy = new float[triangles.Count * 6];
            Colors = new uint[triangles.Count];
            Z = new float[triangles.Count];
            Sources = new SourceRef[triangles.Count];
            for (int i = 0; i < triangles.Count; i++)
            {
                triangles[i].Xy.CopyTo(Xy, i * 6);
                Colors[i] = triangles[i].Color;
                Z[i] = triangles[i].Z;
                Sources[i] = triangles[i].Source;
            }
        }

        public OverlayData Data { get; }

        public float[] Xy { get; }

        public uint[] Colors { get; }

        public float[] Z { get; }

        public SourceRef[] Sources { get; }
    }
}
