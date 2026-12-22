using Angel9.Core.IO;

namespace Angel9.Core.Archives;

public readonly record struct ExtractProgress(int Completed, int Total);

/// <param name="Skipped">Entries left alone because the target file already existed.</param>
/// <param name="Errors">The first few failure messages, for display.</param>
public sealed record ExtractSummary(int Extracted, int Skipped, int Failed, bool Cancelled, IReadOnlyList<string> Errors);

/// <summary>Writes decoded entries to disk, one at a time, in constant memory.</summary>
public static class EntryExtractor
{
    private const int MaxReportedErrors = 5;
    private const int ReportIntervalMilliseconds = 50;

    /// <summary>
    /// Extracts <paramref name="entries"/> into <paramref name="directory"/>, keeping any
    /// folders in their names. Each file is written under a temporary name and renamed
    /// when complete, so a failure never leaves a half-written file behind. One bad entry
    /// does not stop the rest.
    /// </summary>
    public static ExtractSummary Extract(
        IByteSource archive,
        IReadOnlyList<ArchiveEntry> entries,
        string directory,
        bool overwrite = false,
        IProgress<ExtractProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var decoder = new EntryDecoder(archive);
        var errors = new List<string>();
        int extracted = 0;
        int skipped = 0;
        int failed = 0;
        bool cancelled = false;
        long lastReport = Environment.TickCount64;

        for (int i = 0; i < entries.Count; i++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                cancelled = true;
                break;
            }

            ArchiveEntry entry = entries[i];
            string path = SafePath.Combine(directory, entry.FileName);
            string partial = path + ".partial";
            try
            {
                if (!overwrite && File.Exists(path))
                {
                    skipped++;
                }
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    using (var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        decoder.CopyTo(entry, output, cancellationToken);
                    }

                    File.Move(partial, path, overwrite);
                    extracted++;
                }
            }
            catch (OperationCanceledException)
            {
                TryDelete(partial);
                cancelled = true;
                break;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                TryDelete(partial);
                failed++;
                if (errors.Count < MaxReportedErrors)
                {
                    errors.Add($"{entry.Name}: {ex.Message}");
                }
            }

            long now = Environment.TickCount64;
            if (now - lastReport >= ReportIntervalMilliseconds)
            {
                progress?.Report(new ExtractProgress(i + 1, entries.Count));
                lastReport = now;
            }
        }

        if (!cancelled)
        {
            progress?.Report(new ExtractProgress(entries.Count, entries.Count));
        }

        return new ExtractSummary(extracted, skipped, failed, cancelled, errors);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Leaving a .partial file behind is harmless; the next run overwrites it.
        }
    }
}
