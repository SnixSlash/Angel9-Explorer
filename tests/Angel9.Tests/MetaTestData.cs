using System.Buffers.Binary;
using System.Text;
using Angel9.Core.Hashing;
using Angel9.Core.Naming;
using Angel9.Formats.Metadata;

namespace Angel9.Tests;

/// <summary>Synthetic metadata in the layouts other tools report: one schema, in PSIN and in 0DRP form.</summary>
internal static class MetaTestData
{
    /// <summary>Schema names are reportedly hashed as written.</summary>
    public static uint Schema(string name) => Joaat.Hash(Encoding.UTF8.GetBytes(name));

    /// <summary>Data values are reportedly hashed in lower case.</summary>
    public static uint Value(string value) => Joaat.HashName(value);

    public static readonly uint Root = Schema("CRoot"), Item = Schema("CItem"), Child = Schema("CChild"), Kind = Schema("eKind");

    private static readonly (string? Name, uint Offset, byte Type, ushort Element, uint Reference)[] RootFields =
    [
        ("name", 0, MetaTypes.Hash, 0, 0),
        ("speed", 4, MetaTypes.Float32, 0, 0),
        ("count", 8, MetaTypes.UInt16, 0, 0),
        ("flag", 10, MetaTypes.Bool, 0, 0),
        ("kind", 12, MetaTypes.Enum32, 0, Kind),
        ("position", 16, MetaTypes.Vector3, 0, 0),
        ("label", 32, MetaTypes.String, 0, 0),
        ("items", 40, MetaTypes.Array, 10, 0),
        ("values", 56, MetaTypes.Array, 11, 0),
        ("child", 72, MetaTypes.Struct, 0, Child),
        (null, 0, MetaTypes.Struct, 0, Item),
        (null, 0, MetaTypes.Float32, 0, 0),
    ];

    private static readonly (uint Hash, uint Size, (string? Name, uint Offset, byte Type, ushort Element, uint Reference)[] Fields)[] Structs =
    [
        (Root, 80, RootFields),
        (Item, 8, [("id", 0, MetaTypes.UInt32, 0, 0), ("tag", 4, MetaTypes.Hash, 0, 0)]),
        (Child, 8, [("x", 0, MetaTypes.Int32, 0, 0), ("y", 4, MetaTypes.Int32, 0, 0)]),
    ];

    /// <summary>Every name used, except the value "mystery", which stays unknown.</summary>
    public static NameDictionary Names()
    {
        var names = new NameDictionary();
        names.AddRange(["CRoot", "CItem", "CChild", "eKind", "KIND_A", "KIND_B", "adder", "red", "green",
            .. Structs.SelectMany(s => s.Fields).Select(f => f.Name).OfType<string>()]);
        return names;
    }

    public static ulong Pointer(int block, int offset = 0) => ((ulong)offset << 20) | (uint)block;

    /// <summary>The four blocks: the root record, three items, four floats, a string heap.</summary>
    public static (uint Type, byte[] Data)[] Blocks(Func<int, int, ulong>? pointer = null)
    {
        pointer ??= (block, offset) => Pointer(block, offset);
        byte[] root = new byte[80];
        Span<byte> r = root;
        BinaryPrimitives.WriteUInt32LittleEndian(r, Value("adder"));
        BinaryPrimitives.WriteSingleLittleEndian(r[4..], 1.5f);
        BinaryPrimitives.WriteUInt16LittleEndian(r[8..], 7);
        r[10] = 1;
        BinaryPrimitives.WriteInt32LittleEndian(r[12..], 1);
        BinaryPrimitives.WriteSingleLittleEndian(r[16..], 1);
        BinaryPrimitives.WriteSingleLittleEndian(r[20..], 2);
        BinaryPrimitives.WriteSingleLittleEndian(r[24..], 3);
        BinaryPrimitives.WriteUInt64LittleEndian(r[32..], pointer(4, 0));
        BinaryPrimitives.WriteUInt64LittleEndian(r[40..], pointer(2, 0));
        BinaryPrimitives.WriteUInt16LittleEndian(r[48..], 3);
        BinaryPrimitives.WriteUInt16LittleEndian(r[50..], 3);
        BinaryPrimitives.WriteUInt64LittleEndian(r[56..], pointer(3, 0));
        BinaryPrimitives.WriteUInt16LittleEndian(r[64..], 4);
        BinaryPrimitives.WriteUInt16LittleEndian(r[66..], 4);
        BinaryPrimitives.WriteInt32LittleEndian(r[72..], -5);
        BinaryPrimitives.WriteInt32LittleEndian(r[76..], 9);

        byte[] items = new byte[24];
        string[] tags = ["red", "green", "mystery"];
        for (int i = 0; i < 3; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(items.AsSpan(i * 8), (uint)(i + 1));
            BinaryPrimitives.WriteUInt32LittleEndian(items.AsSpan((i * 8) + 4), Value(tags[i]));
        }

        byte[] floats = [.. BitConverter.GetBytes(1f), .. BitConverter.GetBytes(2.5f), .. BitConverter.GetBytes(-3f), .. BitConverter.GetBytes(4f)];
        return [(Root, root), (Item, items), (MetaTypes.Float32, floats), (MetaTypes.StringHeap, "hello\0"u8.ToArray())];
    }

    /// <summary>A complete PSIN file with a correct checksum.</summary>
    public static byte[] Psin(int? rootBlock = 1, string[]? tags = null)
    {
        var file = new MemoryStream();
        (uint Type, byte[] Data)[] blocks = Blocks();

        // PSIN: directory, terminator, then blocks on 16-byte boundaries.
        var psin = new MemoryStream();
        foreach ((uint type, byte[] data) in blocks)
        {
            psin.Write(BitConverter.GetBytes(type));
            psin.Write(BitConverter.GetBytes((uint)data.Length));
            psin.Write(Enumerable.Repeat((byte)0xAA, 8).ToArray());
        }

        psin.Write(Enumerable.Repeat((byte)0x70, 8).ToArray());
        foreach ((_, byte[] data) in blocks)
        {
            Pad(psin, 8); // the section header puts the body at file offset 8
            psin.Write(data);
        }

        Pad(psin, 8);
        Section(file, "PSIN", psin.ToArray());

        if (tags is null)
        {
            Section(file, "LSCH", Schema());
            Section(file, "LENM", Enums());
            Section(file, "LSNS", []);
            Section(file, "LGID", []);
            byte[] lrsc = new byte[24];
            "0DRP"u8.CopyTo(lrsc);
            BinaryPrimitives.WriteUInt32LittleEndian(lrsc.AsSpan(4), 122);
            BinaryPrimitives.WriteUInt32LittleEndian(lrsc.AsSpan(16), (uint)(rootBlock ?? 0));
            Section(file, "LRSC", lrsc);
        }
        else
        {
            foreach (string tag in tags)
            {
                Section(file, tag, new byte[8]);
            }
        }

        // CHKS: length, checksum (filled in below), platform.
        int chks = (int)file.Length;
        byte[] check = new byte[12];
        BinaryPrimitives.WriteUInt32BigEndian(check, (uint)(file.Length + 20));
        BinaryPrimitives.WriteUInt32BigEndian(check.AsSpan(8), 0x01020304);
        Section(file, "CHKS", check);
        byte[] bytes = file.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(chks + 12), PsinFile.ComputeChecksum(bytes, chks));
        return bytes;
    }

    /// <summary>LSCH: 32-byte struct headers, then each struct's 16-byte fields.</summary>
    public static byte[] Schema()
    {
        var stream = new MemoryStream();
        foreach ((uint hash, uint size, var fields) in Structs)
        {
            byte[] header = new byte[32];
            BinaryPrimitives.WriteUInt32LittleEndian(header, hash);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), 0x300);
            header.AsSpan(16, 8).Fill(0xAA);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(24), size);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(30), (ushort)fields.Length);
            stream.Write(header);
        }

        foreach ((_, _, var fields) in Structs)
        {
            stream.Write(Fields(fields));
        }

        return stream.ToArray();
    }

    private static byte[] Fields((string? Name, uint Offset, byte Type, ushort Element, uint Reference)[] fields)
    {
        byte[] data = new byte[fields.Length * 16];
        for (int i = 0; i < fields.Length; i++)
        {
            Span<byte> f = data.AsSpan(i * 16);
            BinaryPrimitives.WriteUInt32LittleEndian(f, fields[i].Name is { } name ? Schema(name) : MetaField.ElementDescriptor);
            BinaryPrimitives.WriteUInt32LittleEndian(f[4..], fields[i].Offset);
            f[8] = fields[i].Type;
            BinaryPrimitives.WriteUInt16LittleEndian(f[10..], fields[i].Element);
            BinaryPrimitives.WriteUInt32LittleEndian(f[12..], fields[i].Reference);
        }

        return data;
    }

    private static byte[] Enums()
    {
        byte[] data = new byte[24 + 32];
        BinaryPrimitives.WriteUInt32LittleEndian(data, Kind);
        data.AsSpan(8, 8).Fill(0xEE);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(16), 2);
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(24), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(32), Schema("KIND_A"));
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(40), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(48), Schema("KIND_B"));
        return data;
    }

    /// <summary>The same schema and blocks as a 0DRP resource's system part.</summary>
    /// <param name="directLabel">Point the root's string at its system address instead of (block, offset).</param>
    public static byte[] Resource(bool directLabel = false) => Resource(Structs, null, directLabel);

    /// <summary>A text table resource: a row block pointing into a string block.</summary>
    public static byte[] TextTableResource(params string[] strings)
    {
        byte[] heap = [.. strings.SelectMany(s => (byte[])[.. Encoding.UTF8.GetBytes(s), 0])];
        var offsets = new List<int>();
        int at = 0;
        foreach (string s in strings)
        {
            offsets.Add(at);
            at += Encoding.UTF8.GetByteCount(s) + 1;
        }

        byte[] rows = new byte[strings.Length * 16];
        for (int i = 0; i < strings.Length; i++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(rows.AsSpan((i * 16) + 8), Pointer(2, offsets[i]));
        }

        return Resource([], [(TextTable.RowsType, rows), (MetaTypes.StringHeap, heap)], directLabel: false);
    }

    private static byte[] Resource(
        (uint Hash, uint Size, (string? Name, uint Offset, byte Type, ushort Element, uint Reference)[] Fields)[] structs,
        (uint Type, byte[] Data)[]? blocks,
        bool directLabel)
    {
        const int StructTable = 0x100, BlockTable = 0x200, FieldArea = 0x300, DataArea = 0x800;
        blocks ??= Blocks();
        int[] addresses = new int[blocks.Length];
        int position = DataArea;
        for (int i = 0; i < blocks.Length; i++)
        {
            addresses[i] = position;
            position = (position + blocks[i].Data.Length + 15) & ~15;
        }

        if (directLabel && structs.Length > 0)
        {
            blocks = Blocks((block, offset) => block == 4 ? 0x5000_0000UL + (ulong)(addresses[3] + offset) : Pointer(block, offset));
        }

        byte[] system = new byte[position + 16];
        Span<byte> s = system;
        BinaryPrimitives.WriteUInt64LittleEndian(s[8..], 0x5000_0060);
        s[0x68] = (byte)TextureTestData.Blocks(system.Length); // page map: system blocks, no graphics
        "0DRP"u8.CopyTo(s[0x10..]);
        BinaryPrimitives.WriteUInt32LittleEndian(s[0x14..], 122);
        BinaryPrimitives.WriteUInt32LittleEndian(s[0x20..], 1);
        BinaryPrimitives.WriteUInt64LittleEndian(s[0x28..], 0x5000_0000UL + StructTable);
        BinaryPrimitives.WriteUInt64LittleEndian(s[0x38..], 0x5000_0000UL + BlockTable);
        BinaryPrimitives.WriteUInt16LittleEndian(s[0x48..], (ushort)structs.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(s[0x4C..], (ushort)blocks.Length);

        int fieldAt = FieldArea;
        for (int i = 0; i < structs.Length; i++)
        {
            int row = StructTable + (i * 32);
            BinaryPrimitives.WriteUInt32LittleEndian(s[row..], structs[i].Hash);
            BinaryPrimitives.WriteUInt64LittleEndian(s[(row + 0x10)..], 0x5000_0000UL + (ulong)fieldAt);
            BinaryPrimitives.WriteUInt32LittleEndian(s[(row + 0x18)..], structs[i].Size);
            BinaryPrimitives.WriteUInt16LittleEndian(s[(row + 0x1E)..], (ushort)structs[i].Fields.Length);
            Fields(structs[i].Fields).CopyTo(s[fieldAt..]);
            fieldAt += structs[i].Fields.Length * 16;
        }

        for (int i = 0; i < blocks.Length; i++)
        {
            int row = BlockTable + (i * 16);
            BinaryPrimitives.WriteUInt32LittleEndian(s[row..], blocks[i].Type);
            BinaryPrimitives.WriteUInt32LittleEndian(s[(row + 4)..], (uint)blocks[i].Data.Length);
            BinaryPrimitives.WriteUInt64LittleEndian(s[(row + 8)..], 0x5000_0000UL + (ulong)addresses[i]);
            blocks[i].Data.CopyTo(s[addresses[i]..]);
        }

        return system;
    }

    /// <summary>
    /// RBF0 for &lt;CRoot count="5" label="hi"&gt;&lt;Child&gt;inner&lt;/Child&gt;&lt;Child /&gt;&lt;/CRoot&gt;.
    /// </summary>
    public static byte[] Rbf()
    {
        var stream = new MemoryStream();
        stream.Write("RBF0"u8);
        stream.Write([0xFB, 0xFF, 0x01, 0x00]);
        NewName(0, 0x00, "CRoot");
        stream.Write(new byte[6]);
        NewName(1, 0x10, "count");
        stream.Write(BitConverter.GetBytes(5u));
        NewName(2, 0x60, "label");
        stream.Write(BitConverter.GetBytes((ushort)2));
        stream.Write("hi"u8);
        NewName(3, 0x00, "Child");
        stream.Write(new byte[6]);
        stream.Write([0xFD, 0xFF]);
        stream.Write(BitConverter.GetBytes(6u));
        stream.Write("inner\0"u8);
        stream.Write([0xFF, 0xFF]);
        stream.Write([3, 0x00]);
        stream.Write(new byte[6]);
        stream.Write([0xFF, 0xFF, 0xFF, 0xFF]);
        return stream.ToArray();

        void NewName(byte index, byte type, string name)
        {
            stream.Write([index, type]);
            stream.Write(BitConverter.GetBytes((ushort)name.Length));
            stream.Write(Encoding.UTF8.GetBytes(name));
        }
    }

    private static void Section(MemoryStream file, string tag, byte[] body)
    {
        file.Write(Encoding.ASCII.GetBytes(tag));
        byte[] length = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, (uint)(body.Length + 8));
        file.Write(length);
        file.Write(body);
    }

    private static void Pad(MemoryStream stream, int start) =>
        stream.Write(new byte[(int)((16 - ((stream.Length + start) % 16)) % 16)]);
}
