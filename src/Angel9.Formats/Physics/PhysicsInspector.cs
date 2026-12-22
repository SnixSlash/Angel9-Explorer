using System.Globalization;
using System.Numerics;
using Angel9.Formats.Navigation;

namespace Angel9.Formats.Physics;

/// <summary>One line of what was picked: a label and a value.</summary>
public sealed record PickedFact(string Label, string Value);

/// <summary>What a click on collision or a navmesh hit, in words, with the outline to draw around it.</summary>
public sealed record PickedItem(string Title, string Subtitle, IReadOnlyList<PickedFact> Facts, Vector3[] Outline, Vector3 Point);

/// <summary>Says what a polygon of a bound or a tile is, for the Model tab and the map's inspector.</summary>
public static class PhysicsInspector
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    /// <summary>A collision polygon: its surface, shape, and where it is.</summary>
    public static PickedItem Describe(CollisionBounds bounds, SourceRef source, SurfaceNames names, Vector3 point, string? where = null)
    {
        CollisionGeometry child = bounds.Children[source.Part];
        CollisionPolygon polygon = child.Polygons[source.Item];
        ushort surface = child.SurfaceOf(polygon);
        string? name = names.Find(surface);
        var facts = new List<PickedFact>
        {
            new("Surface", name is null ? $"0x{surface:X4} (no known name)" : $"{name} (0x{surface:X4})"),
            new("Group", SurfaceNames.DisplayName(SurfaceNames.GroupOf(name))),
            new("Shape", Shape(polygon)),
            new("Polygon", $"{source.Item:N0} of {child.Polygons.Length:N0} in geometry {source.Part} of {bounds.Children.Count}"),
        };
        if ((uint)polygon.Material < (uint)child.Materials.Length)
        {
            facts.Add(new("Material", $"0x{child.Materials[polygon.Material].Raw:X16} (entry {polygon.Material} of {child.Materials.Length})"));
        }

        facts.Add(new("Point", Format(point)));
        if (where is not null)
        {
            facts.Add(new("Where", where));
        }

        return new PickedItem(name ?? $"Surface 0x{surface:X4}", $"Collision {Shape(polygon).ToLowerInvariant()}", facts, Outline(child, polygon), point);
    }

    /// <summary>A navmesh polygon: what its flags say, its corners, its neighbours.</summary>
    public static PickedItem Describe(NavMesh tile, int index, Vector3 point)
    {
        NavPolygon polygon = tile.Polygons[index];
        long kind = NavFlags.GroupOf(polygon);
        int neighbours = 0;
        for (int k = 0; k < polygon.Count; k++)
        {
            NavEdge edge = tile.Edges[polygon.FirstIndex + k];
            neighbours += edge.Polygon < tile.Polygons.Length && edge.AreaId == tile.AreaId ? 1 : 0;
        }

        var facts = new List<PickedFact>
        {
            new("Kind", $"{NavFlags.NameOf(kind)} ({NavFlags.Describe(kind)})"),
            new("Flags", $"0x{polygon.Flags:X8}: bits {NavFlags.Bits(polygon.Flags)}"),
            new("Other words", $"+0x08 0x{polygon.Word08:X8}, +0x1C 0x{polygon.Word1C:X8}, +0x20 0x{polygon.Word20:X8}, +0x24 0x{polygon.Word24:X8}"),
            new("Polygon", $"{index:N0} of {tile.Polygons.Length:N0}, {polygon.Count} corners, {neighbours} neighbours in the tile"),
            new("Tile", tile.IsVehicle ? $"a vehicle's navmesh (content flags {tile.ContentFlags})" : $"{tile.TileX}, {tile.TileY} (area {tile.AreaId}, content flags {tile.ContentFlags})"),
            new("Point", Format(point)),
        };
        Vector3[] outline = [.. tile.Corners(polygon)];
        return new PickedItem(NavFlags.NameOf(kind), "Navmesh polygon", facts, outline, point);
    }

    /// <summary>The road node nearest a point, if one is within <paramref name="radius"/> metres.</summary>
    public static PickedItem? DescribeRoad(RoadGraph graph, int node, Func<uint, string?>? streetName = null)
    {
        if ((uint)node >= (uint)graph.Nodes.Length)
        {
            return null;
        }

        RoadNode n = graph.Nodes[node];
        var facts = new List<PickedFact>
        {
            new("Road", RoadGraph.Describe(n)),
            new("Speed limit", $"{n.SpeedLimit:0.#} m/s ({n.SpeedLimit * 2.23694f:0} mph)"),
            new("Street", n.StreetName == 0 ? "none" : streetName?.Invoke(n.StreetName) ?? $"0x{n.StreetName:X8}"),
            new("Flags", $"0x{n.Flags:X13}"),
            new("Links", $"{n.LinkCount}: " + string.Join(", ", graph.LinksOf(node).ToArray().Select(l => $"node {l.Target} ({l.Length} m, {l.LanesTo}/{l.LanesFrom} lanes)"))),
            new("Node", $"{node:N0} of {graph.Nodes.Length:N0}"),
            new("Point", Format(n.Position)),
        };
        var outline = new List<Vector3>();
        foreach (RoadLink link in graph.LinksOf(node))
        {
            if ((uint)link.Target < (uint)graph.Nodes.Length)
            {
                outline.Add(n.Position);
                outline.Add(graph.Nodes[link.Target].Position);
            }
        }

        return new PickedItem($"Path node {node}", "Road graph", facts, [.. outline], n.Position);
    }

    public static string Format(Vector3 p) => string.Create(Invariant, $"{p.X:0.##}, {p.Y:0.##}, {p.Z:0.##}");

    private static string Shape(CollisionPolygon polygon) => polygon.Shape switch
    {
        CollisionShape.Triangle => "Triangle",
        CollisionShape.Box => "Box",
        CollisionShape.Sphere => string.Create(Invariant, $"Sphere, radius {polygon.Radius:0.###} m"),
        CollisionShape.Capsule => string.Create(Invariant, $"Capsule, radius {polygon.Radius:0.###} m"),
        CollisionShape.Cylinder => string.Create(Invariant, $"Cylinder, radius {polygon.Radius:0.###} m"),
        _ => "Unknown",
    };

    /// <summary>A loop around the polygon: a triangle's corners, a box's four stored corners, a round shape's axis.</summary>
    private static Vector3[] Outline(CollisionGeometry child, CollisionPolygon p)
    {
        Vector3[] v = child.Vertices;
        return p.Shape switch
        {
            CollisionShape.Triangle => [v[p.A], v[p.B], v[p.C]],
            CollisionShape.Box => [v[p.A], v[p.B], v[p.C], v[p.D]],
            CollisionShape.Capsule or CollisionShape.Cylinder => [v[p.A], v[p.B]],
            CollisionShape.Sphere => [v[p.A] - new Vector3(p.Radius, 0, 0), v[p.A] + new Vector3(p.Radius, 0, 0)],
            _ => [],
        };
    }
}
