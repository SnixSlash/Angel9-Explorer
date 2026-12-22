using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Angel9.App.ViewModels;

namespace Angel9.App.Views;

/// <summary>
/// The toolbar's way around: Back and Forward (also Alt+Left, Alt+Right and the mouse's side
/// buttons), the search box that opens the palette (Ctrl+K) and the Related panel's switch.
/// </summary>
public partial class NavigationBar : UserControl
{
    private TopLevel? _topLevel;

    public NavigationBar()
    {
        InitializeComponent();
    }

    private MainViewModel? ViewModel => DataContext as MainViewModel;

    private void OnSearchClick(object? sender, RoutedEventArgs e) => ViewModel?.Palette.Open();

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _topLevel = TopLevel.GetTopLevel(this);
        _topLevel?.AddHandler(PointerPressedEvent, OnWindowPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _topLevel?.RemoveHandler(PointerPressedEvent, OnWindowPointerPressed);
        _topLevel = null;
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>The mouse's back and forward buttons, anywhere in the window.</summary>
    private async void OnWindowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ViewModel?.Navigator is not { } navigator)
        {
            return;
        }

        PointerPointProperties buttons = e.GetCurrentPoint(this).Properties;
        if (buttons.IsXButton1Pressed && navigator.CanGoBack)
        {
            e.Handled = true;
            await navigator.BackAsync();
        }
        else if (buttons.IsXButton2Pressed && navigator.CanGoForward)
        {
            e.Handled = true;
            await navigator.ForwardAsync();
        }
    }
}
