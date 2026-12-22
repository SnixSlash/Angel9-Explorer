// Vertex and meshlet layouts as rpf9-explorer and PercyStar describe them (facts only,
// re-implemented here; neither tool's code is used). Not checked against real files.

using System.Buffers.Binary;
using System.Numerics;

namespace Angel9.Formats.Models;

/// <summary>A geometry's vertices as read from its vertex buffer.</summary>
/// <param name="Colors">RGBA, red in the low byte.</param>
/// <param name="Normals">Unit normals, where the buffer stores them.</param>
/// <param name="Joints">Blend indices, <paramref name="Influences"/> per vertex (into the model's bone palette).</param>
/// <param name="Weights">Blend weights 0–255, <paramref name="Influences"/> per vertex, summing to about 255.</param>
/// <param name="Note">Something odd that did not stop decoding.</param>
internal sealed record VertexStreams(Vector3[] Positions, Vector2[]? TexCoords, uint[]? Colors, bool Packed, string? Note)
{
    public Vector3[]? Normals { get; init; }

    public ushort[]? Joints { get; init; }

    public byte[]? Weights { get; init; }

    public int Influences { get; init; }
}

/// <summary>What happened while reading a geometry's triangles.</summary>
/// <param name="Dropped">Triangles whose corners point outside the references or the vertices.</param>
/// <param name="Degenerate">Triangles with a repeated corner, left out.</param>
/// <param name="CountMismatches">Clusters whose own triangle count disagrees with where the next one starts.</param>
internal readonly record struct MeshletStats(int Clusters, int Dropped, int Degenerate, int CountMismatches);

/// <summary>Decodes a geometry's vertex buffer and its meshlet index buffer, both from the graphics part.</summary>
/// <remarks>
/// <para>
/// Vertex buffer: 16 u32 descriptor words, one per attribute (0 position, 1 colour, 2 normal, 3
/// first texture coordinates, 6 and 7 blend weights, 8 and 9 blend indices). In each word the
/// low 4 bits are a type, bits 5–8 the element size / 4 and bits 9–31 the stream offset / 4.
/// Each attribute is its own tightly packed array. Packed positions take a bias from +96, an
/// axis order from +108 and a scale from +112; SNORM16 texture coordinates take a scale from +124.
/// </para>
/// <para>
/// Normals (type 0x21, 4 bytes, worked out on the game's files): octahedral, x in bits 0–9 and y
/// in bits 10–19 as unsigned values over −1…1; the other 12 bits hold something else. Weights
/// (0x26) are four bytes per slot; indices are four bytes (0x25), four u16 (0x4A) or four u32
/// whose low 16 bits count (0x0C, 16 bytes), into the model's bone palette.
/// </para>
/// <para>
/// Meshlets: u32 flags (bit 31: 16-bit references; bit 30: a bone palette follows, and only
/// the low 16 bits count clusters), u32 triangle count, u32 reference count, 16 bytes per
/// cluster, one u32 per triangle (three 7-bit corners local to its cluster), then the
/// references that turn a cluster's local corners into vertex indices.
/// </para>
/// </remarks>
internal static class GeometryDecoder
{
    public const int HeaderBytes = 64;
    public const int PackedHeaderBytes = 128;
    public const int MaxVertices = 4_000_000;
    public const int MaxTriangles = 4_000_000;

    // Low 7 bits of a descriptor word: type plus element size.
    public const uint FloatPositions = 0x63, PackedPositions = 0x42, FloatTexCoords = 0x42, SnormTexCoords = 0x28, ByteColours = 0x26;
    public const uint OctahedralNormals = 0x21, ByteWeights = 0x26, ByteIndices = 0x25, ShortIndices = 0x4A, WordIndices = 0x0C, RigidIndices = 0x00;

    // Descriptor slots.
    public const int NormalSlot = 2, WeightSlot = 6, IndexSlot = 8;

    /// <summary>The stream offset and element size a descriptor word gives.</summary>
    public static (int Offset, int Size) Attribute(uint word) => ((int)(word >> 9) * 4, (int)((word >> 5) & 0xF) * 4);

    /// <summary>Reads positions, and texture coordinates and colours where there are any.</summary>
    /// <param name="declaredCount">The vertex count from the declaration, if there is one; otherwise it is worked out from where the next stream starts.</param>
    /// <exception cref="InvalidDataException">No usable positions.</exception>
    public static VertexStreams DecodeVertices(ReadOnlySpan<byte> blob, int? declaredCount)
    {
        if (blob.Length < HeaderBytes)
        {
            throw new InvalidDataException($"The vertex buffer is {blob.Length} bytes, shorter than its {HeaderBytes}-byte header.");
        }

        Span<uint> words = stackalloc uint[16];
        for (int k = 0; k < words.Length; k++)
        {
            words[k] = U32(blob, k * 4);
        }

        uint format = words[0] & 0x7F;
        bool packed = format == PackedPositions;
        if (!packed && format != FloatPositions)
        {
            throw new InvalidDataException(words[0] == 0
                ? "The vertex buffer has no positions."
                : $"Position format 0x{format:X2} is not known (0x63, floats, and 0x42, packed, are).");
        }

        int stride = packed ? 8 : 12;
        int start = Attribute(words[0]).Offset;
        if (start < (packed ? PackedHeaderBytes : HeaderBytes) || start > blob.Length)
        {
            throw new InvalidDataException($"The positions start at byte {start}, inside the header or past the {blob.Length}-byte buffer.");
        }

        var notes = new List<string>();
        int count = InferredCount(blob.Length, words, start, stride);
        if (declaredCount is { } declared)
        {
            if (declared >= 1 && (long)declared * stride <= blob.Length - start)
            {
                count = declared;
            }
            else
            {
                notes.Add($"The declared {declared:N0} vertices do not fit the buffer; {count:N0} were read.");
            }
        }

        if (count < 1)
        {
            throw new InvalidDataException("The vertex buffer holds no whole vertex.");
        }

        if (count > MaxVertices)
        {
            throw new InvalidDataException($"{count:N0} vertices is more than the {MaxVertices:N0} this viewer reads.");
        }

        Vector3[] positions = packed ? PackedPositionStream(blob, start, count, notes) : FloatPositionStream(blob, start, count);
        Vector2[]? texCoords = TexCoordStream(blob, words[3], count, notes);
        uint[]? colours = ColourStream(blob, words[1], count);
        Vector3[]? normals = NormalStream(blob, words[NormalSlot], count);
        (ushort[]? joints, byte[]? weights, int influences) = SkinStreams(blob, words, count, notes);
        return new VertexStreams(positions, texCoords, colours, packed, notes.Count == 0 ? null : string.Join(" ", notes))
        {
            Normals = normals,
            Joints = joints,
            Weights = weights,
            Influences = influences,
        };
    }

    /// <summary>A unit normal from its octahedral encoding: two 10-bit values over −1…1 in the low 20 bits.</summary>
    public static Vector3 OctahedralNormal(uint word)
    {
        float x = ((word & 0x3FF) / 511.5f) - 1, y = (((word >> 10) & 0x3FF) / 511.5f) - 1;
        float z = 1 - MathF.Abs(x) - MathF.Abs(y);
        if (z < 0)
        {
            (x, y) = ((1 - MathF.Abs(y)) * (x >= 0 ? 1 : -1), (1 - MathF.Abs(x)) * (y >= 0 ? 1 : -1));
        }

        return Vector3.Normalize(new Vector3(x, y, z));
    }

    private static Vector3[]? NormalStream(ReadOnlySpan<byte> blob, uint word, int count)
    {
        int start = Attribute(word).Offset;
        if ((word & 0x7F) != OctahedralNormals || start < HeaderBytes || start + ((long)count * 4) > blob.Length)
        {
            return null;
        }

        var normals = new Vector3[count];
        for (int i = 0; i < count; i++)
        {
            normals[i] = OctahedralNormal(U32(blob, start + (i * 4)));
        }

        return normals;
    }

    /// <summary>Blend indices and weights: four per slot pair, eight when both pairs are there.</summary>
    private static (ushort[]? Joints, byte[]? Weights, int Influences) SkinStreams(ReadOnlySpan<byte> blob, ReadOnlySpan<uint> words, int count, List<string> notes)
    {
        uint first = words[IndexSlot];
        if (first == 0)
        {
            return (null, null, 0);
        }

        // Rigid parts (a vehicle's doors, wheels and panels): format 0 with no element size is the
        // one bone each vertex follows fully (vice-lens reports a byte). On the full install it is a
        // byte per vertex, or two bytes where the skeleton is larger, as the gap to the next stream
        // shows (the word itself does not say which).
        if ((first & 0x7F) == RigidIndices && Attribute(first).Size == 0)
        {
            int start = Attribute(first).Offset;
            int width = RigidWidth(blob, words, start, count);
            if (start < HeaderBytes || start + ((long)count * width) > blob.Length)
            {
                notes.Add("The rigid bone indices run past the buffer; the mesh is not skinned.");
                return (null, null, 0);
            }

            var rigid = new ushort[count];
            var full = new byte[count];
            for (int i = 0; i < count; i++)
            {
                rigid[i] = width == 2 ? BinaryPrimitives.ReadUInt16LittleEndian(blob[(start + (i * 2))..]) : blob[start + i];
                full[i] = 255;
            }

            return (rigid, full, 1);
        }

        bool second = words[IndexSlot + 1] != 0 && words[WeightSlot + 1] != 0;
        int influences = second ? 8 : 4;
        var joints = new ushort[count * influences];
        var weights = new byte[count * influences];
        for (int pair = 0; pair < (second ? 2 : 1); pair++)
        {
            if (!ReadIndices(blob, words[IndexSlot + pair], count, joints, pair * 4, influences)
                || !ReadWeights(blob, words[WeightSlot + pair], count, weights, pair * 4, influences, pair == 0))
            {
                notes.Add($"Blend index or weight format 0x{words[IndexSlot + pair] & 0x7F:X2}/0x{words[WeightSlot + pair] & 0x7F:X2} is not known; the mesh is not skinned.");
                return (null, null, 0);
            }
        }

        return (joints, weights, influences);
    }

    /// <summary>
    /// Bytes per rigid bone index: two when the stream has room for two per vertex before the next
    /// stream (or the end of the buffer) starts and every high byte is small (skeletons have fewer
    /// than 4,096 bones; the buffer's end can hold padding), otherwise one.
    /// </summary>
    internal static int RigidWidth(ReadOnlySpan<byte> blob, ReadOnlySpan<uint> words, int start, int count)
    {
        int next = blob.Length;
        foreach (uint word in words)
        {
            int offset = Attribute(word).Offset;
            if (word != 0 && offset > start && offset < next)
            {
                next = offset;
            }
        }

        if ((long)next - start < 2L * count || start + (2L * count) > blob.Length)
        {
            return 1;
        }

        for (int i = 0; i < count; i++)
        {
            if (blob[start + (i * 2) + 1] >= 16)
            {
                return 1;
            }
        }

        return 2;
    }

    private static bool ReadIndices(ReadOnlySpan<byte> blob, uint word, int count, ushort[] joints, int first, int stride)
    {
        (int start, int size) = Attribute(word);
        uint format = word & 0x7F;
        int each = format switch
        {
            ByteIndices => 1,
            ShortIndices => 2,
            WordIndices => 4,
            _ => 0,
        };
        if (each == 0 || size != each * 4 || start < HeaderBytes || start + ((long)count * size) > blob.Length)
        {
            return false;
        }

        for (int i = 0; i < count; i++)
        {
            for (int k = 0; k < 4; k++)
            {
                int at = start + (i * size) + (k * each);
                joints[(i * stride) + first + k] = each switch
                {
                    1 => blob[at],
                    2 => BinaryPrimitives.ReadUInt16LittleEndian(blob[at..]),
                    _ => (ushort)U32(blob, at),
                };
            }
        }

        return true;
    }

    /// <param name="required">The first slot: without weights each vertex follows its first index fully.</param>
    private static bool ReadWeights(ReadOnlySpan<byte> blob, uint word, int count, byte[] weights, int first, int stride, bool required)
    {
        (int start, int size) = Attribute(word);
        if (word == 0 && required)
        {
            for (int i = 0; i < count; i++)
            {
                weights[(i * stride) + first] = 255;
            }

            return true;
        }

        if ((word & 0x7F) != ByteWeights || size != 4 || start < HeaderBytes || start + ((long)count * 4) > blob.Length)
        {
            return false;
        }

        for (int i = 0; i < count; i++)
        {
            blob.Slice(start + (i * 4), 4).CopyTo(weights.AsSpan((i * stride) + first, 4));
        }

        return true;
    }

    /// <summary>The 24/24/16-bit position fields of one packed vertex, as stored.</summary>
    public static (uint X, uint Y, uint Z) Unpack(ulong q) =>
        ((uint)((q >> 8) & 0xFF_FFFF), (uint)((q & 0xFF) | (((q >> 32) & 0xFFFF) << 8)), (uint)(q >> 48));

    /// <summary>Puts the dequantized components in model order: 0 swaps the first and last, 1 rotates, others keep them.</summary>
    public static Vector3 Order(uint axis, double p0, double p1, double p2) => axis switch
    {
        0 => new Vector3((float)p2, (float)p1, (float)p0),
        1 => new Vector3((float)p1, (float)p2, (float)p0),
        _ => new Vector3((float)p0, (float)p1, (float)p2),
    };

    /// <summary>Reads the triangles as vertex indices, three per triangle, in stored corner order.</summary>
    /// <exception cref="InvalidDataException">The header or sections do not fit the buffer.</exception>
    public static int[] DecodeMeshlets(ReadOnlySpan<byte> blob, int vertexCount, out MeshletStats stats)
    {
        stats = default;
        if (blob.Length < 12)
        {
            throw new InvalidDataException($"The index buffer is {blob.Length} bytes, shorter than its 12-byte header.");
        }

        uint flags = U32(blob, 0);
        long triangles = U32(blob, 4);
        long references = U32(blob, 8);
        bool narrow = (flags & 0x8000_0000) != 0;
        long clusters = (flags & 0x4000_0000) != 0 ? flags & 0xFFFF : flags & 0x7FFF_FFFF;
        if (clusters == 0 || triangles == 0 || references == 0)
        {
            return [];
        }

        if (triangles > MaxTriangles)
        {
            throw new InvalidDataException($"{triangles:N0} triangles is more than the {MaxTriangles:N0} this viewer reads.");
        }

        long triangleBase = 12 + (16 * clusters);
        long referenceBase = triangleBase + (4 * triangles);
        int referenceSize = narrow ? 2 : 4;
        long end = referenceBase + (references * referenceSize);
        if (end > blob.Length)
        {
            throw new InvalidDataException($"The meshlets need {end:N0} bytes; their buffer has {blob.Length:N0}.");
        }

        var indices = new List<int>((int)Math.Min(triangles * 3, 3 * 1024 * 1024));
        int dropped = 0, degenerate = 0, mismatches = 0;
        for (int c = 0; c < clusters; c++)
        {
            int record = 12 + (16 * c);
            uint p = U32(blob, record), q = U32(blob, record + 4);
            long vertexStart = (q & 0xFFFF) | (((p >> 14) & 1) << 16);
            long first = TriangleStart(p, q);
            long last = c + 1 < clusters ? TriangleStart(U32(blob, record + 16), U32(blob, record + 20)) : triangles;
            if (first >= triangles || last <= first)
            {
                mismatches++;
                continue;
            }

            last = Math.Min(last, triangles);
            if (last - first != ((p >> 7) & 0x7F) + 1)
            {
                mismatches++;
            }

            var refs = new References(referenceBase, references, narrow, vertexStart, vertexCount);
            for (long t = first; t < last; t++)
            {
                uint corners = U32(blob, (int)(triangleBase + (4 * t)));
                int a = refs.Vertex(blob, corners & 0x7F), b = refs.Vertex(blob, (corners >> 7) & 0x7F), d = refs.Vertex(blob, (corners >> 14) & 0x7F);
                if (a < 0 || b < 0 || d < 0)
                {
                    dropped++;
                }
                else if (a == b || b == d || a == d)
                {
                    degenerate++;
                }
                else
                {
                    indices.Add(a);
                    indices.Add(b);
                    indices.Add(d);
                }
            }
        }

        stats = new MeshletStats((int)clusters, dropped, degenerate, mismatches);
        return [.. indices];
    }

    /// <summary>One cluster's view of the reference table.</summary>
    private readonly record struct References(long Base, long Count, bool Narrow, long ClusterStart, int VertexCount)
    {
        /// <summary>The vertex a cluster-local corner refers to, or -1 if it points outside.</summary>
        public int Vertex(ReadOnlySpan<byte> blob, uint local)
        {
            long reference = ClusterStart + local;
            if (reference >= Count)
            {
                return -1;
            }

            int at = (int)(Base + (reference * (Narrow ? 2 : 4)));
            long vertex = Narrow ? BinaryPrimitives.ReadUInt16LittleEndian(blob[at..]) : U32(blob, at);
            return vertex < VertexCount ? (int)vertex : -1;
        }
    }

    private static long TriangleStart(uint p, uint q) => (q >> 16) | (((p >> 15) & 1) << 16);

    /// <summary>Without a declaration, positions run until the next stream starts, or to the end.</summary>
    private static int InferredCount(int length, ReadOnlySpan<uint> words, int start, int stride)
    {
        int end = length;
        for (int k = 1; k < words.Length; k++)
        {
            int offset = Attribute(words[k]).Offset;
            if (words[k] != 0 && offset > start && offset < end)
            {
                end = offset;
            }
        }

        return (end - start) / stride;
    }

    private static Vector3[] FloatPositionStream(ReadOnlySpan<byte> blob, int start, int count)
    {
        var positions = new Vector3[count];
        for (int i = 0; i < count; i++)
        {
            int at = start + (i * 12);
            var p = new Vector3(F32(blob, at), F32(blob, at + 4), F32(blob, at + 8));
            if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z))
            {
                throw new InvalidDataException($"Vertex {i} is not a number.");
            }

            positions[i] = p;
        }

        return positions;
    }

    private static Vector3[] PackedPositionStream(ReadOnlySpan<byte> blob, int start, int count, List<string> notes)
    {
        double bx = F32(blob, 96), by = F32(blob, 100), bz = F32(blob, 104);
        uint axis = U32(blob, 108);
        double sx = F32(blob, 112), sy = F32(blob, 116), sz = F32(blob, 120);
        if (!double.IsFinite(bx + by + bz + sx + sy + sz))
        {
            throw new InvalidDataException("The packed positions' bias or scale is not a number.");
        }

        if (axis > 2)
        {
            notes.Add($"Axis order {axis} is not one of the known 0–2; kept as stored.");
        }

        var positions = new Vector3[count];
        for (int i = 0; i < count; i++)
        {
            (uint x, uint y, uint z) = Unpack(BinaryPrimitives.ReadUInt64LittleEndian(blob[(start + (i * 8))..]));
            positions[i] = Order(axis, bx + (sx * x), by + (sy * y), bz + (sz * z));
        }

        return positions;
    }

    private static Vector2[]? TexCoordStream(ReadOnlySpan<byte> blob, uint word, int count, List<string> notes)
    {
        if (word == 0)
        {
            return null;
        }

        uint format = word & 0x7F;
        int start = Attribute(word).Offset;
        int stride = format switch
        {
            FloatTexCoords => 8,
            SnormTexCoords => 4,
            _ => 0,
        };
        if (stride == 0)
        {
            notes.Add($"Texture coordinate format 0x{format:X2} is not known; the mesh is drawn untextured.");
            return null;
        }

        if (start < HeaderBytes || start + ((long)count * stride) > blob.Length)
        {
            notes.Add("The texture coordinates run past the vertex buffer; the mesh is drawn untextured.");
            return null;
        }

        // SNORM16 pairs: rpf9-explorer scales by the float at +124; PercyStar divides by 8192,
        // which is the same when that float is 4.
        float scale = blob.Length >= PackedHeaderBytes ? F32(blob, 124) : 0;
        bool scaled = float.IsFinite(scale) && scale > 0 && scale <= 1e6f;
        var texCoords = new Vector2[count];
        for (int i = 0; i < count; i++)
        {
            Vector2 uv = stride == 8
                ? new Vector2(F32(blob, start + (i * 8)), F32(blob, start + (i * 8) + 4))
                : new Vector2(Snorm(blob, start + (i * 4)), Snorm(blob, start + (i * 4) + 2));
            if (!float.IsFinite(uv.X) || !float.IsFinite(uv.Y))
            {
                notes.Add("Some texture coordinates are not numbers; the mesh is drawn untextured.");
                return null;
            }

            texCoords[i] = uv;
        }

        return texCoords;

        float Snorm(ReadOnlySpan<byte> data, int at)
        {
            short value = BinaryPrimitives.ReadInt16LittleEndian(data[at..]);
            return scaled ? Math.Max(value / 32767f, -1f) * scale : value / 8192f;
        }
    }

    private static uint[]? ColourStream(ReadOnlySpan<byte> blob, uint word, int count)
    {
        int start = Attribute(word).Offset;
        if ((word & 0x7F) != ByteColours || start < HeaderBytes || start + ((long)count * 4) > blob.Length)
        {
            return null;
        }

        var colours = new uint[count];
        for (int i = 0; i < count; i++)
        {
            colours[i] = U32(blob, start + (i * 4));
        }

        return colours;
    }

    private static uint U32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);

    private static float F32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadSingleLittleEndian(data[offset..]);
}
