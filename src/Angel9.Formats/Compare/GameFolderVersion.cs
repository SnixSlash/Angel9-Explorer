using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.IO;
using Angel9.Formats.Naming;
using Angel9.Formats.Textures;
using Microsoft.Win32.SafeHandles;

namespace Angel9.Formats.Compare;

/// <summary>
/// A game folder on disk: its <c>.rpf</c> archives and <c>.ttpf</c> pools in it and below it.
/// Archive indexes come from the scan cache (an archive not seen before is scanned, which takes
/// a while for big ones, and cached for next time).
/// </summary>
public sealed class GameFolderVersion : IGameVersion
{
    private readonly ScanCache? _cache;

    /// <param name="cache">Where archive indexes are cached; null to always scan.</param>
    public GameFolderVersion(string folder, ScanCache? cache)
    {
        Folder = Path.GetFullPath(folder);
        _cache = cache;
        if (!Directory.Exists(Folder))
        {
            throw new DirectoryNotFoundException($"{Folder} is not a folder.");
        }

        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MatchCasing = MatchCasing.CaseInsensitive };
        Files = [.. Directory.EnumerateFiles(Folder, "*.rpf", options).Select(p => Describe(p, false))
            .Concat(Directory.EnumerateFiles(Folder, "*.ttpf", options).Select(p => Describe(p, true)))
            .OrderBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase)];
    }

    public string Folder { get; }

    public string Name => Folder;

    public IReadOnlyList<VersionFile> Files { get; }

    /// <summary>The full path of one of <see cref="Files"/>.</summary>
    public string PathOf(VersionFile file) => Path.Combine(Folder, file.RelativePath.Replace('/', Path.DirectorySeparatorChar));

    public VersionFileContents Read(VersionFile file, FingerprintOptions options, IProgress<string>? status, CancellationToken cancellationToken)
    {
        string path = PathOf(file);
        try
        {
            using SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, FileOptions.RandomAccess);
            using var source = new FileByteSource(path);
            if (file.IsPool)
            {
                TexturePool pool = TexturePool.Open(source);
                ulong[] prints = ContentFingerprint.Pool(handle, pool, options, cancellationToken);
                return new VersionFileContents([.. pool.Textures.Select((t, i) => new VersionEntry(TextureLookupKey(t), FileKind.TexturePool, ContentKind.Other, t.Index, t.DataLength, t.DataLength, prints[i]))]);
            }

            bool cached = _cache is not null && _cache.TryLoad(ArchiveIdentity.Of(source, FileStamp.Of(path)), CarveOptions.Default, new ContentNamer().Version, path) is not null;
            status?.Report(cached ? $"Reading the index of {file.RelativePath}…" : $"Scanning {file.RelativePath}; the first time takes a while…");
            ArchiveIndex index = ArchiveIndexer.Load(source, _cache, cancellationToken: cancellationToken, namer: new ContentNamer()).Index;
            if (!index.IsComplete)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            status?.Report($"Fingerprinting {index.Entries.Count:N0} entries of {file.RelativePath}…");
            ulong[] fingerprints = ContentFingerprint.Archive(handle, index, options, null, cancellationToken);
            var entries = new VersionEntry[index.Entries.Count];
            for (int i = 0; i < entries.Length; i++)
            {
                ArchiveEntry e = index.Entries[i];
                entries[i] = new VersionEntry(e.Label, e.Kind, e.Content, e.Offset, e.DecodedSize, e.StoredSize, fingerprints[i]);
            }

            return new VersionFileContents(entries);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return new VersionFileContents([], ex.Message);
        }
    }

    public void Dispose()
    {
    }

    /// <summary>A pool texture's name, or its asset key where the pool keeps no real name.</summary>
    private static string TextureLookupKey(TextureInfo texture) =>
        !PlaceholderNames.IsPlaceholder(texture.Name) ? texture.Name
        : texture.AssetKey is { } key ? $"0x{key:X16}"
        : texture.Name;

    private VersionFile Describe(string path, bool pool)
    {
        var info = new FileInfo(path);
        return new VersionFile(Path.GetRelativePath(Folder, path).Replace('\\', '/'), pool, info.Length, info.LastWriteTimeUtc);
    }
}
