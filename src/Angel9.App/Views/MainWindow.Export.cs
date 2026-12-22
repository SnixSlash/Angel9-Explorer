using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Angel9.App.Controls;
using Angel9.App.ViewModels;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Formats.Export;
using Angel9.Formats.Export.Jobs;
using Angel9.Formats.Textures;

namespace Angel9.App.Views;

/// <summary>Exporting a model as FBX, queueing batch exports, the Jobs panel and comparing game versions.</summary>
public partial class MainWindow
{
    private CompareWindow? _compare;

    /// <summary>Writes the model shown in the Model tab as GLB, FBX (both with the skeleton and the clip playing) or OBJ.</summary>
    public async Task ExportModelAsync(ModelFileFormat format)
    {
        if (ViewModel?.SelectedFile?.ModelPreview is not { Model: { } model } preview)
        {
            ShowStatus("Show a model in the Model tab first; Export writes the one shown.");
            return;
        }

        (string extension, string title, string type) = format switch
        {
            ModelFileFormat.Fbx => ("fbx", "Export model as FBX (binary 7.4, textures inside)", "FBX binary"),
            ModelFileFormat.Obj => ("obj", "Export model as OBJ (with MTL and PNG files)", "Wavefront OBJ"),
            _ => ("glb", "Export model as GLB (glTF, textures inside)", "glTF binary"),
        };
        IStorageFile? file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = $"{Angel9.Core.IO.SafePath.SanitizeSegment(Angel9.Formats.Models.DrawableInfo.Shorten(model.Name))}_lod{preview.SelectedLod}.{extension}",
            DefaultExtension = extension,
            FileTypeChoices = [new FilePickerFileType(type) { Patterns = [$"*.{extension}"] }],
            ShowOverwritePrompt = true,
        });

        if (file?.TryGetLocalPath() is { } path)
        {
            ShowStatus(await preview.ExportAsync(path, format));
        }
    }

    private async void OnExportFbxClick(object? sender, RoutedEventArgs e) => await ExportModelAsync(ModelFileFormat.Fbx);

    /// <summary>Shows the Jobs panel (the status bar's Jobs flyout).</summary>
    public Task ShowJobsAsync()
    {
        if (ViewModel is { } viewModel)
        {
            _ = viewModel.Jobs; // made on first use; interrupted jobs carry on
            JobsButton.Flyout?.ShowAt(JobsButton);
        }

        return Task.CompletedTask;
    }

    private async void OnShowJobsClick(object? sender, RoutedEventArgs e) => await ShowJobsAsync();

    /// <summary>Opens the Compare window (one at a time).</summary>
    public Task CompareVersionsAsync()
    {
        if (_compare is { } open)
        {
            open.Activate();
            return Task.CompletedTask;
        }

        _compare = new CompareWindow { DataContext = new CompareViewModel(ViewModel) };
        _compare.Closed += (_, _) => _compare = null;
        _compare.Show(this);
        return Task.CompletedTask;
    }

    private async void OnCompareVersionsClick(object? sender, RoutedEventArgs e) => await CompareVersionsAsync();

    private async Task<string?> PickOutputAsync(string title)
    {
        IReadOnlyList<IStorageFolder> folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title });
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }

    private ExportJobSettings Settings(string output) =>
        new(output, ViewModel?.ExportModelFormat ?? ModelFileFormat.Glb, ViewModel?.ExportTexturesAsPng == false ? TextureFileFormat.Dds : TextureFileFormat.Png);

    /// <summary>Plans a job in the background, adds it to the queue and shows the Jobs panel.</summary>
    private async Task QueueAsync(Func<ExportJob> plan, string what)
    {
        if (ViewModel is not { } viewModel)
        {
            return;
        }

        ShowStatus($"Queueing {what}…");
        try
        {
            ExportJob job = await Task.Run(plan);
            viewModel.Jobs.Add(job);
            ShowStatus($"Queued {what}: {job.Total:N0} items. The Jobs panel shows how far it is.");
            await ShowJobsAsync();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            ShowStatus($"Could not queue {what}: {ex.Message}");
        }
    }

    /// <summary>The whole archive, or what its filter shows, as a job: a folder per kind of content.</summary>
    private async void OnQueueArchiveClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel?.SelectedFile is not { IsArchive: true, Index: { } index } file)
        {
            ShowStatus("Select an archive first.");
            return;
        }

        List<ArchiveEntry> entries = [.. file.VisibleEntries.Select(row => row.Entry)];
        bool all = entries.Count == index.Entries.Count;
        string name = Path.GetFileName(file.Path);
        string what = all ? name : $"{entries.Count:N0} entries of {name}";
        if (entries.Count == 0 || await PickOutputAsync($"Export {what} into") is not { } output)
        {
            return;
        }

        string path = file.Path;
        await QueueAsync(() => ExportJobPlanner.Archive(ExportJob.DefaultRoot, path, entries, Settings(output), all ? null : what), what);
    }

    /// <summary>The selected dictionary, each model or texture as an item of its own.</summary>
    private async void OnQueueDictionaryClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel?.SelectedFile is not { IsArchive: true, Index: { } index } file || file.SelectedEntry?.Entry is not { } entry)
        {
            ShowStatus("Select a dictionary (a drawable or texture dictionary) in an archive first.");
            return;
        }

        if (entry.Category is not (EntryCategory.Models or EntryCategory.Characters or EntryCategory.Textures))
        {
            ShowStatus($"{entry.DisplayName} is not a model or texture dictionary; Export selected… writes it as it is.");
            return;
        }

        if (await PickOutputAsync($"Export the parts of {entry.DisplayName} into") is not { } output)
        {
            return;
        }

        string path = file.Path;
        Angel9.Core.Naming.NameDictionary names = ViewModel.Names;
        await QueueAsync(
            () =>
            {
                using var source = new Angel9.Core.IO.FileByteSource(path);
                return ExportJobPlanner.Dictionary(ExportJob.DefaultRoot, source, path, index, entry, Settings(output), names);
            },
            entry.DisplayName);
    }

    /// <summary>The selected texture pool, every texture (or those the Textures tab's filter shows).</summary>
    private async void OnQueuePoolClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel?.SelectedFile is not { } file || file.TexturePreview.Source is not TexturePool
            || !file.Path.EndsWith(".ttpf", StringComparison.OrdinalIgnoreCase) || file.TexturePreview.Visible.Count == 0)
        {
            ShowStatus("Select a texture pool (in the Texture pools tab of the sidebar) first.");
            return;
        }

        string name = TextureLibrary.PoolName(file.Path);
        if (await PickOutputAsync($"Export the textures of {name} into") is not { } output)
        {
            return;
        }

        TextureInfo[] textures = [.. file.TexturePreview.Visible.Select(row => row.Info)];
        var shown = file.TexturePreview.Visible.ToDictionary(row => row.Info.Index, row => row.Name);
        string path = file.Path;
        await QueueAsync(() => ExportJobPlanner.Pool(ExportJob.DefaultRoot, path, textures, Settings(output), t => shown.GetValueOrDefault(t.Index, t.Name), name), name);
    }

    /// <summary>The models placed in an area of the map, from what the 2D map shows or around the selection.</summary>
    private async void OnExportAreaClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } viewModel || viewModel.Map.World is not { } world || !viewModel.Map.IsReady)
        {
            ShowStatus("Open the Map of a game folder first (Ctrl+2); the area is taken from it.");
            return;
        }

        (float, float, float, float) shown = (-500, -500, 500, 500);
        if (MapPanel.FindControl<MapCanvas>("Map2D") is { } canvas && canvas.Bounds.Width > 0)
        {
            Vector2 a = canvas.ToWorld(new Point(0, 0)), b = canvas.ToWorld(new Point(canvas.Bounds.Width, canvas.Bounds.Height));
            shown = (a.X, a.Y, b.X, b.Y);
        }

        Vector2? selection = viewModel.Map.SelectionPoint;
        string output = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Angel9 exports", $"area-{DateTime.Now:yyyyMMdd-HHmm}");
        var area = new ExportAreaViewModel(world, shown, selection, viewModel.ExportModelFormat, output);
        var dialog = new ExportAreaWindow { DataContext = area };
        if (await dialog.ShowDialog<bool>(this) && area.Area is not null)
        {
            try
            {
                ShowStatus("Queueing the map area…");
                ExportJob job = await area.PlanAsync(ExportJob.DefaultRoot, viewModel.Names);
                viewModel.Jobs.Add(job);
                ShowStatus($"Queued the map area: {job.Total:N0} models; placements.csv is in {job.Info.Output}.");
                await ShowJobsAsync();
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                ShowStatus($"Could not queue the area: {ex.Message}");
            }
        }
    }
}
