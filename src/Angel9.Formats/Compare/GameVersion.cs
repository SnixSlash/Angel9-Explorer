using Angel9.Core;
using Angel9.Core.Archives;

namespace Angel9.Formats.Compare;

/// <summary>An archive or texture pool of a game version, by its path under the game folder.</summary>
/// <param name="RelativePath">With '/' between folders: "levels.rpf", "pack/story000/data/ttdb/maps/ttdb_maps.ttpf".</param>
public sealed record VersionFile(string RelativePath, bool IsPool, long Length, DateTime LastWriteTimeUtc);

/// <summary>
/// One entry of an archive (or texture of a pool) as a comparison sees it: what it is called,
/// what it is, where and how big, and a fingerprint of its content.
/// </summary>
/// <param name="Label">The name guessed from its content (entries) or its name (pool textures); null if none.</param>
/// <param name="Offset">Where it starts in the archive (for a pool texture, its index).</param>
/// <param name="Fingerprint">Equal for equal content; see <see cref="ContentFingerprint"/>.</param>
public readonly record struct VersionEntry(string? Label, FileKind Kind, ContentKind Content, long Offset, long DecodedSize, long StoredSize, ulong Fingerprint)
{
    /// <summary>The name to show: the label with its kind's extension, or the offset name archives give unnamed entries.</summary>
    public string DisplayName => Kind == FileKind.TexturePool ? Label ?? $"texture {Offset}"
        : Label is null ? CarvingScanner.DefaultName(Offset, Kind) : Label + Kind.Extension();

    public string TypeName => Kind == FileKind.TexturePool ? "Pool texture" : ContentKindExtensions.TypeName(Kind, Content);

    public EntryCategory Category => Kind == FileKind.TexturePool ? EntryCategory.Textures : ContentKindExtensions.Category(Kind, Content);
}

/// <summary>What was read of one file: its entries, or why it could not be read.</summary>
public sealed record VersionFileContents(IReadOnlyList<VersionEntry> Entries, string? Problem = null);

/// <summary>How fingerprints are taken.</summary>
/// <param name="Deep">
/// Hash stored (uncompressed) data and pool chunks in full rather than their first and last
/// 4 KB. Compressed data is always fingerprinted by its zlib checksums, which cover every byte.
/// </param>
/// <param name="Threads">Reads at once within one file.</param>
public sealed record FingerprintOptions(bool Deep = false, int Threads = 4)
{
    public static FingerprintOptions Default { get; } = new();
}

/// <summary>A version of the game to compare: a game folder on disk, or a snapshot saved from one.</summary>
public interface IGameVersion : IDisposable
{
    /// <summary>"D:\Games\GTA VI" or "snapshot 2026-12-01 (D:\Games\GTA VI)".</summary>
    string Name { get; }

    /// <summary>Every archive and pool, by path.</summary>
    IReadOnlyList<VersionFile> Files { get; }

    /// <summary>
    /// The entries of one of <see cref="Files"/>. A game folder reads its index (scanning an archive
    /// not seen before, which is slow) and fingerprints the content; a snapshot has them stored.
    /// </summary>
    VersionFileContents Read(VersionFile file, FingerprintOptions options, IProgress<string>? status, CancellationToken cancellationToken);
}
