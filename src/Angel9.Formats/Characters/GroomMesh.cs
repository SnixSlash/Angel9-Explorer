using System.Numerics;
using Angel9.Formats.Models;

namespace Angel9.Formats.Characters;

/// <summary>
/// Turns a groom into triangles the model view can draw: each strand a narrow ribbon from root
/// to tip, lying across the strand along the skin (as hair cards do), so it reads the same from
/// any side without being turned to the camera each frame. The guides are drawn, and between
/// them as many of the strands the game grows as a vertex budget allows; fewer strands are
/// drawn wider, so the hair covers about as much as the game's. Ribbons follow the guides'
/// bones, so they move with the body in clips.
/// </summary>
public static class GroomMesh
{
    /// <summary>Vertices a piece is drawn with at most (a long hairdo's top has about 20,000 guide points).</summary>
    public const int DefaultVertexBudget = 48_000;

    /// <param name="skinned">Give the ribbons the guides' bones (otherwise they stay at rest).</param>
    public static ModelMesh Build(Groom groom, string name, int material, int vertexBudget = DefaultVertexBudget, bool skinned = true)
    {
        int k = groom.PointsPerStrand;
        int perStrand = k * 2;
        int guides = groom.Strands;

        // How many grown strands fit: in proportion to what each root triangle grows.
        int grownWanted = groom.Grow.Sum(g => g);
        int room = Math.Max(0, (vertexBudget / perStrand) - guides);
        float share = grownWanted == 0 ? 0 : Math.Min(1f, room / (float)grownWanted);

        Vector3[] rootNormals = RootNormals(groom);
        var strands = new List<StrandSource>(guides + (int)(grownWanted * share) + 8);
        for (int s = 0; s < guides && strands.Count * perStrand < Math.Max(vertexBudget, perStrand); s++)
        {
            strands.Add(new StrandSource(s, s, s, 1, 0, 0));
        }

        float carry = 0;
        for (int t = 0; t < groom.TriangleCount; t++)
        {
            carry += groom.Grow[t] * share;
            int count = (int)carry;
            carry -= count;
            int a = groom.RootTriangles[t * 3], b = groom.RootTriangles[(t * 3) + 1], c = groom.RootTriangles[(t * 3) + 2];
            for (int i = 0; i < count; i++)
            {
                // Spread evenly-ish and the same every time: a low-discrepancy pair per triangle.
                float u = Fraction((i + 0.5f) * 0.618034f + (t * 0.2718f));
                float v = Fraction((i + 0.5f) * 0.754878f + (t * 0.5772f));
                if (u + v > 1)
                {
                    (u, v) = (1 - u, 1 - v);
                }

                strands.Add(new StrandSource(a, b, c, 1 - u - v, u, v));
            }
        }

        // Width: the skin the roots cover, shared among the strands drawn, so the coverage stays
        // about the game's whatever the budget; never thinner than the game's own strands.
        float rootArea = 0;
        for (int t = 0; t < groom.TriangleCount; t++)
        {
            Vector3 p0 = Root(groom, groom.RootTriangles[t * 3]), p1 = Root(groom, groom.RootTriangles[(t * 3) + 1]), p2 = Root(groom, groom.RootTriangles[(t * 3) + 2]);
            rootArea += Vector3.Cross(p1 - p0, p2 - p0).Length() / 2;
        }

        float width = rootArea > 0
            ? Math.Clamp(0.9f * MathF.Sqrt(rootArea / strands.Count), groom.StrandWidth, 0.012f)
            : Math.Max(groom.StrandWidth * 4, 0.0015f);

        int vertices = strands.Count * perStrand;
        var positions = new Vector3[vertices];
        var normals = new Vector3[vertices];
        var indices = new int[strands.Count * (k - 1) * 6];
        ushort[]? joints = skinned ? new ushort[vertices * 8] : null;
        byte[]? weights = skinned ? new byte[vertices * 8] : null;
        Span<Vector3> line = k <= 256 ? stackalloc Vector3[k] : new Vector3[k];
        Span<(ushort Bone, float Weight)> influence = stackalloc (ushort, float)[24];
        int vertex = 0, index = 0;
        foreach (StrandSource strand in strands)
        {
            for (int p = 0; p < k; p++)
            {
                line[p] = (Point(groom, strand.A, p) * strand.Wa) + (Point(groom, strand.B, p) * strand.Wb) + (Point(groom, strand.C, p) * strand.Wc);
            }

            Vector3 normal = SafeNormalize((rootNormals[strand.A] * strand.Wa) + (rootNormals[strand.B] * strand.Wb) + (rootNormals[strand.C] * strand.Wc), Vector3.UnitZ);
            int influences = skinned ? Influences(groom, strand, influence) : 0;
            int first = vertex;
            for (int p = 0; p < k; p++)
            {
                Vector3 along = SafeNormalize(line[Math.Min(p + 1, k - 1)] - line[Math.Max(p - 1, 0)], Vector3.UnitZ);
                Vector3 side = Vector3.Cross(along, normal);
                side = side.LengthSquared() > 1e-10f ? Vector3.Normalize(side) : Perpendicular(along);
                float taper = 1 - (0.8f * MathF.Pow(p / (float)(k - 1), 1.5f));
                Vector3 half = side * (width * taper / 2);
                Vector3 facing = SafeNormalize(Vector3.Cross(side, along), normal);
                if (Vector3.Dot(facing, normal) < 0)
                {
                    facing = -facing;
                }

                positions[vertex] = line[p] - half;
                positions[vertex + 1] = line[p] + half;
                normals[vertex] = normals[vertex + 1] = facing;
                if (joints is not null)
                {
                    for (int n = 0; n < 2; n++)
                    {
                        for (int i = 0; i < 8; i++)
                        {
                            (ushort bone, float w) = i < influences ? influence[i] : ((ushort)0, 0f);
                            joints[((vertex + n) * 8) + i] = bone;
                            weights![((vertex + n) * 8) + i] = (byte)MathF.Round(w * 255);
                        }
                    }
                }

                vertex += 2;
            }

            for (int p = 0; p < k - 1; p++)
            {
                int at = first + (p * 2);
                indices[index++] = at;
                indices[index++] = at + 1;
                indices[index++] = at + 2;
                indices[index++] = at + 1;
                indices[index++] = at + 3;
                indices[index++] = at + 2;
            }
        }

        MeshSkin? skin = joints is null || groom.Bones.Length == 0 ? null : new MeshSkin(joints, weights!, 8, groom.Bones);
        return new ModelMesh(name, positions, indices, normals, material: material, skin: skin);
    }

    /// <summary>A strand to draw: a guide (weights 1, 0, 0) or one grown between three.</summary>
    private readonly record struct StrandSource(int A, int B, int C, float Wa, float Wb, float Wc);

    private static Vector3 Point(Groom groom, int strand, int p)
    {
        Vector4 v = groom.Points[(strand * groom.PointsPerStrand) + p];
        return new Vector3(v.X, v.Y, v.Z);
    }

    private static Vector3 Root(Groom groom, int strand) => Point(groom, strand, 0);

    /// <summary>
    /// Each guide's skin normal: the root triangles around it, turned away from the middle of the
    /// groom (the head, the body); a guide on no triangle points from the middle to its root.
    /// </summary>
    private static Vector3[] RootNormals(Groom groom)
    {
        var sums = new Vector3[groom.Strands];
        for (int t = 0; t < groom.TriangleCount; t++)
        {
            int a = groom.RootTriangles[t * 3], b = groom.RootTriangles[(t * 3) + 1], c = groom.RootTriangles[(t * 3) + 2];
            Vector3 n = Vector3.Cross(Root(groom, b) - Root(groom, a), Root(groom, c) - Root(groom, a));
            sums[a] += n;
            sums[b] += n;
            sums[c] += n;
        }

        Vector3 middle = (groom.BoundsMin + groom.BoundsMax) / 2;
        var normals = new Vector3[groom.Strands];
        for (int s = 0; s < groom.Strands; s++)
        {
            Vector3 outward = SafeNormalize(Root(groom, s) - middle, Vector3.UnitZ);
            Vector3 n = sums[s].LengthSquared() > 1e-14f ? Vector3.Normalize(sums[s]) : outward;
            normals[s] = Vector3.Dot(n, outward) < 0 ? -n : n;
        }

        return normals;
    }

    /// <summary>The strand's bones: its guides', blended by its place between them, the eight strongest.</summary>
    private static int Influences(Groom groom, StrandSource strand, Span<(ushort Bone, float Weight)> into)
    {
        int count = 0;
        count = AddGuide(groom, strand.A, strand.Wa, into, count);
        count = AddGuide(groom, strand.B, strand.Wb, into, count);
        count = AddGuide(groom, strand.C, strand.Wc, into, count);
        into[..count].Sort((x, y) => y.Weight.CompareTo(x.Weight));
        count = Math.Min(count, 8);
        float total = 0;
        for (int i = 0; i < count; i++)
        {
            total += into[i].Weight;
        }

        if (total <= 0)
        {
            into[0] = (0, 1);
            return 1;
        }

        for (int i = 0; i < count; i++)
        {
            into[i].Weight /= total;
        }

        return count;
    }

    /// <summary>Adds a guide's influences, scaled by its share of the strand; returns how many there are now.</summary>
    private static int AddGuide(Groom groom, int guide, float share, Span<(ushort Bone, float Weight)> into, int count)
    {
        if (share <= 0)
        {
            return count;
        }

        for (int i = 0; i < 8; i++)
        {
            byte w = groom.BoneWeights[(guide * 8) + i];
            if (w == 0)
            {
                continue;
            }

            ushort bone = groom.BoneIndices[(guide * 8) + i];
            float weight = w / 255f * share;
            int found = -1;
            for (int j = 0; j < count; j++)
            {
                if (into[j].Bone == bone)
                {
                    found = j;
                    break;
                }
            }

            if (found >= 0)
            {
                into[found].Weight += weight;
            }
            else if (count < into.Length)
            {
                into[count++] = (bone, weight);
            }
        }

        return count;
    }

    private static float Fraction(float value) => value - MathF.Floor(value);

    private static Vector3 SafeNormalize(Vector3 v, Vector3 fallback) => v.LengthSquared() > 1e-14f ? Vector3.Normalize(v) : fallback;

    private static Vector3 Perpendicular(Vector3 v) => Vector3.Normalize(MathF.Abs(v.X) < 0.9f ? Vector3.Cross(v, Vector3.UnitX) : Vector3.Cross(v, Vector3.UnitY));
}
