using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using Angel9.Formats.Metadata;

namespace Angel9.Formats.World;

/// <summary>
/// One grass instance as placed (rage::fwGrassInstanceListDef::InstanceData, 16 bytes stored):
/// where it stands, the ground's normal under it, its colour and its size.
/// </summary>
/// <param name="Color">0xRRGGBB: the colour stored with the instance (the ground's, it seems).</param>
/// <param name="Tilt">
/// The stored NormalX and NormalY bytes as −1 to 1. In the game's files they stay under 0.2 even
/// on steep ground, so they are not the ground's normal in this reading; what they are is open.
/// </param>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public readonly record struct GrassInstance(Vector3 Position, uint Color, Vector2 Tilt, float Scale);

/// <summary>A grass batch's instances with what places them: its box, the size range and how far they lean with the ground.</summary>
public sealed record GrassBatchInstances(uint ArchetypeHash, Vector3 Min, Vector3 Max, Vector2 ScaleRange, float OrientToTerrain, GrassInstance[] Instances);

/// <summary>
/// Reads the instances of a map file's grass batches. The world index only counts them (there
/// are hundreds of millions), so they are read from the map file when wanted, near the camera.
/// Each instance stores its position as three 16-bit fractions of the batch's box, two bytes named
/// NormalX and NormalY, an RGB colour and a scale byte that picks a size within the batch's scale
/// range.
/// </summary>
public static class GrassReader
{
    /// <summary>The stored instance, if the schema does not name its fields.</summary>
    public const int InstanceSize = 16;

    /// <summary>
    /// Every grass batch of a map resource, in the order the map lists them (the world index's
    /// order); an empty array if it has none. A batch whose instances cannot be read has none.
    /// </summary>
    public static GrassBatchInstances[] Read(MetaView view)
    {
        int mapBlock = MapResourceReader.FindBlock(view, MapSchema.MapData);
        StructLayout? mapLayout = view.Layout(MapSchema.MapData);
        StructLayout? layout = view.Layout(MapSchema.GrassBatch);
        if (mapBlock == 0 || mapLayout is null || layout is null)
        {
            return [];
        }

        ReadOnlySpan<byte> map = view.Data(mapBlock);
        if (map.Length < mapLayout.Size
            || mapLayout.Field(MapSchema.InstancedData) is not { Type: MetaTypes.Struct } instanced
            || view.Layout(instanced.Reference) is not { } instancedLayout
            || instanced.Offset + instancedLayout.Size > map.Length
            || instancedLayout.Field(MapSchema.GrassInstanceList) is not { } list
            || !view.TryArray(map.Slice(instanced.Offset, instancedLayout.Size), list, out int block, out int offset, out int count)
            || count == 0)
        {
            return [];
        }

        ReadOnlySpan<byte> records = view.Data(block);
        if (offset + ((long)count * layout.Size) > records.Length)
        {
            return [];
        }

        (int Min, int Max)? box = MapResourceReader.BoxOffsets(view, layout);
        int archetype = layout.Field(MapSchema.ArchetypeName)?.Offset ?? -1;
        int scaleRange = layout.Field(MapSchema.ScaleRange)?.Offset ?? -1;
        int orient = layout.Field(MapSchema.OrientToTerrain)?.Offset ?? -1;
        MetaFieldLayout? instances = layout.Field(MapSchema.InstanceList);
        StructLayout? instanceLayout = instances is null ? null : view.Layout(MapSchema.GrassInstance);
        Offsets at = Offsets.Of(instanceLayout);

        var result = new GrassBatchInstances[count];
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> record = records.Slice(offset + (i * layout.Size), layout.Size);
            uint hash = archetype >= 0 ? BinaryPrimitives.ReadUInt32LittleEndian(record[archetype..]) : 0;
            Vector3 min = box is { } b ? MapResourceReader.ReadVector3(record[b.Min..]) : default;
            Vector3 max = box is { } c ? MapResourceReader.ReadVector3(record[c.Max..]) : default;
            Vector2 range = scaleRange >= 0 ? new Vector2(F(record, scaleRange), F(record, scaleRange + 4)) : Vector2.One;
            float lean = orient >= 0 ? F(record, orient) : 1;
            GrassInstance[] placed = [];
            if (instances is { } field && view.TryArray(record, field, out int ib, out int io, out int ic) && ic > 0)
            {
                ReadOnlySpan<byte> data = view.Data(ib);
                if (io + ((long)ic * at.Size) <= data.Length)
                {
                    placed = Decode(data.Slice(io, ic * at.Size), ic, at, min, max, range);
                }
            }

            result[i] = new GrassBatchInstances(hash, min, max, range, lean, placed);
        }

        return result;
    }

    /// <summary>One stored instance, decoded within its batch's box and scale range.</summary>
    public static GrassInstance Decode(ReadOnlySpan<byte> stored, Vector3 min, Vector3 max, Vector2 scaleRange) =>
        Decode(stored, Offsets.Of(null), min, max, scaleRange);

    private static GrassInstance[] Decode(ReadOnlySpan<byte> data, int count, Offsets at, Vector3 min, Vector3 max, Vector2 range)
    {
        var placed = new GrassInstance[count];
        for (int k = 0; k < count; k++)
        {
            placed[k] = Decode(data.Slice(k * at.Size, at.Size), at, min, max, range);
        }

        return placed;
    }

    private static GrassInstance Decode(ReadOnlySpan<byte> r, Offsets at, Vector3 min, Vector3 max, Vector2 range)
    {
        var fraction = new Vector3(
            BinaryPrimitives.ReadUInt16LittleEndian(r[at.Position..]),
            BinaryPrimitives.ReadUInt16LittleEndian(r[(at.Position + 2)..]),
            BinaryPrimitives.ReadUInt16LittleEndian(r[(at.Position + 4)..])) / 65535f;
        var tilt = new Vector2((r[at.NormalX] / 127.5f) - 1, (r[at.NormalY] / 127.5f) - 1);
        uint color = ((uint)r[at.Color] << 16) | ((uint)r[at.Color + 1] << 8) | r[at.Color + 2];
        float scale = float.Lerp(range.X, range.Y, r[at.Scale] / 255f);
        return new GrassInstance(min + (fraction * (max - min)), color, tilt, scale);
    }

    private static float F(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadSingleLittleEndian(data[at..]);

    /// <summary>Where each field of the stored instance is: the schema's, or the layout seen in the game's files.</summary>
    private readonly record struct Offsets(int Size, int Position, int NormalX, int NormalY, int Color, int Scale)
    {
        public static Offsets Of(StructLayout? layout) => new(
            layout is { Size: >= InstanceSize } ? layout.Size : InstanceSize,
            Offset(layout, MapSchema.GrassPosition, 0),
            Offset(layout, MapSchema.NormalX, 6),
            Offset(layout, MapSchema.NormalY, 7),
            Offset(layout, MapSchema.Color, 8),
            Offset(layout, MapSchema.Scale, 11));

        private static int Offset(StructLayout? layout, uint name, int otherwise) => layout?.Field(name)?.Offset ?? otherwise;
    }
}
