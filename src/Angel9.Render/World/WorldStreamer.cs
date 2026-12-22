using System.Diagnostics;
using System.Numerics;
using Angel9.Core.Naming;
using Angel9.Formats.Models;
using Angel9.Formats.World;
using Angel9.Render.Rendering;
using Angel9.Render.Scene;

namespace Angel9.Render.World;

/// <summary>What the last selection pass drew, for the readout.</summary>
/// <param name="Entities">Map entities in the instance set.</param>
/// <param name="Props">Batch props in the instance set.</param>
/// <param name="Archetypes">Models the scene knows (each loaded when first seen, evicted beyond the budget).</param>
/// <param name="HeldStandIns">Stand-ins still drawn because what replaces them is loading.</param>
/// <param name="Milliseconds">Time the last pass took (selection and building the set).</param>
public sealed record WorldStreamStats(int Entities, int Props, int Archetypes, int HeldStandIns, double Milliseconds, long ModelsRead, double ModelMilliseconds)
{
    public static WorldStreamStats Empty { get; } = new(0, 0, 0, 0, 0, 0, 0);

    /// <summary>Of the held stand-ins, those in view: the ones that show (the others are culled).</summary>
    public int HeldInView { get; init; }

    /// <summary>Grass instances in the set (near the camera).</summary>
    public int Grass { get; init; }
}

/// <summary>Which placement each instance of a world instance set draws.</summary>
/// <remarks><see cref="Overlay"/> holds what an overlay's instances stand for; their <see cref="Origins"/> entries mean nothing.</remarks>
public sealed record WorldSetTag(WorldPlacement[] Origins)
{
    /// <summary>For each instance, what an overlay drew there; null for the world's own placements.</summary>
    public object?[]? Overlay { get; init; }
}

/// <summary>
/// Keeps a <see cref="RenderScene"/> filled with what the camera should see of the world: on its
/// own thread it selects placements by distance (<see cref="WorldLodSelector"/>) whenever the
/// camera has moved or models have arrived, adds each new model as a streamed archetype, and
/// swaps in the new instances in one go. The renderer culls by view and loads models nearest
/// first. Props are read from the world cache once per batch and kept while in use.
/// </summary>
public sealed class WorldStreamer : IDisposable
{
    /// <summary>The camera must move this far before placements are chosen again.</summary>
    public const float MoveThreshold = 2;

    /// <summary>The view must turn this far (the cosine of about 8 degrees) before placements are chosen again.</summary>
    public const float TurnThreshold = 0.99f;

    /// <summary>Props kept in memory between passes, at most (32 bytes each).</summary>
    private const long KeptProps = 4_000_000;

    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(40);
    private static readonly TimeSpan StatusUpdateEvery = TimeSpan.FromMilliseconds(150);

    private readonly WorldIndex _world;
    private readonly WorldModelLoader _loader;
    private readonly Func<NameDictionary> _names;
    private readonly Dictionary<uint, int> _archetypeIds = [];
    private readonly Dictionary<int, (PropInstance[] Props, long Pass)> _batches = [];
    private readonly LodSelection _selection = new();
    private readonly List<OverlayInstance> _overlayInstances = [];
    private readonly Thread _thread;
    private readonly AutoResetEvent _wake = new(false);
    private readonly Lock _gate = new();
    private volatile bool _stopping;
    private long _keptProps;
    private long _pass;
    private bool _dirty = true;

    /// <param name="names">Model names beyond those the world read (name lists), for the archetypes' labels.</param>
    /// <param name="loaderThreads">Threads reading models; the default leaves a few cores for the rest of the app.</param>
    public WorldStreamer(WorldIndex world, WorldModelLoader loader, Func<NameDictionary>? names = null, int loaderThreads = 0)
    {
        _world = world;
        _loader = loader;
        _names = names ?? (() => NameDictionary.Empty);
        Scene = new RenderScene("world") { LoaderThreads = loaderThreads > 0 ? loaderThreads : Math.Clamp(Environment.ProcessorCount - 4, 2, 16) };
        Selector = new WorldLodSelector(world, ReadBatch);
        _thread = new Thread(Run) { IsBackground = true, Name = "Angel9 world streaming", Priority = ThreadPriority.BelowNormal };
        _thread.Start();
    }

    public RenderScene Scene { get; }

    public WorldLodSelector Selector { get; }

    public WorldIndex World => _world;

    /// <summary>Where the camera is; read on the streaming thread.</summary>
    public Func<Vector3>? Eye
    {
        get;
        set
        {
            field = value;
            Refresh();
        }
    }

    /// <summary>Scales every LOD distance (more detail farther away at a cost).</summary>
    public float DetailBias
    {
        get;
        set
        {
            field = Math.Clamp(value, 0.25f, 4f);
            Refresh();
        }
    } = 1;

    /// <summary>The placement drawn highlighted, if it is in view.</summary>
    public WorldPlacement? Highlight
    {
        get;
        set
        {
            field = value;
            Refresh();
        }
    }

    /// <summary>Drawn with the world: collision, navmeshes, paths. Null for none.</summary>
    public IWorldOverlay? Overlay
    {
        get;
        set
        {
            field = value;
            Refresh();
        }
    }

    /// <summary>False leaves the map's own models out, so only the overlay is drawn.</summary>
    public bool ShowWorld
    {
        get;
        set
        {
            field = value;
            Refresh();
        }
    } = true;

    public WorldStreamStats Stats { get; private set; } = WorldStreamStats.Empty;

    /// <summary>What the water instance stands for: no placement (picking it selects nothing).</summary>
    private static readonly WorldPlacement NoPlacement = new(false, -1, -1);

    // The camera's view for the current pass (null: everything counts as in view).
    private ViewCone? _view;

    // The water mesh's archetype, or −1; and the lights placed with the last pass.
    private volatile int _waterArchetype = -1;
    private readonly List<GlowPoint> _nearGlows = [];
    private readonly List<LampPoint> _nearLamps = [];

    // Grass near the camera (made when first shown) and the scene archetypes of its models.
    private readonly List<GrassPlacement> _grassPlaced = [];
    private readonly Dictionary<uint, int> _grassIds = [];
    private GrassField? _grass;

    /// <summary>
    /// The world's lights, once read. The far lights go into the scene as they are; the lights
    /// of models and entities go with each pass, placed where those are drawn.
    /// </summary>
    public WorldLights? Lights
    {
        get;
        set
        {
            field = value;
            Scene.Glows = value is null ? [] : FarGlows(value);
            Scene.Lamps = value is null ? [] : FarLamps(value);
            Refresh();
        }
    }

    /// <summary>Draws the grass near the camera (read from the map files as the camera comes near).</summary>
    public bool ShowGrass
    {
        get;
        set
        {
            field = value;
            Refresh();
        }
    }

    /// <summary>The grass near the camera, once shown.</summary>
    public GrassField? Grass => _grass;

    /// <summary>The open water (sea and lakes), drawn as one mesh once set.</summary>
    public WaterMap? Water
    {
        get;
        set
        {
            field = value;
            _waterArchetype = value is { Quads.Length: > 0 } water ? Scene.Add(new Archetype("water", WaterContent(water))) : -1;
            Refresh();
        }
    }

    /// <summary>Lights placed with the last pass (near the camera).</summary>
    public int PlacedLights { get; private set; }

    /// <summary>The far lights as glows: street lamps and the like, all over the map.</summary>
    public static GlowPoint[] FarGlows(WorldLights lights)
    {
        var glows = new GlowPoint[lights.Distant.Length];
        for (int i = 0; i < glows.Length; i++)
        {
            DistantLight d = lights.Distant[i];
            glows[i] = new GlowPoint(d.Position, 0.9f, GlowPoint.FromRgb(d.Color), GlowPoint.AllHours, 0.9f, GlowPoint.Far);
        }

        return glows;
    }

    /// <summary>A light hung on a model, placed by its owner's transform, as a glow.</summary>
    /// <summary>The far lights as lamps lighting the ground at night: street lamps reach about 14 m.</summary>
    public static LampPoint[] FarLamps(WorldLights lights)
    {
        var lamps = new LampPoint[lights.Distant.Length];
        for (int i = 0; i < lamps.Length; i++)
        {
            DistantLight d = lights.Distant[i];
            lamps[i] = new LampPoint(d.Position, 14, GlowPoint.FromRgb(d.Color), GlowPoint.AllHours, Math.Clamp(d.Intensity / 700f, 0.3f, 2f), -1, Vector3.Zero);
        }

        return lamps;
    }

    /// <summary>
    /// A light hung on a model, placed by its owner's transform, as a lamp lighting its
    /// surroundings: its reach is its falloff, its strength its intensity on the sun's scale, and
    /// a spot keeps its direction and outer cone.
    /// </summary>
    public static LampPoint LampOf(in MapLight light, Vector3 position, Quaternion rotation, Vector3 scale)
    {
        Vector3 world = position + Vector3.Transform(light.Position * scale, rotation);
        float radius = Math.Clamp(light.Falloff * MathF.Max(scale.X, scale.Z), 1, 40);
        float intensity = Math.Clamp(light.Intensity / 60f, 0.1f, 4f);
        bool spot = light.Type == MapLightType.Spot && light.ConeOuter is > 1 and < 89 && light.Direction.LengthSquared() > 0.5f;
        return spot
            ? new LampPoint(world, radius, GlowPoint.FromRgb(light.Color), light.Hours, intensity, MathF.Cos(light.ConeOuter * MathF.PI / 180), Vector3.Normalize(Vector3.Transform(light.Direction, rotation)))
            : new LampPoint(world, radius, GlowPoint.FromRgb(light.Color), light.Hours, intensity, -1, Vector3.Zero);
    }

    public static GlowPoint GlowOf(in MapLight light, Vector3 position, Quaternion rotation, Vector3 scale)
    {
        Vector3 world = position + Vector3.Transform(light.Position * scale, rotation);
        float size = Math.Clamp(light.Falloff * 0.08f, 0.2f, 1.6f);
        float strength = Math.Clamp(light.Intensity / 60f, 0.25f, 1.6f);
        return new GlowPoint(world, size, GlowPoint.FromRgb(light.Color), light.Hours, strength);
    }

    /// <summary>The water quads as one mesh in world space: a rectangle is two triangles, a triangle one.</summary>
    public static ArchetypeContent WaterContent(WaterMap water)
    {
        var positions = new List<Vector3>();
        var indices = new List<int>();
        foreach (WaterQuad quad in water.Quads)
        {
            Vector2[] corners = quad.Corners();
            int first = positions.Count;
            foreach (Vector2 c in corners)
            {
                positions.Add(new Vector3(c, quad.Z));
            }

            for (int k = 1; k + 1 < corners.Length; k++)
            {
                indices.AddRange([first, first + k, first + k + 1]);
            }
        }

        Vector3[] normals = [.. Enumerable.Repeat(Vector3.UnitZ, positions.Count)];
        var builder = new MeshBuilder { Edges = false };
        builder.AddPart([.. positions], [.. indices], normals, [], [], 0);
        builder.EndLod();
        return new ArchetypeContent(builder.Build("water"), [new MaterialDesc("water", Alpha: MaterialAlpha.Water)]);
    }

    /// <summary>The lights of the entities this pass chose: their models' and their own, except those hung on bones.</summary>
    private GlowPoint[] NearGlows()
    {
        _nearGlows.Clear();
        _nearLamps.Clear();
        if (Lights is not { } lights)
        {
            PlacedLights = 0;
            return [];
        }

        WorldEntity[] entities = _world.Entities;
        foreach (int i in _selection.Entities)
        {
            ref readonly WorldEntity e = ref entities[i];
            var scale = new Vector3(e.ScaleXY, e.ScaleXY, e.ScaleZ);
            foreach (MapLight light in lights.OfArchetype(e.ArchetypeHash))
            {
                // A light on a bone moves with it; where the bone is needs the model's skeleton.
                if (light.Bone == 0)
                {
                    _nearGlows.Add(GlowOf(light, e.Position, e.Rotation, scale));
                    _nearLamps.Add(LampOf(light, e.Position, e.Rotation, scale));
                }
            }

            foreach (MapLight light in lights.OfEntity(i))
            {
                if (light.Bone == 0)
                {
                    _nearGlows.Add(GlowOf(light, e.Position, e.Rotation, scale));
                    _nearLamps.Add(LampOf(light, e.Position, e.Rotation, scale));
                }
            }
        }

        PlacedLights = _nearGlows.Count;
        return [.. _nearGlows];
    }

    /// <summary>Raised on the streaming thread after new instances went into the scene.</summary>
    public event Action? Updated;

    /// <summary>Chooses again at the next tick, even if the camera has not moved.</summary>
    public void Refresh()
    {
        lock (_gate)
        {
            _dirty = true;
        }

        _wake.Set();
    }

    /// <summary>The placement a picked instance draws, if it came from this streamer.</summary>
    public static WorldPlacement? PlacementOf(PickResult pick) =>
        pick.Snapshot.Tag is WorldSetTag tag && (uint)pick.Instance < (uint)tag.Origins.Length && tag.Origins[pick.Instance].Index >= 0 && tag.Overlay?[pick.Instance] is null ? tag.Origins[pick.Instance] : null;

    /// <summary>What an overlay drew where a pick landed, if it was an overlay's instance.</summary>
    public static object? OverlayOf(PickResult pick) =>
        pick.Snapshot.Tag is WorldSetTag { Overlay: { } overlay } && (uint)pick.Instance < (uint)overlay.Length ? overlay[pick.Instance] : null;

    /// <summary>Runs one pass now on the calling thread (tests, benchmarks).</summary>
    public void UpdateNow(Vector3 eye, ViewCone? view = null)
    {
        _view = view;
        Update(eye);
    }

    /// <summary>
    /// Where the camera looks; read on the streaming thread. Stand-ins in view get what they wait
    /// for loaded, those out of view do not (they are culled). Null treats everything as in view.
    /// </summary>
    public Func<ViewCone?>? View { get; set; }

    public void Dispose()
    {
        if (_stopping)
        {
            return;
        }

        _stopping = true;
        _wake.Set();
        _thread.Join(TimeSpan.FromSeconds(5));
        _wake.Dispose();
        _grass?.Dispose();
    }

    private void Run()
    {
        Vector3 last = new(float.NaN);
        Vector3 lastForward = Vector3.Zero;
        int statusSeen = -1;
        var sinceUpdate = Stopwatch.StartNew();
        while (!_stopping)
        {
            _wake.WaitOne(Tick);
            if (_stopping || Eye is not { } eyeSource)
            {
                continue;
            }

            Vector3 eye = eyeSource();
            ViewCone? cone = View?.Invoke();
            bool dirty;
            lock (_gate)
            {
                dirty = _dirty;
                _dirty = false;
            }

            bool moved = !(Vector3.DistanceSquared(eye, last) < MoveThreshold * MoveThreshold);
            bool turned = cone is { } c && Vector3.Dot(c.Forward, lastForward) < TurnThreshold;
            bool statusChanged = Scene.StatusVersion != statusSeen && sinceUpdate.Elapsed >= StatusUpdateEvery;
            if (!dirty && !moved && !turned && !statusChanged)
            {
                continue;
            }

            statusSeen = Scene.StatusVersion;
            last = eye;
            lastForward = cone?.Forward ?? Vector3.Zero;
            _view = cone;
            try
            {
                Update(eye);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException)
            {
                // The cache file went away or the scene refused the set: try again on the next change.
                Trace.TraceWarning($"World streaming: {ex.Message}");
            }

            sinceUpdate.Restart();
        }
    }

    private void Update(Vector3 eye)
    {
        long start = Stopwatch.GetTimestamp();
        _pass++;
        if (ShowWorld)
        {
            Selector.Select(eye, DetailBias, IsReady, _selection, _view);
        }
        else
        {
            _selection.Clear();
        }

        _overlayInstances.Clear();
        Overlay?.Select(eye, Scene, _overlayInstances);

        // Grass near the camera, from the map files read so far (the rest are asked for).
        _grassPlaced.Clear();
        if (ShowGrass && ShowWorld)
        {
            if (_grass is null)
            {
                _grass = new GrassField(_world, _loader.Archives);
                _grass.Loaded += Refresh;
            }

            _grass.Collect(eye, _grassPlaced);
        }
        else if (!ShowGrass && _grass is { } hidden)
        {
            // Off, the grass read so far is let go (it is read again in a moment when shown).
            _grass = null;
            hidden.Loaded -= Refresh;
            hidden.Dispose();
        }

        WorldEntity[] entities = _world.Entities;
        PropBatch[] batches = _world.Batches;
        int water = _waterArchetype;
        int worldTotal = _selection.Entities.Count + _selection.Props.Count + _grassPlaced.Count + (water >= 0 ? 1 : 0);
        int total = worldTotal + _overlayInstances.Count;
        var ids = new int[total];
        var data = new InstanceData[total];
        var origins = new WorldPlacement[total];
        int n = 0;
        foreach (int i in _selection.Entities)
        {
            ref readonly WorldEntity e = ref entities[i];
            ids[n] = ArchetypeFor(e.ArchetypeHash, e.Archetype, e.Radius / MathF.Max(MathF.Max(e.ScaleXY, e.ScaleZ), 1e-3f));
            data[n] = InstanceData.From(e.Position, e.Rotation, new Vector3(e.ScaleXY, e.ScaleXY, e.ScaleZ), Vector4.One);
            origins[n] = WorldPlacement.Entity(i);
            n++;
        }

        foreach ((int b, int k) in _selection.Props)
        {
            ref readonly PropBatch batch = ref batches[b];
            PropInstance prop = _batches[b].Props[k];
            ids[n] = ArchetypeFor(batch.ArchetypeHash, batch.Archetype, 5);
            data[n] = InstanceData.From(prop.Position, prop.Rotation, prop.Scale, TintOf(prop.Tint));
            origins[n] = WorldPlacement.Prop(b, batch.FirstInstance + k);
            n++;
        }

        // Grass stands upright, turned at random; it is no placement of its own.
        foreach (GrassPlacement g in _grassPlaced)
        {
            ids[n] = GrassArchetypeFor(g.ArchetypeHash);
            data[n] = InstanceData.From(g.Position, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, g.Yaw), new Vector3(g.Scale), Vector4.One);
            origins[n] = NoPlacement;
            n++;
        }

        // The open water: one mesh in world space, always there.
        if (water >= 0)
        {
            ids[n] = water;
            data[n] = InstanceData.From(Matrix4x4.Identity, Vector4.One);
            origins[n] = NoPlacement;
            n++;
        }

        // What an overlay adds (collision, navmeshes): no placement either.
        foreach (OverlayInstance extra in _overlayInstances)
        {
            ids[n] = extra.Archetype;
            data[n] = extra.Data;
            origins[n] = NoPlacement;
            n++;
        }

        // Grouped by archetype for the scene: a counting sort.
        int archetypes = _archetypeIds.Count;
        int sceneArchetypes = Scene.ArchetypeCount; // the water's and the overlay's are among them
        var ranges = new (int First, int Count)[sceneArchetypes];
        foreach (int id in ids)
        {
            ranges[id].Count++;
        }

        int next = 0;
        for (int a = 0; a < sceneArchetypes; a++)
        {
            ranges[a].First = next;
            next += ranges[a].Count;
        }

        int[] fill = [.. ranges.Select(r => r.First)];
        var instances = new InstanceData[total];
        var spheres = new Vector4[total];
        var placed = new WorldPlacement[total];
        object?[]? overlay = _overlayInstances.Count == 0 ? null : new object?[total];
        IReadOnlyList<Archetype> known = Scene.Snapshot().Archetypes;
        int highlight = -1;
        WorldPlacement? selected = Highlight;
        for (int i = 0; i < total; i++)
        {
            int at = fill[ids[i]]++;
            instances[at] = data[i];
            spheres[at] = RenderScene.WorldSphere(data[i], known[ids[i]].Bounds);
            placed[at] = origins[i];
            if (i >= worldTotal)
            {
                overlay![at] = _overlayInstances[i - worldTotal].Tag;
                continue;
            }

            if (selected == origins[i])
            {
                highlight = at;
            }
        }

        // What stand-ins in view wait for loads though it may not be drawn, nearest first, and the
        // middle rungs they were handed over through stay loaded.
        var waiting = new Dictionary<int, float>();
        foreach ((int entity, float distance) in _selection.Waiting.Concat(_selection.Kept))
        {
            ref readonly WorldEntity e = ref entities[entity];
            int id = ArchetypeFor(e.ArchetypeHash, e.Archetype, e.Radius);
            waiting[id] = waiting.TryGetValue(id, out float nearest) ? MathF.Min(nearest, distance) : distance;
        }

        (int, float)[] prefetch = [.. waiting.Select(w => (w.Key, w.Value)).OrderBy(w => w.Item2)];
        Scene.ReplaceInstances(new InstanceSet(instances, spheres, ranges, new WorldSetTag(placed) { Overlay = overlay }) { Highlight = highlight, Prefetch = prefetch, Glows = NearGlows(), Lamps = [.. _nearLamps] });
        TrimBatches();
        (long read, TimeSpan readTime) = _loader.Loaded;
        Stats = new WorldStreamStats(_selection.Entities.Count, _selection.Props.Count, archetypes, _selection.HeldStandIns, Stopwatch.GetElapsedTime(start).TotalMilliseconds, read, read == 0 ? 0 : readTime.TotalMilliseconds / read) { HeldInView = _selection.HeldInView, Grass = _grassPlaced.Count };
        Updated?.Invoke();
    }

    /// <summary>
    /// A prop's tint word as a colour: words with a full alpha byte read as 0xAARRGGBB (the
    /// usual packing; the far rungs' untextured boxes carry building colours so); anything else
    /// (0, or small palette numbers) leaves the prop untinted.
    /// </summary>
    public static Vector4 TintOf(uint tint) => (tint >> 24) == 0xFF
        ? new Vector4(((tint >> 16) & 0xFF) / 255f, ((tint >> 8) & 0xFF) / 255f, (tint & 0xFF) / 255f, 1)
        : Vector4.One;

    private bool IsReady(uint hash) =>
        _archetypeIds.TryGetValue(hash, out int id) && Scene.StatusOf(id) != ArchetypeStatus.NotLoaded;

    /// <summary>The scene's archetype for a model, added (as a streamed one) the first time it is placed.</summary>
    private int ArchetypeFor(uint hash, int archetype, float fallbackRadius)
    {
        if (_archetypeIds.TryGetValue(hash, out int id))
        {
            return id;
        }

        string name = _world.NameOf(hash) ?? _names().Find(hash) ?? $"0x{hash:X8}";
        DrawableRef? drawable = archetype >= 0 && _world.Archetypes[archetype].Drawable is int d and >= 0 ? _world.Drawables[d] : _world.FindDrawable(hash);
        BoundingSphere bounds = archetype >= 0 && _world.Archetypes[archetype].SphereRadius > 0
            ? new BoundingSphere(_world.Archetypes[archetype].SphereCentre, _world.Archetypes[archetype].SphereRadius)
            : new BoundingSphere(Vector3.Zero, Math.Max(1, fallbackRadius));
        Func<CancellationToken, ArchetypeContent> load = drawable is { } found
            ? token => _loader.Load(found, name, token)
            : _ => throw new InvalidDataException($"{name}: no model was found for it.");
        id = Scene.Add(new Archetype(name, bounds, [float.PositiveInfinity], load));
        _archetypeIds[hash] = id;
        return id;
    }

    /// <summary>
    /// The scene archetype of a grass model: its own (not shared with placements of the same
    /// model), since grass casts no shadow.
    /// </summary>
    private int GrassArchetypeFor(uint hash)
    {
        if (_grassIds.TryGetValue(hash, out int id))
        {
            return id;
        }

        string name = _world.NameOf(hash) ?? _names().Find(hash) ?? $"0x{hash:X8}";
        int archetype = _world.FindArchetype(hash);
        DrawableRef? drawable = archetype >= 0 && _world.Archetypes[archetype].Drawable is int d and >= 0 ? _world.Drawables[d] : _world.FindDrawable(hash);
        BoundingSphere bounds = archetype >= 0 && _world.Archetypes[archetype].SphereRadius > 0
            ? new BoundingSphere(_world.Archetypes[archetype].SphereCentre, _world.Archetypes[archetype].SphereRadius)
            : new BoundingSphere(Vector3.Zero, 1.5f);
        Func<CancellationToken, ArchetypeContent> load = drawable is { } found
            ? token => _loader.Load(found, name, token)
            : _ => throw new InvalidDataException($"{name}: no model was found for it.");
        id = Scene.Add(new Archetype(name, bounds, [float.PositiveInfinity], load) { CastsShadows = false });
        _grassIds[hash] = id;
        return id;
    }

    private PropInstance[] ReadBatch(int batch)
    {
        if (_batches.TryGetValue(batch, out (PropInstance[] Props, long Pass) kept))
        {
            _batches[batch] = (kept.Props, _pass);
            return kept.Props;
        }

        PropInstance[] props = _world.ReadInstances(batch);
        _batches[batch] = (props, _pass);
        _keptProps += props.Length;
        return props;
    }

    private void TrimBatches()
    {
        if (_keptProps <= KeptProps)
        {
            return;
        }

        foreach (int batch in _batches.Where(b => b.Value.Pass < _pass).Select(b => b.Key).ToArray())
        {
            _keptProps -= _batches[batch].Props.Length;
            _batches.Remove(batch);
        }
    }
}
