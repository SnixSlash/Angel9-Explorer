using System.Numerics;
using System.Text;
using Angel9.App.ViewModels;
using Angel9.Core.Archives;
using Angel9.Core.IO;
using Angel9.Core.Naming;
using Angel9.Formats.Compare;
using Angel9.Formats.Export;
using Angel9.Formats.Export.Jobs;
using Angel9.Formats.Naming;

namespace Angel9.Tests;

/// <summary>The Jobs panel, the Compare window and the map area dialog, without a running UI.</summary>
public sealed class ExportCompareViewModelTests(MapWorldFixture game) : IClassFixture<MapWorldFixture>, IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("angel9-jobs-ui-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static Task<ExportJobEnvironment> Environment(CancellationToken _) => Task.FromResult(new ExportJobEnvironment { Cache = null, Workers = 1 });

    private string WriteArchive(string folder, params byte[][] payloads)
    {
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, "levels.rpf");
        File.WriteAllBytes(path, TestData.BuildArchive(payloads).Bytes);
        return path;
    }

    private static byte[] Xml(string name, string body) => Encoding.UTF8.GetBytes($"<?xml version=\"1.0\"?>\n<Item name=\"{name}\">{body}</Item>\n");

    private static async Task Until(Func<bool> done, JobsViewModel jobs)
    {
        for (int i = 0; i < 300 && !done(); i++)
        {
            await Task.Delay(50);
            jobs.Sync();
        }

        Assert.True(done());
    }

    [Fact]
    public async Task The_jobs_panel_shows_a_job_from_queued_to_done_and_forgets_it()
    {
        string archive = WriteArchive(Path.Combine(_directory, "game"), Xml("alpha", "1"), Xml("beta", "2"));
        ArchiveIndex index;
        using (var source = new FileByteSource(archive))
        {
            index = CarvingScanner.Scan(source, namer: new ContentNamer());
        }

        string root = Path.Combine(_directory, "jobs");
        using var jobs = new JobsViewModel(root, main: null, Environment);
        Assert.False(jobs.HasJobs);
        Assert.Equal(string.Empty, jobs.Summary);

        jobs.Add(ExportJobPlanner.Archive(root, archive, index.Entries, new ExportJobSettings(Path.Combine(_directory, "out"))));
        Assert.True(jobs.HasJobs);
        JobRowViewModel row = Assert.Single(jobs.Rows);
        Assert.Equal("Export levels.rpf", row.Title);
        Assert.Equal("GLB models, PNG textures", row.Formats);

        await Until(() => row.Job.State == ExportJobState.Done, jobs);
        Assert.StartsWith("Done", row.StateText, StringComparison.Ordinal);
        Assert.Equal("2 of 2", row.Counts.Split(" · ")[0]);
        Assert.True(row.IsFinished);
        Assert.False(row.CanPause);
        Assert.Equal("1 export job: 1 done", jobs.Summary);
        Assert.True(jobs.HasFinished);

        await jobs.ClearFinishedAsync();
        Assert.Empty(jobs.Rows);
        Assert.False(Directory.Exists(row.Job.Folder));
    }

    [Fact]
    public async Task A_paused_job_waits_and_says_so_after_a_restart()
    {
        string archive = WriteArchive(Path.Combine(_directory, "game"), Xml("alpha", "1"));
        ArchiveIndex index;
        using (var source = new FileByteSource(archive))
        {
            index = CarvingScanner.Scan(source, namer: new ContentNamer());
        }

        string root = Path.Combine(_directory, "jobs");
        ExportJob paused = ExportJobPlanner.Archive(root, archive, index.Entries, new ExportJobSettings(Path.Combine(_directory, "out")));
        paused.SetState(ExportJobState.Paused);

        using var jobs = new JobsViewModel(root, main: null, Environment);
        JobRowViewModel row = Assert.Single(jobs.Rows);
        Assert.Equal("Paused", row.StateText);
        Assert.True(row.CanResume);
        Assert.Equal("1 export job waiting", jobs.Summary);

        row.ResumeCommand.Execute(null);
        await Until(() => row.Job.State == ExportJobState.Done, jobs);
    }

    [Fact]
    public async Task The_compare_window_lists_what_differs_and_saves_a_report()
    {
        string old = Path.Combine(_directory, "old"), @new = Path.Combine(_directory, "new");
        WriteArchive(old, Xml("alpha", "1"), Xml("beta", "1"));
        WriteArchive(@new, Xml("alpha", "1"), Xml("beta", "two"), Xml("gamma", "new"));
        using var compare = new CompareViewModel(main: null) { OldPath = old, NewPath = @new, TrustDates = false };

        await compare.CompareAsync();

        Assert.True(compare.HasResult);
        Assert.Contains("1 file changed", compare.Summary, StringComparison.Ordinal);
        Assert.Contains("Entries: 1 changed, 1 added, 0 removed", compare.Summary, StringComparison.Ordinal);
        CompareFileRow file = Assert.Single(compare.Files);
        Assert.Equal("levels.rpf", file.Path);
        Assert.Same(file, compare.SelectedFile);
        Assert.Equal(["beta.xml", "gamma.xml"], compare.Entries.Select(e => e.Name));
        Assert.Equal("~", compare.Entries[0].Mark);
        Assert.False(compare.CanShowEntry); // no game is open in the app

        compare.Show = 2; // added files only
        Assert.Empty(compare.Files);
        compare.Show = 4;
        Assert.Single(compare.Files);

        string report = Path.Combine(_directory, "diff.csv");
        await compare.SaveReportAsync(report);
        string[] lines = File.ReadAllLines(report);
        Assert.Equal(3, lines.Length);
        Assert.Contains(lines, l => l.StartsWith("levels.rpf,changed,gamma.xml,added,", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_snapshot_saved_from_the_window_compares_as_the_same()
    {
        string folder = Path.Combine(_directory, "game");
        WriteArchive(folder, Xml("alpha", "1"));
        string path = Path.Combine(_directory, "game" + VersionSnapshot.Extension);
        using var compare = new CompareViewModel(main: null) { NewPath = folder, TrustDates = false };

        await compare.SaveSnapshotAsync(folder, path);
        Assert.Equal(path, compare.OldPath);
        await compare.CompareAsync();

        Assert.StartsWith("The two versions are the same", compare.Summary, StringComparison.Ordinal);
        Assert.Equal(4, compare.Show);
    }

    [Fact]
    public async Task The_area_dialog_counts_the_area_and_queues_it()
    {
        var area = new ExportAreaViewModel(game.World, (-10, -10, 250, 10), selection: new Vector2(60, 0), ModelFileFormat.Fbx, Path.Combine(_directory, "area"));
        Assert.True(area.HasSelection);
        Assert.Equal(("-40", "-100", "160", "100"), (area.X0, area.Y0, area.X1, area.Y1)); // 100 m around the bench
        await area.Counting;
        Assert.Contains("2 placements of 2 models", area.Summary, StringComparison.Ordinal); // the bench and the building; the trees are further

        area.UseShown();
        await area.Counting;
        Assert.Contains("4 placements of 3 models", area.Summary, StringComparison.Ordinal);
        Assert.True(area.CanQueue);
        Assert.Equal(ModelFileFormat.Fbx, area.Models);

        area.X1 = "nonsense";
        Assert.Null(area.Area);
        Assert.False(area.CanQueue);
        area.X1 = "250";
        await area.Counting;

        ExportJob job = await area.PlanAsync(Path.Combine(_directory, "jobs"), NameDictionary.Empty);
        Assert.Equal(3, job.Total);
        Assert.Equal(ModelFileFormat.Fbx, job.Info.Models);
        Assert.True(File.Exists(Path.Combine(_directory, "area", "placements.csv")));
    }

    [Fact]
    public void The_export_menu_offers_fbx_beside_glb_and_obj()
    {
        var main = new MainViewModel(cache: null);
        Assert.True(main.ExportModelsAsGlb);

        main.ExportModelsAsFbx = true;
        Assert.Equal(ModelFileFormat.Fbx, main.ExportOptions.Models);
        Assert.False(main.ExportModelsAsGlb);
        Assert.False(main.ExportModelsAsObj);

        main.ExportModelsAsGlb = false; // the Settings window's GLB unticked while FBX is chosen: FBX stays
        Assert.True(main.ExportModelsAsFbx);
        main.ExportModelsAsObj = true;
        Assert.Equal(ModelFileFormat.Obj, main.ExportOptions.Models);
        Assert.Equal("FBX", EntryExporter.Describe(new ArchiveEntry("x", Core.FileKind.Resource, [new EntryChunk(0, 1, 1)], content: Core.ContentKind.Drawable), new ExportOptions { Models = ModelFileFormat.Fbx }));
    }
}
