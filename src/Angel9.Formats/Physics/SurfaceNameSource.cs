using System.Text;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.IO;

namespace Angel9.Formats.Physics;

/// <summary>Finds the game's material names, for naming collision surfaces.</summary>
public static class SurfaceNameSource
{
    /// <summary>The archive that holds the material list: common.rpf, in the game folder.</summary>
    public const string ArchiveName = "common.rpf";

    // The material list is cut into several pieces of plain text in common.rpf; small entries only.
    private const int MaxEntryBytes = 4 << 20;

    /// <summary>
    /// Every material name in an archive's text entries (XML, and the pieces the scan could not
    /// type). In common.rpf the list is stored in pieces, so every text-like entry is read.
    /// </summary>
    public static IReadOnlyList<string> Harvest(IByteSource archive, ArchiveIndex index, CancellationToken cancellationToken = default)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var decoder = new EntryDecoder(archive);
        foreach (ArchiveEntry entry in index.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.Kind is not (FileKind.Xml or FileKind.Unknown) || entry.DecodedSize > MaxEntryBytes)
            {
                continue;
            }

            using var buffer = new MemoryStream((int)entry.DecodedSize);
            try
            {
                decoder.CopyTo(entry, buffer, cancellationToken);
            }
            catch (InvalidDataException)
            {
                continue;
            }

            string text = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
            if (!text.Contains("<name>", StringComparison.Ordinal))
            {
                continue;
            }

            foreach (string name in SurfaceNames.Harvest(text))
            {
                names.Add(name);
            }
        }

        return [.. names];
    }

    /// <summary>common.rpf in a game folder or the folders above an archive in it, or null.</summary>
    public static string? FindArchive(string pathInGame)
    {
        string? folder = Directory.Exists(pathInGame) ? pathInGame : Path.GetDirectoryName(Path.GetFullPath(pathInGame));
        for (int i = 0; i < 4 && folder is not null; i++)
        {
            string candidate = Path.Combine(folder, ArchiveName);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            folder = Path.GetDirectoryName(folder);
        }

        return null;
    }
}
