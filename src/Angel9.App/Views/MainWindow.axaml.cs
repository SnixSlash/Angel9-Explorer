using System.ComponentModel;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Angel9.App.Controls;
using Angel9.App.ViewModels;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Formats.Export;

namespace Angel9.App.Views;

public partial class MainWindow : Window, ViewModels.Search.IShellActions
{
    public MainWindow()
    {
        InitializeComponent();
        Hex.Notice += (_, message) => ShowStatus(message);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);

        // Before the scroll viewer uses the arrows to scroll: here they move the selection.
        TextureGridScroll.AddHandler(KeyDownEvent, OnTextureGridKeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        ShortcutsOverlay.CloseRequested += (_, _) => CloseShortcuts();
        ShortcutsOverlay.AddHandler(KeyDownEvent, OnShortcutsKeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        AddHandler(TextInputEvent, OnWindowTextInput, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        _homeTimer.Tick += (_, _) => ViewModel?.Home.Refresh();
        ApplyLayout();
    }

    /// <summary>How the window was laid out last time; changed by dragging the splitters.</summary>
    private readonly UiSettings _layout = UiSettings.Load();

    /// <summary>Keeps the overview and the status bar's background work up to date.</summary>
    private readonly Avalonia.Threading.DispatcherTimer _homeTimer = new() { Interval = TimeSpan.FromSeconds(1) };

    /// <summary>The remembered split between the entry list and the preview, the sidebar, Related, the Model tab's side panel and the map's panels.</summary>
    private void ApplyLayout()
    {
        RowDefinitions rows = ContentGrid.RowDefinitions;
        rows[1].Height = new GridLength(_layout.ListShare, GridUnitType.Star);
        rows[3].Height = new GridLength(1 - _layout.ListShare, GridUnitType.Star);
        ModelColumns.ColumnDefinitions[4].Width = new GridLength(_layout.ModelSideWidth);
        FilesGrid.ColumnDefinitions[0].Width = new GridLength(_layout.SidebarWidth);
        ExpandViewButton.IsChecked = _layout.PreviewExpanded;
        MapPanel.Layout = _layout;
        ApplyRelated();
        ApplyExpanded();
        ApplyAppearance();
    }

    /// <summary>The theme (following the system's, or light or dark) and the interface size.</summary>
    private void ApplyAppearance()
    {
        if (Avalonia.Application.Current is { } app)
        {
            app.RequestedThemeVariant = _layout.Theme switch
            {
                "Light" => Avalonia.Styling.ThemeVariant.Light,
                "Dark" => Avalonia.Styling.ThemeVariant.Dark,
                _ => Avalonia.Styling.ThemeVariant.Default,
            };
        }

        double zoom = _layout.Zoom;
        ZoomHost.LayoutTransform = zoom == 1 ? null : new Avalonia.Media.ScaleTransform(zoom, zoom);
    }

    /// <summary>Shows the interface at <paramref name="zoom"/> (1 is as designed) and keeps it.</summary>
    public void SetZoom(double zoom)
    {
        _layout.Zoom = zoom;
        _layout.Save();
        ApplyAppearance();
        ShowStatus($"Interface size {_layout.Zoom:P0}.");
    }

    /// <summary>One step larger or smaller (Ctrl+= and Ctrl+-).</summary>
    public void StepZoom(int steps)
    {
        IReadOnlyList<double> zooms = UiSettings.Zooms;
        int at = Math.Max(0, zooms.ToList().FindLastIndex(z => z <= _layout.Zoom + 0.001));
        SetZoom(zooms[Math.Clamp(at + steps, 0, zooms.Count - 1)]);
    }

    /// <summary>"System", "Light" or "Dark", kept.</summary>
    public void SetTheme(string theme)
    {
        _layout.Theme = theme;
        _layout.Save();
        ApplyAppearance();
    }

    private void OnZoomInClick(object? sender, RoutedEventArgs e) => StepZoom(1);

    private void OnZoomOutClick(object? sender, RoutedEventArgs e) => StepZoom(-1);

    private void OnZoomResetClick(object? sender, RoutedEventArgs e) => SetZoom(1);

    /// <summary>Related under the sidebar's tree (and under the map's inspector), at its remembered height, or folded away.</summary>
    private void ApplyRelated()
    {
        bool on = ViewModel?.ShowRelated ?? false;

        // Not on the overview, which has its own recent places; and on the map only once something is selected.
        bool shown = on && ViewModel?.IsHomeShown != true;
        RowDefinitions rows = SidebarGrid.RowDefinitions;
        rows[1].Height = new GridLength(shown ? 4 : 0);
        rows[2].Height = new GridLength(shown ? _layout.RelatedHeight : 0);
        MapPanel.SetRelatedShown(on, ViewModel?.Related.HasSubject == true);
    }

    private void OnSidebarSplitterDragCompleted(object? sender, VectorEventArgs e)
    {
        _layout.SidebarWidth = FilesGrid.ColumnDefinitions[0].ActualWidth;
        _layout.Save();
    }

    private void OnRelatedSplitterDragCompleted(object? sender, VectorEventArgs e)
    {
        _layout.RelatedHeight = SidebarGrid.RowDefinitions[2].ActualHeight;
        ApplyRelated();
        _layout.Save();
    }

    private async void OnHomeClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { HasFiles: true } viewModel)
        {
            // Through the navigator, so Back returns to where you were.
            await viewModel.Navigator.GoAsync(ViewModels.Search.HomeTarget.Instance);
        }
    }

    private void OnSearchMenuClick(object? sender, RoutedEventArgs e) => ViewModel?.Palette.Open();

    private async void OnSettingsClick(object? sender, RoutedEventArgs e) => await ShowSettingsAsync();

    /// <summary>The settings: export formats, layout, names, and the data folder.</summary>
    public async Task ShowSettingsAsync()
    {
        if (ViewModel is { } viewModel)
        {
            await new SettingsWindow { DataContext = new SettingsViewModel(viewModel, _layout) { AppearanceChanged = ApplyAppearance } }.ShowDialog(this);
            ApplyLayout();
        }
    }

    private void OnShortcutsClick(object? sender, RoutedEventArgs e) => ToggleShortcuts();

    /// <summary>Shows the keyboard shortcuts over everything, or hides them.</summary>
    public void ToggleShortcuts()
    {
        if (ShortcutsPopup.IsOpen)
        {
            CloseShortcuts();
            return;
        }

        ShortcutsPopup.IsOpen = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(ShortcutsOverlay.FocusClose, Avalonia.Threading.DispatcherPriority.Input);
    }

    private void CloseShortcuts() => ShortcutsPopup.IsOpen = false;

    private void OnShortcutsKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Escape or Key.F1)
        {
            CloseShortcuts();
            e.Handled = true;
        }
    }

    /// <summary>? shows the shortcuts, as in many apps, unless a box is taking the text.</summary>
    private void OnWindowTextInput(object? sender, TextInputEventArgs e)
    {
        if (e.Text == "?" && e.Source is not TextBox && FocusManager?.GetFocusedElement() is not TextBox)
        {
            ToggleShortcuts();
            e.Handled = true;
        }
    }

    /// <summary>
    /// Hides the entry list so the Model tab has the whole height, or brings it back. Only while
    /// the Model tab shows: the toggle is there, and every other tab keeps the list to pick from.
    /// </summary>
    private void ApplyExpanded()
    {
        bool expanded = _layout.PreviewExpanded && ViewModel?.SelectedFile is { IsArchive: true, PreviewTabIndex: (int)PreviewTab.Model };
        EntryPane.IsVisible = !expanded;
        ContentSplitter.IsVisible = !expanded;
        RowDefinitions rows = ContentGrid.RowDefinitions;
        if (expanded)
        {
            rows[1].Height = new GridLength(0);
        }
        else if (_archiveRows is null)
        {
            rows[1].Height = new GridLength(_layout.ListShare, GridUnitType.Star);
        }
    }

    private void OnExpandViewClick(object? sender, RoutedEventArgs e)
    {
        _layout.PreviewExpanded = ExpandViewButton.IsChecked == true;
        ApplyExpanded();
        _layout.Save();
    }

    private void OnContentSplitterDragCompleted(object? sender, VectorEventArgs e)
    {
        RowDefinitions rows = ContentGrid.RowDefinitions;
        double list = rows[1].ActualHeight, preview = rows[3].ActualHeight;
        if (list + preview > 0)
        {
            _layout.ListShare = list / (list + preview);
            rows[1].Height = new GridLength(_layout.ListShare, GridUnitType.Star);
            rows[3].Height = new GridLength(1 - _layout.ListShare, GridUnitType.Star);
            _layout.Save();
        }
    }

    private void OnModelSideSplitterDragCompleted(object? sender, VectorEventArgs e)
    {
        _layout.ModelSideWidth = ModelColumns.ColumnDefinitions[4].ActualWidth;
        _layout.Save();
    }

    /// <summary>Space in the 3D view plays or pauses the clip.</summary>
    private void OnModelViewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space && ViewModel?.SelectedFile?.ModelPreview is { HasClip: true } preview)
        {
            preview.IsPlaying = !preview.IsPlaying;
            e.Handled = true;
        }
    }

    private MainViewModel? ViewModel => DataContext as MainViewModel;

    // The list's and the preview's heights while an archive is shown, kept while a pool is.
    private (GridLength List, GridLength Preview)? _archiveRows;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (ViewModel is { } viewModel)
        {
            viewModel.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(MainViewModel.SelectedFile))
                {
                    FitRowsTo(viewModel.SelectedFile);
                    WatchTextures(viewModel.SelectedFile);
                    WatchFile(viewModel.SelectedFile);
                }
                else if (args.PropertyName is nameof(MainViewModel.ShowRelated) or nameof(MainViewModel.IsHomeShown))
                {
                    ApplyRelated();
                }
            };
            viewModel.Related.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(ViewModels.Search.RelatedViewModel.HasSubject))
                {
                    ApplyRelated();
                }
            };
            viewModel.RevealRequested += OnRevealRequested;
            viewModel.Navigator.TextRevealRequested += OnTextRevealRequested;
            viewModel.LoadSearchSettings();
            viewModel.Palette.Commands = ViewModels.Search.ShellCommands.Create(viewModel, this);
            viewModel.Palette.CommandFromQuery = query => ViewModels.Search.ShellCommands.FromQuery(viewModel, query);
            MapPanel.AttachRelated(viewModel.Related);
            ApplyRelated();
            viewModel.Home.Refresh();
            _homeTimer.Start();
            HookPhysics(viewModel);
            FitRowsTo(viewModel.SelectedFile);
            WatchTextures(viewModel.SelectedFile);
            WatchFile(viewModel.SelectedFile);
        }
    }

    // The selected file, watched so its selected entry stays in view when the list changes.
    private OpenedFileViewModel? _watchedFile;

    /// <summary>
    /// The lists do not scroll to their selection by themselves: a ListBox that does so while
    /// it has not been laid out yet (an archive's list coming back after a pool, which has
    /// none) makes every row at once, which with 235,000 entries ran out of memory. Instead the
    /// selection is scrolled to here, once layout has given the list its size.
    /// </summary>
    private void WatchFile(OpenedFileViewModel? file)
    {
        if (_watchedFile is not null)
        {
            _watchedFile.PropertyChanged -= OnWatchedFileChanged;
            _watchedFile.ModelPreview.PropertyChanged -= OnWatchedModelChanged;
        }

        _watchedFile = file;
        if (file is not null)
        {
            file.PropertyChanged += OnWatchedFileChanged;
            file.ModelPreview.PropertyChanged += OnWatchedModelChanged;
            RevealWhenLaidOut(EntriesList, () => file.SelectedEntry);
        }

        FitModelColumns();
    }

    private void OnWatchedModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ModelPreviewViewModel.HasDrawables))
        {
            FitModelColumns();
        }
    }

    /// <summary>The list of drawables folds away when there is none (a clip dictionary, a collision bound), so the view gets its width.</summary>
    private void FitModelColumns()
    {
        bool drawables = _watchedFile?.ModelPreview.HasDrawables ?? true;
        ColumnDefinitions columns = ModelColumns.ColumnDefinitions;
        columns[0].Width = new GridLength(drawables ? 220 : 0);
        columns[1].Width = new GridLength(drawables ? 4 : 0);
        DrawableList.IsVisible = drawables;
    }

    private void OnWatchedFileChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(OpenedFileViewModel.PreviewTabIndex))
        {
            ApplyExpanded();
        }

        if (e.PropertyName == nameof(OpenedFileViewModel.VisibleEntries) && sender is OpenedFileViewModel file)
        {
            RevealWhenLaidOut(EntriesList, () => file.SelectedEntry);
        }
    }

    /// <summary>Scrolls <paramref name="list"/> to an item after the next layout pass, waiting a few passes for the list to get a size.</summary>
    private static void RevealWhenLaidOut(ListBox list, Func<object?> item, int tries = 5) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(
            () =>
            {
                if (!list.IsEffectivelyVisible || item() is not { } target)
                {
                    return;
                }

                if (list.Bounds.Height > 0)
                {
                    list.ScrollIntoView(target);
                }
                else if (tries > 0)
                {
                    RevealWhenLaidOut(list, item, tries - 1);
                }
            },
            Avalonia.Threading.DispatcherPriority.Background);

    /// <summary>After a jump to a model: the entry row and the drawable scroll into view once laid out.</summary>
    private void OnRevealRequested(object? sender, object item)
    {
        switch (item)
        {
            case EntryRowViewModel row:
                RevealWhenLaidOut(EntriesList, () => row);
                break;
            case DrawableRowViewModel drawable:
                RevealWhenLaidOut(DrawableList, () => drawable);
                break;
        }
    }

    /// <summary>A texture selected from a model's texture list: scroll the grid (or list) to it.</summary>
    private void OnTextureRevealRequested(object? sender, TextureRowViewModel row)
    {
        if (_watchedTextures is not { } textures)
        {
            return;
        }

        if (!textures.ShowGrid)
        {
            RevealWhenLaidOut(TextureList, () => row);
            return;
        }

        Avalonia.Threading.Dispatcher.UIThread.Post(
            () =>
            {
                if (textures.SelectedRow is { } gridRow && TextureGridScroll.Bounds.Height > 0)
                {
                    TextureGrid.ScrollIntoView(gridRow);
                }
            },
            Avalonia.Threading.DispatcherPriority.Background);
    }

    // Jumps go through the navigator, so Back returns from them.
    private async void OnUsedByClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: TextureUserRow row } && ViewModel is { } viewModel)
        {
            await viewModel.Navigator.GoAsync(new ViewModels.Search.ModelTarget(row.User.ArchivePath, row.User.EntryOffset, row.User.Drawable, row.User.Name));
        }
    }

    private async void OnModelTextureClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: ModelTextureRow row } && ViewModel is { } viewModel)
        {
            await viewModel.Navigator.GoAsync(new ViewModels.Search.PoolTextureTarget(row.AssetKey, row.Name, null));
        }
    }

    /// <summary>A string found by search: selected in the Text tab once its table shows there.</summary>
    private void OnTextRevealRequested(object? sender, ViewModels.Search.TextTarget target)
    {
        int tries = 20;
        void Select()
        {
            string text = TextPreviewBox.Text ?? string.Empty;
            int at = LineStart(text, target.Row);
            at = at >= 0 && string.CompareOrdinal(text, at, target.Text, 0, target.Text.Length) == 0 ? at : text.IndexOf(target.Text, StringComparison.Ordinal);
            if (at < 0)
            {
                if (--tries > 0)
                {
                    Avalonia.Threading.DispatcherTimer.RunOnce(Select, TimeSpan.FromMilliseconds(100));
                }

                return;
            }

            TextPreviewBox.Focus();
            TextPreviewBox.SelectionStart = at;
            TextPreviewBox.SelectionEnd = at + target.Text.Length;
            TextPreviewBox.CaretIndex = at + target.Text.Length;
        }

        Avalonia.Threading.Dispatcher.UIThread.Post(Select, Avalonia.Threading.DispatcherPriority.Background);
    }

    /// <summary>Where line <paramref name="line"/> (from 0) starts, or −1.</summary>
    private static int LineStart(string text, int line)
    {
        int at = 0;
        for (int i = 0; i < line; i++)
        {
            at = text.IndexOf('\n', at);
            if (at < 0)
            {
                return -1;
            }

            at++;
        }

        return at;
    }

    /// <summary>Where a point of the texture image falls in the decoded pixels (the image is drawn uniformly scaled and centred).</summary>
    private Avalonia.Point? TextureImagePixel(PointerEventArgs e)
    {
        if (ViewModel?.SelectedFile?.TexturePreview is not { Image: { } image } || TextureImage.Bounds.Width <= 0 || TextureImage.Bounds.Height <= 0)
        {
            return null;
        }

        Avalonia.Size size = TextureImage.Bounds.Size;
        double scale = Math.Min(size.Width / image.Width, size.Height / image.Height);
        Avalonia.Point at = e.GetPosition(TextureImage);
        return new Avalonia.Point(
            (at.X - ((size.Width - (image.Width * scale)) / 2)) / scale,
            (at.Y - ((size.Height - (image.Height * scale)) / 2)) / scale);
    }

    private void OnTextureImagePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(TextureImage).Properties.IsLeftButtonPressed
            && TextureImagePixel(e) is { } pixel
            && ViewModel?.SelectedFile?.TexturePreview is { } preview
            && preview.ShowFaceAt(pixel.X, pixel.Y))
        {
            ToolTip.SetTip(TextureImage, null);
            e.Handled = true;
        }
    }

    private void OnTextureImagePointerMoved(object? sender, PointerEventArgs e)
    {
        int face = TextureImagePixel(e) is { } pixel && ViewModel?.SelectedFile?.TexturePreview is { } preview ? preview.FaceAt(pixel.X, pixel.Y) : -1;
        string? tip = face < 0 ? null : $"{Angel9.Formats.Textures.CubeFaces.Names[face]}: click to show this face alone";
        if (!Equals(ToolTip.GetTip(TextureImage), tip))
        {
            ToolTip.SetTip(TextureImage, tip);
        }

        Cursor? cursor = face < 0 ? null : HandCursor;
        if (!ReferenceEquals(TextureImage.Cursor, cursor))
        {
            TextureImage.Cursor = cursor;
        }
    }

    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);

    // The texture view of the selected file, watched for switches between grid and list.
    private TexturePreviewViewModel? _watchedTextures;

    /// <summary>Width of one tile in the texture grid, with the gap after it.</summary>
    private const double TileStride = 128 + 6;

    private void WatchTextures(OpenedFileViewModel? file)
    {
        if (_watchedTextures is not null)
        {
            _watchedTextures.PropertyChanged -= OnTexturePreviewChanged;
            _watchedTextures.RevealRequested -= OnTextureRevealRequested;
        }

        _watchedTextures = file?.TexturePreview;
        if (_watchedTextures is not null)
        {
            _watchedTextures.PropertyChanged += OnTexturePreviewChanged;
            _watchedTextures.RevealRequested += OnTextureRevealRequested;
            FitTextureGrid();
        }

        FitTextureColumns();
    }

    private void OnTexturePreviewChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TexturePreviewViewModel.ShowGrid))
        {
            FitTextureColumns();
        }
        else if (e.PropertyName == nameof(TexturePreviewViewModel.Visible) && sender is TexturePreviewViewModel { ShowGrid: false } textures)
        {
            RevealWhenLaidOut(TextureList, () => textures.SelectedTexture);
        }
    }

    /// <summary>The grid gets most of the width, the list a narrow column.</summary>
    private void FitTextureColumns()
    {
        ColumnDefinitions columns = TextureColumns.ColumnDefinitions;
        bool grid = _watchedTextures?.ShowGrid ?? true;
        columns[0].Width = grid ? new GridLength(3, GridUnitType.Star) : new GridLength(330);
        columns[2].Width = new GridLength(2, GridUnitType.Star);
    }

    private void OnTextureGridSizeChanged(object? sender, SizeChangedEventArgs e) => FitTextureGrid();

    /// <summary>As many tiles across as fit, leaving room for the scroll bar.</summary>
    private void FitTextureGrid()
    {
        if (_watchedTextures is { } textures && TextureGridScroll.Bounds.Width > 0)
        {
            textures.Columns = Math.Max(1, (int)((TextureGridScroll.Bounds.Width - 24) / TileStride));
        }
    }

    private void OnTilePressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Border { DataContext: TextureRowViewModel row } && _watchedTextures is { } textures)
        {
            textures.SelectedTexture = row;
            TextureGridScroll.Focus();
            e.Handled = true;
        }
    }

    /// <summary>Arrows move through the grid; Page Up/Down by a screenful; Home and End to the ends.</summary>
    private void OnTextureGridKeyDown(object? sender, KeyEventArgs e)
    {
        if (_watchedTextures is not { } textures)
        {
            return;
        }

        int across = Math.Max(1, textures.Columns);
        int page = across * Math.Max(1, (int)(TextureGridScroll.Bounds.Height / 176));
        int? step = e.Key switch
        {
            Key.Left => -1,
            Key.Right => 1,
            Key.Up => -across,
            Key.Down => across,
            Key.PageUp => -page,
            Key.PageDown => page,
            Key.Home => int.MinValue / 2,
            Key.End => int.MaxValue / 2,
            _ => null,
        };
        if (step is { } by && textures.MoveSelection(by) is { } row)
        {
            TextureGrid.ScrollIntoView(row);
            e.Handled = true;
        }
    }

    /// <summary>A pool or a plain file has no entry list: its preview gets the whole height.</summary>
    private void FitRowsTo(OpenedFileViewModel? file)
    {
        RowDefinitions rows = ContentGrid.RowDefinitions;
        bool list = file?.IsArchive ?? true;
        if (!list && _archiveRows is null)
        {
            _archiveRows = (rows[1].Height, rows[3].Height);
            rows[1].Height = new GridLength(0);
            rows[2].Height = new GridLength(0);
            rows[3].Height = new GridLength(1, GridUnitType.Star);
        }
        else if (list && _archiveRows is { } saved)
        {
            rows[1].Height = saved.List;
            rows[2].Height = new GridLength(4);
            rows[3].Height = saved.Preview;
            _archiveRows = null;
        }

        ApplyExpanded();
    }

    private void ShowStatus(string message)
    {
        if (ViewModel is { } viewModel)
        {
            viewModel.Status = message;
        }
    }

    private async void OnRescanClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel)
        {
            await viewModel.RescanSelectedAsync();
        }
    }

    private async void OnSortClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: EntrySortColumn column } && ViewModel?.SelectedFile is { } file)
        {
            await file.SortByAsync(column);

            // Keep the selected entry in view after the rows move.
            if (file.SelectedEntry is { } selected && ReferenceEquals(ViewModel?.SelectedFile, file))
            {
                EntriesList.ScrollIntoView(selected);
            }
        }
    }

    private async void OnCopyHexClick(object? sender, RoutedEventArgs e) => ShowStatus(await Hex.CopyAsync(HexCopyFormat.Hex));

    private async void OnCopyTextClick(object? sender, RoutedEventArgs e) => ShowStatus(await Hex.CopyAsync(HexCopyFormat.Text));

    private async void OnCopyOffsetClick(object? sender, RoutedEventArgs e) => ShowStatus(await Hex.CopyAsync(HexCopyFormat.Offset));

    private void OnSelectAllClick(object? sender, RoutedEventArgs e) => Hex.SelectAll();

    private async void OnAddNamesClick(object? sender, RoutedEventArgs e) => await AddNameListsAsync();

    public async Task AddNameListsAsync()
    {
        IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Add name lists (one name per line, or hash tables: hash, tab, names)",
            AllowMultiple = true,
            FileTypeFilter = [new FilePickerFileType("Name lists") { Patterns = ["*.txt", "*.tsv"] }, FilePickerFileTypes.All],
        });

        if (ViewModel is { } viewModel && files.Count > 0)
        {
            await viewModel.AddNameListsAsync(files.Select(file => file.TryGetLocalPath()).OfType<string>());
        }
    }

    private async void OnHarvestNamesClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel)
        {
            await viewModel.HarvestSelectedAsync();
        }
    }

    private async void OnReloadNamesClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel)
        {
            await viewModel.LoadNamesAsync();
        }
    }

    private async void OnOpenNamesFolderClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel?.NamesFolder is { } folder)
        {
            await RevealFolderAsync(folder);
        }
    }

    /// <summary>Opens a folder in the system's file manager, making it first if needed.</summary>
    public async Task RevealFolderAsync(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            await Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowStatus($"Could not open {path}: {ex.Message}");
        }
    }

    public void ToggleLargerView()
    {
        ExpandViewButton.IsChecked = ExpandViewButton.IsChecked != true;
        OnExpandViewClick(ExpandViewButton, new RoutedEventArgs());
    }

    public void ShowGpuBenchmark() => new GpuBenchmarkWindow().Show(this);

    public async Task ShowAboutAsync() => await new AboutWindow().ShowDialog(this);

    public Task ExportEntriesAsync(bool all) => all
        ? ExportAsync([.. (ViewModel?.SelectedFile?.VisibleEntries ?? []).Select(row => row.Entry)], "There are no entries to export.")
        : ExportAsync(SelectedEntries(), "Select some entries first.");

    private async void OnExportObjClick(object? sender, RoutedEventArgs e) => await ExportModelAsync(glb: false);

    private async void OnExportGlbClick(object? sender, RoutedEventArgs e) => await ExportModelAsync(glb: true);

    public Task ExportModelAsync(bool glb) => ExportModelAsync(glb ? ModelFileFormat.Glb : ModelFileFormat.Obj);

    private async void OnExportPngClick(object? sender, RoutedEventArgs e) => await ExportTextureAsync(dds: false);

    private async void OnExportDdsClick(object? sender, RoutedEventArgs e) => await ExportTextureAsync(dds: true);

    private async Task ExportTextureAsync(bool dds)
    {
        if (ViewModel?.SelectedFile?.TexturePreview is not { SelectedTexture: { } texture } preview)
        {
            return;
        }

        string extension = dds ? "dds" : "png";
        IStorageFile? file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = dds ? "Export texture as DDS" : "Export the shown level as PNG",
            SuggestedFileName = $"{Angel9.Core.IO.SafePath.SanitizeSegment(texture.Name)}.{extension}",
            DefaultExtension = extension,
            FileTypeChoices = [new FilePickerFileType(dds ? "DDS texture" : "PNG image") { Patterns = [$"*.{extension}"] }],
            ShowOverwritePrompt = true,
        });

        if (file?.TryGetLocalPath() is { } path)
        {
            ShowStatus(await preview.ExportAsync(path, dds));
        }
    }

    private async void OnShowTextAnywayClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel?.SelectedFile is { } file)
        {
            await file.ShowTextAnywayAsync();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _homeTimer.Stop();
        base.OnClosed(e);
        ViewModel?.Dispose();
    }

    private async void OnOpenClick(object? sender, RoutedEventArgs e) => await OpenFilesAsync();

    public async Task OpenFilesAsync()
    {
        IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open archives or texture pools",
            AllowMultiple = true,
            FileTypeFilter =
            [
                new FilePickerFileType("Archives and texture pools") { Patterns = ["*.rpf", "*.ttpf"] },
                new FilePickerFileType("RPF archives") { Patterns = ["*.rpf"] },
                new FilePickerFileType("Texture pools") { Patterns = ["*.ttpf"] },
                FilePickerFileTypes.All,
            ],
        });

        ViewModel?.OpenFiles(files.Select(file => file.TryGetLocalPath()).OfType<string>());
    }

    /// <summary>The map's "Open a game folder" button: the same picker as File, then Open a game folder.</summary>
    public void OpenFolderFromMap() => OnOpenFolderClick(null, new RoutedEventArgs());

    private void OnFilesModeClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel)
        {
            viewModel.IsMapMode = false;
        }
    }

    private void OnMapModeClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel)
        {
            viewModel.IsMapMode = true;
        }
    }

    private void OnMap3DClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel)
        {
            viewModel.IsMapMode = true;
            viewModel.Map.Is3D = viewModel.Map.IsReady;
        }
    }

    private async void OnOpenFolderClick(object? sender, RoutedEventArgs e) => await OpenFolderAsync();

    public async Task OpenFolderAsync()
    {
        IReadOnlyList<IStorageFolder> folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Open a game folder: its archives and texture pools, and those in the folders below it",
            AllowMultiple = false,
        });

        if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } folder)
        {
            ViewModel?.OpenFolder(folder);
        }
    }

    private void OnRecentClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string path })
        {
            ViewModel?.OpenRecent(path);
        }
    }

    private void OnRecentMenuClick(object? sender, RoutedEventArgs e)
    {
        // Clicks on the generated items bubble up here; each item's data is its path.
        if (e.Source is MenuItem { DataContext: string path } item && !ReferenceEquals(item, RecentMenu))
        {
            ViewModel?.OpenRecent(path);
        }
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        if (ViewModel is not { } viewModel || e.DataTransfer.TryGetFiles() is not { Length: > 0 } items)
        {
            return;
        }

        string[] paths = [.. items.Select(item => item.TryGetLocalPath()).OfType<string>()];
        if (paths.Any(File.Exists))
        {
            viewModel.OpenFiles(paths.Where(File.Exists));
        }

        foreach (string folder in paths.Where(Directory.Exists))
        {
            viewModel.OpenFolder(folder);
        }

        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.F && e.KeyModifiers == KeyModifiers.Control && FindBox() is { } box)
        {
            // Ctrl+F finds in what is shown: the entries, a pool's textures, or the map's placed models.
            if (box == MapPanel.MapSearchBox)
            {
                MapPanel.FocusSearch();
            }
            else
            {
                box.Focus();
                box.SelectAll();
            }

            e.Handled = true;
        }
        else if (e.Key == Key.Escape && FocusManager?.GetFocusedElement() is TextBox { Text.Length: > 0 } filter
                 && (filter == FilterBox || filter == TextureFilterBox || filter == ClipFilterBox))
        {
            // Escape clears a filter, wherever it is.
            filter.Text = string.Empty;
            e.Handled = true;
        }
        else if (e.Key is Key.Enter or Key.Down && FilterBox.IsFocused && ViewModel?.SelectedFile is { VisibleEntries.Count: > 0 } file)
        {
            // From the filter straight into the results.
            file.SelectedEntry ??= file.VisibleEntries[0];
            EntriesList.Focus();
            e.Handled = true;
        }

        base.OnKeyDown(e);
    }

    /// <summary>The box Ctrl+F goes to: on the map its search; for a pool its texture filter; otherwise the entry filter.</summary>
    private TextBox? FindBox()
    {
        if (ViewModel is not { } viewModel)
        {
            return null;
        }

        if (viewModel.IsMapMode)
        {
            return viewModel.Map.IsReady ? MapPanel.MapSearchBox : null;
        }

        if (viewModel.SelectedFile is { IsArchive: false } && TextureFilterBox.IsEffectivelyVisible)
        {
            return TextureFilterBox;
        }

        return FilterBox.IsEffectivelyVisible ? FilterBox : TextureFilterBox.IsEffectivelyVisible ? TextureFilterBox : null;
    }

    private void OnCloseFileClick(object? sender, RoutedEventArgs e) => ViewModel?.CloseSelectedFile();

    private List<ArchiveEntry> SelectedEntries() =>
        [.. (EntriesList.SelectedItems ?? Array.Empty<object>()).OfType<EntryRowViewModel>().Select(row => row.Entry)];

    private async void OnExportSelectedClick(object? sender, RoutedEventArgs e) =>
        await ExportAsync(SelectedEntries(), "Select some entries first.");

    private async void OnExportShownClick(object? sender, RoutedEventArgs e) =>
        await ExportAsync([.. (ViewModel?.SelectedFile?.VisibleEntries ?? []).Select(row => row.Entry)], "There are no entries to export.");

    private async Task ExportAsync(List<ArchiveEntry> entries, string nothingToDo)
    {
        if (ViewModel is not { SelectedFile: { } file } viewModel)
        {
            return;
        }

        if (entries.Count == 0)
        {
            viewModel.Status = nothingToDo;
            return;
        }

        // Say what each kind becomes, so the folder holds no surprises.
        ExportOptions options = viewModel.ExportOptions;
        string what = string.Join(", ", entries
            .GroupBy(entry => EntryExporter.Describe(entry, options))
            .Select(group => $"{group.Count():N0} as {group.Key}"));
        IReadOnlyList<IStorageFolder> folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = $"Export {what} to",
            AllowMultiple = false,
        });

        if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } directory)
        {
            await file.ExportAsync(entries, directory, options);
        }
    }

    private async void OnExportAllTexturesClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { SelectedFile: { } file } viewModel)
        {
            return;
        }

        IReadOnlyList<IStorageFolder> folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = $"Export {file.TexturePreview.Textures.Count:N0} textures as {(viewModel.ExportTexturesAsPng ? "PNG" : "DDS")} to",
            AllowMultiple = false,
        });

        if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } directory)
        {
            await file.ExportTexturesAsync(directory, viewModel.ExportOptions);
        }
    }

    private void OnDdsClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel)
        {
            viewModel.ExportTexturesAsPng = false;
        }
    }

    private async void OnShowResultFolderClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel?.SelectedFile?.ResultFolder is { } folder && Directory.Exists(folder))
        {
            await Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(folder));
        }
    }

    private void OnEntryDoubleTapped(object? sender, TappedEventArgs e) => ViewModel?.SelectedFile?.ShowBestTab();

    private async void OnCopyEntryNameClick(object? sender, RoutedEventArgs e) =>
        await CopyAsync(string.Join(Environment.NewLine, SelectedEntries().Select(entry => entry.DisplayName)), "names");

    private async void OnCopyEntryOffsetClick(object? sender, RoutedEventArgs e) =>
        await CopyAsync(string.Join(Environment.NewLine, SelectedEntries().Select(entry => $"0x{entry.Offset:X}")), "offsets");

    private async Task CopyAsync(string text, string what)
    {
        if (text.Length > 0 && Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(text);
            ShowStatus($"Copied {what}.");
        }
    }

    private void OnShowBytesClick(object? sender, RoutedEventArgs e) => ShowTab(PreviewTab.Hex);

    private void OnShowDetailsClick(object? sender, RoutedEventArgs e) => ShowTab(PreviewTab.Details);

    private void ShowTab(PreviewTab tab)
    {
        if (ViewModel?.SelectedFile is { } file)
        {
            file.PreviewTabIndex = (int)tab;
        }
    }

    private void OnExitClick(object? sender, RoutedEventArgs e) => Close();

    private async void OnAboutClick(object? sender, RoutedEventArgs e) => await new AboutWindow().ShowDialog(this);

    private void OnGpuBenchmarkClick(object? sender, RoutedEventArgs e) => new GpuBenchmarkWindow().Show(this);

    private void OnStopClick(object? sender, RoutedEventArgs e) => ViewModel?.SelectedFile?.CancelBusy();

    private async void OnExtractSelectedClick(object? sender, RoutedEventArgs e) =>
        await ExtractAsync(SelectedEntries(), "Select some entries first.");

    private async void OnExtractShownClick(object? sender, RoutedEventArgs e)
    {
        List<ArchiveEntry> entries = [.. (ViewModel?.SelectedFile?.VisibleEntries ?? []).Select(row => row.Entry)];
        await ExtractAsync(entries, "There are no entries to extract.");
    }

    private async Task ExtractAsync(List<ArchiveEntry> entries, string nothingToDo)
    {
        if (ViewModel is not { SelectedFile: { } file } viewModel)
        {
            return;
        }

        if (entries.Count == 0)
        {
            viewModel.Status = nothingToDo;
            return;
        }

        IReadOnlyList<IStorageFolder> folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = $"Extract {entries.Count:N0} entries to",
            AllowMultiple = false,
        });

        if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } directory)
        {
            await file.ExtractAsync(entries, directory);
        }
    }

    private void OnGoToKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || GoToBox.Text is not { } text)
        {
            return;
        }

        text = text.Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            text = text[2..];
        }

        if (long.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out long offset) && offset >= 0)
        {
            Hex.GoToOffset(offset);
            Hex.Focus();
        }
        else if (ViewModel is { } viewModel)
        {
            viewModel.Status = $"'{GoToBox.Text}' is not a hexadecimal offset.";
        }

        e.Handled = true;
    }
}
