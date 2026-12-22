using System.Text;

namespace Angel9.Core.IO;

/// <summary>
/// Turns names found inside archives into paths that are safe to write. Archive contents
/// are untrusted: a name may try to climb out of the target folder or use characters and
/// device names the file system rejects. The same rules apply on every platform so output
/// does not depend on where it was extracted.
/// </summary>
public static class SafePath
{
    private const int MaxSegmentLength = 180;

    private static readonly string[] ReservedNames =
    [
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    ];

    /// <summary>
    /// Combines <paramref name="root"/> with a name from an archive. The result is always
    /// inside <paramref name="root"/>.
    /// </summary>
    public static string Combine(string root, string entryName)
    {
        string fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var parts = new List<string> { fullRoot };
        foreach (string raw in entryName.Split('/', '\\'))
        {
            string segment = SanitizeSegment(raw);
            if (segment.Length > 0)
            {
                parts.Add(segment);
            }
        }

        if (parts.Count == 1)
        {
            parts.Add("_");
        }

        string combined = Path.Combine([.. parts]);
        if (!combined.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"'{entryName}' does not resolve to a path inside the target folder.");
        }

        return combined;
    }

    /// <summary>
    /// Makes one path segment safe. Returns an empty string for segments that should be
    /// dropped ("", "." and "..").
    /// </summary>
    public static string SanitizeSegment(string segment)
    {
        var builder = new StringBuilder(segment.Length);
        foreach (char c in segment)
        {
            builder.Append(c < 0x20 || c == 0x7F || "<>:\"/\\|?*".Contains(c) ? '_' : c);
        }

        // Windows silently strips trailing dots and spaces, which would let two names collide.
        string cleaned = builder.ToString().TrimEnd('.', ' ').TrimStart(' ');
        if (cleaned.Length == 0)
        {
            return string.Empty;
        }

        if (cleaned.Length > MaxSegmentLength)
        {
            cleaned = cleaned[..MaxSegmentLength].TrimEnd('.', ' ');
        }

        int dot = cleaned.IndexOf('.');
        string stem = dot < 0 ? cleaned : cleaned[..dot];
        if (ReservedNames.Contains(stem, StringComparer.OrdinalIgnoreCase))
        {
            cleaned = "_" + cleaned;
        }

        return cleaned;
    }
}
