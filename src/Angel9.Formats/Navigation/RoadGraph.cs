using System.Buffers.Binary;
using System.Numerics;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.IO;
using Angel9.Formats.Metadata;
using Angel9.Formats.Resources;

namespace Angel9.Formats.Navigation;

/// <summary>A node of the road graph (the game's path node, what GTA V kept in .ynd files).</summary>
/// <param name="Flags">The 51-bit flag set, as stored (8 bytes).</param>
/// <param name="StreetName">joaat of the street's location key; 0 for none.</param>
/// <param name="SpeedLimit">Metres per second.</param>
/// <param name="RoadClass">The enum at +0x2B: 0 the fastest roads, larger numbers slower streets (names unknown).</param>
/// <param name="FirstLink">Its links are <see cref="RoadGraph.Links"/>[FirstLink .. FirstLink + LinkCount].</param>
public readonly record struct RoadNode(Vector3 Position, ulong Flags, uint StreetName, float SpeedLimit, byte RoadClass, byte Kind, byte Density, int FirstLink, int LinkCount);

/// <summary>A link from one node to another.</summary>
/// <param name="Target">The node it leads to, by index.</param>
/// <param name="Length">Metres, as stored (whole metres).</param>
/// <param name="LanesTo">Lanes towards the target; 0 on the wrong way of a one-way road.</param>
/// <param name="Flags">The 11-bit flag set.</param>
public readonly record struct RoadLink(int Target, int Length, byte LanesTo, byte LanesFrom, uint Flags);

/// <summary>
/// The road and lane graph: nodes with links, one graph for the whole map, kept in two 0DRP
/// metadata resources in levels.rpf (one with the nodes, one with the links). Fields are read
/// by name hash through the resources' own schema; their meanings are from GTA6-Asset-Info
/// (GPL, facts only) and checked on the full install (docs/format-notes.md → Roads).
/// </summary>
public sealed class RoadGraph
{
    /// <summary>The struct of a node record (60 bytes).</summary>
    public const uint NodeStruct = 0x0C69A100;

    /// <summary>The struct of a link record (20 bytes).</summary>
    public const uint LinkStruct = 0x0F2DA4C2;

    // Node fields: the node's own struct, then fields of its "core" struct.
    private const uint NodeCore = 0x14DDBC4D;
    private const uint FirstLinkField = 0x7C2BFB66;
    private const uint PositionField = 0x0C928991;
    private const uint FlagsField = 0x4B621302;
    private const uint AddressField = 0x65F1B6A3;
    private const uint StreetField = 0xD2CFA3BC;
    private const uint SpeedField = 0x3B407343;
    private const uint KindField = 0xBD3CA0C8;
    private const uint ClassField = 0xBDA79497;
    private const uint LinkCountField = 0x12F96053;
    private const uint DensityField = 0x3D3377EC;

    // Link fields.
    private const uint TargetField = 0x888306FE;
    private const uint LengthField = 0x75B2CEA8;
    private const uint LanesToField = 0x5E323133;
    private const uint LanesFromField = 0xD85153A7;

    /// <summary>The smallest a nodes or links resource is (both are megabytes).</summary>
    private const long MinResourceBytes = 1 << 20;

    // Node flags that are known (bit numbers in the 51-bit set).
    public const int JunctionBit = 4;
    public const int WaterBit = 3;
    public const int TunnelBit = 5;

    private RoadGraph(RoadNode[] nodes, RoadLink[] links, IReadOnlyList<string> notes)
    {
        Nodes = nodes;
        Links = links;
        Notes = notes;
    }

    public RoadNode[] Nodes { get; }

    public RoadLink[] Links { get; }

    public IReadOnlyList<string> Notes { get; }

    public static RoadGraph Empty { get; } = new([], [], []);

    /// <summary>A node's links.</summary>
    public ReadOnlySpan<RoadLink> LinksOf(int node)
    {
        RoadNode n = Nodes[node];
        return n.FirstLink < 0 || n.FirstLink + n.LinkCount > Links.Length ? [] : Links.AsSpan(n.FirstLink, n.LinkCount);
    }

    public static bool HasFlag(ulong flags, int bit) => (flags & (1UL << bit)) != 0;

    /// <summary>A node's kind of road in words, from its flags and class.</summary>
    public static string Describe(in RoadNode node)
    {
        var words = new List<string> { $"class {node.RoadClass}" };
        if (HasFlag(node.Flags, WaterBit))
        {
            words.Add("water (boats)");
        }

        if (HasFlag(node.Flags, JunctionBit))
        {
            words.Add("junction");
        }

        if (HasFlag(node.Flags, TunnelBit))
        {
            words.Add("in a tunnel");
        }

        return string.Join(", ", words);
    }

    /// <summary>Which of the graph's two resources a resource is.</summary>
    public enum Part
    {
        None,
        Nodes,
        Links,
    }

    /// <summary>
    /// True for a resource that could be one of the two: a big metadata resource (both are
    /// megabytes, and on the full install their block tables are in their first block).
    /// </summary>
    public static bool MightHold(ArchiveEntry entry) => entry.Content == ContentKind.Metadata && entry.DecodedSize >= MinResourceBytes;

    /// <summary>Which part a resource is, from its first block's block table.</summary>
    /// <param name="types">A list to reuse for the block types.</param>
    public static Part Classify(ReadOnlySpan<byte> head, List<uint> types) =>
        !MetaView.TryReadBlockTypes(head, types) ? Part.None
        : types.Contains(NodeStruct) ? Part.Nodes
        : types.Contains(LinkStruct) ? Part.Links
        : Part.None;

    /// <summary>Finds the two resources in an archive; returns their entries, or nulls.</summary>
    public static (ArchiveEntry? Nodes, ArchiveEntry? Links) Find(IByteSource archive, ArchiveIndex index, CancellationToken cancellationToken = default)
    {
        ArchiveEntry? nodes = null;
        ArchiveEntry? links = null;
        var reader = new ResourceReader(archive);
        var types = new List<uint>();
        foreach (ArchiveEntry entry in index.Entries.Where(MightHold))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                switch (Classify(reader.ReadFirstBlock(entry), types))
                {
                    case Part.Nodes:
                        nodes ??= entry;
                        break;
                    case Part.Links:
                        links ??= entry;
                        break;
                }
            }
            catch (InvalidDataException)
            {
                // Not readable as indexed: not one of them.
            }

            if (nodes is not null && links is not null)
            {
                break;
            }
        }

        return (nodes, links);
    }

    /// <summary>Reads the graph from the two resources.</summary>
    /// <exception cref="InvalidDataException">They are not what they should be.</exception>
    public static RoadGraph Read(ResourceData nodesResource, ResourceData linksResource)
    {
        var notes = new List<string>();
        RoadLink[] links = ReadLinks(linksResource, notes);
        RoadNode[] nodes = ReadNodes(nodesResource, notes);
        int broken = 0;
        foreach (RoadNode node in nodes)
        {
            if (node.FirstLink < 0 || node.FirstLink + node.LinkCount > links.Length)
            {
                broken++;
            }
        }

        int outside = links.Count(l => l.Target < 0 || l.Target >= nodes.Length);
        if (broken > 0)
        {
            notes.Add($"{broken:N0} nodes name links past the end of the link list.");
        }

        if (outside > 0)
        {
            notes.Add($"{outside:N0} links lead to nodes that are not in the list.");
        }

        return new RoadGraph(nodes, links, notes);
    }

    /// <summary>Finds and reads the graph in an archive (levels.rpf), or returns null if it has none.</summary>
    /// <exception cref="InvalidDataException">The resources are there but do not decode.</exception>
    public static RoadGraph? Load(IByteSource archive, ArchiveIndex index, CancellationToken cancellationToken = default)
    {
        (ArchiveEntry? nodes, ArchiveEntry? links) = Find(archive, index, cancellationToken);
        if (nodes is null || links is null)
        {
            return null;
        }

        return Read(MetaResource.Assemble(archive, index, nodes, cancellationToken), MetaResource.Assemble(archive, index, links, cancellationToken));
    }

    private static RoadNode[] ReadNodes(ResourceData resource, List<string> notes)
    {
        (MetaView view, int block, StructLayout layout) = Open(resource, NodeStruct, "node");
        ReadOnlySpan<byte> data = view.Data(block);
        StructLayout? core = layout.Field(NodeCore) is { } coreField ? view.Layout(coreField.Reference) : null;
        int coreAt = layout.Field(NodeCore)?.Offset ?? 0;
        int Field(uint hash) => core?.Field(hash) is { } f ? coreAt + f.Offset : -1;
        int position = Field(PositionField);
        int flags = Field(FlagsField);
        int street = Field(StreetField);
        int speed = Field(SpeedField);
        int kind = Field(KindField);
        int roadClass = Field(ClassField);
        int linkCount = Field(LinkCountField);
        int density = Field(DensityField);
        int address = Field(AddressField);
        int firstLink = layout.Field(FirstLinkField)?.Offset ?? -1;
        if (position < 0 || firstLink < 0 || linkCount < 0)
        {
            throw new InvalidDataException("The node records lack a position, their links or their link count.");
        }

        int count = data.Length / layout.Size;
        var nodes = new RoadNode[count];
        int renumbered = 0;
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> r = data.Slice(i * layout.Size, layout.Size);
            if (address >= 0 && BinaryPrimitives.ReadUInt16LittleEndian(r[(address + 2)..]) != (i & 0xFFFF))
            {
                renumbered++;
            }

            nodes[i] = new RoadNode(
                new Vector3(F32(r, position), F32(r, position + 4), F32(r, position + 8)),
                flags >= 0 ? BinaryPrimitives.ReadUInt64LittleEndian(r[flags..]) : 0,
                street >= 0 ? BinaryPrimitives.ReadUInt32LittleEndian(r[street..]) : 0,
                speed >= 0 ? (float)BinaryPrimitives.ReadHalfLittleEndian(r[speed..]) : 0,
                roadClass >= 0 ? r[roadClass] : (byte)0,
                kind >= 0 ? r[kind] : (byte)0,
                density >= 0 ? r[density] : (byte)0,
                (int)BinaryPrimitives.ReadUInt32LittleEndian(r[firstLink..]),
                r[linkCount]);
        }

        if (renumbered > 0)
        {
            notes.Add($"{renumbered:N0} nodes carry an address other than their place in the list.");
        }

        return nodes;
    }

    private static RoadLink[] ReadLinks(ResourceData resource, List<string> notes)
    {
        (MetaView view, int block, StructLayout layout) = Open(resource, LinkStruct, "link");
        ReadOnlySpan<byte> data = view.Data(block);
        int target = layout.Field(TargetField)?.Offset ?? -1;
        int length = layout.Field(LengthField)?.Offset ?? -1;
        int lanesTo = layout.Field(LanesToField)?.Offset ?? -1;
        int lanesFrom = layout.Field(LanesFromField)?.Offset ?? -1;
        int flags = layout.Field(FlagsField)?.Offset ?? -1;
        if (target < 0)
        {
            throw new InvalidDataException("The link records lack a target.");
        }

        int count = data.Length / layout.Size;
        var links = new RoadLink[count];
        int otherArea = 0;
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> r = data.Slice(i * layout.Size, layout.Size);
            if (BinaryPrimitives.ReadUInt16LittleEndian(r[target..]) != 0)
            {
                otherArea++;
            }

            links[i] = new RoadLink(
                BinaryPrimitives.ReadUInt16LittleEndian(r[(target + 2)..]),
                length >= 0 ? BinaryPrimitives.ReadUInt16LittleEndian(r[length..]) : 0,
                lanesTo >= 0 ? r[lanesTo] : (byte)0,
                lanesFrom >= 0 ? r[lanesFrom] : (byte)0,
                flags >= 0 ? BinaryPrimitives.ReadUInt32LittleEndian(r[flags..]) : 0);
        }

        if (otherArea > 0)
        {
            notes.Add($"{otherArea:N0} links name a node area other than 0, which is not handled.");
        }

        return links;
    }

    /// <summary>The block of records of a struct, and its layout.</summary>
    private static (MetaView View, int Block, StructLayout Layout) Open(ResourceData resource, uint structHash, string what)
    {
        var view = new MetaView();
        if (!view.Open(resource))
        {
            throw new InvalidDataException($"The {what} resource is not 0DRP metadata.");
        }

        StructLayout layout = view.Layout(structHash) ?? throw new InvalidDataException($"The {what} resource does not describe its records.");
        for (int i = 0; i < view.Blocks.Count; i++)
        {
            if (view.Blocks[i].Type == structHash)
            {
                if (view.Data(i + 1).IsEmpty && view.Blocks[i].Size > 0)
                {
                    throw new InvalidDataException($"The {what} records lie outside the resource as read.");
                }

                return (view, i + 1, layout);
            }
        }

        throw new InvalidDataException($"The {what} resource holds no {what} records.");
    }

    private static float F32(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadSingleLittleEndian(data[at..]);
}
