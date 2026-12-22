using System.Numerics;
using System.Runtime.InteropServices;
using Angel9.Formats.Models;
using Angel9.Render.Gpu;

namespace Angel9.Render.Scene;

/// <summary>Where a material's texture comes from: stored in the game files, or already in memory.</summary>
public abstract record TextureDesc
{
    /// <summary>Equal keys share one GPU texture.</summary>
    public abstract object Key { get; }
}

/// <summary>A texture in a dictionary or pool, uploaded in its stored format.</summary>
public sealed record StoredTextureDesc(StoredTexture Texture) : TextureDesc
{
    public override object Key => (Texture.Source, Texture.Texture.Index);
}

/// <summary>A texture already read or made (procedural ones, CPU-decoded images).</summary>
public sealed record PreparedTextureDesc(PreparedTexture Texture) : TextureDesc
{
    public override object Key => Texture;
}

/// <summary>How a material treats its colour map's alpha.</summary>
public enum MaterialAlpha
{
    /// <summary>Alpha is ignored (opaque shaders keep other data there).</summary>
    Opaque,

    /// <summary>Alpha cuts holes: leaves, fences, grilles. Drawn with alpha to coverage when multisampled.</summary>
    Cutout,

    /// <summary>Blended over what is behind (glass, water), drawn after the opaque parts without writing depth.</summary>
    Blend,

    /// <summary>Blended onto the surface it lies on (dirt, signs, markings), pulled slightly towards the viewer.</summary>
    Decal,

    /// <summary>Water: the sky reflected by small waves over a deep colour, blended over what is under it. Its own colour map is not used.</summary>
    Water,
}

/// <summary>
/// A point of light drawn as a glow at night (a lamp, a lit window), or marked by the light
/// overlay at any hour. World space. 32 bytes.
/// </summary>
/// <param name="Size">The glow's radius in metres (it never gets smaller than a couple of pixels).</param>
/// <param name="Color">RGBA, red in the low byte, as sRGB.</param>
/// <param name="Hours">Bit h set: lit at hour h; <see cref="AllHours"/> for always.</param>
/// <param name="Strength">How bright the glow is, about 1 for a street lamp.</param>
/// <param name="Flags">1: a far light (marked only near the camera).</param>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public readonly record struct GlowPoint(Vector3 Position, float Size, uint Color, uint Hours, float Strength, uint Flags = 0)
{
    public const int Bytes = 32;

    public const uint AllHours = 0xFFFFFF;

    public const uint Far = 1;

    /// <summary>0xRRGGBB (as lights store it) to this struct's RGBA order.</summary>
    public static uint FromRgb(uint rgb) => 0xFF000000 | ((rgb & 0xFF) << 16) | (rgb & 0xFF00) | ((rgb >> 16) & 0xFF);
}

/// <summary>
/// A lamp that lights the surfaces around it at night, in world space. 48 bytes, as the shader reads it.
/// </summary>
/// <param name="Radius">How far it reaches, in metres.</param>
/// <param name="Color">RGBA, red in the low byte, as sRGB.</param>
/// <param name="Hours">Bit h set: lit at hour h.</param>
/// <param name="Intensity">Its strength on the scale of the sun (3 for a white surface facing the noon sun), at its centre.</param>
/// <param name="Direction">Where a spot points (unit); zero for a light all round.</param>
/// <param name="ConeCos">The cosine of a spot's outer half-angle; −1 for a light all round.</param>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public readonly record struct LampPoint(Vector3 Position, float Radius, uint Color, uint Hours, float Intensity, float ConeCos, Vector3 Direction, float Reserved = 0)
{
    public const int Bytes = 48;
}

/// <summary>How a part of a mesh looks.</summary>
/// <param name="Color">Used where there is no texture (sRGB RGBA 0…1, like a colour picked in a UI).</param>
/// <param name="Alpha">What the colour map's alpha means.</param>
public sealed record MaterialDesc(string Name, TextureDesc? Diffuse = null, TextureDesc? Normal = null, Vector4? Color = null, MaterialAlpha Alpha = MaterialAlpha.Opaque)
{
    public static readonly Vector4 Untextured = new(0.78f, 0.78f, 0.80f, 1);

    public Vector4 BaseColor => Color ?? Untextured;

    /// <summary>A model's materials: stored textures where found, decoded images otherwise.</summary>
    public static MaterialDesc From(ModelMaterial material) => new(
        material.Name,
        material.DiffuseTexture is { } d ? new StoredTextureDesc(d) : material.Image is { } i ? new PreparedTextureDesc(TexturePreparer.FromImage(material.Name, i, srgb: true)) : null,
        material.NormalTexture is { } n ? new StoredTextureDesc(n) : material.NormalImage is { } ni ? new PreparedTextureDesc(TexturePreparer.FromImage(material.Name + " normal", ni)) : null,
        material.Color,
        AlphaOf(material.Bucket));

    /// <summary>The game's render bucket as a way to draw.</summary>
    public static MaterialAlpha AlphaOf(RenderBucket bucket) => bucket switch
    {
        RenderBucket.Cutout => MaterialAlpha.Cutout,
        RenderBucket.Alpha => MaterialAlpha.Blend,
        RenderBucket.Water => MaterialAlpha.Water,
        RenderBucket.Decal => MaterialAlpha.Decal,
        _ => MaterialAlpha.Opaque,
    };
}

/// <summary>What an archetype's loader returns.</summary>
/// <param name="LodDistances">Switch distances for the mesh's levels, once the content says how many there are; null keeps the archetype's.</param>
public sealed record ArchetypeContent(MeshData Mesh, IReadOnlyList<MaterialDesc> Materials, float[]? LodDistances = null);

/// <summary>Where an archetype's content stands on the GPU, as the renderer last reported.</summary>
public enum ArchetypeStatus : byte
{
    /// <summary>Not on the GPU: never asked for, waiting, loading, or evicted.</summary>
    NotLoaded,

    Resident,

    /// <summary>Its content could not be loaded; it will not be drawn.</summary>
    Failed,
}

/// <summary>
/// Every instance of a scene at once, built off the render thread: one array grouped by
/// archetype, with each instance's world sphere. A streaming world swaps in a new set as the
/// camera moves, which costs one upload rather than a rebuild.
/// </summary>
/// <param name="Ranges">Each archetype's run of instances, by archetype id; archetypes past the end have none.</param>
/// <param name="Tag">Whatever the caller needs to map an instance back to what it places (for picking).</param>
public sealed record InstanceSet(InstanceData[] Instances, Vector4[] Spheres, (int First, int Count)[] Ranges, object? Tag = null)
{
    public static InstanceSet Empty { get; } = new([], [], []);

    /// <summary>An instance to draw highlighted (the selection), or −1.</summary>
    public int Highlight { get; init; } = -1;

    /// <summary>
    /// Archetypes to load even if no instance of them is in view, with how far away they are
    /// (nearest first): what the world's held stand-ins wait for.
    /// </summary>
    public (int Archetype, float Distance)[] Prefetch { get; init; } = [];

    /// <summary>Lights that go with these instances (the world's lamps near the camera), drawn as glows.</summary>
    public GlowPoint[] Glows { get; init; } = [];

    /// <summary>Lamps that go with these instances and light their surroundings at night.</summary>
    public LampPoint[] Lamps { get; init; } = [];
}

/// <summary>
/// One kind of thing to draw, placed by instances: its geometry for every level of detail and
/// its materials. The content is either given up front or loaded when an instance first comes
/// into view (the streaming hook for the world), and may be evicted again to meet the GPU
/// memory budget.
/// </summary>
public sealed class Archetype
{
    private readonly ArchetypeContent? _content;
    private readonly Func<CancellationToken, ArchetypeContent>? _load;

    /// <param name="lodDistances">Farthest distance each level is drawn at; null draws level 0 at any distance.</param>
    public Archetype(string name, ArchetypeContent content, float[]? lodDistances = null)
    {
        Name = name;
        _content = content;
        Bounds = content.Mesh.Bounds;
        LodDistances = lodDistances ?? content.LodDistances ?? [.. Enumerable.Repeat(float.PositiveInfinity, Math.Max(1, content.Mesh.Lods.Count))];
    }

    /// <param name="bounds">Known before loading, for culling (the placement data gives it).</param>
    public Archetype(string name, BoundingSphere bounds, float[] lodDistances, Func<CancellationToken, ArchetypeContent> load)
    {
        Name = name;
        Bounds = bounds;
        LodDistances = lodDistances;
        _load = load;
    }

    public string Name { get; }

    public BoundingSphere Bounds { get; }

    /// <summary>The farthest each level is drawn at; replaced by the content's own once it is loaded, if it gives them.</summary>
    public float[] LodDistances { get; internal set; }

    public bool IsStreamed => _load is not null;

    /// <summary>False keeps the archetype out of the sun's shadow maps (grass: many small casters).</summary>
    public bool CastsShadows { get; init; } = true;

    internal ArchetypeContent Load(CancellationToken cancellationToken) => _content ?? _load!(cancellationToken);
}

/// <summary>One end of an overlay line: a world position and an RGBA colour (red in the low byte). 16 bytes.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public readonly record struct LineVertex(Vector3 Position, uint Color)
{
    public const int Size = 16;
}

/// <summary>Per-instance data as the GPU reads it: a 3×4 transform in rows and an RGBA tint. 64 bytes.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct InstanceData(Vector4 Row0, Vector4 Row1, Vector4 Row2, Vector4 Tint)
{
    public const int Size = 64;

    /// <summary>From a System.Numerics affine matrix (row-vector convention: p' = p · M).</summary>
    public static InstanceData From(in Matrix4x4 m, Vector4 tint) =>
        new(new Vector4(m.M11, m.M21, m.M31, m.M41), new Vector4(m.M12, m.M22, m.M32, m.M42), new Vector4(m.M13, m.M23, m.M33, m.M43), tint);

    /// <summary>Scale, then rotation, then translation, without building a matrix first.</summary>
    public static InstanceData From(Vector3 position, Quaternion rotation, Vector3 scale, Vector4 tint)
    {
        // Columns of the rotation matrix are where the local axes go; the rows of the 3×4
        // transform the shader reads are its rows, each column scaled by the axis' scale.
        float xx = rotation.X * rotation.X, yy = rotation.Y * rotation.Y, zz = rotation.Z * rotation.Z;
        float xy = rotation.X * rotation.Y, xz = rotation.X * rotation.Z, yz = rotation.Y * rotation.Z;
        float wx = rotation.W * rotation.X, wy = rotation.W * rotation.Y, wz = rotation.W * rotation.Z;
        return new InstanceData(
            new Vector4((1 - (2 * (yy + zz))) * scale.X, 2 * (xy - wz) * scale.Y, 2 * (xz + wy) * scale.Z, position.X),
            new Vector4(2 * (xy + wz) * scale.X, (1 - (2 * (xx + zz))) * scale.Y, 2 * (yz - wx) * scale.Z, position.Y),
            new Vector4(2 * (xz - wy) * scale.X, 2 * (yz + wx) * scale.Y, (1 - (2 * (xx + yy))) * scale.Z, position.Z),
            tint);
    }
}

/// <summary>
/// What a view draws: archetypes and their instances. The Model tab is one archetype with one
/// instance; the benchmark and the world are many. Thread-safe: the UI or a loader adds
/// things while the render thread draws a snapshot.
/// </summary>
public sealed class RenderScene
{
    private readonly Lock _gate = new();
    private readonly List<Archetype> _archetypes = [];
    private readonly List<List<InstanceData>> _instances = [];
    private readonly List<ArchetypeStatus> _status = [];
    private InstanceSet? _set;
    private readonly Dictionary<int, MeshVertex[]> _vertexUpdates = [];
    private LineVertex[] _lines = [];
    private GlowPoint[] _glows = [];
    private LampPoint[] _lamps = [];
    private int _version;
    private int _statusVersion;
    private SceneSnapshot? _snapshot;

    public RenderScene(string name) => Name = name;

    public string Name { get; }

    /// <summary>Where the ground grid goes: a model's lowest point. Null puts it under the lowest instance.</summary>
    public float? Floor { get; init; }

    /// <summary>Threads loading streamed archetypes' content: a world wants many, a model view a couple.</summary>
    public int LoaderThreads { get; init; } = 2;

    public int Version
    {
        get
        {
            lock (_gate)
            {
                return _version;
            }
        }
    }

    /// <summary>Changes whenever an archetype's <see cref="StatusOf"/> does.</summary>
    public int StatusVersion => Volatile.Read(ref _statusVersion);

    public int ArchetypeCount
    {
        get
        {
            lock (_gate)
            {
                return _archetypes.Count;
            }
        }
    }

    public int InstanceCount
    {
        get
        {
            lock (_gate)
            {
                return _instances.Sum(list => list.Count) + (_set?.Instances.Length ?? 0);
            }
        }
    }

    /// <summary>A scene of one model drawn once where it stands.</summary>
    public static RenderScene ForModel(Model model, MeshData mesh)
    {
        var scene = new RenderScene(model.Name) { Floor = model.Meshes.Count > 0 ? model.BoundsMin.Z : null };
        int id = scene.Add(new Archetype(model.Name, new ArchetypeContent(mesh, [.. model.Materials.Select(MaterialDesc.From)])));
        scene.AddInstance(id, Matrix4x4.Identity);
        return scene;
    }

    /// <summary>Adds an archetype and returns its id.</summary>
    public int Add(Archetype archetype)
    {
        lock (_gate)
        {
            _archetypes.Add(archetype);
            _instances.Add([]);
            _status.Add(ArchetypeStatus.NotLoaded);
            _version++;
            return _archetypes.Count - 1;
        }
    }

    public void AddInstance(int archetype, in Matrix4x4 transform, Vector4? tint = null) =>
        AddInstances(archetype, [transform], tint);

    public void AddInstances(int archetype, ReadOnlySpan<Matrix4x4> transforms, Vector4? tint = null)
    {
        Vector4 color = tint ?? Vector4.One;
        lock (_gate)
        {
            List<InstanceData> list = _instances[archetype];
            foreach (ref readonly Matrix4x4 transform in transforms)
            {
                list.Add(InstanceData.From(transform, color));
            }

            _version++;
        }
    }

    /// <summary>Removes every instance of every archetype (the archetypes stay, so their GPU data can be reused).</summary>
    public void ClearInstances()
    {
        lock (_gate)
        {
            foreach (List<InstanceData> list in _instances)
            {
                list.Clear();
            }

            _set = null;
            _version++;
        }
    }

    /// <summary>
    /// Replaces every instance with a set built elsewhere (see <see cref="InstanceSet"/>). Its
    /// ranges are by archetype id, so the archetypes it names must have been added first.
    /// </summary>
    /// <exception cref="ArgumentException">The set is inconsistent or names archetypes the scene lacks.</exception>
    public void ReplaceInstances(InstanceSet set)
    {
        ArgumentNullException.ThrowIfNull(set);
        if (set.Spheres.Length != set.Instances.Length)
        {
            throw new ArgumentException("Every instance needs its sphere.", nameof(set));
        }

        foreach ((int first, int count) in set.Ranges)
        {
            if (first < 0 || count < 0 || first + count > set.Instances.Length)
            {
                throw new ArgumentException("A range lies outside the instances.", nameof(set));
            }
        }

        lock (_gate)
        {
            if (set.Ranges.Length > _archetypes.Count)
            {
                throw new ArgumentException($"The set names {set.Ranges.Length} archetypes; the scene has {_archetypes.Count}.", nameof(set));
            }

            foreach (List<InstanceData> list in _instances)
            {
                list.Clear();
            }

            _set = set;
            _version++;
        }
    }

    /// <summary>Whether an archetype's content is on the GPU, failed, or neither. Thread-safe.</summary>
    public ArchetypeStatus StatusOf(int archetype)
    {
        lock (_gate)
        {
            return (uint)archetype < (uint)_status.Count ? _status[archetype] : ArchetypeStatus.NotLoaded;
        }
    }

    /// <summary>The renderer reports here as content arrives, fails or is evicted.</summary>
    internal void SetStatus(int archetype, ArchetypeStatus status)
    {
        lock (_gate)
        {
            if ((uint)archetype < (uint)_status.Count && _status[archetype] != status)
            {
                _status[archetype] = status;
                _statusVersion++;
            }
        }
    }

    /// <summary>
    /// Replaces an archetype's vertices (same count and layout as its mesh): for meshes moved on
    /// the CPU, such as skinned ones. The renderer uploads the latest on its next frame, if the
    /// archetype is on the GPU; the scene's version does not change, so nothing else is redone.
    /// </summary>
    public void UpdateVertices(int archetype, MeshVertex[] vertices)
    {
        lock (_gate)
        {
            _vertexUpdates[archetype] = vertices;
        }
    }

    /// <summary>Takes the vertex updates waiting since the last call (the renderer's side).</summary>
    public bool TakeVertexUpdates(List<(int Archetype, MeshVertex[] Vertices)> into)
    {
        lock (_gate)
        {
            if (_vertexUpdates.Count == 0)
            {
                return false;
            }

            foreach ((int archetype, MeshVertex[] vertices) in _vertexUpdates)
            {
                into.Add((archetype, vertices));
            }

            _vertexUpdates.Clear();
            return true;
        }
    }

    /// <summary>Lines drawn over everything (a skeleton, say), in world space; empty for none.</summary>
    public LineVertex[] Lines
    {
        get
        {
            lock (_gate)
            {
                return _lines;
            }
        }

        set
        {
            lock (_gate)
            {
                _lines = value;
                LinesVersion++;
            }
        }
    }

    /// <summary>Changes whenever <see cref="Lines"/> is set.</summary>
    public int LinesVersion { get; private set; }

    /// <summary>
    /// Lights that stay as they are while the camera moves (the world's far lights), drawn as
    /// glows at night; empty for none. Instance sets bring their own near lights besides.
    /// </summary>
    public GlowPoint[] Glows
    {
        get
        {
            lock (_gate)
            {
                return _glows;
            }
        }

        set
        {
            lock (_gate)
            {
                _glows = value;
                GlowsVersion++;
            }
        }
    }

    /// <summary>Changes whenever <see cref="Glows"/> is set.</summary>
    public int GlowsVersion { get; private set; }

    /// <summary>Lamps that stay as they are while the camera moves (the world's far lights), lighting their surroundings at night.</summary>
    public LampPoint[] Lamps
    {
        get
        {
            lock (_gate)
            {
                return _lamps;
            }
        }

        set
        {
            lock (_gate)
            {
                _lamps = value;
                LampsVersion++;
            }
        }
    }

    /// <summary>Changes whenever <see cref="Lamps"/> is set.</summary>
    public int LampsVersion { get; private set; }

    /// <summary>The scene as it is now, in flat arrays for culling and upload. Cached until the scene changes.</summary>
    public SceneSnapshot Snapshot()
    {
        lock (_gate)
        {
            if (_snapshot is { } current && current.Version == _version)
            {
                return current;
            }

            int listed = _instances.Sum(list => list.Count);
            if (_set is { } set && listed == 0)
            {
                // A replaced set is drawn as it is, without copying it.
                var setRanges = new (int First, int Count)[_archetypes.Count];
                set.Ranges.AsSpan().CopyTo(setRanges);
                _snapshot = new SceneSnapshot(_version, [.. _archetypes], setRanges, set.Instances, set.Spheres) { Tag = set.Tag, Highlight = set.Highlight, Prefetch = set.Prefetch, Glows = set.Glows, Lamps = set.Lamps };
                return _snapshot;
            }

            int total = listed + (_set?.Instances.Length ?? 0);
            var instances = new InstanceData[total];
            var spheres = new Vector4[total];
            var ranges = new (int First, int Count)[_archetypes.Count];
            int next = 0;
            for (int a = 0; a < _archetypes.Count; a++)
            {
                BoundingSphere local = _archetypes[a].Bounds;
                int first = next;
                if (_set is { } replaced && a < replaced.Ranges.Length)
                {
                    (int start, int count) = replaced.Ranges[a];
                    replaced.Instances.AsSpan(start, count).CopyTo(instances.AsSpan(next));
                    replaced.Spheres.AsSpan(start, count).CopyTo(spheres.AsSpan(next));
                    next += count;
                }

                foreach (InstanceData instance in _instances[a])
                {
                    instances[next] = instance;
                    spheres[next] = WorldSphere(instance, local);
                    next++;
                }

                ranges[a] = (first, next - first);
            }

            _snapshot = new SceneSnapshot(_version, [.. _archetypes], ranges, instances, spheres) { Tag = _set?.Tag };
            return _snapshot;
        }
    }

    /// <summary>The whole scene's bounds, for framing it.</summary>
    public BoundingSphere Bounds()
    {
        SceneSnapshot snapshot = Snapshot();
        if (snapshot.Spheres.Length == 0)
        {
            return new BoundingSphere(Vector3.Zero, 1);
        }

        if (snapshot.Spheres.Length == 1)
        {
            Vector4 only = snapshot.Spheres[0];
            return new BoundingSphere(new Vector3(only.X, only.Y, only.Z), only.W);
        }

        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        foreach (Vector4 s in snapshot.Spheres)
        {
            var c = new Vector3(s.X, s.Y, s.Z);
            min = Vector3.Min(min, c - new Vector3(s.W));
            max = Vector3.Max(max, c + new Vector3(s.W));
        }

        return BoundingSphere.FromBox(min, max);
    }

    /// <summary>An instance's world bounding sphere (centre, radius) from its archetype's local one.</summary>
    public static Vector4 WorldSphere(in InstanceData instance, BoundingSphere local)
    {
        var p = new Vector4(local.Center, 1);
        var center = new Vector3(Vector4.Dot(instance.Row0, p), Vector4.Dot(instance.Row1, p), Vector4.Dot(instance.Row2, p));
        // Largest column length of the 3×3 part is the largest scale.
        float sx = new Vector3(instance.Row0.X, instance.Row1.X, instance.Row2.X).LengthSquared();
        float sy = new Vector3(instance.Row0.Y, instance.Row1.Y, instance.Row2.Y).LengthSquared();
        float sz = new Vector3(instance.Row0.Z, instance.Row1.Z, instance.Row2.Z).LengthSquared();
        return new Vector4(center, local.Radius * MathF.Sqrt(MathF.Max(sx, MathF.Max(sy, sz))));
    }
}

/// <summary>A scene frozen for one or more frames: every instance in one array, grouped by archetype.</summary>
/// <param name="Ranges">Each archetype's run of instances.</param>
/// <param name="Spheres">Each instance's world bounding sphere (centre, radius).</param>
public sealed record SceneSnapshot(int Version, IReadOnlyList<Archetype> Archetypes, (int First, int Count)[] Ranges, InstanceData[] Instances, Vector4[] Spheres)
{
    /// <summary>The <see cref="InstanceSet.Tag"/> of the set drawn, if the instances came from one.</summary>
    public object? Tag { get; init; }

    /// <summary>The instance drawn highlighted, or −1 (only sets drawn as they are carry one).</summary>
    public int Highlight { get; init; } = -1;

    /// <summary>The set's <see cref="InstanceSet.Prefetch"/>: archetypes to load though out of view.</summary>
    public (int Archetype, float Distance)[] Prefetch { get; init; } = [];

    /// <summary>The set's <see cref="InstanceSet.Glows"/>.</summary>
    public GlowPoint[] Glows { get; init; } = [];

    /// <summary>The set's <see cref="InstanceSet.Lamps"/>.</summary>
    public LampPoint[] Lamps { get; init; } = [];
}
