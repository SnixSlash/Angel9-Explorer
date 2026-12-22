// Structure layouts follow what rpf9-explorer and PercyStar report (facts only, re-implemented
// here; neither tool's code is used). Nothing here has been checked against real files.

using System.Numerics;
using Angel9.Core.Hashing;
using Angel9.Core.Naming;
using Angel9.Formats.Resources;
using Angel9.Formats.Textures;

namespace Angel9.Formats.Models;

/// <summary>One drawable in a model resource.</summary>
/// <param name="Index">Its position in the dictionary or fragment, 0 for a lone drawable.</param>
/// <param name="Offset">System offset of the drawable.</param>
/// <param name="Lods">The levels of detail that list models, 0 = most detailed.</param>
public sealed record DrawableInfo(int Index, string Name, int Offset, IReadOnlyList<int> Lods)
{
    /// <summary>The name without its type suffix: "prop_bin.#dr" becomes "prop_bin".</summary>
    public string ShortName => Shorten(Name);

    public static string Shorten(string name)
    {
        int cut = name.IndexOf(".#", StringComparison.Ordinal);
        return cut > 0 ? name[..cut] : name;
    }
}

/// <summary>A resource holding one or more drawables: a drawable, a fragment or a drawable dictionary.</summary>
/// <remarks>
/// <para>
/// Drawable (0xB0 bytes and more): +0x08 page map (0 when inside another resource), +0x10 shader
/// group, +0x18 skeleton, +0x2C radius, +0x30/+0x40 bounds min/max, +0x50…+0x68 the four LOD
/// groups, +0xA8 name. LOD group: +0x00 model pointers, +0x08 u16 count. Model: +0x08 geometry
/// pointers, +0x10 u16 count, +0x20 u16 shader index per geometry, +0x34 render mask (bit 0:
/// main pass). Geometry: +0x08 vertex buffer (+0x08 u32 count, +0x0C u16 unit size, +0x18
/// graphics pointer, +0x40 declaration whose u32 at +0x138 holds the vertex count above bit
/// 10), +0x40 index link whose +0x00 points to the index buffer (same count, unit and pointer
/// fields).
/// </para>
/// <para>
/// Drawable dictionary: the same root as a texture dictionary (+0x20 hashes, +0x30 pointers,
/// +0x38 count), with drawables as items. Fragment: +0x18 the first drawable, +0x30 u16 how
/// many drawables sit one after another 0x110 bytes apart, +0xA8 name.
/// </para>
/// </remarks>
public sealed partial class ModelResource
{
    public const int DrawableBytes = 0xB0;
    public const int FragmentStride = 0x110;
    public const int MaxDrawables = 4096;
    public const int MaxMeshes = 4096;

    /// <summary>For <see cref="Decode"/>: find textures but leave them undecoded.</summary>
    public const long TexturesUndecoded = 0;

    private const int MaxModels = 256;
    private const int MaxGeometries = 1024;
    private const int MaxShaders = 512;
    private const int MaxParameters = 64;
    private const uint ShaderTag = 0x6D657461;
    private const uint TextureReference = 0x980;
    private const ulong EmbeddedVertexBufferMarker = 0x1601;

    /// <summary>Shader parameters that hold the colour map, most wanted first (joaat of the lower-case names).</summary>
    internal static readonly uint[] DiffuseParameters =
    [
        0xC8E8C282, // diffusetex
        0x2D14F172, // diffusetexture
        0x346394EA, // first layer (rpf9-explorer calls it lyr0diffusetex)
        0x7D4F12E2, // second layer
        0xCE7B968E, 0xD883AA9E, 0x32B9DF09, 0x3D10F3B7, 0xE5AAC4E8, 0x92EC1F6C, 0xCA020D97, 0xD36B2069, // diffusetexture_layer0…7
        0x0DF47048, // diffusetex2
        0xE4661D2C, // diffusetex3
        0xD000A889, // diffusetexture2
        0x524A2D1E, // diffusetexture3
    ];

    /// <summary>Shader parameters that hold the normal map, most wanted first (R).</summary>
    internal static readonly uint[] NormalParameters =
    [
        0x1E77BF4C, // bumptex
        0xD7C38241, // bumptexture
        0xCDD79A22, // normaltexture
        0x641631D7, // normaltex
    ];

    private ModelResource(ResourceData resource, string kind, IReadOnlyList<DrawableInfo> drawables, IReadOnlyList<string> notes)
    {
        Resource = resource;
        Kind = kind;
        Drawables = drawables;
        Notes = notes;
    }

    public ResourceData Resource { get; }

    /// <summary>"drawable", "fragment" or "drawable dictionary".</summary>
    public string Kind { get; }

    public IReadOnlyList<DrawableInfo> Drawables { get; }

    public IReadOnlyList<string> Notes { get; }

    /// <summary>Reads the resource's drawables, or returns null if it holds none.</summary>
    /// <param name="names">Names for dictionary entries that only have a hash.</param>
    public static ModelResource? TryRead(ResourceData resource, NameDictionary? names = null)
    {
        try
        {
            if (resource.System.Length < DrawableBytes || resource.U64(0) != 0)
            {
                return null;
            }

            // A dictionary first: its root looks like nothing else. Then a fragment, whose
            // first drawable sits where a drawable keeps its skeleton.
            return ReadDictionary(resource, names ?? NameDictionary.Empty) ?? ReadFragment(resource) ?? ReadDrawable(resource);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>True if a drawable header starts at <paramref name="offset"/>.</summary>
    /// <param name="embedded">Inside a dictionary or fragment: no page map, and the name may be missing.</param>
    /// <param name="allowMissingShaders">Fragment drawables may have no shader group.</param>
    internal static bool LooksLikeDrawable(ResourceData resource, long offset, bool embedded, bool allowMissingShaders = false)
    {
        if (offset < 0 || offset > resource.System.Length - DrawableBytes)
        {
            return false;
        }

        ulong pageMap = resource.U64(offset + 0x08), shaders = resource.U64(offset + 0x10), name = resource.U64(offset + 0xA8);
        if (resource.U64(offset) != 0
            || (embedded ? pageMap != 0 : !ResourceData.IsSystemPointer(pageMap))
            || !(ResourceData.IsSystemPointer(shaders) || (allowMissingShaders && shaders == 0))
            || !ResourceData.IsSystemPointer(resource.U64(offset + 0x50))
            || !(ResourceData.IsSystemPointer(name) || (embedded && name == 0)))
        {
            return false;
        }

        float radius = resource.F32(offset + 0x2C);
        if (!float.IsFinite(radius) || radius < 0 || radius >= 1e6f)
        {
            return false;
        }

        for (int axis = 0; axis < 3; axis++)
        {
            float low = resource.F32(offset + 0x30 + (axis * 4)), high = resource.F32(offset + 0x40 + (axis * 4));
            if (!float.IsFinite(low) || !float.IsFinite(high) || Math.Abs(low) >= 1e7f || Math.Abs(high) >= 1e7f || low > high)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The texture dictionaries the drawables carry in their shader groups, as one list; null if none do.</summary>
    public ITextureSource? EmbeddedTextures()
    {
        var dictionaries = new List<ITextureSource>();
        var seen = new HashSet<int>();
        foreach (DrawableInfo drawable in Drawables)
        {
            if (EmbeddedDictionary(drawable.Offset) is ({ Textures.Count: > 0 } dictionary, int offset) && seen.Add(offset))
            {
                dictionaries.Add(dictionary);
            }
        }

        return dictionaries.Count switch
        {
            0 => null,
            1 => dictionaries[0],
            _ => new TextureSet(dictionaries),
        };
    }

    /// <summary>Decodes one level of detail of one drawable, with its textures: those the resource embeds, then any <paramref name="textures"/> finds.</summary>
    /// <param name="maxTexturePixels">
    /// Textures are decoded to RGBA from the largest mip level no bigger than this. With
    /// <see cref="TexturesUndecoded"/> they are only found: materials then carry where each
    /// texture is stored, for renderers that upload the stored format, and
    /// <see cref="Model.WithImages"/> decodes them later if needed.
    /// </param>
    /// <param name="textures">Other texture dictionaries and pools to look in, if any.</param>
    /// <exception cref="InvalidDataException">The level has no geometry that can be read.</exception>
    public Model Decode(DrawableInfo drawable, int lod, NameDictionary names, TilingRules rules, long maxTexturePixels, ITextureLookup? textures = null)
    {
        ResourceData r = Resource;
        int d = drawable.Offset;
        int[] models = LodModels(r, d, lod);
        if (models.Length == 0)
        {
            throw new InvalidDataException($"{drawable.Name} has no models at LOD {lod}.");
        }

        var notes = new List<string>();
        List<ModelMaterial> materials = ReadMaterials(d, names, rules, maxTexturePixels, textures, notes);
        Skeleton? skeleton = Skeleton.TryRead(r, d);

        // Every geometry the models list. A geometry can be listed by several models, and
        // models drawn only in other passes (shadows, proxies) are left out when there are
        // main-pass ones (PercyStar's reading of the render mask).
        var listed = new List<Listed>();
        var problems = new List<string>();
        for (int m = 0; m < models.Length; m++)
        {
            try
            {
                ListGeometries(models[m], m, materials.Count, listed, problems);
            }
            catch (InvalidDataException ex)
            {
                problems.Add($"model {m}: {ex.Message}");
            }
        }

        bool anyMain = listed.Any(entry => entry.Main);
        var mainKeys = listed.Where(entry => entry.Main).Select(entry => entry.Key).ToHashSet();
        var seen = new HashSet<(long, long)>();
        var meshes = new List<ModelMesh>();
        int otherPasses = 0, dropped = 0, degenerate = 0, mismatched = 0, outside = 0, withNotes = 0, unbound = 0;
        float furthest = 0;
        long vertexTotal = 0, triangleTotal = 0;
        string? firstNote = null;
        (Vector3 min, Vector3 max) = (ReadVector(d + 0x30), ReadVector(d + 0x40));
        foreach (Listed entry in listed)
        {
            if (anyMain && !entry.Main)
            {
                otherPasses += mainKeys.Contains(entry.Key) ? 0 : 1;
                continue;
            }

            if (!seen.Add(entry.Key))
            {
                continue;
            }

            if (meshes.Count >= MaxMeshes || vertexTotal >= GeometryDecoder.MaxVertices || triangleTotal >= GeometryDecoder.MaxTriangles)
            {
                problems.Add($"stopped after {meshes.Count:N0} meshes, {vertexTotal:N0} vertices and {triangleTotal:N0} triangles");
                break;
            }

            try
            {
                (ModelMesh mesh, MeshletStats stats, string? note) = DecodeGeometry(entry, skeleton, ref unbound);
                if (mesh.TriangleCount == 0)
                {
                    problems.Add($"{mesh.Name} has no drawable triangles");
                    continue;
                }

                meshes.Add(mesh);
                vertexTotal += mesh.Positions.Length;
                triangleTotal += mesh.TriangleCount;
                dropped += stats.Dropped;
                degenerate += stats.Degenerate;
                mismatched += stats.CountMismatches;
                float beyond = Outside(mesh, min, max);
                outside += beyond > 0 ? 1 : 0;
                furthest = Math.Max(furthest, beyond);
                if (note is not null)
                {
                    withNotes++;
                    firstNote ??= $"{mesh.Name}: {note}";
                }
            }
            catch (InvalidDataException ex)
            {
                problems.Add($"{entry.Name}: {ex.Message}");
            }
        }

        if (meshes.Count == 0)
        {
            throw new InvalidDataException(problems.Count == 0
                ? $"{drawable.Name} has no geometry at LOD {lod}."
                : $"No geometry at LOD {lod} could be read. {Sentence(problems[0])}");
        }

        if (problems.Count > 0)
        {
            notes.Add($"{problems.Count} geometries were left out. First: {Sentence(problems[0])}");
        }

        if (otherPasses > 0)
        {
            notes.Add($"{otherPasses} geometries used only outside the main pass (shadow or proxy, as reported) are left out.");
        }

        if (dropped > 0)
        {
            notes.Add($"{dropped:N0} triangles point outside their vertices and are left out.");
        }

        if (degenerate > 0)
        {
            notes.Add($"{degenerate:N0} triangles with a repeated corner are left out.");
        }

        if (mismatched > 0)
        {
            notes.Add($"{mismatched:N0} meshlet clusters give a triangle count that disagrees with where the next cluster starts.");
        }

        if (outside > 0)
        {
            notes.Add($"{outside} of {meshes.Count} meshes reach outside the bounds the drawable states, by up to {furthest:P0} of its size"
                + (furthest > 0.25f ? "; their positions may be decoded wrongly." : "."));
        }

        if (withNotes > 0)
        {
            notes.Add(withNotes == 1 ? Sentence(firstNote!) : $"{withNotes} meshes have notes. First: {Sentence(firstNote!)}");
        }

        if (unbound > 0)
        {
            notes.Add($"{unbound} meshes follow bones but name no palette and the drawable has no skeleton, so they are shown as stored.");
        }

        return new Model(drawable.Name, meshes, materials, notes, skeleton);
    }

    /// <summary>The skeleton a drawable carries, or null.</summary>
    public Skeleton? SkeletonOf(DrawableInfo drawable) => Skeleton.TryRead(Resource, drawable.Offset);

    private static string Sentence(string text) => text.EndsWith('.') ? text : text + ".";

    private static ModelResource? ReadDictionary(ResourceData r, NameDictionary names)
    {
        int count = r.U16(0x38);
        if (count is < 1 or > MaxDrawables || r.U16(0x28) != count || r.U16(0x3A) < count
            || !ResourceData.IsSystemPointer(r.U64(0x20)) || !ResourceData.IsSystemPointer(r.U64(0x30)))
        {
            return null;
        }

        int hashes = r.Pointer(0x20, count * 4);
        int values = r.Pointer(0x30, count * 8);
        if (!IsDrawableAt(r, r.U64(values), embedded: true))
        {
            return null; // a texture dictionary, or something else with the same root
        }

        var drawables = new List<DrawableInfo>(count);
        for (int i = 0; i < count; i++)
        {
            ulong pointer = r.U64(values + (i * 8));
            if (!IsDrawableAt(r, pointer, embedded: true))
            {
                continue;
            }

            int offset = (int)(pointer - ResourceData.SystemBase);
            uint hash = r.U32(hashes + (i * 4));
            drawables.Add(new DrawableInfo(i, Name(r, offset) ?? names.Find(hash) ?? $"0x{hash:X8}", offset, Lods(r, offset)));
        }

        List<string> notes = drawables.Count < count ? [$"{count - drawables.Count} of its {count} entries do not look like drawables and are left out."] : [];
        return new ModelResource(r, "drawable dictionary", drawables, notes);
    }

    private static ModelResource? ReadFragment(ResourceData r)
    {
        int slots = r.U16(0x30);
        if (!ResourceData.IsSystemPointer(r.U64(0x08)) || !ResourceData.IsSystemPointer(r.U64(0x18)) || !ResourceData.IsSystemPointer(r.U64(0xA8))
            || !NullOrPointer(r.U64(0x10)) || !NullOrPointer(r.U64(0x20)) || !NullOrPointer(r.U64(0x28))
            || slots is < 1 or > MaxDrawables || r.U16(0x32) > MaxDrawables || r.U16(0x34) > r.U16(0x36) || r.U16(0x36) > MaxDrawables)
        {
            return null;
        }

        long first = (long)(r.U64(0x18) - ResourceData.SystemBase);
        string name = Name(r, 0) ?? "fragment";
        var drawables = new List<DrawableInfo>();
        for (int i = 0; i < slots; i++)
        {
            long offset = first + ((long)i * FragmentStride);
            if (offset > r.System.Length - DrawableBytes)
            {
                break;
            }

            // Some fragments leave the first slot empty and keep their drawable in the second.
            if (LooksLikeDrawable(r, offset, embedded: true, allowMissingShaders: true))
            {
                drawables.Add(new DrawableInfo(i, drawables.Count == 0 ? name : $"{name} [{i}]", (int)offset, Lods(r, (int)offset)));
            }
        }

        if (drawables.Count == 0)
        {
            return null;
        }

        List<string> notes = slots > drawables.Count && !(slots == 2 && drawables.Count == 1)
            ? [$"{slots - drawables.Count} of its {slots} drawable slots are empty or unreadable."]
            : [];
        return new ModelResource(r, "fragment", drawables, notes);
    }

    private static ModelResource? ReadDrawable(ResourceData r) =>
        LooksLikeDrawable(r, 0, embedded: false)
            ? new ModelResource(r, "drawable", [new DrawableInfo(0, Name(r, 0) ?? "drawable", 0, Lods(r, 0))], [])
            : null;

    private static bool NullOrPointer(ulong value) => value == 0 || ResourceData.IsSystemPointer(value);

    private static bool IsDrawableAt(ResourceData r, ulong pointer, bool embedded) =>
        ResourceData.IsSystemPointer(pointer) && LooksLikeDrawable(r, (long)(pointer - ResourceData.SystemBase), embedded);

    private static string? Name(ResourceData r, int drawable)
    {
        ulong pointer = r.U64(drawable + 0xA8);
        if (!ResourceData.IsSystemPointer(pointer))
        {
            return null;
        }

        try
        {
            return r.CString(r.SystemOffset(pointer), 256);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private static int[] Lods(ResourceData r, int drawable)
    {
        var lods = new List<int>(4);
        for (int lod = 0; lod < 4; lod++)
        {
            try
            {
                if (LodModels(r, drawable, lod).Length > 0)
                {
                    lods.Add(lod);
                }
            }
            catch (InvalidDataException)
            {
                // An unreadable level is simply not offered.
            }
        }

        return [.. lods];
    }

    private static int[] LodModels(ResourceData r, int drawable, int lod)
    {
        if (lod is < 0 or > 3)
        {
            return [];
        }

        ulong pointer = r.U64(drawable + 0x50 + (lod * 8));
        if (pointer == 0)
        {
            return [];
        }

        int group = r.SystemOffset(pointer, 16);
        int count = r.U16(group + 8);
        if (count is < 1 or > MaxModels)
        {
            throw new InvalidDataException($"LOD {lod} lists {count} models.");
        }

        int array = r.Pointer(group, count * 8);
        var models = new int[count];
        for (int i = 0; i < count; i++)
        {
            models[i] = r.Pointer(array + (i * 8), 0x38);
        }

        return models;
    }

    /// <summary>A geometry as a model lists it, with where its buffers are.</summary>
    /// <param name="Palette">The model's bone palette (bone name hashes); null if the model points to none.</param>
    /// <param name="PaletteCount">How many palette entries the model counts: with no palette, the first bones of the drawable's skeleton.</param>
    private sealed record Listed(string Name, int Material, bool Main, long Vertices, long VertexBytes, int? DeclaredVertices, long Indices, long IndexBytes, uint[]? Palette = null, int PaletteCount = 0)
    {
        public (long, long) Key => (Vertices, Indices);
    }

    private void ListGeometries(int model, int modelIndex, int materialCount, List<Listed> listed, List<string> problems)
    {
        ResourceData r = Resource;
        int count = r.U16(model + 0x10);
        if (count is < 1 or > MaxGeometries)
        {
            problems.Add($"model {modelIndex} lists {count} geometries");
            return;
        }

        int array = r.Pointer(model + 0x08, count * 8);
        bool main = (r.U8(model + 0x34) & 1) != 0;

        // Bone palette: +0x14 u16 count, +0x28 the bones' name hashes in ascending order.
        // Weapons point to none, and vehicles to a bit set of the bones they use (+0x14 is then
        // the skeleton's bone count): their indices count the drawable's own bones.
        int paletteCount = r.U16(model + 0x14);
        uint[]? palette = null;
        ulong palettePointer = r.U64(model + 0x28);
        if (paletteCount > 0 && ResourceData.IsSystemPointer(palettePointer))
        {
            int at = r.SystemOffset(palettePointer);
            int readable = Math.Min(paletteCount, (r.System.Length - at) / 4);
            palette = new uint[readable];
            for (int k = 0; k < readable; k++)
            {
                palette[k] = r.U32(at + (k * 4));
                if (k > 0 && palette[k] <= palette[k - 1])
                {
                    palette = null; // a bit set, not names
                    break;
                }
            }

            if (palette is not null && readable < paletteCount)
            {
                palette = null;
            }
        }

        // One shader per geometry; without the list, PercyStar pairs them by position.
        int[] shaders = [.. Enumerable.Range(0, count)];
        ulong shaderList = r.U64(model + 0x20);
        if (ResourceData.IsSystemPointer(shaderList))
        {
            int at = r.SystemOffset(shaderList, count * 2);
            shaders = [.. Enumerable.Range(0, count).Select(g => (int)r.U16(at + (g * 2)))];
            if (shaders.Any(s => s >= materialCount))
            {
                problems.Add($"model {modelIndex} names shaders past the {materialCount} there are, so its meshes have none");
                Array.Fill(shaders, -1);
            }
        }

        for (int g = 0; g < count; g++)
        {
            string name = $"m{modelIndex}_g{g}";
            try
            {
                int geometry = r.Pointer(array + (g * 8), 0x48);
                int vertexBuffer = VertexBufferOf(geometry);
                int? declared = null;
                if (ResourceData.IsSystemPointer(r.U64(vertexBuffer + 0x40)))
                {
                    int declaration = r.Pointer(vertexBuffer + 0x40, 0x13C);
                    uint flags = r.U32(declaration + 0x138);
                    if ((flags & 1) != 0 && flags >> 10 is >= 1 and <= GeometryDecoder.MaxVertices)
                    {
                        declared = (int)(flags >> 10);
                    }
                }

                int indexBuffer = r.Pointer(r.Pointer(geometry + 0x40, 8), 0x20);
                listed.Add(new Listed(
                    name,
                    shaders[g] < materialCount ? shaders[g] : -1,
                    main,
                    r.GraphicsOffset(r.U64(vertexBuffer + 0x18)),
                    (long)r.U32(vertexBuffer + 0x08) * r.U16(vertexBuffer + 0x0C),
                    declared,
                    r.GraphicsOffset(r.U64(indexBuffer + 0x18)),
                    (long)r.U32(indexBuffer + 0x08) * r.U16(indexBuffer + 0x0C),
                    palette,
                    paletteCount));
            }
            catch (InvalidDataException ex)
            {
                problems.Add($"{name}: {ex.Message}");
            }
        }
    }

    /// <summary>The vertex buffer a geometry points to at +0x08; PercyStar reads the same fields inside the geometry at +0x50.</summary>
    private int VertexBufferOf(int geometry)
    {
        ResourceData r = Resource;
        if (ResourceData.IsSystemPointer(r.U64(geometry + 0x08)))
        {
            return r.Pointer(geometry + 0x08, 0x48);
        }

        if (geometry <= r.System.Length - 0xA0 && r.U64(geometry + 0x60) == EmbeddedVertexBufferMarker)
        {
            return geometry + 0x50;
        }

        throw new InvalidDataException("It has no vertex buffer.");
    }

    /// <param name="unbound">Counts meshes with blend indices that no palette or skeleton explains.</param>
    private (ModelMesh Mesh, MeshletStats Stats, string? Note) DecodeGeometry(Listed entry, Skeleton? skeleton, ref int unbound)
    {
        VertexStreams vertices = GeometryDecoder.DecodeVertices(Graphics(entry.Vertices, entry.VertexBytes), entry.DeclaredVertices);
        int[] indices = GeometryDecoder.DecodeMeshlets(Graphics(entry.Indices, entry.IndexBytes), vertices.Positions.Length, out MeshletStats stats);

        // Keep only the vertices the triangles use: a stream's tail can be padding.
        int[] remap = new int[vertices.Positions.Length];
        Array.Fill(remap, -1);
        int used = 0;
        foreach (int index in indices)
        {
            if (remap[index] < 0)
            {
                remap[index] = 0;
                used++;
            }
        }

        int next = 0;
        for (int i = 0; i < remap.Length; i++)
        {
            if (remap[i] >= 0)
            {
                remap[i] = next++;
            }
        }

        T[]? Keep<T>(T[]? values)
        {
            if (values is null)
            {
                return null;
            }

            var kept = new T[used];
            for (int i = 0; i < values.Length; i++)
            {
                if (remap[i] >= 0)
                {
                    kept[remap[i]] = values[i];
                }
            }

            return kept;
        }

        for (int i = 0; i < indices.Length; i++)
        {
            indices[i] = remap[indices[i]];
        }

        MeshSkin? skin = null;
        if (vertices is { Joints: { } joints, Weights: { } weights })
        {
            // Without a palette, indices count the drawable's own bones.
            uint[]? palette = entry.Palette
                ?? (skeleton is { } own ? [.. own.Bones.Take(entry.PaletteCount > 0 ? Math.Min(entry.PaletteCount, own.Count) : own.Count).Select(b => b.Hash)] : null);
            if (palette is { Length: > 0 })
            {
                // An index past the palette has no bone: its weight goes to the others.
                for (int i = 0; i < joints.Length; i++)
                {
                    if (joints[i] >= palette.Length)
                    {
                        joints[i] = 0;
                        weights[i] = 0;
                    }
                }

                skin = new MeshSkin(joints, weights, vertices.Influences, palette).Keep(remap, used);
            }
            else
            {
                unbound++;
            }
        }

        var mesh = new ModelMesh(entry.Name, Keep(vertices.Positions)!, indices, Keep(vertices.Normals), Keep(vertices.TexCoords), entry.Material, Keep(vertices.Colors), skin);
        return (mesh, stats, vertices.Note);
    }

    /// <summary>A slice of the graphics part; a length that runs past the end is cut short.</summary>
    private ReadOnlySpan<byte> Graphics(long start, long length)
    {
        ReadOnlySpan<byte> graphics = Resource.Graphics.Span;
        if (start < 0 || start >= graphics.Length)
        {
            throw new InvalidDataException($"Its data at graphics offset 0x{start:X} lies past the {graphics.Length:N0}-byte graphics part.");
        }

        long rest = graphics.Length - start;
        return graphics.Slice((int)start, (int)(length <= 0 ? rest : Math.Min(length, rest)));
    }

    private Vector3 ReadVector(long offset) => new(Resource.F32(offset), Resource.F32(offset + 4), Resource.F32(offset + 8));

    /// <summary>
    /// How far the mesh reaches outside the drawable's stated bounds, as a share of the
    /// drawable's largest side; 0 when within 1% (or no bounds are stated).
    /// </summary>
    private static float Outside(ModelMesh mesh, Vector3 min, Vector3 max)
    {
        Vector3 size = max - min;
        float largest = Math.Max(size.X, Math.Max(size.Y, size.Z));
        if (largest <= 0)
        {
            return 0; // no bounds stated
        }

        float furthest = 0;
        foreach (Vector3 p in mesh.Positions)
        {
            Vector3 beyond = Vector3.Max(min - p, p - max);
            furthest = Math.Max(furthest, Math.Max(beyond.X, Math.Max(beyond.Y, beyond.Z)));
        }

        return furthest > 0.01f + (0.01f * largest) ? furthest / largest : 0;
    }

    private (TextureDictionary? Dictionary, int Offset) EmbeddedDictionary(int drawable)
    {
        try
        {
            ulong group = Resource.U64(drawable + 0x10);
            if (!ResourceData.IsSystemPointer(group))
            {
                return (null, 0);
            }

            ulong pointer = Resource.U64(Resource.SystemOffset(group, 0x20) + 0x08);
            if (!ResourceData.IsSystemPointer(pointer))
            {
                return (null, 0);
            }

            int offset = Resource.SystemOffset(pointer, 0x40);
            return (TextureDictionary.TryRead(Resource, offset), offset);
        }
        catch (InvalidDataException)
        {
            return (null, 0);
        }
    }

    /// <summary>
    /// Shader group: +0x08 embedded texture dictionary, +0x10 shader pointers, +0x18 u16 count.
    /// Shader: +0x00 name hash, +0x04 the tag "atem", +0x10 texture slots, +0x20 parameter table
    /// (+1 u8 texture count, +4 u8 parameter count, then 8 bytes each from +8: u32 name hash, u32
    /// value; a value with the low two bits clear names texture slot value / 4).
    /// </summary>
    private List<ModelMaterial> ReadMaterials(int drawable, NameDictionary names, TilingRules rules, long maxTexturePixels, ITextureLookup? outside, List<string> notes)
    {
        ResourceData r = Resource;
        ulong pointer = r.U64(drawable + 0x10);
        if (!ResourceData.IsSystemPointer(pointer))
        {
            return [];
        }

        int group;
        int count;
        int array;
        try
        {
            group = r.SystemOffset(pointer, 0x20);
            count = r.U16(group + 0x18);
            if (count is < 1 or > MaxShaders)
            {
                notes.Add($"The shader group lists {count} shaders, so meshes have no materials.");
                return [];
            }

            array = r.Pointer(group + 0x10, count * 8);
        }
        catch (InvalidDataException ex)
        {
            notes.Add($"The shader group cannot be read, so meshes have no materials: {ex.Message}");
            return [];
        }

        var materials = new List<ModelMaterial>(count);
        int untagged = 0, unreadable = 0;
        for (int i = 0; i < count; i++)
        {
            try
            {
                int shader = r.Pointer(array + (i * 8), 0x40);
                untagged += r.U32(shader + 4) == ShaderTag ? 0 : 1;
                materials.Add(ReadShader(shader, names));
            }
            catch (InvalidDataException)
            {
                unreadable++;
                materials.Add(new ModelMaterial($"shader_{i}"));
            }
        }

        if (unreadable > 0)
        {
            notes.Add($"{unreadable} of {count} shaders could not be read.");
        }

        if (untagged > 0)
        {
            notes.Add($"{untagged} of {count} shaders lack the usual 0x{ShaderTag:X8} tag; they may be read wrongly.");
        }

        ResolveTextures(materials, EmbeddedDictionary(drawable).Dictionary, outside, rules, maxTexturePixels, notes);
        return materials;
    }

    private ModelMaterial ReadShader(int shader, NameDictionary names)
    {
        ResourceData r = Resource;
        uint hash = r.U32(shader);
        string name = names.Find(hash) ?? $"0x{hash:X8}";
        var bucket = (RenderBucket)(r.U8(shader + 0x39) & 0x0F);
        ulong slots = r.U64(shader + 0x10), table = r.U64(shader + 0x20);
        if (!ResourceData.IsSystemPointer(slots) || !ResourceData.IsSystemPointer(table))
        {
            return new ModelMaterial(name, Bucket: bucket);
        }

        int parameters = r.SystemOffset(table, 8);
        int textures = r.U8(parameters + 1);
        int listed = r.U8(parameters + 4);
        int count = Math.Min(MaxParameters, listed > 0 ? listed : textures);
        r.SystemOffset(table, 8 + (count * 8));
        int slotArray = r.SystemOffset(slots, Math.Max(1, textures) * 8);

        TextureRef? diffuse = null, normal = null;
        int diffuseRank = int.MaxValue, normalRank = int.MaxValue;
        for (int k = 0; k < count; k++)
        {
            uint parameter = r.U32(parameters + 8 + (k * 8)), value = r.U32(parameters + 12 + (k * 8));
            int slot = (int)((value >> 2) & 0xFF);
            if ((value & 3) != 0 || slot >= textures)
            {
                continue; // not a texture parameter
            }

            int colour = Array.IndexOf(DiffuseParameters, parameter), bump = Array.IndexOf(NormalParameters, parameter);
            if (colour >= 0 && colour < diffuseRank && TextureRefAt(r.U64(slotArray + (slot * 8)), names) is { } diffuseRef)
            {
                diffuse = diffuseRef;
                diffuseRank = colour;
            }
            else if (bump >= 0 && bump < normalRank && TextureRefAt(r.U64(slotArray + (slot * 8)), names) is { } normalRef)
            {
                normal = normalRef;
                normalRank = bump;
            }
        }

        return new ModelMaterial(name, diffuse, Normal: normal, Bucket: bucket);
    }

    /// <summary>
    /// A texture slot: the u32 at +0x10 is 0x980 and +0x30 points to a descriptor holding the
    /// 64-bit asset key at +8, with the 32-bit name hash 8 bytes before it, or to eight zero
    /// bytes and a name.
    /// </summary>
    private TextureRef? TextureRefAt(ulong pointer, NameDictionary names)
    {
        ResourceData r = Resource;
        if (!ResourceData.IsSystemPointer(pointer))
        {
            return null;
        }

        int record = r.SystemOffset(pointer, 0x38);
        if (r.U32(record + 0x10) != TextureReference)
        {
            return null;
        }

        int descriptor = r.Pointer(record + 0x30, 16);
        if (r.U64(descriptor) == 0)
        {
            string text = r.CString(descriptor + 8, 256);
            return new TextureRef(text, Joaat.HashName(text), Murmur3.AssetKey(text));
        }

        ulong key = r.U64(descriptor + 8);
        uint? hash = descriptor >= 16 && r.U32(descriptor - 16) == 6 && r.U32(descriptor - 8) != 0 ? r.U32(descriptor - 8) : null;
        string? name = (key != 0 ? names.Find(key) : null) ?? (hash is { } h ? names.Find(h) : null);
        return new TextureRef(name, hash, key == 0 ? null : key);
    }

    /// <summary>
    /// Finds and decodes each material's colour and normal map: first in the dictionary the
    /// drawable embeds, then in <paramref name="outside"/> (other dictionaries and pools).
    /// </summary>
    private static void ResolveTextures(List<ModelMaterial> materials, TextureDictionary? embedded, ITextureLookup? outside, TilingRules rules, long maxPixels, List<string> notes)
    {
        SourceTextureLookup? inside = embedded is null ? null : new SourceTextureLookup(embedded, "this resource");
        var decoded = new Dictionary<(ITextureSource, int), ModelImage?>();
        var broken = new HashSet<(ITextureSource, int)>();
        var origins = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        int colours = 0, coloursMissing = 0, normals = 0, normalsMissing = 0, failed = 0;
        string? failure = null;
        for (int m = 0; m < materials.Count; m++)
        {
            ModelMaterial material = materials[m];
            (TextureRef? diffuse, ModelImage? image, StoredTexture? diffuseTexture) = Resolve(material.Diffuse, colour: true);
            (TextureRef? normal, ModelImage? normalImage, StoredTexture? normalTexture) = Resolve(material.Normal, colour: false);
            materials[m] = material with
            {
                Diffuse = diffuse, Image = image, Normal = normal, NormalImage = normalImage, DiffuseTexture = diffuseTexture, NormalTexture = normalTexture,
            };
        }

        if (origins.Count > 0)
        {
            notes.Add($"Textures came from {string.Join(", ", origins.Take(3))}{(origins.Count > 3 ? $" and {origins.Count - 3} more" : string.Empty)}.");
        }

        if (coloursMissing > 0)
        {
            notes.Add($"{coloursMissing} of {colours} colour textures were not found in this resource"
                + (outside is null ? string.Empty : " or the other texture sources")
                + ", so those meshes are drawn plain. Open the archives or .ttpf pools that hold them.");
        }

        if (normalsMissing > 0)
        {
            notes.Add($"{normalsMissing} of {normals} normal maps were not found.");
        }

        if (failed > 0)
        {
            notes.Add($"{failed} textures could not be decoded. First: {Sentence(failure!)}");
        }

        (TextureRef?, ModelImage?, StoredTexture?) Resolve(TextureRef? reference, bool colour)
        {
            if (reference is null)
            {
                return (null, null, null);
            }

            colours += colour ? 1 : 0;
            normals += colour ? 0 : 1;
            TextureHit? hit = inside?.Find(reference) ?? outside?.Find(reference);
            if (hit is null)
            {
                coloursMissing += colour ? 1 : 0;
                normalsMissing += colour ? 0 : 1;
                return (reference, null, null);
            }

            if (!ReferenceEquals(hit.Source, embedded))
            {
                origins.Add(hit.Origin);
            }

            TextureInfo texture = hit.Texture;
            (ITextureSource, int) key = (hit.Source, texture.Index);
            if (!decoded.TryGetValue(key, out ModelImage? image) && !broken.Contains(key))
            {
                try
                {
                    if (maxPixels <= TexturesUndecoded)
                    {
                        // Found only: whoever draws it decodes or uploads it. Say now if that cannot work.
                        if (texture.Problem is { } problem)
                        {
                            throw new NotSupportedException(problem);
                        }

                        if (!texture.Format.CanDecode)
                        {
                            throw new NotSupportedException($"{texture.Format.Name} textures cannot be decoded yet.");
                        }
                    }
                    else
                    {
                        int mip = TextureExport.PreviewMip(texture, maxPixels);
                        image = new ModelImage(
                            TextureExport.DecodeRgba(hit.Source, texture, mip, rules),
                            TextureExport.LevelWidth(texture, mip),
                            TextureExport.LevelHeight(texture, mip));
                    }

                    decoded[key] = image;
                }
                catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or IOException or ObjectDisposedException)
                {
                    failed++;
                    failure ??= $"{texture.Name}: {ex.Message}";
                    broken.Add(key);
                }
            }

            StoredTexture? stored = broken.Contains(key) ? null : new StoredTexture(hit.Source, texture, rules);
            string? name = reference.Name ?? (PlaceholderNames.IsPlaceholder(texture.Name) ? null : texture.Name);
            return (reference with { Name = name }, image, stored);
        }
    }
}
