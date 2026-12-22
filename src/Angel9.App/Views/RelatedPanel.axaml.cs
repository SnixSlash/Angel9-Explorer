using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Angel9.App.ViewModels.Search;

namespace Angel9.App.Views;

/// <summary>
/// The Related panel. While it shows, it looks a few times a second at what is selected (a
/// cheap comparison) and lists what is related when that changes.
/// </summary>
public partial class RelatedPanel : UserControl
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(300) };

    public RelatedPanel()
    {
        InitializeComponent();
        // Two panels share the view model (under the sidebar and under the map's inspector): only the one in sight looks.
        _timer.Tick += (_, _) =>
        {
            if (IsEffectivelyVisible)
            {
                (DataContext as RelatedViewModel)?.Refresh();
            }
        };
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty)
        {
            Follow();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Follow();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _timer.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    private void Follow()
    {
        if (IsVisible && VisualRoot is not null)
        {
            (DataContext as RelatedViewModel)?.Refresh();
            _timer.Start();
        }
        else
        {
            _timer.Stop();
        }
    }

    private async void OnLinkClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: RelatedLink link } && DataContext is RelatedViewModel related)
        {
            await related.OpenAsync(link);
        }
    }
}
