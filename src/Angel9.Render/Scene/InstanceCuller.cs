using System.Numerics;

namespace Angel9.Render.Scene;

/// <summary>A run of visible instances of one archetype drawn at one level of detail.</summary>
/// <param name="First">Index of the run's first entry in <see cref="CullResult.Visible"/>.</param>
public readonly record struct DrawRange(int Archetype, int Lod, int First, int Count);

/// <summary>What a frame draws: instance indices grouped into runs, and what it needs loaded.</summary>
public sealed class CullResult
{
    /// <summary>Instance indices (into the snapshot) in draw order.</summary>
    public uint[] Visible { get; internal set; } = [];

    public int VisibleCount { get; internal set; }

    public List<DrawRange> Ranges { get; } = [];

    /// <summary>Archetypes with visible instances whose content is not on the GPU, with the nearest such instance's distance.</summary>
    public List<(int Archetype, float Distance)> Missing { get; } = [];

    /// <summary>Instances tested, and those outside the view or past their last level's distance.</summary>
    public int Tested { get; internal set; }

    public int Culled { get; internal set; }
}

/// <summary>
/// Frustum culling and level-of-detail choice on the CPU, in parallel for big scenes. Each
/// instance's world sphere is tested against the view; survivors pick a level by distance and
/// are grouped by archetype and level, so each group is one instanced draw.
/// </summary>
public static class InstanceCuller
{
    /// <summary>Below this many instances the work stays on the calling thread.</summary>
    public const int ParallelThreshold = 16384;

    /// <param name="isResident">Whether an archetype's content is on the GPU; others are reported in <see cref="CullResult.Missing"/>.</param>
    /// <param name="levelsOf">How many levels of detail a resident archetype has (levels past these are clamped).</param>
    /// <param name="minAngularRadius">Instances whose bounding sphere looks smaller than this (radius over distance) are left out: they would cover a pixel or so.</param>
    /// <param name="residentOnly">Skips archetypes that are not resident outright, without reporting them missing (shadow passes).</param>
    public static void Cull(SceneSnapshot scene, in CameraView view, LodPolicy policy, Func<int, bool> isResident, Func<int, int> levelsOf, CullResult result, float minAngularRadius = 0, bool residentOnly = false)
    {
        result.Ranges.Clear();
        result.Missing.Clear();
        int archetypes = scene.Archetypes.Count;
        var frustum = new Frustum(view.ViewProjection);
        Vector3 eye = view.Eye;

        // Per archetype: visible instances in level buckets. Resident flags are read up front
        // (on this thread), since callers' bookkeeping is not thread-safe.
        bool[] resident = new bool[archetypes];
        int[] levels = new int[archetypes];
        for (int a = 0; a < archetypes; a++)
        {
            resident[a] = isResident(a);
            levels[a] = resident[a] ? Math.Max(1, levelsOf(a)) : 1;
        }

        var buckets = new List<uint>[archetypes][];
        var nearest = new float[archetypes];
        var culled = new int[archetypes];
        void Work(int a)
        {
            (int first, int count) = scene.Ranges[a];
            nearest[a] = float.PositiveInfinity;
            if (count == 0 || (residentOnly && !resident[a]))
            {
                return;
            }

            ReadOnlySpan<float> distances = scene.Archetypes[a].LodDistances;
            List<uint>[] perLevel = new List<uint>[levels[a]];
            int gone = 0;
            ReadOnlySpan<Vector4> spheres = scene.Spheres.AsSpan(first, count);
            for (int i = 0; i < spheres.Length; i++)
            {
                Vector4 s = spheres[i];
                var center = new Vector3(s.X, s.Y, s.Z);
                if (!frustum.Intersects(center, s.W))
                {
                    gone++;
                    continue;
                }

                float centreDistance = Vector3.Distance(center, eye);
                if (s.W < centreDistance * minAngularRadius)
                {
                    gone++;
                    continue;
                }

                float distance = MathF.Max(0, centreDistance - s.W);
                int lod = policy.Select(distance, distances);
                if (lod < 0)
                {
                    gone++;
                    continue;
                }

                nearest[a] = MathF.Min(nearest[a], distance);
                if (!resident[a])
                {
                    continue;
                }

                lod = Math.Min(lod, perLevel.Length - 1);
                (perLevel[lod] ??= []).Add((uint)(first + i));
            }

            culled[a] = gone;
            buckets[a] = perLevel;
        }

        if (scene.Instances.Length >= ParallelThreshold && archetypes > 1)
        {
            Parallel.For(0, archetypes, Work);
        }
        else
        {
            for (int a = 0; a < archetypes; a++)
            {
                Work(a);
            }
        }

        int total = 0;
        for (int a = 0; a < archetypes; a++)
        {
            if (buckets[a] is { } perLevel)
            {
                foreach (List<uint>? bucket in perLevel)
                {
                    total += bucket?.Count ?? 0;
                }
            }
        }

        if (result.Visible.Length < total)
        {
            result.Visible = new uint[Math.Max(total, result.Visible.Length * 2)];
        }

        int next = 0;
        int culledTotal = 0;
        for (int a = 0; a < archetypes; a++)
        {
            culledTotal += culled[a];
            if (!resident[a] && float.IsFinite(nearest[a]))
            {
                result.Missing.Add((a, nearest[a]));
            }

            if (buckets[a] is not { } perLevel)
            {
                continue;
            }

            for (int lod = 0; lod < perLevel.Length; lod++)
            {
                if (perLevel[lod] is not { Count: > 0 } bucket)
                {
                    continue;
                }

                bucket.CopyTo(result.Visible, next);
                result.Ranges.Add(new DrawRange(a, lod, next, bucket.Count));
                next += bucket.Count;
            }
        }

        result.VisibleCount = next;
        result.Tested = scene.Instances.Length;
        result.Culled = culledTotal;
    }
}
