using System.Text;
using System.Xml;
using Angel9.Core.Naming;

namespace Angel9.Formats.Scripts;

/// <summary>Writes a script-data tree as XML: one element per node, its attributes as XML attributes.</summary>
public static class ScriptDataXml
{
    /// <param name="maxNodes">Stop after this many nodes (the view's limit); the rest is summarised in a comment.</param>
    public static string Write(ScriptDataTree tree, NameDictionary names, int maxNodes = int.MaxValue)
    {
        var text = new StringBuilder();
        var settings = new XmlWriterSettings { Indent = true, IndentChars = "  ", OmitXmlDeclaration = false, Encoding = Encoding.UTF8 };
        using (var xml = XmlWriter.Create(new Utf8StringWriter(text), settings))
        {
            xml.WriteStartDocument();
            xml.WriteComment(" Script data decoded by Angel9. Unknown names are written as hash_XXXXXXXX; 64-bit hashes as #XXXXXXXXXXXXXXXX. ");
            int written = 0;
            if (tree.Root is { } root)
            {
                WriteNode(xml, tree, root, names, ref written, maxNodes);
            }
            else
            {
                xml.WriteStartElement("empty");
                xml.WriteEndElement();
            }

            foreach (string note in tree.Notes)
            {
                xml.WriteComment(" " + note.Replace("--", "- -", StringComparison.Ordinal) + " ");
            }
        }

        return text.ToString();
    }

    private static void WriteNode(XmlWriter xml, ScriptDataTree tree, ScriptDataNode node, NameDictionary names, ref int written, int maxNodes)
    {
        written++;
        xml.WriteStartElement(XmlName(names.Find(node.Name), node.Name));
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (ScriptAttribute attribute in node.Attributes)
        {
            string name = XmlName(names.Find(attribute.Name), attribute.Name);
            for (int n = 2; !used.Add(name); n++)
            {
                name = $"{XmlName(names.Find(attribute.Name), attribute.Name)}_{n}";
            }

            xml.WriteAttributeString(name, Value(tree, attribute, names));
        }

        foreach (ScriptDataNode child in node.Children)
        {
            if (written >= maxNodes)
            {
                xml.WriteComment($" {tree.Nodes.Count - written:N0} more nodes are not shown. ");
                break;
            }

            WriteNode(xml, tree, child, names, ref written, maxNodes);
        }

        xml.WriteEndElement();
    }

    /// <summary>An attribute's value as text; a hash also gives its 64-bit form when its name is unknown.</summary>
    public static string Value(ScriptDataTree tree, ScriptAttribute attribute, NameDictionary names)
    {
        string text = tree.ValueText(attribute, names.Find);
        return attribute.Kind == ScriptValueKind.Hash && names.Find(attribute.ValueHash) is null && tree.Hash64(attribute) is { } key
            ? $"{text} #{key:X16}"
            : text;
    }

    /// <summary>A string writer whose XML declaration says UTF-8, as the text is saved.</summary>
    private sealed class Utf8StringWriter(StringBuilder text) : StringWriter(text, System.Globalization.CultureInfo.InvariantCulture)
    {
        public override Encoding Encoding => Encoding.UTF8;
    }

    /// <summary>A name usable as an XML name: the known name if it is one, otherwise hash_XXXXXXXX.</summary>
    public static string XmlName(string? known, uint hash)
    {
        if (!string.IsNullOrEmpty(known))
        {
            try
            {
                return XmlConvert.VerifyName(known);
            }
            catch (XmlException)
            {
                // Fall back to the hash.
            }
        }

        return $"hash_{hash:X8}";
    }
}
