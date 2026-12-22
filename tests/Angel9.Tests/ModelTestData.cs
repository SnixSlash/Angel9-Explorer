using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using Angel9.Core.Hashing;

namespace Angel9.Tests;

/// <summary>One geometry of a synthetic model.</summary>
internal sealed record SyntheticGeometry(Vector3[] Positions, int[] Triangles)
{
    public Vector2[]? TexCoords { get; init; }

    public uint[]? Colors { get; init; }

    /// <summary>24/24/16-bit positions with a bias, a scale and an axis order, instead of floats.</summary>
    public bool Packed { get; init; }

    public uint Axis { get; init; } = 2;

    /// <summary>SNORM16 texture coordinates scaled by 4 (the float at +124), instead of floats.</summary>
    public bool SnormTexCoords { get; init; }

    /// <summary>Write a vertex declaration holding the count; without one the count comes from the stream spacing.</summary>
    public bool Declared { get; init; } = true;

    /// <summary>Unused vertices far away after the real ones, as padding.</summary>
    public int PaddingVertices { get; init; }

    /// <summary>At most this many vertices per meshlet cluster (at most 128).</summary>
    public int ClusterVertices { get; init; } = 128;

    /// <summary>32-bit references instead of 16-bit.</summary>
    public bool WideReferences { get; init; }

    /// <summary>No pointer at +0x08: only PercyStar's view of the vertex buffer inside the geometry.</summary>
    public bool EmbeddedVertexBuffer { get; init; }

    /// <summary>Stored normals (slot 2, octahedral).</summary>
    public Vector3[]? Normals { get; init; }

    /// <summary>Blend indices, <see cref="Influences"/> per vertex (slots 8 and 9).</summary>
    public ushort[]? Joints { get; init; }

    /// <summary>Blend weights, <see cref="Influences"/> per vertex (slots 6 and 7).</summary>
    public byte[]? Weights { get; init; }

    /// <summary>4, or 8 to use the second pair of slots.</summary>
    public int Influences { get; init; } = 4;

    /// <summary>Indices as four u16 (0x4A) instead of four bytes (0x25).</summary>
    public bool ShortJoints { get; init; }

    /// <summary>One bone per vertex, followed fully (slot 8, format 0 with no element size), as rigid vehicle parts store it.</summary>
    public ushort[]? RigidJoints { get; init; }

    /// <summary>The rigid bones as two bytes each instead of one.</summary>
    public bool WideRigid { get; init; }
}

/// <summary>A bone of a synthetic skeleton, at rest relative to its parent.</summary>
internal sealed record SyntheticBone(string Name, int Parent, Quaternion Rotation, Vector3 Translation);

internal sealed record SyntheticModel(SyntheticGeometry[] Geometries)
{
    public ushort[]? Shaders { get; init; }

    /// <summary>Bit 0 set: drawn in the main pass.</summary>
    public byte Mask { get; init; } = 0xFF;

    /// <summary>The bone palette: bone name hashes the blend indices count in.</summary>
    public uint[]? Palette { get; init; }

    /// <summary>A bit set at +0x28 instead of a palette (as vehicles have), over this many bones.</summary>
    public int BitSetBones { get; init; }
}

/// <summary>A shader with at most one texture parameter.</summary>
/// <param name="TextureName">Refer to the texture by a name descriptor.</param>
/// <param name="TextureKey">Refer to it by a keyed descriptor (with <paramref name="TextureHash"/> before it).</param>
internal sealed record SyntheticShader(uint Hash, uint Parameter = 0xC8E8C282, string? TextureName = null, ulong? TextureKey = null, uint TextureHash = 0)
{
    /// <summary>A normal map by keyed descriptor, in a second slot.</summary>
    public ulong? NormalKey { get; init; }

    /// <summary>The render bucket byte at +0x39 (the high bits are kept apart from the bucket).</summary>
    public byte Bucket { get; init; }

    /// <summary>bumptex by default.</summary>
    public uint NormalParameter { get; init; } = 0x1E77BF4C;
}

internal sealed record SyntheticDrawable(string? Name, SyntheticModel[]?[] Lods)
{
    public SyntheticShader[] Shaders { get; init; } = [];

    public SyntheticTexture[] Embedded { get; init; } = [];

    /// <summary>Stated bounds; by default those of every LOD's positions.</summary>
    public (Vector3 Min, Vector3 Max)? Bounds { get; init; }

    /// <summary>A chain of this many bones ("bone_0" under nothing, "bone_1" under it…), unless <see cref="Skeleton"/> is given.</summary>
    public int Bones { get; init; }

    public SyntheticBone[]? Skeleton { get; init; }

    /// <summary>Inverse bind matrices to store instead of those worked out from the rest pose.</summary>
    public Matrix4x4[]? InverseBind { get; init; }

    public bool NoShaderGroup { get; init; }

    public SyntheticBone[] SkeletonBones => Skeleton
        ?? [.. Enumerable.Range(0, Bones).Select(i => new SyntheticBone($"bone_{i}", i - 1, Quaternion.Identity, i == 0 ? Vector3.Zero : new Vector3(0, 0, 1)))];
}

/// <summary>Lays out a resource's system and graphics parts the way the reports describe.</summary>
internal sealed class ResourceWriter
{
    private byte[] _system = new byte[0x4000];
    private int _length;
    private readonly MemoryStream _graphics = new();

    /// <summary>Reserves zeroed system bytes and returns their offset.</summary>
    public int Alloc(int size, int alignment = 16)
    {
        _length = (_length + alignment - 1) / alignment * alignment;
        int at = _length;
        _length += size;
        if (_length > _system.Length)
        {
            Array.Resize(ref _system, Math.Max(_length, _system.Length * 2));
        }

        return at;
    }

    public long Graphics(ReadOnlySpan<byte> data, int alignment = 16)
    {
        _graphics.SetLength((_graphics.Length + alignment - 1) / alignment * alignment);
        long at = _graphics.Length;
        _graphics.Position = at;
        _graphics.Write(data);
        return at;
    }

    public Span<byte> System(int at, int size) => _system.AsSpan(at, size);

    public void U8(int at, byte value) => _system[at] = value;

    public void U16(int at, int value) => BinaryPrimitives.WriteUInt16LittleEndian(_system.AsSpan(at), (ushort)value);

    public void U32(int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(_system.AsSpan(at), value);

    public void U64(int at, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(_system.AsSpan(at), value);

    public void F32(int at, float value) => BinaryPrimitives.WriteSingleLittleEndian(_system.AsSpan(at), value);

    public void Vector(int at, Vector3 value)
    {
        F32(at, value.X);
        F32(at + 4, value.Y);
        F32(at + 8, value.Z);
    }

    public void Pointer(int at, int target) => U64(at, 0x5000_0000UL + (ulong)target);

    public void GraphicsPointer(int at, long target) => U64(at, 0x6000_0000UL + (ulong)target);

    /// <summary>Stores a NUL-terminated string and returns its offset.</summary>
    public int String(string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        int at = Alloc(bytes.Length + 1, 8);
        bytes.CopyTo(_system, at);
        return at;
    }

    /// <summary>The parts, with the page map giving one block per 64 KiB of each.</summary>
    public (byte[] System, byte[] Graphics) Finish(int pageMap)
    {
        byte[] system = _system[..Math.Max(_length, 0xB0)];
        byte[] graphics = _graphics.ToArray();
        system[pageMap + 8] = (byte)TextureTestData.Blocks(system.Length);
        system[pageMap + 9] = (byte)TextureTestData.Blocks(graphics.Length);
        return (system, graphics);
    }
}

/// <summary>Builders for synthetic drawables, fragments and drawable dictionaries.</summary>
internal static class ModelTestData
{
    public const int Stride = 0x110;

    /// <summary>A triangle with texture coordinates, from PercyStar's test.</summary>
    public static SyntheticGeometry Triangle(float lift = 0) => new(
        [new(-4, 0, 3 + lift), new(4, 0, 3 + lift), new(0, 5, -1 + lift)],
        [0, 1, 2])
    {
        TexCoords = [new(0, 0), new(1, 0), new(0.5f, 1)],
    };

    /// <summary>A flat grid of (n+1)² vertices and 2n² triangles in the XY plane, with texture coordinates.</summary>
    public static SyntheticGeometry Grid(int n, float size = 10, float z = 0)
    {
        var positions = new List<Vector3>();
        var uvs = new List<Vector2>();
        for (int y = 0; y <= n; y++)
        {
            for (int x = 0; x <= n; x++)
            {
                positions.Add(new Vector3(x * size / n, y * size / n, z));
                uvs.Add(new Vector2(x / (float)n, y / (float)n));
            }
        }

        var triangles = new List<int>();
        for (int y = 0; y < n; y++)
        {
            for (int x = 0; x < n; x++)
            {
                int a = (y * (n + 1)) + x, b = a + 1, c = a + n + 1, d = c + 1;
                triangles.AddRange([a, b, d, a, d, c]);
            }
        }

        return new SyntheticGeometry([.. positions], [.. triangles]) { TexCoords = [.. uvs] };
    }

    public static SyntheticModel[] One(params SyntheticGeometry[] geometries) => [new SyntheticModel(geometries)];

    /// <summary>A lone drawable resource.</summary>
    public static (byte[] System, byte[] Graphics) Drawable(SyntheticDrawable drawable)
    {
        var w = new ResourceWriter();
        int root = w.Alloc(Stride);
        int pageMap = w.Alloc(0x20);
        w.Pointer(root + 0x08, pageMap);
        WriteDrawable(w, root, drawable);
        return w.Finish(pageMap);
    }

    /// <summary>A drawable dictionary: the texture dictionary root with drawables as items.</summary>
    public static (byte[] System, byte[] Graphics) Dictionary(IReadOnlyList<(uint Hash, SyntheticDrawable Drawable)> entries)
    {
        var w = new ResourceWriter();
        int root = w.Alloc(0x40);
        int pageMap = w.Alloc(0x20);
        int n = entries.Count;
        int hashes = w.Alloc(n * 4);
        int pointers = w.Alloc(n * 8);
        w.Pointer(root + 0x08, pageMap);
        w.Pointer(root + 0x20, hashes);
        w.U16(root + 0x28, n);
        w.U16(root + 0x2A, n);
        w.Pointer(root + 0x30, pointers);
        w.U16(root + 0x38, n);
        w.U16(root + 0x3A, n);
        for (int i = 0; i < n; i++)
        {
            int drawable = w.Alloc(Stride);
            w.U32(hashes + (i * 4), entries[i].Hash);
            w.Pointer(pointers + (i * 8), drawable);
            WriteDrawable(w, drawable, entries[i].Drawable);
        }

        return w.Finish(pageMap);
    }

    /// <summary>A fragment with drawables 0x110 bytes apart; a null leaves its slot empty.</summary>
    public static (byte[] System, byte[] Graphics) Fragment(string name, IReadOnlyList<SyntheticDrawable?> drawables)
    {
        var w = new ResourceWriter();
        int root = w.Alloc(0xB0);
        int pageMap = w.Alloc(0x20);
        w.Pointer(root + 0x08, pageMap);
        w.Pointer(root + 0xA8, w.String(name));
        int first = w.Alloc(drawables.Count * Stride);
        w.Pointer(root + 0x18, first);
        w.U16(root + 0x30, drawables.Count);
        for (int i = 0; i < drawables.Count; i++)
        {
            if (drawables[i] is { } drawable)
            {
                WriteDrawable(w, first + (i * Stride), drawable);
            }
        }

        return w.Finish(pageMap);
    }

    private static void WriteDrawable(ResourceWriter w, int at, SyntheticDrawable drawable)
    {
        if (drawable.Name is { } name)
        {
            w.Pointer(at + 0xA8, w.String(name));
        }

        (Vector3 min, Vector3 max) = drawable.Bounds ?? Bounds(drawable);
        w.F32(at + 0x2C, (max - min).Length() / 2);
        w.Vector(at + 0x30, min);
        w.Vector(at + 0x40, max);

        if (!drawable.NoShaderGroup)
        {
            WriteShaderGroup(w, at, drawable);
        }

        if (drawable.SkeletonBones is { Length: > 0 } bones)
        {
            WriteSkeleton(w, at, bones, drawable.InverseBind);
        }

        // The same geometry object listed twice is written once and pointed to twice.
        var written = new Dictionary<SyntheticGeometry, int>(ReferenceEqualityComparer.Instance);
        for (int lod = 0; lod < drawable.Lods.Length; lod++)
        {
            if (drawable.Lods[lod] is not { } models)
            {
                continue;
            }

            int group = w.Alloc(16);
            int array = w.Alloc(models.Length * 8);
            w.Pointer(group, array);
            w.U16(group + 8, models.Length);
            w.U16(group + 10, models.Length);
            w.Pointer(at + 0x50 + (lod * 8), group);
            for (int m = 0; m < models.Length; m++)
            {
                int model = w.Alloc(0x40);
                w.Pointer(array + (m * 8), model);
                WriteModel(w, model, models[m], written);
            }
        }
    }

    /// <summary>The rest pose of each bone in model space (row vectors: local × parent).</summary>
    public static Matrix4x4[] RestGlobals(SyntheticBone[] bones)
    {
        var global = new Matrix4x4[bones.Length];
        for (int i = 0; i < bones.Length; i++)
        {
            Matrix4x4 local = Matrix4x4.CreateFromQuaternion(bones[i].Rotation);
            local.Translation = bones[i].Translation;
            global[i] = bones[i].Parent >= 0 ? local * global[bones[i].Parent] : local;
        }

        return global;
    }

    /// <summary>
    /// A skeleton as the game lays it out: +0x28 bones (0x50 each: rotation, translation and the
    /// name's hash at +0x1C, scale, name pointer, parent at +0x46, index and tag), +0x30 inverse
    /// bind matrices, +0x40 parents, +0x60 a hash, +0x6C and +0x6E the count.
    /// </summary>
    private static void WriteSkeleton(ResourceWriter w, int drawable, SyntheticBone[] bones, Matrix4x4[]? inverseBind)
    {
        int n = bones.Length;
        int skeleton = w.Alloc(0x80);
        int records = w.Alloc(n * 0x50);
        int matrices = w.Alloc(n * 64);
        int parents = w.Alloc(n * 2);
        Matrix4x4[] global = RestGlobals(bones);
        w.U32(skeleton + 0x10, 1);
        w.Pointer(skeleton + 0x28, records);
        w.Pointer(skeleton + 0x30, matrices);
        w.Pointer(skeleton + 0x40, parents);
        w.U32(skeleton + 0x60, 0x8A44B8C1);
        w.U16(skeleton + 0x6C, n);
        w.U16(skeleton + 0x6E, n);
        for (int i = 0; i < n; i++)
        {
            SyntheticBone bone = bones[i];
            int b = records + (i * 0x50);
            w.F32(b, bone.Rotation.X);
            w.F32(b + 4, bone.Rotation.Y);
            w.F32(b + 8, bone.Rotation.Z);
            w.F32(b + 12, bone.Rotation.W);
            w.Vector(b + 0x10, bone.Translation);
            w.U32(b + 0x1C, Joaat.HashName(bone.Name));
            w.Vector(b + 0x20, Vector3.One);
            w.Pointer(b + 0x30, w.String(bone.Name));
            w.U16(b + 0x44, 0xFFFF);
            w.U16(b + 0x46, bone.Parent < 0 ? 0xFFFF : bone.Parent);
            w.U16(b + 0x48, i);
            w.U16(b + 0x4A, (int)(Joaat.HashName(bone.Name) & 0xFFFF));
            w.U16(b + 0x4C, i);
            w.U16(parents + (i * 2), bone.Parent < 0 ? 0xFFFF : bone.Parent);
            Matrix4x4 inverse = inverseBind?[i] ?? (Matrix4x4.Invert(global[i], out Matrix4x4 m) ? m : Matrix4x4.Identity);
            ReadOnlySpan<float> values = [inverse.M11, inverse.M12, inverse.M13, -0f, inverse.M21, inverse.M22, inverse.M23, -0f, inverse.M31, inverse.M32, inverse.M33, -0f, inverse.M41, inverse.M42, inverse.M43, -0f];
            for (int k = 0; k < 16; k++)
            {
                w.F32(matrices + (i * 64) + (k * 4), values[k]);
            }
        }

        w.Pointer(drawable + 0x18, skeleton);
    }

    private static (Vector3, Vector3) Bounds(SyntheticDrawable drawable)
    {
        Vector3[] all = [.. drawable.Lods.Where(l => l is not null).SelectMany(l => l!).SelectMany(m => m.Geometries).SelectMany(g => g.Positions)];
        return all.Length == 0
            ? (Vector3.Zero, Vector3.Zero)
            : (all.Aggregate(new Vector3(float.MaxValue), Vector3.Min), all.Aggregate(new Vector3(float.MinValue), Vector3.Max));
    }

    private static void WriteShaderGroup(ResourceWriter w, int drawable, SyntheticDrawable d)
    {
        int group = w.Alloc(0x40);
        w.Pointer(drawable + 0x10, group);
        if (d.Embedded.Length > 0)
        {
            w.Pointer(group + 0x08, EmbedDictionary(w, d.Embedded));
        }

        int n = d.Shaders.Length;
        int array = w.Alloc(Math.Max(1, n) * 8);
        w.Pointer(group + 0x10, array);
        w.U16(group + 0x18, n);
        w.U16(group + 0x1A, n);
        for (int i = 0; i < n; i++)
        {
            SyntheticShader shader = d.Shaders[i];
            int s = w.Alloc(0x40);
            w.Pointer(array + (i * 8), s);
            w.U32(s, shader.Hash);
            w.U32(s + 4, 0x6D657461);
            w.U8(s + 0x39, shader.Bucket);

            // A float parameter first, which must be skipped; then the colour map in slot 0 and,
            // if there is one, the normal map in slot 1.
            bool normal = shader.NormalKey is not null;
            int slots = w.Alloc(16);
            int table = w.Alloc(8 + (3 * 8));
            w.Pointer(s + 0x10, slots);
            w.Pointer(s + 0x20, table);
            w.U8(table + 1, (byte)(normal ? 2 : 1));
            w.U8(table + 4, (byte)(normal ? 3 : 2));
            w.U8(table + 7, 1);
            w.U32(table + 8, 0x12345678);
            w.U32(table + 12, 0x21);
            w.U32(table + 16, shader.Parameter);
            w.U32(table + 20, 0 << 2);
            WriteTextureSlot(w, slots, shader.TextureName, shader.TextureKey, shader.TextureHash);
            if (normal)
            {
                w.U32(table + 24, shader.NormalParameter);
                w.U32(table + 28, 1 << 2);
                WriteTextureSlot(w, slots + 8, null, shader.NormalKey, 0);
            }
        }
    }

    private static void WriteTextureSlot(ResourceWriter w, int slot, string? name, ulong? key, uint hash)
    {
        int record = w.Alloc(0x50);
        w.Pointer(slot, record);
        w.U32(record + 0x10, 0x980);
        w.U16(record + 0x3C, 1);
        w.U16(record + 0x3E, 1);
        w.U8(record + 0x40, 255);
        if (name is not null)
        {
            int length = Encoding.UTF8.GetByteCount(name);
            int descriptor = w.Alloc(8 + length + 1);
            Encoding.UTF8.GetBytes(name).CopyTo(w.System(descriptor + 8, length));
            w.Pointer(record + 0x30, descriptor);
        }
        else
        {
            int block = w.Alloc(32);
            int descriptor = block + 16;
            w.U32(descriptor - 16, 6);
            w.U32(descriptor - 8, hash);
            w.U64(descriptor, 0x5000_0000UL + (ulong)descriptor - 11);
            w.U64(descriptor + 8, key ?? 0);
            w.Pointer(record + 0x30, descriptor);
        }
    }

    /// <summary>Copies a synthetic texture dictionary in, moving its pointers; returns its offset.</summary>
    private static int EmbedDictionary(ResourceWriter w, SyntheticTexture[] textures)
    {
        (byte[] system, byte[] graphics) = TextureTestData.BuildDictionary(textures);
        int at = w.Alloc(system.Length);
        long pixels = w.Graphics(graphics, 4096);
        system.CopyTo(w.System(at, system.Length));
        for (int o = 0; o + 8 <= system.Length; o += 8)
        {
            ulong value = BinaryPrimitives.ReadUInt64LittleEndian(system.AsSpan(o));
            if (value is >= 0x5000_0000 and < 0x5800_0000)
            {
                w.U64(at + o, value + (ulong)at);
            }
            else if (value is >= 0x6000_0000 and < 0x7000_0000)
            {
                w.U64(at + o, value + (ulong)pixels);
            }
        }

        w.U64(at + 0x08, 0); // no page map inside another resource
        return at;
    }

    private static void WriteModel(ResourceWriter w, int model, SyntheticModel m, Dictionary<SyntheticGeometry, int> written)
    {
        int n = m.Geometries.Length;
        int array = w.Alloc(n * 8);
        w.Pointer(model + 0x08, array);
        w.U16(model + 0x10, n);
        w.U16(model + 0x12, n);
        w.U16(model + 0x36, n);
        w.U8(model + 0x34, m.Mask);
        if (m.Shaders is { } shaders)
        {
            int list = w.Alloc(n * 2);
            for (int g = 0; g < n; g++)
            {
                w.U16(list + (g * 2), shaders[g]);
            }

            w.Pointer(model + 0x20, list);
        }

        if (m.Palette is { } palette)
        {
            int at = w.Alloc(palette.Length * 4);
            for (int k = 0; k < palette.Length; k++)
            {
                w.U32(at + (k * 4), palette[k]);
            }

            w.U16(model + 0x14, palette.Length);
            w.Pointer(model + 0x28, at);
        }
        else if (m.BitSetBones > 0)
        {
            // Which bones the model uses, one bit each: not ascending names.
            int at = w.Alloc(((m.BitSetBones + 31) / 32 * 4) + 8);
            w.U32(at, 0x00000005);
            w.U16(model + 0x14, m.BitSetBones);
            w.Pointer(model + 0x28, at);
        }

        for (int g = 0; g < n; g++)
        {
            if (!written.TryGetValue(m.Geometries[g], out int geometry))
            {
                geometry = w.Alloc(0xA0);
                written[m.Geometries[g]] = geometry;
                WriteGeometry(w, geometry, m.Geometries[g]);
            }

            w.Pointer(array + (g * 8), geometry);
        }
    }

    private static void WriteGeometry(ResourceWriter w, int geometry, SyntheticGeometry g)
    {
        (byte[] blob, int positionOffset, int count) = VertexBlob(g);
        long vertices = w.Graphics(blob);
        int buffer = geometry + 0x50;
        if (!g.EmbeddedVertexBuffer)
        {
            w.Pointer(geometry + 0x08, buffer);
        }

        w.U32(buffer + 0x08, (uint)(blob.Length / 4));
        w.U16(buffer + 0x0C, 4);
        w.U64(buffer + 0x10, 0x1601);
        w.GraphicsPointer(buffer + 0x18, vertices);
        if (g.Declared)
        {
            int declaration = w.Alloc(0x140);
            w.U32(declaration, (uint)positionOffset);
            w.U8(declaration + 0xD0, (byte)(g.Packed ? 8 : 12));
            w.U8(declaration + 0x104, (byte)(g.Packed ? 16 : 6));
            w.U32(declaration + 0x138, 1u | ((uint)count << 10));
            w.Pointer(buffer + 0x40, declaration);
        }

        (byte[] meshlets, int clusters, int triangles, int references) = MeshletBlob(g);
        long indices = w.Graphics(meshlets);
        int link = w.Alloc(16);
        int indexBuffer = w.Alloc(0x40);
        w.Pointer(link, indexBuffer);
        w.U16(link + 8, clusters);
        w.U16(link + 10, triangles & 0xFFFF);
        w.U32(link + 12, (uint)((triangles >> 16) & 0x7F) | 0x80 | ((uint)references << 8));
        w.U32(indexBuffer + 0x08, (uint)(meshlets.Length / 4));
        w.U16(indexBuffer + 0x0C, 4);
        w.GraphicsPointer(indexBuffer + 0x18, indices);
        w.Pointer(geometry + 0x40, link);
    }

    /// <summary>A vertex buffer: descriptor words, the packing header, then one stream per attribute.</summary>
    public static (byte[] Blob, int PositionOffset, int Count) VertexBlob(SyntheticGeometry g)
    {
        int real = g.Positions.Length;
        int count = real + g.PaddingVertices;
        int stride = g.Packed ? 8 : 12;
        int position = 128;
        int colours = position + (count * stride);
        int texCoords = colours + (g.Colors is null ? 0 : count * 4);
        int normals = texCoords + (g.TexCoords is null ? 0 : count * (g.SnormTexCoords ? 4 : 8));
        int pairs = g.Joints is null ? 0 : g.Influences / 4;
        int jointBytes = g.ShortJoints ? 8 : 4;
        int weights = normals + (g.Normals is null ? 0 : count * 4);
        int joints = weights + (pairs * count * 4);
        int rigid = joints + (pairs * count * jointBytes);
        int end = rigid + (g.RigidJoints is null ? 0 : (count * (g.WideRigid ? 2 : 1) + 3) / 4 * 4);
        byte[] blob = new byte[(end + 3) / 4 * 4];
        Span<byte> b = blob;
        BinaryPrimitives.WriteUInt32LittleEndian(b, ((uint)position / 4 << 9) | (g.Packed ? 0x42u : 0x63u));

        Vector3[] all = [.. g.Positions, .. Enumerable.Repeat(new Vector3(5000, -5000, 5000), g.PaddingVertices)];
        if (g.Packed)
        {
            // Store each vertex's components in the order the axis value says to undo.
            Vector3[] stored = [.. all.Select(p => g.Axis switch
            {
                0 => new Vector3(p.Z, p.Y, p.X),
                1 => new Vector3(p.Z, p.X, p.Y),
                _ => p,
            })];
            Vector3 low = stored.Aggregate(new Vector3(float.MaxValue), Vector3.Min);
            Vector3 high = stored.Aggregate(new Vector3(float.MinValue), Vector3.Max);
            Vector3 steps = new(16777215, 16777215, 65535);
            Vector3 scale = (high - low) / steps;
            WriteVector(b[96..], low);
            BinaryPrimitives.WriteUInt32LittleEndian(b[108..], g.Axis);
            WriteVector(b[112..], scale);
            for (int i = 0; i < count; i++)
            {
                ulong x = Quantize(stored[i].X, low.X, scale.X), y = Quantize(stored[i].Y, low.Y, scale.Y), z = Quantize(stored[i].Z, low.Z, scale.Z);
                ulong q = (x << 8) | (y & 0xFF) | ((y >> 8) << 32) | (z << 48);
                BinaryPrimitives.WriteUInt64LittleEndian(b[(position + (i * 8))..], q);
            }
        }
        else
        {
            for (int i = 0; i < count; i++)
            {
                WriteVector(b[(position + (i * 12))..], all[i]);
            }
        }

        if (g.Colors is { } colors)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(b[4..], ((uint)colours / 4 << 9) | 0x26);
            for (int i = 0; i < real; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(b[(colours + (i * 4))..], colors[i]);
            }
        }

        if (g.TexCoords is { } uvs)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(b[12..], ((uint)texCoords / 4 << 9) | (g.SnormTexCoords ? 0x28u : 0x42u));
            if (g.SnormTexCoords)
            {
                BinaryPrimitives.WriteSingleLittleEndian(b[124..], 4f);
            }

            for (int i = 0; i < real; i++)
            {
                if (g.SnormTexCoords)
                {
                    BinaryPrimitives.WriteInt16LittleEndian(b[(texCoords + (i * 4))..], Snorm(uvs[i].X));
                    BinaryPrimitives.WriteInt16LittleEndian(b[(texCoords + (i * 4) + 2)..], Snorm(uvs[i].Y));
                }
                else
                {
                    BinaryPrimitives.WriteSingleLittleEndian(b[(texCoords + (i * 8))..], uvs[i].X);
                    BinaryPrimitives.WriteSingleLittleEndian(b[(texCoords + (i * 8) + 4)..], uvs[i].Y);
                }
            }
        }

        if (g.Normals is { } storedNormals)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(b[8..], ((uint)normals / 4 << 9) | 0x21);
            for (int i = 0; i < real; i++)
            {
                // The 12 bits above the normal hold something else in the game's files.
                BinaryPrimitives.WriteUInt32LittleEndian(b[(normals + (i * 4))..], EncodeOctahedral(storedNormals[i]) | (0xABCu << 20));
            }
        }

        for (int pair = 0; pair < pairs; pair++)
        {
            int weightAt = weights + (pair * count * 4), jointAt = joints + (pair * count * jointBytes);
            BinaryPrimitives.WriteUInt32LittleEndian(b[((6 + pair) * 4)..], ((uint)weightAt / 4 << 9) | 0x26);
            BinaryPrimitives.WriteUInt32LittleEndian(b[((8 + pair) * 4)..], ((uint)jointAt / 4 << 9) | (g.ShortJoints ? 0x4Au : 0x25u));
            for (int i = 0; i < real; i++)
            {
                for (int k = 0; k < 4; k++)
                {
                    int source = (i * g.Influences) + (pair * 4) + k;
                    b[weightAt + (i * 4) + k] = g.Weights![source];
                    if (g.ShortJoints)
                    {
                        BinaryPrimitives.WriteUInt16LittleEndian(b[(jointAt + (i * 8) + (k * 2))..], g.Joints![source]);
                    }
                    else
                    {
                        b[jointAt + (i * 4) + k] = (byte)g.Joints![source];
                    }
                }
            }
        }

        if (g.RigidJoints is { } bones)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(b[(8 * 4)..], (uint)rigid / 4 << 9);
            for (int i = 0; i < real; i++)
            {
                if (g.WideRigid)
                {
                    BinaryPrimitives.WriteUInt16LittleEndian(b[(rigid + (i * 2))..], bones[i]);
                }
                else
                {
                    b[rigid + i] = (byte)bones[i];
                }
            }
        }

        return (blob, position, real);
    }

    /// <summary>The value a SNORM16 texture coordinate scaled by 4 stores.</summary>
    public static short Snorm(float value) => (short)Math.Clamp(MathF.Round(value / 4 * 32767), -32767, 32767);

    /// <summary>
    /// Meshlets: triangles taken in order into clusters of at most <see cref="SyntheticGeometry.ClusterVertices"/>
    /// distinct vertices and 128 triangles, each with its own run of references.
    /// </summary>
    public static (byte[] Blob, int Clusters, int Triangles, int References) MeshletBlob(SyntheticGeometry g)
    {
        var clusters = new List<(List<int> Vertices, List<(int, int, int)> Triangles)>();
        (List<int> Vertices, List<(int, int, int)> Triangles) current = ([], []);
        var local = new Dictionary<int, int>();
        for (int t = 0; t < g.Triangles.Length; t += 3)
        {
            int[] corners = [g.Triangles[t], g.Triangles[t + 1], g.Triangles[t + 2]];
            int added = corners.Distinct().Count(c => !local.ContainsKey(c));
            if (current.Triangles.Count == 128 || current.Vertices.Count + added > Math.Min(128, g.ClusterVertices))
            {
                clusters.Add(current);
                current = ([], []);
                local.Clear();
            }

            foreach (int corner in corners)
            {
                if (!local.ContainsKey(corner))
                {
                    local[corner] = current.Vertices.Count;
                    current.Vertices.Add(corner);
                }
            }

            current.Triangles.Add((local[corners[0]], local[corners[1]], local[corners[2]]));
        }

        if (current.Triangles.Count > 0)
        {
            clusters.Add(current);
        }

        int n = clusters.Count;
        int triangles = clusters.Sum(c => c.Triangles.Count);
        int references = clusters.Sum(c => c.Vertices.Count);
        int referenceSize = g.WideReferences ? 4 : 2;
        int triangleBase = 12 + (16 * n);
        int referenceBase = triangleBase + (4 * triangles);
        byte[] blob = new byte[(referenceBase + (references * referenceSize) + 3) / 4 * 4];
        Span<byte> b = blob;
        BinaryPrimitives.WriteUInt32LittleEndian(b, (g.WideReferences ? 0u : 0x8000_0000u) | (uint)n);
        BinaryPrimitives.WriteUInt32LittleEndian(b[4..], (uint)triangles);
        BinaryPrimitives.WriteUInt32LittleEndian(b[8..], (uint)references);
        int vertexStart = 0, triangleStart = 0;
        for (int c = 0; c < n; c++)
        {
            (List<int> vertices, List<(int A, int B, int C)> tris) = clusters[c];
            if (vertexStart >= 1 << 17 || triangleStart >= 1 << 17)
            {
                throw new InvalidOperationException("Cluster starts only have 17 bits.");
            }

            uint p = (uint)(vertices.Count - 1) | ((uint)(tris.Count - 1) << 7) | ((uint)((vertexStart >> 16) & 1) << 14) | ((uint)((triangleStart >> 16) & 1) << 15);
            uint q = (uint)(vertexStart & 0xFFFF) | ((uint)(triangleStart & 0xFFFF) << 16);
            BinaryPrimitives.WriteUInt32LittleEndian(b[(12 + (16 * c))..], p);
            BinaryPrimitives.WriteUInt32LittleEndian(b[(16 + (16 * c))..], q);
            for (int t = 0; t < tris.Count; t++)
            {
                (int x, int y, int z) = tris[t];
                uint word = (uint)x | ((uint)y << 7) | ((uint)z << 14) | ((uint)c << 21);
                BinaryPrimitives.WriteUInt32LittleEndian(b[(triangleBase + (4 * (triangleStart + t)))..], word);
            }

            for (int v = 0; v < vertices.Count; v++)
            {
                int at = referenceBase + ((vertexStart + v) * referenceSize);
                if (g.WideReferences)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(b[at..], (uint)vertices[v]);
                }
                else
                {
                    BinaryPrimitives.WriteUInt16LittleEndian(b[at..], (ushort)vertices[v]);
                }
            }

            vertexStart += vertices.Count;
            triangleStart += tris.Count;
        }

        return (blob, n, triangles, references);
    }

    /// <summary>A unit normal as the game stores it: octahedral, x in bits 0–9 and y in bits 10–19, unsigned over −1…1.</summary>
    public static uint EncodeOctahedral(Vector3 normal)
    {
        Vector3 n = normal / (MathF.Abs(normal.X) + MathF.Abs(normal.Y) + MathF.Abs(normal.Z));
        float x = n.X, y = n.Y;
        if (n.Z < 0)
        {
            (x, y) = ((1 - MathF.Abs(n.Y)) * (n.X >= 0 ? 1 : -1), (1 - MathF.Abs(n.X)) * (n.Y >= 0 ? 1 : -1));
        }

        static uint Quantize(float v) => (uint)Math.Clamp(MathF.Round((v + 1) * 511.5f), 0, 1023);
        return Quantize(x) | (Quantize(y) << 10);
    }

    public static uint Hash(string name) => Joaat.HashName(name);

    private static ulong Quantize(float value, float low, float scale) =>
        scale == 0 ? 0 : (ulong)Math.Round((value - (double)low) / scale);

    private static void WriteVector(Span<byte> target, Vector3 value)
    {
        BinaryPrimitives.WriteSingleLittleEndian(target, value.X);
        BinaryPrimitives.WriteSingleLittleEndian(target[4..], value.Y);
        BinaryPrimitives.WriteSingleLittleEndian(target[8..], value.Z);
    }
}
