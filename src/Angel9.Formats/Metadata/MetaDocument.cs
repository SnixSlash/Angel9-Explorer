namespace Angel9.Formats.Metadata;

/// <summary>
/// One field of a schema struct. Field kinds are reported by PercyStar and rpf9-explorer
/// (see <see cref="MetaTypes"/>); none has been checked against real files here.
/// </summary>
/// <param name="NameHash">joaat of the field name as written; 0x100 marks an element descriptor.</param>
/// <param name="Type">The field kind (low byte of the type word).</param>
/// <param name="Subcode">Second byte of the type word; meaning depends on the kind.</param>
/// <param name="Element">For containers, the index (in this struct's full field list) of the descriptor of their elements.</param>
/// <param name="Reference">Struct hash, enum hash, element count or capacity, depending on the kind.</param>
public sealed record MetaField(uint NameHash, uint Offset, byte Type, byte Subcode, ushort Element, uint Reference)
{
    public const uint ElementDescriptor = 0x100;

    public bool IsElementDescriptor => NameHash == ElementDescriptor;
}

public sealed record MetaStruct(uint Hash, uint Size, IReadOnlyList<MetaField> Fields);

public sealed record MetaEnum(uint Hash, IReadOnlyList<(long Value, uint NameHash)> Values);

/// <param name="Number">1-based, as pointers refer to blocks.</param>
/// <param name="Type">A struct hash, or a primitive kind for arrays of plain values (0x10 is a string heap).</param>
/// <param name="Address">The block's pointer in a resource (system 0x50000000… or graphics 0x60000000…), or -1 in a PSIN file.</param>
public sealed record MetaBlock(int Number, uint Type, ReadOnlyMemory<byte> Data, long Address = -1);

/// <summary>
/// Structured metadata as both PSIN files and 0DRP resources hold it: a schema of structs
/// and enums, and numbered blocks of data whose pointers say (block, offset).
/// </summary>
public sealed class MetaDocument
{
    public MetaDocument(
        string format,
        IReadOnlyList<MetaStruct> structs,
        IReadOnlyList<MetaEnum> enums,
        IReadOnlyList<MetaBlock> blocks,
        int? rootBlock,
        IReadOnlyList<string>? notes = null)
    {
        Format = format;
        Structs = structs.GroupBy(s => s.Hash).ToDictionary(group => group.Key, group => group.First());
        Enums = enums.GroupBy(e => e.Hash).ToDictionary(group => group.Key, group => group.First());
        Blocks = blocks;
        RootBlock = rootBlock is { } root && root >= 1 && root <= blocks.Count ? root : null;
        Notes = notes ?? [];
    }

    /// <summary>"PSIN" or "0DRP".</summary>
    public string Format { get; }

    public IReadOnlyDictionary<uint, MetaStruct> Structs { get; }

    public IReadOnlyDictionary<uint, MetaEnum> Enums { get; }

    public IReadOnlyList<MetaBlock> Blocks { get; }

    /// <summary>The block holding the root record, when the file says.</summary>
    public int? RootBlock { get; }

    public IReadOnlyList<string> Notes { get; }

    /// <summary>The block a pointer refers to and the offset inside it, or null.</summary>
    /// <remarks>
    /// Pointers inside blocks are reported to be (offset &lt;&lt; 20) | block number, with
    /// block numbers from 1; resources may also hold plain pointers into either part.
    /// </remarks>
    public (MetaBlock Block, int Offset)? Resolve(ulong pointer)
    {
        if (pointer == 0)
        {
            return null;
        }

        if (pointer is >= 0x5000_0000 and < 0x7000_0000)
        {
            long address = (long)pointer;
            foreach (MetaBlock block in Blocks)
            {
                if (block.Address >= 0 && address >= block.Address && address < block.Address + block.Data.Length)
                {
                    return (block, (int)(address - block.Address));
                }
            }

            // A block pointer whose offset (above bit 20) is 0x500–0x6FF looks like a flat one:
            // text tables' rows past 1,280 bytes of strings do (checked on data.rpf's song tables).
        }

        int number = (int)(pointer & 0xF_FFFF);
        ulong offset = pointer >> 20;
        if (number < 1 || number > Blocks.Count || offset > (ulong)Blocks[number - 1].Data.Length)
        {
            return null;
        }

        return (Blocks[number - 1], (int)offset);
    }
}

/// <summary>Field kinds as other tools report them, and their sizes.</summary>
public static class MetaTypes
{
    public const byte Bool = 0x01;
    public const byte Struct = 0x05;
    public const byte Pointer = 0x07;
    public const byte Hash64Alt = 0x08;
    public const byte Int8 = 0x10, UInt8 = 0x11, Int16 = 0x12, UInt16 = 0x13, Int32 = 0x14, UInt32 = 0x15, Int64 = 0x16, UInt64 = 0x17;
    public const byte Float16 = 0x20, Float32 = 0x21;
    public const byte Vector2 = 0x30, Vector2Padded = 0x31, Vector3 = 0x32, Vector3Padded = 0x33, Vector4 = 0x34;
    public const byte Matrix34 = 0x35, Matrix44 = 0x36;
    public const byte String = 0x42, StringWithLength = 0x44;
    public const byte Hash = 0x4A, Hash2 = 0x4B, Hash3 = 0x4D, Hash64 = 0x4F;
    public const byte InlineArray = 0x50, Array = 0x52, InlineStorage = 0x53, ArrayCountFirst = 0x5C;
    public const byte Enum8 = 0x60, Enum16 = 0x61, Enum32 = 0x62;
    public const byte Flags8 = 0x63, Flags16 = 0x64, Flags = 0x65;
    public const byte Map = 0x71, HashedMap = 0x75;

    /// <summary>A block of this type holds NUL-separated strings.</summary>
    public const uint StringHeap = 0x10;

    /// <summary>Bytes a value of this kind occupies, or 0 if it depends on the schema or is unknown.</summary>
    public static int Size(byte type) => type switch
    {
        Bool or Int8 or UInt8 or Enum8 or Flags8 => 1,
        Int16 or UInt16 or Float16 or Enum16 or Flags16 => 2,
        Int32 or UInt32 or Float32 or Hash or Hash2 or Hash3 or Enum32 => 4,
        Int64 or UInt64 or Pointer or Hash64 or Hash64Alt or Vector2 or String => 8,
        Vector3 or StringWithLength => 12,
        Vector2Padded or Vector3Padded or Vector4 or Array or ArrayCountFirst or HashedMap => 16,
        Map => 24,
        Matrix34 => 48,
        Matrix44 => 64,
        _ => 0,
    };

    public static string Name(byte type) => type switch
    {
        Bool => "bool",
        Struct => "struct",
        Pointer => "pointer",
        Int8 => "s8",
        UInt8 => "u8",
        Int16 => "s16",
        UInt16 => "u16",
        Int32 => "s32",
        UInt32 => "u32",
        Int64 => "s64",
        UInt64 => "u64",
        Float16 => "f16",
        Float32 => "f32",
        Vector2 or Vector2Padded => "vec2",
        Vector3 or Vector3Padded => "vec3",
        Vector4 => "vec4",
        Matrix34 => "mat34",
        Matrix44 => "mat44",
        String or StringWithLength => "string",
        Hash or Hash2 or Hash3 => "hash",
        Hash64 or Hash64Alt => "hash64",
        InlineArray or Array or ArrayCountFirst => "array",
        Enum8 or Enum16 or Enum32 => "enum",
        Flags8 or Flags16 or Flags => "flags",
        Map or HashedMap => "map",
        _ => $"0x{type:X2}",
    };
}
