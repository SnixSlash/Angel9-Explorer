using System.Numerics;
using System.Text;
using Angel9.Core.Hashing;
using Angel9.Core.Naming;

namespace Angel9.Formats.Scripts;

/// <summary>A position in a script-data tree: a node's vector attribute, with its heading if it has one.</summary>
/// <param name="Node">The node the position belongs to.</param>
/// <param name="Label">The node's tag, and its id or name when it has one.</param>
/// <param name="Heading">Degrees, from a float attribute named heading, if present.</param>
public sealed record ScriptPosition(ScriptDataNode Node, string Label, Vector3 Position, float? Heading);

/// <summary>What a script-data tree is about, in a few words, and the places it names.</summary>
public sealed class ScriptDataSummary
{
    private static readonly uint PositionName = Joaat.HashName("position"), HeadingName = Joaat.HashName("heading"),
        IdName = Joaat.HashName("id"), NameName = Joaat.HashName("name");

    private ScriptDataSummary(string label, IReadOnlyList<ScriptPosition> positions, int hashes, int named, string text)
    {
        Label = label;
        Positions = positions;
        Hashes = hashes;
        NamedHashes = named;
        Text = text;
    }

    /// <summary>A short name for the tree: the tags under its root, by how often they occur.</summary>
    public string Label { get; }

    public IReadOnlyList<ScriptPosition> Positions { get; }

    /// <summary>Hashed names in the tree: tags, attribute names and hashed values.</summary>
    public int Hashes { get; }

    /// <summary>How many of <see cref="Hashes"/> the name lists know.</summary>
    public int NamedHashes { get; }

    /// <summary>Every known tag, attribute name and value, for search.</summary>
    public string Text { get; }

    public static ScriptDataSummary Of(ScriptDataTree tree, NameDictionary names)
    {
        int hashes = 0, named = 0;
        void Count(uint hash)
        {
            hashes++;
            named += names.Find(hash) is null ? 0 : 1;
        }

        var text = new StringBuilder();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Word(string? word)
        {
            if (word is not null && seen.Add(word))
            {
                text.Append(word).Append(' ');
            }
        }

        var positions = new List<ScriptPosition>();
        foreach (ScriptDataNode node in tree.Nodes)
        {
            Count(node.Name);
            Word(names.Find(node.Name));
            ScriptAttribute? position = null;
            float? heading = null;
            foreach (ScriptAttribute attribute in node.Attributes)
            {
                Count(attribute.Name);
                Word(names.Find(attribute.Name));
                if (attribute.Kind == ScriptValueKind.Hash)
                {
                    Count(attribute.ValueHash);
                    Word(names.Find(attribute.ValueHash));
                }

                // A node's place: its "position", else the first vector that is not a small offset
                // (unnamed world positions are common; offsets and sizes sit near 0, 0).
                if (attribute.Kind == ScriptValueKind.Vector && tree.Vector(attribute) is { } v
                    && (attribute.Name == PositionName || (position is null && Math.Abs(v.X) + Math.Abs(v.Y) >= 1)))
                {
                    position = attribute;
                }
                else if (attribute.Kind == ScriptValueKind.Float && attribute.Name == HeadingName)
                {
                    heading = BitConverter.UInt32BitsToSingle(attribute.Raw);
                }
            }

            // A position of 0, 0, 0 is an unset one: listing it would only crowd the places.
            if (position is { } p && tree.Vector(p) is { } at && at != Vector3.Zero)
            {
                positions.Add(new ScriptPosition(node, NodeLabel(tree, node, names), at, heading));
            }
        }

        return new ScriptDataSummary(TreeLabel(tree, names), positions, hashes, named, text.ToString().TrimEnd());
    }

    /// <summary>A node's tag, with its id or name attribute when it has one: "tag 12", "vehicle (car)".</summary>
    public static string NodeLabel(ScriptDataTree tree, ScriptDataNode node, NameDictionary names)
    {
        string tag = names.Find(node.Name) ?? $"0x{node.Name:X8}";
        foreach (ScriptAttribute attribute in node.Attributes)
        {
            if (attribute.Name == IdName || attribute.Name == NameName)
            {
                return $"{tag} {tree.ValueText(attribute, names.Find)}";
            }
        }

        return tag;
    }

    /// <summary>The tags under the root, most common first: "tag ×12, spawn ×3".</summary>
    private static string TreeLabel(ScriptDataTree tree, NameDictionary names)
    {
        if (tree.Root is not { } root || root.Children.Count == 0)
        {
            return "empty";
        }

        var groups = root.Children.GroupBy(c => c.Name).OrderByDescending(g => g.Count()).Take(3)
            .Select(g => $"{names.Find(g.Key) ?? $"0x{g.Key:X8}"}{(g.Count() > 1 ? $" ×{g.Count()}" : string.Empty)}");
        return string.Join(", ", groups);
    }

    /// <summary>
    /// A name for the entry list: "scriptdata_" and the value of the first name or id attribute from
    /// the root down (its name where known, else its hash), or the first tag below the root.
    /// </summary>
    public static string Title(ScriptDataTree tree, NameDictionary names)
    {
        var queue = new Queue<ScriptDataNode>();
        if (tree.Root is { } root)
        {
            queue.Enqueue(root);
        }

        while (queue.Count > 0)
        {
            ScriptDataNode node = queue.Dequeue();
            foreach (ScriptAttribute attribute in node.Attributes)
            {
                if ((attribute.Name == NameName || attribute.Name == IdName) && attribute.Kind == ScriptValueKind.Hash)
                {
                    return "scriptdata_" + (names.Find(attribute.ValueHash) ?? attribute.ValueHash.ToString("X8", System.Globalization.CultureInfo.InvariantCulture));
                }
            }

            foreach (ScriptDataNode child in node.Children)
            {
                queue.Enqueue(child);
            }
        }

        return tree.Root?.Children.FirstOrDefault() is { } first
            ? "scriptdata_" + (names.Find(first.Name) ?? first.Name.ToString("X8", System.Globalization.CultureInfo.InvariantCulture))
            : "scriptdata";
    }
}
