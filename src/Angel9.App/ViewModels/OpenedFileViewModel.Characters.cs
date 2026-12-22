using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Formats.Characters;

namespace Angel9.App.ViewModels;

/// <summary>An archive's characters: its wardrobes named after them, under Characters, shown put together in the Model tab.</summary>
public sealed partial class OpenedFileViewModel
{
    /// <summary>Finishes when the archive's wardrobes have been read and named (or there were none to read).</summary>
    public Task CharactersFound { get; private set; } = Task.CompletedTask;

    /// <summary>Reads the wardrobes of an archive that has characters' parts, in the background, then names them.</summary>
    private void FindCharacters(ArchiveIndex index)
    {
        if (_disposed || !WardrobeCatalogue.HasCharacterParts(index))
        {
            return;
        }

        CharactersFound = NameCharactersAsync(index);
    }

    private async Task NameCharactersAsync(ArchiveIndex index)
    {
        WardrobeCatalogue catalogue;
        try
        {
            // Cached on disk with the scan; a file opened without the scan cache (tests) reads them each time.
            catalogue = await WardrobeCatalogue.For(_source, index, _cache is null ? null : new WardrobeCatalogueCache(WardrobeCatalogueCache.DefaultDirectory));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException)
        {
            return;
        }

        if (!_disposed && ReferenceEquals(Index, index))
        {
            ApplyWardrobes(catalogue);
        }
    }

    /// <summary>
    /// Names and types this archive's wardrobes after their characters (in memory only: the scan
    /// cannot tell them from other metadata, and the scan cache stays as it is).
    /// </summary>
    public void ApplyWardrobes(WardrobeCatalogue catalogue)
    {
        if (Index is null || catalogue.Characters.Count == 0)
        {
            return;
        }

        var names = catalogue.Characters.ToDictionary(c => c.EntryOffset, c => c.Name);
        EntryRowViewModel? selected = SelectedEntry;
        EntryRowViewModel? reselect = null;
        EntryRowViewModel[] rows = [.. _sortedEntries];
        bool changed = false;
        for (int i = 0; i < rows.Length; i++)
        {
            ArchiveEntry entry = rows[i].Entry;
            if (entry.Content == ContentKind.Metadata && names.TryGetValue(entry.Offset, out string? name))
            {
                var row = new EntryRowViewModel(entry.Relabel(name, ContentKind.Wardrobe));
                reselect = ReferenceEquals(rows[i], selected) ? row : reselect;
                rows[i] = row;
                changed = true;
            }
        }

        if (!changed)
        {
            return;
        }

        _sortVersion++;
        _sortedEntries = rows;
        BuildCategories(rows.Select(r => r.Entry));
        Refresh();
        if (reselect is not null && VisibleEntries.Contains(reselect))
        {
            SelectedEntry = reselect;
        }
    }
}
