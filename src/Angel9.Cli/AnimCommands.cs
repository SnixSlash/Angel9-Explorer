using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using Angel9.Core.Archives;
using Angel9.Core.IO;
using Angel9.Formats.Animation;
using Angel9.Formats.Naming;

/// <summary>
/// <c>angel9 anims</c>: the clip dictionaries of an archive (anim.rpf, story000.rpf), with their
/// clips, from the animation catalogue the app uses (built once, then cached).
/// </summary>
internal static class AnimCommands
{
    private const int ExitOk = 0;
    private const int ExitError = 1;
    private const int ExitPartial = 2;

    public static Command Build(CancellationToken cancellationToken)
    {
        var file = new Argument<FileInfo>("archive") { Description = "The archive whose clips to list (anim.rpf holds most)." };
        file.AcceptExistingOnly();
        var query = new Option<string?>("--query", "-q") { Description = "Only dictionaries (or with --clips, clips) whose name contains every word; -word excludes." };
        var clips = new Option<bool>("--clips") { Description = "List each clip with its length and how many bones it moves." };
        var json = new Option<bool>("--json") { Description = "Print the result as JSON." };
        var command = new Command(
            "anims",
            "List an archive's clip dictionaries and their clips. The first run reads every resource the scan could not name "
            + "(about 20 seconds for anim.rpf); the result is cached like the scan.")
        {
            file, query, clips, json,
        };
        command.SetAction(parseResult => Guard(() =>
        {
            using var source = new FileByteSource(parseResult.GetValue(file)!.FullName);
            var scanning = new ConsoleProgress<CarveProgress>(p => $"Scanning {(p.Length == 0 ? 100 : p.Position * 100 / p.Length)}%");
            ArchiveIndex index = ArchiveIndexer.Load(source, new ScanCache(ScanCache.DefaultDirectory), progress: scanning, cancellationToken: cancellationToken, namer: new ContentNamer()).Index;
            scanning.Clear();
            var reading = new ConsoleProgress<CatalogueProgress>(p => $"Finding clips: {p.Done:N0} of {p.Total:N0} resources");
            AnimationCatalogue catalogue = AnimationCatalogueCache.LoadOrBuild(
                source, index, new AnimationCatalogueCache(AnimationCatalogueCache.DefaultDirectory), out bool fromCache, reading, cancellationToken);
            reading.Clear();

            string[] words = (parseResult.GetValue(query) ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            bool Wanted(string text) =>
                words.All(w => w.StartsWith('-') && w.Length > 1 ? !text.Contains(w[1..], StringComparison.OrdinalIgnoreCase) : text.Contains(w, StringComparison.OrdinalIgnoreCase));
            bool listClips = parseResult.GetValue(clips);
            var dictionaries = catalogue.Dictionaries
                .Select(d => (Dictionary: d, Clips: catalogue.Clips.Skip(d.FirstClip).Take(d.ClipCount).Where(c => !listClips || Wanted($"{d.Name}/{c.Name}")).ToArray()))
                .Where(d => listClips ? d.Clips.Length > 0 : Wanted(d.Dictionary.Name))
                .ToArray();

            if (parseResult.GetValue(json))
            {
                Console.WriteLine(JsonSerializer.Serialize(
                    new
                    {
                        archive = catalogue.ArchivePath,
                        fromCache,
                        dictionaries = catalogue.Dictionaries.Count,
                        clips = catalogue.Clips.Count,
                        unreadable = catalogue.Failed,
                        shown = dictionaries.Select(d => new
                        {
                            offset = d.Dictionary.EntryOffset,
                            name = d.Dictionary.Name,
                            rig = d.Dictionary.Rig,
                            clips = d.Clips.Select(c => new { name = c.ShortName, seconds = c.Duration, bones = catalogue.BoneSets[c.BoneSet].Length }),
                        }),
                    },
                    new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
                return ExitOk;
            }

            foreach ((CatalogueDictionary dictionary, CatalogueClip[] shown) in dictionaries)
            {
                Console.WriteLine($"{dictionary.EntryOffset,-12:X10}{dictionary.ClipCount,5} clips  {dictionary.Name}{(dictionary.Rig is { } rig ? $"  [{rig}]" : string.Empty)}");
                if (listClips)
                {
                    foreach (CatalogueClip clip in shown)
                    {
                        Console.WriteLine(string.Create(CultureInfo.CurrentCulture, $"{string.Empty,17}{clip.ShortName,-40} {clip.Duration,7:0.00} s  {catalogue.BoneSets[clip.BoneSet].Length,4} bones"));
                    }
                }
            }

            Console.WriteLine();
            Console.WriteLine($"{catalogue.Dictionaries.Count:N0} clip dictionaries with {catalogue.Clips.Count:N0} clips"
                + (catalogue.Failed > 0 ? $"; {catalogue.Failed:N0} resources look like clip dictionaries but hold something else" : string.Empty)
                + (fromCache ? " (from the animation cache)." : "."));
            return ExitOk;
        }));
        return command;
    }

    private static int Guard(Func<int> action)
    {
        try
        {
            return action();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Console.Error.WriteLine(ex.Message);
            return ExitError;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("Stopped.");
            return ExitPartial;
        }
    }
}
