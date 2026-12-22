namespace Angel9.App.ViewModels;

/// <summary>A key or mouse gesture and what it does.</summary>
public sealed record Shortcut(string Keys, string What);

/// <summary>The shortcuts of one part of the app.</summary>
public sealed record ShortcutGroup(string Title, IReadOnlyList<Shortcut> Items);

/// <summary>
/// Every keyboard shortcut and mouse gesture, by where it works, for the shortcuts overlay (F1).
/// The same key does the same kind of thing everywhere: Ctrl+F finds in what is shown, Escape
/// clears or closes, Home frames the whole thing, Enter opens.
/// </summary>
public static class Shortcuts
{
    public static IReadOnlyList<ShortcutGroup> All { get; } =
    [
        new("Anywhere",
        [
            new("Ctrl+K", "Search everything, or run a command (type >)"),
            new("Alt+Left / Alt+Right", "Back and forward (also the mouse's side buttons)"),
            new("Alt+Home", "The overview of the open game"),
            new("Ctrl+1 / Ctrl+2 / Ctrl+3", "Files, the map, the map in 3D"),
            new("Ctrl+F", "Find in what is shown: entries, textures, models on the map"),
            new("Ctrl+O / Ctrl+Shift+O", "Open files, open a game folder"),
            new("Ctrl+W", "Close the selected file"),
            new("F5", "Scan the selected archive again"),
            new("Ctrl+E / Ctrl+Shift+E", "Export the selected entries, or all shown"),
            new("Ctrl+,", "Settings"),
            new("Ctrl+= / Ctrl+- / Ctrl+0", "Larger, smaller or 100% interface"),
            new("F1 or ?", "This list"),
        ]),
        new("Search (Ctrl+K)",
        [
            new("↑ ↓, Page Up / Down", "Move through the results"),
            new("Tab / Shift+Tab", "Next or previous group"),
            new("Enter", "Open; a command runs"),
            new("Escape", "Back to all groups, then close"),
            new(">", "Commands only: map layers, time of day, export, settings…"),
            new("x, y or x, y, z", "Go there on the map"),
        ]),
        new("Entry list",
        [
            new("Enter or ↓ in the filter", "Into the results"),
            new("Escape in the filter", "Clear it"),
            new("Double-click", "Show the entry in the tab that suits it"),
            new("Right-click", "Export, extract, copy names or offsets"),
        ]),
        new("Model tab",
        [
            new("Drag / right-drag / wheel", "Orbit, pan, zoom"),
            new("W A S D, Q E", "Fly (Shift is faster; the wheel sets the speed)"),
            new("F, Home or double-click", "Frame the model again"),
            new("Space", "Play or pause the clip"),
            new("Ctrl+Shift+F", "Larger view: hide the entry list"),
        ]),
        new("Map",
        [
            new("Drag / wheel", "Move, zoom about the pointer (2D)"),
            new("Home", "The whole map (2D)"),
            new("Click / double-click", "Select; fly there in 3D"),
            new("W A S D, Q E", "Fly in 3D (Shift is faster; drag looks)"),
        ]),
        new("Media tab",
        [
            new("Space", "Play or pause"),
            new("← / →", "Back or ahead 5 seconds"),
            new(", / .", "A frame back or ahead (video)"),
            new("Home", "To the start"),
        ]),
        new("Hex and textures",
        [
            new("Arrows, Page Up / Down", "Move (Shift extends the hex selection)"),
            new("Home / End", "Start or end (Ctrl for the whole data)"),
            new("Ctrl+C / Ctrl+Shift+C", "Copy as hex, or as text"),
            new("Ctrl+A", "Select everything"),
        ]),
    ];
}
