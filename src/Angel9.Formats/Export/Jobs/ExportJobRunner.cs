using System.Collections.Concurrent;
using Angel9.Core.Archives;
using Angel9.Core.IO;
using Angel9.Core.Naming;
using Angel9.Formats.Naming;
using Angel9.Formats.Textures;

namespace Angel9.Formats.Export.Jobs;

/// <summary>What a job runs with: where indexes come from, names, textures and how many workers.</summary>
public sealed record ExportJobEnvironment
{
    /// <summary>Where archive indexes are cached; null to scan (slow) every archive a job needs.</summary>
    public ScanCache? Cache { get; init; } = new(ScanCache.DefaultDirectory);

    public NameDictionary Names { get; init; } = NameDictionary.Empty;

    /// <summary>Where models find textures they do not embed (pools, other archives).</summary>
    public ITextureLookup? Textures { get; init; }

    /// <summary>Items exported at once. A few: reading and decoding share the disk and the machine.</summary>
    public int Workers { get; init; } = Math.Clamp(Environment.ProcessorCount / 4, 1, 4);

    /// <summary>An index the caller already holds for an archive path (an open file), or null to load it.</summary>
    public Func<string, ArchiveIndex?>? KnownIndex { get; init; }

    public TilingRules Tiling { get; init; } = TilingRules.Default;
}

/// <summary>Runs a job's remaining items: in order, a few at a time, recording each as it finishes.</summary>
public static class ExportJobRunner
{
    private const int DiskFull = 0x70; // ERROR_DISK_FULL
    private const int HandleDiskFull = 0x27; // ERROR_HANDLE_DISK_FULL

    /// <summary>
    /// Runs the job until every item is done, it cannot go on, or <paramref name="cancellationToken"/>
    /// stops it (it is then left Running for the caller to mark Paused or Cancelled). Returns the state reached.
    /// </summary>
    /// <param name="status">What it is doing before items flow: "Reading the index of levels.rpf…".</param>
    /// <exception cref="ExportJobBusyException">Another process runs this job.</exception>
    public static async Task<ExportJobState> RunAsync(ExportJob job, ExportJobEnvironment environment, IProgress<string>? status = null, CancellationToken cancellationToken = default)
    {
        using IDisposable held = job.TryLock() ?? throw new ExportJobBusyException();
        return await Task.Run(() => Run(job, environment, status, cancellationToken), CancellationToken.None).ConfigureAwait(false);
    }

    private static ExportJobState Run(ExportJob job, ExportJobEnvironment environment, IProgress<string>? status, CancellationToken cancellationToken)
    {
        ExportJobInfo info = job.Info;
        job.SetState(ExportJobState.Running);
        var sources = new Source?[info.Sources.Count];
        try
        {
            for (int s = 0; s < sources.Length; s++)
            {
                ExportJobSource source = info.Sources[s];
                if (!File.Exists(source.Path))
                {
                    return Fail(job, $"{source.Path} is not there any more.");
                }

                FileStamp stamp = FileStamp.Of(source.Path);
                if (stamp.Length != source.Length || stamp.LastWriteTimeUtc != source.LastWriteTimeUtc)
                {
                    return Fail(job, $"{Path.GetFileName(source.Path)} changed since the job was made, so its entries may have moved. Make the job again.");
                }
            }

            ExportJobItem[] items = job.ReadItems();
            for (int s = 0; s < sources.Length; s++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                sources[s] = Open(info.Sources[s], environment, status, cancellationToken);
            }

            status?.Report(string.Empty); // the sources are open; items flow from here
            var options = new ExportOptions
            {
                Models = info.Models,
                Textures = info.Textures,
                Overwrite = info.Overwrite,
                Names = environment.Names,
                TextureLookup = environment.Textures,
                Tiling = environment.Tiling,
                SharedTextures = info.TexturesFolder is { } shared ? new SharedTextures(Path.Combine(info.Output, shared), written: bytes => job.CountWritten(new EntryOutput(1, 0, bytes))) : null,
            };

            using ExportJob.DoneLog done = job.OpenDoneLog();
            using var failures = new StreamWriter(new FileStream(job.FailuresPath, FileMode.Append, FileAccess.Write, FileShare.Read));
            string? stop = null;
            var parallel = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, environment.Workers), CancellationToken = cancellationToken };
            IEnumerable<int> remaining = Enumerable.Range(0, items.Length).Where(i => !job.IsFinished(i));
            try
            {
                // One at a time from the list, so items go in order and nothing is buffered ahead.
                Parallel.ForEach(Partitioner.Create(remaining, EnumerablePartitionerOptions.NoBuffering), parallel, (i, loop) =>
                {
                    ExportJobItem item = items[i];
                    try
                    {
                        Source source = sources[item.Source] ?? throw new InvalidDataException($"The job has no source {item.Source}.");
                        job.CountWritten(source.Export(item, info, options, cancellationToken));
                        done.Add(i, failed: false);
                    }
                    catch (OperationCanceledException)
                    {
                        loop.Stop();
                    }
                    catch (IOException ex) when ((ex.HResult & 0xFFFF) is DiskFull or HandleDiskFull)
                    {
                        stop = $"The disk is full: {ex.Message}";
                        loop.Stop();
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        // One item that will not export does not stop the rest; it is listed.
                        lock (failures)
                        {
                            failures.WriteLine($"{i}\t{Describe(item, sources[item.Source])}\t{ex.GetType().Name}: {ex.Message.ReplaceLineEndings(" ")}");
                            failures.Flush();
                        }

                        done.Add(i, failed: true);
                    }
                });
            }
            catch (OperationCanceledException)
            {
            }

            if (stop is not null)
            {
                return Fail(job, stop);
            }

            if (cancellationToken.IsCancellationRequested || job.Done < job.Total)
            {
                return ExportJobState.Running;
            }

            job.SetState(ExportJobState.Done);
            return ExportJobState.Done;
        }
        catch (OperationCanceledException)
        {
            return ExportJobState.Running;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return Fail(job, ex.Message);
        }
        finally
        {
            foreach (Source? source in sources)
            {
                source?.Dispose();
            }
        }
    }

    private static ExportJobState Fail(ExportJob job, string error)
    {
        job.SetState(ExportJobState.Failed, error);
        return ExportJobState.Failed;
    }

    private static string Describe(ExportJobItem item, Source? source) =>
        item.Path.Length > 0 ? item.Path : source?.NameOf(item.Offset) ?? $"0x{item.Offset:X}";

    private static Source Open(ExportJobSource source, ExportJobEnvironment environment, IProgress<string>? status, CancellationToken cancellationToken)
    {
        var file = new FileByteSource(source.Path);
        try
        {
            if (source.IsPool)
            {
                return new PoolSource(file, TexturePool.Open(file));
            }

            ArchiveIndex? index = environment.KnownIndex?.Invoke(source.Path);
            if (index is null)
            {
                status?.Report($"Reading the index of {Path.GetFileName(source.Path)}…");
                index = ArchiveIndexer.Load(file, environment.Cache, cancellationToken: cancellationToken, namer: new ContentNamer()).Index;
            }

            cancellationToken.ThrowIfCancellationRequested();
            return new ArchiveSource(file, index);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    private abstract class Source(FileByteSource file) : IDisposable
    {
        protected FileByteSource File { get; } = file;

        public abstract EntryOutput Export(ExportJobItem item, ExportJobInfo info, ExportOptions options, CancellationToken cancellationToken);

        public abstract string? NameOf(long offset);

        public void Dispose() => File.Dispose();
    }

    private sealed class ArchiveSource : Source
    {
        private readonly ArchiveIndex _index;
        private readonly long[] _offsets;
        private readonly ConcurrentBag<EntryDecoder> _decoders = [];

        public ArchiveSource(FileByteSource file, ArchiveIndex index)
            : base(file)
        {
            _index = index;
            _offsets = [.. index.Entries.Select(e => e.Offset)];
            if (!_offsets.AsSpan().SequenceEqual([.. _offsets.Order()]))
            {
                throw new InvalidDataException($"The index of {System.IO.Path.GetFileName(file.Path)} is not in file order.");
            }
        }

        public override string? NameOf(long offset) => Find(offset)?.DisplayName;

        public override EntryOutput Export(ExportJobItem item, ExportJobInfo info, ExportOptions options, CancellationToken cancellationToken)
        {
            ArchiveEntry entry = Find(item.Offset) ?? throw new InvalidDataException($"No entry starts at 0x{item.Offset:X} any more.");
            if (item.Part >= 0)
            {
                return EntryExporter.ExportPart(File, _index, entry, item.Part, info.Output, item.Path, options, cancellationToken);
            }

            // A whole archive goes into a folder per kind of content, named after the archive.
            string stem = item.Path.Length > 0 ? item.Path
                : $"{SafePath.SanitizeSegment(System.IO.Path.GetFileNameWithoutExtension(File.Path))}/{EntryExporter.CategoryFolder(entry)}/{System.IO.Path.GetFileNameWithoutExtension(entry.FileName)}";
            if (!_decoders.TryTake(out EntryDecoder? decoder))
            {
                decoder = new EntryDecoder(File);
            }

            try
            {
                return EntryExporter.ExportEntry(File, _index, entry, info.Output, options, decoder, stem, cancellationToken);
            }
            finally
            {
                _decoders.Add(decoder);
            }
        }

        private ArchiveEntry? Find(long offset)
        {
            int at = Array.BinarySearch(_offsets, offset);
            return at >= 0 ? _index.Entries[at] : null;
        }
    }

    private sealed class PoolSource(FileByteSource file, TexturePool pool) : Source(file)
    {
        public override string? NameOf(long offset) => offset >= 0 && offset < pool.Textures.Count ? pool.Textures[(int)offset].Name : null;

        public override EntryOutput Export(ExportJobItem item, ExportJobInfo info, ExportOptions options, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TextureInfo texture = item.Offset >= 0 && item.Offset < pool.Textures.Count
                ? pool.Textures[(int)item.Offset]
                : throw new InvalidDataException($"The pool has no texture {item.Offset}.");
            return EntryExporter.ExportTexture(pool, texture, info.Output, item.Path, options);
        }
    }
}

/// <summary>Another process holds the job.</summary>
public sealed class ExportJobBusyException() : InvalidOperationException("Another Angel9 is running this job.");
