using Angel9.Core.Archives;
using Angel9.Core.IO;
using Angel9.Formats.Resources;

namespace Angel9.Formats.Metadata;

/// <summary>How a metadata resource's parts were stored, beyond the zlib streams carving finds.</summary>
[Flags]
public enum MetaStorage
{
    /// <summary>Every block was a zlib stream.</summary>
    Zlib = 0,

    /// <summary>A system block after the first was stored uncompressed, filling the gap before the next zlib stream.</summary>
    SystemBlockStored = 1,

    /// <summary>The graphics part was stored uncompressed right after the system part.</summary>
    GraphicsStored = 2,

    /// <summary>The graphics part was the zlib stream after an uncompressed system block.</summary>
    GraphicsAfterGap = 4,
}

/// <summary>
/// A metadata resource ("0DRP" version 122 at system +0x10; PercyStar calls it 0DRPz, the
/// "z" being 122). Reported layout: +0x20 root block number, +0x28 pointer to
/// 32-byte struct rows (hash, field pointer at +0x10, size at +0x18, field count at +0x1E),
/// +0x38 pointer to 16-byte block rows (type, size, data pointer), +0x48 struct count,
/// +0x4A enum count, +0x4C block count; confirmed on the full install. The enum table's
/// location is not known, so enum values are not named.
/// </summary>
public static class MetaResource
{
    public const uint Version = 122;

    public static bool LooksLikeMeta(ReadOnlySpan<byte> system) =>
        system.Length >= 0x50 && system[0x10..].StartsWith("0DRP"u8);

    /// <summary>
    /// Puts a metadata resource back together as real ones are stored, which carving alone does not
    /// cover (seen on the full install): a system block after the first may be stored uncompressed,
    /// filling the gap up to the next zlib stream, which is then the graphics part; or the graphics
    /// part may be stored uncompressed right after the system part. Without those, many map
    /// resources decode only in part.
    /// </summary>
    /// <param name="includeGraphics">False when only the system part is wanted.</param>
    /// <returns>The resource, over the reader's buffers (valid until it reads again), and how it was stored.</returns>
    /// <exception cref="InvalidDataException">The data does not fit the layout.</exception>
    public static (ResourceData Data, MetaStorage Storage) Assemble(ResourceReader reader, ArchiveIndex index, ArchiveEntry root, bool includeGraphics = true, CancellationToken cancellationToken = default)
    {
        ResourceData data = reader.Read(index, root, includeGraphics, cancellationToken);
        var storage = MetaStorage.Zlib;
        if (reader.GraphicsStart < 0 && reader.SystemBlocks >= 2)
        {
            try
            {
                data = reader.ReadStoredSystemBlock(index);
                storage |= MetaStorage.SystemBlockStored;
            }
            catch (InvalidDataException)
            {
                return (data, storage); // no gap to take: decode what there is
            }
        }

        if (!includeGraphics || reader.GraphicsBlocks == 0 || reader.GraphicsBlocksFound > 0 || !LooksLikeMeta(data.System.Span))
        {
            return (data, storage);
        }

        var view = new MetaView();
        try
        {
            view.Open(data);
        }
        catch (InvalidDataException)
        {
            return (data, storage);
        }

        if (view.GraphicsNeeded <= data.Graphics.Length)
        {
            return (data, storage);
        }

        try
        {
            return (storage & MetaStorage.SystemBlockStored) != 0
                ? (reader.ReadGraphicsAfterGap(index, cancellationToken), storage | MetaStorage.GraphicsAfterGap)
                : (reader.ReadStoredGraphics(view.GraphicsNeeded), storage | MetaStorage.GraphicsStored);
        }
        catch (InvalidDataException)
        {
            return (data, storage); // what follows is not this resource's: decode what there is
        }
    }

    /// <summary>
    /// <see cref="Assemble(ResourceReader, ArchiveIndex, ArchiveEntry, bool, CancellationToken)"/>
    /// for one resource, as arrays the caller may keep.
    /// </summary>
    /// <exception cref="InvalidDataException">The data does not fit the layout.</exception>
    public static ResourceData Assemble(IByteSource archive, ArchiveIndex index, ArchiveEntry root, CancellationToken cancellationToken = default)
    {
        (ResourceData data, _) = Assemble(new ResourceReader(archive), index, root, includeGraphics: true, cancellationToken);
        return new ResourceData(data.System.ToArray(), data.Graphics.ToArray(), data.Notes);
    }

    /// <summary>Reads the resource, or returns null if it is not a metadata resource.</summary>
    /// <exception cref="InvalidDataException">It says it is one but its tables do not fit.</exception>
    public static MetaDocument? TryRead(ResourceData resource)
    {
        if (!LooksLikeMeta(resource.System.Span))
        {
            return null;
        }

        var notes = new List<string>();
        uint version = resource.U32(0x14);
        if (version != Version)
        {
            notes.Add($"Version {version}; only {Version} has been described.");
        }

        int structCount = resource.U16(0x48);
        int blockCount = resource.U16(0x4C);
        int rootBlock = (int)resource.U32(0x20);

        var structs = new List<MetaStruct>(structCount);
        if (structCount > 0)
        {
            int table = resource.Pointer(0x28, structCount * 32);
            for (int i = 0; i < structCount; i++)
            {
                int row = table + (i * 32);
                int fieldCount = resource.U16(row + 0x1E);
                int fields = fieldCount == 0 ? 0 : resource.Pointer(row + 0x10, fieldCount * 16);
                structs.Add(new MetaStruct(
                    resource.U32(row),
                    resource.U32(row + 0x18),
                    PsinFile.ReadFields(resource.System.Span.Slice(fields, fieldCount * 16), fieldCount)));
            }
        }

        var blocks = new List<MetaBlock>(blockCount);
        if (blockCount > 0)
        {
            int table = resource.Pointer(0x38, blockCount * 16);
            for (int i = 0; i < blockCount; i++)
            {
                int row = table + (i * 16);
                uint type = resource.U32(row);
                int size = (int)resource.U32(row + 4);
                ulong pointer = resource.U64(row + 8);
                if (size == 0 || pointer == 0)
                {
                    blocks.Add(new MetaBlock(i + 1, type, ReadOnlyMemory<byte>.Empty, -1));
                    continue;
                }

                // Large blocks can sit in the graphics part (seen in real files).
                ReadOnlyMemory<byte> data;
                if (ResourceData.IsGraphicsPointer(pointer))
                {
                    long offset = resource.GraphicsOffset(pointer);
                    if (offset + size > resource.Graphics.Length)
                    {
                        throw new InvalidDataException($"Block {i + 1} ends past the {resource.Graphics.Length:N0}-byte graphics part.");
                    }

                    data = resource.Graphics.Slice((int)offset, size);
                }
                else
                {
                    data = resource.System.Slice(resource.SystemOffset(pointer, size), size);
                }

                blocks.Add(new MetaBlock(i + 1, type, data, (long)pointer));
            }
        }

        return new MetaDocument("0DRP", structs, [], blocks, rootBlock, notes);
    }
}
