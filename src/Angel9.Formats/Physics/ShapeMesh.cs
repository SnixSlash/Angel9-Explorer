using System.Numerics;
using Angel9.Formats.Models;

namespace Angel9.Formats.Physics;

/// <summary>
/// Collects coloured triangles for one mesh, remembering which source item each triangle
/// came from (for picking), and tessellates the simple collision shapes.
/// </summary>
internal sealed class ShapeMesh
{
    private const int Sides = 12;
    private const int Rings = 6;

    private readonly List<Vector3> _positions = [];
    private readonly List<Vector3> _normals = [];
    private readonly List<uint> _colors = [];
    private readonly List<int> _indices = [];
    private readonly List<int> _sources = [];

    public int TriangleCount => _indices.Count / 3;

    public bool IsEmpty => _indices.Count == 0;

    /// <summary>A flat-shaded triangle (its own three vertices).</summary>
    public void Triangle(Vector3 a, Vector3 b, Vector3 c, uint rgba, int source)
    {
        Vector3 n = Vector3.Cross(b - a, c - a);
        float length = n.Length();
        n = length > 1e-12f ? n / length : Vector3.UnitZ;
        int first = _positions.Count;
        _positions.Add(a);
        _positions.Add(b);
        _positions.Add(c);
        _normals.Add(n);
        _normals.Add(n);
        _normals.Add(n);
        _colors.Add(rgba);
        _colors.Add(rgba);
        _colors.Add(rgba);
        _indices.Add(first);
        _indices.Add(first + 1);
        _indices.Add(first + 2);
        _sources.Add(source);
    }

    /// <summary>A convex polygon as a fan from its first corner.</summary>
    public void Fan(ReadOnlySpan<Vector3> corners, uint rgba, int source)
    {
        for (int i = 1; i + 1 < corners.Length; i++)
        {
            Triangle(corners[0], corners[i], corners[i + 1], rgba, source);
        }
    }

    public void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d, uint rgba, int source)
    {
        Triangle(a, b, c, rgba, source);
        Triangle(a, c, d, rgba, source);
    }

    /// <summary>
    /// A box from four of its corners, no two of them opposite (as the game stores boxes): the
    /// other four are those mirrored through the centre.
    /// </summary>
    public bool Box(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, uint rgba, int source)
    {
        Vector3 c = (p0 + p1 + p2 + p3) / 4;
        Vector3 d0 = p0 - c;
        Vector3 ax = (d0 + (p1 - c)) / 2;
        Vector3 ay = (d0 + (p2 - c)) / 2;
        Vector3 az = (d0 + (p3 - c)) / 2;
        if (!(ax.LengthSquared() > 0) || !(ay.LengthSquared() > 0) || !(az.LengthSquared() > 0))
        {
            return false;
        }

        Vector3 Corner(int sx, int sy, int sz) => c + (sx * ax) + (sy * ay) + (sz * az);

        // Faces wound outward when the axes are right-handed; the mesh is drawn from both sides anyway.
        Quad(Corner(1, -1, -1), Corner(1, 1, -1), Corner(1, 1, 1), Corner(1, -1, 1), rgba, source);
        Quad(Corner(-1, -1, -1), Corner(-1, -1, 1), Corner(-1, 1, 1), Corner(-1, 1, -1), rgba, source);
        Quad(Corner(-1, 1, -1), Corner(-1, 1, 1), Corner(1, 1, 1), Corner(1, 1, -1), rgba, source);
        Quad(Corner(-1, -1, -1), Corner(1, -1, -1), Corner(1, -1, 1), Corner(-1, -1, 1), rgba, source);
        Quad(Corner(-1, -1, 1), Corner(1, -1, 1), Corner(1, 1, 1), Corner(-1, 1, 1), rgba, source);
        Quad(Corner(-1, -1, -1), Corner(-1, 1, -1), Corner(1, 1, -1), Corner(1, -1, -1), rgba, source);
        return true;
    }

    public void Sphere(Vector3 centre, float radius, uint rgba, int source) => Capsule(centre, centre, radius, rgba, source);

    /// <summary>A capsule: a cylinder between the ends, closed by half spheres (a sphere when the ends meet).</summary>
    public void Capsule(Vector3 a, Vector3 b, float radius, uint rgba, int source)
    {
        (Vector3 axis, Vector3 u, Vector3 v) = Frame(a, b);

        // Rings from the far pole of b's half sphere down to the far pole of a's.
        var rings = new List<(Vector3 Centre, float Radius)>();
        for (int i = 0; i <= Rings; i++)
        {
            float t = MathF.PI / 2 * i / Rings; // 0 at the pole, π/2 at the equator
            rings.Add((b + (axis * (radius * MathF.Cos(t))), radius * MathF.Sin(t)));
        }

        for (int i = Rings; i >= 0; i--)
        {
            float t = MathF.PI / 2 * i / Rings;
            rings.Add((a - (axis * (radius * MathF.Cos(t))), radius * MathF.Sin(t)));
        }

        for (int r = 0; r + 1 < rings.Count; r++)
        {
            for (int s = 0; s < Sides; s++)
            {
                Vector3 p00 = Around(rings[r], u, v, s);
                Vector3 p01 = Around(rings[r], u, v, s + 1);
                Vector3 p10 = Around(rings[r + 1], u, v, s);
                Vector3 p11 = Around(rings[r + 1], u, v, s + 1);
                if (rings[r].Radius > 1e-6f)
                {
                    Triangle(p00, p10, p01, rgba, source);
                }

                if (rings[r + 1].Radius > 1e-6f)
                {
                    Triangle(p01, p10, p11, rgba, source);
                }
            }
        }
    }

    /// <summary>A cylinder between the ends, with flat caps.</summary>
    public void Cylinder(Vector3 a, Vector3 b, float radius, uint rgba, int source)
    {
        (_, Vector3 u, Vector3 v) = Frame(a, b);
        for (int s = 0; s < Sides; s++)
        {
            Vector3 a0 = Around((a, radius), u, v, s);
            Vector3 a1 = Around((a, radius), u, v, s + 1);
            Vector3 b0 = Around((b, radius), u, v, s);
            Vector3 b1 = Around((b, radius), u, v, s + 1);
            Quad(a0, a1, b1, b0, rgba, source);
            Triangle(a, a1, a0, rgba, source);
            Triangle(b, b0, b1, rgba, source);
        }
    }

    /// <summary>The mesh, or null if nothing was added.</summary>
    public ModelMesh? ToMesh(string name, int material, out int[] sources)
    {
        sources = [.. _sources];
        return IsEmpty ? null : new ModelMesh(name, [.. _positions], [.. _indices], [.. _normals], null, material, [.. _colors]);
    }

    private static (Vector3 Axis, Vector3 U, Vector3 V) Frame(Vector3 a, Vector3 b)
    {
        Vector3 axis = b - a;
        float length = axis.Length();
        axis = length > 1e-6f ? axis / length : Vector3.UnitZ;
        Vector3 helper = MathF.Abs(axis.Z) < 0.9f ? Vector3.UnitZ : Vector3.UnitX;
        Vector3 u = Vector3.Normalize(Vector3.Cross(axis, helper));
        Vector3 v = Vector3.Cross(axis, u);
        return (axis, u, v);
    }

    private static Vector3 Around((Vector3 Centre, float Radius) ring, Vector3 u, Vector3 v, int step)
    {
        (float sin, float cos) = MathF.SinCos(2 * MathF.PI * step / Sides);
        return ring.Centre + (ring.Radius * ((cos * u) + (sin * v)));
    }
}
