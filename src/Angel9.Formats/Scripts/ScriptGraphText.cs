using System.Buffers.Binary;
using System.Globalization;
using Angel9.Core.Naming;

namespace Angel9.Formats.Scripts;

/// <summary>The object graph as lines of text: a tree of records with their words.</summary>
public static class ScriptGraphText
{
    public static string TypeName(ulong type, NameDictionary names) =>
        type == ScriptObjectGraph.ArrayType ? "array" : type <= uint.MaxValue ? names.Describe((uint)type) : $"0x{type:X16}";

    /// <summary>How many records a tree holds, its root included.</summary>
    public static int Count(ScriptObjectGraph graph, GraphRecord root)
    {
        int count = 0;
        var stack = new Stack<GraphRecord>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            GraphRecord record = stack.Pop();
            count++;
            foreach (GraphRecord child in graph.Children(record))
            {
                stack.Push(child);
            }
        }

        return count;
    }

    /// <summary>A record's heading line: its number, type, and root id or array shape.</summary>
    public static string Heading(ScriptObjectGraph graph, GraphRecord record, NameDictionary names)
    {
        if (record.IsArray)
        {
            (int count, int stride) = graph.ArrayShape(record);
            return $"#{record.Index} array of {count:N0} x {stride} bytes";
        }

        return $"#{record.Index} {TypeName(record.Type, names)}{(record.RootId != 0 ? $" (root {names.Describe(record.RootId)})" : string.Empty)}";
    }

    /// <summary>A plain 8-byte word as its two halves: each as an integer, or a float when it reads as a plausible one.</summary>
    public static string Word(ulong value)
    {
        uint low = (uint)value, high = (uint)(value >> 32);
        return high == 0 ? Half(low) : $"{Half(low)}, {Half(high)}";
    }

    private static string Half(uint value)
    {
        if (value == 0)
        {
            return "0";
        }

        float f = BitConverter.UInt32BitsToSingle(value);
        bool plausibleFloat = float.IsFinite(f) && Math.Abs(f) is >= 1e-4f and <= 1e7f && (value & 0xFF) != value;
        return plausibleFloat && value > 0xFFFF
            ? f.ToString("0.####", CultureInfo.InvariantCulture) + "f"
            : value < 0x10000 ? value.ToString(CultureInfo.InvariantCulture) : $"0x{value:X8}";
    }

    /// <summary>A tree as indented lines: each record's heading, then its words and children.</summary>
    public static IEnumerable<string> Lines(ScriptObjectGraph graph, GraphRecord root, NameDictionary names, int maxDepth)
    {
        var stack = new Stack<(GraphRecord Record, int Depth)>();
        stack.Push((root, 0));
        while (stack.Count > 0)
        {
            (GraphRecord record, int depth) = stack.Pop();
            string indent = new(' ', depth * 2);
            yield return indent + Heading(graph, record, names);
            if (depth >= maxDepth)
            {
                continue;
            }

            var children = new List<GraphRecord>();
            foreach (GraphWord word in graph.Words(record))
            {
                if (word.IsPointer)
                {
                    children.Add(graph.Records[word.Target]);
                    yield return $"{indent}  +{word.At:X2}  -> #{word.Target}";
                }
                else if (word.Value != 0)
                {
                    yield return $"{indent}  +{word.At:X2}  {Word(word.Value)}";
                }
            }

            for (int i = children.Count - 1; i >= 0; i--)
            {
                stack.Push((children[i], depth + 1));
            }
        }
    }

    /// <summary>The u32 at an offset of a record, or 0 past its end.</summary>
    public static uint U32(ScriptObjectGraph graph, GraphRecord record, int at)
    {
        ReadOnlySpan<byte> bytes = graph.Bytes(record);
        return at + 4 <= bytes.Length ? BinaryPrimitives.ReadUInt32LittleEndian(bytes[at..]) : 0;
    }
}
