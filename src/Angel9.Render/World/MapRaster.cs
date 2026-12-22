using System.Buffers;
using System.Numerics;
using Angel9.Formats.World;

namespace Angel9.Render.World;

/// <summary>How the 2D map colours placements.</summary>
public enum MapStyle
{
    /// <summary>By level of detail: detailed, stand-ins, far stand-ins, props and interiors each in their colour, finer over coarser.</summary>
    Lod,

    /// <summary>How many placements there are per area, as a heat ramp.</summary>
    Density,

    /// <summary>By the height things stand at, shaded as relief.</summary>
    Height,
}

/// <summary>What the 2D map shows.</summary>
[Flags]
public enum MapLayers
{
    None = 0,

    /// <summary>Detailed entities (HD and orphan HD).</summary>
    Detailed = 1,

    /// <summary>LOD stand-ins.</summary>
    Lod = 2,

    /// <summary>Far stand-ins (SLOD1 to SLOD4).</summary>
    Slod = 4,

    /// <summary>Props of batches.</summary>
    Props = 8,

    /// <summary>Interiors' contents.</summary>
    Interiors = 16,

    /// <summary>Outlines of the map files (CMapData) of detailed entities, around their entities.</summary>
    MapFiles = 32,

    /// <summary>The open water (sea and lakes), under the placements.</summary>
    Water = 64,

    /// <summary>The land's relief from the game's height map: shaded slopes under the placements.</summary>
    Relief = 128,

    All = Detailed | Lod | Slod | Props | Interiors | MapFiles | Water | Relief,
}

/// <summary>
/// A view of the map: the world point at the centre, the scale, and the size in pixels. North
/// (+Y) is up and east (+X) right, so screen y grows southwards.
/// </summary>
public readonly record struct MapView(double CenterX, double CenterY, double MetresPerPixel, int Width, int Height)
{
    public const double MinMetresPerPixel = 0.05;
    public const double MaxMetresPerPixel = 200;

    public Vector2 ToScreen(double x, double y) =>
        new((float)(((x - CenterX) / MetresPerPixel) + (Width / 2.0)), (float)(((CenterY - y) / MetresPerPixel) + (Height / 2.0)));

    public (double X, double Y) ToWorld(double px, double py) =>
        (CenterX + ((px - (Width / 2.0)) * MetresPerPixel), CenterY - ((py - (Height / 2.0)) * MetresPerPixel));

    /// <summary>The world area the view covers (min x, min y, max x, max y).</summary>
    public (double X0, double Y0, double X1, double Y1) Area
    {
        get
        {
            (double x0, double y1) = ToWorld(0, 0);
            (double x1, double y0) = ToWorld(Width, Height);
            return (x0, y0, x1, y1);
        }
    }

    /// <summary>The same view zoomed by <paramref name="factor"/> (above 1 zooms in) about a screen point, which stays put.</summary>
    public MapView ZoomAbout(double factor, double px, double py)
    {
        double scale = Math.Clamp(MetresPerPixel / factor, MinMetresPerPixel, MaxMetresPerPixel);
        (double wx, double wy) = ToWorld(px, py);
        return this with
        {
            MetresPerPixel = scale,
            CenterX = wx - ((px - (Width / 2.0)) * scale),
            CenterY = wy + ((py - (Height / 2.0)) * scale),
        };
    }

    /// <summary>The view moved by a drag of (dx, dy) pixels: what was under the pointer stays under it.</summary>
    public MapView Pan(double dx, double dy) => this with { CenterX = CenterX - (dx * MetresPerPixel), CenterY = CenterY + (dy * MetresPerPixel) };

    /// <summary>A view of <paramref name="width"/> × <paramref name="height"/> pixels showing a whole area, with a margin.</summary>
    public static MapView Fit(Vector2 min, Vector2 max, int width, int height, double margin = 1.05)
    {
        double scale = Math.Max((max.X - min.X) / Math.Max(1, width), (max.Y - min.Y) / Math.Max(1, height)) * margin;
        return new MapView((min.X + max.X) / 2.0, (min.Y + max.Y) / 2.0, Math.Clamp(scale, MinMetresPerPixel, MaxMetresPerPixel), width, height);
    }
}

/// <summary>
/// Draws the world's placements top-down into a BGRA image, fast enough to redraw at every pan
/// and zoom. Every placement is a point or, once it covers a few pixels, its turned footprint
/// (its archetype's bounds). Footprints count less the bigger they are, so buildings and props
/// stand out against the kilometre-wide terrain and stand-in tiles; layers are laid finer over
/// coarser. Bands of rows are drawn in parallel. Thread-safe.
/// </summary>
public sealed class MapRaster
{
    /// <summary>Background colour (BGRA bytes as a uint, little-endian): a dark slate.</summary>
    public const uint Background = 0xFF1A1D23;

    /// <summary>The sea, and inland water, on the 2D map.</summary>
    public const uint SeaColor = 0xFF173247, LakeColor = 0xFF1D4157;

    /// <summary>Footprints up to this area (m²) count fully; bigger ones count less in proportion.</summary>
    public const float FullWeightArea = 900;

    private const int Layers = 5;
    private const int Channels = Layers + 1; // the layers' weights, then the density
    private const int MaxBands = 32;

    private static readonly Vector3[] LayerColors =
    [
        new(0.98f, 0.78f, 0.36f), // detailed: warm amber
        new(0.30f, 0.76f, 0.70f), // LOD: teal
        new(0.42f, 0.55f, 0.95f), // SLOD: blue
        new(0.52f, 0.84f, 0.42f), // props: green
        new(0.88f, 0.48f, 0.92f), // interiors: orchid
    ];

    /// <summary>Layers in the order they are laid down: coarse first, so finer ones cover them.</summary>
    private static readonly int[] PaintOrder = [2, 1, 3, 0, 4];

    /// <summary>How strongly a unit of weight shows, per layer.</summary>
    private static readonly float[] LayerGain = [1.5f, 0.55f, 0.7f, 0.45f, 1.5f];

    /// <summary>Zoomed in at least this far (metres per pixel), props are drawn one by one rather than as their batches' areas.</summary>
    public const double PropPointsBelow = 2.5;

    /// <summary>At most this many map file outlines are drawn.</summary>
    private const int MaxOutlines = 4000;

    private readonly WorldIndex _world;
    private readonly Item[] _items;
    private readonly (Vector2 Min, Vector2 Max)[] _mapFiles;

    public MapRaster(WorldIndex world)
    {
        _world = world;
        WorldEntity[] entities = world.Entities;
        PropBatch[] batches = world.Batches;
        var items = new Item[entities.Length + batches.Length];
        Parallel.For(0, entities.Length, i =>
        {
            ref readonly WorldEntity e = ref entities[i];
            int layer = LayerOf(e);
            Vector2 half, offset;
            if (e.Archetype >= 0)
            {
                ArchetypeDef a = world.Archetypes[e.Archetype];
                Vector3 size = (a.BoundsMax - a.BoundsMin) * 0.5f;
                Vector3 centre = (a.BoundsMax + a.BoundsMin) * 0.5f;
                half = new Vector2(MathF.Abs(size.X), MathF.Abs(size.Y)) * e.ScaleXY;
                offset = new Vector2(centre.X, centre.Y) * e.ScaleXY;
            }
            else
            {
                half = new Vector2(e.Radius * 0.7f);
                offset = Vector2.Zero;
            }

            (float sin, float cos) = MathF.SinCos(YawOf(e.Rotation));
            var centreWorld = new Vector2(e.Position.X + (offset.X * cos) - (offset.Y * sin), e.Position.Y + (offset.X * sin) + (offset.Y * cos));
            bool valid = layer != byte.MaxValue && float.IsFinite(centreWorld.X) && float.IsFinite(centreWorld.Y) && float.IsFinite(half.X) && float.IsFinite(half.Y) && half.X < 5000 && half.Y < 5000;
            float area = 4 * half.X * half.Y;
            items[i] = new Item(centreWorld, valid ? half : Vector2.Zero, cos, sin, e.Position.Z, valid ? (byte)layer : byte.MaxValue, AreaWeight(area));
        });

        Parallel.For(0, batches.Length, b =>
        {
            ref readonly PropBatch batch = ref batches[b];
            var min = new Vector2(batch.Min.X, batch.Min.Y);
            var max = new Vector2(batch.Max.X, batch.Max.Y);
            Vector2 half = (max - min) * 0.5f;
            float area = Math.Max(1, (max.X - min.X) * (max.Y - min.Y));
            bool valid = batch.InstanceCount > 0 && float.IsFinite(min.X) && float.IsFinite(max.Y) && half.X < 5000 && half.Y < 5000;

            // A batch stands for its props: its box is filled as densely as they are (one per 25 m² is full).
            float weight = Math.Clamp(batch.InstanceCount * 25f / area, 0.01f, 0.3f);
            items[entities.Length + b] = new Item((min + max) * 0.5f, valid ? half : Vector2.Zero, 1, 0, batch.Min.Z, valid ? (byte)3 : byte.MaxValue, weight, batch.InstanceCount);
        });

        _items = items;

        // Outlines only for the files of detailed entities: the stand-in files cover the same ground in big tiles.
        _mapFiles = new (Vector2, Vector2)[world.MapFiles.Length];
        for (int m = 0; m < world.MapFiles.Length; m++)
        {
            MapFile file = world.MapFiles[m];
            bool detailed = file.Space == MapSpace.World && file.EntityCount > 0 && DetailedShare(world, file) >= 0.5f;
            _mapFiles[m] = detailed
                ? (new Vector2(file.EntitiesMin.X, file.EntitiesMin.Y), new Vector2(file.EntitiesMax.X, file.EntitiesMax.Y))
                : (new Vector2(float.NaN), new Vector2(float.NaN));
        }

        Extent = MeasureExtent(items);
    }

    public WorldIndex World => _world;

    /// <summary>Where nearly all placements are (outliers left out): what "show the whole map" frames.</summary>
    public (Vector2 Min, Vector2 Max) Extent { get; }

    /// <summary>The layer an entity is drawn in (index into the layer colours), or 255 if none.</summary>
    public static int LayerOf(in WorldEntity e) => e.Kind switch
    {
        EntityKind.InteriorContent => 4,
        EntityKind.InteriorPlacement => byte.MaxValue,
        _ => e.LodLevel switch
        {
            LodLevel.Hd or LodLevel.OrphanHd => 0,
            LodLevel.Lod => 1,
            _ => 2,
        },
    };

    /// <summary>The flag of a layer index.</summary>
    public static MapLayers FlagOf(int layer) => layer switch
    {
        0 => MapLayers.Detailed,
        1 => MapLayers.Lod,
        2 => MapLayers.Slod,
        3 => MapLayers.Props,
        4 => MapLayers.Interiors,
        _ => MapLayers.None,
    };

    /// <summary>A layer's colour as sRGB bytes (for legends).</summary>
    public static (byte R, byte G, byte B) ColorOf(int layer)
    {
        Vector3 c = LayerColors[Math.Clamp(layer, 0, LayerColors.Length - 1)];
        return ((byte)(c.X * 255), (byte)(c.Y * 255), (byte)(c.Z * 255));
    }

    /// <summary>How much a footprint of <paramref name="area"/> m² counts: fully up to a big building, less beyond.</summary>
    public static float AreaWeight(float area) => area <= FullWeightArea ? 1 : FullWeightArea / area;

    /// <summary>The turn about Z of a rotation (radians).</summary>
    public static float YawOf(Quaternion q) => MathF.Atan2(2 * ((q.W * q.Z) + (q.X * q.Y)), 1 - (2 * ((q.Y * q.Y) + (q.Z * q.Z))));

    /// <summary>Draws <paramref name="view"/> into <paramref name="pixels"/> (BGRA, opaque, rows top to bottom).</summary>
    /// <param name="readBatch">Reads a batch's props (thread-safe, cached by the caller); with it, props are drawn one by one when zoomed in.</param>
    public void Render(MapView view, MapStyle style, MapLayers layers, uint[] pixels, Func<int, PropInstance[]>? readBatch = null, CancellationToken cancellationToken = default)
    {
        int width = view.Width, height = view.Height;
        if (width <= 0 || height <= 0 || pixels.Length < width * height)
        {
            throw new ArgumentException("The image is smaller than the view.", nameof(pixels));
        }

        int bands = Math.Clamp(Environment.ProcessorCount, 1, Math.Min(MaxBands, Math.Max(1, height / 8)));
        int bandRows = (height + bands - 1) / bands;
        bool[] shown = [.. Enumerable.Range(0, Layers).Select(l => (layers & FlagOf(l)) != 0)];
        var frame = new Frame((float)view.CenterX, (float)view.CenterY, (float)(1 / view.MetresPerPixel), width / 2f, height / 2f, width);
        bool propPoints = readBatch is not null && view.MetresPerPixel <= PropPointsBelow;
        int entityCount = _world.Entities.Length;

        // Each band collects the items that reach its rows, then draws them on its own.
        int chunks = Math.Max(1, Environment.ProcessorCount * 4);
        int chunkSize = (_items.Length + chunks - 1) / chunks;
        var chunkLists = new List<int>?[chunks][];
        var chunkBatches = new List<int>?[chunks];
        Parallel.For(0, chunks, new ParallelOptions { CancellationToken = cancellationToken }, chunk =>
        {
            var lists = new List<int>?[bands];
            int end = Math.Min(_items.Length, (chunk + 1) * chunkSize);
            for (int i = chunk * chunkSize; i < end; i++)
            {
                ref readonly Item item = ref _items[i];
                if (item.Layer == byte.MaxValue || !shown[item.Layer])
                {
                    continue;
                }

                float reach = MathF.Max(item.Half.X, item.Half.Y) * 1.4143f * frame.Scale;
                float px = ((item.Centre.X - frame.CenterX) * frame.Scale) + frame.HalfWidth, py = ((frame.CenterY - item.Centre.Y) * frame.Scale) + frame.HalfHeight;
                if (px + reach < -1 || px - reach > width + 1 || py + reach < -1 || py - reach > height + 1)
                {
                    continue;
                }

                if (propPoints && i >= entityCount)
                {
                    (chunkBatches[chunk] ??= []).Add(i - entityCount);
                    continue;
                }

                int b0 = Math.Clamp((int)((py - reach - 1) / bandRows), 0, bands - 1);
                int b1 = Math.Clamp((int)((py + reach + 1) / bandRows), 0, bands - 1);
                for (int b = b0; b <= b1; b++)
                {
                    (lists[b] ??= []).Add(i);
                }
            }

            chunkLists[chunk] = lists;
        });

        // Zoomed in, each prop is a point of its own.
        var bandPoints = new List<Vector3>[bands];
        for (int b = 0; b < bands; b++)
        {
            bandPoints[b] = [];
        }

        if (propPoints)
        {
            int[] visible = [.. chunkBatches.Where(l => l is not null).SelectMany(l => l!)];
            var read = new PropInstance[visible.Length][];
            Parallel.For(0, visible.Length, new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = 4 }, k =>
            {
                try
                {
                    read[k] = readBatch!(visible[k]);
                }
                catch (IOException)
                {
                    read[k] = [];
                }
            });

            foreach (PropInstance[] props in read)
            {
                foreach (PropInstance prop in props)
                {
                    float py = ((frame.CenterY - prop.Position.Y) * frame.Scale) + frame.HalfHeight;
                    int b = (int)(py / bandRows);
                    if ((uint)b < (uint)bands)
                    {
                        bandPoints[b].Add(prop.Position);
                    }
                }
            }
        }

        float[]? heights = style == MapStyle.Height ? ArrayPool<float>.Shared.Rent(width * height) : null;
        try
        {
            Parallel.For(0, bands, new ParallelOptions { CancellationToken = cancellationToken }, b =>
            {
                int top = b * bandRows, rows = Math.Min(bandRows, height - top);
                if (rows <= 0)
                {
                    return;
                }

                int size = width * rows;
                float[] accumulator = ArrayPool<float>.Shared.Rent(size * Channels);
                float[] ground = ArrayPool<float>.Shared.Rent(size);
                try
                {
                    Array.Clear(accumulator, 0, size * Channels);
                    Array.Fill(ground, float.NegativeInfinity, 0, size);
                    var band = new Band(accumulator, ground, top, rows);
                    foreach (List<int>?[] lists in chunkLists)
                    {
                        if (lists[b] is { } list)
                        {
                            foreach (int i in list)
                            {
                                Draw(in _items[i], band, frame);
                            }
                        }
                    }

                    foreach (Vector3 point in bandPoints[b])
                    {
                        var prop = new Item(new Vector2(point.X, point.Y), new Vector2(0.4f), 1, 0, point.Z, 3, 1.6f);
                        Draw(in prop, band, frame);
                    }

                    Resolve(style, band, width, pixels.AsSpan(top * width, size), heights is null ? default : heights.AsSpan(top * width, size));
                }
                finally
                {
                    ArrayPool<float>.Shared.Return(accumulator);
                    ArrayPool<float>.Shared.Return(ground);
                }
            });

            if (heights is not null)
            {
                Shade(pixels, heights, width, height, view.MetresPerPixel);
            }
        }
        finally
        {
            if (heights is not null)
            {
                ArrayPool<float>.Shared.Return(heights);
            }
        }

        if ((layers & MapLayers.Relief) != 0 && Relief is { } relief)
        {
            DrawRelief(view, relief, pixels);
        }

        if ((layers & MapLayers.Water) != 0 && Water is { } water)
        {
            DrawWater(view, water, pixels);
        }

        if ((layers & MapLayers.MapFiles) != 0)
        {
            DrawMapFiles(view, pixels);
        }
    }

    /// <summary>The open water to paint where no placement is (<see cref="MapLayers.Water"/>); null until it is read.</summary>
    public WaterMap? Water { get; set; }

    /// <summary>The game's height map, for <see cref="MapLayers.Relief"/>; null until it is read.</summary>
    public HeightMap? Relief { get; set; }

    /// <summary>
    /// Shades the land by its relief, lit from the north-west: open ground takes a muted colour by
    /// height, placements keep theirs but follow the slopes. Water (no height) is left alone.
    /// </summary>
    private static void DrawRelief(MapView view, HeightMap relief, uint[] pixels)
    {
        int width = view.Width, height = view.Height;
        Vector3 light = Vector3.Normalize(new Vector3(-1, 1, 1.2f));
        float step = MathF.Max(relief.CellSize.X, (float)view.MetresPerPixel);
        Parallel.For(0, height, py =>
        {
            for (int px = 0; px < width; px++)
            {
                (double wx, double wy) = view.ToWorld(px + 0.5, py + 0.5);
                float x = (float)wx, y = (float)wy;
                float h = relief.HeightAt(x, y);
                if (float.IsNaN(h))
                {
                    continue;
                }

                float east = Or(relief.HeightAt(x + step, y), h), west = Or(relief.HeightAt(x - step, y), h);
                float north = Or(relief.HeightAt(x, y + step), h), south = Or(relief.HeightAt(x, y - step), h);
                var normal = Vector3.Normalize(new Vector3((west - east) / (2 * step), (south - north) / (2 * step), 1));
                float shade = 0.55f + (0.65f * Math.Clamp(Vector3.Dot(normal, light), 0, 1));
                int at = (py * width) + px;
                uint c = pixels[at];
                if (c == Background)
                {
                    pixels[at] = Pack(ReliefColor(h) * shade);
                }
                else
                {
                    float f = float.Lerp(1, shade, 0.75f);
                    pixels[at] = (c & 0xFF000000) | (Scale(c, 16, f) << 16) | (Scale(c, 8, f) << 8) | Scale(c, 0, f);
                }
            }
        });

        static float Or(float value, float fallback) => float.IsNaN(value) ? fallback : value;

        static uint Scale(uint c, int shift, float f) => (uint)Math.Min(255, ((c >> shift) & 0xFF) * f);
    }

    /// <summary>Muted colours by height, dark enough that placements stand out on them.</summary>
    private static Vector3 ReliefColor(float h) => h switch
    {
        < 5 => new(0.16f, 0.21f, 0.18f),
        < 40 => Vector3.Lerp(new(0.16f, 0.21f, 0.18f), new(0.21f, 0.26f, 0.19f), (h - 5) / 35),
        < 150 => Vector3.Lerp(new(0.21f, 0.26f, 0.19f), new(0.29f, 0.28f, 0.22f), (h - 40) / 110),
        < 350 => Vector3.Lerp(new(0.29f, 0.28f, 0.22f), new(0.37f, 0.35f, 0.31f), (h - 150) / 200),
        _ => new(0.43f, 0.42f, 0.40f),
    };

    /// <summary>Paints the water quads into the pixels nothing was drawn on, so land stays on top (sea quads reach under beaches).</summary>
    private static void DrawWater(MapView view, WaterMap water, uint[] pixels)
    {
        int width = view.Width, height = view.Height;
        (double x0, double y0, double x1, double y1) = view.Area;
        Parallel.ForEach(water.Quads, quad =>
        {
            if (quad.MaxX < x0 || quad.MinX > x1 || quad.MaxY < y0 || quad.MinY > y1)
            {
                return;
            }

            Vector2 topLeft = view.ToScreen(quad.MinX, quad.MaxY), bottomRight = view.ToScreen(quad.MaxX, quad.MinY);
            int left = Math.Max(0, (int)MathF.Floor(topLeft.X)), right = Math.Min(width - 1, (int)MathF.Ceiling(bottomRight.X));
            int top = Math.Max(0, (int)MathF.Floor(topLeft.Y)), bottom = Math.Min(height - 1, (int)MathF.Ceiling(bottomRight.Y));
            for (int py = top; py <= bottom; py++)
            {
                for (int px = left; px <= right; px++)
                {
                    int at = (py * width) + px;
                    if (pixels[at] != Background)
                    {
                        continue;
                    }

                    (double wx, double wy) = view.ToWorld(px + 0.5, py + 0.5);
                    if (quad.Contains((float)wx, (float)wy))
                    {
                        pixels[at] = quad.Z <= WaterQuad.SeaLevel + 0.01f ? SeaColor : LakeColor;
                    }
                }
            }
        });
    }

    /// <summary>
    /// What a click at a screen point hits: the smallest footprint holding the point, or else the
    /// nearest placement within <paramref name="radiusPixels"/>. Props count only when zoomed in
    /// far enough to tell them apart.
    /// </summary>
    public WorldPlacement? HitTest(MapView view, double px, double py, MapLayers layers, float radiusPixels = 7, Func<int, PropInstance[]>? readBatch = null)
    {
        (double wx, double wy) = view.ToWorld(px, py);
        float radius = (float)(radiusPixels * view.MetresPerPixel);
        var point = new Vector2((float)wx, (float)wy);
        var found = new List<int>();
        _world.QueryEntities(WorldBox.Area(point.X - radius, point.Y - radius, point.X + radius, point.Y + radius), found);
        WorldPlacement? inside = null, nearest = null;
        float insideScore = float.MaxValue, nearestDistance = float.MaxValue;
        double pixelArea = view.MetresPerPixel * view.MetresPerPixel;
        foreach (int i in found)
        {
            ref readonly Item item = ref _items[i];
            if (item.Layer == byte.MaxValue || (layers & FlagOf(item.Layer)) == 0)
            {
                continue;
            }

            Vector2 local = Local(item, point);
            float area = 4 * item.Half.X * item.Half.Y;

            // Finer layers win over coarser ones holding the same point; then the smaller footprint.
            float score = (Priority(item.Layer) * 1e9f) + area;
            if (MathF.Abs(local.X) <= item.Half.X && MathF.Abs(local.Y) <= item.Half.Y && area / pixelArea >= 6 && score < insideScore)
            {
                (inside, insideScore) = (WorldPlacement.Entity(i), score);
            }

            Vector3 position = _world.Entities[i].Position;
            float distance = Vector2.Distance(point, new Vector2(position.X, position.Y));
            if (distance <= radius && distance < nearestDistance)
            {
                (nearest, nearestDistance) = (WorldPlacement.Entity(i), distance);
            }
        }

        if ((layers & MapLayers.Props) != 0 && readBatch is not null && view.MetresPerPixel <= PropPointsBelow)
        {
            var batches = new List<int>();
            _world.QueryBatches(new WorldBox(new Vector3(point.X - radius, point.Y - radius, float.NegativeInfinity), new Vector3(point.X + radius, point.Y + radius, float.PositiveInfinity)), batches);
            foreach (int b in batches)
            {
                // Coarser rungs stand in for finer props at the same spot: the finer one wins a tie.
                float penalty = _world.Batches[b].LodLevel switch
                {
                    LodLevel.Hd or LodLevel.OrphanHd => 0,
                    LodLevel.Lod => radius * 0.3f,
                    _ => radius * 0.6f,
                };
                PropInstance[] props = readBatch(b);
                for (int k = 0; k < props.Length; k++)
                {
                    float distance = Vector2.Distance(point, new Vector2(props[k].Position.X, props[k].Position.Y));
                    if (distance <= radius && distance + penalty < nearestDistance)
                    {
                        (nearest, nearestDistance) = (WorldPlacement.Prop(b, _world.Batches[b].FirstInstance + k), distance + penalty);
                    }
                }
            }
        }

        // A point close to the click beats a footprint it merely lies in, so small things on big ones can be picked.
        return nearest is not null && nearestDistance <= radius * 0.6f ? nearest : inside ?? nearest;
    }

    /// <summary>An entity's footprint corners in world space (for outlining the selection).</summary>
    public Vector2[] Footprint(int entity)
    {
        ref readonly Item item = ref _items[entity];
        (float hx, float hy) = (item.Half.X, item.Half.Y);
        Vector2[] local = [new(-hx, -hy), new(hx, -hy), new(hx, hy), new(-hx, hy)];
        var corners = new Vector2[4];
        for (int k = 0; k < 4; k++)
        {
            corners[k] = item.Centre + new Vector2((local[k].X * item.Cos) - (local[k].Y * item.Sin), (local[k].X * item.Sin) + (local[k].Y * item.Cos));
        }

        return corners;
    }

    /// <summary>The ground height near a point, from the detailed placements there; null if there are none.</summary>
    public float? GroundNear(float x, float y, float radius = 60)
    {
        var found = new List<int>();
        _world.QueryEntities(WorldBox.Area(x - radius, y - radius, x + radius, y + radius), found);
        float[] heights = [.. found.Where(i => _items[i].Layer is 0 or 1 && _items[i].Weight >= 0.25f).Select(i => _world.Entities[i].Position.Z)];
        if (heights.Length == 0)
        {
            return null;
        }

        Array.Sort(heights);
        return heights[heights.Length / 4];
    }

    private static int Priority(byte layer) => layer switch
    {
        4 => 0,
        0 => 1,
        3 => 2,
        1 => 3,
        _ => 4,
    };

    private static float DetailedShare(WorldIndex world, MapFile file)
    {
        int detailed = 0;
        int end = Math.Min(world.Entities.Length, file.FirstEntity + file.EntityCount);
        for (int i = file.FirstEntity; i < end; i++)
        {
            detailed += world.Entities[i].LodLevel is LodLevel.Hd or LodLevel.OrphanHd ? 1 : 0;
        }

        return file.EntityCount == 0 ? 0 : detailed / (float)file.EntityCount;
    }

    private static Vector2 Local(in Item item, Vector2 point)
    {
        Vector2 d = point - item.Centre;
        return new Vector2((d.X * item.Cos) + (d.Y * item.Sin), (-d.X * item.Sin) + (d.Y * item.Cos));
    }

    private static void Draw(in Item item, Band band, Frame frame)
    {
        float px = ((item.Centre.X - frame.CenterX) * frame.Scale) + frame.HalfWidth, py = ((frame.CenterY - item.Centre.Y) * frame.Scale) + frame.HalfHeight;
        float hx = item.Half.X * frame.Scale, hy = item.Half.Y * frame.Scale;

        // Each placement adds one unit of density, spread over the pixels it covers.
        float pixels = Math.Max(1, 4 * hx * hy);
        float density = item.Count / pixels;
        if (hx < 1.2f && hy < 1.2f)
        {
            int x = (int)MathF.Floor(px), y = (int)MathF.Floor(py) - band.Top;
            if ((uint)x < (uint)frame.Width && (uint)y < (uint)band.Rows)
            {
                Add(band, (y * frame.Width) + x, item, item.Weight * Math.Clamp(4 * hx * hy, 0.4f, 1), item.Count);
            }

            return;
        }

        // A turned rectangle: scan its bounding rows, keep pixels whose centres fall inside.
        float reachX = MathF.Abs(hx * item.Cos) + MathF.Abs(hy * item.Sin), reachY = MathF.Abs(hx * item.Sin) + MathF.Abs(hy * item.Cos);
        int y0 = Math.Max(band.Top, (int)MathF.Floor(py - reachY)), y1 = Math.Min(band.Top + band.Rows - 1, (int)MathF.Ceiling(py + reachY));
        int x0 = Math.Max(0, (int)MathF.Floor(px - reachX)), x1 = Math.Min(frame.Width - 1, (int)MathF.Ceiling(px + reachX));
        bool any = false;
        for (int y = y0; y <= y1; y++)
        {
            float dy = (y + 0.5f) - py;
            int row = (y - band.Top) * frame.Width;
            for (int x = x0; x <= x1; x++)
            {
                float dx = (x + 0.5f) - px;

                // Screen y points south, so the turn goes the other way.
                float lx = (dx * item.Cos) - (dy * item.Sin), ly = (-dx * item.Sin) - (dy * item.Cos);
                if (MathF.Abs(lx) <= hx && MathF.Abs(ly) <= hy)
                {
                    Add(band, row + x, item, item.Weight, density);
                    any = true;
                }
            }
        }

        if (!any)
        {
            int x = (int)MathF.Floor(px), y = (int)MathF.Floor(py) - band.Top;
            if ((uint)x < (uint)frame.Width && (uint)y < (uint)band.Rows)
            {
                Add(band, (y * frame.Width) + x, item, item.Weight * 0.5f, item.Count);
            }
        }
    }

    private static void Add(Band band, int at, in Item item, float weight, float density)
    {
        int c = at * Channels;
        band.Accumulator[c + item.Layer] += weight;
        band.Accumulator[c + Layers] += density;

        // Height from what stands on the ground (not kilometre-wide tiles).
        if (item.Weight >= 0.25f && item.Layer is 0 or 1 or 3 && item.Z > band.Ground[at])
        {
            band.Ground[at] = item.Z;
        }
    }

    private static void Resolve(MapStyle style, Band band, int width, Span<uint> output, Span<float> heights)
    {
        float[] a = band.Accumulator;
        for (int i = 0; i < output.Length; i++)
        {
            int c = i * Channels;
            float total = a[c] + a[c + 1] + a[c + 2] + a[c + 3] + a[c + 4];
            if (total <= 0)
            {
                output[i] = Background;
                if (!heights.IsEmpty)
                {
                    heights[i] = float.NaN;
                }

                continue;
            }

            Vector3 color = new(0x23 / 255f, 0x1D / 255f, 0x1A / 255f);
            switch (style)
            {
                case MapStyle.Density:
                    {
                        // Placements per pixel, on a log scale from one in a few hundred pixels to dozens per pixel.
                        float t = Math.Clamp((MathF.Log2(a[c + Layers] + 1e-6f) + 9) / 14, 0, 1);
                        color = Vector3.Lerp(color, Heat(t), Math.Clamp(0.25f + (t * 1.5f), 0, 1));
                        break;
                    }

                case MapStyle.Height:
                    {
                        float ground = band.Ground[i];
                        if (float.IsNegativeInfinity(ground))
                        {
                            // Only big tiles here: a faint hint of land.
                            color = Vector3.Lerp(color, new Vector3(0.30f, 0.34f, 0.36f), Math.Clamp(total * 0.8f, 0, 0.5f));
                            heights[i] = float.NaN;
                        }
                        else
                        {
                            color = Elevation(ground);
                            heights[i] = ground;
                        }

                        break;
                    }

                default:
                    foreach (int layer in PaintOrder)
                    {
                        float w = a[c + layer];
                        if (w > 0)
                        {
                            color = Vector3.Lerp(color, LayerColors[layer], 1 - MathF.Exp(-w * LayerGain[layer]));
                        }
                    }

                    break;
            }

            output[i] = Pack(color);
        }
    }

    /// <summary>Lights the height image from the north-west, as relief maps are.</summary>
    private static void Shade(uint[] output, float[] heights, int width, int height, double metresPerPixel)
    {
        float cell = (float)Math.Max(metresPerPixel, 0.05);
        Vector3 light = Vector3.Normalize(new Vector3(-1, 1, 1.4f));
        Parallel.For(0, height, y =>
        {
            for (int x = 0; x < width; x++)
            {
                int i = (y * width) + x;
                float h = heights[i];
                if (float.IsNaN(h))
                {
                    continue;
                }

                float west = Sample(x - 1, y, h), east = Sample(x + 1, y, h), north = Sample(x, y - 1, h), south = Sample(x, y + 1, h);
                var normal = Vector3.Normalize(new Vector3((west - east) / (2 * cell), (south - north) / (2 * cell), 1));
                float factor = 0.45f + (0.75f * Math.Clamp(Vector3.Dot(normal, light), 0, 1));
                uint c = output[i];
                output[i] = (c & 0xFF000000)
                    | ((uint)Math.Min(255, ((c >> 16) & 0xFF) * factor) << 16)
                    | ((uint)Math.Min(255, ((c >> 8) & 0xFF) * factor) << 8)
                    | (uint)Math.Min(255, (c & 0xFF) * factor);
            }
        });

        float Sample(int x, int y, float fallback)
        {
            if ((uint)x >= (uint)width || (uint)y >= (uint)height)
            {
                return fallback;
            }

            float v = heights[(y * width) + x];
            return float.IsNaN(v) ? fallback : v;
        }
    }

    private void DrawMapFiles(MapView view, uint[] output)
    {
        int width = view.Width, height = view.Height;
        (double x0, double y0, double x1, double y1) = view.Area;
        const uint Line = 0x705B6B8A; // translucent steel blue
        int drawn = 0;
        foreach ((Vector2 min, Vector2 max) in _mapFiles)
        {
            if (float.IsNaN(min.X) || max.X < x0 || min.X > x1 || max.Y < y0 || min.Y > y1 || drawn >= MaxOutlines)
            {
                continue;
            }

            Vector2 a = view.ToScreen(min.X, max.Y), b = view.ToScreen(max.X, min.Y);
            float w = b.X - a.X, h = b.Y - a.Y;
            if (w < 24 || h < 24 || w > width * 0.7f || h > height * 0.7f)
            {
                continue; // too small to read, or about as big as the view
            }

            drawn++;
            int left = (int)a.X, right = (int)b.X, upper = (int)a.Y, lower = (int)b.Y;
            for (int x = Math.Max(0, left); x <= Math.Min(width - 1, right); x++)
            {
                Over(output, width, height, x, upper, Line);
                Over(output, width, height, x, lower, Line);
            }

            for (int y = Math.Max(0, upper + 1); y < Math.Min(height, lower); y++)
            {
                Over(output, width, height, left, y, Line);
                Over(output, width, height, right, y, Line);
            }
        }
    }

    private static void Over(uint[] output, int width, int height, int x, int y, uint color)
    {
        if ((uint)x >= (uint)width || (uint)y >= (uint)height)
        {
            return;
        }

        int i = (y * width) + x;
        uint under = output[i];
        float a = (color >> 24) / 255f;
        uint Mix(int shift) => (uint)((((color >> shift) & 0xFF) * a) + (((under >> shift) & 0xFF) * (1 - a))) << shift;
        output[i] = 0xFF000000 | Mix(16) | Mix(8) | Mix(0);
    }

    private static uint Pack(Vector3 c) =>
        0xFF000000 | ((uint)(Math.Clamp(c.X, 0, 1) * 255) << 16) | ((uint)(Math.Clamp(c.Y, 0, 1) * 255) << 8) | (uint)(Math.Clamp(c.Z, 0, 1) * 255);

    private static Vector3 Heat(float t) => t switch
    {
        < 0.25f => Vector3.Lerp(new(0.18f, 0.10f, 0.45f), new(0.55f, 0.15f, 0.60f), t / 0.25f),
        < 0.5f => Vector3.Lerp(new(0.55f, 0.15f, 0.60f), new(0.95f, 0.35f, 0.25f), (t - 0.25f) / 0.25f),
        < 0.75f => Vector3.Lerp(new(0.95f, 0.35f, 0.25f), new(1.00f, 0.80f, 0.25f), (t - 0.5f) / 0.25f),
        _ => Vector3.Lerp(new(1.00f, 0.80f, 0.25f), new(1.00f, 1.00f, 0.90f), (t - 0.75f) / 0.25f),
    };

    private static Vector3 Elevation(float z) => z switch
    {
        < 0 => new(0.22f, 0.38f, 0.58f),
        < 8 => Vector3.Lerp(new(0.32f, 0.55f, 0.44f), new(0.45f, 0.62f, 0.40f), z / 8),
        < 40 => Vector3.Lerp(new(0.45f, 0.62f, 0.40f), new(0.76f, 0.72f, 0.46f), (z - 8) / 32),
        < 150 => Vector3.Lerp(new(0.76f, 0.72f, 0.46f), new(0.72f, 0.55f, 0.42f), (z - 40) / 110),
        _ => Vector3.Lerp(new(0.72f, 0.55f, 0.42f), new(0.96f, 0.96f, 0.96f), Math.Clamp((z - 150) / 400, 0, 1)),
    };

    private static (Vector2 Min, Vector2 Max) MeasureExtent(Item[] items)
    {
        var xs = new List<float>();
        var ys = new List<float>();
        for (int i = 0; i < items.Length; i += 7)
        {
            if (items[i].Layer is 0 or 1 or 3)
            {
                xs.Add(items[i].Centre.X);
                ys.Add(items[i].Centre.Y);
            }
        }

        if (xs.Count == 0)
        {
            return (new Vector2(-1000), new Vector2(1000));
        }

        xs.Sort();
        ys.Sort();
        int low = xs.Count / 1000, high = xs.Count - 1 - (xs.Count / 1000);
        return (new Vector2(xs[low], ys[low]), new Vector2(xs[high], ys[high]));
    }

    /// <summary>One placement as the map draws it: footprint centre, half size, turn, height, layer, weight, and how many placements it stands for.</summary>
    private readonly record struct Item(Vector2 Centre, Vector2 Half, float Cos, float Sin, float Z, byte Layer, float Weight, float Count = 1);

    private readonly record struct Frame(float CenterX, float CenterY, float Scale, float HalfWidth, float HalfHeight, int Width);

    private readonly record struct Band(float[] Accumulator, float[] Ground, int Top, int Rows);
}
