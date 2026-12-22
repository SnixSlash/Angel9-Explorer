using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Formats.Media;

namespace Angel9.App.ViewModels;

/// <summary>An audio archive's containers, named from its audio config and data.rpf.</summary>
public sealed partial class OpenedFileViewModel
{
    /// <summary>
    /// Labels this archive's AWC containers with the names of the sounds they hold, and gives the
    /// Media tab the stream names (in memory only: the scan cache stays as it is). Returns the
    /// index with the new labels, or null if nothing changed.
    /// </summary>
    public ArchiveIndex? ApplyAudioNames(AudioNames names)
    {
        MediaPreview.Names = names;
        if (Index is { } all)
        {
            MediaPreview.SetRadioArchive(_source, all);
        }

        if (Index is not { } index || names.Containers.Count == 0)
        {
            return null;
        }

        EntryRowViewModel? selected = SelectedEntry;
        EntryRowViewModel? reselect = null;
        EntryRowViewModel[] rows = [.. _sortedEntries];
        bool changed = false;
        for (int i = 0; i < rows.Length; i++)
        {
            ArchiveEntry entry = rows[i].Entry;
            if (entry.Kind == FileKind.Audio && names.Containers.TryGetValue(entry.Offset, out string? label) && label != entry.Label)
            {
                var row = new EntryRowViewModel(entry.Relabel(Label(label), entry.Content));
                reselect = ReferenceEquals(rows[i], selected) ? row : reselect;
                rows[i] = row;
                changed = true;
            }
        }

        if (!changed)
        {
            return null;
        }

        _sortVersion++;
        _sortedEntries = rows;
        BuildCategories(rows.Select(r => r.Entry));
        Refresh();
        if (reselect is not null && VisibleEntries.Contains(reselect))
        {
            SelectedEntry = reselect;
        }

        return index with
        {
            Entries = [.. index.Entries.Select(e => e.Kind == FileKind.Audio && names.Containers.TryGetValue(e.Offset, out string? label) ? e.Relabel(Label(label), e.Content) : e)],
        };
    }

    /// <summary>A label that also works as part of a file name.</summary>
    private static string Label(string name)
    {
        char[] invalid = [.. System.IO.Path.GetInvalidFileNameChars(), '/', '\\'];
        var builder = new System.Text.StringBuilder(name.Length);
        foreach (char c in name.Trim())
        {
            builder.Append(Array.IndexOf(invalid, c) >= 0 ? '-' : c);
        }

        return builder.Length > 120 ? builder.ToString(0, 120) : builder.ToString();
    }
}
