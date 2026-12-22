using System.Buffers.Binary;
using System.Numerics;
using Angel9.Formats.Resources;

namespace Angel9.Formats.Characters;

/// <summary>
/// A groom: strand hair, a beard, brows, lashes, body hair or an animal's fur, as the game keeps
/// it. It stores guide strands (a few hundred, each a run of points from the root outwards),
/// the triangles their roots make on the skin, how many more strands each triangle grows, and
/// how each guide follows the body's bones. One resource is one piece (a hairdo's top, its
/// fringe) at one level of detail. Facts from SixNG and Percy6Stars (facts only, see
/// THIRD-PARTY-NOTICES.md), checked on the full game: see docs/format-notes.md.
/// </summary>
public sealed class Groom
{
    /// <summary>The u32 at +0x1C of every strand and cloth resource of the characters' archive.</summary>
    public const uint FamilyKey = 0x7D8F3DB3;

    /// <summary>The byte at +0x1A for grooms (2 is cloth, 1 and 5 other simulated parts).</summary>
    public const byte GroomFamily = 3;

    /// <summary>The most points a strand is read with (the game's longest have 80).</summary>
    public const int MaxPointsPerStrand = 256;

    private Groom(uint[] bones, int strands, int pointsPerStrand, Vector4[] points, ushort[] triangles, byte[] grow, byte[] boneIndices, byte[] boneWeights, Vector3 boundsMin, Vector3 boundsMax, float width)
    {
        StrandWidth = width;
        Bones = bones;
        Strands = strands;
        PointsPerStrand = pointsPerStrand;
        Points = points;
        RootTriangles = triangles;
        Grow = grow;
        BoneIndices = boneIndices;
        BoneWeights = boneWeights;
        BoundsMin = boundsMin;
        BoundsMax = boundsMax;
    }

    /// <summary>The bones the guides follow (joaat of their lower-case names): body and face bones.</summary>
    public uint[] Bones { get; }

    /// <summary>Guide strands.</summary>
    public int Strands { get; }

    public int PointsPerStrand { get; }

    /// <summary>
    /// <see cref="Strands"/> × <see cref="PointsPerStrand"/> points, strand by strand from the
    /// root, in the body's space (Z up, metres); W is a per-point value the simulation uses.
    /// </summary>
    public Vector4[] Points { get; }

    /// <summary>Triangles of guide indices that the roots make on the skin (three per triangle).</summary>
    public ushort[] RootTriangles { get; }

    /// <summary>Per root triangle, how many strands the game grows between its three guides.</summary>
    public byte[] Grow { get; }

    /// <summary>Per guide, eight indices into <see cref="Bones"/>.</summary>
    public byte[] BoneIndices { get; }

    /// <summary>Per guide, eight weights (0–255) for <see cref="BoneIndices"/>.</summary>
    public byte[] BoneWeights { get; }

    /// <summary>The bounds of this piece, at rest.</summary>
    public Vector3 BoundsMin { get; }

    public Vector3 BoundsMax { get; }

    public int TriangleCount => RootTriangles.Length / 3;

    /// <summary>One strand's width in metres as the game draws it (0.2–0.3 mm for hair).</summary>
    public float StrandWidth { get; }

    /// <summary>The strands the game grows in all: the guides and those between them.</summary>
    public int GrownStrands => Strands + Grow.Sum(g => g);

    /// <summary>True if the system part's root is a groom's (cheap: reads the first bytes).</summary>
    public static bool IsGroom(ReadOnlySpan<byte> system) =>
        system.Length >= 0x140
        && BinaryPrimitives.ReadUInt64LittleEndian(system) == 0
        && system[0x1A] == GroomFamily
        && BinaryPrimitives.ReadUInt32LittleEndian(system[0x1C..]) == FamilyKey;

    /// <summary>The groom, or null if the resource is not one.</summary>
    /// <exception cref="InvalidDataException">It claims to be a groom but its parts do not fit together.</exception>
    public static Groom? TryRead(ResourceData resource) => IsGroom(resource.System.Span) ? Read(resource) : null;

    /// <exception cref="InvalidDataException">The resource is not a groom whose parts fit together.</exception>
    public static Groom Read(ResourceData resource)
    {
        if (!IsGroom(resource.System.Span))
        {
            throw new InvalidDataException("The resource is not a groom.");
        }

        Vector3 min = Vec3(resource, 0x50), max = Vec3(resource, 0x60);
        if (!(min.X <= max.X && min.Y <= max.Y && min.Z <= max.Z) || !float.IsFinite(min.X + min.Y + min.Z + max.X + max.Y + max.Z))
        {
            (min, max) = (Vec3(resource, 0x30), Vec3(resource, 0x40));
        }

        int boneCount = (int)resource.U32(0x98);
        if (boneCount is < 0 or > 1024)
        {
            throw new InvalidDataException($"The groom names {boneCount} bones.");
        }

        var bones = new uint[boneCount];
        if (boneCount > 0)
        {
            int at = resource.Pointer(0xA0, boneCount * 4);
            for (int i = 0; i < boneCount; i++)
            {
                bones[i] = resource.U32(at + (i * 4));
            }
        }

        // The buffer descriptor: its size in dwords and where its data is in the graphics part.
        int descriptor = resource.Pointer(0x70, 0x20);
        long size = resource.U32(descriptor + 0x08) * 4L;
        long data = resource.GraphicsOffset(resource.U64(descriptor + 0x18));
        ReadOnlySpan<byte> graphics = resource.Graphics.Span;
        if (data < 0 || size < 0xC0 || data + size > graphics.Length)
        {
            throw new InvalidDataException("The groom's strand data lies outside its graphics part.");
        }

        ReadOnlySpan<byte> g = graphics.Slice((int)data, (int)size);
        int strands = BinaryPrimitives.ReadUInt16LittleEndian(g[0x58..]);
        int triangles = BinaryPrimitives.ReadUInt16LittleEndian(g[0x5A..]);
        int k = (int)BinaryPrimitives.ReadUInt32LittleEndian(g[0x5C..]);
        if (strands == 0 || k is < 2 or > MaxPointsPerStrand)
        {
            throw new InvalidDataException($"The groom has {strands} strands of {k} points.");
        }

        ReadOnlySpan<byte> Section(ReadOnlySpan<byte> all, int table, int index, int length)
        {
            int start = (int)BinaryPrimitives.ReadUInt32LittleEndian(all[(table + (index * 4))..]);
            if (start <= 0 || start + length > all.Length)
            {
                throw new InvalidDataException($"A section of the groom ({(table == 0 ? 'A' : 'B')}{index}) lies outside its data.");
            }

            return all.Slice(start, length);
        }

        ReadOnlySpan<byte> pointBytes = Section(g, 0x30, 5, strands * k * 8);
        var points = new Vector4[strands * k];
        for (int i = 0; i < points.Length; i++)
        {
            ReadOnlySpan<byte> p = pointBytes.Slice(i * 8, 8);
            points[i] = new Vector4(
                (float)BinaryPrimitives.ReadHalfLittleEndian(p),
                (float)BinaryPrimitives.ReadHalfLittleEndian(p[2..]),
                (float)BinaryPrimitives.ReadHalfLittleEndian(p[4..]),
                (float)BinaryPrimitives.ReadHalfLittleEndian(p[6..]));
        }

        var rootTriangles = new ushort[triangles * 3];
        var grow = new byte[triangles];
        if (triangles > 0)
        {
            ReadOnlySpan<byte> tris = Section(g, 0x30, 4, triangles * 6);
            for (int i = 0; i < rootTriangles.Length; i++)
            {
                rootTriangles[i] = BinaryPrimitives.ReadUInt16LittleEndian(tris[(i * 2)..]);
                if (rootTriangles[i] >= strands)
                {
                    throw new InvalidDataException("A root triangle names a guide the groom does not have.");
                }
            }

            ReadOnlySpan<byte> perTriangle = Section(g, 0x30, 6, triangles * 4);
            for (int i = 0; i < triangles; i++)
            {
                grow[i] = perTriangle[i * 4];
            }
        }

        byte[] indices = Section(g, 0, 4, strands * 8).ToArray();
        byte[] weights = Section(g, 0, 5, strands * 8).ToArray();
        for (int i = 0; i < indices.Length; i++)
        {
            if (indices[i] >= boneCount)
            {
                // Unweighted slots hold anything; a weighted one must name a bone.
                if (weights[i] > 0)
                {
                    throw new InvalidDataException("A guide follows a bone the groom does not name.");
                }

                indices[i] = 0;
            }
        }

        float width = (float)BinaryPrimitives.ReadHalfLittleEndian(resource.System.Span[0xF0..]);
        return new Groom(bones, strands, k, points, rootTriangles, grow, indices, weights, min, max, float.IsFinite(width) && width > 0 ? width : 0.0002f);
    }

    private static Vector3 Vec3(ResourceData resource, int at) => new(resource.F32(at), resource.F32(at + 4), resource.F32(at + 8));
}
