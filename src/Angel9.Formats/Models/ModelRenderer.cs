using System.Numerics;

namespace Angel9.Formats.Models;

/// <summary>An orbiting camera around a target, in the model's Z-up space.</summary>
/// <param name="Yaw">Angle around the vertical axis, in radians.</param>
/// <param name="Pitch">Angle above the horizontal, in radians.</param>
public sealed record OrbitCamera(float Yaw, float Pitch, float Distance, Vector3 Target, float FieldOfView = 0.8f)
{
    /// <summary>A three-quarter view that fits the whole model.</summary>
    public static OrbitCamera Frame(Model model) =>
        new(Yaw: -2.3f, Pitch: 0.35f, Distance: model.Radius / MathF.Sin(0.4f) * 1.05f, Target: model.Center);

    public Vector3 Eye => Target + (Distance * new Vector3(MathF.Cos(Pitch) * MathF.Cos(Yaw), MathF.Cos(Pitch) * MathF.Sin(Yaw), MathF.Sin(Pitch)));

    public OrbitCamera Orbit(float yaw, float pitch) =>
        this with { Yaw = Yaw + yaw, Pitch = Math.Clamp(Pitch + pitch, -1.55f, 1.55f) };

    public OrbitCamera Zoom(float factor) => this with { Distance = Math.Max(Distance * factor, 1e-4f) };

    /// <summary>Moves the target across the view by fractions of the view height.</summary>
    public OrbitCamera Pan(float right, float up)
    {
        Vector3 forward = Vector3.Normalize(Target - Eye);
        Vector3 side = Vector3.Normalize(Vector3.Cross(forward, Vector3.UnitZ));
        if (!float.IsFinite(side.X))
        {
            side = Vector3.UnitX;
        }

        Vector3 lift = Vector3.Cross(side, forward);
        float scale = 2 * Distance * MathF.Tan(FieldOfView / 2);
        return this with { Target = Target - (side * right * scale) + (lift * up * scale) };
    }
}

/// <summary>How a model is drawn.</summary>
public sealed record RenderStyle(bool Textured = true, bool Wireframe = false)
{
    public static RenderStyle Default { get; } = new();
}

/// <summary>
/// Draws a model into an RGBA image on the CPU: depth-buffered triangles, a light from the
/// viewer, textures where materials have them. Needs no GPU, so it works anywhere and in tests.
/// </summary>
public static class ModelRenderer
{
    public static readonly (byte R, byte G, byte B) Background = (30, 30, 30);
    private static readonly Vector3 Untextured = new(0.78f, 0.78f, 0.80f);
    private static readonly Vector3 WireColour = new(0.05f, 0.05f, 0.05f);

    /// <summary>Renders to width × height RGBA pixels (straight alpha, opaque).</summary>
    public static byte[] Render(Model model, OrbitCamera camera, int width, int height, RenderStyle? style = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        style ??= RenderStyle.Default;
        byte[] rgba = new byte[width * height * 4];
        for (int i = 0; i < width * height; i++)
        {
            (rgba[i * 4], rgba[(i * 4) + 1], rgba[(i * 4) + 2], rgba[(i * 4) + 3]) = (Background.R, Background.G, Background.B, 255);
        }

        if (model.Meshes.Count == 0)
        {
            return rgba;
        }

        float[] depth = new float[width * height];
        Array.Fill(depth, float.PositiveInfinity);

        Vector3 eye = camera.Eye;
        float near = Math.Max(camera.Distance - (model.Radius * 4), camera.Distance * 1e-3f);
        float far = camera.Distance + (model.Radius * 4);
        Matrix4x4 view = Matrix4x4.CreateLookAt(eye, camera.Target, Vector3.UnitZ);
        if (Math.Abs(Vector3.Dot(Vector3.Normalize(camera.Target - eye), Vector3.UnitZ)) > 0.999f)
        {
            view = Matrix4x4.CreateLookAt(eye, camera.Target, Vector3.UnitY);
        }

        Matrix4x4 transform = view * Matrix4x4.CreatePerspectiveFieldOfView(camera.FieldOfView, width / (float)height, near, far);
        Vector3 light = Vector3.Normalize(eye - camera.Target);

        var meshes = model.Meshes.Select(mesh => Project(mesh, transform, width, height)).ToArray();
        int bands = Math.Clamp(Environment.ProcessorCount, 1, Math.Max(1, height / 16));
        Parallel.For(0, bands, band =>
        {
            int top = band * height / bands;
            int bottom = (band + 1) * height / bands;
            for (int m = 0; m < meshes.Length; m++)
            {
                ModelMesh mesh = model.Meshes[m];
                ModelMaterial? material = style.Textured && mesh.TexCoords is not null ? model.MaterialOf(mesh) : null;
                uint[]? colours = style.Textured && mesh.ShowsColors ? mesh.Colors : null;
                FillMesh(mesh, meshes[m], material?.Image, material?.NormalImage, colours, light, rgba, depth, width, top, bottom);
                if (style.Wireframe)
                {
                    WireMesh(mesh, meshes[m], rgba, depth, width, top, bottom);
                }
            }
        });

        return rgba;
    }

    /// <summary>Screen x, y, depth (0 near … 1 far) and 1/w per vertex; w ≤ 0 marks a vertex behind the camera.</summary>
    private static Vector4[] Project(ModelMesh mesh, Matrix4x4 transform, int width, int height)
    {
        var screen = new Vector4[mesh.Positions.Length];
        for (int i = 0; i < screen.Length; i++)
        {
            Vector4 clip = Vector4.Transform(new Vector4(mesh.Positions[i], 1), transform);
            if (clip.W <= 1e-6f)
            {
                screen[i] = new Vector4(0, 0, 0, -1);
                continue;
            }

            float inverse = 1 / clip.W;
            screen[i] = new Vector4(
                ((clip.X * inverse) + 1) * 0.5f * width,
                (1 - (clip.Y * inverse)) * 0.5f * height,
                clip.Z * inverse,
                inverse);
        }

        return screen;
    }

    private static void FillMesh(ModelMesh mesh, Vector4[] screen, ModelImage? texture, ModelImage? normalMap, uint[]? colours, Vector3 light, byte[] rgba, float[] depth, int width, int top, int bottom)
    {
        int[] indices = mesh.Indices;
        for (int t = 0; t < indices.Length; t += 3)
        {
            int i0 = indices[t], i1 = indices[t + 1], i2 = indices[t + 2];
            Vector4 a = screen[i0], b = screen[i1], c = screen[i2];
            if (a.W <= 0 || b.W <= 0 || c.W <= 0)
            {
                continue; // partly behind the camera; the orbit camera rarely gets this close
            }

            float area = Edge(a, b, c.X, c.Y);
            if (MathF.Abs(area) < 1e-9f)
            {
                continue;
            }

            int minY = Math.Max(top, (int)MathF.Floor(MathF.Min(a.Y, MathF.Min(b.Y, c.Y))));
            int maxY = Math.Min(bottom - 1, (int)MathF.Ceiling(MathF.Max(a.Y, MathF.Max(b.Y, c.Y))));
            if (minY > maxY)
            {
                continue;
            }

            int minX = Math.Max(0, (int)MathF.Floor(MathF.Min(a.X, MathF.Min(b.X, c.X))));
            int maxX = Math.Min(width - 1, (int)MathF.Ceiling(MathF.Max(a.X, MathF.Max(b.X, c.X))));

            // Two-sided lighting: models' winding is not always consistent.
            Vector3 faceNormal = Vector3.Cross(mesh.Positions[i1] - mesh.Positions[i0], mesh.Positions[i2] - mesh.Positions[i0]);
            float faceLight = Shade(faceNormal, light);
            Vector3[]? normals = mesh.Normals;
            TangentFrame? frame = normalMap is null ? null : Frame(mesh, i0, i1, i2, faceNormal, light);

            float inverseArea = 1 / area;
            for (int y = minY; y <= maxY; y++)
            {
                float py = y + 0.5f;
                for (int x = minX; x <= maxX; x++)
                {
                    float px = x + 0.5f;
                    float w0 = Edge(b, c, px, py) * inverseArea;
                    float w1 = Edge(c, a, px, py) * inverseArea;
                    float w2 = 1 - w0 - w1;
                    if (w0 < 0 || w1 < 0 || w2 < 0)
                    {
                        continue;
                    }

                    float z = (w0 * a.Z) + (w1 * b.Z) + (w2 * c.Z);
                    int pixel = (y * width) + x;
                    if (z >= depth[pixel] || z < 0)
                    {
                        continue;
                    }

                    depth[pixel] = z;

                    // Perspective-correct weights for attributes.
                    float p0 = w0 * a.W, p1 = w1 * b.W, p2 = w2 * c.W;
                    float sum = 1 / (p0 + p1 + p2);
                    p0 *= sum;
                    p1 *= sum;
                    p2 *= sum;

                    Vector2 uv = texture is null && frame is null
                        ? default
                        : (mesh.TexCoords![i0] * p0) + (mesh.TexCoords[i1] * p1) + (mesh.TexCoords[i2] * p2);
                    float lighting;
                    if (frame is { } f)
                    {
                        Vector3 n = SampleNormal(normalMap!, uv);
                        lighting = Shade((f.Tangent * n.X) + (f.Bitangent * n.Y) + (f.Normal * n.Z), light);
                    }
                    else
                    {
                        lighting = normals is null
                            ? faceLight
                            : Shade((normals[i0] * p0) + (normals[i1] * p1) + (normals[i2] * p2), light);
                    }

                    Vector3 colour = Untextured;
                    if (texture is not null)
                    {
                        colour = Sample(texture, uv);
                    }
                    else if (colours is not null)
                    {
                        colour = (Unpack(colours[i0]) * p0) + (Unpack(colours[i1]) * p1) + (Unpack(colours[i2]) * p2);
                    }

                    colour *= lighting;
                    rgba[pixel * 4] = ToByte(colour.X);
                    rgba[(pixel * 4) + 1] = ToByte(colour.Y);
                    rgba[(pixel * 4) + 2] = ToByte(colour.Z);
                }
            }
        }
    }

    private static void WireMesh(ModelMesh mesh, Vector4[] screen, byte[] rgba, float[] depth, int width, int top, int bottom)
    {
        int[] indices = mesh.Indices;
        for (int t = 0; t < indices.Length; t += 3)
        {
            for (int e = 0; e < 3; e++)
            {
                Vector4 from = screen[indices[t + e]], to = screen[indices[t + ((e + 1) % 3)]];
                if (from.W <= 0 || to.W <= 0)
                {
                    continue;
                }

                int steps = (int)MathF.Ceiling(MathF.Max(MathF.Abs(to.X - from.X), MathF.Abs(to.Y - from.Y)));
                for (int s = 0; s <= steps && steps < 1 << 14; s++)
                {
                    float f = steps == 0 ? 0 : s / (float)steps;
                    int x = (int)(from.X + ((to.X - from.X) * f));
                    int y = (int)(from.Y + ((to.Y - from.Y) * f));
                    if (x < 0 || x >= width || y < top || y >= bottom)
                    {
                        continue;
                    }

                    int pixel = (y * width) + x;
                    float z = from.Z + ((to.Z - from.Z) * f);
                    if (z <= depth[pixel] + 2e-4f)
                    {
                        rgba[pixel * 4] = ToByte(WireColour.X);
                        rgba[(pixel * 4) + 1] = ToByte(WireColour.Y);
                        rgba[(pixel * 4) + 2] = ToByte(WireColour.Z);
                    }
                }
            }
        }
    }

    private static float Edge(Vector4 a, Vector4 b, float x, float y) => ((b.X - a.X) * (y - a.Y)) - ((b.Y - a.Y) * (x - a.X));

    private static float Shade(Vector3 normal, Vector3 light)
    {
        float length = normal.Length();
        return length < 1e-12f ? 0.65f : 0.3f + (0.7f * MathF.Abs(Vector3.Dot(normal / length, light)));
    }

    /// <summary>Nearest texel, wrapping, read as linear-ish 0..1 colour.</summary>
    private static Vector3 Sample(ModelImage image, Vector2 uv)
    {
        float u = uv.X - MathF.Floor(uv.X);
        float v = uv.Y - MathF.Floor(uv.Y);
        int x = Math.Min(image.Width - 1, (int)(u * image.Width));
        int y = Math.Min(image.Height - 1, (int)(v * image.Height));
        int o = ((y * image.Width) + x) * 4;
        return new Vector3(image.Rgba[o], image.Rgba[o + 1], image.Rgba[o + 2]) / 255f;
    }

    private readonly record struct TangentFrame(Vector3 Tangent, Vector3 Bitangent, Vector3 Normal);

    /// <summary>
    /// A triangle's tangent frame from its texture coordinates: tangent along u, bitangent along
    /// v (v points down, as in DirectX-style normal maps), normal turned towards the viewer.
    /// Null where the coordinates are degenerate.
    /// </summary>
    private static TangentFrame? Frame(ModelMesh mesh, int i0, int i1, int i2, Vector3 faceNormal, Vector3 light)
    {
        float length = faceNormal.Length();
        if (length < 1e-12f)
        {
            return null;
        }

        Vector3 n = faceNormal / length;
        if (Vector3.Dot(n, light) < 0)
        {
            n = -n;
        }

        Vector3 e1 = mesh.Positions[i1] - mesh.Positions[i0], e2 = mesh.Positions[i2] - mesh.Positions[i0];
        Vector2 d1 = mesh.TexCoords![i1] - mesh.TexCoords[i0], d2 = mesh.TexCoords[i2] - mesh.TexCoords[i0];
        float r = (d1.X * d2.Y) - (d2.X * d1.Y);
        if (MathF.Abs(r) < 1e-12f)
        {
            return null;
        }

        Vector3 t = ((e1 * d2.Y) - (e2 * d1.Y)) / r;
        Vector3 b = ((e2 * d1.X) - (e1 * d2.X)) / r;
        t -= n * Vector3.Dot(n, t);
        if (t.LengthSquared() < 1e-24f)
        {
            return null;
        }

        t = Vector3.Normalize(t);
        b -= (n * Vector3.Dot(n, b)) + (t * Vector3.Dot(t, b));
        if (b.LengthSquared() < 1e-24f)
        {
            return null;
        }

        return new TangentFrame(t, Vector3.Normalize(b), n);
    }

    /// <summary>Nearest texel of a normal map, as a tangent-space vector (each channel 0..255 → -1..1).</summary>
    private static Vector3 SampleNormal(ModelImage image, Vector2 uv)
    {
        float u = uv.X - MathF.Floor(uv.X);
        float v = uv.Y - MathF.Floor(uv.Y);
        int x = Math.Min(image.Width - 1, (int)(u * image.Width));
        int y = Math.Min(image.Height - 1, (int)(v * image.Height));
        int o = ((y * image.Width) + x) * 4;
        return (new Vector3(image.Rgba[o], image.Rgba[o + 1], image.Rgba[o + 2]) / 127.5f) - Vector3.One;
    }

    private static Vector3 Unpack(uint rgba) => new Vector3(rgba & 0xFF, (rgba >> 8) & 0xFF, (rgba >> 16) & 0xFF) / 255f;

    private static byte ToByte(float value) => (byte)Math.Clamp((int)((value * 255) + 0.5f), 0, 255);
}
