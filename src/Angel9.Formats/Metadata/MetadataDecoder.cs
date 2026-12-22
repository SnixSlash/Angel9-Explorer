using Angel9.Core.Naming;
using Angel9.Formats.Resources;

namespace Angel9.Formats.Metadata;

/// <summary>Metadata turned into text: XML for structured formats, lines for text tables.</summary>
/// <param name="Description">One line saying what it is and how well it decoded.</param>
public sealed record DecodedMetadata(string Text, string Description, IReadOnlyList<string> Notes);

/// <summary>Turns PSIN, RBF0 and 0DRP metadata into readable text.</summary>
public static class MetadataDecoder
{
    /// <summary>Decodes a PSIN or RBF0 file, or returns null if the data is neither.</summary>
    /// <exception cref="InvalidDataException">It starts like one but cannot be read.</exception>
    public static DecodedMetadata? TryDecode(ReadOnlyMemory<byte> data, NameDictionary names)
    {
        if (PsinFile.HasMagic(data.Span))
        {
            PsinFile file = PsinFile.Read(data);
            string checksum = file.ChecksumMatches switch
            {
                true => "checksum matches",
                false => "checksum does NOT match",
                null => "no checksum",
            };

            if (file.Document is not { } document)
            {
                string sections = string.Join("\n", file.Sections.Select(s => $"{s.Tag}  at 0x{s.Offset:X}, {s.Length:N0} bytes"));
                return new DecodedMetadata(sections, $"PSIN metadata without a schema ({checksum}); its sections are listed.", file.Notes);
            }

            return FromDocument(document, names, $"PSIN metadata, {checksum}", file.Notes);
        }

        if (RbfFile.HasMagic(data.Span))
        {
            (string xml, string? problem) = RbfFile.ToXml(data.Span);
            return new DecodedMetadata(
                xml,
                problem is null ? "RBF0 binary XML" : $"RBF0 binary XML, decoded only in part ({problem})",
                problem is null ? [] : [problem]);
        }

        return null;
    }

    /// <summary>Decodes a 0DRP metadata resource, or returns null if it is not one. Its notes include how it was put together.</summary>
    /// <exception cref="InvalidDataException">It says it is one but its tables do not fit.</exception>
    public static DecodedMetadata? TryDecode(ResourceData resource, NameDictionary names)
    {
        if (MetaResource.TryRead(resource) is not { } document)
        {
            return null;
        }

        if (TextTable.TryRead(document) is { } strings)
        {
            return new DecodedMetadata(string.Join("\n", strings), $"Text table, {strings.Count:N0} strings", [.. resource.Notes, .. document.Notes]);
        }

        return FromDocument(document, names, "Metadata resource", [.. resource.Notes, .. document.Notes]);
    }

    private static DecodedMetadata FromDocument(MetaDocument document, NameDictionary names, string what, IReadOnlyList<string> notes)
    {
        MetaXml xml = MetaXmlWriter.Write(document, names);
        int total = xml.NamedHashes + xml.UnnamedHashes;
        string named = total == 0 ? string.Empty : $"; {xml.NamedHashes:N0} of {total:N0} names known";
        string root = document.RootBlock is null ? "; no root record, so every block is listed" : string.Empty;
        string cut = xml.Truncated ? "; the output was cut short" : string.Empty;
        return new DecodedMetadata(
            xml.Text,
            $"{what}, {document.Blocks.Count:N0} blocks, {document.Structs.Count:N0} structs{named}{root}{cut}",
            notes);
    }
}
