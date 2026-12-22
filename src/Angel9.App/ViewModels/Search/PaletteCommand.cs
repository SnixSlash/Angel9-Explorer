using System.Globalization;
using System.Text.RegularExpressions;

namespace Angel9.App.ViewModels.Search;

/// <summary>
/// Something the search palette can do rather than a place to go: switch views, turn a map
/// layer on, set the time of day, export, open settings. Found by the words of its title and
/// keywords; typing <c>&gt;</c> first lists commands only.
/// </summary>
public sealed class PaletteCommand(string title, string keywords, Func<Task> run)
{
    private readonly string _title = title;

    /// <summary>A title that changes with the state ("Hide collision on the map"); the fixed title otherwise.</summary>
    public Func<string>? DynamicTitle { get; init; }

    public string Title => DynamicTitle?.Invoke() ?? _title;

    /// <summary>More words it is found by ("layer bounds physics").</summary>
    public string Keywords { get; } = keywords;

    /// <summary>The key that does the same, shown beside it.</summary>
    public string? Shortcut { get; init; }

    /// <summary>Whether it can be done now (a model shown, a game open); it is left out otherwise.</summary>
    public Func<bool> IsAvailable { get; init; } = () => true;

    /// <summary>"on" or "off" for a switch; null otherwise.</summary>
    public Func<string?>? State { get; init; }

    public Func<Task> Run { get; } = run;

    /// <summary>How well <paramref name="words"/> match: 0 not at all, 1 every word starts a word of the title or keywords, 2 the query starts the title.</summary>
    public int Match(string query, IReadOnlyList<string> words)
    {
        if (words.Count == 0)
        {
            return 1;
        }

        string title = Title;
        string[] own = Split(title + " " + Keywords);
        foreach (string word in words)
        {
            if (!own.Any(o => o.StartsWith(word, StringComparison.OrdinalIgnoreCase)))
            {
                return 0;
            }
        }

        string trimmed = query.Trim();
        return trimmed.Length >= 2 && (title.StartsWith(trimmed, StringComparison.OrdinalIgnoreCase)
            || Keywords.Split(',').Any(k => k.Trim().StartsWith(trimmed, StringComparison.OrdinalIgnoreCase)))
            ? 2 : 1;
    }

    /// <summary>The words of a title or a query, lower case, without punctuation.</summary>
    public static string[] Split(string text) =>
        Regex.Split(text.ToLowerInvariant(), @"[^\p{L}\p{N}]+").Where(w => w.Length > 0).ToArray();

    public override string ToString() => Title;
}

/// <summary>What the window does for commands: pickers, dialogs and the overlay.</summary>
public interface IShellActions
{
    Task OpenFilesAsync();

    Task OpenFolderAsync();

    Task ExportModelAsync(bool glb);

    /// <summary>Writes the shown model as GLB, FBX or OBJ.</summary>
    Task ExportModelAsync(Formats.Export.ModelFileFormat format) => ExportModelAsync(format != Formats.Export.ModelFileFormat.Obj);

    /// <summary>Shows the export jobs.</summary>
    Task ShowJobsAsync() => Task.CompletedTask;

    /// <summary>Opens the Compare game versions window.</summary>
    Task CompareVersionsAsync() => Task.CompletedTask;

    Task ExportEntriesAsync(bool all);

    Task ShowSettingsAsync();

    void ToggleShortcuts();

    void ToggleLargerView();

    Task AddNameListsAsync();

    Task RevealFolderAsync(string path);

    void ShowGpuBenchmark();

    Task ShowAboutAsync();

    /// <summary>Shows the interface at this size (1 is as designed).</summary>
    void SetZoom(double zoom);

    /// <summary>"System", "Light" or "Dark".</summary>
    void SetTheme(string theme);
}

/// <summary>The commands of the app shell, for the search palette.</summary>
public static class ShellCommands
{
    /// <summary>The usual times of day, with the hour each starts.</summary>
    public static IReadOnlyList<(string Name, double Hours)> TimesOfDay { get; } =
    [
        ("dawn", 6), ("morning", 9), ("noon", 12), ("afternoon", 16), ("golden hour", 19), ("dusk", 21), ("night", 0),
    ];

    public static IReadOnlyList<PaletteCommand> Create(MainViewModel main, IShellActions shell)
    {
        MapViewModel map = main.Map;
        bool HasFiles() => main.HasFiles;
        bool HasGame() => map.HasGame;
        bool IsArchive() => main is { IsMapMode: false, SelectedFile.IsArchive: true };
        bool ShowsModel() => main is { IsMapMode: false, SelectedFile.ModelPreview.Model: not null };

        var commands = new List<PaletteCommand>
        {
            new("Overview of the open game", "home, start, game, summary, what is in it", () => { main.ShowHome(); return Task.CompletedTask; })
            {
                Shortcut = "Alt+Home",
                IsAvailable = HasFiles,
            },
            new("Show the files", "files, archives, browse, entries", () => { main.IsMapMode = false; return Task.CompletedTask; }) { Shortcut = "Ctrl+1" },
            new("Show the map", "map, world, 2d, placements", () => ShowMapAsync(main, threeD: false)) { Shortcut = "Ctrl+2", IsAvailable = HasGame },
            new("Map in 3D", "3d, fly, world, view", () => ShowMapAsync(main, threeD: true)) { Shortcut = "Ctrl+3", IsAvailable = HasGame },
            new("2D map", "2d, top, from above, map", () => ShowMapAsync(main, threeD: false)) { IsAvailable = HasGame },
        };

        // Each map layer, as a switch.
        void Layer(string name, string keywords, Func<bool> get, Action<bool> set, bool? threeD)
        {
            commands.Add(new PaletteCommand($"Map layer: {name}", $"layer, map, {keywords}", async () =>
            {
                set(!get());
                if (!main.IsMapMode || (threeD is { } mode && map.Is3D != mode))
                {
                    await ShowMapAsync(main, threeD ?? map.Is3D);
                }

                main.Status = $"{name} {(get() ? "shown" : "hidden")} on the map.";
            })
            {
                DynamicTitle = () => $"{(get() ? "Hide" : "Show")} {LowerFirst(name)} on the map",
                State = () => get() ? "on" : "off",
                IsAvailable = HasGame,
            });
        }

        Layer("HD entities", "hd, detailed, entities, placements, 2d", () => map.ShowDetailed, v => map.ShowDetailed = v, false);
        Layer("LOD stand-ins", "lod, placements, 2d", () => map.ShowLod, v => map.ShowLod = v, false);
        Layer("SLOD stand-ins", "slod, far, placements, 2d", () => map.ShowSlod, v => map.ShowSlod = v, false);
        Layer("Props", "props, batches, trees, placements, 2d", () => map.ShowProps, v => map.ShowProps = v, false);
        Layer("Interiors", "interiors, rooms, placements, 2d", () => map.ShowInteriors, v => map.ShowInteriors = v, false);
        Layer("Water", "water, sea, lakes, 2d", () => map.ShowWater, v => map.ShowWater = v, false);
        Layer("Map files", "map files, ymap, outlines, 2d", () => map.ShowMapFiles, v => map.ShowMapFiles = v, false);
        Layer("Collision", "collision, bounds, physics, surfaces", () => map.ShowCollision, v => map.ShowCollision = v, null);
        Layer("Navmesh", "navmesh, navigation, tiles, ai", () => map.ShowNavMesh, v => map.ShowNavMesh = v, null);
        Layer("Road paths", "paths, roads, path nodes, traffic", () => map.ShowPaths, v => map.ShowPaths = v, null);
        Layer("World models", "models, buildings, 3d", () => map.ShowWorldModels, v => map.ShowWorldModels = v, true);
        Layer("Light markers", "lights, lamps, mark, 3d", () => map.MarkLights, v => map.MarkLights = v, true);

        foreach ((string name, double hours) in TimesOfDay)
        {
            commands.Add(new PaletteCommand($"Time of day: {name} ({MapViewModel.FormatTime(hours)})", "time, sun, sky, light, hour, 3d", () => SetTimeAsync(main, hours))
            {
                IsAvailable = HasGame,
            });
        }

        commands.Add(new PaletteCommand("Fly to a start view…", "start views, districts, bookmarks, go, fly", () =>
        {
            main.IsMapMode = true;
            main.Palette.Open(">fly to");
            return Task.CompletedTask;
        })
        {
            IsAvailable = () => map.IsReady && map.StartViews.Count + map.Bookmarks.Count > 0,
        });
        for (int i = 0; i < 12; i++)
        {
            int at = i;
            commands.Add(new PaletteCommand(string.Empty, "fly to, start view, district, bookmark, go", () => FlyToViewAsync(main, at))
            {
                DynamicTitle = () => ViewAt(map, at) is { } view ? $"Fly to {view.Name}" : string.Empty,
                IsAvailable = () => map.IsReady && ViewAt(map, at) is not null,
            });
        }

        commands.AddRange(
        [
            new("Export the shown model as GLB…", "export, save, glb, gltf, model", () => shell.ExportModelAsync(glb: true)) { IsAvailable = ShowsModel },
            new("Export the shown model as OBJ…", "export, save, obj, model", () => shell.ExportModelAsync(glb: false)) { IsAvailable = ShowsModel },
            new("Export the shown model as FBX…", "export, save, fbx, autodesk, model, skeleton", () => shell.ExportModelAsync(Formats.Export.ModelFileFormat.Fbx)) { IsAvailable = ShowsModel },
            new("Export jobs", "jobs, queue, batch, export, progress, resume, pause", shell.ShowJobsAsync),
            new("Compare game versions…", "compare, diff, versions, update, patch, snapshot, changes", shell.CompareVersionsAsync),
            new("Export the selected entries…", "export, save, selection", () => shell.ExportEntriesAsync(all: false)) { Shortcut = "Ctrl+E", IsAvailable = IsArchive },
            new("Export all shown entries…", "export, save, all, filter", () => shell.ExportEntriesAsync(all: true)) { Shortcut = "Ctrl+Shift+E", IsAvailable = IsArchive },
            new("Rescan the selected archive", "rescan, scan, again, refresh, cache", main.RescanSelectedAsync) { Shortcut = "F5", IsAvailable = IsArchive },
            new("Close the selected file", "close, file, archive", () => { main.CloseSelectedFile(); return Task.CompletedTask; })
            {
                Shortcut = "Ctrl+W",
                IsAvailable = () => main is { IsMapMode: false, SelectedFile: not null },
            },
            new("Open files…", "open, files, archive, rpf, ttpf, pool", shell.OpenFilesAsync) { Shortcut = "Ctrl+O" },
            new("Open a game folder…", "open, folder, game, install", shell.OpenFolderAsync) { Shortcut = "Ctrl+Shift+O" },
            new("Larger view", "larger, bigger, model, hide list, full", () => { shell.ToggleLargerView(); return Task.CompletedTask; })
            {
                Shortcut = "Ctrl+Shift+F",
                IsAvailable = () => main is { IsMapMode: false, SelectedFile: { IsArchive: true, PreviewTabIndex: (int)PreviewTab.Model } },
            },
            new("Related panel", "related, links, panel, used by", () => { main.ShowRelated = !main.ShowRelated; return Task.CompletedTask; })
            {
                DynamicTitle = () => main.ShowRelated ? "Hide the Related panel" : "Show the Related panel",
                State = () => main.ShowRelated ? "on" : "off",
            },
            new("Settings…", "settings, options, preferences, export format, glb, obj, png, dds, layout, theme, size", shell.ShowSettingsAsync) { Shortcut = "Ctrl+," },
            new("Theme: light", "theme, light, bright, appearance, colours", () => { shell.SetTheme("Light"); return Task.CompletedTask; }),
            new("Theme: dark", "theme, dark, appearance, colours", () => { shell.SetTheme("Dark"); return Task.CompletedTask; }),
            new("Theme: follow Windows", "theme, system, windows, automatic, appearance", () => { shell.SetTheme("System"); return Task.CompletedTask; }),
            .. UiSettings.Zooms.Select(zoom => new PaletteCommand($"Interface size {zoom:P0}", "interface, size, zoom, scale, larger, smaller, bigger, text", () =>
            {
                shell.SetZoom(zoom);
                return Task.CompletedTask;
            })
            {
                Shortcut = zoom == 1 ? "Ctrl+0" : null,
            }),
            new("Keyboard shortcuts", "keys, shortcuts, help, hotkeys", () => { shell.ToggleShortcuts(); return Task.CompletedTask; }) { Shortcut = "F1" },
            new("Add name lists…", "names, hashes, lists, dictionary", shell.AddNameListsAsync),
            new("Reload the name lists", "names, reload, hashes", main.LoadNamesAsync),
            new("Open the names folder", "names, folder, lists", () => main.NamesFolder is { } folder ? shell.RevealFolderAsync(folder) : Task.CompletedTask)
            {
                IsAvailable = () => main.NamesFolder is not null,
            },
            new("Open Angel9's data folder", "data, cache, folder, app data", () => shell.RevealFolderAsync(Angel9.Core.IO.AppDataFolder.Root)),
            new("Clear the recent places", "recent, history, clear, forget", () => { main.Navigator.ClearRecent(); return Task.CompletedTask; })
            {
                IsAvailable = () => main.Navigator.Recent.Count > 0,
            },
            new("GPU benchmark…", "gpu, benchmark, performance, fps", () => { shell.ShowGpuBenchmark(); return Task.CompletedTask; }),
            new("About Angel9", "about, version, help", shell.ShowAboutAsync),
        ]);

        return commands;
    }

    /// <summary>"Props" → "props" inside a sentence, but "HD entities" and "LOD stand-ins" keep their capitals.</summary>
    public static string LowerFirst(string name) =>
        name.Length > 1 && char.IsUpper(name[0]) && !char.IsUpper(name[1]) ? char.ToLowerInvariant(name[0]) + name[1..] : name;

    /// <summary>Shows the map, in 3D (once its world is read) or from above.</summary>
    private static async Task ShowMapAsync(MainViewModel main, bool threeD)
    {
        main.IsMapMode = true;
        if (threeD)
        {
            await main.Map.EnsureLoadedAsync();
            main.Map.Is3D = main.Map.IsReady;
        }
        else
        {
            main.Map.Is3D = false;
        }
    }

    private static async Task SetTimeAsync(MainViewModel main, double hours)
    {
        main.Map.TimeOfDay = hours;
        await ShowMapAsync(main, threeD: true);
        main.Status = $"Time of day {MapViewModel.FormatTime(hours)}.";
    }

    private static Render.World.WorldViewpoint? ViewAt(MapViewModel map, int at) =>
        at < map.StartViews.Count ? map.StartViews[at]
        : at - map.StartViews.Count < map.Bookmarks.Count ? map.Bookmarks[at - map.StartViews.Count].View
        : null;

    private static async Task FlyToViewAsync(MainViewModel main, int at)
    {
        if (ViewAt(main.Map, at) is { } view)
        {
            await ShowMapAsync(main, threeD: true);
            main.Map.FlyTo(view);
        }
    }

    /// <summary>A command made from what is typed: a time of day ("time 14", "14:30") sets the 3D view's clock.</summary>
    public static PaletteCommand? FromQuery(MainViewModel main, string query)
    {
        Match time = Regex.Match(query.Trim(), @"^(?:time\s+(?:of\s+day\s+)?)?(\d{1,2})(?::(\d{2}))?$", RegexOptions.IgnoreCase);
        bool named = query.TrimStart().StartsWith("time", StringComparison.OrdinalIgnoreCase);
        if (!time.Success || (!named && !time.Groups[2].Success) || !main.Map.HasGame)
        {
            return null;
        }

        int hour = int.Parse(time.Groups[1].Value, CultureInfo.InvariantCulture);
        int minute = time.Groups[2].Success ? int.Parse(time.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
        if (hour > 24 || minute > 59 || (hour == 24 && minute > 0))
        {
            return null;
        }

        double hours = hour + (Math.Round(minute / 15.0) * 0.25);
        return new PaletteCommand($"Set the time of day to {MapViewModel.FormatTime(hours)}", "time", () => SetTimeAsync(main, hours));
    }
}
