namespace Angel9.Core.Archives;

/// <summary>How an index was obtained, which says how far to trust it.</summary>
public enum IndexSource
{
    /// <summary>
    /// Found by scanning the archive for data that decodes. Entries have no real names,
    /// and anything stored uncompressed or encrypted is missing.
    /// </summary>
    Carved,
}

/// <summary>The list of files in an archive.</summary>
/// <param name="IsComplete">False when the scan that built it was stopped early.</param>
public sealed record ArchiveIndex(IReadOnlyList<ArchiveEntry> Entries, IndexSource Source, bool IsComplete);
