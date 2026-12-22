using Angel9.Core.IO;

namespace Angel9.Core.Archives;

/// <param name="CachedAtUtc">When the index was scanned, if it came from the cache.</param>
public sealed record IndexResult(ArchiveIndex Index, DateTime? CachedAtUtc)
{
    public bool FromCache => CachedAtUtc is not null;
}

/// <summary>Gets an archive's index from the scan cache, or by scanning when that is not possible.</summary>
public static class ArchiveIndexer
{
    /// <summary>
    /// Returns the index cached for this exact version of the archive, or scans it and
    /// caches the result if the scan completes and the file did not change meanwhile.
    /// </summary>
    /// <param name="cache">Null to always scan and cache nothing.</param>
    /// <param name="rescan">Scan even if the cache has an index; the new one replaces it.</param>
    /// <param name="namer">Labels entries from their content; a cached index labelled by another version is rescanned.</param>
    public static IndexResult Load(
        FileByteSource archive,
        ScanCache? cache,
        bool rescan = false,
        CarveOptions? options = null,
        IProgress<CarveProgress>? progress = null,
        CancellationToken cancellationToken = default,
        IEntryNamer? namer = null)
    {
        options ??= CarveOptions.Default;
        int namerVersion = namer?.Version ?? 0;
        ArchiveIdentity? before = cache is null ? null : TryIdentity(archive);
        if (!rescan && before is { } identity && cache!.TryLoad(identity, options, namerVersion, archive.Path) is { } cached)
        {
            return new IndexResult(cached.Index, cached.ScannedAtUtc);
        }

        ArchiveIndex index = CarvingScanner.Scan(archive, options, progress, cancellationToken, namer);
        if (before is { } start && index.IsComplete && TryStamp(archive) == start.Stamp)
        {
            cache!.TrySave(start, archive.Path, options, index, namerVersion);
        }

        return new IndexResult(index, CachedAtUtc: null);
    }

    /// <summary>The archive's identity (stamp and fingerprint), or null if it cannot be read.</summary>
    public static ArchiveIdentity? TryIdentity(FileByteSource archive)
    {
        if (TryStamp(archive) is not { } stamp)
        {
            return null;
        }

        try
        {
            return ArchiveIdentity.Of(archive, stamp);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            return null;
        }
    }

    /// <summary>The file's stamp, or null if it cannot be read or no longer has the length it was opened with.</summary>
    private static FileStamp? TryStamp(FileByteSource archive)
    {
        try
        {
            FileStamp stamp = FileStamp.Of(archive.Path);
            return stamp.Length == archive.Length ? stamp : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
