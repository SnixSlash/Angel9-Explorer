using System.Buffers.Binary;
using System.Text;
using Angel9.App.Controls;
using Angel9.App.ViewModels;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.IO;

namespace Angel9.Tests;

public class HexLayoutTests
{
    [Fact]
    public void Columns_match_the_drawn_line()
    {
        // "00000000  00 01 02 03 04 05 06 07  08 09 0A 0B 0C 0D 0E 0F  ................"
        Assert.Equal(10, HexLayout.HexColumn(8, 0));
        Assert.Equal(31, HexLayout.HexColumn(8, 7));
        Assert.Equal(35, HexLayout.HexColumn(8, 8));
        Assert.Equal(56, HexLayout.HexColumn(8, 15));
        Assert.Equal(60, HexLayout.TextColumn(8, 0));
        Assert.Equal(76, HexLayout.LineLength(8));
        Assert.Equal(78, HexLayout.LineLength(10));
    }

    [Theory]
    [InlineData(8)]
    [InlineData(12)]
    public void Every_byte_is_hit_in_both_areas(int digits)
    {
        for (int i = 0; i < HexLayout.BytesPerLine; i++)
        {
            Assert.Equal(i, HexLayout.ByteAtColumn(digits, HexLayout.HexColumn(digits, i)));
            Assert.Equal(i, HexLayout.ByteAtColumn(digits, HexLayout.HexColumn(digits, i) + 1));
            Assert.Equal(i, HexLayout.ByteAtColumn(digits, HexLayout.TextColumn(digits, i)));
        }
    }

    [Fact]
    public void Clicks_outside_the_bytes_land_on_the_nearest_end()
    {
        Assert.Equal(0, HexLayout.ByteAtColumn(8, -5));
        Assert.Equal(0, HexLayout.ByteAtColumn(8, 3));      // in the offset column
        Assert.Equal(15, HexLayout.ByteAtColumn(8, 59));    // gap before the text area
        Assert.Equal(15, HexLayout.ByteAtColumn(8, 500));   // past the end of the line
    }
}

public sealed class OpenedFileViewModelTests : IDisposable
{
    private static readonly byte[] Xml = Encoding.UTF8.GetBytes("<?xml version=\"1.0\"?>\n<CVehicleModelInfo>\n  <Item>adder</Item>\n</CVehicleModelInfo>\n");

    private readonly string _directory = Directory.CreateTempSubdirectory("angel9-app-tests-").FullName;
    private readonly List<OpenedFileViewModel> _opened = [];

    public void Dispose()
    {
        foreach (OpenedFileViewModel file in _opened)
        {
            file.Dispose();
        }

        Directory.Delete(_directory, recursive: true);
    }

    private ScanCache Cache => new(Path.Combine(_directory, "cache"));

    private string WriteArchive()
    {
        SyntheticArchive archive = TestData.BuildArchive(
            Xml,
            TestData.Random(700, seed: 1),
            TestData.Compressible(150_000, seed: 2),
            TestData.ResourceLike(3_000, seed: 3));
        string path = Path.Combine(_directory, "test.rpf");
        File.WriteAllBytes(path, archive.Bytes);
        return path;
    }

    private OpenedFileViewModel Open(string path, ScanCache? cache)
    {
        var source = new FileByteSource(path);
        var file = new OpenedFileViewModel(FileProbe.Probe(path, source), source, cache);
        _opened.Add(file);
        return file;
    }

    private async Task<OpenedFileViewModel> OpenScanned(ScanCache? cache = null)
    {
        OpenedFileViewModel file = Open(WriteArchive(), cache);
        await file.ScanAsync();
        return file;
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        var timeout = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < timeout, "Timed out waiting for the view model.");
            await Task.Delay(10);
        }
    }

    private static long[] Sizes(OpenedFileViewModel file) => [.. file.VisibleEntries.Select(row => row.Entry.DecodedSize)];

    [Fact]
    public async Task Starts_sorted_by_offset()
    {
        OpenedFileViewModel file = await OpenScanned();

        Assert.Equal(4, file.VisibleEntries.Count);
        Assert.Equal(file.VisibleEntries.OrderBy(row => row.Entry.Offset), file.VisibleEntries);
        Assert.Equal("Offset ↑", file.OffsetHeader);
        Assert.Equal("Size", file.SizeHeader);
    }

    [Fact]
    public async Task Clicking_a_header_sorts_and_clicking_again_reverses()
    {
        OpenedFileViewModel file = await OpenScanned();

        await file.SortByAsync(EntrySortColumn.Size);
        Assert.Equal(new long[] { Xml.Length, 700, 3_000, 150_000 }, Sizes(file));
        Assert.Equal("Size ↑", file.SizeHeader);
        Assert.Equal("Offset", file.OffsetHeader);

        await file.SortByAsync(EntrySortColumn.Size);
        Assert.Equal(new long[] { 150_000, 3_000, 700, Xml.Length }, Sizes(file));
        Assert.Equal("Size ↓", file.SizeHeader);

        await file.SortByAsync(EntrySortColumn.Kind);
        Assert.Equal(["Resource", "Text", "Unknown", "XML"], file.VisibleEntries.Select(row => row.Kind));
    }

    [Fact]
    public async Task Filtering_keeps_the_sort_order_and_the_selection()
    {
        OpenedFileViewModel file = await OpenScanned();
        await file.SortByAsync(EntrySortColumn.Size);
        await file.SortByAsync(EntrySortColumn.Size);
        file.SelectedEntry = file.VisibleEntries[1];

        file.FilterText = "size:>1kb";

        Assert.Equal(new long[] { 150_000, 3_000 }, Sizes(file));
        Assert.Equal(3_000, file.SelectedEntry?.Entry.DecodedSize);
        Assert.Equal("2 of 4 entries", file.CountText);
    }

    [Fact]
    public async Task Sorting_keeps_the_selected_entry()
    {
        OpenedFileViewModel file = await OpenScanned();
        EntryRowViewModel selected = file.VisibleEntries[2];
        file.SelectedEntry = selected;

        await file.SortByAsync(EntrySortColumn.Name);

        Assert.Same(selected, file.SelectedEntry);
    }

    [Fact]
    public async Task Second_open_uses_the_scan_cache_and_rescan_ignores_it()
    {
        ScanCache cache = Cache;
        string path = WriteArchive();
        OpenedFileViewModel first = Open(path, cache);
        await first.ScanAsync();
        Assert.DoesNotContain("scan cache", first.StatusText);

        OpenedFileViewModel second = Open(path, cache);
        await second.ScanAsync();
        Assert.Contains("from the scan cache", second.StatusText);
        Assert.Equal(4, second.VisibleEntries.Count);
        Assert.Contains(second.Details, row => row.Label == "Scanned" && row.Value.Contains("scan cache"));

        await second.ScanAsync(rescan: true);
        Assert.Contains("found by scanning", second.StatusText);
        Assert.Equal(4, second.VisibleEntries.Count);
    }

    [Fact]
    public async Task Inspector_reads_the_bytes_at_the_selection()
    {
        OpenedFileViewModel file = await OpenScanned();
        EntryRowViewModel resource = file.VisibleEntries.Single(row => row.Entry.Kind == FileKind.Resource);
        file.SelectedEntry = resource;

        // ResourceLike data holds 0x50000040 at offset 8.
        file.HexAnchor = 8;
        file.HexCaret = 8;

        Assert.Equal("Offset 0x8", file.SelectionText);
        Assert.Equal("1342177344 (0x50000040)", file.Inspector.Single(row => row.Label == "UInt32").Value);

        file.InspectBigEndian = true;
        Assert.Equal("1073741904 (0x40000050)", file.Inspector.Single(row => row.Label == "UInt32").Value);

        file.HexCaret = 23;
        Assert.Equal("0x8 to 0x17, 16 bytes", file.SelectionText);

        // A drag that ends before it started still inspects from the lower end.
        file.HexAnchor = 23;
        file.HexCaret = 8;
        Assert.Equal("0x8 to 0x17, 16 bytes", file.SelectionText);
        Assert.Equal("1073741904 (0x40000050)", file.Inspector.Single(row => row.Label == "UInt32").Value);
    }

    [Fact]
    public async Task Inspector_stops_at_the_end_of_the_data()
    {
        OpenedFileViewModel file = await OpenScanned();
        file.SelectedEntry = file.VisibleEntries.Single(row => row.Entry.DecodedSize == 700);
        byte[] payload = TestData.Random(700, seed: 1);

        file.HexAnchor = file.HexCaret = 698;

        Assert.Equal(
            BinaryPrimitives.ReadInt16LittleEndian(payload.AsSpan(698)).ToString(System.Globalization.CultureInfo.InvariantCulture),
            file.Inspector.Single(row => row.Label == "Int16").Value);
        Assert.Equal("–", file.Inspector.Single(row => row.Label == "Int32").Value);
    }

    [Fact]
    public async Task Stored_view_highlights_the_entry_and_puts_the_caret_on_it()
    {
        OpenedFileViewModel file = await OpenScanned();
        EntryRowViewModel row = file.VisibleEntries[2];
        file.SelectedEntry = row;
        Assert.Equal(0, file.HexHighlightLength);
        Assert.IsType<EntryByteSource>(file.HexSource);

        file.ShowStored = true;

        Assert.IsType<FileByteSource>(file.HexSource);
        Assert.Equal(row.Entry.Offset, file.HexHighlightStart);
        Assert.Equal(row.Entry.StoredSize, file.HexHighlightLength);
        Assert.Equal(row.Entry.Offset, file.HexCaret);
        Assert.Equal((row.Entry.Offset / 16) - 2, file.HexTopLine);

        file.ShowStored = false;
        Assert.Equal(0, file.HexHighlightLength);
        Assert.Equal(0, file.HexCaret);
    }

    [Fact]
    public async Task Filtering_does_not_reset_the_hex_position()
    {
        OpenedFileViewModel file = await OpenScanned();
        file.SelectedEntry = file.VisibleEntries[2];
        file.HexAnchor = file.HexCaret = 100;
        IByteSource? source = file.HexSource;

        file.FilterText = "size:>100";

        Assert.Same(source, file.HexSource);
        Assert.Equal(100, file.HexCaret);
    }

    [Fact]
    public async Task Text_tab_shows_text_entries()
    {
        OpenedFileViewModel file = await OpenScanned();
        file.SelectedEntry = file.VisibleEntries.Single(row => row.Entry.Kind == FileKind.Xml);

        file.PreviewTabIndex = (int)PreviewTab.Text;
        await WaitFor(() => file.PreviewText.Length > 0);

        Assert.Equal(Encoding.UTF8.GetString(Xml), file.PreviewText);
        Assert.StartsWith(file.SelectedEntry!.Name + ", UTF-8", file.PreviewCaption);
        Assert.False(file.CanShowTextAnyway);
    }

    [Fact]
    public async Task Text_tab_offers_to_show_binary_entries_anyway()
    {
        OpenedFileViewModel file = await OpenScanned();
        file.PreviewTabIndex = (int)PreviewTab.Text;
        await WaitFor(() => file.PreviewCaption == "Select an entry to see it as text.");

        // Binary data opens in the Hex tab; the Text tab offers to show it anyway.
        file.SelectedEntry = file.VisibleEntries.Single(row => row.Entry.DecodedSize == 700);
        Assert.Equal((int)PreviewTab.Hex, file.PreviewTabIndex);
        file.PreviewTabIndex = (int)PreviewTab.Text;
        await WaitFor(() => file.CanShowTextAnyway);
        Assert.Equal(string.Empty, file.PreviewText);
        Assert.EndsWith("does not look like text.", file.PreviewCaption);

        await file.ShowTextAnywayAsync();
        Assert.NotEmpty(file.PreviewText);
        Assert.False(file.CanShowTextAnyway);
        Assert.EndsWith("does not look like text", file.PreviewCaption);

        // Moving to another entry forgets the override.
        file.SelectedEntry = file.VisibleEntries.Single(row => row.Entry.Kind == FileKind.Resource);
        file.PreviewTabIndex = (int)PreviewTab.Text;
        await WaitFor(() => file.CanShowTextAnyway);
    }

    [Fact]
    public async Task Text_preview_of_a_large_entry_is_cut_short()
    {
        OpenedFileViewModel file = await OpenScanned();
        file.SelectedEntry = file.VisibleEntries.Single(row => row.Entry.DecodedSize == 150_000);
        file.PreviewTabIndex = (int)PreviewTab.Text;

        await WaitFor(() => file.PreviewText.Length > 0);

        Assert.Equal(150_000, file.PreviewText.Length); // under the limit: shown whole
        Assert.DoesNotContain("first", file.PreviewCaption);
    }

    [Fact]
    public async Task Text_tab_shows_a_plain_file_that_is_not_an_archive()
    {
        string path = Path.Combine(_directory, "notes.xml");
        File.WriteAllText(path, "<a>hello</a>");
        OpenedFileViewModel file = Open(path, cache: null);

        file.PreviewTabIndex = (int)PreviewTab.Text;
        await WaitFor(() => file.PreviewText.Length > 0);

        Assert.Equal("<a>hello</a>", file.PreviewText);
    }

    [Fact]
    public async Task Text_loaded_while_hidden_is_not_shown_for_a_later_selection()
    {
        OpenedFileViewModel file = await OpenScanned();
        file.SelectedEntry = file.VisibleEntries.Single(row => row.Entry.Kind == FileKind.Xml);
        file.PreviewTabIndex = (int)PreviewTab.Text;
        await WaitFor(() => file.PreviewText.Length > 0);

        file.PreviewTabIndex = (int)PreviewTab.Hex;
        file.SelectedEntry = file.VisibleEntries.Single(row => row.Entry.DecodedSize == 700);
        file.PreviewTabIndex = (int)PreviewTab.Text;

        await WaitFor(() => file.CanShowTextAnyway);
        Assert.Equal(string.Empty, file.PreviewText);
    }
}
