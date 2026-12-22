using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Angel9.App.ViewModels;

/// <summary>A folder in the Archives tab, holding the open archives (and folders) inside it, as on disk.</summary>
public sealed partial class FolderNodeViewModel(string path, string name) : ObservableObject
{
    public string Path { get; } = path;

    /// <summary>The folder's own name ("pack", "story000").</summary>
    public string Name { get; } = name;

    /// <summary>Folders first, then archives, each in name order.</summary>
    public ObservableCollection<object> Children { get; } = [];

    [ObservableProperty]
    public partial bool IsExpanded { get; set; } = true;

    /// <summary>How many archives are inside, at any depth.</summary>
    public int ArchiveCount => Children.Sum(child => child switch
    {
        FolderNodeViewModel folder => folder.ArchiveCount,
        OpenedFileViewModel => 1,
        _ => 0,
    });

    public string CountText => $"{ArchiveCount:N0}";

    internal void Changed()
    {
        OnPropertyChanged(nameof(ArchiveCount));
        OnPropertyChanged(nameof(CountText));
    }

    public string AccessibleName => $"{Name} folder, {ArchiveCount:N0} archives";

    public override string ToString() => AccessibleName;
}

/// <summary>The sidebar's tabs.</summary>
public enum SidebarTab
{
    Archives,
    Pools,
}
