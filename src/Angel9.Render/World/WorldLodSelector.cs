using System.Numerics;
using Angel9.Formats.World;

namespace Angel9.Render.World;

/// <summary>Something placed in the world that can be drawn and selected: a map entity or one prop of a batch.</summary>
/// <param name="Index">The entity's index in <see cref="WorldIndex.Entities"/>, or the prop's index among all instances.</param>
/// <param name="Batch">For a prop, its batch in <see cref="WorldIndex.Batches"/>; −1 for an entity.</param>
public readonly record struct WorldPlacement(bool IsProp, long Index, int Batch)
{
    public static WorldPlacement Entity(int index) => new(false, index, -1);

    public static WorldPlacement Prop(int batch, long instance) => new(true, instance, batch);

    public override string ToString() => IsProp ? $"prop {Index} of batch {Batch}" : $"entity {Index}";
}

/// <summary>What one selection pass chose to draw.</summary>
public sealed class LodSelection
{
    /// <summary>Entities to draw, by index.</summary>
    public List<int> Entities { get; } = [];

    /// <summary>Props to draw: batch and the prop's index within it.</summary>
    public List<(int Batch, int Instance)> Props { get; } = [];

    /// <summary>Stand-ins drawn closer than their switch distance because what replaces them has not loaded.</summary>
    public int HeldStandIns { get; internal set; }

    /// <summary>Of those, the ones in view (the others are culled).</summary>
    public int HeldInView { get; internal set; }

    /// <summary>Items tested against their distances.</summary>
    public int Candidates { get; internal set; }

    /// <summary>
    /// Entities whose models stand-ins in view wait for, with their distances: they must load even
    /// when nothing draws them (a middle rung) or they are out of view, or the stand-in stays drawn.
    /// </summary>
    public List<(int Entity, float Distance)> Waiting { get; } = [];

    /// <summary>Loaded middle rungs that stand-ins in view were handed over through; they must stay loaded though nothing draws them.</summary>
    public List<(int Entity, float Distance)> Kept { get; } = [];

    public void Clear()
    {
        Entities.Clear();
        Props.Clear();
        Waiting.Clear();
        Kept.Clear();
        HeldStandIns = 0;
        HeldInView = 0;
        Candidates = 0;
    }
}

/// <summary>
/// Chooses what to draw from a camera position, by the game's levels of detail. Every placement
/// is drawn inside a window of distances: up to its LOD distance, and, if something more
/// detailed replaces it close up, from that switch distance on. Entities switch to their LOD
/// children within their child LOD distance; a prop that is an entity's stand-in (most detailed
/// buildings' LOD parents are props of "_batchlod" batches) switches at its children's distance;
/// and a batch's coarser rungs ("_imposter", "_batch_slod") start where the finer rung at the
/// same spots ends. A stand-in stays drawn inside its window while what replaces it is not
/// ready yet, so streaming in leaves no holes. Thread-safe for one caller at a time.
/// </summary>
public sealed class WorldLodSelector
{
    /// <summary>Cell sizes for the distance grids: an item sits in cells at least as big as twice its reach.</summary>
    private static readonly float[] GridCells = [16, 32, 64, 128, 256, 512, 1024, 2048, 4096, 8192, 16384, 32768, 65536];

    /// <summary>When a placement says −1 and its archetype is unknown.</summary>
    private const float DefaultLodDistance = 150;

    /// <summary>How close a coarser rung's prop must be to a finer rung's to be the same spot.</summary>
    private const float SameSpot = 0.5f;

    private readonly WorldIndex _world;
    private readonly Func<int, PropInstance[]> _readBatch;
    private readonly float[] _entityFar;
    private readonly bool[] _entityDrawable;
    private readonly SpatialGrid _entityGrid;
    private readonly SpatialGrid _batchGrid;
    private readonly float[] _batchFar;
    private readonly float[] _rungNear;
    private readonly uint[] _rungFiner;
    private readonly int[] _childInstances;
    private readonly int[] _childStarts;
    private readonly int[] _childEntities;
    private readonly List<int> _candidates = [];

    /// <param name="readBatch">Reads a batch's props (the caller caches them).</param>
    public WorldLodSelector(WorldIndex world, Func<int, PropInstance[]> readBatch)
    {
        _world = world;
        _readBatch = readBatch;
        WorldEntity[] entities = world.Entities;

        _entityFar = new float[entities.Length];
        _entityDrawable = new bool[entities.Length];
        var centres = new Vector2[entities.Length];
        float[] reach = new float[entities.Length];
        for (int i = 0; i < entities.Length; i++)
        {
            float far = world.LodDistance(i);
            _entityFar[i] = far > 0 ? far : DefaultLodDistance;
            _entityDrawable[i] = entities[i].Kind != EntityKind.InteriorPlacement && world.DrawableOf(i) is not null;
            centres[i] = _entityDrawable[i] ? new Vector2(entities[i].Position.X, entities[i].Position.Y) : new Vector2(float.NaN);
            reach[i] = _entityFar[i];
        }

        _entityGrid = SpatialGrid.Build(centres, reach, GridCells);

        PropBatch[] batches = world.Batches;
        _batchFar = new float[batches.Length];
        _rungNear = new float[batches.Length];
        _rungFiner = new uint[batches.Length];
        Array.Fill(_rungNear, float.NaN);
        var batchCentres = new Vector2[batches.Length];
        float[] batchReach = new float[batches.Length];
        for (int b = 0; b < batches.Length; b++)
        {
            PropBatch batch = batches[b];
            _batchFar[b] = batch.LodDistance > 0 ? batch.LodDistance : DefaultLodDistance;
            bool drawable = batch.InstanceCount > 0 && (batch.Archetype >= 0 && world.Archetypes[batch.Archetype].Drawable >= 0 || world.FindDrawable(batch.ArchetypeHash) is not null);
            batchCentres[b] = drawable ? new Vector2((batch.Min.X + batch.Max.X) / 2, (batch.Min.Y + batch.Max.Y) / 2) : new Vector2(float.NaN);
            batchReach[b] = _batchFar[b] + (new Vector2(batch.Max.X - batch.Min.X, batch.Max.Y - batch.Min.Y).Length() / 2);
        }

        _batchGrid = SpatialGrid.Build(batchCentres, batchReach, GridCells);

        // Props that stand in for entities, with those entities, sorted by prop.
        var links = new List<(int Instance, int Entity)>();
        for (int i = 0; i < entities.Length; i++)
        {
            if (entities[i].ParentInstance >= 0)
            {
                links.Add((entities[i].ParentInstance, i));
            }
        }

        links.Sort();
        var keys = new List<int>();
        var starts = new List<int>();
        _childEntities = new int[links.Count];
        for (int k = 0; k < links.Count; k++)
        {
            if (k == 0 || links[k].Instance != links[k - 1].Instance)
            {
                keys.Add(links[k].Instance);
                starts.Add(k);
            }

            _childEntities[k] = links[k].Entity;
        }

        starts.Add(links.Count);
        _childInstances = [.. keys];
        _childStarts = [.. starts];
    }

    public WorldIndex World => _world;

    /// <summary>
    /// Fills <paramref name="selection"/> with what to draw from <paramref name="eye"/>.
    /// </summary>
    /// <param name="bias">Scales every LOD distance: 2 keeps detail twice as far.</param>
    /// <param name="isReady">
    /// Whether a model (by archetype hash) can be drawn now, or never will be: stand-ins wait for
    /// what replaces them until it is. Null treats everything as ready.
    /// </param>
    /// <param name="view">
    /// Where the camera looks. Only stand-ins in view get what they wait for loaded (out of view a
    /// held stand-in is culled, so it costs nothing and shows nothing); null counts all as in view.
    /// </param>
    public void Select(Vector3 eye, float bias, Func<uint, bool>? isReady, LodSelection selection, ViewCone? view = null)
    {
        selection.Clear();
        bias = Math.Max(0.05f, bias);
        WorldEntity[] entities = _world.Entities;

        _candidates.Clear();
        _entityGrid.Candidates(eye.X, eye.Y, eye.X, eye.Y, _candidates);
        selection.Candidates += _candidates.Count;
        foreach (int i in _candidates)
        {
            ref readonly WorldEntity e = ref entities[i];
            float distance = Vector3.Distance(e.Position, eye);
            if (distance > _entityFar[i] * bias)
            {
                continue;
            }

            if (e.NumChildren > 0 && distance < e.ChildLodDistance * bias && _world.Children(i).Length > 0)
            {
                bool seen = view is not { } cone || cone.Contains(e.Position, MathF.Max(e.Radius, 1));
                if (EntitiesReady(_world.Children(i), eye, bias, isReady, seen ? selection : null))
                {
                    continue; // its children are drawn instead
                }

                selection.HeldStandIns++;
                selection.HeldInView += seen ? 1 : 0;
            }

            selection.Entities.Add(i);
        }

        _candidates.Clear();
        _batchGrid.Candidates(eye.X, eye.Y, eye.X, eye.Y, _candidates);
        PropBatch[] batches = _world.Batches;
        foreach (int b in _candidates)
        {
            ref readonly PropBatch batch = ref batches[b];
            float far = _batchFar[b] * bias;
            Vector3 nearest = Vector3.Clamp(eye, batch.Min, batch.Max);
            if (Vector3.DistanceSquared(nearest, eye) > far * far)
            {
                continue;
            }

            PropInstance[] props = _readBatch(b);
            float rungNear = RungNear(b, props, isReady) * bias;
            selection.Candidates += props.Length;
            for (int k = 0; k < props.Length; k++)
            {
                float distance = Vector3.Distance(props[k].Position, eye);
                if (distance > far)
                {
                    continue;
                }

                if (distance < rungNear)
                {
                    continue; // the finer rung is drawn here
                }

                long instance = batch.FirstInstance + k;
                if (ChildrenOf(instance) is { Length: > 0 } children)
                {
                    float childFar = 0;
                    foreach (int c in children)
                    {
                        childFar = MathF.Max(childFar, _entityFar[c]);
                    }

                    if (distance < childFar * bias)
                    {
                        bool seen = view is not { } cone || cone.Contains(props[k].Position, 5);
                        if (EntitiesReady(children, eye, bias, isReady, seen ? selection : null))
                        {
                            continue; // the entities it stands in for are drawn instead
                        }

                        selection.HeldStandIns++;
                        selection.HeldInView += seen ? 1 : 0;
                    }
                }

                selection.Props.Add((b, k));
            }
        }
    }

    /// <summary>The entities a prop stands in for (their LOD parent is this prop), if any.</summary>
    public ReadOnlySpan<int> ChildrenOf(long instance)
    {
        if (instance > int.MaxValue)
        {
            return [];
        }

        int at = Array.BinarySearch(_childInstances, (int)instance);
        return at < 0 ? [] : _childEntities.AsSpan(_childStarts[at], _childStarts[at + 1] - _childStarts[at]);
    }

    /// <summary>The distance an entity is drawn to (its own, its archetype's, or a default).</summary>
    public float FarOf(int entity) => _entityFar[entity];

    /// <summary>
    /// Where a coarser rung of props starts: the LOD distance of the finer rung at the same spots,
    /// or 0 if there is none (or it cannot be drawn yet). Worked out once per batch.
    /// </summary>
    internal float RungNear(int b, PropInstance[] props, Func<uint, bool>? isReady)
    {
        if (float.IsNaN(_rungNear[b]))
        {
            (_rungNear[b], _rungFiner[b]) = FindFinerRung(b, props);
        }

        return _rungNear[b] > 0 && (isReady is null || _rungFiner[b] == 0 || isReady(_rungFiner[b])) ? _rungNear[b] : 0;
    }

    private (float Near, uint Finer) FindFinerRung(int b, PropInstance[] props)
    {
        PropBatch[] batches = _world.Batches;
        ref readonly PropBatch batch = ref batches[b];
        if (props.Length == 0 || batch.LodLevel is not (LodLevel.Lod or LodLevel.Slod1 or LodLevel.Slod2))
        {
            return (0, 0);
        }

        Vector3 spot = props[0].Position;
        var near = new List<int>();
        _world.QueryBatches(new WorldBox(spot - new Vector3(SameSpot), spot + new Vector3(SameSpot)), near);
        float best = 0;
        uint finer = 0;
        foreach (int c in near)
        {
            ref readonly PropBatch candidate = ref batches[c];
            if (c == b || !IsFiner(candidate.LodLevel, batch.LodLevel))
            {
                continue;
            }

            foreach (PropInstance prop in _readBatch(c))
            {
                if (Vector3.DistanceSquared(prop.Position, spot) <= SameSpot * SameSpot)
                {
                    if (candidate.LodDistance > best)
                    {
                        (best, finer) = (candidate.LodDistance, candidate.ArchetypeHash);
                    }

                    break;
                }
            }
        }

        return (best, finer);
    }

    private static bool IsFiner(LodLevel candidate, LodLevel than) => than switch
    {
        LodLevel.Lod => candidate is LodLevel.Hd or LodLevel.OrphanHd,
        LodLevel.Slod1 => candidate is LodLevel.Hd or LodLevel.OrphanHd or LodLevel.Lod,
        LodLevel.Slod2 => candidate is LodLevel.Hd or LodLevel.OrphanHd or LodLevel.Lod or LodLevel.Slod1,
        _ => false,
    };

    /// <summary>
    /// True if every child that would be drawn from here can be drawn now: a stand-in hands over
    /// one rung at a time. With <paramref name="selection"/> (the stand-in is in view), children
    /// not loaded yet go to <see cref="LodSelection.Waiting"/>, to be loaded though they may never
    /// be drawn (a middle rung its own children replace) or be out of view; loaded children that
    /// may be replaced go to <see cref="LodSelection.Kept"/>, so they are not evicted while the
    /// hand-over rests on them. Out of view nothing is loaded for it: a held stand-in there is culled.
    /// </summary>
    private bool EntitiesReady(ReadOnlySpan<int> children, Vector3 eye, float bias, Func<uint, bool>? isReady, LodSelection? selection)
    {
        if (isReady is null)
        {
            return true;
        }

        WorldEntity[] entities = _world.Entities;
        bool ready = true;
        foreach (int c in children)
        {
            ref readonly WorldEntity child = ref entities[c];
            float distance = Vector3.Distance(child.Position, eye);
            if (!_entityDrawable[c] || distance > _entityFar[c] * bias)
            {
                continue;
            }

            if (isReady(child.ArchetypeHash))
            {
                // A loaded middle rung that its own children replace is drawn by nobody; keep it.
                if (selection is not null && child.NumChildren > 0 && distance < child.ChildLodDistance * bias)
                {
                    selection.Kept.Add((c, distance));
                }

                continue;
            }

            ready = false;
            if (selection is null)
            {
                return false;
            }

            selection.Waiting.Add((c, distance));
        }

        return ready;
    }
}

/// <summary>
/// What the camera can see, as a cone around its view direction wide enough for the view's
/// corners and a margin, so a small turn does not reach outside it.
/// </summary>
public readonly record struct ViewCone(Vector3 Eye, Vector3 Forward, float HalfAngle)
{
    /// <summary>The cone of a view of <paramref name="fieldOfView"/> (vertical, radians) and <paramref name="aspect"/>, widened by <paramref name="margin"/> radians.</summary>
    public static ViewCone Of(Vector3 eye, Vector3 forward, float fieldOfView, float aspect, float margin = 0.35f)
    {
        float tan = MathF.Tan(fieldOfView / 2);
        float corner = MathF.Atan(tan * MathF.Sqrt(1 + (aspect * aspect)));
        return new ViewCone(eye, Vector3.Normalize(forward), MathF.Min(MathF.PI, corner + margin));
    }

    /// <summary>Whether any of a sphere is inside the cone (or holds the eye).</summary>
    public bool Contains(Vector3 center, float radius)
    {
        Vector3 to = center - Eye;
        float distance = to.Length();
        if (distance <= radius || HalfAngle >= MathF.PI)
        {
            return true;
        }

        float angle = MathF.Acos(Math.Clamp(Vector3.Dot(to / distance, Forward), -1, 1));
        return angle - MathF.Asin(Math.Min(1, radius / distance)) <= HalfAngle;
    }
}
