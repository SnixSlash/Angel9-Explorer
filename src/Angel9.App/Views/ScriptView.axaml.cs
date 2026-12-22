using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Angel9.App.ViewModels;
using Angel9.App.ViewModels.Search;

namespace Angel9.App.Views;

/// <summary>The Script tab (see <see cref="ScriptPreviewViewModel"/>).</summary>
public partial class ScriptView : UserControl
{
    public ScriptView()
    {
        InitializeComponent();
    }

    private ScriptPreviewViewModel? ViewModel => DataContext as ScriptPreviewViewModel;

    private MainViewModel? Main => TopLevel.GetTopLevel(this)?.DataContext as MainViewModel;

    private void OnGlyphClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is ScriptRowViewModel row)
        {
            ViewModel?.Toggle(row);
        }
    }

    private void OnRowDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (ViewModel?.SelectedRow is { } row)
        {
            ViewModel.Toggle(row);
        }
    }

    private void OnRowsKeyDown(object? sender, KeyEventArgs e)
    {
        if (ViewModel is not { SelectedRow: { } row } script)
        {
            return;
        }

        // Right opens, Left closes, Enter does either: as in a tree.
        if ((e.Key == Key.Right && !row.IsExpanded) || (e.Key == Key.Left && row.IsExpanded) || e.Key == Key.Enter)
        {
            script.Toggle(row);
            e.Handled = true;
        }
    }

    private async void OnShowOnMapClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel?.SelectedRow?.Position is { } at && Main is { } main)
        {
            await main.Navigator.GoAsync(new CoordinatesTarget(at.X, at.Y, null));
        }
    }

    private async void OnFlyThereClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel?.SelectedRow?.Position is { } at && Main is { } main)
        {
            await main.Navigator.GoAsync(new CoordinatesTarget(at.X, at.Y, at.Z));
        }
    }

    private async void OnFieldOpenClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not ScriptFieldRow field)
        {
            return;
        }

        if (field.Record is { } record)
        {
            ViewModel?.Reveal(record);
        }
        else if (field.Target is { } target && Main is { } main)
        {
            await main.Navigator.GoAsync(target);
        }
    }

    private void OnShowBytesClick(object? sender, RoutedEventArgs e) => ViewModel?.RequestHex();

    /// <summary>Ctrl+C in the XML copies the selected line.</summary>
    private async void OnXmlKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.C && e.KeyModifiers.HasFlag(KeyModifiers.Control) && ScriptXmlBox.SelectedItem is string line
            && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            e.Handled = true;
            await clipboard.SetTextAsync(line);
        }
    }

    private async void OnCopyXmlClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { IsData: true } script && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(script.Xml);
            if (Main is { } main)
            {
                main.Status = "Copied the XML.";
            }
        }
    }

    private async void OnExportClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { CanExport: true } script || TopLevel.GetTopLevel(this) is not { } top)
        {
            return;
        }

        bool xml = script.Tree is not null;
        IStorageFile? file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = xml ? "Save the script data as XML" : "Save the object graph as text",
            SuggestedFileName = script.ExportFileName(),
            DefaultExtension = xml ? "xml" : "txt",
            FileTypeChoices = [xml ? new FilePickerFileType("XML") { Patterns = ["*.xml"] } : new FilePickerFileType("Text") { Patterns = ["*.txt"] }],
            ShowOverwritePrompt = true,
        });
        if (file?.TryGetLocalPath() is not { } path)
        {
            return;
        }

        try
        {
            string written = await script.ExportAsync(path);
            if (Main is { } main)
            {
                main.Status = $"Saved {written}.";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (Main is { } main)
            {
                main.Status = $"Could not save: {ex.Message}";
            }
        }
    }
}
