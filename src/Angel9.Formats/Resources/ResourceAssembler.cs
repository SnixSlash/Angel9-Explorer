using Angel9.Core.Archives;
using Angel9.Core.IO;

namespace Angel9.Formats.Resources;

/// <summary>
/// Puts a resource back together from the zlib streams carving found. What other tools
/// report, none of it verified here:
/// <list type="bullet">
/// <item>The decoded system part starts with the root: eight zero bytes, then a pointer to a page map.</item>
/// <item>Page map byte +8 is how many blocks (zlib streams) the system part has, byte +9 how many the graphics part has.</item>
/// <item>The system blocks come first, then the graphics blocks, each within 15 bytes of the last (16-byte alignment).</item>
/// </list>
/// The blocks may be split across several carved entries, so this walks the index from
/// the resource's first entry on. <see cref="ResourceReader"/> does the work and reuses its
/// buffers, for passes over many resources.
/// </summary>
public static class ResourceAssembler
{
    public const int MaxSystemBlocks = 32;
    public const int MaxGraphicsBlocks = 64;

    /// <summary>Largest gap allowed between one block's end and the next block's start.</summary>
    public const int MaxBlockGap = ResourceFolding.MaxBlockGap;

    /// <summary>
    /// True if <paramref name="entry"/> starts a resource. Carving folds a resource's blocks into
    /// its first entry (<see cref="ResourceFolding"/>), so every resource entry left is a root. In
    /// real files large resources start 16 bytes after a 4 KiB boundary and small ones (metadata,
    /// bounds) at any 16-byte boundary; blocks inside a resource that merely begin like a root are
    /// folded away.
    /// </summary>
    public static bool LooksLikeRoot(ArchiveEntry entry) => entry.Kind == Angel9.Core.FileKind.Resource;

    /// <summary>Decodes the resource whose system part starts with <paramref name="root"/>.</summary>
    /// <param name="index">The archive's index, in offset order, which <paramref name="root"/> belongs to.</param>
    /// <param name="includeGraphics">False to stop after the system part, when only the structures are needed.</param>
    /// <exception cref="InvalidDataException">The data does not fit the reported layout.</exception>
    public static ResourceData Assemble(IByteSource archive, ArchiveIndex index, ArchiveEntry root, CancellationToken cancellationToken = default, bool includeGraphics = true)
    {
        ResourceData data = new ResourceReader(archive).Read(index, root, includeGraphics, cancellationToken);
        return new ResourceData(data.System.ToArray(), data.Graphics.ToArray(), data.Notes);
    }
}
