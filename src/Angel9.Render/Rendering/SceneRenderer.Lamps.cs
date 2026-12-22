using System.Numerics;
using Angel9.Render.Gpu;
using Angel9.Render.Scene;
using Silk.NET.WebGPU;
using Buffer = Silk.NET.WebGPU.Buffer;

namespace Angel9.Render.Rendering;

/// <summary>
/// Lamps that light surfaces at night: the lamps lit at this hour within a few hundred metres
/// are sorted into a grid of 16 m cells around the camera, and each fragment adds the lamps of
/// its cell (a world-space "tiled" light list). Built on the CPU when the camera has moved a few
/// metres or the lamps changed.
/// </summary>
public sealed unsafe partial class SceneRenderer
{
    private const float LampCell = 16;
    private const int LampCells = 48;
    private const int LampsPerCell = 32;
    private const float LampReach = 380;
    private const float FarBucket = 128;

    private sealed class LampGrid(GpuDevice device) : IDisposable
    {
        private readonly List<int>[] _cellLists = [.. Enumerable.Range(0, LampCells * LampCells).Select(_ => new List<int>())];
        private readonly List<LampPoint> _chosen = [];
        private Dictionary<(int, int), List<int>> _farBuckets = [];
        private LampPoint[] _far = [];
        private int _farVersion = -1;
        private LampPoint[]? _near;
        private Vector2 _center = new(float.NaN);
        private int _hour = -1;
        private ulong _lampCapacity, _cellCapacity, _indexCapacity;

        public Buffer* Lamps { get; private set; }

        public Buffer* Cells { get; private set; }

        public Buffer* Indices { get; private set; }

        /// <summary>xy: the grid's south-west corner, z: cell size, w: cells per side (0 when off).</summary>
        public Vector4 Grid { get; private set; }

        /// <summary>Lamps in the grid now.</summary>
        public int Count { get; private set; }

        /// <summary>Makes the (tiny) buffers so the frame's bind group can be made before any lamp is.</summary>
        public void EnsureBuffers()
        {
            if (Lamps is null)
            {
                Grow(1, 1, 1);
            }
        }

        /// <summary>
        /// Builds the grid again if it needs to be; returns true when a buffer was made again (the
        /// frame's bind group must follow).
        /// </summary>
        public bool Update(RenderScene scene, SceneSnapshot snapshot, Vector3 eye, int hour, bool on)
        {
            if (!on)
            {
                Grid = default;
                _near = null;
                return false;
            }

            if (scene.LampsVersion != _farVersion)
            {
                _farVersion = scene.LampsVersion;
                _far = scene.Lamps;
                _farBuckets = [];
                for (int i = 0; i < _far.Length; i++)
                {
                    var key = ((int)MathF.Floor(_far[i].Position.X / FarBucket), (int)MathF.Floor(_far[i].Position.Y / FarBucket));
                    (_farBuckets.TryGetValue(key, out List<int>? list) ? list : _farBuckets[key] = []).Add(i);
                }

                _center = new Vector2(float.NaN);
            }

            var here = new Vector2(eye.X, eye.Y);
            if (ReferenceEquals(snapshot.Lamps, _near) && hour == _hour && Vector2.Distance(here, _center) < LampCell / 2)
            {
                return false;
            }

            _near = snapshot.Lamps;
            _hour = hour;
            _center = here;
            var origin = new Vector2(MathF.Floor(eye.X / LampCell) - (LampCells / 2), MathF.Floor(eye.Y / LampCell) - (LampCells / 2)) * LampCell;
            uint bit = 1u << hour;

            // The lamps lit now and near enough: the scene's own near the camera, and far ones by bucket.
            _chosen.Clear();
            foreach (LampPoint lamp in snapshot.Lamps)
            {
                if ((lamp.Hours & bit) != 0 && Vector2.DistanceSquared(new Vector2(lamp.Position.X, lamp.Position.Y), here) < LampReach * LampReach)
                {
                    _chosen.Add(lamp);
                }
            }

            int b0x = (int)MathF.Floor((eye.X - LampReach) / FarBucket), b1x = (int)MathF.Floor((eye.X + LampReach) / FarBucket);
            int b0y = (int)MathF.Floor((eye.Y - LampReach) / FarBucket), b1y = (int)MathF.Floor((eye.Y + LampReach) / FarBucket);
            for (int bx = b0x; bx <= b1x; bx++)
            {
                for (int by = b0y; by <= b1y; by++)
                {
                    if (_farBuckets.TryGetValue((bx, by), out List<int>? list))
                    {
                        foreach (int i in list)
                        {
                            if ((_far[i].Hours & bit) != 0)
                            {
                                _chosen.Add(_far[i]);
                            }
                        }
                    }
                }
            }

            foreach (List<int> cell in _cellLists)
            {
                cell.Clear();
            }

            for (int i = 0; i < _chosen.Count; i++)
            {
                LampPoint lamp = _chosen[i];
                int x0 = (int)MathF.Floor((lamp.Position.X - lamp.Radius - origin.X) / LampCell), x1 = (int)MathF.Floor((lamp.Position.X + lamp.Radius - origin.X) / LampCell);
                int y0 = (int)MathF.Floor((lamp.Position.Y - lamp.Radius - origin.Y) / LampCell), y1 = (int)MathF.Floor((lamp.Position.Y + lamp.Radius - origin.Y) / LampCell);
                for (int y = Math.Max(0, y0); y <= Math.Min(LampCells - 1, y1); y++)
                {
                    for (int x = Math.Max(0, x0); x <= Math.Min(LampCells - 1, x1); x++)
                    {
                        List<int> cell = _cellLists[(y * LampCells) + x];
                        if (cell.Count < LampsPerCell)
                        {
                            cell.Add(i);
                        }
                    }
                }
            }

            int total = _cellLists.Sum(c => c.Count);
            uint[] cells = new uint[LampCells * LampCells * 2];
            uint[] indices = new uint[Math.Max(1, total)];
            int next = 0;
            for (int c = 0; c < _cellLists.Length; c++)
            {
                cells[c * 2] = (uint)next;
                cells[(c * 2) + 1] = (uint)_cellLists[c].Count;
                foreach (int i in _cellLists[c])
                {
                    indices[next++] = (uint)i;
                }
            }

            bool remade = Grow(_chosen.Count, cells.Length / 2, indices.Length);
            if (_chosen.Count > 0)
            {
                Rendering.Gpu.Write<LampPoint>(device, Lamps, 0, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_chosen));
            }

            Rendering.Gpu.Write<uint>(device, Cells, 0, cells);
            Rendering.Gpu.Write<uint>(device, Indices, 0, indices);
            Count = _chosen.Count;
            Grid = new Vector4(origin, LampCell, LampCells);
            return remade;
        }

        public void Dispose()
        {
            Rendering.Gpu.Release(device, Lamps);
            Rendering.Gpu.Release(device, Cells);
            Rendering.Gpu.Release(device, Indices);
        }

        private bool Grow(int lamps, int cells, int indices)
        {
            bool remade = false;
            ulong lampBytes = (ulong)Math.Max(1, lamps) * LampPoint.Bytes, cellBytes = (ulong)Math.Max(1, cells) * 8, indexBytes = (ulong)Math.Max(1, indices) * 4;
            if (Lamps is null || lampBytes > _lampCapacity)
            {
                Rendering.Gpu.Release(device, Lamps);
                _lampCapacity = Math.Max(lampBytes, _lampCapacity * 2);
                Lamps = Rendering.Gpu.CreateBuffer(device, BufferUsage.Storage | BufferUsage.CopyDst, _lampCapacity, "lamps");
                remade = true;
            }

            if (Cells is null || cellBytes > _cellCapacity)
            {
                Rendering.Gpu.Release(device, Cells);
                _cellCapacity = Math.Max(cellBytes, _cellCapacity * 2);
                Cells = Rendering.Gpu.CreateBuffer(device, BufferUsage.Storage | BufferUsage.CopyDst, _cellCapacity, "lamp cells");
                remade = true;
            }

            if (Indices is null || indexBytes > _indexCapacity)
            {
                Rendering.Gpu.Release(device, Indices);
                _indexCapacity = Math.Max(indexBytes, _indexCapacity * 2);
                Indices = Rendering.Gpu.CreateBuffer(device, BufferUsage.Storage | BufferUsage.CopyDst, _indexCapacity, "lamp indices");
                remade = true;
            }

            return remade;
        }
    }
}
