using CommunityToolkit.Mvvm.ComponentModel;
using Angel9.Core;

namespace Angel9.App.ViewModels;

/// <summary>The overview of what is open, shown after opening a game folder and by Home.</summary>
public sealed partial class MainViewModel
{
    private HomeViewModel? _home;

    /// <summary>What the open game holds, the ways in, recent places and the background work.</summary>
    public HomeViewModel Home => _home ??= new HomeViewModel(this);

    /// <summary>The overview shows in place of a file (in the Files view).</summary>
    [ObservableProperty]
    public partial bool IsHomeShown { get; set; }

    /// <summary>The folder opened last (a game folder, usually); null when only files were opened.</summary>
    [ObservableProperty]
    public partial string? OpenedFolder { get; private set; }

    /// <summary>Caches are on: false in tests that keep nothing.</summary>
    internal bool CachesOn => cache is not null;

    /// <summary>A file's tabs show: one is selected and the overview is not shown.</summary>
    public bool ShowsFile => !IsHomeShown && SelectedFile is not null;

    /// <summary>Files are open but neither a file nor the overview is shown.</summary>
    public bool ShowsNothing => !IsHomeShown && SelectedFile is null;

    /// <summary>Shows the overview (in the Files view), if anything is open; nothing in the sidebar stays selected, so any row picks again.</summary>
    public void ShowHome()
    {
        IsMapMode = false;
        if (!HasFiles)
        {
            IsHomeShown = false;
            return;
        }

        SelectedFile = null;
        SelectedNode = null;
        SelectedArchiveNode = null;
        SelectedPoolNode = null;
        IsHomeShown = true;
        Home.Refresh();
    }

    partial void OnIsHomeShownChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowsFile));
        OnPropertyChanged(nameof(ShowsNothing));
        OnPropertyChanged(nameof(WindowTitle));
    }

    /// <summary>
    /// Shows one archive's category in the Archives tab (opening and unfolding it), with the
    /// first entry selected so its tab shows. Returns false (and says why) if it cannot.
    /// </summary>
    public async Task<bool> ShowCategoryAsync(string archivePath, EntryCategory category)
    {
        IsMapMode = false;
        OpenedFileViewModel? file = FindFile(archivePath);
        if (file is null)
        {
            OpenFiles([archivePath], remember: false);
            file = FindFile(archivePath);
            if (file is null)
            {
                return false;
            }
        }

        if (file.Index is null)
        {
            Status = $"Opening {file.Name}…";
            await file.WhenScanned;
        }

        foreach (FolderNodeViewModel folder in _folders.Values)
        {
            if (file.Path.StartsWith(folder.Path + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                folder.IsExpanded = true;
            }
        }

        file.IsExpanded = true;
        if (file.Categories.FirstOrDefault(c => c.Category == category) is not { } node)
        {
            SelectedNode = file;
            Status = $"{file.Name} has no {category.DisplayName().ToLowerInvariant()}.";
            return false;
        }

        SelectedNode = node;
        if (file.SelectedEntry is null && file.VisibleEntries.Count > 0)
        {
            file.SelectedEntry = file.VisibleEntries[0];
            RevealRequested?.Invoke(this, file.SelectedEntry);
        }

        Status = $"{node.Title} of {file.Name}: {node.Count:N0}.";
        return true;
    }
}
