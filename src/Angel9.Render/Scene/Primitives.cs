using System.Numerics;

namespace Angel9.Render.Scene;

/// <summary>Procedural shapes for the benchmark and tests: positions, indices, texture coordinates.</summary>
public static class Primitives
{
    public sealed record Shape(Vector3[] Positions, int[] Indices, Vector2[] TexCoords)
    {
        public int TriangleCount => Indices.Length / 3;
    }

    /// <summary>A box from <paramref name="min"/> to <paramref name="max"/>, each face its own four vertices.</summary>
    public static Shape Box(Vector3 min, Vector3 max)
    {
        var positions = new List<Vector3>();
        var uvs = new List<Vector2>();
        var indices = new List<int>();
        Vector3 size = max - min;
        (Vector3 Origin, Vector3 U, Vector3 V)[] faces =
        [
            (min, new Vector3(size.X, 0, 0), new Vector3(0, size.Y, 0)),
            (min + new Vector3(0, 0, size.Z), new Vector3(0, size.Y, 0), new Vector3(size.X, 0, 0)),
            (min, new Vector3(0, 0, size.Z), new Vector3(size.X, 0, 0)),
            (min + new Vector3(0, size.Y, 0), new Vector3(size.X, 0, 0), new Vector3(0, 0, size.Z)),
            (min, new Vector3(0, size.Y, 0), new Vector3(0, 0, size.Z)),
            (min + new Vector3(size.X, 0, 0), new Vector3(0, 0, size.Z), new Vector3(0, size.Y, 0)),
        ];
        foreach ((Vector3 origin, Vector3 u, Vector3 v) in faces)
        {
            int first = positions.Count;
            positions.AddRange([origin, origin + u, origin + u + v, origin + v]);
            uvs.AddRange([new(0, 1), new(1, 1), new(1, 0), new(0, 0)]);
            indices.AddRange([first, first + 1, first + 2, first, first + 2, first + 3]);
        }

        return new Shape([.. positions], [.. indices], [.. uvs]);
    }

    /// <summary>
    /// A sphere of <paramref name="segments"/> around and <paramref name="rings"/> from pole to
    /// pole, its radius varied by <paramref name="bumps"/> (0 for a plain sphere) so shapes differ.
    /// Triangles: 2 × segments × (rings − 1).
    /// </summary>
    public static Shape Sphere(float radius, int segments, int rings, float bumps = 0, int seed = 0)
    {
        segments = Math.Max(3, segments);
        rings = Math.Max(2, rings);
        var positions = new Vector3[(segments + 1) * (rings + 1)];
        var uvs = new Vector2[positions.Length];
        float phase = seed * 0.7f;
        for (int r = 0; r <= rings; r++)
        {
            float v = r / (float)rings;
            float theta = v * MathF.PI;
            for (int s = 0; s <= segments; s++)
            {
                float u = s / (float)segments;
                float phi = u * MathF.Tau;
                float wobble = 1 + (bumps * MathF.Sin((phi * 3) + phase) * MathF.Sin((theta * 4) + (phase * 0.5f)));
                positions[(r * (segments + 1)) + s] = radius * wobble * new Vector3(MathF.Sin(theta) * MathF.Cos(phi), MathF.Sin(theta) * MathF.Sin(phi), MathF.Cos(theta));
                uvs[(r * (segments + 1)) + s] = new Vector2(u * 4, v * 2);
            }
        }

        var indices = new List<int>(segments * rings * 6);
        for (int r = 0; r < rings; r++)
        {
            for (int s = 0; s < segments; s++)
            {
                int a = (r * (segments + 1)) + s, b = a + segments + 1;
                if (r > 0)
                {
                    indices.AddRange([a, b, a + 1]);
                }

                if (r < rings - 1)
                {
                    indices.AddRange([a + 1, b, b + 1]);
                }
            }
        }

        return new Shape(positions, [.. indices], uvs);
    }

    /// <summary>A ring torus lying in XY. Triangles: 2 × major × minor.</summary>
    public static Shape Torus(float majorRadius, float minorRadius, int major, int minor)
    {
        major = Math.Max(3, major);
        minor = Math.Max(3, minor);
        var positions = new Vector3[(major + 1) * (minor + 1)];
        var uvs = new Vector2[positions.Length];
        for (int i = 0; i <= major; i++)
        {
            float a = i / (float)major * MathF.Tau;
            for (int j = 0; j <= minor; j++)
            {
                float b = j / (float)minor * MathF.Tau;
                float ring = majorRadius + (minorRadius * MathF.Cos(b));
                positions[(i * (minor + 1)) + j] = new Vector3(ring * MathF.Cos(a), ring * MathF.Sin(a), minorRadius * MathF.Sin(b));
                uvs[(i * (minor + 1)) + j] = new Vector2(i / (float)major * 8, j / (float)minor * 2);
            }
        }

        var indices = new int[major * minor * 6];
        int k = 0;
        for (int i = 0; i < major; i++)
        {
            for (int j = 0; j < minor; j++)
            {
                int p = (i * (minor + 1)) + j, q = p + minor + 1;
                indices[k++] = p;
                indices[k++] = q;
                indices[k++] = p + 1;
                indices[k++] = p + 1;
                indices[k++] = q;
                indices[k++] = q + 1;
            }
        }

        return new Shape(positions, indices, uvs);
    }

    /// <summary>A capped cylinder along Z, from 0 to <paramref name="height"/>, its radius tapering to <paramref name="top"/> × radius.</summary>
    public static Shape Tower(float radius, float height, int segments, int stories, float top = 0.6f)
    {
        segments = Math.Max(3, segments);
        stories = Math.Max(1, stories);
        var positions = new List<Vector3>();
        var uvs = new List<Vector2>();
        var indices = new List<int>();
        for (int y = 0; y <= stories; y++)
        {
            float t = y / (float)stories;
            float r = radius * (1 + ((top - 1) * t));
            for (int s = 0; s <= segments; s++)
            {
                float a = s / (float)segments * MathF.Tau;
                positions.Add(new Vector3(r * MathF.Cos(a), r * MathF.Sin(a), height * t));
                uvs.Add(new Vector2(s / (float)segments * 4, (1 - t) * stories * 0.5f));
            }
        }

        for (int y = 0; y < stories; y++)
        {
            for (int s = 0; s < segments; s++)
            {
                int a = (y * (segments + 1)) + s, b = a + segments + 1;
                indices.AddRange([a, a + 1, b, a + 1, b + 1, b]);
            }
        }

        // Roof cap: a fan around a centre vertex.
        int centre = positions.Count;
        positions.Add(new Vector3(0, 0, height));
        uvs.Add(new Vector2(0.5f, 0.5f));
        int ring = stories * (segments + 1);
        for (int s = 0; s < segments; s++)
        {
            indices.AddRange([ring + s, ring + s + 1, centre]);
        }

        return new Shape([.. positions], [.. indices], [.. uvs]);
    }
}
