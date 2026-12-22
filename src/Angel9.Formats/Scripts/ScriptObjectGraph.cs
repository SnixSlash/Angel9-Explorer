using System.Buffers.Binary;

namespace Angel9.Formats.Scripts;

/// <summary>One record of the object graph: a typed object or an array.</summary>
/// <param name="Index">Position in the graph's offset table.</param>
/// <param name="Offset">Where it starts in the graph's data.</param>
/// <param name="RootId">A hash on the records nothing points to (the roots); zero on the others.</param>
/// <param name="Type">The record's type hash; <see cref="ScriptObjectGraph.ArrayType"/> for arrays.</param>
public readonly record struct GraphRecord(int Index, int Offset, int Length, uint RootId, ulong Type)
{
    public bool IsArray => Type == ScriptObjectGraph.ArrayType;
}

/// <summary>One 8-byte word of a record or an array element: a pointer to another record, or a value.</summary>
/// <param name="At">Byte offset of the word in the record.</param>
/// <param name="Target">The record it points to, or -1 for a plain value.</param>
public readonly record struct GraphWord(int At, ulong Value, int Target)
{
    public bool IsPointer => Target >= 0;
}

/// <summary>
/// The serialised object graph in script.rpf's first nested archive (2.7 MB, one zlib entry):
/// typed records in a forest. Layout as rage9-re describes it (MIT or Apache-2.0), checked by
/// Angel9 on the full game (see docs/format-notes.md, Scripts):
/// <list type="bullet">
/// <item>A 0x28-byte header, zero but for the record count (u32 at +0x14), then a u64 offset per
/// record, ascending and 16-byte aligned; the records tile the rest of the data.</item>
/// <item>A record: u32 root id (non-zero only on roots), u32 zero, u64 type hash, then its fields.</item>
/// <item>Arrays (type 0x14): u32 count twice at +0x10, u32 element size at +0x18, elements from +0x30.</item>
/// <item>A pointer is an 8-byte word whose high half is 0x71717171: the low half is the target's
/// offset plus 8.</item>
/// </list>
/// </summary>
public sealed class ScriptObjectGraph
{
    public const ulong ArrayType = 0x14;
    public const uint PointerTag = 0x7171_7171;
    private const int HeaderSize = 0x28, ArrayHeader = 0x30;

    private readonly ReadOnlyMemory<byte> _data;
    private readonly Dictionary<int, int> _byOffset;
    private readonly int[] _parent;

    private ScriptObjectGraph(ReadOnlyMemory<byte> data, GraphRecord[] records, Dictionary<int, int> byOffset, int[] parent, int pointers, IReadOnlyList<string> notes)
    {
        _data = data;
        Records = records;
        _byOffset = byOffset;
        _parent = parent;
        PointerCount = pointers;
        Notes = notes;
        Roots = [.. records.Where(r => parent[r.Index] < 0)];
    }

    public IReadOnlyList<GraphRecord> Records { get; }

    /// <summary>The records nothing points to, in order.</summary>
    public IReadOnlyList<GraphRecord> Roots { get; }

    public int PointerCount { get; }

    public IReadOnlyList<string> Notes { get; }

    /// <summary>Whether data starts like an object graph: the header, and a first offset just past the offset table.</summary>
    public static bool LooksLikeGraph(ReadOnlySpan<byte> data)
    {
        if (data.Length < HeaderSize + 8 || data[..0x14].IndexOfAnyExcept((byte)0) >= 0)
        {
            return false;
        }

        uint count = BinaryPrimitives.ReadUInt32LittleEndian(data[0x14..]);
        if (count == 0 || count > 10_000_000)
        {
            return false;
        }

        ulong first = BinaryPrimitives.ReadUInt64LittleEndian(data[HeaderSize..]);
        return first == (ulong)AlignUp(HeaderSize + ((long)count * 8), 16);
    }

    /// <exception cref="InvalidDataException">The offset table does not fit the data.</exception>
    public static ScriptObjectGraph Read(ReadOnlyMemory<byte> data)
    {
        ReadOnlySpan<byte> span = data.Span;
        if (!LooksLikeGraph(span))
        {
            throw new InvalidDataException("This is not a script object graph.");
        }

        int count = (int)BinaryPrimitives.ReadUInt32LittleEndian(span[0x14..]);
        if (HeaderSize + ((long)count * 8) > span.Length)
        {
            throw new InvalidDataException($"The object graph's offset table ({count:N0} records) does not fit its {span.Length:N0} bytes.");
        }

        var records = new GraphRecord[count];
        var byOffset = new Dictionary<int, int>(count);
        var notes = new List<string>();
        int badOffsets = 0;
        for (int i = 0; i < count; i++)
        {
            long start = (long)BinaryPrimitives.ReadUInt64LittleEndian(span[(HeaderSize + (i * 8))..]);
            long end = i + 1 < count ? (long)BinaryPrimitives.ReadUInt64LittleEndian(span[(HeaderSize + ((i + 1) * 8))..]) : span.Length;
            if (start < 0 || end > span.Length || end < start + 16)
            {
                badOffsets++;
                records[i] = new GraphRecord(i, (int)Math.Clamp(start, 0, span.Length), 0, 0, 0);
                continue;
            }

            ReadOnlySpan<byte> r = span[(int)start..(int)end];
            records[i] = new GraphRecord(i, (int)start, (int)(end - start), BinaryPrimitives.ReadUInt32LittleEndian(r), BinaryPrimitives.ReadUInt64LittleEndian(r[8..]));
            byOffset[(int)start] = i;
        }

        if (badOffsets > 0)
        {
            notes.Add($"{badOffsets:N0} records have offsets that do not fit; they are empty.");
        }

        var graph = new ScriptObjectGraph(data, records, byOffset, new int[count], 0, notes);
        int[] parent = new int[count];
        Array.Fill(parent, -1);
        int pointers = 0, dangling = 0, shared = 0;
        foreach (GraphRecord record in records)
        {
            foreach (GraphWord word in graph.Words(record))
            {
                if (word.Target >= 0)
                {
                    pointers++;
                    if (parent[word.Target] >= 0)
                    {
                        shared++;
                    }

                    parent[word.Target] = record.Index;
                }
                else if ((word.Value >> 32) == PointerTag)
                {
                    dangling++;
                }
            }
        }

        if (dangling > 0)
        {
            notes.Add($"{dangling:N0} pointers lead to no record.");
        }

        if (shared > 0)
        {
            notes.Add($"{shared:N0} records are pointed to more than once; each shows under the last.");
        }

        return new ScriptObjectGraph(data, records, byOffset, parent, pointers, notes);
    }

    /// <summary>The record that points to this one, or null for a root.</summary>
    public GraphRecord? Parent(GraphRecord record) => _parent[record.Index] is int p and >= 0 ? Records[p] : null;

    /// <summary>The bytes of a record.</summary>
    public ReadOnlySpan<byte> Bytes(GraphRecord record) => _data.Span.Slice(record.Offset, record.Length);

    /// <summary>For an array: how many elements, and the size of each.</summary>
    public (int Count, int Stride) ArrayShape(GraphRecord record)
    {
        if (!record.IsArray || record.Length < ArrayHeader)
        {
            return (0, 0);
        }

        ReadOnlySpan<byte> r = Bytes(record);
        int count = (int)BinaryPrimitives.ReadUInt32LittleEndian(r[0x10..]);
        int stride = (int)BinaryPrimitives.ReadUInt32LittleEndian(r[0x18..]);
        return stride <= 0 || count < 0 || ArrayHeader + ((long)count * stride) > record.Length ? (0, 0) : (count, stride);
    }

    /// <summary>One array element's bytes.</summary>
    public ReadOnlySpan<byte> Element(GraphRecord record, int index)
    {
        (int count, int stride) = ArrayShape(record);
        return index < 0 || index >= count ? [] : Bytes(record).Slice(ArrayHeader + (index * stride), stride);
    }

    /// <summary>
    /// The 8-byte words of a record after its type (from +0x10), or of an array's elements, each a
    /// pointer or a value. An array's words are numbered across its elements.
    /// </summary>
    public IEnumerable<GraphWord> Words(GraphRecord record)
    {
        if (record.Length == 0)
        {
            yield break;
        }

        int from = record.IsArray ? ArrayHeader : 0x10;
        int to = record.IsArray ? ArrayHeader + (ArrayShape(record) is var (n, s) ? n * s : 0) : record.Length;
        for (int at = from; at + 8 <= to; at += 8)
        {
            ulong value = BinaryPrimitives.ReadUInt64LittleEndian(_data.Span[(record.Offset + at)..]);
            yield return new GraphWord(at, value, Target(value));
        }
    }

    /// <summary>The children of a record, in the order its words point to them.</summary>
    public IEnumerable<GraphRecord> Children(GraphRecord record) =>
        Words(record).Where(w => w.IsPointer && _parent[w.Target] == record.Index).Select(w => Records[w.Target]);

    /// <summary>The record a word points to, or -1.</summary>
    public int Target(ulong word)
    {
        if ((word >> 32) != PointerTag)
        {
            return -1;
        }

        long target = (long)(uint)word - 8;
        return target >= 0 && target <= int.MaxValue && _byOffset.TryGetValue((int)target, out int index) ? index : -1;
    }

    /// <summary>How deep the deepest tree goes (a root alone is 1).</summary>
    public int MaxDepth()
    {
        int deepest = 0;
        var stack = new Stack<(int Record, int Depth)>(Roots.Select(r => (r.Index, 1)));
        while (stack.Count > 0)
        {
            (int record, int depth) = stack.Pop();
            deepest = Math.Max(deepest, depth);
            foreach (GraphRecord child in Children(Records[record]))
            {
                stack.Push((child.Index, depth + 1));
            }
        }

        return deepest;
    }

    private static long AlignUp(long value, long alignment) => (value + alignment - 1) / alignment * alignment;
}
