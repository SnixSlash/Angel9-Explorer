using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using Angel9.Core.Hashing;
using Angel9.Formats.Resources;

namespace Angel9.Formats.Metadata;

/// <summary>One field as a resource's embedded schema lays it out.</summary>
/// <param name="NameHash">joaat of the field name as written; <see cref="MetaField.ElementDescriptor"/> for an element descriptor.</param>
/// <param name="Element">For containers, the index (in the struct's field list) of the descriptor of their elements.</param>
public readonly record struct MetaFieldLayout(uint NameHash, int Offset, byte Type, byte Subcode, ushort Element, uint Reference);

/// <summary>
/// A struct's layout from a resource's embedded schema. Resources whose schema rows for a struct
/// are byte for byte the same share one instance, so readers can remember what they worked out
/// about a layout by reference.
/// </summary>
public sealed class StructLayout
{
    internal StructLayout(uint hash, int size, ImmutableArray<MetaFieldLayout> fields)
    {
        Hash = hash;
        Size = size;
        Fields = fields;
    }

    public uint Hash { get; }

    public int Size { get; }

    public ImmutableArray<MetaFieldLayout> Fields { get; }

    /// <summary>The named field (element descriptors are skipped), or null.</summary>
    public MetaFieldLayout? Field(uint nameHash)
    {
        foreach (MetaFieldLayout field in Fields)
        {
            if (field.NameHash == nameHash && nameHash != MetaField.ElementDescriptor)
            {
                return field;
            }
        }

        return null;
    }

    /// <summary>The descriptor of a container field's elements, or null.</summary>
    public MetaFieldLayout? ElementOf(MetaFieldLayout container) =>
        container.Element < Fields.Length && Fields[container.Element].NameHash == MetaField.ElementDescriptor ? Fields[container.Element] : null;
}

/// <summary>A row of a 0DRP resource's block table.</summary>
/// <param name="Type">The struct hash of the records in the block, or a field kind for plain values.</param>
/// <param name="Pointer">System (0x50000000…) or graphics (0x60000000…) address of the data.</param>
public readonly record struct MetaBlockRow(uint Type, int Size, ulong Pointer);

/// <summary>
/// A light, reusable view of a 0DRP metadata resource for passes over many of them: the block
/// table, and on request the layout of single structs from the resource's own schema. Unlike
/// <see cref="MetaResource"/> it builds no field lists for structs nobody asks about, and shares
/// layouts between resources. Header facts as <see cref="MetaResource"/> gives them; checked on
/// the full install (2026-11-27, see docs/format-notes.md).
/// </summary>
public sealed class MetaView
{
    private static readonly ConcurrentDictionary<(uint Hash, int Size, int Count, uint Checksum), StructLayout> Layouts = new();

    private readonly List<MetaBlockRow> _blocks = [];
    private ResourceData _resource = new(ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty);
    private int _structTable;
    private int _structCount;

    /// <summary>The resource the view was last opened on.</summary>
    public ResourceData Resource => _resource;

    public IReadOnlyList<MetaBlockRow> Blocks => _blocks;

    /// <summary>
    /// Graphics bytes the blocks need: the furthest end of a block in the graphics part. More than
    /// <see cref="ResourceData.Graphics"/> holds when that part was not found as zlib streams.
    /// </summary>
    public int GraphicsNeeded { get; private set; }

    /// <summary>True if the resource starts like 0DRP metadata.</summary>
    public static bool LooksLikeMeta(ReadOnlySpan<byte> system) => MetaResource.LooksLikeMeta(system);

    /// <summary>
    /// The block types listed in a resource's block table, read from the start of its system part
    /// alone (usually its first block). Returns false when the table lies past <paramref name="head"/>.
    /// </summary>
    public static bool TryReadBlockTypes(ReadOnlySpan<byte> head, List<uint> types)
    {
        types.Clear();
        if (!LooksLikeMeta(head))
        {
            return false;
        }

        int count = BinaryPrimitives.ReadUInt16LittleEndian(head[0x4C..]);
        ulong pointer = BinaryPrimitives.ReadUInt64LittleEndian(head[0x38..]);
        if (count == 0)
        {
            return true;
        }

        if (!ResourceData.IsSystemPointer(pointer) || (long)(pointer - ResourceData.SystemBase) + (count * 16L) > head.Length)
        {
            return false;
        }

        int table = (int)(pointer - ResourceData.SystemBase);
        for (int i = 0; i < count; i++)
        {
            types.Add(BinaryPrimitives.ReadUInt32LittleEndian(head[(table + (i * 16))..]));
        }

        return true;
    }

    /// <summary>Opens the view on a resource. Returns false if it is not 0DRP metadata.</summary>
    /// <exception cref="InvalidDataException">It says it is, but its tables do not fit.</exception>
    public bool Open(ResourceData resource)
    {
        _blocks.Clear();
        _structTable = _structCount = 0;
        GraphicsNeeded = 0;
        _resource = resource;
        if (!LooksLikeMeta(resource.System.Span))
        {
            return false;
        }

        _structCount = resource.U16(0x48);
        int blockCount = resource.U16(0x4C);
        if (_structCount > 0)
        {
            _structTable = resource.Pointer(0x28, _structCount * 32);
        }

        if (blockCount > 0)
        {
            int table = resource.Pointer(0x38, blockCount * 16);
            for (int i = 0; i < blockCount; i++)
            {
                int row = table + (i * 16);
                var block = new MetaBlockRow(resource.U32(row), (int)resource.U32(row + 4), resource.U64(row + 8));
                _blocks.Add(block);
                if (block.Size > 0 && ResourceData.IsGraphicsPointer(block.Pointer))
                {
                    long end = (long)(block.Pointer - ResourceData.GraphicsBase) + block.Size;
                    GraphicsNeeded = (int)Math.Min(int.MaxValue, Math.Max(GraphicsNeeded, end));
                }
            }
        }

        return true;
    }

    /// <summary>True if some block holds records of this struct (or values of this kind).</summary>
    public bool HasBlockOfType(uint type)
    {
        foreach (MetaBlockRow block in _blocks)
        {
            if (block.Type == type)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>A block's bytes (numbers from 1), or an empty span when its part is missing or it is out of range.</summary>
    public ReadOnlySpan<byte> Data(int number)
    {
        if (number < 1 || number > _blocks.Count)
        {
            return [];
        }

        MetaBlockRow block = _blocks[number - 1];
        if (block.Size <= 0)
        {
            return [];
        }

        ReadOnlySpan<byte> part;
        ulong offset;
        if (ResourceData.IsGraphicsPointer(block.Pointer))
        {
            part = _resource.Graphics.Span;
            offset = block.Pointer - ResourceData.GraphicsBase;
        }
        else if (ResourceData.IsSystemPointer(block.Pointer))
        {
            part = _resource.System.Span;
            offset = block.Pointer - ResourceData.SystemBase;
        }
        else
        {
            return [];
        }

        return offset + (ulong)block.Size <= (ulong)part.Length ? part.Slice((int)offset, block.Size) : [];
    }

    /// <summary>
    /// The layout of a struct as this resource's schema gives it, or null if the schema does not
    /// list it. Layouts are shared between resources with identical schema rows.
    /// </summary>
    /// <exception cref="InvalidDataException">The struct's field list lies outside the system part.</exception>
    public StructLayout? Layout(uint structHash)
    {
        for (int i = 0; i < _structCount; i++)
        {
            int row = _structTable + (i * 32);
            if (_resource.U32(row) != structHash)
            {
                continue;
            }

            int size = (int)_resource.U32(row + 0x18);
            int count = _resource.U16(row + 0x1E);
            int fields = count == 0 ? 0 : _resource.Pointer(row + 0x10, count * 16);
            ReadOnlySpan<byte> bytes = _resource.System.Span.Slice(fields, count * 16);
            var key = (structHash, size, count, Joaat.Hash(bytes));
            if (Layouts.TryGetValue(key, out StructLayout? known))
            {
                return known;
            }

            var list = ImmutableArray.CreateBuilder<MetaFieldLayout>(count);
            foreach (MetaField field in PsinFile.ReadFields(bytes, count))
            {
                list.Add(new MetaFieldLayout(field.NameHash, (int)field.Offset, field.Type, field.Subcode, field.Element, field.Reference));
            }

            return Layouts.GetOrAdd(key, new StructLayout(structHash, size, list.MoveToImmutable()));
        }

        return null;
    }

    /// <summary>
    /// Where a reference stored in a record leads: a block number (from 1) and an offset in it.
    /// References are read as (offset &lt;&lt; 20) | block first, which on the full install was
    /// always right; a plain system or graphics address is tried only when that reading fails.
    /// </summary>
    public bool TryResolve(ulong reference, out int block, out int offset)
    {
        block = offset = 0;
        if (reference == 0)
        {
            return false;
        }

        int number = (int)(reference & 0xF_FFFF);
        ulong at = reference >> 20;
        if (number >= 1 && number <= _blocks.Count && at <= (ulong)_blocks[number - 1].Size)
        {
            block = number;
            offset = (int)at;
            return true;
        }

        for (int i = 0; i < _blocks.Count; i++)
        {
            MetaBlockRow row = _blocks[i];
            if (reference >= row.Pointer && reference < row.Pointer + (ulong)row.Size)
            {
                block = i + 1;
                offset = (int)(reference - row.Pointer);
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Reads an array field of a record: where its elements are and how many. Handles the two
    /// array kinds seen in resources: 0x52 (reference, u16 count) and 0x5C (u32 count, reference at +8).
    /// </summary>
    public bool TryArray(ReadOnlySpan<byte> record, MetaFieldLayout field, out int block, out int offset, out int count)
    {
        block = offset = count = 0;
        if (field.Offset < 0 || field.Offset + 16 > record.Length)
        {
            return false;
        }

        ReadOnlySpan<byte> header = record[field.Offset..];
        ulong reference;
        switch (field.Type)
        {
            case MetaTypes.Array:
                reference = BinaryPrimitives.ReadUInt64LittleEndian(header);
                count = BinaryPrimitives.ReadUInt16LittleEndian(header[8..]);
                break;
            case MetaTypes.ArrayCountFirst:
                count = (int)BinaryPrimitives.ReadUInt32LittleEndian(header);
                reference = BinaryPrimitives.ReadUInt64LittleEndian(header[8..]);
                break;
            default:
                return false;
        }

        if (count == 0)
        {
            return true;
        }

        return TryResolve(reference, out block, out offset);
    }
}
