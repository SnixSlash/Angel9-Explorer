using System.Buffers.Binary;
using System.Numerics;
using Angel9.Core.Hashing;
using Angel9.Core.Naming;
using Angel9.Formats.Metadata;
using Angel9.Formats.Scripts;

namespace Angel9.Tests;

/// <summary>
/// Synthetic script archives in the layout worked out on the game: script data as PSIN files, an
/// object graph, and protected files (random bytes standing in for encrypted ones).
/// </summary>
internal static class ScriptTestData
{
    // Element structs of the script-data schema (their names are unknown; the root is 0xDE396FE2).
    private const uint AttributeStruct = 0x85B4C631, NodeStruct = 0x01393259, VectorStruct = 0xAEB623D8;

    /// <summary>A node of a tree to write: its tag, attributes and children.</summary>
    public sealed record Node(string Tag, (string Name, object Value)[] Attributes, params Node[] Children);

    /// <summary>The names the sample tree uses, except "mystery", which stays unknown.</summary>
    public static NameDictionary Names()
    {
        var names = new NameDictionary();
        names.AddRange(["root", "spawn", "point", "id", "position", "heading", "flags", "active", "count", "car_01"]);
        return names;
    }

    /// <summary>
    /// root
    ///   spawn id=car_01 position=1,2,3 heading=1.5 flags=7 active=true
    ///     point position=10,20,30
    ///   spawn id=mystery count=-5
    /// </summary>
    public static Node SampleTree() =>
        new("root", [],
            new Node("spawn", [("id", "car_01"), ("position", new Vector3(1, 2, 3)), ("heading", 1.5f), ("flags", 7), ("active", true)],
                new Node("point", [("position", new Vector3(10, 20, 30))])),
            new Node("spawn", [("id", "mystery"), ("count", -5)]));

    /// <summary>A PSIN file holding a tree, with the script-data schema and a correct checksum.</summary>
    /// <param name="shuffleNodeFields">Lay the node struct out differently, as a schema may: readers must take offsets from it.</param>
    public static byte[] DataPsin(Node tree, bool shuffleNodeFields = false)
    {
        // Flatten depth first: each node's index, parent, first child and next sibling.
        var nodes = new List<(Node Node, int Parent)>();
        void Walk(Node node, int parent)
        {
            nodes.Add((node, parent));
            int self = nodes.Count - 1;
            foreach (Node child in node.Children)
            {
                Walk(child, self);
            }
        }

        Walk(tree, -1);
        var attributes = new List<byte[]>();
        var vectors = new List<Vector3>();
        var hashes = new List<ulong>();
        int nodeSize = 16;
        byte[] nodeBlock = new byte[nodes.Count * nodeSize];
        (int Name, int Parent, int Child, int Sibling, int Previous, int Start, int Count, int Valid) at = shuffleNodeFields
            ? (12, 0, 2, 4, 6, 8, 10, 11)
            : (0, 4, 6, 8, 10, 12, 14, 15);
        for (int i = 0; i < nodes.Count; i++)
        {
            (Node node, int parent) = nodes[i];
            int firstChild = nodes.FindIndex(n => n.Parent == i);
            int sibling = nodes.FindIndex(i + 1, n => n.Parent == parent && parent >= 0);
            int previous = nodes.FindLastIndex(i - 1 < 0 ? 0 : i - 1, i, n => n.Parent == parent && parent >= 0);
            Span<byte> n = nodeBlock.AsSpan(i * nodeSize, nodeSize);
            BinaryPrimitives.WriteUInt32LittleEndian(n[at.Name..], Joaat.HashName(node.Tag));
            BinaryPrimitives.WriteUInt16LittleEndian(n[at.Parent..], (ushort)(parent < 0 ? 0xFFFF : parent));
            BinaryPrimitives.WriteUInt16LittleEndian(n[at.Child..], (ushort)(firstChild < 0 ? 0xFFFF : firstChild));
            BinaryPrimitives.WriteUInt16LittleEndian(n[at.Sibling..], (ushort)(sibling < 0 ? 0xFFFF : sibling));
            BinaryPrimitives.WriteUInt16LittleEndian(n[at.Previous..], (ushort)(previous < 0 || previous == i ? 0xFFFF : previous));
            BinaryPrimitives.WriteUInt16LittleEndian(n[at.Start..], (ushort)(node.Attributes.Length == 0 ? 0xFFFF : attributes.Count));
            n[at.Count] = (byte)node.Attributes.Length;
            n[at.Valid] = 1;
            foreach ((string name, object value) in node.Attributes)
            {
                byte[] a = new byte[16];
                BinaryPrimitives.WriteUInt32LittleEndian(a, Joaat.HashName(name));
                (ScriptValueKind kind, uint raw, uint valueHash) = value switch
                {
                    Vector3 v => (ScriptValueKind.Vector, (uint)vectors.Count, 0u),
                    float f => (ScriptValueKind.Float, BitConverter.SingleToUInt32Bits(f), 0u),
                    int i32 => (ScriptValueKind.Integer, (uint)i32, 0u),
                    bool b => (ScriptValueKind.Boolean, b ? 1u : 0u, 0u),
                    string s => (ScriptValueKind.Hash, (uint)hashes.Count, Joaat.HashName(s)),
                    _ => throw new ArgumentException("unsupported value"),
                };
                if (value is Vector3 vector)
                {
                    vectors.Add(vector);
                }
                else if (value is string text)
                {
                    hashes.Add(Murmur3.AssetKey(text));
                }

                BinaryPrimitives.WriteUInt32LittleEndian(a.AsSpan(4), valueHash);
                BinaryPrimitives.WriteUInt32LittleEndian(a.AsSpan(8), raw);
                a[12] = (byte)kind;
                a[13] = 1;
                attributes.Add(a);
            }
        }

        byte[] attributeBlock = [.. attributes.SelectMany(a => a)];
        byte[] vectorBlock = [.. vectors.SelectMany(v => BitConverter.GetBytes(v.X).Concat(BitConverter.GetBytes(v.Y)).Concat(BitConverter.GetBytes(v.Z)))];
        byte[] hashBlock = [.. hashes.SelectMany(BitConverter.GetBytes)];

        // Root: five {u32 count, u32 capacity, u64 pointer} arrays. Blocks: 1 root, 2 attributes, 3 vectors, 4 hashes, 5 nodes.
        byte[] root = new byte[0x50];
        void Array(int offset, int count, int block)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(root.AsSpan(offset), (uint)count);
            BinaryPrimitives.WriteUInt32LittleEndian(root.AsSpan(offset + 4), (uint)count);
            BinaryPrimitives.WriteUInt64LittleEndian(root.AsSpan(offset + 8), count == 0 ? 0 : (ulong)block);
        }

        Array(0x00, attributes.Count, 2);
        Array(0x10, 0, 0);
        Array(0x20, vectors.Count, 3);
        Array(0x30, hashes.Count, 4);
        Array(0x40, nodes.Count, 5);

        (uint Name, uint Offset, byte Type, ushort Element, uint Reference)[] rootFields =
        [
            (ScriptDataTree.AttributesField, 0x00, MetaTypes.ArrayCountFirst, 5, 0),
            (ScriptDataTree.StringsField, 0x10, MetaTypes.ArrayCountFirst, 6, 0),
            (ScriptDataTree.VectorsField, 0x20, MetaTypes.ArrayCountFirst, 7, 0),
            (ScriptDataTree.HashesField, 0x30, MetaTypes.ArrayCountFirst, 8, 0),
            (ScriptDataTree.NodesField, 0x40, MetaTypes.ArrayCountFirst, 9, 0),
            (MetaField.ElementDescriptor, 0, MetaTypes.Struct, 0, AttributeStruct),
            (MetaField.ElementDescriptor, 0, MetaTypes.StringWithLength, 0, 0),
            (MetaField.ElementDescriptor, 0, MetaTypes.Struct, 0, VectorStruct),
            (MetaField.ElementDescriptor, 0, MetaTypes.Int64, 0, 0),
            (MetaField.ElementDescriptor, 0, MetaTypes.Struct, 0, NodeStruct),
        ];
        (uint, uint, byte, ushort, uint)[] attributeFields =
        [
            (ScriptDataTree.NameField, 0, MetaTypes.UInt32, 0, 0),
            (ScriptDataTree.ValueHashField, 4, MetaTypes.UInt32, 0, 0),
            (ScriptDataTree.RawField, 8, MetaTypes.Int32, 0, 0),
            (ScriptDataTree.KindField, 12, MetaTypes.Enum8, 0, 0x649ECF8E),
            (0x31A7C9F6, 13, MetaTypes.Bool, 0, 0),
        ];
        (uint, uint, byte, ushort, uint)[] nodeFields =
        [
            (ScriptDataTree.NameField, (uint)at.Name, MetaTypes.UInt32, 0, 0),
            (ScriptDataTree.ParentField, (uint)at.Parent, MetaTypes.UInt16, 0, 0),
            (ScriptDataTree.FirstChildField, (uint)at.Child, MetaTypes.UInt16, 0, 0),
            (ScriptDataTree.NextSiblingField, (uint)at.Sibling, MetaTypes.UInt16, 0, 0),
            (0xF33047D9, (uint)at.Previous, MetaTypes.UInt16, 0, 0),
            (ScriptDataTree.AttributeStartField, (uint)at.Start, MetaTypes.UInt16, 0, 0),
            (ScriptDataTree.AttributeCountField, (uint)at.Count, MetaTypes.UInt8, 0, 0),
            (0x31A7C9F6, (uint)at.Valid, MetaTypes.Bool, 0, 0),
        ];
        (uint, uint, byte, ushort, uint)[] vectorFields =
        [
            (Joaat.Hash("x"u8), 0, MetaTypes.Int32, 0, 0),
            (Joaat.Hash("y"u8), 4, MetaTypes.Int32, 0, 0),
            (Joaat.Hash("z"u8), 8, MetaTypes.Int32, 0, 0),
        ];

        return Psin(
            [(ScriptDataTree.RootStruct, 0x50, rootFields), (AttributeStruct, 16, attributeFields), (NodeStruct, (uint)nodeSize, nodeFields), (VectorStruct, 12, vectorFields)],
            [(ScriptDataTree.RootStruct, root), (AttributeStruct, attributeBlock), (VectorStruct, vectorBlock), (MetaTypes.Int64, hashBlock), (NodeStruct, nodeBlock)],
            rootBlock: 1);
    }

    /// <summary>A PSIN file (PSIN LSCH LENM LSNS LGID LRSC CHKS) with any schema and blocks.</summary>
    public static byte[] Psin((uint Hash, uint Size, (uint Name, uint Offset, byte Type, ushort Element, uint Reference)[] Fields)[] structs, (uint Type, byte[] Data)[] blocks, int rootBlock)
    {
        var file = new MemoryStream();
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
            Pad(psin, 8);
            psin.Write(data);
        }

        Pad(psin, 8);
        Section(file, "PSIN", psin.ToArray());

        var schema = new MemoryStream();
        foreach ((uint hash, uint size, var fields) in structs)
        {
            byte[] header = new byte[32];
            BinaryPrimitives.WriteUInt32LittleEndian(header, hash);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), 0x300);
            header.AsSpan(16, 8).Fill(0xAA);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(24), size);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(30), (ushort)fields.Length);
            schema.Write(header);
        }

        foreach ((_, _, var fields) in structs)
        {
            foreach ((uint name, uint offset, byte type, ushort element, uint reference) in fields)
            {
                byte[] f = new byte[16];
                BinaryPrimitives.WriteUInt32LittleEndian(f, name);
                BinaryPrimitives.WriteUInt32LittleEndian(f.AsSpan(4), offset);
                f[8] = type;
                BinaryPrimitives.WriteUInt16LittleEndian(f.AsSpan(10), element);
                BinaryPrimitives.WriteUInt32LittleEndian(f.AsSpan(12), reference);
                schema.Write(f);
            }
        }

        Section(file, "LSCH", schema.ToArray());
        Section(file, "LENM", []);
        Section(file, "LSNS", []);
        Section(file, "LGID", []);
        byte[] lrsc = new byte[24];
        "0DRP"u8.CopyTo(lrsc);
        BinaryPrimitives.WriteUInt32LittleEndian(lrsc.AsSpan(4), 122);
        BinaryPrimitives.WriteUInt32LittleEndian(lrsc.AsSpan(16), (uint)rootBlock);
        Section(file, "LRSC", lrsc);

        int chks = (int)file.Length;
        byte[] check = new byte[12];
        BinaryPrimitives.WriteUInt32BigEndian(check, (uint)(file.Length + 20));
        Section(file, "CHKS", check);
        byte[] bytes = file.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(chks + 12), PsinFile.ComputeChecksum(bytes, chks));
        return bytes;
    }

    private static void Section(MemoryStream file, string tag, byte[] body)
    {
        file.Write(System.Text.Encoding.ASCII.GetBytes(tag));
        byte[] length = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, (uint)(body.Length + 8));
        file.Write(length);
        file.Write(body);
    }

    private static void Pad(MemoryStream stream, int bias)
    {
        while ((stream.Position + bias) % 16 != 0)
        {
            stream.WriteByte(0);
        }
    }

    /// <summary>A record of an object graph to write: a root id (0 for a child), a type, and 8-byte words (a pointer is the target's record number, negative for none).</summary>
    public sealed record Record(uint RootId, ulong Type, params object[] Words);

    /// <summary>An array record: its elements' 8-byte words, each a value or a record number (as <see cref="Pointer"/>).</summary>
    public sealed record ArrayRecord(int Stride, params object[][] Elements);

    /// <summary>A pointer word to a record, by number; a number past the end points nowhere.</summary>
    public sealed record Pointer(int Record);

    /// <summary>
    /// Two trees and a dangling pointer:
    /// #0 root 0x11111111 → #1 array of 2 (→ #2, → #3); #4 root 0x22222222 with a pointer to nowhere.
    /// </summary>
    public static byte[] SampleGraph() => Graph(
        new Record(0x11111111, 0xAAAA0001, new Pointer(1), 0x3F80_0000UL),
        new ArrayRecord(16, [new Pointer(2), 5UL], [new Pointer(3), 6UL]),
        new Record(0, 0xBBBB0002, 0x4120_0000UL),
        new Record(0, 0xBBBB0002, 7UL),
        new Record(0x22222222, 0xAAAA0001, new Pointer(99)));

    public static byte[] Graph(params object[] records)
    {
        int count = records.Length;
        int first = (0x28 + (count * 8) + 15) / 16 * 16;
        var sizes = records.Select(r => r switch
        {
            Record rec => (0x10 + (rec.Words.Length * 8) + 15) / 16 * 16,
            ArrayRecord array => (0x30 + (array.Elements.Length * array.Stride) + 15) / 16 * 16,
            _ => throw new ArgumentException("unsupported record"),
        }).ToArray();
        int[] offsets = new int[count];
        int position = first;
        for (int i = 0; i < count; i++)
        {
            offsets[i] = position;
            position += sizes[i];
        }

        byte[] data = new byte[position];
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x14), (uint)count);
        for (int i = 0; i < count; i++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(0x28 + (i * 8)), (ulong)offsets[i]);
        }

        void Word(int at, object word)
        {
            ulong value = word is Pointer p
                ? ((ulong)ScriptObjectGraph.PointerTag << 32) | (uint)((p.Record < count ? offsets[p.Record] : 0x7FFF_FFF0) + 8)
                : Convert.ToUInt64(word, System.Globalization.CultureInfo.InvariantCulture);
            BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(at), value);
        }

        for (int i = 0; i < count; i++)
        {
            Span<byte> r = data.AsSpan(offsets[i], sizes[i]);
            switch (records[i])
            {
                case Record rec:
                    BinaryPrimitives.WriteUInt32LittleEndian(r, rec.RootId);
                    BinaryPrimitives.WriteUInt64LittleEndian(r[8..], rec.Type);
                    for (int w = 0; w < rec.Words.Length; w++)
                    {
                        Word(offsets[i] + 0x10 + (w * 8), rec.Words[w]);
                    }

                    break;
                case ArrayRecord array:
                    BinaryPrimitives.WriteUInt64LittleEndian(r[8..], ScriptObjectGraph.ArrayType);
                    BinaryPrimitives.WriteUInt32LittleEndian(r[0x10..], (uint)array.Elements.Length);
                    BinaryPrimitives.WriteUInt32LittleEndian(r[0x14..], (uint)array.Elements.Length);
                    BinaryPrimitives.WriteUInt32LittleEndian(r[0x18..], (uint)array.Stride);
                    for (int e = 0; e < array.Elements.Length; e++)
                    {
                        for (int w = 0; w < array.Elements[e].Length; w++)
                        {
                            Word(offsets[i] + 0x30 + (e * array.Stride) + (w * 8), array.Elements[e][w]);
                        }
                    }

                    break;
            }
        }

        return data;
    }

    /// <summary>Where the pieces of <see cref="ScriptArchive"/> went.</summary>
    public sealed record SyntheticScriptArchive(byte[] Bytes, long ProtectedA, int LengthA, long ProtectedB, int LengthB, long Data, long Graph);

    /// <summary>
    /// A script archive: an outer header, then one nested archive (header, table of contents) whose
    /// files are a protected file 16 bytes after a boundary, the script data (zlib), a protected file
    /// right on a boundary, and the object graph (zlib); then its trailer and the outer trailer.
    /// The tables of contents and trailers are random bytes standing in for encrypted ones.
    /// </summary>
    public static SyntheticScriptArchive ScriptArchive()
    {
        const int Page = 0x1000;
        var file = new MemoryStream();
        void Header(uint tocEnd, uint trailer, ushort level, int entries, int seed)
        {
            long start = file.Position;
            byte[] header = new byte[0x40];
            "9FPR"u8.CopyTo(header);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), tocEnd);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x0C), trailer);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0x20), level);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0x24), entries);
            file.Write(header);
            file.Write(TestData.Random((int)tocEnd - 0x40, seed));
            _ = start;
        }

        void PadTo(int alignment)
        {
            while (file.Position % alignment != 0)
            {
                file.WriteByte(0);
            }
        }

        void Zlib(byte[] payload)
        {
            for (int at = 0; at < payload.Length; at += 64 * 1024)
            {
                file.Write(TestData.ZlibCompress(payload.AsSpan(at, Math.Min(64 * 1024, payload.Length - at))));
                PadTo(16);
            }
        }

        Header(0x100, 0x20, 3, 1, seed: 11);
        PadTo(Page);
        Header(0x200, 0x40, 7, 4, seed: 12);
        PadTo(Page);

        file.Write(new byte[16]);
        long protectedA = file.Position;
        byte[] a = TestData.Random(5000, seed: 13);
        a[0] = 0x5A; // not a zlib header
        file.Write(a);
        PadTo(Page);

        long data = file.Position;
        Zlib(DataPsin(SampleTree()));
        PadTo(Page);

        long protectedB = file.Position;
        byte[] b = TestData.Random(3000, seed: 14);
        b[0] = 0x5A;
        b[^1] = 0xFF; // ends on a non-zero byte
        file.Write(b);
        PadTo(Page);

        long graph = file.Position;
        Zlib(SampleGraph());
        PadTo(16);
        file.Write(TestData.Random(0x40, seed: 15)); // the nested archive's trailer
        PadTo(Page);
        file.Write(TestData.Random(0x20, seed: 16)); // the outer trailer
        return new SyntheticScriptArchive(file.ToArray(), protectedA, a.Length, protectedB, b.Length, data, graph);
    }
}
