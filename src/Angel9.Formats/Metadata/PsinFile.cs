using System.Buffers.Binary;
using System.Text;

namespace Angel9.Formats.Metadata;

/// <summary>One section of a PSIN file: a 4-character tag and its bytes, header included.</summary>
public sealed record PsinSection(string Tag, int Offset, int Length);

/// <summary>
/// A PSIN metadata file. What other tools report (rpf9-explorer and PercyStar agree where
/// both describe something; nothing is verified here):
/// <list type="bullet">
/// <item>Sections of a 4-byte tag and a big-endian length that includes the 8-byte header,
/// either PSIN LSCH LENM LSNS LGID LRSC CHKS or PSIN PMAP PSCH PSIG STDN STNS CHKS. Everything
/// inside sections is little-endian. Only the first variant is decoded.</item>
/// <item>PSIN: a directory of 16-byte rows (u32 type, u32 size, 8 filler bytes) ended by eight
/// 0x70 bytes, then the blocks, each starting on a 16-byte boundary.</item>
/// <item>LSCH: 32-byte struct headers (hash, …, eight 0xAA bytes at +16, u32 size at +24,
/// u16 field count at +30), then every struct's 16-byte field descriptors.</item>
/// <item>LENM: 24-byte enum headers (hash, eight 0xEE bytes at +8, u32 count at +16), then
/// 16-byte values (i64 value, u32 name hash).</item>
/// <item>LRSC: "0DRP", version, and at +24 the root block number.</item>
/// <item>CHKS (20 bytes): big-endian file length, checksum and a platform word. The checksum
/// is joaat with seed 0x3FAC7125 over every byte, each sign-extended, with the length and
/// checksum words counted as zero (rpf9-explorer only).</item>
/// </list>
/// </summary>
public sealed class PsinFile
{
    public const uint ChecksumSeed = 0x3FAC7125;

    private static readonly string[] SchemaVariant = ["PSIN", "LSCH", "LENM", "LSNS", "LGID", "LRSC", "CHKS"];
    private static readonly string[] SignatureVariant = ["PSIN", "PMAP", "PSCH", "PSIG", "STDN", "STNS", "CHKS"];

    private PsinFile(IReadOnlyList<PsinSection> sections, bool? checksumMatches, uint? platform, MetaDocument? document, IReadOnlyList<string> notes)
    {
        Sections = sections;
        ChecksumMatches = checksumMatches;
        Platform = platform;
        Document = document;
        Notes = notes;
    }

    public IReadOnlyList<PsinSection> Sections { get; }

    /// <summary>Null when there is no CHKS section to check.</summary>
    public bool? ChecksumMatches { get; }

    /// <summary>The last word of CHKS, whose meaning is unknown.</summary>
    public uint? Platform { get; }

    /// <summary>The decoded schema and blocks, for the variant with an LSCH schema; null otherwise.</summary>
    public MetaDocument? Document { get; }

    public IReadOnlyList<string> Notes { get; }

    public bool IsSchemaVariant => Sections.Select(s => s.Tag).Take(2).SequenceEqual(SchemaVariant.Take(2));

    public static bool HasMagic(ReadOnlySpan<byte> data) => data.StartsWith("PSIN"u8);

    /// <exception cref="InvalidDataException">Not a PSIN file.</exception>
    public static PsinFile Read(ReadOnlyMemory<byte> file)
    {
        ReadOnlySpan<byte> data = file.Span;
        if (data.Length < 16 || !HasMagic(data))
        {
            throw new InvalidDataException("Not a PSIN file.");
        }

        var notes = new List<string>();
        List<PsinSection> sections = ReadSections(data, notes);
        string[] tags = [.. sections.Select(s => s.Tag)];
        if (!tags.SequenceEqual(SchemaVariant) && !tags.SequenceEqual(SignatureVariant))
        {
            notes.Add($"Sections {string.Join(" ", tags)} are not one of the two reported layouts.");
        }

        (bool? checksum, uint? platform) = CheckChecksum(data, sections, notes);

        MetaDocument? document = null;
        if (sections.Any(s => s.Tag == "LSCH"))
        {
            document = ReadDocument(file, sections, notes);
        }
        else
        {
            notes.Add("This variant has no LSCH schema; only its sections are listed.");
        }

        return new PsinFile(sections, checksum, platform, document, notes);
    }

    /// <summary>The checksum as reported: joaat from seed 0x3FAC7125 over sign-extended bytes, with CHKS +8..+15 as zero.</summary>
    public static uint ComputeChecksum(ReadOnlySpan<byte> data, int checksumSection)
    {
        uint hash = ChecksumSeed;
        for (int i = 0; i < data.Length; i++)
        {
            bool zeroed = i >= checksumSection + 8 && i < checksumSection + 16;
            hash += zeroed ? 0 : (uint)(sbyte)data[i];
            hash += hash << 10;
            hash ^= hash >> 6;
        }

        hash += hash << 3;
        hash ^= hash >> 11;
        hash += hash << 15;
        return hash;
    }

    private static List<PsinSection> ReadSections(ReadOnlySpan<byte> data, List<string> notes)
    {
        var sections = new List<PsinSection>();
        int position = 0;
        while (position + 8 <= data.Length)
        {
            string tag = Encoding.ASCII.GetString(data.Slice(position, 4));
            uint length = BinaryPrimitives.ReadUInt32BigEndian(data[(position + 4)..]);
            if (length < 8 || length > data.Length - position)
            {
                notes.Add($"Section {tag} at 0x{position:X} claims {length} bytes, which does not fit; reading stopped there.");
                break;
            }

            sections.Add(new PsinSection(tag, position, (int)length));
            position += (int)length;
        }

        if (position != data.Length)
        {
            notes.Add($"{data.Length - position} bytes follow the last section.");
        }

        return sections;
    }

    private static (bool?, uint?) CheckChecksum(ReadOnlySpan<byte> data, List<PsinSection> sections, List<string> notes)
    {
        if (sections.Count == 0 || sections[^1] is not { Tag: "CHKS" } chks)
        {
            notes.Add("There is no CHKS section at the end.");
            return (null, null);
        }

        if (chks.Length != 20)
        {
            notes.Add($"CHKS is {chks.Length} bytes; 20 were expected.");
            return (null, null);
        }

        uint length = BinaryPrimitives.ReadUInt32BigEndian(data[(chks.Offset + 8)..]);
        uint stored = BinaryPrimitives.ReadUInt32BigEndian(data[(chks.Offset + 12)..]);
        uint platform = BinaryPrimitives.ReadUInt32BigEndian(data[(chks.Offset + 16)..]);
        bool matches = length == data.Length && stored == ComputeChecksum(data, chks.Offset);
        if (length != data.Length)
        {
            notes.Add($"CHKS gives the file length as {length}; it is {data.Length}.");
        }

        return (matches, platform);
    }

    private static MetaDocument ReadDocument(ReadOnlyMemory<byte> file, List<PsinSection> sections, List<string> notes)
    {
        ReadOnlyMemory<byte> Body(PsinSection section) => file.Slice(section.Offset + 8, section.Length - 8);

        IReadOnlyList<MetaBlock> blocks = sections.FirstOrDefault(s => s.Tag == "PSIN") is { } psin ? ReadBlocks(file, psin, notes) : [];
        IReadOnlyList<MetaStruct> structs = sections.FirstOrDefault(s => s.Tag == "LSCH") is { } lsch ? ReadSchema(Body(lsch).Span, notes) : [];
        IReadOnlyList<MetaEnum> enums = sections.FirstOrDefault(s => s.Tag == "LENM") is { } lenm ? ReadEnums(Body(lenm).Span, notes) : [];

        int? root = null;
        if (sections.FirstOrDefault(s => s.Tag == "LRSC") is { } lrsc && lrsc.Length >= 0x20)
        {
            ReadOnlySpan<byte> body = Body(lrsc).Span;
            if (body.StartsWith("0DRP"u8))
            {
                root = (int)BinaryPrimitives.ReadUInt32LittleEndian(body[16..]);
            }
        }

        return new MetaDocument("PSIN", structs, enums, blocks, root, notes);
    }

    private static List<MetaBlock> ReadBlocks(ReadOnlyMemory<byte> file, PsinSection psin, List<string> notes)
    {
        ReadOnlySpan<byte> data = file.Span;
        int end = psin.Offset + psin.Length;
        var rows = new List<(uint Type, uint Size)>();
        int position = psin.Offset + 8;
        while (true)
        {
            if (position + 8 > end)
            {
                notes.Add("The PSIN block directory has no end marker.");
                return [];
            }

            if (data.Slice(position, 8).IndexOfAnyExcept((byte)0x70) < 0)
            {
                position += 8;
                break;
            }

            if (position + 16 > end)
            {
                notes.Add("The PSIN block directory runs past its section.");
                return [];
            }

            rows.Add((BinaryPrimitives.ReadUInt32LittleEndian(data[position..]), BinaryPrimitives.ReadUInt32LittleEndian(data[(position + 4)..])));
            position += 16;
        }

        var blocks = new List<MetaBlock>(rows.Count);
        for (int i = 0; i < rows.Count; i++)
        {
            position = (position + 15) & ~15;
            if (rows[i].Size > end - position)
            {
                notes.Add($"Block {i + 1} runs past the PSIN section; the rest are left out.");
                break;
            }

            blocks.Add(new MetaBlock(i + 1, rows[i].Type, file.Slice(position, (int)rows[i].Size)));
            position += (int)rows[i].Size;
        }

        if (blocks.Count == rows.Count && ((position + 15) & ~15) != end && position != end)
        {
            notes.Add("The PSIN blocks do not end where the section does.");
        }

        return blocks;
    }

    /// <summary>LSCH: struct headers while the 0xAA marker is there, then all their fields.</summary>
    internal static List<MetaStruct> ReadSchema(ReadOnlySpan<byte> body, List<string> notes)
    {
        var headers = new List<(uint Hash, uint Size, int Fields)>();
        for (int at = 0; at + 32 <= body.Length; at += 32)
        {
            if (body.Slice(at + 16, 8).IndexOfAnyExcept((byte)0xAA) >= 0)
            {
                break;
            }

            headers.Add((BinaryPrimitives.ReadUInt32LittleEndian(body[at..]), BinaryPrimitives.ReadUInt32LittleEndian(body[(at + 24)..]), BinaryPrimitives.ReadUInt16LittleEndian(body[(at + 30)..])));
        }

        int expected = (headers.Count * 32) + (headers.Sum(h => h.Fields) * 16);
        if (expected != body.Length)
        {
            notes.Add($"The schema holds {body.Length} bytes; its {headers.Count} structs account for {expected}.");
        }

        var structs = new List<MetaStruct>(headers.Count);
        int field = headers.Count * 32;
        foreach ((uint hash, uint size, int count) in headers)
        {
            if (field + (count * 16) > body.Length)
            {
                notes.Add("The schema's field list is cut short.");
                break;
            }

            structs.Add(new MetaStruct(hash, size, ReadFields(body.Slice(field, count * 16), count)));
            field += count * 16;
        }

        return structs;
    }

    /// <summary>16-byte field descriptors: name hash, offset, kind, subcode, element index, reference.</summary>
    internal static List<MetaField> ReadFields(ReadOnlySpan<byte> data, int count)
    {
        var fields = new List<MetaField>(count);
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> f = data.Slice(i * 16, 16);
            fields.Add(new MetaField(
                BinaryPrimitives.ReadUInt32LittleEndian(f),
                BinaryPrimitives.ReadUInt32LittleEndian(f[4..]),
                f[8],
                f[9],
                BinaryPrimitives.ReadUInt16LittleEndian(f[10..]),
                BinaryPrimitives.ReadUInt32LittleEndian(f[12..])));
        }

        return fields;
    }

    private static List<MetaEnum> ReadEnums(ReadOnlySpan<byte> body, List<string> notes)
    {
        var headers = new List<(uint Hash, int Count)>();
        int at = 0;
        for (; at + 24 <= body.Length && body.Slice(at + 8, 8).IndexOfAnyExcept((byte)0xEE) < 0; at += 24)
        {
            headers.Add((BinaryPrimitives.ReadUInt32LittleEndian(body[at..]), (int)BinaryPrimitives.ReadUInt32LittleEndian(body[(at + 16)..])));
        }

        var enums = new List<MetaEnum>(headers.Count);
        foreach ((uint hash, int count) in headers)
        {
            if (count < 0 || at + ((long)count * 16) > body.Length)
            {
                notes.Add("The enum list is cut short.");
                break;
            }

            var values = new List<(long, uint)>(count);
            for (int i = 0; i < count; i++, at += 16)
            {
                values.Add((BinaryPrimitives.ReadInt64LittleEndian(body[at..]), BinaryPrimitives.ReadUInt32LittleEndian(body[(at + 8)..])));
            }

            enums.Add(new MetaEnum(hash, values));
        }

        return enums;
    }
}
