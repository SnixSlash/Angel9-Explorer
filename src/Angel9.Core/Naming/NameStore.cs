using Angel9.Core.Archives;
using Angel9.Core.IO;

namespace Angel9.Core.Naming;

/// <summary>
/// The folder of name lists the app and the command line load at start, outside the
/// repository (local application data by default). Any <c>*.txt</c> file in it is read,
/// one name per line, and any <c>*.tsv</c> hash table (see <see cref="NameDictionary.AddLines"/>);
/// harvesting writes its results there too.
/// </summary>
public sealed class NameStore(string directory)
{
    public static string DefaultDirectory => Path.Combine(AppDataFolder.Root, "names");

    public string Directory { get; } = Path.GetFullPath(directory);

    public IReadOnlyList<string> Lists()
    {
        try
        {
            return System.IO.Directory.Exists(Directory)
                ? [.. System.IO.Directory.GetFiles(Directory, "*.txt").Concat(System.IO.Directory.GetFiles(Directory, "*.tsv")).Order(StringComparer.OrdinalIgnoreCase)]
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Reads every list in the folder plus <paramref name="extra"/>. Unreadable files are skipped.</summary>
    public NameDictionary Load(IEnumerable<string>? extra = null)
    {
        var names = new NameDictionary();
        foreach (string path in Lists().Concat(extra ?? []))
        {
            try
            {
                using var reader = new StreamReader(path);
                names.AddLines(reader);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A list being written by another process is picked up next time.
            }
        }

        return names;
    }

    /// <summary>Writes <paramref name="names"/> as a list called <paramref name="name"/> and returns its path.</summary>
    public string Save(string name, IEnumerable<string> names)
    {
        System.IO.Directory.CreateDirectory(Directory);
        string path = Path.Combine(Directory, SafePath.SanitizeSegment(name) + ".txt");
        File.WriteAllLines(path, names.Order(StringComparer.OrdinalIgnoreCase));
        return path;
    }

    /// <summary>
    /// Harvests candidate names from every entry of an archive (up to
    /// <paramref name="maxEntryBytes"/> of each, decoded) and from the entries' labels.
    /// </summary>
    public static SortedSet<string> Harvest(
        IByteSource archive,
        IReadOnlyList<ArchiveEntry> entries,
        long maxEntryBytes = 16 << 20,
        IProgress<ExtractProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        var decoder = new EntryDecoder(archive);
        long lastReport = Environment.TickCount64;
        for (int i = 0; i < entries.Count && !cancellationToken.IsCancellationRequested; i++)
        {
            ArchiveEntry entry = entries[i];
            if (entry.Label is { } label)
            {
                names.Add(label);
            }

            long read = 0;
            try
            {
                foreach (EntryChunk chunk in entry.Chunks)
                {
                    if (read >= maxEntryBytes)
                    {
                        break;
                    }

                    ReadOnlySpan<byte> data = decoder.DecodeChunk(chunk);
                    NameHarvester.Harvest(data, names);
                    read += data.Length;
                }
            }
            catch (InvalidDataException)
            {
                // The archive changed since it was scanned; skip the entry.
            }

            if (Environment.TickCount64 - lastReport >= 100)
            {
                progress?.Report(new ExtractProgress(i + 1, entries.Count));
                lastReport = Environment.TickCount64;
            }
        }

        progress?.Report(new ExtractProgress(entries.Count, entries.Count));
        return names;
    }
}
