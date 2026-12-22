using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Xml;

namespace Angel9.Formats.Metadata;

/// <summary>
/// RBF0, a binary form of XML. As PercyStar reports it (unverified): "RBF0", then tokens.
/// FF FF closes an element; FD FF is followed by a u32 length and that much text; FB FF
/// (seen right after the magic) is skipped with the two bytes after it. Any other byte is a
/// name index followed by a type byte: an index equal to the number of names seen so far
/// introduces a new name (u16 length, bytes). Types: 0x00 element (six unknown bytes
/// follow), 0x10 u32, 0x20 bool, 0x30 u8, 0x40 f32, 0x50 three f32, 0x60 string (u16
/// length, bytes); the attribute types belong to the element they follow.
/// </summary>
public static class RbfFile
{
    public const int MaxDepth = 256;

    public static bool HasMagic(ReadOnlySpan<byte> data) => data.StartsWith("RBF0"u8);

    /// <summary>The document as XML. Data the format description does not cover ends it early, with a note.</summary>
    /// <exception cref="InvalidDataException">Not an RBF0 file.</exception>
    public static (string Xml, string? Problem) ToXml(ReadOnlySpan<byte> data)
    {
        (Node root, string? problem) = Parse(data);
        var text = new StringBuilder();
        using (XmlWriter xml = XmlWriter.Create(text, new XmlWriterSettings { Indent = true, IndentChars = "  ", OmitXmlDeclaration = true, ConformanceLevel = ConformanceLevel.Fragment }))
        {
            foreach (Node node in root.Children)
            {
                Write(xml, node);
            }

            if (problem is not null)
            {
                xml.WriteComment($" Decoding stopped: {problem} ");
            }
        }

        return (text.ToString(), problem);
    }

    /// <summary>The name of the first element, or null.</summary>
    public static string? RootName(ReadOnlySpan<byte> data)
    {
        try
        {
            (Node root, _) = Parse(data, stopAfterFirstElement: true);
            return root.Children.FirstOrDefault()?.Name;
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private static (Node Root, string? Problem) Parse(ReadOnlySpan<byte> data, bool stopAfterFirstElement = false)
    {
        if (!HasMagic(data))
        {
            throw new InvalidDataException("Not an RBF0 file.");
        }

        var root = new Node("#root");
        var stack = new Stack<Node>();
        stack.Push(root);
        var names = new List<string>();
        int position = 4;
        while (position < data.Length)
        {
            if (position + 2 > data.Length)
            {
                return (root, "a token is cut off at the end");
            }

            byte first = data[position];
            byte second = data[position + 1];
            if (first == 0xFF)
            {
                if (second == 0xFF && stack.Count > 1)
                {
                    stack.Pop();
                }

                position += 2;
                continue;
            }

            if (first == 0xFB && second == 0xFF)
            {
                position += 4;
                continue;
            }

            if (first == 0xFD && second == 0xFF)
            {
                if (position + 6 > data.Length)
                {
                    return (root, "text is cut off");
                }

                uint length = BinaryPrimitives.ReadUInt32LittleEndian(data[(position + 2)..]);
                if (length > data.Length - position - 6)
                {
                    return (root, "text runs past the end");
                }

                ReadOnlySpan<byte> bytes = data.Slice(position + 6, (int)length);
                if (!bytes.IsEmpty && bytes[^1] == 0)
                {
                    bytes = bytes[..^1];
                }

                stack.Peek().Children.Add(new Node("#text") { Text = Encoding.UTF8.GetString(bytes) });
                position += 6 + (int)length;
                continue;
            }

            int index = first;
            byte type = second;
            position += 2;
            string name;
            if (index == names.Count)
            {
                if (position + 2 > data.Length)
                {
                    return (root, "a name is cut off");
                }

                int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(data[position..]);
                if (nameLength > data.Length - position - 2)
                {
                    return (root, "a name runs past the end");
                }

                name = Encoding.UTF8.GetString(data.Slice(position + 2, nameLength));
                names.Add(name);
                position += 2 + nameLength;
            }
            else if (index < names.Count)
            {
                name = names[index];
            }
            else
            {
                return (root, $"name index {index} at 0x{position - 2:X} has not been introduced");
            }

            Node current = stack.Peek();
            switch (type)
            {
                case 0x00:
                    if (stack.Count > MaxDepth)
                    {
                        return (root, "elements are nested too deeply");
                    }

                    var element = new Node(name);
                    current.Children.Add(element);
                    stack.Push(element);
                    position += 6;
                    if (stopAfterFirstElement)
                    {
                        return (root, null);
                    }

                    break;
                case 0x10 when position + 4 <= data.Length:
                    current.Attributes.Add((name, BinaryPrimitives.ReadUInt32LittleEndian(data[position..]).ToString(CultureInfo.InvariantCulture)));
                    position += 4;
                    break;
                case 0x20 when position + 1 <= data.Length:
                    current.Attributes.Add((name, data[position] != 0 ? "true" : "false"));
                    position += 1;
                    break;
                case 0x30 when position + 1 <= data.Length:
                    current.Attributes.Add((name, data[position].ToString(CultureInfo.InvariantCulture)));
                    position += 1;
                    break;
                case 0x40 when position + 4 <= data.Length:
                    current.Attributes.Add((name, Float(data[position..])));
                    position += 4;
                    break;
                case 0x50 when position + 12 <= data.Length:
                    current.Attributes.Add((name, $"{Float(data[position..])},{Float(data[(position + 4)..])},{Float(data[(position + 8)..])}"));
                    position += 12;
                    break;
                case 0x60 when position + 2 <= data.Length:
                    int length = BinaryPrimitives.ReadUInt16LittleEndian(data[position..]);
                    if (length > data.Length - position - 2)
                    {
                        return (root, "a string runs past the end");
                    }

                    current.Attributes.Add((name, Encoding.UTF8.GetString(data.Slice(position + 2, length))));
                    position += 2 + length;
                    break;
                default:
                    return (root, $"type 0x{type:X2} at 0x{position - 1:X} is not described");
            }
        }

        return (root, null);
    }

    private static void Write(XmlWriter xml, Node node)
    {
        if (node.Name == "#text")
        {
            xml.WriteString(Clean(node.Text ?? string.Empty));
            return;
        }

        xml.WriteStartElement(SafeName(node.Name));
        var written = new HashSet<string>(StringComparer.Ordinal);
        foreach ((string name, string value) in node.Attributes)
        {
            // A repeated attribute name keeps its first value; XML allows only one.
            string attribute = SafeName(name);
            if (written.Add(attribute))
            {
                xml.WriteAttributeString(attribute, Clean(value));
            }
        }

        foreach (Node child in node.Children)
        {
            Write(xml, child);
        }

        xml.WriteEndElement();
    }

    /// <summary>Any string as an XML name; "xmlns" is reserved, so it gets an underscore.</summary>
    private static string SafeName(string name)
    {
        string encoded = XmlConvert.EncodeLocalName(name.Length == 0 ? "_" : name)!;
        return encoded.StartsWith("xmlns", StringComparison.OrdinalIgnoreCase) ? "_" + encoded : encoded;
    }

    private static string Float(ReadOnlySpan<byte> data) =>
        BinaryPrimitives.ReadSingleLittleEndian(data).ToString(CultureInfo.InvariantCulture);

    private static string Clean(string text) => XmlText.Clean(text);

    private sealed class Node(string name)
    {
        public string Name { get; } = name;

        public string? Text { get; init; }

        public List<(string Name, string Value)> Attributes { get; } = [];

        public List<Node> Children { get; } = [];
    }
}
