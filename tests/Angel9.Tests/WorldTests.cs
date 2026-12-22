using System.Numerics;
using Angel9.Core.Archives;
using Angel9.Core.IO;
using Angel9.Formats.Metadata;
using Angel9.Formats.Resources;
using Angel9.Formats.World;

namespace Angel9.Tests;

/// <summary>Map placements on synthetic resources: reading, linking, querying and caching.</summary>
public sealed class WorldTests : IDisposable
{
    private static readonly Quaternion Quarter = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2);
    private static readonly Quaternion Tilted = Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(0.3f, 0.2f, 0.7f));

    private readonly string _directory = Directory.CreateTempSubdirectory("angel9-world-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void Map_resources_are_read_through_their_own_schema()
    {
        (byte[] system, byte[] graphics) = MapTestData.MapFile(
            "area_hd",
            "area_lod",
            [
                new MapEntity("bldg", new Vector3(1, 2, 3), Tilted, LodLevel: 0, ParentIndex: 70000, LodDistance: -1, ScaleXY: 2, ScaleZ: 3),
                new MapEntity("bench", new Vector3(-5, 0, 1), Quarter, LodLevel: 5, ChildLodDistance: 7, NumChildren: 4),
            ],
            batches: [new MapBatch("prop_rock", [(new Vector3(10, 10, 0), 0.5f, new Vector3(1.5f)), (new Vector3(12, 9, 0), -1f, new Vector3(1, 1, 2))])],
            grass: [("grass_a", 5)]);
        var view = new MetaView();
        Assert.True(view.Open(new ResourceData(system, graphics)));

        MapResourceContent content = new MapResourceReader().Read(view)!;

        Assert.Equal(MapSpace.World, content.File.Space);
        Assert.Equal(MapTestData.Name("area_hd"), content.File.NameHash);
        Assert.Equal(MapTestData.Name("area_lod"), content.File.ParentHash);
        Assert.Equal(2, content.Entities.Length);
        WorldEntity bldg = content.Entities[0];
        Assert.Equal(new Vector3(1, 2, 3), bldg.Position);
        Assert.True(Close(Tilted, bldg.Rotation), "the stored inverse is turned back");
        Assert.Equal((2f, 3f), (bldg.ScaleXY, bldg.ScaleZ));
        Assert.Equal(short.MaxValue, bldg.ParentSlot); // an s32 in this schema, clamped
        Assert.Equal(LodLevel.OrphanHd, content.Entities[1].LodLevel);
        Assert.Equal((7f, (ushort)4), (content.Entities[1].ChildLodDistance, content.Entities[1].NumChildren));
        Assert.Equal(MapTestData.Name("bench"), content.Entities[1].ArchetypeHash);

        PropBatch batch = Assert.Single(content.Batches);
        Assert.Equal(2, batch.Slot); // after the file's two entities
        Assert.Equal(2, batch.InstanceCount);
        PropInstance second = content.Instances[1];
        Assert.Equal(new Vector3(12, 9, 0), second.Position);
        Assert.True(Close(Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -1f), second.Rotation), "rows are the turned axes");
        Assert.Equal(new Vector3(1, 1, 2), second.Scale);
        Assert.Equal(0xFF00FF00, second.Tint);
        Assert.Equal(0, content.BadInstanceMatrices);
        Assert.Equal(0, content.InstancesOutsideBatch);
        Assert.Equal(5, content.GrassInstances);
        Assert.Equal(2, content.EntityRecords);
        Assert.Null(content.Problems);
    }

    [Fact]
    public void The_block_table_can_be_read_from_the_first_block_alone()
    {
        (byte[] system, _) = MapTestData.MapFile("a", null, [new MapEntity("x", Vector3.Zero, Quaternion.Identity)]);
        var types = new List<uint>();

        Assert.True(MetaView.TryReadBlockTypes(system, types));
        Assert.True(MapResourceReader.IsMapResource(types));
        Assert.False(MetaView.TryReadBlockTypes(system.AsSpan(0, 0x100), types)); // the table lies further on
        Assert.False(MetaView.TryReadBlockTypes(new byte[0x100], types));
    }

    [Fact]
    public void Layouts_are_shared_between_resources_with_the_same_schema()
    {
        var first = new MetaView();
        var second = new MetaView();
        (byte[] a, byte[] ag) = MapTestData.MapFile("a", null, []);
        (byte[] b, byte[] bg) = MapTestData.TypesFile("b", [new MapArchetype("x", 10, -Vector3.One, Vector3.One)]);
        first.Open(new ResourceData(a, ag));
        second.Open(new ResourceData(b, bg));

        StructLayout? layout = first.Layout(MapTestData.S("CEntityDef"));

        Assert.NotNull(layout);
        Assert.Same(layout, second.Layout(MapTestData.S("CEntityDef")));
        Assert.Equal(0x10, layout.Field(MapTestData.S("position"))!.Value.Offset);
        Assert.Null(first.Layout(0x12345678));
    }

    [Fact]
    public void References_are_read_as_block_and_offset_before_addresses()
    {
        (byte[] system, byte[] graphics) = MapTestData.MapFile("a", null, [new MapEntity("x", Vector3.Zero, Quaternion.Identity)]);
        var view = new MetaView();
        view.Open(new ResourceData(system, graphics));

        Assert.True(view.TryResolve(MapTestData.Ref(2, 0x10), out int block, out int offset));
        Assert.Equal((2, 0x10), (block, offset));

        // A plain address into block 2.
        Assert.True(view.TryResolve(view.Blocks[1].Pointer + 4, out block, out offset));
        Assert.Equal((2, 4), (block, offset));

        // 0x50000003 reads as block 3 at 0x500 when block 3 is that long, as on the real files.
        Assert.False(view.TryResolve(0, out _, out _));
        Assert.False(view.TryResolve(MapTestData.Ref(99), out _, out _));
    }

    [Fact]
    public void A_graphics_part_stored_uncompressed_is_read_where_the_system_part_ends()
    {
        (byte[] system, byte[] graphics) = MapTestData.MapFile(
            "a", null, [], batches: [new MapBatch("rock", [(new Vector3(3, 4, 5), 0, Vector3.One)])]);
        byte[] bytes = MapTestData.Archive([(system, graphics)], storeGraphics: true);
        var source = new MemoryByteSource(bytes);
        ArchiveIndex index = CarvingScanner.Scan(source);
        var reader = new ResourceReader(source);

        ResourceData data = reader.Read(index, index.Entries[0]);
        Assert.Equal(0, reader.GraphicsBlocksFound);
        Assert.Equal(1, reader.GraphicsBlocks);
        var view = new MetaView();
        view.Open(data);
        Assert.True(view.GraphicsNeeded > data.Graphics.Length);

        data = reader.ReadStoredGraphics(view.GraphicsNeeded);
        view.Open(data);

        Assert.Equal(graphics.AsSpan(0, view.GraphicsNeeded).ToArray(), data.Graphics.ToArray());
        Assert.Equal(new Vector3(3, 4, 5), new MapResourceReader().Read(view)!.Instances[0].Position);
    }

    [Fact]
    public void A_system_block_stored_uncompressed_is_read_from_the_gap_and_the_graphics_after_it()
    {
        (byte[] system, byte[] graphics) = MapTestData.MapFile(
            "a", null, [new MapEntity("x", new Vector3(1, 1, 1), Quaternion.Identity)], batches: [new MapBatch("rock", [(new Vector3(3, 4, 5), 0, Vector3.One)])]);
        byte[] bytes = MapTestData.Archive([(system, graphics)], storeSystemFrom: 0x100);
        var source = new MemoryByteSource(bytes);
        ArchiveIndex index = CarvingScanner.Scan(source);
        var reader = new ResourceReader(source);

        ResourceData data = reader.Read(index, index.Entries[0]);
        Assert.Equal(-1, reader.GraphicsStart);
        Assert.Equal(0x100, data.System.Length);
        Assert.Throws<InvalidDataException>(() => new MetaView().Open(data)); // the tables are in the stored block

        data = reader.ReadStoredSystemBlock(index);
        byte[] expected = [.. system];
        expected[0x68] = 2; // as the archive's page map says
        Assert.Equal(expected, data.System[..system.Length].ToArray());
        var view = new MetaView();
        Assert.True(view.Open(data));
        data = reader.ReadGraphicsAfterGap(index);
        view.Open(data);

        MapResourceContent content = new MapResourceReader().Read(view)!;
        Assert.Equal(new Vector3(1, 1, 1), Assert.Single(content.Entities).Position);
        Assert.Equal(new Vector3(3, 4, 5), Assert.Single(content.Instances).Position);
    }

    [Fact]
    public void The_spatial_grid_finds_what_a_full_search_finds()
    {
        var random = new Random(7);
        var centres = new Vector2[5000];
        float[] radii = new float[5000];
        for (int i = 0; i < centres.Length; i++)
        {
            centres[i] = new Vector2((random.NextSingle() * 20000) - 10000, (random.NextSingle() * 20000) - 10000);
            radii[i] = i % 100 == 0 ? random.NextSingle() * 30000 : random.NextSingle() * random.NextSingle() * 400;
        }

        SpatialGrid grid = SpatialGrid.Build(centres, radii);
        for (int q = 0; q < 50; q++)
        {
            float x = (random.NextSingle() * 20000) - 10000, y = (random.NextSingle() * 20000) - 10000, size = random.NextSingle() * 3000;
            var box = WorldBox.Area(x, y, x + size, y + size);
            var candidates = new List<int>();
            grid.Candidates(x, y, x + size, y + size, candidates);
            int[] found = [.. candidates.Where(i => box.Touches(new Vector3(centres[i], 0), radii[i])).Order()];
            int[] expected = [.. Enumerable.Range(0, centres.Length).Where(i => box.Touches(new Vector3(centres[i], 0), radii[i]))];

            Assert.Equal(expected, found);
            Assert.Equal(candidates.Count, candidates.Distinct().Count());
        }
    }

    [Fact]
    public void A_world_links_lods_interiors_instances_and_models()
    {
        using WorldIndex world = WorldIndexBuilder.Build(WriteGame(), scanCache: null);

        int bldg = Single(world, "bldg"), bldgLod = Single(world, "bldg_lod"), tree = Single(world, "tree"), treeLod = Single(world, "tree_lod");
        int crate = Single(world, "crate"), bench = Single(world, "bench");

        // A parent named by the map file, and one inferred from where the children stand.
        Assert.Equal(bldgLod, world.Entities[bldg].Parent);
        Assert.Equal([bldg], world.Children(bldgLod).ToArray());
        Assert.Equal(treeLod, world.Entities[tree].Parent);
        Assert.Equal(-1, world.Entities[bench].Parent);

        // A parent that is a batch instance standing on the entity.
        int instance = world.Entities[crate].ParentInstance;
        Assert.True(instance >= 0);
        PropInstance[] all = new PropInstance[world.InstanceCount];
        world.ReadInstances(0, all);
        Assert.Equal(world.Entities[crate].Position, all[instance].Position);

        // The interior placed with its own entities and its default set, turned a quarter.
        InteriorPlacement placement = Assert.Single(world.InteriorPlacements);
        Assert.True(placement.Interior >= 0);
        Assert.Equal(2, placement.ContentCount);
        WorldEntity counter = world.Entities[Single(world, "counter")];
        Assert.Equal(EntityKind.InteriorContent, counter.Kind);
        Assert.True(Vector3.Distance(new Vector3(200, 1, 0), counter.Position) < 1e-3f);
        Assert.True(Close(Quarter, counter.Rotation));
        Assert.Equal(0, world.EntitiesOfArchetype(MapTestData.Name("poster")).Length); // its set is not on by default
        Assert.Equal(3, world.InteriorEntities.Length); // counter, shelf (set a) and poster (set b)

        // Models: a lone drawable, and a drawable in a dictionary.
        DrawableRef bldgModel = world.DrawableOf(bldg)!.Value;
        Assert.Equal(DrawableRef.NotInDictionary, bldgModel.DictionaryIndex);
        Assert.Equal(1, world.DrawableOf(treeLod)!.Value.DictionaryIndex);
        Assert.Null(world.DrawableOf(bench));
        Assert.Equal("bldg", world.NameOf(MapTestData.Name("bldg")));

        // Queries.
        var found = new List<int>();
        world.QueryEntities(WorldBox.Area(195, -5, 205, 5), found);
        Assert.Contains(world.InteriorPlacements[0].Entity, found);
        Assert.Contains(Single(world, "counter"), found);
        Assert.DoesNotContain(bldg, found);
        var batches = new List<int>();
        world.QueryBatches(WorldBox.Area(-1, -1, 1, 1), batches);
        Assert.Empty(batches);
        world.QueryBatches(WorldBox.Area(499, 499, 501, 501), batches);
        Assert.Single(batches);
        Assert.Equal(100, world.LodDistance(bldg)); // the archetype's, as the entity says −1

        // What the stats say.
        Assert.Equal(2, world.Stat("resources.storedGraphics")); // both files in the second archive
        Assert.Equal(1, world.Stat("lod.namedResolved"));
        Assert.Equal(1, world.Stat("lod.inferredResolved"));
        Assert.Equal(1, world.Stat("lod.instanceResolved"));
        Assert.Equal(world.Stat("archetypes.records") - 1, world.Stat("archetypes.unique")); // bldg is defined twice
        Assert.Equal(3, world.Stat("instances.prop"));
        Assert.Equal(4, world.Stat("instances.grass"));
    }

    [Fact]
    public void A_cached_world_loads_the_same_and_goes_stale_when_an_archive_changes()
    {
        IReadOnlyList<string> archives = WriteGame();
        var cache = new WorldCache(Path.Combine(_directory, "cache"));
        using WorldIndex built = WorldCache.LoadOrBuild(archives, cache, null, out bool fromCache);
        Assert.False(fromCache);

        using (WorldIndex loaded = WorldCache.LoadOrBuild(archives, cache, null, out fromCache))
        {
            Assert.True(fromCache);
            Assert.False(loaded.InstancesLoaded);
            Assert.Equal(built.Entities, loaded.Entities);
            Assert.Equal(built.Batches, loaded.Batches);
            Assert.Equal(built.Archetypes, loaded.Archetypes);
            Assert.Equal(built.MapFiles, loaded.MapFiles);
            Assert.Equal(built.Names, loaded.Names);
            Assert.Equal(built.Stats.Select(s => (s.Key, s.Value)), loaded.Stats.Select(s => (s.Key, s.Value)));
            for (int b = 0; b < built.Batches.Length; b++)
            {
                Assert.Equal(built.ReadInstances(b), loaded.ReadInstances(b));
            }

            var found = new List<int>();
            loaded.QueryEntities(WorldBox.Area(90, 90, 110, 110), found);
            Assert.Equal(2, found.Count);
        }

        using (WorldIndex inMemory = cache.TryLoad(archives, loadInstances: true)!)
        {
            Assert.True(inMemory.InstancesLoaded);
            Assert.Equal(built.ReadInstances(0), inMemory.ReadInstances(0));
        }

        File.SetLastWriteTimeUtc(archives[0], DateTime.UtcNow.AddMinutes(1));
        Assert.Null(cache.TryLoad(archives));

        // A damaged file is not used.
        using (WorldIndex rebuilt = WorldCache.LoadOrBuild(archives, cache, null, out fromCache))
        {
            Assert.False(fromCache);
        }

        string file = cache.FileFor(archives);
        byte[] bytes = File.ReadAllBytes(file);
        bytes[bytes.Length / 3] ^= 0x55;
        File.WriteAllBytes(file, bytes);
        Assert.Null(cache.TryLoad(archives));
        Assert.Equal((1, (long)bytes.Length), cache.Measure());
        Assert.Equal(1, cache.Clear());
    }

    /// <summary>
    /// Two archives: map files with a named LOD parent, an inferred one and a batch instance
    /// parent, an interior, archetypes and models; the second stores its graphics uncompressed.
    /// </summary>
    private IReadOnlyList<string> WriteGame()
    {
        var drawable = new SyntheticDrawable("bldg.#dr", [ModelTestData.One(ModelTestData.Triangle())]);
        var lod = new SyntheticDrawable("bldg_lod.#dr", [ModelTestData.One(ModelTestData.Triangle())]);
        var treeLod = new SyntheticDrawable("tree_lod.#dr", [ModelTestData.One(ModelTestData.Triangle())]);
        (byte[], byte[])[] first =
        [
            MapTestData.MapFile("area_lod", null, [new MapEntity("bldg_lod", new Vector3(100, 100, 0), Quaternion.Identity, LodLevel: 1, NumChildren: 1, ChildLodDistance: 150, LodDistance: 500)]),
            MapTestData.MapFile(
                "area_hd",
                "area_lod",
                [
                    new MapEntity("bldg", new Vector3(101, 100, 0), Quarter, LodLevel: 0, ParentIndex: 0),
                    new MapEntity("bench", new Vector3(0, 0, 0), Quaternion.Identity, LodLevel: 5),
                ],
                interiors: [(new MapEntity("shop_int", new Vector3(200, 0, 0), Quarter), ["shop_set_a"])]),
            MapTestData.MapFile("field_hd", null, [new MapEntity("tree", new Vector3(300, 300, 0), Quaternion.Identity, LodLevel: 0, ParentIndex: 0)]),
            MapTestData.MapFile("field_lod", null, [new MapEntity("tree_lod", new Vector3(301, 300, 0), Quaternion.Identity, LodLevel: 1, NumChildren: 1, ChildLodDistance: 120)]),
            MapTestData.TypesFile(
                "area_types",
                [
                    new MapArchetype("bldg", 100, new Vector3(-5), new Vector3(5)),
                    new MapArchetype("bldg_lod", 500, new Vector3(-6), new Vector3(6)),
                    new MapArchetype("tree_lod", 400, new Vector3(-8), new Vector3(8)),
                    new MapArchetype("crate_batchlod", 200, -Vector3.One, Vector3.One),
                ],
                [
                    new MapInterior(
                        "shop_int",
                        [new MapEntity("counter", new Vector3(1, 0, 0), Quaternion.Identity)],
                        [("shop_set_a", [new MapEntity("shelf", new Vector3(0, 2, 0), Quaternion.Identity)]), ("shop_set_b", [new MapEntity("poster", new Vector3(0, 3, 0), Quaternion.Identity)])]),
                ]),
            MapTestData.TypesFile("more_types", [new MapArchetype("bldg", 100, new Vector3(-5), new Vector3(5))]),
            ModelTestData.Drawable(drawable),
            ModelTestData.Dictionary([(MapTestData.Name("bldg_lod"), lod), (MapTestData.Name("tree_lod"), treeLod)]),
        ];
        (byte[], byte[])[] second =
        [
            MapTestData.MapFile(
                "props_lod",
                null,
                [new MapEntity("marker", new Vector3(400, 400, 0), Quaternion.Identity, LodLevel: 5)],
                batches: [new MapBatch("crate_batchlod", [(new Vector3(500, 500, 0), 0, Vector3.One), (new Vector3(500.5f, 500, 0), 1, Vector3.One), (new Vector3(499, 500, 1), 2, Vector3.One)], LodLevel: 1)],
                grass: [("grass_a", 4)]),
            MapTestData.MapFile("props_hd", null, [new MapEntity("crate", new Vector3(500.5f, 500, 0), Quaternion.Identity, LodLevel: 0, ParentIndex: 1, ParentInstance: 1)]),
        ];
        string a = Path.Combine(_directory, "levels.rpf"), b = Path.Combine(_directory, "pack.rpf");
        File.WriteAllBytes(a, MapTestData.Archive(first));
        File.WriteAllBytes(b, MapTestData.Archive(second, storeGraphics: true));
        return [a, b];
    }

    private static int Single(WorldIndex world, string archetype) => Assert.Single(world.EntitiesOfArchetype(MapTestData.Name(archetype)).ToArray());

    private static bool Close(Quaternion expected, Quaternion actual) => MathF.Abs(Quaternion.Dot(expected, actual)) > 0.9999f;
}
