using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.Naming;
using Angel9.Formats.Scripts;

namespace Angel9.App.ViewModels;

/// <summary>
/// A script archive's contents: its script-data trees and object graph typed and named, and its
/// protected files (the compiled scripts, encrypted by the game) listed under Scripts, shown in the Script tab.
/// </summary>
public sealed partial class OpenedFileViewModel
{
    private bool _scriptStale = true;
    private (NameDictionary Under, NameDictionary Names)? _scriptNames;

    /// <summary>What this script archive holds, once read (empty for other archives).</summary>
    public ScriptCatalogue Scripts { get; private set; } = ScriptCatalogue.Empty;

    /// <summary>Finishes when the archive's scripts have been found (or there were none to find).</summary>
    public Task ScriptsFound { get; private set; } = Task.CompletedTask;

    /// <summary>Finishes when the Script tab has loaded what the selection holds.</summary>
    public Task ScriptLoading { get; private set; } = Task.CompletedTask;

    public ScriptPreviewViewModel ScriptPreview => field ??= CreateScriptPreview();

    private ScriptPreviewViewModel CreateScriptPreview()
    {
        var preview = new ScriptPreviewViewModel();
        preview.HexRequested += () => PreviewTabIndex = (int)PreviewTab.Hex;
        return preview;
    }

    /// <summary>Reads a script archive's layout and trees in the background, then lists them.</summary>
    private void FindScripts(ArchiveIndex index)
    {
        if (_disposed || !ScriptCatalogue.IsScriptArchive(Path))
        {
            return;
        }

        ScriptsFound = FindScriptsAsync(index);
    }

    private async Task FindScriptsAsync(ArchiveIndex index)
    {
        ScriptCatalogue catalogue;
        try
        {
            NameDictionary names = ScriptNamesFor(Names);
            catalogue = await Task.Run(() => ScriptCatalogue.For(_source, index, names));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException)
        {
            return;
        }

        if (!_disposed && ReferenceEquals(Index, index))
        {
            ApplyScripts(catalogue);
        }
    }

    /// <summary>
    /// Types and names the script entries, and adds the protected files as entries of their own
    /// (in memory only: the scan cannot find them, and the scan cache stays as it is).
    /// </summary>
    public void ApplyScripts(ScriptCatalogue catalogue)
    {
        if (Index is null || catalogue.IsEmpty)
        {
            return;
        }

        Scripts = catalogue;
        var data = catalogue.DataEntries.ToHashSet();
        var graphs = catalogue.GraphEntries.ToHashSet();
        EntryRowViewModel? selected = SelectedEntry;
        EntryRowViewModel? reselect = null;
        var rows = new List<EntryRowViewModel>(_sortedEntries.Length + catalogue.ProtectedEntries.Count);
        foreach (EntryRowViewModel row in _sortedEntries)
        {
            ArchiveEntry entry = row.Entry;
            EntryRowViewModel shown = row;
            if (entry.Content != ContentKind.ScriptData && data.Contains(entry.Offset))
            {
                shown = new EntryRowViewModel(entry.Relabel(catalogue.LabelOf(entry.Offset), ContentKind.ScriptData));
            }
            else if (entry.Content != ContentKind.ScriptObjectGraph && graphs.Contains(entry.Offset))
            {
                shown = new EntryRowViewModel(entry.Relabel(catalogue.LabelOf(entry.Offset), ContentKind.ScriptObjectGraph));
            }

            reselect = ReferenceEquals(row, selected) ? shown : reselect;
            rows.Add(shown);
        }

        if (!rows.Any(r => r.Entry.Content == ContentKind.ProtectedScript))
        {
            rows.AddRange(catalogue.ProtectedEntries.Select(e => new EntryRowViewModel(e)));
        }

        _sortVersion++;
        _sortedEntries = [.. rows];
        BuildCategories(rows.Select(r => r.Entry));
        Refresh();
        if (reselect is not null && VisibleEntries.Contains(reselect))
        {
            SelectedEntry = reselect;
        }

        _ = SortAsync();
    }

    /// <summary>The name lists with the words script data uses for its tags and attributes on top (made once per name list).</summary>
    private NameDictionary ScriptNamesFor(NameDictionary under)
    {
        if (_scriptNames is not { } known || !ReferenceEquals(known.Under, under))
        {
            var names = new NameDictionary(under);
            ScriptNames.AddTo(names);
            _scriptNames = known = (under, names);
        }

        return known.Names;
    }

    /// <summary>Fills the Script tab with the selected script entry.</summary>
    private async Task LoadScriptAsync()
    {
        if (!_scriptStale || _disposed)
        {
            return;
        }

        _scriptStale = false;
        if (SelectedEntry?.Entry is not { Category: EntryCategory.Scripts } entry)
        {
            ScriptPreview.ShowMessage(ScriptCatalogue.IsScriptArchive(Path)
                ? "Select an entry under Scripts: a script-data tree, the object graph, or a protected file."
                : "The Script tab shows the entries of script.rpf and the packs' *_script.rpf, under Scripts.");
            return;
        }

        ProtectedFile? file = Scripts.Layout.ProtectedFiles.FirstOrDefault(p => p.Offset == entry.Offset);
        await ScriptPreview.ShowAsync(_source, Path, entry, ScriptNamesFor(Names), file, Scripts.Layout.Archives.Count);
    }
}
