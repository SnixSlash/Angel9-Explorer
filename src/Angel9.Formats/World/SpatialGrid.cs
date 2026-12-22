using System.Numerics;

namespace Angel9.Formats.World;

/// <summary>
/// A loose grid over the XY plane at several cell sizes, for finding items (spheres or boxes
/// reduced to a centre and a radius) near a box. Each item goes into the finest level whose cells
/// are at least its diameter, in the cell holding its centre, so a query only has to widen its
/// box by half a cell per level. Small things in a big world (a 10 cm can and a 4 km terrain
/// stand-in) both cost little. Immutable once built; safe to query from several threads.
/// </summary>
public sealed class SpatialGrid
{
    /// <summary>Cell sizes in metres, finest first.</summary>
    public static readonly float[] DefaultCellSizes = [64, 256, 1024, 4096, 16384, 65536];

    private const int CellBias = 1 << 27;

    internal SpatialGrid(float[] cellSizes, float[] reach, long[] keys, int[] starts, int[] items)
    {
        CellSizes = cellSizes;
        Reach = reach;
        Keys = keys;
        Starts = starts;
        Items = items;
    }

    internal float[] CellSizes { get; }

    /// <summary>How far past its cell an item of each level may reach: half a cell, or more on the last level.</summary>
    internal float[] Reach { get; }

    /// <summary>Occupied cells, sorted: level, then cell x, then cell y.</summary>
    internal long[] Keys { get; }

    /// <summary>Where each cell's items start in <see cref="Items"/>; one more entry than <see cref="Keys"/>.</summary>
    internal int[] Starts { get; }

    internal int[] Items { get; }

    public int Count => Items.Length;

    /// <summary>Builds a grid over items given by centre and radius (non-finite ones are left out).</summary>
    public static SpatialGrid Build(ReadOnlySpan<Vector2> centres, ReadOnlySpan<float> radii, float[]? cellSizes = null)
    {
        cellSizes ??= DefaultCellSizes;
        var keyed = new (long Key, int Item)[centres.Length];
        float[] reach = [.. cellSizes.Select(size => size / 2)];
        int used = 0;
        for (int i = 0; i < centres.Length; i++)
        {
            Vector2 c = centres[i];
            float radius = radii[i];
            if (!float.IsFinite(c.X) || !float.IsFinite(c.Y) || MathF.Abs(c.X) > 1e7f || MathF.Abs(c.Y) > 1e7f)
            {
                continue;
            }

            radius = float.IsFinite(radius) ? MathF.Max(0, radius) : 0;
            int level = LevelFor(cellSizes, radius);
            reach[level] = MathF.Max(reach[level], radius);
            keyed[used++] = (KeyOf(cellSizes, level, c), i);
        }

        Array.Sort(keyed, 0, used, Comparer<(long Key, int Item)>.Create((a, b) => a.Key != b.Key ? a.Key.CompareTo(b.Key) : a.Item.CompareTo(b.Item)));
        var keys = new List<long>();
        var starts = new List<int>();
        int[] items = new int[used];
        for (int i = 0; i < used; i++)
        {
            if (i == 0 || keyed[i].Key != keyed[i - 1].Key)
            {
                keys.Add(keyed[i].Key);
                starts.Add(i);
            }

            items[i] = keyed[i].Item;
        }

        starts.Add(used);
        return new SpatialGrid(cellSizes, reach, [.. keys], [.. starts], items);
    }

    /// <summary>
    /// Adds to <paramref name="into"/> every item whose cell could put it within the box (in XY);
    /// the caller tests each candidate exactly. Items are listed once each.
    /// </summary>
    public void Candidates(float minX, float minY, float maxX, float maxY, List<int> into)
    {
        for (int level = 0; level < CellSizes.Length; level++)
        {
            float size = CellSizes[level];
            float reach = Reach[level];
            int x0 = Cell(minX - reach, size), x1 = Cell(maxX + reach, size);
            int y0 = Cell(minY - reach, size), y1 = Cell(maxY + reach, size);
            for (int x = x0; x <= x1; x++)
            {
                long first = Key(level, x, y0), last = Key(level, x, y1);
                int at = LowerBound(first);
                while (at < Keys.Length && Keys[at] <= last)
                {
                    for (int i = Starts[at]; i < Starts[at + 1]; i++)
                    {
                        into.Add(Items[i]);
                    }

                    at++;
                }
            }
        }
    }

    private int LowerBound(long key)
    {
        int low = 0, high = Keys.Length;
        while (low < high)
        {
            int middle = (low + high) >>> 1;
            if (Keys[middle] < key)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }

    private static int LevelFor(float[] cellSizes, float radius)
    {
        for (int level = 0; level < cellSizes.Length - 1; level++)
        {
            if (radius * 2 <= cellSizes[level])
            {
                return level;
            }
        }

        return cellSizes.Length - 1;
    }

    private static int Cell(float value, float size) => (int)Math.Clamp(MathF.Floor(value / size), -CellBias + 1, CellBias - 1);

    private static long KeyOf(float[] cellSizes, int level, Vector2 centre) =>
        Key(level, Cell(centre.X, cellSizes[level]), Cell(centre.Y, cellSizes[level]));

    private static long Key(int level, int x, int y) => ((long)level << 56) | ((long)(x + CellBias) << 28) | (uint)(y + CellBias);
}
