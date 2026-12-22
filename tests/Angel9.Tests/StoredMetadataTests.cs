using System.Numerics;
using Angel9.Core.Archives;
using Angel9.Core.IO;
using Angel9.Core.Naming;
using Angel9.Formats.Metadata;
using Angel9.Formats.Naming;
using Angel9.Formats.Resources;

namespace Angel9.Tests;

/// <summary>Metadata resources with parts stored uncompressed, as real map resources have them, decode in full.</summary>
public sealed class StoredMetadataTests
{
    private static readonly MapBatch Rocks = new("rock", [(new Vector3(3, 4, 5), 0, Vector3.One), (new Vector3(6, 4, 5), 1, Vector3.One)]);

    [Fact]
    public void A_graphics_part_stored_after_the_system_part_is_decoded()
    {
        (byte[] system, byte[] graphics) = MapTestData.MapFile("a", null, [], batches: [Rocks]);
        (MemoryByteSource source, ArchiveIndex index) = Open(MapTestData.Archive([(system, graphics)], storeGraphics: true));
        ArchiveEntry entry = index.Entries[0];

        // Put together from zlib streams alone, the instance block is missing.
        Assert.Throws<InvalidDataException>(() => MetadataDecoder.TryDecode(ResourceAssembler.Assemble(source, index, entry), NameDictionary.Empty));

        ResourceData resource = MetaResource.Assemble(source, index, entry);
        DecodedMetadata decoded = MetadataDecoder.TryDecode(resource, NameDictionary.Empty)!;

        Assert.Equal(graphics, resource.Graphics.ToArray()[..graphics.Length]);
        string notes = string.Join(" ", decoded.Notes);
        Assert.Contains("graphics part is stored without compression", notes);
        Assert.DoesNotContain("graphics blocks follow as zlib streams", notes);
        Assert.StartsWith("Metadata resource", decoded.Description);
    }

    [Fact]
    public void A_system_block_stored_in_the_gap_and_the_graphics_after_it_are_decoded()
    {
        (byte[] system, byte[] graphics) = MapTestData.MapFile("a", null, [new MapEntity("x", Vector3.One, Quaternion.Identity)], batches: [Rocks]);
        (MemoryByteSource source, ArchiveIndex index) = Open(MapTestData.Archive([(system, graphics)], storeSystemFrom: 0x100));
        ArchiveEntry entry = index.Entries[0];
        Assert.Throws<InvalidDataException>(() => MetadataDecoder.TryDecode(ResourceAssembler.Assemble(source, index, entry), NameDictionary.Empty));

        var reader = new ResourceReader(source);
        (ResourceData resource, MetaStorage storage) = MetaResource.Assemble(reader, index, entry);
        DecodedMetadata decoded = MetadataDecoder.TryDecode(resource, NameDictionary.Empty)!;

        Assert.Equal(MetaStorage.SystemBlockStored | MetaStorage.GraphicsAfterGap, storage);
        Assert.Equal(graphics, resource.Graphics.ToArray());
        string notes = string.Join(" ", decoded.Notes);
        Assert.Contains("A system block is stored uncompressed", notes);
        Assert.Contains("graphics part was taken from the 1 zlib stream", notes);
        Assert.DoesNotContain("The system part ends after", notes);
        Assert.DoesNotContain("graphics blocks follow as zlib streams", notes);
    }

    [Fact]
    public void Resources_stored_as_zlib_streams_alone_are_unchanged()
    {
        (byte[] system, byte[] graphics) = MapTestData.MapFile("a", null, [], batches: [Rocks]);
        (MemoryByteSource source, ArchiveIndex index) = Open(MapTestData.Archive([(system, graphics)]));

        (ResourceData resource, MetaStorage storage) = MetaResource.Assemble(new ResourceReader(source), index, index.Entries[0]);

        Assert.Equal(MetaStorage.Zlib, storage);
        Assert.Equal(system, resource.System.ToArray());
        Assert.Equal(graphics, resource.Graphics.ToArray());
        Assert.Empty(resource.Notes);
    }

    [Fact]
    public void When_another_resource_follows_the_gap_what_there_is_is_kept()
    {
        // The second system block is stored, but the next zlib stream starts another resource.
        (byte[] first, _) = MapTestData.MapFile("a", null, [new MapEntity("x", Vector3.One, Quaternion.Identity)]);
        (byte[] second, _) = MapTestData.MapFile("b", null, []);
        byte[] firstOnly = [.. first];
        firstOnly[0x69] = 1; // claims a graphics part that is not there
        (MemoryByteSource source, ArchiveIndex index) = Open(MapTestData.Archive([(firstOnly, []), (second, [])], storeSystemFrom: 0x100));

        (ResourceData resource, MetaStorage storage) = MetaResource.Assemble(new ResourceReader(source), index, index.Entries[0]);

        Assert.Equal(MetaStorage.SystemBlockStored, storage);
        Assert.True(resource.System.Length >= first.Length);
        Assert.Empty(resource.Graphics.ToArray());
    }

    private static (MemoryByteSource, ArchiveIndex) Open(byte[] bytes)
    {
        var source = new MemoryByteSource(bytes);
        return (source, CarvingScanner.Scan(source, namer: new ContentNamer()));
    }
}
