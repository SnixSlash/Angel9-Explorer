using System.Numerics;
using Angel9.Formats.Models;

namespace Angel9.Formats.Physics;

/// <summary>One line of a legend: a colour, what it stands for, and how much of the shown data has it.</summary>
/// <param name="Key">What the line stands for (a surface id, a flag), for filtering.</param>
/// <param name="Color">sRGB 0xRRGGBB.</param>
/// <param name="Count">Polygons (or other items) shown with this colour.</param>
public sealed record LegendRow(long Key, string Name, string Detail, uint Color, int Count)
{
    public string ColorHex => $"#{Color:X6}";
}

/// <summary>Which item of the source a triangle of a built mesh came from.</summary>
/// <param name="Part">A bound's child, or 0 where there is only one part.</param>
/// <param name="Item">The polygon (or other item) within it.</param>
public readonly record struct SourceRef(int Part, int Item);

/// <summary>
/// Data shown as a model: the model itself (one mesh per colour group, vertex colours), its
/// legend, and for every triangle the source item it came from, so a click can say what it hit.
/// </summary>
public sealed class ShownData
{
    private readonly SourceRef[][] _sources;

    public ShownData(Model model, IReadOnlyList<LegendRow> legend, SourceRef[][] sources)
    {
        Model = model;
        Legend = legend;
        _sources = sources;
    }

    public Model Model { get; }

    public IReadOnlyList<LegendRow> Legend { get; }

    /// <summary>The source item of a triangle of one of <see cref="Model"/>'s meshes, or null.</summary>
    public SourceRef? SourceOf(int mesh, int triangle) =>
        (uint)mesh < (uint)_sources.Length && (uint)triangle < (uint)_sources[mesh].Length ? _sources[mesh][triangle] : null;

    /// <summary>
    /// The nearest triangle a ray hits: the mesh, the triangle and the distance along the ray
    /// (in the model's own space). Brute force; fine for the hundreds of thousands of triangles
    /// a bound or a tile has.
    /// </summary>
    public (int Mesh, int Triangle, float Distance)? Pick(Vector3 origin, Vector3 direction)
    {
        (int, int, float)? best = null;
        float nearest = float.MaxValue;
        for (int m = 0; m < Model.Meshes.Count; m++)
        {
            ModelMesh mesh = Model.Meshes[m];
            Vector3[] p = mesh.Positions;
            int[] index = mesh.Indices;
            for (int t = 0; t < index.Length / 3; t++)
            {
                if (Intersect(origin, direction, p[index[t * 3]], p[index[(t * 3) + 1]], p[index[(t * 3) + 2]], out float distance) && distance < nearest)
                {
                    nearest = distance;
                    best = (m, t, distance);
                }
            }
        }

        return best;
    }

    /// <summary>Möller–Trumbore, both sides.</summary>
    public static bool Intersect(Vector3 origin, Vector3 direction, Vector3 a, Vector3 b, Vector3 c, out float distance)
    {
        distance = 0;
        Vector3 e1 = b - a;
        Vector3 e2 = c - a;
        Vector3 p = Vector3.Cross(direction, e2);
        float det = Vector3.Dot(e1, p);
        if (MathF.Abs(det) < 1e-12f)
        {
            return false;
        }

        float inverse = 1 / det;
        Vector3 s = origin - a;
        float u = Vector3.Dot(s, p) * inverse;
        if (u is < 0 or > 1)
        {
            return false;
        }

        Vector3 q = Vector3.Cross(s, e1);
        float v = Vector3.Dot(direction, q) * inverse;
        if (v < 0 || u + v > 1)
        {
            return false;
        }

        distance = Vector3.Dot(e2, q) * inverse;
        return distance > 0;
    }
}

/// <summary>Builds what the Model tab, the map and the exporters show of a collision bound.</summary>
public static class CollisionModel
{
    /// <summary>
    /// The bound as a model with one mesh per surface, each in its surface's colour (vertex
    /// colours, and the material's colour for exporters), with a legend of surfaces.
    /// </summary>
    /// <param name="hidden">Surfaces to leave out (the legend still lists them).</param>
    public static ShownData Build(CollisionBounds bounds, string name, SurfaceNames? names = null, IReadOnlySet<ushort>? hidden = null)
    {
        names ??= SurfaceNames.Default;
        var meshes = new Dictionary<ushort, ShapeMesh>();
        var counts = new Dictionary<ushort, int>();
        var sources = new Dictionary<ushort, List<SourceRef>>();
        Span<Vector3> corners = stackalloc Vector3[4];
        for (int c = 0; c < bounds.Children.Count; c++)
        {
            CollisionGeometry child = bounds.Children[c];
            Vector3[] v = child.Vertices;
            for (int i = 0; i < child.Polygons.Length; i++)
            {
                CollisionPolygon p = child.Polygons[i];
                if (p.Shape == CollisionShape.Unknown)
                {
                    continue;
                }

                ushort surface = child.SurfaceOf(p);
                counts[surface] = counts.GetValueOrDefault(surface) + 1;
                if (hidden?.Contains(surface) == true)
                {
                    continue;
                }

                if (!meshes.TryGetValue(surface, out ShapeMesh? mesh))
                {
                    meshes[surface] = mesh = new ShapeMesh();
                    sources[surface] = [];
                }

                uint rgba = SurfaceNames.ToRgba(names.ColorOf(surface));
                int before = mesh.TriangleCount;
                switch (p.Shape)
                {
                    case CollisionShape.Triangle:
                        mesh.Triangle(v[p.A], v[p.B], v[p.C], rgba, i);
                        break;
                    case CollisionShape.Box:
                        mesh.Box(v[p.A], v[p.B], v[p.C], v[p.D], rgba, i);
                        break;
                    case CollisionShape.Sphere:
                        mesh.Sphere(v[p.A], p.Radius, rgba, i);
                        break;
                    case CollisionShape.Capsule:
                        mesh.Capsule(v[p.A], v[p.B], p.Radius, rgba, i);
                        break;
                    case CollisionShape.Cylinder:
                        mesh.Cylinder(v[p.A], v[p.B], p.Radius, rgba, i);
                        break;
                }

                for (int t = before; t < mesh.TriangleCount; t++)
                {
                    sources[surface].Add(new SourceRef(c, i));
                }
            }
        }

        var modelMeshes = new List<ModelMesh>();
        var materials = new List<ModelMaterial>();
        var meshSources = new List<SourceRef[]>();
        foreach ((ushort surface, ShapeMesh mesh) in meshes.OrderByDescending(m => counts[m.Key]))
        {
            string label = names.NameOf(surface);
            if (mesh.ToMesh(label, materials.Count, out _) is { } built)
            {
                materials.Add(new ModelMaterial(label, Color: ColorVector(names.ColorOf(surface))));
                modelMeshes.Add(built);
                meshSources.Add([.. sources[surface]]);
            }
        }

        LegendRow[] legend =
        [
            .. counts.OrderByDescending(c => c.Value).Select(c => new LegendRow(
                c.Key,
                names.NameOf(c.Key),
                $"0x{c.Key:X4}, {SurfaceNames.DisplayName(SurfaceNames.GroupOf(names.Find(c.Key))).ToLowerInvariant()}",
                names.ColorOf(c.Key),
                c.Value)),
        ];

        var notes = new List<string>(bounds.Notes);
        var model = new Model(name, modelMeshes, materials, notes);
        return new ShownData(model, legend, [.. meshSources]);
    }

    /// <summary>sRGB 0xRRGGBB as RGBA 0…1.</summary>
    public static Vector4 ColorVector(uint rgb) => new(((rgb >> 16) & 0xFF) / 255f, ((rgb >> 8) & 0xFF) / 255f, (rgb & 0xFF) / 255f, 1);
}
