using System.Buffers.Binary;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.Hashing;
using Angel9.Formats.Resources;

namespace Angel9.Formats.World;

/// <summary>
/// Finds every model in the archives by the joaat of its name, which is what archetypes name.
/// Names come from the content alone, never from the encrypted archive index:
/// <list type="bullet">
/// <item>a drawable or fragment is named by its label, the drawable name the scan read from it
/// (<see cref="Naming.ContentNamer"/>);</item>
/// <item>a drawable dictionary lists a name hash per drawable (root +0x20, count at +0x28), read
/// from its first block.</item>
/// </list>
/// </summary>
internal static class DrawableCatalogue
{
    /// <summary>What reading one archive's models found.</summary>
    public sealed class Part
    {
        public readonly List<DrawableRef> Drawables = [];

        /// <summary>Model names known from labels whose hash matched a drawable.</summary>
        public readonly List<string> Names = [];
        public int Models;
        public int Unnamed;
        public int Unreadable;
    }

    /// <summary>True if the entry is a model the catalogue looks at.</summary>
    public static bool IsModel(ArchiveEntry entry) =>
        entry.Kind == FileKind.Resource && entry.Content is ContentKind.Drawable or ContentKind.Fragment or ContentKind.DrawableDictionary;

    /// <summary>Adds one model entry's drawables to <paramref name="part"/>.</summary>
    public static void Add(ResourceReader reader, ArchiveIndex index, ArchiveEntry entry, ushort archive, Part part, CancellationToken cancellationToken)
    {
        part.Models++;
        if (entry.Content != ContentKind.DrawableDictionary)
        {
            // Labels are the drawable name lower-cased, so they hash as the name would.
            if (entry.Label is { Length: > 0 and < Naming.ContentNamer.MaxLabelLength } label)
            {
                part.Drawables.Add(new DrawableRef(entry.Offset, Joaat.HashName(label), archive, DrawableRef.NotInDictionary, entry.Content));
                part.Names.Add(label);
            }
            else
            {
                part.Unnamed++;
            }

            return;
        }

        try
        {
            ReadOnlySpan<byte> head = reader.ReadFirstBlock(entry);
            if (!TryAddDictionary(head, entry, archive, part))
            {
                ResourceData data = reader.Read(index, entry, includeGraphics: false, cancellationToken);
                if (!TryAddDictionary(data.System.Span, entry, archive, part))
                {
                    part.Unreadable++;
                }
            }
        }
        catch (InvalidDataException)
        {
            part.Unreadable++;
        }
    }

    private static bool TryAddDictionary(ReadOnlySpan<byte> system, ArchiveEntry entry, ushort archive, Part part)
    {
        if (system.Length < 0x40)
        {
            return false;
        }

        int count = BinaryPrimitives.ReadUInt16LittleEndian(system[0x28..]);
        ulong pointer = BinaryPrimitives.ReadUInt64LittleEndian(system[0x20..]);
        if (count is 0 or >= DrawableRef.NotInDictionary || !ResourceData.IsSystemPointer(pointer))
        {
            return false;
        }

        long table = (long)(pointer - ResourceData.SystemBase);
        if (table + (count * 4L) > system.Length)
        {
            return false;
        }

        uint labelHash = entry.Label is { } label ? Joaat.HashName(label) : 0;
        for (int i = 0; i < count; i++)
        {
            uint hash = BinaryPrimitives.ReadUInt32LittleEndian(system[(int)(table + (i * 4))..]);
            part.Drawables.Add(new DrawableRef(entry.Offset, hash, archive, (ushort)i, entry.Content));
            if (hash == labelHash && labelHash != 0)
            {
                part.Names.Add(entry.Label!);
            }
        }

        return true;
    }

    /// <summary>
    /// Which drawable to use for each name hash: a lone drawable over a fragment over a
    /// dictionary entry, then the first archive in order.
    /// </summary>
    public static Dictionary<uint, int> Lookup(IReadOnlyList<DrawableRef> drawables)
    {
        var lookup = new Dictionary<uint, int>(drawables.Count);
        for (int i = 0; i < drawables.Count; i++)
        {
            uint hash = drawables[i].NameHash;
            if (!lookup.TryGetValue(hash, out int known) || Rank(drawables[i]) < Rank(drawables[known]))
            {
                lookup[hash] = i;
            }
        }

        return lookup;
    }

    private static int Rank(DrawableRef drawable) => drawable.Content switch
    {
        ContentKind.Drawable => 0,
        ContentKind.Fragment => 1,
        _ => 2,
    };
}
