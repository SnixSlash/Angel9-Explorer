using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Xml;
using Angel9.Core.Naming;

namespace Angel9.Formats.Metadata;

/// <summary>Metadata written out as XML, with how many hashes could be named.</summary>
public sealed record MetaXml(string Text, int NamedHashes, int UnnamedHashes, bool Truncated);

/// <summary>
/// Writes a <see cref="MetaDocument"/> as readable XML: the root record as nested elements,
/// arrays and pointed-to structs written in place. Names come from a <see cref="NameDictionary"/>;
/// unknown ones are written as <c>hash_XXXXXXXX</c>. Data that does not fit the schema is
/// marked in the output instead of stopping it.
/// </summary>
public sealed class MetaXmlWriter
{
    public const int MaxDepth = 32;
    public const int MaxItems = 100_000;
    public const int MaxOutputChars = 8 << 20;

    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    private readonly MetaDocument _document;
    private readonly NameDictionary _names;
    private readonly StringBuilder _text = new();
    private readonly XmlWriter _xml;
    private int _named;
    private int _unnamed;
    private bool _truncated;

    private MetaXmlWriter(MetaDocument document, NameDictionary names)
    {
        _document = document;
        _names = names;
        _xml = XmlWriter.Create(_text, new XmlWriterSettings { Indent = true, IndentChars = "  ", OmitXmlDeclaration = true });
    }

    public static MetaXml Write(MetaDocument document, NameDictionary? names = null)
    {
        var writer = new MetaXmlWriter(document, names ?? NameDictionary.Empty);
        writer.WriteDocument();
        writer._xml.Flush();
        string header = $"<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<!-- Decoded by Angel9 from {document.Format} metadata. The layout is as other tools report it, "
            + "unverified. Unknown names are written as hash_XXXXXXXX. -->\n";
        return new MetaXml(header + writer._text, writer._named, writer._unnamed, writer._truncated);
    }

    private void WriteDocument()
    {
        if (_document.RootBlock is { } root
            && _document.Blocks[root - 1] is { } block
            && _document.Structs.TryGetValue(block.Type, out MetaStruct? type)
            && type.Size > 0
            && type.Size <= block.Data.Length)
        {
            _xml.WriteStartElement(ElementName(type.Hash));
            WriteFields(type, block.Data.Span[..(int)type.Size], 1);
            _xml.WriteEndElement();
            return;
        }

        // No usable root: list every block.
        _xml.WriteStartElement("Blocks");
        _xml.WriteAttributeString("note", "No root record; every block is listed.");
        foreach (MetaBlock each in _document.Blocks)
        {
            if (Full())
            {
                break;
            }

            WriteBlock(each);
        }

        _xml.WriteEndElement();
    }

    private void WriteBlock(MetaBlock block)
    {
        _xml.WriteStartElement("Block");
        _xml.WriteAttributeString("number", block.Number.ToString(Invariant));
        if (_document.Structs.TryGetValue(block.Type, out MetaStruct? type) && type.Size > 0)
        {
            int count = block.Data.Length / (int)type.Size;
            _xml.WriteAttributeString("type", HashName(type.Hash));
            _xml.WriteAttributeString("count", count.ToString(Invariant));
            for (int i = 0; i < Math.Min(count, MaxItems) && !Full(); i++)
            {
                _xml.WriteStartElement("Item");
                WriteFields(type, block.Data.Span.Slice(i * (int)type.Size, (int)type.Size), 1);
                _xml.WriteEndElement();
            }
        }
        else if (block.Type == MetaTypes.StringHeap)
        {
            _xml.WriteAttributeString("type", "strings");
            foreach (string text in Encoding.UTF8.GetString(block.Data.Span).Split('\0', StringSplitOptions.RemoveEmptyEntries).Take(MaxItems))
            {
                _xml.WriteElementString("Item", Clean(text));
            }
        }
        else
        {
            _xml.WriteAttributeString("type", block.Type < 0x100 ? MetaTypes.Name((byte)block.Type) : HashName(block.Type));
            _xml.WriteAttributeString("bytes", block.Data.Length.ToString(Invariant));
            int size = block.Type < 0x100 ? MetaTypes.Size((byte)block.Type) : 0;
            if (size is 1 or 2 or 4 or 8 && block.Type is not (MetaTypes.Bool or MetaTypes.Pointer))
            {
                WriteValueList((byte)block.Type, block.Data.Span, block.Data.Length / size, withType: false);
            }
            else
            {
                _xml.WriteString(Hex(block.Data.Span[..Math.Min(64, block.Data.Length)]));
            }
        }

        _xml.WriteEndElement();
    }

    private void WriteFields(MetaStruct type, ReadOnlySpan<byte> record, int depth)
    {
        foreach (MetaField field in type.Fields)
        {
            if (field.IsElementDescriptor)
            {
                continue;
            }

            if (Full())
            {
                return;
            }

            _xml.WriteStartElement(ElementName(field.NameHash));
            if (field.Offset >= record.Length)
            {
                _xml.WriteAttributeString("error", $"offset 0x{field.Offset:X} is outside the {record.Length}-byte record");
            }
            else
            {
                WriteValue(type, field, record[(int)field.Offset..], depth);
            }

            _xml.WriteEndElement();
        }
    }

    /// <summary>Writes the content of an element whose value starts at <paramref name="value"/>.</summary>
    private void WriteValue(MetaStruct owner, MetaField field, ReadOnlySpan<byte> value, int depth)
    {
        int size = MetaTypes.Size(field.Type);
        if (size > value.Length)
        {
            _xml.WriteAttributeString("error", $"{MetaTypes.Name(field.Type)} needs {size} bytes; {value.Length} are left");
            return;
        }

        switch (field.Type)
        {
            case MetaTypes.Bool:
                _xml.WriteAttributeString("value", value[0] == 0 ? "false" : "true");
                break;
            case MetaTypes.Int8 or MetaTypes.UInt8 or MetaTypes.Int16 or MetaTypes.UInt16 or MetaTypes.Int32 or MetaTypes.UInt32
                or MetaTypes.Int64 or MetaTypes.UInt64 or MetaTypes.Float16 or MetaTypes.Float32:
                _xml.WriteAttributeString("value", Scalar(field.Type, value));
                break;
            case MetaTypes.Vector2 or MetaTypes.Vector2Padded or MetaTypes.Vector3 or MetaTypes.Vector3Padded or MetaTypes.Vector4:
                int lanes = field.Type switch { MetaTypes.Vector2 or MetaTypes.Vector2Padded => 2, MetaTypes.Vector4 => 4, _ => 3 };
                for (int i = 0; i < lanes; i++)
                {
                    _xml.WriteAttributeString("xyzw"[i].ToString(), Float(value[(i * 4)..]));
                }

                break;
            case MetaTypes.Matrix34 or MetaTypes.Matrix44:
                int rows = field.Type == MetaTypes.Matrix34 ? 3 : 4;
                var matrix = new StringBuilder();
                for (int r = 0; r < rows; r++)
                {
                    matrix.Append('\n');
                    for (int c = 0; c < 4; c++)
                    {
                        matrix.Append(c == 0 ? string.Empty : " ").Append(Float(value[(((r * 4) + c) * 4)..]));
                    }
                }

                _xml.WriteString(matrix.ToString());
                break;
            case MetaTypes.String:
                _xml.WriteString(Clean(ReadString(BinaryPrimitives.ReadUInt64LittleEndian(value), -1) ?? string.Empty));
                break;
            case MetaTypes.StringWithLength:
                _xml.WriteString(Clean(ReadString(BinaryPrimitives.ReadUInt64LittleEndian(value), BinaryPrimitives.ReadUInt16LittleEndian(value[8..])) ?? string.Empty));
                break;
            case MetaTypes.Hash or MetaTypes.Hash2 or MetaTypes.Hash3:
                _xml.WriteString(HashValue(BinaryPrimitives.ReadUInt32LittleEndian(value)));
                break;
            case MetaTypes.Hash64 or MetaTypes.Hash64Alt:
                ulong key = BinaryPrimitives.ReadUInt64LittleEndian(value);
                _xml.WriteString(key == 0 ? string.Empty : _names.Find(key) ?? $"0x{key:X16}");
                break;
            case MetaTypes.Enum8 or MetaTypes.Enum16 or MetaTypes.Enum32:
                long number = field.Type switch
                {
                    MetaTypes.Enum8 => (sbyte)value[0],
                    MetaTypes.Enum16 => BinaryPrimitives.ReadInt16LittleEndian(value),
                    _ => BinaryPrimitives.ReadInt32LittleEndian(value),
                };
                _xml.WriteString(EnumName(field.Reference, number) ?? number.ToString(Invariant));
                break;
            case MetaTypes.Flags8 or MetaTypes.Flags16 or MetaTypes.Flags:
                WriteFlags(field, value);
                break;
            case MetaTypes.Struct:
                WriteStruct(field.Reference, value, depth);
                break;
            case MetaTypes.Pointer:
                WritePointer(BinaryPrimitives.ReadUInt64LittleEndian(value), depth);
                break;
            case MetaTypes.InlineArray:
                WriteItems(owner, field, value, (int)field.Reference, depth);
                break;
            case MetaTypes.Array:
                WriteArray(owner, field, BinaryPrimitives.ReadUInt64LittleEndian(value), BinaryPrimitives.ReadUInt16LittleEndian(value[8..]), depth);
                break;
            case MetaTypes.ArrayCountFirst:
                WriteArray(owner, field, BinaryPrimitives.ReadUInt64LittleEndian(value[8..]), (int)BinaryPrimitives.ReadUInt32LittleEndian(value), depth);
                break;
            default:
                // Maps, inline storage and kinds nobody has described: show the bytes.
                int gap = Gap(owner, field);
                _xml.WriteAttributeString("type", MetaTypes.Name(field.Type));
                _xml.WriteString(Hex(value[..Math.Min(Math.Min(gap, 64), value.Length)]));
                break;
        }
    }

    private void WriteStruct(uint hash, ReadOnlySpan<byte> value, int depth)
    {
        if (!_document.Structs.TryGetValue(hash, out MetaStruct? type))
        {
            _xml.WriteAttributeString("type", HashName(hash));
            _xml.WriteAttributeString("error", "struct not in the schema");
            return;
        }

        if (depth >= MaxDepth)
        {
            _xml.WriteAttributeString("error", "nested too deeply");
            return;
        }

        if (type.Size > value.Length)
        {
            _xml.WriteAttributeString("error", $"the struct needs {type.Size} bytes; {value.Length} are left");
            return;
        }

        WriteFields(type, value[..(int)type.Size], depth + 1);
    }

    private void WritePointer(ulong pointer, int depth)
    {
        if (pointer == 0)
        {
            _xml.WriteAttributeString("ref", "null");
            return;
        }

        if (_document.Resolve(pointer) is not { } target)
        {
            _xml.WriteAttributeString("ref", $"0x{pointer:X}");
            _xml.WriteAttributeString("error", "points outside the blocks");
            return;
        }

        if (_document.Structs.ContainsKey(target.Block.Type))
        {
            _xml.WriteAttributeString("type", HashName(target.Block.Type));
            WriteStruct(target.Block.Type, target.Block.Data.Span[target.Offset..], depth);
            return;
        }

        _xml.WriteAttributeString("ref", $"block {target.Block.Number} + 0x{target.Offset:X}");
    }

    private void WriteArray(MetaStruct owner, MetaField field, ulong pointer, int count, int depth)
    {
        if (count == 0)
        {
            return;
        }

        if (_document.Resolve(pointer) is not { } target)
        {
            _xml.WriteAttributeString("count", count.ToString(Invariant));
            _xml.WriteAttributeString("error", pointer == 0 ? "null pointer" : $"pointer 0x{pointer:X} is outside the blocks");
            return;
        }

        WriteItems(owner, field, target.Block.Data.Span[target.Offset..], count, depth);
    }

    /// <summary>Writes <paramref name="count"/> elements described by the field's element descriptor.</summary>
    private void WriteItems(MetaStruct owner, MetaField field, ReadOnlySpan<byte> data, int count, int depth)
    {
        if (field.Element >= owner.Fields.Count)
        {
            _xml.WriteAttributeString("error", $"element descriptor {field.Element} is not in the struct");
            return;
        }

        MetaField element = owner.Fields[field.Element];
        int size = element.Type == MetaTypes.Struct && _document.Structs.TryGetValue(element.Reference, out MetaStruct? type)
            ? (int)type.Size
            : MetaTypes.Size(element.Type);
        if (size <= 0)
        {
            _xml.WriteAttributeString("count", count.ToString(Invariant));
            _xml.WriteAttributeString("error", $"elements of kind {MetaTypes.Name(element.Type)} have no known size");
            return;
        }

        int available = data.Length / size;
        if (count > available)
        {
            _xml.WriteAttributeString("note", $"{count} elements claimed, {available} fit");
            count = available;
        }

        count = Math.Min(count, MaxItems);
        _xml.WriteAttributeString("count", count.ToString(Invariant));

        if (element.Type is MetaTypes.Int8 or MetaTypes.UInt8 or MetaTypes.Int16 or MetaTypes.UInt16 or MetaTypes.Int32
            or MetaTypes.UInt32 or MetaTypes.Int64 or MetaTypes.UInt64 or MetaTypes.Float16 or MetaTypes.Float32)
        {
            WriteValueList(element.Type, data, count);
            return;
        }

        for (int i = 0; i < count && !Full(); i++)
        {
            _xml.WriteStartElement("Item");
            WriteValue(owner, element, data[(i * size)..], depth + 1);
            _xml.WriteEndElement();
        }
    }

    private void WriteValueList(byte type, ReadOnlySpan<byte> data, int count, bool withType = true)
    {
        int size = MetaTypes.Size(type);
        var list = new StringBuilder();
        for (int i = 0; i < count && i < MaxItems; i++)
        {
            list.Append(i == 0 ? string.Empty : " ").Append(Scalar(type, data[(i * size)..]));
        }

        if (withType)
        {
            _xml.WriteAttributeString("type", MetaTypes.Name(type));
        }

        _xml.WriteString(list.ToString());
    }

    private void WriteFlags(MetaField field, ReadOnlySpan<byte> value)
    {
        ulong bits = field.Type switch
        {
            MetaTypes.Flags8 => value[0],
            MetaTypes.Flags16 => BinaryPrimitives.ReadUInt16LittleEndian(value),
            _ => value.Length >= 4 ? BinaryPrimitives.ReadUInt32LittleEndian(value) : value[0],
        };

        if (_document.Enums.ContainsKey(field.Reference))
        {
            var set = new List<string>();
            for (int bit = 0; bit < 32; bit++)
            {
                if ((bits & (1UL << bit)) != 0)
                {
                    set.Add(EnumName(field.Reference, bit) ?? $"bit{bit}");
                }
            }

            _xml.WriteString(string.Join(' ', set));
        }
        else
        {
            _xml.WriteAttributeString("value", $"0x{bits:X}");
        }
    }

    private string? ReadString(ulong pointer, int length)
    {
        if (_document.Resolve(pointer) is not { } target)
        {
            return null;
        }

        ReadOnlySpan<byte> data = target.Block.Data.Span[target.Offset..];
        int end = length >= 0 ? Math.Min(length, data.Length) : data.IndexOf((byte)0);
        if (end < 0)
        {
            end = Math.Min(data.Length, 4096);
        }

        int nul = data[..end].IndexOf((byte)0);
        return Encoding.UTF8.GetString(data[..(nul >= 0 ? nul : end)]);
    }

    private string? EnumName(uint enumHash, long value)
    {
        if (!_document.Enums.TryGetValue(enumHash, out MetaEnum? type))
        {
            return null;
        }

        foreach ((long number, uint nameHash) in type.Values)
        {
            if (number == value)
            {
                return HashName(nameHash);
            }
        }

        return null;
    }

    /// <summary>A hash as a name when known, counting both outcomes.</summary>
    private string HashName(uint hash)
    {
        if (_names.Find(hash) is { } name)
        {
            _named++;
            return name;
        }

        _unnamed++;
        return $"hash_{hash:X8}";
    }

    private string HashValue(uint hash) => hash == 0 ? string.Empty : HashName(hash);

    private string ElementName(uint hash)
    {
        string name = HashName(hash);
        return XmlConvert.EncodeLocalName(name) ?? $"hash_{hash:X8}";
    }

    /// <summary>Bytes from this field to the next one (or the struct's end), to bound raw dumps.</summary>
    private static int Gap(MetaStruct owner, MetaField field)
    {
        uint next = owner.Size;
        foreach (MetaField other in owner.Fields)
        {
            if (!other.IsElementDescriptor && other.Offset > field.Offset && other.Offset < next)
            {
                next = other.Offset;
            }
        }

        return (int)Math.Max(0, next - field.Offset);
    }

    private bool Full()
    {
        if (!_truncated && _text.Length > MaxOutputChars)
        {
            _truncated = true;
            _xml.WriteComment(" The output was cut here to keep it readable. ");
        }

        return _truncated;
    }

    private static string Scalar(byte type, ReadOnlySpan<byte> v) => type switch
    {
        MetaTypes.Int8 => ((sbyte)v[0]).ToString(Invariant),
        MetaTypes.UInt8 => v[0].ToString(Invariant),
        MetaTypes.Int16 => BinaryPrimitives.ReadInt16LittleEndian(v).ToString(Invariant),
        MetaTypes.UInt16 => BinaryPrimitives.ReadUInt16LittleEndian(v).ToString(Invariant),
        MetaTypes.Int32 => BinaryPrimitives.ReadInt32LittleEndian(v).ToString(Invariant),
        MetaTypes.UInt32 => BinaryPrimitives.ReadUInt32LittleEndian(v).ToString(Invariant),
        MetaTypes.Int64 => BinaryPrimitives.ReadInt64LittleEndian(v).ToString(Invariant),
        MetaTypes.UInt64 => BinaryPrimitives.ReadUInt64LittleEndian(v).ToString(Invariant),
        MetaTypes.Float16 => ((float)BinaryPrimitives.ReadHalfLittleEndian(v)).ToString(Invariant),
        MetaTypes.Float32 => Float(v),
        MetaTypes.Hash or MetaTypes.Hash2 or MetaTypes.Hash3 => $"0x{BinaryPrimitives.ReadUInt32LittleEndian(v):X8}",
        _ => $"0x{BinaryPrimitives.ReadUInt64LittleEndian(v):X16}",
    };

    private static string Float(ReadOnlySpan<byte> v) => BinaryPrimitives.ReadSingleLittleEndian(v).ToString(Invariant);

    private static string Hex(ReadOnlySpan<byte> data) => Convert.ToHexString(data);

    private static string Clean(string text) => XmlText.Clean(text);
}

/// <summary>Helpers for writing arbitrary decoded text into XML.</summary>
internal static class XmlText
{
    /// <summary>Replaces characters XML cannot hold (control characters, lone surrogates) with U+FFFD.</summary>
    public static string Clean(string text)
    {
        StringBuilder? clean = null;
        for (int i = 0; i < text.Length; i++)
        {
            bool pair = i + 1 < text.Length && XmlConvert.IsXmlSurrogatePair(text[i + 1], text[i]);
            bool valid = pair || XmlConvert.IsXmlChar(text[i]);
            if (valid && clean is null)
            {
                i += pair ? 1 : 0;
                continue;
            }

            clean ??= new StringBuilder(text, 0, i, text.Length);
            if (pair)
            {
                clean.Append(text, i, 2);
                i++;
            }
            else
            {
                clean.Append(valid ? text[i] : '�');
            }
        }

        return clean?.ToString() ?? text;
    }
}
