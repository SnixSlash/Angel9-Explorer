using Angel9.Core;

namespace Angel9.App.ViewModels;

/// <summary>A category under an open file in the sidebar: selecting it shows only those entries.</summary>
public sealed class CategoryNodeViewModel(OpenedFileViewModel file, EntryCategory category, int count)
{
    public OpenedFileViewModel File { get; } = file;

    public EntryCategory Category { get; } = category;

    public int Count { get; } = count;

    public string Title => Category.DisplayName();

    public string CountText => Count.ToString("N0");

    public string AccessibleName => $"{Title}, {Count:N0}";

    /// <summary>A category has nothing under it; the sidebar binds every row's expansion to this.</summary>
    public bool IsExpanded
    {
        get => false;
        set { }
    }

    public override string ToString() => AccessibleName;
}
