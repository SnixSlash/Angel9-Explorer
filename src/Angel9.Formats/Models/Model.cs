using System.Numerics;
using Angel9.Formats.Textures;

namespace Angel9.Formats.Models;

/// <summary>A texture a material uses, by whatever the model stores: a name, a name hash or an asset key.</summary>
public sealed record TextureRef(string? Name, uint? NameHash = null, ulong? AssetKey = null)
{
    public override string ToString() => Name ?? (AssetKey is { } key ? $"0x{key:X16}" : NameHash is { } hash ? $"0x{hash:X8}" : "?");
}

/// <summary>A texture as stored in its dictionary or pool, for renderers that upload the stored format (BC1–BC7) as it is.</summary>
public sealed record StoredTexture(ITextureSource Source, TextureInfo Texture, TilingRules Rules)
{
    /// <summary>Decodes the largest level of at most <paramref name="maxPixels"/> pixels to RGBA.</summary>
    public ModelImage Decode(long maxPixels)
    {
        int mip = TextureExport.PreviewMip(Texture, maxPixels);
        return new ModelImage(TextureExport.DecodeRgba(Source, Texture, mip, Rules), TextureExport.LevelWidth(Texture, mip), TextureExport.LevelHeight(Texture, mip));
    }
}

/// <summary>What a mesh is drawn with: a colour map and a normal map.</summary>
/// <param name="Image">The colour map decoded to RGBA, once it has been found (and if it was decoded).</param>
/// <param name="NormalImage">
/// The normal map decoded to RGBA, as stored: tangent-space X, Y, Z in red, green, blue, Y
/// following the texture's v (DirectX style, which is what other tools assume).
/// </param>
/// <param name="DiffuseTexture">Where the colour map is stored, once it has been found.</param>
/// <param name="NormalTexture">Where the normal map is stored, once it has been found.</param>
/// <param name="Bucket">The shader's render bucket: whether the colour map's alpha cuts holes, blends, or means nothing.</param>
/// <param name="Color">A plain colour (sRGB RGBA 0…1) for data shown without textures, such as collision surfaces; exporters write it as the material's colour.</param>
public sealed record ModelMaterial(string Name, TextureRef? Diffuse = null, ModelImage? Image = null, TextureRef? Normal = null, ModelImage? NormalImage = null, StoredTexture? DiffuseTexture = null, StoredTexture? NormalTexture = null, RenderBucket Bucket = RenderBucket.Opaque, Vector4? Color = null)
{
    /// <summary>The colour map was found, whether or not it has been decoded.</summary>
    public bool HasDiffuse => Image is not null || DiffuseTexture is not null;

    /// <summary>The normal map was found, whether or not it has been decoded.</summary>
    public bool HasNormal => NormalImage is not null || NormalTexture is not null;
}

/// <summary>
/// Which pass a shader draws in: the low four bits of the byte at +0x39 of a shader (vice-lens,
/// MIT, reports it; checked on the full install, see docs/format-notes.md). Only cut-out
/// shaders use the colour map's alpha as coverage: opaque ones keep other data there.
/// </summary>
public enum RenderBucket : byte
{
    Opaque = 0,

    /// <summary>Blended: glass and other see-through surfaces.</summary>
    Alpha = 1,

    /// <summary>Laid onto another surface: dirt, signs, markings.</summary>
    Decal = 2,

    /// <summary>Alpha-tested: leaves, fences, grilles.</summary>
    Cutout = 3,

    Water = 6,
}

/// <summary>An RGBA image, 8 bits per channel, straight alpha.</summary>
public sealed record ModelImage(byte[] Rgba, int Width, int Height);

/// <summary>
/// How a mesh's vertices follow bones: up to eight influences per vertex, each a palette entry
/// and a weight. The palette names bones by the joaat hash of their lower-case names, so a mesh
/// can be bound to any skeleton that has those bones (a character's clothes to its body).
/// </summary>
public sealed class MeshSkin
{
    public MeshSkin(ushort[] joints, byte[] weights, int influences, uint[] palette)
    {
        if (influences is < 1 or > 8 || joints.Length != weights.Length || joints.Length % influences != 0)
        {
            throw new ArgumentException("Joints and weights must have the same number of influences per vertex.", nameof(joints));
        }

        Joints = joints;
        Weights = weights;
        Influences = influences;
        Palette = palette;
    }

    /// <summary>Palette entries, <see cref="Influences"/> per vertex.</summary>
    public ushort[] Joints { get; }

    /// <summary>0–255, <see cref="Influences"/> per vertex; a vertex's weights sum to about 255.</summary>
    public byte[] Weights { get; }

    public int Influences { get; }

    /// <summary>Bone name hashes (joaat of the lower-case name).</summary>
    public uint[] Palette { get; }

    public int VertexCount => Joints.Length / Influences;

    /// <summary>Each palette entry's bone in <paramref name="skeleton"/>, or -1 where it has no such bone.</summary>
    public int[] Bind(Skeleton skeleton) => [.. Palette.Select(skeleton.IndexOf)];

    /// <summary>
    /// Each palette entry's bone in <paramref name="skeleton"/>; an entry it has no bone for
    /// follows the bone nearest (at rest) to the middle of the vertices it weights, among those
    /// the mesh is skinned to, so clothes whose helper bones no skeleton has still move with the body.
    /// </summary>
    /// <param name="positions">The mesh's vertices, at rest.</param>
    /// <param name="guessed">How many entries were placed that way.</param>
    public int[] Bind(Skeleton skeleton, ReadOnlySpan<Vector3> positions, out int guessed)
    {
        int[] map = Bind(skeleton);
        guessed = 0;
        if (!map.Contains(-1) || skeleton.Count == 0)
        {
            return map;
        }

        var sums = new Vector3[map.Length];
        var weights = new float[map.Length];
        for (int v = 0; v < Math.Min(VertexCount, positions.Length); v++)
        {
            for (int k = 0; k < Influences; k++)
            {
                int joint = Joints[(v * Influences) + k];
                byte weight = Weights[(v * Influences) + k];
                if (joint < map.Length && map[joint] < 0 && weight > 0)
                {
                    sums[joint] += positions[v] * weight;
                    weights[joint] += weight;
                }
            }
        }

        // Only bones the mesh is skinned to are taken: helper and IK bones, which clips move
        // freely, would tear the mesh.
        int[] skinned = [.. map.Where(b => b >= 0).Distinct()];
        IEnumerable<int> candidates = skinned.Length > 0 ? skinned : Enumerable.Range(0, skeleton.Count);
        for (int j = 0; j < map.Length; j++)
        {
            if (map[j] >= 0 || weights[j] <= 0)
            {
                continue;
            }

            Vector3 middle = sums[j] / weights[j];
            int nearest = 0;
            float best = float.MaxValue;
            foreach (int b in candidates)
            {
                float distance = Vector3.DistanceSquared(skeleton.BindMatrices[b].Translation, middle);
                if (distance < best)
                {
                    (best, nearest) = (distance, b);
                }
            }

            map[j] = nearest;
            guessed++;
        }

        return map;
    }

    /// <summary>The same skin for a subset of the vertices: <paramref name="remap"/> gives each vertex's new index, or -1 to drop it.</summary>
    internal MeshSkin Keep(int[] remap, int kept)
    {
        var joints = new ushort[kept * Influences];
        var weights = new byte[kept * Influences];
        for (int i = 0; i < remap.Length; i++)
        {
            if (remap[i] >= 0)
            {
                Array.Copy(Joints, i * Influences, joints, remap[i] * Influences, Influences);
                Array.Copy(Weights, i * Influences, weights, remap[i] * Influences, Influences);
            }
        }

        return new MeshSkin(joints, weights, Influences, Palette);
    }
}

/// <summary>
/// One piece of geometry: triangles over a vertex list. Coordinates are as stored (the game
/// is reported to be Z-up); exporters convert. Texture coordinates have v pointing down.
/// </summary>
public sealed class ModelMesh
{
    public ModelMesh(string name, Vector3[] positions, int[] indices, Vector3[]? normals = null, Vector2[]? texCoords = null, int material = 0, uint[]? colors = null, MeshSkin? skin = null)
    {
        if (skin is not null && skin.VertexCount != positions.Length)
        {
            throw new ArgumentException("The skin must have influences for every vertex.", nameof(skin));
        }

        if (indices.Length % 3 != 0)
        {
            throw new ArgumentException("Indices must come in threes.", nameof(indices));
        }

        foreach (int index in indices)
        {
            if ((uint)index >= positions.Length)
            {
                throw new ArgumentException($"Index {index} is outside the {positions.Length} vertices.", nameof(indices));
            }
        }

        if (normals is not null && normals.Length != positions.Length)
        {
            throw new ArgumentException("There must be one normal per vertex.", nameof(normals));
        }

        if (texCoords is not null && texCoords.Length != positions.Length)
        {
            throw new ArgumentException("There must be one texture coordinate per vertex.", nameof(texCoords));
        }

        if (colors is not null && colors.Length != positions.Length)
        {
            throw new ArgumentException("There must be one colour per vertex.", nameof(colors));
        }

        Name = name;
        Positions = positions;
        Indices = indices;
        Normals = normals;
        TexCoords = texCoords;
        Material = material;
        Colors = colors;
        Skin = skin;
    }

    public string Name { get; }

    /// <summary>Which bones move the vertices; null for a mesh that does not follow bones.</summary>
    public MeshSkin? Skin { get; }

    public Vector3[] Positions { get; }

    /// <summary>Three per triangle.</summary>
    public int[] Indices { get; }

    public Vector3[]? Normals { get; }

    public Vector2[]? TexCoords { get; }

    /// <summary>
    /// Vertex colours, RGBA with red in the low byte. Drawn only for meshes without texture
    /// coordinates, as rpf9-explorer does; elsewhere they may hold other data.
    /// </summary>
    public uint[]? Colors { get; }

    /// <summary>True if the colours should be drawn: there are some and nothing else colours the mesh.</summary>
    public bool ShowsColors => Colors is not null && TexCoords is null;

    /// <summary>Index into <see cref="Model.Materials"/>.</summary>
    public int Material { get; }

    public int TriangleCount => Indices.Length / 3;
}

/// <summary>A model ready to view or export: meshes, their materials, and what was odd about decoding it.</summary>
public sealed class Model
{
    public Model(string name, IReadOnlyList<ModelMesh> meshes, IReadOnlyList<ModelMaterial>? materials = null, IReadOnlyList<string>? notes = null, Skeleton? skeleton = null)
    {
        Name = name;
        Meshes = meshes;
        Materials = materials ?? [];
        Notes = notes ?? [];
        Skeleton = skeleton;
        if (meshes.Count > 0 && meshes.Any(m => m.Positions.Length > 0))
        {
            var min = new Vector3(float.MaxValue);
            var max = new Vector3(float.MinValue);
            foreach (Vector3 p in meshes.SelectMany(m => m.Positions))
            {
                min = Vector3.Min(min, p);
                max = Vector3.Max(max, p);
            }

            BoundsMin = min;
            BoundsMax = max;
        }
    }

    public string Name { get; }

    public IReadOnlyList<ModelMesh> Meshes { get; }

    public IReadOnlyList<ModelMaterial> Materials { get; }

    public IReadOnlyList<string> Notes { get; }

    /// <summary>The skeleton the meshes are skinned to: the drawable's own, or one found for it; null if none.</summary>
    public Skeleton? Skeleton { get; }

    /// <summary>True if any mesh follows bones.</summary>
    public bool IsSkinned => Meshes.Any(m => m.Skin is not null);

    /// <summary>The same model with another skeleton, for example a body found for clothes that carry none.</summary>
    public Model WithSkeleton(Skeleton? skeleton) => new(Name, Meshes, Materials, Notes, skeleton);

    public Vector3 BoundsMin { get; }

    public Vector3 BoundsMax { get; }

    public Vector3 Center => (BoundsMin + BoundsMax) / 2;

    /// <summary>Half the bounding box diagonal; at least a small positive number.</summary>
    public float Radius => Math.Max(1e-3f, (BoundsMax - BoundsMin).Length() / 2);

    public int VertexCount => Meshes.Sum(m => m.Positions.Length);

    public int TriangleCount => Meshes.Sum(m => m.TriangleCount);

    public ModelMaterial? MaterialOf(ModelMesh mesh) => mesh.Material >= 0 && mesh.Material < Materials.Count ? Materials[mesh.Material] : null;

    /// <summary>The same model with materials replaced, for example once textures are found.</summary>
    public Model WithMaterials(IReadOnlyList<ModelMaterial> materials) => new(Name, Meshes, materials, Notes, Skeleton);

    /// <summary>
    /// The same model with every found texture decoded to RGBA (at most <paramref name="maxPixels"/>
    /// per texture), for the software renderer and the exporters. Textures that fail to decode stay
    /// undecoded. Returns this model if nothing needed decoding.
    /// </summary>
    public Model WithImages(long maxPixels)
    {
        if (!Materials.Any(m => (m.Image is null && m.DiffuseTexture is not null) || (m.NormalImage is null && m.NormalTexture is not null)))
        {
            return this;
        }

        var decoded = new Dictionary<(ITextureSource, int), ModelImage?>();
        return WithMaterials([.. Materials.Select(m => m with { Image = m.Image ?? Decode(m.DiffuseTexture), NormalImage = m.NormalImage ?? Decode(m.NormalTexture) })]);

        ModelImage? Decode(StoredTexture? stored)
        {
            if (stored is null)
            {
                return null;
            }

            if (!decoded.TryGetValue((stored.Source, stored.Texture.Index), out ModelImage? image))
            {
                try
                {
                    image = stored.Decode(maxPixels);
                }
                catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or IOException or ObjectDisposedException)
                {
                    image = null;
                }

                decoded[(stored.Source, stored.Texture.Index)] = image;
            }

            return image;
        }
    }
}

/// <summary>
/// The texture files a model refers to instead of carrying its textures inside: for each
/// material, a path (relative to the model's file, with '/') of its colour map and of its normal
/// map, or null where it has none. See <see cref="Export.SharedTextures"/>.
/// </summary>
public sealed record TextureFiles(IReadOnlyList<string?> Diffuse, IReadOnlyList<string?> Normal)
{
    public string? DiffuseOf(int material) => material >= 0 && material < Diffuse.Count ? Diffuse[material] : null;

    public string? NormalOf(int material) => material >= 0 && material < Normal.Count ? Normal[material] : null;

    /// <summary>A relative path as a URI reference, as glTF wants: each segment escaped.</summary>
    public static string Uri(string path) => string.Join('/', path.Split('/').Select(s => s is ".." or "." ? s : System.Uri.EscapeDataString(s)));
}
