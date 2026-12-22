using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Styling;
using Angel9.Core.Inspection;
using Angel9.Core.IO;

namespace Angel9.App.Controls;

public enum HexCopyFormat
{
    Hex,
    Text,
    Offset,
}

/// <summary>
/// A read-only hex dump of an <see cref="IByteSource"/>. Only the visible lines are read
/// and drawn, so the size of the data does not matter. Scrolling is by line: bind a
/// scroll bar to <see cref="TopLine"/>, <see cref="MaxTopLine"/> and <see cref="VisibleLines"/>.
/// The selection runs from <see cref="SelectionAnchor"/> to <see cref="CaretOffset"/>, both
/// included, and is set with the mouse or with the arrow keys and Shift.
/// </summary>
public sealed class HexView : Control
{
    public const int BytesPerLine = HexLayout.BytesPerLine;

    /// <summary>The largest selection that can be copied, so a stray Ctrl+A cannot fill memory.</summary>
    public const int MaxCopyBytes = 1 << 20;

    public static readonly StyledProperty<IByteSource?> SourceProperty =
        AvaloniaProperty.Register<HexView, IByteSource?>(nameof(Source));

    /// <summary>
    /// Index of the first visible line. A double so a scroll bar can bind to it directly;
    /// it always holds a whole number.
    /// </summary>
    public static readonly StyledProperty<double> TopLineProperty =
        AvaloniaProperty.Register<HexView, double>(
            nameof(TopLine), defaultBindingMode: BindingMode.TwoWay, coerce: CoerceTopLine);

    public static readonly DirectProperty<HexView, double> MaxTopLineProperty =
        AvaloniaProperty.RegisterDirect<HexView, double>(nameof(MaxTopLine), view => view.MaxTopLine);

    public static readonly DirectProperty<HexView, double> VisibleLinesProperty =
        AvaloniaProperty.RegisterDirect<HexView, double>(nameof(VisibleLines), view => view.VisibleLines);

    /// <summary>The byte the caret is on. Values past the end are treated as the last byte.</summary>
    public static readonly StyledProperty<long> CaretOffsetProperty =
        AvaloniaProperty.Register<HexView, long>(nameof(CaretOffset), defaultBindingMode: BindingMode.TwoWay);

    /// <summary>Where the selection started; the other end is the caret.</summary>
    public static readonly StyledProperty<long> SelectionAnchorProperty =
        AvaloniaProperty.Register<HexView, long>(nameof(SelectionAnchor), defaultBindingMode: BindingMode.TwoWay);

    /// <summary>Start of a range drawn with a background tint, such as one entry inside a whole archive.</summary>
    public static readonly StyledProperty<long> HighlightStartProperty =
        AvaloniaProperty.Register<HexView, long>(nameof(HighlightStart));

    public static readonly StyledProperty<long> HighlightLengthProperty =
        AvaloniaProperty.Register<HexView, long>(nameof(HighlightLength));

    private const double HorizontalPadding = 12;
    private const int WheelLines = 3;

    private static readonly Typeface Monospace =
        new(new FontFamily("Cascadia Mono,Consolas,Menlo,DejaVu Sans Mono,monospace"));

    private static readonly IBrush HighlightBrush = new SolidColorBrush(Color.FromRgb(0xE8, 0xA3, 0x17), 0.22);

    private double _maxTopLine;
    private double _visibleLines = 1;
    private double _charWidth = 8;
    private double _lineHeight = 16;
    private int _offsetDigits = 8;
    private bool _dragging;

    // The bytes currently on screen.
    private byte[] _data = [];
    private int _dataLength;
    private long _dataOffset;
    private bool _dataValid;
    private string? _error;

    static HexView()
    {
        FocusableProperty.OverrideDefaultValue<HexView>(true);
        ClipToBoundsProperty.OverrideDefaultValue<HexView>(true);
        AffectsRender<HexView>(
            SourceProperty,
            TopLineProperty,
            CaretOffsetProperty,
            SelectionAnchorProperty,
            HighlightStartProperty,
            HighlightLengthProperty,
            IsFocusedProperty,
            TextElement.ForegroundProperty,
            TextElement.FontSizeProperty);
    }

    /// <summary>Raised with a message for the user, for example after copying from the keyboard.</summary>
    public event EventHandler<string>? Notice;

    public IByteSource? Source
    {
        get => GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    public double TopLine
    {
        get => GetValue(TopLineProperty);
        set => SetValue(TopLineProperty, value);
    }

    public long CaretOffset
    {
        get => GetValue(CaretOffsetProperty);
        set => SetValue(CaretOffsetProperty, value);
    }

    public long SelectionAnchor
    {
        get => GetValue(SelectionAnchorProperty);
        set => SetValue(SelectionAnchorProperty, value);
    }

    public long HighlightStart
    {
        get => GetValue(HighlightStartProperty);
        set => SetValue(HighlightStartProperty, value);
    }

    public long HighlightLength
    {
        get => GetValue(HighlightLengthProperty);
        set => SetValue(HighlightLengthProperty, value);
    }

    /// <summary>The largest useful <see cref="TopLine"/>: the last line sits at the bottom.</summary>
    public double MaxTopLine => _maxTopLine;

    /// <summary>How many whole lines fit in the control.</summary>
    public double VisibleLines => _visibleLines;

    private long Length => Source?.Length ?? 0;

    private long Caret => Clamp(CaretOffset);

    private long Anchor => Clamp(SelectionAnchor);

    /// <summary>First selected byte.</summary>
    public long SelectionStart => Math.Min(Caret, Anchor);

    /// <summary>Selected byte count; one when nothing was dragged, zero only for empty data.</summary>
    public long SelectionLength => Length == 0 ? 0 : Math.Abs(Caret - Anchor) + 1;

    /// <summary>Puts the caret on <paramref name="offset"/> and scrolls its line to the top.</summary>
    public void GoToOffset(long offset)
    {
        MoveCaret(offset, extend: false);
        TopLine = Clamp(offset) / BytesPerLine;
    }

    public void SelectAll()
    {
        SelectionAnchor = 0;
        CaretOffset = Math.Max(0, Length - 1);
    }

    /// <summary>Puts the selection on the clipboard and returns a message saying what happened.</summary>
    public async Task<string> CopyAsync(HexCopyFormat format)
    {
        if (Source is not { } source || SelectionLength == 0)
        {
            return "Nothing is selected.";
        }

        string text;
        long count = SelectionLength;
        if (format == HexCopyFormat.Offset)
        {
            text = $"0x{SelectionStart:X}";
        }
        else
        {
            if (count > MaxCopyBytes)
            {
                return $"The selection is too large to copy ({count:N0} bytes; at most {MaxCopyBytes:N0}).";
            }

            byte[] data = new byte[count];
            try
            {
                count = source.Read(SelectionStart, data);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException)
            {
                return $"Could not read the selection: {ex.Message}";
            }

            text = format == HexCopyFormat.Hex
                ? ByteFormat.ToHex(data.AsSpan(0, (int)count))
                : ByteFormat.ToText(data.AsSpan(0, (int)count));
        }

        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
        {
            return "The clipboard is not available.";
        }

        await clipboard.SetTextAsync(text);
        return format switch
        {
            HexCopyFormat.Offset => $"Copied the offset {text}.",
            HexCopyFormat.Hex => $"Copied {count:N0} bytes as hex.",
            _ => $"Copied {count:N0} bytes as text.",
        };
    }

    public override void Render(DrawingContext context)
    {
        // A transparent fill makes the whole area respond to the pointer, not just the text.
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));

        if (Source is not { } source)
        {
            return;
        }

        EnsureData(source);
        IBrush foreground = TextElement.GetForeground(this) ?? Brushes.Gray;
        double fontSize = TextElement.GetFontSize(this);

        if (_error is not null)
        {
            context.DrawText(Text($"Could not read the data: {_error}", fontSize, foreground), new Point(HorizontalPadding, 0));
            return;
        }

        Color accent = this.TryFindResource("SystemAccentColor", ActualThemeVariant, out object? found) && found is Color color
            ? color
            : Color.FromRgb(0x33, 0x88, 0xDD);
        var selectionBrush = new SolidColorBrush(accent, IsFocused ? 0.4 : 0.25);
        var caretPen = new Pen(new SolidColorBrush(accent), IsFocused ? 1.5 : 1);
        IBrush dimmed = foreground is ISolidColorBrush solid ? new SolidColorBrush(solid.Color, 0.55) : foreground;

        long selectionStart = SelectionStart;
        long selectionEnd = selectionStart + SelectionLength;
        long caret = Caret;
        Span<char> line = stackalloc char[HexLayout.LineLength(_offsetDigits)];
        for (int offset = 0, row = 0; offset < _dataLength; offset += BytesPerLine, row++)
        {
            long lineStart = _dataOffset + offset;
            int count = Math.Min(BytesPerLine, _dataLength - offset);
            double y = row * _lineHeight;

            DrawRange(context, HighlightBrush, lineStart, count, HighlightStart, HighlightStart + HighlightLength, y);
            DrawRange(context, selectionBrush, lineStart, count, selectionStart, selectionEnd, y);
            if (caret >= lineStart && caret < lineStart + count)
            {
                int index = (int)(caret - lineStart);
                context.DrawRectangle(null, caretPen, CellRect(HexLayout.HexColumn(_offsetDigits, index), 2, y));
                context.DrawRectangle(null, caretPen, CellRect(HexLayout.TextColumn(_offsetDigits, index), 1, y));
            }

            int length = FormatLine(line, lineStart, _data.AsSpan(offset, count));
            FormattedText text = Text(new string(line[..length]), fontSize, foreground);
            text.SetForegroundBrush(dimmed, 0, _offsetDigits);
            context.DrawText(text, new Point(HorizontalPadding, y));
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        UpdateMetrics();
        return new Size((HexLayout.LineLength(_offsetDigits) * _charWidth) + (2 * HorizontalPadding), 0);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == SourceProperty
            || change.Property == BoundsProperty
            || change.Property == TextElement.FontSizeProperty)
        {
            UpdateMetrics();
            UpdateScrollRange();
            _dataValid = false;
        }
        else if (change.Property == TopLineProperty)
        {
            _dataValid = false;
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        bool control = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        long caret = Caret;
        long page = (long)_visibleLines * BytesPerLine;

        if (control && e.Key is Key.C or Key.A)
        {
            if (e.Key == Key.A)
            {
                SelectAll();
            }
            else
            {
                _ = CopyAndNotifyAsync(shift ? HexCopyFormat.Text : HexCopyFormat.Hex);
            }

            e.Handled = true;
            return;
        }

        if (control && e.Key is Key.Up or Key.Down)
        {
            // Scrolls without moving the caret.
            TopLine += e.Key == Key.Up ? -1 : 1;
            e.Handled = true;
            return;
        }

        long? target = e.Key switch
        {
            Key.Left => caret - 1,
            Key.Right => caret + 1,
            Key.Up => caret - BytesPerLine,
            Key.Down => caret + BytesPerLine,
            Key.PageUp => caret - page,
            Key.PageDown => caret + page,
            Key.Home when control => 0,
            Key.End when control => Length - 1,
            Key.Home => caret - (caret % BytesPerLine),
            Key.End => caret - (caret % BytesPerLine) + BytesPerLine - 1,
            _ => null,
        };

        if (target is not { } offset || Length == 0)
        {
            base.OnKeyDown(e);
            return;
        }

        // Up and down stop at the first and last line rather than jumping to the ends.
        if (e.Key is Key.Up or Key.PageUp && offset < 0)
        {
            offset = caret % BytesPerLine;
        }
        else if (e.Key is Key.Down or Key.PageDown && offset >= Length)
        {
            long lastLine = (Length - 1) / BytesPerLine * BytesPerLine;
            offset = Math.Min(lastLine + (caret % BytesPerLine), Length - 1);
        }

        if (e.Key is Key.PageUp or Key.PageDown)
        {
            TopLine += e.Key == Key.PageUp ? -_visibleLines : _visibleLines;
        }

        MoveCaret(offset, shift);
        e.Handled = true;
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        TopLine -= e.Delta.Y * WheelLines;
        e.Handled = true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        if (Length == 0)
        {
            return;
        }

        PointerPoint point = e.GetCurrentPoint(this);
        long offset = HitTest(point.Position);
        if (point.Properties.IsLeftButtonPressed)
        {
            MoveCaret(offset, extend: e.KeyModifiers.HasFlag(KeyModifiers.Shift));
            _dragging = true;
            e.Pointer.Capture(this);
            e.Handled = true;
        }
        else if (point.Properties.IsRightButtonPressed && (offset < SelectionStart || offset >= SelectionStart + SelectionLength))
        {
            // Right-clicking outside the selection moves it, so the context menu acts on what was clicked.
            MoveCaret(offset, extend: false);
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_dragging)
        {
            return;
        }

        Point position = e.GetPosition(this);

        // Dragging past the top or bottom edge scrolls a line per movement.
        if (position.Y < 0)
        {
            TopLine -= 1;
        }
        else if (position.Y >= Bounds.Height)
        {
            TopLine += 1;
        }

        double y = Math.Clamp(position.Y, 0, Math.Max(0, Bounds.Height - 1));
        CaretOffset = HitTest(new Point(position.X, y));
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_dragging)
        {
            _dragging = false;
            e.Pointer.Capture(null);
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _dragging = false;
    }

    private static double CoerceTopLine(AvaloniaObject target, double value)
    {
        double max = ((HexView)target)._maxTopLine;
        return double.IsNaN(value) ? 0 : Math.Clamp(Math.Round(value), 0, max);
    }

    private static FormattedText Text(string text, double fontSize, IBrush foreground) =>
        new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Monospace, fontSize, foreground);

    private async Task CopyAndNotifyAsync(HexCopyFormat format) => Notice?.Invoke(this, await CopyAsync(format));

    private long Clamp(long offset) => Math.Clamp(offset, 0, Math.Max(0, Length - 1));

    /// <summary>Moves the caret, keeping the anchor if extending, and scrolls the caret into view.</summary>
    private void MoveCaret(long offset, bool extend)
    {
        offset = Clamp(offset);
        if (!extend)
        {
            SelectionAnchor = offset;
        }

        CaretOffset = offset;

        long line = offset / BytesPerLine;
        if (line < TopLine)
        {
            TopLine = line;
        }
        else if (line >= TopLine + _visibleLines)
        {
            TopLine = line - _visibleLines + 1;
        }
    }

    /// <summary>The byte under a point, clamped to the data.</summary>
    private long HitTest(Point point)
    {
        long row = (long)Math.Floor(point.Y / _lineHeight);
        int column = (int)Math.Floor((point.X - HorizontalPadding) / _charWidth);
        int index = HexLayout.ByteAtColumn(_offsetDigits, column);
        return Clamp((((long)TopLine + row) * BytesPerLine) + index);
    }

    private Rect CellRect(int column, int characters, double y) =>
        new(HorizontalPadding + (column * _charWidth) - 1, y, (characters * _charWidth) + 2, _lineHeight);

    /// <summary>Fills the part of [start, end) that falls on the line starting at <paramref name="lineStart"/>.</summary>
    private void DrawRange(DrawingContext context, IBrush brush, long lineStart, int count, long start, long end, double y)
    {
        long first = Math.Max(start, lineStart);
        long last = Math.Min(end, lineStart + count) - 1;
        if (last < first)
        {
            return;
        }

        int from = (int)(first - lineStart);
        int to = (int)(last - lineStart);
        int hexStart = HexLayout.HexColumn(_offsetDigits, from);
        int hexEnd = HexLayout.HexColumn(_offsetDigits, to) + 2;
        context.FillRectangle(brush, CellRect(hexStart, hexEnd - hexStart, y));
        context.FillRectangle(brush, CellRect(HexLayout.TextColumn(_offsetDigits, from), to - from + 1, y));
    }

    private void UpdateMetrics()
    {
        FormattedText sample = Text("0", TextElement.GetFontSize(this), Brushes.Black);
        _charWidth = sample.WidthIncludingTrailingWhitespace;
        _lineHeight = Math.Ceiling(sample.Height);

        // Enough digits for the last offset, in whole bytes, and never fewer than eight.
        long lastOffset = Math.Max(0, Length - 1);
        int digits = lastOffset == 0 ? 1 : (64 - (int)long.LeadingZeroCount(lastOffset) + 3) / 4;
        _offsetDigits = Math.Max(8, (digits + 1) / 2 * 2);
    }

    private void UpdateScrollRange()
    {
        long totalLines = (Length + BytesPerLine - 1) / BytesPerLine;
        double visible = Math.Max(1, Math.Floor(Bounds.Height / _lineHeight));
        SetAndRaise(VisibleLinesProperty, ref _visibleLines, visible);
        SetAndRaise(MaxTopLineProperty, ref _maxTopLine, Math.Max(0, totalLines - visible));
        CoerceValue(TopLineProperty);
    }

    private void EnsureData(IByteSource source)
    {
        long offset = (long)TopLine * BytesPerLine;
        if (_dataValid && _dataOffset == offset)
        {
            return;
        }

        // One extra line so a partly visible last row is filled too.
        long wanted = Math.Clamp(source.Length - offset, 0, ((long)_visibleLines + 1) * BytesPerLine);
        if (_data.Length < wanted)
        {
            _data = new byte[wanted];
        }

        try
        {
            _dataLength = source.Read(offset, _data.AsSpan(0, (int)wanted));
            _error = null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException)
        {
            _dataLength = 0;
            _error = ex.Message;
        }

        _dataOffset = offset;
        _dataValid = true;
    }

    /// <summary>Writes "OFFSET  hh hh … hh  hh … hh  ascii" and returns its length.</summary>
    private int FormatLine(Span<char> line, long offset, ReadOnlySpan<byte> bytes)
    {
        const string Digits = "0123456789ABCDEF";
        int position = 0;

        for (int shift = (_offsetDigits - 1) * 4; shift >= 0; shift -= 4)
        {
            line[position++] = Digits[(int)((offset >> shift) & 0xF)];
        }

        line[position++] = ' ';
        line[position++] = ' ';

        for (int i = 0; i < BytesPerLine; i++)
        {
            if (i < bytes.Length)
            {
                line[position++] = Digits[bytes[i] >> 4];
                line[position++] = Digits[bytes[i] & 0xF];
            }
            else
            {
                line[position++] = ' ';
                line[position++] = ' ';
            }

            line[position++] = ' ';
            if (i == (BytesPerLine / 2) - 1)
            {
                line[position++] = ' ';
            }
        }

        line[position++] = ' ';
        foreach (byte value in bytes)
        {
            line[position++] = value is >= 0x20 and < 0x7F ? (char)value : '.';
        }

        return position;
    }
}
