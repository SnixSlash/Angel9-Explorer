using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using Angel9.Formats.Metadata;
using Angel9.Formats.Resources;
using Angel9.Formats.World;

namespace Angel9.Render.World;

/// <summary>A grass instance to draw: its model, where it stands, which way it turns, its size and colour (0xRRGGBB).</summary>
public readonly record struct GrassPlacement(uint ArchetypeHash, Vector3 Position, float Yaw, float Scale, uint Color);

/// <summary>
/// Grass near the camera. The world has hundreds of millions of grass instances, counted but not
/// kept: the batches within reach have their map files read on a thread of their own (nearest
/// first), and each pass places their instances within <see cref="Reach"/> of the camera, every
/// one up to <see cref="FullFrom"/> and fewer and fewer beyond. Files out of reach are let go once
/// more than <see cref="KeptInstances"/> instances are held.
/// </summary>
public sealed class GrassField : IDisposable
{
    /// <summary>Grass is drawn this close to the camera at most.</summary>
    public const float Reach = 90;

    /// <summary>Every instance is drawn this close; farther ones thin out to none at <see cref="Reach"/>.</summary>
    public const float FullFrom = 45;

    /// <summary>Batches drawn farther than this are distant cover (imposters, the sea floor), not grass.</summary>
    public const float MaxLodDistance = 600;

    /// <summary>Instances held at most before files out of reach are let go (24 bytes each).</summary>
    public const long KeptInstances = 3_000_000;

    private const float Cell = 128;

    private readonly WorldIndex _world;
    private readonly IWorldArchiveSource _archives;
    private readonly Dictionary<(int, int), int[]> _cells = [];
    private readonly ConcurrentDictionary<int, GrassBatchInstances[]> _files = new();
    private readonly Dictionary<int, int> _lastUsed = [];
    private readonly int[] _seen;
    private readonly Thread _thread;
    private readonly AutoResetEvent _wake = new(false);
    private readonly Lock _gate = new();
    private List<(int File, float Distance)> _wanted = [];
    private long _held;
    private int _pass;
    private volatile bool _stopping;

    public GrassField(WorldIndex world, IWorldArchiveSource archives)
    {
        _world = world;
        _archives = archives;
        _seen = new int[world.GrassBatches.Length];
        var cells = new Dictionary<(int, int), List<int>>();
        for (int b = 0; b < world.GrassBatches.Length; b++)
        {
            ref readonly GrassBatch batch = ref world.GrassBatches[b];
            if (batch.InstanceCount == 0 || batch.LodDistance >= MaxLodDistance)
            {
                continue;
            }

            int x0 = (int)MathF.Floor(batch.Min.X / Cell), x1 = (int)MathF.Floor(batch.Max.X / Cell);
            int y0 = (int)MathF.Floor(batch.Min.Y / Cell), y1 = (int)MathF.Floor(batch.Max.Y / Cell);
            for (int y = y0; y <= y1; y++)
            {
                for (int x = x0; x <= x1; x++)
                {
                    (cells.TryGetValue((x, y), out List<int>? list) ? list : cells[(x, y)] = []).Add(b);
                }
            }
        }

        foreach (((int, int) key, List<int> list) in cells)
        {
            _cells[key] = [.. list];
        }

        _thread = new Thread(Run) { IsBackground = true, Name = "Angel9 grass reading", Priority = ThreadPriority.BelowNormal };
        _thread.Start();
    }

    /// <summary>Raised on the reading thread when map files' grass has been read.</summary>
    public event Action? Loaded;

    /// <summary>Map files whose grass is held, and their instances.</summary>
    public (int Files, long Instances) Held => (_files.Count, Interlocked.Read(ref _held));

    /// <summary>Map files within reach whose grass is still to be read.</summary>
    public int Waiting
    {
        get
        {
            lock (_gate)
            {
                return _wanted.Count(w => !_files.ContainsKey(w.File));
            }
        }
    }

    /// <summary>
    /// Adds the grass to draw around <paramref name="eye"/> to <paramref name="into"/>, from the
    /// files read so far, and asks for those still missing. Called on one thread (the streamer's).
    /// </summary>
    public void Collect(Vector3 eye, List<GrassPlacement> into)
    {
        _pass++;
        var wanted = new List<(int File, float Distance)>();
        GrassBatch[] batches = _world.GrassBatches;
        int x0 = (int)MathF.Floor((eye.X - Reach) / Cell), x1 = (int)MathF.Floor((eye.X + Reach) / Cell);
        int y0 = (int)MathF.Floor((eye.Y - Reach) / Cell), y1 = (int)MathF.Floor((eye.Y + Reach) / Cell);
        for (int cy = y0; cy <= y1; cy++)
        {
            for (int cx = x0; cx <= x1; cx++)
            {
                if (!_cells.TryGetValue((cx, cy), out int[]? list))
                {
                    continue;
                }

                foreach (int b in list)
                {
                    if (_seen[b] == _pass)
                    {
                        continue;
                    }

                    _seen[b] = _pass;
                    ref readonly GrassBatch batch = ref batches[b];
                    float reach = batch.LodDistance > 0 ? MathF.Min(Reach, batch.LodDistance) : Reach;
                    float distance = Vector3.Distance(Vector3.Clamp(eye, batch.Min, batch.Max), eye);
                    if (distance >= reach)
                    {
                        continue;
                    }

                    if (!_files.TryGetValue(batch.MapFile, out GrassBatchInstances[]? read))
                    {
                        wanted.Add((batch.MapFile, distance));
                        continue;
                    }

                    _lastUsed[batch.MapFile] = _pass;
                    int k = b - _world.MapFiles[batch.MapFile].FirstGrass;
                    if ((uint)k < (uint)read.Length)
                    {
                        Place(b, batch.ArchetypeHash, read[k].Instances, eye, reach, into);
                    }
                }
            }
        }

        lock (_gate)
        {
            _wanted = wanted;
        }

        if (wanted.Count > 0)
        {
            _wake.Set();
        }

        Trim();
    }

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
    }

    /// <summary>A number from 0 to 1 that stays with an instance, for thinning and turning it.</summary>
    public static float Noise(int batch, int instance)
    {
        uint h = ((uint)batch * 0x9E3779B1u) ^ ((uint)instance * 0x85EBCA77u);
        h ^= h >> 15;
        h *= 0x2C1B3C6Du;
        h ^= h >> 12;
        h *= 0x297A2D39u;
        h ^= h >> 15;
        return (h >> 8) / 16777216f;
    }

    /// <summary>Whether an instance this far away is drawn: all up to <see cref="FullFrom"/> (or half the reach), then fewer, none at <paramref name="reach"/>.</summary>
    public static bool Keeps(float distance, float reach, float noise)
    {
        if (distance >= reach)
        {
            return false;
        }

        float from = MathF.Min(FullFrom, reach * 0.5f);
        return distance <= from || noise < (reach - distance) / (reach - from);
    }

    private static void Place(int batch, uint archetype, GrassInstance[] instances, Vector3 eye, float reach, List<GrassPlacement> into)
    {
        float reachSquared = reach * reach;
        for (int i = 0; i < instances.Length; i++)
        {
            ref readonly GrassInstance g = ref instances[i];
            float squared = Vector3.DistanceSquared(g.Position, eye);
            if (squared >= reachSquared)
            {
                continue;
            }

            float noise = Noise(batch, i);
            if (Keeps(MathF.Sqrt(squared), reach, noise))
            {
                into.Add(new GrassPlacement(archetype, g.Position, noise * MathF.Tau * 7, g.Scale, g.Color));
            }
        }
    }

    private void Trim()
    {
        if (Interlocked.Read(ref _held) <= KeptInstances)
        {
            return;
        }

        // Every file not placed from in this pass goes, read for a place the camera has left or not.
        foreach (int file in _files.Keys)
        {
            if (_lastUsed.GetValueOrDefault(file) < _pass && _files.TryRemove(file, out GrassBatchInstances[]? gone))
            {
                Interlocked.Add(ref _held, -gone.Sum(g => (long)g.Instances.Length));
                _lastUsed.Remove(file);
            }
        }
    }

    private void Run()
    {
        var view = new MetaView();
        var since = Stopwatch.StartNew();
        while (!_stopping)
        {
            int file = -1;
            lock (_gate)
            {
                float best = float.PositiveInfinity;
                foreach ((int f, float d) in _wanted)
                {
                    if (d < best && !_files.ContainsKey(f))
                    {
                        best = d;
                        file = f;
                    }
                }
            }

            if (file < 0)
            {
                _wake.WaitOne(TimeSpan.FromMilliseconds(250));
                continue;
            }

            GrassBatchInstances[] read = ReadFile(file, view);
            Interlocked.Add(ref _held, read.Sum(g => (long)g.Instances.Length));
            _files[file] = read;

            // Files arrive in bursts on the way in: the streamer hears every 100 ms at most, and
            // once more when nothing is left to read.
            bool more;
            lock (_gate)
            {
                more = _wanted.Exists(w => !_files.ContainsKey(w.File));
            }

            if (!more || since.ElapsedMilliseconds > 100)
            {
                since.Restart();
                Loaded?.Invoke();
            }
        }
    }

    /// <summary>The grass of one map file, with the batches not drawn near the camera left empty; nothing if it cannot be read.</summary>
    private GrassBatchInstances[] ReadFile(int file, MetaView view)
    {
        MapFile map = _world.MapFiles[file];
        try
        {
            if (_archives.Open(map.Archive) is not { } archive || archive.EntryAt(map.EntryOffset) is not { } entry
                || !view.Open(ResourceAssembler.Assemble(archive.Source, archive.Index, entry)))
            {
                return [];
            }

            GrassBatchInstances[] read = GrassReader.Read(view);
            if (read.Length != map.GrassCount)
            {
                return [];
            }

            for (int k = 0; k < read.Length; k++)
            {
                GrassBatch known = _world.GrassBatches[map.FirstGrass + k];
                if (known.ArchetypeHash != read[k].ArchetypeHash)
                {
                    return [];
                }

                if (known.LodDistance >= MaxLodDistance)
                {
                    read[k] = read[k] with { Instances = [] };
                }
            }

            return read;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException)
        {
            Trace.TraceWarning($"Grass: {ex.Message}");
            return [];
        }
    }
}
