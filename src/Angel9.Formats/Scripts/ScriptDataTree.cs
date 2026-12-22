using System.Buffers.Binary;
using System.Numerics;
using Angel9.Formats.Metadata;

namespace Angel9.Formats.Scripts;

/// <summary>What an attribute of a script-data node holds, as its type byte says.</summary>
public enum ScriptValueKind : byte
{
    /// <summary>An index into the document's strings (none in the retail files).</summary>
    String = 0,

    /// <summary>An index into the document's vectors: a position or a direction.</summary>
    Vector = 1,

    Float = 2,
    Integer = 3,
    Boolean = 4,

    /// <summary>A string known by its hashes: an index into the 64-bit hash pool, with the 32-bit joaat beside it.</summary>
    Hash = 5,
}

/// <summary>One attribute of a node: a name and a typed value.</summary>
/// <param name="Name">joaat of the attribute's name.</param>
/// <param name="ValueHash">joaat of the value as it was written (lower case), whatever its kind.</param>
/// <param name="Raw">The value word: an index, the float's bits, the integer or the boolean.</param>
public readonly record struct ScriptAttribute(uint Name, uint ValueHash, ScriptValueKind Kind, uint Raw);

/// <summary>One node of a script-data tree: a tag, its attributes and its children.</summary>
public sealed class ScriptDataNode
{
    private readonly List<ScriptDataNode> _children = [];

    internal ScriptDataNode(int index, uint name, ScriptDataNode? parent, ScriptAttribute[] attributes)
    {
        Index = index;
        Name = name;
        Parent = parent;
        Attributes = attributes;
    }

    /// <summary>Position in the document's node table.</summary>
    public int Index { get; }

    /// <summary>joaat of the tag.</summary>
    public uint Name { get; }

    public ScriptDataNode? Parent { get; }

    public IReadOnlyList<ScriptAttribute> Attributes { get; }

    public IReadOnlyList<ScriptDataNode> Children => _children;

    internal void Add(ScriptDataNode child) => _children.Add(child);

    public int Depth => Parent is null ? 0 : Parent.Depth + 1;
}

/// <summary>
/// The script data of script.rpf: a tree of tagged nodes with typed attributes, stored as a PSIN
/// file whose root record (struct 0xDE396FE2) holds five arrays: attributes, strings, vectors,
/// 64-bit hashes and nodes. Nodes link to their parent, first child and next sibling by index,
/// and own a run of attributes. The layout follows rage9-re's description (MIT or Apache-2.0);
/// Angel9 reads the field offsets from each file's own schema and checks every index. Checked on
/// the full game: see docs/format-notes.md, Scripts.
/// </summary>
public sealed class ScriptDataTree
{
    /// <summary>The root record's struct.</summary>
    public const uint RootStruct = 0xDE396FE2;

    // Fields of the root record, by name hash, with their offsets in the retail schema.
    internal const uint AttributesField = 0x749DBB9E, StringsField = 0x5C2411E5, VectorsField = 0xD54B8545, HashesField = 0x4880F687, NodesField = 0x2260B8BE;

    // Fields of a node and of an attribute (both 16 bytes).
    internal const uint NameField = 0xE6E17F14, ParentField = 0xD89231BD, FirstChildField = 0x01296AED, NextSiblingField = 0x881BF649,
        AttributeStartField = 0x03341D59, AttributeCountField = 0x79661755, ValueHashField = 0x817ED7A4, RawField = 0x93BAB68E, KindField = 0x2A8E416F;

    private const ushort None = 0xFFFF;

    private readonly ScriptDataNode[] _nodes;

    private ScriptDataTree(ScriptDataNode[] nodes, ScriptAttribute[] attributes, Vector3[] vectors, ulong[] hashes, string[] strings, IReadOnlyList<string> notes)
    {
        _nodes = nodes;
        Attributes = attributes;
        Vectors = vectors;
        Hashes = hashes;
        Strings = strings;
        Notes = notes;
        Root = nodes.Length > 0 ? nodes[0] : null;
    }

    /// <summary>The first node, which holds the rest (tagged "root" in every retail file).</summary>
    public ScriptDataNode? Root { get; }

    public IReadOnlyList<ScriptDataNode> Nodes => _nodes;

    public IReadOnlyList<ScriptAttribute> Attributes { get; }

    public IReadOnlyList<Vector3> Vectors { get; }

    /// <summary>The 64-bit hashes that <see cref="ScriptValueKind.Hash"/> attributes index.</summary>
    public IReadOnlyList<ulong> Hashes { get; }

    public IReadOnlyList<string> Strings { get; }

    /// <summary>What did not fit: indices out of range, nodes not reached from the root.</summary>
    public IReadOnlyList<string> Notes { get; }

    /// <summary>Whether a decoded PSIN file is script data (its root record is the script-data struct).</summary>
    public static bool IsScriptData(MetaDocument document) =>
        document.RootBlock is { } root && document.Blocks[root - 1].Type == RootStruct;

    /// <summary>Reads a PSIN file's script-data tree, or returns null if it is not script data.</summary>
    /// <exception cref="InvalidDataException">It is script data, but its arrays do not fit.</exception>
    public static ScriptDataTree? TryRead(MetaDocument document)
    {
        if (!IsScriptData(document))
        {
            return null;
        }

        ReadOnlyMemory<byte> rootData = document.Blocks[document.RootBlock!.Value - 1].Data;
        ReadOnlySpan<byte> root = rootData.Span;
        MetaStruct? rootStruct = document.Structs.GetValueOrDefault(RootStruct);
        var notes = new List<string>();

        ReadOnlySpan<byte> Array(uint field, int fallback, int stride, string what, out int count)
        {
            ReadOnlySpan<byte> root = rootData.Span;
            int at = Offset(rootStruct, field, fallback);
            count = 0;
            if (at + 16 > root.Length)
            {
                throw new InvalidDataException($"The script-data root record is too short for its {what}.");
            }

            count = (int)BinaryPrimitives.ReadUInt32LittleEndian(root[at..]);
            ulong pointer = BinaryPrimitives.ReadUInt64LittleEndian(root[(at + 8)..]);
            if (count == 0)
            {
                return [];
            }

            if (document.Resolve(pointer) is not { } target || target.Offset + ((long)count * stride) > target.Block.Data.Length)
            {
                throw new InvalidDataException($"The script data's {what} ({count:N0}) point outside the file.");
            }

            return target.Block.Data.Span.Slice(target.Offset, count * stride);
        }

        MetaStruct? nodeStruct = ElementStruct(document, rootStruct, NodesField);
        MetaStruct? attributeStruct = ElementStruct(document, rootStruct, AttributesField);
        int nodeStride = (int)(nodeStruct?.Size ?? 16);
        int attributeStride = (int)(attributeStruct?.Size ?? 16);

        ReadOnlySpan<byte> attributeData = Array(AttributesField, 0x00, attributeStride, "attributes", out int attributeCount);
        ReadOnlySpan<byte> vectorData = Array(VectorsField, 0x20, 12, "vectors", out int vectorCount);
        ReadOnlySpan<byte> hashData = Array(HashesField, 0x30, 8, "64-bit hashes", out int hashCount);
        ReadOnlySpan<byte> nodeData = Array(NodesField, 0x40, nodeStride, "nodes", out int nodeCount);
        string[] strings = ReadStrings(document, rootStruct, root, notes);

        var attributes = new ScriptAttribute[attributeCount];
        int aName = Offset(attributeStruct, NameField, 0), aHash = Offset(attributeStruct, ValueHashField, 4), aRaw = Offset(attributeStruct, RawField, 8), aKind = Offset(attributeStruct, KindField, 12);
        int badValues = 0;
        for (int i = 0; i < attributeCount; i++)
        {
            ReadOnlySpan<byte> a = attributeData.Slice(i * attributeStride, attributeStride);
            var kind = (ScriptValueKind)a[aKind];
            uint raw = BinaryPrimitives.ReadUInt32LittleEndian(a[aRaw..]);
            attributes[i] = new ScriptAttribute(BinaryPrimitives.ReadUInt32LittleEndian(a[aName..]), BinaryPrimitives.ReadUInt32LittleEndian(a[aHash..]), kind, raw);
            bool fits = kind switch
            {
                ScriptValueKind.Vector => raw < vectorCount,
                ScriptValueKind.Hash => raw < hashCount,
                ScriptValueKind.String => raw < strings.Length,
                ScriptValueKind.Boolean => raw <= 1,
                ScriptValueKind.Float or ScriptValueKind.Integer => true,
                _ => false,
            };
            badValues += fits ? 0 : 1;
        }

        if (badValues > 0)
        {
            notes.Add($"{badValues:N0} attributes have a kind Angel9 does not know or an index out of range; they show as raw numbers.");
        }

        var vectors = new Vector3[vectorCount];
        for (int i = 0; i < vectorCount; i++)
        {
            ReadOnlySpan<byte> v = vectorData.Slice(i * 12, 12);
            vectors[i] = new Vector3(
                BinaryPrimitives.ReadSingleLittleEndian(v),
                BinaryPrimitives.ReadSingleLittleEndian(v[4..]),
                BinaryPrimitives.ReadSingleLittleEndian(v[8..]));
        }

        ulong[] hashes = new ulong[hashCount];
        for (int i = 0; i < hashCount; i++)
        {
            hashes[i] = BinaryPrimitives.ReadUInt64LittleEndian(hashData[(i * 8)..]);
        }

        ScriptDataNode[] nodes = ReadNodes(nodeData, nodeStride, nodeCount, nodeStruct, attributes, notes);
        return new ScriptDataTree(nodes, attributes, vectors, hashes, strings, notes);
    }

    private static ScriptDataNode[] ReadNodes(ReadOnlySpan<byte> data, int stride, int count, MetaStruct? schema, ScriptAttribute[] attributes, List<string> notes)
    {
        int nName = Offset(schema, NameField, 0), nParent = Offset(schema, ParentField, 4), nChild = Offset(schema, FirstChildField, 6),
            nSibling = Offset(schema, NextSiblingField, 8), nStart = Offset(schema, AttributeStartField, 12), nCount = Offset(schema, AttributeCountField, 14);

        var raw = new (uint Name, ushort Parent, ushort Child, ushort Sibling, ushort Start, byte Count)[count];
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> n = data.Slice(i * stride, stride);
            raw[i] = (BinaryPrimitives.ReadUInt32LittleEndian(n[nName..]), BinaryPrimitives.ReadUInt16LittleEndian(n[nParent..]),
                BinaryPrimitives.ReadUInt16LittleEndian(n[nChild..]), BinaryPrimitives.ReadUInt16LittleEndian(n[nSibling..]),
                BinaryPrimitives.ReadUInt16LittleEndian(n[nStart..]), n[nCount]);
        }

        // Nodes are built from the root down, following first-child and next-sibling links, so a
        // node's parent always exists first and a loop cannot recurse forever.
        var nodes = new ScriptDataNode?[count];
        int badRuns = 0, badLinks = 0;
        ScriptAttribute[] AttributesOf(int index)
        {
            (_, _, _, _, ushort start, byte n) = raw[index];
            if (n == 0)
            {
                return [];
            }

            if (start + n > attributes.Length)
            {
                badRuns++;
                return [];
            }

            return attributes.AsSpan(start, n).ToArray();
        }

        if (count > 0)
        {
            nodes[0] = new ScriptDataNode(0, raw[0].Name, null, AttributesOf(0));
            var stack = new Stack<int>();
            stack.Push(0);
            while (stack.Count > 0)
            {
                int parentIndex = stack.Pop();
                ScriptDataNode parent = nodes[parentIndex]!;
                int child = raw[parentIndex].Child;
                int guard = 0;
                while (child != None && guard++ < count)
                {
                    if (child >= count || nodes[child] is not null)
                    {
                        badLinks++;
                        break;
                    }

                    if (raw[child].Parent != parentIndex)
                    {
                        badLinks++;
                    }

                    var node = new ScriptDataNode(child, raw[child].Name, parent, AttributesOf(child));
                    nodes[child] = node;
                    parent.Add(node);
                    stack.Push(child);
                    child = raw[child].Sibling;
                }
            }
        }

        int unreached = nodes.Count(n => n is null);
        if (unreached > 0)
        {
            notes.Add($"{unreached:N0} of {count:N0} nodes are not reached from the root; they are left out.");
        }

        if (badLinks > 0)
        {
            notes.Add($"{badLinks:N0} child or parent links do not agree.");
        }

        if (badRuns > 0)
        {
            notes.Add($"{badRuns:N0} nodes name attributes past the end of the list; they show none.");
        }

        return [.. nodes.OfType<ScriptDataNode>().OrderBy(n => n.Index)];
    }

    private static string[] ReadStrings(MetaDocument document, MetaStruct? rootStruct, ReadOnlySpan<byte> root, List<string> notes)
    {
        int at = Offset(rootStruct, StringsField, 0x10);
        if (at + 16 > root.Length)
        {
            return [];
        }

        int count = (int)BinaryPrimitives.ReadUInt32LittleEndian(root[at..]);
        if (count == 0)
        {
            return [];
        }

        // Strings are reported as pointer (u64) + u16 length pairs; none occur in the retail files.
        notes.Add($"The document has {count:N0} strings, which Angel9 has not seen before; they are not read.");
        _ = document;
        return [];
    }

    /// <summary>The struct of a container field's elements, from the schema.</summary>
    private static MetaStruct? ElementStruct(MetaDocument document, MetaStruct? owner, uint field)
    {
        if (owner is null)
        {
            return null;
        }

        for (int i = 0; i < owner.Fields.Count; i++)
        {
            MetaField f = owner.Fields[i];
            if (f.NameHash == field && f.Element < owner.Fields.Count && owner.Fields[f.Element] is { IsElementDescriptor: true, Type: MetaTypes.Struct } element)
            {
                return document.Structs.GetValueOrDefault(element.Reference);
            }
        }

        return null;
    }

    private static int Offset(MetaStruct? schema, uint field, int fallback)
    {
        if (schema is not null)
        {
            foreach (MetaField f in schema.Fields)
            {
                if (f.NameHash == field && !f.IsElementDescriptor)
                {
                    return (int)f.Offset;
                }
            }
        }

        return fallback;
    }

    /// <summary>The value of an attribute as text, with hashes named where <paramref name="nameOf"/> knows them.</summary>
    public string ValueText(ScriptAttribute attribute, Func<uint, string?> nameOf)
    {
        switch (attribute.Kind)
        {
            case ScriptValueKind.Vector when attribute.Raw < Vectors.Count:
                Vector3 v = Vectors[(int)attribute.Raw];
                return FormattableString.Invariant($"{v.X:0.###}, {v.Y:0.###}, {v.Z:0.###}");
            case ScriptValueKind.Float:
                return BitConverter.UInt32BitsToSingle(attribute.Raw).ToString("0.######", System.Globalization.CultureInfo.InvariantCulture);
            case ScriptValueKind.Integer:
                return ((int)attribute.Raw).ToString(System.Globalization.CultureInfo.InvariantCulture);
            case ScriptValueKind.Boolean:
                return attribute.Raw != 0 ? "true" : "false";
            case ScriptValueKind.String when attribute.Raw < Strings.Count:
                return Strings[(int)attribute.Raw];
            case ScriptValueKind.Hash:
                return nameOf(attribute.ValueHash) ?? $"0x{attribute.ValueHash:X8}";
            default:
                return $"0x{attribute.Raw:X8}";
        }
    }

    /// <summary>The 64-bit hash a <see cref="ScriptValueKind.Hash"/> attribute indexes, or null.</summary>
    public ulong? Hash64(ScriptAttribute attribute) =>
        attribute.Kind == ScriptValueKind.Hash && attribute.Raw < Hashes.Count ? Hashes[(int)attribute.Raw] : null;

    /// <summary>The vector a <see cref="ScriptValueKind.Vector"/> attribute indexes, or null.</summary>
    public Vector3? Vector(ScriptAttribute attribute) =>
        attribute.Kind == ScriptValueKind.Vector && attribute.Raw < Vectors.Count ? Vectors[(int)attribute.Raw] : null;
}
