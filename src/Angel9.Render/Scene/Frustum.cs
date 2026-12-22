using System.Numerics;

namespace Angel9.Render.Scene;

/// <summary>A sphere around something drawn, in world space.</summary>
public readonly record struct BoundingSphere(Vector3 Center, float Radius)
{
    public static BoundingSphere FromBox(Vector3 min, Vector3 max) => new((min + max) / 2, (max - min).Length() / 2);

    /// <summary>This sphere moved by an affine transform; the radius grows with the largest axis scale.</summary>
    public BoundingSphere Transform(in Matrix4x4 transform)
    {
        Vector3 center = Vector3.Transform(Center, transform);
        float scale = MathF.Sqrt(MathF.Max(
            new Vector3(transform.M11, transform.M12, transform.M13).LengthSquared(),
            MathF.Max(new Vector3(transform.M21, transform.M22, transform.M23).LengthSquared(), new Vector3(transform.M31, transform.M32, transform.M33).LengthSquared())));
        return new BoundingSphere(center, Radius * scale);
    }
}

/// <summary>
/// The planes of a view frustum, taken from a view-projection matrix (row-vector convention,
/// depth 0…1, reversed or not). Plane normals point inwards. The far plane is left out: the
/// projection used here has none, and distance culling is the LOD policy's job.
/// </summary>
public readonly struct Frustum
{
    private readonly Vector4 _left, _right, _bottom, _top, _near;

    public Frustum(in Matrix4x4 viewProjection, bool reversedDepth = true)
    {
        Matrix4x4 m = viewProjection;
        var c1 = new Vector4(m.M11, m.M21, m.M31, m.M41);
        var c2 = new Vector4(m.M12, m.M22, m.M32, m.M42);
        var c3 = new Vector4(m.M13, m.M23, m.M33, m.M43);
        var c4 = new Vector4(m.M14, m.M24, m.M34, m.M44);
        _left = Normalize(c4 + c1);
        _right = Normalize(c4 - c1);
        _bottom = Normalize(c4 + c2);
        _top = Normalize(c4 - c2);

        // Reversed depth: depth ≤ w at the near plane. Ordinary depth: depth ≥ 0 there.
        _near = Normalize(reversedDepth ? c4 - c3 : c3);
    }

    /// <summary>True if any part of the sphere may be visible.</summary>
    public bool Intersects(in BoundingSphere sphere) => Intersects(sphere.Center, sphere.Radius);

    public bool Intersects(Vector3 center, float radius)
    {
        var p = new Vector4(center, 1);
        return Vector4.Dot(_left, p) >= -radius
            && Vector4.Dot(_right, p) >= -radius
            && Vector4.Dot(_bottom, p) >= -radius
            && Vector4.Dot(_top, p) >= -radius
            && Vector4.Dot(_near, p) >= -radius;
    }

    /// <summary>True if any part of the axis-aligned box may be visible (the "positive vertex" test).</summary>
    public bool Intersects(Vector3 min, Vector3 max) =>
        Inside(_left, min, max) && Inside(_right, min, max) && Inside(_bottom, min, max) && Inside(_top, min, max) && Inside(_near, min, max);

    private static bool Inside(Vector4 plane, Vector3 min, Vector3 max)
    {
        var positive = new Vector3(plane.X >= 0 ? max.X : min.X, plane.Y >= 0 ? max.Y : min.Y, plane.Z >= 0 ? max.Z : min.Z);
        return Vector4.Dot(plane, new Vector4(positive, 1)) >= 0;
    }

    private static Vector4 Normalize(Vector4 plane)
    {
        float length = new Vector3(plane.X, plane.Y, plane.Z).Length();
        return length < 1e-20f ? new Vector4(0, 0, 0, 1) : plane / length;
    }
}
