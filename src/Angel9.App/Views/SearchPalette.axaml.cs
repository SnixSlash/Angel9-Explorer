using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Angel9.App.ViewModels.Search;

namespace Angel9.App.Views;

/// <summary>
/// The search palette's box and results. The box keeps the keyboard: the arrows, Page keys,
/// Tab and Enter act on the results; a click on a result opens it.
/// </summary>
public partial class SearchPalette : UserControl
{
    private SearchPaletteViewModel? _watched;

    public SearchPalette()
    {
        InitializeComponent();

        // Before the box uses them: Tab would leave it, Up and Down would move its caret.
        QueryBox.AddHandler(KeyDownEvent, OnQueryKeyDown, RoutingStrategies.Tunnel);
        ResultList.AddHandler(PointerReleasedEvent, OnResultReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    private SearchPaletteViewModel? ViewModel => DataContext as SearchPaletteViewModel;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_watched is not null)
        {
            _watched.PropertyChanged -= OnViewModelChanged;
            _watched.CopyRequested -= OnCopyRequested;
        }

        _watched = ViewModel;
        if (_watched is not null)
        {
            _watched.PropertyChanged += OnViewModelChanged;
            _watched.CopyRequested += OnCopyRequested;
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        FocusBox();
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SearchPaletteViewModel.IsOpen) && _watched is { IsOpen: true })
        {
            FocusBox();
        }
        else if (e.PropertyName == nameof(SearchPaletteViewModel.SelectedRow) && _watched is { SelectedRow: { } row } palette)
        {
            // A group's first result brings its title into view too.
            int at = IndexOf(palette.Rows, row);
            ResultList.ScrollIntoView(at > 0 && palette.Rows[at - 1] is PaletteHeaderRow header ? (at == 1 ? palette.Rows[0] : header) : row);
            ResultList.ScrollIntoView(row);
        }
        else if (e.PropertyName == nameof(SearchPaletteViewModel.Rows) && _watched is { Rows.Count: > 0 } shown)
        {
            ResultList.ScrollIntoView(shown.Rows[0]);
        }
    }

    /// <summary>The box gets the keys as soon as the palette shows, with what was typed before selected.</summary>
    private void FocusBox() =>
        Dispatcher.UIThread.Post(
            () =>
            {
                QueryBox.Focus();
                QueryBox.SelectAll();
            },
            DispatcherPriority.Input);

    private async void OnQueryKeyDown(object? sender, KeyEventArgs e)
    {
        if (ViewModel is not { } palette)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Down:
                palette.Move(1);
                break;
            case Key.Up:
                palette.Move(-1);
                break;
            case Key.PageDown:
                palette.Move(10);
                break;
            case Key.PageUp:
                palette.Move(-10);
                break;
            case Key.Tab:
                palette.NextGroup(backwards: e.KeyModifiers.HasFlag(KeyModifiers.Shift));
                break;
            case Key.Enter:
                e.Handled = true;
                await palette.ActivateAsync();
                return;
            case Key.Escape:
                palette.Escape();
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    private async void OnResultReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton == MouseButton.Left
            && e.Source is Visual source
            && source.FindAncestorOfType<ListBoxItem>(includeSelf: true) is { DataContext: PaletteRow { IsSelectable: true } row }
            && ViewModel is { } palette)
        {
            palette.SelectedRow = row;
            await palette.ActivateAsync(row);
            if (palette.IsOpen)
            {
                FocusBox();
            }
        }
    }

    private static int IndexOf(IReadOnlyList<PaletteRow> rows, PaletteRow row)
    {
        for (int i = 0; i < rows.Count; i++)
        {
            if (ReferenceEquals(rows[i], row))
            {
                return i;
            }
        }

        return -1;
    }

    private async void OnCopyRequested(object? sender, string text)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(text);
        }
    }
}
