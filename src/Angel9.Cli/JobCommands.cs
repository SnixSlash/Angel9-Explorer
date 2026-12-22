using System.CommandLine;
using Angel9.Core.Archives;
using Angel9.Core.Naming;
using Angel9.Formats.Export.Jobs;
using Angel9.Formats.Textures;

/// <summary>
/// <c>angel9 jobs</c>: the batch exports kept in the jobs folder, which the app's Jobs panel shows
/// too; and running one in the console, where Ctrl+C pauses it.
/// </summary>
internal static class JobCommands
{
    private const int ExitOk = 0;
    private const int ExitError = 1;
    private const int ExitPartial = 2;

    public static Command Build(CancellationToken cancellationToken)
    {
        var command = new Command("jobs", "Batch exports that resume where they stopped: list them, resume one, or remove one. The app's Jobs panel shows the same jobs.");
        var list = new Command("list", "List the jobs, newest last.");
        list.SetAction(_ => List());
        command.Subcommands.Add(list);

        var id = new Argument<string>("id") { Description = "The job's id, as jobs list shows it (its start is enough), or \"all\"." };
        var resume = new Command("resume", "Run a paused, failed or interrupted job on from where it stopped. Ctrl+C pauses it again.") { id };
        resume.SetAction(parseResult => Guard(() => Resume(parseResult.GetValue(id)!, cancellationToken)));
        command.Subcommands.Add(resume);

        var removeId = new Argument<string>("id") { Description = "The job's id (its start is enough)." };
        var remove = new Command("remove", "Forget a job. What it exported stays.") { removeId };
        remove.SetAction(parseResult => Guard(() => Remove(parseResult.GetValue(removeId)!)));
        command.Subcommands.Add(remove);
        command.SetAction(_ => List());
        return command;
    }

    /// <summary>Runs a job in the console with a progress line; Ctrl+C pauses it.</summary>
    public static int Run(ExportJob job, NameDictionary names, CancellationToken cancellationToken)
    {
        Console.WriteLine($"Job {job.Id}: {job.Info.Title}");
        Console.WriteLine($"  {job.Info.Description}");
        Console.WriteLine($"  into {job.Info.Output}");
        if (job.Done > 0)
        {
            Console.WriteLine($"  {job.Done:N0} of {job.Total:N0} already done; carrying on.");
        }

        using TextureLibrary textures = Textures(job);
        var environment = new ExportJobEnvironment { Names = names, Textures = textures };
        var progress = new ConsoleProgress<string>(s => s);
        var status = new Progress<string>(progress.Report);
        long start = Environment.TickCount64;
        int startDone = job.Done;
        Task<ExportJobState> running = Task.Run(async () =>
        {
            await textures.BuildPendingAsync().ConfigureAwait(false);
            return await ExportJobRunner.RunAsync(job, environment, status, cancellationToken).ConfigureAwait(false);
        });
        while (!running.Wait(250))
        {
            progress.Report(Line(job, start, startDone));
        }

        progress.Clear();
        ExportJobState state;
        try
        {
            state = running.GetAwaiter().GetResult();
        }
        catch (ExportJobBusyException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return ExitError;
        }

        if (state == ExportJobState.Running)
        {
            job.SetState(ExportJobState.Paused);
            state = ExportJobState.Paused;
        }

        (int files, long bytes) = job.Written;
        Console.WriteLine($"{job.Done:N0} of {job.Total:N0} items done, {job.Failed:N0} failed; {files:N0} files ({Size(bytes)}) written this run.");
        switch (state)
        {
            case ExportJobState.Paused:
                Console.Error.WriteLine($"Paused. Resume with: angel9 jobs resume {job.Id}");
                return ExitPartial;
            case ExportJobState.Failed:
                Console.Error.WriteLine($"Failed: {job.Info.Error}");
                return ExitError;
        }

        if (job.Failed > 0)
        {
            Console.Error.WriteLine($"What failed, and why: {job.FailuresPath}");
        }

        Console.WriteLine($"Folder: {job.Info.Output}");
        return job.Failed == 0 ? ExitOk : ExitPartial;
    }

    /// <summary>The pools near the job's archives, for model textures; pools the job exports are not needed.</summary>
    private static TextureLibrary Textures(ExportJob job)
    {
        var library = new TextureLibrary();
        if (job.Info.Kind is ExportJobKind.Pool)
        {
            return library;
        }

        foreach (ExportJobSource source in job.Info.Sources.Where(s => !s.IsPool))
        {
            foreach (string pool in TextureLibrary.NearbyPools(source.Path))
            {
                if (!library.Contains(pool))
                {
                    string name = TextureLibrary.PoolName(pool);
                    library.AddLater(pool, name, (_, _) => SourceTextureLookup.OpenPool(pool, name));
                }
            }
        }

        return library;
    }

    private static string Line(ExportJob job, long start, int startDone)
    {
        int done = job.Done, total = job.Total;
        double seconds = (Environment.TickCount64 - start) / 1000.0;
        string left = string.Empty;
        if (done > startDone && seconds > 2)
        {
            double rate = (done - startDone) / seconds;
            left = $", about {TimeSpan.FromSeconds((total - done) / rate):h\\:mm\\:ss} left";
        }

        return $"{done:N0} of {total:N0} ({(total == 0 ? 100 : done * 100L / total)}%), {job.Failed:N0} failed, {Size(job.Written.Bytes)} written{left}";
    }

    private static string Size(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.0} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.0} MB",
        _ => $"{bytes / 1024.0:0} KB",
    };

    private static int List()
    {
        List<ExportJob> jobs = ExportJob.LoadAll(ExportJob.DefaultRoot);
        if (jobs.Count == 0)
        {
            Console.WriteLine($"No jobs in {ExportJob.DefaultRoot}.");
            return ExitOk;
        }

        foreach (ExportJob job in jobs)
        {
            string state = job.State == ExportJobState.Running && !job.IsLockedElsewhere() ? "interrupted" : job.State.ToString().ToLowerInvariant();
            Console.WriteLine($"{job.Id}  {state,-11} {job.Done,9:N0} of {job.Total,-9:N0} {job.Info.Title}");
            if (job.Info.Error is { } error)
            {
                Console.WriteLine($"{"",21}{error}");
            }
        }

        Console.WriteLine($"Jobs folder: {ExportJob.DefaultRoot}");
        return ExitOk;
    }

    private static int Resume(string id, CancellationToken cancellationToken)
    {
        List<ExportJob> jobs = ExportJob.LoadAll(ExportJob.DefaultRoot);
        IEnumerable<ExportJob> chosen = id == "all"
            ? jobs.Where(j => j.State is ExportJobState.Queued or ExportJobState.Paused or ExportJobState.Running && !j.IsLockedElsewhere())
            : [.. Find(jobs, id)];
        int result = ExitOk;
        var names = new NameStore(NameStore.DefaultDirectory).Load([]);
        foreach (ExportJob job in chosen)
        {
            if (job.State is ExportJobState.Done or ExportJobState.Cancelled)
            {
                Console.Error.WriteLine($"{job.Id} is {job.State.ToString().ToLowerInvariant()}; nothing to resume.");
                continue;
            }

            result = Math.Max(result, Run(job, names, cancellationToken));
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }
        }

        return result;
    }

    private static int Remove(string id)
    {
        foreach (ExportJob job in Find(ExportJob.LoadAll(ExportJob.DefaultRoot), id))
        {
            if (job.IsLockedElsewhere())
            {
                Console.Error.WriteLine($"{job.Id} is running in another Angel9; stop it there first.");
                return ExitError;
            }

            job.Delete();
            Console.WriteLine($"Removed {job.Id}. What it exported is still in {job.Info.Output}.");
        }

        return ExitOk;
    }

    internal static int Guard(Func<int> action)
    {
        try
        {
            return action();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException or FormatException)
        {
            Console.Error.WriteLine(ex.Message);
            return ExitError;
        }
    }

    private static IEnumerable<ExportJob> Find(List<ExportJob> jobs, string id)
    {
        ExportJob[] found = [.. jobs.Where(j => j.Id.StartsWith(id, StringComparison.OrdinalIgnoreCase))];
        if (found.Length != 1)
        {
            throw new IOException(found.Length == 0 ? $"No job's id starts with {id}." : $"{found.Length} jobs' ids start with {id}; give more of it.");
        }

        return found;
    }
}
