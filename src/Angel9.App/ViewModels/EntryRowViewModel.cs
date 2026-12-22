using Angel9.Core;
using Angel9.Core.Archives;

namespace Angel9.App.ViewModels;

/// <summary>One row of the entry list. Text is built on demand, so only visible rows pay for it.</summary>
public sealed class EntryRowViewModel(ArchiveEntry entry)
{
    public ArchiveEntry Entry { get; } = entry;

    public string Name => Entry.DisplayName;

    /// <summary>"Drawable", "Texture dictionary", "XML".</summary>
    public string Kind => Entry.TypeName;

    public EntryCategory Category => Entry.Category;

    public string Size => Format.Size(Entry.DecodedSize);

    public string Stored => Format.Size(Entry.StoredSize);

    public string Offset => Format.Offset(Entry.Offset);

    public string Chunks => Entry.Chunks.Length.ToString("N0");

    // Screen readers announce list items by this.
    public override string ToString() => $"{Name}, {Kind}, {Size}";
}
