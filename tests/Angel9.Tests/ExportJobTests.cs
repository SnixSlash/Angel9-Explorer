using System.Buffers.Binary;
using Angel9.Core.Archives;
using Angel9.Core.Hashing;
using Angel9.Core.IO;
using Angel9.Core.Naming;
using Angel9.Formats.Export;
using Angel9.Formats.Export.Jobs;
using Angel9.Formats.Models.Fbx;
using Angel9.Formats.Naming;
using Angel9.Formats.World;

namespace Angel9.Tests;

/// <summary>Batch export jobs: planning, running, resuming from the job folder, pausing, and map areas.</summary>
public sealed class ExportJobTests(MapWorldFixture game) : IClassFixture<MapWorldFixture>, IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("angel9-jobs-").FullName;

    private string Root => Path.Combine(_directory, "jobs");

    private string Output => Path.Combine(_directory, "out");

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static ExportJobEnvironment Environment() => new() { Cache = null, Workers = 2 };

    /// <summary>A model, a texture dictionary, an XML file and a binary blob, as the browsing tests use.</summary>
    private string WriteArchive(string name = "mixed.rpf")
    {
        (byte[] bytes, _) = TextureTestData.BuildResourceArchive(
        [
            ModelTestData.Drawable(new SyntheticDrawable("prop_crate.#dr", [ModelTestData.One(ModelTestData.Grid(2))])
            {
                Shaders = [new SyntheticShader(ModelTestData.Hash("default"), TextureKey: Murmur3.AssetKey("paint_d"))],
                Embedded = [TextureTestData.Gradient("paint_d", 16, 16, 1)],
            }),
            TextureTestData.BuildDictionary([TextureTestData.Gradient("rock_diffuse", 32, 32, 1), TextureTestData.Gradient("rock_normal", 32, 32, 1)]),
        ]);
        string path = Path.Combine(_directory, name);
        File.WriteAllBytes(path, [.. bytes, .. TestData.BuildArchive("<a/>"u8.ToArray(), TestData.Random(700, seed: 1)).Bytes[0x1000..]]);
        return path;
    }

    private static ArchiveIndex Index(string path)
    {
        using var source = new FileByteSource(path);
        return CarvingScanner.Scan(source, namer: new ContentNamer());
    }

    private string[] Written() =>
        Directory.Exists(Output)
            ? [.. Directory.EnumerateFiles(Output, "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(Output, p).Replace('\\', '/')).Order(StringComparer.Ordinal)]
            : [];

    [Fact]
    public async Task An_archive_job_writes_each_entry_into_a_folder_for_its_kind()
    {
        string archive = WriteArchive();
        ArchiveIndex index = Index(archive);
        ExportJob job = ExportJobPlanner.Archive(Root, archive, index.Entries, new ExportJobSettings(Output, ModelFileFormat.Fbx));

        Assert.Equal(ExportJobState.Queued, job.State);
        Assert.Equal(index.Entries.Count, job.Total);
        ExportJobState state = await ExportJobRunner.RunAsync(job, Environment());

        Assert.Equal(ExportJobState.Done, state);
        Assert.Equal(job.Total, job.Done);
        Assert.Equal(0, job.Failed);
        string[] written = Written();
        Assert.Contains(written, p => p.StartsWith("mixed/models/", StringComparison.Ordinal) && p.EndsWith(".fbx", StringComparison.Ordinal));
        Assert.Contains(written, p => p.StartsWith("mixed/textures/", StringComparison.Ordinal) && p.EndsWith("/rock_normal.png", StringComparison.Ordinal));
        Assert.Equal(2, written.Count(p => p.StartsWith("mixed/other/", StringComparison.Ordinal))); // plain XML and a blob, as they are
        Assert.DoesNotContain(written, p => p.EndsWith(".partial", StringComparison.Ordinal));
        string fbx = Path.Combine(Output, written.First(p => p.EndsWith(".fbx", StringComparison.Ordinal)));
        FbxDocument read = FbxBinary.Read(File.ReadAllBytes(fbx));
        Assert.NotEmpty(read.Objects());

        // The model's texture is written once beside the models and referred to, not embedded.
        string shared = Assert.Single(written, p => p.StartsWith("mixed/model-textures/paint_d_", StringComparison.Ordinal));
        FbxNode video = read.Node("Objects")!.ChildrenNamed("Video").Single();
        Assert.Null(video.Child("Content"));
        Assert.Equal("../model-textures/" + Path.GetFileName(shared), video.ChildValue<string>("RelativeFilename"));
        Assert.True(job.Written.Bytes > 0);

        // The record on disk says the same, for the next start.
        ExportJob reloaded = ExportJob.TryLoad(job.Folder)!;
        Assert.Equal(ExportJobState.Done, reloaded.State);
        Assert.Equal(job.Total, reloaded.Done);
    }

    [Fact]
    public async Task Resuming_skips_what_the_done_log_lists()
    {
        string archive = WriteArchive();
        ArchiveIndex index = Index(archive);
        ExportJob job = ExportJobPlanner.Archive(Root, archive, index.Entries, new ExportJobSettings(Output));
        int model = index.Entries.ToList().FindIndex(e => e.Category == Core.EntryCategory.Models);

        // As if an earlier run finished the model, then the app closed mid-run.
        byte[] record = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(record, model);
        File.WriteAllBytes(Path.Combine(job.Folder, "done.bin"), [.. record, 0x07]); // and a record cut short
        job.SetState(ExportJobState.Running);
        ExportJob reloaded = ExportJob.TryLoad(job.Folder)!;
        Assert.Equal(1, reloaded.Done);
        Assert.True(reloaded.IsFinished(model));

        Assert.Equal(ExportJobState.Done, await ExportJobRunner.RunAsync(reloaded, Environment()));

        Assert.DoesNotContain(Written(), p => p.Contains("/models/", StringComparison.Ordinal)); // not done again
        Assert.Contains(Written(), p => p.Contains("/textures/", StringComparison.Ordinal));
        Assert.Equal(reloaded.Total, reloaded.Done);
    }

    [Fact]
    public async Task The_queue_takes_up_an_interrupted_job_and_leaves_a_paused_one()
    {
        string archive = WriteArchive();
        ArchiveIndex index = Index(archive);
        ExportJob interrupted = ExportJobPlanner.Archive(Root, archive, index.Entries, new ExportJobSettings(Path.Combine(Output, "a")));
        interrupted.SetState(ExportJobState.Running); // its process ended without stopping it
        ExportJob paused = ExportJobPlanner.Archive(Root, archive, index.Entries, new ExportJobSettings(Path.Combine(Output, "b")));
        paused.SetState(ExportJobState.Paused);

        using var queue = new ExportJobQueue(Root, _ => Task.FromResult(Environment()));
        var finished = new TaskCompletionSource();
        queue.Changed += (_, _) =>
        {
            if (queue.Jobs.Any(j => j.Id == interrupted.Id && j.State == ExportJobState.Done))
            {
                finished.TrySetResult();
            }
        };
        queue.Load();
        Assert.True(queue.WasResumed(queue.Jobs.Single(j => j.Id == interrupted.Id)) || queue.Jobs.Single(j => j.Id == interrupted.Id).State == ExportJobState.Done);
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(30));

        ExportJob waiting = queue.Jobs.Single(j => j.Id == paused.Id);
        Assert.Equal(ExportJobState.Paused, waiting.State);
        Assert.False(Directory.Exists(Path.Combine(Output, "b")));

        // Resume puts it back in line, and it runs.
        var resumed = new TaskCompletionSource();
        queue.Changed += (_, _) =>
        {
            if (waiting.State == ExportJobState.Done)
            {
                resumed.TrySetResult();
            }
        };
        queue.Resume(waiting);
        await resumed.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(Directory.Exists(Path.Combine(Output, "b")));

        // Removing forgets the job but keeps its files.
        await queue.RemoveAsync(waiting);
        Assert.False(Directory.Exists(waiting.Folder));
        Assert.True(Directory.Exists(Path.Combine(Output, "b")));
        Assert.DoesNotContain(queue.Jobs, j => j.Id == waiting.Id);
    }

    [Fact]
    public async Task Pausing_a_running_job_stops_it_where_it_is()
    {
        string archive = WriteArchive();
        ArchiveIndex index = Index(archive);
        // Many items, one worker, so it is still running when paused.
        ArchiveEntry[] many = [.. Enumerable.Repeat(index.Entries, 200).SelectMany(e => e)];
        ExportJob job = ExportJobPlanner.Archive(Root, archive, many, new ExportJobSettings(Output, Overwrite: true));
        var started = new TaskCompletionSource();
        var stopped = new TaskCompletionSource();
        using var queue = new ExportJobQueue(Root, _ => Task.FromResult(Environment() with { Workers = 1 }));
        queue.Changed += (_, _) =>
        {
            if (queue.Running == job || job.Done > 0)
            {
                started.TrySetResult();
            }

            if (job.State == ExportJobState.Paused)
            {
                stopped.TrySetResult();
            }
        };

        queue.Add(job);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        queue.Pause(job);
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(ExportJobState.Paused, ExportJob.TryLoad(job.Folder)!.State);
        Assert.Null(queue.Running);
    }

    [Fact]
    public async Task A_job_whose_archive_changed_fails_with_a_reason()
    {
        string archive = WriteArchive();
        ExportJob job = ExportJobPlanner.Archive(Root, archive, Index(archive).Entries, new ExportJobSettings(Output));
        File.AppendAllText(archive, "more");

        Assert.Equal(ExportJobState.Failed, await ExportJobRunner.RunAsync(job, Environment()));
        Assert.Contains("changed since the job was made", job.Info.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_job_held_by_another_process_is_not_run_twice()
    {
        string archive = WriteArchive();
        ExportJob job = ExportJobPlanner.Archive(Root, archive, Index(archive).Entries, new ExportJobSettings(Output));
        using IDisposable held = job.TryLock()!;

        Assert.True(job.IsLockedElsewhere());
        await Assert.ThrowsAsync<ExportJobBusyException>(() => ExportJobRunner.RunAsync(job, Environment()));
    }

    [Fact]
    public async Task A_dictionary_job_exports_each_texture_as_an_item()
    {
        string archive = WriteArchive();
        ArchiveIndex index = Index(archive);
        ArchiveEntry dictionary = index.Entries.Single(e => e.Category == Core.EntryCategory.Textures);
        ExportJob job;
        using (var source = new FileByteSource(archive))
        {
            job = ExportJobPlanner.Dictionary(Root, source, archive, index, dictionary, new ExportJobSettings(Output, Textures: TextureFileFormat.Dds), NameDictionary.Empty);
        }

        Assert.Equal(2, job.Total);
        Assert.Equal(ExportJobState.Done, await ExportJobRunner.RunAsync(job, Environment()));
        string folder = Path.GetFileNameWithoutExtension(dictionary.FileName);
        Assert.Equal([$"{folder}/rock_diffuse.dds", $"{folder}/rock_normal.dds"], Written());
    }

    [Fact]
    public async Task A_map_area_exports_its_models_once_and_lists_every_placement()
    {
        // The building, the bench and two trees; not the building's LOD stand-in or the tree imposters.
        WorldBox area = WorldBox.Area(-10, -10, 250, 10);
        ExportJobPlanner.AreaSummary summary = ExportJobPlanner.Measure(game.World, area, detailedOnly: true);
        Assert.Equal(new ExportJobPlanner.AreaSummary(4, 3, 0), summary);

        ExportJob job = ExportJobPlanner.MapArea(Root, game.World, area, detailedOnly: true, new ExportJobSettings(Output), NameDictionary.Empty);
        Assert.Equal(3, job.Total);
        Assert.Equal(ExportJobState.Done, await ExportJobRunner.RunAsync(job, Environment()));

        Assert.Equal(["models/bench.glb", "models/block.glb", "models/tree.glb", "placements.csv"], Written());
        string[] rows = File.ReadAllLines(Path.Combine(Output, "placements.csv"));
        Assert.Equal(5, rows.Length);
        Assert.Contains(rows, r => r.StartsWith("instance,hd,", StringComparison.Ordinal) && r.Contains(",tree,models/tree.glb,210,", StringComparison.Ordinal));
        Assert.Contains(rows, r => r.StartsWith("entity,orphan_hd,", StringComparison.Ordinal) && r.Contains(",bench,models/bench.glb,60,", StringComparison.Ordinal));

        // Every level of detail: the stand-ins come too.
        Assert.Equal(new ExportJobPlanner.AreaSummary(7, 5, 0), ExportJobPlanner.Measure(game.World, area, detailedOnly: false));
    }
}
