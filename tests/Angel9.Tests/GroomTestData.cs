using System.Buffers.Binary;
using System.Numerics;
using Angel9.Core.Hashing;

namespace Angel9.Tests;

/// <summary>
/// Synthetic grooms laid out as the game stores them: a system part with the family key, the
/// boxes, the bone list and a buffer descriptor; a graphics part with the section tables, the
/// counts and the sections (root triangles, per-triangle growth, guide bones and weights, points).
/// </summary>
internal static class GroomTestData
{
    /// <summary>A strand: its points from the root out.</summary>
    public sealed record Strand(Vector3[] Points, (byte Bone, byte Weight)[] Bones);

    public static (byte[] System, byte[] Graphics) Build(IReadOnlyList<Strand> strands, (int A, int B, int C, byte Grow)[] triangles, string[] bones, float width = 0.0002f, byte family = 3)
    {
        int s = strands.Count, k = strands[0].Points.Length, t = triangles.Length;
        var system = new byte[0x200];
        BinaryPrimitives.WriteUInt64LittleEndian(system.AsSpan(0x08), 0x5000_01A0); // the page map, as in the game's grooms
        system[0x1A] = family;
        BinaryPrimitives.WriteUInt32LittleEndian(system.AsSpan(0x1C), 0x7D8F3DB3);
        Vector3 min = new(float.MaxValue), max = new(float.MinValue);
        foreach (Vector3 p in strands.SelectMany(x => x.Points))
        {
            min = Vector3.Min(min, p);
            max = Vector3.Max(max, p);
        }

        WriteVector(system, 0x30, min);
        WriteVector(system, 0x40, max);
        WriteVector(system, 0x50, min);
        WriteVector(system, 0x60, max);
        BinaryPrimitives.WriteUInt64LittleEndian(system.AsSpan(0x70), 0x5000_0180);
        BinaryPrimitives.WriteUInt32LittleEndian(system.AsSpan(0x98), (uint)bones.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(system.AsSpan(0xA0), 0x5000_01C0);
        BinaryPrimitives.WriteHalfLittleEndian(system.AsSpan(0xF0), (Half)width);
        BinaryPrimitives.WriteUInt16LittleEndian(system.AsSpan(0xDC), (ushort)t);
        BinaryPrimitives.WriteUInt16LittleEndian(system.AsSpan(0xDE), (ushort)s);
        for (int b = 0; b < bones.Length; b++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(system.AsSpan(0x1C0 + (b * 4)), Joaat.HashName(bones[b]));
        }

        // Graphics: a 0xC0 header, then each section, four-byte aligned.
        var graphics = new MemoryStream();
        graphics.Write(new byte[0xC0]);
        var header = new byte[0xC0];
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0x58), (ushort)s);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0x5A), (ushort)t);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x5C), (uint)k);
        void Section(int table, int index, byte[] data)
        {
            while (graphics.Length % 4 != 0)
            {
                graphics.WriteByte(0);
            }

            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(table + (index * 4)), (uint)graphics.Length);
            graphics.Write(data);
        }

        var tris = new byte[t * 6];
        var grow = new byte[t * 4];
        for (int i = 0; i < t; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(tris.AsSpan(i * 6), (ushort)triangles[i].A);
            BinaryPrimitives.WriteUInt16LittleEndian(tris.AsSpan((i * 6) + 2), (ushort)triangles[i].B);
            BinaryPrimitives.WriteUInt16LittleEndian(tris.AsSpan((i * 6) + 4), (ushort)triangles[i].C);
            grow[i * 4] = triangles[i].Grow;
        }

        var indices = new byte[s * 8];
        var weights = new byte[s * 8];
        var points = new byte[s * k * 8];
        for (int i = 0; i < s; i++)
        {
            for (int b = 0; b < strands[i].Bones.Length; b++)
            {
                indices[(i * 8) + b] = strands[i].Bones[b].Bone;
                weights[(i * 8) + b] = strands[i].Bones[b].Weight;
            }

            for (int p = 0; p < k; p++)
            {
                Vector3 v = strands[i].Points[p];
                int at = ((i * k) + p) * 8;
                BinaryPrimitives.WriteHalfLittleEndian(points.AsSpan(at), (Half)v.X);
                BinaryPrimitives.WriteHalfLittleEndian(points.AsSpan(at + 2), (Half)v.Y);
                BinaryPrimitives.WriteHalfLittleEndian(points.AsSpan(at + 4), (Half)v.Z);
                BinaryPrimitives.WriteHalfLittleEndian(points.AsSpan(at + 6), (Half)0.001f);
            }
        }

        Section(0x30, 4, tris);
        Section(0x30, 6, grow);
        Section(0, 4, indices);
        Section(0, 5, weights);
        Section(0x30, 5, points);
        while (graphics.Length % 4 != 0)
        {
            graphics.WriteByte(0);
        }

        byte[] bytes = graphics.ToArray();
        header.CopyTo(bytes, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(system.AsSpan(0x188), (uint)(bytes.Length / 4));
        BinaryPrimitives.WriteUInt32LittleEndian(system.AsSpan(0x190), 0x1380);
        BinaryPrimitives.WriteUInt64LittleEndian(system.AsSpan(0x198), 0x6000_0000);

        // The page map the root points to: how many 64 KiB blocks each part takes.
        system[0x1A0 + 8] = (byte)TextureTestData.Blocks(system.Length);
        system[0x1A0 + 9] = (byte)TextureTestData.Blocks(bytes.Length);
        return (system, bytes);
    }

    /// <summary>
    /// A small scalp patch: a 3 × 3 grid of guides 1 cm apart on the plane z = 1.6, each growing
    /// 5 cm straight up in 4 points, the left column on bone 0, the right on bone 1, the middle
    /// shared; eight root triangles, each growing <paramref name="grow"/> strands.
    /// </summary>
    public static (byte[] System, byte[] Graphics) Patch(byte grow = 10, string[]? bones = null)
    {
        var strands = new List<Strand>();
        for (int y = 0; y < 3; y++)
        {
            for (int x = 0; x < 3; x++)
            {
                Vector3 root = new(x * 0.01f, y * 0.01f, 1.6f);
                (byte, byte)[] weights = x switch { 0 => [(0, 255)], 2 => [(1, 255)], _ => [(0, 128), (1, 127)] };
                strands.Add(new Strand([.. Enumerable.Range(0, 4).Select(p => root + new Vector3(0, 0, p * 0.05f / 3))], weights));
            }
        }

        var triangles = new List<(int, int, int, byte)>();
        for (int y = 0; y < 2; y++)
        {
            for (int x = 0; x < 2; x++)
            {
                int a = (y * 3) + x;
                triangles.Add((a, a + 1, a + 3, grow));
                triangles.Add((a + 1, a + 4, a + 3, grow));
            }
        }

        return Build(strands, [.. triangles], bones ?? ["SKEL_Head", "SKEL_Neck_1"]);
    }

    private static void WriteVector(byte[] system, int at, Vector3 v)
    {
        BinaryPrimitives.WriteSingleLittleEndian(system.AsSpan(at), v.X);
        BinaryPrimitives.WriteSingleLittleEndian(system.AsSpan(at + 4), v.Y);
        BinaryPrimitives.WriteSingleLittleEndian(system.AsSpan(at + 8), v.Z);
    }
}
